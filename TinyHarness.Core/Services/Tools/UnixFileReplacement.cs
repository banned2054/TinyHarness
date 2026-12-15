using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     <para>仅在同目录替换能保留普通文件的权限和所有权时提交写入。</para>
///     <para>Commits a same-directory replacement only when regular-file permissions and ownership are preserved.</para>
/// </summary>
[UnsupportedOSPlatform("windows")]
internal static partial class UnixFileReplacement
{
    internal static void Replace(string temporary, string target, CancellationToken cancellationToken)
    {
        // 目录可写并不意味着目标可写；打开原文件只校验写权限，不截断。
        using var original = File.OpenHandle(target, FileMode.Open, FileAccess.Write, FileShare.Read);
        using var staged = File.OpenHandle(temporary, FileMode.Open, FileAccess.Write, FileShare.None);
        var mode = File.GetUnixFileMode(original);
        const UnixFileMode write = UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
        const UnixFileMode special = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;
        if ((mode & write) == 0 || (mode & special) != 0)
            throw new UnauthorizedAccessException($"Cannot safely replace read-only or special-mode file '{target}'.");

        if (ReadOwner(original, target) != ReadOwner(staged, temporary))
            throw new IOException($"Replacing '{target}' would change its owner or group.");

        File.SetUnixFileMode(staged, mode);
        if (File.GetUnixFileMode(staged) != mode)
            throw new IOException($"Failed to preserve permissions for '{target}'.");
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(temporary, target, overwrite : true);
    }

    private static (uint User, uint Group) ReadOwner(SafeFileHandle handle, string path)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new IOException($"Cannot verify ownership and ACLs for '{path}' on this platform.");

        try
        {
            if (OperatingSystem.IsLinux())
            {
                const int emptyPath = 0x1000;
                const uint required = 0x1f; // TYPE、MODE、NLINK、UID、GID
                if (Statx(handle, "", emptyPath, required, out var stat) == 0 &&
                    (stat.Mask & required) == required && stat.Links == 1 && (stat.Mode & 0xf000) == 0x8000 &&
                    ListAttributes(handle, IntPtr.Zero, 0) == 0)
                    return (stat.User, stat.Group);
            }
            else
            {
                var result = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? MacArmStat(handle, out var metadata)
                    : MacStat(handle, out metadata);
                if (result == 0 && metadata.Links == 1 && (metadata.Mode & 0xf000) == 0x8000 &&
                    metadata.Flags == 0 && MacListAttributes(handle, IntPtr.Zero, 0, 0) == 0 && !HasMacAcl(handle))
                    return (metadata.User, metadata.Group);
            }
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new IOException($"Cannot verify replacement metadata for '{path}'.", ex);
        }

        throw new IOException($"Cannot safely replace '{path}': check hard links, ACLs, extended attributes and file type.");
    }

    private static bool HasMacAcl(SafeFileHandle handle)
    {
        const int extended = 0x100;
        var acl = GetAcl(handle, extended);
        if (acl == IntPtr.Zero) return Marshal.GetLastPInvokeError() != 2; // ENOENT 表示没有扩展 ACL。
        FreeAcl(acl);
        return true;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint User;
        [FieldOffset(24)] public uint Group;
        [FieldOffset(28)] public ushort Mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct DarwinStat
    {
        [FieldOffset(4)] public ushort Mode;
        [FieldOffset(6)] public ushort Links;
        [FieldOffset(16)] public uint User;
        [FieldOffset(20)] public uint Group;
        [FieldOffset(116)] public uint Flags;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(SafeFileHandle file, string path, int flags, uint mask, out LinuxStat stat);

    [LibraryImport("libc", EntryPoint = "flistxattr")]
    private static partial nint ListAttributes(SafeFileHandle file, IntPtr list, nuint size);

    [LibraryImport("libc", EntryPoint = "fstat$INODE64")]
    private static partial int MacStat(SafeFileHandle file, out DarwinStat stat);

    [LibraryImport("libc", EntryPoint = "fstat")]
    private static partial int MacArmStat(SafeFileHandle file, out DarwinStat stat);

    [LibraryImport("libc", EntryPoint = "flistxattr")]
    private static partial nint MacListAttributes(SafeFileHandle file, IntPtr list, nuint size, int options);

    [LibraryImport("libc", EntryPoint = "acl_get_fd_np", SetLastError = true)]
    private static partial IntPtr GetAcl(SafeFileHandle file, int type);

    [LibraryImport("libc", EntryPoint = "acl_free")]
    private static partial int FreeAcl(IntPtr acl);
}
