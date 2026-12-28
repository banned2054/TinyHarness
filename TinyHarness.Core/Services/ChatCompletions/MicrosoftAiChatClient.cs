using Microsoft.Extensions.AI;
using OpenAI.Responses;
using ChatCompletionOptions = OpenAI.Chat.ChatCompletionOptions;
using ChatReasoningEffortLevel = OpenAI.Chat.ChatReasoningEffortLevel;
using ChatTool = OpenAI.Chat.ChatTool;
using StreamingChatCompletionUpdate = OpenAI.Chat.StreamingChatCompletionUpdate;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Tools;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using ChatRole = Microsoft.Extensions.AI.ChatRole;
using ChatToolCall = TinyHarness.Core.Models.ChatCompletions.ChatToolCall;
using InternalChatRole = TinyHarness.Core.Models.ChatCompletions.ChatRole;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>
///         基于 Microsoft.Extensions.AI <see cref="IChatClient" /> 的流式客户端，覆盖 Chat Completions 与
///         Responses 两种协议。它把项目内部请求映射为 M.E.AI 消息与 <see cref="ChatOptions" />，再将文本、
///         工具调用增量、推理内容与流元数据转换回内部事件。协议适配的验证探针见 artifacts/protocol-compat。
///     </para>
///     <para>
///         Streaming client backed by a Microsoft.Extensions.AI <see cref="IChatClient" />, covering both
///         the Chat Completions and the Responses protocol. It maps internal requests to M.E.AI
///         messages and <see cref="ChatOptions" />, and converts text, tool-call deltas, reasoning
///         content, and stream metadata back into internal events. See artifacts/protocol-compat
///         for the protocol compatibility probes.
///     </para>
/// </summary>
public sealed class MicrosoftAiChatClient : IChatCompletionClient, IDisposable
{
    /// <summary>
    ///     <para>
    ///         M.E.AI.OpenAI Responses 适配器存放 reasoning item id 的 AdditionalProperties 键，
    ///         回传时由其按该键重建 {type:"reasoning", id, encrypted_content} 条目。出处：
    ///         artifacts/protocol-compat/source/OpenAIResponsesChatClient.cs 的 ReasoningItemIdKey。
    ///     </para>
    ///     <para>
    ///         The AdditionalProperties key under which the M.E.AI.OpenAI Responses adapter
    ///         stashes the reasoning item id and later rebuilds the
    ///         {type:"reasoning", id, encrypted_content} item on replay. Source:
    ///         ReasoningItemIdKey in artifacts/protocol-compat/source/OpenAIResponsesChatClient.cs.
    ///     </para>
    /// </summary>
    private const string ReasoningItemIdKey = "reasoningItemId";
    private const int    MaxObservedResponseToolCalls = 64;

    private readonly ChatApiKind _api;

    private readonly IChatClient _inner;

    private readonly IDisposable? _ownedResource;

    private readonly ModelTimeouts _timeouts;

    private readonly TimeProvider _timeProvider;

    /// <summary>
    ///     <para>
    ///         包装一个已配置好的 M.E.AI 客户端；本实例负责其释放。<paramref name="api" /> 决定协议感知
    ///         行为（Responses 无服务端会话状态、reasoning 注入/回传），缺省 Chat Completions。
    ///     </para>
    ///     <para>
    ///         Wraps a configured M.E.AI client; this instance owns its disposal.
    ///         <paramref name="api" /> selects the protocol-aware behavior (stateless
    ///         Responses requests, reasoning injection/replay); it defaults to Chat Completions.
    ///     </para>
    /// </summary>
    public MicrosoftAiChatClient(IChatClient  inner,                ChatApiKind api = ChatApiKind.ChatCompletions,
                                 IDisposable? ownedResource = null, string?     networkRouteIdentity = null)
        : this(inner, api, ownedResource, networkRouteIdentity, null, null)
    {
    }

    /// <summary>
    ///     <para>
    ///         内部接缝：显式注入超时配置与计时器，使测试能用小期限和手动时钟验证到期行为；
    ///         空引用沿用公共构造的缺省值。参数不带默认值，避免与公共构造形成重载二义。
    ///     </para>
    ///     <para>
    ///         Internal seam injecting explicit timeout settings and a clock so tests can exercise
    ///         deadline behavior with small limits and a manual clock; null falls back to the public
    ///         constructor defaults. The parameters carry no defaults, preventing overload ambiguity
    ///         with the public constructor.
    ///     </para>
    /// </summary>
    internal MicrosoftAiChatClient(IChatClient     inner,             ChatApiKind   api,
                                   IDisposable?    ownedResource,     string?       networkRouteIdentity,
                                   ModelTimeouts?  timeouts,          TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner               = inner;
        _api                 = api;
        _ownedResource       = ownedResource;
        NetworkRouteIdentity = networkRouteIdentity;
        _timeouts            = timeouts ?? ModelTimeouts.Default;
        _timeProvider        = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    ///     <para>创建本客户端时采用的非秘密网络路由身份。</para>
    ///     <para>The non-secret network-route identity used when this client was created.</para>
    /// </summary>
    public string? NetworkRouteIdentity { get; }

    /// <summary>
    ///     <para>
    ///         创建本客户端时实际采用的超时策略；组合层据此把同一事实记录进绑定，
    ///         供宿主识别超时策略变化并替换客户端。
    ///     </para>
    ///     <para>
    ///         The timeout policy actually adopted when this client was created; the composition records the same
    ///         fact on its binding so the host can detect timeout-policy changes and replace clients.
    ///     </para>
    /// </summary>
    public ModelTimeouts EffectiveTimeouts => _timeouts;

#if DEBUG
    internal ResponsesStreamTrace? BeginStreamTrace(object session, string? runId, int requestNumber) =>
        ResponsesStreamTrace.TryBegin(session, runId, requestNumber, _api == ChatApiKind.ChatCompletions);
#endif

    /// <summary>
    ///     <para>将内部请求转换为 M.E.AI 输入，并把 M.E.AI 的文本与工具调用增量映射为项目流事件。</para>
    ///     <para>
    ///         Converts the internal request to M.E.AI input and maps M.E.AI text/tool
    ///         deltas back to project stream events.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         空闲保护衡量相邻两次模型 update 到达的最大间隔，覆盖包括首次等待在内的每次流推进；
    ///         响应总期限仅在配置为正数时启用，覆盖整个调用，含增量到达后调用方的处理时间。
    ///         调用方取消仍传播为取消。
    ///     </para>
    ///     <para>
    ///         The idle guard bounds the maximum gap between consecutive model updates and covers
    ///         every stream wait, the first one included; the end-to-end response deadline is enabled
    ///         only for a positive setting and spans the whole call, including caller processing after
    ///         each update. Caller cancellation still propagates as cancellation.
    ///     </para>
    /// </remarks>
    public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
        ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));

        // 响应总期限仅在配置为正数时启用；关闭时不得创建任何到期源。
        // The response deadline is enabled only for a positive setting; no due-time source is
        // created while disabled.
        using var responseTimeout = _timeouts.ResponseTimeoutSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(_timeouts.ResponseTimeoutSeconds), _timeProvider)
            : null;

        // 流中止源挂接调用方与响应期限；空闲计时只在每次等待期间武装、等待结束立即解除，
        // 因此不覆盖调用方处理时间，也不把上一次的计时带入下一次等待。
        // The stream abort links the caller and the response deadline; idle timing is armed only
        // during each wait and disarmed as soon as it ends, so it never covers caller processing
        // time and never carries a previous timer into the next wait.
        using var streamAbort = responseTimeout is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, responseTimeout.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var enumerationToken = streamAbort.Token;

        var mcpTools = request.Tools?.Where(tool => tool.ValidateExternalMcpArguments is not null).ToArray() ?? [];
        var mcpValidators = request.Tools?.Where(tool => tool.ValidateExternalMcpArguments is not null ||
                                                        tool.ValidateRawModelArguments is not null)
                                          .ToDictionary(tool => tool.Name, tool => tool.ValidateExternalMcpArguments ??
                                                        tool.ValidateRawModelArguments!, StringComparer.Ordinal) ?? [];
        var chatArgumentFragments = _api == ChatApiKind.ChatCompletions
            ? new Dictionary<int, ChatArgumentFragments>()
            : null;
        var responseCalls = _api == ChatApiKind.Responses && mcpValidators.Count > 0
            ? new Dictionary<int, ResponseCallObservation>()
            : null;
        var responseToolCalls = _api == ChatApiKind.Responses
            ? new Dictionary<int, (string? CallId, string? Name)>()
            : null;
        using var imageBodyScope = ModelImageBodyLimitHandler.ForRequest(request.UserContent is { Count: > 0 });
        var messages = ToMicrosoftMessages(request);
        var options  = ToChatOptions(request, mcpTools);

        // The M.E.AI/OpenAI stack surfaces HTTP errors and malformed streams as
        // ClientModelException/ClientResultException whose message already
        // carries the HTTP status. They intentionally propagate to the Agent
        // Loop boundary, which converts them into a Failed result with that
        // context; nothing is swallowed here. (A C# iterator cannot yield
        // inside a try-with-catch.)
        var callIndexes   = new Dictionary<string, int>(StringComparer.Ordinal);
        var nextCallIndex = 0;
        var textPhases    = new Dictionary<string, string?>(StringComparer.Ordinal);

        // usage 与结束原因按流内增量捕获，不再为流末聚合而驻留全部 update：结束原因取
        // 最后一个非空值；usage 以 update.Contents 中的 UsageContent 计数累加——
        // ChatResponseUpdate 没有 Usage 属性，聚合语义与此前 ToChatResponse 路径一致
        //（探针验证：多段 usage 计数相加）。
        //
        // Usage and the finish reason are captured incrementally in-stream instead
        // of holding every update for an end-of-stream aggregation: the finish
        // reason keeps the last non-null value; usage adds the counts of the
        // UsageContent entries inside update.Contents — ChatResponseUpdate has
        // no Usage property — with the same semantics as the previous
        // ToChatResponse path (probe-verified: multiple usage chunks add up).
        long?             inputTokens       = null;
        long?             outputTokens      = null;
        long?             cachedInputTokens = null;
        long?             reasoningTokens   = null;
        ChatFinishReason? finishReason      = null;
        string?           toolArgumentError = null;
        var               started           = false;

        await using var updates = _inner.GetStreamingResponseAsync(messages, options, enumerationToken)
                                        .GetAsyncEnumerator(enumerationToken);
        while (true)
        {
            ThrowIfResponseTimedOut(cancellationToken, responseTimeout);
            try
            {
                if (!await MoveNextGuardedAsync(updates, streamAbort, cancellationToken, responseTimeout)
                                .ConfigureAwait(false))
                    break;
            }
            catch (ArgumentNullException ex) when (ex.ParamName == "callId" &&
                                                   chatArgumentFragments?.Values.Any(call =>
                                                       call.CallId is null && !string.IsNullOrWhiteSpace(call.Name)) == true)
            {
                // SDK 已枚举到 EOF，构造缺 ID 的调用时才抛异常。保留之前收到的用量。
                toolArgumentError ??= "The model returned a tool call without an ID; no tool in the round was started.";
                break;
            }
            ThrowIfResponseTimedOut(cancellationToken, responseTimeout);
            var update = updates.Current;
#if DEBUG
            if (_api == ChatApiKind.Responses) ResponsesStreamTrace.Current?.ObserveSdk(update);
#endif

            if (!started)
            {
                started = true;
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };
            }

            if (update.FinishReason is { } reason) finishReason = reason;

            var hasFunctionCallContent = HasFunctionCallContent(update.Contents);
            if (chatArgumentFragments is not null && update.RawRepresentation is StreamingChatCompletionUpdate chatUpdate)
            {
#if DEBUG
                ResponsesStreamTrace.Current?.ObserveChatSdk(chatUpdate);
#endif
                var identityConflict = CollectChatArguments(chatArgumentFragments, chatUpdate, mcpValidators.Count > 0);
                toolArgumentError ??= identityConflict;
                if (chatUpdate.ToolCallUpdates.Count > 0 && !hasFunctionCallContent)
                {
                    foreach (var fragment in chatUpdate.ToolCallUpdates)
                    {
                        chatArgumentFragments.TryGetValue(fragment.Index, out var call);
                        yield return new ChatStreamEvent
                        {
                            Kind                 = ChatStreamEventKind.ToolCallActivity,
                            ToolCallIndex        = fragment.Index,
                            ToolCallId           = string.IsNullOrWhiteSpace(call?.CallId) ? null : call.CallId,
                            ToolCallFunctionName = string.IsNullOrWhiteSpace(call?.Name) ? null : call.Name
                        };
                    }
                }
            }
            if (responseCalls is not null && toolArgumentError is null)
                toolArgumentError = ObserveResponseCalls(update.RawRepresentation, mcpValidators, responseCalls);
            if (responseToolCalls is not null)
            {
                if (!hasFunctionCallContent &&
                    ToResponseToolCallActivity(update.RawRepresentation, responseToolCalls) is { } responseToolActivity)
                    yield return responseToolActivity;
                RemoveCompletedResponseToolCall(update.RawRepresentation, responseToolCalls);
            }

            if (_api == ChatApiKind.Responses && ToTextMessageBoundary(update.RawRepresentation) is { } boundary)
            {
                if (boundary.TextMessageId is { } id) textPhases[id] = boundary.TextPhase;
                yield return boundary;
            }

            var textMessageId = _api == ChatApiKind.Responses ? TextMessageIdOf(update) : null;
            var textPhase = textMessageId is not null && textPhases.TryGetValue(textMessageId, out var phase)
                ? phase
                : null;

            foreach (var content in update.Contents)
                switch (content)
                {
                    // usage 以 UsageContent 形式随流到达，仅累加非空计数后落在 End 事件上。
                    // Usage arrives in-stream as a UsageContent; only non-null counts
                    // accumulate and land on the End event.
                    case UsageContent usage :
                        if (usage.Details.InputTokenCount is { } input) inputTokens = (inputTokens ?? 0) + input;

                        if (usage.Details.OutputTokenCount is { } output) outputTokens = (outputTokens ?? 0) + output;

                        if (usage.Details.CachedInputTokenCount is { } cached)
                            cachedInputTokens = (cachedInputTokens ?? 0) + cached;
                        if (usage.Details.ReasoningTokenCount is { } reasoningCount)
                            reasoningTokens = (reasoningTokens ?? 0) + reasoningCount;

                        break;

                    // Only plain text maps onto ContentDelta; content kinds beyond
                    // the MVP protocol (audio, images) are, like the previous SDK
                    // client, not surfaced here. Reasoning is carried by the
                    // Responses protocol events below.
                    case TextContent text when !string.IsNullOrEmpty(text.Text) :
                        yield return new ChatStreamEvent
                        {
                            Kind          = ChatStreamEventKind.ContentDelta,
                            ContentDelta  = text.Text,
                            TextMessageId = textMessageId,
                            TextPhase     = textPhase
                        };
                        break;

                    // Responses reasoning: streaming deltas carry item-scoped text
                    // without ProtectedData; the item-done update carries the
                    // encrypted payload (and, per the adapter source, a null or
                    // full text). Both shapes map onto the reasoning events.
                    case TextReasoningContent { ProtectedData: not null } reasoning :
                        yield return new ChatStreamEvent
                        {
                            Kind                   = ChatStreamEventKind.ReasoningItem,
                            ReasoningProtectedData = reasoning.ProtectedData,
                            ReasoningItemId        = ReasoningItemIdOf(reasoning),
                            // 在 ReasoningItem 事件里该字段承载条目的完整文本，可能与已流出的
                            // 增量重复；累加器以条目为界去重。
                            // On a ReasoningItem event this field carries the item's
                            // complete text, possibly duplicating already streamed
                            // deltas; the accumulator dedups per item boundary.
                            ReasoningDelta         = reasoning.Text
                        };
                        break;

                    case TextReasoningContent reasoning when !string.IsNullOrEmpty(reasoning.Text) :
                        yield return new ChatStreamEvent
                        {
                            Kind            = ChatStreamEventKind.ReasoningDelta,
                            ReasoningDelta  = reasoning.Text,
                            ReasoningItemId = ReasoningItemIdOf(reasoning)
                        };
                        break;

                    case FunctionCallContent call :
                        if (toolArgumentError is not null) break;

                        mcpValidators.TryGetValue(call.Name, out var validateMcpArguments);
                        string arguments;
                        try
                        {
                            arguments = validateMcpArguments is not null
                                 ? ReadMcpArguments(call, update.RawRepresentation, chatArgumentFragments,
                                                    responseCalls, validateMcpArguments)
                                : SerializeArguments(call.CallId, call.Arguments);
                        }
                        catch (InvalidDataException ex) when (validateMcpArguments is not null)
                        {
#if DEBUG
                            if (_api == ChatApiKind.Responses) ResponsesStreamTrace.Current?.Check("done-validation-rejected");
#endif
                            // 继续读取流的结局和用量，整批调用由请求边界拒绝。
                            toolArgumentError = ex.Message;
                            break;
                        }

                        yield return new ChatStreamEvent
                        {
                            Kind                   = ChatStreamEventKind.ToolCallDelta,
                            ToolCallIndex          = IndexForCall(callIndexes, call.CallId, ref nextCallIndex),
                            ToolCallId             = string.IsNullOrEmpty(call.CallId) ? null : call.CallId,
                            ToolCallFunctionName   = string.IsNullOrEmpty(call.Name) ? null : call.Name,
                            ToolCallArgumentsDelta = arguments
                        };
                        break;
                }
        }

        ThrowIfResponseTimedOut(cancellationToken, responseTimeout);
        if (chatArgumentFragments is not null)
            toolArgumentError ??= CheckChatCallIdentities(chatArgumentFragments);

        // 枚举结束不证明响应完整；保留缺失的结束原因，由循环在执行工具前统一拒绝。
        yield return new ChatStreamEvent
        {
            Kind              = ChatStreamEventKind.End,
            FinishReason      = finishReason?.ToString(),
            ToolArgumentError = toolArgumentError,
            InputTokens       = inputTokens is { } inputTokenCount ? checked((int)inputTokenCount) : null,
            OutputTokens      = outputTokens is { } outputTokenCount ? checked((int)outputTokenCount) : null,
            CachedInputTokens = cachedInputTokens is { } cachedCount ? checked((int)cachedCount) : null,
            ReasoningTokens   = reasoningTokens is { } totalReasoning ? checked((int)totalReasoning) : null
        };
    }

    /// <summary>
    ///     <para>
    ///         M.E.AI 客户端实现 IDisposable；<see cref="IChatCompletionClient" /> 本身无释放语义，
    ///         持有完整生命周期的调用方（如测试）应通过具体类型释放。
    ///     </para>
    ///     <para>
    ///         The M.E.AI client implements IDisposable; <see cref="IChatCompletionClient" /> itself
    ///         carries no dispose semantics, so owners of the full lifetime (e.g. tests)
    ///         dispose through the concrete type.
    ///     </para>
    /// </summary>
    public void Dispose()
    {
        try
        {
            _inner.Dispose();
        }
        finally
        {
            _ownedResource?.Dispose();
        }
    }

    /// <summary>
    ///     <para>
    ///         读取下一条模型增量：空闲计时在每次等待前武装、等待结束立即解除；非调用方取消按
    ///         响应总期限、空闲窗口、透传底层的优先级转换为超时错误。
    ///     </para>
    ///     <para>
    ///         Reads the next model update with the idle timer armed before each wait and disarmed
    ///         as soon as it ends; cancellation not requested by the caller becomes a timeout error
    ///         classified by the response deadline, the idle window, then passthrough of the original
    ///         message.
    ///     </para>
    /// </summary>
    private async ValueTask<bool> MoveNextGuardedAsync(
        IAsyncEnumerator<ChatResponseUpdate> updates, CancellationTokenSource streamAbort,
        CancellationToken                    callerCancellationToken, CancellationTokenSource?  responseTimeout)
    {
        var responseWindow = TimeSpan.FromSeconds(_timeouts.ResponseTimeoutSeconds);
        var idleWindow     = TimeSpan.FromSeconds(_timeouts.StreamIdleTimeoutSeconds);
        try
        {
            // 空闲保护以单次等待为界：成功返回即视为进展，计时在 finally 解除。
            // Idle protection is bounded by a single wait; a successful return counts as progress,
            // and the timer is disarmed in finally.
            if (_timeouts.StreamIdleTimeoutSeconds > 0) streamAbort.CancelAfter(idleWindow);
            return await updates.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!callerCancellationToken.IsCancellationRequested)
        {
            if (responseTimeout?.IsCancellationRequested == true)
                throw new TimeoutException(ResponseTimeoutMessage(responseWindow));

            if (streamAbort.IsCancellationRequested)
                throw new TimeoutException(
                    $"The model stream was idle for more than {idleWindow}; no SDK updates were received.");

            throw new TimeoutException(exception.Message, exception);
        }
        finally
        {
            if (_timeouts.StreamIdleTimeoutSeconds > 0) streamAbort.CancelAfter(-1);
        }
    }

    /// <summary>
    ///     <para>在流读取前后检查调用方取消和响应总期限。</para>
    ///     <para>Checks caller cancellation and the response deadline before and after each stream wait.</para>
    /// </summary>
    private void ThrowIfResponseTimedOut(
        CancellationToken callerCancellationToken, CancellationTokenSource? responseTimeout)
    {
        var responseWindow = TimeSpan.FromSeconds(_timeouts.ResponseTimeoutSeconds);
        callerCancellationToken.ThrowIfCancellationRequested();
        if (responseTimeout?.IsCancellationRequested == true)
            throw new TimeoutException(ResponseTimeoutMessage(responseWindow));
    }

    private static string ResponseTimeoutMessage(TimeSpan configured) =>
        $"The model response exceeded the configured response timeout of {configured}.";

    private sealed class ChatArgumentFragments
    {
        internal string? CallId { get; set; }
        internal string? Name { get; set; }
        internal StringBuilder? Arguments { get; set; }
    }

    private readonly record struct ResponseCallIdentity(string? ItemId, string? CallId, string? Name, bool IsFunction)
    {
        internal bool ConflictsWith(ResponseCallIdentity other) =>
            IsFunction != other.IsFunction ||
            IdentityChanged(ItemId, other.ItemId) ||
            IdentityChanged(CallId, other.CallId) ||
            IdentityChanged(Name, other.Name);

        internal bool SharesIdentifierWith(ResponseCallIdentity other) =>
            (!string.IsNullOrEmpty(ItemId) && ItemId == other.ItemId) ||
            (!string.IsNullOrEmpty(CallId) && CallId == other.CallId);
    }

    private sealed class ResponseCallObservation
    {
        internal ResponseCallIdentity? Added { get; set; }
        internal ResponseCallIdentity? Done { get; set; }
        internal bool IsMcp { get; set; }
        internal bool RepeatedEvent { get; set; }
        internal string? ValidatedArguments { get; set; }

        internal bool HasIdentityConflict =>
            RepeatedEvent || (Added is { } added && Done is { } done && added.ConflictsWith(done));
    }

    /// <summary>
    ///     <para>按 Chat Completions 的流索引关联调用，并在同一索引的身份变化时拒绝该轮。</para>
    ///     <para>Associates Chat Completions fragments by stream index and rejects the round if an identity changes.</para>
    /// </summary>
    private static string? CollectChatArguments(
        Dictionary<int, ChatArgumentFragments> calls, StreamingChatCompletionUpdate update, bool collectArguments)
    {
        string? identityConflict = null;
        foreach (var fragment in update.ToolCallUpdates)
        {
            if (!calls.TryGetValue(fragment.Index, out var call)) calls[fragment.Index] = call = new ChatArgumentFragments();
            if (IdentityChanged(call.CallId, fragment.ToolCallId) || IdentityChanged(call.Name, fragment.FunctionName))
            {
                identityConflict ??= $"The model changed the tool call identity at stream index {fragment.Index}; " +
                                     "no tool in the round was started.";
                continue;
            }

            if (!string.IsNullOrEmpty(fragment.ToolCallId)) call.CallId ??= fragment.ToolCallId;
            if (!string.IsNullOrEmpty(fragment.FunctionName)) call.Name ??= fragment.FunctionName;
            if (collectArguments && fragment.FunctionArgumentsUpdate is { } arguments)
                (call.Arguments ??= new StringBuilder()).Append(arguments.ToString());
        }
        return identityConflict;
    }

    private static bool HasFunctionCallContent(IList<AIContent> contents)
    {
        foreach (var content in contents)
            if (content is FunctionCallContent)
                return true;
        return false;
    }

    /// <summary>
    ///     <para>
    ///         从 Responses 原始流更新提取工具调用起始与参数增量观测事件；携带输出槽位、可选调用 ID 与已声明的函数名，
    ///         不暴露原始参数片段。
    ///     </para>
    ///     <para>
    ///         Extracts tool-call start and argument-delta observation events from raw Responses stream updates;
    ///         carries output index, optional call id and declared function name without exposing raw argument fragments.
    ///     </para>
    /// </summary>
    private static ChatStreamEvent? ToResponseToolCallActivity(
        object? rawRepresentation, Dictionary<int, (string? CallId, string? Name)> toolCalls)
    {
#pragma warning disable OPENAI001
        switch (rawRepresentation)
        {
            case StreamingResponseOutputItemAddedUpdate { Item: FunctionCallResponseItem call } added :
            {
                var callId = string.IsNullOrWhiteSpace(call.CallId) ? null : call.CallId;
                var name   = string.IsNullOrWhiteSpace(call.FunctionName) ? null : call.FunctionName;
                if (toolCalls.ContainsKey(added.OutputIndex) || toolCalls.Count < MaxObservedResponseToolCalls)
                    toolCalls[added.OutputIndex] = (callId, name);
                return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = added.OutputIndex,
                    ToolCallId           = callId,
                    ToolCallFunctionName = name
                };
            }
            case StreamingResponseFunctionCallArgumentsDeltaUpdate delta :
            {
                toolCalls.TryGetValue(delta.OutputIndex, out var info);
                return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = delta.OutputIndex,
                    ToolCallId           = info.CallId,
                    ToolCallFunctionName = info.Name
                };
            }
            case StreamingResponseFunctionCallArgumentsDoneUpdate done :
            {
                toolCalls.TryGetValue(done.OutputIndex, out var info);
                return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = done.OutputIndex,
                    ToolCallId           = info.CallId,
                    ToolCallFunctionName = info.Name
                };
            }
            default :
                return null;
        }
#pragma warning restore OPENAI001
    }

    private static void RemoveCompletedResponseToolCall(
        object? rawRepresentation, Dictionary<int, (string? CallId, string? Name)> toolCalls)
    {
#pragma warning disable OPENAI001
        if (rawRepresentation is StreamingResponseOutputItemDoneUpdate done)
            toolCalls.Remove(done.OutputIndex);
#pragma warning restore OPENAI001
    }

    private static bool IdentityChanged(string? known, string? incoming) =>
        !string.IsNullOrEmpty(known) && !string.IsNullOrEmpty(incoming) &&
        !string.Equals(known, incoming, StringComparison.Ordinal);

    private static string? CheckChatCallIdentities(Dictionary<int, ChatArgumentFragments> calls)
    {
        // SDK 在流尾会忽略没有函数名的槽位，不能让同轮其他调用就此通过。
        foreach (var (index, call) in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name))
                return $"The model returned a tool call without a function name at stream index {index}; no tool in the round was started.";
            if (string.IsNullOrWhiteSpace(call.CallId))
                return $"The model returned a tool call without an ID at stream index {index}; no tool in the round was started.";
        }

        return null;
    }

    /// <summary>
    ///     <para>在 SDK 转成字典前的原始参数上校验 MCP 调用，随后保留原始 JSON。</para>
    ///     <para>Validates an MCP call against the raw arguments from before SDK dictionary conversion, preserving that JSON.</para>
    /// </summary>
    private static string ReadMcpArguments(
        FunctionCallContent call, object? rawRepresentation, Dictionary<int, ChatArgumentFragments>? chatCalls,
        Dictionary<int, ResponseCallObservation>? responseCalls, Action<ChatToolCall> validateArguments)
    {
        string? arguments = null;
        ResponseCallObservation? responseCall = null;
        if (chatCalls is not null)
        {
            ChatArgumentFragments? match = null;
            foreach (var fragments in chatCalls.Values)
            {
                if (!string.Equals(fragments.CallId, call.CallId, StringComparison.Ordinal)) continue;
                if (match is not null)
                    throw new InvalidDataException($"MCP tool '{call.Name}' has an ambiguous tool call ID.");
                match = fragments;
            }
            if (match is not null && string.Equals(match.Name, call.Name, StringComparison.Ordinal))
                arguments = match.Arguments?.ToString();
        }
#pragma warning disable OPENAI001
        else if (rawRepresentation is StreamingResponseOutputItemDoneUpdate { Item: FunctionCallResponseItem item } done &&
                 !string.IsNullOrWhiteSpace(item.CallId) &&
                 string.Equals(item.CallId, call.CallId, StringComparison.Ordinal) &&
                 string.Equals(item.FunctionName, call.Name, StringComparison.Ordinal) &&
                 responseCalls?.TryGetValue(done.OutputIndex, out responseCall) == true)
        {
            arguments = item.FunctionArguments?.ToString();
        }
#if DEBUG
        else
        {
            ResponsesStreamTrace.Current?.Check("done-mapping-unmatched");
        }
#endif
#pragma warning restore OPENAI001

        if (responseCall?.ValidatedArguments is not null)
            throw new InvalidDataException($"MCP tool '{call.Name}' has a duplicate completed call identity.");
        arguments = ValidateMcpArguments(call.CallId, call.Name, arguments, validateArguments);
        if (responseCall is not null) responseCall.ValidatedArguments = arguments;
        return arguments;
    }

    private static string ValidateMcpArguments(
        string callId, string name, string? arguments, Action<ChatToolCall> validateArguments)
    {
        if (arguments is null)
            throw new InvalidDataException($"MCP tool '{name}' is missing the original model arguments.");
        if (arguments.Length == 0) arguments = "{}";
        validateArguments(new ChatToolCall(callId, name, arguments));
        return arguments;
    }

#pragma warning disable OPENAI001
    private static string? ObserveResponseCalls(
        object? update, IReadOnlyDictionary<string, Action<ChatToolCall>> mcpValidators,
        Dictionary<int, ResponseCallObservation> calls) => update switch
    {
        StreamingResponseOutputItemAddedUpdate added =>
            ObserveResponseCall(calls, mcpValidators, added.OutputIndex, added.Item, false),
        StreamingResponseOutputItemDoneUpdate done =>
            ObserveResponseCall(calls, mcpValidators, done.OutputIndex, done.Item, true),
        StreamingResponseCompletedUpdate completed => CheckCompletedResponseCalls(completed, mcpValidators, calls),
        _ => null
    };

    private static string? ObserveResponseCall(
        Dictionary<int, ResponseCallObservation> calls, IReadOnlyDictionary<string, Action<ChatToolCall>> mcpValidators,
        int index, ResponseItem? item, bool done)
    {
        if (!calls.TryGetValue(index, out var call)) calls[index] = call = new ResponseCallObservation();
        var identity = GetResponseCallIdentity(item);
        call.IsMcp |= identity.Name is { } name && mcpValidators.ContainsKey(name);
        if (done)
        {
            call.RepeatedEvent |= call.Done is not null;
            call.Done ??= identity;
        }
        else
        {
            call.RepeatedEvent |= call.Added is not null;
            call.Added ??= identity;
        }

        if (!call.IsMcp || !call.HasIdentityConflict) return null;
#if DEBUG
        ResponsesStreamTrace.Current?.Check("stream-identity-conflict", index);
#endif
        return $"The model changed the tool call identity at response output index {index}; " +
               "no tool in the round was started.";
    }

    private static ResponseCallIdentity GetResponseCallIdentity(ResponseItem? item) =>
        item is FunctionCallResponseItem call
            ? new ResponseCallIdentity(call.Id, call.CallId, call.FunctionName, true)
            : new ResponseCallIdentity(item?.Id, null, null, false);

    /// <summary>
    ///     <para>对账 MCP 输出槽位、已有身份和已校验的参数；终态不补造调用。</para>
    ///     <para>Reconciles MCP output slots, observed identities and validated arguments; the terminal response never creates calls.</para>
    /// </summary>
    private static string? CheckCompletedResponseCalls(
        StreamingResponseCompletedUpdate completed, IReadOnlyDictionary<string, Action<ChatToolCall>> mcpValidators,
        Dictionary<int, ResponseCallObservation> calls)
    {
        var response = completed.Response;
        var output = response.OutputItems;
        var observedMcpCalls = calls.Where(pair => pair.Value.IsMcp).ToArray();
        if (observedMcpCalls.Any(pair => pair.Key < 0 || pair.Key >= output.Count))
        {
#if DEBUG
            ResponsesStreamTrace.Current?.Check("terminal-slot-omitted");
#endif
            return "The terminal model response omitted an observed MCP call; no tool in the round was started.";
        }

        for (var index = 0; index < output.Count; index++)
        {
            var identity = GetResponseCallIdentity(output[index]);
            calls.TryGetValue(index, out var call);
            Action<ChatToolCall>? validateArguments = null;
            if (identity.Name is { } name) mcpValidators.TryGetValue(name, out validateArguments);

            if (observedMcpCalls.Any(pair => pair.Key != index &&
                                            (pair.Value.Added?.SharesIdentifierWith(identity) == true ||
                                             pair.Value.Done?.SharesIdentifierWith(identity) == true)))
            {
#if DEBUG
                ResponsesStreamTrace.Current?.Check("terminal-slot-reused", index);
#endif
                return "The terminal model response reused an observed MCP call identity at a different output index; " +
                       "no tool in the round was started.";
            }
            if (call?.IsMcp != true && validateArguments is null) continue;

            // 终态可重写同槽位的 item ID。对账使用流内身份，调用仍以已校验的 done 为准。
            var comparisonIdentity = identity;
            if (response is { Status: null or ResponseStatus.Completed, Error: null, IncompleteStatusDetails: null } &&
                output[index] is FunctionCallResponseItem &&
                call is { Done: { } streamed, ValidatedArguments: not null } &&
                !string.IsNullOrWhiteSpace(streamed.ItemId) &&
                !string.IsNullOrWhiteSpace(identity.ItemId) &&
                IdentityChanged(streamed.ItemId, identity.ItemId))
            {
                var withStreamedItemId = identity with { ItemId = streamed.ItemId };
                if (withStreamedItemId == streamed &&
                    !calls.Any(pair => pair.Key != index &&
                                       (pair.Value.Added?.ItemId == identity.ItemId || pair.Value.Done?.ItemId == identity.ItemId)) &&
                    !output.Where((_, slot) => slot != index).Any(other => other?.Id == identity.ItemId))
                    comparisonIdentity = withStreamedItemId;
            }

            if (output[index] is not FunctionCallResponseItem item ||
                validateArguments is null ||
                string.IsNullOrWhiteSpace(item.CallId) ||
                (item.Status is { } status && status != FunctionCallStatus.Completed) ||
                call is not { Done: { } done, ValidatedArguments: { } original } ||
                call.HasIdentityConflict ||
                done.ConflictsWith(comparisonIdentity) ||
                call.Added?.ConflictsWith(comparisonIdentity) == true)
            {
#if DEBUG
                if (ResponsesStreamTrace.Current is { } trace)
                {
                    var reason = output[index] switch
                    {
                        not FunctionCallResponseItem => "terminal-item-kind",
                        FunctionCallResponseItem when validateArguments is null => "terminal-tool-unregistered",
                        FunctionCallResponseItem terminalCall when string.IsNullOrWhiteSpace(terminalCall.CallId) => "terminal-call-id-missing",
                        FunctionCallResponseItem { Status: { } state } when state != FunctionCallStatus.Completed => "terminal-status",
                        _ when call is null => "done-slot-missing",
                        _ when call.Done is null => "done-event-missing",
                        _ when call.HasIdentityConflict || call.Done.Value.ConflictsWith(comparisonIdentity) ||
                               call.Added?.ConflictsWith(comparisonIdentity) == true => "terminal-identity-mismatch",
                        _ => "done-arguments-unvalidated"
                    };
                    trace.Check(reason, index);
                }
#endif
                return "The terminal model response contains an MCP call without a matching, validated output_item.done; " +
                       "no tool in the round was started.";
            }

            string terminal;
            try
            {
                terminal = ValidateMcpArguments(item.CallId, item.FunctionName, item.FunctionArguments?.ToString(),
                                                validateArguments);
            }
            catch (InvalidDataException ex)
            {
#if DEBUG
                ResponsesStreamTrace.Current?.Check("terminal-arguments-rejected", index);
#endif
                return ex.Message;
            }

            using var doneJson = JsonDocument.Parse(original);
            using var terminalJson = JsonDocument.Parse(terminal);
            if (!JsonElement.DeepEquals(doneJson.RootElement, terminalJson.RootElement))
            {
#if DEBUG
                ResponsesStreamTrace.Current?.Check("terminal-arguments-different", index);
#endif
                return "The terminal MCP call arguments differ from the validated output_item.done; " +
                       "no tool in the round was started.";
            }
#if DEBUG
            ResponsesStreamTrace.Current?.Check(comparisonIdentity == identity ? "terminal-matched" : "terminal-item-id-rewritten", index);
#endif
        }
        return null;
    }
#pragma warning restore OPENAI001

    /// <summary>
    ///     <para>从 Responses 原始事件恢复文本消息边界；完成事件携带权威正文和阶段，不重发正文增量。</para>
    ///     <para>
    ///         Restores text boundaries from raw Responses events; completion carries authoritative text and phase
    ///         without replaying deltas.
    ///     </para>
    /// </summary>
    private static ChatStreamEvent? ToTextMessageBoundary(object? rawRepresentation)
    {
        // 已核实 OpenAI 2.14.0 的事件及 Patch API；phase 尚无 typed 属性，未知字段由 Patch 保留。
#pragma warning disable OPENAI001, SCME0001
        var (item, kind) = rawRepresentation switch
        {
            StreamingResponseOutputItemAddedUpdate { Item: MessageResponseItem message } =>
                (message, ChatStreamEventKind.TextMessageStarted),
            StreamingResponseOutputItemDoneUpdate { Item: MessageResponseItem message } =>
                (message, ChatStreamEventKind.TextMessageCompleted),
            _ => ((MessageResponseItem?)null, default(ChatStreamEventKind))
        };
        if (item is null || item.Role != MessageRole.Assistant) return null;

        item.Patch.TryGetValue("$.phase"u8, out string? phase);
        return new ChatStreamEvent
        {
            Kind          = kind,
            TextMessageId = item.Id,
            TextPhase     = phase,
            ContentDelta = kind == ChatStreamEventKind.TextMessageCompleted
                ? string.Concat(item.Content.Where(part => part.Kind == ResponseContentPartKind.OutputText)
                                    .Select(part => part.Text))
                : string.Empty
        };
#pragma warning restore OPENAI001, SCME0001
    }

    /// <summary>
    ///     <para>优先使用 typed 文本增量的 item id；M.E.AI 的 MessageId 可能仍指向最近添加的其他消息。</para>
    ///     <para>
    ///         Prefers the typed text delta's item id; the M.E.AI MessageId can still refer to a different,
    ///         most recently added message.
    ///     </para>
    /// </summary>
    private static string? TextMessageIdOf(ChatResponseUpdate update)
    {
#pragma warning disable OPENAI001
        return update.RawRepresentation is StreamingResponseOutputTextDeltaUpdate delta
            ? delta.ItemId
            : update.MessageId;
#pragma warning restore OPENAI001
    }

    /// <summary>
    ///     <para>逐条构造 assistant ResponseItem，供 M.E.AI 优先原样回传消息 id、阶段与正文。</para>
    ///     <para>
    ///         Builds individual assistant ResponseItems for M.E.AI to replay message ids, phases, and text verbatim.
    ///     </para>
    /// </summary>
    private static TextContent ToAssistantTextContent(AssistantTextItem text)
    {
#pragma warning disable OPENAI001, SCME0001
        var item                                = ResponseItem.CreateAssistantMessageItem(text.Text);
        if (text.MessageId is not null) item.Id = text.MessageId;
        if (text.Phase is not null) item.Patch.Set("$.phase"u8, text.Phase);
        return new TextContent(text.Text) { RawRepresentation = item };
#pragma warning restore OPENAI001, SCME0001
    }

    /// <summary>
    ///     <para>
    ///         为每个工具调用分配稳定索引；M.E.AI 内容不含 wire 索引，同一非空 CallId 复用同一索引。
    ///         缺失（null 或空串）的 CallId 不注册字典，因此分配新索引时推进独立计数器
    ///         <paramref name="nextIndex" /> 而不是读取字典数量，否则多个无 id 的调用拿到相同索引，
    ///         累加器按索引合并时会把它们的参数 JSON 叠成非法文本。
    ///     </para>
    ///     <para>
    ///         Assigns a stable index per tool call. M.E.AI content carries no wire
    ///         index, so the same non-empty CallId reuses the same index. A missing
    ///         (null or empty) CallId registers nothing, so each allocation advances
    ///         the independent counter <paramref name="nextIndex" /> instead of reading
    ///         the dictionary size; otherwise id-less calls would all share one index
    ///         and the accumulator's index-based merge would fold their argument JSON
    ///         into invalid text.
    ///     </para>
    /// </summary>
    private static int IndexForCall(Dictionary<string, int> callIndexes, string? callId, ref int nextIndex)
    {
        if (!string.IsNullOrEmpty(callId) && callIndexes.TryGetValue(callId, out var index)) return index;

        index = nextIndex++;
        if (!string.IsNullOrEmpty(callId)) callIndexes.Add(callId, index);

        return index;
    }

    /// <summary>
    ///     <para>
    ///         从 <see cref="TextReasoningContent.AdditionalProperties" /> 提取 reasoning item id。
    ///         值形态照抄 M.E.AI.OpenAI Responses 适配器的读取方式（反编译 L1562-1566）：进程内为
    ///         string，历史经序列化再水化后为 JsonElement(string)。
    ///     </para>
    ///     <para>
    ///         Extracts the reasoning item id from
    ///         <see cref="TextReasoningContent.AdditionalProperties" />. The value shape
    ///         mirrors the M.E.AI.OpenAI Responses adapter's own reader (decompiled
    ///         L1562-1566): a string in-process, or a JsonElement(string) after the
    ///         history has been serialized and rehydrated.
    ///     </para>
    /// </summary>
    private static string? ReasoningItemIdOf(TextReasoningContent reasoning)
    {
        if (reasoning.AdditionalProperties?.TryGetValue(ReasoningItemIdKey, out var value) is not true) return null;

        return value as string
            ?? (value is JsonElement { ValueKind: JsonValueKind.String } element ? element.GetString() : null);
    }

    /// <summary>
    ///     <para>
    ///         把项目消息转换为 M.E.AI 消息，同时保留 assistant 的文本与工具调用；tool 消息映射为
    ///         <see cref="FunctionResultContent" />。Responses 下先插入 <see cref="TextReasoningContent" />，
    ///         再逐条回传 TextItems 的消息 id、阶段和正文；缺少条目时沿用 Content。
    ///     </para>
    ///     <para>
    ///         Translates protocol messages into M.E.AI messages, preserving assistant text and tool calls together;
    ///         tool messages map to <see cref="FunctionResultContent" />. Responses inserts
    ///         <see cref="TextReasoningContent" /> first, then replays each TextItems message id, phase, and text,
    ///         falling back to Content when no items exist.
    ///     </para>
    /// </summary>
    private IList<ChatMessage> ToMicrosoftMessages(ChatCompletionRequest request) =>
        ProjectMessagesForProtocol(request, _api);

    /// <summary>
    ///     <para>按指定协议离线构造 M.E.AI 请求消息列表，供对账与测试验证双协议等价性，不发起网络调用。</para>
    ///     <para>Projects internal protocol messages to M.E.AI messages offline for a given API kind without network I/O.</para>
    /// </summary>
    internal static IList<ChatMessage> ProjectMessagesForProtocol(ChatCompletionRequest request, ChatApiKind api)
    {
        var result = new List<ChatMessage>(request.Messages.Count);

        if (request.UserContent is { } projected)
            foreach (var (index, parts) in projected)
                if ((uint)index >= (uint)request.Messages.Count ||
                    request.Messages[index].Role != InternalChatRole.User ||
                    parts.Count == 0)
                    throw new InvalidDataException("Projected user content must target an existing user message.");

        for (var index = 0; index < request.Messages.Count; index++)
        {
            var message = request.Messages[index];
            switch (message.Role)
            {
                case InternalChatRole.System :
                    result.Add(new ChatMessage(ChatRole.System, message.Content));
                    break;

                case InternalChatRole.User :
                    if (request.UserContent?.TryGetValue(index, out var parts) == true)
                    {
                        var userContents = new List<AIContent>(parts.Count);
                        foreach (var part in parts)
                            userContents.Add(part switch
                            {
                                ProjectedUserContent.Text text => new TextContent(text.Value),
                                ProjectedUserContent.Image image => new DataContent(image.Bytes, image.MimeType),
                                _ => throw new InvalidDataException("Unsupported projected user content.")
                            });

                        result.Add(new ChatMessage(ChatRole.User, userContents));
                    }
                    else result.Add(new ChatMessage(ChatRole.User, message.Content));
                    break;

                case InternalChatRole.Assistant :
                    var contents = new List<AIContent>();

                    // Responses 专用：推理条目按到达顺序置于最前。Chat Completions 不注入——
                    // 未知内容在该路径无验证，避免破坏既有行为。
                    // Responses only: reasoning entries come first in arrival
                    // order. Chat Completions does not inject them — unverified
                    // content on that path would risk breaking existing behavior.
                    if (api == ChatApiKind.Responses && message.Reasoning is { Count: > 0 })
                        foreach (var entry in message.Reasoning)
                        {
                            var reasoning = new TextReasoningContent(entry.Text)
                            {
                                ProtectedData = entry.ProtectedData
                            };

                            if (entry.ItemId is not null)
                                // reasoningItemId 是 M.E.AI.OpenAI Responses 适配器的既定往返
                                // 契约键（ReasoningItemIdKey），回传时按它重建 reasoning 条目 id。
                                // reasoningItemId is the M.E.AI.OpenAI Responses adapter's
                                // established round-trip contract key (ReasoningItemIdKey);
                                // replay rebuilds the reasoning item id from it.
                                reasoning.AdditionalProperties =
                                    new AdditionalPropertiesDictionary { [ReasoningItemIdKey] = entry.ItemId };

                            contents.Add(reasoning);
                        }

                    if (api == ChatApiKind.Responses && message.TextItems is { Count: > 0 })
                        foreach (var text in message.TextItems)
                            contents.Add(ToAssistantTextContent(text));
                    else if (!string.IsNullOrEmpty(message.Content)) contents.Add(new TextContent(message.Content));

                    if (message.ToolCalls is { Count: > 0 })
                        foreach (var call in message.ToolCalls)
                            contents.Add(ToFunctionCall(call));

                    result.Add(new ChatMessage(ChatRole.Assistant, contents));
                    break;

                case InternalChatRole.Tool :
                    if (string.IsNullOrEmpty(message.ToolCallId))
                        throw new InvalidDataException("A tool message must reference a tool call id.");

                    result.Add(new ChatMessage(ChatRole.Tool,
                                               [new FunctionResultContent(message.ToolCallId, message.Content)]));
                    break;

                default :
                    throw new InvalidOperationException($"Unsupported chat role '{message.Role}'.");
            }
        }

        return result;
    }

    /// <summary>
    ///     <para>
    ///         将内部工具调用转换为 M.E.AI 函数调用内容；参数 JSON 解析为 JsonElement 值的字典，
    ///         与适配器入站方向的值形态一致（离线探针已验证该形态可安全回传并经 NativeAOT 发布）。
    ///     </para>
    ///     <para>
    ///         Converts an internal tool call into an M.E.AI function-call content. The
    ///         arguments JSON is parsed into a dictionary of JsonElement values, matching
    ///         the inbound value shape (the offline probes verified this shape round-trips
    ///         and survives NativeAOT publishing).
    ///     </para>
    /// </summary>
    private static FunctionCallContent ToFunctionCall(ChatToolCall call) =>
        new(call.Id, call.FunctionName, ToArgumentDictionary(call.ArgumentsJson));

    private static IDictionary<string, object?> ToArgumentDictionary(string argumentsJson)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(argumentsJson)) return arguments;

        using var document = JsonDocument.Parse(argumentsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new
                InvalidDataException($"Tool call arguments must be a JSON object, got '{document.RootElement.ValueKind}'.");

        foreach (var property in document.RootElement.EnumerateObject())
            arguments[property.Name] = property.Value.Clone();

        return arguments;
    }

    /// <summary>
    ///     <para>
    ///         使用原生声明发送 MCP schema，其余工具沿用 <see cref="ChatOptions" /> 的声明工具。
    ///         Responses 即使无工具也创建 ChatOptions，并通过 RawRepresentationFactory 固定
    ///         <c>StoredOutputEnabled = false</c>：服务端不存储输出、不依赖 previous_response_id 会话状态，
    ///         全部上下文（含 reasoning）由本地历史逐回合传（PLAN §21；探针 ProviderProbe.cs）。
    ///     </para>
    ///     <para>
    ///         推理档位不经 <see cref="ChatOptions.Reasoning" />（M.E.AI 枚举缺 Minimal），一律随 raw
    ///         representation 写入 OpenAI 原生选项，wire 串取自 <see cref="ModelReasoningEffortParser" />；
    ///         连接器对 raw 选项按 <c>??=</c> 合并，raw 值优先（artifacts/protocol-compat/source/
    ///         OpenAIResponsesChatClient.cs；Chat 通路经离线抓包验证）。
    ///     </para>
    ///     <para>
    ///         Sends MCP schemas through native declarations and keeps other tools on <see cref="ChatOptions" />. Responses
    ///         always creates a ChatOptions and pins <c>StoredOutputEnabled = false</c> via
    ///         RawRepresentationFactory: no server-side stored output and no
    ///         previous_response_id session state — every round replays the full local
    ///         history, reasoning included (PLAN §21; the ProviderProbe.cs probe).
    ///     </para>
    ///     <para>
    ///         Reasoning efforts bypass <see cref="ChatOptions.Reasoning" /> (the M.E.AI
    ///         enum lacks Minimal); they ride the raw representation into the native
    ///         OpenAI options with wire strings from <see cref="ModelReasoningEffortParser" />.
    ///         The connector merges raw options with <c>??=</c>, so raw values win
    ///         (artifacts/protocol-compat/source/OpenAIResponsesChatClient.cs; the Chat
    ///         path was verified by offline request capture).
    ///     </para>
    /// </summary>
    private ChatOptions? ToChatOptions(ChatCompletionRequest request, IReadOnlyList<ToolDefinition> mcpTools)
    {
        ChatOptions? options;
        if (_api == ChatApiKind.Responses)
            options = new ChatOptions
            {
                RawRepresentationFactory = _ => CreateResponsesOptions(request.ReasoningEffort, mcpTools)
            };
        else if (request.Tools is { Count: > 0 } || request.ReasoningEffort is not null || request.MaxOutputTokens is not null)
            options = request.ReasoningEffort is not null || mcpTools.Count > 0
                ? new ChatOptions { RawRepresentationFactory = _ => CreateChatCompletionsOptions(request.ReasoningEffort, mcpTools) }
                : new ChatOptions();
        else
            return null;

        options.MaxOutputTokens = request.MaxOutputTokens;
        if (request.Tools is not { Count: > 0 }) return options;

        options.Tools ??= [];
        foreach (var tool in request.Tools)
        {
            if (tool.ValidateExternalMcpArguments is not null) continue;

            // The schema lives as a JsonObject; parse-and-clone yields the
            // JsonElement the declaration factory expects without reflection.
            using var document = JsonDocument.Parse(tool.Parameters.ToJsonString());
            options.Tools.Add(AIFunctionFactory.CreateDeclaration(tool.Name, tool.Description,
                                                                  document.RootElement.Clone()));
        }

        return options;
    }

    /// <summary>
    ///     <para>
    ///         以 JsonNode 组装工具参数的完整 JSON 字符串。禁止用 JsonSerializer 序列化
    ///         <see cref="FunctionCallContent.Arguments" /> 字典：其值为 object（实际是 JsonElement），
    ///         在禁用反射 JSON 的 NativeAOT 产物中不可依赖运行时类型解析。
    ///     </para>
    ///     <para>
    ///         Assembles the full argument JSON with JsonNodes. The arguments dictionary
    ///         must never be serialized via JsonSerializer: its values are object-typed
    ///         (JsonElement in practice), and runtime type resolution is unavailable in
    ///         reflection-disabled NativeAOT artifacts.
    ///     </para>
    /// </summary>
    private static string SerializeArguments(string? callId, IDictionary<string, object?>? arguments)
    {
        if (arguments is null || arguments.Count == 0) return "{}";

        var json = new JsonObject();

        foreach (var (name, value) in arguments) json[name] = ToJsonNode(callId, name, value);

        return json.ToJsonString();
    }

    /// <summary>
    ///     <para>
    ///         JsonElement 值按原始文本重新解析为 JsonNode；其余仅接受 <see cref="JsonValue" /> 可覆盖的
    ///         标量，超出该范围抛出带上下文的 <see cref="InvalidDataException" />。
    ///     </para>
    ///     <para>
    ///         JsonElement values are re-parsed from their raw text into JsonNodes;
    ///         everything else is accepted only when a <see cref="JsonValue" /> overload
    ///         covers the scalar, otherwise an <see cref="InvalidDataException" /> with
    ///         context is thrown.
    ///     </para>
    /// </summary>
    private static JsonNode? ToJsonNode(string? callId, string name, object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Undefined or JsonValueKind.Null } => null,
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string text => JsonValue.Create(text),
        bool boolean => JsonValue.Create(boolean),
        char character => JsonValue.Create(character),
        byte byteValue => JsonValue.Create(byteValue),
        sbyte sbyteValue => JsonValue.Create(sbyteValue),
        short shortValue => JsonValue.Create(shortValue),
        ushort ushortValue => JsonValue.Create(ushortValue),
        int intValue => JsonValue.Create(intValue),
        uint uintValue => JsonValue.Create(uintValue),
        long longValue => JsonValue.Create(longValue),
        ulong ulongValue => JsonValue.Create(ulongValue),
        float floatValue => JsonValue.Create(floatValue),
        double doubleValue => JsonValue.Create(doubleValue),
        decimal decimalValue => JsonValue.Create(decimalValue),
        DateTime dateTime => JsonValue.Create(dateTime),
        DateTimeOffset dateTimeOffset => JsonValue.Create(dateTimeOffset),
        Guid guid => JsonValue.Create(guid),
        _ => throw new
            InvalidDataException($"Tool call '{callId ?? "?"}' argument '{name}' has unsupported type '{value.GetType().FullName}'.")
    };

    // OPENAI001（CreateResponseOptions/ChatCompletionOptions 的推理档位属实验 API）在此最小范围
    // 关闭：两条请求构造路径已离线抓包验证 wire 值，并随本轮 win-x64 NativeAOT 发布复查。
    // OPENAI001 (the reasoning-effort surface on CreateResponseOptions/ChatCompletionOptions
    // is experimental) is suppressed for this minimal scope only: both request
    // construction paths were verified offline by request capture and are
    // re-checked by this round's win-x64 NativeAOT publish.
#pragma warning disable OPENAI001
    /// <summary>
    ///     <para>构造 Responses 原生选项，保留 MCP schema 并禁用服务端输出存储。</para>
    ///     <para>Builds native Responses options, preserving MCP schemas and disabling server-side output storage.</para>
    /// </summary>
    private static CreateResponseOptions CreateResponsesOptions(ModelReasoningEffort? effort, IReadOnlyList<ToolDefinition> mcpTools)
    {
        var options = new CreateResponseOptions { StoredOutputEnabled = false };
        if (effort is { } level)
            options.ReasoningOptions = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = new ResponseReasoningEffortLevel(ModelReasoningEffortParser.ToValueString(level))
            };

        // MCP 的标准 JSON Schema 可省略 additionalProperties；原生声明不补写该字段。
        foreach (var tool in mcpTools)
            options.Tools.Add(ResponseTool.CreateFunctionTool(tool.Name, BinaryData.FromString(tool.Parameters.ToJsonString()),
                                                             strictModeEnabled: false, functionDescription: tool.Description));
        return options;
    }

    /// <summary>
    ///     <para>构造 Chat Completions 原生选项，保留 MCP schema 和可选的推理档位。</para>
    ///     <para>Builds native Chat Completions options, preserving MCP schemas and optional reasoning effort.</para>
    /// </summary>
    private static ChatCompletionOptions CreateChatCompletionsOptions(
        ModelReasoningEffort? effort, IReadOnlyList<ToolDefinition> mcpTools)
    {
        var options = new ChatCompletionOptions();
        if (effort is { } level)
            options.ReasoningEffortLevel = new ChatReasoningEffortLevel(ModelReasoningEffortParser.ToValueString(level));

        foreach (var tool in mcpTools)
            options.Tools.Add(ChatTool.CreateFunctionTool(tool.Name, tool.Description,
                                                         BinaryData.FromString(tool.Parameters.ToJsonString())));
        return options;
    }
#pragma warning restore OPENAI001
}
