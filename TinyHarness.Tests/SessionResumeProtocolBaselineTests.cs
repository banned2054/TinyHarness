using TinyHarness.Tests.SessionStorage.R6;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Permissions;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         严格会话恢复与双模型协议（Chat Completions / Responses）下一请求的离线等价基线测试。
///         通过真实持久化、SessionResume.Restore 与真实 OpenAI/M.E.AI SDK 本地 SSE 捕获最终 HTTP 请求体，
///         对比未关闭连续运行路径与严格恢复路径的协议语义；并覆盖旧权限迁移与多检查点演进。
///     </para>
///     <para>
///         Offline equivalence baseline tests for strict session resume and the next request across both
///         Chat Completions and Responses protocols. Drives real persistence, SessionResume.Restore and the
///         real OpenAI/M.E.AI SDK against a local SSE server to compare final HTTP request bodies between
///         a continuous unclosed session and a strictly resumed session, plus legacy permission migration
///         and multi-checkpoint compaction evolution.
///     </para>
/// </summary>
public class SessionResumeProtocolBaselineTests
{
    internal const string Model = "baseline-test-model";
    internal const string SystemPrompt = "You are a baseline test harness.\nPreserve exact instructions.";
    internal const string NextUserInput = "Follow-up: 继续检查\r\n第二行 ✓";
    internal const string PermissionNoticePrefix = "当前审批模式：";

    internal static SessionPermissionSelectionV2 DefaultPermissionSelection() => new()
    {
        Revision     = 1,
        ApprovalMode = SessionApprovalMode.HumanApproval
    };

    internal static Task CommitPermissionSelectionAsync(
        ISessionStoreWriter writer, ChatSession session, ConversationContext context,
        SessionPermissionSelectionV2 permission)
    {
        var record = new SessionLogRecord(
            string.Empty,
            "permission-selection",
            JsonSerializer.SerializeToElement(permission,
                                             PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2));
        return writer.CommitControlAsync(session, context, [record], CancellationToken.None);
    }

    /// <summary>
    ///     <para>按会话的真实增量顺序记录已构造的协议历史，再提交压缩检查点。</para>
    ///     <para>Records prepared protocol history in runtime order before committing its checkpoint.</para>
    /// </summary>
    internal static async Task RecordProtocolAsync(
        SessionContentStoreWriter writer, ChatSession session, ConversationContext context, string? finalError = null)
    {
        session.RecordModelSelection(new SessionModelSelection
        {
            Revision = 1, PreviousRevision = 0, SelectedUtc = DateTimeOffset.UtcNow, Model = session.Model,
            ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
            ProjectionVersion = SessionModelSelection.CurrentProjectionVersion, MessageBoundary = 0
        });
        var prefix = new ConversationContext();
        prefix.Append(context.Messages[0]);
        if (session.PermissionSelectionV2 is { } permission)
            await CommitPermissionSelectionAsync(writer, session, prefix, permission);

        var cursor = 1;
        foreach (var turn in session.Turns)
        {
            var run = turn.Runs.Single();
            Assert.That(context.Messages[cursor].Content, Is.EqualTo(turn.UserInput));
            prefix.Append(context.Messages[cursor++]);
            await writer.CommitAsync(session, prefix, default);
            var recorder = writer.CreateRunRecorder(session.Id, turn.Id, run.Id, _ => Task.CompletedTask, null);
            while (cursor < context.Messages.Count && context.Messages[cursor].Role != ChatRole.User)
            {
                var message = context.Messages[cursor++];
                prefix.Append(message);
                if (message.Role == ChatRole.Assistant)
                    await recorder.RecordAssistantAsync(message, default);
                else
                {
                    var preparation = new ToolPreparation
                    {
                        CallId = message.ToolCallId!, ToolName = message.Name!, Arguments = new JsonObject(),
                        Capability = "filesystem.read", Summary = "read"
                    };
                    await recorder.RecordPreparedAsync(preparation, default);
                    await recorder.RecordPermissionAsync(preparation, PermissionDecision.Allow, "allowed", default);
                    await recorder.RecordResultAsync(preparation, new ToolResult { Succeeded = true, Content = message.Content }, default);
                }
            }
            var result = new AgentResult { Status = AgentStatus.Completed, FinalMessage = prefix.Messages[^1].Content,
                                           Error = turn == session.Turns[^1] ? finalError : null };
            run.Finish(result);
            await recorder.CompleteAsync(result, prefix.Messages, default);
        }
        Assert.That(cursor, Is.EqualTo(context.Messages.Count));
        await writer.CommitCompactionCheckpointAsync(context, null, default);
    }

    internal static AgentOptions CreateOptions() => new()
    {
        Model                     = Model,
        MaxAgentSteps             = 4,
        DefaultToolTimeoutSeconds = 30
    };

    internal static ContextOptions CreateContextOptions() => new()
    {
        ContextWindowTokens  = 100_000,
        ReservedOutputTokens = 1_000
    };

    internal static string ChatCompletionsTextSse(string text) =>
        $$"""
          data: {"id":"chatcmpl_1","object":"chat.completion.chunk","created":1,"model":"{{Model}}","choices":[{"index":0,"delta":{"role":"assistant","content":"{{text}}"},"finish_reason":null}]}

          data: {"id":"chatcmpl_1","object":"chat.completion.chunk","created":1,"model":"{{Model}}","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

          data: [DONE]


          """;

    internal static (ChatMessage[] Messages, CompactionState State, int FoldStart, int FoldEnd)
        BuildProtocolFixture(bool compacted)
    {
        const string rawArgs1 = "{ \"path\": \"src/测试.cs\", \"mode\": \"read\" }";
        const string rawArgs2 = "{}";
        const string opaque1 = "opaque-rs-1-payload\nline2";
        const string opaque2 = "opaque-rs-2-payload";
        const string retainedUser = "用户要求：保留换行\r\n以及 Unicode 🚀";

        ChatMessage[] messages =
        [
            ChatMessage.System(SystemPrompt),
            ChatMessage.User(retainedUser),
            ChatMessage.Assistant("Checking.\nDone.",
                                  [],
                                  [new ReasoningContent("old thought", opaque1, "rs_old")]) with
            {
                TextItems =
                [
                    new AssistantTextItem("Checking.\n", "msg_old_c", "commentary"),
                    new AssistantTextItem("Done.", "msg_old_f", "final_answer")
                ]
            },
            ChatMessage.User("Turn 2 request\nwith details"),
            ChatMessage.Assistant("Inspecting files.",
                                  [
                                      new ChatToolCall("call_1", "read_file", rawArgs1),
                                      new ChatToolCall("call_2", "list_files", rawArgs2)
                                  ],
                                  [new ReasoningContent("tool thought", opaque2, "rs_tool")]) with
            {
                TextItems =
                [
                    new AssistantTextItem("Inspecting ", "msg_t2_c", "commentary"),
                    new AssistantTextItem("files.", "msg_t2_f", "final_answer")
                ]
            },
            ChatMessage.Tool("read_file", "call_1", "line1\r\nline2 中文"),
            ChatMessage.Tool("list_files", "call_2", ""),
            ChatMessage.Assistant("Summary complete.", [], []) with
            {
                TextItems =
                [
                    new AssistantTextItem("Summary ", "msg_end_1", "final_answer"),
                    new AssistantTextItem("complete.")
                ]
            }
        ];

        var state = compacted
            ? new CompactionState
            {
                Summary = "Compacted goal: inspect src/测试.cs\nNext: follow up.",
                RetainedUserMessages = [new RetainedUserMessage(1, retainedUser)]
            }
            : CompactionState.Empty;

        return (messages, state, compacted ? 1 : -1, compacted ? 3 : 0);
    }

    internal static (ChatSession Session, ConversationContext Context) BuildSessionAndContext(
        string workspaceRoot, SessionModelIdentity identity, ChatMessage[] messages, CompactionState state,
        bool compacted, int foldStart, int foldEnd, SessionPermissionSelectionV2? permissionSelection)
    {
        var context = new ConversationContext(CreateContextOptions());
        context.Restore(messages, state, compacted, foldStart, foldEnd);

        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspaceRoot, identity)
        {
            PermissionSelectionV2 = permissionSelection
        };
        var turn1 = new SessionTurn(Guid.NewGuid().ToString("N"), messages[1].Content);
        var run1 = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn1.Id);
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        run1.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = messages[2].Content });

        var turn2 = new SessionTurn(Guid.NewGuid().ToString("N"), messages[3].Content);
        var run2 = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn2.Id);
        session.AddTurn(turn2);
        turn2.AddRun(run2);
        run2.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = messages[7].Content });

        return (session, context);
    }

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task NextRequest_ContinuousAndStrictlyResumed_MatchAcrossProtocols(ChatApiKind apiKind, bool compacted)
    {
        using var ws = new TestTempDir();
        using var dir = await V3TestSessionStore.CreateAsync();
        using var server = new MockSseServer();
        server.Start();

        var sse = apiKind == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("continued")
            : ChatCompletionsTextSse("continued");
        server.EnqueueRaw(sse);
        server.EnqueueRaw(sse);

        // 两条路径共用同一 endpoint 与合法 V2 权限选择，避免因迁移状态或 URL 差异产生假阴性。
        var identity = new SessionModelIdentity(Model, server.BaseUrl, apiKind);
        var permission = DefaultPermissionSelection();

        var (messagesA, stateA, foldStartA, foldEndA) = BuildProtocolFixture(compacted);
        var (messagesB, stateB, foldStartB, foldEndB) = BuildProtocolFixture(compacted);

        // 路径 A：未关闭会话，通过 CapturingChatClient 捕获 canonical 请求后委托真实协议适配器。
        var (sessionA, contextA) = BuildSessionAndContext(ws.Root, identity, messagesA, stateA, compacted,
                                                          foldStartA, foldEndA, permission);
        using var innerClientA = (MicrosoftAiChatClient)ModelClientFactory.Create(Model, server.BaseUrl, "test-key", apiKind);
        var clientA = new CapturingChatClient(innerClientA);
        using var hostA = new ChatSessionHost(sessionA, contextA, CreateOptions(), clientA, new ToolRegistry([]),
                                              SystemPrompt);
        var runA = await hostA.SubmitTurnAsync(NextUserInput, CancellationToken.None);
        Assert.That(runA.Result!.Status, Is.EqualTo(AgentStatus.Completed));

        // 路径 B：持久化到磁盘 -> 关闭写者 -> 重新打开 -> SessionResume.Restore 严格恢复 -> 构造下一次请求。
        var (sessionB, contextB) = BuildSessionAndContext(ws.Root, identity, messagesB, stateB, compacted,
                                                          foldStartB, foldEndB, permission);
        var sessionIdB = sessionB.Id;
        using (var writer = dir.CreateRawWriter(sessionIdB))
        {
            var recording = new ChatSession(sessionIdB, ws.Root, identity) { PermissionSelectionV2 = permission };
            foreach (var existing in sessionB.Turns)
            {
                var turn = new SessionTurn(existing.Id, existing.UserInput);
                turn.AddRun(new SessionRun(existing.Runs.Single().Id, recording.Id, turn.Id));
                recording.AddTurn(turn);
            }
            await RecordProtocolAsync(writer, recording, contextB);
        }

        using var reopened =
            await dir.ResumeAsync(sessionIdB, null, CancellationToken.None);
        var restored = SessionResume.Restore((await dir.ReadAsync(sessionIdB)), ws.Root, identity, SystemPrompt,
                                             CreateContextOptions());
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
        Assert.That(restored.PermissionMigrationPending, Is.False);
        Assert.That(restored.Session.PermissionSelectionV2, Is.EqualTo(permission));
        Assert.That(restored.Context, Is.Not.SameAs(contextA));
        Assert.That(restored.Context.Position, Is.EqualTo(contextB.Position));
        Assert.That(restored.Context.Messages.Count, Is.EqualTo(messagesB.Length));

        using var innerClientB = (MicrosoftAiChatClient)ModelClientFactory.Create(Model, server.BaseUrl, "test-key", apiKind);
        var clientB = new CapturingChatClient(innerClientB);
        using var hostB = new ChatSessionHost(restored.Session, restored.Context, CreateOptions(), clientB,
                                              new ToolRegistry([]), SystemPrompt, sessionWriter : reopened);
        var runB = await hostB.SubmitTurnAsync(NextUserInput, CancellationToken.None);
        Assert.That(runB.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(hostB.PersistenceWarning, Is.Null);

        // 独立 canonical 层对照：进入真实 MicrosoftAiChatClient 前的请求快照必须完全等价。
        var canonicalA = TestAssert.Single(clientA.Captured);
        var canonicalB = TestAssert.Single(clientB.Captured);
        AssertCanonicalRequestsEqual(canonicalA, canonicalB);

        // 同一离线服务器依次收到 2 次请求（恢复未重新生成摘要）。
        Assert.That(server.Requests.Count, Is.EqualTo(2));
        var reqA = server.Requests[0];
        var reqB = server.Requests[1];
        var expectedPath = apiKind == ChatApiKind.Responses ? "/v1/responses" : "/v1/chat/completions";
        Assert.That(reqA.Path, Is.EqualTo(expectedPath));
        Assert.That(reqB.Path, Is.EqualTo(expectedPath));

        var bodyA = JsonNode.Parse(reqA.Body)!.AsObject();
        var bodyB = JsonNode.Parse(reqB.Body)!.AsObject();
        Assert.That(bodyB["model"]!.GetValue<string>(), Is.EqualTo(Model));
        Assert.That(bodyA["model"]!.GetValue<string>(), Is.EqualTo(Model));

        if (apiKind == ChatApiKind.ChatCompletions)
        {
            AssertChatCompletionsBody(bodyA, compacted, messagesA, stateA);
            AssertChatCompletionsBody(bodyB, compacted, messagesB, stateB);
        }
        else
        {
            AssertResponsesBody(bodyA, compacted, messagesA, stateA);
            AssertResponsesBody(bodyB, compacted, messagesB, stateB);
            Assert.That(bodyB["store"]!.GetValue<bool>(), Is.EqualTo(bodyA["store"]!.GetValue<bool>()));
            Assert.That(bodyB.ContainsKey("previous_response_id"), Is.False);
        }

        // 完整 HTTP 请求体 JSON 结构语义比较（忽略属性顺序，保留数组顺序与全部业务字段）。
        Assert.That(JsonNode.DeepEquals(bodyA, bodyB), Is.True,
                    $"HTTP request JSON mismatch for {apiKind} (compacted={compacted}).");
    }

    internal static void AssertChatCompletionsBody(
        JsonObject body, bool compacted, ChatMessage[] messages, CompactionState state)
    {
        var list = body["messages"]!.AsArray();
        Assert.That(list[0]!["role"]!.GetValue<string>(), Is.EqualTo("system"));
        Assert.That(list[0]!["content"]!.GetValue<string>(), Is.EqualTo(SystemPrompt));
        Assert.That(list[1]!["role"]!.GetValue<string>(), Is.EqualTo("system"));
        Assert.That(list[1]!["content"]!.GetValue<string>(), Does.StartWith(PermissionNoticePrefix));

        if (compacted)
        {
            // messages[1] 在 RetainedUserMessages 中，压缩后须保留原话；messages[2] 已折叠，不应出现。
            Assert.That(list.Any(m => m?["content"]?.GetValue<string>() == messages[1].Content), Is.True);
            Assert.That(list.Any(m => m?["content"]?.GetValue<string>() == messages[2].Content), Is.False);
            Assert.That(list.Any(m => m?["content"]?.GetValue<string>()?.Contains(state.Summary,
                                                                                 StringComparison.Ordinal) == true),
                        Is.True);
        }
        else
        {
            Assert.That(list[2]!["role"]!.GetValue<string>(), Is.EqualTo("user"));
            Assert.That(list[2]!["content"]!.GetValue<string>(), Is.EqualTo(messages[1].Content));
        }

        // Assistant 工具调用参数键值保真（SDK 会重排缩进换行），且不泄露 Responses 的 phase / id。
        var callMsg = list.Single(m => m?["tool_calls"] is JsonArray { Count: > 0 })!.AsObject();
        Assert.That(callMsg.ContainsKey("phase"), Is.False);
        Assert.That(callMsg.ContainsKey("id"), Is.False);
        var toolCalls = callMsg["tool_calls"]!.AsArray();
        Assert.That(toolCalls.Count, Is.EqualTo(2));
        Assert.That(toolCalls[0]!["id"]!.GetValue<string>(), Is.EqualTo("call_1"));
        Assert.That(toolCalls[0]!["function"]!["name"]!.GetValue<string>(), Is.EqualTo("read_file"));
        var sentArgs1 = JsonNode.Parse(toolCalls[0]!["function"]!["arguments"]!.GetValue<string>())!.AsObject();
        var origArgs1 = JsonNode.Parse(messages[4].ToolCalls![0].ArgumentsJson)!.AsObject();
        Assert.That(sentArgs1["path"]!.GetValue<string>(), Is.EqualTo(origArgs1["path"]!.GetValue<string>()));
        Assert.That(sentArgs1["mode"]!.GetValue<string>(), Is.EqualTo(origArgs1["mode"]!.GetValue<string>()));
        Assert.That(toolCalls[1]!["id"]!.GetValue<string>(), Is.EqualTo("call_2"));
        Assert.That(toolCalls[1]!["function"]!["name"]!.GetValue<string>(), Is.EqualTo("list_files"));
        Assert.That(toolCalls[1]!["function"]!["arguments"]!.GetValue<string>(), Is.EqualTo("{}"));

        // 工具结果配对、原始换行与空字符串保真。
        var tools = list.Where(m => m?["role"]?.GetValue<string>() == "tool").ToArray();
        Assert.That(tools.Length, Is.EqualTo(2));
        Assert.That(tools[0]!["tool_call_id"]!.GetValue<string>(), Is.EqualTo("call_1"));
        Assert.That(tools[0]!["content"]!.GetValue<string>(), Is.EqualTo("line1\r\nline2 中文"));
        Assert.That(tools[1]!["tool_call_id"]!.GetValue<string>(), Is.EqualTo("call_2"));
        Assert.That(tools[1]!["content"]!.GetValue<string>(), Is.EqualTo(""));

        Assert.That(list[^1]!["role"]!.GetValue<string>(), Is.EqualTo("user"));
        Assert.That(list[^1]!["content"]!.GetValue<string>(), Is.EqualTo(NextUserInput));
    }

    internal static void AssertResponsesBody(
        JsonObject body, bool compacted, ChatMessage[] messages, CompactionState state)
    {
        Assert.That(body["store"]!.GetValue<bool>(), Is.False);
        Assert.That(body.ContainsKey("previous_response_id"), Is.False);

        var input = body["input"]!.AsArray();
        Assert.That(input[0]!["role"]!.GetValue<string>(), Is.EqualTo("system"));
        Assert.That(input[0]!["content"]![0]!["text"]!.GetValue<string>(), Is.EqualTo(SystemPrompt));
        Assert.That(input[1]!["role"]!.GetValue<string>(), Is.EqualTo("system"));
        Assert.That(input[1]!["content"]![0]!["text"]!.GetValue<string>(), Does.StartWith(PermissionNoticePrefix));

        if (compacted)
        {
            Assert.That(input.Any(i => i?["type"]?.GetValue<string>() == "reasoning" &&
                                       i?["id"]?.GetValue<string>() == "rs_old"), Is.False);
            Assert.That(input.Any(i => i?["type"]?.GetValue<string>() == "message" &&
                                       i?["content"]?[0]?["text"]?.GetValue<string>()?.Contains(state.Summary,
                                           StringComparison.Ordinal) == true),
                        Is.True);
        }
        else
        {
            var oldReasoning = TestAssert.Single(input, i => i?["type"]?.GetValue<string>() == "reasoning" &&
                                                             i?["id"]?.GetValue<string>() == "rs_old")!;
            Assert.That(string.Equals(oldReasoning["encrypted_content"]?.GetValue<string>(),
                                      messages[2].Reasoning![0].ProtectedData, StringComparison.Ordinal),
                        Is.True, "Responses rs_old encrypted_content mismatch (value redacted).");
        }

        var toolReasoning = TestAssert.Single(input, i => i?["type"]?.GetValue<string>() == "reasoning" &&
                                                          i?["id"]?.GetValue<string>() == "rs_tool")!;
        Assert.That(string.Equals(toolReasoning["encrypted_content"]?.GetValue<string>(),
                                  messages[4].Reasoning![0].ProtectedData, StringComparison.Ordinal),
                    Is.True, "Responses rs_tool encrypted_content mismatch (value redacted).");

        var assistantMsgs = input.Where(i => i?["type"]?.GetValue<string>() == "message" &&
                                             i?["role"]?.GetValue<string>() == "assistant").ToArray();
        Assert.That(assistantMsgs.Any(m => m?["id"]?.GetValue<string>() == "msg_t2_c" &&
                                           m?["phase"]?.GetValue<string>() == "commentary"), Is.True);
        Assert.That(assistantMsgs.Any(m => m?["id"]?.GetValue<string>() == "msg_end_1" &&
                                           m?["phase"]?.GetValue<string>() == "final_answer"), Is.True);

        var calls = input.Where(i => i?["type"]?.GetValue<string>() == "function_call").ToArray();
        Assert.That(calls.Length, Is.EqualTo(2));
        Assert.That(calls[0]!["call_id"]!.GetValue<string>(), Is.EqualTo("call_1"));
        Assert.That(calls[0]!["name"]!.GetValue<string>(), Is.EqualTo("read_file"));
        var sentArgs1 = JsonNode.Parse(calls[0]!["arguments"]!.GetValue<string>())!.AsObject();
        var origArgs1 = JsonNode.Parse(messages[4].ToolCalls![0].ArgumentsJson)!.AsObject();
        Assert.That(sentArgs1["path"]!.GetValue<string>(), Is.EqualTo(origArgs1["path"]!.GetValue<string>()));
        Assert.That(sentArgs1["mode"]!.GetValue<string>(), Is.EqualTo(origArgs1["mode"]!.GetValue<string>()));
        Assert.That(calls[1]!["call_id"]!.GetValue<string>(), Is.EqualTo("call_2"));
        Assert.That(calls[1]!["arguments"]!.GetValue<string>(), Is.EqualTo("{}"));

        var outputs = input.Where(i => i?["type"]?.GetValue<string>() == "function_call_output").ToArray();
        Assert.That(outputs.Length, Is.EqualTo(2));
        Assert.That(outputs[0]!["call_id"]!.GetValue<string>(), Is.EqualTo("call_1"));
        Assert.That(outputs[0]!["output"]!.GetValue<string>(), Is.EqualTo("line1\r\nline2 中文"));
        Assert.That(outputs[1]!["call_id"]!.GetValue<string>(), Is.EqualTo("call_2"));
        Assert.That(outputs[1]!["output"]!.GetValue<string>(), Is.EqualTo(""));

        Assert.That(input[^1]!["type"]!.GetValue<string>(), Is.EqualTo("message"));
        Assert.That(input[^1]!["role"]!.GetValue<string>(), Is.EqualTo("user"));
        Assert.That(input[^1]!["content"]![0]!["text"]!.GetValue<string>(), Is.EqualTo(NextUserInput));
    }

    [Test]
    public async Task LegacySessionWithoutPermissionSelection_TriggersMigrationPendingAndInjectsPermissionNotice()
    {
        // 旧会话缺失权限选择，验证迁移提示。
        using var ws = new TestTempDir();
        using var dir = new TestTempDir();
        var identity = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.Responses);
        var (messages, state, foldStart, foldEnd) = BuildProtocolFixture(true);
        var (session, context) = BuildSessionAndContext(ws.Root, identity, messages, state, true, foldStart, foldEnd,
                                                        permissionSelection : null);

        using (var writer = new SessionStoreWriter(dir.Root, session.Id))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        using var reopened =
            await SessionStoreWriter.OpenExistingAsync(dir.Root, session.Id, null, CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, identity, SystemPrompt,
                                             CreateContextOptions());

        // 无 /2 权限选择且存在历史运行 → 严格恢复进入迁移待确认状态。
        Assert.That(restored.PermissionMigrationPending, Is.True);
        Assert.That(restored.Session.PermissionSelectionV2, Is.Null);
        Assert.That(restored.Context.Messages.Count, Is.EqualTo(messages.Length));
        Assert.That(restored.Context.Messages.Any(m => m.Role == ChatRole.System &&
                                                       m.Content.StartsWith(PermissionNoticePrefix,
                                                                            StringComparison.Ordinal)), Is.False);

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("ack"));
        using var host = new ChatSessionHost(restored.Session, restored.Context, CreateOptions(), client,
                                             new ToolRegistry([]), SystemPrompt, sessionWriter : reopened);
        await host.SubmitTurnAsync(NextUserInput, CancellationToken.None);

        var sent = client.RequestLog.Single().Messages;
        Assert.That(sent[0].Role, Is.EqualTo(ChatRole.System));
        Assert.That(sent[0].Content, Is.EqualTo(SystemPrompt));
        Assert.That(sent[1].Role, Is.EqualTo(ChatRole.System));
        Assert.That(sent[1].Content, Does.StartWith(PermissionNoticePrefix));
        Assert.That(restored.Context.Messages.Any(m => m.Content.StartsWith(PermissionNoticePrefix,
                                                                            StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task Compaction_MultipleCheckpoints_RestoreUsesLatestAndPreservesRawHistory()
    {
        using var ws = new TestTempDir();
        using var dir = await V3TestSessionStore.CreateAsync();
        var identity = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.Responses);
        ChatMessage[] initial =
        [
            ChatMessage.System(SystemPrompt),
            ChatMessage.User("u1\nline2"),
            ChatMessage.Assistant("a1"),
            ChatMessage.User("u2\r\n中文"),
            ChatMessage.Assistant("a2")
        ];
        var state1 = new CompactionState
        {
            Summary              = "First checkpoint covers u1..a1.",
            RetainedUserMessages = [new RetainedUserMessage(1, "u1\nline2")]
        };
        var context = new ConversationContext(CreateContextOptions());
        context.Restore(initial, state1, true, 1, 3);

        var session = new ChatSession(Guid.NewGuid().ToString("N"), ws.Root, identity)
        {
            PermissionSelectionV2 = DefaultPermissionSelection()
        };
        foreach (var index in new[] { 1, 3 })
        {
            var turn = new SessionTurn(Guid.NewGuid().ToString("N"), initial[index].Content);
            turn.AddRun(new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn.Id));
            session.AddTurn(turn);
        }

        using (var writer = dir.CreateRawWriter(session.Id))
        {
            await RecordProtocolAsync(writer, session, context);

            // 追加新消息并提交第二个覆盖更宽区间的检查点。
            ChatMessage[] expanded = [.. initial, ChatMessage.User("u3 latest")];
            var state2 = new CompactionState
            {
                Summary              = "Second checkpoint covers u1..a2.",
                RetainedUserMessages = [new RetainedUserMessage(3, "u2\r\n中文")]
            };
            context.Restore(expanded, state2, true, 1, 5);
            var third = new SessionTurn(Guid.NewGuid().ToString("N"), expanded[^1].Content);
            session.AddTurn(third);
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        var checkpoints = new List<(string Summary, int FoldStart, int FoldEnd)>();
        await using (var connection = await dir.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT b.body_text, c.fold_start_message_index, c.fold_end_message_index
                FROM context_checkpoint c JOIN content_blob b
                  ON b.session_id = c.session_id AND b.content_id = c.summary_content_id
                WHERE c.session_id = $id ORDER BY c.checkpoint_ordinal
                """;
            command.Parameters.AddWithValue("$id", session.Id);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                checkpoints.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
        }

        Assert.That(checkpoints.Count, Is.EqualTo(2));
        Assert.That(checkpoints[0], Is.EqualTo(("First checkpoint covers u1..a1.", 1, 3)));
        Assert.That(checkpoints[1], Is.EqualTo(("Second checkpoint covers u1..a2.", 1, 5)));

        using var reopened =
            await dir.ResumeAsync(session.Id, null, CancellationToken.None);
        var restored = SessionResume.Restore((await dir.ReadAsync(session.Id)), ws.Root, identity, SystemPrompt,
                                             CreateContextOptions());
        Assert.That(restored.PermissionMigrationPending, Is.False);
        ChatMessage[] expectedAll = [.. initial, ChatMessage.User("u3 latest")];
        Assert.That(restored.Context.Messages.Count, Is.EqualTo(expectedAll.Length));
        for (var i = 0; i < expectedAll.Length; i++)
        {
            Assert.That(restored.Context.Messages[i].Role, Is.EqualTo(expectedAll[i].Role));
            Assert.That(restored.Context.Messages[i].Content, Is.EqualTo(expectedAll[i].Content));
        }
        Assert.That(restored.Context.Position.HasState, Is.True);
        Assert.That(restored.Context.Position.FoldStartMessageIndex, Is.EqualTo(1));
        Assert.That(restored.Context.Position.FoldEndMessageIndex, Is.EqualTo(5));
        Assert.That(restored.Context.State.Summary, Is.EqualTo("Second checkpoint covers u1..a2."));
        Assert.That(restored.Context.State.RetainedUserMessages[0].MessageIndex, Is.EqualTo(3));
        Assert.That(restored.Context.State.RetainedUserMessages[0].Content, Is.EqualTo("u2\r\n中文"));
    }

    [Test]
    public void ConversationContext_Restore_RejectsFoldBoundarySplittingToolGroup()
    {
        var messages = new[]
        {
            ChatMessage.System(SystemPrompt),
            ChatMessage.User("run"),
            ChatMessage.Assistant("calling", [new ChatToolCall("c1", "read_file", "{}")]),
            ChatMessage.Tool("read_file", "c1", "ok"),
            ChatMessage.Assistant("done")
        };
        var context = new ConversationContext(CreateContextOptions());
        var state = new CompactionState { Summary = "invalid fold" };

        Assert.Throws<ArgumentException>(() => context.Restore(messages, state, true, 1, 3));
    }

    [Test]
    public void ConversationContext_Restore_RejectsRetainedUserMessageRoleMismatch()
    {
        var messages = new[]
        {
            ChatMessage.System(SystemPrompt),
            ChatMessage.User("hello"),
            ChatMessage.Assistant("world"),
            ChatMessage.User("next")
        };
        var context = new ConversationContext(CreateContextOptions());
        var state = new CompactionState
        {
            Summary              = "summary",
            RetainedUserMessages = [new RetainedUserMessage(2, "world")]
        };

        Assert.Throws<InvalidDataException>(() => context.Restore(messages, state, true, 1, 3));
    }

    [Test]
    public void Restore_RejectsTamperedOpaqueHashWithoutLeakingProtectedData()
    {
        const string secretOpaque = "TOP-SECRET-OPAQUE-PAYLOAD-DO-NOT-LEAK";
        var identity = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.Responses);
        var snapshot = new PersistedSession
        {
            Id             = new string('1', 32),
            WorkspaceRoot  = Path.Combine(Path.GetTempPath(), "ws-opaque-check"),
            Model          = identity,
            CreatedUtc     = DateTimeOffset.UtcNow.AddMinutes(-5),
            UpdatedUtc     = DateTimeOffset.UtcNow,
            CommitSequence = 2,
            Turns          = [],
            Conversation = new PersistedConversation
            {
                Messages =
                [
                    new PersistedMessage { Role = nameof(ChatRole.System), Content = SystemPrompt },
                    new PersistedMessage { Role = nameof(ChatRole.User), Content = "hi" },
                    new PersistedMessage
                    {
                        Role    = nameof(ChatRole.Assistant),
                        Content = "ok",
                        Reasoning =
                        [
                            new PersistedReasoning
                            {
                                Text          = "thought",
                                ProtectedData = secretOpaque,
                                ItemId        = "rs_1",
                                OpaqueHash    = "0000000000000000000000000000000000000000000000000000000000000000"
                            }
                        ]
                    }
                ]
            }
        };

        var error = TestAssert.Throws<SessionStoreException>(() =>
            SessionResume.Restore(snapshot, snapshot.WorkspaceRoot, identity, SystemPrompt));
        Assert.That(error.Message, Does.Not.Contain(secretOpaque));
    }

    [TestCase(null)]
    [TestCase("custom.unknown.capability")]
    public async Task ApplyHistory_UnknownOrNullCapability_WithoutIntent_IsRejected(string? capability)
    {
        // 旧日志通过独立 history 记录重建调用，覆盖缺失意图拒绝与已确认失败。
        using var dir = new TestTempDir();
        var identity = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.Responses);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), dir.Root, identity);
        var context = new ConversationContext(CreateContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("turn-1", "test");
        var run = new SessionRun("run-1", session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);

        using (var writer = new SessionStoreWriter(dir.Root, session.Id))
        {
            await CommitPermissionSelectionAsync(writer, session, context, DefaultPermissionSelection());
            var item = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = session.Id,
                TurnId       = turn.Id,
                RunId        = run.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = "call_u",
                InvocationId = "inv_u",
                ToolName     = "unknown_tool",
                Capability   = capability,
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = true
            };
            await writer.AppendRecordsAsync(
                [new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                CancellationToken.None);
        }

        var error = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
            SessionStoreReader.ReadAsync(dir.Root, session.Id, CancellationToken.None));
        TestAssert.Contains("without an execution-intent record", error.Message, StringComparison.Ordinal);
    }

    [Test]
    public async Task ApplyHistory_ConfirmedResultFailure_RestoresWithoutBlockingInspection()
    {
        using var dir = new TestTempDir();
        var identity = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.Responses);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), dir.Root, identity);
        var context = new ConversationContext(CreateContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("turn-1", "test");
        var run = new SessionRun("run-1", session.Id, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);

        using (var writer = new SessionStoreWriter(dir.Root, session.Id))
        {
            await CommitPermissionSelectionAsync(writer, session, context, DefaultPermissionSelection());
            var item = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = session.Id,
                TurnId       = turn.Id,
                RunId        = run.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = "call_f",
                InvocationId = "inv_f",
                ToolName     = "read_file",
                Capability   = "filesystem.read",
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = false,
                Stderr       = "file not found"
            };
            await writer.AppendRecordsAsync(
                [new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                CancellationToken.None);
        }

        var read = await SessionStoreReader.ReadAsync(dir.Root, session.Id, CancellationToken.None);
        TestAssert.NotNull(read);
        var restoredCall = TestAssert.Single(read!.Turns.Single().Runs.Single().ToolCalls!);
        Assert.That(restoredCall.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(restoredCall.SideEffects, Is.False);
        var restored = SessionResume.Restore(read, dir.Root, identity, SystemPrompt, CreateContextOptions());
        Assert.That(restored.NeedsInspection, Is.Null);
    }

    internal static void AssertCanonicalRequestsEqual(ChatCompletionRequest a, ChatCompletionRequest b)
    {
        Assert.That(b.Model, Is.EqualTo(a.Model));
        Assert.That(b.Messages.Count, Is.EqualTo(a.Messages.Count));
        for (var i = 0; i < a.Messages.Count; i++)
        {
            var ma = a.Messages[i];
            var mb = b.Messages[i];
            Assert.That(mb.Role, Is.EqualTo(ma.Role));
            Assert.That(mb.Content, Is.EqualTo(ma.Content));
            Assert.That(mb.Name, Is.EqualTo(ma.Name));
            Assert.That(mb.ToolCallId, Is.EqualTo(ma.ToolCallId));
            Assert.That(mb.TextItems, Is.EqualTo(ma.TextItems));
            Assert.That(mb.ToolCalls, Is.EqualTo(ma.ToolCalls));
            // 使用布尔比较避免失败时打印 ProtectedData。
            var ra = ma.Reasoning ?? [];
            var rb = mb.Reasoning ?? [];
            Assert.That(rb.Count, Is.EqualTo(ra.Count), $"Reasoning count mismatch at message[{i}].");
            for (var r = 0; r < ra.Count; r++)
            {
                Assert.That(string.Equals(rb[r].Text, ra[r].Text, StringComparison.Ordinal), Is.True,
                            $"Reasoning text mismatch at message[{i}][{r}].");
                Assert.That(string.Equals(rb[r].ItemId, ra[r].ItemId, StringComparison.Ordinal), Is.True,
                            $"Reasoning itemId mismatch at message[{i}][{r}].");
                Assert.That(string.Equals(rb[r].ProtectedData, ra[r].ProtectedData, StringComparison.Ordinal), Is.True,
                            $"Reasoning protectedData mismatch at message[{i}][{r}] (value redacted).");
            }
        }
    }

    [Test]
    public async Task CancelAfterIntentCommitted_BeforeDispatch_RecordsKnownNotStartedWithoutInspection()
    {
        using var ws  = new TestTempDir();
        using var dir = await V3TestSessionStore.CreateAsync();
        var identity  = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var client    = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex        = 0,
                ToolCallId           = "call_d2",
                ToolCallFunctionName = "apply_patch",
                ToolCallArgumentsDelta = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        var tool = new FakeTool("apply_patch");
        using var cts = new CancellationTokenSource();
        var toolStartedCount = 0;
        var intentSawUnknown = false;
        var intentBatchHadExecutionIntentFlag = false;
        string? intentRunId = null;
        string? intentInvocationId = null;
        string? capturedSessionId = null;

        var sink = new CallbackHostEventSink(evt =>
        {
            if (evt.Kind != HostEventKind.ToolStarted) return;
            toolStartedCount++;
            using var connection = dir.OpenConnectionAsync().GetAwaiter().GetResult();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT t.run_id, t.invocation_id, t.has_durable_intent, e.event_kind
                FROM tool_call t JOIN tool_call_event e USING(session_id, run_id, invocation_id)
                WHERE t.session_id = $id AND t.call_id = 'call_d2' AND t.tool_name = 'apply_patch'
                  AND t.capability = 'test.apply_patch' AND t.side_effects = 1 AND t.outcome = 'UnknownResult'
                  AND t.last_outcome_commit_position = e.commit_position AND e.event_kind = 'IntentCommitted'
                  AND e.outcome_after = 'UnknownResult'
                """;
            command.Parameters.AddWithValue("$id", capturedSessionId);
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                intentSawUnknown = true;
                intentBatchHadExecutionIntentFlag = reader.GetBoolean(2) && reader.GetString(3) == "IntentCommitted";
                intentRunId = reader.GetString(0);
                intentInvocationId = reader.GetString(1);
            }
            cts.Cancel();
        });

        string sessionId;
        string actualRunId;
        using (var host = new ChatSessionHost(
                   ws.Root, identity, CreateOptions(), client, new ToolRegistry([tool]), SystemPrompt,
            new PermissionEngine(ws.Root, resourcePolicy : new TestResourcePolicy(ws.Root)), V3TestSessionStore.AllowAllApprover,
                   sessionWriterFactory : id =>
                   {
                       capturedSessionId = id;
                       return dir.CreateWriter(id);
                   },
                   events : sink))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("run side effect", cts.Token);
            actualRunId = run.Id;
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(toolStartedCount, Is.EqualTo(1));
            Assert.That(intentSawUnknown, Is.True, "Expected durable UnknownResult intent on the exact tool call record before ToolStarted cancel.");
            Assert.That(intentBatchHadExecutionIntentFlag, Is.True, "Expected a durable intent flag and IntentCommitted event at the same commit position.");
            Assert.That(intentRunId, Is.EqualTo(actualRunId));
            Assert.That(intentInvocationId, Is.Not.Null.And.Not.Empty);
            Assert.That(tool.ExecuteCount, Is.Zero);
        }

        var read = await dir.ReadAsync(sessionId, CancellationToken.None);
        TestAssert.NotNull(read);
        var call = TestAssert.Single(read!.Turns.Single().Runs.Single().ToolCalls!);
        Assert.That(call.CallId, Is.EqualTo("call_d2"));
        Assert.That(call.InvocationId, Is.EqualTo(intentInvocationId));
        Assert.That(call.ToolName, Is.EqualTo("apply_patch"));
        Assert.That(call.Capability, Is.EqualTo("test.apply_patch"));
        Assert.That(call.SideEffects, Is.True);
        Assert.That(call.State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(call.NotStartedReason, Is.Not.Null.And.Not.Empty);

        var restored = SessionResume.Restore(read, ws.Root, identity, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
    }

    [TestCase("O2-1-unique", "call_a", "call_b", false)]
    [TestCase("O2-2-duplicate", "call_same", "call_same", false)]
    [TestCase("O2-3-redacted", "[REDACTED]", "[REDACTED]", false)]
    [TestCase("O2-4-one-sided", "call_a", "call_b", true)]
    public async Task LegacyMissingInvocationId_RestorationBehavior(
        string scenario, string firstCallId, string secondCallId, bool keepRunInvocationId)
    {
        // 旧日志缺少 InvocationId，验证历史调用匹配和拒绝规则。
        using var dir = new TestTempDir();
        var identity  = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, dir.Root, identity);
        var context   = new ConversationContext(CreateContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("turn-1", "legacy");
        var run  = new SessionRun("run-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);

        string?[] expectedInvocationIds = keepRunInvocationId ? ["inv-1", "inv-2"] : [null, null];

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await CommitPermissionSelectionAsync(writer, session, context, DefaultPermissionSelection());
            var records = new[]
            {
                new ToolCallRecord
                {
                    CallId       = firstCallId,
                    InvocationId = expectedInvocationIds[0],
                    ToolName     = "read_file",
                    Capability   = "filesystem.read",
                    SideEffects  = false,
                    Summary      = "first",
                    State        = ToolCallExecutionState.ConfirmedResult
                },
                new ToolCallRecord
                {
                    CallId       = secondCallId,
                    InvocationId = expectedInvocationIds[1],
                    ToolName     = "read_file",
                    Capability   = "filesystem.read",
                    SideEffects  = false,
                    Summary      = "second",
                    State        = ToolCallExecutionState.ConfirmedResult
                }
            };
            run.RecordExecutionIntent(records);
            await writer.CommitAsync(session, context, CancellationToken.None);

            foreach (var (cid, idx) in new[] { (firstCallId, 1), (secondCallId, 2) })
            {
                var item = new SessionHistoryItem
                {
                    Id           = string.Empty,
                    SessionId    = sessionId,
                    TurnId       = turn.Id,
                    RunId        = run.Id,
                    Kind         = SessionHistoryKind.Tool,
                    CallId       = cid,
                    InvocationId = null,
                    ToolName     = "read_file",
                    Capability   = "filesystem.read",
                    Summary      = $"item-{idx}",
                    State        = nameof(ToolCallExecutionState.ConfirmedResult),
                    Succeeded    = true
                };
                await writer.AppendRecordsAsync(
                    [new SessionLogRecord(string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                    CancellationToken.None);
            }
        }

        if (firstCallId == secondCallId)
        {
            // 重复/脱敏 CallId 且缺少 InvocationId → UnknownCallKey 冲突，被严格读取器拒绝。
            var ex = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None));
            TestAssert.Contains("duplicate terminal history", ex.Message, StringComparison.Ordinal);
        }
        else
        {
            // 1. SessionStoreReader.ReadAsync 核对持久化投影。
            var read = await SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None);
            TestAssert.NotNull(read);
            var persistedCalls = read!.Turns.Single().Runs.Single().ToolCalls!;
            Assert.That(persistedCalls.Count, Is.EqualTo(2));
            Assert.That(persistedCalls.Select(c => c.CallId), Is.EqualTo(new[] { firstCallId, secondCallId }));
            Assert.That(persistedCalls.Select(c => c.InvocationId), Is.EqualTo(expectedInvocationIds),
                        $"Persisted InvocationId mismatch for {scenario}.");
            Assert.That(persistedCalls.All(c => c.State == nameof(ToolCallExecutionState.ConfirmedResult)), Is.True);

            // 2. 继续执行真实 SessionResume.Restore，核对重建后的执行记录、顺序、身份与检查阻断语义。
            var restored = SessionResume.Restore(read, dir.Root, identity, SystemPrompt, CreateContextOptions());
            Assert.That(restored.NeedsInspection, Is.Null, $"Expected no inspection block for read-only {scenario}.");
            Assert.That(restored.RewoundTail, Is.False);
            Assert.That(restored.PermissionMigrationPending, Is.False);

            var restoredTurn  = TestAssert.Single(restored.Session.Turns);
            var restoredRun   = TestAssert.Single(restoredTurn.Runs);
            var restoredCalls = restoredRun.ExecutionRecords;
            TestAssert.NotNull(restoredCalls);
            Assert.That(restoredCalls!.Count, Is.EqualTo(2));
            Assert.That(restoredCalls.Select(c => c.CallId), Is.EqualTo(new[] { firstCallId, secondCallId }));
            Assert.That(restoredCalls.Select(c => c.InvocationId), Is.EqualTo(expectedInvocationIds),
                        $"Restored InvocationId mismatch for {scenario}.");
            Assert.That(restoredCalls.All(c => c.ToolName == "read_file" &&
                                               c.Capability == "filesystem.read" &&
                                               !c.SideEffects &&
                                               c.State == ToolCallExecutionState.ConfirmedResult), Is.True);
        }
    }

    private sealed class CallbackHostEventSink(Action<HostEvent> onEvent) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            onEvent(@event);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class CapturingChatClient(IChatCompletionClient inner) : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Captured { get; } = [];

        public IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Captured.Add(request with { Messages = request.Messages.ToArray() });
            return inner.CompleteAsync(request, cancellationToken);
        }
    }
}
