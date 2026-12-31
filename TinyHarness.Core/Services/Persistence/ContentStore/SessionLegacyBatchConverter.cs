using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Session;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentIncrementalStore;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed record LegacyPlan(
    MigrationMap Map, SessionContentBatchRequest[] Requests, SessionLegacyRunReducer.Pending Pending,
    RecordImportedTimelineEntryFact[] StandaloneTimelineEntries)
{
    internal List<(string Run, string Invocation, PersistedToolCall Tool)> LateArguments { get; init; } = [];
}

/// <summary>
///     <para>从完整源行构造确定性分片，保留零事件记录的来源位置。</para>
///     <para>Plans deterministic parts from complete lines, including provenance for records without events.</para>
/// </summary>
internal sealed class SessionLegacyBatchConverter
{
    private static readonly SessionLogJsonContext Json = SessionLogJsonContext.Default;
    private readonly SessionLegacyRunReducer _reducer;
    private readonly SessionLegacyCorrelation? _correlation;
    private readonly Dictionary<string, SessionLogRun> _runs = [];
    private readonly Dictionary<string, int> _orders = [];
    private readonly Dictionary<Guid, SessionContentImageInputFact> _images = [];
    private readonly List<(string Id, PersistedMessage Message)> _messages = [];
    private readonly HashSet<(string Run, string Id)> _prepared = [];
    private readonly HashSet<(string Run, string Id)> _declared = [], _settled = [], _intents = [];
    private readonly HashSet<string> _displayIds = new(StringComparer.Ordinal);
    private readonly HashSet<long> _modelRevisions = [];
    private readonly Dictionary<string, (string Run, string Key, string Name)> _open = [];
    // 仅将关联后的身份带入前序批次，不提前写入后续参数或结算。
    private readonly Dictionary<(string Run, int Ordinal), (string Key, bool IsSynthetic)> _resolvedIds = [];
    private readonly Dictionary<(string Run, string Call), PersistedToolCall> _arguments = [];
    private readonly Dictionary<(string Run, string Call), string> _results = [];
    private SessionLogTurn? _turn;
    private SessionModelIdentity? _currentModel;
    private ProjectInstructionRecord? _instruction;
    private string? _active;
    private int _turnOrder;
    private int _boundary;
    private long _tail;
    private DateTimeOffset? _ack;
    internal SessionLogIdentity? Identity { get; private set; }

    internal SessionLegacyBatchConverter(IEnumerable<(SessionLogBatch Batch, string Digest)>? lines = null)
    {
        if (lines == null)
        {
            _reducer = new SessionLegacyRunReducer();
            return;
        }
        var materialized = lines as IList<(SessionLogBatch Batch, string Digest)> ?? lines.ToArray();
        // 先保留同 Run 的真实调用身份，再验证全量演进，避免合成键碰撞。
        var reservedRealIds = SessionLegacyRunReducer.CollectRealInvocationIds(materialized);
        _correlation = new SessionLegacyCorrelation(materialized);
        _reducer = new SessionLegacyRunReducer(reservedRealIds, _correlation);
        var validation = new SessionLegacyRunReducer(reservedRealIds, _correlation);
        foreach (var (batch, _) in materialized)
        {
            var pending = validation.Stage(batch);
            foreach (var call in pending.Changes)
                _resolvedIds[(call.Run, call.Ordinal)] = (call.Key, call.IsSynthetic);
            validation.Accept(pending);
        }
    }

    internal static async Task<List<(SessionLogBatch Batch, string Digest)>> ScanAsync(
        string root, string id, CancellationToken token)
    {
        Require(IsId(id));
        var path = Path.Combine(root, id + SessionLogFormat.LogFileSuffix);
        await using var file = SessionMigrationReadHandles.Read(path);
        Require(file.Length <= SessionLogFormat.MaxLogBytes);
        var result = new List<(SessionLogBatch, string)>();
        using var line = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = await file.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            var offset = 0;
            while (offset < read)
            {
                var end = Array.IndexOf(buffer, (byte)'\n', offset, read - offset);
                line.Write(buffer, offset, (end < 0 ? read : end) - offset);
                if (end < 0) break;
                var seq = result.Count + 1L;
                try
                {
                    var bytes = line.ToArray();
                    using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
                    var batch = doc.RootElement.Deserialize(Json.SessionLogBatch);
                    if (batch == null || batch.SessionId != id || batch.Format != SessionLogFormat.FormatName ||
                        batch.Sequence != seq || batch.BatchId != SessionLogFormat.BatchId(id, seq) ||
                        batch.Records is not { Count: > 0 } ||
                        batch.Records.Where((r, i) => r == null || r.Id != SessionLogFormat.RecordId(id, seq, i)).Any())
                        throw new InvalidDataException($"Invalid source batch {id}/{seq}.");
                    foreach (var record in batch.Records) SessionLegacyCorrelation.ValidateObject(batch, record);
                    result.Add((batch, Convert.ToHexStringLower(SHA256.HashData(bytes))));
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException($"Malformed source batch {id}/{seq}.", ex);
                }
                line.SetLength(0);
                offset = end + 1;
            }
        }
        if (line.Length != 0 || result.Count == 0)
            throw new InvalidDataException($"Incomplete source batch {id}/{result.Count + 1}.");
        return result;
    }

    internal void Accept(LegacyPlan plan)
    {
        _reducer.Accept(plan.Pending);
        _tail += plan.Requests.Length;
    }

    internal LegacyPlan ConvertBatch(SessionLogBatch batch, string digest)
    {
        var pending = _reducer.Stage(batch);
        var lateArguments = new List<(string Run, string Invocation, PersistedToolCall Tool)>();
        var facts = new List<(int Index, SessionContentFact Fact)>();
        var finish = new List<(int Index, SessionLogRun Snapshot)>();
        var records = (_correlation?.Project(batch) ?? batch).Records;
        var instructions = records.Where(r => r.Kind == "project-instructions")
                                  .Select(r => SessionLegacyCorrelation.Read(batch, r, Json.ProjectInstructionRecord).CanonicalMessageIndex)
                                  .ToHashSet();

        // 预先统计本批 audit 的 model.request 与 model_usage 频次，仅双向唯一非空证据才归并去重。
        var batchAudits = records.Where(r => r.Kind == "audit")
                                 .Select(r => (r.Id, Audit: SessionLegacyCorrelation.Read(batch, r, PersistenceJsonContext.Default.AuditRecord)))
                                 .ToArray();
        var reqGroups = batchAudits.Where(x => x.Audit.Kind == "model.request" && x.Audit.ModelRequest != null)
                                   .CountBy(x => (x.Audit.RunId, x.Audit.ModelRequest!.InputTokens, x.Audit.ModelRequest.OutputTokens))
                                   .ToDictionary();
        var usageGroups = batchAudits.Where(x => x.Audit.Kind == "model_usage")
                                     .CountBy(x => (x.Audit.RunId, x.Audit.InputTokens, x.Audit.OutputTokens))
                                     .ToDictionary();

        // 同批风险检查覆盖工具未知结果与宿主 MCP 图片观察未知风险。
        var hasBatchHostMcpRisk = records.Where(r => r.Kind == "image-observation")
                                         .Select(r => SessionImageObservation.Read(r.Payload))
                                         .Any(obs => obs.ToolCallId == null && obs.Status == ImageObservationStatus.Unknown);

        // 仅在当前源批内预索引同批 message 声明的工具参数（避免同批 run 位于 message 之前时缺参数，绝不偷看未来批次）。
        var batchActiveRun = _active;
        foreach (var rec in records)
        {
            if (rec.Kind == "run") batchActiveRun = SessionLegacyCorrelation.Read(batch, rec, Json.SessionLogRun).Run.Id;
            else if (rec.Kind == "message" && batchActiveRun != null)
            {
                var msg = SessionLegacyCorrelation.Read(batch, rec, Json.SessionLogMessage).Message;
                foreach (var tool in msg.ToolCalls ?? []) _arguments[(batchActiveRun, tool.Id)] = tool;
            }
        }

        var consumed = -1;
        var early = new HashSet<int>();
        foreach (var (i, record) in records.Index())
        {
            var p = record.Payload;
            var key = record.Id;
            SessionLegacyCorrelation.ValidateObject(batch, record);
            switch (record.Kind)
            {
                case "identity":
                    Require(i == 0 && batch.Sequence == 1 && Identity == null);
                    Identity = p.Deserialize(Json.SessionLogIdentity);
                    Require(Identity?.Id == batch.SessionId);
                    var initialModel = Identity!.Model ?? throw new InvalidDataException("Missing initial model.");
                    _currentModel = initialModel;
                    facts.Add((i, new RecordControlEventFact(
                        "audit",
                        SessionContentResumeReader.SerializeInitialModelAudit(initialModel),
                        key)));
                    break;
                case "project-binding":
                    SessionLogProjectBinding.Parse(p);
                    break;
                case "project-assignment":
                    SessionLogProjectAssignment.ValidateNoProject(p);
                    break;
                case "project-unassignment":
                    SessionLogProjectUnassignment.Parse(p);
                    break;
                case "checkpoint":
                    throw new InvalidDataException("Unsupported legacy checkpoint.");
                case "model-selection":
                    var selection = p.Deserialize(Json.SessionModelSelection)
                                 ?? throw new InvalidDataException("Invalid model-selection.");
                    _currentModel = selection.Model;
                    _modelRevisions.Add(selection.Revision);
                    facts.Add((i, new RecordControlEventFact(record.Kind, p.GetRawText(), key, selection.Revision)));
                    break;
                case "permission-selection":
                case "permission-migration":
                case "permission-grant-event":
                case "run-amendment":
                case "work-item":
                case "session-title":
                    facts.Add((i, new RecordControlEventFact(record.Kind, p.GetRawText(), key,
                        p.TryGetProperty("revision", out var revision) && revision.ValueKind == JsonValueKind.Number
                            ? revision.GetInt64() : null)));
                    break;
                case "project-instructions":
                    var instruction = p.Deserialize(Json.ProjectInstructionRecord)!;
                    if (instruction.Action == "scopes-tracked")
                    {
                        Require(_instruction != null && instruction.Snapshot.Documents.Count == 0);
                        instruction = instruction with
                        {
                            Snapshot = instruction.Snapshot with { Documents = _instruction!.Snapshot.Documents }
                        };
                    }
                    _instruction = instruction;
                    facts.Add((i, new RecordControlEventFact(record.Kind,
                        JsonSerializer.Serialize(instruction, Json.ProjectInstructionRecord), key)));
                    break;
                case "audit":
                    var audit = p.Deserialize(PersistenceJsonContext.Default.AuditRecord)!;
                    Require(!string.IsNullOrWhiteSpace(audit.RunId) && !string.IsNullOrWhiteSpace(audit.Kind));
                    facts.Add((i, new RecordControlEventFact("audit", p.GetRawText(), key)));
                    var activeModel = _currentModel ?? Identity!.Model;
                    var protocol = activeModel.ChatApi == ChatApiKind.Responses ? "responses" : "chat-completions";
                    if (audit.Kind == "model.request" && audit.ModelRequest is { } request)
                    {
                        var end = audit.TimestampUtc.ToUnixTimeMilliseconds();
                        var trust = request.CachedInputTokens > request.InputTokens || request.ReasoningTokens > request.OutputTokens
                            ? "inconsistent" : request.InputTokens == null || request.OutputTokens == null ? "partial" : "verified";
                        facts.Add((i, new RecordModelRequestFact(key, audit.RunId, request.SummaryRequest ? "compaction" : "primary",
                            activeModel.ModelId, protocol, request.Outcome ?? "unknown",
                            checked(end - request.ElapsedMilliseconds), end,
                            request.InputTokens, request.CachedInputTokens, request.OutputTokens, request.ReasoningTokens,
                            trust, request.EstimatedInputTokens, key + ":usage")));
                    }
                    else if (audit.Kind == "model_usage")
                    {
                        var group = (audit.RunId, audit.InputTokens, audit.OutputTokens);
                        var uniquelyMerged = (audit.InputTokens != null || audit.OutputTokens != null) &&
                                             reqGroups.GetValueOrDefault(group) == 1 &&
                                             usageGroups.GetValueOrDefault(group) == 1;
                        if (!uniquelyMerged)
                        {
                            var end = audit.TimestampUtc.ToUnixTimeMilliseconds();
                            var trust = audit.InputTokens == null && audit.OutputTokens == null ? "missing" : "partial";
                            facts.Add((i, new RecordModelRequestFact(key, audit.RunId, "primary",
                                activeModel.ModelId, protocol, "unknown", end, end,
                                audit.InputTokens, null, audit.OutputTokens, null,
                                trust, null, key + ":usage")));
                        }
                    }
                    break;
                case "user-input":
                    var image = p.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)!;
                    image.ValidateAndGetText();
                    var input = new SessionContentImageInputFact(image.Input.Id.ToString("N"), checked((int)image.ModelEpoch),
                        p.GetRawText(), image.Input.Attachments.Select(a => new SessionContentImageAttachmentInput(
                            a.Id.ToString("N"), SessionContentAttachmentStore.GetCanonicalRelativePath(batch.SessionId, a.Id.ToString("N")),
                            a.MimeType, a.ByteLength, a.Sha256.ToLowerInvariant())).ToArray());
                    _images.Add(image.Input.Id, input);
                    if (image.AmendmentId != null) facts.Add((i, new RecordImageInputFact(input)));
                    break;
                case "image-observation":
                    var observation = SessionImageObservation.Read(p);
                    facts.Add((i, new RecordHostMcpImageObservationFact(observation.RunId,
                        RunMcpImageObservation.ToContentObservationFact(observation), key)));
                    break;
                case "turn":
                    var count = _messages.Count;
                    var user = records.Select((r, idx) => (r, i: idx)).Skip(i + 1).Where(x => x.r.Kind == "message")
                                      .FirstOrDefault(x => !instructions.Contains(count++) &&
                                          x.r.Payload.Deserialize(Json.SessionLogMessage)!.Message.Role == "User");
                    for (var j = i + 1; j < user.i; j++)
                        if (records[j].Kind == "message")
                        {
                            var system = records[j].Payload.Deserialize(Json.SessionLogMessage)!.Message;
                            Require(system.Role == "System" || system.Role == "User" && instructions.Contains(_messages.Count));
                            Append(system, j, records[j].Id);
                            early.Add(j);
                        }
                    _turn = SessionLegacyCorrelation.Read(batch, record, Json.SessionLogTurn);
                    if (user.r == null || consumed >= 0) throw new InvalidDataException("Unpaired user turn.");
                    var message = user.r.Payload.Deserialize(Json.SessionLogMessage)!.Message;
                    Require(message.Content == _turn.UserInput && message.ImageInputId == _turn.ImageInputId);
                    consumed = user.i;
                    _displayIds.Add(key);
                    facts.Add((i, new StartTurnWithUserMessageFact(_turn.Id, _turnOrder++, _turn.UserInput, user.r.Id,
                        _messages.Count, key, user.r.Id, ImageInput: _turn.ImageInputId is { } g ? _images[g] : null)));
                    _messages.Add((user.r.Id, message));
                    _boundary = _messages.Count;
                    break;
                case "run":
                    var snapshot = p.Deserialize(Json.SessionLogRun)!;
                    var run = snapshot.Run;
                    Require(snapshot.TurnId == _turn?.Id);
                    if (!_runs.TryGetValue(run.Id, out var previous))
                    {
                        var order = _orders.GetValueOrDefault(snapshot.TurnId);
                        facts.Add((i, new StartRunFact(snapshot.TurnId, run.Id, order, run.ModelSelectionRevision)));
                        _orders[snapshot.TurnId] = order + 1;
                        _active = run.Id;
                    }
                    else Require(previous.TurnId == snapshot.TurnId && previous.Run.StartedUtc == run.StartedUtc);
                    _runs[run.Id] = snapshot;
                    if (run.Status != null && previous?.Run.Status == null) finish.Add((i, snapshot));
                    foreach (var call in pending.Runs[run.Id])
                        AddCall(call, i, key + ":" + call.Ordinal, null, allowHistorySettlement: false);
                    break;
                case "message":
                    if (i != consumed && !early.Contains(i)) Append(p.Deserialize(Json.SessionLogMessage)!.Message, i, key);
                    break;
                case "history":
                    var history = p.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                               ?? throw new InvalidDataException("Empty history record.");
                    Require(history.SessionId == batch.SessionId && !string.IsNullOrWhiteSpace(history.TurnId));
                    if (history.Kind == SessionHistoryKind.Tool)
                    {
                        var row = pending.Runs[history.RunId!].Single(x => x.History?.Id == history.Id);
                        AddCall(row, i, key, null, allowHistorySettlement: true);
                    }
                    else if (history.Kind is SessionHistoryKind.User or SessionHistoryKind.Process
                             or SessionHistoryKind.Final or SessionHistoryKind.ProjectInstructions)
                    {
                        if (history.Kind == SessionHistoryKind.User && history.RunId != null)
                            Require(_runs.TryGetValue(history.RunId, out var owner) && owner.TurnId == history.TurnId);
                        var displayId = string.IsNullOrWhiteSpace(history.Id) ? key : history.Id;
                        if (_displayIds.Add(displayId) && _correlation?.IsTurnHistory(displayId) != true)
                            facts.Add((i, new RecordImportedTimelineEntryFact(
                                history.TurnId, history.Kind == SessionHistoryKind.User ? null : history.RunId, displayId, history.Kind,
                                history.Text, history.Reasoning, history.ImageInput?.Id.ToString("N"))));
                    }
                    else
                    {
                        throw new InvalidDataException($"Unsupported history kind '{history.Kind}'.");
                    }
                    break;
                case "session-state":
                    var state = p.Deserialize(Json.SessionLogSessionState)
                             ?? throw new InvalidDataException("Invalid session-state.");
                    if (state.InspectionAcknowledgedUtc is { } ack)
                    {
                        if (ack != _ack)
                        {
                            var hasToolRisk = pending.Changes.Any(x => x.Call is { SideEffects: true, State: "UnknownResult" });
                            Require(_tail > 0 && !hasToolRisk && !hasBatchHostMcpRisk);
                            facts.Add((i, new AcknowledgeInspectionFact(key, _tail, ack.ToUnixTimeMilliseconds(), key)));
                            _ack = ack;
                        }
                    }
                    else if (state.PendingInspectionReason != null || state.ExecutionIntent)
                    {
                        // 显式 null 确认伴随新阻断原因或新执行意图时清除已缓存确认水位，防止掩盖后续确认。
                        _ack = null;
                    }
                    break;
                case "compaction-checkpoint":
                    var checkpoint = p.Deserialize(Json.SessionLogCheckpoint)
                                  ?? throw new InvalidDataException("Invalid compaction-checkpoint.");
                    if (!checkpoint.HasState || checkpoint.State is not { } stateValue ||
                        stateValue.Schema != CompactionState.CurrentSchema ||
                        checkpoint.FoldStartMessageIndex < 0 ||
                        checkpoint.FoldEndMessageIndex <= checkpoint.FoldStartMessageIndex ||
                        checkpoint.FoldEndMessageIndex > _messages.Count)
                        throw new InvalidDataException("Invalid or stateless compaction-checkpoint.");
                    if (checkpoint.ModelSelectionRevision is { } rev && rev != 0 && !_modelRevisions.Contains(rev))
                        throw new InvalidDataException($"Unknown modelSelectionRevision {rev} in compaction-checkpoint.");
                    ValidateFoldDoesNotSplitToolGroup(checkpoint.FoldStartMessageIndex, checkpoint.FoldEndMessageIndex);
                    var spans = (stateValue.RetainedUserMessages ?? []).Select(x =>
                    {
                        if ((uint)x.MessageIndex >= (uint)_messages.Count)
                            throw new InvalidDataException("Retained user message index out of range.");
                        var (mid, original) = _messages[x.MessageIndex];
                        if (original.Role != "User" || original.Content is not { } originalContent ||
                            !originalContent.EndsWith(x.Content, StringComparison.Ordinal))
                            throw new InvalidDataException("Retained user message content mismatch.");
                        return new SessionContentRetainedSpanInput(mid, x.MessageIndex, "utf16_code_unit",
                            originalContent.Length - x.Content.Length, originalContent.Length,
                            SessionContentBatchCommitter.ComputeSha256Hex(x.Content));
                    }).ToArray();
                    facts.Add((i, new RecordCompactionCheckpointFact(key, checkpoint.FoldStartMessageIndex,
                        checkpoint.FoldEndMessageIndex, checkpoint.ModelSelectionRevision, stateValue.Summary, spans, key)));
                    break;
                default:
                    throw new InvalidDataException($"Unsupported source record {key}.");
            }
        }
        Require(Identity != null);
        foreach (var (index, snapshot) in finish)
        {
            var run = snapshot.Run;
            var finalId = run.FinalMessage == null ? null :
                _messages.LastOrDefault(m => m.Message.Role == "Assistant" && m.Message.Content == run.FinalMessage).Id;
            facts.Add((index, new FinishRunFact(snapshot.TurnId, run.Id, run.Status!, run.Error, finalId,
                run.Steps, run.ToolExecutions, records[index].Id + ":finish", run.InputTokens, run.OutputTokens,
                run.Budget == null ? null : JsonSerializer.Serialize(run.Budget, Json.RunBudgetSnapshot))));
            _active = null;
        }
        // 源记录数组与摘要保持原状，延后的事实锚定在使其可验证的快照或用户消息上。
        if (!ReferenceEquals(records, batch.Records) && records.Count > 0)
        {
            var positions = batch.Records.Index().ToDictionary(x => x.Item.Id, x => x.Index);
            var runPositions = batch.Records.Index().Where(x => x.Item.Kind == "run")
                                    .ToDictionary(x => x.Item.Payload.Deserialize(Json.SessionLogRun)!.Run.Id, x => x.Index);
            int SourceIndex(int index)
            {
                var record = records[index];
                if (positions.TryGetValue(record.Id, out var position)) return position;
                if (record.Kind == "history")
                    return runPositions[record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!.RunId!];
                return positions[records[consumed].Id];
            }
            facts = facts.Select(x => (SourceIndex(x.Index), x.Fact)).ToList();
            if (consumed >= 0) consumed = SourceIndex(consumed);
        }
        return Plan(batch, digest, pending, facts, consumed) with { LateArguments = lateArguments };

        void ValidateFoldDoesNotSplitToolGroup(int start, int end)
        {
            var openIds = new HashSet<string>(StringComparer.Ordinal);
            for (var idx = start; idx < end; idx++)
            {
                var msg = _messages[idx].Message;
                foreach (var tc in msg.ToolCalls ?? []) openIds.Add(tc.Id);
                if (msg.Role == "Tool" && msg.ToolCallId != null)
                {
                    if (!openIds.Remove(msg.ToolCallId))
                        throw new InvalidDataException("Compaction fold starts inside an incomplete tool group.");
                }
            }
            if (openIds.Count > 0)
                throw new InvalidDataException("Compaction fold ends inside an incomplete tool group.");
        }

        void AddCall(LegacyCall row, int index, string eventId, string? arguments, bool allowHistorySettlement)
        {
            var (turn, run, ordinal, call, intent, _, _, _, history) = row;
            var (id, isSynthetic) = _resolvedIds.TryGetValue((run, ordinal), out var resolved)
                ? resolved
                : (row.Key, row.IsSynthetic);
            if (_arguments.TryGetValue((run, call.CallId), out var declaration))
            {
                Require(declaration.Name == call.ToolName);
                arguments ??= declaration.Arguments;
            }
            if (_declared.Add((run, id)))
            {
                _displayIds.Add(eventId);
                facts.Add((index, new DeclareToolCallFact(turn, run, id, call.CallId, ordinal, 0, call.ToolName,
                    eventId, arguments ?? (allowHistorySettlement ? history?.ArgumentsJson : null), eventId, isSynthetic)));
            }
            if (_prepared.Add((run, id)))
            {
                if (call.PreparationError != null)
                {
                    Require(call.State == "KnownNotStarted");
                    facts.Add((index, new FailToolPreparationFact(turn, run, id, call.PreparationError, null, eventId + ":fail")));
                    _settled.Add((run, id));
                    return;
                }
                if (call.Capability != null)
                    facts.Add((index, new PrepareToolCallFact(turn, run, id, call.CallId, call.ToolName,
                        call.Capability, call.Summary, false, eventId + ":prepare")));
            }
            if (intent != LegacyIntent.None && _intents.Add((run, id)))
            {
                facts.Add((index, new CommitExecutionIntentFact(turn, run, id, call.CallId, call.ToolName,
                    call.Capability, _boundary, "Legacy execution intent", eventId + ":intent")));
            }
            if (_settled.Contains((run, id))) return;
            if (call.State == "KnownNotStarted" && _correlation?.Transition(run, ordinal) != null) return;
            if (call.State == "KnownNotStarted")
            {
                facts.Add((index, new SettleToolKnownNotStartedFact(turn, run, id,
                    call.NotStartedReason ?? "KnownNotStarted", null, eventId + ":not-started")));
                _settled.Add((run, id));
                return;
            }
            // 仅在当前批实际到达 history 时结算终态，绝不使用未来批次的 history 提前结算。
            if (!allowHistorySettlement || history == null) return;
            var patchFiles = ToPatchFiles(history.PatchChanges);
            var hasUnknownPatch = patchFiles is { Length: > 0 } &&
                                  patchFiles.Any(pf => pf.State != SessionContentPatchFileState.Confirmed);
            if (call.State == "ConfirmedResult" && history.Succeeded is { } success && !hasUnknownPatch)
            {
                facts.Add((index, new SettleToolConfirmedResultFact(turn, run, id, success,
                    _results.GetValueOrDefault((run, call.CallId)), history.Text,
                    history.Stdout, history.Stderr, history.ExitCode, history.TimedOut, history.OutputTruncated,
                    patchFiles, eventId + ":result")));
                _settled.Add((run, id));
            }
            else if (call.State == "UnknownResult" && intent != LegacyIntent.None)
            {
                var reason = !string.IsNullOrWhiteSpace(history.OutputWarning)
                    ? history.OutputWarning!
                    : !string.IsNullOrWhiteSpace(call.NotStartedReason)
                        ? call.NotStartedReason!
                        : hasUnknownPatch ? "Partial unknown patch result" : "UnknownResult";
                var execIncomplete = history.OutputIncomplete || hasUnknownPatch;
                facts.Add((index, new SettleToolUnknownResultFact(turn, run, id, history.Succeeded,
                    execIncomplete, history.OutputIncomplete, history.OutputWarning, reason,
                    _results.GetValueOrDefault((run, call.CallId)), history.Text,
                    history.Stdout, history.Stderr, patchFiles, eventId + ":unknown")));
                _settled.Add((run, id));
            }
        }

        void Append(PersistedMessage m, int index, string key)
        {
            m.ValidateTextItems();
            var tools = new List<SessionContentDeclaredToolPart>();
            foreach (var tool in m.ToolCalls ?? [])
            {
                _arguments[(_active!, tool.Id)] = tool;
                if (_active == null || !pending.Runs.TryGetValue(_active, out var calls))
                    throw new InvalidDataException("Missing protocol run.");
                var candidates = calls.Where(x => x.Call.CallId == tool.Id && x.Call.ToolName == tool.Name).Take(2).ToArray();
                if (candidates.Length > 1) throw new InvalidDataException("Ambiguous protocol declaration.");
                var row = candidates.SingleOrDefault();
                if (row == null && _correlation != null)
                {
                    // 只投影协议声明，准备和结算必须等原始快照与历史到达。
                    var (ordinal, identity) = _correlation.Resolve(_active!, tool.Id, tool.Name);
                    var display = key + ":" + ordinal;
                    Require(_declared.Add((_active!, identity)) && _displayIds.Add(display));
                    facts.Add((index, new DeclareToolCallFact(_turn!.Id, _active!, identity, tool.Id, ordinal, 0,
                        tool.Name, display, tool.Arguments, display, false)));
                    tools.Add(new(identity, tool.Id));
                    _open.Add(tool.Id, (_active!, identity, tool.Name));
                    continue;
                }
                if (row == null) throw new InvalidDataException("Missing protocol declaration.");
                var (resolvedKey, _) = _resolvedIds.TryGetValue((row.Run, row.Ordinal), out var resolved)
                    ? resolved
                    : (row.Key, row.IsSynthetic);
                if (_declared.Contains((row.Run, resolvedKey)) &&
                    !facts.Any(x => x.Fact is DeclareToolCallFact f && f.RunId == row.Run && f.InvocationId == resolvedKey))
                    lateArguments.Add((row.Run, resolvedKey, tool));
                AddCall(row, index, key + ":" + row.Ordinal, tool.Arguments, allowHistorySettlement: false);
                tools.Add(new(resolvedKey, tool.Id));
                _open.Add(tool.Id, (row.Run, resolvedKey, row.Call.ToolName));
            }
            string? invocation = null;
            if (m.Role == "Tool")
            {
                if (!_open.Remove(m.ToolCallId!, out var tool) || tool.Run != _active ||
                    m.Name != null && m.Name != tool.Name)
                    throw new InvalidDataException("Unpaired tool result.");
                invocation = tool.Key;
                _results[(_active!, m.ToolCallId!)] = m.Content;
            }
            // 已被同 Run 的有序 history 展示行覆盖时，仅保留完整协议消息，不再重复插入 timeline_entry。
            var covered = _correlation?.IsCovered(key) == true;
            var visible = m.Role == "Assistant" && !string.IsNullOrEmpty(m.Content);
            var final = _correlation?.IsFinal(key) ?? finish.Any(x => x.Snapshot.Run.FinalMessage == m.Content);
            var timeline = !covered
                ? visible ? final ? "final" : "process" :
                  m.Role == "User" && instructions.Contains(_messages.Count) && _turn != null ? "project-instructions" : null
                : null;
            if (timeline != null) _displayIds.Add(key);
            facts.Add((index, new AppendProtocolMessageFact(_active, key, _messages.Count, m.Role, m.Content,
                m.ToolCallId, m.Name, TurnIdForTimeline: _turn?.Id, DisplayEntryId: timeline == null ? null : key,
                TimelineEntryKind: timeline,
                AdvanceCompleteBoundary: _open.Count == 0, EventId: key, DeclaredTools: tools, ToolInvocationId: invocation,
                TextItems: m.TextItems?.Select(x => new SessionContentAssistantTextItemPart(x.Text, x.MessageId, x.Phase)).ToArray(),
                ReasoningParts: m.Reasoning?.Select(x => new SessionContentReasoningPart(x.Text, x.ProtectedData, x.ItemId, x.OpaqueHash)).ToArray(),
                ImageInputId: m.ImageInputId?.ToString("N"))));
            if (m.Role == "User" && !covered && !instructions.Contains(_messages.Count) && _turn != null)
            {
                _displayIds.Add(key);
                facts.Add((index, new RecordAmendmentTimelineEntryFact(_turn.Id, key, m.Content, m.ImageInputId?.ToString("N"))));
            }
            _messages.Add((key, m));
            if (_open.Count == 0) _boundary = _messages.Count;
        }
    }

    internal static SessionContentPatchFileInput[]? ToPatchFiles(IReadOnlyList<PatchChange>? changes)
    {
        if (changes is not { Count: > 0 }) return null;
        var list = new SessionContentPatchFileInput[changes.Count];
        for (var i = 0; i < changes.Count; i++)
        {
            var c = changes[i];
            var op = c.Operation switch
            {
                PatchChange.CreateOperation => SessionContentPatchOperation.Create,
                PatchChange.ModifyOperation => SessionContentPatchOperation.Modify,
                "delete"                    => SessionContentPatchOperation.Delete,
                "rename"                    => SessionContentPatchOperation.Rename,
                _                           => throw new InvalidDataException($"Unsupported patch operation '{c.Operation}'.")
            };
            var st = c.State switch
            {
                PatchChange.ConfirmedState => SessionContentPatchFileState.Confirmed,
                PatchChange.UnknownState   => SessionContentPatchFileState.Unknown,
                _                          => throw new InvalidDataException($"Unsupported patch state '{c.State}'.")
            };
            list[i] = new(c.Path, op, st, c.Diff);
        }
        return list;
    }

    private LegacyPlan Plan(SessionLogBatch batch, string digest, SessionLegacyRunReducer.Pending pending,
                            List<(int Index, SessionContentFact Fact)> facts, int user)
    {
        var requests = new List<SessionContentBatchRequest>();
        var standalone = new List<RecordImportedTimelineEntryFact>();
        var locations = batch.Records.Select(_ => new List<MigrationLocation>()).ToArray();
        var part = new List<SessionContentFact>();
        var count = 0;
        var hasAnyAuthoritative = facts.Any(x => CountAuthoritativeSlots([x.Fact]) > 0);

        if (!hasAnyAuthoritative)
        {
            foreach (var (index, fact) in facts)
            {
                if (fact is RecordImportedTimelineEntryFact imported)
                {
                    standalone.Add(imported);
                    locations[index].Add(new MigrationLocation(_tail, []));
                }
                else
                {
                    throw new InvalidDataException($"Unexpected slotless fact '{fact.GetType().Name}' in zero-event batch.");
                }
            }
            return new(new(batch.Sequence, batch.BatchId, digest, locations.Select(l => l.ToArray()).ToArray(),
                           [], pending.Warnings.ToArray()), [], pending, standalone.ToArray());
        }

        foreach (var (index, fact) in facts)
        {
            var slots = CountAuthoritativeSlots([fact]);
            if (count > 0 && slots > 0) Flush();
            part.Add(fact);
            var location = new MigrationLocation(_tail + requests.Count + 1, Enumerable.Range(count, slots).ToArray());
            locations[index].Add(location);
            if (fact is StartTurnWithUserMessageFact && user != index) locations[user].Add(location);
            count += slots;
        }
        if (count > 0) Flush();
        Require(part.Count == 0);
        var parts = requests.Select((r, i) =>
            SessionContentMigrationJournal.Describe(r, batch.Sequence, batch.BatchId, i, requests.Count)).ToArray();
        return new(new(batch.Sequence, batch.BatchId, digest, locations.Select(l => l.ToArray()).ToArray(),
                       parts, pending.Warnings.ToArray()), requests.ToArray(), pending, []);

        void Flush()
        {
            requests.Add(new(batch.SessionId, FormattableString.Invariant($"migration:{batch.Sequence}:{requests.Count}"),
                _tail + requests.Count, batch.WrittenUtc.ToUnixTimeMilliseconds(), part.ToArray()));
            part.Clear();
            count = 0;
        }
    }
}
