using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>按原始记录身份延后处理尚未配对的事实，不改变源批次或摘要。</para>
///     <para>Defers unpaired facts by source identity without changing source batches or digests.</para>
/// </summary>
internal sealed class SessionLegacyCorrelation
{
    private static readonly SessionLogJsonContext Json = SessionLogJsonContext.Default;
    private readonly Dictionary<(string Run, string Call, string Name), (int Ordinal, string Invocation)?> _identities = [];
    private readonly Dictionary<long, List<SessionLogRecord>> _prefix = [], _suffix = [];
    private readonly HashSet<string> _deferred = new(StringComparer.Ordinal);
    private readonly Dictionary<long, HashSet<string>> _requiredIntents = [];
    private readonly Dictionary<(string Run, int Ordinal), string> _transitions = [];
    private readonly HashSet<string> _coveredMessages = new(StringComparer.Ordinal);

    private readonly HashSet<string> _finalMessages = new(StringComparer.Ordinal);

    private readonly HashSet<string> _turnHistory = new(StringComparer.Ordinal);

    internal bool IsTurnHistory(string displayId) => _turnHistory.Contains(displayId);
    internal bool IsCovered(string id) => _coveredMessages.Contains(id);
    internal bool IsFinal(string id) => _finalMessages.Contains(id);

    internal SessionLegacyCorrelation(IEnumerable<(SessionLogBatch Batch, string Digest)> lines)
    {
        var calls = new Dictionary<(string Run, string Invocation, string Call),
            (int Ordinal, long First, string State, bool SideEffects, bool AlwaysNotStarted)>();
        var histories = new List<(long Sequence, SessionLogRecord Record, string Run, string Invocation, string Call, string? State)>();
        var userCandidates = 0;
        var messageIndex = 0;
        SessionLogTurn? turn = null;
        SessionLogRecord[] waiting = [];
        var materialized = lines as IList<(SessionLogBatch Batch, string Digest)> ?? lines.ToArray();
        foreach (var (batch, _) in materialized)
        {
            var instructions = batch.Records.Where(r => r.Kind == "project-instructions")
                                    .Select(r => Read(batch, r, Json.ProjectInstructionRecord).CanonicalMessageIndex)
                                    .ToHashSet();
            foreach (var (index, record) in batch.Records.Index())
            {
                ValidateObject(batch, record);
                if (record.Kind == "run-amendment" && userCandidates == 1) turn = null;
                if (record.Kind == "turn")
                {
                    Check(waiting.Length == 0);
                    turn = Read(batch, record, Json.SessionLogTurn);
                    userCandidates = 0;
                    if (!batch.Records.Skip(index + 1).Any(r => r.Kind == "message"))
                    {
                        waiting = batch.Records.Skip(index).ToArray();
                        Check(waiting.Skip(1).All(r => r.Kind == "run" &&
                            Read(batch, r, Json.SessionLogRun).Run is { Status: null, ToolCalls: null or { Count: 0 } }));
                        foreach (var entry in waiting) _deferred.Add(entry.Id);
                    }
                }
                if (record.Kind == "message")
                {
                    var message = Read(batch, record, Json.SessionLogMessage).Message;
                    if (message.ImageInputId != null && message.Role != "User")
                        throw new InvalidDataException($"Only User messages may reference image inputs in legacy batch {batch.Sequence}, record {record.Id}.");
                    if (turn != null && message.Role == "User" && !instructions.Contains(messageIndex) &&
                        message.Content == turn.UserInput && message.ImageInputId == turn.ImageInputId)
                    {
                        Check(++userCandidates == 1);
                        if (waiting.Length != 0)
                        {
                            _prefix.Add(batch.Sequence, [.. waiting]);
                            waiting = [];
                        }
                    }
                    messageIndex++;
                }
                if (record.Kind == "history")
                {
                    var item = Read(batch, record, SessionHistoryJsonContext.Default.SessionHistoryItem);
                    if (item is { Kind: SessionHistoryKind.Tool, RunId: not null, InvocationId: not null, CallId: not null })
                        histories.Add((batch.Sequence, record, item.RunId, item.InvocationId, item.CallId, item.State));
                }
                if (record.Kind != "run") continue;
                var run = Read(batch, record, Json.SessionLogRun).Run;
                foreach (var (ordinal, call) in (run.ToolCalls ?? []).Index())
                {
                    if (call.InvocationId == null) continue;
                    var key = (run.Id, call.InvocationId, call.CallId);
                    if (!calls.TryGetValue(key, out var old))
                    {
                        calls.Add(key, (ordinal, batch.Sequence, call.State, call.SideEffects, call.State == "KnownNotStarted"));
                        var identity = (run.Id, call.CallId, call.ToolName);
                        if (!_identities.TryAdd(identity, (ordinal, call.InvocationId))) _identities[identity] = null;
                    }
                    else
                    {
                        Check(old.Ordinal == ordinal);
                        if (old.State == "KnownNotStarted" && call.State != old.State)
                            Check(_transitions.TryAdd((run.Id, ordinal), call.State));
                        calls[key] = old with
                        {
                            State = call.State,
                            AlwaysNotStarted = old.AlwaysNotStarted && call.State == "KnownNotStarted"
                        };
                    }
                }
            }
            // 只在配对批内排除多候选，后续批次相同内容可能是合法追加。
            if (userCandidates == 1) turn = null;
        }
        Check(waiting.Length == 0);
        // 缺失任一 ID 的旧历史只能由原有 O2 规则就地消歧，不参与向后查找。
        foreach (var (sequence, record, run, invocation, call, state) in histories)
        {
            if (!calls.TryGetValue((run, invocation, call), out var match)) continue;
            if (match.First <= sequence && !_transitions.ContainsKey((run, match.Ordinal))) continue;
            Check(match.State == state);
            if (match.First <= sequence) continue;
            // 仅全程明确未启动的调用可以缺少原始意图，终态不能掩盖中间执行证据。
            if (match.SideEffects && state == "KnownNotStarted") Check(match.AlwaysNotStarted);
            if (match.SideEffects && state != "KnownNotStarted")
            {
                if (!_requiredIntents.TryGetValue(sequence, out var runs)) _requiredIntents.Add(sequence, runs = []);
                runs.Add(run);
            }
            if (!_suffix.TryGetValue(match.First, out var records)) _suffix.Add(match.First, records = []);
            records.Add(record);
            _deferred.Add(record.Id);
        }
        ComputeCoveredMessages(materialized);
    }

    /// <summary>
    ///     <para>按 Run、轮次和展示种类顺序配对，每条历史最多覆盖一条协议消息。</para>
    ///     <para>Pairs messages in order within a run, turn and display kind, consuming each history row once.</para>
    /// </summary>
    private void ComputeCoveredMessages(IList<(SessionLogBatch Batch, string Digest)> lines)
    {
        var histories = new Dictionary<(string Run, string Turn, string Kind, string? Text, Guid? Image), Queue<(long Position, string DisplayId)>>();
        var seenDisplayIds = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<(string? Id, string Run, string Turn, string Kind, string? Text, Guid? Image)>();
        var startedRuns = new HashSet<string>(StringComparer.Ordinal);
        var finals = new Dictionary<string, string>(StringComparer.Ordinal);
        var lastAssistant = new Dictionary<(string Run, string Text), string>();
        var instructionHistory = new HashSet<(string Run, string Turn, int Index)>();
        var instructionMessages = new Dictionary<(string Run, string Turn, int Index), string>();
        SessionLogTurn? pendingTurn = null;
        long position = 0;
        string? turn = null;
        string? active = null;
        var messageCount = 0;

        foreach (var (batch, _) in lines)
        {
            var records = Project(batch).Records;
            var instructions = records.Where(r => r.Kind == "project-instructions")
                                      .Select(r => Read(batch, r, Json.ProjectInstructionRecord).CanonicalMessageIndex)
                                      .ToHashSet();

            var finishingRunIds = new HashSet<string>(StringComparer.Ordinal);
            var consumed = -1;
            var early = new HashSet<int>();
            foreach (var (i, record) in records.Index())
            {
                switch (record.Kind)
                {
                    case "turn":
                        var probeCount = messageCount;
                        var user = records.Select((r, idx) => (r, idx)).Skip(i + 1).Where(x => x.r.Kind == "message")
                                          .FirstOrDefault(x => !instructions.Contains(probeCount++) &&
                                              Read(batch, x.r, Json.SessionLogMessage)!.Message.Role == "User");
                        for (var j = i + 1; j < user.idx; j++)
                            if (records[j].Kind == "message")
                            {
                                CollectMessage(records[j]);
                                early.Add(j);
                            }
                        pendingTurn = Read(batch, record, Json.SessionLogTurn);
                        turn = pendingTurn.Id;
                        consumed = user.idx;
                        messageCount++;
                        break;
                    case "run":
                        var snap = Read(batch, record, Json.SessionLogRun)!;
                        if (startedRuns.Add(snap.Run.Id))
                        {
                            active = snap.Run.Id;
                            // 首条用户消息由 StartTurn 强制展示，只消费首个 Run 对应的一条历史。
                            if (pendingTurn != null && pendingTurn.Id == snap.TurnId)
                            {
                                candidates.Add((null, active, snap.TurnId, "user", pendingTurn.UserInput, pendingTurn.ImageInputId));
                                pendingTurn = null;
                            }
                        }
                        if (snap.Run.Status != null && snap.Run.Id == active)
                        {
                            finishingRunIds.Add(snap.Run.Id);
                            if (snap.Run.FinalMessage is { } text) finals[snap.Run.Id] = text;
                        }
                        break;
                    case "history":
                        var h = Read(batch, record, SessionHistoryJsonContext.Default.SessionHistoryItem)!;
                        if (h.Kind == SessionHistoryKind.Tool) break;
                        var displayId = string.IsNullOrWhiteSpace(h.Id) ? record.Id : h.Id;
                        if (!seenDisplayIds.Add(displayId)) break;
                        if (h.RunId == null) break;
                        if (h.Kind == SessionHistoryKind.ProjectInstructions)
                        {
                            // 规则摘要与协议正文不同，旧格式强制历史紧跟绑定的指令记录。
                            if (i > 0 && records[i - 1].Kind == "project-instructions")
                            {
                                var binding = Read(batch, records[i - 1], Json.ProjectInstructionRecord);
                                if (binding.Action == "rules-applied" && binding.RunId == h.RunId &&
                                    binding.TurnId == h.TurnId && binding.CanonicalMessageIndex is { } index)
                                    instructionHistory.Add((h.RunId, h.TurnId, index));
                            }
                            break;
                        }
                        var key = (h.RunId, h.TurnId, h.Kind, h.Text, h.ImageInput?.Id);
                        if (!histories.TryGetValue(key, out var queue)) histories[key] = queue = new();
                        queue.Enqueue((++position, displayId));
                        break;
                    case "message":
                        if (i != consumed && !early.Contains(i))
                            CollectMessage(record);
                        break;
                }
            }
            if (active != null && finishingRunIds.Contains(active)) active = null;

            void CollectMessage(SessionLogRecord record)
            {
                var index = messageCount++;
                if (active == null || turn == null) return;
                var m = Read(batch, record, Json.SessionLogMessage).Message;
                if (m.Role == "Assistant" && !string.IsNullOrEmpty(m.Content))
                {
                    candidates.Add((record.Id, active, turn, "process", m.Content, null));
                    lastAssistant[(active, m.Content)] = record.Id;
                }
                else if (m.Role == "User")
                {
                    if (instructions.Contains(index)) instructionMessages[(active, turn, index)] = record.Id;
                    else candidates.Add((record.Id, active, turn, "user", m.Content, m.ImageInputId));
                }
            }
        }

        foreach (var binding in instructionHistory)
            if (instructionMessages.TryGetValue(binding, out var id)) _coveredMessages.Add(id);
        foreach (var (run, text) in finals)
            if (lastAssistant.TryGetValue((run, text), out var id)) _finalMessages.Add(id);

        var cursors = new Dictionary<(string Run, string Turn, string Kind), long>();
        foreach (var message in candidates)
        {
            var kind = message.Id != null && IsFinal(message.Id) ? "final" : message.Kind;
            var group = (message.Run, message.Turn, kind);
            if (!histories.TryGetValue((message.Run, message.Turn, kind, message.Text, message.Image), out var queue))
                continue;
            var cursor = cursors.GetValueOrDefault(group);
            while (queue.TryPeek(out var next) && next.Position <= cursor) queue.Dequeue();
            if (!queue.TryDequeue(out var match)) continue;
            cursors[group] = match.Position;
            if (message.Id == null) _turnHistory.Add(match.DisplayId);
            else _coveredMessages.Add(message.Id);
        }
    }

    internal void ValidateSourceIntent(long sequence, string? intentRun)
    {
        if (_requiredIntents.TryGetValue(sequence, out var runs) &&
            (intentRun == null || runs.Count != 1 || !runs.Contains(intentRun)))
            throw new InvalidDataException($"Missing execution intent at original history batch {sequence}.");
    }

    internal static void ValidateObject(SessionLogBatch batch, SessionLogRecord record)
    {
        if (record.Payload.ValueKind != JsonValueKind.Object)
            throw InvalidPayload(batch, record, new JsonException("Expected a payload object."));
    }

    internal static T Read<T>(SessionLogBatch batch, SessionLogRecord record, JsonTypeInfo<T> type) where T : class
    {
        ValidateObject(batch, record);
        try
        {
            var value = record.Payload.Deserialize(type) ?? throw new JsonException("Missing payload.");
            var valid = value switch
            {
                SessionLogRun run => run.Run?.Id is { Length: > 0 } &&
                    run.Run.ToolCalls?.Any(c => c == null || c.CallId == null) != true,
                SessionLogMessage entry => entry.Message?.Role != null &&
                    entry.Message.ToolCalls?.Any(c => c == null || c.Id == null) != true,
                SessionLogTurn turn => turn.UserInput != null && turn.Id != null,
                ProjectInstructionRecord instruction => instruction.Snapshot?.Documents != null,
                _ => true
            };
            if (!valid) throw new JsonException("Missing nested payload data.");
            return value;
        }
        catch (JsonException error)
        {
            throw InvalidPayload(batch, record, error);
        }
    }

    private static InvalidDataException InvalidPayload(SessionLogBatch batch, SessionLogRecord record, JsonException error) =>
        new($"Invalid legacy payload in batch {batch.Sequence}, record {record.Id}.", error);

    internal (int Ordinal, string Invocation) Resolve(string run, string call, string name) =>
        _identities.GetValueOrDefault((run, call, name)) ??
        throw new InvalidDataException("Missing or ambiguous protocol declaration.");

    internal string? Transition(string run, int ordinal) => _transitions.GetValueOrDefault((run, ordinal));

    internal SessionLogBatch Project(SessionLogBatch source)
    {
        if (!_prefix.ContainsKey(source.Sequence) && !_suffix.ContainsKey(source.Sequence) &&
            !source.Records.Any(r => _deferred.Contains(r.Id))) return source;
        return source with
        {
            Records = [.. _prefix.GetValueOrDefault(source.Sequence) ?? [],
                       .. source.Records.Where(r => !_deferred.Contains(r.Id)),
                       .. _suffix.GetValueOrDefault(source.Sequence) ?? []]
        };
    }

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Conflicting legacy correlation.");
    }
}
