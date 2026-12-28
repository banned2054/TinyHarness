using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupV2;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentStoreEpoch;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>保全现存库后仅向独立空目录发布，旧 WAL 和 SHM 留在原目录。</para>
///     <para>Preserves the current store and publishes only to a separate empty root, leaving old WAL and SHM in place.</para>
/// </summary>
internal static class SessionContentRestoreDrill
{
    internal static Task<long> RestoreIsolatedAsync(
        string backup, string target, BackupKind purpose, CancellationToken token, string? current = null,
        Action<string>? beforeDatabaseWrite = null, Action<string>? beforeSqliteWrite = null) =>
        GuardAsync(async () =>
        {
            backup = Root(backup);
            target = Root(target);
            if (current != null) current = Root(current);
            Separate(current == null ? [backup, target] : [backup, target, current]);
            using var pins = SessionMigrationReadHandles.PinForPublish(backup);
            using var lease = current == null ? null : new Lease(current, token);
            var manifest = await VerifyForPurpose(backup, purpose, token).ConfigureAwait(false);
            (uint Volume, ulong Index) identity = default;
            var epoch = await PublishAsync(target, async temp =>
            {
                var peak = PeakBytes(manifest.Files.Single(x => x.Type == "database").Length,
                                     manifest.Files.Where(x => x.Type != "database"), 0);
                Budget(temp, peak);
                long previous = 1;
                if (current != null)
                {
                    var name = $"pre-restore-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                    var preserved = Resolve(Path.GetDirectoryName(target)!, name);
                    Separate(current, backup, target, preserved);
                    var saved = await CreateLockedAsync(current, preserved, token, peak).ConfigureAwait(false);
                    Require(saved.StoreIdentity == manifest.StoreIdentity &&
                            saved.OrganizationMigrationId == manifest.OrganizationMigrationId &&
                            saved.ContentMigrationId == manifest.ContentMigrationId);
                    using var old = Open(Resolve(preserved, Database));
                    previous = Read(old);
                    using var candidate = Open(Resolve(backup, Database));
                    SessionContentDeletion.VerifyRestorePreservesTombstones(old, candidate);
                }

                var path = Resolve(temp, Database);
                using var pin = new SessionMigrationReadHandles();
                var mapped = new List<BackupEntry>();
                using (var archive = Open(Resolve(backup, Database)))
                {
                    foreach (var file in manifest.Files)
                    {
                        var name = SourcePath(file, archive);
                        var copied = await TransferAsync(backup, file.Path, file.Type, token, temp, name,
                                                         database: name == Database ? pin : null).ConfigureAwait(false);
                        Require(copied == file with { Path = name });
                        mapped.Add(copied);
                    }
                }
                ExactTree(temp, mapped, null, token);
                beforeDatabaseWrite?.Invoke(path);
                identity = pin.CheckDatabase(path);
                long next = 1;
                pin.WithSidecars(path, () =>
                {
                    using (var db = OpenRestored(path, pin, initialize: true, beforeSqliteWrite))
                        Inspect(db, token);
                    if (manifest.SchemaVersion == 3) next = Advance(path, pin, previous, token);
                });
                await CheckRestoredAsync(temp, next, token).ConfigureAwait(false);
                return next;
            }, token).ConfigureAwait(false);
            await CheckRestoredAsync(target, epoch, CancellationToken.None).ConfigureAwait(false);
            return epoch;

            async Task CheckRestoredAsync(string root, long expected, CancellationToken cancellation)
            {
                using var directory = SessionMigrationReadHandles.Pin(root);
                var path = Resolve(root, Database);
                directory.PinLive(path);
                Require(directory.CheckDatabase(path) == identity, Error.IdentityOrOwnershipConflict);
                var actual = await SessionLegacyRootSnapshot.CaptureAsync(root, cancellation).ConfigureAwait(false);
                directory.WithSidecars(path, () =>
                {
                    using var db = OpenRestored(path, directory);
                    Inspect(db, cancellation);
                    Require(Read(db) == expected);
                });
                directory.CheckDatabase(path);
                using (var db = Open(path))
                {
                    var restored = await DescribeAsync(root, db, Inspect(db, cancellation), actual, true, cancellation)
                                         .ConfigureAwait(false);
                    Require(Read(db) == expected && restored.BackupKind == manifest.BackupKind &&
                            restored.StoreIdentity == manifest.StoreIdentity && restored.Files.SequenceEqual(manifest.Files.Skip(1)));
                }
                directory.CheckDatabase(path);
            }
        });
}
