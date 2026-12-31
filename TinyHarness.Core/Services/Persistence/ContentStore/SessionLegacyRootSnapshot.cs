using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>按相对路径保存旧文件摘要及图片目录存在事实。</para>
///     <para>Tracks legacy hashes and image directory presence by relative path.</para>
/// </summary>
internal sealed record SessionLegacyRootSnapshot(ImmutableDictionary<string, string> LegacyFileFingerprints)
{
    internal long SourceBytes { get; private init; }

    /// <summary>
    ///     <para>拒绝路径任一层的重解析点。</para>
    ///     <para>Rejects reparse points at any path component.</para>
    /// </summary>
    internal static void CheckPath(string path)
    {
        for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                        "Legacy path contains a reparse point.");
    }

    /// <summary>
    ///     <para>递归扫描旧根，跳过独立归档与新正文树。</para>
    ///     <para>Scans legacy paths recursively outside the archive and new content trees.</para>
    /// </summary>
    internal static async Task<SessionLegacyRootSnapshot> CaptureAsync(
        string root, CancellationToken cancellationToken, Action<string>? beforeOpen = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var entries = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var pending = new Stack<(string Directory, bool Images)>();
        long sourceBytes = 0;
        pending.Push((root, false));
        while (pending.TryPop(out var item))
        {
            using var pins = SessionMigrationReadHandles.Pin(item.Directory, beforeOpen);
            foreach (var path in Directory.EnumerateFileSystemEntries(item.Directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var key = Path.GetRelativePath(root, path).Replace('\\', '/');
                FileAttributes attributes;
                try
                {
                    CheckPath(path);
                    attributes = File.GetAttributes(path);
                }
                catch (FileNotFoundException) when (!item.Images && IsKnownTransientRootFile(key))
                {
                    // 仅忽略根目录内已知 SQLite 边车或临时文件并发消失；.images 及任意其他缺失变化均照常抛出。
                    continue;
                }

                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    if (Excluded(key)) continue;
                    var images = item.Images || key.EndsWith(".images", StringComparison.OrdinalIgnoreCase);
                    if (images) Add(key + "/", "directory");
                    pending.Push((path, images));
                }
                else if (item.Images || Watched(key))
                {
                    await using var file = SessionMigrationReadHandles.Read(path, beforeOpen);
                    var digest = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
                    sourceBytes += file.Position;
                    Add(key, Convert.ToHexStringLower(digest));
                }
            }
        }

        var snapshot = new SessionLegacyRootSnapshot(entries.ToImmutable()) { SourceBytes = sourceBytes };
        snapshot.Validate();
        return snapshot;

        void Add(string key, string value)
        {
            Require(entries.Count < MaxSnapshotEntries, SessionContentErrorCategory.BudgetExceeded);
            entries.Add(key, value);
        }
    }

    internal static bool Excluded(string key) =>
        key.Equals(".legacy-jsonl-archive", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("content-v2", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("attachments", StringComparison.OrdinalIgnoreCase);

    internal static bool Watched(string key) =>
        key.EndsWith(SessionLogFormat.LogFileSuffix, StringComparison.OrdinalIgnoreCase) ||
        key.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        !key.Equals(SessionStoreMigration.MarkerFileName, StringComparison.OrdinalIgnoreCase) &&
        !key.Equals(ContentFile, StringComparison.OrdinalIgnoreCase);

    private static bool IsKnownTransientRootFile(string key)
    {
        if (key.Contains('/') || key.EndsWith(".images", StringComparison.OrdinalIgnoreCase) || Watched(key))
            return false;

        return key.Equals(SessionStoreDatabase.DatabaseFileName + "-wal", StringComparison.OrdinalIgnoreCase)     ||
               key.Equals(SessionStoreDatabase.DatabaseFileName + "-shm", StringComparison.OrdinalIgnoreCase)     ||
               key.Equals(SessionStoreDatabase.DatabaseFileName + "-journal", StringComparison.OrdinalIgnoreCase) ||
               key.Equals(SessionStorePaths.LegacyIndexDatabaseFileName + "-wal", StringComparison.OrdinalIgnoreCase)        ||
               key.Equals(SessionStorePaths.LegacyIndexDatabaseFileName + "-shm", StringComparison.OrdinalIgnoreCase)        ||
               key.Equals(SessionStorePaths.LegacyIndexDatabaseFileName + "-journal", StringComparison.OrdinalIgnoreCase)    ||
               key.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     <para>拒绝不安全的相对路径、别名和非法摘要。</para>
    ///     <para>Rejects unsafe relative paths, aliases and invalid digests.</para>
    /// </summary>
    internal void Validate()
    {
        Require(LegacyFileFingerprints is not null);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, digest) in LegacyFileFingerprints!)
        {
            var parts = path.TrimEnd('/').Split('/');
            Require(names.Add(path) && !Excluded(parts[0]) && path.IndexOfAny(['\\', ':', '\0']) < 0 &&
                    !path.Contains("//", StringComparison.Ordinal) && parts.All(p => p.Length > 0 && !p.EndsWith('.') && !p.EndsWith(' ')));
            var image = path.Contains(".images/", StringComparison.OrdinalIgnoreCase);
            Require(path.EndsWith('/') ? image && digest == "directory" :
                    (image || Watched(path)) && digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower));
        }
    }

    /// <summary>
    ///     <para>报告新增、移除或内容变化的旧路径。</para>
    ///     <para>Returns added, removed or modified legacy paths.</para>
    /// </summary>
    internal ImmutableArray<string> Compare(SessionLegacyRootSnapshot other) =>
        LegacyFileFingerprints.Keys.Union(other.LegacyFileFingerprints.Keys, StringComparer.Ordinal)
                              .Where(key => LegacyFileFingerprints.GetValueOrDefault(key) !=
                                            other.LegacyFileFingerprints.GetValueOrDefault(key)).ToImmutableArray();

    /// <summary>
    ///     <para>使用有序路径和定长摘要生成来源指纹。</para>
    ///     <para>Hashes ordered paths with their digest or directory tag.</para>
    /// </summary>
    internal string Fingerprint()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (key, value) in LegacyFileFingerprints.OrderBy(p => p.Key, StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes($"{key}\0{value}\0"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
