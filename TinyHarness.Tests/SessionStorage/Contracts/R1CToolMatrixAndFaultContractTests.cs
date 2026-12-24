using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Tests.SessionStorage.R2C;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         R1-C 批次一：将 R0 工具执行矩阵与冻结五维状态机、<see cref="LegacyRunSnapshotConverter" />、
///         <see cref="ContractToolExecutionDriver" /> 及真实 JSONL 读写/恢复路径连接验证；覆盖已确认旧风险重复快照不复活、
///         跨 Run 意图禁止广播、逐文件补丁金标准、未知状态拒绝及严格恢复有效消息边界核对。
///     </para>
///     <para>
///         R1-C Batch 1: connects the R0 tool matrix with the frozen 5D state machine, converter, driver, and real JSONL
///         paths; verifies non-resurrection of acknowledged risks on repeated snapshots, cross-run intent rejection,
///         per-file patch gold standards, unknown-state rejection, and strict-resume effective message boundaries.
///     </para>
/// </summary>
public sealed class R1CToolMatrixAndFaultContractTests
{
    private const string ModelId = "r1c-tool-matrix-model";
    private const string SystemPrompt = "You are the R1-C tool matrix test harness.";

    private static readonly SessionModelIdentity ModelIdentity =
        new(ModelId, "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static ContextOptions DefaultContextOptions() => new()
    {
        ContextWindowTokens  = 100_000,
        ReservedOutputTokens = 1_000
    };

    [Test]
    public async Task MultiRunMultiCall_CumulativeSnapshots_DeduplicateLinearly_AndVerifyPerFilePatchGoldStandard()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        var turn1 = new SessionTurn("turn-1", "Run 1 multi-call");
        var run1  = new SessionRun("run-1", sessionId, turn1.Id);
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        context.Append(ChatMessage.User(turn1.UserInput));

        var call1Intent = new ToolCallRecord
        {
            CallId       = "call_shared",
            InvocationId = "call-00000001",
            ToolName     = "apply_patch",
            Capability   = "filesystem.write",
            SideEffects  = true,
            Summary      = "patch file1.cs",
            State        = ToolCallExecutionState.UnknownResult
        };
        var call1Confirmed = new ToolCallRecord
        {
            CallId       = call1Intent.CallId,
            InvocationId = call1Intent.InvocationId,
            ToolName     = call1Intent.ToolName,
            Capability   = call1Intent.Capability,
            SideEffects  = call1Intent.SideEffects,
            Summary      = call1Intent.Summary,
            State        = ToolCallExecutionState.ConfirmedResult
        };
        var call2Intent = new ToolCallRecord
        {
            CallId       = "call_shared",
            InvocationId = "call-00000002",
            ToolName     = "apply_patch",
            Capability   = "filesystem.write",
            SideEffects  = true,
            Summary      = "patch file2.cs",
            State        = ToolCallExecutionState.UnknownResult
        };
        var call2NotStarted = new ToolCallRecord
        {
            CallId           = call2Intent.CallId,
            InvocationId     = call2Intent.InvocationId,
            ToolName         = call2Intent.ToolName,
            Capability       = call2Intent.Capability,
            SideEffects      = call2Intent.SideEffects,
            Summary          = call2Intent.Summary,
            State            = ToolCallExecutionState.KnownNotStarted,
            NotStartedReason = "Cancelled after intent before dispatch (D2)."
        };

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            run1.RecordExecutionIntent([call1Intent]);
            session.PendingInspectionReason = $"run '{run1.Id}' may have started side-effect tools.";
            await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);

            var h1 = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = sessionId,
                TurnId       = turn1.Id,
                RunId        = run1.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = call1Confirmed.CallId,
                InvocationId = call1Confirmed.InvocationId,
                ToolName     = call1Confirmed.ToolName,
                Capability   = call1Confirmed.Capability,
                Summary      = call1Confirmed.Summary,
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = true,
                Text         = "patched file1.cs",
                PatchChanges = [new PatchChange("file1.cs", "modify", "@@ -1 +1 @@\n-old\n+new", PatchChange.ConfirmedState)]
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(h1, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);

            run1.RecordExecutionIntent([call1Confirmed, call2Intent]);
            await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);

            var h2 = new SessionHistoryItem
            {
                Id               = string.Empty,
                SessionId        = sessionId,
                TurnId           = turn1.Id,
                RunId            = run1.Id,
                Kind             = SessionHistoryKind.Tool,
                CallId           = call2NotStarted.CallId,
                InvocationId     = call2NotStarted.InvocationId,
                ToolName         = call2NotStarted.ToolName,
                Capability       = call2NotStarted.Capability,
                Summary          = call2NotStarted.Summary,
                State            = nameof(ToolCallExecutionState.KnownNotStarted),
                NotStartedReason = call2NotStarted.NotStartedReason
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(h2, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);

            run1.Finish(new AgentResult
            {
                Status         = AgentStatus.Cancelled,
                FinalMessage   = string.Empty,
                ToolExecutions = 1,
                ToolCalls      = [call1Confirmed, call2NotStarted]
            });
            session.PendingInspectionReason = null;
            await writer.CommitAsync(session, context, CancellationToken.None);

            var turn2 = new SessionTurn("turn-2", "Run 2 mixed");
            var run2  = new SessionRun("run-2", sessionId, turn2.Id);
            session.AddTurn(turn2);
            turn2.AddRun(run2);
            context.Append(ChatMessage.User(turn2.UserInput));

            var call3ReadFailed = new ToolCallRecord
            {
                CallId       = "call_shared",
                InvocationId = "call-00000003",
                ToolName     = "read_file",
                Capability   = "filesystem.read",
                SideEffects  = false,
                Summary      = "read missing.cs",
                State        = ToolCallExecutionState.ConfirmedResult
            };
            var call4PatchUnknown = new ToolCallRecord
            {
                CallId       = "call_patch_partial",
                InvocationId = "call-00000004",
                ToolName     = "apply_patch",
                Capability   = "filesystem.write",
                SideEffects  = true,
                Summary      = "patch two files",
                State        = ToolCallExecutionState.UnknownResult
            };

            run2.RecordExecutionIntent([call3ReadFailed, call4PatchUnknown]);
            session.PendingInspectionReason = "partial patch unknown";
            await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);

            var h3 = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = sessionId,
                TurnId       = turn2.Id,
                RunId        = run2.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = call3ReadFailed.CallId,
                InvocationId = call3ReadFailed.InvocationId,
                ToolName     = call3ReadFailed.ToolName,
                Capability   = call3ReadFailed.Capability,
                Summary      = call3ReadFailed.Summary,
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = false,
                Stderr       = "missing.cs not found"
            };
            var h4 = new SessionHistoryItem
            {
                Id           = string.Empty,
                SessionId    = sessionId,
                TurnId       = turn2.Id,
                RunId        = run2.Id,
                Kind         = SessionHistoryKind.Tool,
                CallId       = call4PatchUnknown.CallId,
                InvocationId = call4PatchUnknown.InvocationId,
                ToolName     = call4PatchUnknown.ToolName,
                Capability   = call4PatchUnknown.Capability,
                Summary      = call4PatchUnknown.Summary,
                State        = nameof(ToolCallExecutionState.UnknownResult),
                Succeeded    = false,
                PatchChanges =
                [
                    new PatchChange("ok.cs", "modify", "@@ -1 +1 @@\n-a\n+b", PatchChange.ConfirmedState),
                    new PatchChange("temp_fail.cs", "modify", "@@ -1 +1 @@\n-c\n+d", PatchChange.UnknownState)
                ]
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(h3, SessionHistoryJsonContext.Default.SessionHistoryItem)),
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(h4, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);

            run2.Finish(new AgentResult
            {
                Status         = AgentStatus.Cancelled,
                FinalMessage   = string.Empty,
                ToolExecutions = 2,
                ToolCalls      = [call3ReadFailed, call4PatchUnknown]
            });
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var mapped = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId),
            dir.Root, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var targetSnap = mapped.Snapshot;

        DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap).AssertAllMustBeEquivalentPassed();
        var sqliteSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();
        var sqlitePatchRow = sqliteSnap.HistoryRows.Single(r => r.InvocationId == "call-00000004");
        Assert.That(sqlitePatchRow.PatchChanges, Is.EqualTo(new[]
        {
            new PatchChange("ok.cs", "modify", "@@ -1 +1 @@\n-a\n+b", PatchChange.ConfirmedState),
            new PatchChange("temp_fail.cs", "modify", "@@ -1 +1 @@\n-c\n+d", PatchChange.UnknownState)
        }));

        // 验证诚实迁移工具事实投影（零伪造：保留可空 Approval、失败 Succeeded=false、Stderr 与逐文件状态）
        Assert.That(mapped.Snapshot.NeedsInspection, Is.True);
        Assert.That(mapped.MigratedToolFacts.Count, Is.EqualTo(4));

        var f1 = mapped.MigratedToolFacts[LegacyToolKey.From("run-1", "call-00000001", "call_shared")];
        Assert.That(f1.OutcomeState, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(f1.BusinessSucceeded, Is.True);
        Assert.That(f1.HasDurableIntent, Is.True);
        Assert.That(f1.Approval, Is.Null);

        var f2 = mapped.MigratedToolFacts[LegacyToolKey.From("run-1", "call-00000002", "call_shared")];
        Assert.That(f2.OutcomeState, Is.EqualTo(ToolOutcomeState.KnownNotStarted));
        Assert.That(f2.BusinessSucceeded, Is.Null);
        Assert.That(f2.HasDurableIntent, Is.True);
        Assert.That(f2.NotStartedReason, Is.EqualTo("Cancelled after intent before dispatch (D2)."));

        var f3 = mapped.MigratedToolFacts[LegacyToolKey.From("run-2", "call-00000003", "call_shared")];
        Assert.That(f3.OutcomeState, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(f3.BusinessSucceeded, Is.False);
        Assert.That(f3.Stderr, Is.EqualTo("missing.cs not found"));
        Assert.That(f3.Approval, Is.Null);
        Assert.That(f3.RequiresInspection, Is.False);

        var f4 = mapped.MigratedToolFacts[LegacyToolKey.From("run-2", "call-00000004", "call_patch_partial")];
        Assert.That(f4.OutcomeState, Is.EqualTo(ToolOutcomeState.UnknownResult));
        Assert.That(f4.BusinessSucceeded, Is.False);
        Assert.That(f4.HasDurableIntent, Is.True);
        Assert.That(f4.RequiresInspection, Is.True);
        Assert.That(f4.PatchChanges!.Count, Is.EqualTo(2));

        // 验证逐文件 apply_patch 金标准
        var patchRow = legacySnap.HistoryRows.Single(r => r.InvocationId == "call-00000004");
        Assert.That(patchRow.PatchChanges!.Count, Is.EqualTo(2));
        Assert.That(patchRow.PatchChanges[0], Is.EqualTo(new PatchChange("ok.cs", "modify", "@@ -1 +1 @@\n-a\n+b", PatchChange.ConfirmedState)));
        Assert.That(patchRow.PatchChanges[1], Is.EqualTo(new PatchChange("temp_fail.cs", "modify", "@@ -1 +1 @@\n-c\n+d", PatchChange.UnknownState)));

        // 保持数量变异反例：篡改逐文件 patch 状态（unknown -> confirmed），比较器必须失败
        var mutatedRows = targetSnap.HistoryRows.ToArray();
        var pIdx = Array.FindIndex(mutatedRows, r => r.InvocationId == "call-00000004");
        mutatedRows[pIdx] = mutatedRows[pIdx] with
        {
            PatchChanges = [mutatedRows[pIdx].PatchChanges![0], mutatedRows[pIdx].PatchChanges![1] with { State = PatchChange.ConfirmedState }]
        };
        Assert.That(Assert.Throws<AssertionException>(() =>
            DualBackendEquivalenceComparator.Compare(legacySnap, targetSnap with { HistoryRows = mutatedRows })
                                            .AssertAllMustBeEquivalentPassed())!.Message,
            Does.Contain("patchChanges[1].state"));
    }

    [Test]
    public async Task AcknowledgedUnknown_RepeatedInLaterSnapshot_DoesNotResurrectRisk_WhileNewUnknownReblocks()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));

        var turn1 = new SessionTurn("turn-1", "first unknown");
        var run1  = new SessionRun("run-1", sessionId, turn1.Id);
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        context.Append(ChatMessage.User(turn1.UserInput));

        var unk1 = new ToolCallRecord
        {
            CallId       = "c_u1",
            InvocationId = "inv-1",
            ToolName     = "write_file",
            Capability   = "filesystem.write",
            SideEffects  = true,
            Summary      = "write a.txt",
            State        = ToolCallExecutionState.UnknownResult
        };

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            run1.RecordExecutionIntent([unk1]);
            session.PendingInspectionReason = "unknown 1";
            await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);

            // 用户确认检查
            session.PendingInspectionReason   = null;
            session.InspectionAcknowledgedUtc = DateTimeOffset.UtcNow;
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        // 构造后续批次重复出现同一未变化的旧 run-1 快照（仍含已确认的 unk1）：
        // 目标契约基于增量事实（重复快照发射 0 工具事件），已确认的旧风险绝不复活！
        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var rawBefore = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        var repeatSeq = rawBefore.Batches.Count + 1;
        var repeatRunPayload = new SessionLogRun("turn-1", new PersistedRun
        {
            Id         = "run-1",
            StartedUtc = run1.StartedUtc,
            ToolCalls  =
            [
                new PersistedToolCallRecord
                {
                    CallId = "c_u1", InvocationId = "inv-1", ToolName = "write_file",
                    Capability = "filesystem.write", SideEffects = true, Summary = "write a.txt",
                    State = nameof(ToolCallExecutionState.UnknownResult)
                }
            ]
        });
        var repeatBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = repeatSeq,
            BatchId    = $"{sessionId}:{repeatSeq:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    =
            [
                new SessionLogRecord($"{sessionId}:{repeatSeq:D20}:0000", "run",
                                     JsonSerializer.SerializeToElement(repeatRunPayload, SessionLogJsonContext.Default.SessionLogRun))
            ]
        };

        using (var repeatDir = new TestTempDir())
        {
            var p = Path.Combine(repeatDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(journalPath, p);
            File.AppendAllText(p, JsonSerializer.Serialize(repeatBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var mappedRepeat = TargetContractMappingParticipant.MapFromRawSource(
                RawJournalSourceLoader.LoadFromFile(p, sessionId),
                repeatDir.Root, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
            // 目标契约：已确认的旧未知调用不会因重复旧快照而复活阻断，且历史仍保持 UnknownResult 与可空 BusinessSucceeded
            Assert.That(mappedRepeat.Snapshot.NeedsInspection, Is.False);
            var unkKey = LegacyToolKey.From("run-1", "inv-1", "c_u1");
            Assert.That(mappedRepeat.MigratedToolFacts[unkKey].RequiresInspection, Is.False);
            Assert.That(mappedRepeat.MigratedToolFacts[unkKey].OutcomeState, Is.EqualTo(ToolOutcomeState.UnknownResult));
            Assert.That(mappedRepeat.MigratedToolFacts[unkKey].BusinessSucceeded, Is.Null);
            Assert.That(mappedRepeat.Snapshot.ToolSummaries[unkKey].OutcomeState, Is.EqualTo("UnknownResult"));

            var sqliteRepeat = await new SqliteContractStorageParticipant().ObserveAsync(
                repeatDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
            DualBackendEquivalenceComparator.Compare(mappedRepeat.Snapshot, sqliteRepeat).AssertAllMustBeEquivalentPassed();
            Assert.That(sqliteRepeat.NeedsInspection, Is.False);
        }

        // 在原目录追加新的未知风险（run-2 / inv-2）：旧确认必须失效并重新阻断，双端完全一致
        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, ModelIdentity,
                                                 SystemPrompt, DefaultContextOptions());
            var turn2 = new SessionTurn("turn-2", "second unknown");
            var run2  = new SessionRun("run-2", sessionId, turn2.Id);
            restored.Session.AddTurn(turn2);
            turn2.AddRun(run2);
            restored.Context.Append(ChatMessage.User(turn2.UserInput));
            var unk2 = new ToolCallRecord
            {
                CallId       = "c_u2",
                InvocationId = "inv-2",
                ToolName     = "run_shell",
                Capability   = "process.execute",
                SideEffects  = true,
                Summary      = "run cmd",
                State        = ToolCallExecutionState.UnknownResult
            };
            run2.RecordExecutionIntent([unk2]);
            restored.Session.PendingInspectionReason   = "unknown 2";
            restored.Session.InspectionAcknowledgedUtc = null;
            await reopened.CommitExecutionIntentAsync(restored.Session, restored.Context, CancellationToken.None);
        }

        var legacyReblocked = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var targetReblocked = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacyReblocked, targetReblocked).AssertAllMustBeEquivalentPassed();
        var sqliteReblocked = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacyReblocked, sqliteReblocked).AssertAllMustBeEquivalentPassed();
        Assert.That(legacyReblocked.NeedsInspection, Is.True);
        Assert.That(targetReblocked.NeedsInspection, Is.True);
    }

    [Test]
    public async Task TrailingIncompleteToolGroup_RewindsWholeGroup_AndEffectiveBoundaryExcludesIncompleteGroup()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        context.Append(ChatMessage.User("start"));
        context.Append(ChatMessage.Assistant("calling two", [
            new ChatToolCall("c1", "read_file", "{}"),
            new ChatToolCall("c2", "read_file", "{}")
        ]));
        context.Append(ChatMessage.Tool("read_file", "c1", "ok"));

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
        Assert.That(legacySnap.RewoundTail, Is.True);
        Assert.That(legacySnap.CanonicalMessages.Count, Is.EqualTo(4));
        // 严格恢复后的有效消息必须回退至索引 2（仅保留 System + User），绝不重建不完整工具组！
        Assert.That(legacySnap.EffectiveCanonicalMessages.Count, Is.EqualTo(2));
        Assert.That(targetSnap.EffectiveCanonicalMessages.Count, Is.EqualTo(2));
        Assert.That(legacySnap.NeedsInspection, Is.True);

        // 中段损坏（不完整工具组后继续追加新 User 消息）：双后端严格拒绝
        using var midDir = new TestTempDir();
        var midPath = Path.Combine(midDir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var srcPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        File.Copy(srcPath, midPath);
        var extraUser = new SessionLogMessage(new PersistedMessage { Role = nameof(ChatRole.User), Content = "mid corruption" });
        var badBatch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = sessionId,
            Sequence   = 2,
            BatchId    = $"{sessionId}:{2:D20}",
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    =
            [
                new SessionLogRecord($"{sessionId}:{2:D20}:0000", "message",
                                     JsonSerializer.SerializeToElement(extraUser, SessionLogJsonContext.Default.SessionLogMessage))
            ]
        };
        File.AppendAllText(midPath, JsonSerializer.Serialize(badBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

        var legacyDetail = await LegacyJsonlReferenceParticipant.ObserveDetailedAsync(
            midDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        Assert.That(legacyDetail.StrictResumeError, Is.TypeOf<SessionStoreException>());
        Assert.That(legacyDetail.StrictResumeError!.Message, Does.Contain("incomplete tool group"));

        var rawMid = RawJournalSourceLoader.LoadFromFile(midPath, sessionId);
        var targetErr = Assert.Throws<StorageContractException>(() =>
            TargetContractMappingParticipant.MapFromRawSource(rawMid, midDir.Root, ws.Root, ModelIdentity, SystemPrompt))!;
        Assert.That(targetErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

        var sqliteMidErr = await TestAssert.ThrowsAsync<StorageContractException>(() =>
            new SqliteContractStorageParticipant().ObserveAsync(
                midDir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
        Assert.That(sqliteMidErr.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
    }

    [Test]
    public async Task CrossRunIntentBroadcast_AndUnknownToolState_AreRejected()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var t1 = new SessionTurn("t1", "u1");
        session.AddTurn(t1);
        var t2 = new SessionTurn("t2", "u2");
        session.AddTurn(t2);
        context.Append(ChatMessage.User("u1"));

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var srcPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);

        // 1. 同一批次包含两个未结束 Run 且携带 executionIntent=true -> 禁止跨 Run 广播意图！
        using (var d1 = new TestTempDir())
        {
            var p1 = Path.Combine(d1.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(srcPath, p1);
            var crossIntentBatch = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = sessionId,
                Sequence   = 2,
                BatchId    = $"{sessionId}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{sessionId}:{2:D20}:0000", "run",
                                         JsonSerializer.SerializeToElement(new SessionLogRun("t1", new PersistedRun { Id = "r1" }),
                                                                           SessionLogJsonContext.Default.SessionLogRun)),
                    new SessionLogRecord($"{sessionId}:{2:D20}:0001", "run",
                                         JsonSerializer.SerializeToElement(new SessionLogRun("t2", new PersistedRun { Id = "r2" }),
                                                                           SessionLogJsonContext.Default.SessionLogRun)),
                    new SessionLogRecord($"{sessionId}:{2:D20}:0002", "session-state",
                                         JsonSerializer.SerializeToElement(new SessionLogSessionState(null, "intent", true),
                                                                           SessionLogJsonContext.Default.SessionLogSessionState))
                ]
            };
            File.AppendAllText(p1, JsonSerializer.Serialize(crossIntentBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var raw = RawJournalSourceLoader.LoadFromFile(p1, sessionId);
            var ex = Assert.Throws<StorageContractException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, d1.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(ex.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(ex.Message, Does.Contain("cross-run intent broadcast"));

            var sqliteCrossEx = await TestAssert.ThrowsAsync<StorageContractException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    d1.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteCrossEx.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(sqliteCrossEx.Message, Does.Contain("cross-run intent broadcast"));
        }

        // 2. 未知工具执行状态字符串（"BogusState"）-> 双端严格拒绝
        using (var d2 = new TestTempDir())
        {
            var p2 = Path.Combine(d2.Root, sessionId + SessionStoreWriter.LogFileSuffix);
            File.Copy(srcPath, p2);
            var badStateRun = new SessionLogRun("t1", new PersistedRun
            {
                Id = "r-bad",
                ToolCalls =
                [
                    new PersistedToolCallRecord
                    {
                        CallId = "c1", InvocationId = "inv-1", ToolName = "read_file",
                        Capability = "filesystem.read", SideEffects = false, State = "BogusState"
                    }
                ]
            });
            var badStateBatch = new SessionLogBatch
            {
                Format     = SessionLogFormat.FormatName,
                SessionId  = sessionId,
                Sequence   = 2,
                BatchId    = $"{sessionId}:{2:D20}",
                WrittenUtc = DateTimeOffset.UtcNow,
                Records    =
                [
                    new SessionLogRecord($"{sessionId}:{2:D20}:0000", "run",
                                         JsonSerializer.SerializeToElement(badStateRun, SessionLogJsonContext.Default.SessionLogRun))
                ]
            };
            File.AppendAllText(p2, JsonSerializer.Serialize(badStateBatch, SessionLogJsonContext.Default.SessionLogBatch) + "\n");

            var legacyDetail = await LegacyJsonlReferenceParticipant.ObserveDetailedAsync(
                d2.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
            Assert.That(legacyDetail.StrictResumeError, Is.TypeOf<SessionStoreException>());
            Assert.That(legacyDetail.StrictResumeError!.Message, Does.Contain("unknown execution state 'BogusState'"));

            var raw = RawJournalSourceLoader.LoadFromFile(p2, sessionId);
            var targetEx = Assert.Throws<ContractViolationException>(() =>
                TargetContractMappingParticipant.MapFromRawSource(raw, d2.Root, ws.Root, ModelIdentity, SystemPrompt))!;
            Assert.That(targetEx.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

            var sqliteBadState = await TestAssert.ThrowsAsync<ContractViolationException>(() =>
                new SqliteContractStorageParticipant().ObserveAsync(
                    d2.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions()))!;
            Assert.That(sqliteBadState.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));
        }
    }

    [Test]
    public void NegativeCounterexamples_InvocationConflict_CrossRunMerge_MissingIntent_AreRejected()
    {
        var converter = new LegacyRunSnapshotConverter();
        var intentCall = new PersistedToolCallRecord
        {
            CallId       = "c1",
            InvocationId = "inv-1",
            ToolName     = "write_file",
            Capability   = "filesystem.write",
            SideEffects  = true,
            State        = nameof(ToolCallExecutionState.UnknownResult)
        };
        converter.ConvertRunSnapshot("t1", new PersistedRun { Id = "r1", ToolCalls = [intentCall] }, 1,
                                     LegacyIntentSignal.ExplicitBatchIntent);

        var conflictEx = Assert.Throws<ContractViolationException>(() =>
            converter.ConvertRunSnapshot("t1", new PersistedRun
            {
                Id        = "r1",
                ToolCalls = [intentCall with { ToolName = "run_shell", State = nameof(ToolCallExecutionState.ConfirmedResult) }]
            }, 2, LegacyIntentSignal.None))!;
        Assert.That(conflictEx.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));

        var crossRunEx = Assert.Throws<ContractViolationException>(() =>
            converter.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id           = "h-cross",
                SessionId    = new string('1', 32),
                TurnId       = "t1",
                RunId        = "r-other",
                Kind         = SessionHistoryKind.Tool,
                CallId       = "c1",
                InvocationId = "inv-1",
                ToolName     = "write_file",
                Capability   = "filesystem.write",
                State        = nameof(ToolCallExecutionState.ConfirmedResult),
                Succeeded    = true
            }, 3))!;
        Assert.That(crossRunEx.Kind, Is.EqualTo(ContractErrorKind.UnknownSessionOrRun));

        var sm     = new ReferenceContractStateMachine();
        var sid    = new string('2', 32);
        var ledger = new SimulatedExternalToolLedger();
        sm.Commit(new ContractCommitRequest(sid, "c-init", [
            new SessionCreatedEvent(sid, "C:\\ws", ModelId),
            new TurnCreatedEvent("t1", "write"),
            new RunStartedEvent("t1", "r1"),
            new ToolDeclaredEvent("t1", "r1", "inv-1", "c1", 0, "write_file", "disp-1"),
            new ToolPreparedEvent("t1", "r1", "inv-1", "c1", "write_file", "filesystem.write", true, "write"),
            new ToolAuthorizedEvent("t1", "r1", "inv-1", ToolAuthorizationStatus.ExplicitlyAllowed, "Allow once")
        ]));

        var missingIntentEx = Assert.Throws<ContractViolationException>(() =>
            sm.Commit(new ContractCommitRequest(sid, "c-bad-settle", [
                new ToolConfirmedResultEvent("t1", "r1", "inv-1", true, "wrote")
            ])))!;
        Assert.That(missingIntentEx.Kind, Is.EqualTo(ContractErrorKind.MissingExecutionIntent));

        var driver = new ContractToolExecutionDriver(sm, ledger);
        var outcome = driver.ExecuteRound(sid, "t1", "r1", 0,
            [new ContractToolExecutionDriver.SimulatedCall("inv-1", "c1", "write_file", "filesystem.write", true)],
            new ContractToolExecutionDriver.DriverFaultInjection(DriverFaultKind.TxAFailBeforeCommit, "inv-1"));
        Assert.That(outcome.StoppedDueToFault, Is.True);
        Assert.That(driver.IsWriterPoisoned, Is.True);
        Assert.That(ledger.TotalExecutions, Is.EqualTo(0));
    }

    [Test]
    public async Task ExplicitEvidence_5DStateMachine_AndLegacyNoFabrication_Counterexamples()
    {
        // A. 真实旧日志诚实映射反例：
        // 1) ConfirmedResult 且 Succeeded=null 时严禁强行变成 true；
        // 2) 同 Run 内缺失 InvocationId 的 CallId="shared-id" 与真实 InvocationId="shared-id" 严格命名空间隔离不碰撞。
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("t1", "namespace and unknown-success check");
        var run  = new SessionRun("r1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User(turn.UserInput));

        var legacyNoInv = new ToolCallRecord
        {
            CallId = "shared-id", InvocationId = null, ToolName = "read_file",
            Capability = "filesystem.read", SideEffects = false, Summary = "legacy no inv",
            State = ToolCallExecutionState.ConfirmedResult
        };
        var modernWithInv = new ToolCallRecord
        {
            CallId = "call_modern", InvocationId = "shared-id", ToolName = "read_file",
            Capability = "filesystem.read", SideEffects = false, Summary = "modern with inv",
            State = ToolCallExecutionState.ConfirmedResult
        };

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            run.Finish(new AgentResult { Status = AgentStatus.Completed, ToolCalls = [legacyNoInv, modernWithInv] });
            await writer.CommitAsync(session, context, CancellationToken.None);

            // history 中 Succeeded 显式为 null（未知成功与否）
            var hLegacy = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                Kind = SessionHistoryKind.Tool, CallId = "shared-id", InvocationId = null,
                ToolName = "read_file", Capability = "filesystem.read",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = null
            };
            var hModern = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                Kind = SessionHistoryKind.Tool, CallId = "call_modern", InvocationId = "shared-id",
                ToolName = "read_file", Capability = "filesystem.read",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = false, Stderr = "explicit failure"
            };
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history", JsonSerializer.SerializeToElement(hLegacy, SessionHistoryJsonContext.Default.SessionHistoryItem)),
                new SessionLogRecord(string.Empty, "history", JsonSerializer.SerializeToElement(hModern, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        var journalPath = Path.Combine(dir.Root, sessionId + SessionStoreWriter.LogFileSuffix);
        var mapped = TargetContractMappingParticipant.MapFromRawSource(
            RawJournalSourceLoader.LoadFromFile(journalPath, sessionId),
            dir.Root, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());

        // 两条调用因 LegacyToolKey.HasInvocationId 不同而保持独立，绝不碰撞，且保留真实可空字段（无伪造）
        Assert.That(mapped.MigratedToolFacts.Count, Is.EqualTo(2));
        var kLegacy = LegacyToolKey.From("r1", null, "shared-id");
        var kModern = LegacyToolKey.From("r1", "shared-id", "call_modern");
        Assert.That(mapped.MigratedToolFacts[kLegacy].InvocationId, Is.Null);
        Assert.That(mapped.MigratedToolFacts[kLegacy].BusinessSucceeded, Is.Null);
        Assert.That(mapped.MigratedToolFacts[kLegacy].Approval, Is.Null);
        Assert.That(mapped.MigratedToolFacts[kModern].InvocationId, Is.EqualTo("shared-id"));
        Assert.That(mapped.MigratedToolFacts[kModern].BusinessSucceeded, Is.False);
        Assert.That(mapped.MigratedToolFacts[kModern].Stderr, Is.EqualTo("explicit failure"));

        var legacyNoInvSnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var sqliteNoInvSnap = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legacyNoInvSnap, sqliteNoInvSnap).AssertAllMustBeEquivalentPassed();
        Assert.That(sqliteNoInvSnap.ToolSummaries[kLegacy].InvocationId, Is.Null);
        Assert.That(sqliteNoInvSnap.ToolSummaries[kModern].InvocationId, Is.EqualTo("shared-id"));

        // B. 完整显式证据下的冻结五维状态机 + ContractToolExecutionDriver 验证（无授权/显式拒绝/失败 ConfirmedResult）
        var sm     = new ReferenceContractStateMachine();
        var smSid  = new string('9', 32);
        var ledger = new SimulatedExternalToolLedger();
        sm.Commit(new ContractCommitRequest(smSid, "init", [
            new SessionCreatedEvent(smSid, ws.Root, ModelId),
            new TurnCreatedEvent("t1", "explicit evidence"),
            new RunStartedEvent("t1", "r1"),
            new ToolDeclaredEvent("t1", "r1", "inv-unauth", "c1", 0, "write_file", "d1"),
            new ToolPreparedEvent("t1", "r1", "inv-unauth", "c1", "write_file", "filesystem.write", true, "write"),
            new ToolDeclaredEvent("t1", "r1", "inv-denied", "c2", 0, "write_file", "d2"),
            new ToolPreparedEvent("t1", "r1", "inv-denied", "c2", "write_file", "filesystem.write", true, "write"),
            new ToolAuthorizedEvent("t1", "r1", "inv-denied", ToolAuthorizationStatus.ExplicitlyDenied, "Permission denied by user"),
            new ToolDeclaredEvent("t1", "r1", "inv-ro-fail", "c3", 0, "read_file", "d3"),
            new ToolPreparedEvent("t1", "r1", "inv-ro-fail", "c3", "read_file", "filesystem.read", false, "read"),
            new ToolAuthorizedEvent("t1", "r1", "inv-ro-fail", ToolAuthorizationStatus.NotRequired, "Read-only"),
            new ToolConfirmedResultEvent("t1", "r1", "inv-ro-fail", Succeeded : false, "missing.cs not found")
        ]));

        var driver = new ContractToolExecutionDriver(sm, ledger);
        Assert.That(Assert.Throws<ContractViolationException>(() =>
            driver.ExecuteRound(smSid, "t1", "r1", 0,
                [new ContractToolExecutionDriver.SimulatedCall("inv-unauth", "c1", "write_file", "filesystem.write", true)]))!.Kind,
            Is.EqualTo(ContractErrorKind.IllegalStateTransition));
        Assert.That(Assert.Throws<ContractViolationException>(() =>
            driver.ExecuteRound(smSid, "t1", "r1", 0,
                [new ContractToolExecutionDriver.SimulatedCall("inv-denied", "c2", "write_file", "filesystem.write", true)]))!.Kind,
            Is.EqualTo(ContractErrorKind.IllegalStateTransition));
        Assert.That(ledger.TotalExecutions, Is.EqualTo(0));

        var roProj = sm.GetRecoveryView().Invocations[new ToolInvocationKey(smSid, "r1", "inv-ro-fail")];
        Assert.That(roProj.Outcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(roProj.BusinessSucceeded, Is.False);
        Assert.That(roProj.RequiresInspection, Is.False);
    }

    [Test]
    public async Task AcknowledgedThenExplicitNullAckWithNewPendingReason_ReblocksBothParticipants()
    {
        using var dir = new TestTempDir();
        using var ws  = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, ws.Root, ModelIdentity);
        var context   = new ConversationContext(DefaultContextOptions());
        context.Append(ChatMessage.System(SystemPrompt));
        var turn1 = new SessionTurn("turn-1", "first unknown");
        var run1  = new SessionRun("run-1", sessionId, turn1.Id);
        session.AddTurn(turn1);
        turn1.AddRun(run1);
        context.Append(ChatMessage.User(turn1.UserInput));

        var unk1 = new ToolCallRecord
        {
            CallId = "c_u1", InvocationId = "inv-1", ToolName = "write_file",
            Capability = "filesystem.write", SideEffects = true, Summary = "write a.txt",
            State = ToolCallExecutionState.UnknownResult
        };

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            run1.RecordExecutionIntent([unk1]);
            session.PendingInspectionReason = "unknown 1";
            await writer.CommitExecutionIntentAsync(session, context, CancellationToken.None);

            // 1. 显式确认旧风险
            session.PendingInspectionReason   = null;
            session.InspectionAcknowledgedUtc = DateTimeOffset.UtcNow;
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        var legAck = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgtAck = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legAck, tgtAck).AssertAllMustBeEquivalentPassed();
        var sqlAck = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legAck, sqlAck).AssertAllMustBeEquivalentPassed();
        Assert.That(legAck.NeedsInspection, Is.False);
        Assert.That(tgtAck.NeedsInspection, Is.False);

        // 2. 后续非意图提交显式设置 InspectionAcknowledgedUtc=null 且携带新的 PendingInspectionReason：
        // 旧确认不得吞掉新阻断，双端均必须重新阻断！
        using (var reopened = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, CancellationToken.None))
        {
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, ws.Root, ModelIdentity,
                                                 SystemPrompt, DefaultContextOptions());
            restored.Session.InspectionAcknowledgedUtc = null;
            restored.Session.PendingInspectionReason   = "new non-intent inspection block after prior ack";
            await reopened.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
        }

        var legReblocked = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        var tgtReblocked = await new TargetContractMappingParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legReblocked, tgtReblocked).AssertAllMustBeEquivalentPassed();
        var sqlReblocked = await new SqliteContractStorageParticipant().ObserveAsync(
            dir.Root, sessionId, ws.Root, ModelIdentity, SystemPrompt, DefaultContextOptions());
        DualBackendEquivalenceComparator.Compare(legReblocked, sqlReblocked).AssertAllMustBeEquivalentPassed();
        Assert.That(legReblocked.NeedsInspection, Is.True);
        Assert.That(tgtReblocked.NeedsInspection, Is.True);
    }
}
