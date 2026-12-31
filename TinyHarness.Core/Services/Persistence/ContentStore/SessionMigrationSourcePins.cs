using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>在导入租约内固定旧源。提交前仍检查新增路径，完整摘要在会话边界复核。</para>
///     <para>Pins legacy sources within the import lease. Checks additions before commit and hashes at session boundaries.</para>
/// </summary>
internal sealed class SessionMigrationSourcePins : IDisposable
{
    private readonly Stack<IDisposable> _held = new();
    private readonly List<(DirectoryInfo Directory, string Prefix, bool Images)> _directories = [];
    private readonly SessionLegacyRootSnapshot _snapshot;

    private SessionMigrationSourcePins(SessionLegacyRootSnapshot snapshot) => _snapshot = snapshot;

    internal static SessionMigrationSourcePins? TryAcquire(
        string root, SessionLegacyRootSnapshot snapshot, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var pins = new SessionMigrationSourcePins(snapshot);
        try
        {
            pins._directories.Add((new DirectoryInfo(root), "", false));
            pins.Scan(true, token);
            return pins;
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070004))
        {
            // 仅句柄耗尽回退到原逐批全量校验，共享冲突和身份变化必须阻断。
            pins.Dispose();
            return null;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    internal void VerifyEntries(CancellationToken token) => Scan(false, token);

    private void Scan(bool acquire, CancellationToken token)
    {
        var count = 0;
        for (var i = 0; i < _directories.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var (directory, prefix, images) = _directories[i];
            if (acquire)
                _held.Push(i == 0
                    ? SessionMigrationReadHandles.PinForPublish(directory.FullName)
                    : SessionMigrationReadHandles.PinDirectoryUnderPinnedRoot(directory.FullName));
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                Require((entry.Attributes & FileAttributes.ReparsePoint) == 0,
                        SessionContentErrorCategory.IdentityOrOwnershipConflict);
                var name = entry.Name;
                var relative = prefix + name;
                if (i == 0)
                {
                    Require(!name.Equals(SessionStoreRestoreRecovery.RecordFileName, StringComparison.OrdinalIgnoreCase) &&
                            !name.Equals(Database + "-journal", StringComparison.OrdinalIgnoreCase) &&
                            (!name.Equals(PendingDeletions, StringComparison.OrdinalIgnoreCase) ||
                             !HasDeletionResidue(entry.FullName)), SessionContentErrorCategory.InconsistentMigrationState);
                }
                if (entry is DirectoryInfo child)
                {
                    if (SessionLegacyRootSnapshot.Excluded(relative)) continue;
                    var isImage = images || name.EndsWith(".images", StringComparison.OrdinalIgnoreCase);
                    if (acquire) _directories.Add((child, relative + "/", isImage));
                    else Require(_pinnedDirectories.Contains(relative));
                    if (acquire) _pinnedDirectories.Add(relative);
                    if (!isImage) continue;
                    relative += "/";
                }
                else
                {
                    if (!images && !SessionLegacyRootSnapshot.Watched(relative)) continue;
                    if (acquire) _held.Push(SessionMigrationReadHandles.Read(entry.FullName));
                }
                Require(_snapshot.LegacyFileFingerprints.ContainsKey(relative));
                count++;
            }
        }
        Require(count == _snapshot.LegacyFileFingerprints.Count);
    }

    private readonly HashSet<string> _pinnedDirectories = new(StringComparer.Ordinal);

    public void Dispose()
    {
        while (_held.TryPop(out var handle)) handle.Dispose();
    }
}
