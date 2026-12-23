using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         按 R1-A 契约将旧 JSONL 累计 <see cref="PersistedRun" /> 快照与 <see cref="SessionHistoryItem" /> 工具终态
///         转换为增量变化流，保证单次转换失败原子性、严格状态白名单与 O2 缺失身份关联规则。
///     </para>
///     <para>
///         Converts legacy JSONL cumulative <see cref="PersistedRun" /> snapshots and terminal <see cref="SessionHistoryItem" />
///         tool records into incremental deltas under R1-A rules, guaranteeing per-call failure atomicity, strict
///         state-transition whitelisting, and O2 missing-identity correlation rules.
///     </para>
/// </summary>
public sealed class LegacyRunSnapshotConverter
{
    private readonly Dictionary<string, RunConversionState> _runs = new(StringComparer.Ordinal);

    /// <summary>
    ///     <para>处理一份旧累计 Run 快照（兼容 bool 参数重载）；单次转换要么全部生效要么原子回滚。</para>
    ///     <para>Processes one legacy cumulative Run snapshot (bool overload); each conversion either commits atomically or rolls back cleanly.</para>
    /// </summary>
    public IReadOnlyList<LegacyIncrementalFact> ConvertRunSnapshot(
        string turnId, PersistedRun snapshot, long sourceSequence, bool hasExecutionIntentFlag = false) =>
        ConvertRunSnapshot(turnId, snapshot, sourceSequence,
                           hasExecutionIntentFlag ? LegacyIntentSignal.ExplicitBatchIntent : LegacyIntentSignal.None);

    /// <summary>
    ///     <para>处理一份旧累计 Run 快照，显式区分批次意图、同 Run 去重意图与无意图快照，且失败不残留任何状态。</para>
    ///     <para>Processes one legacy cumulative Run snapshot with explicit intent-evidence classification and atomic failure rollback.</para>
    /// </summary>
    public IReadOnlyList<LegacyIncrementalFact> ConvertRunSnapshot(
        string turnId, PersistedRun snapshot, long sourceSequence, LegacyIntentSignal intentSignal)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        ArgumentNullException.ThrowIfNull(snapshot);

        var runKey = $"{turnId}\u001f{snapshot.Id}";
        var emitted = new List<LegacyIncrementalFact>();

        // 仅复制目标 Run 的轻量状态并在暂存副本上完成全部验证；任何异常均不触碰 _runs。
        RunConversionState working;
        if (_runs.TryGetValue(runKey, out var existingState))
        {
            if (existingState.ModelSelectionRevision != snapshot.ModelSelectionRevision)
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"Run '{snapshot.Id}' changed ModelSelectionRevision.");
            working = existingState.Clone();
        }
        else
        {
            working = new RunConversionState(turnId, snapshot.Id, snapshot.ModelSelectionRevision);
            emitted.Add(new LegacyIncrementalFact(sourceSequence, "run.started", turnId, snapshot.Id, null, null, null));
        }

        // 核实执行意图证据：仅未结束 Run 可携带执行意图；SameRunDeduplicatedIntent 仅在同 Run 已有活动意图时成立。
        var grantsIntentForUnknown = false;
        switch (intentSignal)
        {
            case LegacyIntentSignal.ExplicitBatchIntent :
                if (snapshot.Status is not null)
                    throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                         $"Finished run snapshot '{snapshot.Id}' cannot carry executionIntent=true.");
                working.HasActiveExecutionIntent = true;
                grantsIntentForUnknown           = true;
                break;
            case LegacyIntentSignal.SameRunDeduplicatedIntent :
                if (snapshot.Status is null && working.HasActiveExecutionIntent)
                    grantsIntentForUnknown = true;
                break;
            case LegacyIntentSignal.None :
                working.HasActiveExecutionIntent = false;
                grantsIntentForUnknown           = false;
                break;
            default :
                throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                     $"Unknown intent signal '{intentSignal}'.");
        }

        var incomingCalls = snapshot.ToolCalls ?? [];
        var seenKeys      = new HashSet<string>(StringComparer.Ordinal);
        var incomingOrder = new List<string>(incomingCalls.Count);

        var isFinishedRun = snapshot.Status is not null;
        foreach (var call in incomingCalls)
        {
            var isPendingNotYetDispatched = ValidateCallRecordFields(snapshot.Id, call, isFinishedRun);
            var correlationKey = ResolveRunCallKey(call);
            if (!seenKeys.Add(correlationKey))
                throw new ContractViolationException(ContractErrorKind.DuplicateInvocation,
                                                     $"Run '{snapshot.Id}' repeats call identity '{call.InvocationId ?? call.CallId}'.");
            incomingOrder.Add(correlationKey);

            if (!working.Calls.TryGetValue(correlationKey, out var prior))
            {
                var requiresIntent = call.State != nameof(ToolCallExecutionState.KnownNotStarted) &&
                                     (call.Capability is null || !ToolCapabilities.IsReadOnly(call.Capability));
                // 副作用调用不得在缺少先前可靠意图时直接以 ConfirmedResult 凭空出现。
                if (call.State == nameof(ToolCallExecutionState.ConfirmedResult) && requiresIntent)
                    throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                         $"Run '{snapshot.Id}' invocation '{call.InvocationId ?? call.CallId}' appeared as ConfirmedResult without prior durable execution intent.");

                var hasIntent = call.SideEffects &&
                                call.State == nameof(ToolCallExecutionState.UnknownResult) &&
                                grantsIntentForUnknown;

                var tracked = new TrackedLegacyCall(
                    CorrelationKey            : correlationKey,
                    InvocationId              : call.InvocationId,
                    CallId                    : call.CallId,
                    ToolName                  : call.ToolName,
                    Capability                : call.Capability,
                    SideEffects               : call.SideEffects,
                    State                     : call.State,
                    NotStartedReason          : call.NotStartedReason,
                    PreparationError          : call.PreparationError,
                    Approval                  : call.Approval,
                    HasIntent                 : hasIntent,
                    HasTerminalHistory        : false,
                    IsPendingNotYetDispatched : isPendingNotYetDispatched);
                working.Calls.Add(correlationKey, tracked);
                working.DeclarationOrder.Add(correlationKey);

                var factKind = hasIntent ? "tool.intent" : "tool.snapshot-initial";
                emitted.Add(new LegacyIncrementalFact(sourceSequence, factKind, turnId, snapshot.Id,
                                                      tracked.InvocationId, tracked.CallId, tracked.State));
                continue;
            }

            // 校验既有调用的身份字段不可变。
            if (prior.CallId      != call.CallId     ||
                prior.ToolName    != call.ToolName   ||
                prior.Capability  != call.Capability ||
                prior.SideEffects != call.SideEffects)
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"Run '{snapshot.Id}' invocation '{prior.InvocationId ?? prior.CallId}' mutated immutable tool identity.");

            // 同状态校验：完全一致跳过（0 事件）；未派发占位符转正式 KnownNotStarted 允许补齐证据；否则附属冲突拒绝。
            if (prior.State == call.State)
            {
                if (prior.NotStartedReason == call.NotStartedReason &&
                    prior.PreparationError == call.PreparationError &&
                    prior.Approval         == call.Approval)
                {
                    if (!prior.HasIntent && prior.SideEffects &&
                        prior.State == nameof(ToolCallExecutionState.UnknownResult) && grantsIntentForUnknown)
                    {
                        working.Calls[correlationKey] = prior with { HasIntent = true };
                        emitted.Add(new LegacyIncrementalFact(sourceSequence, "tool.intent", turnId, snapshot.Id,
                                                              prior.InvocationId, prior.CallId, prior.State));
                    }
                    continue;
                }

                if (prior.IsPendingNotYetDispatched && !isPendingNotYetDispatched &&
                    call.State == nameof(ToolCallExecutionState.KnownNotStarted))
                {
                    var settledNotStarted = prior with
                    {
                        NotStartedReason          = call.NotStartedReason,
                        PreparationError          = call.PreparationError,
                        Approval                  = call.Approval,
                        IsPendingNotYetDispatched = false
                    };
                    working.Calls[correlationKey] = settledNotStarted;
                    emitted.Add(new LegacyIncrementalFact(sourceSequence, "tool.state-changed", turnId, snapshot.Id,
                                                          settledNotStarted.InvocationId, settledNotStarted.CallId,
                                                          settledNotStarted.State));
                    continue;
                }

                throw new ContractViolationException(ContractErrorKind.TerminalStateConflict,
                                                     $"Run '{snapshot.Id}' invocation '{prior.InvocationId ?? prior.CallId}' kept state '{prior.State}' but altered subsidiary facts.");
            }

            // 严格状态转换白名单：
            // 1) UnknownResult -> ConfirmedResult / KnownNotStarted；
            // 2) 未结束 Run 的待派发占位符 KnownNotStarted -> UnknownResult（意图）或只读 ConfirmedResult。
            var legalFromUnknown = prior.State == nameof(ToolCallExecutionState.UnknownResult);
            var legalFromPendingPlaceholder =
                prior.IsPendingNotYetDispatched &&
                (call.State == nameof(ToolCallExecutionState.UnknownResult) ||
                 (call.State == nameof(ToolCallExecutionState.ConfirmedResult) &&
                  prior.Capability is not null && ToolCapabilities.IsReadOnly(prior.Capability)));

            if (!legalFromUnknown && !legalFromPendingPlaceholder)
                throw new ContractViolationException(ContractErrorKind.TerminalStateConflict,
                                                     $"Run '{snapshot.Id}' invocation '{prior.InvocationId ?? prior.CallId}' cannot transition from terminal state '{prior.State}' to '{call.State}'.");

            var requiresIntentForTarget = call.State == nameof(ToolCallExecutionState.ConfirmedResult) &&
                                          (prior.Capability is null || !ToolCapabilities.IsReadOnly(prior.Capability));
            if (requiresIntentForTarget && !prior.HasIntent)
                throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                     $"Run '{snapshot.Id}' invocation '{prior.InvocationId ?? prior.CallId}' cannot transition to ConfirmedResult without durable execution intent.");

            var nextHasIntent = prior.HasIntent ||
                                (call.SideEffects &&
                                 call.State == nameof(ToolCallExecutionState.UnknownResult) &&
                                 grantsIntentForUnknown);
            var updated = prior with
            {
                State                     = call.State,
                NotStartedReason          = call.NotStartedReason,
                PreparationError          = call.PreparationError,
                Approval                  = call.Approval,
                HasIntent                 = nextHasIntent,
                IsPendingNotYetDispatched = isPendingNotYetDispatched
            };
            working.Calls[correlationKey] = updated;
            var transitionKind = !prior.HasIntent && nextHasIntent ? "tool.intent" : "tool.state-changed";
            emitted.Add(new LegacyIncrementalFact(sourceSequence, transitionKind, turnId, snapshot.Id,
                                                  updated.InvocationId, updated.CallId, updated.State));
        }

        // 核对既有声明顺序不得重排，且已完成或已声明调用不得被后续快照遗漏。
        for (var i = 0; i < working.DeclarationOrder.Count; i++)
        {
            var existingKey = working.DeclarationOrder[i];
            if (!seenKeys.Contains(existingKey))
            {
                var omitted = working.Calls[existingKey];
                if (omitted.HasTerminalHistory ||
                    omitted.State is nameof(ToolCallExecutionState.ConfirmedResult) or nameof(ToolCallExecutionState.KnownNotStarted))
                    throw new ContractViolationException(ContractErrorKind.OmittedCompletedInvocation,
                                                         $"Run '{snapshot.Id}' omitted completed invocation '{omitted.InvocationId ?? omitted.CallId}'.");
                throw new ContractViolationException(ContractErrorKind.ToolOrderChanged,
                                                     $"Run '{snapshot.Id}' dropped previously declared invocation '{omitted.InvocationId ?? omitted.CallId}'.");
            }

            if (incomingOrder[i] != existingKey)
                throw new ContractViolationException(ContractErrorKind.ToolOrderChanged,
                                                     $"Run '{snapshot.Id}' reordered previously declared invocations.");
        }

        if (snapshot.Status is not null)
        {
            if (working.FinishedStatus is null)
            {
                working.FinishedStatus           = snapshot.Status;
                working.HasActiveExecutionIntent = false;
                emitted.Add(new LegacyIncrementalFact(sourceSequence, "run.finished", turnId, snapshot.Id, null, null,
                                                      snapshot.Status));
            }
            else if (working.FinishedStatus != snapshot.Status)
            {
                throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                     $"Run '{snapshot.Id}' changed terminal status from '{working.FinishedStatus}' to '{snapshot.Status}'.");
            }
        }

        // 全部验证通过后原子提交该 Run 的暂存状态。
        _runs[runKey] = working;
        return emitted;
    }

    /// <summary>
    ///     <para>按 R1-A 严格规则关联并校验旧工具终态历史条目，失败原子回滚，覆盖 O2-1 至 O2-7 全部场景。</para>
    ///     <para>Correlates and validates a legacy terminal tool history item under strict R1-A rules with atomic failure rollback, covering O2-1 through O2-7.</para>
    /// </summary>
    public LegacyHistoryCorrelationResult ConvertToolHistoryItem(SessionHistoryItem item, long sourceSequence)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item.Kind != SessionHistoryKind.Tool)
            throw new ArgumentException("Only tool history items can be converted here.", nameof(item));
        if (string.IsNullOrWhiteSpace(item.RunId) ||
            string.IsNullOrWhiteSpace(item.CallId) ||
            string.IsNullOrWhiteSpace(item.State))
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 "Tool history item requires non-empty RunId, CallId, and State.");
        ValidateStateName(item.State, item.RunId, item.InvocationId ?? item.CallId);
        if (item.State == nameof(ToolCallExecutionState.KnownNotStarted))
            ValidateKnownNotStartedEvidence(item.RunId, item.InvocationId ?? item.CallId,
                                            item.NotStartedReason, item.PreparationError, item.Approval);

        var runKey = $"{item.TurnId}\u001f{item.RunId}";
        if (!_runs.TryGetValue(runKey, out var existingState))
            throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                 $"History item references unknown run '{item.RunId}' in turn '{item.TurnId}'.");

        var working = existingState.Clone();
        var requiresIntent = item.State != nameof(ToolCallExecutionState.KnownNotStarted) &&
                             (item.Capability is null || !ToolCapabilities.IsReadOnly(item.Capability));

        var matched = CorrelateHistoryToRun(working, item);
        if (matched is null)
        {
            if (requiresIntent)
                throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                     $"Executed side-effect or unknown-capability history '{item.InvocationId ?? item.CallId}' lacks an execution intent.");

            var newKey = item.InvocationId is not null
                ? "inv:" + item.InvocationId
                : "call:" + item.CallId;
            if (working.TerminalHistoryKeys.Contains(newKey))
                throw new ContractViolationException(ContractErrorKind.DuplicateTerminalEvent,
                                                     $"Duplicate terminal history for '{item.InvocationId ?? item.CallId}'.");

            var tracked = new TrackedLegacyCall(
                CorrelationKey            : newKey,
                InvocationId              : item.InvocationId,
                CallId                    : item.CallId,
                ToolName                  : item.ToolName ?? string.Empty,
                Capability                : item.Capability,
                SideEffects               : item.Capability is not null && !ToolCapabilities.IsReadOnly(item.Capability),
                State                     : item.State,
                NotStartedReason          : item.NotStartedReason,
                PreparationError          : item.PreparationError,
                Approval                  : item.Approval,
                HasIntent                 : false,
                HasTerminalHistory        : true,
                IsPendingNotYetDispatched : false);
            working.Calls.Add(newKey, tracked);
            working.DeclarationOrder.Add(newKey);
            working.TerminalHistoryKeys.Add(newKey);
            _runs[runKey] = working;

            return new LegacyHistoryCorrelationResult(tracked.InvocationId, tracked.CallId, UsedOneSidedFallback : false,
                CompatibilityWarning : null,
                new LegacyIncrementalFact(sourceSequence, "tool.history-terminal", item.TurnId, item.RunId,
                                          tracked.InvocationId, tracked.CallId, tracked.State));
        }

        var (existing, usedOneSidedFallback) = matched.Value;

        if (working.TerminalHistoryKeys.Contains(existing.CorrelationKey))
            throw new ContractViolationException(ContractErrorKind.DuplicateTerminalEvent,
                                                 $"Duplicate terminal history for '{existing.InvocationId ?? existing.CallId}'.");

        // R1-A 冻结决策（O2-4）：单侧缺失 InvocationId 仅允许只读调用在完整身份/能力/副作用复核后关联并记录告警，
        // 缺少 ToolName/Capability 或任一侧非只读均拒绝，不放宽副作用调用的迁移要求。
        if (usedOneSidedFallback)
        {
            if (string.IsNullOrWhiteSpace(item.ToolName)     ||
                string.IsNullOrWhiteSpace(item.Capability)   ||
                string.IsNullOrWhiteSpace(existing.ToolName) ||
                string.IsNullOrWhiteSpace(existing.Capability))
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"One-sided missing InvocationId fallback for '{existing.InvocationId ?? existing.CallId}' requires non-empty ToolName and Capability on both sides.");
            if (existing.CallId != item.CallId ||
                existing.ToolName != item.ToolName ||
                existing.Capability != item.Capability)
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"One-sided missing InvocationId fallback conflicts on tool identity for '{existing.InvocationId ?? existing.CallId}'.");
            if (existing.SideEffects ||
                !ToolCapabilities.IsReadOnly(existing.Capability) ||
                !ToolCapabilities.IsReadOnly(item.Capability))
                throw new ContractViolationException(ContractErrorKind.AmbiguousLegacyCorrelation,
                                                     $"One-sided missing InvocationId is permitted only for provably read-only invocations ('{existing.InvocationId ?? existing.CallId}').");
        }
        else if (existing.CallId != item.CallId ||
                 (item.ToolName is not null   && existing.ToolName   != item.ToolName) ||
                 (item.Capability is not null && existing.Capability != item.Capability))
        {
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Tool history conflicts with run record identity for '{existing.InvocationId ?? existing.CallId}'.");
        }

        if (requiresIntent && (!existing.SideEffects || !existing.HasIntent))
            throw new ContractViolationException(ContractErrorKind.MissingExecutionIntent,
                                                 $"Side-effect invocation '{existing.InvocationId ?? existing.CallId}' has no durable execution intent.");

        if (existing.State is nameof(ToolCallExecutionState.ConfirmedResult) or nameof(ToolCallExecutionState.KnownNotStarted) &&
            existing.State != item.State)
            throw new ContractViolationException(ContractErrorKind.TerminalStateConflict,
                                                 $"Tool history state '{item.State}' conflicts with existing terminal state '{existing.State}'.");

        var resolvedInvocationId = existing.InvocationId ?? item.InvocationId;
        var updated = existing with
        {
            InvocationId              = resolvedInvocationId,
            State                     = item.State,
            NotStartedReason          = item.NotStartedReason ?? existing.NotStartedReason,
            HasTerminalHistory        = true,
            IsPendingNotYetDispatched = false
        };
        working.Calls[existing.CorrelationKey] = updated;
        working.TerminalHistoryKeys.Add(existing.CorrelationKey);
        _runs[runKey] = working;

        var warning = usedOneSidedFallback
            ? $"Legacy one-sided InvocationId fallback matched read-only call '{updated.CallId}' to '{resolvedInvocationId}'."
            : null;
        return new LegacyHistoryCorrelationResult(resolvedInvocationId, updated.CallId, usedOneSidedFallback, warning,
            new LegacyIncrementalFact(sourceSequence, "tool.history-terminal", item.TurnId, item.RunId,
                                      resolvedInvocationId, updated.CallId, updated.State));
    }

    private static bool ValidateCallRecordFields(string runId, PersistedToolCallRecord call, bool isFinishedRun)
    {
        var label = call.InvocationId ?? call.CallId;
        ValidateStateName(call.State, runId, label);

        if (call.Capability is not null)
        {
            var expectedSideEffects = !ToolCapabilities.IsReadOnly(call.Capability);
            if (call.SideEffects != expectedSideEffects)
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"Run '{runId}' call '{label}' capability '{call.Capability}' contradicts SideEffects={call.SideEffects}.");
        }
        else if (call.State != nameof(ToolCallExecutionState.KnownNotStarted))
        {
            throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                 $"Run '{runId}' call '{label}' has null capability in executed state '{call.State}'.");
        }

        if (call.State != nameof(ToolCallExecutionState.KnownNotStarted)) return false;

        if (HasKnownNotStartedEvidence(call.NotStartedReason, call.PreparationError, call.Approval))
            return false;

        // 旧 JSONL 未结束 Run 的在途快照中，同轮后续尚未派发的调用初始状态为 KnownNotStarted 且无终止原因；
        // 但已结束 Run 快照与任何终态 history 条目中的 KnownNotStarted 必须具备明确证据。
        if (!isFinishedRun) return true;

        ValidateKnownNotStartedEvidence(runId, label, call.NotStartedReason, call.PreparationError, call.Approval);
        return false;
    }

    private static bool HasKnownNotStartedEvidence(string? notStartedReason, string? preparationError, string? approval) =>
        !string.IsNullOrWhiteSpace(notStartedReason) ||
        !string.IsNullOrWhiteSpace(preparationError) ||
        (!string.IsNullOrWhiteSpace(approval) &&
         (approval.StartsWith("Permission denied", StringComparison.OrdinalIgnoreCase)          ||
          approval.StartsWith("Blocked pending inspection", StringComparison.OrdinalIgnoreCase) ||
          approval.StartsWith("Previously denied", StringComparison.OrdinalIgnoreCase)));

    private static void ValidateStateName(string? state, string runId, string label)
    {
        if (state is not (nameof(ToolCallExecutionState.KnownNotStarted) or
                          nameof(ToolCallExecutionState.ConfirmedResult) or
                          nameof(ToolCallExecutionState.UnknownResult)))
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Run '{runId}' call '{label}' carries unrecognized execution state '{state ?? "(null)"}'.");
    }

    private static void ValidateKnownNotStartedEvidence(
        string runId, string label, string? notStartedReason, string? preparationError, string? approval)
    {
        if (!HasKnownNotStartedEvidence(notStartedReason, preparationError, approval))
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                 $"Run '{runId}' call '{label}' is KnownNotStarted without explicit reason, preparation error, or denial.");
    }

    private static string ResolveRunCallKey(PersistedToolCallRecord call)
    {
        if (call.InvocationId is not null)
        {
            if (string.IsNullOrWhiteSpace(call.InvocationId))
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     "InvocationId cannot be whitespace.");
            return "inv:" + call.InvocationId;
        }

        if (string.IsNullOrWhiteSpace(call.CallId) || call.CallId == "[REDACTED]")
            throw new ContractViolationException(ContractErrorKind.AmbiguousLegacyCorrelation,
                                                 $"Legacy call without InvocationId cannot correlate safely with CallId '{call.CallId}'.");

        return "call:" + call.CallId;
    }

    private static (TrackedLegacyCall Call, bool UsedOneSidedFallback)? CorrelateHistoryToRun(
        RunConversionState state, SessionHistoryItem item)
    {
        if (item.InvocationId is not null)
        {
            var invKey = "inv:" + item.InvocationId;
            if (state.Calls.TryGetValue(invKey, out var exact))
                return (exact, false);

            var conflicting = state.Calls.Values
                                   .Where(c => c.CallId == item.CallId && c.InvocationId is not null &&
                                               c.InvocationId != item.InvocationId)
                                   .ToArray();
            if (conflicting.Length > 0)
                throw new ContractViolationException(ContractErrorKind.ConflictingToolIdentity,
                                                     $"History InvocationId '{item.InvocationId}' conflicts with run InvocationId '{conflicting[0].InvocationId}' for CallId '{item.CallId}'.");

            var legacyMatches = state.Calls.Values
                                     .Where(c => c.InvocationId is null && c.CallId == item.CallId)
                                     .ToArray();
            if (legacyMatches.Length > 1)
                throw new ContractViolationException(ContractErrorKind.AmbiguousLegacyCorrelation,
                                                     $"Multiple legacy run records match CallId '{item.CallId}'.");
            if (legacyMatches.Length == 1)
                return (legacyMatches[0], true);

            return null;
        }

        if (item.CallId == "[REDACTED]")
            throw new ContractViolationException(ContractErrorKind.AmbiguousLegacyCorrelation,
                                                 "Cannot correlate a redacted CallId when InvocationId is missing.");

        var candidates = state.Calls.Values.Where(c => c.CallId == item.CallId).ToArray();
        if (candidates.Length > 1)
            throw new ContractViolationException(ContractErrorKind.AmbiguousLegacyCorrelation,
                                                 $"Multiple invocations in run '{state.RunId}' share CallId '{item.CallId}' while InvocationId is missing.");
        if (candidates.Length == 1)
            return (candidates[0], candidates[0].InvocationId is not null);

        return null;
    }

    public sealed record LegacyIncrementalFact(
        long    SourceSequence,
        string  FactKind,
        string  TurnId,
        string  RunId,
        string? InvocationId,
        string? CallId,
        string? State);

    public sealed record LegacyHistoryCorrelationResult(
        string?               ResolvedInvocationId,
        string                CallId,
        bool                  UsedOneSidedFallback,
        string?               CompatibilityWarning,
        LegacyIncrementalFact EmittedFact);

    private sealed class RunConversionState(string turnId, string runId, long? modelSelectionRevision)
    {
        public string TurnId { get; } = turnId;
        public string RunId { get; } = runId;
        public long? ModelSelectionRevision { get; } = modelSelectionRevision;
        public string? FinishedStatus { get; set; }
        public bool HasActiveExecutionIntent { get; set; }
        public List<string> DeclarationOrder { get; } = [];
        public Dictionary<string, TrackedLegacyCall> Calls { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TerminalHistoryKeys { get; } = new(StringComparer.Ordinal);

        public RunConversionState Clone()
        {
            var copy = new RunConversionState(TurnId, RunId, ModelSelectionRevision)
            {
                FinishedStatus           = FinishedStatus,
                HasActiveExecutionIntent = HasActiveExecutionIntent
            };
            copy.DeclarationOrder.AddRange(DeclarationOrder);
            foreach (var (k, v) in Calls) copy.Calls.Add(k, v);
            foreach (var key in TerminalHistoryKeys) copy.TerminalHistoryKeys.Add(key);
            return copy;
        }
    }

    private sealed record TrackedLegacyCall(
        string  CorrelationKey,
        string? InvocationId,
        string  CallId,
        string  ToolName,
        string? Capability,
        bool    SideEffects,
        string  State,
        string? NotStartedReason,
        string? PreparationError,
        string? Approval,
        bool    HasIntent,
        bool    HasTerminalHistory,
        bool    IsPendingNotYetDispatched);
}
