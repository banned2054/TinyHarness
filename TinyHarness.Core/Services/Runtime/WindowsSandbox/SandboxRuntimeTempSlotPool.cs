using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         解析出的槽位主体：第一轮共享沙箱组 SID（如 <c>TinyHarnessUsers</c>）与实际沙箱账户 SID。池用前者
///         建立容器与槽位 DACL 的共享写主体，用后者校验 <c>WRITE_RESTRICTED</c> 跨槽写隔离；两者都不得为空。
///     </para>
///     <para>
///         The resolved slot principals: the first-round shared sandbox group SIDs (such as
///         <c>TinyHarnessUsers</c>) and the actual sandbox account SIDs. The pool uses the former for the shared
///         write principals of the container and slot DACLs and the latter to validate <c>WRITE_RESTRICTED</c>
///         cross-slot write isolation; both sets must be non-empty.
///     </para>
/// </summary>
internal sealed record SandboxRuntimeTempSlotPrincipals(
    IReadOnlyList<SecurityIdentifier> SandboxSharedSids,
    IReadOnlyList<SecurityIdentifier> SandboxAccountSids);

/// <summary>
///     <para>
///         槽位状态机：<see cref="Free" /> → <see cref="Initializing" /> → <see cref="Running" /> →（普通 Shell
///         仍有后台后代时）<see cref="BackgroundOccupied" /> → <see cref="Retiring" /> → <see cref="Free" />；
///         任一阶段证据不足都进入终态 <see cref="Retained" />，阶段 2 不提供解除入口。
///     </para>
///     <para>
///         The slot state machine: <see cref="Free" /> → <see cref="Initializing" /> → <see cref="Running" /> →
///         (while an ordinary shell still has background descendants) <see cref="BackgroundOccupied" /> →
///         <see cref="Retiring" /> → <see cref="Free" />; missing evidence at any stage ends in the terminal
///         <see cref="Retained" /> state, which stage 2 offers no way to clear.
///     </para>
/// </summary>
internal enum SandboxRuntimeTempSlotState
{
    Free,
    Initializing,
    Running,
    BackgroundOccupied,
    Retiring,
    Retained
}

/// <summary>
///     <para>
///         有界池在等待期限内没有可用槽位时抛出：消息同时给出容量、在用数与保留数，便于调用方 fail-closed
///         并如实报告，而不是把池耗尽伪装成启动失败。
///     </para>
///     <para>
///         Thrown when the bounded pool produced no usable slot within the wait deadline: the message carries the
///         capacity, in-use count, and retained count so callers fail closed and report honestly instead of
///         disguising pool exhaustion as a launch failure.
///     </para>
/// </summary>
internal sealed class SandboxRuntimeTempSlotPoolExhaustedException : InvalidOperationException
{
    internal SandboxRuntimeTempSlotPoolExhaustedException(
        string sandboxHome, int capacity, int inUseCount, int retainedCount, TimeSpan waited)
        : base(BuildMessage(sandboxHome, capacity, inUseCount, retainedCount, waited))
    {
        SandboxHome   = sandboxHome;
        Capacity      = capacity;
        InUseCount    = inUseCount;
        RetainedCount = retainedCount;
    }

    /// <summary>
    ///     <para>池所属的 <c>sandboxHome</c>。</para>
    ///     <para>The <c>sandboxHome</c> the pool belongs to.</para>
    /// </summary>
    internal string SandboxHome { get; }

    /// <summary>
    ///     <para>池容量。</para>
    ///     <para>The pool capacity.</para>
    /// </summary>
    internal int Capacity { get; }

    /// <summary>
    ///     <para>最后一次扫描时槽位锁被占用的数量。</para>
    ///     <para>The number of slots whose lock was held during the last scan.</para>
    /// </summary>
    internal int InUseCount { get; }

    /// <summary>
    ///     <para>最后一次扫描时因证据不足被保留的数量。</para>
    ///     <para>The number of slots retained for missing evidence during the last scan.</para>
    /// </summary>
    internal int RetainedCount { get; }

    private static string BuildMessage(
        string sandboxHome, int capacity, int inUseCount, int retainedCount, TimeSpan waited) =>
        $"No runtime temp slot for sandbox home '{sandboxHome}' became available within {FormatWaited(waited)} " +
        $"(capacity {capacity}, in use {inUseCount}, retained {retainedCount}). Retained slots are never reused " +
        "because the process-tree exit evidence for their previous occupant is missing.";

    private static string FormatWaited(TimeSpan waited)
    {
        var seconds = waited.TotalSeconds;
        return seconds >= 1 && Math.Abs(seconds - Math.Round(seconds)) < 0.001
            ? $"{(int)Math.Round(seconds)}s"
            : $"{seconds.ToString("0.###", CultureInfo.InvariantCulture)}s";
    }
}

/// <summary>
///     <para>
///         有界槽位池的读取面：按主体分配租约，等待与取消语义由实现决定。池本身不获取拒读刷新门。
///     </para>
///     <para>
///         The reading surface of the bounded slot pool: leases are allocated per principals, with waiting and
///         cancellation semantics owned by the implementation. The pool never acquires the deny-read refresh gate.
///     </para>
/// </summary>
internal interface ISandboxRuntimeTempSlotPool
{
    /// <summary>
    ///     <para>池所属的规范 <c>sandboxHome</c>。</para>
    ///     <para>The canonical <c>sandboxHome</c> of the pool.</para>
    /// </summary>
    string SandboxHome { get; }

    /// <summary>
    ///     <para>池容量（可并发占用的槽位上限）。</para>
    ///     <para>The pool capacity (the maximum number of concurrently occupied slots).</para>
    /// </summary>
    int Capacity { get; }

    /// <summary>
    ///     <para>
    ///         在期限内分配一个可用槽位租约。期限预算同时约束扫描与等待：预算到期抛
    ///         <see cref="SandboxRuntimeTempSlotPoolExhaustedException" />，只有调用方取消才抛
    ///         <see cref="OperationCanceledException" />；两者绝不混淆，同时发生时调用方取消优先。
    ///     </para>
    ///     <para>
    ///         Allocates one usable slot lease within the deadline. The deadline budget covers both scanning and
    ///         waiting: budget expiry throws <see cref="SandboxRuntimeTempSlotPoolExhaustedException" />, while only
    ///         caller cancellation throws <see cref="OperationCanceledException" />; the two are never conflated and
    ///         caller cancellation wins when both coincide.
    ///     </para>
    /// </summary>
    /// <param name="principals">
    ///     <para>槽位主体：非空共享沙箱组 SID 与实际沙箱账户 SID。</para>
    ///     <para>The slot principals: non-empty shared sandbox group SIDs and actual sandbox account SIDs.</para>
    /// </param>
    /// <param name="waitTimeout">
    ///     <para>
    ///         等待可用槽位的期限。零或负值（负值按零处理）表示<em>只尝试一轮扫描</em>：该轮无条件执行且不等待，
    ///         找到租约即返回（即便本轮已耗时），否则立即以池耗尽失败；<b>不</b>表示无限等待。正值时用单调时钟
    ///         累计已用时间，每轮扫描与轮询等待共享同一份剩余预算；已用时间达到期限后不再开启新一轮、也不再交出
    ///         租约（扫描中过期取得的租约先安全回收），只以池耗尽报告。到期后允许必要的同步原生 I/O 与租约收尾
    ///         超出预算。
    ///     </para>
    ///     <para>
    ///         The deadline for a usable slot. Zero or a negative value (negatives are treated as zero) means
    ///         <em>one scan attempt only</em>: that round always runs without waiting, a lease found by it is returned
    ///         even if the round took time, and otherwise it fails with pool exhaustion immediately — it does <b>not</b>
    ///         mean waiting forever. A positive value accumulates elapsed time on a monotonic clock, and every scan
    ///         round and poll wait shares the same remaining budget; once elapsed time reaches the deadline no new round
    ///         starts and no lease is handed out (a lease that expired during the scan is safely reclaimed first), with
    ///         only pool exhaustion reported. After expiry, necessary synchronous native I/O and lease teardown may
    ///         exceed the budget.
    ///     </para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>
    ///         取消令牌：在扫描步骤、预算令牌与等待中生效；调用方取消原样传播为
    ///         <see cref="OperationCanceledException" />，绝不折算成池耗尽。取消即使落在
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> 记录落盘之后、租约交付之前也生效：池先按整树已退出
    ///         回收该尚未使用的租约（释放锁并回到 Free），再抛出取消异常，绝不把已取消的租约交给调用方。
    ///     </para>
    ///     <para>
    ///         Cancellation token honored during scan steps, budget tokens, and waits; caller cancellation propagates
    ///         unchanged as <see cref="OperationCanceledException" /> and is never converted into pool exhaustion.
    ///         Cancellation is honored even between the <see cref="SandboxRuntimeTempSlotState.Running" /> record
    ///         write and lease delivery: the pool retires that unused lease as a confirmed whole-tree exit (releasing
    ///         the lock and returning the slot to <see cref="SandboxRuntimeTempSlotState.Free" />) before throwing the
    ///         cancellation, and never hands the lease out.
    ///     </para>
    /// </param>
    Task<ISandboxRuntimeTempSlotLease> AcquireAsync(
        SandboxRuntimeTempSlotPrincipals principals, TimeSpan waitTimeout, CancellationToken cancellationToken);
}

/// <summary>
///     <para>
///         一个已占用槽位的租约：槽位索引、槽位定义、永久 capability SID、当前状态与其它槽位的 capability
///         SID。租约持有跨进程锁直到被终结；终结必须恰好发生一次，重复调用收敛为无操作。
///     </para>
///     <para>
///         The lease of one occupied slot: slot index, slot definition, permanent capability SID, current state, and
///         the other slots' capability SIDs. The lease holds the cross-process lock until it is finalized; exactly
///         one finalization takes effect and repeated calls converge to no-ops.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         所有权规则：<see cref="HandOffToBackgroundAsync" /> 之后租约归后台追踪器，backend 不得再调用
///         <see cref="RetireAsync" /> 或 <see cref="DisposeAsync" />。宿主退出交接成功后，追踪器调用
///         <see cref="ReleaseLocalHandlesAfterHandoffAsync" /> 释放宿主进程的本地锁副本；租约进入终态后不再写
///         磁盘状态，目录回收由接续进程完成，<see cref="RetireAsync" /> 与 <see cref="DisposeAsync" /> 均为
///         安全 no-op。
///     </para>
///     <para>
///         Ownership rule: after <see cref="HandOffToBackgroundAsync" /> the lease belongs to the background tracker
///         and the backend must not call <see cref="RetireAsync" /> or <see cref="DisposeAsync" /> again. Once the
///         shutdown hand-off succeeds, the tracker calls <see cref="ReleaseLocalHandlesAfterHandoffAsync" /> to release
///         the host process's local lock copy; the lease then enters a terminal state that writes no lease state, the
///         continuation process reclaims the directory, and <see cref="RetireAsync" /> and <see cref="DisposeAsync" />
///         become safe no-ops.
///     </para>
/// </remarks>
internal interface ISandboxRuntimeTempSlotLease : IAsyncDisposable
{
    /// <summary>
    ///     <para>槽位索引。</para>
    ///     <para>The slot index.</para>
    /// </summary>
    int SlotIndex { get; }

    /// <summary>
    ///     <para>槽位定义（目录、两个目录身份与 DACL 模板）。</para>
    ///     <para>The slot definition (directories, both directory identities, and the DACL template).</para>
    /// </summary>
    SandboxRuntimeTempSlot Slot { get; }

    /// <summary>
    ///     <para>本槽位永久持久化的 capability SID；Free 后仍保留，因此跨租约稳定。</para>
    ///     <para>
    ///         The capability SID permanently persisted for this slot; it survives <c>Free</c> and is therefore
    ///         stable across leases.
    ///     </para>
    /// </summary>
    SecurityIdentifier CapabilitySid { get; }

    /// <summary>
    ///     <para>租约当前状态。</para>
    ///     <para>The current lease state.</para>
    /// </summary>
    SandboxRuntimeTempSlotState State { get; }

    /// <summary>
    ///     <para>其它槽位已持久化的 capability SID，供 spawn 前跨槽写隔离校验。</para>
    ///     <para>
    ///         The capability SIDs persisted by other slots, used by the pre-spawn cross-slot write isolation
    ///         validation.
    ///     </para>
    /// </summary>
    IReadOnlyList<SecurityIdentifier> ForeignCapabilitySids { get; }

    /// <summary>
    ///     <para>
    ///         把租约与进程树 Job 移交后台追踪器并落 <see cref="SandboxRuntimeTempSlotState.BackgroundOccupied" />；
    ///         移交后所有权归追踪器。移交发布与终结互斥：若另一终结者已经赢下并完成（或正在完成）终结，本调用抛
    ///         <see cref="InvalidOperationException" /> 而不是把已回收的槽位写回后台占用；重复移交同一租约是幂等
    ///         无操作。
    ///     </para>
    ///     <para>
    ///         Hands the lease and process-tree job to the background tracker and persists
    ///         <see cref="SandboxRuntimeTempSlotState.BackgroundOccupied" />; ownership transfers to the tracker.
    ///         Publishing the hand-off is mutually exclusive with finalization: if another finalizer already won and
    ///         finished (or is finishing), this call throws <see cref="InvalidOperationException" /> instead of writing
    ///         a reclaimed slot back to background-occupied; repeating the hand-off for the same lease is an
    ///         idempotent no-op.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>该租约已被终结（或正在被终结），移交会导致状态回退。</para>
    ///     <para>The lease was already finalized (or is being finalized), so handing it off would roll the state back.</para>
    /// </exception>
    Task HandOffToBackgroundAsync(SandboxProcessTreeJob processTree, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>
    ///         终结租约：整树退出证据为 true 时尝试回收，只有真正回收成功才回到
    ///         <see cref="SandboxRuntimeTempSlotState.Free" />，否则保留；证据为 false 时直接保留。宿主退出交接
    ///         成功并释放本地句柄后，本调用是 no-op，不得写磁盘状态或干扰接续进程。
    ///     </para>
    ///     <para>
    ///         Finalizes the lease: with whole-tree exit evidence it attempts reclamation and only a confirmed
    ///         reclamation returns the slot to <see cref="SandboxRuntimeTempSlotState.Free" />, otherwise it stays
    ///         retained; without evidence the slot is retained directly. After a successful shutdown hand-off and
    ///         local-handle release this call is a no-op that writes no lease state and never disturbs the
    ///         continuation process.
    ///     </para>
    /// </summary>
    Task RetireAsync(bool wholeTreeExitConfirmed, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>
    ///         仅在成功交接后调用：释放宿主进程持有的本地锁句柄副本，不改写磁盘租约状态、不触发
    ///         <see cref="RetireAsync" />、不删除目录。并发与重复调用幂等，且只释放一次本地锁。
    ///     </para>
    ///     <para>
    ///         Called only after a successful hand-off: releases the host process's local copy of the lock handle
    ///         without writing lease state, calling <see cref="RetireAsync" />, or deleting the directory. Concurrent
    ///         and repeated calls are idempotent and release the local lock at most once.
    ///     </para>
    /// </summary>
    ValueTask ReleaseLocalHandlesAfterHandoffAsync();
}

/// <summary>
///     <para>
///         有界槽位池：按索引升序扫描 <c>0..Capacity-1</c>，每次尝试都先取得该槽位跨进程独占锁，再按落盘
///         租约与槽位目录的证据判定"可用 / 在用 / 保留"，全程不获取拒读刷新门。
///     </para>
///     <para>
///         The bounded slot pool: scans <c>0..Capacity-1</c> in ascending order, acquires the slot's cross-process
///         exclusive lock on every attempt, and decides "usable / in use / retained" from the persisted lease and the
///         slot directory evidence, never acquiring the deny-read refresh gate.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         证据规则（与设计冻结稿 §2.4 一致）：无记录且目录不存在=可用；无记录但目录存在=保留；Free 且目录
///         不存在=可用；Free 但目录存在=保留；Initializing 且目录不存在=可用（沿用已持久化 SID）；Initializing
///         且目录存在=按持久化 SID 重建模板并校验，通过才可用；Running/BackgroundOccupied=保留（持有者已确认
///         退出，或租约声称在用但锁其实空闲）；Retiring 且目录不存在=可用；Retiring 且目录存在=保留；Retained=
///         跳过。索引 ≥ 容量的既有目录不枚举、不改动。
///     </para>
///     <para>
///         Evidence rules (matching the frozen design §2.4): no record with an absent directory is usable; no record
///         with a present directory is retained; Free with an absent directory is usable; Free with a present
///         directory is retained; Initializing with an absent directory is usable (reusing the persisted SID);
///         Initializing with a present directory rebuilds the template from the persisted SID and re-validates it;
///         Running/BackgroundOccupied is retained (the owner is confirmed exited, or the lease claims use while the
///         lock is free); Retiring with an absent directory is usable; Retiring with a present directory is retained;
///         Retained is skipped. Existing directories at indexes beyond the capacity are neither enumerated nor
///         modified.
///     </para>
///     <para>
///         已知例外：容器与槽位目录的创建、DACL 写入与契约校验走同步原生句柄 API（<c>NtCreateFile</c> /
///         <c>SetSecurityInfo</c> 等没有 async 形态），因此这些步骤不是异步 I/O；所有步骤都有界，且
///         <see cref="CancellationToken" /> 在步骤之间与等待轮询中生效（单步原生调用不可中途取消）。
///     </para>
///     <para>
///         Known exception: creating the container and slot directories, writing DACLs, and validating the contract
///         use synchronous native handle APIs (<c>NtCreateFile</c>, <c>SetSecurityInfo</c>, etc. have no async form),
///         so those steps are not asynchronous I/O; every step is bounded and the
///         <see cref="CancellationToken" /> is honored between steps and during poll waits (a single native call
///         cannot be cancelled mid-flight).
///     </para>
///     <para>
///         单槽位初始化失败会直接抛出并中止本次 acquire，不会静默跳到下一个索引：失败时目录回滚结果未知，继续
///         用同一容器里的下一个槽位会掩盖残留。调用方（backend）按启动失败处理，槽位由证据规则保留。
///     </para>
///     <para>
///         A single slot's initialization failure propagates and aborts this acquire instead of silently moving on to
///         the next index: the rollback outcome is unknown, and continuing with another slot in the same container
///         would hide the leftover. Callers (the backend) treat it as a launch failure and the evidence rules retain
///         the slot.
///     </para>
///     <para>
///         与初始化失败不同，保留态记录本身的写入失败只要局限于本槽位（目标记录路径被占、替换持续冲突等），就
///         只把该槽位计为保留并继续扫描后续槽位，绝不中止整轮分配，也绝不把未落盘的保留伪装成成功持久化；
///         元数据目录缺失、元数据内父路径消失（<c>ERROR_PATH_NOT_FOUND (3)</c>）、目录级写入被拒或卷整体不可用
///         等共享根故障仍原样上抛并 fail-closed。
///     </para>
///     <para>
///         Unlike an initialization failure, a retained-record write failure that stays confined to its own slot
///         (the record path is occupied, replacement keeps conflicting) only counts that slot as retained and keeps
///         scanning, never aborting the whole allocation round and never presenting an unpersisted retention as a
///         successful write; shared-root failures such as a missing metadata directory, a vanished parent path
///         inside the metadata directory (<c>ERROR_PATH_NOT_FOUND (3)</c>), a directory-level write denial, or an
///         unavailable volume still propagate and fail closed.
///     </para>
/// </remarks>
internal sealed class SandboxRuntimeTempSlotPool : ISandboxRuntimeTempSlotPool
{
    internal const int DefaultCapacity = 16;

    internal static readonly TimeSpan DefaultAcquireWaitTimeout = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(100);

    // 共享存储根整体不可用的 Win32 错误码（元数据内父路径消失、卷写保护、设备未就绪/未连接与磁盘已满）：这些失败不允许降级为单槽位保留。
    private const int ErrorPathNotFound       = 3;
    private const int ErrorWriteProtect       = 19;
    private const int ErrorNotReady           = 21;
    private const int ErrorHandleDiskFull     = 39;
    private const int ErrorDiskFull           = 112;
    private const int ErrorDeviceNotConnected = 1167;

    // CancelAfter 的计时上限约为 uint.MaxValue - 1 毫秒；更长的期限截到该上限，下一轮再按剩余预算重新计算。
    private static readonly TimeSpan MaximumBudget = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    // 异常链有界遍历上限：防止自引用的 InnerException 让分类无法结束。
    private const int MaximumExceptionChainDepth = 16;

    // 交付前取消清理失败时挂到原始取消异常 Data 上的键：清理失败只能作为证据，绝不替换调用方看到的取消。
    private const string UndeliveredLeaseCleanupFailureDataKey = "RuntimeTempSlotUndeliveredLeaseCleanupFailure";

    // Win32 facility：只有形如 0x8007xxxx 的 HResult 低 16 位才可信，COR_E_IO 等托管错误码不得被当成 Win32 码。
    private const int Win32FacilityMask    = unchecked((int)0xFFFF_0000);
    private const int Win32FacilityHResult = unchecked((int)0x8007_0000);

    private readonly SandboxRuntimeTempSlotBackgroundTracker? _injectedBackgroundTracker;
    private readonly int                                      _capacity;
    private readonly TimeSpan                                 _pollInterval;
    private readonly SandboxRuntimeTempSlotReclaimOptions?    _reclaimOptions;
    private readonly TimeProvider                             _timeProvider;

    private int _homeNormalized;

    /// <summary>
    ///     <para>
    ///         内部 <c>sandboxHome</c>：首次成功准备容器后归一化为规范最终路径（展开 junction 与 8.3 别名），使
    ///         槽位目录与 <c>Initialize</c> 返回的最终路径同形，避免同一槽位出现两种词法形态；无法解析最终路径时
    ///         保持构造时的绝对路径。
    ///     </para>
    ///     <para>
    ///         The internal <c>sandboxHome</c>: normalized to the canonical final path (expanding junction and 8.3
    ///         aliases) once the container is prepared, so slot directories share the lexical form returned by
    ///         <c>Initialize</c> and one slot never has two spellings; an unresolvable final path keeps the
    ///         constructor's absolute path.
    ///     </para>
    /// </summary>
    private string _sandboxHome;

    /// <summary>
    ///     <para>
    ///         创建有界池；<c>sandboxHome</c> 必须是绝对路径，<paramref name="capacity" /> 必须落在
    ///         <c>1..SandboxRuntimeTempSlotLayout.MaximumSlotCount</c>。<paramref name="timeProvider" /> 为等待预算
    ///         提供单调时钟，省略时使用系统时钟。构造不触碰磁盘。
    ///     </para>
    ///     <para>
    ///         Creates the bounded pool; <c>sandboxHome</c> must be absolute and <paramref name="capacity" /> must be
    ///         within <c>1..SandboxRuntimeTempSlotLayout.MaximumSlotCount</c>. <paramref name="timeProvider" /> supplies
    ///         the monotonic clock of the wait budget and defaults to the system clock. Construction never touches disk.
    ///     </para>
    /// </summary>
    internal SandboxRuntimeTempSlotPool(
        string                                   sandboxHome,
        int                                      capacity          = DefaultCapacity,
        SandboxRuntimeTempSlotBackgroundTracker? backgroundTracker = null,
        SandboxRuntimeTempSlotReclaimOptions?    reclaimOptions    = null,
        TimeSpan?                                pollInterval      = null,
        TimeProvider?                            timeProvider      = null)
    {
        // 复用布局的绝对路径校验，得到与容器路径推导完全一致的规范 home。
        _ = SandboxRuntimeTempSlotLayout.ContainerDirectory(sandboxHome);
        _sandboxHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));

        if (capacity is < 1 or > SandboxRuntimeTempSlotLayout.MaximumSlotCount)
            throw new ArgumentOutOfRangeException(
                nameof(capacity), capacity,
                $"The runtime temp slot pool capacity must be between 1 and " +
                $"{SandboxRuntimeTempSlotLayout.MaximumSlotCount}.");

        var interval = pollInterval ?? DefaultPollInterval;
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), interval,
                                                  "The runtime temp slot pool poll interval must be positive.");

        _capacity                  = capacity;
        _pollInterval              = interval;
        _reclaimOptions            = reclaimOptions;
        _injectedBackgroundTracker = backgroundTracker;
        _timeProvider              = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public string SandboxHome => _sandboxHome;

    /// <inheritdoc />
    public int Capacity => _capacity;

    /// <summary>
    ///     <para>
    ///         当前应使用的后台追踪器：外部显式注入时返回注入实例；否则每次按最新的归一化 home 解析进程内单例，
    ///         使追踪器的键随最终路径归一化自然跟随。
    ///     </para>
    ///     <para>
    ///         The background tracker to use: returns the explicitly injected instance when present; otherwise resolves
    ///         the in-process singleton from the latest normalized home on every access, so the tracker key follows the
    ///         final-path normalization.
    ///     </para>
    /// </summary>
    internal SandboxRuntimeTempSlotBackgroundTracker BackgroundTracker => ResolveBackgroundTracker(
        _injectedBackgroundTracker, Volatile.Read(ref _sandboxHome));

    /// <summary>
    ///     <para>解析追踪器的纯逻辑：注入实例优先，否则按传入的当前 home 解析共享单例。</para>
    ///     <para>
    ///         Pure resolution logic: the injected instance wins; otherwise the shared singleton is resolved from the
    ///         supplied current home.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotBackgroundTracker ResolveBackgroundTracker(
        SandboxRuntimeTempSlotBackgroundTracker? injectedBackgroundTracker, string currentSandboxHome) =>
        injectedBackgroundTracker ?? SandboxRuntimeTempSlotBackgroundTracker.ForHome(currentSandboxHome);

    /// <summary>
    ///     <para>
    ///         测试接缝：<see cref="SandboxRuntimeTempSlotState.Running" /> 记录落盘成功后、交付前取消复查之前同步
    ///         调用一次，参数为槽位索引；生产保持 null。
    ///     </para>
    ///     <para>
    ///         Test seam invoked synchronously once, with the slot index, after the
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> record is persisted and before the pre-delivery
    ///         cancellation re-check; production keeps it null.
    ///     </para>
    /// </summary>
    internal Action<int>? AfterRunningPersistedForTest { get; set; }

    /// <summary>
    ///     <para>
    ///         在期限内分配一个可用槽位租约；预算到期抛池耗尽，只有调用方取消才原样抛取消异常。
    ///     </para>
    ///     <para>
    ///         Allocates one usable slot lease within the deadline; budget expiry throws pool exhaustion while only
    ///         caller cancellation propagates unchanged.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         每轮扫描创建与调用方令牌链接的预算 CTS，并把剩余期限折算为 <c>CancelAfter</c> 后同时约束读取、写入与
    ///         等待：预算到期统一转换为池耗尽，只有调用方取消才原样抛出取消异常。零（含负值规范化后的零）超时
    ///         只执行一轮扫描且不等待，该轮即便耗时也照常返回找到的租约。
    ///     </para>
    ///     <para>
    ///         Each scan round creates a budget CTS linked to the caller token and passes the remaining deadline (via
    ///         <c>CancelAfter</c>) to reads, writes, and the wait as well, so budget expiry always becomes pool
    ///         exhaustion while only caller cancellation propagates unchanged. Zero (including a negative value
    ///         normalized to zero) timeout performs exactly one scan with no wait and still returns a lease found by
    ///         that round even if it took time.
    ///     </para>
    ///     <para>
    ///         取消还可能落在 <see cref="SandboxRuntimeTempSlotState.Running" /> 记录落盘之后、租约交付之前：交付前
    ///         观察到调用方取消时，池先把尚未启动沙箱进程的租约按整树已退出回收（释放锁并回到 Free），再原样抛出
    ///         取消异常，绝不交出租约。该复查先于期限检查，因此调用方取消与期限到期同时发生时取消优先。
    ///     </para>
    ///     <para>
    ///         Cancellation can also land after the <see cref="SandboxRuntimeTempSlotState.Running" /> record is
    ///         persisted but before the lease is delivered: when caller cancellation is observed before delivery, the
    ///         pool first retires the lease as a confirmed whole-tree exit (no sandbox process was started, so the lock
    ///         is released and the slot returns to <see cref="SandboxRuntimeTempSlotState.Free" />) and then throws the
    ///         cancellation unchanged, never handing the lease out. This re-check precedes the deadline check, so
    ///         caller cancellation wins when it coincides with deadline expiry.
    ///     </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public async Task<ISandboxRuntimeTempSlotLease> AcquireAsync(
        SandboxRuntimeTempSlotPrincipals principals, TimeSpan waitTimeout, CancellationToken cancellationToken)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(principals);
        ArgumentNullException.ThrowIfNull(principals.SandboxSharedSids);
        ArgumentNullException.ThrowIfNull(principals.SandboxAccountSids);

        var timeout        = waitTimeout < TimeSpan.Zero ? TimeSpan.Zero : waitTimeout;
        var singleScanOnly = timeout == TimeSpan.Zero;
        var containerSpec  = SandboxRuntimeTempSlotInitializer.CreateContainerTemplate(principals.SandboxSharedSids);
        // 历史单组容器只作为既有目录的迁移来源；新建容器始终使用当前（可能两组）模板。
        var legacyContainerSpec = containerSpec.ToLegacySingleGroupSpec();
        var startedAt           = _timeProvider.GetTimestamp();
        var inUse               = 0;
        var retained            = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CancellationTokenSource? roundBudget = null;
            var                      roundToken  = cancellationToken;
            if (!singleScanOnly)
            {
                // 开新一轮前必须先确认预算：到期后不再启动扫描。
                var elapsed = _timeProvider.GetElapsedTime(startedAt);
                if (elapsed >= timeout)
                    throw new SandboxRuntimeTempSlotPoolExhaustedException(
                        _sandboxHome, _capacity, inUse, retained, elapsed);

                roundBudget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                roundBudget.CancelAfter(ClampBudget(timeout - elapsed));
                roundToken = roundBudget.Token;
            }

            try
            {
                // 元数据目录必须先于锁文件存在，并沿用父容器的受保护 DACL：沙箱命令既不能写租约也不能删锁。
                SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(
                    _sandboxHome, containerSpec,
                    [SandboxRuntimeTempSlotLayout.SlotsDirectoryName, SandboxRuntimeTempSlotLayout.MetadataDirectoryName],
                    legacyContainerSpec);
                NormalizeHomeToFinalPathOnce();

                inUse    = 0;
                retained = 0;
                ISandboxRuntimeTempSlotLease? acquired = null;
                for (var slotIndex = 0; slotIndex < _capacity; slotIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var attempt = await TryAcquireAtIndexAsync(slotIndex, principals, roundToken, cancellationToken)
                                  .ConfigureAwait(false);
                    if (attempt.Lease is not null)
                    {
                        acquired = attempt.Lease;
                        break;
                    }

                    if (attempt.LockHeld) inUse++;
                    else                  retained++;
                }

                if (acquired is not null)
                {
                    // 交付前再复查调用方取消：即使窗口落在 CreateLeaseAsync 的复查之后，也绝不交出已取消的租约。
                    // 该复查先于期限检查，使调用方取消与期限到期同时发生时取消优先。
                    await ThrowIfCallerCancelledBeforeDeliveryAsync(acquired, cancellationToken).ConfigureAwait(false);

                    // 零超时首轮照常返回；正超时在交出租约前再确认一次，过期租约先回收再按耗尽上抛。
                    if (!singleScanOnly)
                    {
                        var elapsed = _timeProvider.GetElapsedTime(startedAt);
                        if (elapsed >= timeout)
                        {
                            await RetireExpiredLeaseAsync(acquired, elapsed).ConfigureAwait(false);
                            throw new SandboxRuntimeTempSlotPoolExhaustedException(
                                _sandboxHome, _capacity, inUse, retained, elapsed);
                        }
                    }

                    return acquired;
                }

                if (singleScanOnly)
                    throw new SandboxRuntimeTempSlotPoolExhaustedException(
                        _sandboxHome, _capacity, inUse, retained, _timeProvider.GetElapsedTime(startedAt));

                var waited = _timeProvider.GetElapsedTime(startedAt);
                if (waited >= timeout)
                    throw new SandboxRuntimeTempSlotPoolExhaustedException(
                        _sandboxHome, _capacity, inUse, retained, waited);

                var remaining = timeout - waited;
                if (remaining <= TimeSpan.Zero)
                    throw new SandboxRuntimeTempSlotPoolExhaustedException(
                        _sandboxHome, _capacity, inUse, retained, waited);

                var delay = remaining < _pollInterval ? remaining : _pollInterval;
                await Task.Delay(delay, roundToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!singleScanOnly && !cancellationToken.IsCancellationRequested)
            {
                // 预算令牌到期统一折算为池耗尽；折算前再确认调用方取消，确保取消与期限同时到期时取消优先。
                cancellationToken.ThrowIfCancellationRequested();
                throw new SandboxRuntimeTempSlotPoolExhaustedException(
                    _sandboxHome, _capacity, inUse, retained, _timeProvider.GetElapsedTime(startedAt));
            }
            finally
            {
                roundBudget?.Dispose();
            }
        }
    }

    /// <summary>
    ///     <para>把剩余预算折算为 <c>CancelAfter</c> 可接受的上限，避免超长期限触发参数越界。</para>
    ///     <para>
    ///         Folds the remaining budget into the upper bound accepted by <c>CancelAfter</c> so an oversized deadline
    ///         cannot trip an argument out-of-range failure.
    ///     </para>
    /// </summary>
    private static TimeSpan ClampBudget(TimeSpan remaining) =>
        remaining < MaximumBudget ? remaining : MaximumBudget;

    /// <summary>
    ///     <para>
    ///         回收本轮扫描中取得但已超出期限的租约：本次尚未 spawn 沙箱进程，因此按整树已退出回收并释放锁；
    ///         回收失败时租约自身会落保留态并释放锁，这里只记录诊断，随后由调用方按池耗尽上抛。
    ///     </para>
    ///     <para>
    ///         Reclaims a lease obtained by this scan round after the deadline expired: no sandbox process was spawned in
    ///         this acquire, so it is reclaimed as a confirmed whole-tree exit and its lock is released. When reclamation
    ///         fails the lease itself persists the retained state and releases the lock; this helper only records a
    ///         diagnostic event before the caller throws pool exhaustion.
    ///     </para>
    /// </summary>
    private async Task RetireExpiredLeaseAsync(ISandboxRuntimeTempSlotLease lease, TimeSpan elapsed)
    {
        try
        {
            await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                         or Win32Exception or OperationCanceledException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"expired-lease-retire-failed home='{_sandboxHome}' slot={lease.SlotIndex} " +
                $"elapsed={elapsed.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s " +
                $"type={ex.GetType().Name} message='{ex.Message}'");
        }
    }

    /// <summary>
    ///     <para>
    ///         首次成功准备容器后把内部 home 归一化为规范最终路径（只做一次）；无法解析最终路径时保持原值，后续
    ///         同样的词法路径也能安全复用。
    ///     </para>
    ///     <para>
    ///         Normalizes the internal home to its canonical final path once the container has been prepared
    ///         successfully (once only); an unresolvable final path keeps the previous value, and the same lexical
    ///         path remains usable.
    ///     </para>
    /// </summary>
    private void NormalizeHomeToFinalPathOnce()
    {
        if (Volatile.Read(ref _homeNormalized) != 0) return;

        var finalPath = SandboxFinalPathResolver.TryGetFinalDirectoryPath(_sandboxHome);
        if (!string.IsNullOrWhiteSpace(finalPath))
        {
            var normalized = Path.TrimEndingDirectorySeparator(finalPath);
            if (!string.Equals(normalized, _sandboxHome, StringComparison.OrdinalIgnoreCase))
            {
                SandboxDiagnosticLog.Event(
                    "runtime-tmp-slot", $"home-normalized from='{_sandboxHome}' to='{normalized}'");
                Volatile.Write(ref _sandboxHome, normalized);
            }
        }

        // 容器已成功准备，说明 home 存在：即使最终路径解析异常也不再每轮扫描重试，词法路径本身仍然可用。
        Interlocked.Exchange(ref _homeNormalized, 1);
    }

    /// <summary>
    ///     <para>
    ///         针对单个索引执行一次带锁尝试：锁被占用即计入在用；否则按证据规则判定可用、保留或跳过，可用时
    ///         在持锁状态下完成 SID 解析、初始化/复用、身份捕获与 <see cref="SandboxRuntimeTempSlotState.Running" />
    ///         落盘，并返回持有该锁的租约。调用方在 Running 落盘后取消时，租约先被回收、锁先被释放，取消异常
    ///         随后上抛，绝不把已取消的租约返回给调用方。
    ///     </para>
    ///     <para>
    ///         Performs one locked attempt for a single index: a held lock counts as in use; otherwise the evidence
    ///         rules decide usable, retained, or skipped, and a usable slot completes SID resolution,
    ///         initialization or reuse, identity capture, and the
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> write while the lock is held before returning a lease
    ///         that owns it. When the caller cancels after the Running write, the lease is retired and its lock released
    ///         first, then the cancellation propagates; a cancelled lease is never returned to the caller.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task<AcquireAttempt> TryAcquireAtIndexAsync(
        int                              slotIndex,
        SandboxRuntimeTempSlotPrincipals principals,
        CancellationToken                roundCancellationToken,
        CancellationToken                callerCancellationToken)
    {
        var lockStream = SandboxRuntimeTempSlotLeaseStore.TryAcquireLock(_sandboxHome, slotIndex, out var lockError);
        if (lockStream is null)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot", $"lock-busy home='{_sandboxHome}' slot={slotIndex} win32={lockError}");
            return AcquireAttempt.InUse;
        }

        try
        {
            var read            = await SandboxRuntimeTempSlotLeaseStore.ReadAsync(
                                              _sandboxHome, slotIndex, roundCancellationToken)
                                          .ConfigureAwait(false);
            var directoryExists = DirectoryExists(_sandboxHome, slotIndex);
            var decision        = Decide(read, directoryExists);
            switch (decision)
            {
                case SlotDecision.Available:
                {
                    var lease = await CreateLeaseAsync(slotIndex, principals, read, directoryExists,
                                                       lockStream, roundCancellationToken, callerCancellationToken)
                                .ConfigureAwait(false);
                    if (lease is null) return AcquireAttempt.Retained;

                    // 锁的所有权移交给租约：本地不得再释放它。
                    lockStream = null;
                    return AcquireAttempt.Acquired(lease);
                }
                case SlotDecision.Retain:
                {
                    var reason = read.Status == SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt
                        ? $"the lease record is unusable: {read.CorruptionReason}"
                        : DecisionReason(read);
                    await TryPersistRetainedAsync(slotIndex, read, reason, roundCancellationToken).ConfigureAwait(false);
                    return AcquireAttempt.Retained;
                }
                default:
                    // 已经是终态 Retained：不重写记录、不触碰目录，只计入保留数。
                    return AcquireAttempt.Retained;
            }
        }
        finally
        {
            lockStream?.Dispose();
        }
    }

    /// <summary>
    ///     <para>
    ///         按设计冻结稿 §2.4 的证据规则表判定槽位：无记录/Free/Initializing/Retiring 的区别取决于目录是否
    ///         存在，Running、BackgroundOccupied 与 Retained 一律不可复用。
    ///     </para>
    ///     <para>
    ///         Decides a slot against the evidence table of the frozen design §2.4: the missing-record, Free,
    ///         Initializing, and Retiring cases depend on whether the directory exists, while Running,
    ///         BackgroundOccupied, and Retained are never reusable.
    ///     </para>
    /// </summary>
    private static SlotDecision Decide(SandboxRuntimeTempSlotLeaseReadResult read, bool directoryExists)
    {
        if (read.Status == SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt) return SlotDecision.Retain;
        if (read.Status == SandboxRuntimeTempSlotLeaseRecordStatus.Missing)
            return directoryExists ? SlotDecision.Retain : SlotDecision.Available;

        switch (read.State)
        {
            case SandboxRuntimeTempSlotState.Free:
                return directoryExists ? SlotDecision.Retain : SlotDecision.Available;
            case SandboxRuntimeTempSlotState.Initializing:
                // 初始化未完成只标记可复查；既有目录缺 work 等关键子项时，下游重捕获/契约校验失败才 fail-closed 保留而非重建。
                return SlotDecision.Available;
            case SandboxRuntimeTempSlotState.Retiring:
                return directoryExists ? SlotDecision.Retain : SlotDecision.Available;
            case SandboxRuntimeTempSlotState.Running:
            case SandboxRuntimeTempSlotState.BackgroundOccupied:
                return SlotDecision.Retain;
            case SandboxRuntimeTempSlotState.Retained:
                return SlotDecision.SkipRetained;
            default:
                return SlotDecision.Retain;
        }
    }

    /// <summary>
    ///     <para>为保留态生成证据说明：区分"上一个持有者已退出"与"租约声称在用但槽位锁空闲"。</para>
    ///     <para>
    ///         Produces the retention evidence for a retained decision, distinguishing "the previous owner exited"
    ///         from "the lease claims use while the slot lock is free".
    ///     </para>
    /// </summary>
    private static string DecisionReason(SandboxRuntimeTempSlotLeaseReadResult read) =>
        read.State switch
        {
            SandboxRuntimeTempSlotState.Free => "free lease but the slot directory still exists",
            SandboxRuntimeTempSlotState.Retiring => "retirement never completed",
            SandboxRuntimeTempSlotState.Running or SandboxRuntimeTempSlotState.BackgroundOccupied =>
                OwnerExitConfirmed(read.Record)
                    ? "previous owner exited without process-tree exit evidence"
                    : "lease says in use but the slot lock is free",
            _ => "slot directory exists without a lease record"
        };

    private static bool OwnerExitConfirmed(SandboxRuntimeTempSlotLeaseRecord? record) =>
        record?.OwnerProcessId is { } ownerProcessId &&
        SandboxProvisionLeaseStore.IsProcessConfirmedExited(ownerProcessId,
                                                            record.OwnerCreationTimeUtcFileTime);

    /// <summary>
    ///     <para>
    ///         在持锁状态下把一个判定为可用的槽位落成租约：先落 <see cref="SandboxRuntimeTempSlotState.Initializing" />
    ///         记录（崩溃后可识别），再沿用或生成 capability SID，按目录是否存在选择全新初始化，或复用既有目录
    ///         （当前契约通过即直接用，仅带 legacy 单组 DACL 时先迁移到当前契约再校验），最后落
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> 并返回租约；交付前观察到调用方取消时先回收该
    ///         尚未使用的租约并原样抛出取消，绝不返回租约。
    ///     </para>
    ///     <para>
    ///         Turns a slot decided usable into a lease while holding the lock: persists an
    ///         <see cref="SandboxRuntimeTempSlotState.Initializing" /> record first (recognizable after a crash), then
    ///         reuses or generates the capability SID, either initializes a fresh slot or reuses an existing directory
    ///         (used directly when the current contract passes, or migrated to the current contract and re-validated
    ///         when it only carries the legacy single-group DACL), and finally persists
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> and returns the lease; when caller cancellation is
    ///         observed before delivery, the unused lease is retired and the cancellation is thrown unchanged instead
    ///         of returning the lease.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Running 记录落盘后到租约交付之间的取消窗口由本方法负责：本次 acquire 尚未启动沙箱进程，因此以
    ///         <see cref="SandboxRuntimeTempSlotLease.RetireAsync" /> 按整树已退出回收，且清理使用
    ///         <see cref="CancellationToken.None" />，不受已取消的调用方令牌影响；回收失败时租约自身落保留态并释放
    ///         锁，原始取消仍原样上抛。
    ///     </para>
    ///     <para>
    ///         This method owns the cancellation window between the Running record write and lease delivery: no sandbox
    ///         process was started by this acquire, so the lease is retired as a confirmed whole-tree exit with
    ///         <see cref="CancellationToken.None" />, independent of the already-cancelled caller token; a cleanup
    ///         failure leaves the lease retained with its lock released while the original cancellation still
    ///         propagates.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>
    ///         成功时返回租约；目录复用的契约校验（含迁移后复校验）失败时已落保留态并返回 null。保留态记录本身
    ///         写入失败但局限于本槽位时同样返回 null，由外层继续扫描后续槽位；调用方取消时抛出取消异常而不返回。
    ///     </para>
    ///     <para>
    ///         The lease on success; null after persisting the retained state when the reused directory fails contract
    ///         validation (including the post-migration re-validation). A retained-record write that fails within this
    ///         slot also yields null so the caller keeps scanning later slots; caller cancellation throws instead of
    ///         returning a lease.
    ///     </para>
    /// </returns>
    [SupportedOSPlatform("windows")]
    private async Task<SandboxRuntimeTempSlotLease?> CreateLeaseAsync(
        int                                         slotIndex,
        SandboxRuntimeTempSlotPrincipals            principals,
        SandboxRuntimeTempSlotLeaseReadResult       read,
        bool                                        directoryExists,
        FileStream                                  lockStream,
        CancellationToken                           roundCancellationToken,
        CancellationToken                           callerCancellationToken)
    {
        var capabilitySid = ResolveCapabilitySid(read, principals, out var capabilitySidInvalid);
        if (capabilitySid is null)
        {
            await TryPersistRetainedAsync(
                      slotIndex, read,
                      $"the persisted capability SID is not usable: {capabilitySidInvalid}", roundCancellationToken)
                  .ConfigureAwait(false);
            return null;
        }

        SandboxRuntimeTempSlotAclSpec spec;
        try
        {
            spec = SandboxRuntimeTempSlotInitializer.CreateHostTemplate(
                principals.SandboxSharedSids, principals.SandboxAccountSids, capabilitySid);
        }
        catch (ArgumentException ex)
        {
            await TryPersistRetainedAsync(
                      slotIndex, read,
                      $"the slot principals are inconsistent with the persisted capability SID: {ex.Message}",
                      roundCancellationToken)
                  .ConfigureAwait(false);
            return null;
        }

        // legacy 单组布局只作为既有槽位目录的迁移来源；新建槽位一律使用当前（可能两组）模板。
        var legacySpec = spec.ToLegacySingleGroupSpec();

        // 先落 Initializing：崩溃发生在初始化与 Running 之间时，后续 acquire 能据该记录识别并安全复用或保留。
        // 复用既有目录时把原记录已证明的目录身份一并带入：若复用中途崩溃，下一次 acquire 仍能比对身份。
        var initializingRecord = SandboxRuntimeTempSlotLeaseStore.CreateRecord(
            slotIndex, SandboxRuntimeTempSlotState.Initializing, capabilitySid, null, null, null, null);
        if (directoryExists && read.Record is not null)
            initializingRecord = initializingRecord with
            {
                SlotRoot          = read.Record.SlotRoot,
                WritableDirectory = read.Record.WritableDirectory
            };

        await SandboxRuntimeTempSlotLeaseStore.WriteAsync(_sandboxHome, slotIndex, initializingRecord,
                                                          roundCancellationToken)
              .ConfigureAwait(false);

        var foreignCapabilitySids = await ReadForeignCapabilitySidsAsync(slotIndex, roundCancellationToken)
                                          .ConfigureAwait(false);

        SandboxRuntimeTempSlot slot;
        if (directoryExists)
        {
            try
            {
                slot = CaptureExistingSlot(slotIndex, spec);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidDataException or IOException
                                          or UnauthorizedAccessException)
            {
                await TryPersistRetainedAsync(
                          slotIndex, read,
                          $"the reusable slot directory could not be inspected: {ex.Message}",
                          roundCancellationToken)
                      .ConfigureAwait(false);
                return null;
            }

            // 记录里已落盘的目录身份必须与重捕获身份一致：不一致说明目录被替换，绝不能当作同一槽位复用。
            var identityMismatch = VerifyRecordedIdentities(read.Record, slot);
            if (identityMismatch is not null)
            {
                await TryPersistRetainedAsync(slotIndex, read, identityMismatch, roundCancellationToken)
                      .ConfigureAwait(false);
                return null;
            }

            try
            {
                // 当前契约优先；仅当目录同时满足已证明的 legacy 单组契约时才就地迁移到当前契约并重新校验。
                ValidateOrMigrateExistingSlot(slot, spec, legacySpec, foreignCapabilitySids);
            }
            catch (Exception ex) when (ex is SandboxRuntimeTempSlotException or Win32Exception or InvalidDataException
                                          or IOException or UnauthorizedAccessException)
            {
                await TryPersistRetainedAsync(
                          slotIndex, read,
                          $"the reusable slot directory failed contract re-validation: {ex.Message}",
                          roundCancellationToken)
                      .ConfigureAwait(false);
                return null;
            }
        }
        else
        {
            slot = SandboxRuntimeTempSlotInitializer.Initialize(
                _sandboxHome, slotIndex, spec, roundCancellationToken);
        }

        await SandboxRuntimeTempSlotLeaseStore.WriteAsync(
                  _sandboxHome, slotIndex,
                  SandboxRuntimeTempSlotLeaseStore.CreateRecord(
                      slotIndex, SandboxRuntimeTempSlotState.Running, capabilitySid, slot.Identity,
                      slot.WritableIdentity, TryCaptureCurrentProcessIdentity(), null),
                  roundCancellationToken)
              .ConfigureAwait(false);

        // Running 已落盘：此后的取消由交付前复查处理，测试接缝在这里同步制造确定性的取消窗口。
        AfterRunningPersistedForTest?.Invoke(slotIndex);

        var lease = new SandboxRuntimeTempSlotLease(
            _sandboxHome, slotIndex, slot, capabilitySid, foreignCapabilitySids, lockStream, BackgroundTracker,
            _reclaimOptions);
        await ThrowIfCallerCancelledBeforeDeliveryAsync(lease, callerCancellationToken).ConfigureAwait(false);
        return lease;
    }

    /// <summary>
    ///     <para>
    ///         交付前取消复查：调用方已取消时，先把尚未启动沙箱进程的租约按整树已退出回收（独立于已取消的令牌，
    ///         因此锁一定会释放、槽位回到 Free 或按失败证据保留），再原样抛出取消异常；回收失败只作为证据附加到
    ///         该取消异常的 <see cref="Exception.Data" />，绝不替换调用方看到的取消。
    ///     </para>
    ///     <para>
    ///         The pre-delivery cancellation re-check: when the caller is already cancelled, the lease — for which no
    ///         sandbox process was started — is first retired as a confirmed whole-tree exit, independent of the
    ///         cancelled token, so the lock is always released and the slot returns to Free or is retained on failure
    ///         evidence; the cancellation is then thrown unchanged. A cleanup failure is attached to that cancellation
    ///         exception's <see cref="Exception.Data" /> as evidence and never replaces the cancellation the caller
    ///         sees.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task ThrowIfCallerCancelledBeforeDeliveryAsync(
        ISandboxRuntimeTempSlotLease lease, CancellationToken callerCancellationToken)
    {
        if (!callerCancellationToken.IsCancellationRequested) return;

        Exception? cleanupFailure = null;
        try
        {
            // 终结必须脱离已取消的调用方令牌：否则锁与槽位都收不回来，只剩一场泄漏。
            await lease.RetireAsync(wholeTreeExitConfirmed: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 终结失败时租约已按自身契约落保留态并释放锁；清理异常只留证，绝不替换调用方取消。
            cleanupFailure = ex;
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"undelivered-lease-retire-failed home='{_sandboxHome}' slot={lease.SlotIndex} " +
                $"type={ex.GetType().Name} message='{ex.Message}'");
        }

        try
        {
            callerCancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex)
        {
            if (cleanupFailure is not null) ex.Data[UndeliveredLeaseCleanupFailureDataKey] = cleanupFailure;
            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         校验可复用的既有槽位并在确证 legacy 布局后就地迁移：委托初始化器在同一对 root/work 句柄上闭环完成
    ///         身份、当前契约、legacy 契约与迁移后复核。当前契约通过时直接复用；legacy 校验失败后仍会再复检一次
    ///         当前契约（容忍并发对端刚完成迁移）；任一校验失败路径都不写任何 DACL，迁移写入阶段自身出错时按保留态
    ///         fail-closed。
    ///     </para>
    ///     <para>
    ///         Validates a reusable existing slot and migrates it in place once the legacy layout is proven: delegates
    ///         to the initializer, which closes the loop over one root/work handle pair for identities, the current
    ///         contract, the legacy contract, and the post-migration re-check. A passing current contract is reused
    ///         directly; a failed legacy check re-checks the current contract once (tolerating a concurrent peer that
    ///         already migrated); no validation failure path writes any DACL, and a failure inside the migration write
    ///         phase fails closed into the retained state.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void ValidateOrMigrateExistingSlot(
        SandboxRuntimeTempSlot             slot,
        SandboxRuntimeTempSlotAclSpec      spec,
        SandboxRuntimeTempSlotAclSpec?     legacySpec,
        IReadOnlyList<SecurityIdentifier>  foreignCapabilitySids)
    {
        SandboxRuntimeTempSlotInitializer.ValidateOrMigrateExistingSlot(slot, spec, legacySpec, foreignCapabilitySids);
    }

    /// <summary>
    ///     <para>
    ///         解析本槽位要使用的 capability SID：无记录时生成新 SID；有记录时必须沿用已持久化 SID，且不得与主体
    ///         冲突。
    ///     </para>
    ///     <para>
    ///         Resolves the capability SID for this slot: a missing record generates a fresh SID, while an existing
    ///         record must reuse its persisted SID and must not collide with the principals.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         不变式：读取端（<see cref="SandboxRuntimeTempSlotLeaseStore.ReadAsync" />）已拒绝所有"非 Retained 且
    ///         capability SID 不可解析"的记录，而 <see cref="SandboxRuntimeTempSlotState.Retained" /> 不会进入可用
    ///         分支；因此这里遇到不可解析 SID 只可能是读取契约被改坏，按显式不变量失败处理，绝不静默重新生成
    ///         SID（否则会悄悄丢掉本槽位已写入 DACL 的 SID，导致后续启动权限不符）。
    ///     </para>
    ///     <para>
    ///         Invariant: the read layer (<see cref="SandboxRuntimeTempSlotLeaseStore.ReadAsync" />) already rejects
    ///         every record that is not <see cref="SandboxRuntimeTempSlotState.Retained" /> and whose capability SID
    ///         cannot be parsed, and a retained slot never reaches the usable branch. An unparsable SID here can only
    ///         mean the read contract was broken, so it fails as an explicit invariant violation instead of silently
    ///         generating a new SID (which would drop the SID already written into this slot's DACL).
    ///     </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier? ResolveCapabilitySid(
        SandboxRuntimeTempSlotLeaseReadResult read, SandboxRuntimeTempSlotPrincipals principals,
        out string? invalidReason)
    {
        invalidReason = null;
        if (read.Record is null) return new SecurityIdentifier(SandboxCapabilitySidStore.GenerateCapabilitySid());

        if (!SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(read.Record.CapabilitySid, out var persisted) ||
            persisted is null)
        {
            invalidReason = "the read layer was expected to reject a lease record without a parsable capability SID " +
                            $"('{read.Record.CapabilitySid}')";
            return null;
        }

        var conflicts = principals.SandboxSharedSids.Concat(principals.SandboxAccountSids)
                                .Any(sid => string.Equals(sid.Value, persisted.Value, StringComparison.OrdinalIgnoreCase));
        if (conflicts)
        {
            invalidReason = $"the persisted capability SID '{persisted.Value}' collides with a slot principal";
            return null;
        }

        return persisted;
    }

    /// <summary>
    ///     <para>
    ///         读取其它槽位已持久化的 capability SID，供槽位契约的跨槽写隔离校验；损坏或缺失的记录直接跳过（其
    ///         槽位已按保留态处置）。
    ///     </para>
    ///     <para>
    ///         Reads the capability SIDs persisted by the other slots for the contract's cross-slot write isolation
    ///         check; corrupt or missing records are skipped because those slots are already handled as retained.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         数据来源是其它索引（<c>0..Capacity-1</c>，排除自身）的落盘租约记录，包含状态为
    ///         <see cref="SandboxRuntimeTempSlotState.Retained" /> 的记录——保留态槽位的目录与 DACL 可能仍然存在，
    ///         其 capability SID 仍必须参与跨槽写隔离校验。该列表是 acquire 时刻的**防御性快照**：只用于 spawn 前
    ///         一次性契约校验，不随其它槽位后续变化而更新，也不构成任何跨槽互斥承诺。
    ///     </para>
    ///     <para>
    ///         The source is the persisted lease records of the other indexes (<c>0..Capacity-1</c>, excluding this
    ///         one), including <see cref="SandboxRuntimeTempSlotState.Retained" /> records — a retained slot's directory
    ///         and DACL may still exist, so its capability SID must keep participating in cross-slot write isolation.
    ///         The list is a defensive snapshot taken at acquire time: it feeds one pre-spawn contract check, is not
    ///         refreshed when other slots change, and implies no cross-slot mutual exclusion.
    ///     </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private async Task<IReadOnlyList<SecurityIdentifier>> ReadForeignCapabilitySidsAsync(
        int ownSlotIndex, CancellationToken cancellationToken)
    {
        var foreign = new List<SecurityIdentifier>(_capacity);
        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var slotIndex = 0; slotIndex < _capacity; slotIndex++)
        {
            if (slotIndex == ownSlotIndex) continue;
            var read = await SandboxRuntimeTempSlotLeaseStore.ReadAsync(_sandboxHome, slotIndex, cancellationToken)
                                                            .ConfigureAwait(false);
            if (read.Status != SandboxRuntimeTempSlotLeaseRecordStatus.Valid || read.Record is null) continue;
            if (!SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(read.Record.CapabilitySid, out var sid) ||
                sid is null)
                continue;

            if (seen.Add(sid.Value)) foreign.Add(sid);
        }

        return foreign;
    }

    /// <summary>
    ///     <para>
    ///         从磁盘捕获已存在槽位的两个目录身份并构造槽位定义；随后由契约校验器复核 DACL 与身份，通过才复用。
    ///     </para>
    ///     <para>
    ///         Captures both directory identities of an existing slot from disk and builds the slot definition; the
    ///         contract validator then re-checks the DACL and identities before the slot is reused.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private SandboxRuntimeTempSlot CaptureExistingSlot(int slotIndex, SandboxRuntimeTempSlotAclSpec spec)
    {
        var directory = SandboxRuntimeTempSlotLayout.SlotDirectory(_sandboxHome, slotIndex);
        var writable  = SandboxRuntimeTempSlotLayout.WritableDirectory(_sandboxHome, slotIndex);

        using var rootHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            directory,
            SandboxRuntimeTempSlotNative.ReadControl       | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileTraverse      | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "runtime temp slot root");
        SandboxRuntimeTempSlotNative.RequireDirectory(rootHandle, directory, out _);
        var rootIdentity = SandboxRuntimeTempSlotIdentity.Capture(rootHandle, directory);

        using var workHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            writable,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "runtime temp slot writable directory");
        SandboxRuntimeTempSlotNative.RequireDirectory(workHandle, writable, out _);
        var writableIdentity = SandboxRuntimeTempSlotIdentity.Capture(workHandle, writable);

        return new SandboxRuntimeTempSlot(directory, rootIdentity, writable, writableIdentity, spec);
    }

    /// <summary>
    ///     <para>
    ///         比较落盘记录与重捕获的目录身份：记录带身份时必须完全一致（64 位卷序列号 + 128 位文件标识），否则返回
    ///         保留理由；记录不带身份（<c>Free</c>/早期 <c>Initializing</c>）时无可比对，返回 null 表示不比较。
    ///     </para>
    ///     <para>
    ///         Compares the recorded directory identities with freshly captured ones: when the record carries them they
    ///         must match exactly (64-bit volume serial number plus 128-bit file identifier), otherwise a retention
    ///         reason is returned; a record without identities (<c>Free</c>, early <c>Initializing</c>) has nothing to
    ///         compare and yields null.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string? VerifyRecordedIdentities(
        SandboxRuntimeTempSlotLeaseRecord? record, SandboxRuntimeTempSlot slot)
    {
        if (record is null) return null;

        var rootHigh = (ulong)(slot.Identity.FileId >> 64);
        var rootLow  = (ulong)slot.Identity.FileId;
        if (record.SlotRoot is { } recordedRoot &&
            (recordedRoot.VolumeSerialNumber != slot.Identity.VolumeSerialNumber ||
             recordedRoot.FileIdHigh != rootHigh                                 ||
             recordedRoot.FileIdLow != rootLow))
            return "the slot directory identity no longer matches the lease record";

        var writableHigh = (ulong)(slot.WritableIdentity.FileId >> 64);
        var writableLow  = (ulong)slot.WritableIdentity.FileId;
        if (record.WritableDirectory is { } recordedWritable &&
            (recordedWritable.VolumeSerialNumber != slot.WritableIdentity.VolumeSerialNumber ||
             recordedWritable.FileIdHigh != writableHigh                                     ||
             recordedWritable.FileIdLow != writableLow))
            return "the slot directory identity no longer matches the lease record (writable directory)";

        return null;
    }

    /// <summary>
    ///     <para>
    ///         写回保留态记录并记诊断；既有记录（若有）的目录身份、owner 与 capability SID 原样保留，只刷新
    ///         保留原因与时间戳。
    ///     </para>
    ///     <para>
    ///         Persists the retained state and records a diagnostic event; any existing record keeps its directory
    ///         identities, owner, and capability SID while the retention reason and timestamp are refreshed.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task WriteRetainedAsync(
        int                                   slotIndex,
        SandboxRuntimeTempSlotLeaseReadResult read,
        string                                reason,
        CancellationToken                     cancellationToken)
    {
        SandboxDiagnosticLog.Event(
            "runtime-tmp-slot", $"slot-retained home='{_sandboxHome}' slot={slotIndex} reason='{reason}'");
        var capabilitySid =
            read.Record is not null &&
            SandboxRuntimeTempSlotLeaseStore.TryParseCapabilitySid(read.Record.CapabilitySid, out var parsed)
                ? parsed
                : null;
        await SandboxRuntimeTempSlotLeaseStore.WriteAsync(
                  _sandboxHome, slotIndex,
                  SandboxRuntimeTempSlotLeaseStore.CreateRetainedRecord(
                      slotIndex, reason, read.Record, capabilitySid),
                  cancellationToken)
              .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         尽力把槽位落成保留态但只吞掉“仅限本槽位”的写入失败：返回 false 表示本次保留原因未能留证，调用方
    ///         仍把该槽位计为保留（不可用）并继续扫描后续槽位，绝不把它报告成成功持久化。共享根自身不可用时原样
    ///         上抛，按 fail-closed 处理而不是当作单槽位保留。
    ///     </para>
    ///     <para>
    ///         Best-effort retained write that swallows only failures confined to this slot: false means this pass
    ///         could not persist the retention reason, yet the caller still counts the slot as retained (unusable) and
    ///         keeps scanning, never reporting it as a successful persistence. Failures showing the shared root itself
    ///         is unavailable propagate unchanged and fail closed instead of becoming a per-slot retention.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         分类依据是写入目标：租约写入只在固定元数据目录内创建唯一命名的临时文件再原子替换目标记录，因此
    ///         “元数据目录缺失”（<see cref="DirectoryNotFoundException" />，由
    ///         <see cref="IsSharedStorageRootFailure" /> 沿 inner 链识别）、“元数据内父路径消失”
    ///         （<c>ERROR_PATH_NOT_FOUND (3)</c>，生产上常被 <see cref="SandboxRuntimeTempSlotStorageIOException" />
    ///         或 <see cref="Win32Exception" /> 包装）、“无法在共享目录内创建条目或卷不可写”
    ///         （<see cref="UnauthorizedAccessException" /> 与卷级 Win32 错误，含被
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" /> 保留的错误码）属于共享根故障；其余
    ///         <see cref="IOException" />（目标路径被占、替换持续冲突等）只影响本槽位的记录文件，按单槽位保留。
    ///         共享根判定只认共享根错误码与目录缺失，<c>ERROR_FILE_NOT_FOUND (2)</c>、access denied/共享或锁冲突
    ///         仍走单槽位分支；取消异常不在捕获范围内，原样传播。
    ///     </para>
    ///     <para>
    ///         The classification follows the write target: a lease write only creates a uniquely named temporary
    ///         file inside the fixed metadata directory before atomically replacing the target record, so "the
    ///         metadata directory is missing" (<see cref="DirectoryNotFoundException" />, recognized along the inner
    ///         chain by <see cref="IsSharedStorageRootFailure" />), "the parent path inside the metadata directory
    ///         vanished" (<c>ERROR_PATH_NOT_FOUND (3)</c>, usually wrapped by
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" /> or <see cref="Win32Exception" /> in production),
    ///         and "entries cannot be created in the shared directory or the volume is not writable"
    ///         (<see cref="UnauthorizedAccessException" /> plus volume-level Win32 errors, including codes preserved by
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" />) are shared-root failures; every other
    ///         <see cref="IOException" /> (the target path is occupied, replacement keeps conflicting) only affects
    ///         this slot's record file and is a per-slot retention. The shared-root decision only accepts shared-root
    ///         codes and a missing directory, while <c>ERROR_FILE_NOT_FOUND (2)</c>, access denied, or sharing/lock
    ///         conflicts stay per slot; cancellation is outside the catch and propagates unchanged.
    ///     </para>
    /// </remarks>
    [SupportedOSPlatform("windows")]
    private async Task<bool> TryPersistRetainedAsync(
        int                                   slotIndex,
        SandboxRuntimeTempSlotLeaseReadResult read,
        string                                reason,
        CancellationToken                     cancellationToken)
    {
        try
        {
            await WriteRetainedAsync(slotIndex, read, reason, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (IOException ex) when (!IsSharedStorageRootFailure(ex))
        {
            // 单槽位记录写入失败：该槽位本次仍按保留态计数并保持不可用，但不把失败伪装成持久化成功。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"retained-write-confined home='{_sandboxHome}' slot={slotIndex} type={ex.GetType().Name} " +
                $"message='{ex.Message}' reason='{reason}'");
            return false;
        }
    }

    /// <summary>
    ///     <para>
    ///         判定异常是否表明共享存储根（元数据目录或其卷）整体不可用：沿 <see cref="Exception.InnerException" />
    ///         链有界匹配路径不存在 3、卷级 Win32 错误（写保护 19、设备未就绪 21、句柄磁盘已满 39、磁盘已满 112、
    ///         设备未连接 1167）与被包装的 <see cref="DirectoryNotFoundException" />。错误码 3 表示元数据目录内父路径
    ///         在替换或打开临时文件时消失，按共享根故障处理；<c>ERROR_FILE_NOT_FOUND (2)</c> 仍表示单个租约文件
    ///         缺失（无记录/单槽位语义），<c>ERROR_ACCESS_DENIED (5)</c>、<c>ERROR_SHARING_VIOLATION (32)</c> 与
    ///         <c>ERROR_LOCK_VIOLATION (33)</c> 仍按本槽位保留或瞬态冲突处理。
    ///     </para>
    ///     <para>
    ///         Decides whether the exception shows the shared storage root (the metadata directory or its volume) is
    ///         unavailable as a whole: it walks the <see cref="Exception.InnerException" /> chain within bounds for
    ///         path-not-found 3, the volume-level Win32 errors (write protect 19, not ready 21, handle disk full 39,
    ///         disk full 112, device not connected 1167), and a wrapped <see cref="DirectoryNotFoundException" />.
    ///         <c>ERROR_PATH_NOT_FOUND (3)</c> means the parent path inside the metadata directory vanished while
    ///         replacing or opening the temporary file and is a shared-root failure; <c>ERROR_FILE_NOT_FOUND (2)</c>
    ///         still means one lease file is missing (no-record/per-slot semantics), while
    ///         <c>ERROR_ACCESS_DENIED (5)</c>, <c>ERROR_SHARING_VIOLATION (32)</c>, and
    ///         <c>ERROR_LOCK_VIOLATION (33)</c> remain per-slot retention or transient conflicts.
    ///     </para>
    /// </summary>
    internal static bool IsSharedStorageRootFailure(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var current = exception;
        for (var depth = 0; current is not null && depth < MaximumExceptionChainDepth; depth++)
        {
            if (current is DirectoryNotFoundException) return true;

            if (current is Win32Exception win32Exception &&
                IsSharedStorageRootWin32Error(win32Exception.NativeErrorCode))
                return true;

            // 新包装异常自带规范化后的 Win32 码：不依赖再次解析它已改写的 HResult。
            if (current is SandboxRuntimeTempSlotStorageIOException { Win32Error: { } storageError } &&
                IsSharedStorageRootWin32Error(storageError))
                return true;

            if ((current.HResult & Win32FacilityMask) == Win32FacilityHResult &&
                IsSharedStorageRootWin32Error(current.HResult & 0xFFFF))
                return true;

            current = current.InnerException;
        }

        return false;
    }

    private static bool IsSharedStorageRootWin32Error(int win32Error) =>
        win32Error is ErrorPathNotFound or ErrorWriteProtect or ErrorNotReady
            or ErrorHandleDiskFull or ErrorDiskFull or ErrorDeviceNotConnected;

    /// <summary>
    ///     <para>
    ///         保守判定槽位目录是否存在：只有明确的"文件不存在/路径不存在"才算不存在，其他查询失败按存在处理并
    ///         记诊断，让证据规则走保留态而不是把异常或访问拒绝当成可用。
    ///     </para>
    ///     <para>
    ///         Conservatively decides whether the slot directory exists: only an explicit "file or path not found"
    ///         counts as absent, while other query failures count as present with a diagnostic event so the evidence
    ///         rules retain the slot instead of treating an error or access denial as usable.
    ///     </para>
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static bool DirectoryExists(string sandboxHome, int slotIndex)
    {
        var directory = SandboxRuntimeTempSlotLayout.SlotDirectory(sandboxHome, slotIndex);
        try
        {
            return !SandboxRuntimeTempSlotNative.IsPathMissing(directory);
        }
        catch (Win32Exception ex)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot", $"directory-state-unknown path='{directory}' win32={ex.NativeErrorCode}");
            return true;
        }
    }

    private static SandboxElevatedProcessIdentity? TryCaptureCurrentProcessIdentity()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return SandboxElevatedProcessIdentity.TryCapture(current);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    private enum SlotDecision
    {
        Available,
        Retain,
        SkipRetained
    }

    private readonly record struct AcquireAttempt(ISandboxRuntimeTempSlotLease? Lease, bool LockHeld)
    {
        internal static readonly AcquireAttempt InUse   = new(null, true);
        internal static readonly AcquireAttempt Retained = new(null, false);

        internal static AcquireAttempt Acquired(ISandboxRuntimeTempSlotLease lease) => new(lease, false);
    }
}

/// <summary>
///     <para>
///         池分配出的槽位租约：整段租约期间持有该槽位的 <c>slot-XX.lock</c> 独占句柄，并以
///         <see cref="Interlocked" /> 状态位收敛"移交后台 / 回收 / 释放"三种终结竞争，保证同一租约只被终结
///         一次、锁只被释放一次、回收只发生一次。状态位判定与 <c>CAS(Finalizing)</c> 在一把过渡锁内完成，使
///         "发布后台移交"与"开始终结"互斥：终结者先赢时移交直接失败，绝不把已回收的槽位写回后台占用。成功交接
///         后另有独立的本地句柄释放终态，不写磁盘状态。
///     </para>
///     <para>
///         The slot lease handed out by the pool: it holds the slot's exclusive <c>slot-XX.lock</c> handle for the
///         whole lease and converges the three finalization races (background hand-off, reclamation, disposal)
///         through <see cref="Interlocked" /> state bits, so one lease is finalized once, its lock is released once,
///         and reclamation runs once. State inspection and the <c>CAS(Finalizing)</c> happen under one transition gate,
///         making "publish the background hand-off" and "start finalizing" mutually exclusive: when a finalizer wins
///         first the hand-off fails outright and never rewrites a reclaimed slot as background-occupied. A successful
///         hand-off leads to a separate terminal state for releasing local handles without writing lease state.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SandboxRuntimeTempSlotLease : ISandboxRuntimeTempSlotLease
{
    private const int OwnershipActive                = 0;
    private const int OwnershipHandedOff             = 1;
    private const int OwnershipFinalizing            = 2;
    private const int OwnershipFinalized             = 3;
    private const int OwnershipLocalHandlesReleased  = 4;

    private readonly SandboxRuntimeTempSlotBackgroundTracker _backgroundTracker;
    private readonly SecurityIdentifier                       _capabilitySid;
    private readonly TaskCompletionSource                     _finalizedSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IReadOnlyList<SecurityIdentifier>        _foreignCapabilitySids;
    private readonly SandboxRuntimeTempSlotReclaimOptions?    _reclaimOptions;
    private readonly string                                   _sandboxHome;
    private readonly SandboxRuntimeTempSlot                   _slot;
    private readonly SemaphoreSlim                            _transitionGate = new(1, 1);
    private          ExceptionDispatchInfo?                   _finalizationFailure;
    private          FileStream?                              _lock;
    private          int                                      _ownership;
    private          int                                      _state;

    /// <summary>
    ///     <para>
    ///         用池已取得的锁句柄与槽位定义构造租约；构造后状态为
    ///         <see cref="SandboxRuntimeTempSlotState.Running" />，锁的所有权转移给本对象。
    ///     </para>
    ///     <para>
    ///         Builds the lease from the lock handle and slot definition already obtained by the pool; the state is
    ///         <see cref="SandboxRuntimeTempSlotState.Running" /> and the lock ownership transfers to this object.
    ///     </para>
    /// </summary>
    internal SandboxRuntimeTempSlotLease(
        string                                   sandboxHome,
        int                                      slotIndex,
        SandboxRuntimeTempSlot                   slot,
        SecurityIdentifier                       capabilitySid,
        IReadOnlyList<SecurityIdentifier>        foreignCapabilitySids,
        FileStream                               lockStream,
        SandboxRuntimeTempSlotBackgroundTracker  backgroundTracker,
        SandboxRuntimeTempSlotReclaimOptions?    reclaimOptions)
    {
        _sandboxHome           = sandboxHome;
        _slot                  = slot;
        _capabilitySid         = capabilitySid;
        _foreignCapabilitySids = foreignCapabilitySids;
        _lock                  = lockStream;
        _backgroundTracker     = backgroundTracker;
        _reclaimOptions        = reclaimOptions;
        _state                 = (int)SandboxRuntimeTempSlotState.Running;
        SlotIndex              = slotIndex;
    }

    /// <inheritdoc />
    public int SlotIndex { get; }

    /// <inheritdoc />
    public SandboxRuntimeTempSlot Slot => _slot;

    /// <inheritdoc />
    public SecurityIdentifier CapabilitySid => _capabilitySid;

    /// <inheritdoc />
    public SandboxRuntimeTempSlotState State => (SandboxRuntimeTempSlotState)Volatile.Read(ref _state);

    /// <inheritdoc />
    public IReadOnlyList<SecurityIdentifier> ForeignCapabilitySids => _foreignCapabilitySids;

    /// <summary>
    ///     <para>
    ///         读取关闭交接使用的槽位锁句柄：交接器把它复制到接续进程；成功交接后由
    ///         <see cref="ReleaseLocalHandlesAfterHandoffAsync" /> 释放本地副本，租约不再写磁盘状态。
    ///         租约终结或本地句柄释放后返回 null。
    ///     </para>
    ///     <para>
    ///         Reads the slot lock handle used by the shutdown hand-off so the handoff can duplicate it into the
    ///         continuation process. After a successful hand-off
    ///         <see cref="ReleaseLocalHandlesAfterHandoffAsync" /> releases the local copy and the lease writes no
    ///         lease state. Returns null after finalization or local-handle release.
    ///     </para>
    /// </summary>
    internal SafeFileHandle? LockHandleForShutdownHandoff => Volatile.Read(ref _lock)?.SafeFileHandle;

    /// <inheritdoc />
    public async Task HandOffToBackgroundAsync(
        SandboxProcessTreeJob processTree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(processTree);

        // 移交发布（改状态 + 写记录 + 建立追踪入口）与终结的"CAS(Finalizing) → 写 Retiring"必须互斥：否则终结者
        // 可能先把槽位回收成 Free 并释放锁，本次移交随后把磁盘覆盖回 BackgroundOccupied（目录已删），使该槽位
        // 永久保留，且追踪器持有的是锁已释放的租约。
        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref _ownership);
            if (current == OwnershipHandedOff) return; // 幂等：同一移交已发布
            if (current != OwnershipActive)
                throw new InvalidOperationException(
                    $"The runtime temp slot lease for slot {SlotIndex} was already finalized; it cannot be handed off " +
                    "to background tracking.");

            Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.BackgroundOccupied);
            try
            {
                await SandboxRuntimeTempSlotLeaseStore.WriteAsync(
                          _sandboxHome, SlotIndex,
                          BuildRecord(SandboxRuntimeTempSlotState.BackgroundOccupied, includeIdentity: true,
                                      retainedReason: null),
                          cancellationToken)
                      .ConfigureAwait(false);
            }
            catch
            {
                // 移交未完成：状态退回，调用方仍可按失败路径终结（Dispose 安全网会保留槽位）。
                Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Running);
                throw;
            }

            Volatile.Write(ref _ownership, OwnershipHandedOff);
            try
            {
                // Track 不阻塞调用线程：仍在门内发布，保证终结者只能在追踪入口建立之后接管。
                _backgroundTracker.Track(this, processTree);
            }
            catch
            {
                // 追踪入口建立失败：所有权退回；磁盘已是 BackgroundOccupied，证据规则会让后续 acquire 保留该槽位。
                Interlocked.CompareExchange(ref _ownership, OwnershipActive, OwnershipHandedOff);
                Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Running);
                throw;
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <inheritdoc />
    public Task RetireAsync(bool wholeTreeExitConfirmed, CancellationToken cancellationToken) =>
        FinalizeAsync(wholeTreeExitConfirmed, allowAfterHandOff: true, rethrowOtherFinalizerFailure: true,
                      cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() =>
        new(FinalizeAsync(wholeTreeExitConfirmed: false, allowAfterHandOff: false,
                          rethrowOtherFinalizerFailure: false, CancellationToken.None));

    /// <inheritdoc />
    public async ValueTask ReleaseLocalHandlesAfterHandoffAsync()
    {
        var waitForCompletion = false;
        var releaseLocal      = false;

        await _transitionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref _ownership);
            if (current is OwnershipFinalized or OwnershipLocalHandlesReleased)
            {
                waitForCompletion = true; // 已有释放路径：并发调用等它真正完成。
            }
            else if (current == OwnershipFinalizing)
            {
                waitForCompletion = true; // 已有终结者负责释放锁，等待其完成即可。
            }
            else if (current == OwnershipHandedOff)
            {
                Volatile.Write(ref _ownership, OwnershipLocalHandlesReleased);
                releaseLocal = true;
            }
            // Active 表示尚未交接成功：不释放仍在使用的本地锁。
        }
        finally
        {
            _transitionGate.Release();
        }

        if (waitForCompletion)
        {
            await _finalizedSignal.Task.ConfigureAwait(false);
            return;
        }

        if (!releaseLocal) return;
        try
        {
            ReleaseLock();
        }
        catch (Exception ex)
        {
            // 本地句柄清理是 best-effort：不能回滚已提交的交接，也不能把异常抛给宿主退出流程。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"local-handle-release-failed slot={SlotIndex} type={ex.GetType().Name} message='{ex.Message}'");
        }
        finally
        {
            _finalizedSignal.TrySetResult();
        }
    }

    private async Task FinalizeAsync(
        bool              wholeTreeExitConfirmed,
        bool              allowAfterHandOff,
        bool              rethrowOtherFinalizerFailure,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var won          = false;
            var waitForOther = false;

            // 门内只做状态判定与 CAS(Finalizing)：耗时的回收与记录写入一律在门外执行。
            await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var current = Volatile.Read(ref _ownership);
                if (current is OwnershipFinalized or OwnershipLocalHandlesReleased) return;
                if (current == OwnershipFinalizing)
                {
                    waitForOther = true;
                }
                else if (current == OwnershipHandedOff && !allowAfterHandOff)
                {
                    // 普通后台移交后 Dispose 仍是安全网 no-op；Retire 由追踪器按整树退出证据执行。
                    return;
                }
                else if (Interlocked.CompareExchange(ref _ownership, OwnershipFinalizing, current) == current)
                {
                    won = true;
                }
            }
            finally
            {
                _transitionGate.Release();
            }

            if (won) break;
            if (!waitForOther) continue;

            // 另一个终结者正在收尾：等它完成；它失败时默认把失败重放给本次调用方（Dispose 显式忽略）。
            await _finalizedSignal.Task.ConfigureAwait(false);
            if (rethrowOtherFinalizerFailure) Volatile.Read(ref _finalizationFailure)?.Throw();
            return;
        }

        try
        {
            await FinalizeCoreAsync(wholeTreeExitConfirmed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _finalizationFailure, ExceptionDispatchInfo.Capture(ex));
            throw;
        }
        finally
        {
            Interlocked.Exchange(ref _ownership, OwnershipFinalized);
            ReleaseLock();
            _finalizedSignal.TrySetResult();
        }
    }

    private async Task FinalizeCoreAsync(bool wholeTreeExitConfirmed, CancellationToken cancellationToken)
    {
        if (!wholeTreeExitConfirmed)
        {
            Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Retained);
            await WriteRetainedAsync("the lease was finalized without whole-tree exit evidence").ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Retiring);
        await SandboxRuntimeTempSlotLeaseStore.WriteAsync(
                  _sandboxHome, SlotIndex,
                  BuildRecord(SandboxRuntimeTempSlotState.Retiring, includeIdentity: true, retainedReason: null),
                  cancellationToken)
              .ConfigureAwait(false);

        SandboxRuntimeTempSlotReclaimResult result;
        try
        {
            result = await SandboxRuntimeTempSlotReclaimer.ReclaimAsync(_slot, wholeTreeExitConfirmed: true,
                                                                        _reclaimOptions, cancellationToken)
                                                          .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 回收抛错（含身份不符与取消）：先落保留态再原样上抛，绝不吞掉证据不足。写失败不改变上抛的异常类型
            // （DESIGN 与调用方依赖原始类型），但会挂到异常 Data 与诊断里，绝不静默。
            Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Retained);
            var writeError = await TryWriteRetainedAsync($"the slot reclamation failed: {ex.Message}")
                                 .ConfigureAwait(false);
            if (writeError is not null) ex.Data["retained-write-failure"] = writeError;
            throw;
        }

        if (result.Reclaimed)
        {
            await SandboxRuntimeTempSlotLeaseStore.WriteAsync(
                      _sandboxHome, SlotIndex,
                      BuildRecord(SandboxRuntimeTempSlotState.Free, includeIdentity: false, retainedReason: null),
                      cancellationToken)
                  .ConfigureAwait(false);
            Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Free);
            return;
        }

        Volatile.Write(ref _state, (int)SandboxRuntimeTempSlotState.Retained);
        var issues = string.Join("; ", result.Issues.Select(issue => $"{issue.Path}: {issue.Reason}"));
        // 回收未完成必须留证：写失败时抛 IOException（含槽位路径、未回收原因与写失败原因），绝不静默当作已收尾。
        await WriteRetainedOrThrowAsync($"the slot directory was not fully reclaimed: {issues}")
              .ConfigureAwait(false);
    }

    private SandboxRuntimeTempSlotLeaseRecord BuildRecord(
        SandboxRuntimeTempSlotState state, bool includeIdentity, string? retainedReason) =>
        SandboxRuntimeTempSlotLeaseStore.CreateRecord(
            SlotIndex, state, _capabilitySid,
            includeIdentity ? _slot.Identity : null,
            includeIdentity ? _slot.WritableIdentity : null,
            includeIdentity ? TryCaptureCurrentProcessIdentity() : null,
            retainedReason);

    private Task WriteRetainedAsync(string reason) =>
        SandboxRuntimeTempSlotLeaseStore.WriteAsync(
            _sandboxHome, SlotIndex,
            SandboxRuntimeTempSlotLeaseStore.CreateRetainedRecord(
                SlotIndex, reason, BuildRecord(SandboxRuntimeTempSlotState.Retained, includeIdentity: true, null),
                _capabilitySid),
            CancellationToken.None);

    /// <summary>
    ///     <para>
    ///         尽力写保留态并返回写失败异常（成功返回 null）。调用方必须自行把失败带出（挂到原始异常的
    ///         <see cref="Exception.Data" /> 或抛出），因为 <see cref="SandboxDiagnosticLog.Event" /> 是
    ///         <c>[Conditional("DEBUG")]</c>，Release 下调用点会消失。
    ///     </para>
    ///     <para>
    ///         Best-effort retained write that returns the write failure (null on success). Callers must surface the
    ///         failure themselves (attach it to the original exception's <see cref="Exception.Data" /> or throw), because
    ///         <see cref="SandboxDiagnosticLog.Event" /> is <c>[Conditional("DEBUG")]</c> and its call site disappears
    ///         in Release builds.
    ///     </para>
    /// </summary>
    private async Task<Exception?> TryWriteRetainedAsync(string reason)
    {
        try
        {
            await WriteRetainedAsync(reason).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot",
                $"retained-write-failed slot={SlotIndex} type={ex.GetType().Name} message='{ex.Message}'");
            return ex;
        }
    }

    /// <summary>
    ///     <para>
    ///         写保留态，失败时抛出 <see cref="IOException" />（含槽位路径、未回收原因与写失败原因，inner 为写入
    ///         异常）。用于"回收未完成"这条必须留证的路径：留证失败绝不能表现为收尾成功。
    ///     </para>
    ///     <para>
    ///         Writes the retained state and throws <see cref="IOException" /> on failure (carrying the slot path, the
    ///         reclamation reason, and the write failure as the inner exception). Used by the "reclamation incomplete"
    ///         path, where failing to leave evidence must never look like a completed teardown.
    ///     </para>
    /// </summary>
    private async Task WriteRetainedOrThrowAsync(string reason)
    {
        try
        {
            await WriteRetainedAsync(reason).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(
                $"The runtime temp slot '{_slot.Directory}' was not fully reclaimed ({reason}) and its retained state " +
                $"could not be persisted, so the on-disk lease may still claim the slot is usable: {ex.Message}", ex);
        }
    }

    private void ReleaseLock() => Interlocked.Exchange(ref _lock, null)?.Dispose();

    private static SandboxElevatedProcessIdentity? TryCaptureCurrentProcessIdentity()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            return SandboxElevatedProcessIdentity.TryCapture(current);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }
}
