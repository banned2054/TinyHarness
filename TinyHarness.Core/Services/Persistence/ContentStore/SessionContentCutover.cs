using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Globalization;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentSchema;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>执行切换与中断续作：在 S5 完成组织升级与旧源归档，最终重开验证 S7。</para>
///     <para>Executes cutover and resumable recovery, performing org upgrade and archiving in S5 before reopening to verify S7.</para>
/// </summary>
internal static class SessionContentCutover
{
    internal const string PostCutoverWriteCountKey = "post_cutover_write_count";

    internal static Task<ContentAuthorityMarker> SwitchAsync(
        string directory, CancellationToken token, Action<string>? cut = null, string? preservationDirectory = null) =>
        ExecuteAsync(directory, isResume: false, token, cut, preservationDirectory);

    internal static Task<ContentAuthorityMarker> ResumeAsync(
        string directory, CancellationToken token, Action<string>? cut = null) =>
        ExecuteAsync(directory, isResume: true, token, cut, preservationDirectory: null);

    private static async Task<ContentAuthorityMarker> ExecuteAsync(
        string directory, bool isResume, CancellationToken token, Action<string>? cut, string? preservationDirectory)
    {
        var root = Root(directory);
        if (preservationDirectory != null)
            Separate(root, Root(preservationDirectory));

        ContentAuthorityMarker completedMarker;
        using (var lease = new Lease(root, token))
        {
            var names = Names(root);
            Require(names.Contains(Database) && names.Contains(Organization) && names.Contains(ContentFile),
                    Error.InconsistentMigrationState);

            var orgBytes = await ReadMarkerBytesAsync(root, Organization, token).ConfigureAwait(false);
            var contentBytes = await ReadMarkerBytesAsync(root, ContentFile, token).ConfigureAwait(false);
            var org = ParseOrganization(orgBytes);
            var content = ParseContent(contentBytes);
            var currentSnapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);

            await using var db = OpenReadWriteStoreConnection(root);
            await db.OpenAsync(token).ConfigureAwait(false);
            ConfigureWritePragmas(db);

            MigrationDatabase dbEvidence;
            ImmutableArray<string> deleted;
            long epoch;
            using (var tx = db.BeginTransaction(deferred: true))
            {
                EnsureNoPendingTombstones(db, tx);
                deleted = ReadDeletedTombstones(db, tx);
                dbEvidence = ReadDatabaseFacts(db, tx);
                epoch = SessionContentStoreEpoch.Read(db, tx);
            }

            var authority = SessionContentAuthority.Evaluate(org, content, dbEvidence, currentSnapshot);
            EnsureAllowedState(authority.State, isResume);

            var evidencePath = Resolve(root, SessionContentMigrationImporter.SourceEvidenceRelativePath);
            var sourceEvidence = await SessionContentMigrationImporter.ReadSourceEvidenceAsync(evidencePath, token)
                                                                      .ConfigureAwait(false);
            Require(sourceEvidence.ContentMigrationId == content.ContentMigrationId &&
                    sourceEvidence.OrganizationMigrationId == org.MigrationId &&
                    sourceEvidence.StoreIdentity == org.StoreIdentity, Error.IdentityOrOwnershipConflict);

            if (preservationDirectory != null)
            {
                var preserved = await SessionLegacyPreservation.VerifyAsync(preservationDirectory, token)
                                                               .ConfigureAwait(false);
                Require(preserved.State is "S1" or "S2" &&
                        preserved.SourceFingerprint == sourceEvidence.SourceFingerprint,
                        Error.IdentityOrOwnershipConflict);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var state = authority.State;
            var dbCutover = dbEvidence.Cutover;

            if (state == MigrationState.S3)
            {
                // 外标已进入 Importing 而库仍为 None 时，禁止跳过导入直接切换。
                if (dbCutover != "Importing")
                    throw new SessionContentStoreException(
                        Error.InconsistentMigrationState,
                        "Import has not finished (database state is None); resume import before cutover.");

                await ReconcileImportedStoreAsync(root, db, org, content, currentSnapshot, deleted, token)
                    .ConfigureAwait(false);
                await SessionContentMigrationImporter.CheckSourceAsync(root, sourceEvidence.SourceFingerprint, token)
                                                     .ConfigureAwait(false);

                cut?.Invoke("before-external-switching");
                content = content with
                {
                    State = "Switching",
                    UpdatedUtcMs = Math.Max(now, content.UpdatedUtcMs)
                };
                await WriteContentMarkerAsync(root, content, token, PinDeletionDirectory).ConfigureAwait(false);
                cut?.Invoke("after-external-switching");
                state = MigrationState.S4;
            }

            if (state == MigrationState.S4)
            {
                Require(sourceEvidence.SourceFingerprint == currentSnapshot.Fingerprint(),
                        Error.IdentityOrOwnershipConflict);
                // 无论内标处于 Importing 还是 Switching，进入完成事务前都必须重新执行全量对账。
                await ReconcileImportedStoreAsync(root, db, org, content, currentSnapshot, deleted, token)
                    .ConfigureAwait(false);
                if (dbCutover == "Importing")
                {
                    cut?.Invoke("before-internal-switching");
                    using var tx = SessionContentDatabase.BeginImmediateTransaction(db);
                    EnsureNoPendingTombstones(db, tx);
                    var (id, cur) = VerifyV3Structure(db, tx, org.StoreIdentity, false);
                    Require(id == org.StoreIdentity && cur == "Importing" &&
                            ReadMetaString(db, tx, ContentMigrationIdKey) == content.ContentMigrationId &&
                            ReadMetaString(db, tx, SessionContentMigrationJournal.FingerprintKey) == sourceEvidence.SourceFingerprint,
                            Error.InconsistentMigrationState);
                    UpsertMeta(db, tx, ContentCutoverStateKey, "Switching");
                    await SessionContentMigrationImporter.CheckSourceAsync(root, sourceEvidence.SourceFingerprint, token)
                                                         .ConfigureAwait(false);
                    tx.Commit();
                    dbCutover = "Switching";
                    cut?.Invoke("after-internal-switching");
                }

                Require(dbCutover == "Switching", Error.InconsistentMigrationState);
                cut?.Invoke("before-internal-completed");
                using (var tx = SessionContentDatabase.BeginImmediateTransaction(db))
                {
                    EnsureNoPendingTombstones(db, tx);
                    var (id, cur) = VerifyV3Structure(db, tx, org.StoreIdentity, false);
                    Require(id == org.StoreIdentity && cur == "Switching" &&
                            ReadMetaString(db, tx, ContentMigrationIdKey) == content.ContentMigrationId &&
                            ReadMetaString(db, tx, SessionContentMigrationJournal.FingerprintKey) == sourceEvidence.SourceFingerprint,
                            Error.InconsistentMigrationState);
                    UpsertMeta(db, tx, SessionStoreDatabase.SchemaVersionKey, "3");
                    UpsertMeta(db, tx, ContentFormatVersionKey, "1");
                    UpsertMeta(db, tx, ContentCutoverStateKey, "Completed");
                    UpsertMeta(db, tx, PostCutoverWriteCountKey, "0");
                    epoch = SessionContentStoreEpoch.AdvanceInTransaction(db, tx, epoch);
                    await SessionContentMigrationImporter.CheckSourceAsync(root, sourceEvidence.SourceFingerprint, token)
                                                         .ConfigureAwait(false);
                    tx.Commit();
                }
                CheckpointWalTruncate(db);
                cut?.Invoke("after-internal-completed");
                state = MigrationState.S5;
            }

            // S5：禁止重导、禁止再次递增 store_epoch；仅在此阶段升级组织标记 v2 并归档旧源。
            Require(state == MigrationState.S5 && dbEvidence.SourceFingerprint == sourceEvidence.SourceFingerprint,
                    Error.InconsistentMigrationState);

            var hasManifest = SessionLegacyArchive.ManifestExists(root, content.ContentMigrationId);
            if (hasManifest)
            {
                var existing = await SessionLegacyArchive.ReadManifestAsync(root, content.ContentMigrationId, token)
                                                         .ConfigureAwait(false);
                Require(existing.OrganizationMigrationId == org.MigrationId &&
                        existing.StoreIdentity == org.StoreIdentity &&
                        existing.OriginalSourceFingerprint == sourceEvidence.SourceFingerprint,
                        Error.IdentityOrOwnershipConflict);
                SessionLegacyArchive.ValidateCurrentRootMatchesManifest(existing, currentSnapshot);
            }
            else
            {
                Require(currentSnapshot.Fingerprint() == sourceEvidence.SourceFingerprint,
                        Error.IdentityOrOwnershipConflict);
            }

            if (org.Schema != V2)
            {
                cut?.Invoke("before-org-v2");
                org = UpgradeOrganization(org, content.ContentMigrationId, now);
                await WriteOrganizationMarkerAsync(root, org, token).ConfigureAwait(false);
                cut?.Invoke("after-org-v2");
            }
            else
            {
                Require(org.UpgradedForContentMigrationId == content.ContentMigrationId,
                        Error.IdentityOrOwnershipConflict);
            }

            var remainingSnapshot = await SessionLegacyArchive.ArchiveAsync(
                root, content, org, sourceEvidence.SourceFingerprint, currentSnapshot, token, cut)
                .ConfigureAwait(false);

            cut?.Invoke("before-external-completed");
            completedMarker = content with
            {
                State = "Completed",
                UpdatedUtcMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), content.UpdatedUtcMs),
                LegacyRootSnapshot = remainingSnapshot
            };
            await WriteContentMarkerAsync(root, completedMarker, token, PinDeletionDirectory).ConfigureAwait(false);
            cut?.Invoke("after-external-completed");
            CheckpointWalTruncate(db);
        }

        // 释放全部锁并关闭连接后，以只读预检重开验证进入稳定 S7。
        var verified = await SessionContentMigrationProbe.InspectAsync(root, 0, token).ConfigureAwait(false);
        if (verified.Authority.State != MigrationState.S7 || !verified.Blocks.IsEmpty)
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Cutover completed but reopen verification yielded {verified.Authority.State} (blocks: {string.Join(",", verified.Blocks)}).");

        return completedMarker;

        IDisposable? PinDeletionDirectory()
        {
            // 每次原子替换前重新枚举，覆盖初检后新建的目录，并固定已有目录直至替换结束。
            var path = Directory.EnumerateFileSystemEntries(root).SingleOrDefault(entry =>
                Path.GetFileName(entry).Equals(PendingDeletions, StringComparison.OrdinalIgnoreCase));
            return path == null ? null : PinEmptyDeletionDirectory(path, rootPinnedForPublish: true);
        }
    }

    internal static SqliteConnection OpenReadWriteStoreConnection(string root)
    {
        var dbPath = Resolve(root, Database);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true
        };
        if (NeedsLongVfs(dbPath))
        {
            builder.Vfs = "win32-longpath";
            builder.DataSource = @"\\?\" + dbPath;
        }
        return new SqliteConnection(builder.ToString());
    }

    internal static void ConfigureWritePragmas(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
    }

    internal static void CheckpointWalTruncate(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        using var reader = cmd.ExecuteReader();
        Require(reader.Read() && reader.GetInt64(0) == 0, Error.LockConflictOrBusy);
    }

    internal static async Task<byte[]> ReadMarkerBytesAsync(string root, string fileName, CancellationToken token)
    {
        var path = Resolve(root, fileName);
        SessionLegacyRootSnapshot.CheckPath(path);
        await using var stream = SessionMigrationReadHandles.Read(path);
        return await SessionContentMigrationProbe.ReadBoundedAsync(stream, token).ConfigureAwait(false);
    }

    internal static MigrationDatabase ReadDatabaseFacts(SqliteConnection db, SqliteTransaction? tx)
    {
        var versionText = ReadMetaString(db, tx, SessionStoreDatabase.SchemaVersionKey);
        Require(versionText is "2" or "3", Error.UnsupportedVersion);
        var (identity, cutover) = versionText == "2"
            ? (VerifyV2UpgradePreconditions(db, tx), "None")
            : VerifyV3Structure(db, tx, requireNormalIsolatedCutoverNone: false);
        var migrationId = ReadMetaString(db, tx, "migration_id");
        Require(IsId(migrationId), Error.IdentityOrOwnershipConflict);
        return new(versionText == "2" ? 2 : 3, identity, migrationId!, cutover,
                   ReadMetaString(db, tx, ContentMigrationIdKey),
                   ReadMetaString(db, tx, SessionContentMigrationJournal.FingerprintKey));
    }

    internal static void EnsureNoPendingTombstones(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_tombstone WHERE state = 'pending' LIMIT 1";
        if (cmd.ExecuteScalar() != null)
            throw new SessionContentStoreException(
                Error.InconsistentMigrationState, "Pending session deletion blocks cutover.");
    }

    private static ImmutableArray<string> ReadDeletedTombstones(SqliteConnection db, SqliteTransaction tx)
    {
        var deleted = ImmutableArray.CreateBuilder<string>();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id FROM session_tombstone WHERE state = 'deleted' ORDER BY session_id";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            Require(IsId(id));
            deleted.Add(id);
        }
        return deleted.ToImmutable();
    }

    private static async Task ReconcileImportedStoreAsync(
        string root, SqliteConnection db, OrganizationMarker org, ContentAuthorityMarker content,
        SessionLegacyRootSnapshot snapshot, ImmutableArray<string> deleted, CancellationToken token)
    {
        MigrationSource source;
        string[] ids;
        using (var tx = db.BeginTransaction(deferred: true))
        {
            (source, ids) = await SessionContentMigrationImporter
                .RebuildAndVerifySourceAsync(root, db, tx, org, content, snapshot, deleted, token)
                .ConfigureAwait(false);
        }
        await SessionContentMigrationReconciler.ReconcileAsync(root, db, source, ids, token).ConfigureAwait(false);
    }

    private static void EnsureAllowedState(MigrationState state, bool isResume)
    {
        if (state is MigrationState.S3 or MigrationState.S4 or MigrationState.S5)
            return;

        throw state switch
        {
            MigrationState.S6 => new SessionContentStoreException(
                Error.InconsistentMigrationState,
                "Store is in S6; restore from a matching authoritative backup instead of re-importing."),
            MigrationState.S7 => new SessionContentStoreException(
                Error.InconsistentMigrationState,
                isResume
                    ? "Store is already in S7; no cutover recovery is needed."
                    : "Store is already switched to S7; use the authorized rollback drill to revert."),
            MigrationState.S8 => new SessionContentStoreException(
                Error.InconsistentMigrationState, "LegacySourceModifiedAfterCutover"),
            _ => new SessionContentStoreException(
                Error.InconsistentMigrationState,
                $"Cutover cannot proceed from migration state {state}.")
        };
    }

    internal static ulong ReadPostCutoverWriteCount(SqliteConnection db, SqliteTransaction? tx)
    {
        var raw = ReadMetaString(db, tx, PostCutoverWriteCountKey);
        if (raw == null) return 0;
        Require(ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var count),
                Error.DataCorruption);
        return count;
    }

    internal static void IncrementPostCutoverWriteCountInTransaction(SqliteConnection db, SqliteTransaction tx)
    {
        var cutover = ReadMetaString(db, tx, ContentCutoverStateKey);
        Require(cutover == "Completed", Error.InconsistentMigrationState);
        var next = checked(ReadPostCutoverWriteCount(db, tx) + 1);
        UpsertMeta(db, tx, PostCutoverWriteCountKey, next.ToString(CultureInfo.InvariantCulture));
    }
}
