using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal enum LegacyIntent { None, Explicit, Deduplicated }

internal sealed record LegacyCall(
    string Turn, string Run, int Ordinal, PersistedToolCallRecord Call, LegacyIntent Intent,
    string? ResolvedInvocationId, string Key, bool IsSynthetic, SessionHistoryItem? History = null);

/// <summary>
///     <para>按声明顺序暂存源批差分，提交成功后才替换已接受状态。</para>
///     <para>Stages ordered source deltas and replaces accepted state only after commit.</para>
/// </summary>
internal sealed class SessionLegacyRunReducer(IReadOnlyDictionary<string, HashSet<string>>? reservedRealIds = null,
                                             SessionLegacyCorrelation? correlation = null)
{
    internal sealed record Pending(
        Dictionary<string, LegacyCall[]> Runs, List<LegacyCall> Changes, List<string> Warnings, string? IntentRun);

    private readonly IReadOnlyDictionary<string, HashSet<string>>? _reservedRealIds = reservedRealIds;
    private Dictionary<string, LegacyCall[]> _runs = new(StringComparer.Ordinal);
    private string? _intentRun;

    internal static Dictionary<string, HashSet<string>> CollectRealInvocationIds(
        IEnumerable<(SessionLogBatch Batch, string Digest)> lines)
    {
        var map = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (batch, _) in lines)
        {
            foreach (var record in batch.Records)
            {
                if (record.Kind == "run")
                {
                    var snapshot = SessionLegacyCorrelation.Read(batch, record, SessionLogJsonContext.Default.SessionLogRun);
                    if (snapshot?.Run.Id is not { Length: > 0 } runId) continue;
                    foreach (var call in snapshot.Run.ToolCalls ?? [])
                        if (!string.IsNullOrWhiteSpace(call.InvocationId))
                            Add(runId, call.InvocationId);
                }
                else if (record.Kind == "history")
                {
                    var item = SessionLegacyCorrelation.Read(batch, record, SessionHistoryJsonContext.Default.SessionHistoryItem);
                    if (item is { Kind: SessionHistoryKind.Tool, RunId.Length: > 0 } &&
                        !string.IsNullOrWhiteSpace(item.InvocationId))
                        Add(item.RunId, item.InvocationId);
                }
            }
        }
        return map;

        void Add(string runId, string invocationId)
        {
            if (!map.TryGetValue(runId, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                map.Add(runId, set);
            }
            set.Add(invocationId);
        }
    }

    internal void Accept(Pending pending)
    {
        _runs = pending.Runs;
        _intentRun = pending.IntentRun;
    }

    internal Pending Stage(SessionLogBatch source)
    {
        var batch = correlation?.Project(source) ?? source;
        var runs = new Dictionary<string, LegacyCall[]>(_runs, StringComparer.Ordinal);
        var changes = new List<LegacyCall>();
        var warnings = new List<string>();
        var states = batch.Records.Where(r => r.Kind == "session-state")
                          .Select(r => SessionLegacyCorrelation.Read(batch, r, SessionLogJsonContext.Default.SessionLogSessionState)).ToArray();
        var snapshots = batch.Records.Where(r => r.Kind == "run")
                             .Select(r => SessionLegacyCorrelation.Read(batch, r, SessionLogJsonContext.Default.SessionLogRun)).ToArray();
        Check(states.Length <= 1 && (states.FirstOrDefault()?.ExecutionIntent != true ||
              snapshots is [{ Run.Status: null }]));
        // 旧写入器可在同一执行阶段单独追加审计、历史和授权事件。
        var passive = source.Records.All(r => r.Kind is "audit" or "history" or "permission-grant-event");
        string? next = states.Length == 0 && (snapshots.Length != 0 || passive) ? _intentRun : null;
        foreach (var snapshot in snapshots)
        {
            var id = snapshot.Run.Id;
            var calls = snapshot.Run.ToolCalls ?? [];
            var previous = runs.GetValueOrDefault(id) ?? [];
            Check(!string.IsNullOrWhiteSpace(id) && previous.Length <= calls.Count);
            var staged = new LegacyCall[calls.Count];
            var realIds = new HashSet<string>(StringComparer.Ordinal);
            if (_reservedRealIds != null && _reservedRealIds.TryGetValue(id, out var reserved))
                realIds.UnionWith(reserved);
            foreach (var old in previous)
                if (old.ResolvedInvocationId is { } rid) realIds.Add(rid);
            foreach (var call in calls)
                if (call.InvocationId is { } cid) realIds.Add(cid);

            var namespaces = new HashSet<(bool IsSynthetic, string Id)>();
            var counts = calls.CountBy(x => x.CallId).ToDictionary();
            var intent = states.FirstOrDefault()?.ExecutionIntent == true ? LegacyIntent.Explicit :
                next == id && snapshot.Run.Status == null ? LegacyIntent.Deduplicated : LegacyIntent.None;
            next = intent == LegacyIntent.None ? null : id;
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                Validate(call);
                Check(call.InvocationId != null || counts[call.CallId] == 1);
                var resolvedId = call.InvocationId;
                var isSynthetic = resolvedId == null;
                var storageKey = isSynthetic ? AllocateSyntheticKey(call.CallId, i, realIds) : resolvedId!;
                var current = new LegacyCall(snapshot.TurnId, id, i, call, LegacyIntent.None,
                                             resolvedId, storageKey, isSynthetic);
                var transition = correlation?.Transition(id, i);
                if (call.State == "KnownNotStarted" && transition != null)
                {
                    Check(intent != LegacyIntent.None && call.PreparationError == null && call.NotStartedReason == null &&
                          (call.SideEffects ? transition == "UnknownResult" : transition == "ConfirmedResult"));
                }
                if (i < previous.Length)
                {
                    var old = previous[i];
                    Check(old.Turn == current.Turn);
                    // 保留 O2-4 已关联的真实身份，但以原始快照字段比较，避免后续 null 快照被误判冲突。
                    if (old.Call == call)
                    {
                        Check(namespaces.Add((old.IsSynthetic, old.Key)));
                        staged[i] = old;
                        continue;
                    }
                    if (old.Call.InvocationId == null && call.InvocationId == null && old.ResolvedInvocationId != null)
                        current = current with
                        {
                            ResolvedInvocationId = old.ResolvedInvocationId,
                            Key                  = old.Key,
                            IsSynthetic          = false
                        };
                    var start = old.Call.State == "KnownNotStarted" && transition == "UnknownResult" &&
                                call.State == "UnknownResult" && intent != LegacyIntent.None && old.History == null;
                    Check(old.History == null || old.History.State == call.State);
                    Check((start || old.Call.State == "UnknownResult" && call.State != "UnknownResult") &&
                          old.Call with { State = call.State, NotStartedReason = call.NotStartedReason } == call);
                    current = current with { Intent = start ? intent : old.Intent, History = old.History };
                }
                else if (call.SideEffects && call.State != "KnownNotStarted")
                {
                    Check(call.State == "UnknownResult" && intent != LegacyIntent.None);
                    current = current with { Intent = intent };
                }
                Check(namespaces.Add((current.IsSynthetic, current.Key)));
                staged[i] = current;
                changes.Add(current);
            }
            runs[id] = staged;
        }

        // 延迟结算不能把后续快照的意图倒推到原始历史批次。导入和独立对账都按源顺序检查。
        correlation?.ValidateSourceIntent(source.Sequence, next);
        var indexes = new Dictionary<string, (Dictionary<string, int> Ids, Dictionary<string, int> Calls, HashSet<string> RealIds)>();
        foreach (var record in batch.Records.Where(r => r.Kind == "history"))
        {
            var item = SessionLegacyCorrelation.Read(batch, record, SessionHistoryJsonContext.Default.SessionHistoryItem);
            Check(item.SessionId == batch.SessionId);
            if (item.Kind != SessionHistoryKind.Tool) continue;
            var run = item.RunId ?? throw new InvalidDataException("Missing history run.");
            if (!runs.TryGetValue(run, out var rows)) throw new InvalidDataException("Missing call snapshot.");
            if (!indexes.TryGetValue(run, out var index))
            {
                runs[run] = rows = [.. rows];
                index = (new(StringComparer.Ordinal), new(StringComparer.Ordinal), new(StringComparer.Ordinal));
                foreach (var row in rows)
                {
                    if (row.ResolvedInvocationId is { } key)
                    {
                        index.Ids.Add(key, row.Ordinal);
                        index.RealIds.Add(key);
                    }
                    if (!index.Calls.TryAdd(row.Call.CallId, row.Ordinal)) index.Calls[row.Call.CallId] = -1;
                }
                indexes.Add(run, index);
            }
            if (item.InvocationId is not { } invocation || !index.Ids.TryGetValue(invocation, out var ordinal))
                ordinal = index.Calls.GetValueOrDefault(item.CallId ?? "", -1);
            Check(ordinal >= 0);
            var match = rows[ordinal];
            var call = match.Call;
            Check(match.Turn == item.TurnId && call.CallId == item.CallId && call.ToolName == item.ToolName &&
                  call.Capability == item.Capability && match.History == null);
            var resolved = match.ResolvedInvocationId;
            var keyId = match.Key;
            var synthetic = match.IsSynthetic;
            if (resolved == null || item.InvocationId == null)
            {
                Check(!call.SideEffects && call.Capability != null && ToolCapabilities.IsReadOnly(call.Capability) &&
                      index.Calls[call.CallId] == ordinal);
                if (resolved != item.InvocationId)
                {
                    warnings.Add($"O2-4:{record.Id}");
                    if (item.InvocationId is { } real)
                    {
                        Check(!string.IsNullOrWhiteSpace(real) && index.Ids.TryAdd(real, ordinal));
                        index.RealIds.Add(real);
                        resolved = real;
                        keyId = real;
                        synthetic = false;
                    }
                }
            }
            else Check(resolved == item.InvocationId);
            var completed = call.State == "KnownNotStarted" && item.State == "ConfirmedResult" &&
                            correlation?.Transition(run, ordinal) == "ConfirmedResult";
            Check((call.State == item.State || call.State == "UnknownResult" || completed) &&
                  (call.NotStartedReason == null || call.NotStartedReason == item.NotStartedReason) &&
                  (call.PreparationError == null || call.PreparationError == item.PreparationError) &&
                  (call.Approval == null || item.Approval == null || call.Approval == item.Approval) &&
                  (item.State == "ConfirmedResult" || item.Succeeded != true));
            var updatedCall = call with { State = item.State!, NotStartedReason = item.NotStartedReason };
            Validate(updatedCall);
            rows[ordinal] = match with
            {
                Call                 = updatedCall,
                ResolvedInvocationId = resolved,
                Key                  = keyId,
                IsSynthetic          = synthetic,
                History              = item
            };
            changes.Add(rows[ordinal]);
        }
        return new(runs, changes, warnings, next);
    }

    private static string AllocateSyntheticKey(string callId, int ordinal, HashSet<string> realIds)
    {
        var candidate = "legacy-call:" + callId;
        if (!realIds.Contains(candidate)) return candidate;
        candidate = $"synthetic-legacy-call:{ordinal}:{callId}";
        var suffix = 0;
        while (realIds.Contains(candidate))
            candidate = $"synthetic-legacy-call:{ordinal}:{++suffix}:{callId}";
        return candidate;
    }

    private static void Validate(PersistedToolCallRecord call) =>
        Check(!string.IsNullOrWhiteSpace(call.CallId) && !string.IsNullOrWhiteSpace(call.ToolName) &&
              (call.InvocationId == null ? call.Capability != null && !call.SideEffects :
                  !string.IsNullOrWhiteSpace(call.InvocationId)) &&
              (call.Capability == null ? call.State == "KnownNotStarted" :
                  call.SideEffects != ToolCapabilities.IsReadOnly(call.Capability)) &&
              call.State is "KnownNotStarted" or "ConfirmedResult" or "UnknownResult");

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Conflicting legacy tool evidence.");
    }
}
