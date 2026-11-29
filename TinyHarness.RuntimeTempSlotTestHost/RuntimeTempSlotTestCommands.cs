using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.RuntimeTempSlotTestHost;

/// <summary>
///     <para>
///         仅供离线回归使用的隐藏命令：在真实宿主子进程中复现"普通 Shell 后台后代 + 退出交接"、交接后保持宿主
///         存活等待 signal，以及"另一宿主重新分配"；失败时写出带原因的 report 并返回非零退出码。
///     </para>
///     <para>
///         Hidden commands used only by the offline regression tests: they reproduce "an ordinary shell background
///         descendant plus the shutdown hand-off", a host that stays alive after the hand-off until a signal file
///         appears, and "another host re-allocates the slot" inside real host subprocesses; failures write a report
///         with the reason and return a non-zero exit code.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         三个命令都只在 Windows 上运行，使用固定的合成沙箱主体（不与当前用户/SYSTEM/Administrators 重复），
///         因此不接触真实 sandbox home 或真实沙箱账户。report 与 signal 都是测试拥有的简单文件，report 使用
///         <c>key=value</c> 行文本，避免 NativeAOT 下的反射式 JSON 序列化。
///     </para>
///     <para>
///         All three commands run on Windows only and use fixed synthetic sandbox principals (never colliding with the
///         current user, SYSTEM, or Administrators), so no real sandbox home or sandbox account is touched. Reports and
///         signals are test-owned plain files, and reports use <c>key=value</c> lines to avoid reflection-based JSON
///         serialization under NativeAOT.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
public static class RuntimeTempSlotTestCommands
{
    public const string HostCommandName          = "--internal-runtime-tmp-slot-host";
    public const string HostWithSignalCommandName = "--internal-runtime-tmp-slot-host-with-signal";
    public const string AcquireCommandName        = "--internal-runtime-tmp-slot-acquire";

    private const string SandboxSharedSid  = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private const string SandboxAccountSid = "S-1-5-21-1111111111-2222222222-3333333333-1002";

    private static readonly TimeSpan AcquireTimeout    = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ExitSignalTimeout = TimeSpan.FromSeconds(90);

    /// <summary>
    ///     <para>
    ///         在真实子进程中占住一个槽位：取得租约、启动 <c>waitfor.exe</c> 后台后代并挂入外层 Job，移交给后台
    ///         追踪器后写 report 并正常返回，让 <see cref="Program.Main" /> 执行退出交接。保持存活的命令多传一个
    ///         signal 路径，由 <see cref="FinishHostWithSignalAsync" /> 在交接后等待该测试拥有的文件。
    ///     </para>
    ///     <para>
    ///         Occupies one slot in a real subprocess: acquires the lease, starts a <c>waitfor.exe</c> background
    ///         descendant inside the outer job, hands it to the background tracker, writes the report, and returns
    ///         normally so <see cref="Program.Main" /> performs the shutdown hand-off. The stay-alive variant takes an
    ///         extra signal path that <see cref="FinishHostWithSignalAsync" /> waits for after the hand-off.
    ///     </para>
    /// </summary>
    internal static async Task<int> RunHostAsync(string[] args, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length is not (3 or 4))
        {
            await error.WriteLineAsync(
                           $"Usage: {HostCommandName} <home> <reportPath> <seconds> " +
                           $"| {HostWithSignalCommandName} <home> <reportPath> <seconds> <signalPath>")
                       .ConfigureAwait(false);
            return 2;
        }

        var home       = args[0];
        var reportPath = args[1];
        if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var descendantSeconds) ||
            descendantSeconds < 1)
        {
            await error.WriteLineAsync($"The descendant duration '{args[2]}' must be a positive integer.")
                       .ConfigureAwait(false);
            return 2;
        }

        SandboxProcessTreeJob?        processTree = null;
        ISandboxRuntimeTempSlotLease? lease       = null;
        Process?                      descendant  = null;
        try
        {
            Directory.CreateDirectory(home);
            var pool = new SandboxRuntimeTempSlotPool(home, capacity: 1);
            lease = await pool.AcquireAsync(CreatePrincipals(), AcquireTimeout, CancellationToken.None)
                              .ConfigureAwait(false);

            processTree = SandboxProcessTreeJob.Create();
            descendant  = StartWaitFor(descendantSeconds);
            if (!processTree.TryAssign(descendant.SafeHandle))
                throw new InvalidOperationException(
                    $"Failed to assign the waitfor.exe process {descendant.Id} to the outer job " +
                    $"(Win32 error {Marshal.GetLastPInvokeError()}).");

            await lease.HandOffToBackgroundAsync(processTree, CancellationToken.None).ConfigureAwait(false);
            processTree = null; // 所有权已归后台追踪器，本方法不得再释放
            await WriteReportAsync(reportPath, $"slot={lease.SlotIndex}\ndescendant={descendant.Id}\n")
                  .ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            TryKill(descendant);
            processTree?.Dispose();
            await TryDisposeLeaseAsync(lease).ConfigureAwait(false);
            await TryWriteReportAsync(reportPath, $"error={ex.GetType().Name}: {ex.Message}\n").ConfigureAwait(false);
            await error.WriteLineAsync($"runtime temp slot host failed: {ex}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            // 只释放 Process 包装对象，不终止仍在运行的后台后代。
            descendant?.Dispose();
        }
    }

    /// <summary>
    ///     <para>
    ///         保持存活命令的收尾：在退出交接后向 report 追加 <c>handoff=done</c>，再等待测试写入的 signal 文件；
    ///         等待有界，超时只返回错误码，绝不提前让宿主退出。
    ///     </para>
    ///     <para>
    ///         Final step of the stay-alive command: appends <c>handoff=done</c> to the report after the shutdown
    ///         hand-off and then waits for the test-owned signal file. The wait is bounded and only returns an error
    ///         code on timeout; the host never exits early.
    ///     </para>
    /// </summary>
    internal static async Task<int> FinishHostWithSignalAsync(
        string[] args, SandboxRuntimeTempSlotShutdownCounts counts, TextWriter error, int exitCode)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 4)
        {
            await error.WriteLineAsync(
                           $"Usage: {HostWithSignalCommandName} <home> <reportPath> <seconds> <signalPath>")
                       .ConfigureAwait(false);
            return 2;
        }

        var reportPath = args[1];
        var signalPath = args[3];
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(
                           reportPath,
                           $"handoff=done\nhandoffFailed={counts.Failed}\n",
                           CancellationToken.None)
                       .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await error.WriteLineAsync($"runtime temp slot handoff report failed: {ex.Message}").ConfigureAwait(false);
            return 1;
        }

        // 测试宿主必须保持进程存活：signal 文件是唯一的退出触发，超时只是兜底。
        var startedAt = Stopwatch.GetTimestamp();
        while (!File.Exists(signalPath))
        {
            if (Stopwatch.GetElapsedTime(startedAt) >= ExitSignalTimeout)
            {
                await error.WriteLineAsync(
                               $"the exit signal '{signalPath}' did not appear within {ExitSignalTimeout.TotalSeconds} s")
                           .ConfigureAwait(false);
                return 3;
            }

            await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
        }

        return exitCode;
    }

    /// <summary>
    ///     <para>
    ///         以"另一个宿主"的身份重新分配同一个槽位：容量 1、短超时取得租约，写 report 后按整树退出证据回收。
    ///     </para>
    ///     <para>
    ///         Re-allocates the same slot as "another host": acquires a capacity-1 lease with a short timeout, writes
    ///         the report, and retires it with whole-tree exit evidence.
    ///     </para>
    /// </summary>
    internal static async Task<int> RunAcquireAsync(string[] args, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length != 2)
        {
            await error.WriteLineAsync($"Usage: {AcquireCommandName} <home> <reportPath>").ConfigureAwait(false);
            return 2;
        }

        var home       = args[0];
        var reportPath = args[1];
        try
        {
            var pool  = new SandboxRuntimeTempSlotPool(home, capacity: 1);
            var lease = await pool.AcquireAsync(CreatePrincipals(), AcquireTimeout, CancellationToken.None)
                                  .ConfigureAwait(false);
            try
            {
                await WriteReportAsync(reportPath, $"slot={lease.SlotIndex}\n").ConfigureAwait(false);
            }
            finally
            {
                await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None).ConfigureAwait(false);
            }

            return 0;
        }
        catch (Exception ex)
        {
            await TryWriteReportAsync(reportPath, $"error={ex.GetType().Name}: {ex.Message}\n").ConfigureAwait(false);
            await error.WriteLineAsync($"runtime temp slot acquire failed: {ex}").ConfigureAwait(false);
            return 1;
        }
    }

    private static SandboxRuntimeTempSlotPrincipals CreatePrincipals() =>
        new([new SecurityIdentifier(SandboxSharedSid)], [new SecurityIdentifier(SandboxAccountSid)]);

    /// <summary>
    ///     <para>
    ///         启动后台后代并脱离测试宿主的标准流：父进程重定向 stdout/stderr 时，后代的存活不得延迟父进程管道 EOF。
    ///     </para>
    ///     <para>
    ///         Starts the background descendant detached from the test host's standard streams, so a redirected
    ///         parent stdout/stderr never waits for this descendant before reaching EOF.
    ///     </para>
    /// </summary>
    private static Process StartWaitFor(int seconds)
    {
        var startInfo = new ProcessStartInfo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "waitfor.exe"))
        {
            UseShellExecute  = false,
            CreateNoWindow   = true,
            StartDetached    = true,
            InheritedHandles = new List<SafeHandle>()
        };
        startInfo.ArgumentList.Add("/t");
        startInfo.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add("SL" + Guid.NewGuid().ToString("N")[..22]);
        return Process.Start(startInfo) ??
               throw new InvalidOperationException("Failed to start waitfor.exe for the runtime temp slot host test.");
    }

    private static async Task WriteReportAsync(string reportPath, string content)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(reportPath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(reportPath, content, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task TryWriteReportAsync(string reportPath, string content)
    {
        try
        {
            await WriteReportAsync(reportPath, content).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // report 只用于测试取证：写失败不改变命令的退出码结论。
        }
    }

    /// <summary>
    ///     <para>
    ///         失败路径的租约安全网：未移交时按证据不足保留槽位；已移交时租约不再写磁盘状态，DisposeAsync 是幂等
    ///         无操作，宿主侧本地句柄由交接流程单独释放。
    ///     </para>
    ///     <para>
    ///         The failure-path lease safety net: a lease that was not handed off is retained for missing evidence;
    ///         after a hand-off the lease writes no lease state, DisposeAsync is an idempotent no-op, and the host's
    ///         local handles are released separately by the hand-off flow.
    ///     </para>
    /// </summary>
    private static async Task TryDisposeLeaseAsync(ISandboxRuntimeTempSlotLease? lease)
    {
        if (lease is null) return;
        try
        {
            await lease.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 保留态写入失败已由租约自身记录；这里不覆盖 report 的失败原因。
        }
    }

    private static void TryKill(Process? process)
    {
        if (process is null) return;
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                      or NotSupportedException)
        {
        }
    }
}