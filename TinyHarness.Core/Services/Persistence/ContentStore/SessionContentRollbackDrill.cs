using Microsoft.Data.Sqlite;
using System.Globalization;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentCutover;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>显式授权参数：记录回退确认、操作者与原因。</para>
///     <para>Explicit rollback authorization carrying confirmation, actor, and reason.</para>
/// </summary>
internal sealed record RollbackAuthorization(
    bool Confirmed, string AuthorizedBy, string Reason, MaintenanceDelta? Preview = null, string? PreviewHash = null);

/// <summary>
///     <para>记录隔离撤销或授权回退演练的结果及可能丢失的增量范围。</para>
///     <para>Records the result and potentially lost delta summary of an isolated abort or authorized rollback drill.</para>
/// </summary>
internal sealed record RollbackDrillResult(
    MigrationState SourceState,
    string RestoredTargetDirectory,
    string? AuthoritativeBackupDirectory,
    ulong PostCutoverWriteCount,
    long RecoveryPointUtcMs,
    string PotentiallyLostDeltaSummary,
    string StoreIdentity,
    string OrganizationMigrationId,
    string? ContentMigrationId);

/// <summary>
///     <para>隔离撤销与授权回退演练：禁止删除标记、覆盖原库或删除旧归档。</para>
///     <para>Isolated abort and authorized rollback drills; never deletes markers, overwrites the source DB, or deletes archives.</para>
/// </summary>
internal static class SessionContentRollbackDrill
{
    /// <summary>
    ///     <para>在 S3/S4 核验旧源未变且无新写后，按可信来源证据恢复隔离副本（S2 须联合匹配 OrganizationOnly v2 备份）；禁止在 S5 撤销。</para>
    ///     <para>Aborts S3/S4 into an isolated copy bound to trusted origin evidence (S2 requires a matching OrganizationOnly v2 backup); forbidden in S5.</para>
    /// </summary>
    internal static async Task<RollbackDrillResult> AbortImportAsync(
        string storeDirectory, string preservationBackupDirectory, string restoreTargetDirectory,
        CancellationToken token, string? organizationBackupDirectory = null)
    {
        var source = Root(storeDirectory);
        var preservation = Root(preservationBackupDirectory);
        var target = Root(restoreTargetDirectory);
        var orgBackup = organizationBackupDirectory == null ? null : Root(organizationBackupDirectory);
        if (orgBackup == null)
            Separate(source, preservation, target);
        else
            Separate(source, preservation, orgBackup, target);

        using var lease = new Lease(source, token);
        var names = Names(source);
        Require(names.Contains(Database) && names.Contains(Organization) && names.Contains(ContentFile),
                Error.InconsistentMigrationState);

        var org = ParseOrganization(await ReadMarkerBytesAsync(source, Organization, token).ConfigureAwait(false));
        var content = ParseContent(await ReadMarkerBytesAsync(source, ContentFile, token).ConfigureAwait(false));
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);

        MigrationDatabase dbEvidence;
        ulong writeCount;
        System.Collections.Immutable.ImmutableHashSet<string> currentTombstones;
        var hasWal = names.Contains(Database + "-wal");
        using (var db = SessionContentStoreEpoch.Open(Resolve(source, Database), SqliteOpenMode.ReadOnly, live: hasWal))
        {
            dbEvidence = ReadDatabaseFacts(db, null);
            writeCount = ReadPostCutoverWriteCount(db, null);
            currentTombstones = SessionContentDeletion.ReadTombstonedSessionIds(db, null);
        }

        var authority = SessionContentAuthority.Evaluate(org, content, dbEvidence, snapshot);
        if (authority.State == MigrationState.S5)
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                "Abort is forbidden in S5 because the database has already committed Completed.");
        if (authority.State is not (MigrationState.S3 or MigrationState.S4))
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Abort is only permitted in S3 or S4, found {authority.State}.");

        Require(writeCount == 0, Error.InconsistentMigrationState);
        var evidencePath = Resolve(source, SessionContentMigrationImporter.SourceEvidenceRelativePath);
        var evidence = await SessionContentMigrationImporter.ReadSourceEvidenceAsync(evidencePath, token)
                                                            .ConfigureAwait(false);
        Require(evidence.ContentMigrationId == content.ContentMigrationId &&
                evidence.OrganizationMigrationId == org.MigrationId &&
                evidence.StoreIdentity == org.StoreIdentity &&
                evidence.SourceFingerprint == snapshot.Fingerprint(), Error.IdentityOrOwnershipConflict);
        Require(evidence.OriginState is "S1" or "S2", Error.InconsistentMigrationState);

        await RestoreLegacyOrS2JointAsync(
            source, preservation, orgBackup, target, dbEvidence, org,
            evidence.OriginState, evidence.SourceFingerprint, currentTombstones, hasWal, token)
            .ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new(authority.State, target, null, 0, now,
                   "Pre-cutover abort: zero post-cutover writes; copy restored to isolated target.",
                   dbEvidence.StoreIdentity, org.MigrationId, content.ContentMigrationId);
    }

    /// <summary>
    ///     <para>S7 授权回退演练：无论新写计数为零或非零，先创建并验证权威备份，再按可信来源证据恢复隔离副本（S2 须联合匹配 OrganizationOnly 备份）。</para>
    ///     <para>Authorized S7 rollback drill: backs up and verifies the current store first before restoring via trusted origin evidence (plus matching OrganizationOnly backup for S2).</para>
    /// </summary>
    internal static async Task<RollbackDrillResult> RollbackAsync(
        string storeDirectory, string legacyBackupDirectory, string authoritativeBackupTargetDirectory,
        string restoreTargetDirectory, RollbackAuthorization? authorization, CancellationToken token,
        string? organizationBackupDirectory = null, Func<Task>? beforePublish = null)
    {
        if (authorization is not { Confirmed: true } ||
            string.IsNullOrWhiteSpace(authorization.AuthorizedBy) ||
            string.IsNullOrWhiteSpace(authorization.Reason))
            throw new SessionContentStoreException(
                Error.AccessDenied, "Explicit rollback authorization (Confirmed, AuthorizedBy, Reason) is required.");

        var source = Root(storeDirectory);
        var legacyBackup = Root(legacyBackupDirectory);
        var authBackup = Root(authoritativeBackupTargetDirectory);
        var target = Root(restoreTargetDirectory);
        var orgBackup = organizationBackupDirectory == null ? null : Root(organizationBackupDirectory);
        if (orgBackup == null)
            Separate(source, legacyBackup, authBackup, target);
        else
            Separate(source, legacyBackup, orgBackup, authBackup, target);

        using var lease = new Lease(source, token);
        var names = Names(source);
        Require(names.Contains(Database) && names.Contains(Organization) && names.Contains(ContentFile),
                Error.InconsistentMigrationState);

        var org = ParseOrganization(await ReadMarkerBytesAsync(source, Organization, token).ConfigureAwait(false));
        var content = ParseContent(await ReadMarkerBytesAsync(source, ContentFile, token).ConfigureAwait(false));
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);

        MigrationDatabase dbEvidence;
        ulong writeCount;
        long epoch;
        long commitCount;
        long? latestCommitUtc;
        System.Collections.Immutable.ImmutableHashSet<string> currentTombstones;
        var hasWal = names.Contains(Database + "-wal");
        using (var db = SessionContentStoreEpoch.Open(Resolve(source, Database), SqliteOpenMode.ReadOnly, live: hasWal))
        {
            dbEvidence = ReadDatabaseFacts(db, null);
            writeCount = ReadPostCutoverWriteCount(db, null);
            epoch = SessionContentStoreEpoch.Read(db, null);
            currentTombstones = SessionContentDeletion.ReadTombstonedSessionIds(db, null);
            using var stats = db.CreateCommand();
            stats.CommandText = "SELECT COUNT(*), MAX(written_utc) FROM commit_batch";
            using var reader = stats.ExecuteReader();
            reader.Read();
            commitCount = reader.GetInt64(0);
            latestCommitUtc = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        }

        var authority = SessionContentAuthority.Evaluate(org, content, dbEvidence, snapshot);
        if (authority.State != MigrationState.S7)
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Authorized rollback requires S7 state, found {authority.State}.");

        // 从可信启动证据读取原始 S1/S2 来源类型，绝不信任传入备份自称类型。
        var evidencePath = Resolve(source, SessionContentMigrationImporter.SourceEvidenceRelativePath);
        var evidence = await SessionContentMigrationImporter.ReadSourceEvidenceAsync(evidencePath, token)
                                                            .ConfigureAwait(false);
        Require(evidence.ContentMigrationId == content.ContentMigrationId &&
                evidence.OrganizationMigrationId == org.MigrationId &&
                evidence.StoreIdentity == org.StoreIdentity &&
                evidence.SourceFingerprint == dbEvidence.SourceFingerprint &&
                evidence.OriginState is "S1" or "S2", Error.IdentityOrOwnershipConflict);

        // 先验证候选旧备份与（S2 时）组织库备份均满足来源、身份与墓碑要求，再创建权威备份。
        var (legacyManifest, orgManifest) = await ValidateCandidateBackupsAsync(
            source, legacyBackup, orgBackup, dbEvidence, org,
            evidence.OriginState, evidence.SourceFingerprint, currentTombstones, hasWal, token)
            .ConfigureAwait(false);

        // 核验旧归档完整性，且全程保留归档与原标记。
        await SessionLegacyArchive.VerifyAsync(source, content.ContentMigrationId, token,
                                               org.StoreIdentity, org.MigrationId, dbEvidence.SourceFingerprint)
                                  .ConfigureAwait(false);

        if (beforePublish != null || File.Exists(Resolve(source, "content-v2/.maintenance.v1")))
            Require(beforePublish != null && authorization.Preview != null && authorization.PreviewHash != null,
                    Error.AccessDenied);
        if (authorization.Preview is { } preview)
            Require(preview.PostCutoverWriteCount == writeCount && preview.Epoch == epoch,
                    Error.IdentityOrOwnershipConflict);
        var recoveryUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var deltaSummary =
            $"recoveryPointUtcMs={recoveryUtc}; postCutoverWriteCount={writeCount}; " +
            $"storeEpoch={epoch}; commitBatchCount={commitCount}; latestCommitUtcMs={latestCommitUtc?.ToString(CultureInfo.InvariantCulture) ?? "none"}; " +
            $"authorizedBy={authorization.AuthorizedBy}; reason={authorization.Reason}";

        // 无论新写计数为零或非零，均先完成并核验 S7 权威备份。
        var authManifest = await SessionContentBackupV2.CreateLockedAsync(source, authBackup, token)
                                                       .ConfigureAwait(false);
        var verifiedAuth = await SessionContentBackupV2.VerifyForRestore(authBackup, token).ConfigureAwait(false);
        Require(verifiedAuth.StoreIdentity == dbEvidence.StoreIdentity &&
                verifiedAuth.ContentMigrationId == content.ContentMigrationId &&
                authManifest.StoreIdentity == dbEvidence.StoreIdentity, Error.IdentityOrOwnershipConflict);

        if (beforePublish != null) await beforePublish().ConfigureAwait(false);
        await PublishVerifiedLegacyOrS2Async(
            legacyBackup, orgBackup, target, legacyManifest, orgManifest, evidence.OriginState, token)
            .ConfigureAwait(false);

        return new(MigrationState.S7, target, authBackup, writeCount, recoveryUtc, deltaSummary,
                   dbEvidence.StoreIdentity, org.MigrationId, content.ContentMigrationId);
    }

    private static async Task<(LegacyManifest Legacy, SessionContentBackupManifest? Org)> ValidateCandidateBackupsAsync(
        string source, string legacyBackup, string? orgBackup,
        MigrationDatabase dbEvidence, OrganizationMarker org,
        string expectedOriginState, string expectedSourceFingerprint,
        System.Collections.Immutable.ImmutableHashSet<string> currentTombstones,
        bool hasWal, CancellationToken token)
    {
        var legacyManifest = await SessionLegacyPreservation.VerifyAsync(legacyBackup, token).ConfigureAwait(false);
        Require(legacyManifest.SourceFingerprint == expectedSourceFingerprint &&
                legacyManifest.State == expectedOriginState, Error.IdentityOrOwnershipConflict);

        // 防复活校验：旧格式备份若含当前已删除/pending 墓碑会话，拒绝回退。
        var suffix = SessionStoreWriter.LogFileSuffix;
        foreach (var entry in legacyManifest.Files)
        {
            if (entry.Type == "log" && entry.Path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var sid = entry.Path[..^suffix.Length];
                if (currentTombstones.Contains(sid))
                    throw new SessionContentStoreException(
                        Error.IdentityOrOwnershipConflict,
                        $"Rollback rejected: legacy backup contains tombstoned session '{sid}'.");
            }
        }

        if (expectedOriginState == "S2")
        {
            if (orgBackup == null)
                throw new SessionContentStoreException(
                    Error.InconsistentMigrationState,
                    "S2 rollback requires a matching OrganizationOnly v2 backup containing session-store.db.");

            var orgManifest = await SessionContentBackupV2.VerifyForPurpose(orgBackup, BackupKind.OrganizationOnly, token)
                                                          .ConfigureAwait(false);
            Require(orgManifest.StoreIdentity == dbEvidence.StoreIdentity &&
                    orgManifest.OrganizationMigrationId == org.MigrationId &&
                    orgManifest.ContentMigrationId == null &&
                    orgManifest.Legacy.Fingerprint() == expectedSourceFingerprint,
                    Error.IdentityOrOwnershipConflict);

            using var currentDb = SessionContentStoreEpoch.Open(Resolve(source, Database), SqliteOpenMode.ReadOnly, live: hasWal);
            using var candidateOrgDb = SessionContentStoreEpoch.Open(Resolve(orgBackup, Database), SqliteOpenMode.ReadOnly);
            SessionContentDeletion.VerifyRestorePreservesTombstones(currentDb, candidateOrgDb);
            return (legacyManifest, orgManifest);
        }

        if (orgBackup != null)
            throw new SessionContentStoreException(
                Error.IdentityOrOwnershipConflict,
                "OrganizationOnly backup must not be supplied for an S1 origin store.");

        return (legacyManifest, null);
    }

    private static async Task RestoreLegacyOrS2JointAsync(
        string source, string legacyBackup, string? orgBackup, string target,
        MigrationDatabase dbEvidence, OrganizationMarker org,
        string expectedOriginState, string expectedSourceFingerprint,
        System.Collections.Immutable.ImmutableHashSet<string> currentTombstones,
        bool hasWal, CancellationToken token)
    {
        var (legacyManifest, orgManifest) = await ValidateCandidateBackupsAsync(
            source, legacyBackup, orgBackup, dbEvidence, org,
            expectedOriginState, expectedSourceFingerprint, currentTombstones, hasWal, token)
            .ConfigureAwait(false);
        await PublishVerifiedLegacyOrS2Async(
            legacyBackup, orgBackup, target, legacyManifest, orgManifest, expectedOriginState, token)
            .ConfigureAwait(false);
    }

    internal static async Task PublishVerifiedLegacyOrS2Async(
        string legacyBackup, string? orgBackup, string target,
        LegacyManifest legacyManifest, SessionContentBackupManifest? orgManifest,
        string expectedOriginState, CancellationToken token)
    {
        if (expectedOriginState == "S2")
        {
            await PublishAsync(target, async temp =>
            {
                var dbEntry = orgManifest!.Files.Single(f => f.Type == "database");
                var markerEntry = orgManifest.Files.Single(f => f.Path == Organization);
                Budget(temp, PeakBytes(dbEntry.Length, legacyManifest.Files, 0));
                foreach (var entry in legacyManifest.Files)
                {
                    if (entry.Type == "directory")
                        SessionMigrationReadHandles.EnsureDirectory(temp, Resolve(temp, entry.Path)).Dispose();
                    else
                        Require(await TransferAsync(legacyBackup, entry.Path, entry.Type, token, temp).ConfigureAwait(false) == entry);
                }
                var copiedDb = await TransferAsync(orgBackup!, dbEntry.Path, dbEntry.Type, token, temp, Database)
                                   .ConfigureAwait(false);
                Require(copiedDb == dbEntry);
                var copiedOrgMarker = await TransferAsync(orgBackup!, markerEntry.Path, markerEntry.Type, token)
                                          .ConfigureAwait(false);
                var restoredOrgMarker = await TransferAsync(temp, Organization, "marker", token).ConfigureAwait(false);
                Require(copiedOrgMarker == markerEntry && restoredOrgMarker == markerEntry);
                return true;
            }, token).ConfigureAwait(false);
            var reopened = await SessionContentMigrationProbe.InspectAsync(target, 0, token).ConfigureAwait(false);
            Require(reopened.Authority.State == MigrationState.S2, Error.InconsistentMigrationState);
        }
        else
        {
            await SessionLegacyPreservation.RestoreIsolatedAsync(legacyBackup, target, token).ConfigureAwait(false);
            var reopened = await SessionContentMigrationProbe.InspectAsync(target, 0, token).ConfigureAwait(false);
            Require(reopened.Authority.State == MigrationState.S1, Error.InconsistentMigrationState);
        }
    }
}
