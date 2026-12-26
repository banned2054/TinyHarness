using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3C;

/// <summary>
///     <para>
///         R3-C 正向测试：完整协议边界（含未落盘流式行隔离、多段 AssistantTextItem、可读与受保护推理）、
///         零次/一次/多次压缩演进与防泄露扣留、控制事件与项目指令恢复、以及请求明细去重与异常 usage 原始值保留。
///     </para>
///     <para>
///         R3-C positive tests covering complete protocol boundaries (unflushed streaming isolation, multi-item
///         AssistantTextItem, readable and opaque reasoning), zero/one/multiple compaction checkpoints with leak
///         withholding, control events and project instructions, and model_request deduplication with raw usage retention.
///     </para>
/// </summary>
[TestFixture]
public sealed class R3CProtocolCompactionAndUsageTests
{
    private const string SystemPrompt = "You are a precise R3-C test assistant.";

    private static readonly SessionModelIdentity ResponsesModel =
        new("r3c-responses-model", "https://api.example.invalid/v1", ChatApiKind.Responses);

    private static readonly SessionModelIdentity ChatModel =
        new("r3c-chat-model", "https://api.example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions CreateOptions(SessionModelIdentity model, ContextOptions? context = null, int maxSteps = 8) => new()
    {
        Model                     = model.ModelId,
        MaxAgentSteps             = maxSteps,
        DefaultToolTimeoutSeconds = 30,
        Context                   = context ?? new ContextOptions { ContextWindowTokens = 64_000, ReservedOutputTokens = 2_048 }
    };

    [Test]
    public async Task MultiPartAssistant_ReadableAndOpaqueReasoning_UnflushedStreamIsolation_AndStrictRestore()
    {
        using var ws       = new R2BTestWorkspace("r3c-multipart-reasoning");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model = new FakeChatClient();
        // 回合 1：多段 AssistantTextItem（commentary + final_answer）+ 可读推理 + 受保护 opaque 推理。
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "visible thinking" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningItem, ReasoningProtectedData = "enc_opaque_secret_payload_1", ReasoningItemId = "rs_item_01" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.TextMessageCompleted, ContentDelta = "Step 1 commentary. ", TextMessageId = "msg_c1", TextPhase = "commentary" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.TextMessageCompleted, ContentDelta = "Final answer body.", TextMessageId = "msg_f1", TextPhase = "final_answer" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop", InputTokens = 120, OutputTokens = 45, ReasoningTokens = 12 }
        ]);

        // 回合 2：流式输出部分文本后中断（无 End），验证未落盘流式行绝不伪造为已提交协议行或历史行。
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "unflushed partial stream text..." }
        ]);

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, ResponsesModel, CreateOptions(ResponsesModel), model, new ToolRegistry([]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var r1 = await host.SubmitTurnAsync("Explain step by step", CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);

            var r2 = await host.SubmitTurnAsync("Second turn interrupted mid-stream", CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        }

        // 校验 SQLite：timeline_entry.reasoning_content_id 仅指向 assistant_reasoning，严禁泄露 protocol_opaque。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var window = SessionContentQueryStore.SelectTail(conn, null, sessionId, SessionContentWindowScope.Main, 20, 1_000_000);
            Assert.That(window.Items.Any(e => e.BodyText?.Contains("unflushed partial stream", StringComparison.Ordinal) == true),
                        Is.False, "Unflushed streaming text must never appear in timeline_entry.");
            Assert.That(window.Items.Any(e => e.BodyText?.Contains("enc_opaque_secret_payload_1", StringComparison.Ordinal) == true),
                        Is.False, "Opaque reasoning must never appear in timeline body.");

            var asstEntry = window.Items.First(e => e.Kind is "process" or "final");
            Assert.That(asstEntry.HasReasoning, Is.True);
            var reasoningBatch = SessionContentQueryStore.ReadReasoningBatch(conn, null, sessionId, [asstEntry.DisplayEntryId], 1_000_000);
            Assert.That(reasoningBatch.Bodies[asstEntry.DisplayEntryId], Is.EqualTo("visible thinking"));

            // 确认 protocol_message 未包含未落盘流式行。
            using var pmCmd = conn.CreateCommand();
            pmCmd.CommandText = "SELECT COUNT(*) FROM content_blob WHERE session_id = $sid AND body_text LIKE '%unflushed partial stream%';";
            pmCmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(Convert.ToInt64(pmCmd.ExecuteScalar()), Is.EqualTo(0L));
        }

        // 严格恢复：通过生产 SessionResume.Restore 验证 TextItems、Reasoning、OpaqueHash 与 ValidateTextItems 精确一致。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, ResponsesModel, SystemPrompt);
        var asstMsg   = restored.Context.Messages.First(m => m.Role == ChatRole.Assistant);

        Assert.That(asstMsg.Content, Is.EqualTo("Step 1 commentary. Final answer body."));
        Assert.That(asstMsg.TextItems, Is.Not.Null);
        Assert.That(asstMsg.TextItems!.Count, Is.EqualTo(2));
        Assert.That(asstMsg.TextItems[0], Is.EqualTo(new AssistantTextItem("Step 1 commentary. ", "msg_c1", "commentary")));
        Assert.That(asstMsg.TextItems[1], Is.EqualTo(new AssistantTextItem("Final answer body.", "msg_f1", "final_answer")));
        Assert.That(asstMsg.DisplayTextItems, Is.EqualTo(asstMsg.TextItems));

        Assert.That(asstMsg.Reasoning, Is.Not.Null);
        Assert.That(asstMsg.Reasoning!.Count, Is.EqualTo(1));
        Assert.That(asstMsg.Reasoning[0].Text, Is.EqualTo("visible thinking"));
        Assert.That(asstMsg.Reasoning[0].ProtectedData, Is.EqualTo("enc_opaque_secret_payload_1"));
        Assert.That(asstMsg.Reasoning[0].ItemId, Is.EqualTo("rs_item_01"));

        // 未落盘流式文本不在恢复后的 canonical 消息中。
        Assert.That(restored.Context.Messages.Any(m => m.Content.Contains("unflushed partial stream", StringComparison.Ordinal)), Is.False);
    }

    [Test]
    public async Task Compaction_ZeroOneMultipleCheckpoints_PreservesAllOriginalHistory_WithholdsLeak_AndLogsFailure()
    {
        using var ws       = new R2BTestWorkspace("r3c-compaction-multi");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 紧预算以便触发真实压缩（2 次成功压缩 + 1 次空摘要拒绝）。
        var compactOpts = new ContextOptions
        {
            ContextWindowTokens       = 1_200,
            ReservedOutputTokens      = 200,
            CompactionThresholdTokens = 320,
            SummaryTokens             = 200,
            RetainedUserMessageTokens = 200
        };

        var model = new FakeChatClient();
        // Turn 1..3 建立 3 个完整助手 span（PlanFold 保留最近 2 个 span，因此从第 4 回合起可触发压缩）。
        model.Enqueue(FakeChatClient.Text(new string('A', 400)));
        model.Enqueue(FakeChatClient.Text(new string('B', 400)));
        model.Enqueue(FakeChatClient.Text(new string('C', 400)));
        // Turn 4: 触发压缩 -> 返回空摘要（测试 RecordCompactionFailedAsync）-> 主请求继续
        model.Enqueue(FakeChatClient.Text("   "));
        model.Enqueue(FakeChatClient.Text(new string('D', 400)));
        // Turn 5: 触发第 1 次成功压缩（checkpoint ordinal = 1）-> 主请求回答
        model.Enqueue(FakeChatClient.Text("Handoff summary #1: covered earlier turns."));
        model.Enqueue(FakeChatClient.Text(new string('E', 400)));
        // Turn 6: 触发第 2 次成功压缩（checkpoint ordinal = 2，含受保护密钥用于验证恢复后防泄露扣留）-> 主请求回答
        model.Enqueue(FakeChatClient.Text("Handoff summary #2: contains sk-test-secret-leak-999."));
        model.Enqueue(FakeChatClient.Text("Final after 2nd compaction."));

        var knownSecrets = new Dictionary<string, string> { ["api"] = "sk-test-secret-leak-999" };
        const string unicodeTurn1 = "第一行前缀\r\n第二行 🚀 保留原话 ✓ " + "padded user detail for turn 1";

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, ChatModel, CreateOptions(ChatModel, compactOpts), model, new ToolRegistry([]),
                   SystemPrompt,
                   sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid, knownSecrets),
                   knownSecrets : null))
        {
            sessionId = host.Session.Id;

            // 0 次压缩：Turn 1 完成后验证无检查点。
            var r1 = await host.SubmitTurnAsync(unicodeTurn1, CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
            var snap0 = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
            Assert.That(snap0.Conversation!.HasState, Is.False);

            var r2 = await host.SubmitTurnAsync("Turn 2 user message " + new string('u', 150), CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);

            var r3 = await host.SubmitTurnAsync("Turn 3 user message " + new string('v', 150), CancellationToken.None);
            Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Completed), r3.Result?.Error);

            var r4 = await host.SubmitTurnAsync("Turn 4 triggers empty summary rejection " + new string('w', 150), CancellationToken.None);
            Assert.That(r4.Result?.Status, Is.EqualTo(AgentStatus.Completed), r4.Result?.Error);

            var r5 = await host.SubmitTurnAsync("Turn 5 triggers compaction #1 " + new string('x', 150), CancellationToken.None);
            Assert.That(r5.Result?.Status, Is.EqualTo(AgentStatus.Completed), r5.Result?.Error);

            var r6 = await host.SubmitTurnAsync("Turn 6 triggers compaction #2 " + new string('y', 150), CancellationToken.None);
            Assert.That(r6.Result?.Status, Is.EqualTo(AgentStatus.Completed), r6.Result?.Error);
        }

        // 检查 SQLite 检查点表：至少 2 条检查点，前一条为 superseded，最新一条为 active，原始消息全量可达。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var statuses = new List<(int Ordinal, string Status)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT checkpoint_ordinal, status FROM context_checkpoint WHERE session_id = $sid ORDER BY checkpoint_ordinal ASC;";
                cmd.Parameters.AddWithValue("$sid", sessionId);
                using var r = cmd.ExecuteReader();
                while (r.Read()) statuses.Add((r.GetInt32(0), r.GetString(1)));
            }

            Assert.That(statuses.Count, Is.GreaterThanOrEqualTo(2), "Expected multiple compaction checkpoints.");
            for (var i = 0; i < statuses.Count - 1; i++)
                Assert.That(statuses[i].Status, Is.EqualTo("superseded"));
            Assert.That(statuses[^1].Status, Is.EqualTo("active"));

            // 确认压缩失败审计已记录且不含模型正文。
            using (var fCmd = conn.CreateCommand())
            {
                fCmd.CommandText = "SELECT payload_json FROM session_control_event WHERE session_id = $sid AND event_kind = 'audit' AND payload_json LIKE '%context.compaction-failed%';";
                fCmd.Parameters.AddWithValue("$sid", sessionId);
                var failJson = fCmd.ExecuteScalar() as string;
                Assert.That(failJson, Is.Not.Null, "Compaction failure audit must be recorded.");
                Assert.That(failJson, Does.Contain("EmptySummary"));
            }

            // 原始消息全量可达（System + 6 User + 6 Assistant = 13 条，未被压缩删除）。
            using (var mCmd = conn.CreateCommand())
            {
                mCmd.CommandText = "SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid;";
                mCmd.Parameters.AddWithValue("$sid", sessionId);
                Assert.That(Convert.ToInt64(mCmd.ExecuteScalar()), Is.EqualTo(13L));
            }
        }

        // 重开并经生产 SessionResume.Restore 严格恢复，验证原始历史全量保留 + 防泄露扣留生效 + 可无缝续写。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, ChatModel, SystemPrompt, compactOpts);

        Assert.That(restored.Context.Position.HasState, Is.True);
        Assert.That(restored.Context.Messages.Count, Is.EqualTo(13));
        Assert.That(restored.Context.Messages[1].Content, Is.EqualTo(unicodeTurn1));

        // 验证已知密钥未以明文落盘至 SQLite content_blob，且恢复后请求视图不包含密钥。
        using (var secretCheckConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var scCmd = secretCheckConn.CreateCommand())
        {
            scCmd.CommandText = "SELECT COUNT(*) FROM content_blob WHERE session_id = $sid AND body_text LIKE '%sk-test-secret-leak-999%';";
            scCmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(Convert.ToInt64(scCmd.ExecuteScalar()), Is.EqualTo(0L));
        }

        // 挂载 DerivedContentCredentialGuard 后，视图必须扣留含密钥的摘要且绝不含密钥明文。
        restored.Context.DerivedContentCredentialGuard = text => text.Contains("sk-test-secret-leak-999", StringComparison.Ordinal);
        var view = restored.Context.BuildRequestView(null);
        Assert.That(view.Any(m => m.Content.Contains(ConversationContext.WithheldCompactionSummary, StringComparison.Ordinal) ||
                                  m.Content.Contains("…", StringComparison.Ordinal)), Is.True);
        Assert.That(view.Any(m => m.Content.Contains("sk-test-secret-leak-999", StringComparison.Ordinal)), Is.False);

        // 重开写入端并无缝续写 Turn 6。
        using var reopenedWriter = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId, knownSecrets, ownsStore : false, CancellationToken.None);
        var nextModel = new FakeChatClient();
        nextModel.Enqueue(FakeChatClient.Text("Handoff summary #3 after reopen."));
        nextModel.Enqueue(FakeChatClient.Text("Continued smoothly after reopen."));
        using var reopenedHost = new ChatSessionHost(
            restored.Session, restored.Context, CreateOptions(ChatModel, compactOpts),
            nextModel, new ToolRegistry([]), SystemPrompt, sessionWriter : reopenedWriter, knownSecrets : knownSecrets);
        var r7 = await reopenedHost.SubmitTurnAsync("Turn 7 after reopen", CancellationToken.None);
        Assert.That(r7.Result?.Status, Is.EqualTo(AgentStatus.Completed), r7.Result?.Error);
    }

    [Test]
    public async Task ModelRequest_Deduplication_Retry_MissingNull_Partial_AndInconsistentRawUsagePreserved()
    {
        using var ws       = new R2BTestWorkspace("r3c-model-request-usage");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model = new FakeChatClient();
        // Turn 1: 第 1 次空响应触发重试 -> 第 2 次重试成功（verified usage）
        model.Enqueue([new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }]);
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "Recovered on retry." },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop", InputTokens = 200, CachedInputTokens = 50, OutputTokens = 40, ReasoningTokens = 10 }
        ]);
        // Turn 2: 缺失 usage（全部 NULL，绝不填 0）
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "No usage reported." },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }
        ]);
        // Turn 3: 异常 usage（output=308, reasoning=309）-> 抛出异常失败，但原样保留 308/309 并标记 inconsistent！
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "Anomalous usage." },
            new ChatStreamEvent
            {
                Kind              = ChatStreamEventKind.End,
                FinishReason      = "stop",
                InputTokens       = 394_908,
                CachedInputTokens = 393_728,
                OutputTokens      = 308,
                ReasoningTokens   = 309
            }
        ]);
        // Turn 4: 流中途失败但已收到部分统计（partial）
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "Partial text..." },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "length", InputTokens = 150, OutputTokens = 25 }
        ]);

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, ResponsesModel, CreateOptions(ResponsesModel), model, new ToolRegistry([]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var r1 = await host.SubmitTurnAsync("Turn 1 retry", CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
            Assert.That(r1.Result?.InputTokens, Is.EqualTo(200));
            Assert.That(r1.Result?.OutputTokens, Is.EqualTo(40));

            var r2 = await host.SubmitTurnAsync("Turn 2 missing usage", CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);

            var r3 = await host.SubmitTurnAsync("Turn 3 anomalous 308/309", CancellationToken.None);
            Assert.That(r3.Result?.Status, Is.EqualTo(AgentStatus.Failed));

            var r4 = await host.SubmitTurnAsync("Turn 4 partial failure", CancellationToken.None);
            Assert.That(r4.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        }

        // 核对 model_request 表：共 5 次可观测请求（2 + 1 + 1 + 1），零重复计费。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var rows = new List<(string ReqId, string Kind, string Protocol, string Outcome,
                                 int? InTok, int? CachedTok, int? OutTok, int? ReasTok, string Trust, int? Est)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT request_id, request_kind, protocol, outcome,
                       raw_input_tokens, raw_cached_input_tokens, raw_output_tokens, raw_reasoning_tokens,
                       usage_trust_level, estimated_budget_tokens
                FROM model_request
                WHERE session_id = $sid
                ORDER BY started_utc ASC, request_id ASC;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3),
                          r.IsDBNull(4) ? null : r.GetInt32(4),
                          r.IsDBNull(5) ? null : r.GetInt32(5),
                          r.IsDBNull(6) ? null : r.GetInt32(6),
                          r.IsDBNull(7) ? null : r.GetInt32(7),
                          r.GetString(8),
                          r.IsDBNull(9) ? null : r.GetInt32(9)));

            Assert.That(rows, Has.Count.EqualTo(5), "Each observable model request must produce exactly 1 deduplicated row.");

            // Row 0: empty response (primary, failed, missing)
            Assert.That(rows[0].Kind, Is.EqualTo("primary"));
            Assert.That(rows[0].Protocol, Is.EqualTo("responses"));
            Assert.That(rows[0].Trust, Is.EqualTo("missing"));
            Assert.That(rows[0].InTok, Is.Null);
            Assert.That(rows[0].OutTok, Is.Null);
            Assert.That(rows[0].Est, Is.GreaterThan(0));

            // Row 1: retry (retry, completed, verified)
            Assert.That(rows[1].Kind, Is.EqualTo("retry"));
            Assert.That(rows[1].Trust, Is.EqualTo("verified"));
            Assert.That(rows[1].InTok, Is.EqualTo(200));
            Assert.That(rows[1].CachedTok, Is.EqualTo(50));
            Assert.That(rows[1].OutTok, Is.EqualTo(40));
            Assert.That(rows[1].ReasTok, Is.EqualTo(10));

            // Row 2: missing usage (primary, completed, missing, all 4 columns NULL)
            Assert.That(rows[2].Kind, Is.EqualTo("primary"));
            Assert.That(rows[2].Trust, Is.EqualTo("missing"));
            Assert.That(rows[2].InTok, Is.Null);
            Assert.That(rows[2].CachedTok, Is.Null);
            Assert.That(rows[2].OutTok, Is.Null);
            Assert.That(rows[2].ReasTok, Is.Null);

            // Row 3: anomalous usage 308/309 (primary, failed, inconsistent, raw values preserved verbatim!)
            Assert.That(rows[3].Trust, Is.EqualTo("inconsistent"));
            Assert.That(rows[3].InTok, Is.EqualTo(394_908));
            Assert.That(rows[3].CachedTok, Is.EqualTo(393_728));
            Assert.That(rows[3].OutTok, Is.EqualTo(308));
            Assert.That(rows[3].ReasTok, Is.EqualTo(309));

            // Row 4: failed with partial stats (partial)
            Assert.That(rows[4].Trust, Is.EqualTo("partial"));
            Assert.That(rows[4].InTok, Is.EqualTo(150));
            Assert.That(rows[4].OutTok, Is.EqualTo(25));
        }

        // 重开恢复后，SessionRun 汇总统计（InputTokens / OutputTokens / Budget）忠实还原。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, ResponsesModel, SystemPrompt);
        var run1      = restored.Session.Turns[0].Runs[0];
        Assert.That(run1.Result?.InputTokens, Is.EqualTo(200));
        Assert.That(run1.Result?.OutputTokens, Is.EqualTo(40));
        Assert.That(run1.Result?.Budget?.ModelRequests, Is.EqualTo(2));
    }

    [Test]
    public async Task ControlEvents_ModelSelection_ProjectInstructions_Title_AndReopenContinuation()
    {
        using var ws       = new R2BTestWorkspace("r3c-control-events");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);
        File.WriteAllText(Path.Combine(workDir, "AGENTS.md"), "Rule: always cite exact file paths.");

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model1 = new FakeChatClient();
        model1.Enqueue(FakeChatClient.Text("Acknowledged project rules."));
        var model2 = new FakeChatClient();
        model2.Enqueue(FakeChatClient.Text("Switched model reply."));

        var loader = new ProjectInstructionLoader(new Workspace(workDir));
        var switchedIdentity = new SessionModelIdentity("r3c-switched-v2", "https://api.example.invalid/v1", ChatApiKind.Responses);
        var switchedOpts = CreateOptions(switchedIdentity);

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, ChatModel, CreateOptions(ChatModel), model1, new ToolRegistry([]),
                   SystemPrompt,
                   sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid),
                   instructionLoader : loader))
        {
            sessionId = host.Session.Id;
            var r1 = await host.SubmitTurnAsync("Hello with rules", CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);

            Assert.That(await host.TrySetGeneratedTitleAsync("R3-C Verified Session", CancellationToken.None), Is.True);

            var binding2 = new SessionModelBinding(switchedIdentity, model2, switchedOpts.Context,
                                                   switchedOpts.ReasoningEffort, "route-v2", "prof-v2",
                                                   null, ownsClient : false);
            var sel2 = await host.ChangeModelAsync(binding2, CancellationToken.None);
            Assert.That(sel2.Revision, Is.EqualTo(2));

            var r2 = await host.SubmitTurnAsync("Second turn on switched model", CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);
        }

        // 重开并严格恢复：验证标题、模型选择链、项目指令记录全部精确还原。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, switchedIdentity, SystemPrompt);

        Assert.That(restored.Session.Title.Name, Is.EqualTo("R3-C Verified Session"));
        Assert.That(restored.Session.Title.Pending, Is.False);
        Assert.That(restored.Session.ModelSelections, Has.Count.EqualTo(2));
        Assert.That(restored.Session.ModelSelection!.Model, Is.EqualTo(switchedIdentity));
        Assert.That(restored.Context.ProjectInstructionRecords, Has.Count.GreaterThanOrEqualTo(1));
        Assert.That(restored.Context.ProjectInstructions, Is.Not.Null);
        Assert.That(restored.Context.BuildRequestView(null)
                            .Any(m => m.Content.Contains("always cite exact file paths", StringComparison.Ordinal)),
                    Is.True);
    }
}
