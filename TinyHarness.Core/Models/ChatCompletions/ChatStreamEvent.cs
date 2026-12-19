namespace TinyHarness.Core.Models.ChatCompletions;

/// <summary>
///     响应流产生的单个结构化元素类型：文本增量、工具调用增量、正常结束，以及为
///     Responses 协议预留的推理增量、推理条目边界和 usage 事件。
///     工具参数必须按 choice 与工具索引完整拼装后才能解析为 JSON。
///     A single structured element produced from the response stream. A streaming
///     response can yield text deltas, tool-call delta fragments, a terminal
///     stream event, plus reasoning deltas, reasoning item boundaries and usage
///     events reserved for the Responses protocol. Tool-call fragments must be
///     accumulated per choice/tool index before the arguments can be parsed as JSON.
/// </summary>
public enum ChatStreamEventKind
{
    /// <summary>
    ///     追加到 assistant 消息正文的文本片段。
    ///     A text fragment appended to the assistant message content.
    /// </summary>
    ContentDelta,

    /// <summary>
    ///     工具调用的部分片段；参数可能跨多个增量到达。
    ///     A partial tool-call fragment whose arguments may span deltas.
    /// </summary>
    ToolCallDelta,

    /// <summary>
    ///     <para>流枚举结束；调用方仍须校验结束原因和累积消息，不能仅据此认定回答完整。</para>
    ///     <para>Stream enumeration ended; callers must validate the finish reason and message before accepting completion.</para>
    /// </summary>
    End,

    /// <summary>
    ///     追加到当前推理条目的摘要文本片段。
    ///     A reasoning-summary text fragment appended to the current reasoning entry.
    /// </summary>
    ReasoningDelta,

    /// <summary>
    ///     服务端关闭一个推理条目并开启新条目；携带加密载荷与 item id 等不透明标识。
    ///     The server closed one reasoning item and started a new one; carries the
    ///     encrypted payload and item id as opaque identifiers.
    /// </summary>
    ReasoningItem,

    /// <summary>
    ///     服务端单独下发的 usage 数据；部分协议不把它附在结束事件上。
    ///     Usage data delivered as its own event; some protocols do not attach it
    ///     to the terminal event.
    /// </summary>
    Usage,

    /// <summary>
    ///     <para>首次收到 SDK 流更新；不代表已测量 HTTP 响应头或网络首字节。</para>
    ///     <para>The first SDK stream update arrived; this does not measure HTTP headers or the first network byte.</para>
    /// </summary>
    ResponseStarted,

    /// <summary>
    ///     <para>助手文本消息开始；携带消息标识与可用阶段，不追加正文。</para>
    ///     <para>An assistant text message started, carrying its identity and available phase without appending text.</para>
    /// </summary>
    TextMessageStarted,

    /// <summary>
    ///     <para>助手文本消息落定；ContentDelta 为完整正文，阶段以此事件为准。</para>
    ///     <para>An assistant text message settled; ContentDelta holds its complete text and the phase is authoritative.</para>
    /// </summary>
    TextMessageCompleted,

    /// <summary>
    ///     <para>
    ///         协议流已出现工具调用起始或参数增量；仅用于进度观测（携带可选调用索引、调用 ID 与函数名，
    ///         不含原始参数片段），不参与参数拼接、校验或预算估算。
    ///     </para>
    ///     <para>
    ///         The protocol stream signaled a tool-call start or argument delta; used for progress observation only
    ///         (carrying optional call index, call id and function name without raw argument fragments), never
    ///         argument assembly, validation or budget estimation.
    ///     </para>
    /// </summary>
    ToolCallActivity
}

/// <summary>
///     模型响应流中的一个结构化事件，按 <see cref="Kind" /> 携带文本或工具调用字段。
///     One structured model-stream event carrying text or tool-call fields according to <see cref="Kind" />.
/// </summary>
public sealed record ChatStreamEvent
{
    public ChatStreamEventKind Kind { get; init; }

    /// <summary>
    ///     当 <see cref="Kind" /> 为 ContentDelta 时追加的文本。
    ///     Text appended when <see cref="Kind" /> is ContentDelta.
    /// </summary>
    public string ContentDelta { get; init; } = string.Empty;

    /// <summary>
    ///     <para>文本增量或边界所属的助手消息标识；无消息边界的协议可为空。</para>
    ///     <para>The assistant message identity for text deltas or boundaries; null for protocols without message boundaries.</para>
    /// </summary>
    public string? TextMessageId { get; init; }

    /// <summary>
    ///     <para>文本用途的原始协议阶段；缺失时保留未知，不猜测或改写。</para>
    ///     <para>The original protocol phase of the text; absence remains unknown without guessing or rewriting.</para>
    /// </summary>
    public string? TextPhase { get; init; }

    /// <summary>
    ///     同一 choice 内稳定不变的工具调用索引。
    ///     Tool-call index within the choice, stable across deltas.
    /// </summary>
    public int? ToolCallIndex { get; init; }

    /// <summary>
    ///     工具调用首个增量可能携带的 ID；部分服务后续片段不会重复发送。
    ///     Optional call id carried on the first delta of a tool call. Some providers
    ///     only emit it on the first fragment of the function arguments.
    /// </summary>
    public string? ToolCallId { get; init; }

    /// <summary>
    ///     工具调用函数名，通常只出现在该调用的首个增量中。
    ///     Tool function name, commonly present only on the call's first delta.
    /// </summary>
    public string? ToolCallFunctionName { get; init; }

    /// <summary>
    ///     追加到对应工具调用缓冲区的参数片段。
    ///     Argument fragment appended to the corresponding tool-call buffer.
    /// </summary>
    public string ToolCallArgumentsDelta { get; init; } = string.Empty;

    /// <summary>
    ///     当 <see cref="Kind" /> 为 ReasoningDelta 时追加的推理摘要文本片段。
    ///     Reasoning-summary text fragment appended when <see cref="Kind" /> is ReasoningDelta.
    /// </summary>
    public string? ReasoningDelta { get; init; }

    /// <summary>
    ///     服务端加密的不透明推理载荷（Responses encrypted_content），随 ReasoningItem 事件到达。
    ///     Server-encrypted opaque reasoning payload (Responses encrypted_content),
    ///     delivered with ReasoningItem events.
    /// </summary>
    public string? ReasoningProtectedData { get; init; }

    /// <summary>
    ///     服务端分配的 reasoning item id，需原样回传以续接推理上下文。
    ///     Server-assigned reasoning item id; must be replayed verbatim to continue
    ///     the reasoning context.
    /// </summary>
    public string? ReasoningItemId { get; init; }

    /// <summary>
    ///     本次请求的输入 token 数；由 Usage 或 End 事件携带。
    ///     Input token count for the request; carried by Usage or End events.
    /// </summary>
    public int? InputTokens { get; init; }

    /// <summary>
    ///     本次请求的输出 token 数；由 Usage 或 End 事件携带。
    ///     Output token count for the request; carried by Usage or End events.
    /// </summary>
    public int? OutputTokens { get; init; }

    /// <summary>
    ///     <para>服务端报告的缓存输入 token；包含在 InputTokens 内，未报告时为 null。</para>
    ///     <para>Reported cached input tokens, included in InputTokens; null when unreported.</para>
    /// </summary>
    public int? CachedInputTokens { get; init; }

    /// <summary>
    ///     <para>服务端报告的推理 token；包含在 OutputTokens 内，不能用字符数替代。</para>
    ///     <para>Reported reasoning tokens, included in OutputTokens; character counts are not a substitute.</para>
    /// </summary>
    public int? ReasoningTokens { get; init; }

    /// <summary>
    ///     服务端报告的结束原因（如 stop、tool_calls）；由 Usage 或 End 事件携带。
    ///     The server-reported finish reason (e.g. stop, tool_calls); carried by
    ///     Usage or End events.
    /// </summary>
    public string? FinishReason { get; init; }

    /// <summary>
    ///     <para>随 End 带回的工具参数错误。先结算同一响应的用量，再拒绝该响应。</para>
    ///     <para>A tool argument error carried by End. Settle usage from the same response before rejecting it.</para>
    /// </summary>
    internal string? ToolArgumentError { get; init; }
}
