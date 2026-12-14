using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Agent;

public sealed partial class AgentLoop
{
    private string? _modelRequestPersistenceWarning;

    /// <summary>
    ///     <para>提供已恢复及先前 Run 的工具身份事实。</para>
    ///     <para>Provides restored and prior-run tool identity facts.</para>
    /// </summary>
    internal ChatSession? McpReplaySession { private get; init; }

#if DEBUG
    internal string? DiagnosticRunId { private get; init; }
#endif

    /// <summary>
    ///     <para>检查解码后的历史参数是否含宿主或当前 Run 已知的凭据。</para>
    ///     <para>Checks decoded historical arguments for credentials known to the host or current run.</para>
    /// </summary>
    internal Func<JsonElement, bool>? ContainsMcpReplayCredential { private get; init; }

    internal Func<string, bool>? ContainsImageReplayCredential { private get; init; }

    private bool IsImageCredential(string text) =>
        ImageObservation?.ContainsCredential(text) == true || ContainsImageReplayCredential?.Invoke(text) == true;

    /// <summary>
    ///     <para>消费模型流并记录请求状态和 usage；仅返回有明确终止信息的可用回答或工具轮。</para>
    ///     <para>Consumes a model stream and records progress and usage; returns only usable responses with a terminal reason.</para>
    /// </summary>
    /// <remarks>
    ///     <para>校验先于历史追加和工具准备；失败保留已确认工具及预算，不自动重试请求。</para>
    ///     <para>
    ///         Validation precedes history append and tool preparation; failure retains confirmed tools and budget without
    ///         retrying.
    ///     </para>
    /// </remarks>
    /// <param name="publishTextDeltas">
    ///     <para>普通回答发布正文增量；压缩仅发布状态，不向宿主展示摘要或推理。</para>
    ///     <para>Regular responses publish text deltas; compaction publishes progress without summary or reasoning text.</para>
    /// </param>
    private async Task<ChatMessage> RequestAssistantMessageAsync(
        ChatCompletionRequest request,               CancellationToken cancellationToken,
        int                   estimatedPromptTokens, bool              publishTextDeltas)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _control?.CheckPersistence();
        ValidateModelProjection(request.Messages);

        var       accumulator   = new StreamAccumulator();
        var       ended         = false;
        using var charge        = _budget!.BeginRequest(estimatedPromptTokens);
        var       requestNumber = _budget.Snapshot.ModelRequests;
        var observation = new ModelRequestObservation(requestNumber, !publishTextDeltas, estimatedPromptTokens,
                                                      request.Messages.Count, accumulator);
        var outcome      = "failed";
        var streamedText = false;
#if DEBUG
        using var responsesTrace = (_model as MicrosoftAiChatClient)?.BeginResponsesTrace(McpReplaySession ?? (object)this,
                                                                                         DiagnosticRunId, requestNumber);
#endif
        try
        {
            var started = observation.Snapshot();
            ModelRequestDiagnosticLog.Event("model-request",
                                            $"phase=started request={started.RequestNumber} summary={started.SummaryRequest} " +
                                            $"estimatedInputTokens={started.EstimatedInputTokens} messages={started.InputMessageCount}");
            await PublishEventAsync(HostEventKind.ModelRequestStarted, started, cancellationToken)
               .ConfigureAwait(false);
            _control?.CheckPersistence();
            cancellationToken.ThrowIfCancellationRequested();
            if (_events is not null) ValidateModelProjection(request.Messages);
            if (publishTextDeltas && request.UserContent is not null)
                foreach (var message in request.Messages)
                    if (message.ImageInput is { } fact) _dispatchedImageInputs.Add(fact.Input.Id);
            await foreach (var value in ReadModelStreamAsync(request, observation, cancellationToken)
                              .ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var previousCharacters = accumulator.TextCharacters;
                accumulator.Append(value);
                // 完整消息与增量重叠；仅新增长度计入估算，避免预算重复扣除。
                charge.Append(value.Kind == ChatStreamEventKind.TextMessageCompleted
                                  ? value with
                                  {
                                      ContentDelta = accumulator.TextCharacters > previousCharacters
                                          ? value.ContentDelta
                                              [^(int)(accumulator.TextCharacters - previousCharacters)..]
                                          : string.Empty
                                  }
                                  : value);
                if (observation.Observe(value))
                {
                    var activity = observation.Snapshot();
                    ModelRequestDiagnosticLog.Event("model-request",
                                                    $"phase=activity request={activity.RequestNumber} streamPhase={activity.Phase} " +
                                                    $"elapsedMs={activity.ElapsedMilliseconds} firstStreamEventMs={activity.FirstStreamEventMilliseconds} " +
                                                    $"firstReasoningMs={activity.FirstReasoningMilliseconds} firstTextMs={activity.FirstTextMilliseconds}");
                    await PublishEventAsync(HostEventKind.ModelRequestActivity, activity, cancellationToken)
                       .ConfigureAwait(false);
                }
                if (value.Kind == ChatStreamEventKind.End) ended = true;
                if (publishTextDeltas && _events?.IncludeReasoningText == true &&
                    accumulator.ReasoningDisplayDelta is { Length: > 0 } reasoningDelta)
                    await PublishEventAsync(HostEventKind.AssistantReasoningDelta, reasoningDelta, cancellationToken)
                       .ConfigureAwait(false);
                if (publishTextDeltas && accumulator.TextDisplayDelta is { Length: > 0 } textDelta)
                {
                    streamedText |= !string.IsNullOrWhiteSpace(textDelta);
                    await PublishEventAsync(HostEventKind.AssistantTextDelta, textDelta, cancellationToken)
                       .ConfigureAwait(false);
                }
            }

            if (accumulator.InputTokens is < 0                          ||
                accumulator.OutputTokens is < 0                         ||
                accumulator.CachedInputTokens is < 0                    ||
                accumulator.ReasoningTokens is < 0                      ||
                accumulator.CachedInputTokens > accumulator.InputTokens ||
                accumulator.ReasoningTokens   > accumulator.OutputTokens)
                throw new InvalidDataException("Model usage contains negative or inconsistent token counts.");

            // 无效回答也保留已报告的计费事实；缺失 usage 不补为零。
            if (accumulator.InputTokens is not null       ||
                accumulator.OutputTokens is not null      ||
                accumulator.FinishReason is not null      ||
                accumulator.CachedInputTokens is not null ||
                accumulator.ReasoningTokens is not null)
            {
                if (_recorder is not null)
                    await _recorder.RecordModelUsageAsync(accumulator.InputTokens, accumulator.OutputTokens,
                                                          accumulator.FinishReason, cancellationToken)
                                   .ConfigureAwait(false);
                await PublishEventAsync(HostEventKind.ModelUsage,
                                        new ModelUsage(accumulator.InputTokens, accumulator.OutputTokens,
                                                       accumulator.FinishReason, !publishTextDeltas)
                                        {
                                            CachedInputTokens = accumulator.CachedInputTokens,
                                            ReasoningTokens   = accumulator.ReasoningTokens
                                        }, cancellationToken)
                   .ConfigureAwait(false);
                if (accumulator.InputTokens is { } inputTokens)
                    _reportedInputTokens = (_reportedInputTokens ?? 0) + inputTokens;
                if (accumulator.OutputTokens is { } outputTokens)
                    _reportedOutputTokens = (_reportedOutputTokens ?? 0) + outputTokens;
            }

            charge.Complete(accumulator.InputTokens, accumulator.OutputTokens);
            if (accumulator.InputTokens is { } actualInputTokens)
                _context.RecordModelUsage(estimatedPromptTokens, actualInputTokens);

            accumulator.Finish();
            ValidateModelCompletion(accumulator, ended);
            outcome = "completed";
            return ChatMessage.Assistant(accumulator.Content, accumulator.ToolCalls, accumulator.Reasoning) with
            {
                TextItems = accumulator.TextItems
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = _budget.DeadlineReached ? "budget limit reached" : "cancelled";
            throw;
        }
        catch (RunBudgetExceededException)
        {
            outcome = "budget limit reached";
            throw;
        }
        finally
        {
            var progress = observation.Snapshot(outcome, streamedText && outcome != "completed");
            try
            {
                if (_recorder is not null)
                    await _recorder.RecordModelRequestAsync(progress, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _modelRequestPersistenceWarning = $"Model request observations were not reliably saved: {ex.Message}";
                if (outcome == "completed")
                {
                    progress = progress with { Outcome = "failed", PartialText = streamedText };
                    throw new IOException(_modelRequestPersistenceWarning, ex);
                }
            }
            finally
            {
                ModelRequestDiagnosticLog.Event("model-request",
                                                $"phase=finished request={progress.RequestNumber} outcome={progress.Outcome} " +
                                                $"elapsedMs={progress.ElapsedMilliseconds} firstStreamEventMs={progress.FirstStreamEventMilliseconds} " +
                                                $"streamPhase={progress.Phase} inputTokens={progress.InputTokens} outputTokens={progress.OutputTokens}");
                await PublishEventAsync(HostEventKind.ModelRequestFinished, progress, CancellationToken.None)
                   .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     <para>用当前已登记工具的凭据规则复核待追加的 MCP 参数。</para>
    ///     <para>Rechecks MCP arguments against currently registered tools before appending them.</para>
    /// </summary>
    private void ValidateMcpArgumentCredentials(IReadOnlyList<ChatToolCall>? calls)
    {
        if (calls is null) return;

        foreach (var call in calls)
            if (_tools.TryGetValue(call.FunctionName, out var tool))
                tool.Definition.ValidateExternalMcpCredentials?.Invoke(call);
    }

    private static void ValidateBoundToolArguments(ChatMessage assistant, IReadOnlyList<ToolDefinition>? definitions)
    {
        if (assistant.ToolCalls is null || definitions is null) return;
        var hasMcpImage = assistant.ToolCalls.Any(call => definitions.Any(tool =>
            tool.Name == call.FunctionName && tool.IsImageObservation && tool.ValidateExternalMcpArguments is not null));
        foreach (var call in assistant.ToolCalls)
        {
            var definition = definitions.FirstOrDefault(tool => tool.Name == call.FunctionName);
            if (definition?.IsImageObservation == true && call.Id.Length > SessionImageObservation.MaxToolCallIdLength)
                throw new InvalidDataException("The image tool call ID exceeds the observation storage limit.");
            var validate = definition?.ValidateRawModelArguments ?? (hasMcpImage ? definition?.ValidateExternalMcpArguments : null);
            validate?.Invoke(call);
            if (definition?.IsImageObservation == true && ImageObservationText.ContainsImagePayload(assistant.Content))
                throw new InvalidDataException("The image tool batch was refused because the assistant text contains image data or an image URL.");
        }
    }

    /// <summary>
    ///     <para>在模型出站前复核派生文本与按已保存调用身份识别的工具历史。</para>
    ///     <para>Rechecks derived text and tool history identified by saved invocations before model egress.</para>
    /// </summary>
    private void ValidateModelProjection(IReadOnlyList<ChatMessage> messages)
    {
        if (messages.Any(message => message.ProjectedCompactionSummary is { } summary &&
                                    _context.ContainsDerivedContentCredential(summary)))
            throw new InvalidDataException("The projected handoff summary was withheld because it now contains protected content.");
        if (messages.Any(message => message.ProjectedImageObservation is { } text &&
                                    ImageObservationText.RefusalReason(text, IsImageCredential) is not null))
            throw new InvalidDataException("The projected image observation was withheld because it now contains protected content.");
        if (!messages.Any(message => message.ToolCalls is { Count: > 0 })) return;
        var containsCredential = ContainsMcpReplayCredential;

        var previous = McpReplaySession?.Turns.SelectMany(turn => turn.Runs)
                                       .SelectMany(run => run.Result?.ToolCalls ?? run.ExecutionRecords ?? []) ?? [];
        var identities = previous.Concat(_toolCallRecords)
                                 .Where(record => record.ExternalCallTarget is not null ||
                                                  !string.IsNullOrWhiteSpace(record.Capability))
                                 .ToLookup(record => (record.CallId, record.ToolName));

        var imageCalls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            foreach (var call in message.ToolCalls ?? [])
            {
                var facts = identities[(call.Id, call.FunctionName)];
                var imageCall = facts.Any(record => record.Capability == InspectMediaTool.Capability ||
                                                    record.Capability == ToolCapabilities.McpCall && record.ToolName == InspectMediaTool.Name);
                if (imageCall)
                {
                    imageCalls.Add(call.Id);
                    using var arguments = JsonDocument.Parse(call.ArgumentsJson);
                    ImageObservationText.ValidateArguments(arguments.RootElement, IsImageCredential, "Image tool replay refused");
                    continue;
                }

                if (containsCredential is null)
                {
                    if (_tools.TryGetValue(call.FunctionName, out var tool))
                        tool.Definition.ValidateExternalMcpCredentials?.Invoke(call);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(call.ArgumentsJson) || !IsMcpReplayCandidate(call.FunctionName, facts)) continue;
                using var mcpArguments = JsonDocument.Parse(call.ArgumentsJson);
                if (containsCredential(mcpArguments.RootElement))
                    throw new InvalidDataException("MCP call refused at the model boundary because the arguments contain a credential protected by TinyHarness.");
            }

            if (message.Role == ChatRole.Tool && message.ToolCallId is { } id && imageCalls.Remove(id) &&
                ImageObservationText.IsUnsafeToolResult(message.Content, IsImageCredential))
                throw new InvalidDataException("Image tool replay refused because the saved result contains protected content.");
        }
    }

    private bool IsMcpReplayCandidate(string name, IEnumerable<ToolCallRecord> identities)
    {
        var known = false;
        foreach (var record in identities)
        {
            if (record.ExternalCallTarget is not null || record.Capability == ToolCapabilities.McpCall) return true;
            known = true;
        }
        if (known) return false;

        if (_tools.TryGetValue(name, out var tool)) return tool.Definition.ValidateExternalMcpCredentials is not null;

        // 无来源事实的旧记录只在符合生成名称的形态且参数命中已知凭据时拦截。
        if (name.Length > McpToolName.MaximumLength || !name.StartsWith("mcp_", StringComparison.Ordinal)) return false;
        var suffix = name.AsSpan(4);
        var separator = suffix.IndexOf('_');
        if (separator <= 0 || separator == suffix.Length - 1 || suffix[^1] == '_' ||
            suffix.Contains("__", StringComparison.Ordinal)) return false;
        foreach (var character in suffix)
            if (character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_')) return false;

        return true;
    }

    /// <summary>
    ///     <para>串行读取模型流，等待期间每十秒发布状态；同一时刻只有一次流推进和一次计时等待。</para>
    ///     <para>
    ///         Reads the model stream serially with ten-second wait notices; only one stream move and timer wait are
    ///         pending.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>计时器不并发调用事件接收方；取消和释放仍等待当前流推进结束，不遗留后台读取。</para>
    ///     <para>
    ///         The timer never publishes concurrently; cancellation and disposal await the pending stream move without
    ///         orphaned reads.
    ///     </para>
    /// </remarks>
    private async IAsyncEnumerable<ChatStreamEvent> ReadModelStreamAsync(
        ChatCompletionRequest                      request, ModelRequestObservation observation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var stream = _model.CompleteAsync(request, cancellationToken).GetAsyncEnumerator(cancellationToken);
        using var       timer  = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (true)
        {
            var  next = stream.MoveNextAsync();
            bool hasNext;
            if (_events is null || next.IsCompletedSuccessfully)
            {
                hasNext = await next.ConfigureAwait(false);
            }
            else
            {
                // ValueTask.AsTask 会让取消异常先落入非用户代码 ValueTaskSourceAsTask 的
                // catch 暂存，VS「仅我的代码」据此把停止中断为用户未处理异常；原生等待
                // 该 ValueTask，异常直接在本迭代器边界浮出，由调用方的取消分类捕获。
                using var waitingScope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var       notices      = PublishWaitingNoticesAsync(timer, observation, waitingScope.Token);
                try
                {
                    hasNext = await next.ConfigureAwait(false);
                }
                finally
                {
                    // 先停止等待通知并等它退出，再让消费方继续发布；事件接收方不被并发调用。
                    waitingScope.Cancel();
                    try
                    {
                        await notices.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // 通知循环只经取消退出；其余异常维持原传播路径。
                    }
                }
            }

            if (!hasNext) yield break;

            yield return stream.Current;
        }
    }

    /// <summary>
    ///     <para>在模型流推进挂起期间每十秒发布一次等待状态；令牌取消即退出，等待发布不经请求令牌中断回收。</para>
    ///     <para>
    ///         Publishes a ten-second waiting notice while the model stream move is pending; the loop exits on
    ///         cancellation, and the notice itself never aborts the pending move via the request token.
    ///     </para>
    /// </summary>
    private async Task PublishWaitingNoticesAsync(
        PeriodicTimer timer, ModelRequestObservation observation, CancellationToken cancellationToken)
    {
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var waiting = observation.Snapshot();
            ModelRequestDiagnosticLog.Event("model-request",
                                            $"phase=waiting request={waiting.RequestNumber} elapsedMs={waiting.ElapsedMilliseconds} " +
                                            $"streamPhase={waiting.Phase} firstStreamEventMs={waiting.FirstStreamEventMilliseconds}");
            // 展示取消不能中断当前 MoveNext 的回收；请求令牌仍传给模型流，等待通知用 None 发布。
            await PublishEventAsync(HostEventKind.ModelRequestWaiting, waiting, CancellationToken.None)
               .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     <para>拒绝缺失或矛盾的终止信息、截断响应及仅含推理的空回答，不启动该轮工具。</para>
    ///     <para>Rejects missing or conflicting termination, truncation and reasoning-only empty answers before tools start.</para>
    /// </summary>
    private static void ValidateModelCompletion(StreamAccumulator response, bool ended)
    {
        if (!ended || string.IsNullOrWhiteSpace(response.FinishReason))
            throw new
                InvalidDataException("Model response is incomplete: a stream boundary or finish reason is missing; no tools from this response were started.");

        var hasTools       = response.ToolCalls.Count > 0;
        var expectedReason = hasTools ? "tool_calls" : "stop";
        if (!string.Equals(response.FinishReason, expectedReason, StringComparison.OrdinalIgnoreCase))
            throw new
                InvalidDataException("Model response has an incomplete, unsupported or inconsistent finish reason; no tools from this response were started.");

        if (!hasTools && string.IsNullOrWhiteSpace(response.Content))
            throw new EmptyModelResponseException();
    }

    /// <summary>
    ///     <para>区分空回答与协议截断，使压缩继续保留 EmptySummary 的诊断契约。</para>
    ///     <para>Distinguishes empty output from protocol truncation so compaction retains its EmptySummary diagnostic.</para>
    /// </summary>
    private sealed class EmptyModelResponseException() : Exception(
                                                                   "Model response contained no usable answer or tool calls; reasoning and usage alone do not complete a turn.");
}
