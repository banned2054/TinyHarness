using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>逐级固定目录，读前验证文件类型、身份及句柄最终路径。</para>
///     <para>Pins ancestors and checks file type, identity and final path before reading.</para>
/// </summary>
internal sealed partial class SessionMigrationReadHandles : IDisposable
{
    private readonly Stack<SafeFileHandle> _directories = new();
    private const uint ReadAttributes = 0x80;
    private const uint ListDirectory = 1;
    private const uint GenericRead = 0x80000000;
    private const uint Overlapped = 0x40000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;

    /// <summary>
    ///     <para>从卷根向下打开，任何一级失败都释放已持有的句柄。</para>
    ///     <para>Opens from the volume root downwards and unwinds on failure.</para>
    /// </summary>
    internal static SessionMigrationReadHandles Pin(string directory, Action<string>? beforeOpen = null)
    {
        var chain = new Stack<string>();
        for (var current = directory; current != null; current = Path.GetDirectoryName(current))
            chain.Push(current);

        var pins = new SessionMigrationReadHandles();
        try
        {
            foreach (var path in chain)
                pins._directories.Push(Open(path, true, false, beforeOpen));
            return pins;
        }
        catch
        {
            pins.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>仅打开已存在的普通文件，独占模式用于锁探测。</para>
    ///     <para>Opens only existing regular files, exclusively for lock probes.</para>
    /// </summary>
    internal static FileStream Read(string path, Action<string>? beforeOpen = null, bool exclusive = false)
    {
        var handle = Open(path, false, exclusive, beforeOpen);
        try
        {
            return new FileStream(handle, FileAccess.Read, 8192, OperatingSystem.IsWindows());
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>缺少 Windows 句柄保护时拒绝预检，不回退到路径检查。</para>
    ///     <para>Rejects inspection without Windows handle protection instead of falling back to path checks.</para>
    /// </summary>
    internal static void RequireSupportedPlatform(bool isWindows) =>
        Require(isWindows, SessionContentErrorCategory.UnsupportedVersion);

    private static SafeFileHandle Open(string path, bool directory, bool exclusive, Action<string>? beforeOpen)
    {
        const SessionContentErrorCategory conflict = SessionContentErrorCategory.IdentityOrOwnershipConflict;
        RequireSupportedPlatform(OperatingSystem.IsWindows());
        var flags = OpenReparsePoint | BackupSemantics;
        // 元数据句柄不阻止重命名，但保留原文件身份直到第二次打开完成。
        using var original = OpenExisting(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete, flags);
        var expected = Verify(original, path, directory);
        beforeOpen?.Invoke(path);
        var handle = OpenExisting(path, directory ? ReadAttributes | ListDirectory : GenericRead,
                                  exclusive ? FileShare.None : FileShare.Read,
                                  directory ? flags : flags | Overlapped);
        try
        {
            Require(Verify(handle, path, directory) == expected, conflict);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenExisting(string path, uint access, FileShare share, uint flags)
    {
        var handle = CreateFileW(path, access, (uint)share, 0, 3, flags, 0);
        if (!handle.IsInvalid) return handle;
        var hr = Marshal.GetHRForLastWin32Error();
        handle.Dispose();
        if ((hr & 0xffff) == 5) throw new UnauthorizedAccessException("Migration path access denied.");
        throw new IOException("Cannot open migration evidence.", hr);
    }

    private static (uint Volume, ulong Index) Verify(SafeFileHandle handle, string path, bool directory)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new IOException("Cannot verify migration evidence.", Marshal.GetHRForLastWin32Error());

        Require(((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) == 0 &&
                ((FileAttributes)info.Attributes).HasFlag(FileAttributes.Directory) == directory &&
                (directory || info.Links == 1) &&
                string.Equals(SandboxFinalPathResolver.TryReadFinalPath(handle),
                              SandboxFinalPathResolver.StripWin32ExtendedPrefix(path), StringComparison.OrdinalIgnoreCase),
                SessionContentErrorCategory.IdentityOrOwnershipConflict);
        return (info.Volume, ((ulong)info.High << 32) | info.Low);
    }

    public void Dispose()
    {
        while (_directories.TryPop(out var handle)) handle.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal uint Attributes;
        internal uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        internal uint Volume, SizeHigh, SizeLow, Links, High, Low;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16,
                   SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}
