using System.ComponentModel;
using System.Runtime.Versioning;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         后台槽位追踪器：接收已移交的租约与进程树 Job，按轮询间隔查询外层 Job 的
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" />，直到后台后代全部退出才调用
///         <see cref="ISandboxRuntimeTempSlotLease.RetireAsync" />（整树退出证据成立时回收），查询异常或失败
///         则按证据不足保留槽位。
///     </para>
///     <para>
///         The background slot tracker: it accepts a handed-off lease plus process-tree job, polls the outer job's
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" /> on the poll interval, and only calls
///         <see cref="ISandboxRuntimeTempSlotLease.RetireAsync" /> once every background descendant has exited
///         (reclaiming with whole-tree exit evidence); a failed query retains the slot for missing evidence.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         每个入口一个后台循环，循环异常自行捕获，绝不产生未观察的 Task 异常；追踪器在入口完成时释放进程树
///         Job 句柄。宿主正常退出前由 <see cref="HandOffAllAsync" /> 暂停全部循环，并把继续追踪所需的 Job 句柄与
///         租约锁句柄复制给接续进程（reaper）；交接提交后宿主释放本地 Job 与锁副本，租约不再写磁盘状态，目录
///         由接续进程在确认整树退出后回收。宿主自身退出、PID 消失或本地锁被释放都不构成整树退出证据。宿主异常
///         退出或交接失败时落盘状态停留在 <see cref="SandboxRuntimeTempSlotState.BackgroundOccupied" /> 而锁由 OS
///         释放，后续 acquire 按"租约声称在用但锁空闲"保留该槽位——这正是 fail-closed 的预期行为。
///     </para>
///     <para>
///         One background loop runs per entry, exceptions inside the loop are caught by the loop itself so no
///         unobserved task exception is ever produced, and the process-tree job handle is released when the entry
///         completes. Before a normal host exit <see cref="HandOffAllAsync" /> pauses every loop and duplicates the
///         job handle plus the lease lock handle into a continuation process (the reaper). Once the hand-off is
///         committed the host releases its local job and lock copies, the lease writes no lease state, and the
///         continuation process reclaims the directory after confirming whole-tree exit. The host's own exit, a
///         vanished PID, or a released local lock never counts as whole-tree exit evidence. After an abnormal exit or
///         a failed hand-off the persisted state stays
///         <see cref="SandboxRuntimeTempSlotState.BackgroundOccupied" /> while the OS releases the lock, and a later
///         acquire retains that slot as "the lease claims use while the lock is free" — the intended fail-closed
///         behavior.
///     </para>
///     <para>
///         追踪本身没有最大时长上限：按设计"普通 Shell 的后台后代可以长期占用槽位"，循环只在
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" /> 变为 0、查询失败、暂停请求或宿主进程结束时结束；
///         因此不存在"追踪超时"分支，槽位也不会因为有后台后代而提前降级为保留态。
///     </para>
///     <para>
///         Tracking has no maximum duration by design: an ordinary shell's background descendants may occupy the slot
///         indefinitely, so the loop ends only when
///         <see cref="SandboxProcessTreeJob.ActiveProcesses" /> reaches zero, a query fails, a pause is requested, or
///         the host process exits. There is therefore no "tracking timeout" branch, and a slot is never prematurely
///         degraded to retained just because a background descendant is alive.
///     </para>
/// </remarks>
internal sealed class SandboxRuntimeTempSlotBackgroundTracker
{
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     <para>交接阶段查询后台后代的轮询间隔（约 50ms），与常规追踪间隔相互独立。</para>
    ///     <para>
    ///         The poll interval used while handing off (about 50 ms), independent of the regular tracking interval.
    ///     </para>
    /// </summary>
    private static readonly TimeSpan HandOffPollInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>
    ///     <para>等待在途追踪循环响应暂停请求的上界；超时则不接管该循环，保持原状。</para>
    ///     <para>
    ///         The bound for waiting until an in-flight tracking loop observes the pause request; a timeout leaves that
    ///         loop untouched.
    ///     </para>
    /// </summary>
    private static readonly TimeSpan LoopExitTimeout = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<string, SandboxRuntimeTempSlotBackgroundTracker> SharedTrackers =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly object SharedTrackersGate = new();

    private readonly Dictionary<ISandboxRuntimeTempSlotLease, TrackedLease> _entries =
        new(ReferenceEqualityComparer.Instance);

    private readonly object   _gate = new();
    private readonly TimeSpan _pollInterval;
    private          bool     _shutdown;

    /// <summary>
    ///     <para>
    ///         创建追踪器；<paramref name="pollInterval" /> 为空时使用
    ///         <see cref="DefaultPollInterval" />，非正值拒绝。测试可自建实例以缩短轮询间隔。
    ///     </para>
    ///     <para>
    ///         Creates a tracker; a null <paramref name="pollInterval" /> uses
    ///         <see cref="DefaultPollInterval" /> and non-positive values are refused. Tests may build their own
    ///         instance to shorten the poll interval.
    ///     </para>
    /// </summary>
    /// <param name="sandboxHome">
    ///     <para>
    ///         可选的沙箱 home：退出交接需要它推导元数据目录；为 null 时追踪照常工作，但退出交接只能按失败处理
    ///         （保留槽位）。
    ///     </para>
    ///     <para>
    ///         The optional sandbox home needed by the shutdown hand-off to derive the metadata directory; when null,
    ///         tracking still works but the shutdown hand-off can only fail closed (retain the slot).
    ///     </para>
    /// </param>
    internal SandboxRuntimeTempSlotBackgroundTracker(TimeSpan? pollInterval = null, string? sandboxHome = null)
    {
        var interval = pollInterval ?? DefaultPollInterval;
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), interval,
                                                  "The background tracker poll interval must be positive.");

        _pollInterval = interval;
        SandboxHome   = sandboxHome;
    }

    /// <summary>
    ///     <para>
    ///         返回按规范化 <c>sandboxHome</c> 键控的进程内单例：先解析目录最终落点（junction/8.3 别名收敛），
    ///         再 <see cref="Path.GetFullPath" /> 绝对化、去尾部分隔符并大写；因此同一 home 的不同词法形态共用
    ///         一个追踪器，进程存活期复用。
    ///     </para>
    ///     <para>
    ///         Returns the in-process singleton keyed by the canonical <c>sandboxHome</c>: the directory's final
    ///         location is resolved first (converging junction and 8.3 aliases), then absolutized with
    ///         <see cref="Path.GetFullPath" />, trailing separators trimmed, and upper-cased, so different lexical
    ///         forms of one home share a tracker that lives as long as the process.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotBackgroundTracker ForHome(string sandboxHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        var canonicalHome = CanonicalHomePath(sandboxHome);
        var key           = canonicalHome.ToUpperInvariant();
        lock (SharedTrackersGate)
        {
            if (!SharedTrackers.TryGetValue(key, out var tracker))
            {
                tracker = new SandboxRuntimeTempSlotBackgroundTracker(sandboxHome: canonicalHome);
                SharedTrackers.Add(key, tracker);
            }

            return tracker;
        }
    }

    /// <summary>
    ///     <para>
    ///         快照当前仍有待处理入口的共享追踪器，供宿主退出前的统一交接遍历；无待处理入口的实例不返回。
    ///     </para>
    ///     <para>
    ///         Snapshots the shared trackers that still have pending entries for the host-shutdown hand-off sweep;
    ///         instances without pending entries are omitted.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<SandboxRuntimeTempSlotBackgroundTracker> SnapshotForShutdown()
    {
        lock (SharedTrackersGate)
            return SharedTrackers.Values.Where(tracker => tracker.PendingCount > 0).ToArray();
    }

    /// <summary>
    ///     <para>当前仍在追踪中的入口数，供诊断与测试。</para>
    ///     <para>The number of entries still being tracked, for diagnostics and tests.</para>
    /// </summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate) return _entries.Count;
        }
    }

    /// <summary>
    ///     <para>
    ///         该追踪器键控的沙箱 home（规范绝对路径）；退出交接据此推导租约元数据目录，为 null 时交接失败。
    ///     </para>
    ///     <para>
    ///         The sandbox home this tracker is keyed by (a canonical absolute path); the shutdown hand-off derives
    ///         the lease metadata directory from it and fails when it is null.
    ///     </para>
    /// </summary>
    internal string? SandboxHome { get; }

    /// <summary>
    ///     <para>
    ///         接管一个租约与进程树 Job 并立即返回（不阻塞调用线程）；同一租约重复移交抛
    ///         <see cref="InvalidOperationException" />，绝不启动第二个循环。
    ///     </para>
    ///     <para>
    ///         Takes over one lease and process-tree job and returns immediately without blocking the caller;
    ///         handing the same lease over twice throws <see cref="InvalidOperationException" /> instead of starting a
    ///         second loop.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>该追踪器已开始宿主退出交接，不能再接管新的租约；或该租约已被本追踪器接管。</para>
    ///     <para>
    ///         The tracker already started its host-shutdown hand-off and cannot take over new leases; or this lease is
    ///         already tracked by this tracker.
    ///     </para>
    /// </exception>
    internal void Track(ISandboxRuntimeTempSlotLease lease, SandboxProcessTreeJob processTree)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(processTree);

        var entry = new TrackedLease(lease, processTree);
        lock (_gate)
        {
            if (_shutdown)
                throw new InvalidOperationException(
                    "The runtime temp slot background tracker already handed its leases off for host shutdown and " +
                    "cannot take over new leases.");

            if (!_entries.TryAdd(lease, entry))
                throw new InvalidOperationException(
                    $"The runtime temp slot lease for slot {lease.SlotIndex} is already tracked by this background " +
                    "tracker.");

            try
            {
                entry.Task = Task.Run(() => RunAsync(entry), CancellationToken.None);
            }
            catch
            {
                // 后台循环启动失败：撤销登记，避免 PendingCount 永久 +1 且该租约再也不能被移交。
                _entries.Remove(lease);
                throw;
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         宿主正常退出前的交接：暂停全部追踪循环后，按共享预算的剩余排空等待本入口的后台后代清空；清空则按整树
    ///         退出证据回收，查询异常、等待到期或握手预算耗尽则把 Job 与锁句柄交给接续进程或落保留态。任何失败路径
    ///         都保留槽位，绝不把"宿主即将退出"当成整树退出证据。重复调用是幂等无操作。
    ///     </para>
    ///     <para>
    ///         The hand-off performed before a normal host exit: after pausing every tracking loop, this entry's
    ///         background descendants are given the shared budget's remaining drain wait to exit; a drained tree is
    ///         reclaimed with whole-tree exit evidence, while a query failure, wait expiry, or exhausted handshake
    ///         allowance hands the job and lock handles to the continuation process or retains the slot. Every failure
    ///         path retains the slot, and "the host is about to exit" is never accepted as whole-tree exit evidence.
    ///         Repeated calls are idempotent no-ops.
    ///     </para>
    /// </summary>
    /// <param name="budget">
    ///     <para>
    ///         本次退出交接共享的排空等待与握手预算；各入口只消费同一份剩余量，不重新起算。
    ///     </para>
    ///     <para>
    ///         The drain wait and handshake budget shared by this shutdown hand-off; every entry consumes the same
    ///         remaining allowance instead of restarting it.
    ///     </para>
    /// </param>
    /// <param name="launch">
    ///     <para>接续进程的启动描述。</para>
    ///     <para>The launch descriptor of the continuation process.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>仅在开始处理下一个入口前生效；单个入口的交接由共享预算与内部期限约束。</para>
    ///     <para>
    ///         Honored only before the next entry starts; one entry's hand-off is bounded by the shared budget and
    ///         internal deadlines.
    ///     </para>
    /// </param>
    [SupportedOSPlatform("windows")]
    internal async Task<SandboxRuntimeTempSlotShutdownCounts> HandOffAllAsync(
        SandboxRuntimeTempSlotShutdownBudget budget, SandboxRuntimeTempSlotReaperLaunch launch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(launch);
        // 先响应取消：尚未接管任何入口时不得把追踪器标记为已关闭，否则后续真正的退出交接会变成空操作。
        cancellationToken.ThrowIfCancellationRequested();

        TrackedLease[] entries;
        lock (_gate)
        {
            if (_shutdown) return default;

            // 设置后 Track 一律拒绝：快照与"禁止新入口"必须在同一把门内完成，否则新入口会漏出交接。
            _shutdown = true;
            entries   = [.. _entries.Values];
        }

        var reclaimed = 0;
        var handedOff = 0;
        var retained  = 0;
        var failed    = 0;
        var already   = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            entry.RequestPause();
            if (!await WaitForLoopExitAsync(entry).ConfigureAwait(false))
            {
                // 绝不抢仍在运行的循环：原状保留，宿主退出后由证据规则把该槽位保留为 Retained。
                failed++;
                retained++;
                SandboxDiagnosticLog.Event(
                    "runtime-tmp-slot-tracker", $"handoff-loop-timeout slot={entry.Lease.SlotIndex}");
                continue;
            }

            if (!entry.PausedForHandoff)
            {
                // 循环在观察暂停前已自然终结（已回收或已保留），交接不再重复终结该租约。
                already++;
                continue;
            }

            var counts = await FinishPausedEntryAsync(entry, budget, launch).ConfigureAwait(false);
            reclaimed += counts.Reclaimed;
            handedOff += counts.HandedOff;
            retained  += counts.Retained;
            failed    += counts.Failed;
            already   += counts.AlreadyCompleted;
        }

        return new SandboxRuntimeTempSlotShutdownCounts(reclaimed, handedOff, retained, failed, already);
    }

    /// <summary>
    ///     <para>
    ///         在期限内等待当前全部入口完成；超时抛 <see cref="TimeoutException" /> 并给出仍在追踪的入口数，
    ///         等待被取消抛 <see cref="OperationCanceledException" />，两者都不被吞掉。仅供测试使用。
    ///     </para>
    ///     <para>
    ///         Waits the bounded time for every current entry to finish; a timeout throws
    ///         <see cref="TimeoutException" /> with the number of entries still tracked, and cancelling the wait
    ///         throws <see cref="OperationCanceledException" /> — neither is swallowed. Tests only.
    ///     </para>
    /// </summary>
    internal async Task DrainAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "The drain timeout must be non-negative.");

        Task[] pending;
        lock (_gate) pending = _entries.Values.Select(entry => entry.Task).ToArray();
        if (pending.Length == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        try
        {
            await Task.WhenAll(pending).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"The runtime temp slot background tracker still has {PendingCount} of {pending.Length} tracked " +
                $"lease(s) pending after {timeout.TotalMilliseconds} ms.");
        }
    }

    private async Task RunAsync(TrackedLease entry)
    {
        var pausedForHandoff = false;
        try
        {
            while (true)
            {
                if (entry.PauseRequested)
                {
                    // 暂停：不 Retire、不释放 Job/租约，所有权交给宿主退出前的 shutdown 交接。
                    pausedForHandoff = true;
                    return;
                }

                int activeProcesses;
                try
                {
                    activeProcesses = entry.ProcessTree.ActiveProcesses;
                }
                catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException
                                              or InvalidOperationException)
                {
                    SandboxDiagnosticLog.Event(
                        "runtime-tmp-slot-tracker",
                        $"query-failed slot={entry.Lease.SlotIndex} type={ex.GetType().Name} message='{ex.Message}'");
                    await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
                    return;
                }

                if (activeProcesses == 0)
                {
                    await TryRetireAsync(entry, wholeTreeExitConfirmed: true).ConfigureAwait(false);
                    return;
                }

                await Task.Delay(_pollInterval, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // 兜底：后台循环必须自行捕获全部异常，不得产生未观察的 Task 异常；证据不足按保留态收尾。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-tracker",
                $"loop-failed slot={entry.Lease.SlotIndex} type={ex.GetType().Name} message='{ex.Message}'");
            await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
        }
        finally
        {
            if (pausedForHandoff)
            {
                // 暂停退出：入口保留登记，Job 与租约由 HandOffAllAsync 继续持有/交接。
                entry.MarkPausedForHandoff();
            }
            else
            {
                lock (_gate) _entries.Remove(entry.Lease);
                TryDisposeProcessTree(entry.ProcessTree, entry.Lease.SlotIndex);
            }

            entry.Completion.TrySetResult();
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<SandboxRuntimeTempSlotShutdownCounts> FinishPausedEntryAsync(
        TrackedLease entry, SandboxRuntimeTempSlotShutdownBudget budget, SandboxRuntimeTempSlotReaperLaunch launch)
    {
        var slotIndex = entry.Lease.SlotIndex;
        while (true)
        {
            int activeProcesses;
            try
            {
                activeProcesses = entry.ProcessTree.ActiveProcesses;
            }
            catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException or InvalidOperationException)
            {
                SandboxDiagnosticLog.Event(
                    "runtime-tmp-slot-tracker",
                    $"handoff-query-failed slot={slotIndex} type={ex.GetType().Name} message='{ex.Message}'");
                await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
                CompleteEntry(entry);
                // 查询失败既无法证明整树退出，也必须留下失败诊断：保留与失败同时计数。
                return new SandboxRuntimeTempSlotShutdownCounts(0, 0, 1, 1, 0);
            }

            if (activeProcesses == 0)
            {
                await TryRetireAsync(entry, wholeTreeExitConfirmed: true).ConfigureAwait(false);
                var state = entry.Lease.State;
                CompleteEntry(entry);
                // active==0 但回收未回到 Free：槽位被保留，且这是一次未完成的回收，必须同时记失败。
                return state == SandboxRuntimeTempSlotState.Free
                    ? new SandboxRuntimeTempSlotShutdownCounts(1, 0, 0, 0, 0)
                    : new SandboxRuntimeTempSlotShutdownCounts(0, 0, 1, 1, 0);
            }

            // 共享预算只递减不重置：前一个入口用掉的排空时间不会在本入口重新起算。
            var remaining = budget.RemainingWait;
            if (remaining <= TimeSpan.Zero) break;

            await Task.Delay(remaining < HandOffPollInterval ? remaining : HandOffPollInterval, CancellationToken.None)
                      .ConfigureAwait(false);
        }

        var sandboxHome = SandboxHome;
        if (sandboxHome is null)
        {
            SandboxDiagnosticLog.Event("runtime-tmp-slot-tracker", $"handoff-home-unknown slot={slotIndex}");
            await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
            CompleteEntry(entry);
            return new SandboxRuntimeTempSlotShutdownCounts(0, 0, 1, 1, 0);
        }

        if (budget.RemainingHandshake <= TimeSpan.Zero)
        {
            // 共享握手预算已耗尽：不再启动接续进程，按失败保留槽位（fail-closed）。
            SandboxDiagnosticLog.Event("runtime-tmp-slot-tracker", $"handshake-budget-exhausted slot={slotIndex}");
            await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
            CompleteEntry(entry);
            return new SandboxRuntimeTempSlotShutdownCounts(0, 0, 1, 1, 0);
        }

        SandboxRuntimeTempSlotHandoffOutcome outcome;
        try
        {
            outcome = await SandboxRuntimeTempSlotShutdownHandoff
                            .TryHandOffAsync(sandboxHome, entry.Lease, entry.ProcessTree, launch, budget,
                                             CancellationToken.None)
                            .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception
                                      or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            // 交接过程中的意外错误同样按失败处理：绝不把"宿主即将退出"当成整树退出证据。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-tracker",
                $"handoff-failed slot={slotIndex} type={ex.GetType().Name} message='{ex.Message}'");
            outcome = SandboxRuntimeTempSlotHandoffOutcome.Failed;
        }

        if (outcome == SandboxRuntimeTempSlotHandoffOutcome.HandedOff)
        {
            // 交接已提交：只释放宿主侧本地副本；租约与目录归接续进程，本进程不再 Retire 或写磁盘状态。
            entry.MarkAbandoned();
            lock (_gate) _entries.Remove(entry.Lease);
            var cleanupFailure = await TryReleaseHandedOffLocalHandlesAsync(entry).ConfigureAwait(false);
            if (cleanupFailure is null)
                return new SandboxRuntimeTempSlotShutdownCounts(0, 1, 0, 0, 0);

            // 清理失败不回滚已提交的交接，也不把已归接续进程的槽位记成 Retained。
            return new SandboxRuntimeTempSlotShutdownCounts(0, 1, 0, 1, 0);
        }

        await TryRetireAsync(entry, wholeTreeExitConfirmed: false).ConfigureAwait(false);
        CompleteEntry(entry);
        return new SandboxRuntimeTempSlotShutdownCounts(0, 0, 1, 1, 0);
    }

    private static async Task<bool> WaitForLoopExitAsync(TrackedLease entry)
    {
        try
        {
            await entry.Completion.Task.WaitAsync(LoopExitTimeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private static async Task TryRetireAsync(TrackedLease entry, bool wholeTreeExitConfirmed)
    {
        try
        {
            await entry.Lease.RetireAsync(wholeTreeExitConfirmed, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 追踪器没有调用方可上抛：记录诊断后结束该入口，落盘状态由租约自身保留为 Retained。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-tracker",
                $"retire-failed slot={entry.Lease.SlotIndex} confirmed={wholeTreeExitConfirmed} " +
                $"type={ex.GetType().Name} message='{ex.Message}'");
        }
    }

    private static async Task<Exception?> TryReleaseHandedOffLocalHandlesAsync(TrackedLease entry)
    {
        Exception? failure = null;
        try
        {
            await entry.Lease.ReleaseLocalHandlesAfterHandoffAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // SafeHandle 的 Dispose 幂等；即使另一路径已释放，也不让这里的重复清理改变交接结论。
        try
        {
            entry.ProcessTree.Dispose();
        }
        catch (Exception ex)
        {
            failure ??= ex;
        }

        if (failure is not null)
        {
            failure.Data["runtime-tmp-slot"] = entry.Lease.SlotIndex;
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-tracker",
                $"handoff-local-cleanup-failed slot={entry.Lease.SlotIndex} type={failure.GetType().Name} " +
                $"message='{failure.Message}'");
        }

        return failure;
    }

    private void CompleteEntry(TrackedLease entry)
    {
        // 已交接入口的本地副本在 HandedOff 分支释放：这里不再释放 Job，也不重复终结租约。
        if (entry.Abandoned) return;

        lock (_gate) _entries.Remove(entry.Lease);
        TryDisposeProcessTree(entry.ProcessTree, entry.Lease.SlotIndex);
    }

    private static void TryDisposeProcessTree(SandboxProcessTreeJob processTree, int slotIndex)
    {
        try
        {
            processTree.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or ObjectDisposedException or InvalidOperationException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-tracker", $"job-dispose-failed slot={slotIndex} type={ex.GetType().Name}");
        }
    }

    private static string CanonicalHomePath(string sandboxHome)
    {
        var finalPath = SandboxFinalPathResolver.TryGetFinalPath(sandboxHome);
        var fullPath  = Path.GetFullPath(finalPath ?? sandboxHome);
        return Path.TrimEndingDirectorySeparator(fullPath);
    }

    private sealed class TrackedLease(ISandboxRuntimeTempSlotLease lease, SandboxProcessTreeJob processTree)
    {
        private int _pauseRequested;

        internal ISandboxRuntimeTempSlotLease Lease { get; } = lease;

        internal SandboxProcessTreeJob ProcessTree { get; } = processTree;

        internal Task Task { get; set; } = Task.CompletedTask;

        /// <summary>
        ///     <para>追踪循环退出时完成；交接据此判断在途循环是否已停止，绝不等第二个循环。</para>
        ///     <para>
        ///         Completes when the tracking loop exits; the hand-off uses it to observe that the in-flight loop
        ///         stopped instead of starting a second one.
        ///     </para>
        /// </summary>
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool PauseRequested => Volatile.Read(ref _pauseRequested) != 0;

        /// <summary>
        ///     <para>循环因暂停请求退出（未终结租约），Job 与租约所有权仍在追踪器。</para>
        ///     <para>
        ///         The loop exited on a pause request without finalizing the lease, so the tracker still owns the job
        ///         and the lease.
        ///     </para>
        /// </summary>
        internal bool PausedForHandoff { get; private set; }

        /// <summary>
        ///     <para>入口已交接成功：本地副本由 HandedOff 分支释放，之后不得再 Retire 或写磁盘状态。</para>
        ///     <para>
        ///         The entry was handed off successfully: its local copies are released by the HandedOff branch, and
        ///         the lease must never be retired again or write lease state.
        ///     </para>
        /// </summary>
        internal bool Abandoned { get; private set; }

        internal void RequestPause() => Volatile.Write(ref _pauseRequested, 1);

        internal void MarkPausedForHandoff() => PausedForHandoff = true;

        internal void MarkAbandoned() => Abandoned = true;
    }
}