using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>目录条目的显示投影种类与身份；只保存值，不跨回调持有 JSON 元素。</para>
///     <para>
///         The display projection kind and identity of one catalog entry; values only, never retaining JSON
///         elements across callbacks.
///     </para>
/// </summary>
internal sealed record SessionCatalogEntry(
    string  Id,
    string  DisplayId,
    string  Kind,
    long    Sequence,
    int     RecordIndex,
    long    DisplaySequence,
    int     DisplayRecordIndex,
    string  TurnId,
    string? RunId,
    string? InvocationId,
    string? CallId,
    string? ToolName,
    bool    IsProjectedInput,
    long    SourceSequence,
    int     SourceRecordIndex,
    long?   HistorySequence,
    int?    HistoryRecordIndex,
    long?   FactSequence,
    int?    FactRecordIndex,
    bool    UseHistoryDirectly,
    bool    UseHistoryWithImage,
    Guid?   ImageInputId)
{
    internal string ToolKey => $"{RunId}:{InvocationId ?? CallId}";
}

/// <summary>
///     <para>窗口读取方向：从可靠末尾起、锚点之前或锚点之后。</para>
///     <para>The window read direction: from the reliable tail, before an anchor, or after an anchor.</para>
/// </summary>
internal enum HistoryWindowDirection
{
    Tail,
    Earlier,
    Later
}

/// <summary>
///     <para>有界窗口请求：按方向从尾部或锚点一侧读取，受条目数与 UTF-8 投影字节预算限制。</para>
///     <para>
///         A bounded window request: reads from the tail or one side of an anchor within item and UTF-8 projection
///         byte budgets.
///     </para>
/// </summary>
internal sealed record HistoryWindowRequest(
    HistoryWindowDirection            Direction,
    (long Sequence, int RecordIndex)? Anchor,
    int                               MaxItems,
    int                               MaxBytes);

/// <summary>
///     <para>一条超过单项预算、未进入窗口的目录记录的位置与大小。</para>
///     <para>
///         The position and size of one catalog record that exceeded the single-item budget and stayed out of the
///         window.
///     </para>
/// </summary>
internal sealed record HistoryWindowOverflow(string Id, long Sequence, int RecordIndex, int Size);

/// <summary>
///     <para>
///         有界窗口结果：条目按正序排列并附带目录中的完整展示坐标（批次序号与批内位置），两端标记是否仍有
///         未覆盖的目录条目，超限记录单独报告而不静默跳过。
///     </para>
///     <para>
///         A bounded window result: items in forward order with their complete display coordinates (batch sequence and
///         in-batch position) from the catalog, flags for uncovered catalog entries at either end, and oversized
///         records reported separately instead of being skipped silently.
///     </para>
/// </summary>
internal sealed record HistoryWindow(
    IReadOnlyList<SessionHistoryItem>               Items,
    IReadOnlyList<(long Sequence, int RecordIndex)> DisplayPositions,
    bool                                            HasEarlier,
    bool                                            HasLater,
    long                                            UpperSequence,
    long                                            BytesRead,
    string?                                         Warning,
    IReadOnlyList<HistoryWindowOverflow>            Overflow)
{
    /// <summary>
    ///     <para>与 <see cref="Items" /> 一一对应的展示批内位置视图。</para>
    ///     <para>In-batch display record index view aligned with <see cref="Items" />.</para>
    /// </summary>
    internal IReadOnlyList<int> RecordIndexes { get; } = DisplayPositions.Select(position => position.RecordIndex).ToArray();
}

/// <summary>
///     <para>单个过程组在目录中的逻辑范围与已挂载区间外的可补读标记。</para>
///     <para>The logical catalog range of one process group and whether readable entries remain outside its mounted range.</para>
/// </summary>
internal sealed record RunHistoryRange(
    int                               LogicalCount,
    bool                              HasEarlier,
    bool                              HasLater,
    (long Sequence, int RecordIndex)? First,
    (long Sequence, int RecordIndex)? Last);

/// <summary>
///     <para>
///         有界会话历史目录：基于 SQLite v3 业务库维护轻量元数据与尾部展示坐标，按需读取窗口正文、
///         过程组范围与整轮复制内容。
///     </para>
///     <para>
///         A bounded session-history catalog backed by the SQLite v3 content database: retains lightweight metadata
///         and tail display coordinates while reading window bodies, process-group ranges, and turn-copy content on
///         demand.
///     </para>
/// </summary>
internal sealed partial class SessionHistoryCatalog
{
    /// <summary>
    ///     <para>单个会话目录的条目硬上限契约常数。</para>
    ///     <para>The hard cap contract constant for entries retained by one session catalog.</para>
    /// </summary>
    internal const int MaxCatalogEntries = 50_000;

    private const int MaxCachedRunSummaries = 64;

    private readonly string _sessionId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<SessionCatalogEntry> _entries = [];
    private SessionCatalogMetadata _metadata = new();
    private long _upperSequence;
    private long _reliableUpperSequence;
    private long _version;

    internal int CatalogVersion => (int)Interlocked.Read(ref _version);
    internal int FullScanCount => 0;
    internal int BatchReadCount => 0;
    internal int RelocatableSegmentCount => 0;
    internal int CachedSegmentEntryCount => 0;

    /// <summary>
    ///     <para>当前目录保留的条目数；供页面在首屏前判断是否启用有界窗口。</para>
    ///     <para>The number of entries the catalog currently retains; lets the page decide on a bounded window before the first screen.</para>
    /// </summary>
    internal int EntryCount => _entries.Count;

    /// <summary>
    ///     <para>是否存在超出当前驻留尾部的可按需补读的较早记录。</para>
    ///     <para>Whether earlier records outside the resident tail remain readable on demand.</para>
    /// </summary>
    internal bool HasRelocatableEarlier => _partialContent;

    /// <summary>
    ///     <para>目录截断说明；SQLite v3 目录通过数据库窗口按需补读全部历史，始终为 null。</para>
    ///     <para>Catalog truncation notice; always null for SQLite v3 catalogs because all history remains readable through database windows.</para>
    /// </summary>
    internal string? TruncationNotice => null;

    private SessionHistoryCatalog(string directory, string path, string sessionId)
    {
        _ = directory;
        _ = path;
        _sessionId = sessionId;
    }

    /// <summary>
    ///     <para>返回当前目录的稳定元素读取入口；仅在目录刷新后失效。</para>
    ///     <para>Returns the current catalog entries for on-demand reads; invalidated when the catalog refreshes.</para>
    /// </summary>
    internal (long Version, IReadOnlyList<SessionCatalogEntry> Entries) SnapshotEntries() =>
        (Volatile.Read(ref _version), _entries);

    /// <summary>
    ///     <para>返回当前轻量元数据。</para>
    ///     <para>Returns the current lightweight metadata.</para>
    /// </summary>
    internal SessionCatalogMetadata Metadata => _metadata;

    /// <summary>
    ///     <para>返回当前目录警告；SQLite v3 目录无半行读取警告，始终为 null。</para>
    ///     <para>Returns the current catalog warning; always null for SQLite v3 catalogs.</para>
    /// </summary>
    internal string? Warning => null;

    /// <summary>
    ///     <para>返回捕获的快照提交上界。</para>
    ///     <para>Returns the captured snapshot commit upper bound.</para>
    /// </summary>
    internal long UpperSequence => _upperSequence;

    /// <summary>
    ///     <para>返回当前最新可靠提交上界。</para>
    ///     <para>Returns the latest reliable commit upper bound.</para>
    /// </summary>
    internal long ReliableUpperSequence => _reliableUpperSequence;

    /// <summary>
    ///     <para>检查业务库提交水位变化并在必要时刷新目录元数据与尾部坐标。</para>
    ///     <para>Checks for content-database commit advances and refreshes catalog metadata and tail coordinates when needed.</para>
    /// </summary>
    internal Task EnsureFreshAsync(CancellationToken cancellationToken) =>
        RefreshContentAsync(cancellationToken);

    /// <summary>
    ///     <para>
    ///         读取一个有界窗口：尾部从最新条目向前聚集，更早／更晚从锚点一侧开始；条目数或 UTF-8 投影预算先到者
    ///         截止，单项超过预算只记录位置与大小而不抛出，结果始终按正序返回并标明两端是否仍有未覆盖条目。
    ///     </para>
    ///     <para>
    ///         Reads one bounded window: the tail gathers backwards from the newest entry while earlier/later start from
    ///         one side of the anchor; the item count or UTF-8 projection budget seals the window first, an item above the
    ///         budget is recorded by position and size instead of thrown, and the result is always in forward order with
    ///         flags for uncovered entries at either end.
    ///     </para>
    /// </summary>
    internal Task<HistoryWindow> ReadWindowAsync(HistoryWindowRequest request, CancellationToken cancellationToken) =>
        ReadContentWindowAsync(request, null, null, cancellationToken);

    /// <summary>
    ///     <para>按需跨全部历史读取有界窗口；在 SQLite v3 目录上直接委托窗口查询。</para>
    ///     <para>Reads a bounded window across all history on demand; delegates directly to the SQLite v3 window query.</para>
    /// </summary>
    internal Task<HistoryWindow> ReadSegmentedWindowAsync(
        HistoryWindowRequest request, CancellationToken cancellationToken) =>
        ReadContentWindowAsync(request, null, null, cancellationToken);

    /// <summary>
    ///     <para>
    ///         读取指定过程组（Run）的有界窗口：仅筛选属于该 Run 的过程说明与工具记录，预算、正序结果、超限报告
    ///         及快照校验与主时间线 <see cref="ReadWindowAsync" /> 一致。
    ///     </para>
    ///     <para>
    ///         Reads one bounded window scoped to a single process group (run): filters only process and tool entries
    ///         belonging to that run while sharing the budgets, forward ordering, overflow reporting, and snapshot checks
    ///         of <see cref="ReadWindowAsync" />.
    ///     </para>
    /// </summary>
    internal Task<HistoryWindow> ReadRunWindowAsync(
        string runId, HistoryWindowRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return ReadContentWindowAsync(request, runId, null, cancellationToken);
    }

    /// <summary>
    ///     <para>按稳定展示键（消息 ID 或工具键）在驻留目录的指定过程组内定位展示坐标；找不到时返回 null。</para>
    ///     <para>Locates a resident catalog entry inside a process group by stable display key (message id or tool key), returning null when not found.</para>
    /// </summary>
    internal (long Sequence, int RecordIndex)? FindRunEntryPosition(string runId, string stableKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        var entries = _entries;
        foreach (var entry in entries)
        {
            if (!IsGroupEntryForRun(entry, runId)) continue;
            if (string.Equals(entry.DisplayId, stableKey, StringComparison.Ordinal) ||
                (entry.Kind == SessionHistoryKind.Tool &&
                 string.Equals(entry.ToolKey, stableKey, StringComparison.Ordinal)))
                return (entry.DisplaySequence, entry.DisplayRecordIndex);
        }

        return null;
    }

    /// <summary>
    ///     <para>
    ///         围绕指定稳定展示键读取过程组内一段连续有界窗口：包含目标条目本身并向两侧扩展，受条目数与 UTF-8
    ///         字节预算约束。
    ///     </para>
    ///     <para>
    ///         Reads a contiguous bounded window within a process group centered around the given stable display key:
    ///         includes the target entry and expands outward within the item and UTF-8 byte budgets.
    ///     </para>
    /// </summary>
    internal async Task<HistoryWindow?> ReadRunWindowAroundAsync(
        string runId, string stableKey, int maxItems, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        return await ReadContentWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, maxItems, maxBytes),
            runId, stableKey, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>异步预计算并缓存单个过程组的逻辑计数与起止坐标，供 UI 线程零扫描刷新组范围。</para>
    ///     <para>Asynchronously computes and caches a process group's logical count and bounds so the UI thread refreshes group range without scanning.</para>
    /// </summary>
    internal Task EnsureRunRangeSummaryAsync(string runId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return EnsureRunRangeSummariesAsync([runId], cancellationToken);
    }

    /// <summary>
    ///     <para>批量读取并缓存缺失的过程组范围摘要，保证本批请求的 Run 均驻留于当前缓存中。</para>
    ///     <para>Batch-loads and caches missing process-group range summaries, retaining all runs requested in the current batch.</para>
    /// </summary>
    internal Task EnsureRunRangeSummariesAsync(IReadOnlyCollection<string> runIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        return EnsureContentRunRangesAsync(runIds, cancellationToken);
    }

    internal async Task<RunHistoryRange> DescribeRunRangeAsync(
        string runId, (long Sequence, int RecordIndex)? first, (long Sequence, int RecordIndex)? last,
        CancellationToken cancellationToken)
    {
        await EnsureRunRangeSummaryAsync(runId, cancellationToken).ConfigureAwait(false);
        return DescribeRunRange(runId, first, last);
    }

    private sealed record RunHistorySummary(
        int                               LogicalCount,
        (long Sequence, int RecordIndex)? RunFirst,
        (long Sequence, int RecordIndex)? RunLast);

    internal static bool IsGroupEntryForRun(SessionCatalogEntry entry, string runId) =>
        !entry.IsProjectedInput &&
        string.Equals(entry.RunId ?? entry.TurnId, runId, StringComparison.Ordinal) &&
        entry.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool;

    /// <summary>
    ///     <para>
    ///         计算指定过程组在当前目录快照中的逻辑范围与已挂载边界外的可补读标记；不加门，供页面在提交与
    ///         淘汰后刷新组内范围。
    ///     </para>
    ///     <para>
    ///         Computes the logical range of one process group in the current catalog snapshot and whether readable
    ///         entries remain outside its mounted bounds; lock-free so the page can refresh group range after commits and
    ///         eviction.
    ///     </para>
    /// </summary>
    internal bool TryGetExactRunRange(string runId, (long Sequence, int RecordIndex)? first,
                                      (long Sequence, int RecordIndex)? last, out RunHistoryRange range)
    {
        if (_partialContent)
        {
            if (_contentRanges.TryGetValue(runId, out var contentRange))
            {
                range = BuildRangeFromSummary(contentRange, first, last);
                return true;
            }

            range = null!;
            return false;
        }

        range = DescribeRunRange(runId, first, last);
        return true;
    }

    private static RunHistoryRange BuildRangeFromSummary(
        RunHistorySummary summary, (long Sequence, int RecordIndex)? first, (long Sequence, int RecordIndex)? last)
    {
        if (first is null || last is null)
            return new RunHistoryRange(summary.LogicalCount, summary.LogicalCount > 0, false,
                                       summary.RunFirst, summary.RunLast);
        var cachedHasEarlier = summary.RunFirst is { } rf &&
                               Compare(rf.Sequence, rf.RecordIndex, first.Value.Sequence, first.Value.RecordIndex) < 0;
        var cachedHasLater = summary.RunLast is { } rl &&
                             Compare(rl.Sequence, rl.RecordIndex, last.Value.Sequence, last.Value.RecordIndex) > 0;
        return new RunHistoryRange(summary.LogicalCount, cachedHasEarlier, cachedHasLater,
                                   summary.RunFirst, summary.RunLast);
    }

    internal RunHistoryRange DescribeRunRange(string runId, (long Sequence, int RecordIndex)? first,
                                              (long Sequence, int RecordIndex)? last)
    {
        if (_contentRanges.TryGetValue(runId, out var contentRange))
            return BuildRangeFromSummary(contentRange, first, last);

        var entries     = _entries;
        var logicalKeys = new HashSet<string>(StringComparer.Ordinal);
        (long Sequence, int RecordIndex)? runFirst = null;
        (long Sequence, int RecordIndex)? runLast  = null;
        var hasEarlier = false;
        var hasLater   = false;
        foreach (var entry in entries)
        {
            if (!IsGroupEntryForRun(entry, runId)) continue;
            var key = entry.Kind == SessionHistoryKind.Tool ? entry.ToolKey : entry.DisplayId;
            logicalKeys.Add(key);
            var pos = (entry.DisplaySequence, entry.DisplayRecordIndex);
            runFirst ??= pos;
            runLast = pos;
            if (first is { } f && Compare(pos.DisplaySequence, pos.DisplayRecordIndex, f.Sequence, f.RecordIndex) < 0)
                hasEarlier = true;
            if (last is { } l && Compare(pos.DisplaySequence, pos.DisplayRecordIndex, l.Sequence, l.RecordIndex) > 0)
                hasLater = true;
        }

        if (first is null || last is null)
            return new RunHistoryRange(logicalKeys.Count, hasEarlier || logicalKeys.Count > 0, false, runFirst, runLast);
        return new RunHistoryRange(logicalKeys.Count, hasEarlier, hasLater, runFirst, runLast);
    }

    /// <summary>
    ///     <para>
    ///         判断已覆盖的两个展示位置之外是否仍有未覆盖的目录条目；只读当前目录元数据，
    ///         不加门、不访问磁盘，供页面在提交与淘汰后准确刷新两端标记。
    ///     </para>
    ///     <para>
    ///         Reports whether uncovered catalog entries remain beyond two covered display positions; lock-free
    ///         metadata check without disk I/O so the page refreshes coverage flags after commits and eviction.
    ///     </para>
    /// </summary>
    internal (bool HasEarlier, bool HasLater) DescribeRange(long firstSequence, int firstRecordIndex,
                                                            long lastSequence, int lastRecordIndex)
    {
        var entries    = _entries;
        var hasEarlier = (_contentFirst is { } head && head.CompareTo((firstSequence, firstRecordIndex)) < 0) ||
                         LowerBound(entries, firstSequence, firstRecordIndex) > 0;
        var hasLater   = UpperBound(entries, lastSequence, lastRecordIndex) < entries.Count;
        return (hasEarlier, hasLater);
    }

    /// <summary>
    ///     <para>判断是否不存在超出驻留尾部的更早未加载内容；部分加载时返回 false 以保留向早端补读。</para>
    ///     <para>Returns whether no earlier unloaded entries exist outside the resident tail; returns false when partially loaded.</para>
    /// </summary>
    internal bool AreEarlierSegmentsOwnedBy(long firstSequence, int firstRecordIndex, IReadOnlySet<string> ownedRuns) =>
        !_partialContent;

    /// <summary>
    ///     <para>判断是否不存在位于驻留尾部之后的独立分段；SQLite v3 驻留窗口始终贴合当前最新上界，返回 true。</para>
    ///     <para>Returns whether no independent later segments exist beyond the resident tail; always true for SQLite v3 catalogs.</para>
    /// </summary>
    internal bool AreLaterSegmentsOwnedBy(long lastSequence, int lastRecordIndex, IReadOnlySet<string> ownedRuns) =>
        true;

    /// <summary>
    ///     <para>按展示位置二分定位：返回首个不早于该位置的条目索引。</para>
    ///     <para>Binary-searches by display position: returns the index of the first entry not before the position.</para>
    /// </summary>
    private static int LowerBound(IReadOnlyList<SessionCatalogEntry> entries, long sequence, int recordIndex)
    {
        int low = 0, high = entries.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Compare(entries[middle].DisplaySequence, entries[middle].DisplayRecordIndex, sequence, recordIndex) < 0)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    /// <summary>
    ///     <para>按展示位置二分定位：返回首个晚于该位置的条目索引。</para>
    ///     <para>Binary-searches by display position: returns the index of the first entry after the position.</para>
    /// </summary>
    private static int UpperBound(IReadOnlyList<SessionCatalogEntry> entries, long sequence, int recordIndex)
    {
        int low = 0, high = entries.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Compare(entries[middle].DisplaySequence, entries[middle].DisplayRecordIndex, sequence, recordIndex) <= 0)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    private static int Compare(long leftSequence, int leftIndex, long rightSequence, int rightIndex)
    {
        var sequenceComparison = leftSequence.CompareTo(rightSequence);
        return sequenceComparison != 0 ? sequenceComparison : leftIndex.CompareTo(rightIndex);
    }

    /// <summary>
    ///     <para>测试注入点：在目录刷新前等待一次，供桌面并发验收阻塞读取；生产不设置。</para>
    ///     <para>Test seam awaited once before catalog refresh to block reads for desktop concurrency acceptance; production leaves it unset.</para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestGate { get; set; }

    /// <summary>
    ///     <para>测试注入点：在窗口读取交付前等待一次，供桌面并发验收阻塞读取本身；生产不设置。</para>
    ///     <para>Test seam awaited once before delivering a window read for desktop concurrency acceptance; production leaves it unset.</para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestPageGate { get; set; }

    /// <summary>
    ///     <para>测试注入点：在批量组摘要读取前等待或注入取消/失败，用于确定性验证后台刷新生命周期；生产不设置。</para>
    ///     <para>Test seam awaited before batch run-summary reads to test cancellation, re-entry, and failure deterministically; production leaves it unset.</para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestSummaryGate { get; set; }

    /// <summary>
    ///     <para>测试注入点：改写目录驻留尾部条目上限，用于以小样本触发部分加载路径；生产不设置。</para>
    ///     <para>Test seam overriding the resident tail entry cap to exercise partial-catalog paths on small samples; production leaves it unset.</para>
    /// </summary>
    internal int? TestMaxCatalogEntries { get; set; }

    /// <summary>
    ///     <para>测试注入点：以指定驻留上限立即刷新目录，用于验证部分加载与按需窗口补读；生产不调用。</para>
    ///     <para>Test seam refreshing the catalog immediately under a given resident cap to verify partial loading and on-demand window reads; never called in production.</para>
    /// </summary>
    internal Task TestRebuildWithEntryCapAsync(int maxEntries, CancellationToken cancellationToken)
    {
        TestMaxCatalogEntries = maxEntries;
        return RefreshContentAsync(cancellationToken, force : true);
    }
}
