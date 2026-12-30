using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         测试专用的最小旧 JSONL 批次造数器：按只读格式契约追加合法批次行并落盘空 <c>.lock</c> 标记，
///         不持有文件句柄，也不承载生产写入器的排他锁、索引通知、业务库协调或失败停写状态机。
///     </para>
///     <para>
///         Minimal test-only builder for legacy JSONL batch lines and an empty <c>.lock</c> marker per the read-only
///         format contract; holds no file handles and omits production locking, index notifications, business-store
///         coordination, and write-poisoning state machines.
///     </para>
/// </summary>
internal sealed class LegacyJsonlFixture : ISessionStoreWriter
{
    private readonly string _directory;
    private readonly string _sessionId;
    private readonly SecretRedactor _redactor;
    private readonly IReadOnlyDictionary<string, string>? _knownSecrets;
    private readonly bool _enableRunRecorder;
    private long _sequence;
    private int _persistedModelSelectionCount;
    private int _persistedTurnCount;
    private int _persistedInstructionCount;
    private long _persistedMessageCount;
    private string? _trackedTurnId;
    private int _trackedTurnRunCount;
    private string? _lastRunId;
    private string? _lastRunJson;
    private string? _checkpointFingerprint;
    private SessionLogSessionState? _lastSessionState;

    internal LegacyJsonlFixture(string directory, string sessionId, IReadOnlyDictionary<string, string>? knownSecrets = null,
                                bool enableRunRecorder = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new ArgumentException("A session id must contain exactly 32 hexadecimal characters.",
                                        nameof(sessionId));
        _directory         = Path.GetFullPath(directory);
        _sessionId         = sessionId.ToLowerInvariant();
        _redactor          = new SecretRedactor(knownSecrets);
        _knownSecrets      = knownSecrets;
        _enableRunRecorder = enableRunRecorder;
        Directory.CreateDirectory(_directory);
        var lockPath = Path.Combine(_directory, _sessionId + ".lock");
        SessionStorePaths.EnsureStoreLeaf(_directory, lockPath);
        // 迁移与删除预检要求存在未被占用的 .lock 标记；造数器只落盘标记而不持有句柄。
        using var lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        lockStream.SetLength(0);
    }

    public string SnapshotPath => Path.Combine(_directory, _sessionId + SessionLogFormat.LogFileSuffix);
    public long CommitSequence => _sequence;
    public int PersistedModelSelectionCount => _persistedModelSelectionCount;
    public string SessionId => _sessionId;
    public PersistedSession? LoadedSnapshot { get; private set; }

    public void Dispose()
    {
    }

    /// <summary>
    ///     <para>仅在显式开启时提供生产旧 JSONL 记录器；默认返回 null 供纯批次造数使用。</para>
    ///     <para>
    ///         Provides the production legacy JSONL run recorder only when opted in; returns null by default for batch-only seeding.
    ///     </para>
    /// </summary>
    public IRunRecorder? CreateRunRecorder(
        string sessionId, string turnId, string runId, Func<CancellationToken, Task> commitInitialContext,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted) =>
        _enableRunRecorder
            ? new SessionLogRunRecorder(this, sessionId, turnId, runId, commitInitialContext, _knownSecrets,
                                        historyItemCommitted)
            : null;

    /// <summary>
    ///     <para>将已准备的图片原件写入会话图片目录；不写日志批次或持有写入锁。</para>
    ///     <para>
    ///         Writes prepared image originals to the session image directory without writing journal batches or holding a writer lock.
    ///     </para>
    /// </summary>
    internal async Task<IReadOnlyList<Guid>> SaveImagesAsync(
        PreparedUserImageInput input, CancellationToken cancellationToken)
    {
        var created = new List<Guid>();
        foreach (var attachment in input.Input.Attachments)
        {
            if (!input.Originals.TryGetValue(attachment.Id, out var bytes) || bytes.IsDefaultOrEmpty)
                throw new InvalidDataException($"The original for {attachment.Label} was not prepared.");
            if (await SessionImageFiles.SaveAsync(_directory, SessionId, attachment, bytes.AsMemory(),
                                                  cancellationToken).ConfigureAwait(false))
                created.Add(attachment.Id);
        }

        return created;
    }

    public Task CommitAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, false, null, cancellationToken);

    public Task CommitExecutionIntentAsync(ChatSession session, ConversationContext context,
                                           CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, true, null, cancellationToken);

    public async Task CommitControlAsync(ChatSession session, ConversationContext context,
                                         IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken)
    {
        foreach (var record in records) SessionLogFormat.ValidateControlRecord(record);
        await CommitCoreAsync(session, context, false, records, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>追加已构造的合法测试记录并分配批次内 ID；不承担生产写入器的记录准入校验。</para>
    ///     <para>Appends prepared test records with assigned IDs; omits production record-admission validation.</para>
    /// </summary>
    public async Task<IReadOnlyList<SessionLogRecord>> AppendRecordsAsync(
        IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0) return [];
        if (_sequence == 0)
            throw new InvalidOperationException("Commit the identity batch before appending records.");
        cancellationToken.ThrowIfCancellationRequested();
        var nextSequence = _sequence + 1;
        var normalized   = new SessionLogRecord[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            var record   = records[i];
            var recordId = SessionLogFormat.RecordId(_sessionId, nextSequence, i);
            if (record.Kind == "history" &&
                record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem) is { } item)
            {
                var boundItem = item with { Id = recordId, Sequence = nextSequence };
                normalized[i] = record with
                {
                    Id      = recordId,
                    Payload = JsonSerializer.SerializeToElement(boundItem,
                                                                SessionHistoryJsonContext.Default.SessionHistoryItem)
                };
            }
            else
            {
                normalized[i] = record with { Id = recordId };
            }
        }

        await WriteBatchAsync(nextSequence, normalized, cancellationToken).ConfigureAwait(false);
        _sequence = nextSequence;
        return normalized;
    }

    /// <summary>
    ///     <para>读取既有合法旧日志并按快照游标续写；读取失败时直接抛出生产读取异常。</para>
    ///     <para>Reads an existing valid legacy log and continues from its snapshot cursors.</para>
    /// </summary>
    internal static async Task<LegacyJsonlFixture> OpenExistingAsync(
        string directory, string sessionId, CancellationToken cancellationToken, bool enableRunRecorder = false)
    {
        var snapshot = await SessionStoreReader.ReadAsync(directory, sessionId.ToLowerInvariant(), cancellationToken)
                                        .ConfigureAwait(false)
                    ?? throw new SessionStoreException($"No JSONL session log exists for '{sessionId}'.");
        var fixture = new LegacyJsonlFixture(directory, sessionId, enableRunRecorder: enableRunRecorder);
        fixture.Seed(snapshot);
        return fixture;
    }

    private void Seed(PersistedSession snapshot)
    {
        _sequence                     = snapshot.CommitSequence;
        _persistedModelSelectionCount = snapshot.ModelSelections.Count;
        _persistedTurnCount           = snapshot.Turns.Count;
        _persistedMessageCount        = snapshot.Conversation?.Messages.Count ?? 0;
        _persistedInstructionCount    = snapshot.Conversation?.ProjectInstructionRecords.Count ?? 0;
        _trackedTurnId                = snapshot.Turns.LastOrDefault()?.Id;
        _trackedTurnRunCount          = snapshot.Turns.LastOrDefault()?.Runs.Count ?? 0;
        if (snapshot.Turns.LastOrDefault()?.Runs.LastOrDefault() is { } lastRun)
        {
            _lastRunId   = lastRun.Id;
            _lastRunJson = JsonSerializer.Serialize(lastRun, SessionLogJsonContext.Default.PersistedRun);
        }

        _checkpointFingerprint = CheckpointFingerprint(snapshot.Conversation);
        _lastSessionState      = new SessionLogSessionState(snapshot.InspectionAcknowledgedUtc,
                                                           snapshot.PendingInspectionReason, false);
        LoadedSnapshot         = snapshot;
    }

    private async Task CommitCoreAsync(ChatSession session, ConversationContext context, bool executionIntent,
                                       IReadOnlyList<SessionLogRecord>? controlRecords,
                                       CancellationToken cancellationToken)
    {
        if (!string.Equals(session.Id, _sessionId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The fixture and session ids differ.", nameof(session));
        cancellationToken.ThrowIfCancellationRequested();

        var nextSequence = _sequence + 1;
        var records      = new List<SessionLogRecord>();

        void Add<T>(string kind, T payload, JsonTypeInfo<T> typeInfo) =>
            records.Add(new SessionLogRecord(string.Empty, kind, JsonSerializer.SerializeToElement(payload, typeInfo)));

        string NextRecordId() => SessionLogFormat.RecordId(_sessionId, nextSequence, records.Count);

        var modelSelectionCount = _persistedModelSelectionCount;
        var persistedTurnCount  = _persistedTurnCount;
        var trackedTurnId       = _trackedTurnId;
        var trackedRunCount     = _trackedTurnRunCount;
        var lastRunId           = _lastRunId;
        var lastRunJson         = _lastRunJson;

        if (_sequence == 0)
        {
            Add("identity", new SessionLogIdentity(_sessionId, session.WorkspaceRoot, session.InitialModel,
                                                  session.CreatedUtc),
                SessionLogJsonContext.Default.SessionLogIdentity);
            if (session.ProjectId is { } projectId)
                Add("project-binding", new SessionLogProjectBinding(SessionLogProjectBinding.SchemaName, projectId),
                    SessionLogJsonContext.Default.SessionLogProjectBinding);
            else if (session.ProjectAssignmentState == SessionProjectAssignmentState.NoProject)
                Add("project-assignment",
                    new SessionLogProjectAssignment(SessionLogProjectAssignment.SchemaName,
                                                    SessionLogProjectAssignment.NoProject),
                    SessionLogJsonContext.Default.SessionLogProjectAssignment);
        }

        for (var i = modelSelectionCount; i < session.ModelSelections.Count; i++)
        {
            Add("model-selection", session.ModelSelections[i], SessionLogJsonContext.Default.SessionModelSelection);
            modelSelectionCount++;
        }

        var turns = session.Turns;
        for (var i = persistedTurnCount; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.ImageInput is { } imageInput) records.Add(imageInput.ToRecord(NextRecordId()));
            Add("turn", new SessionLogTurn(turn.Id, turn.UserInput, turn.CreatedUtc)
            {
                ImageInputId = turn.ImageInput?.Input.Id
            }, SessionLogJsonContext.Default.SessionLogTurn);
            foreach (var run in turn.Runs)
            {
                var persistedRun = ToPersistedRun(run);
                Add("run", new SessionLogRun(turn.Id, persistedRun), SessionLogJsonContext.Default.SessionLogRun);
                lastRunId   = run.Id;
                lastRunJson = JsonSerializer.Serialize(persistedRun, SessionLogJsonContext.Default.PersistedRun);
            }
        }

        if (turns.Count > persistedTurnCount)
        {
            persistedTurnCount = turns.Count;
            trackedTurnId      = turns[^1].Id;
            trackedRunCount    = turns[^1].Runs.Count;
        }

        if (turns.Count > 0 && trackedTurnId == turns[^1].Id)
        {
            var lastTurn = turns[^1];
            for (var i = trackedRunCount; i < lastTurn.Runs.Count; i++)
            {
                var run          = lastTurn.Runs[i];
                var persistedRun = ToPersistedRun(run);
                Add("run", new SessionLogRun(lastTurn.Id, persistedRun), SessionLogJsonContext.Default.SessionLogRun);
                lastRunId   = run.Id;
                lastRunJson = JsonSerializer.Serialize(persistedRun, SessionLogJsonContext.Default.PersistedRun);
            }

            trackedRunCount = lastTurn.Runs.Count;
            if (lastTurn.Runs.LastOrDefault() is { } activeRun && activeRun.Id == lastRunId)
            {
                var persistedRun = ToPersistedRun(activeRun);
                var runJson      = JsonSerializer.Serialize(persistedRun, SessionLogJsonContext.Default.PersistedRun);
                if (!string.Equals(runJson, lastRunJson, StringComparison.Ordinal))
                {
                    records.Add(new SessionLogRecord(string.Empty, "run",
                        JsonSerializer.SerializeToElement(new SessionLogRun(lastTurn.Id, persistedRun),
                                                         SessionLogJsonContext.Default.SessionLogRun)));
                    lastRunJson = runJson;
                }
            }
        }

        for (var i = (int)_persistedMessageCount; i < context.Messages.Count; i++)
            Add("message", new SessionLogMessage(ToPersistedMessage(context.Messages[i])),
                SessionLogJsonContext.Default.SessionLogMessage);

        var instructionRecords = context.ProjectInstructionRecords;
        for (var i = _persistedInstructionCount; i < instructionRecords.Count; i++)
        {
            var record = instructionRecords[i];
            var persistedRecord = record.Action == "scopes-tracked"
                ? record with { Snapshot = record.Snapshot with { Documents = [] } }
                : record;
            Add("project-instructions", persistedRecord, SessionLogJsonContext.Default.ProjectInstructionRecord);
            if (persistedRecord.Action != "rules-applied") continue;
            var sources = string.Join("; ", persistedRecord.Snapshot.Documents.Select(
                                          document => $"source: {document.SourcePath} (scope: {document.ScopeDirectory})"));
            var item = new SessionHistoryItem
            {
                Id        = SessionLogFormat.RecordId(_sessionId, nextSequence, records.Count),
                Sequence  = nextSequence,
                SessionId = _sessionId,
                TurnId    = persistedRecord.TurnId,
                RunId     = persistedRecord.RunId,
                Kind      = SessionHistoryKind.ProjectInstructions,
                Text      = $"Project instructions {persistedRecord.Action}: revision {persistedRecord.Revision}; " +
                            $"{persistedRecord.Snapshot.Documents.Count} document(s); {sources}; " +
                            $"reason {persistedRecord.Reason}."
            };
            records.Add(new SessionLogRecord(item.Id, "history",
                                             JsonSerializer.SerializeToElement(item,
                                                 SessionHistoryJsonContext.Default.SessionHistoryItem)));
        }

        var position = context.Position;
        var checkpointFingerprint =
            $"{position.HasState}:{position.FoldStartMessageIndex}:{position.FoldEndMessageIndex}:" +
            $"{(position.HasState ? context.State.ToJson() : string.Empty)}:{context.CheckpointModelSelectionRevision}";
        if (!string.Equals(checkpointFingerprint, _checkpointFingerprint, StringComparison.Ordinal) &&
            (position.HasState || _checkpointFingerprint is not null))
        {
            Add("compaction-checkpoint",
                new SessionLogCheckpoint(position.HasState ? context.State : null, position.HasState,
                                         position.FoldStartMessageIndex, position.FoldEndMessageIndex,
                                         context.CheckpointModelSelectionRevision),
                SessionLogJsonContext.Default.SessionLogCheckpoint);
        }

        var state = new SessionLogSessionState(session.InspectionAcknowledgedUtc,
                                               _redactor.RedactNullable(session.PendingInspectionReason),
                                               executionIntent);
        if (state != _lastSessionState)
            Add("session-state", state, SessionLogJsonContext.Default.SessionLogSessionState);

        foreach (var record in controlRecords ?? [])
            records.Add(record with { Id = string.Empty });

        if (records.Count == 0) return;
        var normalized = records.Select((record, index) =>
            record with { Id = SessionLogFormat.RecordId(_sessionId, nextSequence, index) }).ToArray();
        await WriteBatchAsync(nextSequence, normalized, cancellationToken).ConfigureAwait(false);

        _sequence                     = nextSequence;
        _persistedModelSelectionCount = modelSelectionCount;
        _persistedTurnCount           = persistedTurnCount;
        _persistedMessageCount        = context.Messages.Count;
        _persistedInstructionCount    = instructionRecords.Count;
        _trackedTurnId                = trackedTurnId;
        _trackedTurnRunCount          = trackedRunCount;
        _lastRunId                    = lastRunId;
        _lastRunJson                  = lastRunJson;
        _checkpointFingerprint        = checkpointFingerprint;
        _lastSessionState             = state;
    }

    private async Task WriteBatchAsync(long sequence, IReadOnlyList<SessionLogRecord> records,
                                       CancellationToken cancellationToken)
    {
        var batch = new SessionLogBatch
        {
            Format     = SessionLogFormat.FormatName,
            SessionId  = _sessionId,
            Sequence   = sequence,
            BatchId    = SessionLogFormat.BatchId(_sessionId, sequence),
            WrittenUtc = DateTimeOffset.UtcNow,
            Records    = records
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(batch, SessionLogJsonContext.Default.SessionLogBatch);
        if (bytes.Length + 1 > SessionLogFormat.MaxSnapshotBytes)
            throw new SessionStoreException($"Session batch exceeds {SessionLogFormat.MaxSnapshotBytes:N0} bytes; " +
                                            "no data was appended.");
        SessionStorePaths.EnsureStoreLeaf(_directory, SnapshotPath);
        var currentLength = File.Exists(SnapshotPath) ? new FileInfo(SnapshotPath).Length : 0L;
        if (currentLength + bytes.Length + 1 > SessionLogFormat.MaxLogBytes)
            throw new SessionStoreException($"Session log would exceed {SessionLogFormat.MaxLogBytes:N0} bytes; " +
                                            "no data was appended.");

        await using var stream = new FileStream(SnapshotPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        stream.Flush(true);
    }

    private static string CheckpointFingerprint(PersistedConversation? conversation) =>
        conversation is null
            ? string.Empty
            : $"{conversation.HasState}:{conversation.FoldStartMessageIndex}:{conversation.FoldEndMessageIndex}:" +
              $"{(conversation.HasState ? conversation.State?.ToJson() : string.Empty)}:" +
              $"{conversation.CheckpointModelSelectionRevision}";

    private PersistedRun ToPersistedRun(SessionRun run)
    {
        var toolCalls = run.Result?.ToolCalls ?? run.ExecutionRecords;
        var persistedToolCalls = toolCalls?.Select(c => new PersistedToolCallRecord
        {
            CallId           = c.CallId,
            InvocationId     = c.InvocationId,
            ToolName         = c.ToolName,
            Capability       = c.Capability,
            SideEffects      = c.SideEffects,
            Summary          = c.Summary,
            PreparationError = _redactor.RedactNullable(c.PreparationError),
            NotStartedReason = _redactor.RedactNullable(c.NotStartedReason),
            Approval         = c.Approval,
            State            = c.State.ToString()
        }).ToArray();
        return new PersistedRun
        {
            ModelSelectionRevision = run.ModelSelection?.Revision,
            Id                     = run.Id,
            StartedUtc             = run.StartedUtc,
            FinishedUtc            = run.FinishedUtc,
            Status                 = run.Result?.Status.ToString(),
            FinalMessage           = run.Result?.FinalMessage,
            Error                  = run.Result is null ? null : _redactor.RedactNullable(run.Result.Error),
            Steps                  = run.Result?.Steps ?? 0,
            ToolExecutions         = run.Result?.ToolExecutions ?? 0,
            InputTokens            = run.Result?.InputTokens,
            OutputTokens           = run.Result?.OutputTokens,
            Budget                 = run.Result?.Budget,
            NeedsInspection        = run.Result is null && run.ExecutionRecords is not null
                ? run.HasUnknownSideEffects
                : toolCalls?.Any(c => c is { SideEffects: true, State: ToolCallExecutionState.UnknownResult }),
            ToolCalls              = persistedToolCalls
        };
    }

    private static PersistedMessage ToPersistedMessage(ChatMessage message) => new()
    {
        Role         = message.Role.ToString(),
        Content      = message.Content,
        ImageInputId = message.ImageInput?.Input.Id,
        TextItems    = message.TextItems?.ToArray(),
        ToolCallId   = message.ToolCallId,
        Name         = message.Name,
        ToolCalls    = message.ToolCalls?.Select(c => new PersistedToolCall(c.Id, c.FunctionName, c.ArgumentsJson)).ToArray(),
        Reasoning    = message.Reasoning?.Select(r => new PersistedReasoning
        {
            Text          = r.Text,
            ProtectedData = r.ProtectedData,
            ItemId        = r.ItemId,
            OpaqueHash    = PersistedReasoning.ComputeOpaqueHash(r.ProtectedData, r.ItemId)
        }).ToArray()
    };
}
