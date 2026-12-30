using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         测试专用的最小旧 JSONL 批次造数器，仅按只读格式契约追加合法批次行，用于旧日志迁移、对账与等价性对照，
///         不承载生产写入器的锁、脱敏、索引通知或故障停写逻辑。
///     </para>
///     <para>
///         Minimal test-only builder appending valid legacy JSONL batch lines per the read-only format contract for
///         migration, reconciliation, and parity fixtures, without the legacy writer's locking, redaction, indexing,
///         or failure-poisoning logic.
///     </para>
/// </summary>
internal sealed class LegacyJsonlFixture
{
    private readonly string _directory;
    private readonly string _sessionId;
    private string? _lastRunId;
    private string? _lastRunJson;
    private SessionLogSessionState? _lastSessionState;
    private long _sequence;
    private string? _trackedTurnId;
    private int _trackedTurnRunCount;
    private int _persistedMessageCount;
    private int _persistedModelSelectionCount;
    private int _persistedTurnCount;

    internal LegacyJsonlFixture(string directory, string sessionId)
    {
        _directory = directory;
        _sessionId = sessionId.ToLowerInvariant();
        Directory.CreateDirectory(directory);
        // S1 迁移预检要求每个会话具备未被占用的 .lock 标记文件；造数器只落盘不持有句柄。
        using var lockStream = new FileStream(Path.Combine(_directory, $"{_sessionId}.lock"), FileMode.OpenOrCreate,
                                             FileAccess.ReadWrite, FileShare.None);
        lockStream.SetLength(0);
    }

    internal async Task SaveImagesAsync(PreparedUserImageInput input, CancellationToken cancellationToken)
    {
        foreach (var attachment in input.Input.Attachments)
        {
            if (!input.Originals.TryGetValue(attachment.Id, out var bytes) || bytes.IsDefaultOrEmpty)
                throw new InvalidDataException($"The original for {attachment.Label} was not prepared.");
            await SessionImageFiles.SaveAsync(_directory, _sessionId, attachment, bytes.AsMemory(), cancellationToken);
        }
    }

    internal Task CommitAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, null, cancellationToken);

    internal Task CommitControlAsync(ChatSession session, ConversationContext context,
                                     IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, records, cancellationToken);

    internal async Task<IReadOnlyList<SessionLogRecord>> AppendRecordsAsync(
        IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken)
    {
        if (records.Count == 0) return [];
        if (_sequence == 0) throw new InvalidOperationException("Commit the identity batch first.");
        var nextSequence = _sequence + 1;
        var normalized   = new SessionLogRecord[records.Count];
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (!string.IsNullOrEmpty(record.Id) || record.Kind != "history")
                throw new InvalidDataException("AppendRecordsAsync only accepts empty-id history records.");
            var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                    ?? throw new InvalidDataException("Missing history item.");
            if (item.SessionId != _sessionId || item.Kind is not (SessionHistoryKind.User or SessionHistoryKind.Process
                    or SessionHistoryKind.Final or SessionHistoryKind.Tool))
                throw new InvalidDataException("History item does not match the session or supported kind.");
            var recordId  = SessionLogFormat.RecordId(_sessionId, nextSequence, i);
            var boundItem = item with { Id = recordId, Sequence = nextSequence };
            normalized[i] = record with
            {
                Id      = recordId,
                Payload = JsonSerializer.SerializeToElement(boundItem, SessionHistoryJsonContext.Default.SessionHistoryItem)
            };
        }

        await WriteBatchAsync(nextSequence, normalized, cancellationToken);
        _sequence = nextSequence;
        return normalized;
    }

    private async Task CommitCoreAsync(ChatSession session, ConversationContext context,
                                       IReadOnlyList<SessionLogRecord>? controlRecords,
                                       CancellationToken cancellationToken)
    {
        if (session.Id != _sessionId) throw new InvalidOperationException("Fixture session id differs from record.");
        var nextSequence = _sequence + 1;
        var records      = new List<SessionLogRecord>();

        void Add<T>(string kind, T payload, JsonTypeInfo<T> typeInfo) =>
            records.Add(new SessionLogRecord(string.Empty, kind, JsonSerializer.SerializeToElement(payload, typeInfo)));

        if (_sequence == 0)
        {
            Add("identity", new SessionLogIdentity(_sessionId, session.WorkspaceRoot, session.InitialModel, session.CreatedUtc),
                SessionLogJsonContext.Default.SessionLogIdentity);
            if (session.ProjectId is { } initialProjectId)
                Add("project-binding", new SessionLogProjectBinding(SessionLogProjectBinding.SchemaName, initialProjectId),
                    SessionLogJsonContext.Default.SessionLogProjectBinding);
            else if (session.ProjectAssignmentState == SessionProjectAssignmentState.NoProject)
                Add("project-assignment",
                    new SessionLogProjectAssignment(SessionLogProjectAssignment.SchemaName,
                                                    SessionLogProjectAssignment.NoProject),
                    SessionLogJsonContext.Default.SessionLogProjectAssignment);
        }

        for (var i = _persistedModelSelectionCount; i < session.ModelSelections.Count; i++)
            Add("model-selection", session.ModelSelections[i], SessionLogJsonContext.Default.SessionModelSelection);

        var turns           = session.Turns;
        var persistedTurns  = _persistedTurnCount;
        var trackedTurnId   = _trackedTurnId;
        var trackedRunCount = _trackedTurnRunCount;
        var lastRunId       = _lastRunId;
        var lastRunJson     = _lastRunJson;
        for (var i = persistedTurns; i < turns.Count; i++)
        {
            var turn = turns[i];
            if (turn.ImageInput is { } imageInput)
                records.Add(imageInput.ToRecord(string.Empty));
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

        if (turns.Count > persistedTurns)
        {
            persistedTurns  = turns.Count;
            trackedTurnId   = turns[^1].Id;
            trackedRunCount = turns[^1].Runs.Count;
        }

        if (turns.Count > 0)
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

        for (var i = _persistedMessageCount; i < context.Messages.Count; i++)
            Add("message", new SessionLogMessage(ToPersistedMessage(context.Messages[i])),
                SessionLogJsonContext.Default.SessionLogMessage);

        var state = new SessionLogSessionState(session.InspectionAcknowledgedUtc, session.PendingInspectionReason, false);
        if (state != _lastSessionState)
            Add("session-state", state, SessionLogJsonContext.Default.SessionLogSessionState);

        foreach (var record in controlRecords ?? [])
        {
            SessionLogFormat.ValidateControlRecord(record);
            records.Add(record with { Id = string.Empty });
        }

        if (records.Count == 0) return;
        var normalized = records.Select((record, index) =>
            record with { Id = SessionLogFormat.RecordId(_sessionId, nextSequence, index) }).ToArray();
        await WriteBatchAsync(nextSequence, normalized, cancellationToken);

        _sequence                        = nextSequence;
        _persistedMessageCount           = context.Messages.Count;
        _persistedModelSelectionCount    = session.ModelSelections.Count;
        _persistedTurnCount              = persistedTurns;
        _trackedTurnId                   = trackedTurnId;
        _trackedTurnRunCount             = trackedRunCount;
        _lastRunId                       = lastRunId;
        _lastRunJson                     = lastRunJson;
        _lastSessionState                = state;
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
            throw new InvalidDataException("Fixture batch exceeds MaxSnapshotBytes.");
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, _sessionId + SessionLogFormat.LogFileSuffix);
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);
        await stream.FlushAsync(cancellationToken);
        stream.Flush(true);
    }

    private static PersistedRun ToPersistedRun(SessionRun run)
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
            PreparationError = c.PreparationError,
            NotStartedReason = c.NotStartedReason,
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
            Error                  = run.Result?.Error,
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
        Role          = message.Role.ToString(),
        Content       = message.Content,
        ImageInputId  = message.ImageInput?.Input.Id,
        TextItems     = message.TextItems?.ToArray(),
        ToolCallId    = message.ToolCallId,
        Name          = message.Name,
        ToolCalls     = message.ToolCalls?.Select(c => new PersistedToolCall(c.Id, c.FunctionName, c.ArgumentsJson)).ToArray(),
        Reasoning     = message.Reasoning?.Select(r => new PersistedReasoning
        {
            Text          = r.Text,
            ProtectedData = r.ProtectedData,
            ItemId        = r.ItemId,
            OpaqueHash    = PersistedReasoning.ComputeOpaqueHash(r.ProtectedData, r.ItemId)
        }).ToArray()
    };
}
