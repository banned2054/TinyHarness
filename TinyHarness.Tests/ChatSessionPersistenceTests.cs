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
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         验证回合终态后的版本化快照提交；保存失败单独报告为 PersistenceWarning，
///         不改写执行终态或中断会话。
///     </para>
///     <para>
///         Verifies versioned snapshot commits after turn completion; save failures become PersistenceWarning
///         without changing the execution outcome or interrupting the session.
///     </para>
/// </summary>
public class ChatSessionPersistenceTests
{
    private const string SystemPrompt = "You are a test harness inspecting a workspace.";

    private static AgentOptions Options() => new()
    {
        Model                     = "test-model",
        MaxAgentSteps             = 10,
        DefaultToolTimeoutSeconds = 30
    };

    private static ChatSessionHost NewHost(IChatCompletionClient              client,
                                           Func<string, ISessionStoreWriter>? sessionWriterFactory,
                                           Func<string, IRunRecorder>?        recorderFactory = null,
                                           IHostEventSink?                    events          = null,
                                           ToolRegistry?                      tools           = null,
                                           PermissionEngine?                  permissions     = null,
                                           IApprovalProvider?                 approver        = null) =>
        new(Path.Combine(Path.GetTempPath(), "tinyharness-session-persistence-tests"),
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            Options(),
            client,
            tools ?? new ToolRegistry([]),
            SystemPrompt,
            permissions,
            approver,
            events,
            recorderFactory,
            sessionWriterFactory);

    [Test]
    public async Task SubmitTurn_HistoryEventsMatchPagedJournalItemsFieldForField()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("stored answer"));
        var       events = new TestHostEventSink();
        using var host   = NewHost(client, id => store.CreateWriter(id), events : events);

        var run       = await host.SubmitTurnAsync("question", CancellationToken.None);
        var items     = await store.ReadHistoryItemsAsync(host.Session.Id);
        var liveItems = events.Events.Where(@event => @event.Kind == HostEventKind.HistoryItemCompleted)
                              .Select(@event => TestAssert.TypeOf<SessionHistoryItem>(@event.Payload)).ToArray();

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(items.Select(item => item.Kind), Is.EqualTo(new[] { "user", "final" }));
        // 用户行存储在回合下，查询投影恢复 Run 归属，与实时事件逐字段一致。
        Assert.That(items[0].RunId, Is.EqualTo(run.Id));
        await using (var connection = await store.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT run_id FROM timeline_entry WHERE session_id=$sid AND entry_kind='user'";
            command.Parameters.AddWithValue("$sid", host.Session.Id);
            Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(DBNull.Value));
        }
        var normalizedLive = liveItems
                            .Select(item => JsonSerializer.Serialize(
                                item with
                                {
                                    Summary = string.IsNullOrEmpty(item.Summary) ? null : item.Summary
                                },
                                SessionHistoryJsonContext.Default.SessionHistoryItem))
                            .ToArray();
        var serializedStored = items
                              .Select(item => JsonSerializer.Serialize(
                                  item with { Summary = string.IsNullOrEmpty(item.Summary) ? null : item.Summary },
                                  SessionHistoryJsonContext.Default.SessionHistoryItem))
                              .ToArray();
        Assert.That(normalizedLive, Is.EqualTo(serializedStored));
        Assert.That(items.All(item => item.Sequence > 0 && item.Id.Length > 0), Is.True);
        Assert.That(host.PersistenceWarning, Is.Null);
        Assert.That(host.DisplayWarning, Is.Null);
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_HistoryDisplayFailureIsRedactedAndSeparateFromPersistence()
    {
        using var    store  = await V3TestSessionStore.CreateAsync();
        const string secret = "display-only-secret";
        var          client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("stored answer"));
        var secrets = new Dictionary<string, string> { ["KEY"] = secret };
        using var host = NewHost(client, id => store.CreateWriter(id, secrets),
                                 events : new ThrowOnHistoryItemSink(secret));

        var run   = await host.SubmitTurnAsync("question", CancellationToken.None);
        var items = await store.ReadHistoryItemsAsync(host.Session.Id);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(host.PersistenceWarning, Is.Null);
        Assert.That(host.DisplayWarning, Does.Contain("[REDACTED]"));
        TestAssert.DoesNotContain(secret, host.DisplayWarning!, StringComparison.Ordinal);
        Assert.That(items.Select(item => item.Kind), Is.EqualTo(new[] { "user", "final" }));
        Assert.That(items[^1].Text, Is.EqualTo("stored answer"));
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_PreparationFailureIsSavedAsKnownNotStartedHistoryAfterRestart()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("missing", "{\"token\":\"hidden\"}"));
        client.Enqueue(FakeChatClient.Text("tool unavailable"));
        var host      = NewHost(client, id => store.CreateWriter(id));
        var run       = await host.SubmitTurnAsync("try missing tool", CancellationToken.None);
        var callId    = run.Result!.ToolCalls!.Single().CallId;
        var sessionId = host.Session.Id;
        host.Dispose();

        var items    = await store.ReadHistoryItemsAsync(sessionId);
        var toolItem = items.Single(item => item.Kind == SessionHistoryKind.Tool);
        var snapshot = await store.ReadAsync(sessionId);
        var callFact = snapshot.Turns.Single().Runs.Single().ToolCalls!.Single();

        Assert.That(run.Result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.ToolExecutions, Is.Zero);
        Assert.That(toolItem.CallId, Is.EqualTo(callId));
        Assert.That(callFact.State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(toolItem.PreparationError, Does.Contain("Unknown tool"));
        Assert.That(toolItem.Succeeded, Is.Null);
        Assert.That(toolItem.ExitCode, Is.Null);
        Assert.That(toolItem.ArgumentsJson, Is.EqualTo("{\"token\":\"hidden\"}"));
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_DenialIsSavedImmediatelyAndToolNeverStarts()
    {
        using var ws     = new TestTempDir();
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("write_test", "{\"path\":\"../outside.txt\"}"));
        client.Enqueue(FakeChatClient.Text("permission denied"));
        var tool = new AuditTestTool(ws.Root, "filesystem.write", outside : true);
        var host = NewHost(client, id => store.CreateWriter(id),
                           tools : new ToolRegistry([tool]), permissions : new PermissionEngine(ws.Root, resourcePolicy : new TestResourcePolicy(ws.Root)),
                           approver : new DenyApprover());

        var run       = await host.SubmitTurnAsync("try write", CancellationToken.None);
        var sessionId = host.Session.Id;
        host.Dispose();
        var items    = await store.ReadHistoryItemsAsync(sessionId);
        var denied   = items.Single(item => item.Kind == SessionHistoryKind.Tool);
        var snapshot = await store.ReadAsync(sessionId);
        var callFact = snapshot.Turns.Single().Runs.Single().ToolCalls!.Single();

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(callFact.State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
        Assert.That(denied.Approval, Is.EqualTo("Permission denied by the approver: denied by test"));
        Assert.That(denied.Succeeded, Is.Null);
        Assert.That(denied.ExitCode, Is.Null);
        await using (var conn = await store.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT authorization_status FROM tool_call WHERE session_id = $sid";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("ExplicitlyDenied"));
            cmd.CommandText = "SELECT event_kind, payload_json FROM tool_call_event WHERE session_id = $sid";
            var events = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) events.Add(reader.GetString(0) + ":" + reader.GetString(1));
            Assert.That(string.Join('\n', events), Does.Contain("Permission denied by the approver"));
        }
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_PersistsHostToolPolicyPermissionAndResultAuditInSharedLog()
    {
        using var ws     = new TestTempDir();
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("audit_test", "{}"));
        client.Enqueue(FakeChatClient.Text("done"));
        var tool = new AuditTestTool(ws.Root, "filesystem.read");
        var host = NewHost(client, id => store.CreateWriter(id),
                           tools : new ToolRegistry([tool]), permissions : new PermissionEngine(ws.Root, resourcePolicy : new TestResourcePolicy(ws.Root)),
                           approver : new DenyApprover());

        var run       = await host.SubmitTurnAsync("run read", CancellationToken.None);
        var sessionId = host.Session.Id;
        host.Dispose();

        var items      = await store.ReadHistoryItemsAsync(sessionId);
        var toolItem   = items.Single(item => item.Kind == SessionHistoryKind.Tool);
        var toolEvents = new List<(string Kind, string Payload)>();
        await using (var conn = await store.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT event_kind, payload_json FROM tool_call_event WHERE session_id = $sid";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) toolEvents.Add((reader.GetString(0), reader.GetString(1)));
        }

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(toolItem.Capability, Is.EqualTo("filesystem.read"));
        Assert.That(toolItem.Succeeded, Is.True);
        foreach (var kind in new[] { "Prepared", "Authorized", "ConfirmedResult" })
        {
            using var document = JsonDocument.Parse(toolEvents.Single(e => e.Kind == kind).Payload);
            var payload = document.RootElement;
            Assert.That(payload.GetProperty("executionPolicy").GetString(), Is.EqualTo("backend=test"), kind);
            if (kind == "Prepared")
            {
                Assert.That(payload.GetProperty("capability").GetString(), Is.EqualTo("filesystem.read"));
                Assert.That(payload.GetProperty("summary").GetString(), Is.EqualTo("test operation"));
            }
            else if (kind == "Authorized")
                Assert.That(payload.GetProperty("authorizationStatus").GetString(), Is.EqualTo("NotRequired"));
            else
                Assert.That(payload.GetProperty("succeeded").GetString(), Is.EqualTo("true"));
        }
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_CommitsASnapshotAfterEachFinishedTurn()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("first answer"));
        client.Enqueue(FakeChatClient.Text("second answer"));

        using var host = NewHost(client, id => store.CreateWriter(id));
        var run1 = await host.SubmitTurnAsync("what is this repo?", CancellationToken.None);
        var run2 = await host.SubmitTurnAsync("and why?", CancellationToken.None);

        Assert.That(run1.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run2.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(host.PersistenceWarning, Is.Null);

        var read = await store.ReadAsync(host.Session.Id);
        Assert.That(read.CommitSequence, Is.GreaterThan(2));
        Assert.That(read.Turns.Count, Is.EqualTo(2));
        Assert.That(read.Turns[0].UserInput, Is.EqualTo("what is this repo?"));
        Assert.That(read.Turns[0].Runs.Single().FinalMessage, Is.EqualTo("first answer"));
        Assert.That(read.Turns[0].Runs.Single().Status, Is.EqualTo("Completed"));
        Assert.That(read.Turns[1].UserInput, Is.EqualTo("and why?"));
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_PreservesLocalHistoryAndProtocolWhileAuditStaysRedacted()
    {
        using var    store         = await V3TestSessionStore.CreateAsync();
        const string secret        = "sk-test-secret-value";
        const string numericSecret = "424242";
        const string opaque        = " \n{ \"encrypted_content\" : \"sk-test-secret-value\", \"number\" : 424242 }\n ";
        const string itemId        = "item_sk-test-secret-value_424242";
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["MY_API_KEY"] = secret, ["NUMERIC_SECRET"] = numericSecret
        };
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ReasonedText("reason " + secret, itemId, opaque,
                                                   "answer " + secret + " " + numericSecret));
        client.Enqueue(FakeChatClient.Text("next answer"));
        using var host = NewHost(client, id => store.CreateWriter(id, secrets));
        await host.SubmitTurnAsync("question " + secret + " " + numericSecret, CancellationToken.None);
        await host.SubmitTurnAsync("follow up", CancellationToken.None);
        Assert.That(host.PersistenceWarning, Is.Null);

        var read = await store.ReadAsync(host.Session.Id);
        Assert.That(read.Turns[0].UserInput, Is.EqualTo("question " + secret + " " + numericSecret));
        Assert.That(read.Turns[0].Runs.Single().FinalMessage, Is.EqualTo("answer " + secret + " " + numericSecret));
        var items  = await store.ReadHistoryItemsAsync(host.Session.Id);
        var answer = items.First(item => item.Kind == SessionHistoryKind.Final);
        Assert.That(answer.Text, Is.EqualTo("answer " + secret + " " + numericSecret));
        Assert.That(answer.Reasoning, Is.EqualTo("reason " + secret));
        var conversation = read.Conversation!;
        TestAssert.ContainsAll(m => m.Role    == "User" &&
                                    m.Content == "question " + secret + " " + numericSecret, conversation.Messages);
        var stored          = conversation.Messages.Single(m => m.Content == "answer " + secret + " " + numericSecret);
        var storedReasoning = TestAssert.Single(stored.Reasoning!);
        Assert.That(storedReasoning.ProtectedData, Is.EqualTo(opaque));
        Assert.That(storedReasoning.ItemId, Is.EqualTo(itemId));
        Assert.That(storedReasoning.Text, Is.EqualTo("reason " + secret));
        var sent = client.RequestLog[1].Messages.Single(m => m.Role == ChatRole.Assistant);
        Assert.That(sent.Content, Is.EqualTo(stored.Content));
        var sentReasoning = TestAssert.Single(sent.Reasoning!);
        Assert.That(sentReasoning.ProtectedData, Is.EqualTo(opaque));
        Assert.That(sentReasoning.ItemId, Is.EqualTo(itemId));
        Assert.That(sentReasoning.Text, Is.EqualTo("reason " + secret));
        await using (var conn = await store.OpenConnectionAsync())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json FROM session_control_event WHERE session_id = $sid AND event_kind = 'audit'";
            cmd.Parameters.AddWithValue("$sid", host.Session.Id);
            await using var reader = await cmd.ExecuteReaderAsync();
            var auditCount = 0;
            while (await reader.ReadAsync())
            {
                auditCount++;
                var payload = reader.GetString(0);
                TestAssert.DoesNotContain(secret, payload, StringComparison.Ordinal);
                TestAssert.DoesNotContain(numericSecret, payload, StringComparison.Ordinal);
                TestAssert.DoesNotContain("encrypted_content", payload, StringComparison.Ordinal);
            }
            Assert.That(auditCount, Is.Positive);
        }

        foreach (var item in items)
            TestAssert.DoesNotContain("encrypted_content",
                                      JsonSerializer.Serialize(item,
                                                               SessionHistoryJsonContext.Default.SessionHistoryItem),
                                      StringComparison.Ordinal);
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_FailedTurnIsStillCommittedAtItsBoundary()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient { ThrownError = new InvalidOperationException("model exploded") };

        using var host = NewHost(client, id => store.CreateWriter(id));
        var run = await host.SubmitTurnAsync("please fail", CancellationToken.None);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        var read = await store.ReadAsync(host.Session.Id);
        TestAssert.Single(read.Turns);
        Assert.That(read.Turns[0].Runs.Single().Status, Is.EqualTo("Failed"));
        TestAssert.NotNull(read.Turns[0].Runs.Single().Error);
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_StartupSaveFailureFailsTheTurnBeforeAnyModelRequest()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("answer"));

        using var host = NewHost(client, _ => new ThrowingSessionWriter());
        var       run  = await host.SubmitTurnAsync("anything", CancellationToken.None);

        // 启动事实未可靠保存时按设计不发起模型请求；故障同时以保存警告报告，不静默。
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.IsFinished, Is.True);
        Assert.That(client.Requests, Is.EqualTo(0));
        TestAssert.Contains("disk on fire", run.Result.Error, StringComparison.Ordinal);
        TestAssert.NotNull(host.PersistenceWarning);
        TestAssert.Contains("disk on fire", host.PersistenceWarning, StringComparison.Ordinal);
    }


    [TestCase(false)]
    [TestCase(true)]
    public async Task SubmitTurn_SideEffectExecuteSeesDurableInflightIntentAtACompleteBoundary(
        bool previouslyAcknowledged)
    {
        using var ws    = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync();
        var identity =
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("previous answer"));
        client.Enqueue(FakeChatClient.ToolCall("write", "{}", "call_confirmed"));
        client.Enqueue(FakeChatClient.ToolCall("slow", "{}", "call_inflight"));
        var     write     = new FakeTool("write");
        string? sessionId = null;
        var     gate      = new SnapshotGateTool(token => store.ReadAsync(sessionId!, token));
        using var host = new ChatSessionHost(ws.Root, identity, Options(), client,
                                             new ToolRegistry([write, gate]), SystemPrompt,
                                             permissions : new PermissionEngine(ws.Root),
                                             approver : V3TestSessionStore.AllowAllApprover,
                                             sessionWriterFactory : id => store.CreateWriter(id));
        sessionId = host.Session.Id;
        if (previouslyAcknowledged) host.Session.InspectionAcknowledgedUtc = DateTimeOffset.UtcNow;
        await host.SubmitTurnAsync("previous turn", CancellationToken.None);
        var previous = await store.ReadAsync(sessionId);

        using var        cts    = new CancellationTokenSource();
        using var        wait   = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var              active = host.SubmitTurnAsync("write twice", cts.Token);
        PersistedSession captured;
        try
        {
            // 在 Execute 报告启动前读取快照，模拟该边界崩溃；
            // 捕获内容不受后续结算影响，也不终止进程或重放工具。
            captured = await gate.WaitCapturedAsync(wait.Token);
            Assert.That(active.IsCompleted, Is.False);
            Assert.That(gate.ExecuteCount, Is.EqualTo(1));
            Assert.That(captured.CommitSequence > previous.CommitSequence, Is.True);
            Assert.That(captured.InspectionAcknowledgedUtc, Is.Null);
            TestAssert.NotNull(captured.PendingInspectionReason);
            var inflight = captured.Turns[^1].Runs.Single();
            Assert.That(inflight.Status, Is.Null);
            Assert.That(inflight.FinishedUtc, Is.Null);
            Assert.That(inflight.FinalMessage, Is.Null);
            Assert.That(inflight.Error, Is.Null);
            Assert.That(inflight.NeedsInspection, Is.True);
            Assert.That(captured.Turns[0].Runs.Single().NeedsInspection, Is.False);
            Assert.That(inflight.ToolCalls!.Count, Is.EqualTo(2));
            Assert.That(inflight.ToolCalls[0].State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
            var intent = inflight.ToolCalls[1];
            Assert.That(intent.CallId, Is.EqualTo("call_inflight"));
            Assert.That(intent.ToolName, Is.EqualTo("slow"));
            Assert.That(intent.Capability, Is.EqualTo("filesystem.write"));
            Assert.That(intent.SideEffects, Is.True);
            Assert.That(intent.State, Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));

            var canonical = captured.Conversation!.Messages;
            Assert.That(canonical.Select(m => m.Role).ToArray(),
                        Is.EqualTo(["System", "User", "Assistant", "User", "Assistant", "Tool"]));
            Assert.That(canonical[2].Content, Is.EqualTo("previous answer"));
            Assert.That(TestAssert.Single(canonical[4].ToolCalls!).Id, Is.EqualTo("call_confirmed"));
            Assert.That(canonical[5].ToolCallId, Is.EqualTo("call_confirmed"));
            TestAssert.DoesNotContainAny(m => m.ToolCalls?.Any(c => c.Id == "call_inflight") == true, canonical);
            TestAssert.DoesNotContainAny(m => m.ToolCallId == "call_inflight", canonical);

            var restored = SessionResume.Restore(captured, ws.Root, identity, SystemPrompt);
            Assert.That(restored.RewoundTail, Is.False);
            TestAssert.NotNull(restored.NeedsInspection);
            var unfinished = restored.Session.Turns[^1].Runs.Single();
            Assert.That(unfinished.IsFinished, Is.False);
            Assert.That(unfinished.Result, Is.Null);
            Assert.That(unfinished.FinishedUtc, Is.Null);
            Assert.That(unfinished.ExecutionRecords![1].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(ChatHistoryInvariants.LastCompleteBoundary(restored.Context.Messages),
                        Is.EqualTo(restored.Context.Messages.Count));

            var nextClient = new FakeChatClient();
            nextClient.Enqueue(FakeChatClient.ToolCall("write", "{}", "call_new"));
            nextClient.Enqueue(FakeChatClient.Text("blocked after crash"));
            var nextWrite = new FakeTool("write");
            using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), nextClient,
                                                    new ToolRegistry([nextWrite]), SystemPrompt,
                                                    needsInspection : restored.NeedsInspection);
            Assert.That(resumed.InspectionPending, Is.True);
            // 旧会话（无审批模式选择且有历史运行）恢复即迁移待确认（D9）：确认前禁止模型工具执行；
            // 确认迁移后由既有 NeedsInspection 检查阻断接管非只读拒绝。
            await resumed.ConfirmPermissionMigrationAsync(SessionApprovalMode.HumanApproval);
            Assert.That(resumed.Session.PermissionMigrationPending, Is.False);
            var blocked = await resumed.SubmitTurnAsync("continue after crash", CancellationToken.None);
            Assert.That(blocked.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(nextWrite.ExecuteCount, Is.EqualTo(0));
            TestAssert.Contains("pending inspection", TestAssert.Single(blocked.Result.ToolCalls!).Approval,
                                StringComparison.Ordinal);
        }
        finally
        {
            cts.Cancel();
            await active;
        }

        var terminal = await store.ReadAsync(sessionId);
        Assert.That(terminal.CommitSequence > captured.CommitSequence, Is.True);
        Assert.That(terminal.Turns[^1].Runs.Single().Status, Is.EqualTo(nameof(AgentStatus.Cancelled)));
        // 结算不得修改已捕获的中断快照或补造终态。
        Assert.That(captured.Turns[^1].Runs.Single().Status, Is.Null);
        Assert.That(captured.Turns[^1].Runs.Single().ToolCalls![1].State,
                    Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        store.AssertNoLegacyArtifacts();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SubmitTurn_CheckpointFailureNeverExecutesTheSideEffectAndRecordsKnownNotStarted(bool persistent)
    {
        using var ws    = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync();
        var identity =
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("write", "{}"));
        var tool = new FakeTool("write");
        var intentFaults = 0;
        SessionContentStoreWriter CreateWriter(string id)
        {
            var writer = store.CreateRawWriter(id);
            writer.BeforeCommitFaultHook = (connection, transaction) =>
            {
                if (persistent && intentFaults > 0) throw new IOException("disk on fire");

                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "SELECT 1 FROM tool_call WHERE session_id = $sid AND lifecycle = 'IntentCommitted'";
                cmd.Parameters.AddWithValue("$sid", id);
                if (cmd.ExecuteScalar() is null) return;
                intentFaults++;
                throw new IOException("disk on fire");
            };
            return writer;
        }

        using var host = new ChatSessionHost(ws.Root, identity, Options(), client,
                                             new ToolRegistry([tool]), SystemPrompt,
                                             permissions : new PermissionEngine(ws.Root),
                                             approver : V3TestSessionStore.AllowAllApprover,
                                             sessionWriterFactory : CreateWriter);

        var run = await host.SubmitTurnAsync("write only after durable intent", CancellationToken.None);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.IsFinished, Is.True);
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(0));
        Assert.That(tool.ExecuteCount, Is.EqualTo(0));
        Assert.That(client.Requests, Is.EqualTo(1));
        TestAssert.Contains("not reliably saved", run.Result.Error, StringComparison.Ordinal);
        Assert.That(intentFaults, Is.EqualTo(1), run.Result.Error);
        Assert.That(run.Result.Error, Does.Contain("disk on fire"));
        var record = TestAssert.Single(run.Result.ToolCalls!);
        Assert.That(record.SideEffects, Is.True);
        Assert.That(record.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(host.InspectionPending, Is.False);
        Assert.That(host.Session.PendingInspectionReason, Is.Null);
        if (persistent)
            TestAssert.NotNull(host.PersistenceWarning);
        else
        {
            Assert.That(host.PersistenceWarning, Is.Null);
            var saved = await store.ReadAsync(host.Session.Id);
            var persisted = saved.Turns.Single().Runs.Single();
            Assert.That(persisted.ToolCalls!.Single().State, Is.EqualTo(nameof(ToolCallExecutionState.KnownNotStarted)));
            Assert.That(persisted.NeedsInspection, Is.False);
        }
        store.AssertNoLegacyArtifacts();
    }

    [Test]
    public async Task SubmitTurn_PersistenceWarningIsClearedByTheNextSuccessfulCommit()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("first answer"));
        client.Enqueue(FakeChatClient.Text("second answer"));

        using var host = NewHost(client, _ => new FlakySessionWriter(store));
        await host.SubmitTurnAsync("first", CancellationToken.None);
        TestAssert.NotNull(host.PersistenceWarning);
        TestAssert.Contains("flaky storage", host.PersistenceWarning, StringComparison.Ordinal);

        await host.SubmitTurnAsync("second", CancellationToken.None);
        Assert.That(host.PersistenceWarning, Is.Null);

        var read = await store.ReadAsync(host.Session.Id);
        Assert.That(read.CommitSequence, Is.EqualTo(8));
        Assert.That(read.Turns.Count, Is.EqualTo(2));
        store.AssertNoLegacyArtifacts();
    }

    private sealed class ThrowOnHistoryItemSink(string secret) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Kind == HostEventKind.HistoryItemCompleted)
                throw new InvalidOperationException("display failed: " + secret);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DenyApprover : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Denied("denied by test"));
    }

    private sealed class AuditTestTool(string workspaceRoot, string capability, bool outside = false) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = capability == "filesystem.read" ? "audit_test" : "write_test",
            Description = "Test tool for persistent audit coverage.",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName        = Definition.Name,
            CallId          = call.Id,
            Arguments       = new JsonObject(),
            Capability      = capability,
            Summary         = "test operation",
            TargetPaths     = outside
                ? [Path.Combine(Path.GetDirectoryName(workspaceRoot)!, "outside.txt")]
                : [Path.Combine(workspaceRoot, "file.txt")],
            ExecutionPolicy = "backend=test"
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return Task.FromResult(new ToolResult { Succeeded = true, Content = "executed", ExitCode = 0 });
        }
    }

    private sealed class SnapshotGateTool(Func<CancellationToken, Task<PersistedSession>> readSnapshot) : ITool
    {
        private readonly TaskCompletionSource<PersistedSession> _captured =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name = "slow", Description = "Capture durable intent", Parameters = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName   = Definition.Name, CallId     = call.Id, Arguments = new JsonObject(),
            Capability = "filesystem.write", Summary = "slow()"
        };

        public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            _captured.TrySetResult(await readSnapshot(cancellationToken));
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new ToolResult { Succeeded = true, Content = "unreachable" };
        }

        public Task<PersistedSession> WaitCapturedAsync(CancellationToken token) => _captured.Task.WaitAsync(token);
    }

    private sealed class ThrowingSessionWriter : ISessionStoreWriter
    {
        public string SnapshotPath => throw new NotSupportedException();

        public long CommitSequence => 0;

        public Task CommitAsync(
            ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
            throw new SessionStoreException("disk on fire");

        public void Dispose()
        {
        }
    }

    /// <summary>
    ///     <para>第三次提交（首个回合的终态保存）失败的写入端；验证保存失败转为警告并由下一次成功提交清除。</para>
    ///     <para>Fails the third CommitAsync call (the first turn's terminal save); the failure becomes a warning cleared by the next successful commit.</para>
    /// </summary>
    private sealed class FlakySessionWriter(V3TestSessionStore store) : ISessionStoreWriter
    {
        private int                         _commits;
        private SessionContentLockedWriter? _writer;

        public string SnapshotPath => _writer?.SnapshotPath ?? throw new NotSupportedException();

        public long CommitSequence => _writer?.CommitSequence ?? 0;

        public IRunRecorder? CreateRunRecorder(
            string sessionId, string turnId, string runId,
            Func<CancellationToken, Task> commitInitialContext,
            Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted)
        {
            _writer ??= store.CreateWriter(sessionId);
            return _writer.CreateRunRecorder(sessionId, turnId, runId, commitInitialContext, historyItemCommitted);
        }

        public async Task CommitAsync(
            ChatSession session, ConversationContext context, CancellationToken cancellationToken)
        {
            // v3 增量路径下首回合含启动提交与 recorder 初始上下文提交，第 3 次 CommitAsync 为首个终态收尾，注入一次落盘故障。
            if (++_commits == 3)
                throw new SessionStoreException("flaky storage");

            _writer ??= store.CreateWriter(session.Id);
            await _writer.CommitAsync(session, context, cancellationToken);
        }

        public void Dispose() => _writer?.Dispose();
    }
}
