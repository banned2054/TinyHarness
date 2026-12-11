using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     把流式事件累积为完整 assistant 消息，并按工具索引拼接被拆分的参数；仅在流结束后校验 JSON。
///     同时累积推理增量与条目边界，以及 usage 和结束原因等流元数据。
///     Accumulates streaming events into a complete assistant message, joining
///     tool-call arguments that are split across delta fragments. Arguments are
///     parsed only after the stream ends. Reasoning deltas, reasoning item
///     boundaries, usage, and the finish reason are accumulated alongside.
/// </summary>
public sealed class StreamAccumulator
{
    // Per tool-call index accumulation buffers during streaming.
    private readonly List<ToolCallBuffer> _buffers = [];
    private readonly StringBuilder        _content = new();

    // Reasoning accumulation: completed entries plus the open entry. The open
    // entry carries the accumulated text and, once seen, its item id; a delta
    // bearing a different item id or an explicit item event closes it.
    private readonly List<ReasoningContent> _reasoning = [];

    private readonly StringBuilder           _reasoningText = new();
    private readonly List<TextMessageBuffer> _textMessages  = [];

    private readonly List<ChatToolCall> _toolCalls = [];
    private          long               _closedReasoningCharacters;
    private          TextMessageBuffer? _currentTextMessage;

    private string? _openReasoningItemId;
    private string? _toolArgumentError;

    public string Content => _content.ToString();

    public long TextCharacters => _content.Length;

    /// <summary>
    ///     <para>按消息边界保留的正文与阶段；没有消息元数据的旧流为空。</para>
    ///     <para>Text and phases preserved by message boundary; null for legacy streams without message metadata.</para>
    /// </summary>
    public IReadOnlyList<AssistantTextItem>? TextItems => _textMessages.Count == 0
        ? null
        : _textMessages.Select(item => new AssistantTextItem(item.Text.ToString(), item.Id, item.Phase)).ToArray();

    /// <summary>
    ///     <para>本次新增的可见正文；完整条目只补未流出的后缀，不重复展示。</para>
    ///     <para>New visible text from the last append; complete items emit only an unseen suffix without duplication.</para>
    /// </summary>
    internal string? TextDisplayDelta { get; private set; }

    /// <summary>
    ///     <para>已拼装的推理文本字符数；条目完成时的完整文本覆盖增量，不重复计数 opaque 载荷。</para>
    ///     <para>Assembled reasoning text characters; full item text replaces deltas and opaque payloads are not counted.</para>
    /// </summary>
    public long ReasoningCharacters => _closedReasoningCharacters + _reasoningText.Length;

    /// <summary>
    ///     <para>最近一次追加新增的可读推理文本；条目完成只补尚未流出的后缀，不重放或解密 opaque 数据。</para>
    ///     <para>
    ///         Readable reasoning added by the last append; item completion emits only an unseen suffix and never replays or
    ///         decrypts opaque data.
    ///     </para>
    /// </summary>
    internal string? ReasoningDisplayDelta { get; private set; }

    public IReadOnlyList<ChatToolCall> ToolCalls => _toolCalls;

    /// <summary>
    ///     已关闭的推理条目；尚未收到结束或条目边界事件的尾部条目在 <see cref="Finish" /> 时落盘。
    ///     Reasoning entries closed so far; the open trailing entry is flushed by <see cref="Finish" />.
    /// </summary>
    public IReadOnlyList<ReasoningContent>? Reasoning => _reasoning.Count == 0 ? null : _reasoning;

    /// <summary>
    ///     服务端报告的输入 token 数；缺少可靠 usage 时保持为 null。
    ///     Server-reported input token count; stays null when no reliable usage arrived.
    /// </summary>
    public int? InputTokens { get; private set; }

    /// <summary>
    ///     服务端报告的输出 token 数；缺少可靠 usage 时保持为 null。
    ///     Server-reported output token count; stays null when no reliable usage arrived.
    /// </summary>
    public int? OutputTokens { get; private set; }

    public int? CachedInputTokens { get; private set; }
    public int? ReasoningTokens   { get; private set; }

    /// <summary>
    ///     服务端报告的结束原因；未报告时保持为 null。
    ///     Server-reported finish reason; stays null when none was reported.
    /// </summary>
    public string? FinishReason { get; private set; }

    /// <summary>
    ///     追加一个文本、工具调用或推理增量，并记录 usage/结束元数据。
    ///     Appends one text, tool-call, or reasoning delta and records usage/finish metadata.
    /// </summary>
    public void Append(ChatStreamEvent @event)
    {
        ReasoningDisplayDelta = null;
        TextDisplayDelta      = null;
        switch (@event.Kind)
        {
            case ChatStreamEventKind.ContentDelta :
                if (_textMessages.Count > 0 || @event.TextMessageId is not null || @event.TextPhase is not null)
                    FindTextMessage(@event).Text.Append(@event.ContentDelta);
                _content.Append(@event.ContentDelta);
                TextDisplayDelta = @event.ContentDelta;
                break;

            case ChatStreamEventKind.TextMessageStarted :
                FindTextMessage(@event);
                break;

            case ChatStreamEventKind.TextMessageCompleted :
                CompleteTextMessage(@event);
                break;

            case ChatStreamEventKind.ToolCallDelta :
                AppendToolCallDelta(@event);
                break;

            case ChatStreamEventKind.ReasoningDelta :
                AppendReasoningDelta(@event);
                break;

            case ChatStreamEventKind.ReasoningItem :
                AppendReasoningItem(@event);
                break;

            case ChatStreamEventKind.Usage :
            case ChatStreamEventKind.End :
                AppendStreamMetadata(@event);
                break;
        }
    }

    private TextMessageBuffer FindTextMessage(ChatStreamEvent @event)
    {
        if (_textMessages.Count == 0 && _content.Length > 0)
        {
            var legacy = new TextMessageBuffer(null);
            legacy.Text.Append(_content);
            _textMessages.Add(legacy);
        }

        var message = @event.TextMessageId is { } id
            ? _textMessages.FirstOrDefault(item => item.Id == id)
            : _currentTextMessage;
        if (message is null)
        {
            message = new TextMessageBuffer(@event.TextMessageId);
            _textMessages.Add(message);
        }

        if (@event.TextPhase is not null) message.Phase = @event.TextPhase;
        _currentTextMessage = message;
        return message;
    }

    private void CompleteTextMessage(ChatStreamEvent @event)
    {
        var message = FindTextMessage(@event);
        message.Phase = @event.TextPhase;
        var streamed = message.Text.ToString();
        if (@event.ContentDelta.StartsWith(streamed, StringComparison.Ordinal))
            TextDisplayDelta = @event.ContentDelta[streamed.Length..];
        message.Text.Clear();
        message.Text.Append(@event.ContentDelta);
        _content.Clear();
        foreach (var item in _textMessages) _content.Append(item.Text);
    }

    /// <summary>
    ///     按工具调用索引合并 ID、函数名和参数片段，兼容元数据只在首个增量出现的服务。
    ///     Merges id, function name, and argument fragments by tool index, including first-fragment-only metadata.
    /// </summary>
    private void AppendToolCallDelta(ChatStreamEvent @event)
    {
        var index = @event.ToolCallIndex ?? 0;
        while (_buffers.Count <= index) _buffers.Add(new ToolCallBuffer());

        var buffer = _buffers[index];

        if (@event.ToolCallId is not null) buffer.Id = @event.ToolCallId;

        if (@event.ToolCallFunctionName is not null) buffer.Name = @event.ToolCallFunctionName;

        if (!string.IsNullOrEmpty(@event.ToolCallArgumentsDelta))
            buffer.Arguments.Append(@event.ToolCallArgumentsDelta);
    }

    /// <summary>
    ///     追加推理增量。携带 item id 且与开放条目不同的增量即隐式条目边界：先关闭当前开放条目
    ///     （仅文本与 id，无加密载荷）再开新条目；不带 id 的增量视为归属当前条目。
    ///     Appends one reasoning delta. A delta whose item id differs from the open
    ///     entry's id is an implicit item boundary: the open entry (text and id
    ///     only, no encrypted payload) is closed first and a new one opened; an
    ///     id-less delta belongs to the current entry.
    /// </summary>
    private void AppendReasoningDelta(ChatStreamEvent @event)
    {
        if (@event.ReasoningItemId is { } itemId &&
            !string.Equals(_openReasoningItemId, itemId, StringComparison.Ordinal))
        {
            FlushReasoningEntry();
            _openReasoningItemId = itemId;
        }

        _reasoningText.Append(@event.ReasoningDelta ?? string.Empty);
        ReasoningDisplayDelta = @event.ReasoningDelta;
    }

    /// <summary>
    ///     处理推理条目事件：以事件文本为准关闭当前条目（事件文本为空则用已累积文本），并把事件
    ///     携带的加密载荷与 item id 写入该条目，随后开启新的空开放条目。事件文本与已流出增量重复时，
    ///     以条目为单位只保留事件文本这一份完整文本。
    ///     Handles a reasoning item event: closes the current entry with the event's
    ///     text as authoritative (falling back to the accumulated text when the
    ///     event text is empty), writes the event's encrypted payload and item id
    ///     into that entry, then opens a fresh empty entry. When the event text
    ///     duplicates already streamed deltas, exactly one copy — the event's
    ///     complete text — is kept per entry.
    /// </summary>
    private void AppendReasoningItem(ChatStreamEvent @event)
    {
        if (!string.IsNullOrEmpty(@event.ReasoningDelta))
        {
            var streamed = _reasoningText.ToString();
            // 完整文本可能覆盖增量；终端无法撤回已显示内容，不重复打印发生改写的条目。
            if (@event.ReasoningDelta.StartsWith(streamed, StringComparison.Ordinal))
                ReasoningDisplayDelta = @event.ReasoningDelta[streamed.Length..];
        }

        var text = !string.IsNullOrEmpty(@event.ReasoningDelta)
            ? @event.ReasoningDelta
            : _reasoningText.Length == 0
                ? null
                : _reasoningText.ToString();
        CloseReasoningEntry(text, @event.ReasoningProtectedData,
                            @event.ReasoningItemId ?? _openReasoningItemId);
    }

    private void FlushReasoningEntry()
    {
        CloseReasoningEntry(_reasoningText.Length == 0 ? null : _reasoningText.ToString(),
                            null, _openReasoningItemId);
    }

    /// <summary>
    ///     关闭开放条目；既无文本也无任何不透明标识的条目不产出。最终 Reasoning 列表按到达顺序。
    ///     Closes the open entry; an entry with neither text nor any opaque
    ///     identifier is not produced. The final reasoning list keeps arrival order.
    /// </summary>
    private void CloseReasoningEntry(string? text, string? protectedData, string? itemId)
    {
        _closedReasoningCharacters += text?.Length ?? 0;
        if (!string.IsNullOrEmpty(text) || protectedData is not null || itemId is not null)
            _reasoning.Add(new ReasoningContent(string.IsNullOrEmpty(text) ? null : text, protectedData, itemId));

        _reasoningText.Clear();
        _openReasoningItemId = null;
    }

    /// <summary>
    ///     记录 usage 与结束原因；字段以先到达者为准，后续事件只在仍为空时补充。
    ///     Records usage and the finish reason; the first value wins and later
    ///     events only fill fields that are still empty.
    /// </summary>
    private void AppendStreamMetadata(ChatStreamEvent @event)
    {
        _toolArgumentError ??= @event.ToolArgumentError;
        if (@event.InputTokens is { } inputTokens) InputTokens ??= inputTokens;

        if (@event.OutputTokens is { } outputTokens) OutputTokens ??= outputTokens;

        if (@event.CachedInputTokens is { } cachedTokens) CachedInputTokens ??= cachedTokens;
        if (@event.ReasoningTokens is { } reasoningTokens) ReasoningTokens  ??= reasoningTokens;

        if (@event.FinishReason is { } finishReason) FinishReason ??= finishReason;
    }

    /// <summary>
    ///     结束累积，落盘尾部推理条目，校验每个工具调用的名称及完整参数 JSON，并生成不可分割的调用对象。
    ///     Finalizes the accumulation, flushing the trailing reasoning entry and
    ///     parsing and validating the assembled tool calls. Must only be called
    ///     once, when the stream signals End or terminates.
    /// </summary>
    public void Finish()
    {
        if (_toolArgumentError is not null) throw new InvalidDataException(_toolArgumentError);

        FlushReasoningEntry();

        foreach (var buffer in _buffers)
        {
            if (string.IsNullOrEmpty(buffer.Name))
                throw new InvalidOperationException("A tool call was streamed without a function name.");

            // Throws if the assembled arguments are not valid JSON, surfacing a
            // malformed-stream error instead of silently corrupting the call.
            var arguments = buffer.Arguments.ToString();
            if (!string.IsNullOrEmpty(arguments))
                _ = JsonNode.Parse(arguments)
                 ?? throw new InvalidDataException("Tool call arguments were not valid JSON.");

            _toolCalls.Add(new ChatToolCall(buffer.Id ?? string.Empty, buffer.Name, arguments));
        }
    }

    private sealed record ToolCallBuffer
    {
        public readonly StringBuilder Arguments = new();
        public          string?       Id { get; set; }

        public string? Name { get; set; }
    }

    private sealed class TextMessageBuffer(string? id)
    {
        public string?       Id    { get; } = id;
        public string?       Phase { get; set; }
        public StringBuilder Text  { get; } = new();
    }
}
