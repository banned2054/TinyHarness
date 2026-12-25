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
    public async Task SingleRunGrowth_TwoScaleFixedPayload_LinearBytesAndEvents_AndZeroOldPrefixRewrite()
    {
        const int smallScale  = 30;
        const int largeScale  = 90;
        const int prefixCheck = 10;

        var smallMetrics = await RunFixedLengthGrowthAsync(smallScale, prefixCheckpoint : null);
        var largeMetrics = await RunFixedLengthGrowthAsync(largeScale, prefixCheckpoint : prefixCheck);

        // 1. 单批载荷字节与事件槽保持 O(1) 常数上界，不随规模扩大增长。
        Assert.That(smallMetrics.MaxBatchFactCount, Is.LessThanOrEqualTo(3));
        Assert.That(largeMetrics.MaxBatchFactCount, Is.LessThanOrEqualTo(3));
        Assert.That(smallMetrics.MaxDbEventCount, Is.LessThanOrEqualTo(3));
        Assert.That(largeMetrics.MaxDbEventCount, Is.LessThanOrEqualTo(3));
        Assert.That(largeMetrics.MaxBatchCanonicalBytes, Is.LessThanOrEqualTo(smallMetrics.MaxBatchCanonicalBytes + 64),
                    "Per-batch canonical payload bytes must remain O(1) rather than growing with run length.");

        // 2. 累计载荷字节与事件数随 3x 规模呈线性（~3.0x），而非二次膨胀（~9.0x）。
        var byteRatio = (double)largeMetrics.TotalCanonicalBytes / smallMetrics.TotalCanonicalBytes;
        Assert.That(byteRatio, Is.InRange(2.8, 3.2),
                    $"Total canonical bytes ratio for {largeScale}/{smallScale} calls must be linear (~3.0x), got {byteRatio:F2}x.");
        Assert.That(smallMetrics.ToolCallEventCount, Is.EqualTo(smallScale * 3));
        Assert.That(largeMetrics.ToolCallEventCount, Is.EqualTo(largeScale * 3));

        // 3. 旧前缀（前 10 次调用落盘行）在后续 80 次调用后：
        //    (a) 同一真实写连接上全程激活的 TEMP TRIGGER 未触发任何 UPDATE / DELETE / 同键重插；
        //    (b) 最终全行快照完全一致。
        Assert.That(largeMetrics.PrefixVerifiedUnchanged, Is.True);
        Assert.That(largeMetrics.TempTriggersVerifiedActiveOnWriteConnection, Is.True);
    }

    [Test]
    public async Task PrefixMutationTempTriggers_NegativeControl_AbortUpdateDeleteAndReplaceOnRealWriteConnection()
    {
        using var ws       = new R2BTestWorkspace("prefix-trigger-negctrl");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var roTool = new CapabilityFakeTool("read_item", "filesystem.read", "read item");
        var tools  = new ToolRegistry([roTool]);
        var model  = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"path":"a.txt"}""", "call_nc_1"));
        model.Enqueue(FakeChatClient.Text("Done."));

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(6),
            model,
            tools,
            "You are a test assistant.",
            sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid));

        var run = await host.SubmitTurnAsync("Seed prefix for negative control.", CancellationToken.None);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));

        // 直接在真实写连接上挂载与增长测试相同的 TEMP TRIGGER，逐表验证 UPDATE x=x、DELETE、同键 INSERT OR REPLACE 均被中止。
        var conn = store.ActiveConnectionForDiagnostics;
        Assert.That(conn, Is.Not.Null);
        var sid    = host.Session.Id;
        var capPos = QueryScalarLong(conn!, "SELECT MAX(commit_position) FROM commit_batch WHERE session_id = $sid;", sid);
        Assert.That(capPos, Is.GreaterThan(0));

        InstallOldPrefixImmutabilityTempTriggers(conn!, tx : null, sid, capPos);

        // 1. UPDATE x=x（值不变的就地更新）必须被 TEMP TRIGGER 拦截。
        AssertMutationAbortedByTempTrigger(conn!,
            "UPDATE commit_batch SET event_count = event_count WHERE session_id = $sid AND commit_position = 1;", sid);
        AssertMutationAbortedByTempTrigger(conn!,
            "UPDATE batch_event_slot SET event_table = event_table WHERE session_id = $sid AND commit_position = 1;", sid);
        AssertMutationAbortedByTempTrigger(conn!,
            "UPDATE tool_call_event SET event_kind = event_kind WHERE session_id = $sid AND commit_position <= $cap;", sid, capPos);
        AssertMutationAbortedByTempTrigger(conn!,
            "UPDATE protocol_message SET role = role WHERE session_id = $sid AND created_commit_pos <= $cap;", sid, capPos);

        // 2. DELETE 旧前缀行必须被 TEMP TRIGGER 拦截。
        AssertMutationAbortedByTempTrigger(conn!,
            "DELETE FROM tool_call_event WHERE session_id = $sid AND commit_position <= $cap;", sid, capPos);
        AssertMutationAbortedByTempTrigger(conn!,
            "DELETE FROM protocol_message WHERE session_id = $sid AND created_commit_pos <= $cap;", sid, capPos);
        AssertMutationAbortedByTempTrigger(conn!,
            "DELETE FROM batch_event_slot WHERE session_id = $sid AND commit_position = 1;", sid);
        AssertMutationAbortedByTempTrigger(conn!,
            "DELETE FROM commit_batch WHERE session_id = $sid AND commit_position = 1;", sid);

        // 3. 同键 INSERT OR REPLACE（覆盖重插旧前缀）必须被 TEMP TRIGGER 拦截。
        AssertMutationAbortedByTempTrigger(conn!, """
            INSERT OR REPLACE INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc)
            SELECT session_id, commit_position, commit_id, event_count, payload_sha256, written_utc
            FROM commit_batch WHERE session_id = $sid AND commit_position = 1;
            """, sid);
        AssertMutationAbortedByTempTrigger(conn!, """
            INSERT OR REPLACE INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
            SELECT session_id, commit_position, event_index, event_id, event_table
            FROM batch_event_slot WHERE session_id = $sid AND commit_position = 1 LIMIT 1;
            """, sid);
        AssertMutationAbortedByTempTrigger(conn!, """
            INSERT OR REPLACE INTO tool_call_event (
                session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json
            )
            SELECT session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json
            FROM tool_call_event WHERE session_id = $sid AND commit_position <= $cap LIMIT 1;
            """, sid, capPos);
        AssertMutationAbortedByTempTrigger(conn!, """
            INSERT OR REPLACE INTO protocol_message (
                session_id, message_id, protocol_index, run_id, role, tool_call_id, tool_name, created_commit_pos, created_event_index, event_id
            )
            SELECT session_id, message_id, protocol_index, run_id, role, tool_call_id, tool_name, created_commit_pos, created_event_index, event_id
            FROM protocol_message WHERE session_id = $sid AND created_commit_pos <= $cap LIMIT 1;
            """, sid, capPos);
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

    private static async Task<GrowthMetrics> RunFixedLengthGrowthAsync(int callCount, int? prefixCheckpoint)
    {
        using var ws       = new R2BTestWorkspace($"growth-{callCount}");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var fixedResult = new string('R', 256);
        var fixedArgs   = """{"payload":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"}""";

        PrefixSnapshot?   prefixBefore               = null;
        string?           sessionId                  = null;
        SqliteConnection? triggerInstalledConnection = null;
        var               postTriggerCommitCount     = 0;

        var roTool = new CapabilityFakeTool("read_step", "filesystem.read", "read step", fixedResult);

        var tools = new ToolRegistry([roTool]);
        var model = new FakeChatClient();
        for (var i = 1; i <= callCount; i++)
            model.Enqueue(FakeChatClient.ToolCall("read_step", fixedArgs, $"call_{i:D4}"));
        model.Enqueue(FakeChatClient.Text("Growth run completed."));

        var observations = new List<SessionContentCommittedBatchObservation>();
        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(callCount + 5),
            model,
            tools,
            "You are a test assistant.",
            sessionWriterFactory : sid =>
            {
                sessionId = sid;
                return new SessionContentStoreWriter(store, sid)
                {
                    BeforeCommitFaultHook = (conn, _) =>
                    {
                        if (triggerInstalledConnection is null) return;
                        // 确认第 k+1 次调用首批起至 Run 收尾的全部后续写批次均复用同一已挂载 TEMP TRIGGER 的写连接。
                        Assert.That(ReferenceEquals(conn, triggerInstalledConnection), Is.True,
                                    "Write connection must remain the same instance carrying the active TEMP TRIGGERs.");
                        postTriggerCommitCount++;
                    },
                    BatchCommittedObserver = obs =>
                    {
                        observations.Add(obs);
                        // 第 1 批为 System+Turn+Run，每次只读调用固定 3 批（Declare+Assistant, Prepared, ConfirmedResult+Tool）。
                        // 第 k 次调用最后一批确认落盘后、第 k+1 次调用首批开始前：捕获旧前缀快照并在真实写连接上立即安装 TEMP TRIGGER。
                        if (prefixCheckpoint is { } k &&
                            observations.Count == 1 + (k * 3) &&
                            prefixBefore is null &&
                            sessionId is not null)
                        {
                            prefixBefore = CapturePrefixSnapshot(db, sessionId);
                            Assert.That(prefixBefore.MaxCommitPosition, Is.EqualTo(obs.CommitPosition),
                                        "Captured prefix upper commit position must match the confirmed batch position.");
                            var activeConn = store.ActiveConnectionForDiagnostics;
                            Assert.That(activeConn, Is.Not.Null);
                            InstallOldPrefixImmutabilityTempTriggers(activeConn!, tx : null, sid,
                                                                     prefixBefore.MaxCommitPosition);
                            triggerInstalledConnection = activeConn;
                        }
                    }
                };
            });

        var run = await host.SubmitTurnAsync("Run fixed-length read-only growth.", CancellationToken.None);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(roTool.ExecuteCount, Is.EqualTo(callCount));

        var snapshot = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        var maxDbEventCount = 0;
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MAX(event_count) FROM commit_batch WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", host.Session.Id);
            maxDbEventCount = Convert.ToInt32(cmd.ExecuteScalar());
        }

        var prefixUnchanged = true;
        var triggersActive  = false;
        if (prefixCheckpoint is not null)
        {
            Assert.That(prefixBefore, Is.Not.Null);
            var prefixAfter = CapturePrefixSnapshot(db, host.Session.Id, prefixBefore!.MaxCommitPosition);
            prefixUnchanged = prefixBefore.EqualsSnapshot(prefixAfter);
            var expectedRemainingBatches = observations.Count - (1 + (prefixCheckpoint.Value * 3));
            Assert.That(postTriggerCommitCount, Is.EqualTo(expectedRemainingBatches),
                        "Every batch after prefix installation (starting from call k+1's first batch) must run under active TEMP TRIGGERs.");
            triggersActive = triggerInstalledConnection is not null &&
                             postTriggerCommitCount == expectedRemainingBatches;
        }

        return new GrowthMetrics(
            MaxBatchFactCount : observations.Max(o => o.FactCount),
            MaxDbEventCount : maxDbEventCount,
            MaxBatchCanonicalBytes : observations.Max(o => o.CanonicalPayloadBytes),
            TotalCanonicalBytes : observations.Sum(o => (long)o.CanonicalPayloadBytes),
            ToolCallEventCount : snapshot.ToolCallEventCount,
            PrefixVerifiedUnchanged : prefixUnchanged,
            TempTriggersVerifiedActiveOnWriteConnection : triggersActive);
    }

    private static PrefixSnapshot CapturePrefixSnapshot(
        SessionContentDatabase db, string sessionId, long? maxCommitPosition = null)
    {
        using var conn = db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
        var capPos = maxCommitPosition ?? QueryScalarLong(conn,
            "SELECT COALESCE(MAX(commit_position), 0) FROM commit_batch WHERE session_id = $sid;", sessionId);

        var batches = QueryRows(conn, """
            SELECT commit_position, commit_id, event_count, payload_sha256, written_utc
            FROM commit_batch
            WHERE session_id = $sid AND commit_position <= $cap
            ORDER BY commit_position;
            """, sessionId, capPos);

        var slots = QueryRows(conn, """
            SELECT commit_position, event_index, event_id, event_table
            FROM batch_event_slot
            WHERE session_id = $sid AND commit_position <= $cap
            ORDER BY commit_position, event_index;
            """, sessionId, capPos);

        var toolEvents = QueryRows(conn, """
            SELECT commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json
            FROM tool_call_event
            WHERE session_id = $sid AND commit_position <= $cap
            ORDER BY commit_position, event_index;
            """, sessionId, capPos);

        var messages = QueryRows(conn, """
            SELECT protocol_index, message_id, role, created_commit_pos, created_event_index, event_id
            FROM protocol_message
            WHERE session_id = $sid AND created_commit_pos <= $cap
            ORDER BY protocol_index;
            """, sessionId, capPos);

        return new PrefixSnapshot(capPos, batches, slots, toolEvents, messages);
    }

    private static long QueryScalarLong(SqliteConnection conn, string sql, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static List<string> QueryRows(SqliteConnection conn, string sql, string sessionId, long capPos)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$cap", capPos);
        using var reader = cmd.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var parts = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                parts[i] = reader.IsDBNull(i) ? "<NULL>" : Convert.ToString(reader.GetValue(i)) ?? string.Empty;
            rows.Add(string.Join("|", parts));
        }

        return rows;
    }

    private static void InstallOldPrefixImmutabilityTempTriggers(
        SqliteConnection conn, SqliteTransaction? tx, string sessionId, long capPos)
    {
        var escapedSid = sessionId.Replace("'", "''", StringComparison.Ordinal);
        var ddl = $"""
            CREATE TEMP TRIGGER trg_test_prefix_no_upd_commit_batch
            BEFORE UPDATE ON main.commit_batch
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: UPDATE commit_batch'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_del_commit_batch
            BEFORE DELETE ON main.commit_batch
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: DELETE commit_batch'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_ins_commit_batch
            BEFORE INSERT ON main.commit_batch
            WHEN NEW.session_id = '{escapedSid}' AND NEW.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: INSERT/REPLACE commit_batch'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_upd_batch_slot
            BEFORE UPDATE ON main.batch_event_slot
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: UPDATE batch_event_slot'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_del_batch_slot
            BEFORE DELETE ON main.batch_event_slot
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: DELETE batch_event_slot'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_ins_batch_slot
            BEFORE INSERT ON main.batch_event_slot
            WHEN NEW.session_id = '{escapedSid}' AND NEW.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: INSERT/REPLACE batch_event_slot'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_upd_tool_event
            BEFORE UPDATE ON main.tool_call_event
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: UPDATE tool_call_event'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_del_tool_event
            BEFORE DELETE ON main.tool_call_event
            WHEN OLD.session_id = '{escapedSid}' AND OLD.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: DELETE tool_call_event'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_ins_tool_event
            BEFORE INSERT ON main.tool_call_event
            WHEN NEW.session_id = '{escapedSid}' AND NEW.commit_position <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: INSERT/REPLACE tool_call_event'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_upd_proto_msg
            BEFORE UPDATE ON main.protocol_message
            WHEN OLD.session_id = '{escapedSid}' AND OLD.created_commit_pos <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: UPDATE protocol_message'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_del_proto_msg
            BEFORE DELETE ON main.protocol_message
            WHEN OLD.session_id = '{escapedSid}' AND OLD.created_commit_pos <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: DELETE protocol_message'); END;

            CREATE TEMP TRIGGER trg_test_prefix_no_ins_proto_msg
            BEFORE INSERT ON main.protocol_message
            WHEN NEW.session_id = '{escapedSid}' AND NEW.created_commit_pos <= {capPos}
            BEGIN SELECT RAISE(ABORT, 'OLD_PREFIX_MUTATION_DETECTED: INSERT/REPLACE protocol_message'); END;
            """;

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = ddl;
        cmd.ExecuteNonQuery();
    }

    private static void AssertMutationAbortedByTempTrigger(
        SqliteConnection conn, string sql, string sessionId, long? capPos = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        if (capPos is not null) cmd.Parameters.AddWithValue("$cap", capPos.Value);

        var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
        Assert.That(ex!.Message, Does.Contain("OLD_PREFIX_MUTATION_DETECTED"),
                    $"Expected TEMP TRIGGER abort for SQL: {sql}");
    }

    private sealed record GrowthMetrics(
        int  MaxBatchFactCount,
        int  MaxDbEventCount,
        int  MaxBatchCanonicalBytes,
        long TotalCanonicalBytes,
        int  ToolCallEventCount,
        bool PrefixVerifiedUnchanged,
        bool TempTriggersVerifiedActiveOnWriteConnection);

    private sealed record PrefixSnapshot(
        long         MaxCommitPosition,
        List<string> Batches,
        List<string> Slots,
        List<string> ToolEvents,
        List<string> Messages)
    {
        public bool EqualsSnapshot(PrefixSnapshot other) =>
            MaxCommitPosition == other.MaxCommitPosition &&
            Batches.SequenceEqual(other.Batches, StringComparer.Ordinal) &&
            Slots.SequenceEqual(other.Slots, StringComparer.Ordinal) &&
            ToolEvents.SequenceEqual(other.ToolEvents, StringComparer.Ordinal) &&
            Messages.SequenceEqual(other.Messages, StringComparer.Ordinal);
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
