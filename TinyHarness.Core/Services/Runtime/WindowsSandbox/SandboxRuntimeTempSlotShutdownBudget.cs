namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         一次宿主退出交接共享的单调预算：后台排空等待与接续握手各只有一份总量，所有追踪器与槽位入口共同消费，
///         因此单个入口不会重新起算等待，也不会把多次握手期限叠加成无界的退出耗时。
///     </para>
///     <para>
///         The monotonic budget shared by one host-shutdown hand-off: exactly one total background-drain wait and one
///         total continuation-handshake allowance are consumed by every tracker and slot entry, so no entry restarts
///         the wait and multiple handshake deadlines never add up to an unbounded exit time.
///     </para>
/// </summary>
internal sealed class SandboxRuntimeTempSlotShutdownBudget
{
    private readonly TimeSpan     _handshakeBudget;
    private readonly long         _startedAt;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan     _waitBudget;

    /// <summary>
    ///     <para>
    ///         以总排空等待与总握手预算创建共享预算；两者都必须非负。构造时读取一次起始时间戳，此后
    ///         <see cref="RemainingWait" /> 与 <see cref="RemainingHandshake" /> 只按单调时钟递减。
    ///     </para>
    ///     <para>
    ///         Creates the shared budget from the total drain wait and the total handshake allowance; both must be
    ///         non-negative. The start timestamp is read once, after which <see cref="RemainingWait" /> and
    ///         <see cref="RemainingHandshake" /> only decrease on the monotonic clock.
    ///     </para>
    /// </summary>
    /// <param name="waitBudget">
    ///     <para>所有入口共享的后台排空等待总量，必须非负。</para>
    ///     <para>The total background-drain wait shared by every entry; it must be non-negative.</para>
    /// </param>
    /// <param name="handshakeBudget">
    ///     <para>所有接续进程握手共享的总预算，必须非负。</para>
    ///     <para>The total handshake allowance shared by every continuation process; it must be non-negative.</para>
    /// </param>
    /// <param name="timeProvider">
    ///     <para>可选单调时钟来源，省略时使用系统时钟。</para>
    ///     <para>The optional monotonic clock source; the system clock is used when omitted.</para>
    /// </param>
    internal SandboxRuntimeTempSlotShutdownBudget(
        TimeSpan waitBudget, TimeSpan handshakeBudget, TimeProvider? timeProvider = null)
    {
        if (waitBudget < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(waitBudget), waitBudget,
                                                  "The shutdown drain wait budget must be non-negative.");
        if (handshakeBudget < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(handshakeBudget), handshakeBudget,
                                                  "The shutdown handshake budget must be non-negative.");

        _waitBudget      = waitBudget;
        _handshakeBudget = handshakeBudget;
        _timeProvider    = timeProvider ?? TimeProvider.System;
        _startedAt       = _timeProvider.GetTimestamp();
    }

    /// <summary>
    ///     <para>共享排空等待的剩余时间；到期后恒为零。</para>
    ///     <para>The remaining shared drain wait; it stays zero after expiry.</para>
    /// </summary>
    internal TimeSpan RemainingWait => Remaining(_waitBudget);

    /// <summary>
    ///     <para>共享握手预算的剩余时间；到期后恒为零。</para>
    ///     <para>The remaining shared handshake allowance; it stays zero after expiry.</para>
    /// </summary>
    internal TimeSpan RemainingHandshake => Remaining(_handshakeBudget);

    private TimeSpan Remaining(TimeSpan total)
    {
        var remaining = total - _timeProvider.GetElapsedTime(_startedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }
}