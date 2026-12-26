using System.Text.Json.Serialization;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Models.Session;

/// <summary>
///     一次已执行调用的终态事件负载（<see cref="HostEventKind.ToolFinished" />）：完整的
///     不可变计划与回传模型的工具结果。计划与结果对象由执行栈原样给出，宿主只读。
///     The terminal event payload of one executed call
///     (<see cref="HostEventKind.ToolFinished" />): the complete immutable preparation and
///     the tool result returned to the model. Both objects come verbatim from the
///     execution stack; hosts treat them as read-only.
/// </summary>
public sealed record ToolExecutionOutcome(ToolPreparation Preparation, ToolResult Result);

/// <summary>
///     一次模型请求的 usage 元数据（<see cref="HostEventKind.ModelUsage" />）。usage 两个
///     token 字段可能同时缺失（此时事件仅承载 finish reason）；三者都缺失时不发布该事件。
///     Usage metadata for one model request (<see cref="HostEventKind.ModelUsage" />). The
///     two token fields can be absent together (the event then carries only the finish
///     reason); nothing is published when all three are absent.
/// </summary>
public sealed record ModelUsage(
    int?    InputTokens,
    int?    OutputTokens,
    string? FinishReason,
    bool    SummaryRequest)
{
    public int? CachedInputTokens { get; init; }
    public int? ReasoningTokens   { get; init; }
}

/// <summary>
///     <para>最近收到的 SDK 流活动种类，不推断服务端排队、推理进程或网络状态。</para>
///     <para>The latest observed SDK stream activity, without inferring server queues, computation or network state.</para>
/// </summary>
public enum ModelRequestPhase
{
    WaitingForResponse,
    ReceivingResponse,
    ReceivingReasoning,
    ReceivingText,
    ReceivingTools
}

/// <summary>
///     <para>单次模型请求的展示状态；序号包含压缩请求，耗时不是供应商网络超时。</para>
///     <para>Display state of one model request; numbering includes compaction and elapsed time is not a network timeout.</para>
/// </summary>
public sealed record ModelRequestProgress(
    int     RequestNumber,
    bool    SummaryRequest,
    long    ElapsedMilliseconds,
    string? Outcome     = null,
    bool    PartialText = false)
{
    internal bool PreviewOnly { get; init; }
    internal (int Slot, string? Id, string? Name)? ToolPreview { get; init; }

    public ModelRequestPhase Phase                { get; init; }
    public int               EstimatedInputTokens { get; init; }
    public int               InputMessageCount    { get; init; }

    /// <summary>
    ///     <para>从请求开始到首次 SDK 流事件的耗时；未收到为 null，不是 HTTP 首字节时间。</para>
    ///     <para>Time to the first SDK stream event; null until observed, and not HTTP time to first byte.</para>
    /// </summary>
    public long? FirstStreamEventMilliseconds { get; init; }

    public long? FirstReasoningMilliseconds  { get; init; }
    public long? FirstTextMilliseconds       { get; init; }
    public long? LastStreamEventMilliseconds { get; init; }
    public long  ReasoningCharacters         { get; init; }
    public long  TextCharacters              { get; init; }
    public int?  InputTokens                 { get; init; }
    public int?  OutputTokens                { get; init; }
    public int?  CachedInputTokens           { get; init; }
    public int?  ReasoningTokens             { get; init; }

    /// <summary>
    ///     <para>当前实时阶段在本次请求中的起始偏移（毫秒）；仅用于界面展示，不写入持久化审计日志。</para>
    ///     <para>Offset in milliseconds when the current live phase began within this request; display-only and not persisted to audit logs.</para>
    /// </summary>
    [JsonIgnore]
    public long? PhaseStartedMilliseconds { get; init; }

    /// <summary>
    ///     <para>协议流已声明的当前工具调用名称（仅在非交错接收工具参数阶段非空）；仅用于界面展示，不写入审计日志。</para>
    ///     <para>Declared tool function name from the protocol stream (set only while receiving non-interleaved tool arguments); display-only and not persisted to audit logs.</para>
    /// </summary>
    [JsonIgnore]
    public string? ActiveToolName { get; init; }

    /// <summary>
    ///     <para>当前工具调用在本次请求中的起始偏移（毫秒）；仅在非交错接收工具参数时有值，仅用于界面展示，不写入审计日志。</para>
    ///     <para>Offset in milliseconds when the current tool call began within this request; set only while receiving non-interleaved tool arguments, display-only and not persisted to audit logs.</para>
    /// </summary>
    [JsonIgnore]
    public long? ActiveToolStartedMilliseconds { get; init; }

    /// <summary>
    ///     <para>当前工具参数接收阶段已观察到的独立工具调用数量；仅用于界面展示，不写入审计日志。</para>
    ///     <para>Number of distinct tool calls observed in the current tool-argument phase; display-only and not persisted to audit logs.</para>
    /// </summary>
    [JsonIgnore]
    public int ObservedToolCallCount { get; init; }

    /// <summary>
    ///     <para>当前工具参数接收阶段是否检测到多个工具调用交错返回参数；仅用于界面展示，不写入审计日志。</para>
    ///     <para>Whether multiple tool calls have interleaved argument fragments in the current phase; display-only and not persisted to audit logs.</para>
    /// </summary>
    [JsonIgnore]
    public bool HasInterleavedToolCalls { get; init; }

    /// <summary>
    ///     <para>
    ///         当前工具参数接收阶段是否超过有界调用身份追踪上限；为 true 时 <see cref="ObservedToolCallCount" /> 仅代表
    ///         已确认的下界而非精确总数，仅用于界面展示，不写入审计日志。
    ///     </para>
    ///     <para>
    ///         Whether the current tool-argument phase exceeded the bounded call-identity tracking cap; when true,
    ///         <see cref="ObservedToolCallCount" /> is only a confirmed lower bound rather than an exact count.
    ///         Display-only and not persisted to audit logs.
    ///     </para>
    /// </summary>
    [JsonIgnore]
    public bool ToolCallTrackingOverflowed { get; init; }

    /// <summary>
    ///     <para>本次请求是否为空响应重试；仅用于内部请求分类，不写入旧 JSONL 审计载荷。</para>
    ///     <para>Whether this request is an empty-response retry; used internally for request classification and omitted from legacy JSONL payloads.</para>
    /// </summary>
    [JsonIgnore]
    internal bool IsRetry { get; init; }
}

/// <summary>
///     <para>
///         项目指令生效事件的负载（<see cref="HostEventKind.ProjectInstructionsChanged" />）：
///         只携带版本、来源数量和探测摘要，不携带规则正文或授权语义。
///     </para>
///     <para>
///         Payload for <see cref="HostEventKind.ProjectInstructionsChanged" />: revision, source count
///         and discovery metadata only, never rule text or authorization semantics.
///     </para>
/// </summary>
public sealed record ProjectInstructionsChanged(
    string                 Action,
    string                 Revision,
    string?                PreviousRevision,
    string                 Reason,
    int                    DocumentCount,
    int                    ProbedDirectoryCount,
    string                 DiscoveryFingerprint,
    string                 RenderedHash,
    string                 RendererVersion,
    IReadOnlyList<string>? Sources = null);
