namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>跨驱动实例共享的模拟外部工具执行账本，同时按 (RunId, InvocationId) 与 ToolName 精确计数。</para>
///     <para>External simulated-tool execution ledger shared across driver instances, counting by both (RunId, InvocationId) and ToolName.</para>
/// </summary>
public sealed class SimulatedExternalToolLedger
{
    private readonly Dictionary<(string RunId, string InvocationId), int> _byInvocation = new();
    private readonly Dictionary<string, int> _byToolName = new(StringComparer.Ordinal);

    public int TotalExecutions { get; private set; }

    public void RecordExecution(string runId, string invocationId, string toolName)
    {
        var key = (runId, invocationId);
        _byInvocation.TryGetValue(key, out var invCount);
        _byInvocation[key] = invCount + 1;

        _byToolName.TryGetValue(toolName, out var toolCount);
        _byToolName[toolName] = toolCount + 1;
        TotalExecutions++;
    }

    public int GetCountByInvocation(string runId, string invocationId) =>
        _byInvocation.TryGetValue((runId, invocationId), out var count) ? count : 0;

    public int GetCountByToolName(string toolName) =>
        _byToolName.TryGetValue(toolName, out var count) ? count : 0;
}

/// <summary>
///     <para>
///         最小、确定性的测试侧事务 A/B 执行场景驱动（模型层故障验证，不等同于真实 SQLite、进程崩溃或断电验收）。
///         派发前严格复核已持久化身份/能力/授权/检查阻断，并区分数据库提交幂等与外部工具派发许可。
///     </para>
///     <para>
///         Minimal, deterministic test-side Transaction A/B execution driver (model-layer fault verification, not
///         real SQLite, process-crash, or power-loss verification). Verifies persisted identity, capability,
///         authorization, and inspection blocks before dispatch, and separates commit idempotency from dispatch permission.
///     </para>
/// </summary>
public sealed class ContractToolExecutionDriver
{
    private readonly ReferenceContractStateMachine _store;
    private readonly SimulatedExternalToolLedger _ledger;
    private bool _writerPoisoned;

    public ContractToolExecutionDriver(
        ReferenceContractStateMachine store,
        SimulatedExternalToolLedger?  ledger = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store  = store;
        _ledger = ledger ?? new SimulatedExternalToolLedger();
    }

    public bool IsWriterPoisoned => _writerPoisoned;

    public SimulatedExternalToolLedger Ledger => _ledger;

    public int GetExecutionCount(string toolName) => _ledger.GetCountByToolName(toolName);

    public int GetExecutionCount(string runId, string invocationId) => _ledger.GetCountByInvocation(runId, invocationId);

    /// <summary>
    ///     <para>驱动单个工具轮次：先复核持久化事实，再执行事务 A、模拟派发与事务 B；幂等重放绝不触发重新派发。</para>
    ///     <para>Drives one tool round: verifies persisted facts first, then runs TxA, simulated dispatch, and TxB; idempotent replays never re-dispatch.</para>
    /// </summary>
    public DriverRoundOutcome ExecuteRound(
        string                       sessionId,
        string                       turnId,
        string                       runId,
        int                          completeBoundaryBeforeRound,
        IReadOnlyList<SimulatedCall> calls,
        DriverFaultInjection?        fault          = null,
        string                       commitIdPrefix = "")
    {
        var faultKind = fault?.Kind ?? DriverFaultKind.None;
        var targetInv = fault?.TargetInvocationId;

        for (var i = 0; i < calls.Count; i++)
        {
            var call = calls[i];
            if (_writerPoisoned)
                return new DriverRoundOutcome(Completed : false, StoppedDueToFault : true, LastCommitId : null);

            // 派发前严格复核已持久化身份、能力、授权、Run 活动态与既有检查阻断（早于事务 A 与任何模拟副作用）。
            var preCheck = ValidateBeforeDispatch(sessionId, turnId, runId, call);
            if (!preCheck.ShouldProceed)
                return new DriverRoundOutcome(Completed : false, StoppedDueToFault : false, LastCommitId : null);

            var isTarget    = targetInv is null || targetInv == call.InvocationId;
            var txACommitId = $"{commitIdPrefix}{runId}:{call.InvocationId}:txA";
            var txBCommitId = $"{commitIdPrefix}{runId}:{call.InvocationId}:txB";

            // 1. 事务 A（派发前可靠提交）
            if (call.SideEffects)
            {
                if (isTarget && faultKind == DriverFaultKind.TxAFailBeforeCommit)
                {
                    _writerPoisoned = true;
                    return new DriverRoundOutcome(false, true, txACommitId);
                }

                var txAReceipt = _store.Commit(new ContractCommitRequest(sessionId, txACommitId, [
                    new ToolExecutionIntentCommittedEvent(turnId, runId, call.InvocationId, call.CallId,
                                                          call.ToolName, call.Capability, true,
                                                          completeBoundaryBeforeRound,
                                                          $"inflight {call.ToolName}",
                                                          call.IncludesMcpImageObservationIntent)
                ]));

                // 数据库提交幂等不代表获得新的工具派发许可：命中已有 CommitId 绝不进入派发。
                if (txAReceipt.WasIdempotentReplay)
                    return new DriverRoundOutcome(false, false, txACommitId);

                if (isTarget && faultKind == DriverFaultKind.TxALostResponseAfterCommit)
                {
                    _writerPoisoned = true;
                    return new DriverRoundOutcome(false, true, txACommitId);
                }

                if (isTarget && faultKind == DriverFaultKind.CancelAfterTxABeforeDispatch)
                {
                    var events = new List<ContractEvent>();
                    for (var j = i; j < calls.Count; j++)
                        events.Add(new ToolKnownNotStartedEvent(turnId, runId, calls[j].InvocationId,
                                                                "The run was cancelled before this call started."));
                    var cancelCommitId = $"{commitIdPrefix}{runId}:{call.InvocationId}:d2-cancel";
                    _store.Commit(new ContractCommitRequest(sessionId, cancelCommitId, events));
                    return new DriverRoundOutcome(false, false, cancelCommitId);
                }
            }
            else if (_store.TryFindCommit(txBCommitId) is not null)
            {
                // 只读调用若对应结算提交已存在，不重复派发。
                return new DriverRoundOutcome(false, false, txBCommitId);
            }

            // 2. 事务外真实派发模拟工具（递增跨驱动共享账本）
            _ledger.RecordExecution(runId, call.InvocationId, call.ToolName);

            // 3. 事务 B（结果结算）
            if (isTarget && faultKind == DriverFaultKind.TxBFailBeforeCommit)
            {
                _writerPoisoned = true;
                return new DriverRoundOutcome(false, true, txBCommitId);
            }

            _store.Commit(new ContractCommitRequest(sessionId, txBCommitId, [
                new ToolConfirmedResultEvent(turnId, runId, call.InvocationId, true, $"ok:{call.ToolName}")
            ]));

            if (isTarget && faultKind == DriverFaultKind.TxBLostResponseAfterCommit)
            {
                _writerPoisoned = true;
                return new DriverRoundOutcome(false, true, txBCommitId);
            }
        }

        return new DriverRoundOutcome(true, false, null);
    }

    /// <summary>
    ///     <para>模拟重开后按稳定 CommitId 只读核对并重建恢复视图，不触发任何外部工具派发。</para>
    ///     <para>Simulates reopen reconciliation by CommitId and event replay without dispatching any external tool.</para>
    /// </summary>
    public (ContractCommitReceipt? Receipt, SessionRecoveryView Recovered) ReopenAndReconcile(string commitId) =>
        (_store.TryFindCommit(commitId), _store.RebuildFromCommittedEvents());

    private (bool ShouldProceed, ToolInvocationProjection Persisted) ValidateBeforeDispatch(
        string sessionId, string turnId, string runId, SimulatedCall call)
    {
        var view = _store.GetRecoveryView();
        if (view.SessionId != sessionId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Session '{sessionId}' does not match store session '{view.SessionId}'.");
        if (!view.Runs.TryGetValue(runId, out var run) || run.TurnId != turnId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Run '{runId}' does not exist in turn '{turnId}'.");
        if (run.IsFinished || run.IsDetachedByRecovery)
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Run '{runId}' is not active (finished or detached by recovery); dispatch is prohibited.");

        var key = new ToolInvocationKey(sessionId, runId, call.InvocationId);
        if (!view.Invocations.TryGetValue(key, out var persisted) || persisted.TurnId != turnId)
            throw new ContractViolationException(ContractErrorKind.UnknownInvocation,
                                                 $"Invocation '{call.InvocationId}' is not registered in run '{runId}'.");

        // 严格核对传入调用身份与已登记事实，防止绕过事务 A 或冒名派发。
        if (persisted.CallId      != call.CallId     ||
            persisted.ToolName    != call.ToolName   ||
            persisted.Capability  != call.Capability ||
            persisted.SideEffects != call.SideEffects)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Dispatch input for '{call.InvocationId}' contradicts persisted prepared facts.");

        // 已有可靠意图或已达终态（ConfirmedResult / KnownNotStarted / UnknownResult）的调用绝不重新派发。
        if (persisted.Lifecycle is ToolLifecycleStage.IntentCommitted or ToolLifecycleStage.Settled)
            return (false, persisted);

        if (persisted.Lifecycle == ToolLifecycleStage.Declared)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{call.InvocationId}' is not prepared yet.");
        if (persisted.AuthorizationStatus == ToolAuthorizationStatus.ExplicitlyDenied)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Denied invocation '{call.InvocationId}' cannot be dispatched.");
        if (persisted.SideEffects &&
            (persisted.Lifecycle != ToolLifecycleStage.Authorized ||
             persisted.AuthorizationStatus == ToolAuthorizationStatus.None))
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Side-effect invocation '{call.InvocationId}' lacks required authorization.");
        if (persisted.RequiresMcpImageObservationIntent && !call.IncludesMcpImageObservationIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"MCP image invocation '{call.InvocationId}' requires image-observation intent.");

        // 在提交本调用事务 A 之前检查既有未确认未知副作用阻断（与本调用事务 A 后自身暂时未知状态严格区分）。
        if (persisted.SideEffects && !view.CanDispatchSideEffects)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "Existing unacknowledged unknown side effects block dispatching new side-effect tools.");

        return (true, persisted);
    }

    public sealed record SimulatedCall(
        string InvocationId,
        string CallId,
        string ToolName,
        string Capability,
        bool   SideEffects,
        bool   IncludesMcpImageObservationIntent = false);

    public sealed record DriverFaultInjection(DriverFaultKind Kind, string? TargetInvocationId = null);

    public sealed record DriverRoundOutcome(bool Completed, bool StoppedDueToFault, string? LastCommitId);
}

public enum DriverFaultKind
{
    None,
    TxAFailBeforeCommit,
    TxALostResponseAfterCommit,
    CancelAfterTxABeforeDispatch,
    TxBFailBeforeCommit,
    TxBLostResponseAfterCommit
}
