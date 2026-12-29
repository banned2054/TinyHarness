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
using TinyHarness.Tests.SessionStorage.R6;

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
        using var directory = await V3TestSessionStore.CreateAsync();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sink = new CancelReasoningSink(cancellation.Cancel);
        var identity = new SessionModelIdentity("offline", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        string id;
        using (var host = new ChatSessionHost(directory.Root, identity, Options(), new ReasoningWaitClient(),
                                              new ToolRegistry([]), "sys", events : sink,
                                              sessionWriterFactory : sessionId =>
                                                  directory.CreateWriter(sessionId)))
        {
            var result = (await host.SubmitTurnAsync("go", cancellation.Token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(host.PersistenceWarning, Is.Null);
            id = host.Session.Id;
        }

        var observations = await ReadObservationsAsync(directory, id);
        var persisted    = observations.Single();
        Assert.That(persisted.Outcome, Is.EqualTo("cancelled"));
        Assert.That(persisted.Phase, Is.EqualTo(ModelRequestPhase.ReceivingReasoning));
        Assert.That(persisted.ReasoningCharacters, Is.EqualTo("private-only".Length));
        Assert.That(persisted.FirstStreamEventMilliseconds, Is.Not.Null);
        Assert.That(persisted.FirstReasoningMilliseconds, Is.Not.Null);
        Assert.That(persisted.FirstTextMilliseconds, Is.Null);
        Assert.That(persisted.CachedInputTokens, Is.Null);
        var restored = (await directory.ReadAsync(id, default))!;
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
                                         .And.Not.Contain("observedToolCallCount")
                                         .And.Not.Contain("hasInterleavedToolCalls"));
    }

    /// <summary>
    ///     <para>
    ///         Chat Completions 与 Responses 双协议下高频交错返回两个工具的参数片段时，观测事件按秒有界发布，
    ///         标记多工具交错聚合展示，持续流式不误报静默，真正停顿后准确上报静默，恢复后立即恢复活动，
    ///         且两个工具最终拼装参数完整无误。
    ///     </para>
    ///     <para>
    ///         Under high-frequency interleaved tool fragments in both Chat Completions and Responses, observations
    ///         publish at a bounded 1 Hz rate, flag interleaved multi-tool aggregation, avoid false silence while
    ///         streaming, detect real stalls, recover on resume, and assemble both calls intact.
    ///     </para>
    /// </summary>
    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task HighFrequencyInterleavedToolCallsBoundObservationEventsTrackSilenceAndAssembleCorrectly(
        ChatApiKind api)
    {
        var clock   = new ManualObservationClock();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // 构造真实 SDK SSE 交错流：200 段参数片段（write_file 与 edit_file 交替各 100 段）。
        var writeContent = new System.Text.StringBuilder();
        var editContent  = new System.Text.StringBuilder();
        var firstChunks  = new List<string>();
        if (api == ChatApiKind.ChatCompletions)
        {
            firstChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n");
            firstChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_a\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"a.txt\\\",\\\"content\\\":\\\"\"}}]},\"finish_reason\":null}]}\n\n");
            firstChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"id\":\"call_b\",\"type\":\"function\",\"function\":{\"name\":\"edit_file\",\"arguments\":\"{\\\"path\\\":\\\"b.txt\\\",\\\"content\\\":\\\"\"}}]},\"finish_reason\":null}]}\n\n");
            for (var index = 0; index < 100; index++)
            {
                var w = $"w{index}_";
                var e = $"e{index}_";
                writeContent.Append(w);
                editContent.Append(e);
                firstChunks.Add($"data: {{\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":0,\"function\":{{\"arguments\":\"{w}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
                firstChunks.Add($"data: {{\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":1,\"function\":{{\"arguments\":\"{e}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
            }
        }
        else
        {
            firstChunks.Add("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_hi\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
            firstChunks.Add("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":\"\"}}\n\n");
            firstChunks.Add("event: response.output_item.added\ndata: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":\"\"}}\n\n");
            firstChunks.Add("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"a.txt\\\",\\\"content\\\":\\\"\"}\n\n");
            firstChunks.Add("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"{\\\"path\\\":\\\"b.txt\\\",\\\"content\\\":\\\"\"}\n\n");
            for (var index = 0; index < 100; index++)
            {
                var w = $"w{index}_";
                var e = $"e{index}_";
                writeContent.Append(w);
                editContent.Append(e);
                firstChunks.Add($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"{w}\"}}\n\n");
                firstChunks.Add($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"{e}\"}}\n\n");
            }
        }

        var fullWriteArgs = $"{{\"path\":\"a.txt\",\"content\":\"{writeContent}tail\"}}";
        var fullEditArgs  = $"{{\"path\":\"b.txt\",\"content\":\"{editContent}tail\"}}";
        var tailChunks    = new List<string>();
        if (api == ChatApiKind.ChatCompletions)
        {
            tailChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"tail\\\"}\"}}]},\"finish_reason\":null}]}\n\n");
            tailChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":1,\"function\":{\"arguments\":\"tail\\\"}\"}}]},\"finish_reason\":null}]}\n\n");
            tailChunks.Add("data: {\"id\":\"cmpl-hi\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
            tailChunks.Add("data: [DONE]\n\n");
        }
        else
        {
            var escapedWrite = JsonSerializer.Serialize(fullWriteArgs);
            var escapedEdit  = JsonSerializer.Serialize(fullEditArgs);
            tailChunks.Add("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_a\",\"output_index\":0,\"delta\":\"tail\\\"}\"}\n\n");
            tailChunks.Add("event: response.function_call_arguments.delta\ndata: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_b\",\"output_index\":1,\"delta\":\"tail\\\"}\"}\n\n");
            tailChunks.Add($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":0,\"item\":{{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":{escapedWrite}}}}}\n\n");
            tailChunks.Add($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":1,\"item\":{{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":{escapedEdit}}}}}\n\n");
            tailChunks.Add($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_hi\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{{\"id\":\"fc_a\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_a\",\"name\":\"write_file\",\"arguments\":{escapedWrite}}},{{\"id\":\"fc_b\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_b\",\"name\":\"edit_file\",\"arguments\":{escapedEdit}}}]}}}}\n\n");
        }

        var secondSse = api == ChatApiKind.ChatCompletions
            ? "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"interleaved done\"},\"finish_reason\":null}]}\n\n" +
              "data: {\"id\":\"cmpl-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
              "data: [DONE]\n\n"
            : "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n" +
              "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_2\",\"output_index\":0,\"content_index\":0,\"delta\":\"interleaved done\"}\n\n" +
              "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_2\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n";

        using var replay = new ModelHttpReplay(string.Concat(firstChunks) + string.Concat(tailChunks), secondSse);
        using var http   = new HttpClient(replay);
        using var sdk    = MicrosoftAiChatClientMcpTests.CreateModel(http, api);
        var       timed  = new PacedSdkClient(sdk, clock, 200, TimeSpan.FromMilliseconds(30), stalled, resume);

        var writeTool = new FakeTool("write_file");
        var editTool  = new FakeTool("edit_file");
        var sink      = new TestHostEventSink();
        var loop      = new AgentLoop(timed, new ToolRegistry([writeTool, editTool]), Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var running = loop.RunAsync("sys", "go", CancellationToken.None);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 交错 200 段（约 6 秒）期间发布的 ReceivingTools 观测次数必须按秒有界（<= 8），绝非 200 次。
        var activitiesBeforeStall = sink.Events
                                        .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                    e.Payload is ModelRequestProgress { RequestNumber: 1, Phase: ModelRequestPhase.ReceivingTools })
                                        .Select(e => (ModelRequestProgress)e.Payload!)
                                        .ToArray();
        Assert.That(activitiesBeforeStall.Length, Is.InRange(5, 8),
                    "200 段高频交错参数在约 6 秒内必须按每秒上限有界发布。");
        var latestBeforeStall = activitiesBeforeStall[^1];
        Assert.That(latestBeforeStall.HasInterleavedToolCalls, Is.True);
        Assert.That(latestBeforeStall.ObservedToolCallCount, Is.EqualTo(2));
        Assert.That(latestBeforeStall.ActiveToolName, Is.Null, "交错多工具不得把累计耗时归属给单个工具名称。");
        Assert.That(latestBeforeStall.ActiveToolStartedMilliseconds, Is.Null);

        // 真正停顿 15 秒（从 t=6s 推进到 t=21s）-> 10s 周期计时器在 t=10s 与 t=20s 触发等待通知，准确反映静默。
        clock.Advance(TimeSpan.FromSeconds(15));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Events.Count(e => e.Kind == HostEventKind.ModelRequestWaiting) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        var waiting = (ModelRequestProgress)sink.Events.Last(e => e.Kind == HostEventKind.ModelRequestWaiting).Payload!;
        Assert.That(waiting.HasInterleavedToolCalls, Is.True);
        Assert.That(waiting.ElapsedMilliseconds - waiting.LastStreamEventMilliseconds!.Value,
                    Is.GreaterThanOrEqualTo(10_000));

        // 恢复接收并完成本轮。
        resume.TrySetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(result.FinalMessage, Is.EqualTo("interleaved done"));

        // 恢复后立即发布新活动并更新末次事件时间；两个工具均按精确拼装的参数执行。
        var activitiesAll = sink.Events
                                .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                            e.Payload is ModelRequestProgress { RequestNumber: 1, Phase: ModelRequestPhase.ReceivingTools })
                                .Select(e => (ModelRequestProgress)e.Payload!)
                                .ToArray();
        Assert.That(activitiesAll.Length, Is.GreaterThan(activitiesBeforeStall.Length));
        Assert.That(activitiesAll[^1].LastStreamEventMilliseconds,
                    Is.GreaterThan(waiting.LastStreamEventMilliseconds!.Value));

        Assert.That(writeTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(editTool.ExecuteCount, Is.EqualTo(1));
        var startedTools = sink.Events
                               .Where(e => e.Kind == HostEventKind.ToolStarted)
                               .Select(e => (ToolPreparation)e.Payload!)
                               .ToArray();
        Assert.That(startedTools.Select(t => (t.ToolName, t.Arguments.ToJsonString())).ToArray(), Is.EqualTo(new[]
        {
            ("write_file", fullWriteArgs),
            ("edit_file", fullEditArgs)
        }));
    }

    /// <summary>
    ///     <para>
    ///         正好 16 个独立工具调用保持精确追踪；Responses 协议中前面存在思考和正文导致工具
    ///         <c>output_index</c> 非零起始时，最终 <see cref="ChatStreamEventKind.ToolCallDelta" /> 不得造成重复计数或误溢出。
    ///     </para>
    ///     <para>
    ///         Exactly 16 distinct tool calls stay accurately tracked; when Responses precedes tools with reasoning and
    ///         text so tool output indexes do not start at zero, final ToolCallDelta events never double-count or falsely
    ///         overflow.
    ///     </para>
    /// </summary>
    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task ExactSixteenDistinctToolCallsStayTrackedAccuratelyWithoutDoubleCounting(ChatApiKind api)
    {
        var clock = new ManualObservationClock();
        var sse   = new System.Text.StringBuilder();
        if (api == ChatApiKind.ChatCompletions)
        {
            sse.Append("data: {\"id\":\"cmpl-16\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"\"},\"finish_reason\":null}]}\n\n");
            for (var index = 0; index < 16; index++)
                sse.Append($"data: {{\"id\":\"cmpl-16\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{{\"index\":0,\"delta\":{{\"tool_calls\":[{{\"index\":{index},\"id\":\"call_{index}\",\"type\":\"function\",\"function\":{{\"name\":\"probe\",\"arguments\":\"{{\\\"n\\\":{index}}}\"}}}}]}},\"finish_reason\":null}}]}}\n\n");
            sse.Append("data: {\"id\":\"cmpl-16\",\"object\":\"chat.completion.chunk\",\"created\":1700000000,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
            sse.Append("data: [DONE]\n\n");
        }
        else
        {
            // output_index 0 为 reasoning，output_index 1 为 message，16 个工具从 output_index 2..17 开始。
            sse.Append("event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_16\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n");
            sse.Append("event: response.reasoning_summary_text.delta\ndata: {\"type\":\"response.reasoning_summary_text.delta\",\"item_id\":\"rs_0\",\"output_index\":0,\"summary_index\":0,\"delta\":\"plan\"}\n\n");
            sse.Append("event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_1\",\"output_index\":1,\"content_index\":0,\"delta\":\"calling 16 tools\"}\n\n");
            var outputItems = new List<string>();
            for (var index = 0; index < 16; index++)
            {
                var outIdx      = index + 2;
                var args        = $"{{\"n\":{index}}}";
                var escapedArgs = JsonSerializer.Serialize(args);
                sse.Append($"event: response.output_item.added\ndata: {{\"type\":\"response.output_item.added\",\"output_index\":{outIdx},\"item\":{{\"id\":\"fc_{index}\",\"type\":\"function_call\",\"status\":\"in_progress\",\"call_id\":\"call_{index}\",\"name\":\"probe\",\"arguments\":\"\"}}}}\n\n");
                sse.Append($"event: response.function_call_arguments.delta\ndata: {{\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_{index}\",\"output_index\":{outIdx},\"delta\":{escapedArgs}}}\n\n");
                sse.Append($"event: response.output_item.done\ndata: {{\"type\":\"response.output_item.done\",\"output_index\":{outIdx},\"item\":{{\"id\":\"fc_{index}\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_{index}\",\"name\":\"probe\",\"arguments\":{escapedArgs}}}}}\n\n");
                outputItems.Add($"{{\"id\":\"fc_{index}\",\"type\":\"function_call\",\"status\":\"completed\",\"call_id\":\"call_{index}\",\"name\":\"probe\",\"arguments\":{escapedArgs}}}");
            }
            sse.Append($"event: response.completed\ndata: {{\"type\":\"response.completed\",\"response\":{{\"id\":\"resp_16\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[{string.Join(',', outputItems)}] }}}}\n\n");
        }

        var secondSse = api == ChatApiKind.ChatCompletions
            ? "data: {\"id\":\"cmpl-16-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"done 16\"},\"finish_reason\":null}]}\n\n" +
              "data: {\"id\":\"cmpl-16-2\",\"object\":\"chat.completion.chunk\",\"created\":1700000001,\"model\":\"m\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
              "data: [DONE]\n\n"
            : "event: response.created\ndata: {\"type\":\"response.created\",\"response\":{\"id\":\"resp_16_2\",\"object\":\"response\",\"status\":\"in_progress\",\"model\":\"m\",\"output\":[]}}\n\n" +
              "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg_2\",\"output_index\":0,\"content_index\":0,\"delta\":\"done 16\"}\n\n" +
              "event: response.completed\ndata: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_16_2\",\"object\":\"response\",\"status\":\"completed\",\"model\":\"m\",\"output\":[]}}\n\n";

        using var replay = new ModelHttpReplay(sse.ToString(), secondSse);
        using var http   = new HttpClient(replay);
        using var sdk    = MicrosoftAiChatClientMcpTests.CreateModel(http, api);
        var       timed  = new AdvancingEventClient(sdk, clock, TimeSpan.FromMilliseconds(100));
        var       tool   = new FakeTool("probe");
        var       sink   = new TestHostEventSink();
        var       loop   = new AgentLoop(timed, new ToolRegistry([tool]), Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var result = await loop.RunAsync("sys", "go", CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(16));

        var firstRequestFinished = sink.Events
                                       .Where(e => e.Kind == HostEventKind.ModelRequestFinished)
                                       .Select(e => (ModelRequestProgress)e.Payload!)
                                       .First();
        Assert.That(firstRequestFinished.ObservedToolCallCount, Is.EqualTo(16),
                    "16 个独立调用完成后计数必须严格等于 16，不得因 ToolCallDelta 重复计数。");
        Assert.That(firstRequestFinished.ToolCallTrackingOverflowed, Is.False,
                    "正好 16 个独立调用尚未超过上限，不得错误进入溢出降级态。");
    }

    /// <summary>
    ///     <para>
    ///         超过 16 个工具调用后，第 17 个调用持续返回大量参数片段、多调用交错、回到已追踪调用以及静默等待
    ///         恢复时，观测计数不得随参数片段线性增长；切换正文再重新进入工具阶段后准确复位，最终完整
    ///         <see cref="ChatStreamEventKind.ToolCallDelta" /> 的参数、ID 和数量保持精确。
    ///     </para>
    ///     <para>
    ///         Beyond 16 tool calls, streaming many fragments for the 17th call, interleaving further calls, revisiting
    ///         tracked calls, and stalling/resuming must not inflate the observed count linearly with fragments; phase
    ///         reset restores exact tracking and final assembled tool calls remain intact.
    ///     </para>
    /// </summary>
    [Test]
    public async Task OverflowBeyondSixteenToolCallsDoesNotInflateObservedCountAndResetsOnNewToolPhase()
    {
        var clock   = new ManualObservationClock();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model   = new OverflowToolCallsClient(clock, stalled, resume);
        var tool    = new FakeTool("probe");
        var sink    = new TestHostEventSink();
        var loop    = new AgentLoop(model, new ToolRegistry([tool]), Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var running = loop.RunAsync("sys", "go", CancellationToken.None);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 停顿前已发送 16 个调用 + 第 17 个调用的 100 个参数片段 + 第 18/19 交错 + 重访第 1 个调用。
        var overflowActivities = sink.Events
                                     .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                 e.Payload is ModelRequestProgress { RequestNumber: 1, Phase: ModelRequestPhase.ReceivingTools })
                                     .Select(e => (ModelRequestProgress)e.Payload!)
                                     .ToArray();
        Assert.That(overflowActivities, Is.Not.Empty);
        Assert.That(overflowActivities.Max(a => a.ObservedToolCallCount), Is.EqualTo(16),
                    "超过 16 个工具追踪上限后，后续参数片段绝不得把 ObservedToolCallCount 推高为虚假计数。");
        Assert.That(overflowActivities[^1].ToolCallTrackingOverflowed, Is.True,
                    "超过 16 个工具调用后必须明确标记溢出降级状态。");
        Assert.That(overflowActivities[^1].HasInterleavedToolCalls, Is.True);
        Assert.That(overflowActivities[^1].ActiveToolName, Is.Null);
        Assert.That(overflowActivities[^1].ActiveToolStartedMilliseconds, Is.Null);

        // 超过上限后的静默等待（推进 12 秒，触发 10s 等待通知）。
        clock.Advance(TimeSpan.FromSeconds(12));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!sink.Events.Any(e => e.Kind == HostEventKind.ModelRequestWaiting) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        var waiting = (ModelRequestProgress)sink.Events.Last(e => e.Kind == HostEventKind.ModelRequestWaiting).Payload!;
        Assert.That(waiting.ObservedToolCallCount, Is.EqualTo(16));
        Assert.That(waiting.ToolCallTrackingOverflowed, Is.True);
        Assert.That(waiting.HasInterleavedToolCalls, Is.True);
        Assert.That(waiting.ElapsedMilliseconds - waiting.LastStreamEventMilliseconds!.Value, Is.GreaterThanOrEqualTo(10_000));

        // 审计持久化 JSON 绝不序列化溢出降级展示标志。
        var serializedAudit = JsonSerializer.Serialize(
            new TinyHarness.Core.Models.Persistence.AuditRecord { ModelRequest = waiting },
            PersistenceJsonContext.Default.AuditRecord);
        Assert.That(serializedAudit, Does.Not.Contain("toolCallTrackingOverflowed"));

        // 恢复：先切到正文阶段，再进入新工具阶段，最后产出全部 19 个完整 ToolCallDelta。
        resume.TrySetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(19), "实际工具调用数量与执行不得受观测追踪上限影响。");

        var startedCalls = sink.Events
                               .Where(e => e.Kind == HostEventKind.ToolStarted)
                               .Select(e => (ToolPreparation)e.Payload!)
                               .ToArray();
        Assert.That(startedCalls, Has.Length.EqualTo(19));
        Assert.That(startedCalls.Select(c => c.CallId).ToArray(),
                    Is.EqualTo(Enumerable.Range(1, 19).Select(i => $"call-{i}").ToArray()));
        Assert.That(startedCalls[16].Arguments.ToJsonString(), Does.Contain("\"call\":17"));

        // 切到正文后新工具阶段重新从 1 开始精确计数。
        var allFirstReqActivities = sink.Events
                                        .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                    e.Payload is ModelRequestProgress { RequestNumber: 1 })
                                        .Select(e => (ModelRequestProgress)e.Payload!)
                                        .ToArray();
        var textIndex = Array.FindLastIndex(allFirstReqActivities, a => a.Phase == ModelRequestPhase.ReceivingText);
        Assert.That(textIndex, Is.GreaterThan(0));
        var afterTextTool = allFirstReqActivities.Skip(textIndex + 1)
                                                 .First(a => a.Phase == ModelRequestPhase.ReceivingTools);
        Assert.That(afterTextTool.ObservedToolCallCount, Is.EqualTo(1));
        Assert.That(afterTextTool.ToolCallTrackingOverflowed, Is.False);
        Assert.That(afterTextTool.HasInterleavedToolCalls, Is.False);
        Assert.That(afterTextTool.ActiveToolName, Is.EqualTo("probe"));
    }

    /// <summary>
    ///     <para>
    ///         工具切换因限频被合并且此后不再有任何流事件时，必须在 1 秒刷新周期内自动补发最新工具状态，
    ///         并保留最后一次真实收到数据的时刻（不伪装补发时刻为新数据到达时刻），不产生多余循环补发。
    ///     </para>
    ///     <para>
    ///         When a tool switch is throttled and no further stream events arrive, the merged latest tool state must
    ///         flush within the 1-second refresh interval while preserving the last real data timestamp and without
    ///         looping redundant flushes.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ThrottledToolSwitchFlushesWithinOneSecondPreservingRealLastDataTimeAndStoppingCleanly()
    {
        var clock    = new ManualObservationClock();
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model    = new ToolSwitchThenSilentClient(clock, switched, release);
        var sink     = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([new FakeTool("write_file"), new FakeTool("edit_file")]),
                                 Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var running = loop.RunAsync("sys", "go", CancellationToken.None);
        await switched.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // t=0.2s 刚切到 edit_file 被限频，尚未收到 edit_file 的活动事件。
        var initialToolActivities = sink.Events
                                        .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                    e.Payload is ModelRequestProgress { Phase: ModelRequestPhase.ReceivingTools })
                                        .Select(e => (ModelRequestProgress)e.Payload!)
                                        .ToArray();
        Assert.That(initialToolActivities, Has.Length.EqualTo(1));
        Assert.That(initialToolActivities[0].ActiveToolName, Is.EqualTo("write_file"));

        // 不再发送任何流事件，推进时钟 1 秒（t=0.2s -> t=1.2s）：必须自动补发 edit_file！
        clock.Advance(TimeSpan.FromSeconds(1));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (sink.Events.Count(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                      e.Payload is ModelRequestProgress { ActiveToolName: "edit_file" }) == 0 &&
               DateTime.UtcNow < deadline)
            await Task.Delay(10);

        var flushed = sink.Events
                          .Where(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                      e.Payload is ModelRequestProgress { Phase: ModelRequestPhase.ReceivingTools })
                          .Select(e => (ModelRequestProgress)e.Payload!)
                          .ToArray();
        Assert.That(flushed, Has.Length.EqualTo(2), "被限频的工具切换必须在 1 秒内补发一次最新状态。");
        Assert.That(flushed[1].ActiveToolName, Is.EqualTo("edit_file"));
        Assert.That(flushed[1].ObservedToolCallCount, Is.EqualTo(2));
        Assert.That(flushed[1].ActiveToolStartedMilliseconds, Is.EqualTo(200));
        Assert.That(flushed[1].LastStreamEventMilliseconds, Is.EqualTo(200),
                    "延迟补发必须保留最后一次真实收到模型数据的时刻（200ms），绝不得伪装成补发时刻。");
        Assert.That(flushed[1].ElapsedMilliseconds, Is.GreaterThanOrEqualTo(1_000));

        // 再静默推进 5 秒（t=1.2s -> t=6.2s）：没有新数据时不得循环产生多余 ModelRequestActivity。
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(20);
        var activitiesAfterSilence = sink.Events
                                         .Count(e => e.Kind == HostEventKind.ModelRequestActivity &&
                                                     e.Payload is ModelRequestProgress { Phase: ModelRequestPhase.ReceivingTools });
        Assert.That(activitiesAfterSilence, Is.EqualTo(2), "补发完成后无新数据时不得继续每秒重复发布活动事件。");

        // 继续推进到 t=11.2s：原有 10s ModelRequestWaiting 仍正常触发并准确反映静默。
        clock.Advance(TimeSpan.FromSeconds(5));
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (!sink.Events.Any(e => e.Kind == HostEventKind.ModelRequestWaiting) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        var waiting = (ModelRequestProgress)sink.Events.Last(e => e.Kind == HostEventKind.ModelRequestWaiting).Payload!;
        Assert.That(waiting.ActiveToolName, Is.EqualTo("edit_file"));
        Assert.That(waiting.LastStreamEventMilliseconds, Is.EqualTo(200));
        Assert.That(waiting.ElapsedMilliseconds - waiting.LastStreamEventMilliseconds!.Value, Is.GreaterThanOrEqualTo(9_000));

        release.TrySetResult();
        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(clock.ActiveTimerCount, Is.Zero, "请求结束后不得残留后台计时器。");
    }

    /// <summary>
    ///     <para>
    ///         工具切换进入等待补发期间立刻取消或结束请求、以及随后进入下一请求时，不得发生迟到补发，
    ///         也不得污染下一请求的状态或泄漏计时器资源。
    ///     </para>
    ///     <para>
    ///         Cancelling or finishing a request while a deferred activity flush is pending must not emit any late
    ///         flush, must not pollute the next request, and must release all timer resources cleanly.
    ///     </para>
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task PendingDeferredFlushIsCancelledCleanlyOnImmediateEndOrCancelWithoutLeakingTimers(bool cancel)
    {
        var clock    = new ManualObservationClock();
        var switched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release  = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model    = new ToolSwitchThenSilentClient(clock, switched, release);
        var sink     = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([new FakeTool("write_file"), new FakeTool("edit_file")]),
                                 Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        using var cts     = new CancellationTokenSource();
        var       running = loop.RunAsync("sys", "go", cts.Token);
        await switched.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 仅推进 300ms（未满 1s 补发窗口）即取消或立即结束请求。
        clock.Advance(TimeSpan.FromMilliseconds(300));
        if (cancel) cts.Cancel();
        else release.TrySetResult();

        var result = await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(result.Status, Is.EqualTo(cancel ? AgentStatus.Cancelled : AgentStatus.Completed));
        Assert.That(clock.ActiveTimerCount, Is.Zero, "请求结束或取消后所有计时器必须已释放。");

        // 推进时钟验证无迟到补发事件。
        var countAtEnd = sink.Events.Count;
        clock.Advance(TimeSpan.FromSeconds(5));
        await Task.Delay(20);
        Assert.That(sink.Events.Count, Is.EqualTo(countAtEnd), "请求结束后绝不得出现迟到补发。");

        var req1Events = sink.Events
                             .Where(e => e.Payload is ModelRequestProgress { RequestNumber: 1 })
                             .ToArray();
        var finishedIdx = Array.FindIndex(req1Events, e => e.Kind == HostEventKind.ModelRequestFinished);
        Assert.That(finishedIdx, Is.GreaterThanOrEqualTo(0));
        Assert.That(req1Events.Skip(finishedIdx + 1), Is.Empty,
                    "ModelRequestFinished 之后不得再有任何同序号补发事件。");
    }

    /// <summary>
    ///     <para>
    ///         可复用单次计时器的遗留回调竞争：第一次等待的计时器已到期但回调尚未执行时，流产生新分片使该等待被
    ///         取消，同一计时器随后为新的补发等待重新武装；此时才执行的第一轮遗留回调不得提前完成新等待、突破 1 秒
    ///         限频。连续两轮“到期 → 取消 → 重新武装 → 交付遗留回调”后，新等待仍只在自己的合法截止时间完成一次；
    ///         请求结束后遗留回调不产生任何迟到活动，不死锁、不泄漏计时器。
    ///     </para>
    ///     <para>
    ///         Stale-callback race on the reusable single-shot timer: when the first wait's timer has expired but its
    ///         callback has not run yet, a new stream fragment cancels that wait and the same timer is re-armed for a new
    ///         deferred flush; the first round's leftover callback, only now executed, must not complete the new wait early
    ///         or break the 1-second throttle. After two consecutive expire-cancel-rearm-deliver rounds the new wait still
    ///         completes exactly once at its own deadline; after the request ends leftover callbacks emit no late activity,
    ///         with no deadlock or timer leak.
    ///     </para>
    /// </summary>
    [Test]
    public async Task StaleTimerCallbackAfterCancelAndRearmDoesNotCompleteTheNewWaitEarlyOrLeakTimers()
    {
        var clock    = new DeferredCallbackClock();
        var switches = Enumerable.Range(0, 4).Select(_ => Signal()).ToArray();
        var releases = Enumerable.Range(0, 4).Select(_ => Signal()).ToArray();
        var model    = new StaleCallbackRaceClient(clock, switches, releases);
        var sink     = new TestHostEventSink();
        var loop = new AgentLoop(model, new ToolRegistry([new FakeTool("write_file"), new FakeTool("edit_file")]),
                                 Options(), null, null, events : sink)
        {
            TimeProvider = clock
        };

        var running = loop.RunAsync("sys", "go", CancellationToken.None);

        // 第一轮：t=0 发布 write_file，t=0.2s 切到 edit_file 被限频，等待补发（800ms 后到期）。
        await switches[0].Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.WaitForArmsAsync(1).WaitAsync(TimeSpan.FromSeconds(10));
        // 计时器到期：回调进入待执行队列，尚未执行。
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.That(clock.QueuedCallbackCount, Is.EqualTo(1), "到期回调应已进入待执行队列。");

        // 流产生新分片：第一次等待被取消，计时器被解除；随后的分片再次被限频并重新武装。
        releases[0].TrySetResult();
        await switches[1].Task.WaitAsync(TimeSpan.FromSeconds(10));
        await clock.WaitForArmsAsync(2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(clock.QueuedCallbackCount, Is.EqualTo(1), "新等待武装后遗留回调仍待执行。");

        // t=1.2s 的参数分片距上次发布已满 1 秒而立即发布是合法的；以交付遗留回调前的数量为基线。
        var baseline = ToolActivities(sink, "edit_file").Length;
        Assert.That(baseline, Is.EqualTo(1), "仅 t=1.2s 距上次发布满 1 秒的分片应已立即发布。");
        Assert.That(ToolActivities(sink, "edit_file")[0].LastStreamEventMilliseconds, Is.EqualTo(1_200));

        // 人工交付第一轮遗留回调（仍在 t=1.25s）：循环要么按剩余时间重新武装（正确），要么提前补发（缺陷）；
        // 等待其中一种可观察结果出现后再断言，不依赖 continuation 是否内联执行。
        clock.DeliverOne();
        await WaitUntilAsync(() => clock.ArmCount >= 3 || ToolActivities(sink, "edit_file").Length > baseline);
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

    private static async Task<List<ModelRequestProgress>> ReadObservationsAsync(V3TestSessionStore directory, string id)
    {
        var observations = new List<ModelRequestProgress>();
        await using var connection = await directory.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload_json FROM session_control_event
            WHERE session_id = $id AND event_kind = 'audit'
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            if (JsonSerializer.Deserialize(reader.GetString(0), PersistenceJsonContext.Default.AuditRecord)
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
                        : DateTimeOffset.MaxValue;
                }

                next.Callback(next.State);
            }
        }

        private void Remove(Entry entry)
        {
            lock (_lock)
            {
                entry.Disposed = true;
                _timers.Remove(entry);
            }
        }

        private sealed class Entry(
            ManualObservationClock owner, TimerCallback callback, object? state, DateTimeOffset nextDue,
            TimeSpan period) : ITimer
        {
            public TimerCallback  Callback { get; } = callback;
            public object?        State    { get; } = state;
            public TimeSpan       Period   { get; set; } = period;
            public DateTimeOffset NextDue  { get; set; } = nextDue;
            public bool           Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed) return false;
                    Period  = period;
                    NextDue = dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : owner._now + dueTime;
                    return true;
                }
            }

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         可分别控制时间推进、计时器到期、回调入队与回调实际执行的手工时钟：到期只把回调排入待执行队列，
    ///         由测试决定何时交付，从而确定性复现“解除并重新武装之后遗留回调才执行”的时序；同时记录计时器武装次数。
    ///     </para>
    ///     <para>
    ///         A manual clock with separate control over time advance, timer expiry, callback queueing and callback
    ///         execution: expiry only enqueues the callback and the test decides when to deliver it, reproducing the
    ///         "leftover callback runs after disarm and re-arm" ordering deterministically; it also counts timer armings.
    ///     </para>
    /// </summary>
    private sealed class DeferredCallbackClock : TimeProvider
    {
        private readonly Lock           _lock       = new();
        private readonly List<Entry>    _timers     = [];
        private readonly Queue<Action>  _queued     = new();
        private readonly List<(int Count, TaskCompletionSource Source)> _armWaiters = [];
        private          DateTimeOffset _now        = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        private          int            _armCount;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ActiveTimerCount
        {
            get
            {
                lock (_lock) return _timers.Count;
            }
        }

        public int QueuedCallbackCount
        {
            get
            {
                lock (_lock) return _queued.Count;
            }
        }

        public int ArmCount
        {
            get
            {
                lock (_lock) return _armCount;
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
                var entry = new Entry(this, callback, state, NextDue(dueTime), period);
                if (IsOneShotArm(dueTime, period)) Armed();
                _timers.Add(entry);
                return entry;
            }
        }

        // 只统计单次计时器（周期为无限）的武装：被测的补发计时器是单次计时器，十秒等待通知的周期计时器不计入。
        // Only one-shot timers (infinite period) count as armings: the flush timer under test is one-shot and the
        // ten-second waiting-notice periodic timer is excluded.
        private static bool IsOneShotArm(TimeSpan dueTime, TimeSpan period) =>
            period == Timeout.InfiniteTimeSpan && dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan;

        /// <summary>推进时间：到期计时器的回调进入待执行队列而不执行。</summary>
        public void Advance(TimeSpan delta)
        {
            lock (_lock)
            {
                _now += delta;
                foreach (var timer in _timers.Where(t => !t.Disposed && t.NextDue <= _now).ToArray())
                {
                    timer.NextDue = timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan
                        ? _now + timer.Period
                        : DateTimeOffset.MaxValue;
                    var callback = timer.Callback;
                    var state    = timer.State;
                    _queued.Enqueue(() => callback(state));
                }
            }
        }

        public void DeliverOne()
        {
            Action callback;
            lock (_lock) callback = _queued.Dequeue();
            callback();
        }

        public void DeliverAll()
        {
            while (QueuedCallbackCount > 0) DeliverOne();
        }

        public Task WaitForArmsAsync(int count)
        {
            lock (_lock)
            {
                if (_armCount >= count) return Task.CompletedTask;
                var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _armWaiters.Add((count, source));
                return source.Task;
            }
        }

        private DateTimeOffset NextDue(TimeSpan dueTime) =>
            dueTime == Timeout.InfiniteTimeSpan ? DateTimeOffset.MaxValue : _now + dueTime;

        private void Armed()
        {
            _armCount++;
            foreach (var waiter in _armWaiters.Where(waiter => waiter.Count <= _armCount).ToArray())
            {
                _armWaiters.Remove(waiter);
                waiter.Source.TrySetResult();
            }
        }

        private void Remove(Entry entry)
        {
            lock (_lock)
            {
                entry.Disposed = true;
                _timers.Remove(entry);
            }
        }

        private sealed class Entry(
            DeferredCallbackClock owner, TimerCallback callback, object? state, DateTimeOffset nextDue,
            TimeSpan period) : ITimer
        {
            public TimerCallback  Callback { get; } = callback;
            public object?        State    { get; } = state;
            public TimeSpan       Period   { get; set; } = period;
            public DateTimeOffset NextDue  { get; set; } = nextDue;
            public bool           Disposed { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._lock)
                {
                    if (Disposed) return false;
                    Period  = period;
                    NextDue = owner.NextDue(dueTime);
                    if (IsOneShotArm(dueTime, period)) owner.Armed();
                    return true;
                }
            }

            public void Dispose() => owner.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         按固定时间表交替产生被限频的工具切换与挂起的模型流：每次挂起前发出信号并等待释放，使测试能在等待
    ///         期间推进时钟、交付遗留回调并观察补发时刻；工具参数分片拼成合法 JSON。
    ///     </para>
    ///     <para>
    ///         Produces throttled tool switches and suspended model moves on a fixed schedule: before each suspension it
    ///         signals and awaits release so the test can advance the clock, deliver leftover callbacks and observe flush
    ///         timing; the argument fragments assemble into valid JSON.
    ///     </para>
    /// </summary>
    private sealed class StaleCallbackRaceClient(
        DeferredCallbackClock clock, TaskCompletionSource[] switches, TaskCompletionSource[] releases) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (_calls++ > 0)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }

            // t=0: write_file 立即发布（参数同刻到齐）；t=0.2s: 切到 edit_file 被限频，随后挂起。
            yield return ToolActivity(0, "call-a", "write_file");
            yield return new ChatStreamEvent
            {
                Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "call-a", ToolCallFunctionName = "write_file",
                ToolCallArgumentsDelta = """{"path":"a.txt"}"""
            };
            clock.Advance(TimeSpan.FromMilliseconds(200));
            yield return ToolActivity(1, "call-b", "edit_file");
            await BlockAsync(0, cancellationToken);

            // t=1.2s: edit_file 参数到达并立即发布（距上次发布已满 1 秒）；t=1.25s: 再次被限频，随后挂起。
            yield return ToolDelta("{\"path\":");
            clock.Advance(TimeSpan.FromMilliseconds(50));
            yield return ToolDelta("\"b");
            await BlockAsync(1, cancellationToken);

            // t=2.2s / t=2.3s: 两段参数都被限频，随后挂起。
            yield return ToolDelta(".txt");
            clock.Advance(TimeSpan.FromMilliseconds(100));
            yield return ToolDelta("\"}");
            await BlockAsync(2, cancellationToken);

            // t=3.3s: 编辑活动距上次发布已满 1 秒而立即发布；t=3.35s: 再次被限频，随后挂起。
            yield return ToolActivity(1, "call-b", "edit_file");
            clock.Advance(TimeSpan.FromMilliseconds(50));
            yield return ToolActivity(1, "call-b", "edit_file");
            await BlockAsync(3, cancellationToken);

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
        }

        private async Task BlockAsync(int round, CancellationToken cancellationToken)
        {
            switches[round].TrySetResult();
            await releases[round].Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private static ChatStreamEvent ToolActivity(int index, string callId, string name) => new()
        {
            Kind = ChatStreamEventKind.ToolCallActivity, ToolCallIndex = index, ToolCallId = callId, ToolCallFunctionName = name
        };

        private static ChatStreamEvent ToolDelta(string arguments) => new()
        {
            Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "call-b", ToolCallFunctionName = "edit_file",
            ToolCallArgumentsDelta = arguments
        };
    }

    private sealed class AdvancingEventClient(
        IChatCompletionClient inner, ManualObservationClock clock, TimeSpan step) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (var evt in inner.CompleteAsync(request, cancellationToken).ConfigureAwait(false))
            {
                clock.Advance(step);
                yield return evt;
            }
        }
    }

    private sealed class OverflowToolCallsClient(
        ManualObservationClock clock, TaskCompletionSource stalled, TaskCompletionSource resume) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (++_calls == 1)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ResponseStarted };

                // 先发送正好 16 个独立工具调用。
                for (var i = 1; i <= 16; i++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = i - 1,
                        ToolCallId           = $"call-{i}",
                        ToolCallFunctionName = "probe"
                    };
                }

                // 第 17 个调用持续返回 100 个参数片段。
                for (var chunk = 0; chunk < 100; chunk++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(50));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 16,
                        ToolCallId           = "call-17",
                        ToolCallFunctionName = "probe"
                    };
                }

                // 超过上限后，第 18、19 个调用交错，并重访已追踪的第 1 个调用。
                for (var round = 0; round < 10; round++)
                {
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 17,
                        ToolCallId           = "call-18",
                        ToolCallFunctionName = "probe"
                    };
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 18,
                        ToolCallId           = "call-19",
                        ToolCallFunctionName = "probe"
                    };
                    clock.Advance(TimeSpan.FromMilliseconds(100));
                    yield return new ChatStreamEvent
                    {
                        Kind                 = ChatStreamEventKind.ToolCallActivity,
                        ToolCallIndex        = 0,
                        ToolCallId           = "call-1",
                        ToolCallFunctionName = "probe"
                    };
                }

                // 停顿等待测试断言与静默检测。
                stalled.TrySetResult();
                await resume.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                // 恢复后先切到正文阶段，再进入新工具阶段，最后输出全部 19 个完整 ToolCallDelta。
                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "switching phase" };

                clock.Advance(TimeSpan.FromSeconds(1));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-1",
                    ToolCallFunctionName = "probe"
                };

                for (var i = 1; i <= 19; i++)
                    yield return new ChatStreamEvent
                    {
                        Kind                   = ChatStreamEventKind.ToolCallDelta,
                        ToolCallIndex          = i - 1,
                        ToolCallId             = $"call-{i}",
                        ToolCallFunctionName   = "probe",
                        ToolCallArgumentsDelta = $"{{\"call\":{i}}}"
                    };

                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "all 19 done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class ToolSwitchThenSilentClient(
        ManualObservationClock clock, TaskCompletionSource switched, TaskCompletionSource release) : IChatCompletionClient
    {
        private int _calls;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (++_calls == 1)
            {
                // t=0: 工具 A 立即发布。
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 0,
                    ToolCallId           = "call-a",
                    ToolCallFunctionName = "write_file"
                };

                // t=0.2s: 切换到工具 B（被限频），此后不再发送任何流事件直到 release。
                clock.Advance(TimeSpan.FromMilliseconds(200));
                yield return new ChatStreamEvent
                {
                    Kind                 = ChatStreamEventKind.ToolCallActivity,
                    ToolCallIndex        = 1,
                    ToolCallId           = "call-b",
                    ToolCallFunctionName = "edit_file"
                };

                switched.TrySetResult();
                await release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call-a",
                    ToolCallFunctionName   = "write_file",
                    ToolCallArgumentsDelta = """{"path":"a.txt"}"""
                };
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 1,
                    ToolCallId             = "call-b",
                    ToolCallFunctionName   = "edit_file",
                    ToolCallArgumentsDelta = """{"path":"b.txt"}"""
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "switch done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
