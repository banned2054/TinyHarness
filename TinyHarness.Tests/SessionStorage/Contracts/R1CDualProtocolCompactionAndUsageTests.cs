using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2C;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         R1-C 批次二：双协议（Chat Completions / Responses）× 压缩状态 4 组合三路径等价对照，
///         外加非初始模型选择、多检查点演进、项目规则与图片来源的三路径对照、损坏检查点双端拒绝、
///         以及严格双向唯一用量对账（含多对一/一对多/空值/跨批/跨 Run 反例与 308/309 异常保留）。
///     </para>
///     <para>
///         R1-C Batch 2: three-path equivalence across all 4 protocol × compaction combinations plus non-initial model
///         selection, multi-checkpoint evolution, project instructions, image inputs, corrupted-checkpoint rejections,
///         and strict bijective usage reconciliation (many-to-one, one-to-many, null, cross-batch, cross-run, 308/309).
///     </para>
/// </summary>
public sealed class R1CDualProtocolCompactionAndUsageTests
{
    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task ThreePathEquivalence_Continuous_StrictResumed_And_TargetMapped_MatchCanonicalAndHttpJson(
        ChatApiKind apiKind, bool compacted)
    {
        using var ws     = new TestTempDir();
        using var dir    = new TestTempDir();
        using var server = new MockSseServer();
        server.Start();

        var sse = apiKind == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("continued")
            : SessionResumeProtocolBaselineTests.ChatCompletionsTextSse("continued");
        server.EnqueueRaw(sse);
        server.EnqueueRaw(sse);
        server.EnqueueRaw(sse);
        server.EnqueueRaw(sse);

        var identity   = new SessionModelIdentity(SessionResumeProtocolBaselineTests.Model, server.BaseUrl, apiKind);
        var permission = SessionResumeProtocolBaselineTests.DefaultPermissionSelection();

        var (messagesA, stateA, foldStartA, foldEndA) = SessionResumeProtocolBaselineTests.BuildProtocolFixture(compacted);
        var (messagesB, stateB, foldStartB, foldEndB) = SessionResumeProtocolBaselineTests.BuildProtocolFixture(compacted);

        // 路径 A：持续未关闭会话
        var (sessionA, contextA) = SessionResumeProtocolBaselineTests.BuildSessionAndContext(
            ws.Root, identity, messagesA, stateA, compacted, foldStartA, foldEndA, permission);
        using var innerA = (MicrosoftAiChatClient)ModelClientFactory.Create(
            SessionResumeProtocolBaselineTests.Model, server.BaseUrl, "test-key", apiKind);
        var clientA = new SessionResumeProtocolBaselineTests.CapturingChatClient(innerA);
        using var hostA = new ChatSessionHost(sessionA, contextA, SessionResumeProtocolBaselineTests.CreateOptions(),
                                              clientA, new ToolRegistry([]), SessionResumeProtocolBaselineTests.SystemPrompt);
        var runA = await hostA.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
        Assert.That(runA.Result!.Status, Is.EqualTo(AgentStatus.Completed));

        // 路径 B：真实落盘 -> 关闭 -> 重开 -> SessionResume.Restore 严格恢复 -> 同一生产请求路径
        var (sessionB, contextB) = SessionResumeProtocolBaselineTests.BuildSessionAndContext(
            ws.Root, identity, messagesB, stateB, compacted, foldStartB, foldEndB, permission);
        var sessionId = sessionB.Id;
        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await SessionResumeProtocolBaselineTests.CommitPermissionSelectionAsync(writer, sessionB, contextB, permission);
        }

        using var targetCopyDir = new TestTempDir();
        var srcJournal = Path.Combine(dir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var cJournal   = Path.Combine(targetCopyDir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        File.Copy(srcJournal, cJournal);

        using (var reopened = await LegacyJsonlFixture.OpenExistingAsync(
                   dir.Root, sessionId, CancellationToken.None, enableRunRecorder: true))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, identity,
                                                 SessionResumeProtocolBaselineTests.SystemPrompt,
                                                 SessionResumeProtocolBaselineTests.CreateContextOptions());
            using var innerB = (MicrosoftAiChatClient)ModelClientFactory.Create(
                SessionResumeProtocolBaselineTests.Model, server.BaseUrl, "test-key", apiKind);
            var clientB = new SessionResumeProtocolBaselineTests.CapturingChatClient(innerB);
            using var hostB = new ChatSessionHost(restored.Session, restored.Context,
                                                  SessionResumeProtocolBaselineTests.CreateOptions(),
                                                  clientB, new ToolRegistry([]),
                                                  SessionResumeProtocolBaselineTests.SystemPrompt,
                                                  sessionWriter : reopened);
            var runB = await hostB.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
            Assert.That(runB.Result!.Status, Is.EqualTo(AgentStatus.Completed));

            // 路径 C：从原始顺序 JSONL 批次经 TargetContractMappingParticipant 独立重建并走同一生产 HTTP 请求路径
            var rawSource = RawJournalSourceLoader.LoadFromFile(cJournal, sessionId);
            var mappedC   = TargetContractMappingParticipant.MapFromRawSource(
                rawSource, targetCopyDir.Root, ws.Root, identity, SessionResumeProtocolBaselineTests.SystemPrompt,
                SessionResumeProtocolBaselineTests.CreateContextOptions());
            var (sessionC, contextC) = RebuildRuntimeFromTargetMapped(mappedC.Snapshot,
                                                                      SessionResumeProtocolBaselineTests.CreateContextOptions());
            using var innerC = (MicrosoftAiChatClient)ModelClientFactory.Create(
                SessionResumeProtocolBaselineTests.Model, server.BaseUrl, "test-key", apiKind);
            var clientC = new SessionResumeProtocolBaselineTests.CapturingChatClient(innerC);
            using var hostC = new ChatSessionHost(sessionC, contextC,
                                                  SessionResumeProtocolBaselineTests.CreateOptions(),
                                                  clientC, new ToolRegistry([]),
                                                  SessionResumeProtocolBaselineTests.SystemPrompt);
            var runC = await hostC.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
            Assert.That(runC.Result!.Status, Is.EqualTo(AgentStatus.Completed));

            // 路径 D：从 targetCopyDir 经隔离 SQLite v3 导入并严格重读重建，走同一生产 HTTP 请求路径
            var sqliteSnapD = await new SqliteContractStorageParticipant().ObserveAsync(
                targetCopyDir.Root, sessionId, ws.Root, identity,
                SessionResumeProtocolBaselineTests.SystemPrompt,
                SessionResumeProtocolBaselineTests.CreateContextOptions());
            var (sessionD, contextD) = RebuildRuntimeFromTargetMapped(sqliteSnapD,
                                                                      SessionResumeProtocolBaselineTests.CreateContextOptions());
            using var innerD = (MicrosoftAiChatClient)ModelClientFactory.Create(
                SessionResumeProtocolBaselineTests.Model, server.BaseUrl, "test-key", apiKind);
            var clientD = new SessionResumeProtocolBaselineTests.CapturingChatClient(innerD);
            using var hostD = new ChatSessionHost(sessionD, contextD,
                                                  SessionResumeProtocolBaselineTests.CreateOptions(),
                                                  clientD, new ToolRegistry([]),
                                                  SessionResumeProtocolBaselineTests.SystemPrompt);
            var runD = await hostD.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
            Assert.That(runD.Result!.Status, Is.EqualTo(AgentStatus.Completed));

            var canonicalA = TestAssert.Single(clientA.Captured);
            var canonicalB = TestAssert.Single(clientB.Captured);
            var canonicalC = TestAssert.Single(clientC.Captured);
            var canonicalD = TestAssert.Single(clientD.Captured);
            SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(canonicalA, canonicalB);
            SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(canonicalA, canonicalC);
            SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(canonicalA, canonicalD);
        }

        Assert.That(server.Requests.Count, Is.EqualTo(4));
        var expectedPath = apiKind == ChatApiKind.Responses ? "/v1/responses" : "/v1/chat/completions";
        Assert.That(server.Requests[0].Path, Is.EqualTo(expectedPath));
        Assert.That(server.Requests[1].Path, Is.EqualTo(expectedPath));
        Assert.That(server.Requests[2].Path, Is.EqualTo(expectedPath));
        Assert.That(server.Requests[3].Path, Is.EqualTo(expectedPath));

        var bodyA = JsonNode.Parse(server.Requests[0].Body)!.AsObject();
        var bodyB = JsonNode.Parse(server.Requests[1].Body)!.AsObject();
        var bodyC = JsonNode.Parse(server.Requests[2].Body)!.AsObject();
        var bodyD = JsonNode.Parse(server.Requests[3].Body)!.AsObject();

        if (apiKind == ChatApiKind.ChatCompletions)
            SessionResumeProtocolBaselineTests.AssertChatCompletionsBody(bodyC, compacted, messagesA, stateA);
        else
            SessionResumeProtocolBaselineTests.AssertResponsesBody(bodyC, compacted, messagesA, stateA);

        Assert.That(JsonNode.DeepEquals(bodyA, bodyB), Is.True, "HTTP JSON mismatch between A and B.");
        Assert.That(JsonNode.DeepEquals(bodyA, bodyC), Is.True, "HTTP JSON mismatch between A and C.");
        Assert.That(JsonNode.DeepEquals(bodyA, bodyD), Is.True, "HTTP JSON mismatch between A and D.");

        var mutatedC = bodyC.DeepClone().AsObject();
        mutatedC["model"] = "tampered-model";
        Assert.That(JsonNode.DeepEquals(bodyA, mutatedC), Is.False,
                    "Comparator must reject mutated HTTP request JSON.");
    }

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task SqliteFourCombinations_ParityAndNextCanonicalRequest_WithoutHttpListener(
        ChatApiKind apiKind, bool compacted)
    {
        using var ws  = new TestTempDir();
        using var dir = new TestTempDir();

        var identity   = new SessionModelIdentity(SessionResumeProtocolBaselineTests.Model, "https://example.invalid/v1", apiKind);
        var permission = SessionResumeProtocolBaselineTests.DefaultPermissionSelection();
        var (messages, state, foldStart, foldEnd) = SessionResumeProtocolBaselineTests.BuildProtocolFixture(compacted);
        var (session, context) = SessionResumeProtocolBaselineTests.BuildSessionAndContext(
            ws.Root, identity, messages, state, compacted, foldStart, foldEnd, permission);
        var sessionId = session.Id;

        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await SessionResumeProtocolBaselineTests.CommitPermissionSelectionAsync(writer, session, context, permission);
        }

        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, identity, SessionResumeProtocolBaselineTests.SystemPrompt,
            SessionResumeProtocolBaselineTests.CreateContextOptions());
        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, identity, SessionResumeProtocolBaselineTests.SystemPrompt,
            SessionResumeProtocolBaselineTests.CreateContextOptions());

        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();

        var (sessionSqlite, contextSqlite) = RebuildRuntimeFromTargetMapped(
            sqliteSnap, SessionResumeProtocolBaselineTests.CreateContextOptions());
        var clientLegacy = new FakeChatClient();
        clientLegacy.Enqueue(FakeChatClient.Text("continued"));
        var clientSqlite = new FakeChatClient();
        clientSqlite.Enqueue(FakeChatClient.Text("continued"));

        using (var reopened = await LegacyJsonlFixture.OpenExistingAsync(
                   dir.Root, sessionId, CancellationToken.None, enableRunRecorder: true))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, identity,
                                                 SessionResumeProtocolBaselineTests.SystemPrompt,
                                                 SessionResumeProtocolBaselineTests.CreateContextOptions());
            using var hostLegacy = new ChatSessionHost(restored.Session, restored.Context,
                                                       SessionResumeProtocolBaselineTests.CreateOptions(),
                                                       clientLegacy, new ToolRegistry([]),
                                                       SessionResumeProtocolBaselineTests.SystemPrompt,
                                                       sessionWriter: reopened);
            var runL = await hostLegacy.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
            Assert.That(runL.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        }

        using var hostSqlite = new ChatSessionHost(sessionSqlite, contextSqlite,
                                                   SessionResumeProtocolBaselineTests.CreateOptions(),
                                                   clientSqlite, new ToolRegistry([]),
                                                   SessionResumeProtocolBaselineTests.SystemPrompt);
        var runS = await hostSqlite.SubmitTurnAsync(SessionResumeProtocolBaselineTests.NextUserInput, CancellationToken.None);
        Assert.That(runS.Result!.Status, Is.EqualTo(AgentStatus.Completed));

        var reqL = TestAssert.Single(clientLegacy.RequestLog);
        var reqS = TestAssert.Single(clientSqlite.RequestLog);
        SessionResumeProtocolBaselineTests.AssertCanonicalRequestsEqual(reqL, reqS);
    }

    [Test]
    public async Task NonInitialModel_MultiCheckpoint_ProjectInstructions_ThreePathParity_AndCorruptedCheckpointRejection()
    {
        using var ws  = new TestTempDir();
        using var dir = new TestTempDir();
        var now       = new DateTimeOffset(2026, 12, 23, 14, 0, 0, TimeSpan.Zero);
        var modelV1   = new SessionModelIdentity("initial-model-v1", "https://example.invalid/v1", ChatApiKind.Responses);
        var modelV2   = new SessionModelIdentity("switched-model-v2", "https://example.invalid/v1", ChatApiKind.Responses);
        var optsV1    = new ContextOptions { ContextWindowTokens = 64_000, ReservedOutputTokens = 1_000 };
        var optsV2    = new ContextOptions { ContextWindowTokens = 128_000, ReservedOutputTokens = 2_000 };

        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, modelV1, now)
        {
            PermissionSelectionV2 = SessionResumeProtocolBaselineTests.DefaultPermissionSelection()
        };
        var sel1 = new SessionModelSelection
        {
            Revision = 1, PreviousRevision = 0, Model = modelV1, ContinuationEpoch = 0,
            MessageBoundary = 0, ReasoningStartMessageIndex = 0,
            ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
            ProjectionVersion = SessionModelSelection.CurrentProjectionVersion,
            Context = optsV1, SelectedUtc = now
        };
        session.RecordModelSelection(sel1);

        var context = new ConversationContext(optsV1);
        context.Append(ChatMessage.System(SessionResumeProtocolBaselineTests.SystemPrompt));
        var t1 = new SessionTurn("turn-1", "u1", now.AddSeconds(1));
        var r1 = new SessionRun("run-1", sessionId, t1.Id, now.AddSeconds(2), sel1);
        session.AddTurn(t1);
        t1.AddRun(r1);

        const string ruleText = "Always verify multi-checkpoint rules.";
        var ruleBytes = Encoding.UTF8.GetBytes(ruleText);
        var ruleDoc = new ProjectInstructionDocument
        {
            SourcePath = "AGENTS.md", ScopeDirectory = ".", Content = ruleText,
            ContentHash = Convert.ToHexString(SHA256.HashData(ruleBytes)),
            ByteCount = ruleBytes.Length, LoadedUtc = now
        };
        var ruleSnap = ProjectInstructionRenderer.Create([ruleDoc], ["."]);
        context.StageProjectInstructions(ruleSnap, "init", t1.Id, r1.Id);
        context.ConfirmProjectInstructions();

        context.Append(ChatMessage.User("u1"));
        context.Append(ChatMessage.Assistant("a1"));
        context.Append(ChatMessage.User("u2"));
        context.Append(ChatMessage.Assistant("a2"));
        r1.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "a2" });

        // 检查点 1（适用于模型选择修订 1）
        var cp1State = new CompactionState
        {
            Summary              = "Checkpoint 1 covers u1..a1.",
            RetainedUserMessages = [new RetainedUserMessage(2, "u1")]
        };
        var savedRules = context.ProjectInstructionRecords.ToArray();
        context.Restore(context.Messages.ToArray(), cp1State, true, 1, 4, sel1.Revision);
        context.RestoreProjectInstructions(savedRules);
        context.BindModel(sel1);

        var cp2State = new CompactionState
        {
            Summary              = "Checkpoint 2 covers u1..a2 on model v2.",
            RetainedUserMessages = [new RetainedUserMessage(4, "u2")]
        };

        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await SessionResumeProtocolBaselineTests.CommitPermissionSelectionAsync(
                writer, session, context, SessionResumeProtocolBaselineTests.DefaultPermissionSelection());

            // 切换到非初始模型 modelV2（Revision 2, ContinuationEpoch 1）并提交检查点 2
            var sel2 = new SessionModelSelection
            {
                Revision = 2, PreviousRevision = 1, Model = modelV2, ContinuationEpoch = 1,
                MessageBoundary = context.Messages.Count, ReasoningStartMessageIndex = context.Messages.Count,
                ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
                ProjectionVersion = SessionModelSelection.CurrentProjectionVersion,
                Context = optsV2, SelectedUtc = now.AddSeconds(10)
            };
            session.RecordModelSelection(sel2);
            context.BindModel(sel2);
            context.Append(ChatMessage.User("u3 on v2"));
            context.Restore(context.Messages.ToArray(), cp2State, true, 1, 6, sel2.Revision);
            context.RestoreProjectInstructions(savedRules);
            context.BindModel(sel2);
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        // 双端按有效模型 modelV2（非初始 modelV1）恢复并逐字段比对
        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, modelV2, SessionResumeProtocolBaselineTests.SystemPrompt, optsV1);
        var journalPath = Path.Combine(dir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var mapped = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId),
            dir.Root, ws.Root, modelV2, SessionResumeProtocolBaselineTests.SystemPrompt, optsV1);
        DualBackendEquivalenceComparator.Compare(legacySnap, mapped.Snapshot).AssertAllMustBeEquivalentPassed();
        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, modelV2, SessionResumeProtocolBaselineTests.SystemPrompt, optsV1);
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();

        Assert.That(mapped.CompactionCheckpointHistory.Count, Is.EqualTo(2));
        Assert.That(mapped.Snapshot.EffectiveModel, Is.EqualTo(modelV2));
        Assert.That(mapped.Snapshot.CheckpointModelSelectionRevision, Is.EqualTo(2));
        Assert.That(mapped.Snapshot.ProjectInstructions.Count, Is.EqualTo(1));

        // 路径 B vs 路径 C（经 RebuildRuntimeFromTargetMapped 重建）：构造下一请求视图必须完全一致（含项目规则、最新检查点与模型绑定）
        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(dir.Root, sessionId, CancellationToken.None);
        var restoredB = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, modelV2,
                                              SessionResumeProtocolBaselineTests.SystemPrompt, optsV1);
        var (_, contextC) = RebuildRuntimeFromTargetMapped(mapped.Snapshot, optsV1);

        var viewB = restoredB.Context.BuildRequestView(null);
        var viewC = contextC.BuildRequestView(null);
        Assert.That(viewC.Count, Is.EqualTo(viewB.Count));
        for (var i = 0; i < viewB.Count; i++)
        {
            Assert.That(viewC[i].Role, Is.EqualTo(viewB[i].Role));
            Assert.That(viewC[i].Content, Is.EqualTo(viewB[i].Content));
        }
        Assert.That(viewC.Any(m => m.Content.Contains(ruleText, StringComparison.Ordinal)), Is.True);
        Assert.That(viewC.Any(m => m.Content.Contains("Checkpoint 2 covers u1..a2 on model v2.", StringComparison.Ordinal)), Is.True);

        var (_, contextFromSqlite) = RebuildRuntimeFromTargetMapped(sqliteSnap, optsV1);
        var viewD = contextFromSqlite.BuildRequestView(null);
        Assert.That(viewD.Select(m => (m.Role, m.Content)), Is.EqualTo(viewB.Select(m => (m.Role, m.Content))));

        // 损坏检查点反例：引用未知 ModelSelectionRevision (99) -> 双端严格拒绝
        using var badDir = new TestTempDir();
        var badPath = Path.Combine(badDir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        File.Copy(journalPath, badPath);
        var badCp = new SessionLogCheckpoint(cp2State, true, 1, 6, ModelSelectionRevision : 99);
        var nextSeq = RawJournalSourceLoader.LoadFromFile(badPath, sessionId).Batches.Count + 1;
        var badBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = nextSeq,
            BatchId    = $"{sessionId}:{nextSeq:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    =
            [
                new SessionLogRecord($"{sessionId}:{nextSeq:D20}:0000", "compaction-checkpoint",
                                     JsonSerializer.SerializeToElement(badCp, SessionLogJsonContext.Default.SessionLogCheckpoint))
            ]
        };
        File.AppendAllText(badPath, JsonSerializer.Serialize(badBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

        await TestAssert.ThrowsAsync<SessionStoreException>(() =>
            SessionStoreReader.ReadAsync(badDir.Root, sessionId, CancellationToken.None));
        var targetBadErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(
                RawJournalSourceLoader.LoadFromFile(badPath, sessionId),
                badDir.Root, ws.Root, modelV2, SessionResumeProtocolBaselineTests.SystemPrompt, optsV1))!;
        Assert.That(targetBadErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

        var sqliteBadErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
            new SqliteContractStorageParticipant().ObserveAsync(
                badDir.Root, sessionId, ws.Root, modelV2, SessionResumeProtocolBaselineTests.SystemPrompt, optsV1))!;
        Assert.That(sqliteBadErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public void Compaction_WithholdsLeakedSummary_PreservesUnicodeSuffix_AndRejectsCorruptedState()
    {
        var opts = new ContextOptions
        {
            ContextWindowTokens       = 100_000,
            ReservedOutputTokens      = 1_000,
            SummaryTokens             = 2_000,
            RetainedUserMessageTokens = 2_000
        };
        const string unicodeUser = "前缀保留\r\n第二行 🚀 尾部原话 ✓";
        ChatMessage[] messages =
        [
            ChatMessage.System(SessionResumeProtocolBaselineTests.SystemPrompt),
            ChatMessage.User(unicodeUser),
            ChatMessage.Assistant("calling", [new ChatToolCall("c1", "read_file", "{}")]),
            ChatMessage.Tool("read_file", "c1", "ok"),
            ChatMessage.Assistant("done"),
            ChatMessage.User("next")
        ];

        var leakedSummary = "Handoff includes leaked key sk-ant-api03-1234567890abcdefghijklmnopqrstuvwxyz1234567890";
        var retainedSuffix = "第二行 🚀 尾部原话 ✓";
        var state = new CompactionState
        {
            Summary              = leakedSummary,
            RetainedUserMessages = [new RetainedUserMessage(1, retainedSuffix)]
        };
        var ctx = new ConversationContext(opts)
        {
            DerivedContentCredentialGuard = text => text.Contains("sk-ant-api03-", StringComparison.Ordinal)
        };
        ctx.Restore(messages, state, true, 1, 5);

        var view = ctx.BuildRequestView(null);
        Assert.That(view.Any(m => m.Content.Contains(ConversationContext.WithheldCompactionSummary, StringComparison.Ordinal)), Is.True);
        Assert.That(view.Any(m => m.Content.Contains("sk-ant-api03-", StringComparison.Ordinal)), Is.False);
        Assert.That(view.Any(m => m.Content.Contains("Earlier user input (only its retained suffix follows):\n" + retainedSuffix,
                                                     StringComparison.Ordinal)), Is.True);
        Assert.That(ctx.Messages[1].Content, Is.EqualTo(unicodeUser));

        var badCtx = new ConversationContext(opts);
        Assert.Throws<ArgumentException>(() => badCtx.Restore(messages, state, true, 1, 3));

        var badRetained = new CompactionState
        {
            Summary              = "clean summary",
            RetainedUserMessages = [new RetainedUserMessage(1, "tampered suffix")]
        };
        Assert.Throws<InvalidDataException>(() => badCtx.Restore(messages, badRetained, true, 1, 5));
    }

    [Test]
    public async Task ModelUsageReconciliation_RealPersistedJournal_EndToEnd_AndPreserves308And309()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var identity  = new SessionModelIdentity(SessionResumeProtocolBaselineTests.Model,
                                                 "https://example.invalid/v1", ChatApiKind.Responses);
        var session = new ChatSession(sessionId, ws.Root, identity);
        var context = new ConversationContext(SessionResumeProtocolBaselineTests.CreateContextOptions());
        context.Append(ChatMessage.System(SessionResumeProtocolBaselineTests.SystemPrompt));
        var turn = new SessionTurn("t1", "usage check");
        var run  = new SessionRun("r1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User(turn.UserInput));
        context.Append(ChatMessage.Assistant("done"));

        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);

            var req1 = new AuditRecord
            {
                RunId = run.Id, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(1, false, 120, "completed")
                {
                    InputTokens = 1000, OutputTokens = 200, CachedInputTokens = 500
                }
            };
            var usage1 = new AuditRecord
            {
                RunId = run.Id, Kind = "model_usage",
                InputTokens = 1000, OutputTokens = 200, FinishReason = "stop"
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit", JsonSerializer.SerializeToElement(req1, PersistenceJsonContext.Default.AuditRecord)),
                new SessionLogRecord(string.Empty, "audit", JsonSerializer.SerializeToElement(usage1, PersistenceJsonContext.Default.AuditRecord))
            ], CancellationToken.None);

            var usageCrossBatch = new AuditRecord
            {
                RunId = run.Id, Kind = "model_usage",
                InputTokens = 1000, OutputTokens = 200, FinishReason = "stop"
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit", JsonSerializer.SerializeToElement(usageCrossBatch, PersistenceJsonContext.Default.AuditRecord))
            ], CancellationToken.None);

            var reqAnomaly = new AuditRecord
            {
                RunId = run.Id, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(2, false, 980, "failed", PartialText : true)
                {
                    InputTokens = 394_908, CachedInputTokens = 393_728, OutputTokens = 308, ReasoningTokens = 309
                }
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit", JsonSerializer.SerializeToElement(reqAnomaly, PersistenceJsonContext.Default.AuditRecord))
            ], CancellationToken.None);
        }

        var journalPath = Path.Combine(dir.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var mapped = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId), dir.Root, ws.Root, identity,
            SessionResumeProtocolBaselineTests.SystemPrompt);

        var usage = mapped.UsageReconciliation;
        Assert.That(usage.Entries.Count, Is.EqualTo(3));
        Assert.That(usage.Entries[0].MergedWithModelUsageAudit, Is.True);
        Assert.That(usage.Entries[1].HasRawAnomaly, Is.True);
        Assert.That(usage.Entries[1].IsPartialStats, Is.True);
        Assert.That(usage.Entries[1].RawOutputTokens, Is.EqualTo(308));
        Assert.That(usage.Entries[1].RawReasoningTokens, Is.EqualTo(309));
        Assert.That(usage.Entries[2].IsUncertainCorrelation, Is.True);
        Assert.That(usage.EffectiveInputTokens, Is.EqualTo(1000 + 394_908));
        Assert.That(usage.EffectiveOutputTokens, Is.EqualTo(200 + 308));

        await using var sqliteWs = await new SqliteContractStorageParticipant().ImportAsync(
            dir.Root, sessionId, SessionResumeProtocolBaselineTests.CreateContextOptions());
        await using var sqliteConn = await sqliteWs.OpenAsync();
        var sqliteUsage = SqliteContractStorageParticipant.ReadUsageReconciliationFromSqlite(sqliteConn, sessionId);
        Assert.That(sqliteUsage.Entries.Count, Is.EqualTo(3));
        Assert.That(sqliteUsage.Entries[0].MergedWithModelUsageAudit, Is.True);
        Assert.That(sqliteUsage.Entries[1].HasRawAnomaly, Is.True);
        Assert.That(sqliteUsage.Entries[1].IsPartialStats, Is.True);
        Assert.That(sqliteUsage.Entries[1].RawOutputTokens, Is.EqualTo(308));
        Assert.That(sqliteUsage.Entries[1].RawReasoningTokens, Is.EqualTo(309));
        Assert.That(sqliteUsage.Entries[2].IsUncertainCorrelation, Is.True);
        Assert.That(sqliteUsage.EffectiveInputTokens, Is.EqualTo(usage.EffectiveInputTokens));
        Assert.That(sqliteUsage.EffectiveOutputTokens, Is.EqualTo(usage.EffectiveOutputTokens));
    }

    [Test]
    public void ModelUsageReconciliation_EnforcesBijectiveNonNullCorrelation_SourceDedup_AndConflictRejection()
    {
        var ts = new DateTimeOffset(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
        var r1ReqRecord = new AuditRecord
        {
            RunId = "r1", TimestampUtc = ts, Kind = "model.request",
            ModelRequest = new ModelRequestProgress(1, false, 100, "completed") { InputTokens = 1000, OutputTokens = 200 }
        };
        var audits = new List<(long Sequence, int RecordIndex, AuditRecord Record)>
        {
            // 1. 合法 1 对 1 同批同 Run 非空匹配（seq=1, r1）+ 同一来源 (1,0) 重复重放（幂等去重，不重复累计）
            (1, 0, r1ReqRecord),
            (1, 0, r1ReqRecord),
            (1, 1, new AuditRecord
            {
                RunId = "r1", TimestampUtc = ts, Kind = "model_usage", InputTokens = 1000, OutputTokens = 200, FinishReason = "stop"
            }),

            // 2. 多对一（seq=2, r2：同批同 Run 两条不同请求编号相同 1000/200 + 一条匹配 usage）-> 禁止猜配首条
            (2, 0, new AuditRecord
            {
                RunId = "r2", TimestampUtc = ts, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(1, false, 110, "completed") { InputTokens = 1000, OutputTokens = 200 }
            }),
            (2, 1, new AuditRecord
            {
                RunId = "r2", TimestampUtc = ts, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(2, false, 120, "completed") { InputTokens = 1000, OutputTokens = 200 }
            }),
            (2, 2, new AuditRecord
            {
                RunId = "r2", TimestampUtc = ts, Kind = "model_usage", InputTokens = 1000, OutputTokens = 200, FinishReason = "stop"
            }),

            // 3. 一对多（seq=3, r3：1 条 request + 2 条相同 usage）-> 禁止猜配，两条 usage 均标不确定
            (3, 0, new AuditRecord
            {
                RunId = "r3", TimestampUtc = ts, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(1, false, 90, "completed") { InputTokens = 500, OutputTokens = 50 }
            }),
            (3, 1, new AuditRecord { RunId = "r3", TimestampUtc = ts, Kind = "model_usage", InputTokens = 500, OutputTokens = 50 }),
            (3, 2, new AuditRecord { RunId = "r3", TimestampUtc = ts, Kind = "model_usage", InputTokens = 500, OutputTokens = 50 }),

            // 4. 全 null token（seq=4, r4：无非空 token 证据）-> 禁止合并，usage 标不确定
            (4, 0, new AuditRecord
            {
                RunId = "r4", TimestampUtc = ts, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(1, false, 50, "cancelled", PartialText : true)
            }),
            (4, 1, new AuditRecord { RunId = "r4", TimestampUtc = ts, Kind = "model_usage", InputTokens = null, OutputTokens = null }),

            // 5. 同 Run 跨批（seq=5, r1 的独立 model_usage）-> 禁止跨批猜配，标不确定且不重复累计
            (5, 0, new AuditRecord { RunId = "r1", TimestampUtc = ts, Kind = "model_usage", InputTokens = 1000, OutputTokens = 200 }),

            // 6. R0 真实异常样本（seq=6, r5：输出 308 / 推理 309，失败含部分统计）-> 原样保留不修剪
            (6, 0, new AuditRecord
            {
                RunId = "r5", TimestampUtc = ts, Kind = "model.request",
                ModelRequest = new ModelRequestProgress(1, false, 980, "failed", PartialText : true)
                {
                    InputTokens = 394_908, CachedInputTokens = 393_728, OutputTokens = 308, ReasoningTokens = 309
                }
            })
        };

        var result = TargetContractMappingParticipant.ReconcileUsageAudits(audits);

        var r1Req = result.Entries.Single(e => e.RunId == "r1" && e.RequestNumber == 1);
        Assert.That(r1Req.MergedWithModelUsageAudit, Is.True);

        var r2Reqs = result.Entries.Where(e => e.RunId == "r2" && e.RequestNumber is not null).ToArray();
        Assert.That(r2Reqs.Length, Is.EqualTo(2));
        Assert.That(r2Reqs.All(e => !e.MergedWithModelUsageAudit), Is.True);
        Assert.That(result.Entries.Single(e => e.RunId == "r2" && e.RequestNumber is null).IsUncertainCorrelation, Is.True);

        Assert.That(result.Entries.Single(e => e.RunId == "r3" && e.RequestNumber == 1).MergedWithModelUsageAudit, Is.False);
        Assert.That(result.Entries.Count(e => e.RunId == "r3" && e.IsUncertainCorrelation), Is.EqualTo(2));

        Assert.That(result.Entries.Single(e => e.RunId == "r4" && e.RequestNumber == 1).MergedWithModelUsageAudit, Is.False);
        Assert.That(result.Entries.Single(e => e.RunId == "r4" && e.RequestNumber is null).IsUncertainCorrelation, Is.True);

        Assert.That(result.Entries.Single(e => e.RunId == "r1" && e.SourceSequence == 5).IsUncertainCorrelation, Is.True);

        var r5 = result.Entries.Single(e => e.RunId == "r5");
        Assert.That(r5.HasRawAnomaly, Is.True);
        Assert.That(r5.IsPartialStats, Is.True);
        Assert.That(r5.RawOutputTokens, Is.EqualTo(308));
        Assert.That(r5.RawReasoningTokens, Is.EqualTo(309));

        Assert.That(result.UncertainCount, Is.EqualTo(5));
        Assert.That(result.RawAnomalyCount, Is.EqualTo(1));
        Assert.That(result.EffectiveInputTokens, Is.EqualTo(1000 + 2000 + 500 + 394_908));
        Assert.That(result.EffectiveOutputTokens, Is.EqualTo(200 + 400 + 50 + 308));

        // 7. 同一来源坐标 (1,0) 出现不同内容 -> 严格拒绝冲突
        var conflicting = new List<(long Sequence, int RecordIndex, AuditRecord Record)>
        {
            (1, 0, r1ReqRecord),
            (1, 0, r1ReqRecord with { ModelRequest = new ModelRequestProgress(1, false, 100, "completed") { InputTokens = 9999, OutputTokens = 200 } })
        };
        var conflictEx = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.ReconcileUsageAudits(conflicting))!;
        Assert.That(conflictEx.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
    }

    private static (ChatSession Session, ConversationContext Context) RebuildRuntimeFromTargetMapped(
        ParticipantObservationSnapshot target, ContextOptions? legacyContextOptions)
    {
        var checkpointSelection = target.ModelSelections.FirstOrDefault(
            s => s.Revision == target.CheckpointModelSelectionRevision);
        var effectiveOptions = checkpointSelection?.Context
                            ?? target.ModelSelections.FirstOrDefault()?.Context
                            ?? legacyContextOptions;

        var context = new ConversationContext(effectiveOptions);
        var state = target.HasCompactionState
            ? new CompactionState
            {
                Summary              = target.CompactionSummary!,
                RetainedUserMessages = target.RetainedUserMessages.ToArray()
            }
            : CompactionState.Empty;
        context.Restore(target.EffectiveCanonicalMessages, state, target.HasCompactionState,
                        target.FoldStartMessageIndex, target.FoldEndMessageIndex,
                        target.CheckpointModelSelectionRevision);
        if (target.ProjectInstructions.Count > 0)
            context.RestoreProjectInstructions(target.ProjectInstructions);
        foreach (var obs in target.ImageObservations)
            context.SetImageObservation(obs);
        if (target.ModelSelections.LastOrDefault() is { } activeSelection)
            context.BindModel(activeSelection);

        var session = new ChatSession(target.SessionId, target.WorkspaceRoot, target.InitialModel,
                                      DateTimeOffset.UtcNow, target.ProjectId, target.ProjectAssignmentState)
        {
            Title                 = target.Title,
            PermissionSelection   = target.LegacyPermissionSelection,
            PermissionSelectionV2 = target.PermissionSelectionV2,
            PermissionMigration   = target.PermissionMigration
        };
        foreach (var sel in target.ModelSelections) session.RecordModelSelection(sel);
        foreach (var amend in target.Amendments) session.RecordAmendment(amend);
        foreach (var wi in target.WorkItems) session.RecordWorkItem(wi);
        return (session, context);
    }
}
