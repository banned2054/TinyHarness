using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>严格扫描 JSONL 会话日志并恢复内存投影。</para>
///     <para>Strictly scans JSONL session logs into an in-memory projection.</para>
/// </summary>
public static class SessionStoreReader
{
    public const int MaxJsonDepth = 32;

    public static async Task<PersistedSession?> ReadAsync(
        string directory, string sessionId, CancellationToken cancellationToken)
    {
        // 迁移后的删除墓碑优先于日志存在性：崩溃窗口里日志可能仍在，但删除意图已提交，续聊与恢复必须拒绝。
        var deleted = await SessionStoreTombstoneStore.TryLoadForReadsAsync(directory, cancellationToken)
                                                      .ConfigureAwait(false);
        if (deleted is not null && deleted.Contains(sessionId.ToLowerInvariant()))
            throw new SessionStoreException($"Session '{sessionId}' has been deleted and cannot be reopened.");
        var persisted  = await ReadLogAsync(directory, sessionId, cancellationToken).ConfigureAwait(false);
        var placements = await SessionPlacementOverlay.LoadAsync(directory, cancellationToken).ConfigureAwait(false);
        return SessionPlacementOverlay.Apply(persisted, placements);
    }

    /// <summary>
    ///     <para>
    ///         只读取日志自身的严格投影，不解析迁移权威、不叠加业务库归属；仅迁移导入器用它读取仍以旧文件为权威的
    ///         来源，生产调用方一律走 <see cref="ReadAsync" />。
    ///     </para>
    ///     <para>
    ///         Reads only the log's own strict projection without resolving the migration authority or overlaying the
    ///         business placement; only the migration importer uses it to read sources still authoritative as legacy
    ///         files, while every production caller goes through <see cref="ReadAsync" />.
    ///     </para>
    /// </summary>
    internal static Task<PersistedSession?> ReadLogProjectionAsync(
        string directory, string sessionId, CancellationToken cancellationToken) =>
        ReadLogAsync(directory, sessionId, cancellationToken);


    /// <summary>
    ///     <para>
    ///         读取一份日志的严格投影，不叠加业务库归属；缺失返回 null，损坏与超限按既有异常抛出。
    ///     </para>
    ///     <para>
    ///         Reads one log's strict projection without the business-database placement overlay; null when absent, with
    ///         damage and size violations surfacing as the existing exceptions.
    ///     </para>
    /// </summary>
    private static async Task<PersistedSession?> ReadLogAsync(
        string directory, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new SessionStoreException($"'{sessionId}' is not a valid session id.");
        sessionId = sessionId.ToLowerInvariant();
        var path = Path.Combine(directory, sessionId + SessionLogFormat.LogFileSuffix);
        SessionStorePaths.EnsureStoreLeaf(directory, path);
        if (!File.Exists(path)) return null;
        var length = new FileInfo(path).Length;
        if (length > SessionLogFormat.MaxLogBytes)
            throw new SessionStoreException($"Session log '{path}' exceeds " +
                                            $"the {SessionLogFormat.MaxLogBytes:N0}-byte limit.");

        var builder = new ProjectionBuilder(sessionId, path);
        SessionStorePaths.EnsureStoreLeaf(directory, path);
        var scan = await SessionLogScanner.ScanAsync(path, sessionId, length, null, false,
                                                     (batch, _) =>
                                                     {
                                                         builder.Apply(batch);
                                                         return ValueTask.CompletedTask;
                                                     }, cancellationToken).ConfigureAwait(false);
        return builder.Build(scan.LastSequence);
    }

    internal sealed class ProjectionBuilder(string sessionId, string logPath)
    {
        private readonly Dictionary<string, RunAmendment> _amendments = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PersistedToolCallRecord> _completedToolFacts = new(StringComparer.Ordinal);
        private readonly List<PersistedMessage> _messages = [];
        private readonly List<SessionModelSelection> _modelSelections = [];
        private readonly List<ProjectInstructionRecord> _projectInstructionRecords = [];
        private readonly List<PersistedTurn> _turns = [];
        private readonly Dictionary<Guid, SessionImageInputFact> _imageInputs = [];
        private readonly Dictionary<Guid, SessionImageObservation> _imageObservations = [];
        private readonly HashSet<Guid> _canonicalImageInputs = [];
        private readonly HashSet<Guid> _displayedImageInputs = [];
        private readonly HashSet<string> _unknownSideEffectCalls = new(StringComparer.Ordinal);
        private readonly Dictionary<string, SessionWorkItem> _workItems = new(StringComparer.Ordinal);
        private          long _acknowledgedThroughSequence;
        private          SessionLogCheckpoint? _checkpoint;

        private (string Id, long Sequence, string TurnId, string RunId, string Revision, int DocumentCount)?
            _expectedInstructionHistory;

        private SessionLogIdentity?           _identity;
        private DateTimeOffset                _lastActivityUtc;
        private PermissionMigrationRecord?    _permissionMigration;
        private LegacyPermissionSelection?    _permissionSelection;
        private SessionPermissionSelectionV2? _permissionSelectionV2;
        private SessionProjectAssignmentState _projectAssignmentState;
        private string?                       _projectId;
        private SessionLogSessionState?       _state;
        private SessionTitle                  _title = new();
        private DateTimeOffset                _updatedUtc;

        /// <summary>
        ///     <para>
        ///         /1 与 /2 选择共享的连续修订链尾；两种 kind 混用同一条链，迁移记录不占用修订。
        ///     </para>
        ///     <para>
        ///         The contiguous revision-chain tail shared by /1 and /2 selections; migration records occupy
        ///         no revision on it.
        ///     </para>
        /// </summary>
        private long LatestPermissionRevision() =>
            Math.Max(_permissionSelection?.Revision ?? 0, _permissionSelectionV2?.Revision ?? 0);

        public void Apply(SessionLogBatch batch)
        {
            _updatedUtc = batch.WrittenUtc;
            // 归属与命名维护不构成对话活动，避免后台任务改变侧栏排序。
            if (batch.Records.Any(record => record.Kind is not ("project-binding" or "project-assignment" or
                                                                "project-unassignment" or "session-title")))
                _lastActivityUtc = batch.WrittenUtc;
            for (var recordIndex = 0; recordIndex < batch.Records.Count; recordIndex++)
            {
                var record = batch.Records[recordIndex];
                if (_expectedInstructionHistory is not null && record.Kind != "history")
                    throw new SessionStoreException($"Session '{sessionId}' is missing " +
                                                    $"the history item bound to a project-instructions record.");
                switch (record.Kind)
                {
                    case "session-title" :
                        var title = Read<SessionTitle>(record.Payload, SessionLogJsonContext.Default.SessionTitle);
                        title.Validate();
                        // 标题语义与列表摘要一致：最后一条非空名称胜出，待生成标记不清除已保存名称。
                        // Kept identical to the list summary: the last non-null name wins and pending markers never clear a saved name.
                        if (title.Name is not null) _title = title;
                        break;
                    case "history" :
                        var history = Read<SessionHistoryItem>(record.Payload,
                                                               SessionHistoryJsonContext.Default.SessionHistoryItem);
                        if (history.SessionId != sessionId ||
                            history.Id        != record.Id ||
                            history.Sequence  != batch.Sequence)
                            throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                            $"an unbound history item at sequence {batch.Sequence}.");
                        ApplyHistory(history);
                        break;
                    case "audit" :
                        var audit = record.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)
                                 ?? throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                                    "an empty audit record.");
                        if (string.IsNullOrWhiteSpace(audit.Kind) || string.IsNullOrWhiteSpace(audit.RunId))
                            throw new SessionStoreException($"Session '{sessionId}' contains an invalid audit record.");
                        break;
                    case "identity" :
                        if (_identity is not null || batch.Sequence != 1)
                            throw new SessionStoreException($"Session '{sessionId}' has a duplicate " +
                                                            "or misplaced identity record.");
                        _identity = Read<SessionLogIdentity>(record.Payload,
                                                             SessionLogJsonContext.Default.SessionLogIdentity);
                        if (_identity.Id != sessionId || _identity.Model is null)
                            throw new SessionStoreException($"Session log identity '{_identity.Id}' " +
                                                            $"does not match file session '{sessionId}'.");
                        break;
                    case "user-input" :
                        var inputFact = Read(record.Payload, SessionImageJsonContext.Default.SessionImageInputFact);
                        if (inputFact.ModelEpoch != (_modelSelections.LastOrDefault()?.ContinuationEpoch ?? 0) ||
                            !_imageInputs.TryAdd(inputFact.Input.Id, inputFact))
                            throw new SessionStoreException($"Session '{sessionId}' repeats an image input ID or has an invalid image target.");
                        break;
                    case SessionImageObservation.Kind :
                        var observation = SessionImageObservation.Read(record.Payload);
                        if (!_turns.Any(turn => turn.Runs.Any(run => run.Id == observation.RunId)) ||
                            observation.Images.Any(image => !_canonicalImageInputs.Contains(image.InputId) ||
                                !_imageInputs[image.InputId].Input.Attachments.Any(attachment =>
                                    attachment.Id == image.ImageId && attachment.Sha256 == image.Sha256 &&
                                    attachment.Number == image.Number)) ||
                            (_imageObservations.TryGetValue(observation.Id, out var previousObservation) &&
                             (previousObservation.Status != ImageObservationStatus.Unknown ||
                              previousObservation.Key != observation.Key ||
                              previousObservation.RunId != observation.RunId ||
                              previousObservation.ToolCallId != observation.ToolCallId ||
                              previousObservation.McpInvocationId != observation.McpInvocationId ||
                              previousObservation.McpMapping != observation.McpMapping)))
                            throw new SessionStoreException("Image observation has inconsistent run or source identity.");
                        _imageObservations[observation.Id] = observation;
                        break;
                    case "turn" :
                        var turn = Read<SessionLogTurn>(record.Payload, SessionLogJsonContext.Default.SessionLogTurn);
                        if (_turns.Any(t => t.Id == turn.Id))
                            throw new SessionStoreException($"Session '{sessionId}' repeats turn id '{turn.Id}'.");
                        _turns.Add(new PersistedTurn
                        {
                            Id = turn.Id, UserInput = turn.UserInput, CreatedUtc = turn.CreatedUtc,
                            ImageInput = turn.ImageInputId is { } inputId ? _imageInputs[inputId] : null
                        });
                        break;
                    case "permission-selection" :
                        // /1 与 /2 共用 kind 且共享一条连续修订链；迁移记录不占用链上修订。
                        if (SessionLogFormat.ReadSchemaName(record.Payload) ==
                            SessionPermissionSelectionV2.CurrentSchema)
                        {
                            var selectionV2 = Read<SessionPermissionSelectionV2>(record.Payload,
                                     PermissionPersistenceJsonContext.Default
                                                                     .SessionPermissionSelectionV2);
                            selectionV2.Validate();
                            if (selectionV2.Revision != LatestPermissionRevision() + 1)
                                throw new SessionStoreException("Permission selection revisions must be contiguous.");
                            _permissionSelectionV2 = selectionV2;
                            break;
                        }

                        var permission = Read<LegacyPermissionSelection>(record.Payload,
                                                                         PermissionPersistenceJsonContext
                                                                            .Default.LegacyPermissionSelection);
                        permission.Validate();
                        if (permission.Revision != LatestPermissionRevision() + 1)
                            throw new SessionStoreException("Permission selection revisions must be contiguous.");
                        _permissionSelection = permission;
                        break;
                    case "permission-migration" :
                        // 迁移记录与其伴随的 /2 选择共享同一修订号，先后顺序不固定：允许等于当前链尾
                        // 或链尾 +1，其余一律拒绝；每个会话至多一条迁移记录。
                        var migration = Read<PermissionMigrationRecord>(record.Payload,
                                                                        PermissionPersistenceJsonContext.Default
                                                                           .PermissionMigrationRecord);
                        migration.Validate();
                        if (_permissionMigration is not null)
                            throw new SessionStoreException($"Session '{sessionId}' repeats " +
                                                            $"its permission migration record.");
                        var latestRevision = LatestPermissionRevision();
                        if (migration.Revision != latestRevision && migration.Revision != latestRevision + 1)
                            throw new SessionStoreException("A permission migration record must " +
                                                            "share its companion selection's revision.");
                        _permissionMigration = migration;
                        break;
                    case "permission-grant-event" :
                        // 授权事件是追加型审计事实：严格校验但不重建会话状态（恢复不重建可执行授权）。
                        Read<PermissionGrantEventRecord>(record.Payload,
                                                         PermissionPersistenceJsonContext.Default
                                                            .PermissionGrantEventRecord).Validate();
                        break;
                    case "model-selection" :
                        var selection =
                            Read<SessionModelSelection>(record.Payload,
                                                        SessionLogJsonContext.Default.SessionModelSelection);
                        selection.Validate();
                        var previousSelection = _modelSelections.LastOrDefault();
                        // /2 记录显式携带前驱并须与链上一致；/1 旧记录无前驱字段，按修订连续性推导。
                        if (!selection.IsLegacySchema &&
                            selection.PreviousRevision != (previousSelection?.Revision ?? 0))
                            throw new SessionStoreException("Invalid model selection predecessor revision.");
                        var identityChanged = (previousSelection?.Model ?? _identity?.Model) != selection.Model;
                        var previousEpoch   = previousSelection?.ContinuationEpoch          ?? 0;
                        var previousStart   = previousSelection?.ReasoningStartMessageIndex ?? 0;
                        if (selection.Revision != (previousSelection?.Revision ?? 0) + 1 ||
                            (selection.MessageBoundary != _messages.Count &&
                             !(previousSelection is null && !identityChanged && selection.MessageBoundary == 0)) ||
                            (identityChanged && selection.ContinuationEpoch != previousEpoch + 1)                ||
                            (!identityChanged && selection.ContinuationEpoch != previousEpoch &&
                             selection.ContinuationEpoch                     != previousEpoch + 1) ||
                            selection.ReasoningStartMessageIndex !=
                            (selection.ContinuationEpoch == previousEpoch ? previousStart : _messages.Count) ||
                            (_messages.Count > 0 &&
                             ChatHistoryInvariants.LastCompleteBoundary(_messages.Select(ToChatMessage).ToArray()) !=
                             _messages.Count))
                            throw new SessionStoreException("Invalid model selection revision or protocol boundary.");
                        _modelSelections.Add(selection);
                        break;
                    case "run" :
                        var run   = Read<SessionLogRun>(record.Payload, SessionLogJsonContext.Default.SessionLogRun);
                        var index = _turns.FindIndex(t => t.Id == run.TurnId);
                        if (index < 0)
                            throw new
                                SessionStoreException($"Session '{sessionId}' references an unknown turn '{run.TurnId}'.");
                        var oldTurn  = _turns[index];
                        var runs     = oldTurn.Runs.ToList();
                        var runIndex = runs.FindIndex(r => r.Id == run.Run.Id);
                        if (runIndex                             < 0
                                ? run.Run.ModelSelectionRevision != _modelSelections.LastOrDefault()?.Revision
                                : run.Run.ModelSelectionRevision != runs[runIndex].ModelSelectionRevision)
                            throw new SessionStoreException("A run has an unknown or changed model selection.");
                        ReconcileRun(run.TurnId, run.Run, runIndex < 0 ? null : runs[runIndex]);
                        if (runIndex < 0) runs.Add(run.Run);
                        else runs[runIndex] = run.Run;
                        _turns[index] = oldTurn with { Runs = runs };
                        if (run.Run.ToolCalls is not null)
                            foreach (var call in run.Run.ToolCalls)
                            {
                                var key = UnknownCallKey(run.TurnId, run.Run.Id, call.InvocationId, call.CallId);
                                if (call is
                                    {
                                        SideEffects: true, State: nameof(ToolCallExecutionState.UnknownResult)
                                    } &&
                                    batch.Sequence > _acknowledgedThroughSequence)
                                    _unknownSideEffectCalls.Add(key);
                                else if (call.State is nameof(ToolCallExecutionState.ConfirmedResult) or
                                                       nameof(ToolCallExecutionState.KnownNotStarted))
                                    _unknownSideEffectCalls.Remove(key);
                            }

                        break;
                    case "message" :
                        var message = Read<SessionLogMessage>(record.Payload,
                                                              SessionLogJsonContext.Default.SessionLogMessage).Message;
                        if (message is null)
                            throw new SessionStoreException($"Session '{sessionId}' contains a " +
                                                            $"null canonical message.");
                        try
                        {
                            message.ValidateTextItems();
                        }
                        catch (InvalidDataException ex)
                        {
                            throw new SessionStoreException($"Session '{sessionId}' contains invalid " +
                                                            $"text items: {ex.Message}", ex);
                        }

                        if (message.ImageInputId is { } messageInputId)
                        {
                            if (message.Role != nameof(ChatRole.User) ||
                                !_imageInputs.TryGetValue(messageInputId, out var messageInput) ||
                                message.Content != messageInput.ValidateAndGetText() ||
                                messageInput.TurnId != _turns.LastOrDefault()?.Id ||
                                (messageInput.AmendmentId is { } sourceAmendment &&
                                 (!_amendments.TryGetValue(sourceAmendment, out var accepted) ||
                                  accepted.ImageInputId != messageInputId)) ||
                                !_canonicalImageInputs.Add(messageInputId))
                                throw new SessionStoreException($"Session '{sessionId}' has an invalid canonical image input.");
                            message = message with { ImageInput = messageInput };
                        }
                        _messages.Add(message);
                        break;
                    case "run-amendment" :
                        var amendment = Read<RunAmendment>(record.Payload, SessionLogJsonContext.Default.RunAmendment);
                        amendment.Validate();
                        if (amendment.ImageInputId is { } amendmentInputId)
                        {
                            if (!_imageInputs.TryGetValue(amendmentInputId, out var itemInput) ||
                                itemInput.AmendmentId != amendment.Id ||
                                itemInput.TurnId != amendment.TurnId ||
                                itemInput.ValidateAndGetText() != amendment.Text ||
                                amendment.DisplayText != amendment.Text)
                                throw new SessionStoreException("An amendment has no matching user-input fact.");
                            amendment = amendment with { ImageInput = itemInput };
                        }
                        if (_turns.Where(turn => turn.Id == amendment.TurnId).SelectMany(turn => turn.Runs)
                                  .All(run => run.Id     != amendment.RunId))
                            throw new SessionStoreException("An amendment references an unknown run.");
                        if (_amendments.TryGetValue(amendment.Id, out var priorAmendment))
                        {
                            if (priorAmendment.CanonicalMessageIndex is not null ||
                                amendment.CanonicalMessageIndex is null          ||
                                priorAmendment with { CanonicalMessageIndex = amendment.CanonicalMessageIndex } !=
                                amendment)
                                throw new SessionStoreException("An amendment was rewritten or " +
                                                                "applied more than once.");
                        }
                        else if (amendment.CanonicalMessageIndex is not null)
                        {
                            throw new SessionStoreException("An applied amendment lacks its acceptance record.");
                        }

                        if (amendment.CanonicalMessageIndex is { } amendmentIndex &&
                            (amendmentIndex                    >= _messages.Count       ||
                             _messages[amendmentIndex].Role    != nameof(ChatRole.User) ||
                             _messages[amendmentIndex].Content != amendment.Text        ||
                             _messages[amendmentIndex].ImageInputId != amendment.ImageInputId ||
                             ChatHistoryInvariants.LastCompleteBoundary(_messages.Select(ToChatMessage).ToArray()) !=
                             _messages.Count))
                            throw new SessionStoreException("An amendment is not bound to its canonical user message.");
                        _amendments[amendment.Id] = amendment;
                        break;
                    case "work-item" :
                        var item = Read<SessionWorkItem>(record.Payload, SessionLogJsonContext.Default.SessionWorkItem);
                        item.Validate();
                        if (_turns.All(turn => turn.Id                             != item.SourceTurnId) ||
                            _turns.SelectMany(turn => turn.Runs).All(run => run.Id != item.UpdatedRunId) ||
                            item.EvidenceMessageIndexes.Any(index => index                 >= _messages.Count ||
                                                                     _messages[index].Role != nameof(ChatRole.Tool)))
                            throw new SessionStoreException("A work item has an unknown source or evidence reference.");
                        if (_workItems.TryGetValue(item.Id, out var priorItem))
                        {
                            if (priorItem.SourceTurnId != item.SourceTurnId || item.Revision != priorItem.Revision + 1)
                                throw new SessionStoreException("A work item does not continue " +
                                                                "its source and revision chain.");
                        }
                        else if (item.Revision != 1 || _workItems.Count >= 128)
                        {
                            throw new SessionStoreException("Invalid initial work-item revision " +
                                                            "or too many work items.");
                        }

                        _workItems[item.Id] = item;
                        break;
                    case "project-instructions" :
                        ApplyProjectInstructions(Read<ProjectInstructionRecord>(record.Payload,
                                                                                    SessionLogJsonContext.Default
                                                                                       .ProjectInstructionRecord),
                                                 batch.Sequence, recordIndex,
                                                 batch.Records.Count);
                        break;
                    case "compaction-checkpoint" :
                        _checkpoint =
                            Read<SessionLogCheckpoint>(record.Payload,
                                                       SessionLogJsonContext.Default.SessionLogCheckpoint);
                        if (_checkpoint.ModelSelectionRevision is { } checkpointRevision &&
                            _modelSelections.All(selection => selection.Revision != checkpointRevision))
                            throw new SessionStoreException("A compaction checkpoint references " +
                                                            "an unknown model selection.");
                        break;
                    case "session-state" :
                        _state = Read<SessionLogSessionState>(record.Payload,
                                                              SessionLogJsonContext.Default.SessionLogSessionState);
                        if (_state.InspectionAcknowledgedUtc is not null)
                        {
                            _unknownSideEffectCalls.Clear();
                            _acknowledgedThroughSequence = batch.Sequence;
                        }

                        break;
                    case "project-binding" :
                        string boundProjectId;
                        try
                        {
                            boundProjectId = SessionLogProjectBinding.Parse(record.Payload);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or JsonException)
                        {
                            throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                            $"an invalid project-binding record: {ex.Message}", ex);
                        }

                        if (_projectId is not null ||
                            _projectAssignmentState != SessionProjectAssignmentState.PendingInitialization)
                            throw new SessionStoreException($"Session '{sessionId}' repeats or " +
                                                            $"conflicts with project assignment '{_projectAssignmentState}'; " +
                                                            $"ownership is assigned exactly once.");
                        _projectId              = boundProjectId;
                        _projectAssignmentState = SessionProjectAssignmentState.Project;
                        break;
                    case "project-assignment" :
                        try
                        {
                            SessionLogProjectAssignment.ValidateNoProject(record.Payload);
                        }
                        catch (InvalidDataException ex)
                        {
                            throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                            $"an invalid project-assignment record: {ex.Message}", ex);
                        }

                        if (_projectId is not null ||
                            _projectAssignmentState != SessionProjectAssignmentState.PendingInitialization)
                            throw new SessionStoreException($"Session '{sessionId}' has a conflicting " +
                                                            "or duplicate explicit no-project assignment.");
                        _projectAssignmentState = SessionProjectAssignmentState.NoProject;
                        break;
                    case "project-unassignment" :
                        string unassignedProjectId;
                        try
                        {
                            unassignedProjectId = SessionLogProjectUnassignment.Parse(record.Payload);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or JsonException)
                        {
                            throw new SessionStoreException($"Session '{sessionId}' contains an invalid " +
                                                            $"project-unassignment record: {ex.Message}", ex);
                        }

                        if (_projectAssignmentState != SessionProjectAssignmentState.Project ||
                            _projectId              != unassignedProjectId)
                            throw new SessionStoreException($"Session '{sessionId}' contains a project-unassignment " +
                                                            "record that does not match its current project.");
                        _projectId              = null;
                        _projectAssignmentState = SessionProjectAssignmentState.NoProject;
                        break;
                    default :
                        throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                        $"unknown required record kind '{record.Kind}'.");
                }
            }

            if (_expectedInstructionHistory is not null)
                throw new SessionStoreException($"Session '{sessionId}' ends a batch " +
                                                $"without the history item bound to a project-instructions record.");
        }

        public PersistedSession Build(long sequence)
        {
            if (_identity?.Model is null)
                throw new SessionStoreException($"Session '{sessionId}' has no valid identity record.");
            var checkpoint            = _checkpoint ?? new SessionLogCheckpoint(null, false, -1, 0);
            var hasUnknownSideEffects = _unknownSideEffectCalls.Count > 0;
            var acknowledged          = _state?.InspectionAcknowledgedUtc;
            var pendingReason = hasUnknownSideEffects
                ? _state?.PendingInspectionReason ??
                  "A side-effect tool has an unknown result; inspect before continuing."
                : _state?.ExecutionIntent == true
                    ? null
                    : acknowledged is not null
                        ? null
                        : _state?.PendingInspectionReason;
            return new PersistedSession
            {
                Id                      = _identity.Id,
                Title                   = _title,
                WorkspaceRoot           = _identity.WorkspaceRoot,
                ProjectId               = _projectId,
                ProjectAssignmentState  = _projectAssignmentState,
                Model                   = _identity.Model,
                ModelSelections         = _modelSelections.ToArray(),
                PermissionSelection     = _permissionSelection,
                PermissionSelectionV2   = _permissionSelectionV2,
                PermissionMigration     = _permissionMigration,
                CreatedUtc              = _identity.CreatedUtc,
                UpdatedUtc              = _updatedUtc,
                LastActivityUtc         = _lastActivityUtc,
                CommitSequence          = sequence,
                PendingInspectionReason = pendingReason,
                InspectionAcknowledgedUtc =
                    hasUnknownSideEffects || _state?.ExecutionIntent == true ? null : acknowledged,
                Turns      = _turns,
                Amendments = _amendments.Values.ToArray(),
                WorkItems  = _workItems.Values.ToArray(),
                ImageObservations = _imageObservations.Values.ToArray(),
                Conversation = new PersistedConversation
                {
                    Messages                         = _messages,
                    State                            = checkpoint.State,
                    HasState                         = checkpoint.HasState,
                    ProjectInstructionRecords        = _projectInstructionRecords,
                    FoldStartMessageIndex            = checkpoint.FoldStartMessageIndex,
                    FoldEndMessageIndex              = checkpoint.FoldEndMessageIndex,
                    CheckpointModelSelectionRevision = checkpoint.ModelSelectionRevision
                }
            };
        }

        /// <summary>
        ///     <para>
        ///         构建首屏所需的轻量元数据投影，不构造完整 <see cref="PersistedSession" /> 或对话正文投影。
        ///     </para>
        ///     <para>
        ///         Builds the lightweight metadata projection needed by the first screen without constructing a full
        ///         <see cref="PersistedSession" /> or the conversation-body projection.
        ///     </para>
        /// </summary>
        /// <param name="sequence">
        ///     <para>本次快照的可靠前缀上界序号。</para>
        ///     <para>The reliable-prefix upper sequence of this snapshot.</para>
        /// </param>
        /// <returns>
        ///     <para>包含标题、模型选择、权限判定输入、图片事实与运行摘要的元数据。</para>
        ///     <para>Metadata containing the title, model selections, permission-verdict inputs, image facts, and run summaries.</para>
        /// </returns>
        /// <exception cref="SessionStoreException">
        ///     <para>缺少有效身份记录时抛出。</para>
        ///     <para>Thrown when the identity record is missing or invalid.</para>
        /// </exception>
        internal SessionCatalogMetadata BuildMetadata(long sequence)
        {
            if (_identity?.Model is null)
                throw new SessionStoreException($"Session '{sessionId}' has no valid identity record.");
            return new SessionCatalogMetadata
            {
                SessionId              = _identity.Id,
                Title                  = _title,
                WorkspaceRoot          = _identity.WorkspaceRoot,
                ProjectId              = _projectId,
                ProjectAssignmentState = _projectAssignmentState,
                Model                  = _identity.Model,
                ModelSelections        = _modelSelections.ToArray(),
                PermissionSelection    = _permissionSelection,
                PermissionSelectionV2  = _permissionSelectionV2,
                PermissionMigration    = _permissionMigration,
                CreatedUtc             = _identity.CreatedUtc,
                CommitSequence         = sequence,
                HasHistoricalRuns      = _turns.Any(turn => turn.Runs.Count > 0),
                LastRunError           = _turns.LastOrDefault()?.Runs.LastOrDefault()?.Error,
                RunRevisions = _turns.SelectMany(turn => turn.Runs)
                                     .Select(run => new SessionRunRevision(run.Id, run.ModelSelectionRevision)).ToArray(),
                ImageInputs       = _imageInputs.ToArray(),
                ImageObservations = _imageObservations.Values.ToArray(),
                WorkItems         = _workItems.Values.ToArray()
            };
        }

        private void ApplyHistory(SessionHistoryItem item)
        {
            if (item.Kind is not (SessionHistoryKind.User or SessionHistoryKind.Process or
                                  SessionHistoryKind.Final or SessionHistoryKind.Tool or
                                  SessionHistoryKind.ProjectInstructions))
                throw new SessionStoreException($"Session '{sessionId}' contains unknown history kind '{item.Kind}'.");
            if (item.ImageInput is { } imageInput &&
                (item.Kind != SessionHistoryKind.User ||
                 !_imageInputs.TryGetValue(imageInput.Id, out var input) ||
                 input.TurnId != item.TurnId ||
                 !input.Input.Matches(imageInput) ||
                 input.ValidateAndGetText() != item.Text ||
                 !_displayedImageInputs.Add(imageInput.Id)))
                throw new SessionStoreException($"Session '{sessionId}' contains an unbound image history item.");
            if (item.Kind == SessionHistoryKind.ProjectInstructions)
            {
                var expected = _expectedInstructionHistory;
                if (string.IsNullOrWhiteSpace(item.TurnId)     ||
                    string.IsNullOrWhiteSpace(item.RunId)      ||
                    string.IsNullOrWhiteSpace(item.Text)       ||
                    _turns.All(turn => turn.Id != item.TurnId) ||
                    _turns.Where(turn => turn.Id == item.TurnId).SelectMany(turn => turn.Runs)
                          .All(run => run.Id     != item.RunId)                                                  ||
                    expected is null                                                                             ||
                    item.Id       != expected.Value.Id                                                           ||
                    item.Sequence != expected.Value.Sequence                                                     ||
                    item.TurnId   != expected.Value.TurnId                                                       ||
                    item.RunId    != expected.Value.RunId                                                        ||
                    !item.Text.Contains($"revision {expected.Value.Revision}", StringComparison.Ordinal)         ||
                    !item.Text.Contains($"{expected.Value.DocumentCount} document(s)", StringComparison.Ordinal) ||
                    (expected.Value.DocumentCount > 0 &&
                     (!item.Text.Contains("source:", StringComparison.Ordinal) ||
                      !item.Text.Contains("(scope:", StringComparison.Ordinal))))
                    throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                    $"an unbound project-instructions history item.");
                _expectedInstructionHistory = null;
                return;
            }

            if (item.Kind != SessionHistoryKind.Tool) return;
            if (string.IsNullOrWhiteSpace(item.RunId)  ||
                string.IsNullOrWhiteSpace(item.CallId) ||
                string.IsNullOrWhiteSpace(item.State))
                throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                "an incomplete terminal tool history item.");

            var callState = item.State switch
            {
                nameof(ToolCallExecutionState.UnknownResult)   => nameof(ToolCallExecutionState.UnknownResult),
                nameof(ToolCallExecutionState.ConfirmedResult) => nameof(ToolCallExecutionState.ConfirmedResult),
                nameof(ToolCallExecutionState.KnownNotStarted) => nameof(ToolCallExecutionState.KnownNotStarted),
                _ => throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                     $"an invalid terminal tool state '{item.State}'.")
            };
            if (item.NotStartedReason is { } notStartedReason &&
                (callState != nameof(ToolCallExecutionState.KnownNotStarted) ||
                 string.IsNullOrWhiteSpace(notStartedReason)))
                throw new SessionStoreException($"Session '{sessionId}' contains an " +
                                                $"invalid not-started reason for call '{item.CallId}'.");
            var turnIndex = _turns.FindIndex(turn => turn.Id == item.TurnId);
            if (turnIndex < 0)
                throw new SessionStoreException($"Session '{sessionId}' history " +
                                                $"references unknown turn '{item.TurnId}'.");
            var turn     = _turns[turnIndex];
            var runs     = turn.Runs.ToList();
            var runIndex = runs.FindIndex(run => run.Id == item.RunId);
            if (runIndex < 0)
                throw new SessionStoreException($"Session '{sessionId}' history references " +
                                                $"unknown run '{item.RunId}'.");
            var run     = runs[runIndex];
            var factKey = UnknownCallKey(item.TurnId, item.RunId, item.InvocationId, item.CallId);
            if (_completedToolFacts.ContainsKey(factKey))
                throw new SessionStoreException($"Session '{sessionId}' contains " +
                                                $"duplicate terminal history for run '{item.RunId}', call '{item.CallId}'.");
            var calls = run.ToolCalls?.ToList() ?? [];
            var callIndex = calls.FindIndex(call => call.InvocationId is not null && item.InvocationId is not null
                                                ? call.InvocationId == item.InvocationId
                                                : call.CallId       == item.CallId);
            var requiresIntent = callState != nameof(ToolCallExecutionState.KnownNotStarted) &&
                                 (item.Capability is null || !ToolCapabilities.IsReadOnly(item.Capability));
            if (callIndex < 0)
            {
                if (requiresIntent)
                    throw new SessionStoreException($"Session '{sessionId}', run '{item.RunId}', "      +
                                                    $"invocation '{item.InvocationId ?? item.CallId}' " +
                                                    $"has an executed side-effect history fact without an execution-intent record.");
                // 拒绝、准备失败及只读调用可能先写终态事实，随后才提交运行的完整记录。
                calls.Add(new PersistedToolCallRecord
                {
                    CallId           = item.CallId,
                    InvocationId     = item.InvocationId,
                    ToolName         = item.ToolName ?? string.Empty,
                    Capability       = item.Capability,
                    SideEffects      = item.Capability is not null && !ToolCapabilities.IsReadOnly(item.Capability),
                    Summary          = item.Summary ?? string.Empty,
                    PreparationError = item.PreparationError,
                    NotStartedReason = item.NotStartedReason,
                    Approval         = item.Approval,
                    State            = callState
                });
                callIndex = calls.Count - 1;
            }
            else if (item.InvocationId is not null && calls[callIndex].InvocationId is not null)
            {
                var call = calls[callIndex];
                if (call.CallId != item.CallId                                        ||
                    (item.ToolName is not null   && call.ToolName   != item.ToolName) ||
                    (item.Capability is not null && call.Capability != item.Capability))
                    throw new SessionStoreException($"Session '{sessionId}', run '{item.RunId}', " +
                                                    $"invocation '{item.InvocationId}' has conflicting tool identity in terminal history.");
                if (requiresIntent && (!call.SideEffects || call.State != nameof(ToolCallExecutionState.UnknownResult)))
                    throw new SessionStoreException($"Session '{sessionId}', run '{item.RunId}', " +
                                                    $"invocation '{item.InvocationId}' has no pending side-effect execution intent.");
            }

            calls[callIndex] = calls[callIndex] with
            {
                State = callState,
                NotStartedReason = item.NotStartedReason
            };
            _completedToolFacts.Add(factKey, calls[callIndex]);
            var key = factKey;
            switch (callState)
            {
                case nameof(ToolCallExecutionState.UnknownResult) when calls[callIndex].SideEffects &&
                                                                       item.Sequence > _acknowledgedThroughSequence :
                    _unknownSideEffectCalls.Add(key);
                    break;
                case nameof(ToolCallExecutionState.ConfirmedResult) or
                     nameof(ToolCallExecutionState.KnownNotStarted) :
                    _unknownSideEffectCalls.Remove(key);
                    break;
            }

            runs[runIndex] = run with
            {
                ToolCalls = calls,
                NeedsInspection = calls.Any(call => call is
                {
                    SideEffects: true, State: nameof(ToolCallExecutionState.UnknownResult)
                })
            };
            _turns[turnIndex] = turn with { Runs = runs };
        }

        private void ApplyProjectInstructions(
            ProjectInstructionRecord instructionRecord, long sequence, int recordIndex, int recordCount)
        {
            if (instructionRecord is null                                             ||
                instructionRecord.Schema != "tinyharness.project-instructions/1"      ||
                instructionRecord.Action is not ("rules-applied" or "scopes-tracked") ||
                string.IsNullOrWhiteSpace(instructionRecord.Revision)                 ||
                string.IsNullOrWhiteSpace(instructionRecord.TurnId)                   ||
                string.IsNullOrWhiteSpace(instructionRecord.RunId)                    ||
                string.IsNullOrWhiteSpace(instructionRecord.Reason)                   ||
                instructionRecord.Snapshot is null)
                throw InvalidProjectInstruction("record has a missing or unsupported required field");

            ValidateProjectInstructionSnapshot(instructionRecord.Snapshot,
                                               instructionRecord.Action == "rules-applied");
            if (!string.Equals(instructionRecord.Revision, instructionRecord.Snapshot.Revision,
                               StringComparison.Ordinal))
                throw InvalidProjectInstruction("record revision does not match the snapshot revision");

            if (_turns.All(turn => turn.Id != instructionRecord.TurnId) ||
                _turns.Where(turn => turn.Id == instructionRecord.TurnId).SelectMany(turn => turn.Runs)
                      .All(run => run.Id     != instructionRecord.RunId))
                throw InvalidProjectInstruction("record references an unknown turn or run");

            try
            {
                var previousInstructionRecord = _projectInstructionRecords.LastOrDefault();
                if (instructionRecord.Action == "scopes-tracked")
                {
                    if (previousInstructionRecord is null || instructionRecord.Snapshot.Documents.Count != 0)
                        throw InvalidProjectInstruction("scopes-tracked must reference " +
                                                        "an existing revision and omit document bodies");
                    instructionRecord = instructionRecord with
                    {
                        Snapshot = instructionRecord.Snapshot with
                        {
                            Documents = previousInstructionRecord.Snapshot.Documents
                        }
                    };
                    ValidateProjectInstructionSnapshot(instructionRecord.Snapshot, true);
                }

                var prior = previousInstructionRecord;
                switch (instructionRecord.Action)
                {
                    case "rules-applied" :
                        if (prior is null
                                ? instructionRecord.PreviousRevision is not null
                                : !string.Equals(instructionRecord.PreviousRevision, prior.Revision,
                                                 StringComparison.Ordinal) ||
                                  string.Equals(instructionRecord.Revision, prior.Revision, StringComparison.Ordinal))
                            throw InvalidProjectInstruction("revision does not continue the previous revision chain");
                        if (instructionRecord.CanonicalMessageIndex is not { } messageIndex ||
                            messageIndex < 0                                                ||
                            messageIndex >= _messages.Count)
                            throw InvalidProjectInstruction("record has an invalid canonical message index");
                        var message  = _messages[messageIndex];
                        var rendered = ProjectInstructionRenderer.Render(instructionRecord.Snapshot);
                        var priorMessageIndex = _projectInstructionRecords
                                               .Where(existing => existing.Action == "rules-applied")
                                               .Select(existing => existing.CanonicalMessageIndex ?? -1)
                                               .DefaultIfEmpty(-1).Max();
                        if (message.Role    != nameof(ChatRole.User) ||
                            message.Content != rendered              ||
                            messageIndex    <= priorMessageIndex     ||
                            ChatHistoryInvariants.LastCompleteBoundary(_messages.Select(ToChatMessage).ToArray()) !=
                            _messages.Count)
                            throw InvalidProjectInstruction("record is not bound to " +
                                                            "its exact canonical user message outside a tool group");
                        if (recordIndex + 1 >= recordCount)
                            throw InvalidProjectInstruction("record cannot be bound to " +
                                                            "its history item in the same batch");
                        _expectedInstructionHistory =
                            ($"{sessionId}:{sequence:D20}:{recordIndex + 1:D4}", sequence,
                             instructionRecord.TurnId, instructionRecord.RunId, instructionRecord.Revision,
                             instructionRecord.Snapshot.Documents.Count);
                        break;
                    case "scopes-tracked" :
                        if (prior is null                                                                        ||
                            instructionRecord.CanonicalMessageIndex is not null                                  ||
                            !string.Equals(instructionRecord.Revision, prior.Revision, StringComparison.Ordinal) ||
                            !string.Equals(instructionRecord.PreviousRevision, prior.Revision,
                                           StringComparison.Ordinal)                                  ||
                            instructionRecord.Snapshot.RenderedHash    != prior.Snapshot.RenderedHash ||
                            instructionRecord.Snapshot.RendererVersion != prior.Snapshot.RendererVersion)
                            throw InvalidProjectInstruction("scopes-tracked must " +
                                                            "reference the current revision without a message binding");
                        break;
                    default :
                        throw InvalidProjectInstruction($"contains unknown action '{instructionRecord.Action}'");
                }
            }
            catch (SessionStoreException)
            {
                throw;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                                             FormatException or OverflowException)
            {
                throw InvalidProjectInstruction($"contains invalid data: {ex.Message}", ex);
            }

            _projectInstructionRecords.Add(instructionRecord);
        }

        private void ValidateProjectInstructionSnapshot(ProjectInstructionSnapshot snapshot, bool validateRenderer)
        {
            if (snapshot is null)
                throw InvalidProjectInstruction("snapshot is null");
            if (snapshot.Documents is null || snapshot.ProbedDirectories is null)
                throw InvalidProjectInstruction("snapshot documents or probed-directories collection is null");
            if (string.IsNullOrWhiteSpace(snapshot.Revision)             ||
                string.IsNullOrWhiteSpace(snapshot.DiscoveryFingerprint) ||
                string.IsNullOrWhiteSpace(snapshot.RenderedHash)         ||
                string.IsNullOrWhiteSpace(snapshot.RendererVersion))
                throw InvalidProjectInstruction("snapshot has a missing revision, " +
                                                "fingerprint, rendered hash, or renderer version");

            foreach (var directory in snapshot.ProbedDirectories)
            {
                if (directory is null)
                    throw InvalidProjectInstruction("snapshot contains a null probed directory");
                ValidateRelativePath(directory, "probed directory", true);
            }

            var contentVerifier = validateRenderer && snapshot.Documents.Count > 0
                ? new ProjectInstructionContentVerifier()
                : null;
            foreach (var document in snapshot.Documents)
            {
                if (document is null)
                    throw InvalidProjectInstruction("snapshot contains a null document");
                if (string.IsNullOrWhiteSpace(document.SourcePath)     ||
                    string.IsNullOrWhiteSpace(document.ScopeDirectory) ||
                    document.Content is null                           ||
                    string.IsNullOrWhiteSpace(document.ContentHash)    ||
                    document.ByteCount < 0)
                    throw InvalidProjectInstruction("snapshot document has a null or " +
                                                    "invalid source, scope, content, hash, or byte count");

                ValidateRelativePath(document.SourcePath, "source path");
                ValidateRelativePath(document.ScopeDirectory, "scope directory", true);
                if (!string.Equals(Path.GetFileName(document.SourcePath), "AGENTS.md",
                                   OperatingSystem.IsWindows()
                                       ? StringComparison.OrdinalIgnoreCase
                                       : StringComparison.Ordinal))
                    throw InvalidProjectInstruction($"source '{document.SourcePath}' does not name AGENTS.md");
                var sourceDirectory = Path
                                     .GetDirectoryName(document.SourcePath.Replace('/', Path.DirectorySeparatorChar))
                                    ?.Replace(Path.DirectorySeparatorChar, '/');
                if (string.IsNullOrEmpty(sourceDirectory)) sourceDirectory = ".";
                if (!string.Equals(sourceDirectory, document.ScopeDirectory, StringComparison.Ordinal))
                    throw
                        InvalidProjectInstruction($"source '{document.SourcePath}' does not match scope '{document.ScopeDirectory}'");

                if (document.ContentHash.Length != 64 || !document.ContentHash.All(char.IsAsciiHexDigit))
                    throw InvalidProjectInstruction($"source '{document.SourcePath}' " +
                                                    "has a malformed SHA-256 content hash");

                try
                {
                    if (!ProjectInstructionContentVerifier.Matches(document, int.MaxValue, contentVerifier))
                        throw InvalidProjectInstruction($"source '{document.SourcePath}' does not match " +
                                                        "its raw-byte hash or byte count");
                }
                catch (EncoderFallbackException ex)
                {
                    throw InvalidProjectInstruction($"source '{document.SourcePath}' contains invalid UTF-16 text", ex);
                }
            }

            if (!validateRenderer) return;
            try
            {
                ProjectInstructionRenderer.Validate(snapshot, contentVerifier);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException or
                                             FormatException or OverflowException)
            {
                throw InvalidProjectInstruction($"snapshot validation failed: {ex.Message}", ex);
            }
        }

        private SessionStoreException InvalidProjectInstruction(string detail, Exception? innerException = null)
        {
            var message = $"Session '{sessionId}' log '{logPath}' contains " +
                          $"invalid project-instructions data: {detail}.";
            return innerException is null
                ? new SessionStoreException(message)
                : new SessionStoreException(message, innerException);
        }

        private void ValidateRelativePath(string path, string field, bool allowRoot = false)
        {
            if (!ProjectInstructionRenderer.IsNormalizedRelativePath(path, allowRoot))
                throw InvalidProjectInstruction($"{field} '{path}' is not a normalized workspace-relative path");
        }

        /// <summary>
        ///     <para>将后续运行记录与权威终态事实对账，拒绝降级、改名或遗漏已完成调用。</para>
        ///     <para>Reconciles later run records with authoritative terminal facts, rejecting downgrade, renaming, or omission.</para>
        /// </summary>
        private void ReconcileRun(string turnId, PersistedRun incoming, PersistedRun? previous)
        {
            var invocationIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in incoming.ToolCalls ?? [])
            {
                if (call.InvocationId is null) continue;
                if (string.IsNullOrWhiteSpace(call.InvocationId) || !invocationIds.Add(call.InvocationId))
                    throw new SessionStoreException($"Session '{sessionId}', " +
                                                    $"run '{incoming.Id}' repeats or omits an invocation identity.");
                var key = UnknownCallKey(turnId, incoming.Id, call.InvocationId, call.CallId);
                if (!_completedToolFacts.TryGetValue(key, out var terminal)) continue;
                if (call.State            != terminal.State       ||
                    call.CallId           != terminal.CallId      ||
                    call.ToolName         != terminal.ToolName    ||
                    call.Capability       != terminal.Capability  ||
                    call.SideEffects      != terminal.SideEffects ||
                    call.NotStartedReason != terminal.NotStartedReason)
                    throw new SessionStoreException($"Session '{sessionId}', run '{incoming.Id}', " +
                                                    $"invocation '{call.InvocationId}' contradicts its terminal history fact.");
            }

            foreach (var call in previous?.ToolCalls ?? [])
                if (call.InvocationId is not null              &&
                    !invocationIds.Contains(call.InvocationId) &&
                    _completedToolFacts.ContainsKey(UnknownCallKey(turnId, incoming.Id, call.InvocationId,
                                                                   call.CallId)))
                    throw new SessionStoreException($"Session '{sessionId}', " +
                                                    $"run '{incoming.Id}' omits completed invocation '{call.InvocationId}'.");
        }

        private T Read<T>(JsonElement payload, JsonTypeInfo<T> typeInfo) =>
            payload.Deserialize(typeInfo) ??
            throw new SessionStoreException($"Session '{sessionId}' has an empty {typeof(T).Name} payload.");

        private static ChatMessage ToChatMessage(PersistedMessage message) => new()
        {
            Role       = Enum.Parse<ChatRole>(message.Role),
            Content    = message.Content,
            ImageInput = message.ImageInput,
            TextItems  = message.TextItems?.ToArray(),
            ToolCallId = message.ToolCallId,
            Name       = message.Name,
            ToolCalls = message.ToolCalls?.Select(call => new ChatToolCall(call.Id, call.Name, call.Arguments))
                               .ToArray()
        };

        private static string UnknownCallKey(string turnId, string runId, string? invocationId, string callId) =>
            $"{turnId}\u001f{runId}\u001f{(invocationId is null ? "call:" + callId : "invocation:" + invocationId)}";
    }
}

[JsonSerializable(typeof(SessionLogBatch))]
[JsonSerializable(typeof(SessionTitle))]
[JsonSerializable(typeof(SessionLogRecord))]
[JsonSerializable(typeof(SessionLogIdentity))]
[JsonSerializable(typeof(SessionLogProjectBinding))]
[JsonSerializable(typeof(SessionLogProjectAssignment))]
[JsonSerializable(typeof(SessionLogProjectUnassignment))]
[JsonSerializable(typeof(SessionLogTurn))]
[JsonSerializable(typeof(SessionLogRun))]
[JsonSerializable(typeof(SessionLogMessage))]
[JsonSerializable(typeof(SessionLogCheckpoint))]
[JsonSerializable(typeof(SessionLogSessionState))]
[JsonSerializable(typeof(RunAmendment))]
[JsonSerializable(typeof(SessionWorkItem))]
[JsonSerializable(typeof(ProjectInstructionSnapshot))]
[JsonSerializable(typeof(ProjectInstructionRecord))]
[JsonSerializable(typeof(PersistedRun))]
[JsonSerializable(typeof(PersistedTurn))]
[JsonSerializable(typeof(PersistedMessage))]
[JsonSerializable(typeof(AssistantTextItem))]
[JsonSerializable(typeof(PersistedToolCall))]
[JsonSerializable(typeof(PersistedToolCallRecord))]
[JsonSerializable(typeof(PersistedReasoning))]
[JsonSerializable(typeof(SessionModelIdentity))]
[JsonSerializable(typeof(SessionModelSelection))]
[JsonSerializable(typeof(LegacyPermissionSelection))]
[JsonSerializable(typeof(ChatApiKind))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UseStringEnumConverter = true,
                             GenerationMode = JsonSourceGenerationMode.Metadata |
                                              JsonSourceGenerationMode.Serialization)]
public sealed partial class SessionLogJsonContext : JsonSerializerContext;
