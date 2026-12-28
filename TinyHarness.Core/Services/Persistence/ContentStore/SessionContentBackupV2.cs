using Microsoft.Data.Sqlite;
using System.Text.Json;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentStoreEpoch;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>仅供可信隔离演练，完整保留原文和 opaque 数据。</para>
///     <para>Preserves raw and opaque data for trusted isolated drills only.</para>
/// </summary>
internal static class SessionContentBackupV2
{
    private const string BackupSnapshotKindKey = "backup_snapshot_kind";
    private const string BackupObservedLegacyFpKey = "backup_observed_legacy_fingerprint";

    internal static Task<SessionContentBackupManifest> CreateAsync(
        string source, string target, CancellationToken token, Action<string>? beforeDatabaseCreate = null,
        Action<string>? beforeSqliteWrite = null) =>
        GuardAsync(async () =>
        {
            source = Root(source);
            target = Root(target);
            Separate(source, target);
            var isDriftedS8 = await IsLikelyDriftedS8Async(source, token).ConfigureAwait(false);
            using var lease = new Lease(source, token, allowMissingLegacyLocksForReadOnlyS8: isDriftedS8);
            return await CreateLockedAsync(source, target, token, 0, beforeDatabaseCreate, beforeSqliteWrite,
                                           requireDriftedS8: isDriftedS8).ConfigureAwait(false);
        });

    private static async Task<bool> IsLikelyDriftedS8Async(string source, CancellationToken token)
    {
        try
        {
            using var pins = SessionMigrationReadHandles.Pin(source);
            var names = Names(source);
            if (!names.Contains(Database) || !names.Contains(Organization) || !names.Contains(ContentFile))
                return false;
            var hasWal = names.Contains(Database + "-wal");
            if (hasWal != names.Contains(Database + "-shm")) return false;
            var org = ParseOrganization(await SessionContentCutover.ReadMarkerBytesAsync(source, Organization, token).ConfigureAwait(false));
            var content = ParseContent(await SessionContentCutover.ReadMarkerBytesAsync(source, ContentFile, token).ConfigureAwait(false));
            var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);
            using var db = Open(Resolve(source, Database), SqliteOpenMode.ReadOnly, live: hasWal);
            var evidence = Inspect(db, token);
            return SessionContentAuthority.Evaluate(org, content, evidence, snapshot).State == MigrationState.S8;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or
                                   SessionContentStoreException or Exceptions.SessionStoreDatabaseException)
        {
            return false;
        }
    }

    internal static Task<SessionContentBackupManifest> CreateLockedAsync(
        string source, string target, CancellationToken token, long reserved = 0, Action<string>? beforeDatabaseCreate = null,
        Action<string>? beforeSqliteWrite = null, bool requireDriftedS8 = false) =>
        PublishAsync(target, async temp =>
        {
            var names = Names(source);
            Require(names.Contains(Database) && names.Contains(Organization));
            var legacy = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);
            var path = Resolve(source, Database);
            var wal = names.Contains(Database + "-wal");
            Budget(temp, checked(new FileInfo(path).Length + (wal ? new FileInfo(path + "-wal").Length : 0) + 65536));
            using var db = Open(path, live: wal);
            using var version = db.CreateCommand();
            version.CommandText = "PRAGMA data_version";
            var before = version.ExecuteScalar();
            var evidence = Inspect(db, token);
            var expected = await DescribeAsync(source, db, evidence, legacy, true, token).ConfigureAwait(false);
            // 仅在确实仍处于 S8 时才允许缺失外部重建日志锁的只读保全路径。
            if (requireDriftedS8)
                Require(expected.BackupKind == BackupKind.DriftedReadOnlySnapshot.ToString(), Error.InconsistentMigrationState);
            using var size = db.CreateCommand();
            size.CommandText = "SELECT page_count * page_size FROM pragma_page_count, pragma_page_size";
            var databaseBytes = (long)size.ExecuteScalar()!;
            var metadata = JsonSerializer.SerializeToUtf8Bytes(expected, BackupJson.Default.SessionContentBackupManifest);
            Budget(temp, checked(PeakBytes(databaseBytes, expected.Files, metadata.LongLength + 512) + reserved));
            token.ThrowIfCancellationRequested();
            var destination = Resolve(temp, Database);
            using var pin = new SessionMigrationReadHandles();
            beforeDatabaseCreate?.Invoke(destination);
            pin.CreateDatabase(destination).Dispose();
            pin.CheckDatabase(destination);
            pin.WithSidecars(destination, () =>
            {
                using var copy = Open(destination, SqliteOpenMode.ReadWrite);
                pin.CheckDatabase(destination, requireReservation: true);
                beforeSqliteWrite?.Invoke(destination);
                using var command = copy.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=TRUNCATE";
                Require(command.ExecuteScalar() as string == "truncate");
                db.BackupDatabase(copy);
                // S8 漂移标记直接持久化到备份库副本内，防止仅通过篡改清单将 S8 升级为 S7 权威备份。
                if (expected.BackupKind == BackupKind.DriftedReadOnlySnapshot.ToString())
                {
                    using var tx = copy.BeginTransaction();
                    SessionContentSchema.UpsertMeta(copy, tx, BackupSnapshotKindKey, BackupKind.DriftedReadOnlySnapshot.ToString());
                    SessionContentSchema.UpsertMeta(copy, tx, BackupObservedLegacyFpKey, legacy.Fingerprint());
                    tx.Commit();
                }
            });
            pin.CheckDatabase(destination);

            foreach (var file in expected.Files)
            {
                var original = SourcePath(file, db);
                Require(await TransferAsync(source, original, file.Type, token, temp, file.Path).ConfigureAwait(false) == file);
            }
            var manifest = await DescribeCopyAsync(temp, legacy, token).ConfigureAwait(false);
            Require(manifest.Files.Skip(1).SequenceEqual(expected.Files) && manifest.BackupKind == expected.BackupKind &&
                    manifest.StoreIdentity == expected.StoreIdentity && manifest.SchemaVersion == expected.SchemaVersion);
            var latest = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);
            var after = await DescribeAsync(source, db, evidence, latest, true, token).ConfigureAwait(false);
            Require(expected.Files.SequenceEqual(after.Files) && legacy.Compare(latest).IsEmpty &&
                    names.SetEquals(Names(source)) && Equals(before, version.ExecuteScalar()));
            await BackupJson.WriteAsync(temp, BackupJson.Name, manifest, BackupJson.Default.SessionContentBackupManifest, token)
                            .ConfigureAwait(false);
            return await CheckAsync(temp, Enum.Parse<BackupKind>(manifest.BackupKind), token).ConfigureAwait(false);
        }, token);

    internal static Task<SessionContentBackupManifest> VerifyForPurpose(string backup, BackupKind purpose, CancellationToken token) =>
        GuardAsync(() => CheckAsync(Root(backup), purpose, token));

    internal static Task<SessionContentBackupManifest> VerifyForRestore(string backup, CancellationToken token) =>
        VerifyForPurpose(backup, BackupKind.AuthoritativeRestorable, token);

    private static async Task<SessionContentBackupManifest> CheckAsync(string root, BackupKind purpose, CancellationToken token)
    {
        using var pins = SessionMigrationReadHandles.Pin(root);
        var manifest = await BackupJson.ReadAsync(root, BackupJson.Name, BackupJson.Default.SessionContentBackupManifest, token)
                                       .ConfigureAwait(false);
        Require(manifest.Schema == BackupJson.Schema && manifest.BackupKind == purpose.ToString());
        manifest.Legacy.Validate();
        ExactTree(root, manifest.Files, BackupJson.Name, token);
        var actual = await DescribeCopyAsync(root, manifest.Legacy, token).ConfigureAwait(false);
        Require(actual with { Files = manifest.Files } == manifest && actual.Files.SequenceEqual(manifest.Files));
        return actual;
    }

    internal static async Task<SessionContentBackupManifest> DescribeCopyAsync(
        string root, SessionLegacyRootSnapshot legacy, CancellationToken token)
    {
        var path = Resolve(root, Database);
        await using var pin = SessionMigrationReadHandles.Read(path);
        using var db = Open(path);
        return await DescribeAsync(root, db, Inspect(db, token), legacy, false, token).ConfigureAwait(false);
    }

    internal static async Task<SessionContentBackupManifest> DescribeAsync(
        string root, SqliteConnection db, MigrationDatabase evidence, SessionLegacyRootSnapshot legacy,
        bool source, CancellationToken token)
    {
        var files = new List<BackupEntry>();
        if (!source) files.Add(await TransferAsync(root, Database, "database", token).ConfigureAwait(false));
        var organization = ParseOrganization(await MarkerAsync(Organization).ConfigureAwait(false));
        var content = Names(root).Contains(ContentFile)
            ? ParseContent(await MarkerAsync(ContentFile).ConfigureAwait(false)) : null;
        var state = SessionContentAuthority.Evaluate(organization, content, evidence, legacy).State;
        var persistedKind = SessionContentSchema.ReadMetaString(db, null, BackupSnapshotKindKey);
        var persistedObservedFp = SessionContentSchema.ReadMetaString(db, null, BackupObservedLegacyFpKey);
        var kind = state switch
        {
            MigrationState.S2 => BackupKind.OrganizationOnly,
            MigrationState.S3 or MigrationState.S4 or MigrationState.S5 => BackupKind.FaultPreservationSnapshot,
            MigrationState.S7 => BackupKind.AuthoritativeRestorable,
            MigrationState.S8 => BackupKind.DriftedReadOnlySnapshot,
            _ => throw new SessionContentStoreException(Error.InconsistentMigrationState, "Ineligible backup state.")
        };
        if (!source)
        {
            // S8 分类必须同时满足 Evaluate 返回 S8 且两个持久化证据键完整匹配；非 S8 严禁残留任何漂移证据键。
            if (kind == BackupKind.DriftedReadOnlySnapshot)
            {
                Require(persistedKind == BackupKind.DriftedReadOnlySnapshot.ToString() &&
                        persistedObservedFp == legacy.Fingerprint(), Error.InconsistentMigrationState);
            }
            else
            {
                Require(persistedKind == null && persistedObservedFp == null, Error.InconsistentMigrationState);
                if (kind == BackupKind.AuthoritativeRestorable)
                    Require(content?.LegacyRootSnapshot != null && legacy.Compare(content.LegacyRootSnapshot).IsEmpty,
                            Error.InconsistentMigrationState);
            }
        }
        if (evidence.Version == 3)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT session_id, attachment_id, relative_path, byte_length, sha256, state
                FROM session_attachment WHERE state <> 'deleted' ORDER BY session_id, attachment_id
                """;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var sid = reader.GetString(0);
                var aid = reader.GetString(1);
                Require(IsId(sid) && IsId(aid) && reader.GetString(5) == "active" && kind != BackupKind.OrganizationOnly,
                        Error.AttachmentMissingOrDamaged);
                var name = $"attachments/{sid}/{aid}.original";
                var original = Canonical(reader.GetString(2), sid, aid, name);
                var file = await TransferAsync(root, source ? original : name, "attachment", token, destinationName: name)
                                 .ConfigureAwait(false);
                Require(file.Length == reader.GetInt64(3) && file.Sha256 == reader.GetString(4), Error.AttachmentMissingOrDamaged);
                files.Add(file);
            }
        }
        // S7 权威备份同时保全 LegacyRootSnapshot 记录的剩余旧根文件，确保隔离恢复后仍重判为 S7。
        if (kind == BackupKind.AuthoritativeRestorable && content?.LegacyRootSnapshot is { } remainingLegacy)
        {
            foreach (var (relKey, expectedSha) in remainingLegacy.LegacyFileFingerprints.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                if (expectedSha == "directory") continue;
                var backupName = "legacy-root/" + relKey;
                var entry = await TransferAsync(root, source ? relKey : backupName, "legacy", token,
                                                destinationName: backupName).ConfigureAwait(false);
                Require(entry.Sha256 == expectedSha, Error.IdentityOrOwnershipConflict);
                files.Add(entry);
            }
        }
        return new(BackupJson.Schema, kind.ToString(), evidence.StoreIdentity, evidence.MigrationId,
                   content?.ContentMigrationId, evidence.Version, legacy, files.ToArray());

        async Task<byte[]> MarkerAsync(string name)
        {
            await using var marker = SessionMigrationReadHandles.Read(Resolve(root, name));
            var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(marker, token).ConfigureAwait(false);
            files.Add(await TransferAsync(root, name, "marker", token).ConfigureAwait(false));
            return bytes;
        }
    }

    private static string Canonical(string value, string sid, string aid, string name)
    {
        var path = value.Replace('\\', '/');
        Require(path == name || path == SessionContentAttachmentStore.GetCanonicalRelativePath(sid, aid).Replace('\\', '/'));
        return path;
    }

    internal static string SourcePath(BackupEntry entry, SqliteConnection db)
    {
        if (entry.Type == "legacy")
        {
            const string prefix = "legacy-root/";
            Require(entry.Path.StartsWith(prefix, StringComparison.Ordinal) && entry.Path.Length > prefix.Length,
                    Error.DataCorruption);
            return entry.Path[prefix.Length..];
        }
        if (entry.Type != "attachment") return entry.Path;
        var parts = entry.Path.Split('/');
        var sid = parts[1];
        var aid = Path.GetFileNameWithoutExtension(parts[2]);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT relative_path FROM session_attachment WHERE session_id=$sid AND attachment_id=$aid";
        command.Parameters.AddWithValue("$sid", sid);
        command.Parameters.AddWithValue("$aid", aid);
        return Canonical((string)command.ExecuteScalar()!, sid, aid, entry.Path);
    }

    internal static MigrationDatabase Inspect(SqliteConnection db, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? Meta(string key) => SessionContentSchema.ReadMetaString(db, null, key);
        var version = Meta("schema_version");
        Require(version is "2" or "3", Error.UnsupportedVersion);
        var (identity, state) = version == "2"
            ? (SessionContentSchema.VerifyV2UpgradePreconditions(db, null), "None")
            : SessionContentSchema.VerifyV3Structure(db, null, requireNormalIsolatedCutoverNone: false);
        Read(db);
        var migration = Meta("migration_id");
        Require(IsId(migration));
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        Require(command.ExecuteScalar() as string == "ok");
        command.CommandText = "PRAGMA foreign_key_check";
        Require(command.ExecuteScalar() == null);
        command.CommandText = "SELECT 1 FROM session_tombstone WHERE state <> 'deleted' LIMIT 1";
        Require(command.ExecuteScalar() == null, Error.InconsistentMigrationState);
        command.CommandText = """
            SELECT key,value FROM store_meta WHERE key GLOB 'content_migration_*'
                OR key GLOB 'content_cutover_*' OR key='post_cutover_write_count'
            """;
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var key = reader.GetString(0);
                var value = reader.GetString(1);
                if (key is "content_cutover_state" or "content_migration_id" or "content_migration_v1.source") continue;
                if (key == "post_cutover_write_count") Require(state == "Completed" && ulong.TryParse(value, out _));
                else Require(key.Split('.') is ["content_migration_v1", "progress" or "mapping", var id] &&
                             IsId(id) && !string.IsNullOrWhiteSpace(value));
            }
        }
        return new(version == "2" ? 2 : 3, identity, migration!, state, Meta("content_migration_id"),
                   Meta("content_migration_v1.source"));
    }
}
