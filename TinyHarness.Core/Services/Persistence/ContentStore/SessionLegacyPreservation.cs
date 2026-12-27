using System.Security.Cryptography;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>独立保全旧正文、图片目录和组织证据，不携带活动数据库。</para>
///     <para>Preserves legacy logs, image directories and organization evidence without the live database.</para>
/// </summary>
internal static class SessionLegacyPreservation
{
    internal static Task<LegacyManifest> CreateAsync(string source, string target, CancellationToken token) =>
        GuardAsync(async () =>
        {
            source = Root(source);
            target = Root(target);
            Separate(source, target);
            using var lease = new Lease(source, token);
            var names = Names(source);
            var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);
            Require(!names.Contains(ContentFile) && !names.Contains(BackupJson.LegacyName));
            var organization = names.Contains(Organization);
            Require(organization == names.Contains(Database));
            if (organization)
            {
                using var db = SessionContentStoreEpoch.Open(Resolve(source, Database), live: names.Contains(Database + "-wal"));
                var evidence = SessionContentBackupV2.Inspect(db, token);
                await using var marker = SessionMigrationReadHandles.Read(Resolve(source, Organization));
                var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(marker, token).ConfigureAwait(false);
                Require(SessionContentAuthority.Evaluate(ParseOrganization(bytes), null, evidence, snapshot).State == MigrationState.S2);
            }

            return await PublishAsync(target, async temp =>
            {
                var plan = await CollectAsync(source, snapshot, organization, token).ConfigureAwait(false);
                var estimate = new LegacyManifest(1, organization ? "S2" : "S1", snapshot.Fingerprint(), plan);
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(estimate, BackupJson.Default.LegacyManifest);
                Budget(temp, PeakBytes(0, plan, bytes.LongLength));
                var entries = await CollectAsync(source, snapshot, organization, token, temp).ConfigureAwait(false);
                Require(entries.SequenceEqual(plan));
                var latest = await SessionLegacyRootSnapshot.CaptureAsync(source, token).ConfigureAwait(false);
                Require(names.SetEquals(Names(source)) && snapshot.Compare(latest).IsEmpty);
                Require(Enumerable.SequenceEqual(entries, await CollectAsync(source, latest, organization, token).ConfigureAwait(false)));
                var manifest = new LegacyManifest(1, organization ? "S2" : "S1", snapshot.Fingerprint(), entries);
                await BackupJson.WriteAsync(temp, BackupJson.LegacyName, manifest, BackupJson.Default.LegacyManifest, token)
                                .ConfigureAwait(false);
                return await CheckAsync(temp, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        });

    internal static Task<LegacyManifest> VerifyAsync(string backup, CancellationToken token) =>
        GuardAsync(() => CheckAsync(Root(backup), token));

    private static async Task<LegacyManifest> CheckAsync(string root, CancellationToken token)
    {
        using var pins = SessionMigrationReadHandles.Pin(root);
        var manifest = await BackupJson.ReadAsync(root, BackupJson.LegacyName, BackupJson.Default.LegacyManifest, token)
                                       .ConfigureAwait(false);
        Require(manifest.Version == 1 && manifest.State is "S1" or "S2");
        ExactTree(root, manifest.Files, BackupJson.LegacyName, token);
        var all = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        var snapshot = new SessionLegacyRootSnapshot(all.LegacyFileFingerprints.Remove(BackupJson.LegacyName));
        Require(snapshot.Fingerprint() == manifest.SourceFingerprint);
        var files = await CollectAsync(root, snapshot, manifest.State == "S2", token).ConfigureAwait(false);
        Require(files.SequenceEqual(manifest.Files));
        return manifest;
    }

    internal static Task<LegacyManifest> RestoreIsolatedAsync(string backup, string target, CancellationToken token) =>
        GuardAsync(async () =>
        {
            backup = Root(backup);
            target = Root(target);
            Separate(backup, target);
            using var pins = SessionMigrationReadHandles.PinForPublish(backup);
            var manifest = await CheckAsync(backup, token).ConfigureAwait(false);
            return await PublishAsync(target, async temp =>
            {
                Budget(temp, PeakBytes(0, manifest.Files, 0));
                foreach (var entry in manifest.Files)
                {
                    if (entry.Type == "directory")
                        SessionMigrationReadHandles.EnsureDirectory(temp, Resolve(temp, entry.Path)).Dispose();
                    else Require(await TransferAsync(backup, entry.Path, entry.Type, token, temp).ConfigureAwait(false) == entry);
                }
                ExactTree(temp, manifest.Files, null, token);
                var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(temp, token).ConfigureAwait(false);
                Require(snapshot.Fingerprint() == manifest.SourceFingerprint);
                Require(Enumerable.SequenceEqual(manifest.Files, await CollectAsync(temp, snapshot, manifest.State == "S2", token)
                                                            .ConfigureAwait(false)));
                return manifest;
            }, token).ConfigureAwait(false);
        });

    private static async Task<BackupEntry[]> CollectAsync(
        string root, SessionLegacyRootSnapshot snapshot, bool organization, CancellationToken token, string? target = null)
    {
        var files = new List<BackupEntry>();
        foreach (var (path, digest) in snapshot.LegacyFileFingerprints.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (digest == "directory")
            {
                if (target != null) SessionMigrationReadHandles.EnsureDirectory(target, Resolve(target, path[..^1])).Dispose();
                files.Add(new(path[..^1], "directory", 0, Convert.ToHexStringLower(SHA256.HashData([]))));
                continue;
            }
            var type = path.Contains(".images/", StringComparison.OrdinalIgnoreCase) ? "image" :
                       path.EndsWith(SessionStoreWriter.LogFileSuffix, StringComparison.OrdinalIgnoreCase) ? "log" : "organization";
            var file = await TransferAsync(root, path, type, token, target).ConfigureAwait(false);
            Require(file.Sha256 == digest);
            files.Add(file);
        }
        if (organization)
        {
            await using var marker = SessionMigrationReadHandles.Read(Resolve(root, Organization));
            var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(marker, token).ConfigureAwait(false);
            Require(ParseOrganization(bytes).Schema != V2);
            files.Add(await TransferAsync(root, Organization, "marker", token, target).ConfigureAwait(false));
        }
        return files.ToArray();
    }
}
