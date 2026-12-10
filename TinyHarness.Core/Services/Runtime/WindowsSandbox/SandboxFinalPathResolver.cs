using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>可执行组件的文件身份快照：规范最终路径与 Windows 卷/文件标识，用于提权前复核目标未被替换。</para>
///     <para>
///         File-identity snapshot of an executable component: canonical final path plus Windows volume and
///         file identifiers, used to verify the target was not swapped before elevation.
///     </para>
/// </summary>
public sealed record SandboxFileIdentity(
    string FinalPath,
    uint   VolumeSerialNumber,
    uint   FileIndexHigh,
    uint   FileIndexLow);

/// <summary>
///     <para>
///         把路径解析为文件系统最终落点（展开 8.3 短名与 junction/symlink），供策略根的重叠校验
///         防止词法前缀比较被链接形态绕过；同时提供面向可执行组件的严格句柄解析与文件身份捕获。
///     </para>
///     <para>
///         Resolves a path to its final filesystem location (expanding 8.3 short names and
///         junctions/symlinks) so root-overlap checks cannot be bypassed through link forms, and also
///         provides strict handle-based resolution and file-identity capture for executable components.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         P/Invoke 仅在 Windows 调用（CreateFileW + GetFinalPathNameByHandleW /
///         GetFileInformationByHandle）；其他平台按保守语义处理，编译不受平台影响。
///     </para>
///     <para>
///         The P/Invoke runs on Windows only (CreateFileW + GetFinalPathNameByHandleW /
///         GetFileInformationByHandle); other platforms take conservative behavior, keeping compilation
///         platform-independent.
///     </para>
/// </remarks>
internal static partial class SandboxFinalPathResolver
{
    private const uint ListDirectory      = 0x00000001;
    private const uint ReadAttributes     = 0x00000080;
    private const uint ShareReadWrite     = 3;
    private const uint ShareReadWriteDel  = 7;
    private const uint OpenExisting       = 3;
    private const uint BackupSemantics    = 0x02000000;
    private const uint AttributeDirectory = 0x00000010;
    private const int  ErrorFileNotFound  = 2;
    private const int  ErrorPathNotFound  = 3;
    private const int  ErrorDirectory     = 267;

    /// <summary>
    ///     <para>
    ///         解析路径的最终落点；Windows 上返回去掉 <c>\\?\</c> 扩展前缀的规范长路径，路径不存在、
    ///         无权限或解析失败时返回 null。短路径（8.3）与链接链都会被展开。
    ///     </para>
    ///     <para>
    ///         Resolves the final location of a path; on Windows returns the canonical long path
    ///         without the <c>\\?\</c> extended prefix, or null when the path is missing,
    ///         inaccessible, or resolution fails. Short (8.3) names and link chains are expanded.
    ///     </para>
    /// </summary>
    internal static string? TryGetFinalPath(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;

        try
        {
            using var handle = CreateFileW(path, ReadAttributes, ShareReadWriteDel, IntPtr.Zero, OpenExisting,
                                           BackupSemantics, IntPtr.Zero);
            return handle.IsInvalid ? null : TryReadFinalPath(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 解析失败必须回落词法路径而不是中断校验；更宽的失败（如编码缺陷）不得被吞掉。
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         解析路径的最终落点，允许尾部段尚未创建：对最近已存在祖先展开 junction/8.3 短名，再拼回
    ///         缺失的尾部段，使路径物化前后收敛到同一规范形态。非 Windows、空白入参、非完全限定路径、
    ///         悬空重解析点、无权限或无法上溯到已存在祖先时返回 null，绝不抛出。
    ///     </para>
    ///     <para>
    ///         Resolves a path's final location while allowing tail segments that do not exist yet: the
    ///         nearest existing ancestor is expanded (junctions and 8.3 short names) and the missing tail
    ///         segments are re-appended, so the path converges on one canonical form before and after it
    ///         materializes. Returns null — never throws — on non-Windows platforms, blank input, a
    ///         non-fully-qualified path, dangling reparse points, access denial, or a walk that never
    ///         reaches an existing ancestor.
    ///     </para>
    /// </summary>
    internal static string? TryGetFinalPathAllowMissing(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) ||
            !Path.IsPathFullyQualified(path))
            return null;

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        var missingSegments = new Stack<string>();
        var current         = fullPath;

        while (!string.IsNullOrEmpty(current))
        {
            var resolved = TryGetFinalDirectoryPath(current, out var win32Error);
            if (resolved is not null)
            {
                var combined = resolved;
                while (missingSegments.Count > 0)
                    combined = Path.Combine(combined, missingSegments.Pop());
                return combined;
            }

            if (!IsPathMissingError(win32Error)) return null;

            // 悬空重解析点（链接本身存在但目标缺失）：禁止越过它回退到父目录。
            try
            {
                _ = File.GetAttributes(current);
                return null;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 确认当前段确实不存在，继续向上查找最近已存在祖先目录。
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                return null;

            var leaf = Path.GetFileName(current);
            if (string.IsNullOrEmpty(leaf)) return null;

            missingSegments.Push(leaf);
            current = Path.TrimEndingDirectorySeparator(parent);
        }

        return null;
    }

    /// <summary>
    ///     <para>
    ///         从已打开的句柄读取最终落点与文件身份（拒绝目录）；不按路径重新打开，
    ///         使调用方校验的就是随后读取内容的那一个对象。非 Windows 返回词法身份。
    ///     </para>
    ///     <para>
    ///         Reads the final path and file identity from an already-open handle (rejecting directories)
    ///         without reopening by path, so callers verify the very object they then read. Non-Windows returns
    ///         a lexical identity.
    ///     </para>
    /// </summary>
    internal static SandboxFileIdentity? TryReadFileIdentity(SafeFileHandle handle, string fallbackPath)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (!OperatingSystem.IsWindows())
            return string.IsNullOrWhiteSpace(fallbackPath)
                ? null
                : new SandboxFileIdentity(Path.GetFullPath(fallbackPath), 0, 0, 0);

        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
            if ((info.FileAttributes & AttributeDirectory) != 0) return null;

            var finalPath = TryReadFinalPath(handle);
            if (finalPath is null) return null;

            return new SandboxFileIdentity(finalPath, info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         严格解析已有普通文件的最终落点与文件身份（拒绝目录）；打开或句柄解析失败返回 null，
    ///         调用方对必须存在的可执行组件不得回落词法路径。
    ///     </para>
    ///     <para>
    ///         Strictly resolves the final path and file identity of an existing regular file (rejecting
    ///         directories); returns null on open or handle-resolution failure so callers never fall back to
    ///         lexical paths for required executables.
    ///     </para>
    /// </summary>
    internal static SandboxFileIdentity? TryResolveFileIdentity(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        if (!OperatingSystem.IsWindows())
            return File.Exists(path) ? new SandboxFileIdentity(Path.GetFullPath(path), 0, 0, 0) : null;

        try
        {
            using var handle = CreateFileW(path, ReadAttributes, ShareReadWriteDel, IntPtr.Zero, OpenExisting,
                                           0, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            if (!GetFileInformationByHandle(handle, out var info)) return null;
            if ((info.FileAttributes & AttributeDirectory) != 0) return null;

            var finalPath = TryReadFinalPath(handle);
            if (finalPath is null) return null;

            return new SandboxFileIdentity(finalPath, info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         严格解析已有目录的最终落点与目录身份（拒绝普通文件）；打开或句柄解析失败返回 null。
    ///     </para>
    ///     <para>
    ///         Strictly resolves the final path and identity of an existing directory (rejecting regular files);
    ///         returns null when open or handle resolution fails.
    ///     </para>
    /// </summary>
    internal static SandboxFileIdentity? TryResolveDirectoryIdentity(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        if (!OperatingSystem.IsWindows())
            return Directory.Exists(path)
                ? new SandboxFileIdentity(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), 0, 0, 0)
                : null;

        try
        {
            using var handle = CreateFileW(path, ReadAttributes, ShareReadWriteDel, IntPtr.Zero, OpenExisting,
                                           BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) return null;
            if (!GetFileInformationByHandle(handle, out var info)) return null;
            if ((info.FileAttributes & AttributeDirectory) == 0) return null;

            var finalPath = TryReadFinalPath(handle);
            if (finalPath is null) return null;

            return new SandboxFileIdentity(Path.TrimEndingDirectorySeparator(finalPath),
                                           info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         在进程启动前以禁止删除/重命名的共享模式打开目标工作目录并复核目录身份、最终路径及可选的工作区边界，
    ///         返回持有的目录句柄供调用方在 <c>CreateProcess</c> 完成后释放。
    ///     </para>
    ///     <para>
    ///         Opens the target working directory before process launch without delete sharing, verifies its
    ///         directory identity, final path, and optional workspace boundary, and returns the held handle for the
    ///         caller to dispose after <c>CreateProcess</c> completes.
    ///     </para>
    /// </summary>
    internal static bool TryOpenAndVerifyDirectoryLocked(
        string expectedFinalPath, SandboxFileIdentity expectedIdentity, string? expectedWorkspaceFinalPath,
        out SafeFileHandle? lockedHandle, out string? error)
    {
        lockedHandle = null;
        error        = null;

        if (string.IsNullOrWhiteSpace(expectedFinalPath) || !Path.IsPathFullyQualified(expectedFinalPath))
        {
            error = $"Working directory '{expectedFinalPath}' is not a fully qualified path.";
            return false;
        }

        var normalizedExpected = Path.TrimEndingDirectorySeparator(expectedFinalPath);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!OperatingSystem.IsWindows())
        {
            if (!Directory.Exists(normalizedExpected))
            {
                error = $"Working directory '{normalizedExpected}' does not exist before launch.";
                return false;
            }

            var livePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalizedExpected));
            if (!string.Equals(livePath, normalizedExpected, pathComparison))
            {
                error = $"Working directory '{normalizedExpected}' changed before process launch.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedWorkspaceFinalPath) &&
                !Workspace.IsInside(expectedWorkspaceFinalPath, livePath))
            {
                error = $"Working directory '{livePath}' escaped workspace '{expectedWorkspaceFinalPath}' before launch.";
                return false;
            }

            return true;
        }

        SafeFileHandle? handle = null;
        try
        {
            // 申请 FILE_LIST_DIRECTORY 且不授予 FILE_SHARE_DELETE，使 Windows 在句柄持有期间真正阻止目录被重命名或删除替换。
            handle = CreateFileW(normalizedExpected, ListDirectory | ReadAttributes, ShareReadWrite, IntPtr.Zero,
                                 OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                handle.Dispose();
                error = $"Working directory '{normalizedExpected}' could not be opened before process launch.";
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var info) ||
                (info.FileAttributes & AttributeDirectory) == 0)
            {
                handle.Dispose();
                error = $"Working directory '{normalizedExpected}' is no longer a valid directory before launch.";
                return false;
            }

            var liveFinal = TryReadFinalPath(handle);
            if (liveFinal is null)
            {
                handle.Dispose();
                error = $"Could not resolve final path for working directory '{normalizedExpected}' before launch.";
                return false;
            }

            var normalizedLive = Path.TrimEndingDirectorySeparator(liveFinal);
            if (!string.Equals(normalizedLive, normalizedExpected, pathComparison) ||
                !string.Equals(normalizedLive, Path.TrimEndingDirectorySeparator(expectedIdentity.FinalPath),
                               pathComparison)                                      ||
                info.VolumeSerialNumber != expectedIdentity.VolumeSerialNumber      ||
                info.FileIndexHigh      != expectedIdentity.FileIndexHigh           ||
                info.FileIndexLow       != expectedIdentity.FileIndexLow)
            {
                handle.Dispose();
                error = $"Working directory '{normalizedExpected}' identity or final path changed before process launch.";
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedWorkspaceFinalPath))
            {
                var liveWorkspaceFinal = TryGetFinalDirectoryPath(expectedWorkspaceFinalPath);
                if (liveWorkspaceFinal is null ||
                    !string.Equals(Path.TrimEndingDirectorySeparator(liveWorkspaceFinal),
                                   Path.TrimEndingDirectorySeparator(expectedWorkspaceFinalPath), pathComparison) ||
                    !Workspace.IsInside(liveWorkspaceFinal, normalizedLive))
                {
                    handle.Dispose();
                    error = $"Working directory '{normalizedLive}' is no longer inside confirmed workspace '{expectedWorkspaceFinalPath}'.";
                    return false;
                }
            }

            lockedHandle = handle;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            handle?.Dispose();
            error = $"Could not lock and verify working directory '{normalizedExpected}' before launch: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         严格解析已有目录的最终落点（拒绝普通文件）；打开或解析失败返回 null。
    ///     </para>
    ///     <para>
    ///         Strictly resolves the final path of an existing directory (rejecting regular files);
    ///         returns null when open or resolution fails.
    ///     </para>
    /// </summary>
    internal static string? TryGetFinalDirectoryPath(string path) => TryGetFinalDirectoryPath(path, out _);

    /// <summary>
    ///     <para>
    ///         严格解析已有目录的最终落点并返回失败时的 Win32 错误码，供允许缺失尾部段的规范化路径解析区分
    ///         "目录确实不存在"与"无权限/普通文件/链接异常"。
    ///     </para>
    ///     <para>
    ///         Strictly resolves an existing directory's final path and outputs the Win32 error code on
    ///         failure so canonical path resolution for not-yet-created homes can distinguish genuine
    ///         absence from access denial, regular files, or link errors.
    ///     </para>
    /// </summary>
    internal static string? TryGetFinalDirectoryPath(string path, out int win32Error)
    {
        win32Error = 0;
        if (string.IsNullOrWhiteSpace(path)) return null;

        if (!OperatingSystem.IsWindows())
            return Directory.Exists(path) ? Path.GetFullPath(path) : null;

        try
        {
            using var handle = CreateFileW(path, ReadAttributes, ShareReadWriteDel, IntPtr.Zero, OpenExisting,
                                           BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                win32Error = Marshal.GetLastPInvokeError();
                return null;
            }

            if (!GetFileInformationByHandle(handle, out var info))
            {
                win32Error = Marshal.GetLastPInvokeError();
                return null;
            }

            if ((info.FileAttributes & AttributeDirectory) == 0)
            {
                win32Error = ErrorDirectory;
                return null;
            }

            var finalPath = TryReadFinalPath(handle);
            if (finalPath is null) win32Error = Marshal.GetLastPInvokeError();
            return finalPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            win32Error = ex.HResult & 0xFFFF;
            return null;
        }
    }

    internal static bool IsPathMissingError(int win32Error) => win32Error is ErrorFileNotFound or ErrorPathNotFound;

    internal static string? TryReadFinalPath(SafeFileHandle handle)
    {
        // 项目未禁用运行时封送，char 缓冲区经 IntPtr 传递（可 blit），不引入封送开关。
        var buffer = IntPtr.Zero;
        try
        {
            var required = GetFinalPathNameByHandleW(handle, IntPtr.Zero, 0, 0);
            if (required is 0 or > 64 * 1024) return null;

            buffer = Marshal.AllocHGlobal((int)required * sizeof(char));
            var written = GetFinalPathNameByHandleW(handle, buffer, required, 0);
            if (written == 0 || written > required) return null;

            var final = Marshal.PtrToStringUni(buffer, (int)written);
            return final is null ? null : StripWin32ExtendedPrefix(final);
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    internal static string StripWin32ExtendedPrefix(string final)
    {
        // 去掉 \\?\ 扩展前缀，保持与词法比较同形；UNC 目标保留双反斜杠前缀 \\server\share。
        if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + final[8..];
        return final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16,
                   SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(
        string path, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint   flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static partial uint GetFinalPathNameByHandleW(
        SafeFileHandle file, IntPtr filePath, uint filePathLength, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(
        SafeFileHandle file, out ByHandleFileInformation fileInformation);
}
