using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Core.Models.Session;
using static TinyHarness.Tests.SessionStorage.R5.MigrationImportTests;
using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;

namespace TinyHarness.Tests.SessionStorage.R5;

[Platform("Win")]
public class MigrationReconciliationTests
{
    private sealed class OfflineGuard : IChatCompletionClient, ITool
    {
        internal int ModelCalls { get; private set; }
        internal int ToolCalls { get; private set; }
        public ToolDefinition Definition { get; } = new()
        {
            Name = "read_file", Description = "Offline guard", Parameters = new() { ["type"] = "object" }
        };

        public IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request, CancellationToken token)
        {
            ModelCalls++;
            throw new InvalidOperationException("Unexpected model call.");
        }

        public ToolPreparation Prepare(ChatToolCall call)
        {
            ToolCalls++;
            throw new InvalidOperationException("Unexpected tool preparation.");
        }

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken token)
        {
            ToolCalls++;
            throw new InvalidOperationException("Unexpected tool execution.");
        }
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task SourceAndResumedContentAgree(ChatApiKind protocol)
    {
        using var one = new TestTempDir();
        using var two = new TestTempDir();
        var path = Seed(one.Root, protocol: protocol);
        var audit = new AuditRecord
        {
            Kind = "model.request", RunId = "run", TimestampUtc = Now,
            ModelRequest = new ModelRequestProgress(1, false, 100, "ok")
            {
                InputTokens = 394908, CachedInputTokens = 393728, OutputTokens = 308, ReasoningTokens = 309
            }
        };
        var usage = new AuditRecord { Kind = "model_usage", RunId = "run", TimestampUtc = Now, InputTokens = 394908, OutputTokens = 308 };
        var calls = Enumerable.Range(0, 3).Select(i => LegacyConversionTests.Read($"id{i}") with
        {
            CallId = $"call{i}", State = "KnownNotStarted", NotStartedReason = "cancelled"
        }).ToArray();
        var checkpoint = new SessionLogCheckpoint(new() { Summary = "prior turn" }, true, 1, 2);
        File.AppendAllText(path, Line(Batch(3, LegacyConversionTests.Run(calls),
            ("audit", JsonSerializer.SerializeToElement(audit, PersistenceJsonContext.Default.AuditRecord)),
            ("audit", JsonSerializer.SerializeToElement(usage, PersistenceJsonContext.Default.AuditRecord)),
            ("compaction-checkpoint", JsonSerializer.SerializeToElement(checkpoint, Json.SessionLogCheckpoint)))));
        File.Copy(path, Path.Combine(two.Root, Path.GetFileName(path)));
        var guard = new OfflineGuard();
        var old = await SessionStoreReader.ReadLogProjectionAsync(one.Root, Store, default);
        var restored = SessionResume.Restore(old!, one.Root, "system");
        using var host = new ChatSessionHost(restored.Session, restored.Context,
                                             new AgentOptions { Model = "test", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
                                             guard, new ToolRegistry([guard]), "system");
        File.WriteAllText(Path.Combine(two.Root, Store + ".lock"), "");
        PreflightTests.CreateDatabase(two.Root, false, "");
        await SessionContentMigrationImporter.ImportAsync(one.Root, default);
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(two.Root, default, cut: p =>
        {
            if (p == "after") throw new IOException();
        }));
        await SessionContentMigrationImporter.ImportAsync(two.Root, default);
        foreach (var root in new[] { one.Root, two.Root })
        {
            Assert.That(Sql(root, "SELECT count(*) FROM model_request WHERE raw_output_tokens=308 AND raw_reasoning_tokens=309"),
                        Is.EqualTo(1));
            Assert.That(Sql(root, "SELECT count(*) FROM context_checkpoint"), Is.EqualTo(1));
            Assert.That(Sql(root, "SELECT count(*) FROM tool_call WHERE outcome='KnownNotStarted' AND ui_result_content_id IS NULL"),
                        Is.EqualTo(3));
        }
        const string ledger = "SELECT group_concat(payload_sha256,'|' ORDER BY commit_position) FROM commit_batch";
        Assert.That(Sql(one.Root, ledger), Is.EqualTo(Sql(two.Root, ledger)));
        // 核验离线双协议请求投影与恢复链全程零模型调用、零工具执行。
        foreach (var api in new[] { ChatApiKind.ChatCompletions, ChatApiKind.Responses })
        {
            var req = new ChatCompletionRequest { Model = "test", Messages = restored.Context.BuildRequestView(null) };
            Assert.That(MicrosoftAiChatClient.ProjectMessagesForProtocol(req, api), Is.Not.Empty);
        }
        Assert.That((guard.ModelCalls, guard.ToolCalls), Is.EqualTo((0, 0)));
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task MigratedLegacySessionWithoutModelSelectionPreservesInitialModelAcrossResumeCatalogSwitchAndReimport(
        ChatApiKind protocol)
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var initialModel = new SessionModelIdentity("legacy-model", "https://legacy-provider.invalid/v1", protocol);
        PreflightTests.CreateDatabase(dir.Root, false, "");
        File.WriteAllText(Path.Combine(dir.Root, Store + ".lock"), "");
        var path = Path.Combine(dir.Root, Store + SessionStoreWriter.LogFileSuffix);
        var identity = new SessionLogIdentity(Store, ws.Root, initialModel, Now);
        File.WriteAllText(
            path,
            Line(Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)))) +
            Line(Batch(2,
                ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "hello", Now), Json.SessionLogTurn)),
                ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn", new()
                {
                    Id = "run", StartedUtc = Now, FinishedUtc = Now.AddSeconds(1),
                    Status = "Completed", FinalMessage = "world", Steps = 1
                }), Json.SessionLogRun)),
                Message("System", "system"),
                Message("User", "hello"),
                Message("Assistant", "world"))));

        // 中断续作 + 重复导入 + 正式切换至生产 S7。
        var cuts = 0;
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut : p =>
        {
            if (p == "after" && ++cuts == 1) throw new IOException("stop-after-identity");
        }));
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        await SessionContentCutover.SwitchAsync(dir.Root, default);

        const string initialAuditSql =
            "SELECT count(*) FROM session_control_event WHERE session_id='" + Store +
            "' AND event_kind='audit' AND instr(payload_json,'session.initial-model')>0";
        Assert.That(Sql(dir.Root, initialAuditSql), Is.EqualTo(1L));
        Assert.That(Sql(dir.Root, "SELECT commit_position FROM session_control_event WHERE session_id='" + Store +
                                  "' AND event_kind='audit' AND instr(payload_json,'session.initial-model')>0"),
                    Is.EqualTo(1L));

        var runtime = await SessionStoreRuntime.OpenExistingAsync(dir.Root, default);
        var resumed = await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(runtime.Database, Store, default);
        Assert.That(resumed.Model, Is.EqualTo(initialModel));
        Assert.That(resumed.ModelSelections, Is.Empty);

        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, Store, default);
        Assert.That(catalog.Metadata.Model, Is.EqualTo(initialModel));
        Assert.That(catalog.Metadata.ModelSelections, Is.Empty);

        // 迁移后切换至另一端点与协议并提交新选择，再重开核对初始模型身份不被首次后续选择覆盖。
        var switchedProtocol = protocol == ChatApiKind.Responses ? ChatApiKind.ChatCompletions : ChatApiKind.Responses;
        var switchedModel = new SessionModelIdentity("switched-model", "https://switched-provider.invalid/v1", switchedProtocol);
        var restored = SessionResume.Restore(resumed, ws.Root, "system");
        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        using (var writer = await SessionContentStoreWriter.OpenExistingAsync(store, Store, null, ownsStore : false, default))
        using (var host = new ChatSessionHost(restored.Session, restored.Context,
                                              new AgentOptions { Model = initialModel.ModelId, MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
                                              new OfflineGuard(), new ToolRegistry([]), "system",
                                              sessionWriter : writer))
        {
            await host.ChangeModelAsync(
                new SessionModelBinding(switchedModel, new OfflineGuard(), new Core.Models.Context.ContextOptions { ContextWindowTokens = 64_000 },
                                        null, "switched-profile|cred:test", "switched-profile", null, false, null, null),
                default);
        }

        var reopened = await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(runtime.Database, Store, default);
        Assert.That(reopened.Model, Is.EqualTo(initialModel));
        Assert.That(reopened.ModelSelection?.Model, Is.EqualTo(switchedModel));

        var catalogAfterSwitch = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, Store, default);
        Assert.That(catalogAfterSwitch.Metadata.Model, Is.EqualTo(initialModel));
        Assert.That(catalogAfterSwitch.Metadata.ModelSelections.Last().Model, Is.EqualTo(switchedModel));
        Assert.That(Sql(dir.Root, initialAuditSql), Is.EqualTo(1L));
    }

    [Test]
    public async Task MigrationAndReconciliationEmitZeroHttpModelRequestsAndZeroToolSideEffects()
    {
        using var dir = new TestTempDir();
        using var sentinelDir = new TestTempDir();
        using var server = new MockSseServer();
        try
        {
            server.Start();
        }
        catch (System.Net.HttpListenerException)
        {
            Assert.Ignore("Loopback HttpListener requires host privileges outside restricted sandbox.");
        }

        // 将会话模型端点指向本地零请求陷阱，并写入真实 write_file 协议调用与哨兵路径参数，验证迁移与对账绝不触发 HTTP 或工具执行。
        PreflightTests.CreateDatabase(dir.Root, false, "");
        File.WriteAllText(Path.Combine(dir.Root, Store + ".lock"), "");
        var path = Path.Combine(dir.Root, Store + SessionStoreWriter.LogFileSuffix);
        var sentinelFile = Path.Combine(sentinelDir.Root, "should-not-exist.txt");
        var argsJson = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["path"]    = "should-not-exist.txt",
            ["content"] = "written-by-tool"
        });
        var identity = new SessionLogIdentity(Store, sentinelDir.Root, new("trap-model", server.BaseUrl, ChatApiKind.Responses), Now);
        var call = new PersistedToolCallRecord
        {
            CallId = "c1", InvocationId = "inv-1", ToolName = "write_file",
            Capability = "filesystem.write", SideEffects = true, Summary = "write sentinel",
            State = "UnknownResult"
        };
        var assistantCallMsg = ("message", JsonSerializer.SerializeToElement(
            new SessionLogMessage(new()
            {
                Role      = "Assistant",
                Content   = "Writing sentinel file.",
                ToolCalls = [new PersistedToolCall("c1", "write_file", argsJson)]
            }), Json.SessionLogMessage));
        var toolResultMsg = ("message", JsonSerializer.SerializeToElement(
            new SessionLogMessage(new()
            {
                Role       = "Tool",
                Name       = "write_file",
                ToolCallId = "c1",
                Content    = "recorded-tool-result"
            }), Json.SessionLogMessage));
        var intent = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "trap", true), Json.SessionLogSessionState));
        File.WriteAllText(path,
            Line(Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)))) +
            Line(Batch(2, ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "go", Now), Json.SessionLogTurn)),
                ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn", new() { Id = "run", StartedUtc = Now, ToolCalls = [call] }), Json.SessionLogRun)),
                intent, Message("System", "sys"), Message("User", "go"), assistantCallMsg, toolResultMsg)));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        Assert.That(server.Requests, Is.Empty);
        Assert.That(Sql(dir.Root, "SELECT b.body_text FROM tool_call tc JOIN content_blob b ON b.session_id=tc.session_id AND b.content_id=tc.arguments_content_id WHERE tc.invocation_id='inv-1'"),
                    Is.EqualTo(argsJson));
        Assert.That(File.Exists(sentinelFile), Is.False);

        // 正向对照：用同一份已落盘参数执行真实 write_file 工具，证明哨兵机制能够可靠检测到实际写入。
        var realTool = new WriteFileTool(new TinyHarness.Core.Services.Runtime.Workspace(sentinelDir.Root));
        var prep = realTool.Prepare(new ChatToolCall("c1", "write_file", argsJson));
        var res = await realTool.ExecuteAsync(prep, default);
        Assert.That(res.Succeeded, Is.True);
        Assert.That(File.Exists(sentinelFile), Is.True);
    }

    [TestCase("UPDATE store_meta SET value='[]' WHERE key GLOB 'content_migration_v1.mapping.*'")]
    [TestCase("UPDATE store_meta SET value=replace(value,'\"digest\":\"','\"digest\":\"0') WHERE key GLOB 'content_migration_v1.mapping.*'")]
    [TestCase("UPDATE session SET title='changed'")]
    [TestCase("INSERT INTO session_order VALUES('aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa',2)")]
    public async Task TargetConflict(string sql)
    {
        using var dir = new TestTempDir();
        Seed(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Sql(dir.Root, sql);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
    }

    [Test]
    public async Task ReconcilerCatchesOmittedStandaloneTimelineEntryOrPatchFile()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var patchCall = new PersistedToolCallRecord
        {
            CallId = "p1", InvocationId = "inv-p1", ToolName = "apply_patch",
            Capability = "filesystem.write", SideEffects = true, Summary = "patch",
            State = "UnknownResult"
        };
        var intent = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "risk", true), Json.SessionLogSessionState));
        var patchHistory = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 4, 0), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "p1", InvocationId = "inv-p1",
            ToolName = "apply_patch", Capability = "filesystem.write", Summary = "patch",
            State = "ConfirmedResult", Succeeded = true, Text = "ok",
            PatchChanges = [new PatchChange("x.cs", PatchChange.CreateOperation, "+x", PatchChange.ConfirmedState)]
        };
        var extraDisplay = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 4, 1), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Process, Text = "extra display"
        };
        File.AppendAllText(path, Line(Batch(3, LegacyConversionTests.Run(patchCall), intent)));
        File.AppendAllText(path, Line(Batch(4,
            ("history", JsonSerializer.SerializeToElement(patchHistory, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("history", JsonSerializer.SerializeToElement(extraDisplay, SessionHistoryJsonContext.Default.SessionHistoryItem)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        // 人为删掉一条独立展示行，验证独立对账器真正捕获并拒绝（不依赖循环重放）。
        var extraId = SessionStoreWriter.RecordId(Store, 4, 1);
        Sql(dir.Root, $"DELETE FROM timeline_entry WHERE display_entry_id='{extraId}'");
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
    }

    [TestCase("extra-timeline")]
    [TestCase("swap-timeline-order")]
    [TestCase("tamper-tool-exit-code")]
    [TestCase("tamper-span-offset")]
    public async Task ReconcilerCatchesBidirectionalTimelineToolResultAndSpanTampering(string mode)
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var call = LegacyConversionTests.Read("inv-1") with { CallId = "c1", State = "ConfirmedResult" };
        var histTool = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 3, 1), Sequence = 3, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "c1", InvocationId = "inv-1", ToolName = "read_file",
            Capability = "filesystem.read", Summary = "read", State = "ConfirmedResult", Succeeded = true,
            Text = "tool-ui-body", Stdout = "out-1", ExitCode = 0
        };
        var histProc1 = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 4, 0), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Process, Text = "proc-1"
        };
        var histProc2 = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 4, 1), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Final, Text = "final-2"
        };
        var cp = new SessionLogCheckpoint(new Core.Models.Context.CompactionState
        {
            Summary = "summary",
            RetainedUserMessages = [new Core.Models.Context.RetainedUserMessage(1, "hello")]
        }, true, 1, 2);

        File.AppendAllText(path, Line(Batch(3, LegacyConversionTests.Run(call),
            ("history", JsonSerializer.SerializeToElement(histTool, SessionHistoryJsonContext.Default.SessionHistoryItem)))));
        File.AppendAllText(path, Line(Batch(4,
            ("history", JsonSerializer.SerializeToElement(histProc1, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("history", JsonSerializer.SerializeToElement(histProc2, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("compaction-checkpoint", JsonSerializer.SerializeToElement(cp, Json.SessionLogCheckpoint)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        switch (mode)
        {
            case "extra-timeline":
                Sql(dir.Root, $"INSERT INTO timeline_entry(session_id,display_entry_id,first_commit_position,first_event_index,last_settled_commit_position,row_version,turn_id,run_id,entry_kind) VALUES('{Store}','extra-rogue',1,99,1,1,'turn','run','process')");
                break;
            case "swap-timeline-order":
                var id1 = SessionStoreWriter.RecordId(Store, 4, 0);
                var id2 = SessionStoreWriter.RecordId(Store, 4, 1);
                Sql(dir.Root, $"DELETE FROM timeline_entry WHERE display_entry_id IN ('{id1}','{id2}'); " +
                              $"INSERT INTO timeline_entry(session_id,display_entry_id,first_commit_position,first_event_index,last_settled_commit_position,row_version,turn_id,run_id,entry_kind) VALUES('{Store}','{id2}',4,10,4,1,'turn','run','final'),('{Store}','{id1}',4,11,4,1,'turn','run','process')");
                break;
            case "tamper-tool-exit-code":
                Sql(dir.Root, "UPDATE tool_call SET exit_code=42 WHERE invocation_id='inv-1'");
                break;
            case "tamper-span-offset":
                Sql(dir.Root, "UPDATE context_checkpoint_retained_span SET start_offset=1 WHERE protocol_index=1");
                break;
        }

        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
    }

    [TestCase("confirmed-output-incomplete", "UPDATE tool_call SET output_incomplete=1 WHERE invocation_id='inv-ok'")]
    [TestCase("confirmed-output-warning", "UPDATE tool_call SET output_warning='rogue' WHERE invocation_id='inv-ok'")]
    [TestCase("unknown-exit-code", "UPDATE tool_call SET exit_code=1 WHERE invocation_id='inv-unk'")]
    [TestCase("unknown-timed-out", "UPDATE tool_call SET timed_out=1 WHERE invocation_id='inv-unk'")]
    [TestCase("unknown-output-truncated", "UPDATE tool_call SET output_truncated=1 WHERE invocation_id='inv-unk'")]
    [TestCase("not-started-timed-out", "UPDATE tool_call SET timed_out=1 WHERE invocation_id='inv-ns'")]
    [TestCase("not-started-output-incomplete", "UPDATE tool_call SET output_incomplete=1 WHERE invocation_id='inv-ns'")]
    [TestCase("not-started-output-warning", "UPDATE tool_call SET output_warning='rogue' WHERE invocation_id='inv-ns'")]
    public async Task ReconcilerCatchesTerminalFlagTamperingAcrossAllOutcomes(string _, string sql)
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var okCall = LegacyConversionTests.Read("inv-ok") with { CallId = "c-ok", State = "ConfirmedResult" };
        var unkCall = new PersistedToolCallRecord
        {
            CallId = "c-unk", InvocationId = "inv-unk", ToolName = "write_file",
            Capability = "filesystem.write", SideEffects = true, Summary = "write", State = "UnknownResult"
        };
        var nsCall = LegacyConversionTests.Read("inv-ns") with
        {
            CallId = "c-ns", State = "KnownNotStarted", NotStartedReason = "cancelled"
        };
        var intent = ("session-state", JsonSerializer.SerializeToElement(
            new SessionLogSessionState(null, "risk", true), Json.SessionLogSessionState));
        var okHist = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 3, 2), Sequence = 3, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "c-ok", InvocationId = "inv-ok", ToolName = "read_file",
            Capability = "filesystem.read", Summary = "read", State = "ConfirmedResult", Succeeded = true, Text = "ok", ExitCode = 0
        };
        var unkHist = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 3, 3), Sequence = 3, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "c-unk", InvocationId = "inv-unk", ToolName = "write_file",
            Capability = "filesystem.write", Summary = "write", State = "UnknownResult", Succeeded = null,
            Text = "partial", OutputIncomplete = true, OutputWarning = "interrupted"
        };
        File.AppendAllText(path, Line(Batch(3, LegacyConversionTests.Run(okCall, unkCall, nsCall), intent,
            ("history", JsonSerializer.SerializeToElement(okHist, SessionHistoryJsonContext.Default.SessionHistoryItem)),
            ("history", JsonSerializer.SerializeToElement(unkHist, SessionHistoryJsonContext.Default.SessionHistoryItem)))));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        Sql(dir.Root, sql);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
    }

    [Test]
    public async Task MissingOriginal()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 32, new string('a', 64), 1, 1);
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]);
        var record = new SessionImageInputFact(SessionImageInputFact.SchemaName, "turn", "edit", 0, input).ToRecord();
        File.AppendAllText(path, Line(Batch(3, (record.Kind, record.Payload), Message("User", input.ValidateAndGetText()))));
        await Assert.CatchAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
    }
}
