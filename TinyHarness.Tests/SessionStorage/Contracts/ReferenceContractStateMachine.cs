using System.Collections.Immutable;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         仅存在于测试侧的小型、确定性纯内存参考状态机，用于表达并验证 R1-A 身份、提交幂等、
///         工具状态机、事务 A/B、完整协议边界与检查确认契约；不是生产存储实现。
///     </para>
///     <para>
///         A small, deterministic in-memory reference state machine kept strictly in the test project to express
///         and validate R1-A identity, commit idempotency, tool state machine, Transaction A/B, complete protocol
///         boundaries, and inspection acknowledgement contracts; not a production storage implementation.
///     </para>
/// </summary>
public sealed class ReferenceContractStateMachine
{
    private readonly List<CommittedBatch> _committedLog = [];
    private readonly Dictionary<string, CommittedBatch> _commitsById = new(StringComparer.Ordinal);
    private StateSnapshot _state = new();

    public long LastCommitPosition => _committedLog.Count;

    public IReadOnlyList<CommittedBatch> CommittedBatches => _committedLog.AsReadOnly();

    /// <summary>
    ///     <para>原子提交一个事件批次；重复 CommitId 按冻结后的等价内容幂等返回或拒绝冲突，任何失败不部分改变既有状态。</para>
    ///     <para>Atomically commits an event batch; duplicate CommitIds replay idempotently against frozen payloads or reject conflicts, and any failure leaves prior state untouched.</para>
    /// </summary>
    public ContractCommitReceipt Commit(ContractCommitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.SessionId))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun, "SessionId is required.");
        if (string.IsNullOrWhiteSpace(request.CommitId))
            throw new ContractViolationException(ContractErrorKind.DuplicateCommitConflict, "CommitId is required.");
        if (request.Events.Count == 0)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition, "Commit batch cannot be empty.");

        // 入口即深冻结嵌套集合（如 PatchFiles），确保后续调用方修改外部列表不会污染已提交事实或等价比较。
        var frozenEvents = ContractEventEquality.Freeze(request.Events);

        if (_commitsById.TryGetValue(request.CommitId, out var existing))
        {
            if (existing.SessionId == request.SessionId &&
                ContractEventEquality.AreEquivalent(existing.Events, frozenEvents))
                return new ContractCommitReceipt(existing.SessionId, existing.CommitId, existing.CommitPosition, true);

            throw new ContractViolationException(
                ContractErrorKind.DuplicateCommitConflict,
                $"CommitId '{request.CommitId}' already exists with different ownership or payload.");
        }

        var nextPosition = _committedLog.Count + 1L;
        var working      = _state.Clone();
        ApplyBatchToState(working, request.SessionId, nextPosition, frozenEvents);

        var committed = new CommittedBatch(request.SessionId, request.CommitId, nextPosition, frozenEvents);
        _committedLog.Add(committed);
        _commitsById.Add(committed.CommitId, committed);
        _state = working;
        return new ContractCommitReceipt(committed.SessionId, committed.CommitId, committed.CommitPosition, false);
    }

    /// <summary>
    ///     <para>模拟已提交但响应丢失后，重开只读查询指定 CommitId 是否已经可靠生效。</para>
    ///     <para>Simulates read-only reconciliation by CommitId after reopen when a commit response was lost.</para>
    /// </summary>
    public ContractCommitReceipt? TryFindCommit(string commitId) =>
        _commitsById.TryGetValue(commitId, out var batch)
            ? new ContractCommitReceipt(batch.SessionId, batch.CommitId, batch.CommitPosition, true)
            : null;

    /// <summary>
    ///     <para>返回当前增量投影对应的恢复语义视图。</para>
    ///     <para>Returns the semantic recovery view from the current incremental projection.</para>
    /// </summary>
    public SessionRecoveryView GetRecoveryView() => BuildRecoveryView(_state, LastCommitPosition);

    /// <summary>
    ///     <para>从零重放所有已提交事件并重建恢复视图，用于验证“当前投影 == 有效事件重建”。</para>
    ///     <para>Replays all committed events from scratch to rebuild the recovery view, verifying projection-vs-replay equivalence.</para>
    /// </summary>
    public SessionRecoveryView RebuildFromCommittedEvents()
    {
        var replayed = new StateSnapshot();
        foreach (var batch in _committedLog)
            ApplyBatchToState(replayed, batch.SessionId, batch.CommitPosition, batch.Events);
        return BuildRecoveryView(replayed, _committedLog.Count);
    }

    private static void ApplyBatchToState(
        StateSnapshot state, string sessionId, long commitPosition, IReadOnlyList<ContractEvent> events)
    {
        foreach (var @event in events)
        {
            switch (@event)
            {
                case SessionCreatedEvent created :
                    ApplySessionCreated(state, sessionId, commitPosition, created);
                    break;
                case TurnCreatedEvent turn :
                    EnsureSessionMatches(state, sessionId);
                    if (!state.Turns.Add(turn.TurnId))
                        throw new ContractViolationException(ContractErrorKind.DuplicateInvocation,
                                                             $"Turn '{turn.TurnId}' already exists.");
                    break;
                case RunStartedEvent runStarted :
                    ApplyRunStarted(state, sessionId, runStarted);
                    break;
                case RunFinishedEvent runFinished :
                    ApplyRunFinished(state, sessionId, runFinished);
                    break;
                case ToolDeclaredEvent declared :
                    ApplyToolDeclared(state, sessionId, commitPosition, declared);
                    break;
                case ToolPreparedEvent prepared :
                    ApplyToolPrepared(state, sessionId, prepared);
                    break;
                case ToolAuthorizedEvent authorized :
                    ApplyToolAuthorized(state, sessionId, authorized);
                    break;
                case ToolExecutionIntentCommittedEvent intent :
                    ApplyToolIntent(state, sessionId, commitPosition, intent);
                    break;
                case ToolKnownNotStartedEvent notStarted :
                    ApplyToolKnownNotStarted(state, sessionId, commitPosition, notStarted);
                    break;
                case ToolConfirmedResultEvent confirmed :
                    ApplyToolConfirmedResult(state, sessionId, commitPosition, confirmed);
                    break;
                case ToolUnknownResultEvent unknown :
                    ApplyToolUnknownResult(state, sessionId, commitPosition, unknown);
                    break;
                case ProtocolMessageAppendedEvent protocolMsg :
                    ApplyProtocolMessageAppended(state, sessionId, protocolMsg);
                    break;
                case ProtocolBoundaryAdvancedEvent boundary :
                    ApplyProtocolBoundary(state, sessionId, boundary);
                    break;
                case SessionRecoveredEvent recovered :
                    ApplySessionRecovered(state, sessionId, recovered);
                    break;
                case InspectionAcknowledgedEvent ack :
                    ApplyInspectionAcknowledged(state, sessionId, commitPosition, ack);
                    break;
                default :
                    throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                         $"Unsupported contract event '{@event.GetType().Name}'.");
            }
        }
    }

    private static void ApplySessionCreated(
        StateSnapshot state, string sessionId, long commitPosition, SessionCreatedEvent created)
    {
        if (state.SessionId is not null || commitPosition != 1)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "SessionCreated must occur exactly once at CommitPosition 1.");
        if (created.SessionId != sessionId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"SessionCreated id '{created.SessionId}' does not match batch session '{sessionId}'.");
        state.SessionId = created.SessionId;
    }

    private static void ApplyRunStarted(StateSnapshot state, string sessionId, RunStartedEvent runStarted)
    {
        EnsureSessionMatches(state, sessionId);
        if (!state.Turns.Contains(runStarted.TurnId))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Unknown turn '{runStarted.TurnId}'.");
        if (state.Runs.ContainsKey(runStarted.RunId))
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Run '{runStarted.RunId}' already exists.");
        if (state.ActiveRunId is not null)
            throw new ContractViolationException(
                ContractErrorKind.InvalidRunLifecycle,
                $"Session already has an active run '{state.ActiveRunId}'; cannot start concurrent run '{runStarted.RunId}' without termination or explicit recovery.");
        if (state.OpenProtocolToolGroupRunId is not null)
            throw new ContractViolationException(
                ContractErrorKind.InvalidProtocolBoundary,
                $"Cannot start run '{runStarted.RunId}' while incomplete protocol tool group from run '{state.OpenProtocolToolGroupRunId}' has not been explicitly recovered.");

        state.Runs.Add(runStarted.RunId,
                       new RunProjection(runStarted.TurnId, runStarted.RunId, runStarted.ModelSelectionRevision,
                                         false, null, null));
        state.ActiveRunId = runStarted.RunId;
    }

    private static void ApplyProtocolMessageAppended(
        StateSnapshot state, string sessionId, ProtocolMessageAppendedEvent msg)
    {
        EnsureSessionMatches(state, sessionId);
        if (!state.Runs.TryGetValue(msg.RunId, out var run))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Protocol message references unknown run '{msg.RunId}'.");
        if (run.IsFinished || run.IsDetachedByRecovery || state.ActiveRunId != msg.RunId)
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Run '{msg.RunId}' is not the active run and cannot append protocol messages.");

        if (msg.ProtocolIndex != state.ProtocolMessageCount)
            throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                 $"Expected contiguous ProtocolIndex {state.ProtocolMessageCount}, got {msg.ProtocolIndex}.");

        switch (msg.Role)
        {
            case "System" or "User" :
                if (state.OpenProtocolToolGroupRunId is not null)
                    throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                         "Cannot append System/User message inside an incomplete tool group.");
                state.ProtocolMessageCount++;
                state.DerivedCompleteProtocolBoundary = state.ProtocolMessageCount;
                state.VerifiedCompleteProtocolBoundaries.Add(state.ProtocolMessageCount);
                break;
            case "Assistant" :
                if (state.OpenProtocolToolGroupRunId is not null)
                    throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                         "Cannot append Assistant message inside an incomplete tool group.");
                state.ProtocolMessageCount++;
                if (msg.DeclaredCallIds is { Count: > 0 } declaredIds)
                {
                    foreach (var id in declaredIds)
                        if (string.IsNullOrWhiteSpace(id) || !state.PendingProtocolToolCallIds.Add(id))
                            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                                 "Assistant DeclaredCallIds must be non-empty and unique within one round.");
                    state.OpenProtocolToolGroupRunId = msg.RunId;
                }
                else
                {
                    state.DerivedCompleteProtocolBoundary = state.ProtocolMessageCount;
                    state.VerifiedCompleteProtocolBoundaries.Add(state.ProtocolMessageCount);
                }
                break;
            case "Tool" :
                if (state.OpenProtocolToolGroupRunId != msg.RunId ||
                    string.IsNullOrWhiteSpace(msg.ToolCallId)     ||
                    !state.PendingProtocolToolCallIds.Remove(msg.ToolCallId))
                    throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                         $"Tool message '{msg.ToolCallId ?? "(null)"}' does not match an open tool call in run '{msg.RunId}'.");
                state.ProtocolMessageCount++;
                if (state.PendingProtocolToolCallIds.Count == 0)
                {
                    state.OpenProtocolToolGroupRunId      = null;
                    state.DerivedCompleteProtocolBoundary = state.ProtocolMessageCount;
                    state.VerifiedCompleteProtocolBoundaries.Add(state.ProtocolMessageCount);
                }
                break;
            default :
                throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                     $"Unsupported protocol role '{msg.Role}'.");
        }
    }

    private static void ApplyRunFinished(StateSnapshot state, string sessionId, RunFinishedEvent runFinished)
    {
        EnsureSessionMatches(state, sessionId);
        if (!state.Runs.TryGetValue(runFinished.RunId, out var run) || run.TurnId != runFinished.TurnId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Unknown run '{runFinished.RunId}' in turn '{runFinished.TurnId}'.");
        if (run.IsFinished || run.IsDetachedByRecovery || state.ActiveRunId != runFinished.RunId)
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Run '{runFinished.RunId}' is not active and cannot be finished.");
        state.Runs[runFinished.RunId] = run with { IsFinished = true, Status = runFinished.Status, Error = runFinished.Error };
        state.ActiveRunId             = null;
    }

    private static void ApplySessionRecovered(
        StateSnapshot state, string sessionId, SessionRecoveredEvent recovered)
    {
        EnsureSessionMatches(state, sessionId);
        if (string.IsNullOrWhiteSpace(recovered.PreviousRunId) || string.IsNullOrWhiteSpace(recovered.Reason))
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 "Session recovery requires non-empty PreviousRunId and Reason.");
        if (!state.Runs.TryGetValue(recovered.PreviousRunId, out var prevRun))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Session recovery references unknown run '{recovered.PreviousRunId}'.");

        var isDanglingActiveRun      = state.ActiveRunId == recovered.PreviousRunId;
        var isTerminatedOpenTailRun  = prevRun.IsFinished && state.OpenProtocolToolGroupRunId == recovered.PreviousRunId;
        if (!isDanglingActiveRun && !isTerminatedOpenTailRun)
            throw new ContractViolationException(
                ContractErrorKind.InvalidRunLifecycle,
                $"Run '{recovered.PreviousRunId}' is neither an active dangling run nor a terminated run with an open protocol tool group.");

        if (recovered.RewoundToProtocolBoundary != state.DerivedCompleteProtocolBoundary ||
            !state.VerifiedCompleteProtocolBoundaries.Contains(recovered.RewoundToProtocolBoundary))
            throw new ContractViolationException(
                ContractErrorKind.InvalidProtocolBoundary,
                $"Recovery boundary {recovered.RewoundToProtocolBoundary} must match the last verified complete protocol boundary {state.DerivedCompleteProtocolBoundary}.");

        // 崩溃恢复脱离悬空活动 Run 时，不补造 Run 终态，不升级悬空 Prepared/Authorized，不清除任何未知结果与检查阻断。
        if (isDanglingActiveRun)
        {
            state.Runs[recovered.PreviousRunId] = prevRun with { IsDetachedByRecovery = true };
            state.ActiveRunId                   = null;
        }

        if (state.OpenProtocolToolGroupRunId == recovered.PreviousRunId)
        {
            state.ProtocolMessageCount       = state.DerivedCompleteProtocolBoundary;
            state.OpenProtocolToolGroupRunId = null;
            state.PendingProtocolToolCallIds.Clear();
        }
    }

    private static void ApplyToolDeclared(
        StateSnapshot state, string sessionId, long commitPosition, ToolDeclaredEvent declared)
    {
        EnsureActiveRunExists(state, sessionId, declared.TurnId, declared.RunId);
        if (string.IsNullOrWhiteSpace(declared.InvocationId) ||
            string.IsNullOrWhiteSpace(declared.CallId)       ||
            string.IsNullOrWhiteSpace(declared.ToolName)     ||
            string.IsNullOrWhiteSpace(declared.DisplayEntryId))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 "Tool declaration requires non-empty InvocationId, CallId, ToolName, and DisplayEntryId.");

        var key = new ToolInvocationKey(sessionId, declared.RunId, declared.InvocationId);
        if (state.Invocations.ContainsKey(key))
            throw new ContractViolationException(ContractErrorKind.DuplicateInvocation,
                                                 $"Duplicate tool invocation '{key.InvocationId}' in run '{key.RunId}'.");

        state.Invocations.Add(key, new ToolInvocationProjection(
            Key                               : key,
            TurnId                            : declared.TurnId,
            CallId                            : declared.CallId,
            RoundIndex                        : declared.RoundIndex,
            ToolName                          : declared.ToolName,
            Capability                        : null,
            SideEffects                       : false,
            DisplayEntryId                    : declared.DisplayEntryId,
            Lifecycle                         : ToolLifecycleStage.Declared,
            Outcome                           : ToolOutcomeState.Pending,
            BusinessSucceeded                 : null,
            AuthorizationStatus               : ToolAuthorizationStatus.None,
            HasDurableIntent                  : false,
            RequiresMcpImageObservationIntent : false,
            HasMcpImageObservationIntent      : false,
            PendingInspectionReason           : null,
            NotStartedReason                  : null,
            PreparationError                  : null,
            ApprovalOutcome                   : null,
            LastOutcomeCommitPosition         : commitPosition,
            RequiresInspection                : false));
    }

    private static void ApplyToolPrepared(StateSnapshot state, string sessionId, ToolPreparedEvent prepared)
    {
        EnsureActiveRunExists(state, sessionId, prepared.TurnId, prepared.RunId);
        var existing = RequireInvocation(state, sessionId, prepared.TurnId, prepared.RunId, prepared.InvocationId);
        if (existing.Lifecycle != ToolLifecycleStage.Declared || existing.Outcome != ToolOutcomeState.Pending)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{prepared.InvocationId}' cannot transition to Prepared from {existing.Lifecycle}/{existing.Outcome}.");
        if (existing.CallId != prepared.CallId || existing.ToolName != prepared.ToolName)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Invocation '{prepared.InvocationId}' identity mismatch during preparation.");
        if (string.IsNullOrWhiteSpace(prepared.Capability))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 "Prepared tool requires a non-empty normalized capability.");

        // 副作用属性必须与规范化能力契约一致，禁止仅凭工具名猜测。
        var expectedSideEffects = !ToolCapabilities.IsReadOnly(prepared.Capability);
        if (prepared.SideEffects != expectedSideEffects)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Capability '{prepared.Capability}' requires SideEffects={expectedSideEffects}.");
        if (prepared.RequiresMcpImageObservationIntent && prepared.Capability != ToolCapabilities.McpCall)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 "MCP image observation intent requirement applies only to mcp.call capability.");

        state.Invocations[existing.Key] = existing with
        {
            Capability                        = prepared.Capability,
            SideEffects                       = prepared.SideEffects,
            RequiresMcpImageObservationIntent = prepared.RequiresMcpImageObservationIntent,
            Lifecycle                         = ToolLifecycleStage.Prepared
        };
    }

    private static void ApplyToolAuthorized(StateSnapshot state, string sessionId, ToolAuthorizedEvent authorized)
    {
        EnsureActiveRunExists(state, sessionId, authorized.TurnId, authorized.RunId);
        var existing = RequireInvocation(state, sessionId, authorized.TurnId, authorized.RunId, authorized.InvocationId);
        if (existing.Lifecycle != ToolLifecycleStage.Prepared || existing.Outcome != ToolOutcomeState.Pending)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{authorized.InvocationId}' cannot transition to Authorized from {existing.Lifecycle}/{existing.Outcome}.");
        if (authorized.Status == ToolAuthorizationStatus.None || string.IsNullOrWhiteSpace(authorized.Outcome))
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "Tool authorization requires an explicit structured status and non-empty outcome.");

        state.Invocations[existing.Key] = existing with
        {
            Lifecycle           = ToolLifecycleStage.Authorized,
            AuthorizationStatus = authorized.Status,
            ApprovalOutcome     = authorized.Outcome
        };
    }

    private static void ApplyToolIntent(
        StateSnapshot state, string sessionId, long commitPosition, ToolExecutionIntentCommittedEvent intent)
    {
        EnsureActiveRunExists(state, sessionId, intent.TurnId, intent.RunId);
        var existing = RequireInvocation(state, sessionId, intent.TurnId, intent.RunId, intent.InvocationId);

        // 事务 A 前必须已完成准备，且必须具备允许派发的结构化授权（显式拒绝或未授权一律拒绝）。
        if (existing.Lifecycle != ToolLifecycleStage.Authorized || existing.Outcome != ToolOutcomeState.Pending)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{intent.InvocationId}' must be Prepared and Authorized before committing execution intent (current: {existing.Lifecycle}/{existing.Outcome}).");
        if (existing.AuthorizationStatus is ToolAuthorizationStatus.None or ToolAuthorizationStatus.ExplicitlyDenied)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{intent.InvocationId}' cannot commit execution intent with authorization status '{existing.AuthorizationStatus}'.");

        // 身份、能力与副作用必须与已准备事实严格一致；已准备只读调用严禁通过 null 或篡改覆盖为副作用。
        if (existing.CallId != intent.CallId || existing.ToolName != intent.ToolName)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Invocation '{intent.InvocationId}' CallId/ToolName mismatch in execution intent.");
        if (existing.Capability is null || !existing.SideEffects || ToolCapabilities.IsReadOnly(existing.Capability))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Invocation '{intent.InvocationId}' was prepared as read-only or lacks capability; cannot commit side-effect intent.");
        if (string.IsNullOrWhiteSpace(intent.Capability) || intent.Capability != existing.Capability || !intent.SideEffects)
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Invocation '{intent.InvocationId}' capability/side-effects in intent contradict prepared fact.");
        if (string.IsNullOrWhiteSpace(intent.PendingInspectionReason))
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "Execution intent requires a non-empty PendingInspectionReason.");

        // MCP 图片调用必须原子携带图片观察意图。
        if (existing.RequiresMcpImageObservationIntent && !intent.IncludesMcpImageObservationIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"MCP image invocation '{intent.InvocationId}' requires atomic image-observation intent in Transaction A.");

        // 统一协议完整边界验证：事务 A 只能携带已提交的完整边界，或在本 Run 首个意图处合法提交已核实的轮前完整前缀，
        // 严禁在未结算轮次中凭任意整数越界推进。
        ValidateIntentProtocolBoundary(state, intent.RunId, intent.CompleteProtocolBoundary);

        state.CompleteProtocolBoundary = intent.CompleteProtocolBoundary;
        state.Invocations[existing.Key] = existing with
        {
            Lifecycle                    = ToolLifecycleStage.IntentCommitted,
            Outcome                      = ToolOutcomeState.UnknownResult,
            HasDurableIntent             = true,
            HasMcpImageObservationIntent = intent.IncludesMcpImageObservationIntent,
            PendingInspectionReason      = intent.PendingInspectionReason,
            LastOutcomeCommitPosition    = commitPosition
        };
    }

    private static void ApplyToolKnownNotStarted(
        StateSnapshot state, string sessionId, long commitPosition, ToolKnownNotStartedEvent notStarted)
    {
        EnsureActiveRunExists(state, sessionId, notStarted.TurnId, notStarted.RunId);
        var existing = RequireInvocation(state, sessionId, notStarted.TurnId, notStarted.RunId, notStarted.InvocationId);
        if (existing.Lifecycle == ToolLifecycleStage.Settled)
            throw new ContractViolationException(
                existing.Outcome == ToolOutcomeState.KnownNotStarted
                    ? ContractErrorKind.DuplicateTerminalEvent
                    : ContractErrorKind.TerminalStateConflict,
                $"Invocation '{notStarted.InvocationId}' is already settled as {existing.Outcome}.");

        // 仅接受结构化确定证据：明确未启动原因、准备失败错误（仅 Declared 阶段），或已记录的显式审批拒绝。
        // 严禁把任意非空 Approval 字符串（如 "Allow once"）当作未启动证据。
        var hasExplicitNotStartedReason = !string.IsNullOrWhiteSpace(notStarted.NotStartedReason);
        var hasValidPreparationError = !string.IsNullOrWhiteSpace(notStarted.PreparationError) &&
                                       existing.Lifecycle == ToolLifecycleStage.Declared;
        var hasExplicitDenial = existing.AuthorizationStatus == ToolAuthorizationStatus.ExplicitlyDenied;

        if (!hasExplicitNotStartedReason && !hasValidPreparationError && !hasExplicitDenial)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "KnownNotStarted requires an explicit NotStartedReason, a Declared-stage PreparationError, or an ExplicitlyDenied authorization.");

        state.Invocations[existing.Key] = existing with
        {
            Lifecycle                 = ToolLifecycleStage.Settled,
            Outcome                   = ToolOutcomeState.KnownNotStarted,
            BusinessSucceeded         = null,
            NotStartedReason          = notStarted.NotStartedReason,
            PreparationError          = notStarted.PreparationError ?? existing.PreparationError,
            ApprovalOutcome           = notStarted.Approval         ?? existing.ApprovalOutcome,
            LastOutcomeCommitPosition = commitPosition
        };
    }

    private static void ApplyToolConfirmedResult(
        StateSnapshot state, string sessionId, long commitPosition, ToolConfirmedResultEvent confirmed)
    {
        EnsureActiveRunExists(state, sessionId, confirmed.TurnId, confirmed.RunId);
        var existing = RequireInvocation(state, sessionId, confirmed.TurnId, confirmed.RunId, confirmed.InvocationId);
        if (existing.Lifecycle == ToolLifecycleStage.Settled)
            throw new ContractViolationException(
                existing.Outcome == ToolOutcomeState.ConfirmedResult
                    ? ContractErrorKind.DuplicateTerminalEvent
                    : ContractErrorKind.TerminalStateConflict,
                $"Invocation '{confirmed.InvocationId}' is already settled as {existing.Outcome}.");
        if (existing.Lifecycle == ToolLifecycleStage.Declared)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{confirmed.InvocationId}' cannot settle ConfirmedResult before preparation.");
        if (existing.AuthorizationStatus == ToolAuthorizationStatus.ExplicitlyDenied)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Denied invocation '{confirmed.InvocationId}' cannot settle as ConfirmedResult.");

        var requiresIntent = existing.Capability is null || !ToolCapabilities.IsReadOnly(existing.Capability);
        if (requiresIntent && !existing.HasDurableIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"Side-effect or unknown-capability invocation '{confirmed.InvocationId}' cannot settle as ConfirmedResult without durable execution intent.");
        if (existing.RequiresMcpImageObservationIntent && !existing.HasMcpImageObservationIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"MCP image invocation '{confirmed.InvocationId}' lacks durable image-observation intent.");

        if (confirmed.PatchFiles?.Any(file => file.State == PatchChange.UnknownState) == true)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 "A result containing unknown per-file patch states must remain UnknownResult.");

        state.Invocations[existing.Key] = existing with
        {
            Lifecycle                 = ToolLifecycleStage.Settled,
            Outcome                   = ToolOutcomeState.ConfirmedResult,
            BusinessSucceeded         = confirmed.Succeeded,
            LastOutcomeCommitPosition = commitPosition
        };
    }

    private static void ApplyToolUnknownResult(
        StateSnapshot state, string sessionId, long commitPosition, ToolUnknownResultEvent unknown)
    {
        EnsureActiveRunExists(state, sessionId, unknown.TurnId, unknown.RunId);
        var existing = RequireInvocation(state, sessionId, unknown.TurnId, unknown.RunId, unknown.InvocationId);
        if (existing.Lifecycle == ToolLifecycleStage.Settled)
            throw new ContractViolationException(
                existing.Outcome == ToolOutcomeState.UnknownResult
                    ? ContractErrorKind.DuplicateTerminalEvent
                    : ContractErrorKind.TerminalStateConflict,
                $"Invocation '{unknown.InvocationId}' is already settled as {existing.Outcome}.");
        if (existing.Lifecycle == ToolLifecycleStage.Declared)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Invocation '{unknown.InvocationId}' cannot settle UnknownResult before preparation.");
        if (existing.AuthorizationStatus == ToolAuthorizationStatus.ExplicitlyDenied)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Denied invocation '{unknown.InvocationId}' cannot settle as executed UnknownResult.");

        var requiresIntent = existing.Capability is null || !ToolCapabilities.IsReadOnly(existing.Capability);
        if (requiresIntent && !existing.HasDurableIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"Side-effect or unknown-capability invocation '{unknown.InvocationId}' cannot record executed UnknownResult without durable execution intent.");
        if (existing.RequiresMcpImageObservationIntent && !existing.HasMcpImageObservationIntent)
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"MCP image invocation '{unknown.InvocationId}' lacks durable image-observation intent.");

        state.Invocations[existing.Key] = existing with
        {
            Lifecycle                 = ToolLifecycleStage.Settled,
            Outcome                   = ToolOutcomeState.UnknownResult,
            BusinessSucceeded         = unknown.Succeeded,
            PendingInspectionReason   = unknown.Reason,
            LastOutcomeCommitPosition = commitPosition
        };
    }

    private static void ApplyProtocolBoundary(
        StateSnapshot state, string sessionId, ProtocolBoundaryAdvancedEvent boundary)
    {
        EnsureSessionMatches(state, sessionId);
        var targetRunId = boundary.RunId ?? state.ActiveRunId;
        if (string.IsNullOrWhiteSpace(targetRunId) || !state.Runs.TryGetValue(targetRunId, out var run))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Protocol boundary references unknown run '{targetRunId ?? "(null)"}'.");
        if (run.IsFinished || run.IsDetachedByRecovery || state.ActiveRunId != targetRunId)
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Inactive or finished run '{targetRunId}' cannot advance the session protocol boundary.");

        // 目标 Run 自身存在未结算工具调用，或当前存在未配对的协议工具组时，禁止推进边界。
        var hasUnsettledInTargetRun = state.Invocations.Values
                                           .Any(inv => inv.Key.RunId == targetRunId &&
                                                       inv.Lifecycle != ToolLifecycleStage.Settled);
        if (hasUnsettledInTargetRun || state.OpenProtocolToolGroupRunId is not null)
            throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                 $"Cannot advance complete protocol boundary while invocations or tool messages in run '{targetRunId}' remain unsettled.");

        ValidateCompleteProtocolCutPoint(state, boundary.CompleteMessageCount, "Protocol boundary advance");
        state.CompleteProtocolBoundary = boundary.CompleteMessageCount;
    }

    private static void ValidateIntentProtocolBoundary(StateSnapshot state, string runId, int proposedBoundary) =>
        ValidateCompleteProtocolCutPoint(state, proposedBoundary, $"Transaction A (run '{runId}')");

    private static void ValidateCompleteProtocolCutPoint(StateSnapshot state, int proposedBoundary, string source)
    {
        if (proposedBoundary < 0 || proposedBoundary < state.CompleteProtocolBoundary)
            throw new ContractViolationException(ContractErrorKind.InvalidProtocolBoundary,
                                                 $"{source} cannot carry a negative or rewound complete protocol boundary.");

        // 普通协议推进与事务 A 共用同一切点合法性规则：目标边界必须属于已验证完整协议切点集合，
        // 不得落入已完成或未完成工具组内部。
        if (proposedBoundary > state.DerivedCompleteProtocolBoundary ||
            !state.VerifiedCompleteProtocolBoundaries.Contains(proposedBoundary))
            throw new ContractViolationException(
                ContractErrorKind.InvalidProtocolBoundary,
                $"{source} proposed boundary {proposedBoundary} is not a verified complete protocol cut point (max verified: {state.DerivedCompleteProtocolBoundary}).");
    }

    private static void ApplyInspectionAcknowledged(
        StateSnapshot state, string sessionId, long commitPosition, InspectionAcknowledgedEvent ack)
    {
        EnsureSessionMatches(state, sessionId);
        if (string.IsNullOrWhiteSpace(ack.AcknowledgementId))
            throw new ContractViolationException(ContractErrorKind.InvalidAcknowledgementPosition,
                                                 "AcknowledgementId is required.");

        if (ack.AcknowledgedThroughCommitPosition < 1 ||
            ack.AcknowledgedThroughCommitPosition >= commitPosition ||
            ack.AcknowledgedThroughCommitPosition < state.AcknowledgedThroughCommitPosition)
            throw new ContractViolationException(
                ContractErrorKind.InvalidAcknowledgementPosition,
                $"Invalid AcknowledgedThroughCommitPosition {ack.AcknowledgedThroughCommitPosition} at commit {commitPosition} (current ack: {state.AcknowledgedThroughCommitPosition}).");

        state.AcknowledgedThroughCommitPosition = ack.AcknowledgedThroughCommitPosition;
    }

    private static void EnsureSessionMatches(StateSnapshot state, string sessionId)
    {
        if (state.SessionId is null || state.SessionId != sessionId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Session '{sessionId}' is not initialized.");
    }

    private static void EnsureActiveRunExists(StateSnapshot state, string sessionId, string turnId, string runId)
    {
        EnsureSessionMatches(state, sessionId);
        if (!state.Runs.TryGetValue(runId, out var run) || run.TurnId != turnId)
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"Run '{runId}' does not exist in turn '{turnId}'.");
        if (run.IsFinished || run.IsDetachedByRecovery || state.ActiveRunId != runId)
            throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                 $"Run '{runId}' is not active; new tool events cannot target a finished or recovered run.");
    }

    private static ToolInvocationProjection RequireInvocation(
        StateSnapshot state, string sessionId, string turnId, string runId, string invocationId)
    {
        var key = new ToolInvocationKey(sessionId, runId, invocationId);
        if (!state.Invocations.TryGetValue(key, out var existing) || existing.TurnId != turnId)
            throw new ContractViolationException(ContractErrorKind.UnknownInvocation,
                                                 $"Unknown invocation '{invocationId}' in run '{runId}'.");
        return existing;
    }

    private static SessionRecoveryView BuildRecoveryView(StateSnapshot state, long lastCommitPosition)
    {
        var unacknowledged = new List<ToolInvocationKey>();
        var invocations    = new Dictionary<ToolInvocationKey, ToolInvocationProjection>(state.Invocations.Count);
        foreach (var (key, inv) in state.Invocations)
        {
            var requiresInspection = inv.SideEffects &&
                                     inv.Outcome == ToolOutcomeState.UnknownResult &&
                                     inv.LastOutcomeCommitPosition > state.AcknowledgedThroughCommitPosition;
            if (requiresInspection) unacknowledged.Add(key);
            invocations.Add(key, inv with { RequiresInspection = requiresInspection });
        }

        var needsInspection = unacknowledged.Count > 0;
        return new SessionRecoveryView(
            SessionId                         : state.SessionId ?? string.Empty,
            LastCommitPosition                : lastCommitPosition,
            CompleteProtocolBoundary          : state.CompleteProtocolBoundary,
            AcknowledgedThroughCommitPosition : state.AcknowledgedThroughCommitPosition,
            UnacknowledgedUnknownInvocations  : unacknowledged,
            NeedsInspection                   : needsInspection,
            CanStrictResume                   : state.SessionId is not null,
            CanDispatchSideEffects            : !needsInspection,
            Invocations                       : invocations,
            Runs                              : new Dictionary<string, RunProjection>(state.Runs, StringComparer.Ordinal));
    }

    /// <summary>
    ///     <para>已提交的不可变批次记录。</para>
    ///     <para>Immutable record of a committed batch.</para>
    /// </summary>
    public sealed record CommittedBatch(
        string                        SessionId,
        string                        CommitId,
        long                          CommitPosition,
        ImmutableArray<ContractEvent> Events);

    private sealed class StateSnapshot
    {
        public string? SessionId { get; set; }
        public string? ActiveRunId { get; set; }
        public int CompleteProtocolBoundary { get; set; }
        public int ProtocolMessageCount { get; set; }
        public int DerivedCompleteProtocolBoundary { get; set; }
        public HashSet<int> VerifiedCompleteProtocolBoundaries { get; } = [0];
        public string? OpenProtocolToolGroupRunId { get; set; }
        public HashSet<string> PendingProtocolToolCallIds { get; } = new(StringComparer.Ordinal);
        public long AcknowledgedThroughCommitPosition { get; set; }
        public HashSet<string> Turns { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, RunProjection> Runs { get; } = new(StringComparer.Ordinal);
        public Dictionary<ToolInvocationKey, ToolInvocationProjection> Invocations { get; } = new();

        public StateSnapshot Clone()
        {
            var copy = new StateSnapshot
            {
                SessionId                         = SessionId,
                ActiveRunId                       = ActiveRunId,
                CompleteProtocolBoundary          = CompleteProtocolBoundary,
                ProtocolMessageCount              = ProtocolMessageCount,
                DerivedCompleteProtocolBoundary   = DerivedCompleteProtocolBoundary,
                OpenProtocolToolGroupRunId        = OpenProtocolToolGroupRunId,
                AcknowledgedThroughCommitPosition = AcknowledgedThroughCommitPosition
            };
            copy.VerifiedCompleteProtocolBoundaries.Clear();
            foreach (var pos in VerifiedCompleteProtocolBoundaries) copy.VerifiedCompleteProtocolBoundaries.Add(pos);
            foreach (var id in PendingProtocolToolCallIds) copy.PendingProtocolToolCallIds.Add(id);
            foreach (var turn in Turns) copy.Turns.Add(turn);
            foreach (var (k, v) in Runs) copy.Runs.Add(k, v);
            foreach (var (k, v) in Invocations) copy.Invocations.Add(k, v);
            return copy;
        }
    }
}
