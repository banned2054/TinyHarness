using TinyHarness.Cli.Commands;
using System.Runtime.CompilerServices;
using TinyHarness.Cli.Models;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Cli.Services;

/// <summary>
///     <para>离线验证空回答失败、请求展示和同日志续聊；只读取现有 smoke 夹具，不调用模型服务。</para>
///     <para>
///         Checks empty-response failure, progress display and journal continuation offline using the existing smoke
///         fixture.
///     </para>
/// </summary>
internal static class ModelResponseOfflineSmoke
{
    /// <summary>
    ///     <para>执行一次读取后模拟无效回答，恢复日志并验证缺失终止信息和后续成功回合。</para>
    ///     <para>
    ///         Reads once, simulates invalid output, restores the journal, and checks missing termination followed by
    ///         success.
    ///     </para>
    /// </summary>
    internal static async Task RunAsync(
        string workspace, string directory, SessionModelIdentity identity, CancellationToken cancellationToken)
    {
        var database = await SessionStoreOfflineSmoke.OpenAsync(directory, cancellationToken).ConfigureAwait(false);
        var options = new AgentOptions { Model = identity.ModelId, MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 };
        Require(options.Budget is { MaxWallClockSeconds: 0, MaxTotalTokens: 0 },
                "default optional run limits are enabled");
        using var       display      = new StringWriter();
        await using var console = new ConsoleHostEventSink(output : display);
        var sink = new ObservationSink(console);
        var             model        = new ResponseClient(false);
        var             tools        = new ToolRegistry([new ReadFileTool(new Workspace(workspace))]);
        const string    systemPrompt = "Offline response completion smoke";
        string          sessionId;
        using (var host = new ChatSessionHost(workspace, identity, options, model, tools, systemPrompt, events : sink,
                                              sessionWriterFactory : id => SessionStoreOfflineSmoke.CreateWriter(database, id)))
        {
            var result = (await host.SubmitTurnAsync("read sample", cancellationToken).ConfigureAwait(false)).Result!;
            // 空的 stop 回答按有界重试（最多 2 次）原样重发：1 次工具调用 + 1 次空响应 + 2 次重试共 4 次请求，
            // 已确认的工具不重放，最终仍以带重试计数的失败收尾。
            // An empty stop answer is retried as-is up to twice: one tool call, one empty response and two retries
            // make four requests, the confirmed tool is never replayed, and the run still fails with the retry count.
            Require(result is { Status: AgentStatus.Failed, ToolExecutions: 1 } && model.Requests == 4 &&
                    result.Error?.Contains("retries=2", StringComparison.Ordinal) == true,
                    "reasoning-only response did not fail after the single confirmed read with bounded retries");
            Require(result.ToolCalls?.Single().State == ToolCallExecutionState.ConfirmedResult &&
                    !host.InspectionPending && host.PersistenceWarning is null,
                    "confirmed tool or failure persistence changed");
            sessionId = host.Session.Id;
        }

        var snapshot = await SessionStoreOfflineSmoke.ReadAsync(directory, sessionId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Response smoke log missing.");
        var restored     = SessionResume.Restore(snapshot, workspace, identity, systemPrompt);
        var resumedModel = new ResponseClient(true);
        using (var writer = await SessionStoreOfflineSmoke.ResumeAsync(directory, sessionId, cancellationToken)
                                                    .ConfigureAwait(false))
        using (var host = new ChatSessionHost(restored.Session, restored.Context, options, resumedModel, tools,
                                              systemPrompt, events : sink, sessionWriter : writer))
        {
            var missing =
                (await host.SubmitTurnAsync("missing terminal", cancellationToken).ConfigureAwait(false)).Result!;
            Require(missing is { Status: AgentStatus.Failed, ToolExecutions: 0 } && resumedModel.Requests == 1,
                    "missing termination was accepted or retried");
            var completed = (await host.SubmitTurnAsync("continue", cancellationToken).ConfigureAwait(false)).Result!;
            Require(completed is { Status: AgentStatus.Completed, ToolExecutions: 0, FinalMessage: "continued" } &&
                    resumedModel.Requests == 2 && host.PersistenceWarning is null && !host.InspectionPending,
                    "new turn failed or replayed a tool");
        }

        var final = (await SessionStoreOfflineSmoke.ReadAsync(directory, sessionId, cancellationToken)
                                             .ConfigureAwait(false))!;
        Require(final.Turns.SelectMany(turn => turn.Runs).Select(run => run.Status)
                     .SequenceEqual(["Failed", "Failed", "Completed"]), "terminal facts did not round-trip");
        var rendered = display.ToString();
        Require(rendered.Contains("等待中... 0s", StringComparison.Ordinal)             &&
                rendered.Contains("思考中...", StringComparison.Ordinal)                &&
                !rendered.Contains("model request", StringComparison.Ordinal)        &&
                !rendered.Contains("usage:", StringComparison.Ordinal)               &&
                !rendered.Contains("cached input tokens=", StringComparison.Ordinal) &&
                !rendered.Contains("private reasoning", StringComparison.Ordinal),
                "request progress or reasoning privacy failed");
        var observations = sink.Finished;
        var persisted = await VerifyRequestsAsync(directory, sessionId, observations, cancellationToken)
                           .ConfigureAwait(false);
        Require(observations.Count == 6 &&
                observations.Skip(1).Take(3).All(observation => observation.FirstReasoningMilliseconds is not null) &&
                observations[4].FirstStreamEventMilliseconds is null &&
                persisted[4] is { InputTokens: null, OutputTokens: null, CachedInputTokens: null } &&
                persisted[5] is { InputTokens: 12, OutputTokens: 3, CachedInputTokens: 0 },
                "request timings or persisted token usage did not round-trip");

        using var contentDisplay = new StringWriter();
        await using var contentSink =
            new ConsoleHostEventSink(new Dictionary<string, string> { ["test"] = "smoke-secret" }, contentDisplay,
                                     ReasoningDisplayMode.Content);
        using (var host = new ChatSessionHost(workspace, identity, options, new ResponseClient(false, readable : true),
                                              tools, systemPrompt, events : contentSink))
        {
            var result =
                (await host.SubmitTurnAsync("show reasoning", cancellationToken).ConfigureAwait(false)).Result!;
            Require(result is { Status: AgentStatus.Completed, ToolExecutions: 0 },
                    "readable reasoning did not complete");
            var shown = contentDisplay.ToString();
            Require(shown.Contains("思考：", StringComparison.Ordinal)                  &&
                    shown.Contains("回答：", StringComparison.Ordinal)                  &&
                    shown.Contains("inspect smoke-secret", StringComparison.Ordinal) &&
                    !shown.Contains("opaque", StringComparison.Ordinal)              &&
                    shown.Split("inspect", StringSplitOptions.None).Length == 2,
                    "local reasoning preservation, deduplication or separation failed");
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var cancelledSink = new ObservationSink(new CancelReasoningSink(cancel));
        using (var host = new ChatSessionHost(workspace, identity, options, new ResponseClient(false, true), tools,
                                              systemPrompt, events : cancelledSink,
                                              sessionWriterFactory : id => SessionStoreOfflineSmoke.CreateWriter(database, id)))
        {
            var cancelled =
                (await host.SubmitTurnAsync("cancel reasoning", cancel.Token).ConfigureAwait(false)).Result!;
            Require(cancelled.Status == AgentStatus.Cancelled && host.PersistenceWarning is null,
                    "reasoning cancellation or persistence failed");
            sessionId = host.Session.Id;
        }

        await VerifyRequestsAsync(directory, sessionId, cancelledSink.Finished, cancellationToken).ConfigureAwait(false);
        Require(cancelledSink.Finished.Single() is
                {
                    Outcome                   : "cancelled",
                    FirstReasoningMilliseconds: not null,
                    FirstTextMilliseconds     : null,
                    ReasoningCharacters       : > 0
                },
                "cancelled request lost its observed phase");
    }

    /// <summary>
    ///     <para>按时间与请求序号对照结束事件核验 v3 请求结果与 token 用量。阶段时点只存在于事件中。</para>
    ///     <para>Checks stored outcomes and token usage in order against completion events. Phase timings are event-only.</para>
    /// </summary>
    private static async Task<List<(string Outcome, int? InputTokens, int? OutputTokens, int? CachedInputTokens)>>
        VerifyRequestsAsync(string directory, string id, List<ModelRequestProgress> events, CancellationToken token)
    {
        var database = await SessionStoreOfflineSmoke.OpenAsync(directory, token).ConfigureAwait(false);
        await using var connection = await database.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT outcome, raw_input_tokens, raw_output_tokens, raw_cached_input_tokens
            FROM model_request
            WHERE session_id = $id
            ORDER BY started_utc, request_id
            """;
        command.Parameters.AddWithValue("$id", id);
        var rows = new List<(string Outcome, int? InputTokens, int? OutputTokens, int? CachedInputTokens)>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            rows.Add((reader.GetString(0),
                      reader.IsDBNull(1) ? null : reader.GetInt32(1),
                      reader.IsDBNull(2) ? null : reader.GetInt32(2),
                      reader.IsDBNull(3) ? null : reader.GetInt32(3)));
        Require(rows.Count == events.Count, "v3 request count did not match completion events");
        for (var i = 0; i < rows.Count; i++)
            Require(rows[i] == (events[i].Outcome, events[i].InputTokens, events[i].OutputTokens,
                                events[i].CachedInputTokens),
                    "unexpected v3 request result");
        return rows;
    }

    private sealed class ObservationSink(IHostEventSink inner) : IHostEventSink
    {
        internal List<ModelRequestProgress> Finished { get; } = [];

        public ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken)
        {
            if (value is { Kind: HostEventKind.ModelRequestFinished, Payload: ModelRequestProgress progress })
                Finished.Add(progress);
            return inner.PublishAsync(value, cancellationToken);
        }
    }

    /// <summary>
    ///     <para>将断言失败转换为明确的 smoke 错误。</para>
    ///     <para>Converts a failed assertion into a contextual smoke error.</para>
    /// </summary>
    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException($"Response completion smoke: {detail}.");
    }

    private sealed class ResponseClient(bool resumed, bool wait = false, bool readable = false) : IChatCompletionClient
    {
        internal int Requests { get; private set; }

        /// <summary>
        ///     <para>
        ///         播放有界响应并核查恢复视图：仅允许空响应的既有界重试（最多 2 次），拒绝超出该上界的隐式重试与历史工具重放。
        ///     </para>
        ///     <para>
        ///         Plays bounded responses and checks the restored view: permits only the existing bounded empty-response
        ///         retries (at most two) and rejects implicit retries beyond that bound or tool replay.
        ///     </para>
        /// </summary>
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var index = Requests++;
            // 首轮：1 次工具调用 + 1 次空响应 + 2 次有界重试；恢复后：缺失终止信息不重试，随后 1 次成功回合。
            // First run: one tool call, one empty response and two bounded retries; resumed: a missing finish reason is
            // never retried, followed by one successful turn.
            Require(index < (resumed ? 2 : 4), "unexpected model retry beyond the bounded empty-response retries");
            if (readable)
            {
                yield return new ChatStreamEvent
                    { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "inspect smoke-" };
                yield return new ChatStreamEvent
                    { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "secret" };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ReasoningItem, ReasoningDelta = "inspect smoke-secret",
                    ReasoningProtectedData = "opaque"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "answer" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason          = "stop" };
                yield break;
            }

            if (wait)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };
                yield return new ChatStreamEvent
                    { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "private reasoning" };
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
                yield break;
            }

            if (resumed)
            {
                Require(request.Messages.Count(message => message.Role == ChatRole.Tool) == 1 &&
                        !request.Messages.Any(message => message.Reasoning is { Count: > 0 }),
                        "confirmed tool was lost or invalid reasoning entered the restored view");
                if (index == 1)
                    yield return new ChatStreamEvent
                        { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "continued" };
                yield return new ChatStreamEvent
                {
                    Kind              = ChatStreamEventKind.End, FinishReason = index == 0 ? null : "stop",
                    InputTokens       = index == 0 ? null : 12, OutputTokens = index == 0 ? null : 3,
                    CachedInputTokens = index == 0 ? null : 0
                };
            }
            else if (index == 0)
            {
                yield return new ChatStreamEvent
                {
                    Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "read-once",
                    ToolCallFunctionName = "read_file", ToolCallArgumentsDelta = """{"path":"sample.txt"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
            }
            else
            {
                yield return new ChatStreamEvent
                    { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "private reasoning" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
            }

            cancellationToken.ThrowIfCancellationRequested();
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }

    private sealed class CancelReasoningSink(CancellationTokenSource cancellation) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken)
        {
            if (value is
                {
                    Kind   : HostEventKind.ModelRequestActivity,
                    Payload: ModelRequestProgress { Phase: ModelRequestPhase.ReceivingReasoning }
                }) cancellation.Cancel();
            return ValueTask.CompletedTask;
        }
    }
}
