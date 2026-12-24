using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Tests.SessionStorage.R2C;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         R1-C 批次一：针对 R1-A 冻结的全部 22 种旧 JSONL 记录（<c>tinyharness.session-log/1</c>）执行真实兼容验证、
///         双后端深度逐字段对照、中间状态与最终状态金标准核对、批次信封/跨会话/跨 Turn 篡改双端拒绝，以及保持数量的变异反例验证。
///     </para>
///     <para>
///         R1-C Batch 1: real compatibility verification for all 22 frozen legacy JSONL kinds with deep field-by-field
///         dual-backend parity, intermediate and final gold-standard assertions, dual-backend rejection of batch/session/
///         cross-turn tampering, and count-preserving comparator mutation counterexamples.
///     </para>
/// </summary>
public sealed class R1CLegacy22KindsCompatibilityTests
{
    private const string ModelId = "r1c-22kinds-model";
    private const string Endpoint = "https://example.invalid/v1";
    private const string SystemPrompt = "You are the R1-C 22-kind compatibility test harness.";

    private static readonly string[] AllFrozen22Kinds =
    [
        "identity",
        "model-selection",
        "permission-selection",
        "permission-migration",
        "permission-grant-event",
        "user-input",
        "image-observation",
        "turn",
        "run",
        "message",
        "run-amendment",
        "work-item",
        "project-instructions",
        "checkpoint",
        "compaction-checkpoint",
        "session-state",
        "project-binding",
        "project-assignment",
        "project-unassignment",
        "session-title",
        "audit",
        "history"
    ];

    private static readonly SessionModelIdentity ModelIdentity =
        new(ModelId, Endpoint, ChatApiKind.Responses);

    private static ContextOptions DefaultContextOptions() => new()
    {
        ContextWindowTokens  = 100_000,
        ReservedOutputTokens = 1_000
    };

    private static byte[] CreateMinimalPng() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE
    ];

    [Test]
    public async Task Frozen22KindsRegistry_IsComplete_AndUnknownKindIsRejectedByBothParticipants()
    {
        Assert.That(TargetContractMappingParticipant.Frozen22KindDispositions.Count, Is.EqualTo(22));
        Assert.That(TargetContractMappingParticipant.Frozen22KindDispositions.Keys,
                    Is.EquivalentTo(AllFrozen22Kinds));

        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var unknownBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = 2,
            BatchId    = $"{sessionId}:{2:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    =
            [
                new SessionLogRecord($"{sessionId}:{2:D20}:0000", "unknown-future-kind",
                                     JsonDocument.Parse("""{"schema":"future/1"}""").RootElement.Clone())
            ]
        };
        File.AppendAllText(journalPath,
                           JsonSerializer.Serialize(unknownBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

        var legacyErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
            SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None));
        Assert.That(legacyErr.Message, Does.Contain("unknown required record kind 'unknown-future-kind'"));

        var raw = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        var targetErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(raw, dir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
        Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.UnsupportedVersion));
        Assert.That(targetErr.Message, Does.Contain("unknown-future-kind"));

        var sqliteErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
            new SqliteContractStorageParticipant().ObserveAsync(
                dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
        Assert.That(sqliteErr.Category, Is.EqualTo(StorageErrorCategory.UnsupportedVersion));
        Assert.That(sqliteErr.Message, Does.Contain("unknown-future-kind"));
    }

    [Test]
    public async Task Core19Kinds_RealWriteCloseReopen_DualBackendParity_IntermediateStates_AndMutationCounterexamples()
    {
        var exercisedKinds = new HashSet<string>(StringComparer.Ordinal);
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var projectId = new string('a', 32);
        var now       = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        var session = new ChatSession(sessionId, ws.Root, ModelIdentity, now, projectId,
                                      SessionProjectAssignmentState.Project);
        var context = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        var modelSel1 = new SessionModelSelection
        {
            Revision                   = 1,
            PreviousRevision           = 0,
            Model                      = ModelIdentity,
            ContinuationEpoch          = 0,
            MessageBoundary            = 0,
            ReasoningStartMessageIndex = 0,
            ReasoningMappingVersion    = ReasoningEffortMappings.CurrentVersion,
            ProjectionVersion          = SessionModelSelection.CurrentProjectionVersion,
            Context                    = DefaultContextOptions(),
            SelectedUtc                = now.AddSeconds(5)
        };
        session.RecordModelSelection(modelSel1);

        var turn1 = new SessionTurn(Guid.NewGuid().ToString("N"), "Turn 1 user prompt", now.AddSeconds(1));
        var run1  = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, turn1.Id, now.AddSeconds(2), modelSel1);
        session.AddTurn(turn1);
        turn1.AddRun(run1);

        const string ruleBody = "Rule: keep tests deterministic.";
        var ruleBytes = Encoding.UTF8.GetBytes(ruleBody);
        var ruleDoc = new ProjectInstructionDocument
        {
            SourcePath     = "AGENTS.md",
            ScopeDirectory = ".",
            Content        = ruleBody,
            ContentHash    = Convert.ToHexString(SHA256.HashData(ruleBytes)),
            ByteCount      = ruleBytes.Length,
            HasUtf8Bom     = false,
            LoadedUtc      = now
        };
        var ruleSnapshot1 = ProjectInstructionRenderer.Create([ruleDoc], ["."]);
        var ruleSnapshot2 = ProjectInstructionRenderer.Create([ruleDoc], [".", "src"]);

        context.StageProjectInstructions(ruleSnapshot1, "initial-load", turn1.Id, run1.Id);
        context.ConfirmProjectInstructions();

        context.Append(ChatMessage.User(turn1.UserInput));
        context.Append(ChatMessage.Assistant("Calling read_file.",
                                             [new ChatToolCall("c1", "read_file", """{"path":"a.cs"}""")],
                                             [new ReasoningContent("thinking", "opaque-r1c-1", "rs_r1c_1")]) with
        {
            TextItems = [new AssistantTextItem("Calling read_file.", "msg_1", "commentary")]
        });
        context.Append(ChatMessage.Tool("read_file", "c1", "file body\r\nline2"));
        var toolEvidenceIndex = context.Messages.Count - 1;
        context.Append(ChatMessage.Assistant("Turn 1 complete.") with
        {
            TextItems = [new AssistantTextItem("Turn 1 complete.", "msg_2", "final_answer")]
        });

        var readCall = new ToolCallRecord
        {
            CallId       = "c1",
            InvocationId = "call-00000001",
            ToolName     = "read_file",
            Capability   = "filesystem.read",
            SideEffects  = false,
            Summary      = "read a.cs",
            State        = ToolCallExecutionState.ConfirmedResult
        };
        run1.Finish(new AgentResult
        {
            Status         = AgentStatus.Completed,
            FinalMessage   = "Turn 1 complete.",
            Steps          = 2,
            ToolExecutions = 1,
            ToolCalls      = [readCall]
        }, now.AddSeconds(10));

        var permV1 = new LegacyPermissionSelection { Revision = 1, Mode = "ReadOnly" };
        var permV2 = new SessionPermissionSelectionV2 { Revision = 2, ApprovalMode = SessionApprovalMode.HumanApproval };
        var permMig = new PermissionMigrationRecord
        {
            Revision     = 2,
            CompletedUtc = now.AddSeconds(3),
            PreviousMode = "ReadOnly",
            ApprovalMode = SessionApprovalMode.HumanApproval
        };
        var grantEvent = new PermissionGrantEventRecord
        {
            Schema                 = PermissionGrantEventRecord.CurrentSchema,
            GrantId                = "grant-1",
            Event                  = "granted",
            Scope                  = "single-operation",
            Capability             = "filesystem.read",
            Targets                = ["a.cs"],
            PolicyIdentityRevision = "policy-v1",
            Reason                 = "test grant",
            Utc                    = now.AddSeconds(4)
        };
        var title = new SessionTitle { Name = SessionTitle.Normalize("R1-C 22-Kind Session"), Pending = false };
        session.Title = title;
        session.PermissionSelection = permV1;
        session.PermissionSelectionV2 = permV2;
        session.PermissionMigration = permMig;

        var amendId = Guid.NewGuid().ToString("N");
        var amendAccepted = new RunAmendment
        {
            Id          = amendId,
            TurnId      = turn1.Id,
            RunId       = run1.Id,
            Text        = "Follow-up amendment text",
            DisplayText = "Follow-up amendment text",
            CreatedUtc  = now.AddSeconds(6)
        };
        var workItemId = Guid.NewGuid().ToString("N");
        var workItem = new SessionWorkItem
        {
            Id                     = workItemId,
            SourceTurnId           = turn1.Id,
            UpdatedRunId           = run1.Id,
            Title                  = "Verify 22 kinds",
            DisplayTitle           = "Verify 22 kinds",
            Status                 = "completed",
            Revision               = 1,
            EvidenceMessageIndexes = [toolEvidenceIndex],
            UpdatedUtc             = now.AddSeconds(7)
        };

        // 阶段一：写入 project-binding 及核心记录后关闭，独立验证 project-binding 中间状态！
        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.CommitControlAsync(session, context, [
                new SessionLogRecord(string.Empty, "permission-selection",
                                     JsonSerializer.SerializeToElement(permV1, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)),
                new SessionLogRecord(string.Empty, "permission-selection",
                                     JsonSerializer.SerializeToElement(permV2, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)),
                new SessionLogRecord(string.Empty, "permission-migration",
                                     JsonSerializer.SerializeToElement(permMig, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)),
                new SessionLogRecord(string.Empty, "permission-grant-event",
                                     JsonSerializer.SerializeToElement(grantEvent, PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)),
                new SessionLogRecord(string.Empty, "session-title",
                                     JsonSerializer.SerializeToElement(title, SessionLogJsonContext.Default.SessionTitle)),
                new SessionLogRecord(string.Empty, "work-item",
                                     JsonSerializer.SerializeToElement(workItem, SessionLogJsonContext.Default.SessionWorkItem)),
                new SessionLogRecord(string.Empty, "run-amendment",
                                     JsonSerializer.SerializeToElement(amendAccepted, SessionLogJsonContext.Default.RunAmendment))
            ], CancellationToken.None);

            var amendMsgIndex = context.Messages.Count;
            context.Append(ChatMessage.User(amendAccepted.Text));
            var amendApplied = amendAccepted with { CanonicalMessageIndex = amendMsgIndex };
            session.RecordAmendment(amendApplied);
            await writer.CommitControlAsync(session, context, [
                new SessionLogRecord(string.Empty, "run-amendment",
                                     JsonSerializer.SerializeToElement(amendApplied, SessionLogJsonContext.Default.RunAmendment))
            ], CancellationToken.None);

            context.StageProjectInstructions(ruleSnapshot2, "scope-expanded", turn1.Id, run1.Id);
            context.ConfirmProjectInstructions();
            var compState = new CompactionState
            {
                Summary              = "Compacted Turn 1 summary.",
                RetainedUserMessages = [new RetainedUserMessage(2, turn1.UserInput)]
            };
            var allMsgs = context.Messages.ToArray();
            var instrRecs = context.ProjectInstructionRecords.ToArray();
            context.Restore(allMsgs, compState, true, 1, 6, modelSel1.Revision);
            context.RestoreProjectInstructions(instrRecs);
            session.InspectionAcknowledgedUtc = now.AddSeconds(12);
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        // 中间态生产观察与双端对照：验证 project-binding 实际生效为 Project + projectId（而非只看解除后的空状态）
        var midLegacy = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var midTarget = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(midLegacy, midTarget).AssertAllMustBeEquivalentPassed();
        var midSqlite = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(midLegacy, midSqlite).AssertAllMustBeEquivalentPassed();
        Assert.That(midLegacy.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.Project));
        Assert.That(midLegacy.ProjectId, Is.EqualTo(projectId));

        // 阶段二：重开追加 project-unassignment、audit 与 history
        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            await reopened.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "project-unassignment",
                                     JsonSerializer.SerializeToElement(
                                         new SessionLogProjectUnassignment(SessionLogProjectUnassignment.SchemaName, projectId),
                                         SessionLogJsonContext.Default.SessionLogProjectUnassignment))
            ], CancellationToken.None);

            var auditRec = new AuditRecord
            {
                RunId        = run1.Id,
                TimestampUtc = now.AddSeconds(13),
                Kind         = "run.started",
                UserInput    = "[REDACTED-AUDIT-ONLY]"
            };
            var historyTool = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = sessionId,
                TurnId       = turn1.Id,
                RunId        = run1.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = "c1",
                InvocationId = "call-00000001",
                ToolName     = "read_file",
                Capability   = "filesystem.read",
                Summary      = "read a.cs",
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = true,
                Text         = "file body\r\nline2"
            };
            await reopened.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(auditRec, PersistenceJsonContext.Default.AuditRecord)),
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(historyTool, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        // 最终态双后端观察与深度对照
        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var rawSource   = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        var targetMapped = TargetContractMappingParticipant.MapFromRawSource(
            rawSource, dir.Root, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var targetSnap = targetMapped.Snapshot;

        DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap).AssertAllMustBeEquivalentPassed();

        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();

        // 核对 permission-grant-event 具体字段，且不重建可执行授权
        var ge = TestAssert.Single(targetMapped.PermissionGrantEvents);
        Assert.That(ge.GrantId, Is.EqualTo("grant-1"));
        Assert.That(ge.Event, Is.EqualTo("granted"));
        Assert.That(ge.Scope, Is.EqualTo("single-operation"));
        Assert.That(ge.Capability, Is.EqualTo("filesystem.read"));
        Assert.That(ge.Targets, Is.EqualTo(new[] { "a.cs" }));
        Assert.That(ge.PolicyIdentityRevision, Is.EqualTo("policy-v1"));
        Assert.That(ge.Reason, Is.EqualTo("test grant"));

        // 核对解除归属最终态、audit 不恢复协议原文、已实际执行的 18 种 kind
        Assert.That(legacySnap.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(legacySnap.ProjectId, Is.Null);
        Assert.That(legacySnap.CanonicalMessages.Any(m => m.Content == "[REDACTED-AUDIT-ONLY]"), Is.False);
        exercisedKinds.UnionWith(targetMapped.ObservedKindDispositions.Keys);
        Assert.That(exercisedKinds.Count, Is.EqualTo(18));

        // 1. 保持数量的深度变异反例（Review P1 反例：仅改 toolCalls[0].Arguments="changed" 必须失败！）
        var mutatedArgsMsgs = targetSnap.CanonicalMessages.ToArray();
        mutatedArgsMsgs[3] = mutatedArgsMsgs[3] with
        {
            ToolCalls = [mutatedArgsMsgs[3].ToolCalls![0] with { Arguments = "changed" }]
        };
        var argsErr = Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { CanonicalMessages = mutatedArgsMsgs })
                                            .AssertAllMustBeEquivalentPassed())!;
        Assert.That(argsErr.Message, Does.Contain("toolCalls[0].arguments"));

        // 2. 保持数量变异反例：篡改 TextItems[0].Phase
        var mutatedPhaseMsgs = targetSnap.CanonicalMessages.ToArray();
        mutatedPhaseMsgs[3] = mutatedPhaseMsgs[3] with
        {
            TextItems = [mutatedPhaseMsgs[3].TextItems![0] with { Phase = "tampered_phase" }]
        };
        var phaseErr = Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { CanonicalMessages = mutatedPhaseMsgs })
                                            .AssertAllMustBeEquivalentPassed())!;
        Assert.That(phaseErr.Message, Does.Contain("textItems[0].phase"));

        // 3. 保持数量变异反例：篡改 Reasoning.ProtectedData，错误信息必须报错且绝不泄露受保护原文！
        const string secretProbe = "SECRET-OPAQUE-MUST-NOT-PRINT";
        var mutatedOpaqueMsgs = targetSnap.CanonicalMessages.ToArray();
        mutatedOpaqueMsgs[3] = mutatedOpaqueMsgs[3] with
        {
            Reasoning = [mutatedOpaqueMsgs[3].Reasoning![0] with { ProtectedData = secretProbe }]
        };
        var opaqueErr = Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { CanonicalMessages = mutatedOpaqueMsgs })
                                            .AssertAllMustBeEquivalentPassed())!;
        Assert.That(opaqueErr.Message, Does.Contain("protectedData"));
        Assert.That(opaqueErr.Message, Does.Not.Contain(secretProbe));
        Assert.That(opaqueErr.Message, Does.Not.Contain("opaque-r1c-1"));

        // 4. 保持数量变异反例：篡改 WorkItem.Status / Amendment.Text / 有序 Amendment 顺序
        var mutatedWork = targetSnap with { WorkItems = [targetSnap.WorkItems[0] with { Status = "cancelled" }] };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, mutatedWork).AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("workItems[0].status"));

        var mutatedAmend = targetSnap with { Amendments = [targetSnap.Amendments[0] with { Text = "tampered" }] };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, mutatedAmend).AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("amendments[0].text"));

        // 有序 Amendment 顺序互换反例（不排序掩盖顺序错误）
        var amendA = targetSnap.Amendments[0];
        var amendB = amendA with { Id = Guid.NewGuid().ToString("N"), Text = "Second amendment", DisplayText = "Second amendment" };
        var orderedLeft  = legacySnap with { Amendments = [amendA, amendB] };
        var swappedRight = targetSnap with { Amendments = [amendB, amendA] };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(orderedLeft, swappedRight).AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("amendments[0].id"));

        // 4b. 仅改 EffectiveCanonicalMessages（保持原始 CanonicalMessages 完全不变）的变异反例：
        var effArgs = targetSnap.EffectiveCanonicalMessages.ToArray();
        effArgs[3] = effArgs[3] with { ToolCalls = [new ChatToolCall("c1", "read_file", "eff-changed")] };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { EffectiveCanonicalMessages = effArgs })
                                            .AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("effective[3].toolCalls[0].arguments"));

        var effPhase = targetSnap.EffectiveCanonicalMessages.ToArray();
        effPhase[3] = effPhase[3] with { TextItems = [effPhase[3].TextItems![0] with { Phase = "eff-phase-mutated" }] };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { EffectiveCanonicalMessages = effPhase })
                                            .AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("effective[3].textItems[0].phase"));

        const string effSecret = "EFFECTIVE-SECRET-MUST-NOT-LEAK";
        var effOpaque = targetSnap.EffectiveCanonicalMessages.ToArray();
        effOpaque[3] = effOpaque[3] with { Reasoning = [new ReasoningContent("thinking", effSecret, "rs_r1c_1")] };
        var effOpaqueErr = Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { EffectiveCanonicalMessages = effOpaque })
                                            .AssertAllMustBeEquivalentPassed())!;
        Assert.That(effOpaqueErr.Message, Does.Contain("effective[3].reasoning[0].protectedData"));
        Assert.That(effOpaqueErr.Message, Does.Not.Contain(effSecret));
        Assert.That(effOpaqueErr.Message, Does.Not.Contain("opaque-r1c-1"));

        // 5. 批次信封篡改反例（Review P1 反例：rawSource.Batches[1] with { SessionId = newGuid } 必须被拒绝！）
        var mutatedBatches = rawSource.Batches.ToArray();
        mutatedBatches[1] = mutatedBatches[1] with { SessionId = Guid.NewGuid().ToString("N") };
        var tamperedRaw = rawSource with { Batches = mutatedBatches };
        var crossSessionErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(tamperedRaw, dir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
        Assert.That(crossSessionErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public async Task MutatedJournalEnvelope_CrossSession_BadBatchOrRecordId_CrossTurnRun_AndPartialTail_RejectedByBoth()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var t1 = new SessionTurn("turn-1", "u1");
        var r1 = new SessionRun("run-shared", sessionId, t1.Id);
        session.AddTurn(t1);
        t1.AddRun(r1);
        r1.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "ok" });
        context.Append(ChatMessage.User("u1"));
        context.Append(ChatMessage.Assistant("ok"));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var basePath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);

        // 1. 磁盘真实篡改：第 2 批 sessionId 为其他 GUID -> 双端严格拒绝
        using (var d1 = new TestTempDir())
        {
            var p1 = Path.Combine(d1.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(basePath, p1);
            var otherSid = Guid.NewGuid().ToString("N");
            var badBatch = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = otherSid,
                Sequence   = 2,
                BatchId    = $"{otherSid}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{otherSid}:{2:D20}:0000", "session-title",
                                         JsonSerializer.SerializeToElement(new SessionTitle { Name = "X", Pending = false },
                                                                           SessionLogJsonContext.Default.SessionTitle))
                ]
            };
            File.AppendAllText(p1, JsonSerializer.Serialize(badBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(d1.Root, sessionId, CancellationToken.None));
            var targetErr = Assert.Throws<StorageContractException>(() =>
                RawJournalSourceLoader.LoadFromFile(p1, sessionId))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

            var sqliteErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    d1.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
        }

        // 2. 磁盘真实篡改：无换行尾部截断 -> 生产 Reader 严格拒绝，RawJournalSourceLoader 标 HasTrailingPartialLine 且严格映射拒绝
        using (var d2 = new TestTempDir())
        {
            var p2 = Path.Combine(d2.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(basePath, p2);
            File.AppendAllText(p2, "{\"format\":\"tinyharness.session-log/1\",\"sessionId\":\"" + sessionId + "\"");

            await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(d2.Root, sessionId, CancellationToken.None));
            var raw = RawJournalSourceLoader.LoadFromFile(p2, sessionId);
            Assert.That(raw.HasTrailingPartialLine, Is.True);
            var targetErr = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, d2.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            var sqliteErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    d2.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
        }

        // 3. 跨 Turn 重用同一 RunId -> 目标映射器明确拒绝 IdentityOrOwnershipConflict（不覆盖已有 Run）
        using (var d3 = new TestTempDir())
        {
            var p3 = Path.Combine(d3.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(basePath, p3);
            var t2 = new SessionLogTurn("turn-2", "u2", DateTimeOffset.UtcNow);
            var dupRun = new SessionLogRun("turn-2", new PersistedRun { Id = "run-shared", StartedUtc = DateTimeOffset.UtcNow });
            var crossTurnBatch = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = sessionId,
                Sequence   = 2,
                BatchId    = $"{sessionId}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{sessionId}:{2:D20}:0000", "turn",
                                         JsonSerializer.SerializeToElement(t2, SessionLogJsonContext.Default.SessionLogTurn)),
                    new SessionLogRecord($"{sessionId}:{2:D20}:0001", "run",
                                         JsonSerializer.SerializeToElement(dupRun, SessionLogJsonContext.Default.SessionLogRun))
                ]
            };
            File.AppendAllText(p3, JsonSerializer.Serialize(crossTurnBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var raw = RawJournalSourceLoader.LoadFromFile(p3, sessionId);
            var targetErr = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, d3.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(targetErr.Message, Does.Contain("cannot be reused in turn"));

            var sqliteErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    d3.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(sqliteErr.Message, Does.Contain("cannot be reused in turn"));
        }
    }

    [Test]
    public async Task ProjectAssignment_NoProject_DualBackendParity()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity, DateTimeOffset.UtcNow,
                                        null, SessionProjectAssignmentState.NoProject);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var targetSnap = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());

        DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap).AssertAllMustBeEquivalentPassed();

        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();
        Assert.That(legacySnap.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(legacySnap.ProjectId, Is.Null);
    }

    [Test]
    public async Task UserInputAndImageObservation_WithSubsequentHistory_PreservesTimelineOrderAndRejectsTampering()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var pngBytes  = CreateMinimalPng();
        var pngSha    = Convert.ToHexStringLower(SHA256.HashData(pngBytes));
        var inputId   = Guid.NewGuid();
        var attachId  = Guid.NewGuid();
        var turnId    = Guid.NewGuid().ToString("N");
        var runId     = Guid.NewGuid().ToString("N");

        var attachment = new UserImageAttachment(attachId, 1, "image/png", pngBytes.Length, pngSha, 1, 1);
        var imgInput   = new UserImageInput(inputId, [UserInputPart.FromImage(attachId), UserInputPart.FromText(" inspect this")], [attachment]);
        var imgFact    = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, imgInput);
        var imgText    = imgFact.ValidateAndGetText();

        var session = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        var turn = new SessionTurn(turnId, imgText) { ImageInput = imgFact };
        var run  = new SessionRun(runId, sessionId, turnId);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User(imgText) with { ImageInput = imgFact });
        context.Append(ChatMessage.Assistant("Observed image."));
        run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "Observed image." });

        var obsKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("obs-key-1")));
        var obs = new SessionImageObservation(
            SessionImageObservation.SchemaName, Guid.NewGuid(), runId, null, obsKey,
            "vision-profile", "vision-model", Endpoint, "responses",
            [new ImageObservationReference(inputId, attachId, 1, pngSha)],
            "What is in the image?", null, imgText, ImageObservationStatus.Completed, "A 1x1 PNG pixel.");

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.CommitControlAsync(session, context, [obs.ToRecord()], CancellationToken.None);
            // 含图回合之后追加后续历史项，验证未绑定图片投影按原始顺序排在前面且进入 TimelineWindowContractStore！
            var replyHistory = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId,
                Kind = SessionHistoryKind.Final, Text = "Observed image reply after user-input."
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(replyHistory, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var mapped = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId),
            dir.Root, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());

        DualBackendEquivalenceComparator.Compare(legacySnap, mapped.Snapshot).AssertAllMustBeEquivalentPassed();
        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();
        Assert.That(legacySnap.HistoryRows.Count, Is.EqualTo(2));
        Assert.That(legacySnap.HistoryRows[0].Kind, Is.EqualTo(SessionHistoryKind.User));
        Assert.That(legacySnap.HistoryRows[1].Kind, Is.EqualTo(SessionHistoryKind.Final));

        // 验证 TimelineWindowContractStore 也按原始顺序包含投影图片行与后续回复行
        var tail = mapped.TimelineStore.SelectTail(TimelineWindowScope.Main, 10, 65536);
        Assert.That(tail.Items.Count, Is.EqualTo(2));
        Assert.That(tail.Items[0].DisplayEntryId, Is.EqualTo(SessionHistoryItem.ImageInputDisplayId(sessionId, inputId)));
        Assert.That(tail.Items[1].BodyText, Is.EqualTo("Observed image reply after user-input."));

        // 异常路径 1：篡改 image-observation 中的图片 SHA-256，双后端必须严格拒绝
        var tamperedObs = obs with
        {
            Id     = Guid.NewGuid(),
            Images = [new ImageObservationReference(inputId, attachId, 1, new string('0', 64))]
        };
        var badObsBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = 4,
            BatchId    = $"{sessionId}:{4:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    = [tamperedObs.ToRecord() with { Id = $"{sessionId}:{4:D20}:0000" }]
        };
        using (var badDir = new TestTempDir())
        {
            var badPath = Path.Combine(badDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(journalPath, badPath);
            File.AppendAllText(badPath, JsonSerializer.Serialize(badObsBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var legacyErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(badDir.Root, sessionId, CancellationToken.None));
            Assert.That(legacyErr.Message, Does.Contain("inconsistent run or source identity"));

            var rawBad = RawJournalSourceLoader.LoadFromFile(badPath, sessionId);
            var targetErr = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(rawBad, badDir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

            var sqliteBadErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    badDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteBadErr.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
        }

        // 异常路径 2：user-input 未紧邻位于 turn 之前（孤立 user-input），双后端严格拒绝
        using var nonAdjDir = new TestTempDir();
        var nonAdjPath = Path.Combine(nonAdjDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        File.Copy(journalPath, nonAdjPath);
        var orphanInput = imgFact with { Input = imgInput with { Id = Guid.NewGuid() } };
        var orphanBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = 4,
            BatchId    = $"{sessionId}:{4:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    = [orphanInput.ToRecord($"{sessionId}:{4:D20}:0000")]
        };
        File.AppendAllText(nonAdjPath, JsonSerializer.Serialize(orphanBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

        var legacyAdjErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
            SessionStoreReader.ReadAsync(nonAdjDir.Root, sessionId, CancellationToken.None));
        Assert.That(legacyAdjErr.Message, Does.Contain("user-input"));

        var rawNonAdj = RawJournalSourceLoader.LoadFromFile(nonAdjPath, sessionId);
        var targetAdjErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(rawNonAdj, nonAdjDir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
        Assert.That(targetAdjErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

        var sqliteAdjErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
            new SqliteContractStorageParticipant().ObserveAsync(
                nonAdjDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
        Assert.That(sqliteAdjErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
    }

    [Test]
    public async Task PreReadImageObservation_UnknownBlocks_AckClearsOld_NewPreReadReblocks_CompletedDoesNotBlock()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var now       = new DateTimeOffset(2026, 12, 23, 16, 0, 0, TimeSpan.Zero);
        var pngBytes  = CreateMinimalPng();
        var pngSha    = Convert.ToHexStringLower(SHA256.HashData(pngBytes));
        var inputId   = Guid.NewGuid();
        var attachId  = Guid.NewGuid();
        var turn1Id   = Guid.NewGuid().ToString("N");
        var run1Id    = Guid.NewGuid().ToString("N");

        var attachment = new UserImageAttachment(attachId, 1, "image/png", pngBytes.Length, pngSha, 1, 1);
        var imgInput   = new UserImageInput(inputId, [UserInputPart.FromImage(attachId), UserInputPart.FromText(" pre-read")], [attachment]);
        var imgFact    = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, imgInput);
        var imgText    = imgFact.ValidateAndGetText();

        var session = new ChatSession(sessionId, ws.Root, ModelIdentity, now);
        var context = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn1 = new SessionTurn(turn1Id, imgText, now.AddSeconds(1)) { ImageInput = imgFact };
        var run1  = new SessionRun(run1Id, sessionId, turn1Id, now.AddSeconds(2));
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        context.Append(ChatMessage.User(imgText) with { ImageInput = imgFact });
        context.Append(ChatMessage.Assistant("done 1"));
        run1.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "done 1" }, now.AddSeconds(3));

        var obs1Id  = Guid.NewGuid();
        var obs1Key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("preread-key-1")));
        var obs1Unknown = new SessionImageObservation(
            SessionImageObservation.SchemaName, obs1Id, run1Id, ToolCallId : null, obs1Key,
            "vision-profile", "vision-model", Endpoint, "responses",
            [new ImageObservationReference(inputId, attachId, 1, pngSha)],
            "Describe image", null, imgText, ImageObservationStatus.Unknown, "pre-read pending");

        // 1. 无工具未知，仅预读 image-observation(ToolCallId=null, Status=Unknown) -> 双端必须阻断
        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.CommitControlAsync(session, context, [obs1Unknown.ToRecord()], CancellationToken.None);
        }

        var leg1 = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgt1 = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg1, tgt1).AssertAllMustBeEquivalentPassed();
        var sql1 = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg1, sql1).AssertAllMustBeEquivalentPassed();
        Assert.That(leg1.NeedsInspection, Is.True);
        Assert.That(tgt1.NeedsInspection, Is.True);

        // 2. 用户确认（ackUtc > run1.StartedUtc）-> 双端均解除旧预读阻断
        var ackUtc = now.AddSeconds(10);
        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, ModelIdentity,
                                                 SystemPrompt, DefaultContextOptions());
            restored.Session.PendingInspectionReason   = null;
            restored.Session.InspectionAcknowledgedUtc = ackUtc;
            await reopened.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
        }

        var leg2 = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgt2 = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg2, tgt2).AssertAllMustBeEquivalentPassed();
        var sql2 = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg2, sql2).AssertAllMustBeEquivalentPassed();
        Assert.That(leg2.NeedsInspection, Is.False);
        Assert.That(tgt2.NeedsInspection, Is.False);

        // 3. 新 Run（StartedUtc > ackUtc）出现新的未知预读 -> 双端必须重新阻断
        var obs2Id  = Guid.NewGuid();
        var obs2Key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("preread-key-2")));
        var run2Id  = Guid.NewGuid().ToString("N");
        var obs2Unknown = new SessionImageObservation(
            SessionImageObservation.SchemaName, obs2Id, run2Id, ToolCallId : null, obs2Key,
            "vision-profile", "vision-model", Endpoint, "responses",
            [new ImageObservationReference(inputId, attachId, 1, pngSha)],
            "Describe image again", null, imgText, ImageObservationStatus.Unknown, "pre-read 2 pending");

        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, ModelIdentity,
                                                 SystemPrompt, DefaultContextOptions());
            var turn2 = new SessionTurn(Guid.NewGuid().ToString("N"), "follow up", now.AddSeconds(20));
            var run2  = new SessionRun(run2Id, sessionId, turn2.Id, now.AddSeconds(21));
            restored.Session.AddTurn(turn2);
            turn2.AddRun(run2);
            restored.Context.Append(ChatMessage.User("follow up"));
            restored.Context.Append(ChatMessage.Assistant("done 2"));
            run2.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "done 2" }, now.AddSeconds(22));
            await reopened.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
            await reopened.CommitControlAsync(restored.Session, restored.Context, [obs2Unknown.ToRecord()], CancellationToken.None);
        }

        var leg3 = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgt3 = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg3, tgt3).AssertAllMustBeEquivalentPassed();
        var sql3 = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg3, sql3).AssertAllMustBeEquivalentPassed();
        Assert.That(leg3.NeedsInspection, Is.True);
        Assert.That(tgt3.NeedsInspection, Is.True);

        // 4. 该新预读推进至 Completed 终态（且不携带未解除的 PendingInspectionReason）-> 双端均不误阻断
        var obs2Completed = obs2Unknown with { Status = ImageObservationStatus.Completed, Output = "Completed observation." };
        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, ModelIdentity,
                                                 SystemPrompt, DefaultContextOptions());
            restored.Session.PendingInspectionReason   = null;
            restored.Session.InspectionAcknowledgedUtc = ackUtc;
            await reopened.CommitControlAsync(restored.Session, restored.Context, [obs2Completed.ToRecord()], CancellationToken.None);
        }

        var leg4 = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgt4 = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg4, tgt4).AssertAllMustBeEquivalentPassed();
        var sql4 = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(leg4, sql4).AssertAllMustBeEquivalentPassed();
        Assert.That(leg4.NeedsInspection, Is.False);
        Assert.That(tgt4.NeedsInspection, Is.False);
    }

    [Test]
    public async Task LegacySevenFieldCheckpoint_IsExplicitlyRejectedByBothParticipants()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var legacyCheckpointPayload = JsonDocument.Parse(
            """{"goal":"g","progress":"p","decisions":"d","constraints":"c","nextSteps":"n","files":"f","openQuestions":"q"}""")
            .RootElement.Clone();
        var badBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = 2,
            BatchId    = $"{sessionId}:{2:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    = [new SessionLogRecord($"{sessionId}:{2:D20}:0000", "checkpoint", legacyCheckpointPayload)]
        };
        File.AppendAllText(journalPath, JsonSerializer.Serialize(badBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

        var legacyErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
            SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None));
        Assert.That(legacyErr.Message, Does.Contain("Legacy structured-state compaction checkpoints are unsupported"));

        var raw = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        var targetErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(raw, dir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
        Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.UnsupportedVersion));
        Assert.That(targetErr.Message, Does.Contain("explicitly rejected"));

        var sqliteErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
            new SqliteContractStorageParticipant().ObserveAsync(
                dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
        Assert.That(sqliteErr.Category, Is.EqualTo(StorageErrorCategory.UnsupportedVersion));
        Assert.That(sqliteErr.Message, Does.Contain("explicitly rejected"));
    }

    [Test]
    public async Task RunAmendment_ApplyWithoutAccept_AndSelectionChainGap_AreRejectedWithExactReasons()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn(Guid.NewGuid().ToString("N"), "hi");
        var run  = new SessionRun(Guid.NewGuid().ToString("N"), sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User("hi"));
        context.Append(ChatMessage.Assistant("hello"));
        context.Append(ChatMessage.User("amend without accept"));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);

        using (var badAmendDir = new TestTempDir())
        {
            var p = Path.Combine(badAmendDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(journalPath, p);
            var unaccepted = new RunAmendment
            {
                Id                    = Guid.NewGuid().ToString("N"),
                TurnId                = turn.Id,
                RunId                 = run.Id,
                Text                  = "amend without accept",
                DisplayText           = "amend without accept",
                CanonicalMessageIndex = 3
            };
            var b = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = sessionId,
                Sequence   = 2,
                BatchId    = $"{sessionId}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{sessionId}:{2:D20}:0000", "run-amendment",
                                         JsonSerializer.SerializeToElement(unaccepted, SessionLogJsonContext.Default.RunAmendment))
                ]
            };
            File.AppendAllText(p, JsonSerializer.Serialize(b, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var legacyErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(badAmendDir.Root, sessionId, CancellationToken.None));
            Assert.That(legacyErr.Message, Does.Contain("lacks its acceptance record"));

            var raw = RawJournalSourceLoader.LoadFromFile(p, sessionId);
            var targetErr = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, badAmendDir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            var sqliteAmendErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    badAmendDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteAmendErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
        }

        using (var badSelDir = new TestTempDir())
        {
            var p = Path.Combine(badSelDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(journalPath, p);
            var gapSel = new SessionModelSelection
            {
                Revision                   = 2,
                PreviousRevision           = 1,
                Model                      = ModelIdentity,
                ContinuationEpoch          = 0,
                MessageBoundary            = 4,
                ReasoningStartMessageIndex = 0,
                ReasoningMappingVersion    = ReasoningEffortMappings.CurrentVersion,
                ProjectionVersion          = SessionModelSelection.CurrentProjectionVersion,
                SelectedUtc                = DateTimeOffset.UtcNow
            };
            var b = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = sessionId,
                Sequence   = 2,
                BatchId    = $"{sessionId}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{sessionId}:{2:D20}:0000", "model-selection",
                                         JsonSerializer.SerializeToElement(gapSel, SessionLogJsonContext.Default.SessionModelSelection))
                ]
            };
            File.AppendAllText(p, JsonSerializer.Serialize(b, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var legacyErr = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                SessionStoreReader.ReadAsync(badSelDir.Root, sessionId, CancellationToken.None));
            Assert.That(legacyErr.Message, Does.Contain("predecessor revision"));

            var raw = RawJournalSourceLoader.LoadFromFile(p, sessionId);
            var targetErr = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, badSelDir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            var sqliteSelErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    badSelDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteSelErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
        }
    }
}
