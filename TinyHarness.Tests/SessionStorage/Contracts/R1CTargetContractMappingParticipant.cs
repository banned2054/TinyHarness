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
///     <para>
///         参与者 2：目标契约独立映射器。仅消费磁盘上的原始顺序 JSONL 批次（<see cref="RawJournalSource" />），
///         逐批验证会话/批次/记录身份，消费 <see cref="LegacyRunSnapshotConverter" /> 增量事实驱动
///         <see cref="ReferenceContractStateMachine" />，绝不抄袭生产 Reader/Resume/Catalog 的输出。
///     </para>
///     <para>
///         Participant 2: independent target-contract mapper consuming only raw ordered JSONL batches on disk,
///         validating per-batch identity, driving <see cref="ReferenceContractStateMachine" /> from
///         <see cref="LegacyRunSnapshotConverter" /> deltas, and never copying production outputs.
///     </para>
/// </summary>
internal sealed partial class TargetContractMappingParticipant : IContractStorageParticipant
{
    public static readonly IReadOnlyDictionary<string, TargetKindDisposition> Frozen22KindDispositions =
        new Dictionary<string, TargetKindDisposition>(StringComparer.Ordinal)
        {
            ["identity"]               = TargetKindDisposition.DirectMigration,
            ["model-selection"]        = TargetKindDisposition.DirectMigration,
            ["permission-selection"]   = TargetKindDisposition.DirectMigration,
            ["permission-migration"]   = TargetKindDisposition.DirectMigration,
            ["permission-grant-event"] = TargetKindDisposition.RetainedOnly,
            ["user-input"]             = TargetKindDisposition.DirectMigration,
            ["image-observation"]      = TargetKindDisposition.DirectMigration,
            ["turn"]                   = TargetKindDisposition.DirectMigration,
            ["run"]                    = TargetKindDisposition.Derived,
            ["message"]                = TargetKindDisposition.DirectMigration,
            ["run-amendment"]          = TargetKindDisposition.DirectMigration,
            ["work-item"]              = TargetKindDisposition.DirectMigration,
            ["project-instructions"]   = TargetKindDisposition.DirectMigration,
            ["checkpoint"]             = TargetKindDisposition.Rejected,
            ["compaction-checkpoint"]  = TargetKindDisposition.DirectMigration,
            ["session-state"]          = TargetKindDisposition.Derived,
            ["project-binding"]        = TargetKindDisposition.DirectMigration,
            ["project-assignment"]     = TargetKindDisposition.DirectMigration,
            ["project-unassignment"]   = TargetKindDisposition.DirectMigration,
            ["session-title"]          = TargetKindDisposition.DirectMigration,
            ["audit"]                  = TargetKindDisposition.RetainedOnly,
            ["history"]                = TargetKindDisposition.Derived
        };

    public string ParticipantName => "TargetContractIndependentMapper";

    public Task<ParticipantObservationSnapshot> ObserveAsync(
        string               storeDirectory,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions,
        CancellationToken    cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = Path.Combine(storeDirectory, sessionId.ToLowerInvariant() + SessionStoreWriter.LogFileSuffix);
        var raw = RawJournalSourceLoader.LoadFromFile(path, sessionId);
        var mapped = MapFromRawSource(raw, storeDirectory, workspaceRoot, expectedModel, systemPrompt,
                                      contextOptions, allowTrailingPartialLine : false);
        return Task.FromResult(mapped.Snapshot);
    }

    public static TargetContractMappedResult MapFromRawSource(
        RawJournalSource     raw,
        string               storeIdentity,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      legacyContextOptions     = null,
        bool                 allowTrailingPartialLine = false)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if (raw.HasTrailingPartialLine && !allowTrailingPartialLine)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Strict target mapping rejects trailing incomplete JSONL line.");
        if (raw.Batches.Count == 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Journal contains no committed batches.");
        if (!AttachmentPathGuard.IsValidHex32(raw.ExpectedSessionId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Invalid expected session ID '{raw.ExpectedSessionId}'.");

        var converter = new LegacyRunSnapshotConverter();
        var allEmittedFacts = new List<LegacyRunSnapshotConverter.LegacyIncrementalFact>();
        var migratedToolFacts = new Dictionary<LegacyToolKey, MigratedToolFactProjection>();
        var contentStore = new ContentBlobContractStore();
        var observedKinds = new Dictionary<string, TargetKindDisposition>(StringComparer.Ordinal);
        var seenBatchIds = new HashSet<string>(StringComparer.Ordinal);

        SessionLogIdentity? identity = null;
        var title = new SessionTitle();
        string? projectId = null;
        var projectAssignment = SessionProjectAssignmentState.PendingInitialization;
        var modelSelections = new List<SessionModelSelection>();
        LegacyPermissionSelection? legacyPermission = null;
        SessionPermissionSelectionV2? permissionV2 = null;
        PermissionMigrationRecord? permissionMigration = null;
        var grantEvents = new List<PermissionGrantEventRecord>();
        var imageInputs = new Dictionary<Guid, SessionImageInputFact>();
        var canonicalImageInputs = new HashSet<Guid>();
        var imageObservations = new Dictionary<Guid, SessionImageObservation>();
        var turns = new List<SessionLogTurn>();
        var imageTurnPositions = new Dictionary<Guid, (long Sequence, int RecordIndex, SessionLogTurn Turn)>();
        var boundImageHistoryIds = new HashSet<Guid>();
        var runsById = new Dictionary<string, (string TurnId, PersistedRun Run)>(StringComparer.Ordinal);
        var messages = new List<PersistedMessage>();
        var amendments = new Dictionary<string, RunAmendment>(StringComparer.Ordinal);
        var workItems = new Dictionary<string, SessionWorkItem>(StringComparer.Ordinal);
        var projectInstructions = new List<ProjectInstructionRecord>();
        var checkpoints = new List<SessionLogCheckpoint>();
        var audits = new List<(long Sequence, int RecordIndex, AuditRecord Record)>();
        var pendingTimelineItems = new List<(long Sequence, int RecordIndex, ObservedHistoryRow Row, string Summary, ToolOutcomeState Outcome)>();

        // 仅追踪合法活动意图 Run（单批最多允许一个未结束 Run 接收 ExplicitBatchIntent，禁止跨 Run 广播意图）。
        var activeIntentRunIds = new HashSet<string>(StringComparer.Ordinal);
        long acknowledgedThroughCommitPosition = 0;
        string? pendingInspectionReason = null;
        bool lastStateWasExecutionIntent = false;
        DateTimeOffset? inspectionAcknowledgedUtc = null;

        for (var batchIdx = 0; batchIdx < raw.Batches.Count; batchIdx++)
        {
            var batch = raw.Batches[batchIdx];
            // 逐批二次校验信封（防范内存中构造或篡改 RawOrderedJournalBatch 的 SessionId / BatchId / Sequence / RecordId）。
            RawJournalSourceLoader.ValidateBatchEnvelope(
                new SessionLogBatch
                {
                    Format     = SessionLogFormat.FormatName,
                    SessionId  = batch.SessionId,
                    Sequence   = batch.Sequence,
                    BatchId    = batch.BatchId,
                    WrittenUtc = batch.WrittenUtc,
                    Records    = batch.Records
                },
                raw.ExpectedSessionId, batchIdx + 1L, seenBatchIds, batchIdx + 1);

            // 检查本批是否携带 executionIntent=true，并严禁同一批次向多个不同未结束 Run 广播执行意图。
            var batchHasExecutionIntent = false;
            var batchUnfinishedRunIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in batch.Records)
            {
                if (rec.Kind == "session-state")
                {
                    var st = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState);
                    if (st is { ExecutionIntent: true }) batchHasExecutionIntent = true;
                }
                else if (rec.Kind == "run")
                {
                    var lr = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun);
                    if (lr?.Run.Status is null && lr?.Run.Id is not null)
                        batchUnfinishedRunIds.Add(lr.Run.Id);
                }
            }
            if (batchHasExecutionIntent && batchUnfinishedRunIds.Count > 1)
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Batch {batch.Sequence} carries executionIntent=true across multiple unfinished runs ({string.Join(", ", batchUnfinishedRunIds)}); cross-run intent broadcast is forbidden.");

            for (var recIdx = 0; recIdx < batch.Records.Count; recIdx++)
            {
                var rec = batch.Records[recIdx];
                if (!Frozen22KindDispositions.TryGetValue(rec.Kind, out var disposition))
                    throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                                       $"Unknown required record kind '{rec.Kind}' at sequence {batch.Sequence}.");
                observedKinds[rec.Kind] = disposition;

                switch (rec.Kind)
                {
                    case "checkpoint" :
                        throw new StorageContractException(
                            StorageErrorCategory.UnsupportedVersion,
                            "Legacy seven-field 'checkpoint' record is explicitly rejected and never migrated.");

                    case "identity" :
                        if (identity is not null || batch.Sequence != 1)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or misplaced identity record.");
                        identity = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogIdentity)
                                ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null identity.");
                        if (identity.Id != batch.SessionId || identity.Model is null)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Identity session ID or model mismatch.");
                        break;

                    case "model-selection" :
                        var sel = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionModelSelection)
                               ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null model-selection.");
                        sel.Validate();
                        var prevSel = modelSelections.LastOrDefault();
                        if (!sel.IsLegacySchema && sel.PreviousRevision != (prevSel?.Revision ?? 0))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid model selection predecessor revision.");
                        if (sel.Revision != (prevSel?.Revision ?? 0) + 1)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Model selection revisions must be contiguous.");
                        modelSelections.Add(sel);
                        break;

                    case "permission-selection" :
                        var schemaName = rec.Payload.TryGetProperty("schema", out var sp) ? sp.GetString() : null;
                        var expectedPermRev = Math.Max(legacyPermission?.Revision ?? 0, permissionV2?.Revision ?? 0) + 1;
                        if (schemaName == SessionPermissionSelectionV2.CurrentSchema)
                        {
                            var pv2 = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-selection/2.");
                            pv2.Validate();
                            if (pv2.Revision != expectedPermRev)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Permission selection revisions must be contiguous.");
                            permissionV2 = pv2;
                        }
                        else
                        {
                            var pv1 = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-selection/1.");
                            pv1.Validate();
                            if (pv1.Revision != expectedPermRev)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Permission selection revisions must be contiguous.");
                            legacyPermission = pv1;
                        }
                        break;

                    case "permission-migration" :
                        if (permissionMigration is not null)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Duplicate permission-migration.");
                        var mig = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)
                               ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-migration.");
                        mig.Validate();
                        var latestRev = Math.Max(legacyPermission?.Revision ?? 0, permissionV2?.Revision ?? 0);
                        if (mig.Revision != latestRev && mig.Revision != latestRev + 1)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Permission migration revision mismatch.");
                        permissionMigration = mig;
                        break;

                    case "permission-grant-event" :
                        var ge = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)
                              ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-grant-event.");
                        ge.Validate();
                        grantEvents.Add(ge);
                        break;

                    case "user-input" :
                        var imgFact = rec.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null user-input.");
                        var imgText = imgFact.ValidateAndGetText();
                        if (recIdx + 1 >= batch.Records.Count)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "user-input must be immediately followed by turn or run-amendment.");
                        var nextRec = batch.Records[recIdx + 1];
                        var adjacentValid = false;
                        if (imgFact.AmendmentId is null && nextRec.Kind == "turn")
                        {
                            var nextTurn = nextRec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogTurn);
                            adjacentValid = nextTurn is not null && nextTurn.Id == imgFact.TurnId &&
                                            nextTurn.ImageInputId == imgFact.Input.Id && nextTurn.UserInput == imgText;
                        }
                        else if (imgFact.AmendmentId is not null && nextRec.Kind == "run-amendment")
                        {
                            var nextAmend = nextRec.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment);
                            adjacentValid = nextAmend is not null && nextAmend.Id == imgFact.AmendmentId &&
                                            nextAmend.TurnId == imgFact.TurnId && nextAmend.ImageInputId == imgFact.Input.Id &&
                                            nextAmend.Text == imgText && nextAmend.DisplayText == imgText;
                        }
                        if (!adjacentValid)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "user-input does not match its adjacent turn or run-amendment.");
                        if (!imageInputs.TryAdd(imgFact.Input.Id, imgFact))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Duplicate image input ID '{imgFact.Input.Id}'.");
                        break;

                    case SessionImageObservation.Kind :
                        var obs = SessionImageObservation.Read(rec.Payload);
                        if (!runsById.ContainsKey(obs.RunId) ||
                            obs.Images.Any(img => !canonicalImageInputs.Contains(img.InputId) ||
                                                  !imageInputs[img.InputId].Input.Attachments.Any(att =>
                                                      att.Id == img.ImageId && att.Sha256 == img.Sha256 && att.Number == img.Number)))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Image observation references unknown run or image source.");
                        if (imageObservations.TryGetValue(obs.Id, out var prevObs) &&
                            (prevObs.Status != ImageObservationStatus.Unknown ||
                             prevObs.Key != obs.Key || prevObs.RunId != obs.RunId ||
                             prevObs.ToolCallId != obs.ToolCallId || prevObs.McpInvocationId != obs.McpInvocationId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Image observation mutated immutable identity or settled status.");
                        imageObservations[obs.Id] = obs;
                        break;

                    case "turn" :
                        var turn = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogTurn)
                                ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null turn.");
                        if (turns.Any(t => t.Id == turn.Id))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Duplicate turn '{turn.Id}'.");
                        if (turn.ImageInputId is not null && (recIdx == 0 || batch.Records[recIdx - 1].Kind != "user-input"))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Image turn must immediately follow user-input.");
                        turns.Add(turn);
                        if (turn.ImageInputId is { } turnImgId)
                            imageTurnPositions[turnImgId] = (batch.Sequence, recIdx, turn);
                        contentStore.PutOrShare(identity!.Id, ContentSourceScope.UserInput, $"turn:{turn.Id}", turn.UserInput);
                        break;

                    case "run" :
                        var logRun = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun)
                                  ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null run.");
                        if (turns.All(t => t.Id != logRun.TurnId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Run '{logRun.Run.Id}' references unknown turn '{logRun.TurnId}'.");
                        // 拒绝跨 Turn 复用同一 RunId（防止覆盖已有 Run）。
                        if (runsById.TryGetValue(logRun.Run.Id, out var existingRunEntry))
                        {
                            if (existingRunEntry.TurnId != logRun.TurnId)
                                throw new StorageContractException(
                                    StorageErrorCategory.IdentityOrOwnershipConflict,
                                    $"Run '{logRun.Run.Id}' belongs to turn '{existingRunEntry.TurnId}', cannot be reused in turn '{logRun.TurnId}'.");
                        }

                        // 仅当本批显式携带 executionIntent=true 且本 Run 是该批唯一未结束 Run 时授予 ExplicitBatchIntent。
                        var intentSignal = batchHasExecutionIntent && logRun.Run.Status is null
                            ? LegacyIntentSignal.ExplicitBatchIntent
                            : logRun.Run.Status is null && activeIntentRunIds.Contains(logRun.Run.Id)
                                ? LegacyIntentSignal.SameRunDeduplicatedIntent
                                : LegacyIntentSignal.None;
                        if (intentSignal == LegacyIntentSignal.ExplicitBatchIntent)
                            activeIntentRunIds.Add(logRun.Run.Id);
                        else if (intentSignal == LegacyIntentSignal.None)
                            activeIntentRunIds.Remove(logRun.Run.Id);

                        // 消费 LegacyRunSnapshotConverter 返回的增量事实，绝不丢弃、绝不伪造授权/成功/缺失 InvocationId！
                        var runFacts = converter.ConvertRunSnapshot(logRun.TurnId, logRun.Run, batch.Sequence, intentSignal);
                        allEmittedFacts.AddRange(runFacts);
                        runsById[logRun.Run.Id] = (logRun.TurnId, logRun.Run);

                        // 使用强类型命名空间隔离键 LegacyToolKey（区分真实 InvocationId 与缺失 InvocationId 的 CallId 回退）
                        var callsByKey = new Dictionary<LegacyToolKey, PersistedToolCallRecord>();
                        foreach (var tc in logRun.Run.ToolCalls ?? [])
                        {
                            var tKey = LegacyToolKey.From(logRun.Run.Id, tc.InvocationId, tc.CallId);
                            if (!callsByKey.TryAdd(tKey, tc))
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   $"Duplicate tool call key '{tKey}' in run snapshot '{logRun.Run.Id}'.");
                        }

                        foreach (var fact in runFacts)
                        {
                            if (fact.FactKind is not ("tool.intent" or "tool.snapshot-initial" or "tool.state-changed"))
                                continue;
                            var tKey = LegacyToolKey.From(logRun.Run.Id, fact.InvocationId, fact.CallId!);
                            if (!callsByKey.TryGetValue(tKey, out var tc))
                                throw new StorageContractException(
                                    StorageErrorCategory.DataCorruption,
                                    $"Incremental fact '{fact.FactKind}' for '{tKey}' has no matching call in run snapshot '{logRun.Run.Id}'.");

                            var outcome = ParseOutcomeState(tc.State);
                            var hasIntent = fact.FactKind == "tool.intent" ||
                                            (migratedToolFacts.TryGetValue(tKey, out var existingFact) && existingFact.HasDurableIntent);
                            long? lastUnknownPos = migratedToolFacts.TryGetValue(tKey, out var prevFact)
                                ? prevFact.LastUnknownCommitPosition
                                : null;
                            if (tc.SideEffects && outcome == ToolOutcomeState.UnknownResult)
                                lastUnknownPos = batch.Sequence;

                            // Run 快照不包含 BusinessSucceeded/ResultContent/Stdout/Stderr/PatchChanges，严格保持 null 或既有已验证历史值。
                            migratedToolFacts[tKey] = new MigratedToolFactProjection(
                                Key                       : tKey,
                                TurnId                    : logRun.TurnId,
                                InvocationId              : tc.InvocationId,
                                CallId                    : tc.CallId,
                                ToolName                  : tc.ToolName,
                                Capability                : tc.Capability,
                                SideEffects               : tc.SideEffects,
                                OutcomeState              : outcome,
                                BusinessSucceeded         : prevFact?.BusinessSucceeded,
                                ResultContent             : prevFact?.ResultContent,
                                Stdout                    : prevFact?.Stdout,
                                Stderr                    : prevFact?.Stderr,
                                PatchChanges              : prevFact?.PatchChanges,
                                Approval                  : tc.Approval,
                                NotStartedReason          : tc.NotStartedReason,
                                PreparationError          : tc.PreparationError,
                                HasDurableIntent          : hasIntent,
                                LastUnknownCommitPosition : lastUnknownPos,
                                RequiresInspection        : false);
                        }
                        break;

                    case "message" :
                        var logMsg = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogMessage)
                                  ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null message.");
                        var pMsg = logMsg.Message
                                ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null message body.");
                        pMsg.ValidateTextItems();
                        if (pMsg.Reasoning is not null)
                        {
                            foreach (var r in pMsg.Reasoning)
                                if (!string.Equals(PersistedReasoning.ComputeOpaqueHash(r.ProtectedData, r.ItemId),
                                                   r.OpaqueHash, StringComparison.Ordinal))
                                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                       "Opaque reasoning hash mismatch (payload redacted).");
                        }
                        if (pMsg.ImageInputId is { } msgImgId)
                        {
                            if (pMsg.Role != nameof(ChatRole.User) ||
                                !imageInputs.TryGetValue(msgImgId, out var matchedFact) ||
                                pMsg.Content != matchedFact.ValidateAndGetText() ||
                                !canonicalImageInputs.Add(msgImgId))
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   "Invalid canonical image input binding.");
                            pMsg = pMsg with { ImageInput = matchedFact };
                        }
                        var msgIndex = messages.Count;
                        messages.Add(pMsg);
                        var scope = pMsg.Role == nameof(ChatRole.User)
                            ? ContentSourceScope.UserInput
                            : pMsg.Role == nameof(ChatRole.Tool)
                                ? ContentSourceScope.ToolProtocolResult
                                : ContentSourceScope.AssistantText;
                        contentStore.PutOrShare(identity!.Id, scope, $"msg:{msgIndex:D10}", pMsg.Content ?? string.Empty);
                        break;

                    case "run-amendment" :
                        var amend = rec.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null run-amendment.");
                        amend.Validate();
                        if (!runsById.ContainsKey(amend.RunId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Amendment references unknown run.");
                        if (amendments.TryGetValue(amend.Id, out var priorAmend))
                        {
                            if (priorAmend.CanonicalMessageIndex is not null ||
                                amend.CanonicalMessageIndex is null ||
                                priorAmend with { CanonicalMessageIndex = amend.CanonicalMessageIndex } != amend)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Amendment rewritten or applied more than once.");
                        }
                        else if (amend.CanonicalMessageIndex is not null)
                        {
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Applied amendment lacks prior acceptance record.");
                        }
                        if (amend.ImageInputId is { } amendImgId)
                        {
                            if (!imageInputs.TryGetValue(amendImgId, out var aFact) ||
                                aFact.AmendmentId != amend.Id || aFact.TurnId != amend.TurnId)
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   "Amendment image input mismatch.");
                            amend = amend with { ImageInput = aFact };
                        }
                        if (amend.CanonicalMessageIndex is { } aIdx &&
                            (aIdx >= messages.Count || messages[aIdx].Role != nameof(ChatRole.User) ||
                             messages[aIdx].Content != amend.Text))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Amendment canonical message binding mismatch.");
                        amendments[amend.Id] = amend;
                        break;

                    case "work-item" :
                        var wi = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionWorkItem)
                              ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null work-item.");
                        wi.Validate();
                        if (turns.All(t => t.Id != wi.SourceTurnId) || !runsById.ContainsKey(wi.UpdatedRunId) ||
                            wi.EvidenceMessageIndexes.Any(idx => idx >= messages.Count || messages[idx].Role != nameof(ChatRole.Tool)))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Work item references unknown source or non-tool evidence.");
                        if (workItems.TryGetValue(wi.Id, out var priorWi))
                        {
                            if (priorWi.SourceTurnId != wi.SourceTurnId || wi.Revision != priorWi.Revision + 1)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Work item revision chain mismatch.");
                        }
                        else if (wi.Revision != 1 || workItems.Count >= 128)
                        {
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid initial work-item revision or limit exceeded.");
                        }
                        workItems[wi.Id] = wi;
                        break;

                    case "project-instructions" :
                        var pi = rec.Payload.Deserialize(SessionLogJsonContext.Default.ProjectInstructionRecord)
                              ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null project-instructions.");
                        if (pi.Schema != "tinyharness.project-instructions/1" ||
                            pi.Action is not ("rules-applied" or "scopes-tracked"))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid project-instructions schema or action.");
                        if (pi.Action == "scopes-tracked")
                        {
                            var prevPi = projectInstructions.LastOrDefault()
                                      ?? throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                            "scopes-tracked lacks prior rules-applied snapshot.");
                            pi = pi with
                            {
                                Snapshot = pi.Snapshot with
                                {
                                    Documents = prevPi.Snapshot.Documents,
                                    Omissions = prevPi.Snapshot.Omissions
                                }
                            };
                        }
                        projectInstructions.Add(pi);
                        break;

                    case "compaction-checkpoint" :
                        var cp = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogCheckpoint)
                              ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null compaction-checkpoint.");
                        if (cp.HasState && (cp.State is null || cp.State.Schema != CompactionState.CurrentSchema ||
                                            string.IsNullOrWhiteSpace(cp.State.Summary)))
                            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                                               "Invalid compaction-checkpoint schema or summary.");
                        if (cp.ModelSelectionRevision is { } cpRev &&
                            modelSelections.All(s => s.Revision != cpRev))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Compaction checkpoint references unknown model selection.");
                        // 逐个校验每个演进检查点（不仅校验最后一个），确保中间损坏检查点不会静默逃逸。
                        if (cp.HasState)
                        {
                            var cpOptions = modelSelections.FirstOrDefault(s => s.Revision == cp.ModelSelectionRevision)?.Context
                                         ?? modelSelections.FirstOrDefault()?.Context
                                         ?? legacyContextOptions;
                            ValidateCheckpointAgainstMessages(cp, messages, projectInstructions, cpOptions);
                        }
                        checkpoints.Add(cp);
                        break;

                    case "session-state" :
                        var st = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState)
                              ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null session-state.");
                        lastStateWasExecutionIntent = st.ExecutionIntent;
                        pendingInspectionReason = st.PendingInspectionReason;
                        // 区分当前有效确认（最新 session-state 显式 null 会清除当前确认，不吞掉新阻断原因）
                        // 与历史未知调用覆盖上界（acknowledgedThroughCommitPosition 仅在显式确认时推进，保留旧快照去重）。
                        inspectionAcknowledgedUtc = st.InspectionAcknowledgedUtc;
                        if (st.InspectionAcknowledgedUtc is not null)
                            acknowledgedThroughCommitPosition = batch.Sequence;
                        break;

                    case "project-binding" :
                        var boundPid = SessionLogProjectBinding.Parse(rec.Payload);
                        if (projectId is not null || projectAssignment != SessionProjectAssignmentState.PendingInitialization)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or conflicting project-binding.");
                        projectId = boundPid;
                        projectAssignment = SessionProjectAssignmentState.Project;
                        break;

                    case "project-assignment" :
                        SessionLogProjectAssignment.ValidateNoProject(rec.Payload);
                        if (projectId is not null || projectAssignment != SessionProjectAssignmentState.PendingInitialization)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or conflicting project-assignment.");
                        projectAssignment = SessionProjectAssignmentState.NoProject;
                        break;

                    case "project-unassignment" :
                        var unPid = SessionLogProjectUnassignment.Parse(rec.Payload);
                        if (projectAssignment != SessionProjectAssignmentState.Project || projectId != unPid)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Mismatched project-unassignment.");
                        projectId = null;
                        projectAssignment = SessionProjectAssignmentState.NoProject;
                        break;

                    case "session-title" :
                        var t = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionTitle)
                             ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null session-title.");
                        t.Validate();
                        if (t.Name is not null || title.Name is null) title = t;
                        break;

                    case "audit" :
                        var audit = rec.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null audit.");
                        if (string.IsNullOrWhiteSpace(audit.RunId) || string.IsNullOrWhiteSpace(audit.Kind))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Invalid audit record.");
                        audits.Add((batch.Sequence, recIdx, audit));
                        break;

                    case "history" :
                        var hItem = rec.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null history.");
                        hItem = hItem.WithImageInputDisplayId();
                        if (hItem.ImageInput is { } boundImg) boundImageHistoryIds.Add(boundImg.Id);

                        if (hItem.Kind == SessionHistoryKind.Tool)
                        {
                            var corr = converter.ConvertToolHistoryItem(hItem, batch.Sequence);
                            allEmittedFacts.Add(corr.EmittedFact);
                            if (hItem.RunId is not null && runsById.TryGetValue(hItem.RunId, out var trackedRun))
                            {
                                var updatedCalls = (trackedRun.Run.ToolCalls ?? []).ToList();
                                var matchIdx = updatedCalls.FindIndex(c =>
                                    hItem.InvocationId is not null
                                        ? c.InvocationId == hItem.InvocationId
                                        : c.InvocationId is null && c.CallId == hItem.CallId);
                                var isSideEffect = hItem.Capability is not null && !ToolCapabilities.IsReadOnly(hItem.Capability);
                                var reconciledCall = new PersistedToolCallRecord
                                {
                                    CallId           = hItem.CallId ?? string.Empty,
                                    InvocationId     = corr.ResolvedInvocationId,
                                    ToolName         = hItem.ToolName ?? string.Empty,
                                    Capability       = hItem.Capability,
                                    SideEffects      = isSideEffect,
                                    Summary          = hItem.Summary ?? string.Empty,
                                    PreparationError = hItem.PreparationError,
                                    NotStartedReason = hItem.NotStartedReason,
                                    Approval         = hItem.Approval,
                                    State            = hItem.State ?? string.Empty
                                };
                                if (matchIdx >= 0) updatedCalls[matchIdx] = reconciledCall;
                                else updatedCalls.Add(reconciledCall);
                                runsById[hItem.RunId] = (trackedRun.TurnId, trackedRun.Run with { ToolCalls = updatedCalls });

                                // 更新诚实迁移工具事实投影：原样保留 hItem.Succeeded（可空，绝不 ?? true）、失败正文、Stderr 与 PatchChanges。
                                var resolvedKey = LegacyToolKey.From(hItem.RunId, corr.ResolvedInvocationId, hItem.CallId!);
                                var legacyFallbackKey = LegacyToolKey.From(hItem.RunId, null, hItem.CallId!);
                                MigratedToolFactProjection? prevFact = null;
                                if (migratedToolFacts.TryGetValue(resolvedKey, out var exactPrev))
                                    prevFact = exactPrev;
                                else if (corr.UsedOneSidedFallback && migratedToolFacts.TryGetValue(legacyFallbackKey, out var fallbackPrev))
                                {
                                    prevFact = fallbackPrev;
                                    migratedToolFacts.Remove(legacyFallbackKey);
                                }

                                var outcome = ParseOutcomeState(hItem.State!);
                                long? lastUnknownPos = prevFact?.LastUnknownCommitPosition;
                                if (isSideEffect && outcome == ToolOutcomeState.UnknownResult)
                                    lastUnknownPos = batch.Sequence;

                                migratedToolFacts[resolvedKey] = new MigratedToolFactProjection(
                                    Key                       : resolvedKey,
                                    TurnId                    : hItem.TurnId,
                                    InvocationId              : corr.ResolvedInvocationId,
                                    CallId                    : hItem.CallId!,
                                    ToolName                  : hItem.ToolName ?? prevFact?.ToolName ?? string.Empty,
                                    Capability                : hItem.Capability ?? prevFact?.Capability,
                                    SideEffects               : isSideEffect,
                                    OutcomeState              : outcome,
                                    BusinessSucceeded         : hItem.Succeeded,
                                    ResultContent             : hItem.Text,
                                    Stdout                    : hItem.Stdout,
                                    Stderr                    : hItem.Stderr,
                                    PatchChanges              : hItem.PatchChanges?.ToArray(),
                                    Approval                  : hItem.Approval ?? prevFact?.Approval,
                                    NotStartedReason          : hItem.NotStartedReason ?? prevFact?.NotStartedReason,
                                    PreparationError          : hItem.PreparationError ?? prevFact?.PreparationError,
                                    HasDurableIntent          : prevFact?.HasDurableIntent ?? false,
                                    LastUnknownCommitPosition : lastUnknownPos,
                                    RequiresInspection        : false);
                            }
                        }

                        var rowOutcome = hItem.State switch
                        {
                            nameof(ToolCallExecutionState.ConfirmedResult) => ToolOutcomeState.ConfirmedResult,
                            nameof(ToolCallExecutionState.KnownNotStarted) => ToolOutcomeState.KnownNotStarted,
                            nameof(ToolCallExecutionState.UnknownResult)   => ToolOutcomeState.UnknownResult,
                            _                                              => ToolOutcomeState.Pending
                        };
                        var row = new ObservedHistoryRow(
                            hItem.Id, hItem.Sequence, hItem.TurnId, hItem.RunId, hItem.InvocationId,
                            hItem.CallId, hItem.ToolName, hItem.Capability, hItem.Kind, hItem.Text,
                            hItem.Reasoning, hItem.State, hItem.Succeeded, hItem.NotStartedReason,
                            hItem.PatchChanges?.ToArray());
                        pendingTimelineItems.Add((batch.Sequence, recIdx, row, hItem.Summary ?? hItem.Kind, rowOutcome));
                        break;
                }
            }
        }

        if (identity?.Model is null)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Missing identity record.");

        // 含图未绑定 user-input 回合按原始 (Sequence, RecordIndex) 归位，与后续历史保持稳定顺序并同步写入 TimelineWindowContractStore。
        foreach (var (imgId, info) in imageTurnPositions)
        {
            if (boundImageHistoryIds.Contains(imgId)) continue;
            var projectedId = SessionHistoryItem.ImageInputDisplayId(identity.Id, imgId);
            var turnFirstRunId = runsById.Values.FirstOrDefault(r => r.TurnId == info.Turn.Id).Run?.Id;
            var row = new ObservedHistoryRow(
                projectedId, info.Sequence, info.Turn.Id, turnFirstRunId, InvocationId : null,
                CallId : null, ToolName : null, Capability : null, SessionHistoryKind.User,
                info.Turn.UserInput, ReasoningText : null, ToolState : null, Succeeded : null,
                NotStartedReason : null, PatchChanges : null);
            pendingTimelineItems.Add((info.Sequence, info.RecordIndex, row, SessionHistoryKind.User, ToolOutcomeState.Pending));
        }

        var orderedTimeline = pendingTimelineItems
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.RecordIndex)
            .ToArray();
        var timelineStore = new TimelineWindowContractStore(storeIdentity, identity.Id);
        var historyRows = new List<ObservedHistoryRow>(orderedTimeline.Length);
        foreach (var entry in orderedTimeline)
        {
            timelineStore.AppendEntry(
                entry.Sequence, entry.RecordIndex, entry.Row.DisplayEntryId, entry.Row.TurnId,
                entry.Row.RunId, entry.Row.Kind == SessionHistoryKind.Tool ? entry.Row.InvocationId ?? entry.Row.CallId : null,
                entry.Row.Kind, entry.Summary, entry.Row.BodyText, entry.Row.ReasoningText, entry.Outcome);
            historyRows.Add(entry.Row);
        }

        // 独立校验工作区、有效模型、系统提示、完整协议边界与检查点。
        if (!string.Equals(Path.GetFullPath(identity.WorkspaceRoot).TrimEnd('\\', '/'),
                           Path.GetFullPath(workspaceRoot).TrimEnd('\\', '/'),
                           OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "Workspace root mismatch.");

        var effectiveModel = modelSelections.LastOrDefault()?.Model ?? identity.Model;
        if (!effectiveModel.Equals(expectedModel))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "Expected model identity mismatch.");

        var chatMessages = messages.Select(ToChatMessage).ToList();
        if (chatMessages.Count == 0 || chatMessages[0].Role != ChatRole.System ||
            !string.Equals(chatMessages[0].Content, systemPrompt, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "System prompt mismatch.");

        var boundary = ChatHistoryInvariants.LastCompleteBoundary(chatMessages);
        if (boundary < 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Incomplete tool group inside mid-history.");
        var rewoundTail = boundary < chatMessages.Count;
        var effectiveChatMessages = rewoundTail ? chatMessages.Take(boundary).ToArray() : chatMessages.ToArray();

        var latestCheckpoint = checkpoints.LastOrDefault() ?? new SessionLogCheckpoint(null, false, -1, 0);
        if (latestCheckpoint.HasState)
        {
            var cpOptions = modelSelections.FirstOrDefault(s => s.Revision == latestCheckpoint.ModelSelectionRevision)?.Context
                         ?? modelSelections.FirstOrDefault()?.Context
                         ?? legacyContextOptions;
            var ctx = new ConversationContext(cpOptions);
            ctx.Restore(effectiveChatMessages, latestCheckpoint.State!, true,
                        latestCheckpoint.FoldStartMessageIndex, latestCheckpoint.FoldEndMessageIndex,
                        latestCheckpoint.ModelSelectionRevision);
            if (projectInstructions.Count > 0)
                ctx.RestoreProjectInstructions(projectInstructions);
        }

        // 严格基于诚实迁移工具事实投影与冻结确认位置推导检查阻断（重复旧快照发射 0 事件，绝不复活已确认旧风险）。
        var finalizedToolFacts = new Dictionary<LegacyToolKey, MigratedToolFactProjection>(migratedToolFacts.Count);
        var hasUnacknowledgedUnknown = false;
        foreach (var (tKey, fact) in migratedToolFacts)
        {
            var reqInsp = fact.SideEffects &&
                          fact.OutcomeState == ToolOutcomeState.UnknownResult &&
                          fact.LastUnknownCommitPosition is { } unkPos &&
                          unkPos > acknowledgedThroughCommitPosition;
            if (reqInsp) hasUnacknowledgedUnknown = true;
            finalizedToolFacts[tKey] = fact with { RequiresInspection = reqInsp };
        }

        var unresolvedPreReadRunIds = imageObservations.Values
            .Where(obs => obs.ToolCallId is null && obs.Status == ImageObservationStatus.Unknown)
            .Select(obs => obs.RunId)
            .ToHashSet(StringComparer.Ordinal);
        var hasUnresolvedPreRead = unresolvedPreReadRunIds.Count > 0 &&
                                   (inspectionAcknowledgedUtc is not { } ackUtc ||
                                    runsById.Values.Any(r => r.Run.StartedUtc > ackUtc &&
                                                             unresolvedPreReadRunIds.Contains(r.Run.Id)));

        var needsInspection = hasUnacknowledgedUnknown ||
                              hasUnresolvedPreRead ||
                              (!lastStateWasExecutionIntent && inspectionAcknowledgedUtc is null &&
                               !string.IsNullOrWhiteSpace(pendingInspectionReason)) ||
                              (rewoundTail && runsById.Values.LastOrDefault().Run?.ToolCalls is not { Count: > 0 });

        var permMigrationPending = PermissionSelectionMigration.Evaluate(
            hasLegacySelection : legacyPermission is not null && permissionMigration is null,
            hasSelection       : permissionV2 is not null,
            hasHistoryRuns     : turns.Count > 0) == PermissionSelectionMigrationStatus.MigrationPending;

        var toolSummaries = new Dictionary<LegacyToolKey, ObservedToolSummary>();
        foreach (var (_, run) in runsById.Values)
            foreach (var call in run.ToolCalls ?? [])
            {
                var key = LegacyToolKey.From(run.Id, call.InvocationId, call.CallId);
                toolSummaries[key] = new ObservedToolSummary(run.Id, call.InvocationId, call.CallId, call.ToolName,
                                                             call.Capability, call.SideEffects, call.State,
                                                             call.NotStartedReason, call.PreparationError, call.Approval);
            }

        var usage = ReconcileUsageAudits(audits);
        var snapshot = new ParticipantObservationSnapshot(
            ParticipantName                  : "TargetContractIndependentMapper",
            SessionId                        : identity.Id,
            WorkspaceRoot                    : identity.WorkspaceRoot,
            InitialModel                     : identity.Model,
            EffectiveModel                   : effectiveModel,
            Title                            : title,
            ProjectId                        : projectId,
            ProjectAssignmentState           : projectAssignment,
            ModelSelections                  : modelSelections,
            LegacyPermissionSelection        : legacyPermission,
            PermissionSelectionV2            : permissionV2,
            PermissionMigration              : permissionMigration,
            TurnCount                        : turns.Count,
            RunCount                         : runsById.Count,
            CanonicalMessages                : messages,
            EffectiveCanonicalMessages       : effectiveChatMessages,
            HasCompactionState               : latestCheckpoint.HasState,
            FoldStartMessageIndex            : latestCheckpoint.FoldStartMessageIndex,
            FoldEndMessageIndex              : latestCheckpoint.FoldEndMessageIndex,
            CheckpointModelSelectionRevision : latestCheckpoint.ModelSelectionRevision,
            CompactionSummary                : latestCheckpoint.HasState ? latestCheckpoint.State?.Summary : null,
            RetainedUserMessages             : latestCheckpoint.HasState && latestCheckpoint.State is not null
                                                   ? latestCheckpoint.State.RetainedUserMessages
                                                   : [],
            Amendments                       : amendments.Values.ToArray(),
            WorkItems                        : workItems.Values.ToArray(),
            ProjectInstructions              : projectInstructions,
            ImageObservations                : imageObservations.Values.ToArray(),
            NeedsInspection                  : needsInspection,
            RewoundTail                      : rewoundTail,
            PermissionMigrationPending       : permMigrationPending,
            ToolSummaries                    : toolSummaries,
            HistoryRows                      : historyRows);

        return new TargetContractMappedResult(
            snapshot, converter, allEmittedFacts, finalizedToolFacts, acknowledgedThroughCommitPosition,
            timelineStore, contentStore, observedKinds, checkpoints, audits.Select(a => a.Record).ToArray(),
            grantEvents, imageInputs.Values.ToArray(), usage);
    }
}
