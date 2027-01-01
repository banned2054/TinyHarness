using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.Versioning;
using Native = TinyHarness.Core.Services.Runtime.WindowsSandbox.SandboxRuntimeTempSlotNative;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>固定活动库及边车的文件身份，允许 SQLite 已打开的写句柄共存。</para>
///     <para>Pins live database and sidecar identities while allowing existing SQLite writers.</para>
/// </summary>
internal sealed partial class SessionMigrationReadHandles
{
    internal static SessionMigrationReadHandles PinForPublish(string path)
    {
        var pins = new SessionMigrationReadHandles();
        try
        {
            var chain = new Stack<string>();
            for (var current = path; current != null; current = Path.GetDirectoryName(current))
                chain.Push(current);
            foreach (var directory in chain)
            {
                var handle = OpenExisting(directory, ReadAttributes | ListDirectory, FileShare.ReadWrite, OpenReparsePoint | BackupSemantics);
                pins._directories.Push(handle);
                Verify(handle, directory, true);
            }
            return pins;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    internal SafeFileHandle DirectoryHandle => _directories.Peek();

    internal static SafeFileHandle PinDirectoryUnderPinnedRoot(string path) => Open(path, true, false, null);

    internal static SessionMigrationReadHandles EnsureDirectory(string root, string path)
    {
        var pins = Pin(root);
        try
        {
            if (path == root) return pins;
            var current = root;
            foreach (var part in Path.GetRelativePath(root, path).Split('\\'))
            {
                current = SessionContentBackupFiles.Resolve(current, part);
                Directory.CreateDirectory(current);
                pins._directories.Push(Open(current, true, false, null));
            }
            return pins;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    internal static SessionMigrationReadHandles EnsureDirectoryForPublish(string root, string path)
    {
        var pins = Pin(root);
        try
        {
            if (path == root) return pins;
            var current = root;
            var parts = Path.GetRelativePath(root, path).Split('\\');
            for (var i = 0; i < parts.Length; i++)
            {
                current = SessionContentBackupFiles.Resolve(current, parts[i]);
                Directory.CreateDirectory(current);
                // 目标父目录以 ReadWrite（禁 Delete）固定：允许同目录安全原子重命名与清理，同时阻止删除或重解析替换。
                var isLeaf = i == parts.Length - 1;
                pins._directories.Push(isLeaf ? OpenDirectoryForPublish(current) : Open(current, true, false, null));
            }
            return pins;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectoryForPublish(string path)
    {
        RequireSupportedPlatform(OperatingSystem.IsWindows());
        const uint flags = OpenReparsePoint | BackupSemantics;
        using var original = OpenExisting(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, flags);
        var expected = Verify(original, path, true);
        var handle = OpenExisting(path, ReadAttributes | ListDirectory, FileShare.ReadWrite, flags);
        try
        {
            Require(Verify(handle, path, true) == expected, SessionContentErrorCategory.IdentityOrOwnershipConflict);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static SafeFileHandle Reopen(SafeFileHandle created, string path, bool deleting)
    {
        var access = ReadAttributes | ListDirectory | (deleting ? Native.DeleteAccess : 0);
        var share = deleting ? Native.FileShareReadWrite : 1u;
        var handle = Native.TryReOpenHandle(created, access, share, out var error) ?? throw new Win32Exception(error);
        try
        {
            Verify(handle, path, true);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static (uint Volume, ulong Index) VerifyRegularFile(SafeFileHandle handle, string path) =>
        Verify(handle, path, false);

    internal static void VerifyTargetRegularFile(string path)
    {
        RequireSupportedPlatform(OperatingSystem.IsWindows());
        const uint flags = OpenReparsePoint | BackupSemantics;
        using var target = OpenExisting(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, flags);
        Verify(target, path, false);
    }

    /// <summary>
    ///     <para>固定父目录并以禁止跟随重解析点方式独占打开或创建传统会话锁，同时核验单链接与最终路径。</para>
    ///     <para>Pins the parent directory and exclusively opens or creates a legacy lock without following reparse points, verifying single-link identity.</para>
    /// </summary>
    internal static FileStream OpenOrCreateRegularLockNoFollow(string parentDirectory, string lockPath)
    {
        RequireSupportedPlatform(OperatingSystem.IsWindows());
        using var parentPins = PinForPublish(parentDirectory);
        const uint genericWrite = 0x40000000u;
        const uint openAlways = 4u;
        var handle = CreateFileW(lockPath, GenericRead | genericWrite, 0, 0, openAlways,
                                 OpenReparsePoint | BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var hr = Marshal.GetHRForLastWin32Error();
            handle.Dispose();
            if ((hr & 0xffff) is 32 or 33)
                throw SessionContentMigrationErrors.Map(
                    SessionStoreFailureKind.Locked, new IOException("Legacy session lock is busy.", hr),
                    MigrationContext.Database);
            if ((hr & 0xffff) == 5)
                throw new UnauthorizedAccessException("Legacy session lock access denied.");
            throw new IOException("Cannot open legacy session lock.", hr);
        }

        try
        {
            Verify(handle, lockPath, false);
            return new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static SafeFileHandle OpenForVerifiedMove(string path)
    {
        RequireSupportedPlatform(OperatingSystem.IsWindows());
        const uint flags = OpenReparsePoint | BackupSemantics;
        using var anchor = OpenExisting(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, flags);
        var expected = Verify(anchor, path, false);
        // 持有读取与 DELETE 权限且仅允许 Read 共享，确保哈希复核到按句柄重命名期间无法被写入、删除或替换。
        var handle = OpenExisting(path, ReadAttributes | GenericRead | 0x00010000u, FileShare.Read, flags);
        try
        {
            Require(Verify(handle, path, false) == expected, Error.IdentityOrOwnershipConflict);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void DeleteVerifiedFileByHandle(
        SafeFileHandle parentDirectory, string childName, string expectedPath, Action<string>? beforeDelete = null)
    {
        const uint access = Native.DeleteAccess | Native.Synchronize | ReadAttributes;
        using var handle = Native.OpenChild(parentDirectory, childName, access, out var error, Native.FileShareReadWrite)
                        ?? throw new Win32Exception(error);
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Cannot inspect cleanup file.", Marshal.GetHRForLastWin32Error());
        var attrs = (FileAttributes)info.Attributes;
        Require(!attrs.HasFlag(FileAttributes.ReparsePoint) &&
                !attrs.HasFlag(FileAttributes.Directory) &&
                info.Links == 1 &&
                string.Equals(SandboxFinalPathResolver.TryReadFinalPath(handle),
                              SandboxFinalPathResolver.StripWin32ExtendedPrefix(expectedPath),
                              StringComparison.OrdinalIgnoreCase),
                Error.IdentityOrOwnershipConflict);
        beforeDelete?.Invoke(expectedPath);
        if (!Native.TryMarkDeleteOnClose(handle, out error))
            throw new Win32Exception(error);
    }

    [SupportedOSPlatform("windows")]
    internal static void DeleteEmptyDirectoryByHandle(
        SafeFileHandle parentDirectory, string childName, string expectedPath)
    {
        const uint access = Native.DeleteAccess | Native.Synchronize | ReadAttributes | ListDirectory;
        using var handle = Native.OpenChild(parentDirectory, childName, access, out var error, Native.FileShareReadWrite)
                        ?? throw new Win32Exception(error);
        Verify(handle, expectedPath, true);
        var count = 0;
        var (children, truncated) = Native.EnumerateChildNames(handle, expectedPath, 1, ref count, CancellationToken.None);
        if (truncated || children.Count > 0)
            throw new SessionContentStoreException(
                Error.IdentityOrOwnershipConflict,
                $"Directory '{expectedPath}' is not empty and will not be deleted.");
        if (!Native.TryMarkDeleteOnClose(handle, out error))
            throw new Win32Exception(error);
    }

    [SupportedOSPlatform("windows")]
    internal static void DeleteOwned(SafeFileHandle directory, string path)
    {
        var count = 0;
        var (names, truncated) = Native.EnumerateChildNames(directory, path, int.MaxValue, ref count, CancellationToken.None);
        Require(!truncated);
        foreach (var name in names)
        {
            var child = Path.Combine(path, name);
            const uint access = Native.DeleteAccess | Native.Synchronize | ReadAttributes | ListDirectory;
            using var handle = Native.OpenChild(directory, name, access,
                                                out var error, Native.FileShareReadWrite) ?? throw new Win32Exception(error);
            if (!GetFileInformationByHandle(handle, out var info))
                throw new IOException("Cannot identify cleanup entry.", Marshal.GetHRForLastWin32Error());
            var attributes = (FileAttributes)info.Attributes;
            if (!attributes.HasFlag(FileAttributes.ReparsePoint) && attributes.HasFlag(FileAttributes.Directory))
            {
                Verify(handle, child, true);
                DeleteOwned(handle, child);
            }
            else if (!Native.TryMarkDeleteOnClose(handle, out error)) throw new Win32Exception(error);
        }
        if (!Native.TryMarkDeleteOnClose(directory, out var failure)) throw new Win32Exception(failure);
    }

    internal void PinLive(string path)
    {
        var file = OpenExisting(path, ReadAttributes, FileShare.ReadWrite, OpenReparsePoint);
        _directories.Push(file);
        Verify(file, path, false);
    }

    /// <summary>
    ///     <para>独占创建数据库，写入期间允许 SQLite 读写，禁止删除和改名。</para>
    ///     <para>Creates the database exclusively and permits SQLite I/O while denying deletion and rename.</para>
    /// </summary>
    internal FileStream CreateDatabase(string path)
    {
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite,
                                    65536, FileOptions.Asynchronous);
        try
        {
            var identity = Verify(output.SafeFileHandle, path, false);
            PinLive(path);
            Require(Verify(_directories.Peek(), path, false) == identity, Error.IdentityOrOwnershipConflict);
            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static readonly string[] SidecarSuffixes = ["-journal", "-wal", "-shm"];
    private readonly Dictionary<string, SafeFileHandle> _sidecars = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     <para>独占创建全部旁文件，直到 SQLite 关闭才允许删除。</para>
    ///     <para>Reserves all sidecars exclusively and denies deletion until SQLite closes.</para>
    /// </summary>
    internal void WithSidecars(string path, Action operation)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        CheckDatabase(path);
        Exception? primary = null;
        try
        {
            foreach (var suffix in SidecarSuffixes)
            {
                var name = path + suffix;
                var file = File.OpenHandle(name, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
                _sidecars.Add(name, file);
                Verify(file, name, false);
            }
            CheckDatabase(path);
            operation();
        }
        catch (Exception error)
        {
            primary = error;
            throw;
        }
        finally
        {
            MigrationFailure? failure = null;
            foreach (var (name, file) in _sidecars)
            {
                try
                {
                    using var owned = file;
                    var identity = Verify(file, name, false);
                    using var anchor = OpenExisting(name, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);
                    Require(Verify(anchor, name, false) == identity, Error.IdentityOrOwnershipConflict);
                    file.Dispose();
                    using var deleting = Native.TryReOpenHandle(anchor, ReadAttributes | Native.DeleteAccess,
                                                                Native.FileShareReadWrite, out var error)
                                         ?? throw new Win32Exception(error);
                    Require(Verify(deleting, name, false) == identity, Error.IdentityOrOwnershipConflict);
                    if (!Native.TryMarkDeleteOnClose(deleting, out error)) throw new Win32Exception(error);
                }
                catch (Exception cleanup)
                {
                    var diagnostic = SessionContentBackupFiles.CleanupDiagnostic(cleanup);
                    if (primary != null || failure != null)
                        SessionContentBackupFiles.RecordCleanup(primary ?? failure!, diagnostic);
                    else
                        failure = new MigrationFailure(diagnostic, MigrationContext.Database, cleanup);
                }
            }
            _sidecars.Clear();
            if (failure != null) throw failure;
        }
    }

    internal (uint Volume, ulong Index) CheckDatabase(string path, bool requireReservation = false)
    {
        Require(!requireReservation || _sidecars.Count == SidecarSuffixes.Length, Error.IdentityOrOwnershipConflict);
        var identity = Verify(_directories.Peek(), path, false);
        using var current = OpenExisting(path, ReadAttributes, FileShare.ReadWrite, OpenReparsePoint);
        Require(Verify(current, path, false) == identity, Error.IdentityOrOwnershipConflict);
        var found = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(path)!))
        {
            foreach (var suffix in SidecarSuffixes)
            {
                if (!entry.Equals(path + suffix, StringComparison.OrdinalIgnoreCase)) continue;
                Require(_sidecars.TryGetValue(entry, out var file), Error.IdentityOrOwnershipConflict);
                using var check = OpenExisting(entry, ReadAttributes, FileShare.ReadWrite, OpenReparsePoint);
                Require(Verify(check, entry, false) == Verify(file!, entry, false), Error.IdentityOrOwnershipConflict);
                found++;
            }
        }
        Require(found == _sidecars.Count, Error.IdentityOrOwnershipConflict);
        return identity;
    }
}

/// <summary>
///     <para>统一隔离备份的路径、租约、流式对账和同卷发布。</para>
///     <para>Shares path checks, leases, streamed reconciliation and same-volume publication.</para>
/// </summary>
internal static partial class SessionContentBackupFiles
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int info, byte[] buffer, uint size);

    private static void Rename(SafeFileHandle handle, string target, bool replaceIfExists = false)
    {
        // FILE_RENAME_INFO 中 RootDirectory 按指针宽度对齐；buffer[0] 为 ReplaceIfExists。
        var offset = 2 * IntPtr.Size;
        var name = Encoding.Unicode.GetBytes(@"\\?\" + target);
        var buffer = new byte[offset + sizeof(int) + name.Length];
        buffer[0] = replaceIfExists ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(buffer.AsSpan(offset), name.Length);
        name.CopyTo(buffer, offset + sizeof(int));
        if (!SetFileInformationByHandle(handle, 3, buffer, (uint)buffer.Length))
            throw new IOException("Cannot publish staged store.", Marshal.GetHRForLastWin32Error());
    }

    internal static async Task MoveFileVerifiedByHandleAsync(
        string sourcePath, string targetPath, string? expectedSha256, long? expectedLength,
        bool replaceIfExists, CancellationToken token, Action? beforeMove = null,
        Func<IDisposable?>? pinBeforeReplace = null)
    {
        SessionMigrationReadHandles.RequireSupportedPlatform(OperatingSystem.IsWindows());
        using var handle = SessionMigrationReadHandles.OpenForVerifiedMove(sourcePath);
        var actualLength = RandomAccess.GetLength(handle);
        if (expectedLength.HasValue)
            Require(actualLength == expectedLength.Value, Error.IdentityOrOwnershipConflict);
        if (expectedSha256 != null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            long offset = 0;
            while (offset < actualLength)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer, offset, token).ConfigureAwait(false);
                if (read == 0) break;
                hash.AppendData(buffer, 0, read);
                offset += read;
            }
            Require(offset == actualLength && Convert.ToHexStringLower(hash.GetHashAndReset()) == expectedSha256,
                    Error.IdentityOrOwnershipConflict);
        }
        beforeMove?.Invoke();
        // 目标已存在且允许替换时，核验目标本身为普通单链接非重解析文件；按同一源句柄重命名消除 TOCTOU。
        if (replaceIfExists)
        {
            var deadline = Environment.TickCount64 + AtomicFileReplacement.DefaultRetryTimeoutMs;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (File.Exists(targetPath))
                    SessionMigrationReadHandles.VerifyTargetRegularFile(targetPath);
                using var guard = pinBeforeReplace?.Invoke();
                try
                {
                    Rename(handle, targetPath, replaceIfExists: true);
                    return;
                }
                catch (IOException ex) when (AtomicFileReplacement.IsTransientCommitFailure(ex) &&
                                             Environment.TickCount64 < deadline)
                {
                    await Task.Delay(AtomicFileReplacement.DefaultRetryDelayMs, token).ConfigureAwait(false);
                }
            }
        }
        Rename(handle, targetPath, replaceIfExists: false);
    }

    internal const string Database = SessionStoreDatabase.DatabaseFileName;
    internal const string Organization = SessionStoreMigration.MarkerFileName;
    internal const string Pending = ".pending-backup-";

    internal static string Root(string path)
    {
        SessionMigrationReadHandles.RequireSupportedPlatform(OperatingSystem.IsWindows());
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(SandboxFinalPathResolver.StripWin32ExtendedPrefix(path)));
        Require(root.Length > 3 && root[1] == ':' && root[2] == '\\');
        Validate(root[3..].Replace('\\', '/'));
        Require(!Path.GetFileName(root).StartsWith(Pending, StringComparison.OrdinalIgnoreCase));
        return root;
    }

    internal static void Separate(params string[] roots)
    {
        foreach (var left in roots)
            Require(roots.Count(right => (right + "\\").StartsWith(left + "\\", StringComparison.OrdinalIgnoreCase)) == 1,
                    Error.IdentityOrOwnershipConflict);
    }

    private static void Validate(string relative)
    {
        foreach (var part in relative.Split('/'))
        {
            Require(part.Length is > 0 and <= 255 && !part.EndsWith('.') && !part.EndsWith(' ') &&
                    part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !part.Contains('~'));
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            Require(stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
                    !(stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])));
        }
    }

    internal static string Resolve(string root, string relative)
    {
        Validate(relative);
        var path = Path.Combine(root, relative.Replace('/', '\\'));
        Require(Encoding.UTF8.GetByteCount(path) + 4 + 1 <= 32767, Error.BudgetExceeded);
        if (relative == Database) NeedsLongVfs(path);
        return path;
    }

    internal static bool NeedsLongVfs(string path)
    {
        // SQLite 多库事务的主日志名称比 -journal 更长。
        var length = checked(Encoding.UTF8.GetByteCount(path) + "-mj HHHHHH9XX".Length + 1);
        Require(length + 4 <= 32767, Error.BudgetExceeded);
        return length >= 260;
    }

    internal static long PeakBytes(long database, IEnumerable<BackupEntry> files, long manifest)
    {
        checked
        {
            var total = 2 * database + manifest + 65536;
            foreach (var file in files) total += file.Length + 4096;
            return total;
        }
    }

    internal static void Budget(string root, long bytes)
    {
        Require(bytes >= 0 && new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace >= bytes, Error.DiskFull);
    }

    internal static FileStream NewFile(string path) =>
        new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);

    internal static async Task<BackupEntry> TransferAsync(
        string root, string relative, string type, CancellationToken token, string? destination = null,
        string? destinationName = null, Action<long>? afterWrite = null, SessionMigrationReadHandles? database = null)
    {
        token.ThrowIfCancellationRequested();
        var path = Resolve(root, relative);
        using var pins = SessionMigrationReadHandles.Pin(Path.GetDirectoryName(path)!);
        await using var source = SessionMigrationReadHandles.Read(path);
        var name = destinationName ?? relative;
        if (destination == null)
        {
            var digest = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
            return new(name, type, source.Length, Convert.ToHexStringLower(digest));
        }

        Budget(destination, source.Length);
        var target = Resolve(destination, name);
        var parent = Path.GetDirectoryName(target)!;
        using var outputPins = SessionMigrationReadHandles.EnsureDirectory(destination, parent);
        await using var output = database?.CreateDatabase(target) ?? NewFile(target);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int count;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            hash.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            afterWrite?.Invoke(output.Position);
        }
        await output.FlushAsync(token).ConfigureAwait(false);
        output.Flush(true);
        Require(output.Length == source.Length);
        return new(name, type, source.Length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    internal static void ExactTree(string root, IEnumerable<BackupEntry> files, string? manifest, CancellationToken token)
    {
        var expected = new HashSet<string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (manifest != null) expected.Add(manifest);
        foreach (var file in files)
        {
            Require(file is { Path: not null, Length: >= 0, Sha256: { Length: 64 } } &&
                    file.Sha256.All(char.IsAsciiHexDigitLower) && unique.Add(file.Path));
            Resolve(root, file.Path!);
            expected.Add(file.Path + (file.Type == "directory" ? "/" : ""));
            for (var i = file.Path!.IndexOf('/'); i >= 0; i = file.Path!.IndexOf('/', i + 1))
                expected.Add(file.Path[..(i + 1)]);
        }

        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.TryPop(out var directory))
        {
            using var pins = SessionMigrationReadHandles.Pin(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                SessionLegacyRootSnapshot.CheckPath(path);
                var folder = Directory.Exists(path);
                Require(expected.Remove(Path.GetRelativePath(root, path).Replace('\\', '/') + (folder ? "/" : "")));
                if (folder) stack.Push(path);
            }
        }
        Require(expected.Count == 0);
    }

    internal const string PendingDeletions = ".pending-session-deletions";

    internal static IDisposable PinEmptyDeletionDirectory(string path, bool rootPinnedForPublish = false)
    {
        // 发布时父链已由 PinForPublish 固定，重复以只读共享打开根会阻止同目录重命名。
        IDisposable pin = rootPinnedForPublish
            ? SessionMigrationReadHandles.PinDirectoryUnderPinnedRoot(path)
            : SessionMigrationReadHandles.Pin(path);
        try
        {
            Require(!Directory.EnumerateFileSystemEntries(path).Any(), Error.InconsistentMigrationState);
            return pin;
        }
        catch
        {
            pin.Dispose();
            throw;
        }
    }

    internal static bool HasDeletionResidue(string path)
    {
        try
        {
            using var pin = PinEmptyDeletionDirectory(path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SessionContentStoreException)
        {
            // 无法证明是空的普通目录时，保留待删除阻断。
            return true;
        }
    }

    internal static HashSet<string> Names(string root)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(path);
            try
            {
                SessionLegacyRootSnapshot.CheckPath(path);
            }
            catch (FileNotFoundException) when (
                name.Equals(Database + "-wal", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(Database + "-shm", StringComparison.OrdinalIgnoreCase))
            {
                // 并发 SQLite WAL 截断关闭时边车可能恰好在枚举与属性检查之间消失。
                continue;
            }

            Require(names.Add(name));
        }
        Require((!names.TryGetValue(PendingDeletions, out var pending) || !HasDeletionResidue(Resolve(root, pending))) &&
                !names.Contains(SessionStoreRestoreRecovery.RecordFileName) &&
                !names.Contains(Database + "-journal"), Error.InconsistentMigrationState);
        return names;
    }

    internal sealed class Lease : IDisposable
    {
        private readonly List<IDisposable> _held = [];
        private readonly HashSet<string> _heldLocks = new(StringComparer.OrdinalIgnoreCase);

        internal bool HoldsLock(string lockName) => _heldLocks.Contains(lockName);

        internal Lease(string root, CancellationToken token, bool allowMissingLegacyLocksForReadOnlyS8 = false,
                       SessionMigrationReadHandles? recoverySidecars = null)
        {
            try
            {
                var pins = SessionMigrationReadHandles.PinForPublish(root);
                _held.Add(pins);
                Lock(SessionStoreMigration.LeaseFileName);
                var names = Names(root);
                var locks = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var name in names)
                {
                    foreach (var suffix in new[] { SessionLogFormat.LogFileSuffix, ".images", ".lock" })
                        if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                            (suffix != ".lock" || IsId(name[..^suffix.Length])))
                        {
                            var lockName = name[..^suffix.Length] + ".lock";
                            // 仅在 S8 只读保全模式下跳过 G0 新建但缺失锁文件的会话，绝不创建缺失锁。
                            if (!allowMissingLegacyLocksForReadOnlyS8 || names.Contains(lockName))
                                locks.Add(lockName);
                        }
                }
                foreach (var name in locks) Lock(name);
                if (names.Contains(Database)) pins.PinLive(Resolve(root, Database));
                foreach (var name in new[] { Database + "-wal", Database + "-shm" })
                    if (names.Contains(name)) (recoverySidecars ?? pins).PinLive(Resolve(root, name));
                Require(names.Contains(Database + "-wal") == names.Contains(Database + "-shm") ||
                        recoverySidecars != null && names.Contains(Database + "-wal") &&
                        new FileInfo(Resolve(root, Database + "-wal")).Length == 0);
                Require(names.Contains(Database) || !names.Contains(Database + "-wal"));
            }
            catch
            {
                Dispose();
                throw;
            }

            void Lock(string name)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    _held.Add(SessionMigrationReadHandles.Read(Resolve(root, name), exclusive: true));
                    _heldLocks.Add(name);
                }
                catch (IOException ex)
                {
                    throw SessionContentMigrationErrors.Map(SessionStoreFailureKind.Locked, ex, MigrationContext.Database);
                }
            }
        }

        public void Dispose()
        {
            for (var i = _held.Count - 1; i >= 0; i--) _held[i].Dispose();
        }
    }

    private static void CheckDestinationPaths(string temp, string target, CancellationToken token)
    {
        var pending = new Stack<string>();
        pending.Push(temp);
        while (pending.TryPop(out var directory))
        {
            using var pins = SessionMigrationReadHandles.Pin(directory);
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                Resolve(target, Path.GetRelativePath(temp, entry).Replace('\\', '/'));
                SessionLegacyRootSnapshot.CheckPath(entry);
                if (Directory.Exists(entry)) pending.Push(entry);
            }
        }
    }

    internal static async Task<T> PublishAsync<T>(
        string target, Func<string, Task<T>> prepare, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(target)!;
        Resolve(target, Database);
        using var pins = SessionMigrationReadHandles.PinForPublish(parent);
        token.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var empty = Directory.Exists(target)
            ? Native.OpenDirectory(target, Native.FileReadAttributes, Native.FileShareAll, "empty destination")
            : null;
        if (empty != null)
        {
            using var existing = SessionMigrationReadHandles.Reopen(empty, target, false);
            Require(!Directory.EnumerateFileSystemEntries(target).Any());
        }
        var temp = Resolve(parent, Pending + Guid.NewGuid().ToString("N"));
        Budget(parent, 65536);
        using var created = Native.CreateNewChildDirectory(pins.DirectoryHandle, Path.GetFileName(temp),
                                                            Native.FileReadAttributes, Native.FileShareAll, temp, "staging");
        try
        {
            T result;
            using (SessionMigrationReadHandles.Reopen(created, temp, false))
            {
                result = await prepare(temp).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                CheckDestinationPaths(temp, target, token);
            }
            using var publishing = SessionMigrationReadHandles.Reopen(created, temp, true);
            if (empty != null)
            {
                using var existing = SessionMigrationReadHandles.Reopen(empty, target, true);
                if (!Native.TryMarkDeleteOnClose(existing, out var error)) throw new Win32Exception(error);
                empty.Dispose();
            }
            Rename(publishing, target);
            return result;
        }
        catch (Exception original)
        {
            try
            {
                using var removing = SessionMigrationReadHandles.Reopen(created, temp, true);
                SessionMigrationReadHandles.DeleteOwned(removing, temp);
            }
            catch (Exception cleanup)
            {
                RecordCleanup(original, CleanupDiagnostic(cleanup));
            }
            throw;
        }
    }

    internal static MigrationDiagnostic CleanupDiagnostic(Exception cleanup)
    {
        var cause = cleanup is Win32Exception win32
            ? new IOException("Staging cleanup failed.", unchecked((int)0x80070000) | win32.NativeErrorCode)
            : cleanup;
        return MigrationDiagnostic.From(SessionContentErrorClassifier.ClassifyException(cause), cause);
    }

    internal static void RecordCleanup(Exception primary, MigrationDiagnostic diagnostic)
    {
        var key = "Cleanup";
        for (var index = 2; primary.Data.Contains(key); index++) key = $"Cleanup{index}";
        primary.Data[key] = diagnostic;
    }

    internal static async Task<T> GuardAsync<T>(Func<Task<T>> operation)
    {
        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or
                                   SessionContentStoreException or SessionStoreDatabaseException or OverflowException or Win32Exception)
        {
            var failure = SessionContentMigrationErrors.Map(ex is OverflowException ? SessionStoreFailureKind.MigrationRequired :
                                                   SessionStoreFailureKind.IoFailure, ex, MigrationContext.Database);
            var key = "Cleanup";
            for (var index = 2; ex.Data[key] is MigrationDiagnostic cleanup; index++)
            {
                failure.Data[key] = cleanup;
                key = $"Cleanup{index}";
            }
            throw failure;
        }
    }
}
