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

    [Test]
    public async Task Negative_CorruptedImageObservations_AndImageInputMetadataMismatch_AreRejectedOnStrictResume()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-img-obs-and-input");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var pendingImages = MultimodalVisionModelTests.CreateImages();
        var refs          = MultimodalVisionModelTests.References(pendingImages);
        var visionReply   = string.Join('\n', refs.Select((r, i) => $"{r} observed: fact #{i + 1}."));

        var visionModel = new FakeChatClient();
        visionModel.Enqueue(FakeChatClient.Text(visionReply));

        var mainModel = new FakeChatClient();
        mainModel.Enqueue(FakeChatClient.Text("Done."));

        var userConfig = new UserConfig
        {
            Profiles =
            [
                new UserProfile
                {
                    Name                      = "vision-prof",
                    Endpoint                  = "https://vision.example.invalid/v1",
                    ApiKeyEnvironmentVariable = "TINYHARNESS_R3C_NEG_OBS_KEY",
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

        var prevEnv = Environment.GetEnvironmentVariable("TINYHARNESS_R3C_NEG_OBS_KEY");
        Environment.SetEnvironmentVariable("TINYHARNESS_R3C_NEG_OBS_KEY", "dummy-r3c-neg-obs-key");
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
            Environment.SetEnvironmentVariable("TINYHARNESS_R3C_NEG_OBS_KEY", prevEnv);
        }

        // 基线可正常严格恢复并进入 ConversationContext。
        var baseline         = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restoredBaseline = SessionResume.Restore(baseline, workDir, TextOnlyModel, SystemPrompt);
        Assert.That(restoredBaseline.Context.ImageObservations.Count(o => o.Status == ImageObservationStatus.Completed), Is.EqualTo(1));

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

        var inputIdHex = pendingImages.Input.Id.ToString("N");

        async Task AssertStrictResumeRejectedAsync(string scenario)
        {
            var ex = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption), scenario);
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

        // 1. session_image_input.model_epoch 与 imgmeta 元数据 ModelEpoch 失配 -> DataCorruption。
        long origEpoch;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT model_epoch FROM session_image_input WHERE session_id = $sid AND input_id = $iid;";
            q.Parameters.AddWithValue("$sid", sessionId);
            q.Parameters.AddWithValue("$iid", inputIdHex);
            origEpoch = (long)q.ExecuteScalar()!;
        }

        ExecSql("UPDATE session_image_input SET model_epoch = $bad WHERE session_id = $sid AND input_id = $iid;",
                ("$bad", origEpoch + 7), ("$iid", inputIdHex));
        await AssertStrictResumeRejectedAsync("session_image_input.model_epoch diverges from fact.ModelEpoch");
        ExecSql("UPDATE session_image_input SET model_epoch = $orig WHERE session_id = $sid AND input_id = $iid;",
                ("$orig", origEpoch), ("$iid", inputIdHex));

        // 2. imgmeta blob 内的 Input.Id 与 session_image_input.input_id 行不符（即使 blob byte_length/sha256 合法）-> DataCorruption。
        string origMetaCid;
        string origMetaOwner;
        string origMetaBody;
        long   origMetaLen;
        string origMetaSha;
        long   origMetaUtc;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT content_id, source_owner_id, body_text, byte_length, sha256, created_utc FROM content_blob WHERE session_id = $sid AND source_scope = 'user_input' AND source_owner_id = $owner;";
            q.Parameters.AddWithValue("$sid", sessionId);
            q.Parameters.AddWithValue("$owner", $"imgmeta:{inputIdHex}");
            using var r = q.ExecuteReader();
            r.Read();
            origMetaCid   = r.GetString(0);
            origMetaOwner = r.GetString(1);
            origMetaBody  = r.GetString(2);
            origMetaLen   = r.GetInt64(3);
            origMetaSha   = r.GetString(4);
            origMetaUtc   = r.GetInt64(5);
        }

        string currentMetaCid = origMetaCid;

        void ReplaceMetaBlob(string newCid, string body, long byteLen, string sha)
        {
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM content_blob WHERE session_id = $sid AND content_id = $cid;";
                del.Parameters.AddWithValue("$sid", sessionId);
                del.Parameters.AddWithValue("$cid", currentMetaCid);
                del.ExecuteNonQuery();
            }

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc)
                    VALUES ($sid, $cid, 'user_input', $owner, $body, $len, $sha, $utc);
                    """;
                ins.Parameters.AddWithValue("$sid", sessionId);
                ins.Parameters.AddWithValue("$cid", newCid);
                ins.Parameters.AddWithValue("$owner", origMetaOwner);
                ins.Parameters.AddWithValue("$body", body);
                ins.Parameters.AddWithValue("$len", byteLen);
                ins.Parameters.AddWithValue("$sha", sha);
                ins.Parameters.AddWithValue("$utc", origMetaUtc);
                ins.ExecuteNonQuery();
            }

            currentMetaCid = newCid;
            tx.Commit();
        }

        var wrongInputId = Guid.NewGuid().ToString("D");
        var tamperedMeta = origMetaBody.Replace(pendingImages.Input.Id.ToString("D"), wrongInputId, StringComparison.OrdinalIgnoreCase);
        Assert.That(tamperedMeta, Is.Not.EqualTo(origMetaBody));
        var tamperedMetaBytes = Encoding.UTF8.GetBytes(tamperedMeta);
        var tamperedMetaSha   = Convert.ToHexStringLower(SHA256.HashData(tamperedMetaBytes));
        // 使用真实确定性 content_id 写入篡改后的 imgmeta，确保通过确定性 ID 校验并精确命中 fact.Input.Id 失配检查。
        var tamperedMetaCid = SessionContentBlobStore.ComputeDeterministicContentId(
            sessionId, SessionContentSourceScope.UserInput, origMetaOwner, tamperedMetaSha);
        ReplaceMetaBlob(tamperedMetaCid, tamperedMeta, tamperedMetaBytes.Length, tamperedMetaSha);
        var inputIdMismatchEx = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
        Assert.That(inputIdMismatchEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(inputIdMismatchEx.Message, Does.Contain("Input.Id"));
        ReplaceMetaBlob(origMetaCid, origMetaBody, origMetaLen, origMetaSha);

        // 读取原始的 Unknown 与 Completed image-observation 控制事件用于逐项篡改测试。
        var obsRows = new List<(long CommitPos, int EventIndex, string EventId, long? Revision, string Payload)>();
        using (var q = conn.CreateCommand())
        {
            q.CommandText = """
                SELECT commit_position, event_index, event_id, revision, payload_json
                FROM session_control_event
                WHERE session_id = $sid AND event_kind = 'image-observation'
                ORDER BY commit_position ASC, event_index ASC;
                """;
            q.Parameters.AddWithValue("$sid", sessionId);
            using var r = q.ExecuteReader();
            while (r.Read())
                obsRows.Add((r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetInt64(3), r.GetString(4)));
        }

        var unknownRow   = obsRows.Single(r => r.Payload.Contains("\"state\":\"Unknown\"", StringComparison.Ordinal));
        var completedRow = obsRows.Single(r => r.Payload.Contains("\"state\":\"Completed\"", StringComparison.Ordinal));

        void UpdateObsPayload((long CommitPos, int EventIndex, string EventId, long? Revision, string Payload) row, string newPayload)
        {
            using var tx = conn.BeginTransaction();
            using (var del = conn.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM session_control_event WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx;";
                del.Parameters.AddWithValue("$sid", sessionId);
                del.Parameters.AddWithValue("$pos", row.CommitPos);
                del.Parameters.AddWithValue("$idx", row.EventIndex);
                del.ExecuteNonQuery();
            }

            using (var ins = conn.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ($sid, $pos, $idx, $eid, 'image-observation', $rev, $json);
                    """;
                ins.Parameters.AddWithValue("$sid", sessionId);
                ins.Parameters.AddWithValue("$pos", row.CommitPos);
                ins.Parameters.AddWithValue("$idx", row.EventIndex);
                ins.Parameters.AddWithValue("$eid", row.EventId);
                ins.Parameters.AddWithValue("$rev", (object?)row.Revision ?? DBNull.Value);
                ins.Parameters.AddWithValue("$json", newPayload);
                ins.ExecuteNonQuery();
            }

            tx.Commit();
        }

        string MutateJson(string json, Action<JsonObject> mutate)
        {
            var obj = JsonNode.Parse(json)!.AsObject();
            mutate(obj);
            return obj.ToJsonString();
        }

        // 3. 空 images 的 Completed 预读观察（此前会令 ConversationContext.SetImageObservation 访问 Images[0] 越界）-> DataCorruption。
        UpdateObsPayload(unknownRow, MutateJson(unknownRow.Payload, o =>
        {
            o.Remove("inputId");
            o.Remove("attachmentId");
            o.Remove("sha256");
            o["images"] = new JsonArray();
        }));
        UpdateObsPayload(completedRow, MutateJson(completedRow.Payload, o =>
        {
            o.Remove("inputId");
            o.Remove("attachmentId");
            o.Remove("sha256");
            o["images"] = new JsonArray();
        }));
        await AssertStrictResumeRejectedAsync("Completed pre-read observation with empty images array");
        UpdateObsPayload(unknownRow, unknownRow.Payload);
        UpdateObsPayload(completedRow, completedRow.Payload);

        // 4. 非法状态转移：终态 Completed 再次被覆盖（篡改首条为 Completed，次条仍为 Completed）-> DataCorruption。
        UpdateObsPayload(unknownRow, MutateJson(unknownRow.Payload, o => o["state"] = "Completed"));
        await AssertStrictResumeRejectedAsync("Overwriting terminal Completed observation");

        // 5. 非法状态转移：Unknown -> Unknown -> DataCorruption。
        UpdateObsPayload(unknownRow, unknownRow.Payload);
        UpdateObsPayload(completedRow, MutateJson(completedRow.Payload, o => o["state"] = "Unknown"));
        await AssertStrictResumeRejectedAsync("Unknown -> Unknown duplicate non-terminal transition");
        UpdateObsPayload(completedRow, completedRow.Payload);

        // 6. 跨状态篡改不可变身份（key 变化）-> DataCorruption。
        UpdateObsPayload(completedRow, MutateJson(completedRow.Payload, o => o["key"] = new string('a', 64)));
        await AssertStrictResumeRejectedAsync("Changing observation key across Unknown -> Completed");
        UpdateObsPayload(completedRow, completedRow.Payload);

        // 7. 观察引用未知 RunId -> DataCorruption。
        var fakeRunId = Guid.NewGuid().ToString("N");
        UpdateObsPayload(unknownRow, MutateJson(unknownRow.Payload, o => o["runId"] = fakeRunId));
        UpdateObsPayload(completedRow, MutateJson(completedRow.Payload, o => o["runId"] = fakeRunId));
        await AssertStrictResumeRejectedAsync("Observation referencing unknown runId");
        UpdateObsPayload(unknownRow, unknownRow.Payload);
        UpdateObsPayload(completedRow, completedRow.Payload);

        // 8. 观察引用未进入规范历史的图片或篡改原图 SHA-256 -> DataCorruption。
        var badSha = new string('e', 64);
        UpdateObsPayload(unknownRow, MutateJson(unknownRow.Payload, o =>
        {
            o["sha256"] = badSha;
            o["images"]!.AsArray()[0]!.AsObject()["sha256"] = badSha;
        }));
        UpdateObsPayload(completedRow, MutateJson(completedRow.Payload, o =>
        {
            o["sha256"] = badSha;
            o["images"]!.AsArray()[0]!.AsObject()["sha256"] = badSha;
        }));
        await AssertStrictResumeRejectedAsync("Observation referencing mismatched attachment sha256");
        UpdateObsPayload(unknownRow, unknownRow.Payload);
        UpdateObsPayload(completedRow, completedRow.Payload);

        // 全部恢复后再次严格恢复必须通过。
        var recovered = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        var restored  = SessionResume.Restore(recovered, workDir, TextOnlyModel, SystemPrompt);
        Assert.That(restored.Context.ImageObservations.Count(o => o.Status == ImageObservationStatus.Completed), Is.EqualTo(1));
    }

    [Test]
    public async Task Negative_TurnBlobScopeOwnerMissing_DeterministicIdMismatch_AndSameScopeCrossLinks_AreRejectedWithExactReasons()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-blob-owner-and-det-id");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 构造含：图片输入(imgmeta)、受保护推理(protocol_opaque)、两次工具调用(两个独立 tool_arguments)、两次压缩检查点(旧 cp1 + 活跃 cp2)的完整会话。
        var multiImages = MultimodalVisionModelTests.CreateImages();
        var tool        = new ScriptedTool("read_doc", "filesystem.read", "read doc");
        var model       = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ReasoningItem, ReasoningProtectedData = "enc_secret_turn_leak_check", ReasoningItemId = "rs_turn_1" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "c_1", ToolCallFunctionName = "read_doc", ToolCallArgumentsDelta = """{"k":"v1"}""" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "c_2", ToolCallFunctionName = "read_doc", ToolCallArgumentsDelta = """{"k":"v2"}""" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        model.Enqueue(FakeChatClient.Text("Turn 1 complete."));
        model.Enqueue(FakeChatClient.Text("Turn 2 complete."));

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, NativeVisionModel, CreateOptions(NativeVisionModel), model, new ToolRegistry([tool]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var opts = CreateOptions(NativeVisionModel);
            var binding = new SessionModelBinding(NativeVisionModel, model, opts.Context, opts.ReasoningEffort,
                                                  "route-native", "prof-native", null, ownsClient : false)
            {
                SupportsImageInput = true
            };
            await host.ChangeModelAsync(binding, CancellationToken.None);

            var r1 = await host.SubmitTurnAsync(multiImages, CancellationToken.None);
            Assert.That(r1.Result?.Status, Is.EqualTo(AgentStatus.Completed), r1.Result?.Error);
            var r2 = await host.SubmitTurnAsync("Second turn text", CancellationToken.None);
            Assert.That(r2.Result?.Status, Is.EqualTo(AgentStatus.Completed), r2.Result?.Error);
        }

        // 连续写入两个合法压缩检查点（cp-1 superseded -> cp-2 active），供同 scope 摘要错链负测使用。
        var snap1 = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "cp-batch-1", snap1.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-1", 1, 5, 1, "Older summary from cp-1.", [], "evt-cp-1")]),
            CancellationToken.None);
        var snap2 = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "cp-batch-2", snap2.LastCommitPosition, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                [new RecordCompactionCheckpointFact("cp-2", 1, 6, 1, "Active summary from cp-2.", [], "evt-cp-2")]),
            CancellationToken.None);

        var baseline = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(baseline.Turns.Count, Is.EqualTo(2));
        Assert.That(baseline.Conversation!.State!.Summary, Is.EqualTo("Active summary from cp-2."));

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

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

        async Task AssertRejectedWithReasonAsync(string expectedSubstring, string scenario)
        {
            var ex = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption), scenario);
            Assert.That(ex.Message, Does.Contain(expectedSubstring), scenario);
            Assert.That(ex.Message, Does.Not.Contain("enc_secret_turn_leak_check"), scenario);
        }

        var turn1Id     = QueryScalar("SELECT turn_id FROM session_turn WHERE session_id = $sid AND turn_order = 0;");
        var turn2Id     = QueryScalar("SELECT turn_id FROM session_turn WHERE session_id = $sid AND turn_order = 1;");
        var turn2Cid    = QueryScalar("SELECT user_input_content_id FROM session_turn WHERE session_id = $sid AND turn_order = 1;");
        var opaqueCid   = QueryScalar("SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'protocol_opaque' LIMIT 1;");
        var imgMetaCid  = QueryScalar("SELECT content_id FROM content_blob WHERE session_id = $sid AND source_scope = 'user_input' AND source_owner_id LIKE 'imgmeta:%' LIMIT 1;");
        var userMsg1Id  = QueryScalar("SELECT message_id FROM protocol_message WHERE session_id = $sid AND role = 'User' ORDER BY protocol_index ASC LIMIT 1;");
        var cp1SumCid   = QueryScalar("SELECT summary_content_id FROM context_checkpoint WHERE session_id = $sid AND checkpoint_id = 'cp-1';");
        var cp2SumCid   = QueryScalar("SELECT summary_content_id FROM context_checkpoint WHERE session_id = $sid AND checkpoint_id = 'cp-2';");
        var toolInv1    = QueryScalar("SELECT invocation_id FROM tool_call WHERE session_id = $sid AND call_id = 'c_1';");
        var tool1ArgCid = QueryScalar("SELECT arguments_content_id FROM tool_call WHERE session_id = $sid AND call_id = 'c_1';");
        var tool2ArgCid = QueryScalar("SELECT arguments_content_id FROM tool_call WHERE session_id = $sid AND call_id = 'c_2';");

        // 1. session_turn.user_input_content_id 错链 protocol_opaque -> 拒绝，绝不将受保护推理读作 PersistedTurn.UserInput。
        ExecSql("UPDATE session_turn SET user_input_content_id = $cid WHERE session_id = $sid AND turn_id = $tid;",
                ("$cid", opaqueCid), ("$tid", turn2Id));
        await AssertRejectedWithReasonAsync("forbidden source_scope", "session_turn linked to protocol_opaque");

        // 2. session_turn.user_input_content_id 错链同 scope 合法 imgmeta:{inputId} -> 拒绝（source_owner_id 不匹配 turn:{turnId}）。
        ExecSql("UPDATE session_turn SET user_input_content_id = $cid WHERE session_id = $sid AND turn_id = $tid;",
                ("$cid", imgMetaCid), ("$tid", turn2Id));
        await AssertRejectedWithReasonAsync("invalid source_owner_id", "session_turn linked to imgmeta blob");

        // 3. session_turn.user_input_content_id 指向缺失的 content_blob（临时关闭外键模拟落盘缺行）-> 拒绝，绝不被 INNER JOIN 静默丢弃！
        ExecSql("PRAGMA foreign_keys = OFF;");
        try
        {
            ExecSql("UPDATE session_turn SET user_input_content_id = 'cb-missing-turn-blob' WHERE session_id = $sid AND turn_id = $tid;",
                    ("$tid", turn2Id));
            await AssertRejectedWithReasonAsync("missing user_input content_blob", "session_turn missing content_blob row");
        }
        finally
        {
            ExecSql("UPDATE session_turn SET user_input_content_id = $cid WHERE session_id = $sid AND turn_id = $tid;",
                    ("$cid", turn2Cid), ("$tid", turn2Id));
            ExecSql("PRAGMA foreign_keys = ON;");
        }

        string originalPartCid;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT content_id FROM protocol_message_part
                WHERE session_id = $sid AND message_id = $mid AND part_index = 0;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$mid", userMsg1Id);
            originalPartCid = (string)cmd.ExecuteScalar()!;
        }

        try
        {
            // 4. protocol_message_part (User/text) 错链同 scope 合法 imgmeta:{inputId} JSON -> 拒绝（source_owner_id 不匹配）。
            ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                    ("$cid", imgMetaCid), ("$mid", userMsg1Id));
            await AssertRejectedWithReasonAsync("invalid source_owner_id", "User/text part linked to imgmeta blob");

            // 5. protocol_message_part (User/text) 跨 turn 错链 turn2 的合法 user_input blob -> 拒绝（created_commit_pos / owner 不匹配）。
            ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                    ("$cid", turn2Cid), ("$mid", userMsg1Id));
            await AssertRejectedWithReasonAsync("invalid source_owner_id", "User/text part linked to another turn's user_input");
        }
        finally
        {
            ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                    ("$cid", originalPartCid), ("$mid", userMsg1Id));
        }

        // 6. active context_checkpoint (cp-2) 错链旧 cp-1 的合法 compaction_summary blob -> 拒绝（source_owner_id 应为 cp:cp-2）。
        ExecSql("PRAGMA foreign_keys = OFF;");
        try
        {
            // 用 DELETE + INSERT 绕过 trg_context_checkpoint_immutable_identity 模拟落盘篡改 summary_content_id。
            string cp2EventId;
            long   cp2Pos;
            int    cp2EvtIdx;
            int    cp2Ord;
            int    cp2Fs;
            int    cp2Fe;
            long?  cp2Rev;
            using (var q = conn.CreateCommand())
            {
                q.CommandText = """
                    SELECT checkpoint_ordinal, fold_start_message_index, fold_end_message_index,
                           model_selection_revision, created_commit_pos, created_event_index, event_id
                    FROM context_checkpoint WHERE session_id = $sid AND checkpoint_id = 'cp-2';
                    """;
                q.Parameters.AddWithValue("$sid", sessionId);
                using var r = q.ExecuteReader();
                r.Read();
                cp2Ord     = r.GetInt32(0);
                cp2Fs      = r.GetInt32(1);
                cp2Fe      = r.GetInt32(2);
                cp2Rev     = r.IsDBNull(3) ? null : r.GetInt64(3);
                cp2Pos     = r.GetInt64(4);
                cp2EvtIdx  = r.GetInt32(5);
                cp2EventId = r.GetString(6);
            }

            void ReplaceCp2Summary(string summaryCid)
            {
                using var tx = conn.BeginTransaction();
                using (var del = conn.CreateCommand())
                {
                    del.Transaction = tx;
                    del.CommandText = "DELETE FROM context_checkpoint WHERE session_id = $sid AND checkpoint_id = 'cp-2';";
                    del.Parameters.AddWithValue("$sid", sessionId);
                    del.ExecuteNonQuery();
                }

                using (var ins = conn.CreateCommand())
                {
                    ins.Transaction = tx;
                    ins.CommandText = """
                        INSERT INTO context_checkpoint (
                            session_id, checkpoint_id, checkpoint_ordinal, fold_start_message_index, fold_end_message_index,
                            model_selection_revision, summary_content_id, status, created_commit_pos, created_event_index, event_id
                        ) VALUES ($sid, 'cp-2', $ord, $fs, $fe, $rev, $scid, 'active', $pos, $eidx, $eid);
                        """;
                    ins.Parameters.AddWithValue("$sid", sessionId);
                    ins.Parameters.AddWithValue("$ord", cp2Ord);
                    ins.Parameters.AddWithValue("$fs", cp2Fs);
                    ins.Parameters.AddWithValue("$fe", cp2Fe);
                    ins.Parameters.AddWithValue("$rev", (object?)cp2Rev ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$scid", summaryCid);
                    ins.Parameters.AddWithValue("$pos", cp2Pos);
                    ins.Parameters.AddWithValue("$eidx", cp2EvtIdx);
                    ins.Parameters.AddWithValue("$eid", cp2EventId);
                    ins.ExecuteNonQuery();
                }

                tx.Commit();
            }

            ReplaceCp2Summary(cp1SumCid);
            await AssertRejectedWithReasonAsync("invalid source_owner_id", "active cp-2 linked to old cp-1 summary blob");
            ReplaceCp2Summary(cp2SumCid);
        }
        finally
        {
            ExecSql("PRAGMA foreign_keys = ON;");
        }

        // 7. tool_call.arguments_content_id 错链另一调用的合法 tool_arguments blob -> 拒绝（source_owner_id 不匹配）。
        ExecSql("UPDATE tool_call SET arguments_content_id = $cid WHERE session_id = $sid AND invocation_id = $inv;",
                ("$cid", tool2ArgCid), ("$inv", toolInv1));
        await AssertRejectedWithReasonAsync("invalid source_owner_id", "tool_call_declaration linked to another invocation's tool_arguments");
        ExecSql("UPDATE tool_call SET arguments_content_id = $cid WHERE session_id = $sid AND invocation_id = $inv;",
                ("$cid", tool1ArgCid), ("$inv", toolInv1));

        // 8. content_blob 正文/长度/SHA 自洽，但 content_id 与 ComputeDeterministicContentId 不符 -> 拒绝（deterministic identity verification）。
        string origTurn2Body;
        long   origTurn2Len;
        string origTurn2Sha;
        long   origTurn2Utc;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT body_text, byte_length, sha256, created_utc FROM content_blob WHERE session_id = $sid AND content_id = $cid;";
            q.Parameters.AddWithValue("$sid", sessionId);
            q.Parameters.AddWithValue("$cid", turn2Cid);
            using var r = q.ExecuteReader();
            r.Read();
            origTurn2Body = r.GetString(0);
            origTurn2Len  = r.GetInt64(1);
            origTurn2Sha  = r.GetString(2);
            origTurn2Utc  = r.GetInt64(3);
        }

        ExecSql("PRAGMA foreign_keys = OFF;");
        try
        {
            var spoofedText  = "Spoofed turn text with valid sha/len but wrong deterministic content_id";
            var spoofedBytes = Encoding.UTF8.GetBytes(spoofedText);
            var spoofedSha   = Convert.ToHexStringLower(SHA256.HashData(spoofedBytes));
            ExecSql("DELETE FROM content_blob WHERE session_id = $sid AND content_id = $cid;", ("$cid", turn2Cid));
            ExecSql("""
                INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc)
                VALUES ($sid, $cid, 'user_input', $owner, $body, $len, $sha, $utc);
                """, ("$cid", turn2Cid), ("$owner", $"turn:{turn2Id}"), ("$body", spoofedText), ("$len", spoofedBytes.Length), ("$sha", spoofedSha), ("$utc", origTurn2Utc));
            await AssertRejectedWithReasonAsync("deterministic identity verification", "content_blob deterministic content_id mismatch");
        }
        finally
        {
            ExecSql("DELETE FROM content_blob WHERE session_id = $sid AND content_id = $cid;", ("$cid", turn2Cid));
            ExecSql("""
                INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc)
                VALUES ($sid, $cid, 'user_input', $owner, $body, $len, $sha, $utc);
                """, ("$cid", turn2Cid), ("$owner", $"turn:{turn2Id}"), ("$body", origTurn2Body), ("$len", origTurn2Len), ("$sha", origTurn2Sha), ("$utc", origTurn2Utc));
            ExecSql("PRAGMA foreign_keys = ON;");
        }

        // 全部恢复后再次严格恢复必须通过。
        var recovered = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(recovered.Turns.Count, Is.EqualTo(2));
        Assert.That(recovered.Conversation!.State!.Summary, Is.EqualTo("Active summary from cp-2."));
    }

    [Test]
    public async Task Negative_SameTurnOwnerDifferentBlob_IncompleteProtocolBoundary_AndInvalidCheckpointSequences_AreRejected()
    {
        using var ws       = new R2BTestWorkspace("r3c-neg-r4-invariants");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 构造无压缩会话：0=System, 1=User, 2=Assistant(c_1, c_2), 3=Tool(c_1), 4=Tool(c_2), 5=Assistant(final)
        var tool  = new ScriptedTool("read_doc", "filesystem.read", "read doc");
        var model = new FakeChatClient();
        model.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "c_1", ToolCallFunctionName = "read_doc", ToolCallArgumentsDelta = """{"i":1}""" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "c_2", ToolCallFunctionName = "read_doc", ToolCallArgumentsDelta = """{"i":2}""" },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        model.Enqueue(FakeChatClient.Text("All tools done."));

        string sessionId;
        using (var host = new ChatSessionHost(
                   workDir, TextOnlyModel, CreateOptions(TextOnlyModel), model, new ToolRegistry([tool]),
                   SystemPrompt, sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Run two tools", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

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

        async Task AssertRejectedWithReasonAsync(string expectedSubstring, string scenario)
        {
            var ex = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
            Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption), scenario);
            Assert.That(ex.Message, Does.Contain(expectedSubstring), scenario);
        }

        // 1. 同 owner (turn:{turnId}) 但不同合法 content_blob 替换 User/text 分片 -> 必须因与 session_turn.user_input_content_id 不一致而拒绝。
        var turn1Id   = QueryScalar("SELECT turn_id FROM session_turn WHERE session_id = $sid AND turn_order = 0;");
        var turn1Cid  = QueryScalar("SELECT user_input_content_id FROM session_turn WHERE session_id = $sid AND turn_order = 0;");
        var userMsgId = QueryScalar("SELECT message_id FROM protocol_message WHERE session_id = $sid AND role = 'User' LIMIT 1;");

        string altSameOwnerCid;
        using (var tx = conn.BeginTransaction())
        {
            var altBlob = SessionContentBlobStore.PutOrShare(
                conn, tx, sessionId, SessionContentSourceScope.UserInput, $"turn:{turn1Id}",
                "Injected alternate text sharing the same turn owner",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value;
            altSameOwnerCid = altBlob.ContentId;
            tx.Commit();
        }

        Assert.That(altSameOwnerCid, Is.Not.EqualTo(turn1Cid));
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", altSameOwnerCid), ("$mid", userMsgId));
        await AssertRejectedWithReasonAsync("invalid source_owner_id", "User/text replaced with different valid blob sharing same turn:{turnId} owner");
        ExecSql("UPDATE protocol_message_part SET content_id = $cid WHERE session_id = $sid AND message_id = $mid AND part_index = 0;",
                ("$cid", turn1Cid), ("$mid", userMsgId));

        // 2. 无压缩场景下，complete_protocol_boundary 被篡改落在工具组中段（3=仅 Assistant 声明，4=仅答复 c_1 缺 c_2）-> 严格拒绝，不静默回退。
        ExecSql("UPDATE session SET complete_protocol_boundary = 3 WHERE session_id = $sid;");
        await AssertRejectedWithReasonAsync("unpaired tool call(s)", "complete_protocol_boundary=3 splits after Assistant tool declaration");

        ExecSql("UPDATE session SET complete_protocol_boundary = 4 WHERE session_id = $sid;");
        await AssertRejectedWithReasonAsync("unpaired tool call(s)", "complete_protocol_boundary=4 splits between Tool c_1 and Tool c_2");

        // 恢复合法 boundary=6。
        ExecSql("UPDATE session SET complete_protocol_boundary = 6 WHERE session_id = $sid;");
        var restoredClean = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(restoredClean.Conversation!.Messages.Count, Is.EqualTo(6));

        // 3. 正常未推进尾部：启动新 Run 并在 protocol_index=6 追加未配对 Assistant 工具声明（complete_protocol_boundary 保持 6 不推进）-> 合法通过。
        var snap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        var tailRunId = Guid.NewGuid().ToString("N");
        var tailMsgId = $"{sessionId}:msg:0000000006";
        var now       = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var tailReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "tail-unpaired-batch", snap.LastCommitPosition, now,
            [
                new StartRunFact(turn1Id, tailRunId, 1, 1),
                new DeclareToolCallFact(turn1Id, tailRunId, "call-tail-1", "c_tail_1", 0, 0, "read_doc", $"{sessionId}:tool:{tailRunId}:call-tail-1", "{}", "evt-tail-decl"),
                new AppendProtocolMessageFact(
                    RunId : tailRunId,
                    MessageId : tailMsgId,
                    ProtocolIndex : 6,
                    Role : "Assistant",
                    TextContent : null,
                    AdvanceCompleteBoundary : false,
                    EventId : "evt-tail-msg",
                    DeclaredTools : [new SessionContentDeclaredToolPart("call-tail-1", "c_tail_1")])
            ]),
            CancellationToken.None);

        var withUnadvancedTail = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(withUnadvancedTail.Conversation!.Messages.Count, Is.EqualTo(6),
                    "Normal un-advanced unpaired tail beyond complete_protocol_boundary must remain readable.");

        // 显式恢复窗口（RecoverSession）后继续追加新回合，确认显式恢复窗口仍完整保留并过滤已回退尾部。
        var recReceipt = await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "tail-recover-batch", tailReceipt.CommitPosition, now + 1,
                [new RecoverSessionFact(tailRunId, 6, "explicit recovery after tail crash", "evt-tail-rec")]),
            CancellationToken.None);
        var turn2Id = Guid.NewGuid().ToString("N");
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "turn2-after-rec", recReceipt.CommitPosition, now + 2,
                [new StartTurnWithUserMessageFact(turn2Id, 1, "After recovery", $"{sessionId}:msg:0000000007", 7, $"{sessionId}:u:1", "evt-t2-msg")]),
            CancellationToken.None);

        var afterRecovery = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(afterRecovery.Conversation!.Messages.Count, Is.EqualTo(7),
                    "Rewound index 6 must be hidden while post-recovery index 7 is included.");
        Assert.That(afterRecovery.Conversation.Messages[^1].Content, Is.EqualTo("After recovery"));

        // 4. checkpoint 状态序列校验：写入 cp-1 (superseded) -> cp-2 (active)，覆盖所有非法与合法（含 invalidated）组合。
        var snapCp1 = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "r4-cp-1", snapCp1.LastCommitPosition, now + 3,
                [new RecordCompactionCheckpointFact("r4-cp-1", 1, 6, 1, "Summary 1", [], "evt-r4-cp1")]),
            CancellationToken.None);
        var snapCp2 = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
        await store.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, "r4-cp-2", snapCp2.LastCommitPosition, now + 4,
                [new RecordCompactionCheckpointFact("r4-cp-2", 1, 7, 1, "Summary 2", [], "evt-r4-cp2")]),
            CancellationToken.None);

        // 4a. [superseded, superseded]（末尾为 superseded 且无后继）-> DataCorruption。
        ExecSql("UPDATE context_checkpoint SET status = 'superseded' WHERE session_id = $sid AND checkpoint_id = 'r4-cp-2';");
        await AssertRejectedWithReasonAsync("'superseded' with no successor", "latest checkpoint is superseded with no successor");

        // 4b. [active, superseded]（旧 active、新 superseded）-> DataCorruption。
        ExecSql("UPDATE context_checkpoint SET status = 'active' WHERE session_id = $sid AND checkpoint_id = 'r4-cp-1';");
        await AssertRejectedWithReasonAsync("'active' before later checkpoint", "old active followed by newer superseded");

        // 4c. [active, invalidated]（旧 active、新 invalidated）-> DataCorruption。
        ExecSql("UPDATE context_checkpoint SET status = 'invalidated' WHERE session_id = $sid AND checkpoint_id = 'r4-cp-2';");
        await AssertRejectedWithReasonAsync("'active' before later checkpoint", "old active followed by newer invalidated");

        // 4d. [superseded, invalidated]（合法失效序列）-> 必须正常通过且 HasState == false。
        ExecSql("UPDATE context_checkpoint SET status = 'superseded' WHERE session_id = $sid AND checkpoint_id = 'r4-cp-1';");
        var invalidatedResult = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(invalidatedResult.Conversation!.HasState, Is.False);
        Assert.That(invalidatedResult.Conversation.State, Is.Null);

        // 恢复 [superseded, active] 并确认正常通过。
        ExecSql("UPDATE context_checkpoint SET status = 'active' WHERE session_id = $sid AND checkpoint_id = 'r4-cp-2';");
        var finalOk = await SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None);
        Assert.That(finalOk.Conversation!.HasState, Is.True);
        Assert.That(finalOk.Conversation.State!.Summary, Is.EqualTo("Summary 2"));
    }

    private sealed class ScriptedTool(string name, string capability, string summary) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = summary,
            Parameters  = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            CallId     = call.Id,
            ToolName   = name,
            Capability = capability,
            Summary    = summary,
            Arguments  = new JsonObject()
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult { Succeeded = true, Content = "doc-content-ok" });
    }
}
