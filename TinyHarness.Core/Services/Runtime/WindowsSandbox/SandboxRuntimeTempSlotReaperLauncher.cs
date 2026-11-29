using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         槽位租约接续进程（reaper）的启动描述：可执行文件、入口前缀参数与默认退出等待预算。framework-dependent
///         的 dotnet host 必须把入口程序集作为第一个参数传入，原生入口（NativeAOT）不传任何前缀。
///     </para>
///     <para>
///         The launch descriptor of the slot-lease continuation process (reaper): executable, entry-prefix arguments,
///         and the default wait budget. A framework-dependent dotnet host must pass the entry assembly first, while a
///         native (NativeAOT) host passes no prefix at all.
///     </para>
/// </summary>
internal sealed record SandboxRuntimeTempSlotReaperLaunch
{
    internal const string CommandName = "--internal-runtime-tmp-slot-reaper";

    /// <summary>
    ///     <para>
    ///         宿主退出前等待后台后代自行清空的默认预算；到期仍未清空才把 Job 与锁句柄交接给接续进程。
    ///     </para>
    ///     <para>
    ///         The default budget the host waits for background descendants to drain before exiting; the job and lock
    ///         handles are handed off only after the budget expires with processes still alive.
    ///     </para>
    /// </summary>
    internal static readonly TimeSpan DefaultWaitBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    ///     <para>
    ///         一次宿主退出中全部接续进程握手共享的总预算上界；单个握手还受内部 ack 期限约束，但所有入口累计不会
    ///         超过这份总量。
    ///     </para>
    ///     <para>
    ///         The total upper bound shared by every continuation-process handshake in one host shutdown; a single
    ///         handshake is also bounded by the internal acknowledgement deadline, while all entries together never
    ///         exceed this total.
    ///     </para>
    /// </summary>
    internal static readonly TimeSpan DefaultHandshakeBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     <para>构造启动描述；可执行文件为空白或参数集合为 null 时拒绝。</para>
    ///     <para>
    ///         Builds the launch descriptor; a blank executable or a null argument list is refused.
    ///     </para>
    /// </summary>
    internal SandboxRuntimeTempSlotReaperLaunch(string executablePath, IReadOnlyList<string> hostArguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(hostArguments);

        ExecutablePath = executablePath;
        HostArguments  = [.. hostArguments];
    }

    /// <summary>
    ///     <para>接续进程的可执行文件（当前宿主进程的可执行文件）。</para>
    ///     <para>The continuation process executable (the current host process executable).</para>
    /// </summary>
    internal string ExecutablePath { get; }

    /// <summary>
    ///     <para>命令前的前缀参数：dotnet host 时为入口程序集，原生入口时为空。</para>
    ///     <para>
    ///         The arguments prefixed before the command: the entry assembly for a dotnet host, empty for a native
    ///         entry point.
    ///     </para>
    /// </summary>
    internal IReadOnlyList<string> HostArguments { get; }

    /// <summary>
    ///     <para>
    ///         以当前进程的可执行文件构造启动描述：<c>dotnet</c> 宿主前置入口程序集（相对路径先按当前工作目录
    ///         探测，再回退应用基目录），其余入口直接复用自身可执行文件。
    ///     </para>
    ///     <para>
    ///         Builds the descriptor from the current process executable: a <c>dotnet</c> host gets the entry assembly
    ///         first (a relative path is probed against the current working directory before falling back to the
    ///         application base directory), while other entry points reuse their own executable directly.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotReaperLaunch ForCurrentProcess()
    {
        var executable = Environment.ProcessPath
                      ?? throw new InvalidOperationException("Cannot determine the current process executable.");
        var isDotnetHost = string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet",
                                         StringComparison.OrdinalIgnoreCase);
        if (!isDotnetHost) return new SandboxRuntimeTempSlotReaperLaunch(executable, []);

        var entryAssembly = Environment.GetCommandLineArgs()[0];
        return new SandboxRuntimeTempSlotReaperLaunch(
            executable,
            [ResolveEntryAssemblyPath(entryAssembly, Environment.CurrentDirectory, AppContext.BaseDirectory)]);
    }

    /// <summary>
    ///     <para>
    ///         解析 dotnet 宿主的入口程序集路径：全限定路径只做规范化；相对路径先在当前工作目录下查找实际文件，
    ///         找到就返回其绝对路径，否则回退到应用基目录。
    ///     </para>
    ///     <para>
    ///         Resolves the entry assembly path of a dotnet host: a fully qualified path is only normalized; a relative
    ///         path is probed as an existing file under the current working directory and, when found, returned as an
    ///         absolute path there, otherwise it falls back to the application base directory.
    ///     </para>
    /// </summary>
    internal static string ResolveEntryAssemblyPath(string entryAssembly, string currentDirectory, string baseDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entryAssembly);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        if (Path.IsPathFullyQualified(entryAssembly)) return Path.GetFullPath(entryAssembly);

        var fromCurrentDirectory = Path.GetFullPath(Path.Combine(currentDirectory, entryAssembly));
        if (File.Exists(fromCurrentDirectory)) return fromCurrentDirectory;

        return Path.GetFullPath(Path.Combine(baseDirectory, entryAssembly));
    }

    /// <summary>
    ///     <para>拼出接续进程的完整参数序列（前缀参数 + 隐藏命令 + 交接参数）。</para>
    ///     <para>
    ///         Builds the full argument sequence of the continuation process (prefix arguments + hidden command +
    ///         hand-off arguments).
    ///     </para>
    /// </summary>
    internal IReadOnlyList<string> BuildArguments(
        string sandboxHome, int slotIndex, string handlesPath, string ackPath, string commitPath, string nonce) =>
    [
        ..HostArguments, CommandName, sandboxHome, slotIndex.ToString(CultureInfo.InvariantCulture),
        handlesPath, ackPath, commitPath, nonce
    ];
}

/// <summary>
///     <para>
///         宿主侧的接续进程启动器：启动同一可执行文件的隐藏 reaper 命令，把外层 Job 句柄与租约锁句柄复制进该
///         进程，写出 handles 文件并等待 ack 校验通过，最后写 commit。任何一步失败都终止子进程并返回 false。
///     </para>
///     <para>
///         The host-side continuation launcher: it starts the same executable's hidden reaper command, duplicates the
///         outer job handle and the lease lock handle into that process, writes the handles file, waits for a
///         validated acknowledgement, and finally posts the commit. Any failing step kills the child and returns
///         false.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         接续进程与宿主标准流完全隔离：以 <c>StartDetached</c> 且不继承任何句柄的方式启动，父进程重定向的
///         stdout/stderr 不会因接续进程（及其后代）存活而延后 EOF，也避免在受限期测试沙箱中依赖命名管道。
///         复制出的句柄属于子进程，宿主不得使用或关闭它们；宿主只释放自己的 <see cref="Process" /> 包装对象。
///     </para>
///     <para>
///         Continuation standard streams are fully isolated from the host: the process starts detached with no
///         inherited handles, so a parent's redirected stdout/stderr reach EOF without waiting for the continuation
///         process (or its descendants), and the restricted test sandbox needs no named pipes. Duplicated handles
///         belong to the child and must never be used or closed by the host, which only releases its own
///         <see cref="Process" /> wrapper.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static partial class SandboxRuntimeTempSlotReaperLauncher
{
    private const uint DuplicateSameAccess     = 0x0000_0002;
    private const uint ProcessDuplicateHandle = 0x0040;
    private const uint Synchronize            = 0x0010_0000;
    private const int  ErrorAccessDenied      = 5;

    private static readonly TimeSpan AckTimeout      = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AckPollInterval = TimeSpan.FromMilliseconds(25);

    /// <summary>
    ///     <para>
    ///         在共享握手预算内启动接续进程并完成握手；返回 true 表示 ack 已校验通过且 commit 已写出（此后 Job 与
    ///         锁句柄由子进程持有）。预算已耗尽、握手超时或任何一步失败都尽力终止子进程并返回 false，不抛取消异常。
    ///     </para>
    ///     <para>
    ///         Starts the continuation process and completes the handshake within the shared handshake budget; true
    ///         means the acknowledgement validated and the commit was posted, after which the child owns the job and
    ///         lock handles. An exhausted budget, an acknowledgement timeout, or any failing step makes a best-effort
    ///         kill and returns false without leaking a cancellation exception.
    ///     </para>
    /// </summary>
    /// <param name="handshakeBudget">
    ///     <para>本次握手共享总预算的剩余量；非正值直接失败，不启动子进程。</para>
    ///     <para>
    ///         The remaining share of this host shutdown's total handshake allowance; a non-positive value fails
    ///         immediately without starting a child process.
    ///     </para>
    /// </param>
    internal static async Task<bool> TryLaunchAsync(
        SandboxRuntimeTempSlotReaperLaunch launch,
        string sandboxHome,
        int slotIndex,
        SafeFileHandle jobHandle,
        SafeFileHandle lockHandle,
        string handlesPath,
        string ackPath,
        string commitPath,
        string nonce,
        TimeSpan handshakeBudget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(handlesPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(ackPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(commitPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);
        ArgumentNullException.ThrowIfNull(jobHandle);
        ArgumentNullException.ThrowIfNull(lockHandle);

        if (handshakeBudget <= TimeSpan.Zero)
        {
            Log(slotIndex, "handshake-budget-exhausted");
            return false;
        }

        if (jobHandle.IsInvalid || jobHandle.IsClosed || lockHandle.IsInvalid || lockHandle.IsClosed)
        {
            Log(slotIndex, "handle-unavailable");
            return false;
        }

        var startInfo = new ProcessStartInfo(launch.ExecutablePath)
        {
            UseShellExecute  = false,
            CreateNoWindow   = true,
            // 脱离宿主且不继承任何句柄：父进程重定向的 stdio 管不因接续进程存活而阻塞 EOF。
            StartDetached    = true,
            InheritedHandles = new List<SafeHandle>()
        };
        foreach (var argument in launch.BuildArguments(sandboxHome, slotIndex, handlesPath, ackPath, commitPath, nonce))
            startInfo.ArgumentList.Add(argument);

        // 握手总预算同时约束写文件、轮询 ack 与写 commit；调用方取消保持原样传播。
        using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshakeCancellation.CancelAfter(handshakeBudget);

        Process? process = null;
        try
        {
            process = Process.Start(startInfo);
            if (process is null)
            {
                Log(slotIndex, "process-start-returned-null");
                return false;
            }

            if (!TryDuplicateInto(process, jobHandle, slotIndex, "job", out var jobValue) ||
                !TryDuplicateInto(process, lockHandle, slotIndex, "lock", out var lockValue))
            {
                KillQuietly(process);
                return false;
            }

            await SandboxRuntimeTempSlotHandoffFiles
                  .WriteAtomicAsync(handlesPath,
                                    SandboxRuntimeTempSlotHandoffFiles.FormatHandles(jobValue, lockValue, nonce),
                                    handshakeCancellation.Token)
                  .ConfigureAwait(false);

            if (!await WaitForAckAsync(process, ackPath, nonce, slotIndex, handshakeBudget,
                                       handshakeCancellation.Token).ConfigureAwait(false))
            {
                KillQuietly(process);
                return false;
            }

            // ack 之后子进程可能已崩溃：此时写 commit 只会留下无法完成的交接，按失败处理并由调用方保留槽位。
            if (process.HasExited)
            {
                Log(slotIndex, $"reaper-exited-before-commit pid={process.Id} exit={process.ExitCode}");
                return false;
            }

            await SandboxRuntimeTempSlotHandoffFiles
                  .WriteAtomicAsync(commitPath, SandboxRuntimeTempSlotHandoffFiles.FormatCommit(nonce),
                                    handshakeCancellation.Token)
                  .ConfigureAwait(false);
            Log(slotIndex, $"handoff-committed pid={process.Id} nonce={nonce}");
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 共享握手预算到期：终止子进程并按失败保留槽位，绝不让预算取消逃逸为未处理取消。
            Log(slotIndex, "handshake-budget-expired");
            KillQuietly(process);
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
                                      or UnauthorizedAccessException or NotSupportedException)
        {
            Log(slotIndex, $"launch-failed type={ex.GetType().Name} message='{ex.Message}'");
            KillQuietly(process);
            return false;
        }
        finally
        {
            // 只释放宿主侧包装对象：子进程与其复制句柄继续存活，句柄所有权不因 Dispose 改变。
            process?.Dispose();
        }
    }

    private static async Task<bool> WaitForAckAsync(
        Process process, string ackPath, string nonce, int slotIndex, TimeSpan handshakeBudget,
        CancellationToken cancellationToken)
    {
        var startedAt  = Stopwatch.GetTimestamp();
        var ackTimeout = AckTimeout < handshakeBudget ? AckTimeout : handshakeBudget;
        while (true)
        {
            var content = await SandboxRuntimeTempSlotHandoffFiles.TryReadAsync(ackPath, cancellationToken)
                                                                .ConfigureAwait(false);
            if (content is not null)
            {
                if (SandboxRuntimeTempSlotHandoffFiles.TryParseAck(content, nonce, process.Id,
                                                                  out var activeProcesses, out var failure))
                {
                    Log(slotIndex, $"ack-received pid={process.Id} active={activeProcesses}");
                    return true;
                }

                Log(slotIndex, $"ack-rejected message='{failure}'");
                return false;
            }

            if (process.HasExited)
            {
                Log(slotIndex, $"reaper-exited-before-ack pid={process.Id} exit={process.ExitCode}");
                return false;
            }

            if (Stopwatch.GetElapsedTime(startedAt) >= ackTimeout)
            {
                Log(slotIndex, $"ack-timeout pid={process.Id}");
                return false;
            }

            await Task.Delay(AckPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool TryDuplicateInto(
        Process process, SafeFileHandle source, int slotIndex, string kind, out long duplicated)
    {
        duplicated = 0;
        try
        {
            if (DuplicateInto(process.Handle, source, out var value))
            {
                duplicated = value;
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Process.Handle 在子进程抢先退出或权限不足时不可用：继续用 OpenProcess 兜底。
            Log(slotIndex, $"process-handle-unavailable kind={kind} type={ex.GetType().Name}");
        }

        using var opened = OpenProcess(ProcessDuplicateHandle | Synchronize, false, (uint)process.Id);
        if (opened.IsInvalid)
        {
            Log(slotIndex, $"open-process-failed kind={kind} win32={Marshal.GetLastPInvokeError()}");
            return false;
        }

        // 裸句柄只在加引用窗口内使用，避免并发 Dispose 在复制过程中提前关闭 opened。
        var addedRef = false;
        try
        {
            opened.DangerousAddRef(ref addedRef);
            if (!DuplicateInto(opened.DangerousGetHandle(), source, out var fallbackValue))
            {
                var error = Marshal.GetLastPInvokeError();
                Log(slotIndex,
                    $"duplicate-failed kind={kind} win32={error}" +
                    (error == ErrorAccessDenied ? " (access denied)" : ""));
                return false;
            }

            duplicated = fallbackValue;
            return true;
        }
        finally
        {
            if (addedRef) opened.DangerousRelease();
        }
    }

    private static bool DuplicateInto(IntPtr targetProcessHandle, SafeFileHandle source, out long duplicated)
    {
        duplicated = 0;
        // 目标句柄属于子进程，绝不在本进程关闭；源句柄在复制窗口内加引用，防止并发释放使裸句柄失效。
        var addedRef = false;
        try
        {
            source.DangerousAddRef(ref addedRef);
            if (!DuplicateHandle(GetCurrentProcess(), source.DangerousGetHandle(), targetProcessHandle, out var target, 0,
                                 false, DuplicateSameAccess))
                return false;

            duplicated = target.ToInt64();
            return duplicated > 0;
        }
        finally
        {
            if (addedRef) source.DangerousRelease();
        }
    }

    private static void KillQuietly(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    private static void Log(int slotIndex, string message) =>
        SandboxDiagnosticLog.Event("runtime-tmp-slot-handoff", $"slot={slotIndex} {message}");

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", EntryPoint = "DuplicateHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        IntPtr sourceProcessHandle,
        IntPtr sourceHandle,
        IntPtr targetProcessHandle,
        out IntPtr targetHandle,
        uint desiredAccess,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandle,
        uint options);

    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);
}