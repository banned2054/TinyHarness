using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         槽位租约接续进程（reaper）：接受宿主复制的 Job 句柄与租约锁句柄，在确认持有该 Job 后按
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" /> 继续追踪后台后代；整树退出（Job 查询为 0）后写
///         <c>Retiring</c>、回收槽位并落 <c>Free</c>，证据不足一律落 <c>Retained</c>。
///     </para>
///     <para>
///         The slot-lease continuation process (reaper): it accepts the job handle and lease lock handle duplicated by
///         the host and keeps tracking background descendants through
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" /> once it has confirmed it holds that job. When the whole
///         tree exits (the job query reports zero) it writes <c>Retiring</c>, reclaims the slot, and persists
///         <c>Free</c>; missing evidence always persists <c>Retained</c>.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         证据规则：宿主退出、PID 消失或锁被释放都不是整树退出证据，只有本进程从复制句柄查询到
///         <c>ActiveProcesses == 0</c> 才算。全程持有锁句柄直到进程退出，不获取拒读刷新门，也不触碰其他槽位；
///         未收到 commit 时释放句柄退出且不写任何状态（父进程崩溃或交接未完成 → fail-closed）。
///     </para>
///     <para>
///         Evidence rules: a host exit, a vanished PID, or a released lock never counts as whole-tree exit evidence —
///         only <c>ActiveProcesses == 0</c> observed by this process through its duplicated handle does. The lock
///         handle stays open until process exit, the deny-read refresh gate is never acquired, and no other slot is
///         touched; without a commit the handles are released and no state is written (a crashed parent or an
///         incomplete hand-off fails closed).
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotReaper
{
    internal const string CommandName = SandboxRuntimeTempSlotReaperLaunch.CommandName;

    internal static readonly TimeSpan HandlesWaitTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan CommitWaitTimeout  = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan PollInterval       = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan FilePollInterval = TimeSpan.FromMilliseconds(50);

    private const int ArgumentCount = 6;

    /// <summary>
    ///     <para>判断命令行首个参数是否选择接续进程命令。</para>
    ///     <para>Determines whether the first command-line argument selects the continuation command.</para>
    /// </summary>
    internal static bool IsCommandLine(string[] args) =>
        args.Length > 0 && string.Equals(args[0], CommandName, StringComparison.Ordinal);

    /// <summary>
    ///     <para>
    ///         按隐藏命令行分派运行接续进程：先固定沙箱诊断日志（Debug 构建），再把命令之后的参数交给
    ///         <see cref="RunAsync" />；返回该进程的退出码。
    ///     </para>
    ///     <para>
    ///         Dispatches the continuation process from the hidden command line: it initializes the sandbox diagnostic
    ///         log (Debug builds) first, then passes the arguments after the command to <see cref="RunAsync" /> and
    ///         returns that process's exit code.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentException">
    ///     <para>命令行不含任何参数。</para>
    ///     <para>The command line has no arguments.</para>
    /// </exception>
    internal static async Task<int> RunCommandLineAsync(string[] args, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);
        if (args.Length == 0)
            throw new ArgumentException("The continuation command line is empty.", nameof(args));

        // reaper 是脱离宿主的独立进程：单独固定沙箱诊断日志（Debug 构建），否则失败原因只留在已退出宿主的日志里。
        SandboxDiagnosticLog.Initialize();
        return await RunAsync(args[1..], error, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         运行接续进程；参数为 <c>home slotIndex handlesPath ackPath commitPath nonce</c>。返回进程退出码：
    ///         0 表示没有交接需要完成或状态已如实落盘，非 0 表示交接已开始但未能完成状态写回。
    ///     </para>
    ///     <para>
    ///         Runs the continuation process; arguments are
    ///         <c>home slotIndex handlesPath ackPath commitPath nonce</c>. The exit code is zero when no hand-off had
    ///         to be completed or the state was persisted faithfully, and non-zero when a hand-off started but the
    ///         state could not be written back.
    ///     </para>
    /// </summary>
    internal static async Task<int> RunAsync(string[] args, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(error);

        if (!OperatingSystem.IsWindows())
        {
            await TryWriteErrorAsync(error, "The runtime temp slot reaper requires Windows Job Object semantics.")
                      .ConfigureAwait(false);
            return 1;
        }

        if (args.Length != ArgumentCount)
        {
            await TryWriteErrorAsync(
                           error,
                           "The runtime temp slot reaper requires the arguments " +
                           "'<home> <slotIndex> <handlesPath> <ackPath> <commitPath> <nonce>'.")
                       .ConfigureAwait(false);
            return 2;
        }

        var sandboxHome = args[0];
        if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var slotIndex) ||
            slotIndex is < 0 or >= SandboxRuntimeTempSlotLayout.MaximumSlotCount)
        {
            await TryWriteErrorAsync(error, $"The runtime temp slot reaper slot index '{args[1]}' is invalid.")
                          .ConfigureAwait(false);
            return 2;
        }

        var handlesPath = args[2];
        var ackPath     = args[3];
        var commitPath  = args[4];
        var nonce       = args[5];
        if (!Path.IsPathFullyQualified(sandboxHome))
        {
            await TryWriteErrorAsync(error, $"The runtime temp slot reaper sandbox home '{sandboxHome}' is not absolute.")
                          .ConfigureAwait(false);
            return 2;
        }

        var directory = SandboxRuntimeTempSlotLayout.SlotDirectory(sandboxHome, slotIndex);

        SafeFileHandle? jobHandle  = null;
        SafeFileHandle? lockHandle = null;
        try
        {
            var handlesContent = await WaitForFileAsync(handlesPath, HandlesWaitTimeout, cancellationToken)
                                     .ConfigureAwait(false);
            if (handlesContent is null)
            {
                // 宿主未完成交接：没有可继续追踪的句柄，直接退出且不改任何状态（fail-closed）。
                await TryWriteErrorAsync(
                               error,
                               $"No hand-off handles file appeared within " +
                               $"{HandlesWaitTimeout.TotalSeconds}s; nothing to continue.")
                           .ConfigureAwait(false);
                return 0;
            }

            if (!SandboxRuntimeTempSlotHandoffFiles.TryParseHandles(handlesContent, nonce,
                                                                   out var jobValue, out var lockValue))
            {
                await TryWriteAckErrorAsync(ackPath, nonce, "the hand-off handles file is malformed")
                             .ConfigureAwait(false);
                await TryWriteErrorAsync(error, "The hand-off handles file is malformed; no lease state was changed.")
                              .ConfigureAwait(false);
                return 1;
            }

            // 包装继承的数值句柄：所有权归本进程，锁句柄一直持有到进程退出。
            jobHandle  = new SafeFileHandle(new IntPtr(jobValue), ownsHandle: true);
            lockHandle = new SafeFileHandle(new IntPtr(lockValue), ownsHandle: true);
            if (jobHandle.IsInvalid || lockHandle.IsInvalid)
            {
                await TryWriteAckErrorAsync(ackPath, nonce, "the duplicated handles are invalid").ConfigureAwait(false);
                return 1;
            }

            using var processTree = SandboxProcessTreeJob.FromHandle(jobHandle);
            jobHandle = null; // 所有权已转给 processTree

            int activeProcesses;
            try
            {
                activeProcesses = processTree.ActiveProcesses;
            }
            catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException or InvalidOperationException)
            {
                SandboxDiagnosticLog.Event(
                    "runtime-tmp-slot-reaper", $"job-query-failed slot={slotIndex} type={ex.GetType().Name}");
                await TryWriteAckErrorAsync(
                                ackPath, nonce, $"the inherited job cannot be queried ({ex.GetType().Name})")
                            .ConfigureAwait(false);
                await TryWriteErrorAsync(error, $"The inherited job cannot be queried: {ex.Message}")
                              .ConfigureAwait(false);
                return 1;
            }

            var read = await SandboxRuntimeTempSlotLeaseStore.ReadAsync(sandboxHome, slotIndex, cancellationToken)
                                                            .ConfigureAwait(false);
            if (!TryAcceptLease(read, directory, out var record, out var slotRootIdentity, out var rejection))
            {
                await TryWriteAckErrorAsync(ackPath, nonce, rejection).ConfigureAwait(false);
                await TryWriteErrorAsync(error, $"The lease is not eligible for continuation: {rejection}")
                              .ConfigureAwait(false);
                return 1;
            }

            await SandboxRuntimeTempSlotHandoffFiles
                  .WriteAtomicAsync(ackPath,
                                    SandboxRuntimeTempSlotHandoffFiles.FormatReady(
                                        nonce, Environment.ProcessId, activeProcesses),
                                    cancellationToken)
                  .ConfigureAwait(false);

            var commitContent = await WaitForFileAsync(commitPath, CommitWaitTimeout, cancellationToken)
                                    .ConfigureAwait(false);
            if (commitContent is null ||
                !SandboxRuntimeTempSlotHandoffFiles.IsCommit(commitContent, nonce))
            {
                // 没有 commit：父进程崩溃或交接未完成，保持 fail-closed 并释放句柄退出。
                await TryWriteErrorAsync(
                               error,
                               "No matching hand-off commit appeared; the lease stays untouched and the handles " +
                               "are released.")
                           .ConfigureAwait(false);
                return 0;
            }

            // commit 已被本进程读取：父进程不再需要三个握手文件。
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(handlesPath);
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(ackPath);
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(commitPath);

            if (!await WaitForWholeTreeExitAsync(processTree, sandboxHome, slotIndex, record, error, cancellationToken)
                    .ConfigureAwait(false))
            {
                return 1;
            }

            return await RetireReclaimedSlotAsync(
                             sandboxHome, slotIndex, directory, record, slotRootIdentity, error, cancellationToken)
                         .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
                                      or InvalidOperationException or ArgumentException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-reaper",
                $"reaper-failed slot={slotIndex} type={ex.GetType().Name} message='{ex.Message}'");
            await TryWriteErrorAsync(error, $"The runtime temp slot reaper failed: {ex.Message}")
                      .ConfigureAwait(false);
            return 1;
        }
        finally
        {
            // 锁句柄持有到最后：先释放 Job，再释放锁。
            jobHandle?.Dispose();
            lockHandle?.Dispose();
        }
    }

    private static bool TryAcceptLease(
        SandboxRuntimeTempSlotLeaseReadResult read,
        string directory,
        out SandboxRuntimeTempSlotLeaseRecord record,
        out SandboxRuntimeTempSlotIdentity slotRootIdentity,
        out string rejection)
    {
        record           = null!;
        slotRootIdentity = null!;
        rejection        = "";
        if (read.Status != SandboxRuntimeTempSlotLeaseRecordStatus.Valid || read.Record is null)
        {
            rejection = read.Status == SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt
                ? $"the lease record is unusable ({read.CorruptionReason})"
                : "the lease record is missing";
            return false;
        }

        var candidate = read.Record;
        if (read.State != SandboxRuntimeTempSlotState.BackgroundOccupied)
        {
            rejection = $"the lease state is '{candidate.State}' instead of 'BackgroundOccupied'";
            return false;
        }

        if (candidate.SlotRoot is null || candidate.WritableDirectory is null)
        {
            rejection = "the lease record carries no directory identity, so the slot cannot be reclaimed safely";
            return false;
        }

        if (!SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(candidate.CapabilitySid, out _))
        {
            rejection = $"the lease record carries no usable capability SID ('{candidate.CapabilitySid}')";
            return false;
        }

        record = candidate;
        slotRootIdentity = new SandboxRuntimeTempSlotIdentity(
            directory, candidate.SlotRoot.VolumeSerialNumber,
            new UInt128(candidate.SlotRoot.FileIdHigh, candidate.SlotRoot.FileIdLow));
        return true;
    }

    /// <summary>
    ///     <para>
    ///         轮询外层 Job 直到 <c>ActiveProcesses == 0</c>；查询异常写 <c>Retained</c> 并返回 false。没有最大
    ///         时长：普通 Shell 的后台后代允许长期存活。
    ///     </para>
    ///     <para>
    ///         Polls the outer job until <c>ActiveProcesses == 0</c>; a query failure persists <c>Retained</c> and
    ///         returns false. There is no maximum duration: an ordinary shell's background descendants may live on.
    ///     </para>
    /// </summary>
    private static async Task<bool> WaitForWholeTreeExitAsync(
        SandboxProcessTreeJob processTree,
        string sandboxHome,
        int slotIndex,
        SandboxRuntimeTempSlotLeaseRecord record,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                if (processTree.ActiveProcesses == 0) return true;
            }
            catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException or InvalidOperationException)
            {
                SandboxDiagnosticLog.Event(
                    "runtime-tmp-slot-reaper",
                    $"job-query-failed slot={slotIndex} type={ex.GetType().Name} message='{ex.Message}'");
                await TryWriteRetainedAsync(
                                sandboxHome, slotIndex, record,
                                $"the whole-tree exit could not be confirmed: {ex.Message}", error, cancellationToken)
                            .ConfigureAwait(false);
                return false;
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<int> RetireReclaimedSlotAsync(
        string sandboxHome,
        int slotIndex,
        string directory,
        SandboxRuntimeTempSlotLeaseRecord record,
        SandboxRuntimeTempSlotIdentity slotRootIdentity,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        if (!await TryWriteAsync(sandboxHome, slotIndex,
                                 BuildRetiringRecord(slotIndex, record), cancellationToken)
                .ConfigureAwait(false))
        {
            await TryWriteRetainedAsync(
                            sandboxHome, slotIndex, record,
                            "the retirement state could not be persisted before reclamation", error,
                            cancellationToken)
                        .ConfigureAwait(false);
            return 1;
        }

        SandboxRuntimeTempSlotReclaimResult result;
        try
        {
            result = await SandboxRuntimeTempSlotReclaimer.ReclaimAsync(
                               directory, slotRootIdentity, wholeTreeExitConfirmed: true, options: null,
                               cancellationToken)
                           .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-reaper",
                $"reclaim-failed slot={slotIndex} type={ex.GetType().Name} message='{ex.Message}'");
            await TryWriteRetainedAsync(
                            sandboxHome, slotIndex, record, $"the slot reclamation failed: {ex.Message}", error,
                            cancellationToken)
                        .ConfigureAwait(false);
            return 1;
        }

        if (result.Reclaimed)
        {
            return await TryWriteAsync(sandboxHome, slotIndex, BuildFreeRecord(slotIndex, record), cancellationToken)
                       .ConfigureAwait(false)
                ? 0
                : 1;
        }

        var issues = string.Join("; ", result.Issues.Select(issue => $"{issue.Path}: {issue.Reason}"));
        return await TryWriteRetainedAsync(
                         sandboxHome, slotIndex, record,
                         $"the slot directory was not fully reclaimed: {issues}", error, cancellationToken)
                     .ConfigureAwait(false)
            ? 0
            : 1;
    }

    private static SandboxRuntimeTempSlotLeaseRecord BuildRetiringRecord(
        int slotIndex, SandboxRuntimeTempSlotLeaseRecord existing) =>
        new()
        {
            SchemaVersion                = SandboxRuntimeTempSlotLeaseStore.CurrentSchemaVersion,
            SlotIndex                    = slotIndex,
            State                        = SandboxRuntimeTempSlotState.Retiring.ToString(),
            CapabilitySid                = existing.CapabilitySid,
            SlotRoot                     = existing.SlotRoot,
            WritableDirectory            = existing.WritableDirectory,
            // Retiring 的后续判定只看目录身份，owner 保持原记录即可；这里不冒充接续进程身份。
            OwnerProcessId               = existing.OwnerProcessId,
            OwnerCreationTimeUtcFileTime = existing.OwnerCreationTimeUtcFileTime,
            BootId                       = SandboxProvisionLeaseStore.TryReadSystemBootId(),
            RecordedTickCount64          = Environment.TickCount64,
            RetainedReason               = null,
            RecordedAtUtc                = SandboxRuntimeTempSlotLeaseStore.FormatUtcNow()
        };

    private static SandboxRuntimeTempSlotLeaseRecord BuildFreeRecord(
        int slotIndex, SandboxRuntimeTempSlotLeaseRecord existing) =>
        new()
        {
            SchemaVersion                = SandboxRuntimeTempSlotLeaseStore.CurrentSchemaVersion,
            SlotIndex                    = slotIndex,
            State                        = SandboxRuntimeTempSlotState.Free.ToString(),
            // Free 清空目录身份、保留 capability SID（跨租约稳定）。
            CapabilitySid                = existing.CapabilitySid,
            SlotRoot                     = null,
            WritableDirectory            = null,
            OwnerProcessId               = null,
            OwnerCreationTimeUtcFileTime = null,
            BootId                       = SandboxProvisionLeaseStore.TryReadSystemBootId(),
            RecordedTickCount64          = Environment.TickCount64,
            RetainedReason               = null,
            RecordedAtUtc                = SandboxRuntimeTempSlotLeaseStore.FormatUtcNow()
        };

    private static async Task<bool> TryWriteRetainedAsync(
        string sandboxHome,
        int slotIndex,
        SandboxRuntimeTempSlotLeaseRecord existing,
        string reason,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(existing.CapabilitySid, out var capabilitySid);
        var retained = SandboxRuntimeTempSlotLeaseStore.CreateRetainedRecord(
            slotIndex, reason, existing, capabilitySid);
        if (await TryWriteAsync(sandboxHome, slotIndex, retained, cancellationToken).ConfigureAwait(false))
            return true;

        await TryWriteErrorAsync(
                       error,
                       $"The retained state of the runtime temp slot {slotIndex} could not be persisted; the on-disk " +
                       "lease may still claim the slot is usable.")
                   .ConfigureAwait(false);
        return false;
    }

    /// <summary>
    ///     <para>
    ///         尽力把失败说明写到 stderr：宿主已退出时标准流可能已断开，写入失败不得再抛出（退出码已表达结论）。
    ///     </para>
    ///     <para>
    ///         Best-effort failure message on stderr: the standard streams may already be broken because the host
    ///         exited, so a write failure must not throw again (the exit code already carries the outcome).
    ///     </para>
    /// </summary>
    private static async Task TryWriteErrorAsync(TextWriter error, string message)
    {
        try
        {
            await error.WriteLineAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static async Task<bool> TryWriteAsync(
        string sandboxHome,
        int slotIndex,
        SandboxRuntimeTempSlotLeaseRecord record,
        CancellationToken cancellationToken)
    {
        try
        {
            await SandboxRuntimeTempSlotLeaseStore.WriteAsync(sandboxHome, slotIndex, record, cancellationToken)
                                                   .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-reaper",
                $"state-write-failed slot={slotIndex} state={record.State} type={ex.GetType().Name} " +
                $"message='{ex.Message}'");
            return false;
        }
    }

    private static async Task TryWriteAckErrorAsync(string ackPath, string nonce, string reason)
    {
        try
        {
            await SandboxRuntimeTempSlotHandoffFiles
                  .WriteAtomicAsync(ackPath, SandboxRuntimeTempSlotHandoffFiles.FormatError(nonce, reason),
                                    CancellationToken.None)
                  .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-reaper", $"ack-write-failed type={ex.GetType().Name} message='{ex.Message}'");
        }
    }

    private static async Task<string?> WaitForFileAsync(
        string path, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startedAt = Stopwatch.GetTimestamp();
        while (true)
        {
            var content = await SandboxRuntimeTempSlotHandoffFiles.TryReadAsync(path, cancellationToken)
                                                                .ConfigureAwait(false);
            if (content is not null) return content;
            if (Stopwatch.GetElapsedTime(startedAt) >= timeout) return null;

            await Task.Delay(FilePollInterval, cancellationToken).ConfigureAwait(false);
        }
    }
}