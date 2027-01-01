using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentCutover;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentRollbackDrill;
using static TinyHarness.Core.Services.Persistence.ContentStore.MigrationState;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>绑定来源、备份清单摘要和试恢复位置。</para>
///     <para>Binds the source to manifest digests and the trial restore.</para>
/// </summary>
internal sealed record MaintenanceEvidence(
    string Store, string Backup, string Origin, string Fingerprint, string LegacyHash,
    string? OrganizationHash, string? Identity, string? OrganizationId, long? Epoch, string? OrganizationDigest, string Trial)
{
    public override string ToString() => Origin;
}

/// <summary>
///     <para>列出会话和组织事实的增量。</para>
///     <para>Lists changes to sessions and organization facts.</para>
/// </summary>
internal sealed record MaintenanceDelta(
    ulong PostCutoverWriteCount, long Epoch, string[] Added, string[] Changed, string[] Deleted, string[] Organization)
{
    public override string ToString() => $"post_cutover_write_count={PostCutoverWriteCount} " +
        $"新增 [{string.Join(",", Added)}] 变更 [{string.Join(",", Changed)}] 删除 [{string.Join(",", Deleted)}] 组织 [{string.Join(",", Organization)}]";
}

/// <summary>
///     <para>离线维护结果，默认格式不含路径和异常正文。</para>
///     <para>Offline result with paths and exception text omitted from default formatting.</para>
/// </summary>
internal sealed record MaintenanceResult(
    MigrationState State, string Authority, string[] Actions, string? Reason, string? Error,
    MigrationDiagnostic? Diagnostic, MaintenanceEvidence? Evidence = null, bool Reconciled = false,
    MaintenanceDelta? Delta = null, string? Snapshot = null, string? Restored = null, string? PreviewHash = null)
{
    internal (int Sessions, long Bytes)? SourceSize { get; init; }
    internal bool CanCreateGlobalLock { get; init; }

    public int ExitCode => State switch
    {
        S8 when Reason == "PreservationFailed" => 2,
        S8 when Snapshot != null => 0,
        S8 => 8, S9 => 9, S6 => 2, _ => Error == null ? 0 : 2
    };

    public override string ToString() =>
        $"{State} {Authority} [{string.Join(", ", Actions)}] {Reason} {Error} {Diagnostic} " +
        $"origin={Evidence?.Origin} reconciled={Reconciled} {Delta} preview_hash={PreviewHash}";
}

internal sealed record RollbackProof(string Identity, string Organization, string Migration, string Snapshot,
                                     string Digest, MaintenanceEvidence Evidence, MaintenanceDelta Delta)
{
    public override string ToString() => Delta.ToString();
}

internal sealed record PlacementProof(MaintenanceEvidence Binding, string Fingerprint, string PendingHash,
                                      Dictionary<SessionStoreMigrationBatch, int> ExpectedRows);

[JsonSerializable(typeof(PlacementProof))]
[JsonSerializable(typeof(RollbackProof))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(MaintenanceDelta))]
[JsonSerializable(typeof(MaintenanceResult))]
[JsonSerializable(typeof(MaintenanceEvidence))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
                             UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                             AllowDuplicateProperties = false, RespectNullableAnnotations = true,
                             RespectRequiredConstructorParameters = true, UseStringEnumConverter = true)]
internal sealed partial class MaintenanceJson : JsonSerializerContext;

/// <summary>
///     <para>只调度离线存储操作，各阶段自行持有租约。</para>
///     <para>Dispatches offline operations with a separate lease per phase.</para>
/// </summary>
internal sealed partial class SessionContentMaintenance(string directory, Action<string>? cut = null, string? sidebar = null)
{
    private const string BaselineKey = "maintenance_baseline_sha256";

    private static string Hash(RollbackProof proof) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(proof, MaintenanceJson.Default.RollbackProof)));

    private static async Task WriteProofAsync(string content, string name, RollbackProof proof, CancellationToken token)
    {
        var pending = Guid.NewGuid().ToString("N") + ".pending";
        await BackupJson.WriteAsync(content, pending, proof, MaintenanceJson.Default.RollbackProof, token);
        await MoveFileVerifiedByHandleAsync(Resolve(content, pending), Resolve(content, name), Hash(proof), null, true, token);
    }

    /// <summary>
    ///     <para>在核验前锁定目录树，直至对应提交或发布结束。</para>
    ///     <para>Pins the tree before verification through commit or publication.</para>
    /// </summary>
    private sealed class EvidencePins : IDisposable
    {
        private readonly Stack<IDisposable> _held = new();

        internal void Hold(string root, CancellationToken token)
        {
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.TryPop(out var directory))
            {
                _held.Push(SessionMigrationReadHandles.PinForPublish(directory));
                foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                {
                    token.ThrowIfCancellationRequested();
                    SessionLegacyRootSnapshot.CheckPath(path);
                    if (Directory.Exists(path)) pending.Push(path);
                    else _held.Push(SessionMigrationReadHandles.Read(path));
                }
            }
        }

        public void Dispose()
        {
            while (_held.TryPop(out var handle)) handle.Dispose();
        }
    }

    private const string FileName = ".maintenance.v1";
    private readonly string _root = Root(directory);

    /// <summary>
    ///     <para>只读检查权威与阻断项。</para>
    ///     <para>Inspects authority and blockers without writing.</para>
    /// </summary>
    internal Task<MaintenanceResult> InspectAsync(CancellationToken token) => RunAsync("status", null, null, null, token);

    /// <summary>
    ///     <para>保全并实际试恢复。</para>
    ///     <para>Preserves and performs a trial restore.</para>
    /// </summary>
    internal Task<MaintenanceResult> PrepareAsync(string backup, CancellationToken token) =>
        RunAsync("prepare", backup, null, null, token);

    /// <summary>
    ///     <para>重验准备证据后执行导入与切换。</para>
    ///     <para>Revalidates preparation before import and cutover.</para>
    /// </summary>
    internal Task<MaintenanceResult> MigrateAsync(string backup, CancellationToken token) =>
        RunAsync("migrate", backup, null, null, token);

    /// <summary>
    ///     <para>按中断位置续作。</para>
    ///     <para>Resumes from the interrupted phase.</para>
    /// </summary>
    internal Task<MaintenanceResult> ResumeAsync(string backup, CancellationToken token) =>
        RunAsync("resume", backup, null, null, token);

    /// <summary>
    ///     <para>仅向独立目录恢复切换前副本。</para>
    ///     <para>Restores a pre-cutover copy only to a separate directory.</para>
    /// </summary>
    internal Task<MaintenanceResult> AbortAsync(string backup, string target, CancellationToken token) =>
        RunAsync("abort", backup, target, null, token);

    /// <summary>
    ///     <para>保全权威库并枚举可能损失。</para>
    ///     <para>Preserves the authoritative database and enumerates potential losses.</para>
    /// </summary>
    internal Task<MaintenanceResult> PrepareRollbackAsync(string backup, CancellationToken token) =>
        RunAsync("preview", backup, null, null, token);

    /// <summary>
    ///     <para>仅在明确授权后发布独立副本。</para>
    ///     <para>Publishes a separate copy only after explicit authorization.</para>
    /// </summary>
    internal Task<MaintenanceResult> RollbackAsync(
        string backup, string target, RollbackAuthorization authorization, CancellationToken token) =>
        RunAsync("rollback", backup, target, authorization, token);

    internal Task<MaintenanceResult> PreserveAsync(string backup, CancellationToken token) =>
        RunAsync("preserve", backup, null, null, token);

    internal static string[] Actions(MigrationState state, bool ready = false, bool preview = false) => state switch
    {
        S1 or S2 => ready ? ["status", "prepare", "migrate"] : ["status", "prepare"],
        S8 => ["status", "preserve"],
        _ when !ready => ["status"],
        S3 or S4 => ["status", "resume", "abort"],
        S5 => ["status", "resume"],
        S7 => preview ? ["status", "preview", "rollback"] : ["status", "preview"],
        _ => ["status"]
    };

    private async Task<MaintenanceResult> StatusAsync(CancellationToken token)
    {
        var p = await SessionContentMigrationProbe.InspectAsync(_root, 0, token);
        var state = p.Authority.State;
        var authority = state switch
        {
            S1 or S2 or S3 or S4 => "Legacy",
            S5 or S7 => "SQLite",
            S8 => "SQLite read-only",
            S6 => "Restore required",
            _ => "Rejected"
        };
        var blocked = p.Allowed == MigrationOperation.Diagnose;
        var prepared = File.Exists(Resolve(_root, "content-v2/" + FileName));
        var actions = Actions(state, prepared);
        if (state == S2 && File.Exists(Resolve(_root, "content-v2/.origin-source.v1")))
            actions = prepared ? ["status", "resume", "migrate"] : ["status"];
        var reason = !prepared && state is S3 or S4 or S5 ? "MissingMaintenanceEvidence" :
            p.Authority.Reason ?? (prepared ? null : state == S7 ? "NoMigrationBackup" : "PreparationRequired");
        return new(state, authority, blocked && !p.CanCreateGlobalLock ? ["status"] : actions,
                   p.Blocks.IsEmpty ? reason : string.Join(",", p.Blocks),
                   p.Error?.ToString() ?? (blocked ? "Blocked" : null), p.Diagnostic)
            { SourceSize = p.SourceSize, CanCreateGlobalLock = p.CanCreateGlobalLock };
    }

    private async Task<MaintenanceResult> RunAsync(
        string action, string? backup, string? target, RollbackAuthorization? authorization, CancellationToken token)
    {
        var status = await StatusAsync(token);
        MaintenanceEvidence? evidence = null;
        var content = Resolve(_root, "content-v2");
        using var pins = new EvidencePins();
        try
        {
            if (status.State == S9 && status.Reason == nameof(ProbeBlock.DatabaseSidecar) &&
                action is "status" or "resume" && File.Exists(Resolve(_root, ContentFile)))
            {
                var result = await InspectImportWalAsync(action == "resume" ? Root(backup!) : null, token);
                if (action == "status") return result;
                status = await StatusAsync(token);
                Require(status.State == S3 && status.Error == null && status.Actions.Contains("resume"));
            }
            else if (status.State == S9 && action is "status" or "resume" &&
                !File.Exists(Resolve(_root, ContentFile)) &&
                !File.Exists(Resolve(_root, SessionContentMigrationImporter.SourceEvidenceRelativePath)) &&
                File.Exists(Resolve(content, ".origin-source.v1")) &&
                File.Exists(Resolve(content, FileName)) && File.Exists(Resolve(_root, Database)))
            {
                using var directory = SessionMigrationReadHandles.PinForPublish(content);
                var entry = await ReadAsync(content, token);
                using var lease = new Lease(_root, token);
                var path = Resolve(_root, Database);
                using var main = SessionMigrationReadHandles.Read(path);
                using var wal = File.Exists(path + "-wal") ? SessionMigrationReadHandles.Read(path + "-wal") : null;
                using var shm = wal == null ? null : SessionMigrationReadHandles.Read(path + "-shm");
                if (wal != null) await ValidateWalAsync(wal, shm!, token);
                await CheckPlacementAsync(_root, entry, token);
                status = status with { Actions = ["status", "resume"], Reason = "OrganizationCompletionPending", Evidence = entry };
                if (action == "status") return status;
            }
            if (action == "status")
            {
                if (status.State is S8 or S9 || !File.Exists(Resolve(content, FileName))) return status;
                using var pin = SessionMigrationReadHandles.PinForPublish(content);
                var existing = await ReadAsync(content, token);
                Require(existing.Store == _root);
                Separate(_root, Root(existing.Backup));
                await VerifyAsync(status.State, existing.Backup, existing, token);
                if (status.State is S4 or S5 or S7)
                {
                    using var baseline = await PinBaselineAsync(content, token);
                }
                return status with { Evidence = existing };
            }
            if (!status.Actions.Contains(action == "rollback" ? "preview" : action))
                return status with { Error = status.Error ?? "ActionDenied" };

            backup = Root(backup!);
            if (target != null) Separate(_root, backup, Root(target));
            else Separate(_root, backup);
            if (action == "preserve")
            {
                await SessionContentBackupV2.CreateAsync(_root, backup, token);
                await SessionContentBackupV2.VerifyForPurpose(backup, BackupKind.DriftedReadOnlySnapshot, token);
                return status with { Snapshot = backup, Error = null };
            }
            if (action == "prepare" && status.CanCreateGlobalLock)
            {
                token.ThrowIfCancellationRequested();
                using var rootPin = SessionMigrationReadHandles.Pin(_root);
                var path = Resolve(_root, SessionStoreMigration.LeaseFileName);
                using var globalLock = SessionMigrationReadHandles.OpenOrCreateRegularLockNoFollow(_root, path);
                cut?.Invoke("global-lock-acquired");
                var checkedSource = await SessionContentMigrationProbe.InspectAsync(_root, 0, token, heldGlobalLock: globalLock);
                Require(checkedSource.Authority.State == status.State && checkedSource.Blocks.IsEmpty &&
                        !Names(_root).Contains("content-v2"));
                status = status with { Error = null, Reason = null, SourceSize = checkedSource.SourceSize, CanCreateGlobalLock = false };
            }
            if (action == "prepare" && !Directory.Exists(backup))
                SessionMigrationReadHandles.EnsureDirectory(Path.GetDirectoryName(backup)!, backup).Dispose();
            using var backupPin = SessionMigrationReadHandles.PinForPublish(backup);
            var legacy = Resolve(backup, "legacy");
            var organization = Resolve(backup, "organization");
            var trial = Resolve(backup, "trial");
            if (action == "prepare")
            {
                Require(!File.Exists(Resolve(content, ".origin-source.v1")));
                await SessionLegacyPreservation.CreateAsync(_root, legacy, token);
                if (status.State == S2) await SessionContentBackupV2.CreateAsync(_root, organization, token);
                evidence = await VerifyAsync(status.State, backup, null, token);
                using var lease = new Lease(_root, token);
                using var pin = SessionMigrationReadHandles.EnsureDirectoryForPublish(_root, content);
                var pending = Guid.NewGuid().ToString("N") + ".pending";
                await BackupJson.WriteAsync(content, pending, evidence, MaintenanceJson.Default.MaintenanceEvidence, token);
                await MoveFileVerifiedByHandleAsync(Resolve(content, pending), Resolve(content, FileName),
                                                    null, null, true, token);
                return status with { Evidence = evidence, Actions = Actions(status.State, true), Reason = null };
            }

            using var contentPin = SessionMigrationReadHandles.PinForPublish(content);
            await using var receipt = SessionMigrationReadHandles.Read(Resolve(content, FileName));
            evidence = await ReadAsync(content, token);
            Require(evidence.Store == _root && evidence.Backup == backup && evidence.Trial == trial);
            var org = evidence.Origin == "S2" ? organization : null;
            pins.Hold(legacy, token);
            if (org != null) pins.Hold(org, token);
            pins.Hold(trial, token);
            if (action is "preview" or "rollback")
            {
                var snapshot = Resolve(backup, "sqlite-" + Guid.NewGuid().ToString("N"));
                if (action == "preview")
                {
                    await SessionContentBackupV2.CreateAsync(_root, snapshot, token);
                    await SessionContentBackupV2.VerifyForRestore(snapshot, token);
                    status = status with { Snapshot = snapshot, Delta = await ReadDeltaAsync(snapshot, content, token) };
                }
                await VerifyAsync(status.State, backup, evidence, token);
                if (action == "preview")
                {
                    var original = await SessionLegacyPreservation.VerifyAsync(legacy, token);
                    Require(!status.Delta!.Deleted.Any(id => original.Files.Any(file =>
                        file.Path == id + SessionLogFormat.LogFileSuffix)), SessionContentErrorCategory.IdentityOrOwnershipConflict);
                    var digest = (await TransferAsync(snapshot, BackupJson.Name, "manifest", token)).Sha256;
                    var manifest = await SessionContentBackupV2.VerifyForRestore(snapshot, token);
                    var proof = new RollbackProof(manifest.StoreIdentity, manifest.OrganizationMigrationId,
                                                  manifest.ContentMigrationId!, snapshot, digest, evidence, status.Delta);
                    var hash = Hash(proof);
                    await WriteProofAsync(content, ".preview.v1", proof, token);
                    return status with { Evidence = evidence, PreviewHash = hash, Actions = Actions(S7, true, true) };
                }
                Require(authorization?.PreviewHash is { Length: 64 }, SessionContentErrorCategory.AccessDenied);
                using var proofPin = SessionMigrationReadHandles.Read(Resolve(content, ".preview.v1"));
                var saved = await BackupJson.ReadAsync(content, ".preview.v1", MaintenanceJson.Default.RollbackProof, token);
                Require(Hash(saved) == authorization!.PreviewHash && saved.Evidence == evidence &&
                        Path.GetDirectoryName(saved.Snapshot) == backup);
                pins.Hold(saved.Snapshot, token);
                var verified = await SessionContentBackupV2.VerifyForRestore(saved.Snapshot, token);
                Require((await TransferAsync(saved.Snapshot, BackupJson.Name, "manifest", token)).Sha256 == saved.Digest &&
                        verified.StoreIdentity == saved.Identity && verified.OrganizationMigrationId == saved.Organization &&
                        verified.ContentMigrationId == saved.Migration);
                authorization = authorization with { Preview = saved.Delta };
                await SessionContentRollbackDrill.RollbackAsync(_root, legacy, snapshot, target!, authorization, token, org,
                    async () =>
                    {
                        var actual = await SessionContentBackupV2.VerifyForRestore(snapshot, token);
                        var delta = await ReadDeltaAsync(snapshot, content, token);
                        Require(Hash(saved with { Identity = actual.StoreIdentity, Organization = actual.OrganizationMigrationId,
                                                   Migration = actual.ContentMigrationId!, Delta = delta }) == authorization.PreviewHash);
                        status = status with { Snapshot = snapshot, Delta = delta };
                    });
                return status with { Evidence = evidence, Restored = target };
            }

            await VerifyAsync(status.State, backup, evidence, token);
            if (status.State == S9)
            {
                await FinishOrganizationAsync(evidence, token);
                status = await StatusAsync(token);
                Require(status.State == S2 && status.Actions.Contains("resume"));
                await VerifyAsync(S2, backup, evidence, token);
            }
            cut?.Invoke("verified");
            if (action == "abort")
            {
                await AbortImportAsync(_root, legacy, target!, token, org);
                return status with { Evidence = evidence, Restored = target };
            }
            if (status.State is S4 or S5)
            {
                using var baseline = await PinBaselineAsync(content, token);
                await SessionContentCutover.ResumeAsync(_root, token, cut);
            }
            else
            {
                using var preferences = sidebar == null ? null : SessionMigrationReadHandles.Pin(Path.GetDirectoryName(sidebar)!);
                using var input = sidebar == null ? null : SessionMigrationReadHandles.Read(sidebar);
                if (sidebar != null)
                {
                    Require(status.State == S1, SessionContentErrorCategory.InconsistentMigrationState);
                    await SessionStoreSidebarPreferencesReader.ReadAsync(sidebar, _root, token);
                }
                await SessionContentMigrationImporter.ImportAsync(_root, token, legacy, cut, evidence, sidebar);
                await VerifyAsync(S3, backup, evidence, token);
                await SaveOrganizationAsync(content, token);
                using var baseline = await PinBaselineAsync(content, token);
                await SwitchAsync(_root, token, cut, legacy);
            }
            return (await StatusAsync(token)) with { Evidence = evidence, Reconciled = true };
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 9 && token.IsCancellationRequested)
        {
            throw new OperationCanceledException("SQLite maintenance interrupted.", ex, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var diagnostic = ex is MigrationFailure failure ? failure.Diagnostic :
                MigrationDiagnostic.From(SessionContentErrorClassifier.ClassifyException(ex), ex);
            var current = await StatusAsync(token);
            var retry = current.Actions.Contains("prepare") && !File.Exists(Resolve(content, ".origin-source.v1"));
            return current with { Actions = retry ? ["status", "prepare"] : ["status"],
                                  Reason = action == "preserve" ? "PreservationFailed" :
                                           current.Error != null && !current.CanCreateGlobalLock ? current.Reason :
                                           current.State == S7 ? "RollbackEvidenceInvalid" : "MaintenanceBlocked",
                                  Error = diagnostic.Category.ToString(), Diagnostic = diagnostic,
                                  Evidence = evidence, Snapshot = status.Snapshot, Delta = status.Delta };
        }
    }

    private static Task<MaintenanceEvidence> ReadAsync(string directory, CancellationToken token, string name = FileName) =>
        BackupJson.ReadAsync(directory, name, MaintenanceJson.Default.MaintenanceEvidence, token);

    /// <summary>
    ///     <para>逐次核对实际备份、试恢复、来源和组织身份。</para>
    ///     <para>Checks actual backups, trial restore, source and organization on every advance.</para>
    /// </summary>
    private async Task<MaintenanceEvidence> VerifyAsync(
        MigrationState state, string backup, MaintenanceEvidence? expected, CancellationToken token,
        ImportWalObservation? wal = null)
    {
        var legacy = Resolve(backup, "legacy");
        var organization = Resolve(backup, "organization");
        var trial = Resolve(backup, "trial");
        var manifest = await SessionLegacyPreservation.VerifyAsync(legacy, token);
        var source = wal?.Report ?? await SessionContentMigrationProbe.InspectAsync(_root, 0, token);
        Require(source.Authority.State == state && (source.Blocks.IsEmpty || state == S9 && source.Blocks.SetEquals([ProbeBlock.InvalidEvidence])) &&
                (state is S5 or S7 || manifest.SourceFingerprint == source.SourceFingerprint));
        var origin = expected?.Origin ?? state.ToString();
        Require(origin == manifest.State && origin is "S1" or "S2");
        var fromLegacy = File.Exists(Resolve(_root, "content-v2/.origin-source.v1"));
        Require(state == S1 ? origin == "S1" : fromLegacy == (origin == "S1"));
        if (state is S3 or S4 or S5 or S7)
        {
            var imported = await SessionContentMigrationImporter.ReadSourceEvidenceAsync(
                Resolve(_root, SessionContentMigrationImporter.SourceEvidenceRelativePath), token);
            Require(imported.OriginState == origin && imported.SourceFingerprint == manifest.SourceFingerprint);
        }

        SessionContentBackupManifest? org = null;
        string? orgHash = null;
        if (origin == "S2")
        {
            org = await SessionContentBackupV2.VerifyForPurpose(organization, BackupKind.OrganizationOnly, token);
            var marker = ParseOrganization(await ReadMarkerBytesAsync(_root, Organization, token));
            Require(org.StoreIdentity == marker.StoreIdentity && org.OrganizationMigrationId == marker.MigrationId &&
                    org.ContentMigrationId == null && org.Legacy.Fingerprint() == manifest.SourceFingerprint);
            orgHash = (await TransferAsync(organization, BackupJson.Name, "manifest", token)).Sha256;
        }
        var hash = (await TransferAsync(legacy, BackupJson.LegacyName, "manifest", token)).Sha256;
        if (expected == null)
            await PublishVerifiedLegacyOrS2Async(legacy, org == null ? null : organization, trial, manifest, org, origin, token);
        ExactTree(trial, org == null ? manifest.Files : manifest.Files.Append(org.Files.Single(f => f.Type == "database")),
                  null, token);
        var restored = await SessionContentMigrationProbe.InspectAsync(trial, 0, token);
        Require(restored.Authority.State.ToString() == origin && restored.SourceFingerprint == manifest.SourceFingerprint &&
                restored.Blocks.All(b => b == ProbeBlock.MissingLock));
        string? digest = null;
        if (org != null)
        {
            var entry = org.Files.Single(x => x.Type == "database");
            Require((await TransferAsync(trial, Database, entry.Type, token)).Sha256 == entry.Sha256);
            Require((await TransferAsync(trial, Organization, "marker", token)) == org.Files.Single(x => x.Path == Organization));
            digest = OrganizationDigest(trial, restored, false);
            if (state is S2 or S3 or S4)
            {
                Require(source.Deleted.SetEquals(restored.Deleted));
                using var lease = wal == null ? new Lease(_root, token) : null;
                Require(digest == (wal?.Digest ?? OrganizationDigest(_root, source, Names(_root).Contains(Database + "-wal"))),
                        SessionContentErrorCategory.IdentityOrOwnershipConflict);
            }
        }
        if (wal == null && origin == "S1" && state is S2 or S3 or S4 or S5)
            await BindOrganizationAsync(_root, expected!, token);
        var result = new MaintenanceEvidence(_root, backup, origin, manifest.SourceFingerprint, hash, orgHash,
                                             org?.StoreIdentity, org?.OrganizationMigrationId, restored.StoreEpoch, digest, trial);
        Require(expected == null || result == expected, SessionContentErrorCategory.IdentityOrOwnershipConflict);
        return result;
    }

    private const string PlacementKey = "maintenance_placement_v1";

    /// <summary>
    ///     <para>在归属事务中记录待切换标记、来源和组织摘要。</para>
    ///     <para>Records the pending marker, source and organization digest in the placement transaction.</para>
    /// </summary>
    internal static async Task RecordPlacementAsync(
        SqliteConnection db, SqliteTransaction tx, MaintenanceEvidence evidence, string fingerprint,
        Dictionary<SessionStoreMigrationBatch, int> expectedRows, CancellationToken token)
    {
        var pending = await ReadMarkerBytesAsync(evidence.Store, Organization, token);
        var bound = evidence with
        {
            Identity = SessionContentSchema.ReadMetaString(db, tx, "store_identity"),
            OrganizationId = SessionContentSchema.ReadMetaString(db, tx, "migration_id"),
            OrganizationDigest = SessionContentMigrationReconciler.Organization(db, tx, [])
        };
        var proof = new PlacementProof(bound, fingerprint, Convert.ToHexStringLower(SHA256.HashData(pending)), expectedRows);
        SessionContentSchema.UpsertMeta(db, tx, PlacementKey,
            JsonSerializer.Serialize(proof, MaintenanceJson.Default.PlacementProof));
    }

    private static async Task<PlacementProof> CheckPlacementAsync(
        string root, MaintenanceEvidence evidence, CancellationToken token)
    {
        Require(evidence.Origin == "S1" && evidence.Store == root);
        var names = Names(root);
        Require(!names.Contains(ContentFile) && !names.Contains(Database + "-journal") &&
                !names.Contains(SessionStoreRestoreRecovery.RecordFileName));
        var origin = await SessionContentMigrationImporter.ReadOriginEvidenceAsync(Resolve(root, "content-v2/.origin-source.v1"), token);
        Require(origin.OriginState == "S1" && origin.SourceFingerprint == evidence.Fingerprint);
        var pending = await ReadMarkerBytesAsync(root, Organization, token);
        var path = Resolve(root, Database);
        var live = names.Contains(Database + "-wal");
        using var file = live ? null : SessionMigrationReadHandles.Read(path);
        using var db = SessionContentStoreEpoch.Open(path, live: live);
        using var tx = db.BeginTransaction(deferred: true);
        var facts = ReadDatabaseFacts(db, tx);
        var proof = JsonSerializer.Deserialize(SessionContentSchema.ReadMetaString(db, tx, PlacementKey) ?? "",
                                               MaintenanceJson.Default.PlacementProof) ?? throw new InvalidDataException();
        var expected = evidence with
        {
            Identity = facts.StoreIdentity, OrganizationId = facts.MigrationId,
            OrganizationDigest = SessionContentMigrationReconciler.Organization(db, tx, [])
        };
        Require(facts.Version == 2 && proof.Binding == expected &&
                proof.PendingHash == Convert.ToHexStringLower(SHA256.HashData(pending)),
                SessionContentErrorCategory.IdentityOrOwnershipConflict);
        return proof;
    }

    /// <summary>
    ///     <para>持租约从已提交证据发布组织绑定，不从重开后的现状补签。</para>
    ///     <para>Publishes the committed binding under the lease without signing the reopened state.</para>
    /// </summary>
    internal static async Task<MaintenanceEvidence> PublishBindingAsync(
        string root, MaintenanceEvidence evidence, CancellationToken token)
    {
        var proof = await CheckPlacementAsync(root, evidence, token);
        var content = Resolve(root, "content-v2");
        const string name = ".organized.v1";
        if (!File.Exists(Resolve(content, name)))
        {
            var pending = Guid.NewGuid().ToString("N") + ".pending";
            await BackupJson.WriteAsync(content, pending, proof.Binding, MaintenanceJson.Default.MaintenanceEvidence, token);
            await MoveFileVerifiedByHandleAsync(Resolve(content, pending), Resolve(content, name), null, null, false, token);
        }
        Require(proof.Binding == await ReadAsync(content, token, name));
        return proof.Binding;
    }

    private async Task FinishOrganizationAsync(MaintenanceEvidence evidence, CancellationToken token)
    {
        using var lease = new Lease(_root, token);
        var proof = await CheckPlacementAsync(_root, evidence, token);
        var marker = (await SessionStoreMigration.ReadMarkerAsync(_root, token)).Marker;
        Require(marker != null && marker.PendingBatches is [SessionStoreMigrationBatch.SessionPlacement] &&
                marker.StoreIdentity == proof.Binding.Identity && marker.MigrationId == proof.Binding.OrganizationId);
        await SessionContentMigrationImporter.CheckSourceAsync(_root, evidence.Fingerprint, token);
        var completed = marker!.WithBatchSwitched(SessionStoreMigrationBatch.SessionPlacement, proof.Fingerprint, DateTimeOffset.UtcNow);
        Require(proof.ExpectedRows.Count == 3 &&
                proof.ExpectedRows.ContainsKey(SessionStoreMigrationBatch.OrganizationState) &&
                proof.ExpectedRows.ContainsKey(SessionStoreMigrationBatch.ProjectCatalog) &&
                proof.ExpectedRows.ContainsKey(SessionStoreMigrationBatch.SessionPlacement));
        await SessionStoreMigration.VerifyMigratedDatabaseAsync(new SessionStoreDatabase(_root), completed, proof.ExpectedRows, token);
        await PublishBindingAsync(_root, evidence, token);
        await SessionStoreMigration.WriteMarkerAsync(_root, completed, token);
    }

    internal static async Task<MaintenanceEvidence> BindOrganizationAsync(
        string root, MaintenanceEvidence evidence, CancellationToken token)
    {
        var content = Resolve(root, "content-v2");
        const string name = ".organized.v1";
        using var lease = new Lease(root, token);
        var marker = ParseOrganization(await ReadMarkerBytesAsync(root, Organization, token));
        var bound = evidence with
        {
            Identity = marker.StoreIdentity, OrganizationId = marker.MigrationId,
            OrganizationDigest = OrganizationDigest(root, null, Names(root).Contains(Database + "-wal"))
        };
        Require(bound == await ReadAsync(content, token, name), SessionContentErrorCategory.IdentityOrOwnershipConflict);
        return bound;
    }

    private static string OrganizationDigest(string root, MigrationProbeReport? report, bool live)
    {
        using var pin = SessionMigrationReadHandles.Pin(root);
        var path = Resolve(root, Database);
        using var file = live ? null : SessionMigrationReadHandles.Read(path);
        using var db = SessionContentStoreEpoch.Open(path, SqliteOpenMode.ReadOnly, live);
        using var tx = db.BeginTransaction(deferred: true);
        var deleted = report?.Deleted ?? SessionContentDeletion.ReadTombstonedSessionIds(db, tx);
        return SessionContentMigrationReconciler.Organization(db, tx, deleted.Order(StringComparer.Ordinal).ToArray());
    }

    private async Task<FileStream> PinBaselineAsync(string content, CancellationToken token)
    {
        var marker = ParseContent(await ReadMarkerBytesAsync(_root, ContentFile, token));
        var file = SessionMigrationReadHandles.Read(Resolve(content, marker.ContentMigrationId + ".baseline"));
        try
        {
            var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
            using var db = SessionContentStoreEpoch.Open(Resolve(_root, Database), live: Names(_root).Contains(Database + "-wal"));
            Require(digest == SessionContentSchema.ReadMetaString(db, null, BaselineKey));
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private async Task SaveOrganizationAsync(string content, CancellationToken token)
    {
        using var lease = new Lease(_root, token);
        var marker = ParseContent(await ReadMarkerBytesAsync(_root, ContentFile, token));
        Require(marker.State == "Importing");
        using var db = OpenReadWriteStoreConnection(_root);
        await db.OpenAsync(token);
        var baseline = ReadOrganization(db, token);
        var pending = Guid.NewGuid().ToString("N") + ".pending";
        await BackupJson.WriteAsync(content, pending, baseline, MaintenanceJson.Default.DictionaryStringString, token);
        await MoveFileVerifiedByHandleAsync(Resolve(content, pending), Resolve(content, marker.ContentMigrationId + ".baseline"),
                                            null, null, true, token);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(baseline, MaintenanceJson.Default.DictionaryStringString);
        var expected = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var tx = SessionContentDatabase.BeginImmediateTransaction(db);
        SessionContentSchema.UpsertMeta(db, tx, BaselineKey, expected);
        tx.Commit();
    }

    private static Dictionary<string, string> ReadOrganization(SqliteConnection db, CancellationToken token)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT session_id, quote(p.position)||':'||quote(a.session_id)||':'||quote(o.position)||':'||quote(l.project_id)
            FROM session
            LEFT JOIN pinned_session p USING(session_id)
            LEFT JOIN archived_session a USING(session_id)
            LEFT JOIN session_order o USING(session_id)
            LEFT JOIN session_placement l USING(session_id)
            ORDER BY session_id
            """;
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            rows.Add(reader.GetString(0), reader.GetString(1));
        }
        foreach (var id in SessionContentDeletion.ReadTombstonedSessionIds(db)) rows[id] = "deleted";
        reader.Close();
        foreach (var table in SessionContentSchema.RequiredV2Tables.Skip(1))
        {
            command.CommandText = $"SELECT * FROM {table}";
            using var facts = command.ExecuteReader();
            while (facts.Read())
            {
                token.ThrowIfCancellationRequested();
                var key = facts.GetString(0);
                var id = IsId(key) ? key : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for (var i = 0; i < facts.FieldCount; i++)
                {
                    var bytes = facts.IsDBNull(i) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(facts.GetString(i));
                    hash.AppendData(BitConverter.GetBytes(facts.IsDBNull(i) ? -1 : bytes.Length));
                    hash.AppendData(bytes);
                }
                rows.Add(table + "/" + id, Convert.ToHexStringLower(hash.GetHashAndReset()));
            }
        }
        return rows;
    }

    private static async Task<MaintenanceDelta> ReadDeltaAsync(string snapshot, string content, CancellationToken token)
    {
        using var pin = SessionMigrationReadHandles.Pin(snapshot);
        using var file = SessionMigrationReadHandles.Read(Resolve(snapshot, Database));
        using var db = SessionContentStoreEpoch.Open(Resolve(snapshot, Database), SqliteOpenMode.ReadOnly);
        var count = ReadPostCutoverWriteCount(db, null);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT session_id, legacy_source_fingerprint IS NULL FROM session
            WHERE legacy_source_fingerprint IS NULL OR EXISTS
              (SELECT 1 FROM commit_batch b WHERE b.session_id=session.session_id AND b.legacy_batch_id IS NULL)
            ORDER BY session_id
            """;
        List<string> added = [], changed = [];
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                (reader.GetBoolean(1) ? added : changed).Add(reader.GetString(0));
            }
        var marker = ParseContent(await ReadMarkerBytesAsync(snapshot, ContentFile, token));
        using var baselinePin = SessionMigrationReadHandles.Read(Resolve(content, marker.ContentMigrationId + ".baseline"));
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(baselinePin, token));
        Require(digest == SessionContentSchema.ReadMetaString(db, null, BaselineKey));
        var baseline = await BackupJson.ReadAsync(content, marker.ContentMigrationId + ".baseline",
                                                  MaintenanceJson.Default.DictionaryStringString, token);
        var current = ReadOrganization(db, token);
        var organization = baseline.Keys.Union(current.Keys).Where(k => k.Contains('/'))
            .Where(k => baseline.GetValueOrDefault(k) != current.GetValueOrDefault(k))
            .Order(StringComparer.Ordinal)
            .Select(k => (baseline.ContainsKey(k) ? current.ContainsKey(k) ? "changed " : "deleted " : "added ") + k).ToArray();
        var deleted = new List<string>();
        foreach (var (id, value) in current)
        {
            if (id.Contains('/')) continue;
            if (value == "deleted")
            {
                if (baseline.GetValueOrDefault(id) != value) deleted.Add(id);
            }
            else if (baseline.TryGetValue(id, out var old) && value != old) changed.Add(id);
        }
        return new(count, SessionContentStoreEpoch.Read(db), added.Except(deleted).ToArray(),
                   changed.Except(deleted).Order(StringComparer.Ordinal).ToArray(), deleted.Order(StringComparer.Ordinal).ToArray(), organization);
    }
}
