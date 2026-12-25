using Microsoft.Data.Sqlite;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3A;

/// <summary>
///     <para>
///         隔离 Core 增量存储路径集成测试：验证真实 <see cref="ChatSessionHost" /> 经隔离 SQLite v3 无副作用接缝运行时的
///         多轮重复 CallId、单轮多只读工具、跨回合身份与协议边界、双档固定长度载荷线性增长与旧前缀零改写、
///         副作用硬阻断、阻塞提交期间未确认状态不可见、同轮乱序拒绝声明序保持，以及自定义写入端隔离投影契约。
///     </para>
///     <para>
///         Isolated Core incremental storage integration tests verifying real <see cref="ChatSessionHost" /> execution
///         over the isolated side-effect-free SQLite v3 seam: repeated CallIds across rounds, multi-tool single rounds,
///         second-turn identity and protocol boundaries, two-scale fixed-length linear growth with zero old-prefix rewrites,
///         side-effect hard-blocking, invisibility of unconfirmed state during blocked commits, declaration-order preservation
///         under out-of-order round denial, and custom writer isolated pending projections.
///     </para>
/// </summary>
public sealed class R3ACoreIncrementalIntegrationTests
{
    private static readonly SessionModelIdentity TestModel =
        new("test-provider", "test-model", ChatApiKind.ChatCompletions);

    private static AgentOptions CreateOptions(int maxSteps = 8) => new()
    {
        Model                     = TestModel.ModelId,
        MaxAgentSteps             = maxSteps,
        DefaultToolTimeoutSeconds = 30
    };

    [Test]
    public async Task RealCorePath_MultiToolRound_RepeatedCallId_AndSecondTurnBoundary_MatchDiskSnapshot()
    {
        using var ws       = new R2BTestWorkspace("core-ro-multiturn");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var readTool   = new CapabilityFakeTool("read_item", "filesystem.read", "read item");
        var searchTool = new CapabilityFakeTool("search_item", "filesystem.search", "search item");
        var listTool   = new CapabilityFakeTool("list_item", "filesystem.list", "list item");
        var tools      = new ToolRegistry([readTool, searchTool, listTool]);
        var model      = new FakeChatClient();

        // Turn 1, Round 1: 单轮 3 个只读工具调用。
        model.Enqueue(
        [
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "dup_call",
                ToolCallFunctionName   = "read_item",
                ToolCallArgumentsDelta = """{"path":"a.txt"}"""
            },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 1,
                ToolCallId             = "call_b",
                ToolCallFunctionName   = "search_item",
                ToolCallArgumentsDelta = """{"query":"foo"}"""
            },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 2,
                ToolCallId             = "call_c",
                ToolCallFunctionName   = "list_item",
                ToolCallArgumentsDelta = """{"dir":"."}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        // Turn 1, Round 2: 跨轮复用相同 CallId ("dup_call")。
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"path":"b.txt"}""", "dup_call"));
        model.Enqueue(FakeChatClient.Text("Turn 1 complete."));

        // Turn 2: 新回合再次复用 "dup_call"，验证跨 Turn 身份与协议边界连续推进。
        model.Enqueue(FakeChatClient.ToolCall("search_item", """{"query":"bar"}""", "dup_call"));
        model.Enqueue(FakeChatClient.Text("Turn 2 complete."));

        var sink = new TestHostEventSink();
        SessionContentStoreWriter? createdWriter = null;
        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(10),
            model,
            tools,
            "You are a test assistant.",
            permissions : null,
            approver : null,
            events : sink,
            sessionWriterFactory : sid => createdWriter = new SessionContentStoreWriter(store, sid));

        var run1 = await host.SubmitTurnAsync("Turn 1 input.", CancellationToken.None);
        Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run1.Result?.FinalMessage, Is.EqualTo("Turn 1 complete."));

        var midSnapshot = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        // System(0) + User1(1) + Asst1(2) + 3*Tool(3,4,5) + Asst2(6) + Tool(7) + Final1(8) = 9
        Assert.That(midSnapshot.ProtocolMessageCount, Is.EqualTo(9));
        Assert.That(midSnapshot.CompleteProtocolBoundary, Is.EqualTo(9));
        Assert.That(midSnapshot.Runs, Has.Count.EqualTo(1));
        Assert.That(midSnapshot.ToolCalls, Has.Count.EqualTo(4));

        var run2 = await host.SubmitTurnAsync("Turn 2 input.", CancellationToken.None);
        Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run2.Result?.FinalMessage, Is.EqualTo("Turn 2 complete."));
        Assert.That(run2.TurnId, Is.Not.EqualTo(run1.TurnId));
        Assert.That(run2.Id, Is.Not.EqualTo(run1.Id));
        Assert.That(createdWriter!.IsHealthy, Is.True);
        Assert.That(Directory.GetFiles(storeDir, "*.session.jsonl"), Is.Empty);

        var finalSnapshot = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        // 9 + User2(9) + Asst3(10) + Tool(11) + Final2(12) = 13
        Assert.That(finalSnapshot.ProtocolMessageCount, Is.EqualTo(13));
        Assert.That(finalSnapshot.CompleteProtocolBoundary, Is.EqualTo(13));
        Assert.That(finalSnapshot.CanStrictResume, Is.True);
        Assert.That(finalSnapshot.CanDispatchSideEffects, Is.True);
        Assert.That(finalSnapshot.RequiresInspection, Is.False);
        Assert.That(finalSnapshot.ActiveRunId, Is.Null);
        Assert.That(finalSnapshot.Runs, Has.Count.EqualTo(2));
        Assert.That(finalSnapshot.ToolCalls, Has.Count.EqualTo(5));

        var dupCalls = finalSnapshot.ToolCalls.Where(t => t.CallId == "dup_call").ToList();
        Assert.That(dupCalls, Has.Count.EqualTo(3));
        Assert.That(dupCalls.Select(t => (t.RunId, t.InvocationId)).Distinct().Count(), Is.EqualTo(3));

        var historyEvents = sink.Events.Where(e => e.Kind == HostEventKind.HistoryItemCompleted)
                                .Select(e => TestAssert.TypeOf<SessionHistoryItem>(e.Payload))
                                .ToList();
        Assert.That(historyEvents.Count(h => h.Kind == SessionHistoryKind.User), Is.EqualTo(2));
        Assert.That(historyEvents.Count(h => h.Kind == SessionHistoryKind.Tool), Is.EqualTo(5));
        Assert.That(historyEvents.Count(h => h.Kind == SessionHistoryKind.Final), Is.EqualTo(2));
    }

    [Test]
    public async Task IsolatedSeam_HardBlocksSideEffectToolsAndUnsupportedOperations()
    {
        using var ws       = new R2BTestWorkspace("hard-block-se");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var writeTool = new CapabilityFakeTool("write_item", "filesystem.write", "write item");
        var mcpTool   = new CapabilityFakeTool("mcp_item", ToolCapabilities.McpCall, "mcp call");
        var tools     = new ToolRegistry([writeTool, mcpTool]);
        var model     = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("write_item", """{"path":"blocked.txt"}""", "call_se_blocked"));

        SessionContentStoreWriter? writer = null;
        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(4),
            model,
            tools,
            "You are a test assistant.",
            sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid));

        var run = await host.SubmitTurnAsync("Attempt side effect on isolated seam.", CancellationToken.None);

        Assert.That(writeTool.ExecuteCount, Is.EqualTo(0),
                    "Isolated incremental seam must hard-block real side-effect tool execution.");
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.Result?.Error, Does.Contain("hard-blocked"));
        Assert.That(run.ExecutionRecords, Is.Null,
                    "Blocked side-effect attempt must not advance SessionRun.ExecutionRecords.");
        Assert.That(run.HasUnknownSideEffects, Is.False);

        var snapshot = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snapshot.RequiresInspection, Is.False);
        Assert.That(snapshot.ToolCalls.Single().HasDurableIntent, Is.False);

        // 核对未支持操作均明确安全拒绝。
        var recorder = writer!.CreateRunRecorder(host.Session.Id, Guid.NewGuid().ToString("N"),
                                                 Guid.NewGuid().ToString("N"),
                                                 _ => Task.CompletedTask, null);
        Assert.That(
            async () => await recorder.RecordCompactionAsync(new ContextChange(100, 50), CancellationToken.None),
            Throws.TypeOf<NotSupportedException>());
        Assert.That(
            async () => await recorder.RecordCompactionFailedAsync(CompactionFailureReason.EmptySummary, CancellationToken.None),
            Throws.TypeOf<NotSupportedException>());
        Assert.That(
            async () => await recorder.RecordGrantEventsAsync([], CancellationToken.None),
            Throws.TypeOf<NotSupportedException>());
        Assert.That(
            async () => await writer.CommitExecutionIntentAsync(host.Session, new ConversationContext(), CancellationToken.None),
            Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public async Task BeforeCommitFailureOnReadOnlyToolResult_DoesNotPublishHistoryOrAdvanceProjection()
    {
        using var ws       = new R2BTestWorkspace("ro-result-fail");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var roTool = new CapabilityFakeTool("read_item", "filesystem.read", "read item");
        var tools  = new ToolRegistry([roTool]);
        var model  = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"path":"x.txt"}""", "call_ro_fail_result"));

        var sink = new TestHostEventSink();
        var batchAttempt = 0;
        SessionContentStoreWriter? writer = null;
        long seqBeforeFailure = 0;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(4),
            model,
            tools,
            "You are a test assistant.",
            events : sink,
            sessionWriterFactory : sid =>
            {
                writer = new SessionContentStoreWriter(store, sid)
                {
                    BeforeCommitFaultHook = (_, _) =>
                    {
                        batchAttempt++;
                        if (batchAttempt == 4)
                        {
                            seqBeforeFailure = writer!.CommitSequence;
                            throw new IOException("Simulated pre-commit failure on read-only tool result.");
                        }
                    }
                };
                return writer;
            });

        var run = await host.SubmitTurnAsync("Read file.", CancellationToken.None);

        Assert.That(roTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(seqBeforeFailure, Is.EqualTo(3));
        Assert.That(run.ExecutionRecords, Is.Null);

        var toolHistoryEvents = sink.Events
                                    .Where(e => e.Kind == HostEventKind.HistoryItemCompleted)
                                    .Select(e => TestAssert.TypeOf<SessionHistoryItem>(e.Payload))
                                    .Where(h => h.Kind == SessionHistoryKind.Tool)
                                    .ToList();
        Assert.That(toolHistoryEvents, Is.Empty);
    }

    [Test]
    public async Task AfterCommitUncertainOnReadOnlyToolResult_PoisonsWriterAndBlocksSubsequentWrites()
    {
        using var ws       = new R2BTestWorkspace("ro-result-uncertain");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var roTool = new CapabilityFakeTool("read_item", "filesystem.read", "read item");
        var tools  = new ToolRegistry([roTool]);
        var model  = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"path":"uncertain.txt"}""", "call_ro_uncertain"));

        var sink = new TestHostEventSink();
        SessionContentStoreWriter? writer = null;
        var postCommitCount = 0;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(4),
            model,
            tools,
            "You are a test assistant.",
            events : sink,
            sessionWriterFactory : sid =>
            {
                writer = new SessionContentStoreWriter(store, sid)
                {
                    AfterCommitUncertainHook = () =>
                    {
                        postCommitCount++;
                        if (postCommitCount == 4)
                            throw new IOException("Simulated lost acknowledgement after read-only result commit.");
                    }
                };
                return writer;
            });

        var run = await host.SubmitTurnAsync("Read with lost ack.", CancellationToken.None);

        Assert.That(writer!.IsHealthy, Is.False);
        Assert.That(store.IsWritePoisoned, Is.True);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.ExecutionRecords, Is.Null);

        var toolHistoryEvents = sink.Events
                                    .Where(e => e.Kind == HostEventKind.HistoryItemCompleted)
                                    .Select(e => TestAssert.TypeOf<SessionHistoryItem>(e.Payload))
                                    .Where(h => h.Kind == SessionHistoryKind.Tool)
                                    .ToList();
        Assert.That(toolHistoryEvents, Is.Empty);

        var seqAfterPoison = writer.CommitSequence;
        Assert.That(
            async () => await writer.CommitAsync(host.Session, new ConversationContext(), CancellationToken.None),
            Throws.TypeOf<SessionStoreException>());
        Assert.That(writer.CommitSequence, Is.EqualTo(seqAfterPoison));
    }

    [Test]
    public async Task LegacyJsonlWriter_DuringBlockedIntentCommit_StateRemainsInvisible_AndAppendingFailurePreservesPriorRecord()
    {
        using var ws       = new R2BTestWorkspace("legacy-blocked-observe");
        var       storeDir = Path.Combine(ws.RootPath, "legacy-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var roTool = new CapabilityFakeTool("read_item", "filesystem.read", "read item");
        var seTool = new CapabilityFakeTool("write_item", "filesystem.write", "write item");
        var tools  = new ToolRegistry([roTool, seTool]);
        var model  = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"path":"prior.txt"}""", "call_prior_ro"));
        model.Enqueue(FakeChatClient.ToolCall("write_item", """{"path":"second.txt"}""", "call_second_se"));

        using var enteredIntentWrite = new ManualResetEventSlim(false);
        using var releaseIntentWrite = new ManualResetEventSlim(false);
        var failIntent = true;

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            tools,
            "You are a test assistant.",
            sessionWriterFactory : sid => new SessionStoreWriter(storeDir, sid)
            {
                InjectWriteFault = (batch, _) =>
                {
                    if (failIntent && batch.Records.Any(r => r.Kind == "session-state" &&
                                                             r.Payload.TryGetProperty("executionIntent", out var prop) &&
                                                             prop.GetBoolean()))
                    {
                        failIntent = false;
                        enteredIntentWrite.Set();
                        releaseIntentWrite.Wait(TimeSpan.FromSeconds(10));
                        throw new IOException("Simulated legacy JSONL intent write failure after prior record.");
                    }
                }
            });

        var runTask = Task.Run(() => host.SubmitTurnAsync("Prior call then blocked intent.", CancellationToken.None));

        Assert.That(enteredIntentWrite.Wait(TimeSpan.FromSeconds(10)), Is.True);

        var activeRun = host.Session.Turns.Single().Runs.Single();
        Assert.That(activeRun.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(activeRun.ExecutionRecords![0].CallId, Is.EqualTo("call_prior_ro"));
        Assert.That(activeRun.ExecutionRecords[0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(activeRun.HasUnknownSideEffects, Is.False);
        Assert.That(host.Session.PendingInspectionReason, Is.Null);

        releaseIntentWrite.Set();
        var run = await runTask;

        Assert.That(roTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(seTool.ExecuteCount, Is.EqualTo(0));
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(run.ExecutionRecords![0].CallId, Is.EqualTo("call_prior_ro"));
        Assert.That(run.HasUnknownSideEffects, Is.False);
        Assert.That(host.Session.PendingInspectionReason, Is.Null);
        Assert.That(File.Exists(SessionStoreDatabase.PathFor(storeDir)), Is.False);
    }

    [Test]
    public async Task LegacyJsonlWriter_OutOfOrderRoundDenialThenIntentCommit_PreservesDeclarationOrder()
    {
        using var ws       = new R2BTestWorkspace("legacy-round-order");
        var       storeDir = Path.Combine(ws.RootPath, "legacy-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var seTool = new CapabilityFakeTool("exec_item", "filesystem.write", "exec item",
                                            targetPathPrefix : Path.Combine(ws.RootPath, "outside"));
        var tools  = new ToolRegistry([seTool]);
        var model  = new FakeChatClient();

        // 单轮 2 个副作用调用：第 1 条批准，第 2 条先拒绝（先落盘确认），随后第 1 条提交执行意图。
        model.Enqueue(
        [
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "call_first",
                ToolCallFunctionName   = "exec_item",
                ToolCallArgumentsDelta = """{"idx":1}"""
            },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 1,
                ToolCallId             = "call_second",
                ToolCallFunctionName   = "exec_item",
                ToolCallArgumentsDelta = """{"idx":2}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        model.Enqueue(FakeChatClient.Text("Done."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new SelectiveApprovalProvider(callId => callId == "call_first");
        PersistedRun? capturedIntentRun = null;

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir,
                   TestModel,
                   CreateOptions(6),
                   model,
                   tools,
                   "You are a test assistant.",
                   permissions : permissions,
                   approver : approver,
                   sessionWriterFactory : sid => new SessionStoreWriter(
                       storeDir,
                       sid,
                       batchCommitted : (batch, _, _) =>
                       {
                           if (capturedIntentRun is null &&
                               batch.Records.Any(r => r.Kind == "session-state" &&
                                                      r.Payload.TryGetProperty("executionIntent", out var prop) &&
                                                      prop.GetBoolean()))
                           {
                               var runRecord = batch.Records.First(r => r.Kind == "run");
                               var logRun    = runRecord.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun);
                               capturedIntentRun = logRun?.Run;
                           }

                           return ValueTask.CompletedTask;
                       })))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Approve first, deny second.", CancellationToken.None);

            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(seTool.ExecuteCount, Is.EqualTo(1));
            Assert.That(capturedIntentRun, Is.Not.Null);
            Assert.That(capturedIntentRun!.ToolCalls, Has.Count.EqualTo(2));
            Assert.That(capturedIntentRun.ToolCalls![0].CallId, Is.EqualTo("call_first"));
            Assert.That(capturedIntentRun.ToolCalls[0].InvocationId, Is.EqualTo("call-00000001"));
            Assert.That(capturedIntentRun.ToolCalls[0].State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
            Assert.That(capturedIntentRun.ToolCalls[1].CallId, Is.EqualTo("call_second"));
            Assert.That(capturedIntentRun.ToolCalls[1].InvocationId, Is.EqualTo("call-00000002"));
            Assert.That(capturedIntentRun.ToolCalls[1].State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));

            Assert.That(run.ExecutionRecords, Has.Count.EqualTo(2));
            Assert.That(run.ExecutionRecords![0].CallId, Is.EqualTo("call_first"));
            Assert.That(run.ExecutionRecords[1].CallId, Is.EqualTo("call_second"));
        }

        // 重读旧 JSONL 确认无声明序倒置或对账拒绝。
        var restored = await SessionStoreReader.ReadAsync(storeDir, sessionId, CancellationToken.None);
        Assert.That(restored, Is.Not.Null);
        var restoredCalls = restored!.Turns.Single().Runs.Single().ToolCalls;
        Assert.That(restoredCalls, Has.Count.EqualTo(2));
        Assert.That(restoredCalls![0].InvocationId, Is.EqualTo("call-00000001"));
        Assert.That(restoredCalls[1].InvocationId, Is.EqualTo("call-00000002"));
    }

    [Test]
    public async Task CustomSessionStoreWriter_ReceivesIsolatedPendingIntentProjection_WithoutMutatingLiveSession()
    {
        using var ws      = new R2BTestWorkspace("custom-writer-pending");
        var       workDir = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var seTool = new CapabilityFakeTool("write_item", "filesystem.write", "write item");
        var tools  = new ToolRegistry([seTool]);
        var model  = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("write_item", """{"path":"custom.txt"}""", "call_custom_1"));
        model.Enqueue(FakeChatClient.Text("Custom writer ok."));

        var customWriter = new ObservingCustomSessionWriter();
        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            tools,
            "You are a test assistant.",
            sessionWriterFactory : _ => customWriter);

        var runTask = Task.Run(() => host.SubmitTurnAsync("Run with custom writer.", CancellationToken.None));

        await customWriter.EnteredIntentCommit.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 自定义写入端收到的是含待写意图与检查原因的隔离投影，而活动 Session/Run 在 await 期间未受任何修改。
        Assert.That(customWriter.CapturedIntentSession, Is.Not.Null);
        Assert.That(ReferenceEquals(customWriter.CapturedIntentSession, host.Session), Is.False);
        Assert.That(customWriter.CapturedIntentSession!.PendingInspectionReason, Is.Not.Null.And.Not.Empty);
        Assert.That(customWriter.CapturedIntentSession.InspectionAcknowledgedUtc, Is.Null);
        var projectedRun = customWriter.CapturedIntentSession.Turns.Single().Runs.Single();
        Assert.That(projectedRun.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(projectedRun.ExecutionRecords![0].CallId, Is.EqualTo("call_custom_1"));
        Assert.That(projectedRun.ExecutionRecords[0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));

        var liveRun = host.Session.Turns.Single().Runs.Single();
        Assert.That(host.Session.PendingInspectionReason, Is.Null);
        Assert.That(liveRun.ExecutionRecords, Is.Null);
        Assert.That(liveRun.HasUnknownSideEffects, Is.False);

        customWriter.ReleaseIntentCommit.SetResult();
        var run = await runTask;

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(seTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(run.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(run.ExecutionRecords![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
    }

    [Test]
    public void SessionRun_PendingExecutionOverlay_MergesInDeclarationOrderWithoutMutatingConfirmedProjection()
    {
        var run = new SessionRun(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));

        var secondDenied = new ToolCallRecord
        {
            CallId = "c2", InvocationId = "call-00000002", ToolName = "write",
            Capability = "filesystem.write", SideEffects = true,
            State = ToolCallExecutionState.KnownNotStarted
        };
        run.ApplyConfirmedExecutionDelta(secondDenied, declarationOrder : 1);
        Assert.That(run.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(run.HasUnknownSideEffects, Is.False);

        var firstIntent = new ToolCallRecord
        {
            CallId = "c1", InvocationId = "call-00000001", ToolName = "write",
            Capability = "filesystem.write", SideEffects = true,
            State = ToolCallExecutionState.UnknownResult
        };

        var overlay = run.CreatePendingExecutionOverlay([firstIntent, secondDenied], startOrder : 0);
        var merged  = overlay.Enumerate().ToList();
        Assert.That(merged, Has.Count.EqualTo(2));
        Assert.That(merged[0].CallId, Is.EqualTo("c1"));
        Assert.That(merged[1].CallId, Is.EqualTo("c2"));
        Assert.That(overlay.HasUnknownSideEffects(), Is.True);

        // 已确认投影保持未变。
        Assert.That(run.ExecutionRecords, Has.Count.EqualTo(1));
        Assert.That(run.ExecutionRecords![0].CallId, Is.EqualTo("c2"));
        Assert.That(run.HasUnknownSideEffects, Is.False);

        // 确认后按声明序合并。
        run.ApplyConfirmedExecutionDeltas([firstIntent, secondDenied], startOrder : 0);
        Assert.That(run.ExecutionRecords, Has.Count.EqualTo(2));
        Assert.That(run.ExecutionRecords![0].CallId, Is.EqualTo("c1"));
        Assert.That(run.ExecutionRecords[1].CallId, Is.EqualTo("c2"));
        Assert.That(run.HasUnknownSideEffects, Is.True);
    }

    private sealed class SelectiveApprovalProvider(Func<string, bool> allowCallId) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(
            ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(allowCallId(request.Preparation.CallId)
                                ? ApprovalResolution.Granted(GrantScope.SingleOperation)
                                : ApprovalResolution.Denied("denied by test"));
    }

    private sealed class ObservingCustomSessionWriter : ISessionStoreWriter
    {
        public TaskCompletionSource EnteredIntentCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseIntentCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ChatSession?         CapturedIntentSession { get; private set; }

        public string SnapshotPath   => "custom://memory";
        public long   CommitSequence { get; private set; }

        public Task CommitAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken)
        {
            CommitSequence++;
            return Task.CompletedTask;
        }

        public async Task CommitExecutionIntentAsync(
            ChatSession session, ConversationContext context, CancellationToken cancellationToken)
        {
            CapturedIntentSession = session;
            EnteredIntentCommit.TrySetResult();
            await ReleaseIntentCommit.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            CommitSequence++;
        }

        public void Dispose()
        {
        }
    }

    private sealed class CapabilityFakeTool(
        string  name,
        string  capability,
        string  summary,
        string? fixedResult      = null,
        string? targetPathPrefix = null) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = summary,
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = capability,
            Summary     = $"{summary}({call.Id})",
            TargetPaths = targetPathPrefix is null ? [] : [$"{targetPathPrefix}-{call.Id}.txt"]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return Task.FromResult(new ToolResult
            {
                Succeeded = true,
                Content   = fixedResult ?? $"{Definition.Name} ok #{ExecuteCount}"
            });
        }
    }
}
