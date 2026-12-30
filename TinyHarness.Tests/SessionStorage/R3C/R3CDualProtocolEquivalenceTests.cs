using System.Text.Json.Nodes;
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
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3C;

/// <summary>
///     <para>
///         R3-C 双协议（Chat Completions / Responses）× 压缩（false / true）4 组合端到端等价测试：
///         通过真实隔离 SQLite Core 运行 → 关闭 → 重开 → <see cref="SessionResume.Restore" /> → 下一请求，
///         与持续内存会话及旧 JSONL 恢复对照，验证 canonical <see cref="ChatCompletionRequest" /> 与本地环回
///         <see cref="MockSseServer" /> HTTP JSON 逐字段等价。
///     </para>
///     <para>
///         R3-C dual-protocol (Chat Completions / Responses) × compaction (false / true) 4-combination end-to-end
///         equivalence tests: runs real isolated SQLite Core → close → reopen → <see cref="SessionResume.Restore" />
///         → next request, comparing against continuous in-memory and legacy JSONL resume for both canonical
///         <see cref="ChatCompletionRequest" /> and loopback <see cref="MockSseServer" /> HTTP JSON field-by-field parity.
///     </para>
/// </summary>
[TestFixture]
public sealed class R3CDualProtocolEquivalenceTests
{
    private const string SystemPrompt = "You are a concise dual-protocol R3-C assistant.";
    private const string NextUserPrompt = "Continue with the next step after reopen.";

    private static ContextOptions CreateContextOptions(bool compacted) => compacted
        ? new ContextOptions
        {
            ContextWindowTokens       = 3_000,
            ReservedOutputTokens      = 200,
            CompactionThresholdTokens = 900,
            SummaryTokens             = 200,
            RetainedUserMessageTokens = 200
        }
        : new ContextOptions
        {
            ContextWindowTokens  = 64_000,
            ReservedOutputTokens = 2_048
        };

    private static AgentOptions CreateAgentOptions(string modelId, bool compacted) => new()
    {
        Model                     = modelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = CreateContextOptions(compacted)
    };

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task FourCombinations_RealIsolatedSqliteRuntime_CloseReopenRestore_MatchesContinuousAndLegacyJsonl_Canonical(
        ChatApiKind apiKind, bool compacted)
    {
        using var ws        = new R2BTestWorkspace($"r3c-4combo-canon-{apiKind}-{compacted}");
        var       workDir   = Path.Combine(ws.RootPath, "workspace");
        var       legacyDir = Path.Combine(ws.RootPath, "legacy-store");
        var       sqliteDir = Path.Combine(ws.RootPath, "sqlite-store");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(legacyDir);

        var identity = new SessionModelIdentity("r3c-parity-model", "https://api.example.invalid/v1", apiKind);
        var opts     = CreateAgentOptions(identity.ModelId, compacted);

        // 1. 路径 A：持续内存会话（不关闭）
        var clientA = CreateScriptedTurnClient(compacted, includeNextTurn : true);
        using var hostA = new ChatSessionHost(
            workDir, identity, opts, clientA, new ToolRegistry([new EchoReadTool()]), SystemPrompt);
        await hostA.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
        await RunHistoryTurnsAsync(hostA, compacted);
        var runA = await hostA.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
        Assert.That(runA.Result?.Status, Is.EqualTo(AgentStatus.Completed), runA.Result?.Error);
        var nextReqA = clientA.RequestLog[^1];

        // 2. 路径 B：旧 JSONL 真实运行 → 关闭 → 重开 → SessionResume.Restore → 下一请求
        string legacySessionId;
        var clientB1 = CreateScriptedTurnClient(compacted, includeNextTurn : false);
        using (var hostB1 = new ChatSessionHost(
                   workDir, identity, opts, clientB1, new ToolRegistry([new EchoReadTool()]), SystemPrompt,
                   sessionWriterFactory : sid => new LegacyJsonlFixture(legacyDir, sid, enableRunRecorder: true)))
        {
            legacySessionId = hostB1.Session.Id;
            await hostB1.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
            await RunHistoryTurnsAsync(hostB1, compacted);
        }

        var clientB2 = new FakeChatClient();
        clientB2.Enqueue(FakeChatClient.Text("Next turn complete."));
        using (var reopenedLegacy = await LegacyJsonlFixture.OpenExistingAsync(
                   legacyDir, legacySessionId, CancellationToken.None, enableRunRecorder: true))
        {
            var legacyConv = reopenedLegacy.LoadedSnapshot!.Conversation!;
            Assert.That(legacyConv.HasState, Is.EqualTo(compacted));
            var restoredB = SessionResume.Restore(reopenedLegacy.LoadedSnapshot!, workDir, identity, SystemPrompt, opts.Context);
            AssertCompactionStateMatchesFlag(restoredB.Context, legacyConv, compacted);
            using var hostB2 = new ChatSessionHost(
                restoredB.Session, restoredB.Context, opts, clientB2, new ToolRegistry([new EchoReadTool()]),
                SystemPrompt, sessionWriter : reopenedLegacy);
            var runB = await hostB2.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
            Assert.That(runB.Result?.Status, Is.EqualTo(AgentStatus.Completed), runB.Result?.Error);
        }
        var nextReqB = TestAssert.Single(clientB2.RequestLog);

        // 3. 路径 C：隔离 SQLite v3 真实运行 → 关闭 → 重开 → SessionResume.Restore → 下一请求
        var db = new SessionContentDatabase(sqliteDir);
        await db.CreateNewAsync(CancellationToken.None);
        string sqliteSessionId;
        await using (var store1 = new SessionContentIncrementalStore(db))
        {
            var clientC1 = CreateScriptedTurnClient(compacted, includeNextTurn : false);
            using var hostC1 = new ChatSessionHost(
                workDir, identity, opts, clientC1, new ToolRegistry([new EchoReadTool()]), SystemPrompt,
                sessionWriterFactory : sid => new SessionContentStoreWriter(store1, sid));
            sqliteSessionId = hostC1.Session.Id;
            await hostC1.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
            await RunHistoryTurnsAsync(hostC1, compacted);
        }

        var clientC2 = new FakeChatClient();
        clientC2.Enqueue(FakeChatClient.Text("Next turn complete."));
        await using (var store2 = new SessionContentIncrementalStore(db))
        {
            var persistedC = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sqliteSessionId, CancellationToken.None);
            var sqliteConv = persistedC.Conversation!;
            Assert.That(sqliteConv.HasState, Is.EqualTo(compacted));
            var restoredC  = SessionResume.Restore(persistedC, workDir, identity, SystemPrompt, opts.Context);
            AssertCompactionStateMatchesFlag(restoredC.Context, sqliteConv, compacted);
            using var reopenedWriter = await SessionContentStoreWriter.OpenExistingAsync(store2, sqliteSessionId, cancellationToken : CancellationToken.None);
            using var hostC2 = new ChatSessionHost(
                restoredC.Session, restoredC.Context, opts, clientC2, new ToolRegistry([new EchoReadTool()]),
                SystemPrompt, sessionWriter : reopenedWriter);
            var runC = await hostC2.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
            Assert.That(runC.Result?.Status, Is.EqualTo(AgentStatus.Completed), runC.Result?.Error);
        }
        var nextReqC = TestAssert.Single(clientC2.RequestLog);

        // 逐字段等价校验：SQLite 严格恢复 == 持续内存会话 == 旧 JSONL 严格恢复。
        SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(nextReqA, nextReqB);
        SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(nextReqA, nextReqC);
    }

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task FourCombinations_RealIsolatedSqliteRuntime_CloseReopenRestore_MatchesHttpJsonOverLoopbackSse(
        ChatApiKind apiKind, bool compacted)
    {
        using var ws        = new R2BTestWorkspace($"r3c-4combo-http-{apiKind}-{compacted}");
        var       workDir   = Path.Combine(ws.RootPath, "workspace");
        var       legacyDir = Path.Combine(ws.RootPath, "legacy-store");
        var       sqliteDir = Path.Combine(ws.RootPath, "sqlite-store");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(legacyDir);

        using var server = new MockSseServer();
        server.Start();

        var nextSse = apiKind == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("continued-http")
            : SessionResumeProtocolBaselineTests.ChatCompletionsTextSse("continued-http");
        server.EnqueueRaw(nextSse);
        server.EnqueueRaw(nextSse);
        server.EnqueueRaw(nextSse);

        var identity = new SessionModelIdentity("r3c-http-model", server.BaseUrl, apiKind);
        var opts     = CreateAgentOptions(identity.ModelId, compacted);

        // 路径 A：先跑历史回合，再用真实 HTTP 客户端发下一请求（保持同一持续内存会话与上下文）。
        var seedClientA = CreateScriptedTurnClient(compacted, includeNextTurn : false);
        var switchableA = new SwitchableChatClient(seedClientA);
        using (var seedHostA = new ChatSessionHost(
                   workDir, identity, opts, switchableA, new ToolRegistry([new EchoReadTool()]), SystemPrompt))
        {
            await seedHostA.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
            await RunHistoryTurnsAsync(seedHostA, compacted);
            using var httpInnerA = (MicrosoftAiChatClient)ModelClientFactory.Create(identity.ModelId, server.BaseUrl, "test-key", apiKind);
            var capA = new SessionResumeProtocolBaselineTests.CapturingChatClient(httpInnerA);
            switchableA.Current = capA;
            var runA = await seedHostA.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
            Assert.That(runA.Result?.Status, Is.EqualTo(AgentStatus.Completed), runA.Result?.Error);
        }

        // 路径 B：旧 JSONL 运行 → 关闭 → 重开 → 真实 HTTP 客户端发下一请求
        string legacySessionId;
        using (var hostB1 = new ChatSessionHost(
                   workDir, identity, opts, CreateScriptedTurnClient(compacted, includeNextTurn : false),
                   new ToolRegistry([new EchoReadTool()]), SystemPrompt,
                   sessionWriterFactory : sid => new LegacyJsonlFixture(legacyDir, sid, enableRunRecorder: true)))
        {
            legacySessionId = hostB1.Session.Id;
            await hostB1.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
            await RunHistoryTurnsAsync(hostB1, compacted);
        }

        PersistedConversation? legacyConvHttp = null;
        using (var reopenedLegacy = await LegacyJsonlFixture.OpenExistingAsync(
                   legacyDir, legacySessionId, CancellationToken.None, enableRunRecorder: true))
        {
            legacyConvHttp = reopenedLegacy.LoadedSnapshot!.Conversation!;
            Assert.That(legacyConvHttp.HasState, Is.EqualTo(compacted));
            var restoredB = SessionResume.Restore(reopenedLegacy.LoadedSnapshot!, workDir, identity, SystemPrompt, opts.Context);
            AssertCompactionStateMatchesFlag(restoredB.Context, legacyConvHttp, compacted);
            using var httpInnerB = (MicrosoftAiChatClient)ModelClientFactory.Create(identity.ModelId, server.BaseUrl, "test-key", apiKind);
            var capB = new SessionResumeProtocolBaselineTests.CapturingChatClient(httpInnerB);
            using var hostB2 = new ChatSessionHost(
                restoredB.Session, restoredB.Context, opts, capB, new ToolRegistry([new EchoReadTool()]),
                SystemPrompt, sessionWriter : reopenedLegacy);
            var runB = await hostB2.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
            Assert.That(runB.Result?.Status, Is.EqualTo(AgentStatus.Completed), runB.Result?.Error);
        }

        // 路径 C：隔离 SQLite v3 运行 → 关闭 → 重开 → 真实 HTTP 客户端发下一请求
        var db = new SessionContentDatabase(sqliteDir);
        await db.CreateNewAsync(CancellationToken.None);
        string sqliteSessionId;
        await using (var store1 = new SessionContentIncrementalStore(db))
        {
            using var hostC1 = new ChatSessionHost(
                workDir, identity, opts, CreateScriptedTurnClient(compacted, includeNextTurn : false),
                new ToolRegistry([new EchoReadTool()]), SystemPrompt,
                sessionWriterFactory : sid => new SessionContentStoreWriter(store1, sid));
            sqliteSessionId = hostC1.Session.Id;
            await hostC1.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, CancellationToken.None);
            await RunHistoryTurnsAsync(hostC1, compacted);
        }

        await using (var store2 = new SessionContentIncrementalStore(db))
        {
            var persistedC = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sqliteSessionId, CancellationToken.None);
            var sqliteConvHttp = persistedC.Conversation!;
            Assert.That(sqliteConvHttp.HasState, Is.EqualTo(compacted));
            var restoredC  = SessionResume.Restore(persistedC, workDir, identity, SystemPrompt, opts.Context);
            AssertCompactionStateMatchesFlag(restoredC.Context, sqliteConvHttp, compacted);
            if (compacted)
            {
                Assert.That(sqliteConvHttp.State!.Summary, Is.EqualTo(legacyConvHttp!.State!.Summary));
                Assert.That(sqliteConvHttp.FoldStartMessageIndex, Is.EqualTo(legacyConvHttp.FoldStartMessageIndex));
                Assert.That(sqliteConvHttp.FoldEndMessageIndex, Is.EqualTo(legacyConvHttp.FoldEndMessageIndex));
            }
            using var reopenedWriter = await SessionContentStoreWriter.OpenExistingAsync(store2, sqliteSessionId, cancellationToken : CancellationToken.None);
            using var httpInnerC = (MicrosoftAiChatClient)ModelClientFactory.Create(identity.ModelId, server.BaseUrl, "test-key", apiKind);
            var capC = new SessionResumeProtocolBaselineTests.CapturingChatClient(httpInnerC);
            using var hostC2 = new ChatSessionHost(
                restoredC.Session, restoredC.Context, opts, capC, new ToolRegistry([new EchoReadTool()]),
                SystemPrompt, sessionWriter : reopenedWriter);
            var runC = await hostC2.SubmitTurnAsync(NextUserPrompt, CancellationToken.None);
            Assert.That(runC.Result?.Status, Is.EqualTo(AgentStatus.Completed), runC.Result?.Error);
        }

        Assert.That(server.Requests, Has.Count.EqualTo(3));
        var expectedPath = apiKind == ChatApiKind.Responses ? "/v1/responses" : "/v1/chat/completions";
        Assert.That(server.Requests[0].Path, Is.EqualTo(expectedPath));
        Assert.That(server.Requests[1].Path, Is.EqualTo(expectedPath));
        Assert.That(server.Requests[2].Path, Is.EqualTo(expectedPath));

        var bodyA = JsonNode.Parse(server.Requests[0].Body)!.AsObject();
        var bodyB = JsonNode.Parse(server.Requests[1].Body)!.AsObject();
        var bodyC = JsonNode.Parse(server.Requests[2].Body)!.AsObject();

        Assert.That(JsonNode.DeepEquals(bodyA, bodyB), Is.True, "HTTP JSON mismatch between continuous (A) and legacy JSONL (B).");
        Assert.That(JsonNode.DeepEquals(bodyA, bodyC), Is.True, "HTTP JSON mismatch between continuous (A) and isolated SQLite v3 (C).");
    }

    private static void AssertCompactionStateMatchesFlag(
        ConversationContext context, PersistedConversation persisted, bool compacted)
    {
        Assert.That(persisted.HasState, Is.EqualTo(compacted));
        Assert.That(context.Position.HasState, Is.EqualTo(compacted));
        if (compacted)
        {
            Assert.That(persisted.State, Is.Not.Null);
            Assert.That(persisted.State!.Summary, Does.Contain("Handoff #2"));
            Assert.That(context.State.Summary, Is.EqualTo(persisted.State.Summary));
            Assert.That(persisted.FoldStartMessageIndex, Is.GreaterThanOrEqualTo(1));
            Assert.That(persisted.FoldEndMessageIndex, Is.GreaterThan(persisted.FoldStartMessageIndex));
            Assert.That(context.Position.FoldStartMessageIndex, Is.EqualTo(persisted.FoldStartMessageIndex));
            Assert.That(context.Position.FoldEndMessageIndex, Is.EqualTo(persisted.FoldEndMessageIndex));
        }
        else
        {
            Assert.That(persisted.State, Is.Null);
            Assert.That(context.State.Summary, Is.Null.Or.Empty);
        }
    }

    private static FakeChatClient CreateScriptedTurnClient(bool compacted, bool includeNextTurn)
    {
        var client = new FakeChatClient();
        // Turn 1: 工具调用 + 推理 + 多段回答
        client.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "tool plan" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningItem, ReasoningProtectedData = "enc_r3c_opaque_1", ReasoningItemId = "rs_r3c_1" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "call_echo_1", ToolCallFunctionName = "echo_read", ToolCallArgumentsDelta = """{"tag":"t1"}""" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.TextMessageCompleted, ContentDelta = "Checked tag t1. ", TextMessageId = "m_c1", TextPhase = "commentary" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.TextMessageCompleted, ContentDelta = compacted ? new string('R', 3_600) : "Done with turn 1.", TextMessageId = "m_f1", TextPhase = "final_answer" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }
        ]);

        if (compacted)
        {
            // Turn 2: 建立第 3 个 span
            client.Enqueue(FakeChatClient.Text("Turn 2 ok."));
            // Turn 3: 触发第 1 次压缩（折叠 Turn 1 工具组）+ 主回复
            client.Enqueue(FakeChatClient.Text("Handoff #1: folded echo_read tool group."));
            client.Enqueue(FakeChatClient.Text("Turn 3 ok."));
            // Turn 4: 触发第 2 次压缩（折叠 Turn 1 长回复，视图降至阈值以下）+ 主回复
            client.Enqueue(FakeChatClient.Text("Handoff #2: folded turn 1 long answer and tool group."));
            client.Enqueue(FakeChatClient.Text("Turn 4 ok."));
        }

        if (includeNextTurn)
            client.Enqueue(FakeChatClient.Text("Next turn complete."));

        return client;
    }

    private static async Task RunHistoryTurnsAsync(ChatSessionHost host, bool compacted)
    {
        var r1 = await host.SubmitTurnAsync("Turn 1: check echo_read\r\nUnicode ✓ 🚀", CancellationToken.None);
        Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
        if (!compacted) return;

        var r2 = await host.SubmitTurnAsync("Turn 2 user payload.", CancellationToken.None);
        Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);

        var r3 = await host.SubmitTurnAsync("Turn 3 user payload.", CancellationToken.None);
        Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);

        var r4 = await host.SubmitTurnAsync("Turn 4 triggers compaction.", CancellationToken.None);
        Assert.That(r4.Result?.Status, Is.EqualTo(AgentStatus.Completed), r4.Result?.Error);
    }

    private sealed class SwitchableChatClient(IChatCompletionClient initial) : IChatCompletionClient
    {
        public IChatCompletionClient Current { get; set; } = initial;

        public IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, CancellationToken cancellationToken = default) =>
            Current.CompleteAsync(request, cancellationToken);
    }

    private sealed class EchoReadTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "echo_read",
            Description = "Read echo tag.",
            Parameters  = new JsonObject
            {
                ["type"]       = "object",
                ["properties"] = new JsonObject { ["tag"] = new JsonObject { ["type"] = "string" } }
            }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            CallId     = call.Id,
            ToolName   = Definition.Name,
            Capability = "filesystem.read",
            Summary    = "echo_read",
            Arguments  = new JsonObject()
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult { Succeeded = true, Content = "echo-result-ok" });
    }
}
