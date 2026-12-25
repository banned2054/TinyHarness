namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         单次增量提交真实路径的分段计时快照（以 <see cref="System.Diagnostics.Stopwatch.Frequency" /> 为频率的原始 ticks）。
///         仅在诊断探针显式挂载到 <see cref="SessionContentIncrementalStore.CommitStageTimings" /> 时记录，默认零开销。
///     </para>
///     <para>
///         Per-commit stage-timing snapshot in raw Stopwatch ticks for the real incremental commit path. Recorded only
///         when a diagnostic probe attaches it to <see cref="SessionContentIncrementalStore.CommitStageTimings" />;
///         disabled by default with no timing overhead.
///     </para>
/// </summary>
internal sealed class SessionContentCommitStageTimings
{
    public long PrepareTicks;
    public long GateWaitTicks;
    public long OpenAndBeginTicks;
    public long DataVersionTicks;
    public long ReplayPrecheckTicks;
    public long SessionAndParentTicks;
    public long CommitBodyTicks;
    public long WriteFactsTicks;
    public long BeforeCommitHookTicks;
    public long TxCommitTicks;
    public long BeginImmediateSqlTicks;
    public long BeginTxMetaVerifyTicks;
    public long ActiveTxStartTimestamp;
    public long TxCommitStartTimestamp;
    public long TxCommitEndTimestamp;

    public void Reset()
    {
        PrepareTicks           = 0;
        GateWaitTicks          = 0;
        OpenAndBeginTicks      = 0;
        DataVersionTicks       = 0;
        ReplayPrecheckTicks    = 0;
        SessionAndParentTicks  = 0;
        CommitBodyTicks        = 0;
        WriteFactsTicks        = 0;
        BeforeCommitHookTicks  = 0;
        TxCommitTicks          = 0;
        BeginImmediateSqlTicks = 0;
        BeginTxMetaVerifyTicks = 0;
        ActiveTxStartTimestamp = 0;
        TxCommitStartTimestamp = 0;
        TxCommitEndTimestamp = 0;
    }

    public SessionContentCommitStageSample Snapshot() =>
        new(PrepareTicks, GateWaitTicks, OpenAndBeginTicks, DataVersionTicks, ReplayPrecheckTicks,
            SessionAndParentTicks, CommitBodyTicks, WriteFactsTicks, BeforeCommitHookTicks, TxCommitTicks,
            BeginImmediateSqlTicks, BeginTxMetaVerifyTicks);
}

internal readonly record struct SessionContentCommitStageSample(
    long PrepareTicks,
    long GateWaitTicks,
    long OpenAndBeginTicks,
    long DataVersionTicks,
    long ReplayPrecheckTicks,
    long SessionAndParentTicks,
    long CommitBodyTicks,
    long WriteFactsTicks,
    long BeforeCommitHookTicks,
    long TxCommitTicks,
    long BeginImmediateSqlTicks = 0,
    long BeginTxMetaVerifyTicks = 0)
{
    public double TotalMs() => TicksToMs(PrepareTicks + GateWaitTicks + OpenAndBeginTicks + DataVersionTicks +
                                        ReplayPrecheckTicks + SessionAndParentTicks + CommitBodyTicks + TxCommitTicks +
                                        BeforeCommitHookTicks);

    public double WriteFactsMs() => TicksToMs(WriteFactsTicks);
    public double BodyOverheadMs() => TicksToMs(CommitBodyTicks) - WriteFactsMs();
    public double TxCommitMs() => TicksToMs(TxCommitTicks);
    public double OpenAndBeginMs() => TicksToMs(OpenAndBeginTicks);
    public double BeginImmediateSqlMs() => TicksToMs(BeginImmediateSqlTicks);

    private static double TicksToMs(long ticks) => ticks * (1000.0 / System.Diagnostics.Stopwatch.Frequency);
}
