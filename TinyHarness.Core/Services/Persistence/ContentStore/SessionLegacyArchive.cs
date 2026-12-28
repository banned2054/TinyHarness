using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>将旧日志与旧图片目录归档至隔离目录，支持中断续作并严格逐项核验身份、摘要与位置。</para>
///     <para>Archives legacy logs and image directories into an isolated archive with resumable, verified per-item moves.</para>
/// </summary>
internal static class SessionLegacyArchive
{
    internal const string ArchiveDirectoryName = ".legacy-jsonl-archive";
    internal const string ImagesSubdirectoryName = "images";
    internal const string ManifestFileName = "archive-manifest.json";
    private const int CurrentVersion = 1;

    internal static string ArchiveRootFor(string storeRoot, string contentMigrationId)
    {
        Require(IsId(contentMigrationId));
        return Resolve(storeRoot, $"{ArchiveDirectoryName}/{contentMigrationId}");
    }

    internal static bool ManifestExists(string storeRoot, string contentMigrationId) =>
        File.Exists(Resolve(ArchiveRootFor(storeRoot, contentMigrationId), ManifestFileName));

    /// <summary>
    ///     <para>在 S5 下按持久化清单逐项归档旧日志与旧图片；冲突即停，成功后复核预期剩余旧根。</para>
    ///     <para>Archives legacy logs and images under S5 using a durable manifest; stops on conflicts and verifies the remaining root.</para>
    /// </summary>
    internal static async Task<SessionLegacyRootSnapshot> ArchiveAsync(
        string storeRoot, ContentAuthorityMarker content, OrganizationMarker org,
        string originalSourceFingerprint, SessionLegacyRootSnapshot originalSnapshot,
        CancellationToken token, Action<string>? cut = null)
    {
        var root = Root(storeRoot);
        Require(IsId(content.ContentMigrationId) && IsId(org.MigrationId) && IsId(org.StoreIdentity));
        var archiveRoot = ArchiveRootFor(root, content.ContentMigrationId);
        var manifestPath = Resolve(archiveRoot, ManifestFileName);

        SessionLegacyArchiveManifest manifest;
        if (File.Exists(manifestPath))
        {
            manifest = await ReadManifestAsync(root, content.ContentMigrationId, token).ConfigureAwait(false);
            VerifyManifestIdentity(manifest, content.ContentMigrationId, org.MigrationId,
                                   org.StoreIdentity, originalSourceFingerprint);
        }
        else
        {
            Require(originalSnapshot.Fingerprint() == originalSourceFingerprint, Error.IdentityOrOwnershipConflict);
            manifest = await BuildManifestAsync(root, content, org, originalSourceFingerprint, originalSnapshot, token)
                           .ConfigureAwait(false);
            using var dirPins = SessionMigrationReadHandles.EnsureDirectoryForPublish(root, archiveRoot);
            await WriteManifestAtomicAsync(manifestPath, manifest, token).ConfigureAwait(false);
            cut?.Invoke("archive-manifest");
        }

        // 先确保所有归档目标目录存在。
        foreach (var dir in manifest.Entries.Where(e => e.IsDirectory).OrderBy(e => e.ArchiveRelativePath.Length))
        {
            token.ThrowIfCancellationRequested();
            var targetDir = Resolve(archiveRoot, dir.ArchiveRelativePath);
            using var _ = SessionMigrationReadHandles.EnsureDirectoryForPublish(root, targetDir);
        }

        // 逐文件归档并支持中断续作；双方并存视为冲突立即停止。
        foreach (var entry in manifest.Entries.Where(e => !e.IsDirectory))
        {
            token.ThrowIfCancellationRequested();
            var sourcePath = Resolve(root, entry.SourceRelativePath);
            var targetPath = Resolve(archiveRoot, entry.ArchiveRelativePath);
            var sourceExists = File.Exists(sourcePath);
            var targetExists = File.Exists(targetPath);

            if (sourceExists && targetExists)
                throw new SessionContentStoreException(
                    Error.IdentityOrOwnershipConflict,
                    $"Archive conflict: both source '{entry.SourceRelativePath}' and archive '{entry.ArchiveRelativePath}' exist.");

            if (!sourceExists && !targetExists)
                throw new SessionContentStoreException(
                    Error.DataCorruption,
                    $"Archive entry missing from both source and archive: '{entry.SourceRelativePath}'.");

            if (sourceExists)
            {
                using var targetPins = SessionMigrationReadHandles.EnsureDirectoryForPublish(
                    root, Path.GetDirectoryName(targetPath)!);
                using var sourcePins = SessionMigrationReadHandles.PinForPublish(Path.GetDirectoryName(sourcePath)!);
                await MoveFileVerifiedByHandleAsync(
                    sourcePath, targetPath, entry.Sha256, entry.ByteLength, replaceIfExists: false, token,
                    beforeMove: () => cut?.Invoke($"archive-before:{entry.SourceRelativePath}"))
                    .ConfigureAwait(false);
                await VerifyFileAsync(targetPath, entry, token).ConfigureAwait(false);
                cut?.Invoke($"archive-after:{entry.SourceRelativePath}");
            }
            else
            {
                await VerifyFileAsync(targetPath, entry, token).ConfigureAwait(false);
            }
        }

        // 仅在固定父目录句柄并确认旧图片目录完全为空后按句柄移除，避免吞没并发新增或重解析替换。
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Handle-pinned archive directory removal requires Windows.");
        foreach (var dir in manifest.Entries.Where(e => e.IsDirectory).OrderByDescending(e => e.SourceRelativePath.Length))
        {
            token.ThrowIfCancellationRequested();
            var sourceDir = Resolve(root, dir.SourceRelativePath);
            if (!Directory.Exists(sourceDir)) continue;
            using var parentPins = SessionMigrationReadHandles.PinForPublish(Path.GetDirectoryName(sourceDir)!);
            SessionMigrationReadHandles.DeleteEmptyDirectoryByHandle(
                parentPins.DirectoryHandle, Path.GetFileName(sourceDir), sourceDir);
        }

        await VerifyAsync(root, content.ContentMigrationId, token,
                          org.StoreIdentity, org.MigrationId, originalSourceFingerprint).ConfigureAwait(false);

        var remaining = await SessionLegacyRootSnapshot.CaptureAsync(root, token).ConfigureAwait(false);
        if (!manifest.ExpectedRemainingSnapshot.Compare(remaining).IsEmpty)
            throw new SessionContentStoreException(
                Error.IdentityOrOwnershipConflict,
                "Legacy root contains unexpected files after archiving.");

        return manifest.ExpectedRemainingSnapshot;
    }

    /// <summary>
    ///     <para>核验归档清单及全部归档项的身份、摘要、位置和无额外篡改文件。</para>
    ///     <para>Verifies the archive manifest, every item's identity, digest, location, and absence of extra entries.</para>
    /// </summary>
    internal static async Task<SessionLegacyArchiveManifest> VerifyAsync(
        string storeRoot, string contentMigrationId, CancellationToken token,
        string? expectedStoreIdentity = null, string? expectedOrgMigrationId = null,
        string? expectedSourceFingerprint = null)
    {
        var root = Root(storeRoot);
        var archiveRoot = ArchiveRootFor(root, contentMigrationId);
        var manifest = await ReadManifestAsync(root, contentMigrationId, token).ConfigureAwait(false);
        VerifyManifestIdentity(manifest, contentMigrationId, expectedOrgMigrationId,
                               expectedStoreIdentity, expectedSourceFingerprint);

        var expectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ManifestFileName };
        foreach (var entry in manifest.Entries)
        {
            token.ThrowIfCancellationRequested();
            var archivePath = Resolve(archiveRoot, entry.ArchiveRelativePath);
            var sourcePath = Resolve(root, entry.SourceRelativePath);
            expectedPaths.Add(entry.ArchiveRelativePath + (entry.IsDirectory ? "/" : ""));
            for (var i = entry.ArchiveRelativePath.IndexOf('/'); i >= 0; i = entry.ArchiveRelativePath.IndexOf('/', i + 1))
                expectedPaths.Add(entry.ArchiveRelativePath[..(i + 1)]);

            if (entry.IsDirectory)
            {
                Require(Directory.Exists(archivePath), Error.DataCorruption);
                SessionLegacyRootSnapshot.CheckPath(archivePath);
                Require(!Directory.Exists(sourcePath), Error.IdentityOrOwnershipConflict);
            }
            else
            {
                Require(File.Exists(archivePath), Error.DataCorruption);
                await VerifyFileAsync(archivePath, entry, token).ConfigureAwait(false);
                Require(!File.Exists(sourcePath), Error.IdentityOrOwnershipConflict);
            }
        }

        // 核对归档目录树未混入未登记的额外条目。
        var stack = new Stack<string>();
        stack.Push(archiveRoot);
        while (stack.TryPop(out var current))
        {
            using var pins = SessionMigrationReadHandles.Pin(current);
            foreach (var path in Directory.EnumerateFileSystemEntries(current))
            {
                token.ThrowIfCancellationRequested();
                SessionLegacyRootSnapshot.CheckPath(path);
                var isDir = File.GetAttributes(path).HasFlag(FileAttributes.Directory);
                var rel = Path.GetRelativePath(archiveRoot, path).Replace('\\', '/') + (isDir ? "/" : "");
                if (!expectedPaths.Remove(rel))
                    throw new SessionContentStoreException(
                        Error.IdentityOrOwnershipConflict,
                        $"Unexpected entry '{rel}' found in legacy archive.");
                if (isDir) stack.Push(path);
            }
        }

        Require(expectedPaths.Count == 0, Error.DataCorruption);
        return manifest;
    }

    internal static async Task<SessionLegacyArchiveManifest> ReadManifestAsync(
        string storeRoot, string contentMigrationId, CancellationToken token)
    {
        var root = Root(storeRoot);
        var archiveRoot = ArchiveRootFor(root, contentMigrationId);
        var manifestPath = Resolve(archiveRoot, ManifestFileName);
        if (!Directory.Exists(archiveRoot) || !File.Exists(manifestPath))
            throw new SessionContentStoreException(Error.DataCorruption, "Missing legacy archive manifest.");

        using var pins = SessionMigrationReadHandles.Pin(archiveRoot);
        SessionLegacyRootSnapshot.CheckPath(manifestPath);
        await using var stream = SessionMigrationReadHandles.Read(manifestPath);
        var bytes = await SessionContentMigrationProbe.ReadBoundedAsync(stream, token).ConfigureAwait(false);
        try
        {
            var manifest = JsonSerializer.Deserialize(bytes, SessionContentMigrationJsonContext.Default.SessionLegacyArchiveManifest)
                        ?? throw new SessionContentStoreException(Error.DataCorruption, "Empty legacy archive manifest.");
            ValidateManifest(manifest);
            return manifest;
        }
        catch (JsonException ex)
        {
            throw new SessionContentStoreException(Error.DataCorruption, "Corrupted legacy archive manifest.", ex);
        }
    }

    /// <summary>
    ///     <para>核验 S5 断点续作时的当前旧根仅包含未归档源项与预期剩余旧根项。</para>
    ///     <para>Verifies during S5 resume that the current legacy root holds only unarchived manifest items and expected remaining files.</para>
    /// </summary>
    internal static void ValidateCurrentRootMatchesManifest(
        SessionLegacyArchiveManifest manifest, SessionLegacyRootSnapshot current)
    {
        var allowed = new Dictionary<string, string>(manifest.ExpectedRemainingSnapshot.LegacyFileFingerprints,
                                                     StringComparer.Ordinal);
        foreach (var entry in manifest.Entries)
        {
            if (entry.IsDirectory)
                allowed[entry.SourceRelativePath + "/"] = "directory";
            else
                allowed[entry.SourceRelativePath] = entry.Sha256;
        }

        foreach (var (key, digest) in current.LegacyFileFingerprints)
        {
            if (!allowed.TryGetValue(key, out var expected) || expected != digest)
                throw new SessionContentStoreException(
                    Error.IdentityOrOwnershipConflict,
                    $"Unexpected or modified legacy root entry '{key}' during S5 archive resume.");
        }

        foreach (var (key, expected) in manifest.ExpectedRemainingSnapshot.LegacyFileFingerprints)
        {
            if (current.LegacyFileFingerprints.GetValueOrDefault(key) != expected)
                throw new SessionContentStoreException(
                    Error.IdentityOrOwnershipConflict,
                    $"Expected remaining legacy entry '{key}' changed during S5 archive resume.");
        }
    }

    private static async Task<SessionLegacyArchiveManifest> BuildManifestAsync(
        string root, ContentAuthorityMarker content, OrganizationMarker org,
        string originalSourceFingerprint, SessionLegacyRootSnapshot originalSnapshot, CancellationToken token)
    {
        var entries = new List<SessionLegacyArchiveEntry>();
        var remaining = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var emptyDirSha = Convert.ToHexStringLower(SHA256.HashData([]));

        foreach (var (key, digest) in originalSnapshot.LegacyFileFingerprints.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (digest == "directory")
            {
                var relDir = key[..^1];
                entries.Add(new(relDir, $"{ImagesSubdirectoryName}/{relDir}", true, 0, emptyDirSha));
                continue;
            }

            if (key.EndsWith(SessionStoreWriter.LogFileSuffix, StringComparison.OrdinalIgnoreCase) &&
                !key.Contains('/'))
            {
                var path = Resolve(root, key);
                var length = await MeasureVerifiedFileAsync(path, digest, token).ConfigureAwait(false);
                entries.Add(new(key, key, false, length, digest));
                continue;
            }

            if (key.Contains(".images/", StringComparison.OrdinalIgnoreCase))
            {
                var path = Resolve(root, key);
                var length = await MeasureVerifiedFileAsync(path, digest, token).ConfigureAwait(false);
                entries.Add(new(key, $"{ImagesSubdirectoryName}/{key}", false, length, digest));
                continue;
            }

            remaining.Add(key, digest);
        }

        var remainingSnapshot = new SessionLegacyRootSnapshot(remaining.ToImmutable());
        remainingSnapshot.Validate();
        var manifest = new SessionLegacyArchiveManifest(
            CurrentVersion, content.ContentMigrationId, org.MigrationId, org.StoreIdentity,
            originalSourceFingerprint, entries.ToArray(), remainingSnapshot);
        ValidateManifest(manifest);
        return manifest;
    }

    private static async Task WriteManifestAtomicAsync(
        string manifestPath, SessionLegacyArchiveManifest manifest, CancellationToken token)
    {
        var temp = manifestPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = NewFile(temp))
            {
                await JsonSerializer.SerializeAsync(stream, manifest,
                    SessionContentMigrationJsonContext.Default.SessionLegacyArchiveManifest, token)
                    .ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            SessionLegacyRootSnapshot.CheckPath(temp);
            File.Move(temp, manifestPath, overwrite: false);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch { /* 保留原始错误。 */ }
            throw;
        }
    }

    private static async Task<long> MeasureVerifiedFileAsync(string path, string expectedSha, CancellationToken token)
    {
        SessionLegacyRootSnapshot.CheckPath(path);
        await using var stream = SessionMigrationReadHandles.Read(path);
        var length = stream.Length;
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        Require(digest == expectedSha && stream.Length == length, Error.IdentityOrOwnershipConflict);
        return length;
    }

    private static async Task VerifyFileAsync(string path, SessionLegacyArchiveEntry entry, CancellationToken token)
    {
        SessionLegacyRootSnapshot.CheckPath(path);
        await using var stream = SessionMigrationReadHandles.Read(path);
        Require(stream.Length == entry.ByteLength, Error.IdentityOrOwnershipConflict);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        Require(digest == entry.Sha256 && stream.Length == entry.ByteLength, Error.IdentityOrOwnershipConflict);
    }

    private static void ValidateManifest(SessionLegacyArchiveManifest manifest)
    {
        Require(manifest.Version == CurrentVersion &&
                IsId(manifest.ContentMigrationId) &&
                IsId(manifest.OrganizationMigrationId) &&
                IsId(manifest.StoreIdentity) &&
                manifest.OriginalSourceFingerprint is { Length: 64 } &&
                manifest.OriginalSourceFingerprint.All(char.IsAsciiHexDigitLower));
        manifest.ExpectedRemainingSnapshot.Validate();

        var emptyDirSha = Convert.ToHexStringLower(SHA256.HashData([]));
        var reconstructed = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var (remKey, remDigest) in manifest.ExpectedRemainingSnapshot.LegacyFileFingerprints)
        {
            // 剩余旧根不得遗漏任何待归档日志或旧图片条目。
            var isRootLog = remKey.EndsWith(SessionStoreWriter.LogFileSuffix, StringComparison.OrdinalIgnoreCase) &&
                            !remKey.Contains('/');
            var isImage = remKey.Contains(".images/", StringComparison.OrdinalIgnoreCase) ||
                          remKey.EndsWith(".images/", StringComparison.OrdinalIgnoreCase);
            Require(!isRootLog && !isImage, Error.DataCorruption);
            reconstructed.Add(remKey, remDigest);
        }

        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in manifest.Entries)
        {
            Require(!string.IsNullOrEmpty(entry.SourceRelativePath) &&
                    !string.IsNullOrEmpty(entry.ArchiveRelativePath) &&
                    entry.SourceRelativePath.IndexOfAny(['\\', ':', '\0']) < 0 &&
                    entry.ArchiveRelativePath.IndexOfAny(['\\', ':', '\0']) < 0 &&
                    !entry.SourceRelativePath.Contains("//", StringComparison.Ordinal) &&
                    !entry.ArchiveRelativePath.Contains("//", StringComparison.Ordinal) &&
                    entry.SourceRelativePath.Split('/').All(p => p.Length > 0 && p is not ("." or "..")) &&
                    entry.ArchiveRelativePath.Split('/').All(p => p.Length > 0 && p is not ("." or "..")) &&
                    entry.ByteLength >= 0 &&
                    entry.Sha256 is { Length: 64 } &&
                    entry.Sha256.All(char.IsAsciiHexDigitLower) &&
                    sources.Add(entry.SourceRelativePath) &&
                    targets.Add(entry.ArchiveRelativePath));
            Require(!entry.ArchiveRelativePath.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase));

            if (entry.IsDirectory)
            {
                var dirKey = entry.SourceRelativePath + "/";
                Require(dirKey.Contains(".images/", StringComparison.OrdinalIgnoreCase) &&
                        entry.ArchiveRelativePath == $"{ImagesSubdirectoryName}/{entry.SourceRelativePath}" &&
                        entry.ByteLength == 0 &&
                        entry.Sha256 == emptyDirSha &&
                        !reconstructed.ContainsKey(dirKey), Error.IdentityOrOwnershipConflict);
                reconstructed.Add(dirKey, "directory");
            }
            else if (entry.SourceRelativePath.EndsWith(SessionStoreWriter.LogFileSuffix, StringComparison.OrdinalIgnoreCase) &&
                     !entry.SourceRelativePath.Contains('/'))
            {
                Require(entry.ArchiveRelativePath == entry.SourceRelativePath &&
                        !reconstructed.ContainsKey(entry.SourceRelativePath), Error.IdentityOrOwnershipConflict);
                reconstructed.Add(entry.SourceRelativePath, entry.Sha256);
            }
            else if (entry.SourceRelativePath.Contains(".images/", StringComparison.OrdinalIgnoreCase))
            {
                Require(entry.ArchiveRelativePath == $"{ImagesSubdirectoryName}/{entry.SourceRelativePath}" &&
                        !reconstructed.ContainsKey(entry.SourceRelativePath), Error.IdentityOrOwnershipConflict);
                reconstructed.Add(entry.SourceRelativePath, entry.Sha256);
            }
            else
            {
                throw new SessionContentStoreException(
                    Error.IdentityOrOwnershipConflict,
                    $"Archive entry '{entry.SourceRelativePath}' violates allowed legacy archive mapping rules.");
            }
        }

        // 重建完整原始旧根快照并核对启动指纹，拒绝删项、增项、改类或路径替换。
        var fullSnapshot = new SessionLegacyRootSnapshot(reconstructed.ToImmutable());
        fullSnapshot.Validate();
        Require(fullSnapshot.Fingerprint() == manifest.OriginalSourceFingerprint, Error.IdentityOrOwnershipConflict);
    }

    private static void VerifyManifestIdentity(
        SessionLegacyArchiveManifest manifest, string contentMigrationId,
        string? expectedOrgMigrationId, string? expectedStoreIdentity, string? expectedSourceFingerprint)
    {
        Require(manifest.ContentMigrationId == contentMigrationId, Error.IdentityOrOwnershipConflict);
        if (expectedOrgMigrationId != null)
            Require(manifest.OrganizationMigrationId == expectedOrgMigrationId, Error.IdentityOrOwnershipConflict);
        if (expectedStoreIdentity != null)
            Require(manifest.StoreIdentity == expectedStoreIdentity, Error.IdentityOrOwnershipConflict);
        if (expectedSourceFingerprint != null)
            Require(manifest.OriginalSourceFingerprint == expectedSourceFingerprint, Error.IdentityOrOwnershipConflict);
    }
}
