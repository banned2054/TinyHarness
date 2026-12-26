using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3C;

/// <summary>
///     <para>
///         R3-C 图片附件、辅助视觉/MCP 观察重开恢复与全量负测：
///         外部附件磁盘落盘/回滚/缺失篡改（纯文本浏览可读 vs 含图读取与严格恢复拒）、
///         损坏检查点（拆工具组、越界、未知模型修订、篡改 retained_span、空摘要）、
///         越界协议边界与断号、篡改 content_blob / opaque_sha256、protocol_opaque 泄露拦截与显式恢复窗口过滤。
///     </para>
///     <para>
///         R3-C image attachment, auxiliary vision / MCP observation recovery, and negative tests:
///         external disk attachments, rollback, missing/tampered originals (text browsing unblocked vs strict resume rejected),
///         damaged checkpoints, out-of-bounds/gapped protocol boundaries, tampered blobs/opaque hashes, opaque leakage blocking,
///         and explicit recovery window filtering.
///     </para>
/// </summary>
[TestFixture]
public sealed class R3CImageAttachmentAndNegativeTests
{
    private const string SystemPrompt = "You are a precise R3-C image and integrity assistant.";

    private static readonly SessionModelIdentity NativeVisionModel =
        new("r3c-native-vision", "https://api.example.invalid/v1", ChatApiKind.Responses);

    private static readonly SessionModelIdentity TextOnlyModel =
        new("r3c-text-only", "https://api.example.invalid/v1", ChatApiKind.ChatCompletions);

    private static AgentOptions CreateOptions(SessionModelIdentity model, int maxSteps = 8) => new()
    {
        Model                     = model.ModelId,
        MaxAgentSteps             = maxSteps,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000, ReservedOutputTokens = 2_048 }
    };

    [Test]
    public async Task NativeMultiImage_ExternalDiskPersistence_ReopenRestore_AndMissingTamperedBehavior()
    {
        using var ws       = new R2BTestWorkspace("r3c-native-multi-image");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 构造含 3 张图片的输入。
        var multiImages = MultimodalVisionModelTests.CreateImages();
        Assert.That(multiImages.Input.Attachments.Length, Is.EqualTo(3));

        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("Observed all three native images."));

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, NativeVisionModel, CreateOptions(NativeVisionModel), model, new ToolRegistry([]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            // 通过 ChangeModelAsync 声明 SupportsImageInput=true。
            var opts = CreateOptions(NativeVisionModel);
            var binding = new SessionModelBinding(NativeVisionModel, model, opts.Context, opts.ReasoningEffort,
                                                  "route-native", "prof-native", null, ownsClient : false)
            {
                SupportsImageInput = true
            };
            await host.ChangeModelAsync(binding, CancellationToken.None);

            var run = await host.SubmitTurnAsync(multiImages, CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            // 验证原生图片投影确实将 3 张图送入模型请求 UserContent。
            Assert.That(model.RequestLog[0].UserContent, Is.Not.Null);
            var projectedImages = model.RequestLog[0].UserContent!.Values
                                       .SelectMany(list => list)
                                       .OfType<ProjectedUserContent.Image>()
                                       .ToArray();
            Assert.That(projectedImages, Has.Length.EqualTo(3));
        }

        // 验证 3 个外部原件确实落在隔离路径 <store>/content-v2/images/<sid>/<aid>.original。
        var attPaths = new List<string>();
        foreach (var att in multiImages.Input.Attachments)
        {
            var rel  = SessionContentAttachmentStore.GetCanonicalRelativePath(sessionId, att.Id.ToString("N"));
            var full = Path.Combine(storeDir, rel);
            Assert.That(File.Exists(full), Is.True, $"Expected external original at '{full}'.");
            attPaths.Add(full);
        }

        // 正常重开 -> 严格恢复 -> 下一回合再次读取原图成功。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, NativeVisionModel, SystemPrompt);
        Assert.That(restored.Session.Turns[0].ImageInput, Is.Not.Null);
        Assert.That(restored.Session.Turns[0].ImageInput!.Input.Attachments.Length, Is.EqualTo(3));

        // 篡改第 1 张外部图片原件字节 -> 纯文本时间线/列表浏览不受阻断，但读取附件与严格恢复明确报 AttachmentMissingOrDamaged！
        File.WriteAllBytes(attPaths[0], [0x89, 0x50, 0x4e, 0x47, 0x00, 0x00, 0x00, 0x00]);

        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var listPage = SessionContentQueryStore.ListSessions(conn);
            Assert.That(listPage.Items.Any(s => s.SessionId == sessionId), Is.True);
            var tail = SessionContentQueryStore.SelectTail(conn, null, sessionId, SessionContentWindowScope.Main, 20, 1_000_000);
            Assert.That(tail.Items.Count, Is.GreaterThanOrEqualTo(2));
        }

        using (var reopenedWriter = await SessionContentStoreWriter.OpenExistingAsync(store, sessionId, cancellationToken : CancellationToken.None))
        {
            var readEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                reopenedWriter.ReadImageAsync(multiImages.Input.Attachments[0], CancellationToken.None));
            Assert.That(readEx.Category, Is.EqualTo(SessionContentErrorCategory.AttachmentMissingOrDamaged));
        }

        var tamperedResumeEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
        Assert.That(tamperedResumeEx.Category, Is.EqualTo(SessionContentErrorCategory.AttachmentMissingOrDamaged));

        // 删除第 1 张外部图片原件 -> 同样纯文本浏览可读、严格恢复显式报错。
        File.Delete(attPaths[0]);
        var missingResumeEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
        Assert.That(missingResumeEx.Category, Is.EqualTo(SessionContentErrorCategory.AttachmentMissingOrDamaged));
    }

    [Test]
    public async Task AuxiliaryVisionPreRead_PersistsVisionModelRequest_AndRestoresObservationPreReadEquivalence()
    {
        using var ws       = new R2BTestWorkspace("r3c-aux-vision-restore");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var pendingImages = MultimodalVisionModelTests.CreateImages();
        var refs = MultimodalVisionModelTests.References(pendingImages);
        var visionReply = string.Join('\n', refs.Select((r, i) => $"{r} observed: visible fact #{i + 1}."));

        var visionModel = new FakeChatClient();
        visionModel.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = visionReply },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop", InputTokens = 310, OutputTokens = 55 }
        ]);

        var mainModel = new FakeChatClient();
        mainModel.Enqueue(FakeChatClient.Text("Main model saw pre-read facts."));

        var userConfig = new UserConfig
        {
            Profiles =
            [
                new UserProfile
                {
                    Name                      = "vision-prof",
                    Endpoint                  = "https://vision.example.invalid/v1",
                    ApiKeyEnvironmentVariable = "TINYHARNESS_R3C_VISION_KEY",
                    Models                    =
                    [
                        new UserProfileModel
                        {
                            Id                  = "vision-v1",
                            SupportsImageInput  = true,
                            ContextWindowTokens = 64_000
                        }
                    ]
                }
            ],
            Settings = new UserConfigSettings
            {
                Media = new MediaSettings
                {
                    Image = new ImageAssistanceSettings
                    {
                        Backend = ImageAssistanceBackend.Model,
                        Timing  = ImageAssistanceTiming.PreRead,
                        Model   = new ImageAssistanceModel("vision-prof", "vision-v1")
                    }
                }
            }
        };

        var prevEnv = Environment.GetEnvironmentVariable("TINYHARNESS_R3C_VISION_KEY");
        Environment.SetEnvironmentVariable("TINYHARNESS_R3C_VISION_KEY", "dummy-r3c-vision-key-xyz");
        string sessionId;
        try
        {
            using var host = new ChatSessionHost(
                workDir, TextOnlyModel, CreateOptions(TextOnlyModel), mainModel, new ToolRegistry([]),
                SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid))
            {
                CreateImageClientForTests = (_, _) => visionModel
            };
            sessionId = host.Session.Id;
            host.ConfigureImageAssistance(userConfig, (_, _) => Task.FromResult(true));

            var run = await host.SubmitTurnAsync(pendingImages, CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TINYHARNESS_R3C_VISION_KEY", prevEnv);
        }

        // 核对 model_request 表记录了 vision 请求（1 条）和主请求（1 条），无重复计费。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            var kinds = new List<(string Kind, int? InTok, int? OutTok, string Trust)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT request_kind, raw_input_tokens, raw_output_tokens, usage_trust_level FROM model_request WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                kinds.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.GetString(3)));

            Assert.That(kinds.Count(k => k.Kind == "vision"), Is.EqualTo(1));
            Assert.That(kinds.Count(k => k.Kind == "primary"), Is.EqualTo(1));
            var visionRow = kinds.Single(k => k.Kind == "vision");
            Assert.That(visionRow.InTok, Is.EqualTo(310));
            Assert.That(visionRow.OutTok, Is.EqualTo(55));
            Assert.That(visionRow.Trust, Is.EqualTo("verified"));
        }

        // 严格重开恢复：验证 SessionImageObservation 完整还原且 ConversationContext 预读注入完全等价。
        var persisted = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(persisted, workDir, TextOnlyModel, SystemPrompt);
        var view      = restored.Context.BuildRequestView(null);
        Assert.That(view.Any(m => m.Content.Contains("Auxiliary image observation from vision-prof/vision-v1", StringComparison.Ordinal) &&
                                  m.Content.Contains("visible fact #1", StringComparison.Ordinal)),
                    Is.True, "Restored ConversationContext must project pre-read auxiliary vision observation identically.");
    }

    [Test]
    public async Task Negative_CorruptedCheckpoints_AreRejectedOnWriteAndStrictResume()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-checkpoints");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 构造含 1 组工具调用的完整会话：0=System, 1=User, 2=Assistant(tool), 3=Tool, 4=Assistant(final)
        var tool = new ScriptedTool("read_doc", "filesystem.read", "read doc");
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_doc", "{}", "c_doc_1"));
        model.Enqueue(FakeChatClient.Text("Doc summary."));

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, TextOnlyModel, CreateOptions(TextOnlyModel), model, new ToolRegistry([tool]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Please read doc", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        var userMsgId = $"{sessionId}:msg:0000000001";
        var asstMsgId = $"{sessionId}:msg:0000000002";
        var validSha  = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("Please read doc")));

        // 1. 拆工具组（fold_end = 3 落在 Assistant(2) 与 Tool(3) 之间）-> 写入拒绝
        var splitEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-split", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-1", 1, 3, 1, "summary", [], "evt-bad-1")]),
            CancellationToken.None));
        Assert.That(splitEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 2. 越界（fold_end = 99）-> 写入拒绝
        var oobEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-oob", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-2", 1, 99, 1, "summary", [], "evt-bad-2")]),
            CancellationToken.None));
        Assert.That(oobEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 3. 未知 model_selection_revision (999) -> 写入拒绝
        var revEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-rev", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-3", 1, 4, 999, "summary", [], "evt-bad-3")]),
            CancellationToken.None));
        Assert.That(revEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 4. 空摘要 -> 写入拒绝
        var emptyEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-empty", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-4", 1, 4, 1, "   ", [], "evt-bad-4")]),
            CancellationToken.None));
        Assert.That(emptyEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 5. retained_span 指向非 User 角色（Assistant msg 2）-> 写入拒绝
        var roleEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-role", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-5", 1, 4, 1, "summary",
                    [new SessionContentRetainedSpanInput(asstMsgId, 2, "utf16_code_unit", 0, 0, validSha)], "evt-bad-5")]),
            CancellationToken.None));
        Assert.That(roleEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 6. retained_span 篡改 excerpt_sha256 -> 写入拒绝
        var shaEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "bad-cp-sha", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-bad-6", 1, 4, 1, "summary",
                    [new SessionContentRetainedSpanInput(userMsgId, 1, "utf16_code_unit", 0, 15, new string('0', 64))], "evt-bad-6")]),
            CancellationToken.None));
        Assert.That(shaEx.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 7. 正常写入合法检查点后，直接篡改磁盘 context_checkpoint_retained_span.excerpt_sha256 -> 严格恢复拒绝 (DataCorruption)
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "good-cp-1", snap.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-good-1", 1, 4, 1, "valid summary",
                    [new SessionContentRetainedSpanInput(userMsgId, 1, "utf16_code_unit", 0, 15, validSha)], "evt-good-1")]),
            CancellationToken.None);

        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var tamper = conn.CreateCommand();
            tamper.CommandText = "UPDATE context_checkpoint_retained_span SET excerpt_sha256 = $bad WHERE session_id = $sid;";
            tamper.Parameters.AddWithValue("$bad", new string('f', 64));
            tamper.Parameters.AddWithValue("$sid", sessionId);
            tamper.ExecuteNonQuery();
        }

        var resumeTamperEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
        Assert.That(resumeTamperEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task Negative_TamperedBlob_OpaqueHash_OutOfBoundsBoundary_AndOpaqueLeakToTimeline_AreRejected()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-integrity");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "safe thought" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningItem, ReasoningProtectedData = "enc_top_secret_opaque", ReasoningItemId = "rs_99" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "Public answer." },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }
        ]);

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, NativeVisionModel, CreateOptions(NativeVisionModel), model, new ToolRegistry([]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Question", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        // 1. 将 timeline_entry.reasoning_content_id 篡改指向 protocol_opaque -> ReadReasoningBatch 明确拒绝且不泄露内容。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            string opaqueCid;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'protocol_opaque' LIMIT 1;";
                q.Parameters.AddWithValue("$sid", sessionId);
                opaqueCid = (string)q.ExecuteScalar()!;
            }

            string asstDisplayId;
            string origReasoningCid;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT display_entry_id, reasoning_content_id FROM timeline_entry WHERE session_id = $sid AND entry_kind = 'final' LIMIT 1;";
                q.Parameters.AddWithValue("$sid", sessionId);
                using var r = q.ExecuteReader();
                r.Read();
                asstDisplayId    = r.GetString(0);
                origReasoningCid = r.GetString(1);
            }

            using (var u = conn.CreateCommand())
            {
                u.CommandText = "UPDATE timeline_entry SET reasoning_content_id = $ocid WHERE session_id = $sid AND display_entry_id = $did;";
                u.Parameters.AddWithValue("$ocid", opaqueCid);
                u.Parameters.AddWithValue("$sid", sessionId);
                u.Parameters.AddWithValue("$did", asstDisplayId);
                u.ExecuteNonQuery();
            }

            var leakEx = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadReasoningBatch(conn, null, sessionId, [asstDisplayId], 1_000_000))!;
            Assert.That(leakEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(leakEx.Message, Does.Not.Contain("enc_top_secret_opaque"));

            // 恢复 reasoning_content_id，继续测试篡改 opaque_sha256。
            using (var restore = conn.CreateCommand())
            {
                restore.CommandText = "UPDATE timeline_entry SET reasoning_content_id = $rcid WHERE session_id = $sid AND display_entry_id = $did;";
                restore.Parameters.AddWithValue("$rcid", origReasoningCid);
                restore.Parameters.AddWithValue("$sid", sessionId);
                restore.Parameters.AddWithValue("$did", asstDisplayId);
                restore.ExecuteNonQuery();
            }

            // 2. 篡改 protocol_message_part.opaque_sha256 -> 严格恢复拒绝。
            string origOpaqueSha;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = "SELECT opaque_sha256 FROM protocol_message_part WHERE session_id = $sid AND part_kind = 'opaque_reasoning' LIMIT 1;";
                q.Parameters.AddWithValue("$sid", sessionId);
                origOpaqueSha = (string)q.ExecuteScalar()!;
            }

            using (var u = conn.CreateCommand())
            {
                u.CommandText = "UPDATE protocol_message_part SET opaque_sha256 = $bad WHERE session_id = $sid AND part_kind = 'opaque_reasoning';";
                u.Parameters.AddWithValue("$bad", new string('a', 64));
                u.Parameters.AddWithValue("$sid", sessionId);
                u.ExecuteNonQuery();
            }

            var opaqueEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(opaqueEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));

            using (var restore = conn.CreateCommand())
            {
                restore.CommandText = "UPDATE protocol_message_part SET opaque_sha256 = $sha WHERE session_id = $sid AND part_kind = 'opaque_reasoning';";
                restore.Parameters.AddWithValue("$sha", origOpaqueSha);
                restore.Parameters.AddWithValue("$sid", sessionId);
                restore.ExecuteNonQuery();
            }

            // 3. 越界 complete_protocol_boundary -> 严格恢复拒绝。
            using (var u = conn.CreateCommand())
            {
                u.CommandText = "UPDATE session SET complete_protocol_boundary = 999 WHERE session_id = $sid;";
                u.Parameters.AddWithValue("$sid", sessionId);
                u.ExecuteNonQuery();
            }

            var boundEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(boundEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        }
    }

    [Test]
    public async Task Negative_CrossLinkedBlobScopes_AndIncompatibleRolePartKinds_AreRejectedOnStrictResume()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-part-scope");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 构造覆盖 System / User / Assistant(tool_call_declaration) / Tool / Assistant(assistant_text_item + reasoning) 的完整会话。
        var tool  = new ScriptedTool("read_doc", "filesystem.read", "read doc");
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_doc", "{}", "c_scope_1"));
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningDelta, ReasoningDelta = "thought-ok" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "Final answer.", TextMessageId = "msg_final_1", TextPhase = "final_answer" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }
        ]);

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, NativeVisionModel, CreateOptions(NativeVisionModel), model, new ToolRegistry([tool]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Please inspect scope", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        // 先确认基线可正常严格恢复。
        var baseline = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(baseline.Conversation!.Messages.Count, Is.EqualTo(5));

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

        // 写入一个完整合法的 tool_ui_result blob（字节长、SHA-256、确定性 content_id 全部合法），模拟 UI 专用正文错链。
        string toolUiResultCid;
        string runId;
        string invId;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT run_id, invocation_id FROM tool_call WHERE session_id = $sid LIMIT 1;";
            q.Parameters.AddWithValue("$sid", sessionId);
            using var r = q.ExecuteReader();
            r.Read();
            runId = r.GetString(0);
            invId = r.GetString(1);
        }

        using (var tx = conn.BeginTransaction())
        {
            var uiBlob = SessionContentBlobStore.PutOrShare(
                conn, tx, sessionId, SessionContentSourceScope.ToolUiResult,
                SessionContentBlobStore.FormatToolInvocationOwner(runId, invId),
                "ui-only-display-text-must-never-enter-model-request",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value;
            toolUiResultCid = uiBlob.ContentId;
            tx.Commit();
        }

        string QueryScalar(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            return (string)cmd.ExecuteScalar()!;
        }

        void ExecSql(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            foreach (var (name, val) in parameters)
                cmd.Parameters.AddWithValue(name, val);
            cmd.ExecuteNonQuery();
        }

        var sysMsgId  = QueryScalar("SELECT message_id FROM protocol_message WHERE session_id = $sid AND role = 'System' LIMIT 1;");
        var usrMsgId  = QueryScalar("SELECT message_id FROM protocol_message WHERE session_id = $sid AND role = 'User' LIMIT 1;");
        var toolMsgId = QueryScalar("SELECT message_id FROM protocol_message WHERE session_id = $sid AND role = 'Tool' LIMIT 1;");
        var asstMsgId = QueryScalar("""
            SELECT p.message_id FROM protocol_message_part p
            JOIN protocol_message m ON m.session_id = p.session_id AND m.message_id = p.message_id
            WHERE p.session_id = $sid AND m.role = 'Assistant' AND p.part_kind = 'assistant_text_item'
            LIMIT 1;
            """);

        var userInputCid       = QueryScalar($"SELECT content_id FROM protocol_message_part WHERE session_id = $sid AND message_id = '{usrMsgId}' AND part_index = 0;");
        var asstTextCid        = QueryScalar($"SELECT content_id FROM protocol_message_part WHERE session_id = $sid AND message_id = '{asstMsgId}' AND part_index = 0;");
        var asstReasoningCid   = QueryScalar("SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'assistant_reasoning' LIMIT 1;");
        var toolArgsCid        = QueryScalar("SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'tool_arguments' LIMIT 1;");
        var toolPartOrigCid    = QueryScalar($"SELECT content_id FROM protocol_message_part WHERE session_id = $sid AND message_id = '{toolMsgId}' AND part_index = 0;");
        var toolProtoResultCid = QueryScalar("SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'tool_protocol_result' LIMIT 1;");
        var sysTextCid         = QueryScalar($"SELECT content_id FROM protocol_message_part WHERE session_id = $sid AND message_id = '{sysMsgId}' AND part_index = 0;");

        async Task AssertStrictResumeRejectedAsync(string scenario)
        {
            var ex = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption), scenario);
        }

        // 1. Tool/text 错链完整合法的 tool_ui_result blob -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", toolUiResultCid), ("$mid", toolMsgId));
        await AssertStrictResumeRejectedAsync("Tool/text linked to tool_ui_result");

        // 2. Tool/tool_result 错链完整合法的 tool_ui_result blob -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'tool_result', run_id = $rid, invocation_id = $iid, content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$rid", runId), ("$iid", invId), ("$cid", toolUiResultCid), ("$mid", toolMsgId));
        await AssertStrictResumeRejectedAsync("Tool/tool_result linked to tool_ui_result");

        // 恢复 Tool 分片为合法状态。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'text', run_id = NULL, invocation_id = NULL, content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", toolPartOrigCid), ("$mid", toolMsgId));

        // 3. System/text 错链 user_input -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", userInputCid), ("$mid", sysMsgId));
        await AssertStrictResumeRejectedAsync("System/text linked to user_input");
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", sysTextCid), ("$mid", sysMsgId));

        // 4. User/text 错链 assistant_text -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", asstTextCid), ("$mid", usrMsgId));
        await AssertStrictResumeRejectedAsync("User/text linked to assistant_text");
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", userInputCid), ("$mid", usrMsgId));

        // 5. Assistant/assistant_text_item 错链 tool_arguments -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", toolArgsCid), ("$mid", asstMsgId));
        await AssertStrictResumeRejectedAsync("Assistant/assistant_text_item linked to tool_arguments");
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", asstTextCid), ("$mid", asstMsgId));

        // 6. 角色与 part_kind 不兼容：User 消息挂载 assistant_text_item -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'assistant_text_item', content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", asstTextCid), ("$mid", usrMsgId));
        await AssertStrictResumeRejectedAsync("User role with assistant_text_item part");

        // 7. 角色与 part_kind 不兼容：User 消息挂载 reasoning -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'reasoning', content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", asstReasoningCid), ("$mid", usrMsgId));
        await AssertStrictResumeRejectedAsync("User role with reasoning part");

        // 8. 角色与 part_kind 不兼容：User 消息挂载 tool_call_declaration -> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'tool_call_declaration', content_id = NULL, run_id = $rid, invocation_id = $iid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$rid", runId), ("$iid", invId), ("$mid", usrMsgId));
        await AssertStrictResumeRejectedAsync("User role with tool_call_declaration part");

        // 恢复 User 分片。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'text', content_id = $cid, run_id = NULL, invocation_id = NULL WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", userInputCid), ("$mid", usrMsgId));

        // 9. 角色与 part_kind 不兼容：Assistant 消息挂载 tool_result（即使指向合法 tool_protocol_result）-> 必须拒绝。
        ExecSql("UPDATE protocol_message_part SET part_kind = 'tool_result', content_id = $cid, run_id = $rid, invocation_id = $iid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", toolProtoResultCid), ("$rid", runId), ("$iid", invId), ("$mid", asstMsgId));
        await AssertStrictResumeRejectedAsync("Assistant role with tool_result part");
        ExecSql("UPDATE protocol_message_part SET part_kind = 'assistant_text_item', content_id = $cid, run_id = NULL, invocation_id = NULL WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", asstTextCid), ("$mid", asstMsgId));

        // 10. Assistant 同时混用 assistant_text_item 与 text -> 必须拒绝。
        ExecSql("INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id) VALUES ($sid, $mid, 2, 'text', $cid);",
                ("$mid", asstMsgId), ("$cid", asstTextCid));
        await AssertStrictResumeRejectedAsync("Assistant mixing assistant_text_item and text");
        ExecSql("DELETE FROM protocol_message_part WHERE session_id = $sid AND message_id = $mid AND part_index = 2;",
                ("$mid", asstMsgId));

        // 全部恢复后再次严格恢复必须通过，确认上述拒绝均来自精准校验。
        var recovered = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(recovered.Conversation!.Messages.Count, Is.EqualTo(5));
    }

}

