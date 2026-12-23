using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         验证旧 JSONL 累计 Run 快照到增量事实的去重转换、非法回退/乱序拒绝、O2 身份缺失全系列规则，
///         以及真实旧 JSONL 后端与 R1-A 新契约在 O2-4 高风险场景下的明确差异锚点。
///     </para>
///     <para>
///         Verifies legacy JSONL cumulative Run snapshot-to-incremental deduplication, illegal downgrade/reorder
///         rejection, the full O2 missing-identity matrix, and explicit anchors contrasting current JSONL behavior
///         with the R1-A target contract on O2-4.
///     </para>
/// </summary>
public sealed class LegacyJsonlConversionTests
{
    private const string Model        = "contract-anchor-model";
    private const string SystemPrompt = "You are a contract test harness.";

    private static PersistedToolCallRecord CallRecord(
        string? invocationId, string callId, string toolName, string? capability, bool sideEffects, string state,
        string? notStartedReason = null) => new()
    {
        InvocationId     = invocationId,
        CallId           = callId,
        ToolName         = toolName,
        Capability       = capability,
        SideEffects      = sideEffects,
        Summary          = $"{toolName}({callId})",
        State            = state,
        NotStartedReason = notStartedReason
    };

    private static PersistedRun RunSnapshot(string runId, IReadOnlyList<PersistedToolCallRecord> calls, string? status = null) =>
        new()
        {
            Id                     = runId,
            ModelSelectionRevision = 1,
            StartedUtc             = DateTimeOffset.UtcNow,
            Status                 = status,
            ToolCalls              = calls
        };

    [Test]
    public void CumulativeRunSnapshots_EmitLinearIncrementalFacts_WithoutQuadraticInflation()
    {
        var converter             = new LegacyRunSnapshotConverter();
        var accumulated           = new List<PersistedToolCallRecord>();
        var totalEmittedToolFacts = 0;
        const int callCount       = 25;

        for (var i = 1; i <= callCount; i++)
        {
            accumulated.Add(CallRecord($"call-{i:D8}", $"raw_{i}", "read_file", "filesystem.read", false,
                                       nameof(ToolCallExecutionState.ConfirmedResult)));
            var facts = converter.ConvertRunSnapshot("turn-1", RunSnapshot("run-1", accumulated.ToArray()), i + 1);
            totalEmittedToolFacts += facts.Count(f => f.FactKind.StartsWith("tool.", StringComparison.Ordinal));
        }

        var duplicateFacts = converter.ConvertRunSnapshot("turn-1", RunSnapshot("run-1", accumulated.ToArray()), 99);
        Assert.That(duplicateFacts, Is.Empty);
        Assert.That(totalEmittedToolFacts, Is.EqualTo(callCount));
    }

    [Test]
    public void CumulativeRunSnapshots_RejectDowngradeRenameOmissionAndOrderChange()
    {
        var c1Intent = CallRecord("call-00000001", "raw_1", "apply_patch", "filesystem.write", true,
                                  nameof(ToolCallExecutionState.UnknownResult));
        var c1Confirmed = c1Intent with { State = nameof(ToolCallExecutionState.ConfirmedResult) };
        var c2 = CallRecord("call-00000002", "raw_2", "read_file", "filesystem.read", false,
                            nameof(ToolCallExecutionState.ConfirmedResult));

        // 1. 终态回退（ConfirmedResult -> UnknownResult）→ 拒绝。
        var convDowngrade = new LegacyRunSnapshotConverter();
        convDowngrade.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        convDowngrade.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Confirmed]), 3);
        var exDowngrade = Assert.Throws<ContractViolationException>(() =>
            convDowngrade.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent]), 4));
        Assert.That(exDowngrade!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));

        // 2. 身份字段篡改（改名）→ 拒绝。
        var convRename = new LegacyRunSnapshotConverter();
        convRename.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        var exRename = Assert.Throws<ContractViolationException>(() =>
            convRename.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent with { ToolName = "write_file" }]), 3));
        Assert.That(exRename!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));

        // 3. 遗漏已完成调用 → 拒绝。
        var convOmit = new LegacyRunSnapshotConverter();
        convOmit.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        convOmit.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Confirmed, c2]), 3);
        var exOmit = Assert.Throws<ContractViolationException>(() =>
            convOmit.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Confirmed]), 4));
        Assert.That(exOmit!.Kind, Is.EqualTo(ContractErrorKind.OmittedCompletedInvocation));

        // 4. 既有声明顺序被重排 → 拒绝。
        var convOrder = new LegacyRunSnapshotConverter();
        convOrder.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Intent]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        convOrder.ConvertRunSnapshot("t1", RunSnapshot("r1", [c1Confirmed, c2]), 3);
        var exOrder = Assert.Throws<ContractViolationException>(() =>
            convOrder.ConvertRunSnapshot("t1", RunSnapshot("r1", [c2, c1Confirmed]), 4));
        Assert.That(exOrder!.Kind, Is.EqualTo(ContractErrorKind.ToolOrderChanged));
    }

    [Test]
    public void LegacyO2Matrix_CoversUniqueDuplicateRedactedOneSidedMismatchAndCrossRunReuse()
    {
        // O2-1：双侧缺失 InvocationId、同 Run 内 CallId 唯一（只读）→ 兼容关联且保留 InvocationId = null（不伪造随机 ID）。
        var conv1 = new LegacyRunSnapshotConverter();
        conv1.ConvertRunSnapshot("t1", RunSnapshot("r1", [
            CallRecord(null, "call_a", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 2);
        var res1 = conv1.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h1", SessionId = "s1", TurnId = "t1", RunId = "r1", Kind = SessionHistoryKind.Tool,
            CallId = "call_a", InvocationId = null, ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 3);
        Assert.That(res1.ResolvedInvocationId, Is.Null);
        Assert.That(res1.UsedOneSidedFallback, Is.False);
        Assert.That(res1.CompatibilityWarning, Is.Null);

        // O2-2：双侧缺失 InvocationId、同 Run 内 CallId 重复 → 拒绝。
        var conv2 = new LegacyRunSnapshotConverter();
        var ex2 = Assert.Throws<ContractViolationException>(() =>
            conv2.ConvertRunSnapshot("t1", RunSnapshot("r1", [
                CallRecord(null, "dup_call", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult)),
                CallRecord(null, "dup_call", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
            ]), 2));
        Assert.That(ex2!.Kind, Is.EqualTo(ContractErrorKind.DuplicateInvocation));

        // O2-3：缺失 InvocationId 且 CallId 为 [REDACTED] → 拒绝。
        var conv3 = new LegacyRunSnapshotConverter();
        var ex3 = Assert.Throws<ContractViolationException>(() =>
            conv3.ConvertRunSnapshot("t1", RunSnapshot("r1", [
                CallRecord(null, "[REDACTED]", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
            ]), 2));
        Assert.That(ex3!.Kind, Is.EqualTo(ContractErrorKind.AmbiguousLegacyCorrelation));

        // O2-4b（冻结决策）：仅只读调用允许单侧缺失 InvocationId 在唯一 CallId + 全属性复核后关联，保留原始 ID 并记录兼容告警。
        var conv4b = new LegacyRunSnapshotConverter();
        conv4b.ConvertRunSnapshot("t1", RunSnapshot("r1", [
            CallRecord(null, "call_unique", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 2);
        var res4b = conv4b.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "h4b", SessionId = "s1", TurnId = "t1", RunId = "r1", Kind = SessionHistoryKind.Tool,
            CallId = "call_unique", InvocationId = "call-00000001", ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 3);
        Assert.That(res4b.ResolvedInvocationId, Is.EqualTo("call-00000001"));
        Assert.That(res4b.UsedOneSidedFallback, Is.True);
        Assert.That(res4b.CompatibilityWarning, Does.Contain("one-sided InvocationId fallback"));

        // O2-4 副作用不放宽：即使存在意图，副作用调用单侧缺失 InvocationId 仍严格拒绝。
        var conv4Se = new LegacyRunSnapshotConverter();
        conv4Se.ConvertRunSnapshot("t1", RunSnapshot("r1", [
            CallRecord("inv-se-1", "call_se", "apply_patch", "filesystem.write", true, nameof(ToolCallExecutionState.UnknownResult))
        ]), 2, LegacyIntentSignal.ExplicitBatchIntent);
        var ex4Se = Assert.Throws<ContractViolationException>(() =>
            conv4Se.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h4se", SessionId = "s1", TurnId = "t1", RunId = "r1", Kind = SessionHistoryKind.Tool,
                CallId = "call_se", InvocationId = null, ToolName = "apply_patch", Capability = "filesystem.write",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 3));
        Assert.That(ex4Se!.Kind, Is.EqualTo(ContractErrorKind.AmbiguousLegacyCorrelation));

        // O2-5：两侧均有 InvocationId 但不一致 → 拒绝。
        var conv5 = new LegacyRunSnapshotConverter();
        conv5.ConvertRunSnapshot("t1", RunSnapshot("r1", [
            CallRecord("inv-1", "call_x", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 2);
        var ex5 = Assert.Throws<ContractViolationException>(() =>
            conv5.ConvertToolHistoryItem(new SessionHistoryItem
            {
                Id = "h5", SessionId = "s1", TurnId = "t1", RunId = "r1", Kind = SessionHistoryKind.Tool,
                CallId = "call_x", InvocationId = "inv-999", ToolName = "read_file", Capability = "filesystem.read",
                State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
            }, 3));
        Assert.That(ex5!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));

        // O2-7：不同 Run 复用相同 CallId → 合法，严格隔离在各自 Run 内。
        var conv7 = new LegacyRunSnapshotConverter();
        conv7.ConvertRunSnapshot("t1", RunSnapshot("r1", [
            CallRecord("inv-1", "shared_call", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 2);
        conv7.ConvertRunSnapshot("t1", RunSnapshot("r2", [
            CallRecord("inv-1", "shared_call", "read_file", "filesystem.read", false, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 3);
        var r1Hist = conv7.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "hr1", SessionId = "s1", TurnId = "t1", RunId = "r1", Kind = SessionHistoryKind.Tool,
            CallId = "shared_call", InvocationId = "inv-1", ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 4);
        var r2Hist = conv7.ConvertToolHistoryItem(new SessionHistoryItem
        {
            Id = "hr2", SessionId = "s1", TurnId = "t1", RunId = "r2", Kind = SessionHistoryKind.Tool,
            CallId = "shared_call", InvocationId = "inv-1", ToolName = "read_file", Capability = "filesystem.read",
            State = nameof(ToolCallExecutionState.ConfirmedResult), Succeeded = true
        }, 5);
        Assert.That(r1Hist.EmittedFact.RunId, Is.EqualTo("r1"));
        Assert.That(r2Hist.EmittedFact.RunId, Is.EqualTo("r2"));
    }

    [Test]
    public async Task O2_4_OneSidedMissingInvocationId_WithCapabilityMismatch_DocumentsLegacyGapAndEnforcesNewContractRejection()
    {
        using var dir = new TestTempDir();
        var identity  = new SessionModelIdentity(Model, "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var sessionId = Guid.NewGuid().ToString("N");
        var session   = new ChatSession(sessionId, dir.Root, identity);
        var context   = new ConversationContext(new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 });
        context.Append(ChatMessage.System(SystemPrompt));
        var turn = new SessionTurn("turn-1", "o2-4 gap");
        var run  = new SessionRun("run-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);

        var runCall = new ToolCallRecord
        {
            CallId       = "call_gap",
            InvocationId = "inv-1",
            ToolName     = "read_file",
            Capability   = "filesystem.read",
            SideEffects  = false,
            Summary      = "read a.txt",
            State        = ToolCallExecutionState.ConfirmedResult
        };
        var conflictingHistory = new SessionHistoryItem
        {
            Id           = string.Empty,
            SessionId    = sessionId,
            TurnId       = turn.Id,
            RunId        = run.Id,
            Kind         = SessionHistoryKind.Tool,
            CallId       = "call_gap",
            InvocationId = null,
            ToolName     = "write_file",
            Capability   = "filesystem.write",
            State        = nameof(ToolCallExecutionState.ConfirmedResult),
            Succeeded    = true
        };

        // 1. 真实旧 JSONL 后端锚点：SessionStoreReader.ApplyHistory 跳过身份与意图复核，实际放行。
        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            var perm = new SessionLogRecord(string.Empty, "permission-selection",
                JsonSerializer.SerializeToElement(new SessionPermissionSelectionV2
                {
                    Revision = 1, ApprovalMode = SessionApprovalMode.HumanApproval
                }, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2));
            await writer.CommitControlAsync(session, context, [perm], CancellationToken.None);
            run.RecordExecutionIntent([runCall]);
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(conflictingHistory, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        var legacyRead = await SessionStoreReader.ReadAsync(dir.Root, sessionId, CancellationToken.None);
        Assert.That(legacyRead, Is.Not.Null, "Legacy JSONL reader currently allows one-sided O2-4 bypass.");
        Assert.That(legacyRead!.Turns.Single().Runs.Single().ToolCalls!.Single().InvocationId, Is.EqualTo("inv-1"));

        // 2. R1-A 新契约目标行为：严禁跳过身份/能力/意图校验，明确拒绝冲突！
        var converter = new LegacyRunSnapshotConverter();
        converter.ConvertRunSnapshot(turn.Id, RunSnapshot(run.Id, [
            CallRecord(runCall.InvocationId, runCall.CallId, runCall.ToolName, runCall.Capability,
                       runCall.SideEffects, nameof(ToolCallExecutionState.ConfirmedResult))
        ]), 2);

        var contractEx = Assert.Throws<ContractViolationException>(() =>
            converter.ConvertToolHistoryItem(conflictingHistory, 3));
        Assert.That(contractEx!.Kind, Is.EqualTo(ContractErrorKind.ConflictingToolIdentity));
    }
}
