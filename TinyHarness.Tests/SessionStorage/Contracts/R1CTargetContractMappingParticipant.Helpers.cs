using System.Text.Json;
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
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>单次可观测模型请求与旧 model_usage 审计的独立对账项。</para>
///     <para>Reconciled model request usage record distinguishing reliable 1-to-1 correlation from uncertain/anomalous entries.</para>
/// </summary>
public sealed record ReconciledModelUsageEntry(
    string  RunId,
    long    SourceSequence,
    int?    RequestNumber,
    bool    IsSummaryRequest,
    string? Outcome,
    int?    RawInputTokens,
    int?    RawCachedInputTokens,
    int?    RawOutputTokens,
    int?    RawReasoningTokens,
    bool    MergedWithModelUsageAudit,
    bool    IsUncertainCorrelation,
    bool    IsPartialStats,
    bool    HasRawAnomaly,
    string? AnomalyNote);

/// <summary>
///     <para>独立用量对账结果：仅双向唯一且具备非空证据时合并，禁止多对一/一对多/空值/跨批猜配。</para>
///     <para>Independent usage reconciliation requiring bijective 1-to-1 non-null evidence, forbidding many-to-one, one-to-many, null, or cross-batch guessing.</para>
/// </summary>
public sealed record UsageReconciliationResult(
    IReadOnlyList<ReconciledModelUsageEntry> Entries,
    long                                     EffectiveInputTokens,
    long                                     EffectiveOutputTokens,
    int                                      UncertainCount,
    int                                      PartialCount,
    int                                      RawAnomalyCount);

/// <summary>
///     <para>目标契约独立映射结果：复用冻结状态机、快照转换器、时间线窗口与正文存储，保留全部增量事实与用量对账。</para>
///     <para>Independent target-contract mapping result reusing frozen state machine, snapshot converter, timeline window, and content store.</para>
/// </summary>
internal sealed record TargetContractMappedResult(
    ParticipantObservationSnapshot                                  Snapshot,
    LegacyRunSnapshotConverter                                      SnapshotConverter,
    IReadOnlyList<LegacyRunSnapshotConverter.LegacyIncrementalFact> EmittedIncrementalFacts,
    IReadOnlyDictionary<LegacyToolKey, MigratedToolFactProjection>  MigratedToolFacts,
    long                                                            AcknowledgedThroughCommitPosition,
    TimelineWindowContractStore                                     TimelineStore,
    ContentBlobContractStore                                        ContentStore,
    IReadOnlyDictionary<string, TargetKindDisposition>              ObservedKindDispositions,
    IReadOnlyList<SessionLogCheckpoint>                             CompactionCheckpointHistory,
    IReadOnlyList<AuditRecord>                                      Audits,
    IReadOnlyList<PermissionGrantEventRecord>                       PermissionGrantEvents,
    IReadOnlyList<SessionImageInputFact>                            ImageInputs,
    UsageReconciliationResult                                       UsageReconciliation);

internal sealed partial class TargetContractMappingParticipant
{
    internal static ToolOutcomeState ParseOutcomeState(string state) => state switch
    {
        nameof(ToolCallExecutionState.ConfirmedResult) => ToolOutcomeState.ConfirmedResult,
        nameof(ToolCallExecutionState.KnownNotStarted) => ToolOutcomeState.KnownNotStarted,
        nameof(ToolCallExecutionState.UnknownResult)   => ToolOutcomeState.UnknownResult,
        _ => throw new ContractViolationException(ContractErrorKind.IllegalStateTransition,
                                                  $"Unrecognized tool outcome state '{state}'.")
    };

    internal static void ValidateCheckpointAgainstMessages(
        SessionLogCheckpoint cp, List<PersistedMessage> messages,
        List<ProjectInstructionRecord> projectInstructions, ContextOptions? options)
    {
        var chatMsgs = messages.Select(ToChatMessage).ToArray();
        var ctx = new ConversationContext(options);
        try
        {
            ctx.Restore(chatMsgs, cp.State!, true, cp.FoldStartMessageIndex, cp.FoldEndMessageIndex, cp.ModelSelectionRevision);
            if (projectInstructions.Count > 0)
                ctx.RestoreProjectInstructions(projectInstructions);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Compaction checkpoint validation failed: {ex.Message}", ex);
        }
    }

    internal static ChatMessage ToChatMessage(PersistedMessage m) => new()
    {
        Role       = Enum.Parse<ChatRole>(m.Role),
        Content    = m.Content ?? string.Empty,
        ImageInput = m.ImageInput,
        TextItems  = m.TextItems?.ToArray(),
        ToolCallId = m.ToolCallId,
        Name       = m.Name,
        ToolCalls  = m.ToolCalls?.Select(tc => new ChatToolCall(tc.Id, tc.Name, tc.Arguments)).ToArray(),
        Reasoning  = m.Reasoning?.Select(r => new ReasoningContent(r.Text, r.ProtectedData, r.ItemId)).ToArray()
    };

    /// <summary>
    ///     <para>
    ///         独立对账旧 <c>model.request</c> 与 <c>model_usage</c> 审计记录：仅当同批次同 Run 内具备非空 token 证据
    ///         且满足严格 1 对 1 双向唯一匹配时才合并去重；多对一、一对多、全 null、同 Run 跨批均不猜配并标为不确定。
    ///     </para>
    ///     <para>
    ///         Independently reconciles legacy <c>model.request</c> and <c>model_usage</c> audits: merges only under
    ///         strict bijective 1-to-1 same-batch/same-run non-null token evidence; many-to-one, one-to-many, all-null,
    ///         and cross-batch records are never guessed and are flagged uncertain.
    ///     </para>
    /// </summary>
    public static UsageReconciliationResult ReconcileUsageAudits(
        IReadOnlyList<(long Sequence, int RecordIndex, AuditRecord Record)> audits)
    {
        // 按来源坐标 (Sequence, RecordIndex) 去重：同一来源完全一致幂等去重，同一来源内容冲突直接拒绝；
        // 不同来源坐标即使 token 计数相同也独立保留。
        var seenSources = new Dictionary<(long Sequence, int RecordIndex), AuditRecord>();
        var deduped = new List<(long Sequence, int RecordIndex, AuditRecord Record)>(audits.Count);
        foreach (var item in audits)
        {
            var coord = (item.Sequence, item.RecordIndex);
            if (seenSources.TryGetValue(coord, out var prior))
            {
                if (Equals(prior, item.Record)) continue;
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Conflicting audit payload at identical source coordinate ({item.Sequence}, {item.RecordIndex}).");
            }
            seenSources.Add(coord, item.Record);
            deduped.Add(item);
        }

        var modelRequests = deduped.Where(a => a.Record.Kind == "model.request" && a.Record.ModelRequest is not null).ToList();
        var modelUsages   = deduped.Where(a => a.Record.Kind == "model_usage").ToList();

        // 按 (Sequence, RunId, InputTokens, OutputTokens) 统计双方频次，强制双向唯一（1 对 1）且至少一个 token 非空。
        var reqGroupCounts = new Dictionary<(long Seq, string RunId, int? In, int? Out), int>();
        foreach (var r in modelRequests)
        {
            var p = r.Record.ModelRequest!;
            var key = (r.Sequence, r.Record.RunId, p.InputTokens, p.OutputTokens);
            reqGroupCounts[key] = reqGroupCounts.GetValueOrDefault(key) + 1;
        }

        var usageGroupCounts = new Dictionary<(long Seq, string RunId, int? In, int? Out), int>();
        foreach (var u in modelUsages)
        {
            var key = (u.Sequence, u.Record.RunId, u.Record.InputTokens, u.Record.OutputTokens);
            usageGroupCounts[key] = usageGroupCounts.GetValueOrDefault(key) + 1;
        }

        var matchedUsageIndexes = new HashSet<int>();
        var entries = new List<ReconciledModelUsageEntry>();

        foreach (var req in modelRequests)
        {
            var p = req.Record.ModelRequest!;
            var key = (req.Sequence, req.Record.RunId, p.InputTokens, p.OutputTokens);
            var hasNonNullEvidence = p.InputTokens is not null || p.OutputTokens is not null;
            var merged = false;

            if (hasNonNullEvidence &&
                reqGroupCounts.GetValueOrDefault(key) == 1 &&
                usageGroupCounts.GetValueOrDefault(key) == 1)
            {
                for (var u = 0; u < modelUsages.Count; u++)
                {
                    if (matchedUsageIndexes.Contains(u)) continue;
                    var usage = modelUsages[u];
                    if (usage.Sequence == req.Sequence &&
                        usage.Record.RunId == req.Record.RunId &&
                        usage.Record.InputTokens == p.InputTokens &&
                        usage.Record.OutputTokens == p.OutputTokens)
                    {
                        matchedUsageIndexes.Add(u);
                        merged = true;
                        break;
                    }
                }
            }

            var isPartial = !string.Equals(p.Outcome, "completed", StringComparison.OrdinalIgnoreCase) &&
                            (p.InputTokens is not null || p.OutputTokens is not null || p.PartialText);
            var hasAnomaly = p.OutputTokens is not null && p.ReasoningTokens is not null &&
                             p.ReasoningTokens.Value > p.OutputTokens.Value;
            var anomalyNote = hasAnomaly
                ? $"Raw reasoning tokens ({p.ReasoningTokens}) exceed output tokens ({p.OutputTokens}); preserved verbatim without clamping."
                : null;

            entries.Add(new ReconciledModelUsageEntry(
                req.Record.RunId, req.Sequence, p.RequestNumber, p.SummaryRequest, p.Outcome,
                p.InputTokens, p.CachedInputTokens, p.OutputTokens, p.ReasoningTokens,
                merged, IsUncertainCorrelation : false, isPartial, hasAnomaly, anomalyNote));
        }

        for (var u = 0; u < modelUsages.Count; u++)
        {
            if (matchedUsageIndexes.Contains(u)) continue;
            var usage = modelUsages[u];
            var key = (usage.Sequence, usage.Record.RunId, usage.Record.InputTokens, usage.Record.OutputTokens);
            var hasNonNullEvidence = usage.Record.InputTokens is not null || usage.Record.OutputTokens is not null;
            var sameRunHasRequest = modelRequests.Any(r => r.Record.RunId == usage.Record.RunId);
            var duplicateStandaloneUsage = usageGroupCounts.GetValueOrDefault(key) > 1;
            var isUncertain = !hasNonNullEvidence || sameRunHasRequest || duplicateStandaloneUsage;

            entries.Add(new ReconciledModelUsageEntry(
                usage.Record.RunId, usage.Sequence, RequestNumber : null, IsSummaryRequest : false,
                usage.Record.FinishReason, usage.Record.InputTokens, RawCachedInputTokens : null,
                usage.Record.OutputTokens, RawReasoningTokens : null,
                MergedWithModelUsageAudit : false,
                IsUncertainCorrelation    : isUncertain,
                IsPartialStats            : false,
                HasRawAnomaly             : false,
                AnomalyNote               : isUncertain
                    ? "Uncertain correlation: lacks bijective 1-to-1 same-batch non-null match; excluded from effective totals to prevent false merge or double-billing."
                    : null));
        }

        long effectiveIn = 0;
        long effectiveOut = 0;
        foreach (var e in entries)
        {
            if (e.IsUncertainCorrelation) continue;
            if (e.RawInputTokens is > 0) effectiveIn += e.RawInputTokens.Value;
            if (e.RawOutputTokens is > 0) effectiveOut += e.RawOutputTokens.Value;
        }

        return new UsageReconciliationResult(
            entries, effectiveIn, effectiveOut,
            entries.Count(e => e.IsUncertainCorrelation),
            entries.Count(e => e.IsPartialStats),
            entries.Count(e => e.HasRawAnomaly));
    }
}
