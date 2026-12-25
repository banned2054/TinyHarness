using TinyHarness.Core.Models.Agent;

namespace TinyHarness.Core.Models.Session;

/// <summary>
///     <para>处理一个回合的独立执行尝试，记录启动时间与唯一终态；已结束的运行不重启或改写。</para>
///     <para>
///         An independent attempt to process a turn, recording its start time and a single terminal outcome;
///         a finished run is never restarted or rewritten.
///     </para>
/// </summary>
public sealed class SessionRun
{
    public SessionRun(string id, string sessionId, string turnId, DateTimeOffset? startedUtc = null,
                      SessionModelSelection? modelSelection = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        Id             = id;
        SessionId      = sessionId;
        TurnId         = turnId;
        StartedUtc     = startedUtc ?? DateTimeOffset.UtcNow;
        ModelSelection = modelSelection;
    }

    public string Id { get; }

    public string SessionId { get; }

    public string TurnId { get; }

    public DateTimeOffset StartedUtc { get; }

    public SessionModelSelection? ModelSelection { get; }

    /// <summary>
    ///     <para>终态写入时间；尚未结束时为 <see langword="null" />。</para>
    ///     <para>When the terminal result was recorded; <see langword="null" /> until finished.</para>
    /// </summary>
    public DateTimeOffset? FinishedUtc { get; private set; }

    /// <summary>
    ///     <para>执行栈产生的终态结果；尚未结束时为 <see langword="null" />。</para>
    ///     <para>The terminal result produced by the execution stack; <see langword="null" /> until finished.</para>
    /// </summary>
    public AgentResult? Result { get; private set; }

    private List<ToolCallRecord>?    _executionRecords;
    private List<int>?               _executionOrders;
    private Dictionary<string, int>? _executionIndexByKey;
    private HashSet<string>?         _unknownSideEffectKeys;

    internal IReadOnlyList<ToolCallRecord>? ExecutionRecords => _executionRecords;

    /// <summary>
    ///     <para>当前已确认投影中是否存在未知结果的副作用调用（O(1) 增量维护）。</para>
    ///     <para>Whether the confirmed projection currently contains any unknown-result side-effect invocation (maintained in O(1)).</para>
    /// </summary>
    internal bool HasUnknownSideEffects => _unknownSideEffectKeys is { Count: > 0 };

    /// <summary>
    ///     <para>运行是否已到达终态。</para>
    ///     <para>Whether the run has reached a terminal result.</para>
    /// </summary>
    public bool IsFinished => Result is not null;

    internal void RecordExecutionIntent(IReadOnlyList<ToolCallRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (IsFinished)
            throw new InvalidOperationException($"Run '{Id}' already finished; execution intent cannot change.");

        _executionRecords      = new List<ToolCallRecord>(records.Count);
        _executionOrders       = new List<int>(records.Count);
        _executionIndexByKey   = new Dictionary<string, int>(records.Count, StringComparer.Ordinal);
        _unknownSideEffectKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
            UpsertExecutionRecordCore(records[i], i);
    }

    /// <summary>
    ///     <para>在存储确认后按声明顺序增量推进单个调用投影，不复制已有调用列表。</para>
    ///     <para>Advances one invocation in declaration order after storage confirmation without copying prior calls.</para>
    /// </summary>
    internal void ApplyConfirmedExecutionDelta(ToolCallRecord snapshot, int? declarationOrder = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (IsFinished)
            throw new InvalidOperationException($"Run '{Id}' already finished; execution intent cannot change.");

        UpsertExecutionRecordCore(snapshot, declarationOrder);
    }

    /// <summary>
    ///     <para>在存储确认后按声明顺序批量推进本轮已确认调用增量。</para>
    ///     <para>Applies a round of confirmed execution deltas in declaration order after storage confirmation.</para>
    /// </summary>
    internal void ApplyConfirmedExecutionDeltas(IReadOnlyList<ToolCallRecord> confirmedDeltas, int? startOrder = null)
    {
        ArgumentNullException.ThrowIfNull(confirmedDeltas);
        if (IsFinished)
            throw new InvalidOperationException($"Run '{Id}' already finished; execution intent cannot change.");

        for (var i = 0; i < confirmedDeltas.Count; i++)
            UpsertExecutionRecordCore(confirmedDeltas[i], startOrder is { } s ? s + i : null);
    }

    /// <summary>
    ///     <para>
    ///         基于已有索引构造仅覆盖本轮待写增量的轻量只读叠加视图，不复制历史记录列表、不重建历史索引，
    ///         也不修改当前已确认投影。
    ///     </para>
    ///     <para>
    ///         Creates a lightweight read-only overlay over the existing index for the current round's pending deltas
    ///         without copying historical records, rebuilding historical indexes, or mutating the confirmed projection.
    ///     </para>
    /// </summary>
    internal PendingExecutionOverlay CreatePendingExecutionOverlay(
        IReadOnlyList<ToolCallRecord> pendingDeltas, int? startOrder = null)
    {
        ArgumentNullException.ThrowIfNull(pendingDeltas);
        if (IsFinished)
            throw new InvalidOperationException($"Run '{Id}' already finished; execution intent cannot change.");

        Dictionary<int, ToolCallRecord>? overridesByIndex = null;
        List<(int Order, ToolCallRecord Record)>? additions = null;
        var nextFallbackOrder = _executionOrders is { Count: > 0 } ? _executionOrders[^1] + 1 : 0;

        for (var i = 0; i < pendingDeltas.Count; i++)
        {
            var delta = pendingDeltas[i];
            var key   = ExecutionRecordKey(delta);
            if (_executionIndexByKey is not null && _executionIndexByKey.TryGetValue(key, out var existingIndex))
            {
                overridesByIndex ??= new Dictionary<int, ToolCallRecord>(pendingDeltas.Count);
                overridesByIndex[existingIndex] = delta;
            }
            else
            {
                additions ??= new List<(int, ToolCallRecord)>(pendingDeltas.Count);
                var order = startOrder is { } s ? s + i : nextFallbackOrder++;
                additions.Add((order, delta));
            }
        }

        if (additions is { Count: > 1 })
            additions.Sort(static (a, b) => a.Order.CompareTo(b.Order));

        return new PendingExecutionOverlay(_executionRecords, _executionOrders, overridesByIndex, additions);
    }

    private void UpsertExecutionRecordCore(ToolCallRecord record, int? declarationOrder)
    {
        _executionRecords      ??= [];
        _executionOrders       ??= [];
        _executionIndexByKey   ??= new Dictionary<string, int>(StringComparer.Ordinal);
        _unknownSideEffectKeys ??= new HashSet<string>(StringComparer.Ordinal);

        var key = ExecutionRecordKey(record);
        if (_executionIndexByKey.TryGetValue(key, out var index))
        {
            _executionRecords[index] = record;
        }
        else
        {
            var order = declarationOrder ?? (_executionOrders.Count > 0 ? _executionOrders[^1] + 1 : 0);
            var insertAt = _executionRecords.Count;
            // 同轮乱序结算（例如先拒绝后序调用再提交前序调用）仅在尾部本轮范围内前移，保持原声明顺序。
            while (insertAt > 0 && _executionOrders[insertAt - 1] > order)
                insertAt--;

            if (insertAt == _executionRecords.Count)
            {
                _executionIndexByKey[key] = insertAt;
                _executionRecords.Add(record);
                _executionOrders.Add(order);
            }
            else
            {
                _executionRecords.Insert(insertAt, record);
                _executionOrders.Insert(insertAt, order);
                for (var i = insertAt; i < _executionRecords.Count; i++)
                    _executionIndexByKey[ExecutionRecordKey(_executionRecords[i])] = i;
            }
        }

        UpdateUnknownSideEffectMembership(key, record);
    }

    private void UpdateUnknownSideEffectMembership(string key, ToolCallRecord record)
    {
        if (record is { SideEffects: true, State: ToolCallExecutionState.UnknownResult })
            _unknownSideEffectKeys!.Add(key);
        else
            _unknownSideEffectKeys?.Remove(key);
    }

    private static string ExecutionRecordKey(ToolCallRecord record) =>
        record.InvocationId is { Length: > 0 } invocationId
            ? $"inv:{invocationId}"
            : $"call:{record.CallId}";

    /// <summary>
    ///     <para>
    ///         不复制历史调用列表的只读待写叠加视图，按声明顺序直接枚举已确认记录与本轮待提交增量。
    ///     </para>
    ///     <para>
    ///         Read-only overlay view enumerating confirmed records merged with current-round pending deltas in
    ///         declaration order without copying historical arrays.
    ///     </para>
    /// </summary>
    internal readonly struct PendingExecutionOverlay
    {
        private readonly List<ToolCallRecord>?                    _baseRecords;
        private readonly List<int>?                               _baseOrders;
        private readonly Dictionary<int, ToolCallRecord>?         _overridesByIndex;
        private readonly List<(int Order, ToolCallRecord Record)>? _additions;

        internal PendingExecutionOverlay(
            List<ToolCallRecord>?                     baseRecords,
            List<int>?                                baseOrders,
            Dictionary<int, ToolCallRecord>?          overridesByIndex,
            List<(int Order, ToolCallRecord Record)>? additions)
        {
            _baseRecords      = baseRecords;
            _baseOrders       = baseOrders;
            _overridesByIndex = overridesByIndex;
            _additions        = additions;
        }

        internal int Count => (_baseRecords?.Count ?? 0) + (_additions?.Count ?? 0);

        internal bool HasUnknownSideEffects()
        {
            foreach (var record in Enumerate())
                if (record is { SideEffects: true, State: ToolCallExecutionState.UnknownResult })
                    return true;
            return false;
        }

        internal IEnumerable<ToolCallRecord> Enumerate()
        {
            var baseCount = _baseRecords?.Count ?? 0;
            var addCount  = _additions?.Count ?? 0;
            var b         = 0;
            var a         = 0;

            while (b < baseCount && a < addCount)
            {
                if (_baseOrders![b] <= _additions![a].Order)
                {
                    yield return _overridesByIndex is not null && _overridesByIndex.TryGetValue(b, out var ov)
                        ? ov
                        : _baseRecords![b];
                    b++;
                }
                else
                {
                    yield return _additions[a].Record;
                    a++;
                }
            }

            while (b < baseCount)
            {
                yield return _overridesByIndex is not null && _overridesByIndex.TryGetValue(b, out var ov)
                    ? ov
                    : _baseRecords![b];
                b++;
            }

            while (a < addCount)
            {
                yield return _additions![a].Record;
                a++;
            }
        }
    }

    /// <summary>
    ///     <para>记录唯一终态；重复结束违反运行生命周期。</para>
    ///     <para>Records the single terminal result; finishing twice violates the run lifecycle.</para>
    /// </summary>
    /// <param name="finishedUtc">
    ///     <para>恢复时保留的原始终态时间；省略时使用当前时间。</para>
    ///     <para>The original terminal time retained during restoration; defaults to the current time.</para>
    /// </param>
    internal void Finish(AgentResult result, DateTimeOffset? finishedUtc = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (Result is not null)
            throw new
                InvalidOperationException($"Run '{Id}' already finished; a run records exactly one terminal result.");

        Result      = result;
        FinishedUtc = finishedUtc ?? DateTimeOffset.UtcNow;
    }
}
