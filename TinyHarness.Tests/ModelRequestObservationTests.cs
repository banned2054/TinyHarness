using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed class ModelRequestObservationTests
{
    private static AgentOptions Options() => new()
    {
        Model                     = "offline",
        MaxAgentSteps             = 4,
        DefaultToolTimeoutSeconds = 30
    };

    /// <summary>
    ///     <para>首次阶段有序且仅发布一次；推理条目完整文本不重复计数，子计数不增加总预算。</para>
    ///     <para>
    ///         First-phase notices are ordered and unique; full reasoning items are not double-counted and subsets do not
    ///         inflate budgets.
    ///     </para>
    /// </summary>
    [TestCase(null)]
    [TestCase(0)]
    [TestCase(80)]
    public async Task TracksPhasesAndReportedTokenSubsets(int? cached)
    {
        var model = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "private-thought" },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ReasoningItem, ReasoningDelta = "private-thought",
                ReasoningProtectedData = "opaque", ReasoningItemId                         = "r1"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" },
            new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.End, FinishReason = "stop", InputTokens = 100, OutputTokens = 20,
                CachedInputTokens = cached, ReasoningTokens = 7
            }
        ]);
        var sink = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([]), Options(), null, null, events : sink);

        var result = await loop.RunAsync("sys", "go", default);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(result.Budget!.AccountedTokens, Is.EqualTo(120));
        var activities = sink.Events.Where(e => e.Kind == HostEventKind.ModelRequestActivity)
                             .Select(e => (ModelRequestProgress)e.Payload!).ToArray();
        Assert.That(activities.Select(p => p.Phase), Is.EqualTo([
            ModelRequestPhase.ReceivingResponse, ModelRequestPhase.ReceivingReasoning, ModelRequestPhase.ReceivingText
        ]));
        var final =
            (ModelRequestProgress)sink.Events.Single(e => e.Kind == HostEventKind.ModelRequestFinished).Payload!;
        Assert.That(final.FirstStreamEventMilliseconds, Is.Not.Null);
        Assert.That(final.FirstReasoningMilliseconds,
                    Is.GreaterThanOrEqualTo(final.FirstStreamEventMilliseconds!.Value));
        Assert.That(final.FirstTextMilliseconds, Is.GreaterThanOrEqualTo(final.FirstReasoningMilliseconds!.Value));
        Assert.That(final.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(final.LastStreamEventMilliseconds!.Value));
        Assert.That(final.ReasoningCharacters, Is.EqualTo("private-thought".Length));
        Assert.That(final.TextCharacters, Is.EqualTo(4));
        Assert.That(final.InputTokens, Is.EqualTo(100));
        Assert.That(final.CachedInputTokens, Is.EqualTo(cached));
        Assert.That(final.ReasoningTokens, Is.EqualTo(7));
        Assert.That(final.InputMessageCount, Is.EqualTo(2));
        Assert.That(final.EstimatedInputTokens, Is.GreaterThan(0));
        var usage = (ModelUsage)sink.Events.Single(e => e.Kind == HostEventKind.ModelUsage).Payload!;
        Assert.That(usage.CachedInputTokens, Is.EqualTo(cached));
        Assert.That(usage.ReasoningTokens, Is.EqualTo(7));
        Assert.That(sink.Events.Any(e => e.Payload is string text &&
                                         text.Contains("private-thought", StringComparison.Ordinal)),
                    Is.False);
    }

    /// <summary>
    ///     <para>合成 End 不产生首个响应时间，缺失缓存信息保持 null。</para>
    ///     <para>A synthetic End does not create a first-response time, and missing cache information stays null.</para>
    /// </summary>
    [Test]
    public async Task EmptySdkStreamDoesNotInventResponseTiming()
    {
        var model = new FakeChatClient();
        model.Enqueue([new ChatStreamEvent { Kind = ChatStreamEventKind.End }]);
        var sink   = new TestHostEventSink();
        var loop   = new AgentLoop(model, new ToolRegistry([]), Options(), null, null, events : sink);
        var result = await loop.RunAsync("sys", "go", default);
        var final =
            (ModelRequestProgress)sink.Events.Single(e => e.Kind == HostEventKind.ModelRequestFinished).Payload!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(final.Phase, Is.EqualTo(ModelRequestPhase.WaitingForResponse));
        Assert.That(final.FirstStreamEventMilliseconds, Is.Null);
        Assert.That(final.CachedInputTokens, Is.Null);
    }

    /// <summary>
    ///     <para>取消时将已接收推理的阶段及计数写入同一日志，诊断不包含推理原文。</para>
    ///     <para>
    ///         Cancellation persists received reasoning activity in the same journal without including reasoning text in
    ///         diagnostics.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CancelledReasoningIsPersistedAndOldAuditStillReads()
    {
        using var directory = new TestTempDir();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sink = new CancelReasoningSink(cancellation.Cancel);
        var identity = new SessionModelIdentity("offline", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        string id;
        using (var host = new ChatSessionHost(directory.Root, identity, Options(), new ReasoningWaitClient(),
                                              new ToolRegistry([]), "sys", events : sink,
                                              sessionWriterFactory : sessionId =>
                                                  new SessionStoreWriter(directory.Root, sessionId)))
        {
            var result = (await host.SubmitTurnAsync("go", cancellation.Token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(host.PersistenceWarning, Is.Null);
            id = host.Session.Id;
        }

        var observations = await ReadObservationsAsync(directory.Root, id);
        var persisted    = observations.Single();
        Assert.That(persisted.Outcome, Is.EqualTo("cancelled"));
        Assert.That(persisted.Phase, Is.EqualTo(ModelRequestPhase.ReceivingReasoning));
        Assert.That(persisted.ReasoningCharacters, Is.EqualTo("private-only".Length));
        Assert.That(persisted.FirstStreamEventMilliseconds, Is.Not.Null);
        Assert.That(persisted.FirstReasoningMilliseconds, Is.Not.Null);
        Assert.That(persisted.FirstTextMilliseconds, Is.Null);
        Assert.That(persisted.CachedInputTokens, Is.Null);
        var restored = (await SessionStoreReader.ReadAsync(directory.Root, id, default))!;
        Assert.That(SessionResume.Restore(restored, directory.Root, identity, "sys").Context.Messages.Count,
                    Is.EqualTo(2));
        var oldAudit = JsonSerializer.Deserialize("""{"runId":"old","kind":"model_usage","inputTokens":42}""",
                                                  PersistenceJsonContext.Default.AuditRecord)!;
        Assert.That(oldAudit.ModelRequest, Is.Null);
        Assert.That(JsonSerializer.Serialize(new TinyHarness.Core.Models.Persistence.AuditRecord { ModelRequest = persisted },
                                             PersistenceJsonContext.Default.AuditRecord),
                    Does.Not.Contain("private-only"));
    }

    /// <summary>
    ///     <para>诊断保存失败阻止新工具，已有模型失败原因仍保留并报告保存警告。</para>
    ///     <para>
    ///         A diagnostic write failure blocks new tools; an existing model failure remains intact with a persistence
    ///         warning.
    ///     </para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ObservationWriteFailureDoesNotStartToolsOrHideModelFailure(bool modelFails)
    {
        var model = new FakeChatClient();
        if (modelFails) model.ThrownError = new IOException("original transport failure");
        else model.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        var tool = new FakeTool("probe");
        var loop = new AgentLoop(model, new ToolRegistry([tool]), Options(), null, null,
                                 new FailingObservationRecorder());
        var result = await loop.RunAsync("sys", "go", default);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.PersistenceWarning, Does.Contain("observation write failure"));
        Assert.That(tool.ExecuteCount, Is.Zero);
        if (modelFails) Assert.That(result.Error, Does.Contain("original transport failure"));
    }

    /// <summary>
    ///     <para>摘要观测保存失败立即结束运行，不转入下一次普通请求。</para>
    ///     <para>A compaction observation write failure ends the run immediately instead of starting a regular request.</para>
    /// </summary>
    [Test]
    public async Task CompactionObservationWriteFailureStopsFurtherRequests()
    {
        var options = Options() with
        {
            Context = new ContextOptions
            {
                ContextWindowTokens = 5000, ReservedOutputTokens = 30, CompactionThresholdTokens = 600
            }
        };
        var context = new ConversationContext(options.Context);
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("original"));
        for (var index = 0; index < 5; index++)
        {
            context.Append(ChatMessage.Assistant("", [new ChatToolCall("old" + index, "probe", "{}")]));
            context.Append(ChatMessage.Tool("probe", "old" + index, new string('x', 1000)));
        }

        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("Continue the original task."));
        var loop = new AgentLoop(model, new ToolRegistry([]), options, null, null,
                                 new FailingObservationRecorder(), context : context);
        var result = await loop.RunTurnAsync("sys", "continue", default);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.PersistenceWarning, Does.Contain("observation write failure"));
        Assert.That(model.Requests, Is.EqualTo(1));
        Assert.That(model.RequestLog.Single().Tools, Is.Null);
    }

    /// <summary>
    ///     <para>
    ///         Chat Completions 与 Responses 协议流在工具调用参数到达期间尽早产出仅含函数名的
    ///         <see cref="ChatStreamEventKind.ToolCallActivity" />，不暴露未完成原始参数，也不重复拼装参数。
    ///     </para>
    ///     <para>
    ///         Both Chat Completions and Responses streams emit name-only
    ///         <see cref="ChatStreamEventKind.ToolCallActivity" /> early while tool arguments stream in, without
    ///         exposing raw incomplete arguments or double-accumulating arguments.
    ///     </para>
    /// </summary>
    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task StreamingToolCallEmitsEarlyToolCallActivityWithoutLeakingArgumentsOrDuplicatingPayload(
        ChatApiKind api)
    {
        var sse = api == ChatApiKind.ChatCompletions
            ? string.Concat(
                "data: {\"id\":\"cmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"准备写入。\"},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_w1\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"large\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"-test.txt\\\",\\\"content\\\":\\\"secret-body\\\"}\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-1\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n",
                "data: [DONE]\n\n")
            : string.Concat(
                "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n",
                "event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n",
                "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"large-test.txt\\\",\"}\n\n",
                "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"output_index\":0,\"delta\":\"\\\"content\\\":\\\"secret-body\\\"}\"}\n\n",
                "event: response.function_call_arguments.done\ndata: {\"type\":\"response.function_call_arguments.done\",\"item_id\":\"fc_1\",\"output_index\":0,\"arguments\":\"{\\\"path\\\":\\\"large-test.txt\\\",\\\"content\\\":\\\"secret-body\\\"}\"}\n\n",
                "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"large-test.txt\\\",\\\"content\\\":\\\"secret-body\\\"}\"}}\n\n",
                "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{\"id\":\"fc_1\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_w1\",\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"large-test.txt\\\",\\\"content\\\":\\\"secret-body\\\"}\"}]}}\n\n");

        using var replay = new ModelHttpReplay(sse);
        using var http   = new HttpClient(replay);
        using var client = MicrosoftAiChatClientMcpTests.CreateModel(http, api);

        var events      = new List<ChatStreamEvent>();
        var accumulator = new StreamAccumulator();
        await foreach (var evt in client.CompleteAsync(new ChatCompletionRequest
        {
            Model    = "m",
            Messages = [ChatMessage.User("write file")]
        }, CancellationToken.None))
        {
            events.Add(evt);
            accumulator.Append(evt);
        }

        accumulator.Finish();
        var firstActivityIndex = events.FindIndex(e => e.Kind == ChatStreamEventKind.ToolCallActivity);
        var firstDeltaIndex    = events.FindIndex(e => e.Kind == ChatStreamEventKind.ToolCallDelta);
        Assert.That(firstActivityIndex, Is.GreaterThanOrEqualTo(0), "流式参数期间必须尽早产出 ToolCallActivity。");
        Assert.That(firstDeltaIndex, Is.GreaterThan(firstActivityIndex),
                    "ToolCallActivity 必须早于完整 FunctionCallContent 转出的 ToolCallDelta 到达。");
        var activities = events.Where(e => e.Kind == ChatStreamEventKind.ToolCallActivity).ToArray();
        Assert.That(activities.All(e => e.ToolCallFunctionName == "write_file"), Is.True);
        Assert.That(activities.All(e => string.IsNullOrEmpty(e.ToolCallArgumentsDelta)), Is.True,
                    "ToolCallActivity 不得携带未完成的原始工具参数。");
        Assert.That(accumulator.ToolCalls, Has.Count.EqualTo(1));
        Assert.That(accumulator.ToolCalls[0].FunctionName, Is.EqualTo("write_file"));
        Assert.That(accumulator.ToolCalls[0].ArgumentsJson, Does.Contain("large-test.txt").And.Contain("secret-body"));
    }

    /// <summary>
    ///     <para>
    ///         模型请求观测在收到工具活动时报告 ReceivingTools 与工具名称，不因正文猜测工具，且不把实时展示字段写入审计日志。
    ///     </para>
    ///     <para>
    ///         Model-request observation reports ReceivingTools with the tool name on tool activity without guessing from
    ///         assistant text, and excludes live display-only fields from persisted audit JSON.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ReceivingToolsActivityCarriesToolNameWithoutPersistingToAuditOrGuessingFromText()
    {
        var model = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "马上调用 write_file 写入 500 行。" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallActivity, ToolCallFunctionName = "write_file" },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "call-1",
                ToolCallFunctionName   = "write_file",
                ToolCallArgumentsDelta = """{"path":"a.txt"}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        model.Enqueue(FakeChatClient.Text("done"));

        var sink = new TestHostEventSink();
        var tool = new FakeTool("write_file");
        var loop = new AgentLoop(model, new ToolRegistry([tool]), Options(), null, null, events : sink);
        var result = await loop.RunAsync("sys", "go", default);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));

        var firstRequestActivities = sink.Events
                                         .Where(e => e.Kind == HostEventKind.ModelRequestActivity)
                                         .Select(e => (ModelRequestProgress)e.Payload!)
                                         .Where(p => p.RequestNumber == 1)
                                         .ToArray();
        Assert.That(firstRequestActivities.Select(p => p.Phase), Is.EqualTo([
            ModelRequestPhase.ReceivingResponse, ModelRequestPhase.ReceivingText, ModelRequestPhase.ReceivingTools
        ]));
        var textPhase = firstRequestActivities[1];
        Assert.That(textPhase.ActiveToolName, Is.Null, "正文阶段不得猜测或填充工具名称。");
        var toolPhase = firstRequestActivities[2];
        Assert.That(toolPhase.ActiveToolName, Is.EqualTo("write_file"));
        Assert.That(toolPhase.PhaseStartedMilliseconds, Is.Not.Null);

        var serializedAudit = JsonSerializer.Serialize(
            new TinyHarness.Core.Models.Persistence.AuditRecord { ModelRequest = toolPhase },
            PersistenceJsonContext.Default.AuditRecord);
        Assert.That(serializedAudit, Does.Not.Contain("activeToolName").And.Not.Contain("phaseStartedMilliseconds"),
                    "实时展示字段不得改变持久化审计日志结构。");
    }

    /// <summary>
    ///     <para>
    ///         Chat Completions 与 Responses 协议中交错生成多个工具调用参数时，观测事件准确追踪各调用函数名、
    ///         不泄露原始参数，且完整拼装结果与顺序保持精确。
    ///     </para>
    ///     <para>
    ///         When multiple tool calls interleave in Chat Completions or Responses streams, observation events track
    ///         each declared tool name without leaking raw arguments while assembled calls remain exact.
    ///     </para>
    /// </summary>
    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task InterleavedToolCallsTrackActiveToolNameWithoutCorruptingArguments(ChatApiKind api)
    {
        var sse = api == ChatApiKind.ChatCompletions
            ? string.Concat(
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"type\":\"function\",\"function\":{\"name\":\"edit_file\",\"arguments\":\"\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"function\":{\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}}]},\"finish_reason\":null}]}\n\n",
                "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n",
                "data: [DONE]\n\n")
            : string.Concat(
                "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n",
                "event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n",
                "event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":\"\"}}\n\n",
                "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}\n\n",
                "event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}\n\n",
                "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"}}\n\n",
                "event: response.output_item.done\ndata: {\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}}\n\n",
                "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\"}\"},{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\"}\"}]}}\n\n");

        using var replay = new ModelHttpReplay(sse);
        using var http   = new HttpClient(replay);
        using var client = MicrosoftAiChatClientMcpTests.CreateModel(http, api);

        var events      = new List<ChatStreamEvent>();
        var accumulator = new StreamAccumulator();
        await foreach (var evt in client.CompleteAsync(new ChatCompletionRequest
        {
            Model    = "m",
            Messages = [ChatMessage.User("do two tools")]
        }, CancellationToken.None))
        {
            events.Add(evt);
            accumulator.Append(evt);
        }

        accumulator.Finish();
        var activities = events.Where(e => e.Kind == ChatStreamEventKind.ToolCallActivity).ToArray();
        Assert.That(activities.Select(e => e.ToolCallFunctionName),
                    Is.EqualTo(new[] { "write_file", "edit_file", "write_file", "edit_file" }));
        Assert.That(activities.All(e => string.IsNullOrEmpty(e.ToolCallArgumentsDelta)), Is.True);
        Assert.That(events.Count(e => e.Kind == ChatStreamEventKind.ToolCallDelta), Is.EqualTo(2));
        Assert.That(accumulator.ToolCalls.Select(c => (c.Id, c.FunctionName, c.ArgumentsJson)), Is.EqualTo(new[]
        {
            ("call_a", "write_file", """{"path":"a.txt"}"""),
            ("call_b", "edit_file", """{"path":"b.txt"}""")
        }));
    }

    /// <summary>
    ///     <para>
    ///         上下文压缩期间持续输出摘要正文时，观测按 1 秒节拍有界刷新活动时间且不泄露摘要或思考正文；
    ///         真正停止接收后等待通知准确反映静默时长，恢复接收后立即刷新。
    ///     </para>
    ///     <para>
    ///         During compaction streaming, observation publishes bounded 1 Hz activity refreshes without leaking summary
    ///         or reasoning text; a real stall surfaces accurate idle timing via waiting notices and recovers on resume.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CompactionSummaryTextPublishesBoundedPeriodicActivityAndTransitionsToWaitingOnStall()
    {
        var clock   = new ManualObservationClock();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Options() with
        {
            Context = new ContextOptions
            {
                ContextWindowTokens = 5000, ReservedOutputTokens = 30, CompactionThresholdTokens = 600
            }
        };
        var context = new ConversationContext(options.Context);
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("original task"));
        for (var index = 0; index < 5; index++)
        {
            context.Append(ChatMessage.Assistant("", [new ChatToolCall("old" + index, "probe", "{}")]));
            context.Append(ChatMessage.Tool("probe", "old" + index, new string('x', 1000)));
        }

        var sink  = new TestHostEventSink { IncludeReasoningText = true };
        var model = new CompactionTimedClient(clock, stalled, resume);
        var loop = new AgentLoop(model, new ToolRegistry([]), options, null, null, events : sink, context : context)
        {
            TimeProvider = clock
        };

        var running = loop.RunTurnAsync("sys", "continue", CancellationToken.None);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 模拟真实静默 14 秒（从 t=7s 推进到 t=21s），使 10s 周期计时器在 t=10s 与 t=20s 触发等待通知。
        clock.Advance(TimeSpan.FromSeconds(14));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Events.Count(e => e.Kind == HostEventKind.ModelRequestWaiting) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        resume.TrySetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(result.FinalMessage, Is.EqualTo("final reply"));

        // 压缩摘要的思考与正文绝不进入可见增量事件。
        Assert.That(sink.Events.Any(e => e.Kind == HostEventKind.AssistantReasoningDelta), Is.False);
        Assert.That(sink.Events.Where(e => e.Kind == HostEventKind.AssistantTextDelta)
                        .Select(e => (string)e.Payload!).ToArray(),
                    Is.EqualTo(new[] { "final reply" }));

        var summaryActivities = sink.Events
                                    .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                e.Payload is ModelRequestProgress { SummaryRequest: true, Phase: ModelRequestPhase.ReceivingText })
                                    .Select(e => (ModelRequestProgress)e.Payload!)
                                    .ToArray();
        // 13 段 500ms 增量（覆盖 6 秒）+ 恢复后 1 段，按 1 秒有界节拍应发布 8 次而非逐 token 14 次。
        Assert.That(summaryActivities.Length, Is.EqualTo(8));
        Assert.That(summaryActivities.Select(a => a.LastStreamEventMilliseconds).ToArray(),
                    Is.EqualTo(new long?[] { 1_000, 2_000, 3_000, 4_000, 5_000, 6_000, 7_000, 21_500 }));

        var waiting = sink.Events
                          .Where(e => e.Kind == HostEventKind.ModelRequestWaiting)
                          .Select(e => (ModelRequestProgress)e.Payload!)
                          .Last();
        Assert.That(waiting.SummaryRequest, Is.True);
        Assert.That(waiting.Phase, Is.EqualTo(ModelRequestPhase.ReceivingText));
        Assert.That(waiting.LastStreamEventMilliseconds, Is.EqualTo(7_000));
        Assert.That(waiting.ElapsedMilliseconds - waiting.LastStreamEventMilliseconds!.Value,
                    Is.GreaterThanOrEqualTo(10_000));
    }

    /// <summary>
    ///     <para>普通可见正文持续输出期间不重复发送多余的每秒 ModelRequestActivity，仍通过正文增量推进并准确记录末次事件时刻。</para>
    ///     <para>Normal visible text streaming does not emit redundant per-second ModelRequestActivity events while still recording accurate last-event timing.</para>
    /// </summary>
    [Test]
    public async Task NormalVisibleTextDoesNotEmitRedundantPeriodicActivities()
    {
        var clock = new ManualObservationClock();
        var model = new NormalTimedTextClient(clock);
        var sink  = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([]), Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var result = await loop.RunAsync("sys", "go", CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));

        var textActivities = sink.Events
                                 .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                             e.Payload is ModelRequestProgress { Phase: ModelRequestPhase.ReceivingText })
                                 .Select(e => (ModelRequestProgress)e.Payload!)
                                 .ToArray();
        Assert.That(textActivities, Has.Length.EqualTo(1));
        var finished = (ModelRequestProgress)sink.Events.Single(e => e.Kind == HostEventKind.ModelRequestFinished).Payload!;
        Assert.That(finished.LastStreamEventMilliseconds, Is.EqualTo(6_000));
    }

    /// <summary>
    ///     <para>
    ///         匿名工具参数升级命名、不同工具先后调用、同名工具独立连续调用以及工具阶段与正文阶段切换时，
    ///         观测严格区分阶段起点与当前调用起点，且不把实时展示字段写入审计日志。
    ///     </para>
    ///     <para>
    ///         Anonymous-then-named tool upgrades, sequential different tools, consecutive same-named tool calls and
    ///         phase switches separate phase start from current-call start while keeping display fields out of audit JSON.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SequentialDifferentAndSameNamedToolCallsTrackDistinctCallStartTimesAndPhaseTransitions()
    {
        var clock = new ManualObservationClock();
        var model = new SequentialToolTimedClient(clock);
        var sink  = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([new FakeTool("write_file"), new FakeTool("edit_file"), new FakeTool("read_file")]),
                                 Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var result = await loop.RunAsync("sys", "go", CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));

        var firstRequestActivities = sink.Events
                                         .Where(e => e.Kind == HostEventKind.ModelRequestActivity)
                                         .Select(e => (ModelRequestProgress)e.Payload!)
                                         .Where(p => p.RequestNumber == 1)
                                         .ToArray();

        // 1. t=4s 首次匿名工具活动；t=4.2s 同一槽位获得 write_file 名称（保持 4s 起点与计数 1）。
        var anon = firstRequestActivities.First(p => p.Phase == ModelRequestPhase.ReceivingTools && p.ActiveToolName is null);
        Assert.That(anon.PhaseStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(anon.ActiveToolStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(anon.ObservedToolCallCount, Is.EqualTo(1));
        Assert.That(anon.HasInterleavedToolCalls, Is.False);

        var namedFirst = firstRequestActivities.First(p => p.Phase == ModelRequestPhase.ReceivingTools && p.ActiveToolName == "write_file");
        Assert.That(namedFirst.ElapsedMilliseconds, Is.EqualTo(4_200));
        Assert.That(namedFirst.PhaseStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(namedFirst.ActiveToolStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(namedFirst.ObservedToolCallCount, Is.EqualTo(1));
        Assert.That(namedFirst.HasInterleavedToolCalls, Is.False);

        // 2. t=64s 切换到第二个工具 edit_file：阶段起点保持 4s，当前工具起点独立重置为 64s。
        var secondTool = firstRequestActivities.First(p => p.Phase == ModelRequestPhase.ReceivingTools && p.ObservedToolCallCount == 2);
        Assert.That(secondTool.ActiveToolName, Is.EqualTo("edit_file"));
        Assert.That(secondTool.PhaseStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(secondTool.ActiveToolStartedMilliseconds, Is.EqualTo(64_000));
        Assert.That(secondTool.HasInterleavedToolCalls, Is.False);

        // 3. t=94s 第二个同名 edit_file（不同 CallId / Index）：按调用身份识别为第 3 个调用，起点重置为 94s。
        var thirdSameNameTool = firstRequestActivities.First(p => p.Phase == ModelRequestPhase.ReceivingTools && p.ObservedToolCallCount == 3);
        Assert.That(thirdSameNameTool.ActiveToolName, Is.EqualTo("edit_file"));
        Assert.That(thirdSameNameTool.PhaseStartedMilliseconds, Is.EqualTo(4_000));
        Assert.That(thirdSameNameTool.ActiveToolStartedMilliseconds, Is.EqualTo(94_000));
        Assert.That(thirdSameNameTool.HasInterleavedToolCalls, Is.False);

        // 4. t=100s 切换回正文阶段清空工具字段，t=105s 再次进入工具参数阶段重新开启阶段与调用起点。
        var middleText = firstRequestActivities.Last(p => p.Phase == ModelRequestPhase.ReceivingText);
        Assert.That(middleText.PhaseStartedMilliseconds, Is.EqualTo(100_000));
        Assert.That(middleText.ActiveToolName, Is.Null);
        Assert.That(middleText.ActiveToolStartedMilliseconds, Is.Null);
        Assert.That(middleText.ObservedToolCallCount, Is.Zero);

        var resumedToolPhase = firstRequestActivities.Last(p => p.Phase == ModelRequestPhase.ReceivingTools);
        Assert.That(resumedToolPhase.ActiveToolName, Is.EqualTo("read_file"));
        Assert.That(resumedToolPhase.PhaseStartedMilliseconds, Is.EqualTo(105_000));
        Assert.That(resumedToolPhase.ActiveToolStartedMilliseconds, Is.EqualTo(105_000));
        Assert.That(resumedToolPhase.ObservedToolCallCount, Is.EqualTo(1));
        Assert.That(resumedToolPhase.HasInterleavedToolCalls, Is.False);

        // 审计持久化 JSON 绝不序列化新增实时展示字段。
        var serializedAudit = JsonSerializer.Serialize(
            new TinyHarness.Core.Models.Persistence.AuditRecord { ModelRequest = thirdSameNameTool },
            PersistenceJsonContext.Default.AuditRecord);
        Assert.That(serializedAudit, Does.Not.Contain("activeToolName")
                                         .And.Not.Contain("phaseStartedMilliseconds")
                                         .And.Not.Contain("activeToolStartedMilliseconds")

        Assert.That(ToolActivities(sink, "edit_file").Length, Is.EqualTo(baseline),
                    "遗留回调不得提前完成新等待并突破 1 秒限频补发。");
        Assert.That(clock.ArmCount, Is.EqualTo(3), "遗留回调应按剩余时间重新武装当前等待，而不是完成它。");
        Assert.That(clock.QueuedCallbackCount, Is.Zero);

        // 推进到新的合法截止时间（t=1.25s + 950ms）：新等待正确完成且只完成一次；补发发布后才放行下一分片。
        clock.Advance(TimeSpan.FromMilliseconds(950));
        Assert.That(clock.QueuedCallbackCount, Is.EqualTo(1), "到达截止时间后计时器应到期一次。");
        clock.DeliverOne();
        await WaitUntilAsync(() => ToolActivities(sink, "edit_file").Length > baseline);
        var flushed = ToolActivities(sink, "edit_file");
        Assert.That(flushed, Has.Length.EqualTo(baseline + 1), "新等待只在自己的截止时间补发一次。");
        Assert.That(flushed[^1].LastStreamEventMilliseconds, Is.EqualTo(1_250), "补发保留真实末次数据时间。");
        Assert.That(flushed[^1].ElapsedMilliseconds, Is.GreaterThanOrEqualTo(2_200), "补发不得早于 1 秒刷新窗口。");
        Assert.That(clock.QueuedCallbackCount, Is.Zero);

        // 第二轮：再次经历到期 → 取消 → 重新武装 → 交付遗留回调。
        releases[1].TrySetResult();
        await switches[2].Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.WaitForArmsAsync(4).WaitAsync(TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(clock.QueuedCallbackCount, Is.EqualTo(1));
        releases[2].TrySetResult();
        await switches[3].Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.WaitForArmsAsync(5).WaitAsync(TimeSpan.FromSeconds(10));
        var beforeStale = ToolActivities(sink, "edit_file").Length;
        clock.DeliverOne();
        await WaitUntilAsync(() => clock.ArmCount >= 6 || ToolActivities(sink, "edit_file").Length > beforeStale);
        Assert.That(ToolActivities(sink, "edit_file").Length, Is.EqualTo(beforeStale), "连续第二轮遗留回调同样不得提前补发。");
        Assert.That(clock.ArmCount, Is.EqualTo(6));
        clock.Advance(TimeSpan.FromMilliseconds(950));
        Assert.That(clock.QueuedCallbackCount, Is.EqualTo(1));
        clock.DeliverOne();
        await WaitUntilAsync(() => ToolActivities(sink, "edit_file").Length > beforeStale);
        var second = ToolActivities(sink, "edit_file");
        Assert.That(second, Has.Length.EqualTo(beforeStale + 1), "第二轮补发同样只完成一次。");
        Assert.That(second[^1].LastStreamEventMilliseconds, Is.EqualTo(3_350));
        Assert.That(second[^1].ElapsedMilliseconds, Is.GreaterThanOrEqualTo(4_300), "第二轮补发不得早于 1 秒刷新窗口。");

        // 请求结束：遗留回调不产生迟到活动，计时器全部释放。
        releases[3].TrySetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(clock.ActiveTimerCount, Is.Zero, "请求结束后不得残留后台计时器。");
        var countAtEnd = sink.Events.Count;
        clock.Advance(TimeSpan.FromSeconds(30));
        clock.DeliverAll();
        Assert.That(sink.Events.Count, Is.EqualTo(countAtEnd), "请求结束后遗留回调不得产生任何迟到事件。");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ModelRequestProgress[] ToolActivities(TestHostEventSink sink, string activeToolName) =>
        sink.Events.Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                               e.Payload is ModelRequestProgress { ActiveToolName: var name } && name == activeToolName)
                   .Select(e => (ModelRequestProgress)e.Payload!)
                   .ToArray();

    private static async Task<List<ModelRequestProgress>> ReadObservationsAsync(string directory, string id)
    {
        var observations = new List<ModelRequestProgress>();
        foreach (var line in
                 await File.ReadAllLinesAsync(Path.Combine(directory, id + SessionStoreWriter.LogFileSuffix)))
        {
            using var batch = JsonDocument.Parse(line);
            foreach (var record in batch.RootElement.GetProperty("records").EnumerateArray())
                if (record.GetProperty("kind").GetString() == "audit" &&
                    record.GetProperty("payload").Deserialize(PersistenceJsonContext.Default.AuditRecord)
                         ?.ModelRequest is { } progress)
                    observations.Add(progress);
        }

        return observations;
    }

    private sealed class ReasoningWaitClient : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "private-only" };
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class CancelReasoningSink(Action cancel) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken)
        {
            if (value is
                {
                    Kind   : HostEventKind.ModelRequestActivity,
                    Payload: ModelRequestProgress { Phase: ModelRequestPhase.ReceivingReasoning }
                }) cancel();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingObservationRecorder : IRunRecorder
    {
        public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPermissionAsync(
            ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordResultAsync(
            ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordModelUsageAsync(
            int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordModelRequestAsync(ModelRequestProgress progress, CancellationToken cancellationToken) =>
            throw new IOException("observation write failure");

        public Task CompleteAsync(
            AgentResult result, IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class CompactionTimedClient(
        ManualObservationClock clock, TaskCompletionSource stalled, TaskCompletionSource resume) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                clock.Advance(TimeSpan.FromMilliseconds(500));
                yield return new ChatStreamEvent
                {
                    Kind           = ChatStreamEventKind.ReasoningDelta,
                    ReasoningDelta = "hidden compaction reasoning"
                };

                // 连续 13 段 500ms 摘要增量（t = 1000ms .. 7000ms）。
                string[] parts =
                [
                    "Goal: keep going. ", "Modified: a.cs. ", "Decision: retain invariants. ",
                    "Detail 1. ", "Detail 2. ", "Detail 3. ", "Detail 4. ",
                    "Detail 5. ", "Detail 6. ", "Detail 7. ", "Detail 8. ",
                    "Detail 9. ", "Detail 10. "
                ];
                foreach (var part in parts)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(500));
                    yield return new ChatStreamEvent
                    {
                        Kind         = ChatStreamEventKind.ContentDelta,
                        ContentDelta = part
                    };
                }

                stalled.TrySetResult();
                await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                clock.Advance(TimeSpan.FromMilliseconds(500));
                yield return new ChatStreamEvent
                {
                    Kind         = ChatStreamEventKind.ContentDelta,
                    ContentDelta = "Continue pending work."
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "final reply" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class NormalTimedTextClient(ManualObservationClock clock) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var index = 1; index <= 5; index++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(1_200));
                yield return new ChatStreamEvent
                {
                    Kind         = ChatStreamEventKind.ContentDelta,
                    ContentDelta = $"chunk-{index} "
                };
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
            await Task.CompletedTask;
        }
    }

    private sealed class SequentialToolTimedClient(ManualObservationClock clock) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ == 0)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };

                // t=4s: 匿名工具参数活动（尚未声明函数名与 CallId）。
                clock.Advance(TimeSpan.FromSeconds(3));
                yield return new ChatStreamEvent
                {
                    Kind          = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex = 0
                };

                // t=4.2s: 同一槽位获得函数名与 CallId。
                clock.Advance(TimeSpan.FromMilliseconds(200));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-1",
                    ToolCallFunctionName = "write_file"
                };

                // t=64s: 第二个不同工具 edit_file 开始生成参数。
                clock.Advance(TimeSpan.FromMilliseconds(59_800));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 1,
                    ToolCallId           = "call-2",
                    ToolCallFunctionName = "edit_file"
                };

                // t=94s: 同名工具 edit_file 的独立第 3 个调用。
                clock.Advance(TimeSpan.FromSeconds(30));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 2,
                    ToolCallId           = "call-3",
                    ToolCallFunctionName = "edit_file"
                };

                // t=100s: 切换回正文阶段。
                clock.Advance(TimeSpan.FromSeconds(6));
                yield return new ChatStreamEvent
                {
                    Kind         = ChatStreamEventKind.ContentDelta,
                    ContentDelta = "中间说明"
                };

                // t=105s: 再次进入工具参数阶段。
                clock.Advance(TimeSpan.FromSeconds(5));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 3,
                    ToolCallId           = "call-4",
                    ToolCallFunctionName = "read_file"
                };

                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-1",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"a.txt"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 1,
                    ToolCallId             = "call-2",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"b.txt"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 2,
                    ToolCallId             = "call-3",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"c.txt"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 3,
                    ToolCallId             = "call-4",
                    ToolCallFunctionName   = "read_file",
                    ToolCallArgumentsDelta = """{"path":"d.txt"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "all done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
            await Task.CompletedTask;
        }
    }

    private sealed class PacedSdkClient(
        IChatCompletionClient inner, ManualObservationClock clock, int stallAfterToolActivities,
        TimeSpan step, TaskCompletionSource stalled, TaskCompletionSource resume) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var isFirst        = _calls++ == 0;
            var toolActivities = 0;
            var didStall       = false;
            await foreach (var evt in inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false))
            {
                if (isFirst && evt.Kind == ChatStreamEventKind.ToolCallActivity)
                {
                    clock.Advance(step);
                    toolActivities++;
                    yield return evt;
                    if (!didStall && toolActivities >= stallAfterToolActivities)
                    {
                        didStall = true;
                        stalled.TrySetResult();
                        await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                        clock.Advance(TimeSpan.FromMilliseconds(500));
                    }

                    continue;
                }

                yield return evt;
            }
        }
    }

    private sealed class ManualObservationClock : TimeProvider
    {
        private readonly Lock           _lock   = new();
        private readonly List<Entry>    _timers = [];
        private          DateTimeOffset _now    = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock) return _timers.Count;
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock) return _now;
        }

        public override long GetTimestamp()
        {
            lock (_lock) return _now.UtcTicks;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_lock)
            {
                var nextDue = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime;
                var entry   = new Entry(this, callback, state, nextDue, period);
                _timers.Add(entry);
                return entry;
            }
        }

        public void Advance(TimeSpan delta)
        {
            var target = GetUtcNow() + delta;
            while (true)
            {
                Entry? next;
                lock (_lock)
                {
                    next = _timers.Where(t => !t.Disposed && t.NextDue <= target)
                                  .OrderBy(t => t.NextDue)
                                  .FirstOrDefault();
                    if (next is null)
                    {
                        _now = target;
                        return;
                    }

                    _now         = next.NextDue;
                    next.NextDue = next.Period > TimeSpan.Zero && next.Period != Timeout.InfiniteTimeSpan
                        ? _now + next.Period
}
