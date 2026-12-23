using System.Collections.Immutable;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>工具调用的稳定存储身份，由会话、运行与调用标识联合确定，不依赖协议 CallId。</para>
///     <para>Stable storage identity of a tool invocation, scoped by session, run, and invocation ID independent of protocol CallId.</para>
/// </summary>
public readonly record struct ToolInvocationKey(string SessionId, string RunId, string InvocationId);

/// <summary>
///     <para>工具调用的执行生命周期阶段（与结果状态、业务成功与否、检查阻断正交）。</para>
///     <para>Execution lifecycle stage of a tool invocation, orthogonal to outcome state, business success, and inspection blocking.</para>
/// </summary>
public enum ToolLifecycleStage
{
    Declared,
    Prepared,
    Authorized,
    IntentCommitted,
    Settled
}

/// <summary>
///     <para>工具调用的持久化结果状态。</para>
///     <para>Persisted outcome state of a tool invocation.</para>
/// </summary>
public enum ToolOutcomeState
{
    Pending,
    KnownNotStarted,
    ConfirmedResult,
    UnknownResult,
    Corrupted
}

/// <summary>
///     <para>结构化工具审批结论，区分无需交互审批、策略自动允许、显式允许与显式拒绝，避免凭任意字符串判断。</para>
///     <para>Structured tool authorization status distinguishing no interactive approval required, policy auto-allow, explicit allow, and explicit denial instead of arbitrary strings.</para>
/// </summary>
public enum ToolAuthorizationStatus
{
    None,
    NotRequired,
    PolicyAutoAllowed,
    ExplicitlyAllowed,
    ExplicitlyDenied
}

/// <summary>
///     <para>旧 JSONL Run 快照所携带的执行意图证据来源。</para>
///     <para>Execution-intent evidence source carried by a legacy JSONL Run snapshot.</para>
/// </summary>
public enum LegacyIntentSignal
{
    /// <summary>普通提交或已结束 Run 快照，不构成可靠执行意图证据（且重置活动意图态）。</summary>
    None,

    /// <summary>本批次显式携带 session-state(executionIntent=true) 且 Run 未结束。</summary>
    ExplicitBatchIntent,

    /// <summary>
    ///     同未结束 Run 内连续 CommitExecutionIntentAsync 因 _lastSessionState 去重未重复写 session-state 的旧日志兼容路径；
    ///     仅当同 Run 此前已出现 ExplicitBatchIntent 且期间未重置时有效。
    /// </summary>
    SameRunDeduplicatedIntent
}

/// <summary>
///     <para>R1-A 契约校验失败的结构化错误分类。</para>
///     <para>Structured error kinds for R1-A contract validation failures.</para>
/// </summary>
public enum ContractErrorKind
{
    DuplicateCommitConflict,
    DuplicateInvocation,
    UnknownInvocation,
    ConflictingToolIdentity,
    MissingExecutionIntent,
    IllegalStateTransition,
    DuplicateTerminalEvent,
    TerminalStateConflict,
    InvalidAcknowledgementPosition,
    InvalidProtocolBoundary,
    AmbiguousLegacyCorrelation,
    OmittedCompletedInvocation,
    ToolOrderChanged,
    UnknownSessionOrRun,
    InvalidRunLifecycle
}

/// <summary>
///     <para>表示违反 R1-A 存储语义契约的确定性异常。</para>
///     <para>Deterministic exception thrown when an operation violates the R1-A storage contract.</para>
/// </summary>
public sealed class ContractViolationException(ContractErrorKind kind, string message) : Exception(message)
{
    public ContractErrorKind Kind { get; } = kind;
}

/// <summary>
///     <para>逐文件补丁结果状态（confirmed 或 unknown）。</para>
///     <para>Per-file patch outcome state (confirmed or unknown).</para>
/// </summary>
public sealed record ContractPatchFileState(string Path, string State);

/// <summary>
///     <para>后端无关的 R1-A 最小增量事实基类。</para>
///     <para>Backend-independent base type for minimal R1-A incremental facts.</para>
/// </summary>
public abstract record ContractEvent;

public sealed record SessionCreatedEvent(string SessionId, string WorkspaceRoot, string ModelId) : ContractEvent;

public sealed record TurnCreatedEvent(string TurnId, string UserInput) : ContractEvent;

public sealed record RunStartedEvent(
    string TurnId,
    string RunId,
    long?  ModelSelectionRevision = null) : ContractEvent;

/// <summary>
///     <para>最小协议消息追加事实，用于独立推导可验证的完整协议边界（不实现完整模型协议栈）。</para>
///     <para>Minimal protocol-message append fact used to independently derive verifiable complete protocol boundaries.</para>
/// </summary>
public sealed record ProtocolMessageAppendedEvent(
    string                 RunId,
    int                    ProtocolIndex,
    string                 Role,
    string?                ToolCallId      = null,
    IReadOnlyList<string>? DeclaredCallIds = null) : ContractEvent;

public sealed record RunFinishedEvent(string TurnId, string RunId, string Status, string? Error = null) : ContractEvent;

public sealed record ToolDeclaredEvent(
    string TurnId,
    string RunId,
    string InvocationId,
    string CallId,
    int    RoundIndex,
    string ToolName,
    string DisplayEntryId) : ContractEvent;

public sealed record ToolPreparedEvent(
    string TurnId,
    string RunId,
    string InvocationId,
    string CallId,
    string ToolName,
    string Capability,
    bool   SideEffects,
    string Summary,
    bool   RequiresMcpImageObservationIntent = false) : ContractEvent;

public sealed record ToolAuthorizedEvent(
    string                  TurnId,
    string                  RunId,
    string                  InvocationId,
    ToolAuthorizationStatus Status,
    string                  Outcome) : ContractEvent;

public sealed record ToolExecutionIntentCommittedEvent(
    string  TurnId,
    string  RunId,
    string  InvocationId,
    string  CallId,
    string  ToolName,
    string? Capability,
    bool    SideEffects,
    int     CompleteProtocolBoundary,
    string  PendingInspectionReason,
    bool    IncludesMcpImageObservationIntent = false) : ContractEvent;

public sealed record ToolKnownNotStartedEvent(
    string  TurnId,
    string  RunId,
    string  InvocationId,
    string? NotStartedReason,
    string? PreparationError = null,
    string? Approval         = null) : ContractEvent;

public sealed record ToolConfirmedResultEvent(
    string                                 TurnId,
    string                                 RunId,
    string                                 InvocationId,
    bool                                   Succeeded,
    string                                 ResultContent,
    IReadOnlyList<ContractPatchFileState>? PatchFiles = null) : ContractEvent;

public sealed record ToolUnknownResultEvent(
    string                                 TurnId,
    string                                 RunId,
    string                                 InvocationId,
    bool?                                  Succeeded,
    bool                                   ExecutionIncomplete,
    string                                 Reason,
    IReadOnlyList<ContractPatchFileState>? PatchFiles = null) : ContractEvent;

public sealed record ProtocolBoundaryAdvancedEvent(
    int     CompleteMessageCount,
    string? RunId = null) : ContractEvent;

/// <summary>
///     <para>
///         显式会话恢复边界事实：用于崩溃重开后脱离悬空活动 Run（不补造 Run 终态），
///         或在前序 Run 已终止后显式放弃未配对协议尾部并回退至最近已验证完整协议边界；
///         保留旧 Run 全部原始事实、未知结果与检查阻断。
///     </para>
///     <para>
///         Explicit session-recovery boundary fact used to detach a dangling active run after crash reopen
///         (without fabricating a run terminal status) or to rewind an incomplete trailing protocol tool group
///         left by a terminated run to the last verified complete protocol boundary, preserving all prior run
///         facts, unknown results, and inspection blocks.
///     </para>
/// </summary>
public sealed record SessionRecoveredEvent(
    string PreviousRunId,
    int    RewoundToProtocolBoundary,
    string Reason) : ContractEvent;

public sealed record InspectionAcknowledgedEvent(
    string         AcknowledgementId,
    long           AcknowledgedThroughCommitPosition,
    DateTimeOffset AcknowledgedUtc) : ContractEvent;

/// <summary>
///     <para>携带稳定幂等键的原子提交请求。</para>
///     <para>Atomic commit request carrying a stable idempotency key.</para>
/// </summary>
public sealed record ContractCommitRequest(
    string                       SessionId,
    string                       CommitId,
    IReadOnlyList<ContractEvent> Events);

/// <summary>
///     <para>已可靠提交的批次收据，区分首次提交与等价幂等重放。</para>
///     <para>Receipt for a committed batch, distinguishing first commit from an equivalent idempotent replay.</para>
/// </summary>
public sealed record ContractCommitReceipt(
    string SessionId,
    string CommitId,
    long   CommitPosition,
    bool   WasIdempotentReplay);

/// <summary>
///     <para>单个工具调用的当前状态投影，保持五个正交语义维度独立。</para>
///     <para>Current state projection of a single tool invocation, keeping all five orthogonal semantic dimensions independent.</para>
/// </summary>
public sealed record ToolInvocationProjection(
    ToolInvocationKey       Key,
    string                  TurnId,
    string                  CallId,
    int                     RoundIndex,
    string                  ToolName,
    string?                 Capability,
    bool                    SideEffects,
    string                  DisplayEntryId,
    ToolLifecycleStage      Lifecycle,
    ToolOutcomeState        Outcome,
    bool?                   BusinessSucceeded,
    ToolAuthorizationStatus AuthorizationStatus,
    bool                    HasDurableIntent,
    bool                    RequiresMcpImageObservationIntent,
    bool                    HasMcpImageObservationIntent,
    string?                 PendingInspectionReason,
    string?                 NotStartedReason,
    string?                 PreparationError,
    string?                 ApprovalOutcome,
    long                    LastOutcomeCommitPosition,
    bool                    RequiresInspection);

/// <summary>
///     <para>单个运行的当前状态投影。</para>
///     <para>Current state projection of a single run.</para>
/// </summary>
public sealed record RunProjection(
    string  TurnId,
    string  RunId,
    long?   ModelSelectionRevision,
    bool    IsFinished,
    string? Status,
    string? Error,
    bool    IsDetachedByRecovery = false);

/// <summary>
///     <para>从已提交事实恢复出的会话语义视图，用于跨后端一致性断言。</para>
///     <para>Semantic recovery view derived from committed facts, used for cross-backend equivalence assertions.</para>
/// </summary>
public sealed record SessionRecoveryView(
    string                                                           SessionId,
    long                                                             LastCommitPosition,
    int                                                              CompleteProtocolBoundary,
    long                                                             AcknowledgedThroughCommitPosition,
    IReadOnlyList<ToolInvocationKey>                                 UnacknowledgedUnknownInvocations,
    bool                                                             NeedsInspection,
    bool                                                             CanStrictResume,
    bool                                                             CanDispatchSideEffects,
    IReadOnlyDictionary<ToolInvocationKey, ToolInvocationProjection> Invocations,
    IReadOnlyDictionary<string, RunProjection>                       Runs);

/// <summary>
///     <para>冻结事件中的嵌套可变集合，并对事件列表执行确定性结构等价比较。</para>
///     <para>Freezes nested mutable collections inside events and performs deterministic structural equality comparison.</para>
/// </summary>
internal static class ContractEventEquality
{
    public static ImmutableArray<ContractEvent> Freeze(IReadOnlyList<ContractEvent> events)
    {
        var builder = ImmutableArray.CreateBuilder<ContractEvent>(events.Count);
        foreach (var @event in events)
            builder.Add(FreezeEvent(@event));
        return builder.MoveToImmutable();
    }

    private static ContractEvent FreezeEvent(ContractEvent @event) =>
        @event switch
        {
            ToolConfirmedResultEvent confirmed when confirmed.PatchFiles is not null =>
                confirmed with { PatchFiles = ImmutableArray.CreateRange(confirmed.PatchFiles) },
            ToolUnknownResultEvent unknown when unknown.PatchFiles is not null =>
                unknown with { PatchFiles = ImmutableArray.CreateRange(unknown.PatchFiles) },
            ProtocolMessageAppendedEvent msg when msg.DeclaredCallIds is not null =>
                msg with { DeclaredCallIds = ImmutableArray.CreateRange(msg.DeclaredCallIds) },
            _ => @event
        };

    public static bool AreEquivalent(IReadOnlyList<ContractEvent> left, IReadOnlyList<ContractEvent> right)
    {
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (!AreEventsEqual(left[i], right[i]))
                return false;
        return true;
    }

    private static bool AreEventsEqual(ContractEvent left, ContractEvent right) =>
        (left, right) switch
        {
            (ToolConfirmedResultEvent a, ToolConfirmedResultEvent b) =>
                a.TurnId        == b.TurnId        &&
                a.RunId         == b.RunId         &&
                a.InvocationId  == b.InvocationId  &&
                a.Succeeded     == b.Succeeded     &&
                a.ResultContent == b.ResultContent &&
                ArePatchListsEqual(a.PatchFiles, b.PatchFiles),
            (ToolUnknownResultEvent a, ToolUnknownResultEvent b) =>
                a.TurnId              == b.TurnId              &&
                a.RunId               == b.RunId               &&
                a.InvocationId        == b.InvocationId        &&
                a.Succeeded           == b.Succeeded           &&
                a.ExecutionIncomplete == b.ExecutionIncomplete &&
                a.Reason              == b.Reason              &&
                ArePatchListsEqual(a.PatchFiles, b.PatchFiles),
            (ProtocolMessageAppendedEvent a, ProtocolMessageAppendedEvent b) =>
                a.RunId         == b.RunId         &&
                a.ProtocolIndex == b.ProtocolIndex &&
                a.Role          == b.Role          &&
                a.ToolCallId    == b.ToolCallId    &&
                AreStringListsEqual(a.DeclaredCallIds, b.DeclaredCallIds),
            _ => Equals(left, right)
        };

    private static bool AreStringListsEqual(IReadOnlyList<string>? left, IReadOnlyList<string>? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (left[i] != right[i])
                return false;
        return true;
    }

    private static bool ArePatchListsEqual(
        IReadOnlyList<ContractPatchFileState>? left, IReadOnlyList<ContractPatchFileState>? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null || left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
            if (left[i] != right[i])
                return false;
        return true;
    }
}
