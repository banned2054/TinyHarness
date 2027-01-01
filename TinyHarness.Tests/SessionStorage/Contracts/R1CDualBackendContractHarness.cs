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
///     <para>R1-C 双后端对照的逐字段语义归类；禁止全局豁免、自动接受差异或同源自证。</para>
///     <para>Per-field semantic classification for R1-C dual-backend parity; forbids global exemptions, auto-accepted diffs, or same-source self-proof.</para>
/// </summary>
public enum EquivalenceClassification
{
    MustBeEquivalent,
    DeterministicDerived,
    LegacyLimitation,
    TargetAddition,
    ExplicitlyRejected,
    CannotReliablyInfer
}

/// <summary>
///     <para>R1-A 冻结的旧记录在目标契约中的处理方式。</para>
///     <para>Target-contract disposition for a legacy JSONL record kind frozen in R1-A.</para>
/// </summary>
public enum TargetKindDisposition
{
    DirectMigration,
    Derived,
    RetainedOnly,
    ValidatedIgnored,
    Rejected
}

/// <summary>
///     <para>单个字段或行为项的双后端比较结果。</para>
///     <para>Dual-backend comparison outcome for a single field or behavioral item.</para>
/// </summary>
public sealed record FieldComparisonOutcome(
    string                    FieldPath,
    EquivalenceClassification Classification,
    bool                      Matched,
    string?                   LegacyValue,
    string?                   TargetValue,
    string?                   Note = null);

/// <summary>
///     <para>双后端逐字段对照报告，提供严格断言入口并支持变异反例验证。</para>
///     <para>Field-by-field dual-backend comparison report providing strict assertion and mutation counterexample verification.</para>
/// </summary>
public sealed record DualBackendComparisonReport(IReadOnlyList<FieldComparisonOutcome> Outcomes)
{
    public IReadOnlyList<FieldComparisonOutcome> UnexpectedMismatches =>
        Outcomes.Where(o => o.Classification == EquivalenceClassification.MustBeEquivalent && !o.Matched).ToArray();

    public void AssertAllMustBeEquivalentPassed()
    {
        var mismatches = UnexpectedMismatches;
        if (mismatches.Count == 0) return;

        var details = string.Join(
            Environment.NewLine,
            mismatches.Select(m => $"  - {m.FieldPath}: legacy='{m.LegacyValue ?? "(null)"}' vs target='{m.TargetValue ?? "(null)"}' ({m.Note})"));
        throw new AssertionException(
            $"Dual-backend equivalence failed on {mismatches.Count} field(s):{Environment.NewLine}{details}");
    }
}

/// <summary>
///     <para>直接从磁盘原始 JSONL 文件解析的顺序批次，与生产 Reader/Catalog 输出严格分离。</para>
///     <para>Raw ordered JSONL batch parsed directly from disk, strictly separated from production Reader/Catalog output.</para>
/// </summary>
public sealed record RawOrderedJournalBatch(
    long                            Sequence,
    string                          BatchId,
    string                          SessionId,
    DateTimeOffset                  WrittenUtc,
    IReadOnlyList<SessionLogRecord> Records);

/// <summary>
///     <para>原始顺序 JSONL 来源加载结果，区分完整有效前缀、末尾半行截断与中段损坏。</para>
///     <para>Loaded raw ordered JSONL source, distinguishing reliable prefix, trailing partial line, and mid-log corruption.</para>
/// </summary>
public sealed record RawJournalSource(
    string                                Path,
    string                                ExpectedSessionId,
    IReadOnlyList<RawOrderedJournalBatch> Batches,
    bool                                  HasTrailingPartialLine,
    string?                               TrailingPartialLineText);

/// <summary>
///     <para>独立原始日志加载器：参照生产 Scanner 校验格式、会话身份、批次 ID、记录 ID 与尾部半行，不调用生产 Reader/Catalog。</para>
///     <para>Independent raw journal loader validating format, session identity, batch/record IDs, and partial tails without calling production Reader/Catalog.</para>
/// </summary>
public static class RawJournalSourceLoader
{
    public static RawJournalSource LoadFromFile(string journalPath, string? expectedSessionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalPath);
        if (!File.Exists(journalPath))
            throw new StorageContractException(StorageErrorCategory.IoFailure, $"Journal file '{journalPath}' does not exist.");

        var fileName = System.IO.Path.GetFileName(journalPath);
        if (expectedSessionId is null)
        {
            if (!fileName.EndsWith(SessionLogFormat.LogFileSuffix, StringComparison.OrdinalIgnoreCase))
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Journal file '{fileName}' does not end with '{SessionLogFormat.LogFileSuffix}'.");
            expectedSessionId = fileName[..^SessionLogFormat.LogFileSuffix.Length].ToLowerInvariant();
        }
        else
        {
            expectedSessionId = expectedSessionId.ToLowerInvariant();
        }

        if (!AttachmentPathGuard.IsValidHex32(expectedSessionId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Expected session ID '{expectedSessionId}' is not 32 lowercase hex characters.");

        var rawText = File.ReadAllText(journalPath);
        var endsWithNewline = rawText.EndsWith('\n');
        var lines = rawText.Split('\n');
        var batches = new List<RawOrderedJournalBatch>();
        var seenBatchIds = new HashSet<string>(StringComparer.Ordinal);
        var hasTrailingPartial = false;
        string? trailingPartial = null;

        var effectiveCount = endsWithNewline && lines.Length > 0 && lines[^1].Length == 0
            ? lines.Length - 1
            : lines.Length;

        for (var i = 0; i < effectiveCount; i++)
        {
            var line = lines[i].TrimEnd('\r');
            var isLastLineWithoutNewline = i == effectiveCount - 1 && !endsWithNewline;
            if (line.Length == 0)
            {
                if (isLastLineWithoutNewline) break;
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Blank line in middle of journal at line {i + 1}.");
            }

            try
            {
                var batch = JsonSerializer.Deserialize(line, SessionLogJsonContext.Default.SessionLogBatch);
                if (batch is null)
                {
                    if (isLastLineWithoutNewline)
                    {
                        hasTrailingPartial = true;
                        trailingPartial = line;
                        break;
                    }
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"Mid-log null batch at line {i + 1}.");
                }

                if (isLastLineWithoutNewline)
                {
                    // 无换行尾行一律按不完整尾行处理（与生产 SessionLogScanner 一致，无 \n 不视作已提交批次）。
                    hasTrailingPartial = true;
                    trailingPartial = line;
                    break;
                }

                ValidateBatchEnvelope(batch, expectedSessionId, batches.Count + 1, seenBatchIds, i + 1);
                batches.Add(new RawOrderedJournalBatch(batch.Sequence, batch.BatchId, batch.SessionId,
                                                       batch.WrittenUtc, batch.Records));
            }
            catch (JsonException ex)
            {
                if (isLastLineWithoutNewline)
                {
                    hasTrailingPartial = true;
                    trailingPartial = line;
                    break;
                }
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Corrupted mid-log JSON at line {i + 1}: {ex.Message}", ex);
            }
        }

        return new RawJournalSource(journalPath, expectedSessionId, batches, hasTrailingPartial, trailingPartial);
    }

    internal static void ValidateBatchEnvelope(
        SessionLogBatch batch, string expectedSessionId, long expectedSequence, HashSet<string> seenBatchIds, int lineNumber)
    {
        if (batch.Format != SessionLogFormat.FormatName)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               $"Unsupported log format '{batch.Format}' at line {lineNumber}.");
        if (!string.Equals(batch.SessionId, expectedSessionId, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Batch sessionId '{batch.SessionId}' does not match expected session '{expectedSessionId}' at line {lineNumber}.");
        if (batch.Sequence != expectedSequence)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Non-contiguous batch sequence {batch.Sequence} (expected {expectedSequence}) at line {lineNumber}.");
        var expectedBatchId = $"{expectedSessionId}:{expectedSequence:D20}";
        if (!string.Equals(batch.BatchId, expectedBatchId, StringComparison.Ordinal) || !seenBatchIds.Add(batch.BatchId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Invalid or duplicate batchId '{batch.BatchId}' (expected '{expectedBatchId}') at line {lineNumber}.");
        if (batch.Records is null || batch.Records.Count == 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Empty batch records at sequence {expectedSequence}.");

        for (var recIdx = 0; recIdx < batch.Records.Count; recIdx++)
        {
            var rec = batch.Records[recIdx];
            var expectedRecId = $"{expectedSessionId}:{expectedSequence:D20}:{recIdx:D4}";
            if (!string.Equals(rec.Id, expectedRecId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Invalid record id '{rec.Id}' (expected '{expectedRecId}') at sequence {expectedSequence}, index {recIdx}.");
        }
    }
}

/// <summary>
///     <para>旧 JSONL 后端的真实生产观察结果，明确分离严格续聊路径与历史浏览路径。</para>
///     <para>Actual production observation from the legacy JSONL backend, cleanly separating strict resume from history browsing.</para>
/// </summary>
internal sealed record LegacyJsonlObservation(
    PersistedSession?                  ReadSnapshot,
    SessionRestoration?                StrictResume,
    Exception?                         StrictResumeError,
    IReadOnlyList<SessionHistoryItem>? ForwardPagedHistory,
    string?                            ForwardPagingWarning,
    IReadOnlyList<SessionHistoryItem>? CatalogTailItems,
    SessionCatalogMetadata?            CatalogMetadata,
    int?                               CatalogEntryCount,
    string?                            CatalogWarning,
    string?                            CatalogTruncationNotice,
    Exception?                         HistoryBrowseError);

/// <summary>
///     <para>
///         后端无关的契约参与者抽象：同一组逻辑场景输入可同时驱动旧 JSONL 参考参与者、目标契约映射参与者，
///         以及未来 R2 的 SQLite 参与者。
///     </para>
///     <para>
///         Backend-independent contract participant abstraction: one logical scenario drives the legacy JSONL
///         reference participant, target contract mapping participant, and future R2 SQLite participant.
///     </para>
/// </summary>
internal interface IContractStorageParticipant
{
    string ParticipantName { get; }

    Task<ParticipantObservationSnapshot> ObserveAsync(
        string               storeDirectory,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions,
        CancellationToken    cancellationToken = default);
}

/// <summary>
///     <para>
///         强类型命名空间隔离的旧工具调用键：严格区分真实 <c>InvocationId</c> 与缺失 <c>InvocationId</c> 的
///         <c>CallId</c> 回退，绝不将两类键混入同一字符串空间导致碰撞。
///     </para>
///     <para>
///         Strongly-typed namespaced legacy tool key separating real <c>InvocationId</c> from missing-<c>InvocationId</c>
///         <c>CallId</c> fallback so the two namespaces can never collide.
///     </para>
/// </summary>
public readonly record struct LegacyToolKey(string RunId, bool HasInvocationId, string KeyValue)
    : IComparable<LegacyToolKey>
{
    public static LegacyToolKey From(string runId, string? invocationId, string callId) =>
        invocationId is not null
            ? new LegacyToolKey(runId, true, invocationId)
            : new LegacyToolKey(runId, false, callId);

    public int CompareTo(LegacyToolKey other)
    {
        var c = string.Compare(RunId, other.RunId, StringComparison.Ordinal);
        if (c != 0) return c;
        c = HasInvocationId.CompareTo(other.HasInvocationId);
        return c != 0 ? c : string.Compare(KeyValue, other.KeyValue, StringComparison.Ordinal);
    }

    public override string ToString() =>
        HasInvocationId ? $"{RunId}/inv:{KeyValue}" : $"{RunId}/legacy-call:{KeyValue}";
}

/// <summary>
///     <para>
///         诚实的旧记录迁移工具事实投影：保留来源可空值与未知状态，严禁为满足状态机伪造授权、准备、结果或缺失的 InvocationId。
///     </para>
///     <para>
///         Honest migrated legacy tool-fact projection preserving nullable/unknown source fields without ever
///         fabricating authorization, preparation, result, execution intent, or missing InvocationId.
///     </para>
/// </summary>
public sealed record MigratedToolFactProjection(
    LegacyToolKey               Key,
    string                      TurnId,
    string?                     InvocationId,
    string                      CallId,
    string                      ToolName,
    string?                     Capability,
    bool                        SideEffects,
    ToolOutcomeState            OutcomeState,
    bool?                       BusinessSucceeded,
    string?                     ResultContent,
    string?                     Stdout,
    string?                     Stderr,
    IReadOnlyList<PatchChange>? PatchChanges,
    string?                     Approval,
    string?                     NotStartedReason,
    string?                     PreparationError,
    bool                        HasDurableIntent,
    long?                       LastUnknownCommitPosition,
    bool                        RequiresInspection);

/// <summary>
///     <para>统一参与者观察快照（携带完整结构化字段与严格恢复有效消息边界，供逐字段深度比较）。</para>
///     <para>Unified participant observation snapshot carrying full structured fields and strict-resume effective messages for deep field-by-field comparison.</para>
/// </summary>
internal sealed record ParticipantObservationSnapshot(
    string                                              ParticipantName,
    string                                              SessionId,
    string                                              WorkspaceRoot,
    SessionModelIdentity                                InitialModel,
    SessionModelIdentity                                EffectiveModel,
    SessionTitle                                        Title,
    string?                                             ProjectId,
    SessionProjectAssignmentState                       ProjectAssignmentState,
    IReadOnlyList<SessionModelSelection>                ModelSelections,
    LegacyPermissionSelection?                          LegacyPermissionSelection,
    SessionPermissionSelectionV2?                       PermissionSelectionV2,
    PermissionMigrationRecord?                          PermissionMigration,
    int                                                 TurnCount,
    int                                                 RunCount,
    IReadOnlyList<PersistedMessage>                     CanonicalMessages,
    IReadOnlyList<ChatMessage>                          EffectiveCanonicalMessages,
    bool                                                HasCompactionState,
    int                                                 FoldStartMessageIndex,
    int                                                 FoldEndMessageIndex,
    long?                                               CheckpointModelSelectionRevision,
    string?                                             CompactionSummary,
    IReadOnlyList<RetainedUserMessage>                  RetainedUserMessages,
    IReadOnlyList<RunAmendment>                         Amendments,
    IReadOnlyList<SessionWorkItem>                      WorkItems,
    IReadOnlyList<ProjectInstructionRecord>             ProjectInstructions,
    IReadOnlyList<SessionImageObservation>              ImageObservations,
    bool                                                NeedsInspection,
    bool                                                RewoundTail,
    bool                                                PermissionMigrationPending,
    IReadOnlyDictionary<LegacyToolKey, ObservedToolSummary> ToolSummaries,
    IReadOnlyList<ObservedHistoryRow>                   HistoryRows);

/// <summary>
///     <para>单个工具调用的统一观察摘要。</para>
///     <para>Unified observed summary of one tool invocation.</para>
/// </summary>
public sealed record ObservedToolSummary(
    string  RunId,
    string? InvocationId,
    string  CallId,
    string  ToolName,
    string? Capability,
    bool    SideEffects,
    string  OutcomeState,
    string? NotStartedReason,
    string? PreparationError,
    string? Approval);

/// <summary>
///     <para>单条展示历史的统一观察摘要（含逐文件补丁详情与工具元数据）。</para>
///     <para>Unified observed summary of one display history row including per-file patch details and tool metadata.</para>
/// </summary>
public sealed record ObservedHistoryRow(
    string                      DisplayEntryId,
    long                        Sequence,
    string                      TurnId,
    string?                     RunId,
    string?                     InvocationId,
    string?                     CallId,
    string?                     ToolName,
    string?                     Capability,
    string                      Kind,
    string?                     BodyText,
    string?                     ReasoningText,
    string?                     ToolState,
    bool?                       Succeeded,
    string?                     NotStartedReason,
    IReadOnlyList<PatchChange>? PatchChanges);

/// <summary>
///     <para>
///         参与者 1：真实 JSONL 生产观察器。严格经由 <see cref="SessionStoreReader.ReadAsync" />、
///         <see cref="SessionResume.Restore" /> 与 <see cref="SessionLogScanner.ScanAsync" /> 观察。
///     </para>
///     <para>
///         Participant 1: real legacy JSONL production observer strictly using production Reader, Resume,
///         and HistoryCatalog.
///     </para>
/// </summary>
internal sealed class LegacyJsonlReferenceParticipant : IContractStorageParticipant
{
    public string ParticipantName => "LegacyJsonlProduction";

    public static async Task<LegacyJsonlObservation> ObserveDetailedAsync(
        string               storeDirectory,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions,
        CancellationToken    cancellationToken = default)
    {
        PersistedSession? readSnapshot = null;
        SessionRestoration? strictResume = null;
        Exception? strictResumeError = null;

        try
        {
            readSnapshot = await SessionStoreReader.ReadAsync(storeDirectory, sessionId, cancellationToken)
                                                   .ConfigureAwait(false)
                        ?? throw new SessionStoreException($"No JSONL session log exists for '{sessionId}'.");
            strictResume = SessionResume.Restore(readSnapshot, workspaceRoot, expectedModel,
                                                 systemPrompt, contextOptions);
        }
        catch (Exception ex)
        {
            strictResumeError = ex;
        }

        List<SessionHistoryItem>? pagedItems = null;
        string? pagingWarning = null;
        IReadOnlyList<SessionHistoryItem>? catalogTail = null;
        SessionCatalogMetadata? catalogMeta = null;
        int? catalogEntryCount = null;
        string? catalogWarning = null;
        string? catalogTruncation = null;
        Exception? historyError = null;

        try
        {
            var logPath = Path.Combine(storeDirectory, sessionId + SessionLogFormat.LogFileSuffix);
            pagedItems = [];
            if (File.Exists(logPath))
            {
                var projection = new SessionUserHistoryProjection();
                var batches = new List<SessionLogBatch>();
                var scan = await SessionLogScanner.ScanAsync(
                    logPath, sessionId, null, null, allowIncompleteTail : true,
                    (batch, _) =>
                    {
                        projection.FindImageSources(batch);
                        // 扫描回调返回后 JsonDocument 即释放，保留投影所需的载荷和原始批内位置。
                        var records = batch.Records.Select(record => record with
                        {
                            Payload = record.Kind is "user-input" or "turn" or "run" or "run-amendment" or "history" or "audit"
                                ? record.Payload.Clone()
                                : default
                        }).ToArray();
                        batches.Add(batch with { Records = records });
                        return ValueTask.CompletedTask;
                    }, cancellationToken).ConfigureAwait(false);

                // 图片补充和正式历史可能晚于输入来源，先跨批绑定，再按原始位置展示一次。
                if (projection.HasImages)
                    foreach (var batch in batches)
                        projection.Track(batch);

                foreach (var batch in batches)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (var index = 0; index < batch.Records.Count; index++)
                    {
                        if (projection.HasInput(batch.Sequence, index))
                        {
                            pagedItems.Add(projection.ProjectInput(batch, index).WithImageInputDisplayId());
                            continue;
                        }

                        var record = batch.Records[index];
                        if (record.Kind != "history" || projection.ReplacesHistory(batch.Sequence, index)) continue;
                        var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                                   ?? throw new SessionStoreException("Empty history payload.");
                        pagedItems.Add(item.WithImageInputDisplayId());
                    }
                }

                catalogEntryCount = pagedItems.Count;
                catalogWarning    = scan.Warning;
                pagingWarning     = scan.Warning;
                catalogTail       = pagedItems.TakeLast(SessionHistoryPagingLimits.MaxPageItems).ToArray();
            }
        }
        catch (Exception ex)
        {
            historyError = ex;
        }

        return new LegacyJsonlObservation(readSnapshot, strictResume, strictResumeError,
                                          pagedItems, pagingWarning, catalogTail, catalogMeta,
                                          catalogEntryCount, catalogWarning, catalogTruncation, historyError);
    }

    public async Task<ParticipantObservationSnapshot> ObserveAsync(
        string               storeDirectory,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions,
        CancellationToken    cancellationToken = default)
    {
        var detailed = await ObserveDetailedAsync(storeDirectory, sessionId, workspaceRoot, expectedModel,
                                                  systemPrompt, contextOptions, cancellationToken).ConfigureAwait(false);
        if (detailed.StrictResumeError is not null) throw detailed.StrictResumeError;
        if (detailed.HistoryBrowseError is not null) throw detailed.HistoryBrowseError;

        var snapshot = detailed.ReadSnapshot!;
        var resumed = detailed.StrictResume!;
        var tools = new Dictionary<LegacyToolKey, ObservedToolSummary>();
        foreach (var turn in snapshot.Turns)
            foreach (var run in turn.Runs)
                foreach (var call in run.ToolCalls ?? [])
                {
                    var key = LegacyToolKey.From(run.Id, call.InvocationId, call.CallId);
                    tools[key] = new ObservedToolSummary(run.Id, call.InvocationId, call.CallId, call.ToolName,
                                                         call.Capability, call.SideEffects, call.State,
                                                         call.NotStartedReason, call.PreparationError, call.Approval);
                }

        var rows = (detailed.ForwardPagedHistory ?? []).Select(item => new ObservedHistoryRow(
            item.Id, item.Sequence, item.TurnId, item.RunId, item.InvocationId, item.CallId,
            item.ToolName, item.Capability, item.Kind, item.Text, item.Reasoning, item.State,
            item.Succeeded, item.NotStartedReason, item.PatchChanges?.ToArray())).ToArray();

        return new ParticipantObservationSnapshot(
            ParticipantName                  : ParticipantName,
            SessionId                        : snapshot.Id,
            WorkspaceRoot                    : snapshot.WorkspaceRoot,
            InitialModel                     : snapshot.Model!,
            EffectiveModel                   : snapshot.ModelSelection?.Model ?? snapshot.Model!,
            Title                            : snapshot.Title,
            ProjectId                        : snapshot.ProjectId,
            ProjectAssignmentState           : snapshot.ProjectAssignmentState,
            ModelSelections                  : snapshot.ModelSelections,
            LegacyPermissionSelection        : snapshot.PermissionSelection,
            PermissionSelectionV2            : snapshot.PermissionSelectionV2,
            PermissionMigration              : snapshot.PermissionMigration,
            TurnCount                        : snapshot.Turns.Count,
            RunCount                         : snapshot.Turns.Sum(t => t.Runs.Count),
            CanonicalMessages                : snapshot.Conversation?.Messages ?? [],
            EffectiveCanonicalMessages       : resumed.Context.Messages.ToArray(),
            HasCompactionState               : resumed.Context.Position.HasState,
            FoldStartMessageIndex            : resumed.Context.Position.FoldStartMessageIndex,
            FoldEndMessageIndex              : resumed.Context.Position.FoldEndMessageIndex,
            CheckpointModelSelectionRevision : snapshot.Conversation?.CheckpointModelSelectionRevision,
            CompactionSummary                : resumed.Context.Position.HasState ? resumed.Context.State.Summary : null,
            RetainedUserMessages             : resumed.Context.State.RetainedUserMessages,
            Amendments                       : snapshot.Amendments,
            WorkItems                        : snapshot.WorkItems,
            ProjectInstructions              : snapshot.Conversation?.ProjectInstructionRecords ?? [],
            ImageObservations                : snapshot.ImageObservations,
            NeedsInspection                  : resumed.NeedsInspection is not null,
            RewoundTail                      : resumed.RewoundTail,
            PermissionMigrationPending       : resumed.PermissionMigrationPending,
            ToolSummaries                    : tools,
            HistoryRows                      : rows);
    }
}
