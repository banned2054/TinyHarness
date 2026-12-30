using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>目录中一个批次的原始字节区间与内容摘要。</para>
///     <para>The raw byte span and content digest of one cataloged batch.</para>
/// </summary>
internal sealed record SessionCatalogBatch(long Sequence, long Offset, int Length, string Digest);

/// <summary>
///     <para>目录条目的显示投影种类与身份；只保存值，不跨回调持有 JSON 元素。</para>
///     <para>
///         The display projection kind and identity of one catalog entry; values only, never retaining JSON
///         elements across callbacks.
///     </para>
/// </summary>
internal sealed record SessionCatalogEntry(
    string   Id,
    string   DisplayId,
    string   Kind,
    long     Sequence,
    int      RecordIndex,
    long     DisplaySequence,
    int      DisplayRecordIndex,
    string   TurnId,
    string?  RunId,
    string?  InvocationId,
    string?  CallId,
    string?  ToolName,
    bool     IsProjectedInput,
    long     SourceSequence,
    int      SourceRecordIndex,
    long?    HistorySequence,
    int?     HistoryRecordIndex,
    long?    FactSequence,
    int?     FactRecordIndex,
    bool     UseHistoryDirectly,
    bool     UseHistoryWithImage,
    Guid?    ImageInputId)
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
    HistoryWindowDirection           Direction,
    (long Sequence, int RecordIndex)? Anchor,
    int                              MaxItems,
    int                              MaxBytes);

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
///         有界会话历史目录：一次可靠前缀扫描建立元数据与目录，后续滚动与整轮复制按批次定位读取，
///         截断、替换或不匹配时废弃并按有界扫描重建。
///     </para>
///     <para>
///         A bounded session-history catalog: one reliable-prefix scan builds metadata and the catalog, later
///         scrolling and turn copy read only the needed batches, and truncation, replacement, or mismatch discards
///         it and rebuilds with bounded scans.
///     </para>
/// </summary>
internal sealed partial class SessionHistoryCatalog
{
    /// <summary>
    ///     <para>
    ///         单个会话目录保留的条目硬上限（投影后的 history 记录与投影输入）：超过时丢弃最旧四分之一并裁剪
    ///         不再被引用的批次，最新部分保持可浏览，<see cref="TruncationNotice" /> 明示不可展示范围。
    ///     </para>
    ///     <para>
    ///         The hard cap of entries one session catalog retains (projected history records and inputs): above it the
    ///         oldest quarter is dropped and unreferenced batches are pruned, the latest part stays browsable, and
    ///         <see cref="TruncationNotice" /> states the range that cannot be shown.
    ///     </para>
    /// </summary>
    internal const int MaxCatalogEntries = 50_000;

    private const int MaxRelocatableSegments = 64;
    private const int MaxCachedRunSummaries  = 64;

    private readonly string _directory;
    private readonly string _path;
    private readonly string _sessionId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<SessionCatalogEntry> _entries = [];
    private IReadOnlyDictionary<long, SessionCatalogBatch> _batches = new Dictionary<long, SessionCatalogBatch>();
    private List<CatalogSegmentDescriptor> _earlierSegments = [];
    private List<ProjectTransition> _projectTransitions = [];
    private MaterializedCatalogSegment? _cachedSegment;
    private RunRangeSummaryCache? _runSummarySnapshot;
    private int _segmentChunkLoadCount;
    private SessionCatalogMetadata _metadata = new();
    private string? _fileIdentity;
    private long    _capturedLength;
    private long    _lastWriteTicks;
    private long    _upperSequence;
    private long    _reliableUpperSequence;
    // 日志自身（叠加业务库归属之前）的归属状态：后缀续扫必须延续同一日志快照的校验状态。
    // The log's own assignment state before the business-placement overlay: suffix continuation validates the same snapshot.
    private string? _logBoundProjectId;
    private SessionProjectAssignmentState _logAssignmentState =
        SessionProjectAssignmentState.PendingInitialization;
    private string? _warning;
    private int     _fullScanCount;
    private long    _version;
    private int     _batchReadCount;
    private long    _batchReadBytes;
    private long    _truncatedEntries;
    private string? _truncationNotice;
    private bool    _requiresRecovery;
    private HashSet<string>? _imageTurnIds;
    private HashSet<string>? _unboundInputTurnIds;
    private long    _reconciledRebuildSequence;

    internal int FullScanCount => Volatile.Read(ref _fullScanCount);
    internal int CatalogVersion => (int)Interlocked.Read(ref _version);
    internal int BatchReadCount => Volatile.Read(ref _batchReadCount);

    /// <summary>
    ///     <para>当前目录保留的条目数；供页面在首屏前判断是否启用有界窗口。</para>
    ///     <para>The number of entries the catalog currently retains; lets the page decide on a bounded window before the first screen.</para>
    /// </summary>
    internal int EntryCount => _entries.Count;

    /// <summary>
    ///     <para>目录对应的逻辑总条目数（含可通过有界分段重定位补读的较早条目）。</para>
    ///     <para>Total logical entry count represented by the catalog, including earlier entries reachable through relocatable segments.</para>
    /// </summary>
    internal int TotalLogicalEntryCount => _entries.Count + (int)Math.Min(_truncatedEntries, int.MaxValue);

    /// <summary>
    ///     <para>是否存在可通过有界分段按需重定位补读的较早记录。</para>
    ///     <para>Whether earlier records outside the resident entry cap remain readable through relocatable segments.</para>
    /// </summary>
    internal bool HasRelocatableEarlier => _earlierSegments.Count > 0 || _partialContent;

    /// <summary>
    ///     <para>当前保留的可重定位较早分段数（有界，最多 <see cref="MaxRelocatableSegments" />）。</para>
    ///     <para>Number of relocatable earlier segments retained (bounded to <see cref="MaxRelocatableSegments" />).</para>
    /// </summary>
    internal int RelocatableSegmentCount => _earlierSegments.Count;

    /// <summary>
    ///     <para>当前单块物化缓存的条目数（用于验证合并分段后仍严格有界）；未缓存时为 0。</para>
    ///     <para>Entry count currently held in the single materialized segment cache (verifies merged segments stay bounded); 0 when empty.</para>
    /// </summary>
    internal int CachedSegmentEntryCount => _cachedSegment?.Entries.Count ?? 0;

    /// <summary>
    ///     <para>累计从磁盘流式物化分段子块的次数，供多 Run 批量摘要与读取放大回归核对。</para>
    ///     <para>Cumulative count of segment chunks materialized from disk, used to verify batch summary scan counts.</para>
    /// </summary>
    internal int SegmentChunkLoadCount => Volatile.Read(ref _segmentChunkLoadCount);

    private int SegmentChunkCap => Math.Max(1, Math.Min(TestMaxCatalogEntries ?? MaxCatalogEntries, MaxCatalogEntries));

    /// <summary>
    ///     <para>
    ///         目录因硬上限丢弃最旧条目时的说明；为空表示目录完整。它与日志半行等读取警告分开维护，
    ///         不触发追加核对时的整体重建。
    ///     </para>
    ///     <para>
    ///         The notice set when the hard cap dropped the oldest entries; null means the catalog is complete. It is kept
    ///         apart from read warnings such as partial tail lines and never triggers a wholesale rebuild on append checks.
    ///     </para>
    /// </summary>
    internal string? TruncationNotice => _truncationNotice;

    private SessionHistoryCatalog(string directory, string path, string sessionId)
    {
        _directory = directory;
        _path      = path;
        _sessionId = sessionId;
    }

    /// <summary>
    ///     <para>
    ///         读取日志目录建立目录快照；删除墓碑优先于日志存在性，路径与上限校验与严格恢复一致。
    ///     </para>
    ///     <para>
    ///         Builds a catalog snapshot for the log; a deletion tombstone wins over log existence, and path and
    ///         ceiling validation match strict recovery.
    ///     </para>
    /// </summary>
    internal static async Task<SessionHistoryCatalog?> LoadAsync(
        string directory, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new SessionStoreException($"'{sessionId}' is not a valid session id.");
        sessionId = sessionId.ToLowerInvariant();
        var deleted = await SessionStoreTombstoneStore.TryLoadForReadsAsync(directory, cancellationToken)
                                                      .ConfigureAwait(false);
        if (deleted is not null && deleted.Contains(sessionId))
            throw new SessionStoreException($"Session '{sessionId}' has been deleted and cannot be reopened.");
        var path = SessionLogAccessProbe.LegacyLogPath(directory, sessionId);
        SessionStorePaths.EnsureStoreLeaf(directory, path);
        if (!File.Exists(path)) return null;
        var catalog = new SessionHistoryCatalog(directory, path, sessionId);
        await catalog.RebuildAsync(cancellationToken).ConfigureAwait(false);
        return catalog;
    }

    /// <summary>
    ///     <para>返回当前目录的稳定元素读取入口；仅在目录重建后失效。</para>
    ///     <para>Returns the current catalog entries for on-demand reads; invalidated when the catalog rebuilds.</para>
    /// </summary>
    internal (long Version, IReadOnlyList<SessionCatalogEntry> Entries) SnapshotEntries() =>
        (Volatile.Read(ref _version), _entries);

    /// <summary>
    ///     <para>返回当前轻量元数据。</para>
    ///     <para>Returns the current lightweight metadata.</para>
    /// </summary>
    internal SessionCatalogMetadata Metadata => _metadata;

    /// <summary>
    ///     <para>返回当前目录警告。</para>
    ///     <para>Returns the current catalog warning.</para>
    /// </summary>
    internal string? Warning => _warning;

    /// <summary>
    ///     <para>返回捕获的可靠前缀上界；正常追加不移动该旧快照上界。</para>
    ///     <para>Returns the captured reliable-prefix upper bound; normal appends keep this old snapshot bound.</para>
    /// </summary>
    internal long UpperSequence => _upperSequence;

    /// <summary>
    ///     <para>返回合并追加后的最新可靠上界。</para>
    ///     <para>Returns the latest reliable bound including appended records.</para>
    /// </summary>
    internal long ReliableUpperSequence => _reliableUpperSequence;

    /// <summary>
    ///     <para>检查文件变化：正常追加只扫描后缀并按原始位置合并；截断或替换时整体废弃重建。</para>
    ///     <para>
    ///         Checks file changes: normal appends scan only the suffix and merge by original position, while
    ///         truncation or replacement discards and rebuilds the catalog.
    ///     </para>
    /// </summary>
    internal async Task EnsureFreshAsync(CancellationToken cancellationToken)
    {
        if (_contentDatabase is not null)
        {
            await RefreshContentAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
            var info = new FileInfo(_path);
            if (!info.Exists)
            {
                _reconciledRebuildSequence = 0;
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var identity = FileIdentityOf(_path);
            if (!string.Equals(identity, _fileIdentity, StringComparison.Ordinal) ||
                info.Length < _capturedLength ||
                (info.Length == _capturedLength &&
                 info.LastWriteTimeUtc.Ticks != _lastWriteTicks))
            {
                _reconciledRebuildSequence = 0;
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            if (info.Length == _capturedLength) return;
            if (_warning is not null)
            {
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var beforeVersion = _version;
            var captured      = info.Length;
            if (TestGate is not null) await TestGate(cancellationToken).ConfigureAwait(false);
            var scan          = await ScanSuffixAsync(captured, cancellationToken).ConfigureAwait(false);
            if (scan is null)
            {
                if (_version == beforeVersion)
                {
                    var oldEntries = _entries;
                    var oldUpper   = _reliableUpperSequence;
                    await RebuildAsync(cancellationToken).ConfigureAwait(false);
                    // 仅当旧前缀 <= oldUpper 内的条目实际发生坐标或绑定变化时才推进旧游标回退水位；
                    // 仅新增更晚轮次且旧前缀条目保持不变时，旧游标可直接命中当前目录而无需额外前缀回扫。
                    if (PrefixEntriesChanged(oldEntries, _entries, oldUpper))
                        _reconciledRebuildSequence = Math.Max(_reconciledRebuildSequence, _reliableUpperSequence);
                }

                return;
            }

            _capturedLength   = captured;
            _lastWriteTicks   = new FileInfo(_path).LastWriteTimeUtc.Ticks;
            _reliableUpperSequence = scan.Value.LastSequence;
            // 后缀扫描的半行警告必须并入目录状态：此后任何追加核对都走整体废弃重建。
            // The suffix scan's partial-tail warning joins the catalog state: any later reconciliation rebuilds wholesale.
            _warning          = scan.Value.Warning;
            Interlocked.Increment(ref _version);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>
    ///         读取一页目录历史；保持正序、游标、200 项与 8 MiB UTF-8 投影预算及单项超限报错语义。
    ///     </para>
    ///     <para>
    ///         Reads one catalog history page preserving forward order, cursors, the 200-item and 8 MiB UTF-8
    ///         projection budgets, and explicit single-item overflow errors.
    ///     </para>
    /// </summary>
    internal async Task<SessionHistoryPage> ReadPageAsync(
        int limit, SessionHistoryCursor? cursor, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > SessionHistoryPagingLimits.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(limit),
                                                  $"Page limit must be between 1 and {SessionHistoryPagingLimits.MaxPageItems}.");
        if (cursor is not null) ValidateCursor(cursor);
        if (TestPageGate is not null) await TestPageGate(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var initialBytes = _batchReadBytes;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
                    if (cursor is not null && cursor.UpperSequence < _reconciledRebuildSequence)
                    {
                        // 增量对账重建可能把旧未绑定输入重排或绑定到更新批次：早于该重建上界的旧分页游标回退到严格前缀读取，
                        // 保持“固定快照上界、不重不漏”的既有游标契约。
                        return await new SessionHistoryReader()
                            .ReadPageAsync(_directory, _sessionId, limit, cursor, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    var entries = _entries;
                    var cache = new Dictionary<long, SessionLogRecord[]>();

                    var items     = new List<SessionHistoryItem>(limit);
                    var pageBytes = 0;
                    var pageSealed = false;
                    var exceededBudget = false;
                    var cursorPositionValidated = cursor is null;
                    var lastSequence = cursor?.LastSequence ?? 0;
                    var lastRecordIndex = cursor?.LastRecordIndex ?? -1;
                    var upper = cursor?.UpperSequence ?? _reliableUpperSequence;
                    if (upper > _reliableUpperSequence)
                        throw new SessionStoreException("The history cursor exceeds the reliable log prefix.");

                    foreach (var entry in entries)
                    {
                        if (entry.DisplaySequence > upper) continue;
                        if (cursor is not null)
                        {
                            var compare = Compare(entry.DisplaySequence, entry.DisplayRecordIndex, cursor.LastSequence,
                                                  cursor.LastRecordIndex);
                            if (compare < 0) continue;
                            if (compare == 0)
                            {
                                cursorPositionValidated = true;
                                continue;
                            }
                        }

                        SessionHistoryItem? item;
                        try
                        {
                            item = await ReadEntryCoreAsync(entry, cache, cancellationToken).ConfigureAwait(false);
                        }
                        catch (SessionStoreException exception)
                        {
                            throw new CatalogSnapshotInvalidException(exception);
                        }
                        if (TestAfterPageItem is not null)
                            await TestAfterPageItem(cancellationToken).ConfigureAwait(false);

                        if (item is null) continue;
                        item = item.WithImageInputDisplayId();
                        var size = ItemSize(item);
                        if (size > (TestPageByteLimit ?? SessionHistoryPagingLimits.MaxPageBytes) - pageBytes)
                        {
                            if (items.Count == 0)
                                throw new SessionStoreException(
                                    $"A single history item exceeds the {SessionHistoryPagingLimits.MaxPageBytes:N0}-byte page budget; it cannot be returned without omission.");
                            pageSealed = true;
                            exceededBudget = true;
                            break;
                        }

                        items.Add(item);
                        pageBytes += size;
                        lastSequence = entry.DisplaySequence;
                        lastRecordIndex = entry.DisplayRecordIndex;
                        if (items.Count == limit)
                        {
                            pageSealed = true;
                            break;
                        }
                    }

                    if (!cursorPositionValidated)
                        throw new SessionStoreException("The history cursor position does not identify a history record or user input.");
                    var warning = _warning;
                    var nextCursor = pageSealed && items.Count > 0
                        ? new SessionHistoryCursor(_sessionId, upper, lastSequence, lastRecordIndex, warning)
                        : null;
                    if (exceededBudget && warning is null)
                        warning = $"Page stopped at the {SessionHistoryPagingLimits.MaxPageBytes:N0}-byte UTF-8 item budget; continue with NextCursor.";
                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot())
                        throw new CatalogSnapshotInvalidException(
                            new SessionStoreException("Session log changed during page reading."));
                    return new SessionHistoryPage(items, nextCursor, upper, _reliableUpperSequence,
                                                  _batchReadBytes - initialBytes, warning);
                }
                catch (CatalogSnapshotInvalidException) when (attempt == 0)
                {
                    await RebuildAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CatalogSnapshotInvalidException exception)
                {
                    throw exception.StoreException;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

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
    /// <param name="request">
    ///     <para>方向、锚点与预算；只有更早／更晚窗口需要锚点，锚点不要求对应某条记录。</para>
    ///     <para>The direction, anchor, and budgets; only earlier/later windows need an anchor, which need not match a record.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消读取。</para>
    ///     <para>Cancels the read.</para>
    /// </param>
    /// <returns>
    ///     <para>正序条目及其真实批内位置、两端覆盖标记、可靠前缀、读取量、警告与超限记录。</para>
    ///     <para>Forward-ordered items with their true in-batch positions, coverage flags, the reliable prefix, read volume, warnings, and oversized records.</para>
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <para>条目数或字节预算不在 1 至单页上限之间时抛出。</para>
    ///     <para>Thrown when the item or byte budget is outside 1 through the single-page ceiling.</para>
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <para>尾部窗口带锚点，或更早／更晚窗口缺少有效锚点时抛出。</para>
    ///     <para>Thrown when a tail window carries an anchor or an earlier/later window lacks a valid anchor.</para>
    /// </exception>
    /// <exception cref="SessionStoreException">
    ///     <para>会话已删除、目录快照无效或文件在读取期间被替换时抛出。</para>
    ///     <para>Thrown when the session was deleted, the catalog snapshot is invalid, or the file changed during the read.</para>
    /// </exception>
    internal async Task<HistoryWindow> ReadWindowAsync(HistoryWindowRequest request, CancellationToken cancellationToken) =>
        _contentDatabase is null
            ? await ReadWindowCoreAsync(request, predicate: null, cancellationToken).ConfigureAwait(false)
            : await ReadContentWindowAsync(request, null, null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    ///     <para>
    ///         支持可重定位分段的有界窗口读取：驻留条目仍受 <see cref="MaxCatalogEntries" /> 约束，但超出驻留上限的
    ///         较早记录可通过有界分段按需扫描补读，正反遍历均不丢失最早／中间／尾部记录；旧 <see cref="ReadWindowAsync" />
    ///         与 <see cref="ReadPageAsync" /> 契约保持不变。
    ///     </para>
    ///     <para>
    ///         Reads a bounded window across relocatable segments: resident entries stay capped at
    ///         <see cref="MaxCatalogEntries" />, yet earlier records beyond the cap reload on demand from bounded
    ///         segment spans so forward and reverse traversal reach earliest, middle, and tail entries; legacy
    ///         <see cref="ReadWindowAsync" /> and <see cref="ReadPageAsync" /> contracts remain unchanged.
    ///     </para>
    /// </summary>
    internal async Task<HistoryWindow> ReadSegmentedWindowAsync(
        HistoryWindowRequest request, CancellationToken cancellationToken) =>
        await ReadSegmentedWindowCoreAsync(request, predicate: null, runId: null, cancellationToken)
            .ConfigureAwait(false);

    private async Task<HistoryWindow> ReadSegmentedWindowCoreAsync(
        HistoryWindowRequest request, Func<SessionCatalogEntry, bool>? predicate, string? runId,
        CancellationToken cancellationToken)
    {
        if (_contentDatabase is not null)
            return await ReadContentWindowAsync(request, runId, null, cancellationToken).ConfigureAwait(false);
        if (request.MaxItems is < 1 or > SessionHistoryPagingLimits.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window item budget must be between 1 and {SessionHistoryPagingLimits.MaxPageItems}.");
        if (request.MaxBytes is < 1 or > SessionHistoryPagingLimits.MaxPageBytes)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window byte budget must be between 1 and {SessionHistoryPagingLimits.MaxPageBytes}.");
        if (request.Direction == HistoryWindowDirection.Tail
                ? request.Anchor is not null
                : request.Anchor is not { Sequence: >= 1, RecordIndex: >= 0 })
            throw new ArgumentException("Only earlier/later windows take an anchor, and it must be a valid position.",
                                        nameof(request));
        if (_earlierSegments.Count == 0)
            return await ReadWindowCoreAsync(request, predicate, cancellationToken).ConfigureAwait(false);

        if (TestPageGate is not null) await TestPageGate(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var initialBytes = _batchReadBytes;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
                    if (_earlierSegments.Count == 0)
                    {
                        var entriesOnly = await ReadFromSourceAsync(_entries, _batches, request, predicate,
                                                                    cancellationToken)
                                              .ConfigureAwait(false);
                        return entriesOnly with { BytesRead = _batchReadBytes - initialBytes };
                    }

                    // 统一构建逻辑分段序列：0.._earlierSegments.Count-1 为较早分段，末位为驻留 _entries。
                    var segmentCount     = _earlierSegments.Count + 1;
                    var residentIdx      = _earlierSegments.Count;
                    var items            = new List<SessionHistoryItem>(request.MaxItems);
                    var displayPositions = new List<(long Sequence, int RecordIndex)>(request.MaxItems);
                    var overflow         = new List<HistoryWindowOverflow>();
                    var bytes            = 0;
                    var backwards        = request.Direction != HistoryWindowDirection.Later;

                    var startSegment = ResolveStartSegment(request, residentIdx);
                    var hasEarlier   = false;
                    var hasLater     = false;

                    if (backwards)
                    {
                        var segIdx = startSegment;
                        while (segIdx >= 0 && items.Count < request.MaxItems && bytes < request.MaxBytes)
                        {
                            var chunkAnchor = segIdx == startSegment ? request.Anchor : null;
                            while (true)
                            {
                                var chunk = await LoadSegmentChunkAsync(segIdx, backwards: true, chunkAnchor,
                                                                        cancellationToken).ConfigureAwait(false);
                                var segEntries = chunk.Entries;
                                var segBatches = chunk.Batches;
                                var cache = new Dictionary<long, SessionLogRecord[]>();
                                var start = chunkAnchor is { } anchor
                                    ? LowerBound(segEntries, anchor.Sequence, anchor.RecordIndex) - 1
                                    : segEntries.Count - 1;
                                var index = start;
                                var stoppedByBudget = false;
                                for (; index >= 0; index--)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var entry = segEntries[index];
                                    if (predicate is not null && !predicate(entry)) continue;
                                    var item = await ReadEntryOrThrowAsync(entry, cache, segBatches, cancellationToken)
                                                   .ConfigureAwait(false);
                                    if (item is null) continue;
                                    item = item.WithImageInputDisplayId();
                                    var size = ItemSize(item);
                                    if (size > request.MaxBytes)
                                    {
                                        overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                                               entry.DisplayRecordIndex, size));
                                        continue;
                                    }

                                    if (items.Count == request.MaxItems || size > request.MaxBytes - bytes)
                                    {
                                        stoppedByBudget = true;
                                        break;
                                    }

                                    items.Add(item);
                                    displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
                                    bytes += size;
                                }

                                if (stoppedByBudget)
                                {
                                    segIdx = -1;
                                    break;
                                }

                                if (chunk.HasMoreEarlier && segEntries.Count > 0)
                                {
                                    chunkAnchor = (segEntries[0].DisplaySequence, segEntries[0].DisplayRecordIndex);
                                    continue;
                                }

                                segIdx--;
                                break;
                            }
                        }

                        items.Reverse();
                        displayPositions.Reverse();
                        if (displayPositions.Count > 0)
                        {
                            hasEarlier = predicate is null
                                ? HasAnyEntryBefore(displayPositions[0])
                                : await HasMatchingOutsideAsync(displayPositions[0], backwards: true, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                            hasLater = predicate is null
                                ? HasAnyEntryAfter(displayPositions[^1])
                                : await HasMatchingOutsideAsync(displayPositions[^1], backwards: false, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                        }
                        else if (request.Anchor is { } emptyAnchor)
                        {
                            hasEarlier = false;
                            hasLater = predicate is null
                                ? HasAnyEntryAfter(emptyAnchor)
                                : await HasMatchingOutsideAsync(emptyAnchor, backwards: false, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        var segIdx = startSegment;
                        while (segIdx < segmentCount && items.Count < request.MaxItems && bytes < request.MaxBytes)
                        {
                            var chunkAnchor = segIdx == startSegment ? request.Anchor : null;
                            while (true)
                            {
                                var chunk = await LoadSegmentChunkAsync(segIdx, backwards: false, chunkAnchor,
                                                                        cancellationToken).ConfigureAwait(false);
                                var segEntries = chunk.Entries;
                                var segBatches = chunk.Batches;
                                var cache = new Dictionary<long, SessionLogRecord[]>();
                                var start = chunkAnchor is { } anchor
                                    ? UpperBound(segEntries, anchor.Sequence, anchor.RecordIndex)
                                    : 0;
                                var index = start;
                                var stoppedByBudget = false;
                                for (; index < segEntries.Count; index++)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var entry = segEntries[index];
                                    if (predicate is not null && !predicate(entry)) continue;
                                    var item = await ReadEntryOrThrowAsync(entry, cache, segBatches, cancellationToken)
                                                   .ConfigureAwait(false);
                                    if (item is null) continue;
                                    item = item.WithImageInputDisplayId();
                                    var size = ItemSize(item);
                                    if (size > request.MaxBytes)
                                    {
                                        overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                                               entry.DisplayRecordIndex, size));
                                        continue;
                                    }

                                    if (items.Count == request.MaxItems || size > request.MaxBytes - bytes)
                                    {
                                        stoppedByBudget = true;
                                        break;
                                    }

                                    items.Add(item);
                                    displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
                                    bytes += size;
                                }

                                if (stoppedByBudget)
                                {
                                    segIdx = segmentCount;
                                    break;
                                }

                                if (chunk.HasMoreLater && segEntries.Count > 0)
                                {
                                    chunkAnchor = (segEntries[^1].DisplaySequence, segEntries[^1].DisplayRecordIndex);
                                    continue;
                                }

                                segIdx++;
                                break;
                            }
                        }

                        if (displayPositions.Count > 0)
                        {
                            hasEarlier = predicate is null
                                ? HasAnyEntryBefore(displayPositions[0])
                                : await HasMatchingOutsideAsync(displayPositions[0], backwards: true, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                            hasLater = predicate is null
                                ? HasAnyEntryAfter(displayPositions[^1])
                                : await HasMatchingOutsideAsync(displayPositions[^1], backwards: false, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                        }
                        else if (request.Anchor is { } emptyAnchor)
                        {
                            hasEarlier = predicate is null
                                ? HasAnyEntryBefore(emptyAnchor)
                                : await HasMatchingOutsideAsync(emptyAnchor, backwards: true, runId,
                                                                predicate, cancellationToken).ConfigureAwait(false);
                            hasLater = false;
                        }
                    }

                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot())
                        throw new CatalogSnapshotInvalidException(
                            new SessionStoreException("Session log changed during segmented window reading."));
                    return new HistoryWindow(items, displayPositions, hasEarlier, hasLater, _reliableUpperSequence,
                                             _batchReadBytes - initialBytes, _warning, overflow);
                }
                catch (CatalogSnapshotInvalidException) when (attempt == 0)
                {
                    await RebuildAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CatalogSnapshotInvalidException exception)
                {
                    throw exception.StoreException;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private int ResolveStartSegment(HistoryWindowRequest request, int residentIndex)
    {
        if (request.Direction == HistoryWindowDirection.Tail || request.Anchor is not { } anchor)
            return residentIndex;
        if (_entries.Count > 0 &&
            Compare(anchor.Sequence, anchor.RecordIndex, _entries[0].DisplaySequence, _entries[0].DisplayRecordIndex) > 0)
            return residentIndex;
        if (_entries.Count > 0 &&
            request.Direction == HistoryWindowDirection.Later &&
            Compare(anchor.Sequence, anchor.RecordIndex, _entries[0].DisplaySequence, _entries[0].DisplayRecordIndex) == 0)
            return residentIndex;

        for (var i = 0; i < _earlierSegments.Count; i++)
        {
            var seg = _earlierSegments[i];
            if (Compare(anchor.Sequence, anchor.RecordIndex, seg.EndSequence, seg.EndRecordIndex) <= 0)
                return i;
        }

        return residentIndex;
    }

    private bool HasAnyEntryBefore((long Sequence, int RecordIndex) position)
    {
        if (_earlierSegments.Count > 0)
        {
            var firstSeg = _earlierSegments[0];
            if (Compare(firstSeg.StartSequence, firstSeg.StartRecordIndex, position.Sequence, position.RecordIndex) < 0)
                return true;
        }

        return _entries.Count > 0 &&
               Compare(_entries[0].DisplaySequence, _entries[0].DisplayRecordIndex, position.Sequence, position.RecordIndex) < 0;
    }

    private bool HasAnyEntryAfter((long Sequence, int RecordIndex) position)
    {
        if (_entries.Count > 0 &&
            Compare(_entries[^1].DisplaySequence, _entries[^1].DisplayRecordIndex, position.Sequence, position.RecordIndex) > 0)
            return true;

        if (_earlierSegments.Count > 0)
        {
            var lastSeg = _earlierSegments[^1];
            if (Compare(lastSeg.EndSequence, lastSeg.EndRecordIndex, position.Sequence, position.RecordIndex) > 0)
                return true;
        }

        return false;
    }

    private async Task<SessionHistoryItem?> ReadEntryOrThrowAsync(
        SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache,
        IReadOnlyDictionary<long, SessionCatalogBatch>? batchOverride, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadEntryCoreAsync(entry, cache, cancellationToken, batchOverride).ConfigureAwait(false);
        }
        catch (SessionStoreException exception)
        {
            throw new CatalogSnapshotInvalidException(exception);
        }
    }

    private async Task<HistoryWindow> ReadFromSourceAsync(
        IReadOnlyList<SessionCatalogEntry> entries, IReadOnlyDictionary<long, SessionCatalogBatch> batches,
        HistoryWindowRequest request, Func<SessionCatalogEntry, bool>? predicate, CancellationToken cancellationToken)
    {
        var cache            = new Dictionary<long, SessionLogRecord[]>();
        var backwards        = request.Direction != HistoryWindowDirection.Later;
        var start            = backwards ? entries.Count - 1 : 0;
        if (request.Anchor is { } anchor)
            start = backwards
                ? LowerBound(entries, anchor.Sequence, anchor.RecordIndex) - 1
                : UpperBound(entries, anchor.Sequence, anchor.RecordIndex);
        var items            = new List<SessionHistoryItem>(request.MaxItems);
        var displayPositions = new List<(long Sequence, int RecordIndex)>(request.MaxItems);
        var overflow         = new List<HistoryWindowOverflow>();
        var bytes            = 0;
        var step             = backwards ? -1 : 1;
        int index;
        for (index = start; index >= 0 && index < entries.Count; index += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[index];
            if (predicate is not null && !predicate(entry)) continue;
            var item = await ReadEntryOrThrowAsync(entry, cache, batches, cancellationToken).ConfigureAwait(false);
            if (item is null) continue;
            item = item.WithImageInputDisplayId();
            var size = ItemSize(item);
            if (size > request.MaxBytes)
            {
                overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                       entry.DisplayRecordIndex, size));
                continue;
            }

            if (items.Count == request.MaxItems || size > request.MaxBytes - bytes) break;
            items.Add(item);
            displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
            bytes += size;
        }

        bool hasEarlier;
        bool hasLater;
        if (predicate is null)
        {
            hasEarlier = backwards ? index >= 0 : start > 0;
            hasLater   = backwards ? start < entries.Count - 1 : index < entries.Count;
        }
        else
        {
            hasEarlier = backwards
                ? HasMatchingInRange(entries, 0, index, predicate)
                : HasMatchingInRange(entries, 0, start - 1, predicate);
            hasLater = backwards
                ? HasMatchingInRange(entries, start + 1, entries.Count - 1, predicate)
                : HasMatchingInRange(entries, index, entries.Count - 1, predicate);
        }
        if (backwards)
        {
            items.Reverse();
            displayPositions.Reverse();
        }

        return new HistoryWindow(items, displayPositions, hasEarlier, hasLater, _reliableUpperSequence, 0, _warning,
                                 overflow);
    }

    private async Task<bool> HasMatchingOutsideAsync(
        (long Sequence, int RecordIndex) position, bool backwards, string? runId,
        Func<SessionCatalogEntry, bool> predicate, CancellationToken cancellationToken)
    {
        if (runId is not null &&
            Volatile.Read(ref _runSummarySnapshot) is { } summarySnapshot &&
            summarySnapshot.Version == Volatile.Read(ref _version) &&
            summarySnapshot.Summaries.TryGetValue(runId, out var summary))
        {
            if (summary.LogicalCount == 0) return false;
            return backwards
                ? summary.RunFirst is { } first && Compare(first.Sequence, first.RecordIndex, position.Sequence, position.RecordIndex) < 0
                : summary.RunLast is { } last && Compare(last.Sequence, last.RecordIndex, position.Sequence, position.RecordIndex) > 0;
        }

        var segmentCount = _earlierSegments.Count + 1;
        var residentIdx  = _earlierSegments.Count;
        var request = new HistoryWindowRequest(
            backwards ? HistoryWindowDirection.Earlier : HistoryWindowDirection.Later,
            position, 1, 1);
        var startSegment = ResolveStartSegment(request, residentIdx);
        if (backwards)
        {
            for (var segIdx = startSegment; segIdx >= 0; segIdx--)
            {
                var chunkAnchor = segIdx == startSegment ? position : ((long Sequence, int RecordIndex)?)null;
                while (true)
                {
                    var chunk = await LoadSegmentChunkAsync(segIdx, backwards: true, chunkAnchor, cancellationToken)
                                    .ConfigureAwait(false);
                    var segEntries = chunk.Entries;
                    var end = chunkAnchor is { } anchor
                        ? LowerBound(segEntries, anchor.Sequence, anchor.RecordIndex) - 1
                        : segEntries.Count - 1;
                    if (HasMatchingInRange(segEntries, 0, end, predicate)) return true;
                    if (!chunk.HasMoreEarlier || segEntries.Count == 0) break;
                    chunkAnchor = (segEntries[0].DisplaySequence, segEntries[0].DisplayRecordIndex);
                }
            }

            return false;
        }

        for (var segIdx = startSegment; segIdx < segmentCount; segIdx++)
        {
            var chunkAnchor = segIdx == startSegment ? position : ((long Sequence, int RecordIndex)?)null;
            while (true)
            {
                var chunk = await LoadSegmentChunkAsync(segIdx, backwards: false, chunkAnchor, cancellationToken)
                                .ConfigureAwait(false);
                var segEntries = chunk.Entries;
                var start = chunkAnchor is { } anchor
                    ? UpperBound(segEntries, anchor.Sequence, anchor.RecordIndex)
                    : 0;
                if (HasMatchingInRange(segEntries, start, segEntries.Count - 1, predicate)) return true;
                if (!chunk.HasMoreLater || segEntries.Count == 0) break;
                chunkAnchor = (segEntries[^1].DisplaySequence, segEntries[^1].DisplayRecordIndex);
            }
        }

        return false;
    }

    private sealed record SegmentChunkResult(
        IReadOnlyList<SessionCatalogEntry>             Entries,
        IReadOnlyDictionary<long, SessionCatalogBatch> Batches,
        bool                                           HasMoreEarlier,
        bool                                           HasMoreLater);

    private async Task<SegmentChunkResult> LoadSegmentChunkAsync(
        int segmentIndex, bool backwards, (long Sequence, int RecordIndex)? anchor,
        CancellationToken cancellationToken)
    {
        if (segmentIndex >= _earlierSegments.Count)
            return new SegmentChunkResult(_entries, _batches, HasMoreEarlier: false, HasMoreLater: false);

        var segment  = _earlierSegments[segmentIndex];
        var chunkCap = SegmentChunkCap;
        if (_cachedSegment is { } cached && cached.Segment == segment)
        {
            if (segment.EntryCount <= chunkCap ||
                (!cached.HasMoreEarlier && !cached.HasMoreLater))
                return new SegmentChunkResult(cached.Entries, cached.Batches, cached.HasMoreEarlier,
                                              cached.HasMoreLater);

            if (cached.Entries.Count > 0)
            {
                var subFirst = cached.Entries[0];
                var subLast  = cached.Entries[^1];
                if (backwards)
                {
                    var canServe = anchor is not { } a
                        ? !cached.HasMoreLater
                        : Compare(a.Sequence, a.RecordIndex, subFirst.DisplaySequence, subFirst.DisplayRecordIndex) > 0 &&
                          (Compare(a.Sequence, a.RecordIndex, subLast.DisplaySequence, subLast.DisplayRecordIndex) <= 0 ||
                           !cached.HasMoreLater);
                    if (canServe)
                        return new SegmentChunkResult(cached.Entries, cached.Batches, cached.HasMoreEarlier,
                                                      cached.HasMoreLater);
                }
                else
                {
                    var canServe = anchor is not { } a
                        ? !cached.HasMoreEarlier
                        : Compare(a.Sequence, a.RecordIndex, subLast.DisplaySequence, subLast.DisplayRecordIndex) < 0 &&
                          (Compare(a.Sequence, a.RecordIndex, subFirst.DisplaySequence, subFirst.DisplayRecordIndex) >= 0 ||
                           !cached.HasMoreEarlier);
                    if (canServe)
                        return new SegmentChunkResult(cached.Entries, cached.Batches, cached.HasMoreEarlier,
                                                      cached.HasMoreLater);
                }
            }
        }

        // 仅按分段字节范围流式读取，并严格限制单块物化条目数不超过 SegmentChunkCap，
        // 避免超过 MaxRelocatableSegments 合并后的最老段在重定位时无界撑爆内存。
        var allBatches      = new Dictionary<long, SessionCatalogBatch>();
        var selected        = new List<SessionCatalogEntry>(Math.Min(chunkCap, Math.Max(1, segment.EntryCount)));
        var queue           = segment.EntryCount > chunkCap && backwards ? new Queue<SessionCatalogEntry>(chunkCap) : null;
        var hasMoreEarlier  = false;
        var hasMoreLater    = false;
        var stopForward     = false;
        var forwardCapHit   = false;
        var lowerSeq        = segment.StartSequence;
        var lowerIdx        = segment.StartRecordIndex;
        var upperSeq        = segment.EndSequence;
        var upperIdx        = segment.EndRecordIndex;
        var exclusiveLower  = false;
        var exclusiveUpper  = false;
        if (segment.EntryCount > chunkCap && anchor is { } bound)
        {
            if (backwards && Compare(bound.Sequence, bound.RecordIndex, upperSeq, upperIdx) <= 0)
            {
                upperSeq       = bound.Sequence;
                upperIdx       = bound.RecordIndex;
                exclusiveUpper = true;
            }
            else if (!backwards && Compare(bound.Sequence, bound.RecordIndex, lowerSeq, lowerIdx) >= 0)
            {
                lowerSeq       = bound.Sequence;
                lowerIdx       = bound.RecordIndex;
                exclusiveLower = true;
            }
        }

        void CollectEntry(SessionCatalogEntry entry)
        {
            if (stopForward) return;
            var lowCmp  = Compare(entry.DisplaySequence, entry.DisplayRecordIndex, lowerSeq, lowerIdx);
            var highCmp = Compare(entry.DisplaySequence, entry.DisplayRecordIndex, upperSeq, upperIdx);
            if (exclusiveLower ? lowCmp <= 0 : lowCmp < 0)
            {
                if (Compare(entry.DisplaySequence, entry.DisplayRecordIndex,
                            segment.StartSequence, segment.StartRecordIndex) >= 0)
                    hasMoreEarlier = true;
                return;
            }

            if (exclusiveUpper ? highCmp >= 0 : highCmp > 0)
            {
                if (Compare(entry.DisplaySequence, entry.DisplayRecordIndex,
                            segment.EndSequence, segment.EndRecordIndex) <= 0)
                    hasMoreLater = true;
                return;
            }

            if (queue is not null)
            {
                if (queue.Count == chunkCap)
                {
                    queue.Dequeue();
                    hasMoreEarlier = true;
                }

                queue.Enqueue(entry);
                return;
            }

            if (segment.EntryCount > chunkCap && selected.Count == chunkCap)
            {
                hasMoreLater  = true;
                forwardCapHit = true;
                stopForward   = true;
                return;
            }

            selected.Add(entry);
        }

        var collector = new BoundedChunkBuilder(_sessionId, CollectEntry, allBatches);
        if (_requiresRecovery)
        {
            var userHistory = new SessionUserHistoryProjection();
            var firstScan = await SessionLogScanner.ScanAsync(
                                _path, _sessionId, segment.EndOffset, null, true,
                                (batch, token) =>
                                {
                                    token.ThrowIfCancellationRequested();
                                    userHistory.FindImageSources(batch);
                                    return ValueTask.CompletedTask;
                                }, cancellationToken).ConfigureAwait(false);
            _batchReadBytes += firstScan.BytesRead;
            await SessionLogScanner.ScanAsync(
                _path, _sessionId, segment.EndOffset, firstScan.LastSequence, false,
                (batch, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    userHistory.Track(batch);
                    return ValueTask.CompletedTask;
                }, cancellationToken).ConfigureAwait(false);
            using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                await SessionLogScanner.ScanAsync(
                    _path, _sessionId, segment.EndOffset, firstScan.LastSequence, false,
                    (batch, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        collector.Apply(batch, userHistory.RequiresRecovery ? userHistory : null);
                        if (forwardCapHit) stopSource.Cancel();
                        return ValueTask.CompletedTask;
                    }, stopSource.Token, collector.OnBatchSpan).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (forwardCapHit && !cancellationToken.IsCancellationRequested)
            {
                // 前向块已凑满上限并确认后续仍有记录，提前结束扫描。
            }
        }
        else
        {
            var (boundProjectId, assignmentState) = ResolveProjectStateBefore(segment.StartSequence);
            using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                var scan = await SessionLogScanner.ScanAsync(
                               _path, _sessionId, segment.EndOffset, null, true,
                               (batch, token) =>
                               {
                                   token.ThrowIfCancellationRequested();
                                   collector.Apply(batch, userHistory: null);
                                   if (forwardCapHit) stopSource.Cancel();
                                   return ValueTask.CompletedTask;
                               }, stopSource.Token, collector.OnBatchSpan,
                               segment.StartOffset, segment.StartSequence,
                               boundProjectId, assignmentState).ConfigureAwait(false);
                _batchReadBytes += scan.BytesRead;
            }
            catch (OperationCanceledException) when (forwardCapHit && !cancellationToken.IsCancellationRequested)
            {
                // 前向块已凑满上限并确认后续仍有记录，提前结束扫描。
            }
        }

        if (queue is not null)
            selected.AddRange(queue);
        var batches = PruneBatches(allBatches, selected);
        Interlocked.Increment(ref _segmentChunkLoadCount);
        _cachedSegment = new MaterializedCatalogSegment(segment, selected, batches, hasMoreEarlier, hasMoreLater);
        return new SegmentChunkResult(selected, batches, hasMoreEarlier, hasMoreLater);
    }

    private (string? ProjectId, SessionProjectAssignmentState State) ResolveProjectStateBefore(long sequence)
    {
        string? projectId = null;
        var state = SessionProjectAssignmentState.PendingInitialization;
        foreach (var transition in _projectTransitions)
        {
            if (transition.Sequence >= sequence) break;
            projectId = transition.ProjectId;
            state     = transition.State;
        }

        return (projectId, state);
    }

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
    internal async Task<HistoryWindow> ReadRunWindowAsync(
        string runId, HistoryWindowRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return await ReadSegmentedWindowCoreAsync(request, entry => IsGroupEntryForRun(entry, runId), runId,
                                                  cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         异步按稳定展示键（消息 ID 或工具键）在指定过程组内跨全部可重定位分段定位条目并返回其展示坐标；
    ///         仅读取驻留目录或有界分段块，不阻塞 UI 线程；找不到时返回 null。
    ///     </para>
    ///     <para>
    ///         Asynchronously locates a catalog entry inside a process group by stable display key (message id or tool
    ///         key) across all relocatable segments using bounded chunks without blocking the UI thread; returns null
    ///         when not found.
    ///     </para>
    /// </summary>
    internal async Task<(long Sequence, int RecordIndex)?> FindRunEntryPositionAsync(
        string runId, string stableKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        var residentMatch = FindRunEntryPosition(runId, stableKey);
        if (residentMatch is not null || _earlierSegments.Count == 0) return residentMatch;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
            if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
            residentMatch = FindRunEntryPosition(runId, stableKey);
            if (residentMatch is not null || _earlierSegments.Count == 0) return residentMatch;

            for (var segIdx = _earlierSegments.Count - 1; segIdx >= 0; segIdx--)
            {
                (long Sequence, int RecordIndex)? chunkAnchor = null;
                while (true)
                {
                    var chunk = await LoadSegmentChunkAsync(segIdx, backwards: true, chunkAnchor, cancellationToken)
                                    .ConfigureAwait(false);
                    var segEntries = chunk.Entries;
                    var end = chunkAnchor is { } anchor
                        ? LowerBound(segEntries, anchor.Sequence, anchor.RecordIndex) - 1
                        : segEntries.Count - 1;
                    for (var i = end; i >= 0; i--)
                    {
                        var entry = segEntries[i];
                        if (MatchesRunStableKey(entry, runId, stableKey))
                            return (entry.DisplaySequence, entry.DisplayRecordIndex);
                    }

                    if (!chunk.HasMoreEarlier || segEntries.Count == 0) break;
                    chunkAnchor = (segEntries[0].DisplaySequence, segEntries[0].DisplayRecordIndex);
                }
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool MatchesRunStableKey(SessionCatalogEntry entry, string runId, string stableKey) =>
        IsGroupEntryForRun(entry, runId) &&
        (string.Equals(entry.DisplayId, stableKey, StringComparison.Ordinal) ||
         (entry.Kind == SessionHistoryKind.Tool &&
          string.Equals(entry.ToolKey, stableKey, StringComparison.Ordinal)));

    /// <summary>
    ///     <para>
    ///         按稳定展示键（消息 ID 或工具键）在指定过程组内定位目录条目并返回其展示坐标；找不到时返回 null。
    ///     </para>
    ///     <para>
    ///         Locates a catalog entry inside a process group by stable display key (message id or tool key) and returns
    ///         its display position, or null when not found.
    ///     </para>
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
    ///         字节预算约束；找不到目标键时返回 null。
    ///     </para>
    ///     <para>
    ///         Reads a contiguous bounded window within a process group centered around the given stable display key:
    ///         includes the target entry and expands outward within the item and UTF-8 byte budgets; returns null if the
    ///         key is not present in the catalog.
    ///     </para>
    /// </summary>
    internal async Task<HistoryWindow?> ReadRunWindowAroundAsync(
        string runId, string stableKey, int maxItems, int maxBytes, CancellationToken cancellationToken)
    {
        if (_contentDatabase is not null)
            return await ReadContentWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, maxItems, maxBytes),
                                                runId, stableKey, cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        if (maxItems is < 1 or > SessionHistoryPagingLimits.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(maxItems),
                                                  $"Window item budget must be between 1 and {SessionHistoryPagingLimits.MaxPageItems}.");
        if (maxBytes is < 1 or > SessionHistoryPagingLimits.MaxPageBytes)
            throw new ArgumentOutOfRangeException(nameof(maxBytes),
                                                  $"Window byte budget must be between 1 and {SessionHistoryPagingLimits.MaxPageBytes}.");
        if (TestPageGate is not null) await TestPageGate(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var initialBytes = _batchReadBytes;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
                    var targetPos = await FindTargetPositionLockedAsync(runId, stableKey, cancellationToken)
                                        .ConfigureAwait(false);
                    if (targetPos is not { } target) return null;

                    var predicate = (Func<SessionCatalogEntry, bool>)(entry => IsGroupEntryForRun(entry, runId));
                    var halfLeft  = (maxItems - 1) / 2;
                    var halfRight = maxItems - 1 - halfLeft;

                    var targetWindow = await ReadExactPositionLockedAsync(target.Entry, target.Batches, maxBytes,
                                                                          cancellationToken).ConfigureAwait(false);
                    var items = new List<SessionHistoryItem>(maxItems);
                    var positions = new List<(long Sequence, int RecordIndex)>(maxItems);
                    var overflow = new List<HistoryWindowOverflow>();
                    var bytes = 0;

                    if (targetWindow.Item is not null)
                    {
                        items.Add(targetWindow.Item);
                        positions.Add(targetWindow.Position);
                        bytes += targetWindow.Size;
                    }
                    else if (targetWindow.Overflow is { } ov)
                    {
                        overflow.Add(ov);
                    }

                    // 优先围绕锚点分别跨分段/跨块向左、向右有界补读，保证结果连续且包含目标键。
                    var leftBudget = Math.Min(halfLeft, Math.Max(0, maxItems - items.Count));
                    var leftWindow = leftBudget > 0 && maxBytes - bytes > 0
                        ? await ReadDirectionalWindowLockedAsync(
                              new HistoryWindowRequest(HistoryWindowDirection.Earlier, targetWindow.Position,
                                                       leftBudget, maxBytes - bytes),
                              predicate, cancellationToken).ConfigureAwait(false)
                        : null;
                    if (leftWindow is not null)
                    {
                        overflow.AddRange(leftWindow.Overflow);
                        bytes += SumItemSizes(leftWindow.Items);
                    }

                    var rightBudget = Math.Max(0, maxItems - items.Count - (leftWindow?.Items.Count ?? 0));
                    var rightWindow = rightBudget > 0 && maxBytes - bytes > 0
                        ? await ReadDirectionalWindowLockedAsync(
                              new HistoryWindowRequest(HistoryWindowDirection.Later, targetWindow.Position,
                                                       rightBudget, maxBytes - bytes),
                              predicate, cancellationToken).ConfigureAwait(false)
                        : null;
                    if (rightWindow is not null)
                    {
                        overflow.AddRange(rightWindow.Overflow);
                        bytes += SumItemSizes(rightWindow.Items);
                    }

                    // 若某一侧已触达组边界仍有剩余配额，从另一侧补足窗口容量。
                    var remaining = maxItems - items.Count - (leftWindow?.Items.Count ?? 0) -
                                    (rightWindow?.Items.Count ?? 0);
                    HistoryWindow? extraLeft = null;
                    HistoryWindow? extraRight = null;
                    if (remaining > 0 && maxBytes - bytes > 0)
                    {
                        if (leftWindow is { Items.Count: > 0 } && rightWindow is { HasLater: false } &&
                            leftWindow.HasEarlier)
                        {
                            extraLeft = await ReadDirectionalWindowLockedAsync(
                                            new HistoryWindowRequest(HistoryWindowDirection.Earlier,
                                                                     leftWindow.DisplayPositions[0],
                                                                     remaining, maxBytes - bytes),
                                            predicate, cancellationToken).ConfigureAwait(false);
                        }
                        else if (rightWindow is { Items.Count: > 0 } && leftWindow is { HasEarlier: false } &&
                                 rightWindow.HasLater)
                        {
                            extraRight = await ReadDirectionalWindowLockedAsync(
                                             new HistoryWindowRequest(HistoryWindowDirection.Later,
                                                                      rightWindow.DisplayPositions[^1],
                                                                      remaining, maxBytes - bytes),
                                             predicate, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    var mergedItems = new List<SessionHistoryItem>(maxItems);
                    var mergedPositions = new List<(long Sequence, int RecordIndex)>(maxItems);
                    if (extraLeft is not null)
                    {
                        mergedItems.AddRange(extraLeft.Items);
                        mergedPositions.AddRange(extraLeft.DisplayPositions);
                        overflow.AddRange(extraLeft.Overflow);
                    }
                    if (leftWindow is not null)
                    {
                        mergedItems.AddRange(leftWindow.Items);
                        mergedPositions.AddRange(leftWindow.DisplayPositions);
                    }
                    mergedItems.AddRange(items);
                    mergedPositions.AddRange(positions);
                    if (rightWindow is not null)
                    {
                        mergedItems.AddRange(rightWindow.Items);
                        mergedPositions.AddRange(rightWindow.DisplayPositions);
                    }
                    if (extraRight is not null)
                    {
                        mergedItems.AddRange(extraRight.Items);
                        mergedPositions.AddRange(extraRight.DisplayPositions);
                        overflow.AddRange(extraRight.Overflow);
                    }

                    var firstPos = mergedPositions.Count > 0 ? mergedPositions[0] : targetWindow.Position;
                    var lastPos  = mergedPositions.Count > 0 ? mergedPositions[^1] : targetWindow.Position;
                    var hasEarlier = await HasMatchingOutsideAsync(firstPos, backwards: true, runId, predicate,
                                                                   cancellationToken).ConfigureAwait(false);
                    var hasLater   = await HasMatchingOutsideAsync(lastPos, backwards: false, runId, predicate,
                                                                   cancellationToken).ConfigureAwait(false);

                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot())
                        throw new CatalogSnapshotInvalidException(
                            new SessionStoreException("Session log changed during run window reading."));
                    return new HistoryWindow(mergedItems, mergedPositions, hasEarlier, hasLater, _reliableUpperSequence,
                                             _batchReadBytes - initialBytes, _warning, overflow);
                }
                catch (CatalogSnapshotInvalidException) when (attempt == 0)
                {
                    await RebuildAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CatalogSnapshotInvalidException exception)
                {
                    throw exception.StoreException;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(SessionCatalogEntry Entry, IReadOnlyDictionary<long, SessionCatalogBatch> Batches)?>
        FindTargetPositionLockedAsync(string runId, string stableKey, CancellationToken cancellationToken)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var entry = _entries[i];
            if (MatchesRunStableKey(entry, runId, stableKey))
                return (entry, _batches);
        }

        for (var segIdx = _earlierSegments.Count - 1; segIdx >= 0; segIdx--)
        {
            (long Sequence, int RecordIndex)? chunkAnchor = null;
            while (true)
            {
                var chunk = await LoadSegmentChunkAsync(segIdx, backwards: true, chunkAnchor, cancellationToken)
                                .ConfigureAwait(false);
                var segEntries = chunk.Entries;
                var end = chunkAnchor is { } anchor
                    ? LowerBound(segEntries, anchor.Sequence, anchor.RecordIndex) - 1
                    : segEntries.Count - 1;
                for (var i = end; i >= 0; i--)
                {
                    var entry = segEntries[i];
                    if (MatchesRunStableKey(entry, runId, stableKey))
                        return (entry, chunk.Batches);
                }

                if (!chunk.HasMoreEarlier || segEntries.Count == 0) break;
                chunkAnchor = (segEntries[0].DisplaySequence, segEntries[0].DisplayRecordIndex);
            }
        }

        return null;
    }

    private async Task<(SessionHistoryItem? Item, (long Sequence, int RecordIndex) Position, int Size, HistoryWindowOverflow? Overflow)>
        ReadExactPositionLockedAsync(SessionCatalogEntry entry, IReadOnlyDictionary<long, SessionCatalogBatch> batches,
                                     int maxBytes, CancellationToken cancellationToken)
    {
        var cache = new Dictionary<long, SessionLogRecord[]>();
        var item  = await ReadEntryOrThrowAsync(entry, cache, batches, cancellationToken).ConfigureAwait(false);
        var pos   = (entry.DisplaySequence, entry.DisplayRecordIndex);
        if (item is null) return (null, pos, 0, null);
        item = item.WithImageInputDisplayId();
        var size = ItemSize(item);
        return size > maxBytes
            ? (null, pos, 0, new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence, entry.DisplayRecordIndex, size))
            : (item, pos, size, null);
    }

    private async Task<HistoryWindow> ReadDirectionalWindowLockedAsync(
        HistoryWindowRequest request, Func<SessionCatalogEntry, bool> predicate, CancellationToken cancellationToken)
    {
        if (_earlierSegments.Count == 0)
            return await ReadFromSourceAsync(_entries, _batches, request, predicate, cancellationToken)
                .ConfigureAwait(false);

        var segmentCount     = _earlierSegments.Count + 1;
        var residentIdx      = _earlierSegments.Count;
        var items            = new List<SessionHistoryItem>(request.MaxItems);
        var displayPositions = new List<(long Sequence, int RecordIndex)>(request.MaxItems);
        var overflow         = new List<HistoryWindowOverflow>();
        var bytes            = 0;
        var backwards        = request.Direction != HistoryWindowDirection.Later;
        var startSegment     = ResolveStartSegment(request, residentIdx);

        if (backwards)
        {
            var segIdx = startSegment;
            while (segIdx >= 0 && items.Count < request.MaxItems && bytes < request.MaxBytes)
            {
                var chunkAnchor = segIdx == startSegment ? request.Anchor : null;
                while (true)
                {
                    var chunk = await LoadSegmentChunkAsync(segIdx, backwards: true, chunkAnchor, cancellationToken)
                                    .ConfigureAwait(false);
                    var segEntries = chunk.Entries;
                    var segBatches = chunk.Batches;
                    var cache = new Dictionary<long, SessionLogRecord[]>();
                    var start = chunkAnchor is { } anchor
                        ? LowerBound(segEntries, anchor.Sequence, anchor.RecordIndex) - 1
                        : segEntries.Count - 1;
                    var stoppedByBudget = false;
                    for (var index = start; index >= 0; index--)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = segEntries[index];
                        if (!predicate(entry)) continue;
                        var item = await ReadEntryOrThrowAsync(entry, cache, segBatches, cancellationToken)
                                       .ConfigureAwait(false);
                        if (item is null) continue;
                        item = item.WithImageInputDisplayId();
                        var size = ItemSize(item);
                        if (size > request.MaxBytes)
                        {
                            overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                                   entry.DisplayRecordIndex, size));
                            continue;
                        }

                        if (items.Count == request.MaxItems || size > request.MaxBytes - bytes)
                        {
                            stoppedByBudget = true;
                            break;
                        }

                        items.Add(item);
                        displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
                        bytes += size;
                    }

                    if (stoppedByBudget)
                    {
                        segIdx = -1;
                        break;
                    }

                    if (chunk.HasMoreEarlier && segEntries.Count > 0)
                    {
                        chunkAnchor = (segEntries[0].DisplaySequence, segEntries[0].DisplayRecordIndex);
                        continue;
                    }

                    segIdx--;
                    break;
                }
            }

            items.Reverse();
            displayPositions.Reverse();
            var hasEarlier = displayPositions.Count > 0 &&
                             await HasMatchingOutsideAsync(displayPositions[0], backwards: true, runId: null,
                                                           predicate, cancellationToken).ConfigureAwait(false);
            return new HistoryWindow(items, displayPositions, hasEarlier, HasLater: true, _reliableUpperSequence, 0,
                                     _warning, overflow);
        }

        var fwdSegIdx = startSegment;
        while (fwdSegIdx < segmentCount && items.Count < request.MaxItems && bytes < request.MaxBytes)
        {
            var chunkAnchor = fwdSegIdx == startSegment ? request.Anchor : null;
            while (true)
            {
                var chunk = await LoadSegmentChunkAsync(fwdSegIdx, backwards: false, chunkAnchor, cancellationToken)
                                .ConfigureAwait(false);
                var segEntries = chunk.Entries;
                var segBatches = chunk.Batches;
                var cache = new Dictionary<long, SessionLogRecord[]>();
                var start = chunkAnchor is { } anchor
                    ? UpperBound(segEntries, anchor.Sequence, anchor.RecordIndex)
                    : 0;
                var stoppedByBudget = false;
                for (var index = start; index < segEntries.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = segEntries[index];
                    if (!predicate(entry)) continue;
                    var item = await ReadEntryOrThrowAsync(entry, cache, segBatches, cancellationToken)
                                   .ConfigureAwait(false);
                    if (item is null) continue;
                    item = item.WithImageInputDisplayId();
                    var size = ItemSize(item);
                    if (size > request.MaxBytes)
                    {
                        overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                               entry.DisplayRecordIndex, size));
                        continue;
                    }

                    if (items.Count == request.MaxItems || size > request.MaxBytes - bytes)
                    {
                        stoppedByBudget = true;
                        break;
                    }

                    items.Add(item);
                    displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
                    bytes += size;
                }

                if (stoppedByBudget)
                {
                    fwdSegIdx = segmentCount;
                    break;
                }

                if (chunk.HasMoreLater && segEntries.Count > 0)
                {
                    chunkAnchor = (segEntries[^1].DisplaySequence, segEntries[^1].DisplayRecordIndex);
                    continue;
                }

                fwdSegIdx++;
                break;
            }
        }

        var hasLater = displayPositions.Count > 0 &&
                       await HasMatchingOutsideAsync(displayPositions[^1], backwards: false, runId: null,
                                                     predicate, cancellationToken).ConfigureAwait(false);
        return new HistoryWindow(items, displayPositions, HasEarlier: true, hasLater, _reliableUpperSequence, 0,
                                 _warning, overflow);
    }

    private static int SumItemSizes(IReadOnlyList<SessionHistoryItem> items)
    {
        var total = 0;
        for (var i = 0; i < items.Count; i++) total += ItemSize(items[i]);
        return total;
    }

    /// <summary>
    ///     <para>
    ///         异步预计算并缓存单个过程组跨全部可重定位分段的逻辑计数与起止坐标（含工具跨段去重），
    ///         供 UI 线程零扫描刷新组范围。
    ///     </para>
    ///     <para>
    ///         Asynchronously computes and caches a process group's logical count and bounds across all relocatable
    ///         segments (with cross-segment tool deduplication) so the UI thread refreshes group range without scanning.
    ///     </para>
    /// </summary>
    internal Task EnsureRunRangeSummaryAsync(string runId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        return EnsureRunRangeSummariesAsync([runId], cancellationToken);
    }

    /// <summary>
    ///     <para>
    ///         批量单次遍历所有相关分段与驻留条目，原子发布不可变摘要快照并保证本批请求的 Run 均驻留于
    ///         结果快照中；无并发读写普通字典风险，也不会因超过缓存上限而提前淘汰本页摘要。
    ///     </para>
    ///     <para>
    ///         Batch-computes missing run summaries in a single pass across relevant segments and resident entries,
    ///         publishing an immutable snapshot atomically with all requested runs retained so reads stay race-free
    ///         and never degrade mid-page above the cache ceiling.
    ///     </para>
    /// </summary>
    internal async Task EnsureRunRangeSummariesAsync(IReadOnlyCollection<string> runIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (_contentDatabase is not null)
        {
            await EnsureContentRunRangesAsync(runIds, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (runIds.Count == 0 || _earlierSegments.Count == 0) return;

        var currentVersion = Volatile.Read(ref _version);
        var existingSnapshot = Volatile.Read(ref _runSummarySnapshot);
        var allCached = existingSnapshot is not null && existingSnapshot.Version == currentVersion;
        if (allCached)
        {
            foreach (var runId in runIds)
                if (!string.IsNullOrEmpty(runId) && !existingSnapshot!.Summaries.ContainsKey(runId))
                {
                    allCached = false;
                    break;
                }

            if (allCached) return;
        }

        if (TestSummaryGate is not null) await TestSummaryGate(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
            if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
            if (_earlierSegments.Count == 0) return;

            currentVersion   = Volatile.Read(ref _version);
            existingSnapshot = Volatile.Read(ref _runSummarySnapshot);
            var baseSummaries = existingSnapshot is not null && existingSnapshot.Version == currentVersion
                ? existingSnapshot.Summaries
                : null;

            var missingRuns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var runId in runIds)
            {
                if (string.IsNullOrEmpty(runId)) continue;
                if (baseSummaries is null || !baseSummaries.ContainsKey(runId))
                    missingRuns.Add(runId);
            }

            if (missingRuns.Count == 0) return;

            var accumulators = new Dictionary<string, RunSummaryAccumulator>(missingRuns.Count, StringComparer.Ordinal);
            foreach (var runId in missingRuns) accumulators[runId] = new RunSummaryAccumulator();

            void Accumulate(SessionCatalogEntry entry)
            {
                if (entry.IsProjectedInput || entry.Kind is not (SessionHistoryKind.Process or SessionHistoryKind.Tool))
                    return;
                var entryRunId = entry.RunId ?? entry.TurnId;
                if (!accumulators.TryGetValue(entryRunId, out var acc)) return;
                if (entry.Kind == SessionHistoryKind.Tool) acc.ToolKeys.Add(entry.ToolKey);
                else acc.ProcessCount++;
                var pos = (entry.DisplaySequence, entry.DisplayRecordIndex);
                acc.RunFirst ??= pos;
                acc.RunLast = pos;
            }

            // 单次遍历全部可能包含本批 Run 的分段，避免按 Run 数重复读盘放大。
            for (var segIdx = 0; segIdx < _earlierSegments.Count; segIdx++)
            {
                var segment = _earlierSegments[segIdx];
                if (segment.SingleGroupRunId is not null && !missingRuns.Contains(segment.SingleGroupRunId))
                    continue;

                (long Sequence, int RecordIndex)? chunkAnchor = null;
                while (true)
                {
                    var chunk = await LoadSegmentChunkAsync(segIdx, backwards: false, chunkAnchor, cancellationToken)
                                    .ConfigureAwait(false);
                    var segEntries = chunk.Entries;
                    var start = chunkAnchor is { } anchor
                        ? UpperBound(segEntries, anchor.Sequence, anchor.RecordIndex)
                        : 0;
                    for (var i = start; i < segEntries.Count; i++) Accumulate(segEntries[i]);
                    if (!chunk.HasMoreLater || segEntries.Count == 0) break;
                    chunkAnchor = (segEntries[^1].DisplaySequence, segEntries[^1].DisplayRecordIndex);
                }
            }

            for (var i = 0; i < _entries.Count; i++) Accumulate(_entries[i]);

            // 构建新的不可变快照：优先保留本批全部请求 Run（即使超过 64 个也不淘汰），再尽量保留历史缓存。
            var retained = new Dictionary<string, RunHistorySummary>(
                Math.Max(MaxCachedRunSummaries, missingRuns.Count), StringComparer.Ordinal);
            foreach (var pair in accumulators)
                retained[pair.Key] = new RunHistorySummary(pair.Value.ProcessCount + pair.Value.ToolKeys.Count,
                                                           pair.Value.RunFirst, pair.Value.RunLast);

            if (baseSummaries is not null)
            {
                foreach (var runId in runIds)
                {
                    if (string.IsNullOrEmpty(runId) || retained.ContainsKey(runId)) continue;
                    if (baseSummaries.TryGetValue(runId, out var currentSummary))
                        retained[runId] = currentSummary;
                }

                foreach (var pair in baseSummaries)
                {
                    if (retained.Count >= MaxCachedRunSummaries) break;
                    retained.TryAdd(pair.Key, pair.Value);
                }
            }

            Volatile.Write(ref _runSummarySnapshot, new RunRangeSummaryCache(currentVersion, retained));
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class RunSummaryAccumulator
    {
        internal int ProcessCount;
        internal readonly HashSet<string> ToolKeys = new(StringComparer.Ordinal);
        internal (long Sequence, int RecordIndex)? RunFirst;
        internal (long Sequence, int RecordIndex)? RunLast;
    }

    private sealed record RunRangeSummaryCache(
        long                                              Version,
        IReadOnlyDictionary<string, RunHistorySummary>    Summaries);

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

    private async Task<HistoryWindow> ReadWindowCoreAsync(
        HistoryWindowRequest request, Func<SessionCatalogEntry, bool>? predicate, CancellationToken cancellationToken)
    {
        if (request.MaxItems is < 1 or > SessionHistoryPagingLimits.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window item budget must be between 1 and {SessionHistoryPagingLimits.MaxPageItems}.");
        if (request.MaxBytes is < 1 or > SessionHistoryPagingLimits.MaxPageBytes)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window byte budget must be between 1 and {SessionHistoryPagingLimits.MaxPageBytes}.");
        if (request.Direction == HistoryWindowDirection.Tail
                ? request.Anchor is not null
                : request.Anchor is not { Sequence: >= 1, RecordIndex: >= 0 })
            throw new ArgumentException("Only earlier/later windows take an anchor, and it must be a valid position.",
                                        nameof(request));
        if (TestPageGate is not null) await TestPageGate(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var initialBytes = _batchReadBytes;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot()) await RebuildAsync(cancellationToken).ConfigureAwait(false);
                    var entries = _entries;
                    var cache   = new Dictionary<long, SessionLogRecord[]>();

                    // 聚集方向：尾部与更早从高端向前，更晚从低端向后；锚点是开区间边界，不含锚点位置本身。
                    // Gathering direction: tail and earlier walk backwards from the high end, later forwards from the low end;
                    // the anchor is an exclusive bound and never includes the anchor position itself.
                    var backwards = request.Direction != HistoryWindowDirection.Later;
                    var start     = backwards ? entries.Count - 1 : 0;
                    if (request.Anchor is { } anchor)
                        start = backwards
                            ? LowerBound(entries, anchor.Sequence, anchor.RecordIndex) - 1
                            : UpperBound(entries, anchor.Sequence, anchor.RecordIndex);

                    var items            = new List<SessionHistoryItem>(request.MaxItems);
                    var displayPositions = new List<(long Sequence, int RecordIndex)>(request.MaxItems);
                    var overflow         = new List<HistoryWindowOverflow>();
                    var bytes            = 0;
                    var step             = backwards ? -1 : 1;
                    int index;
                    for (index = start; index >= 0 && index < entries.Count; index += step)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var entry = entries[index];
                        if (predicate is not null && !predicate(entry)) continue;
                        SessionHistoryItem? item;
                        try
                        {
                            item = await ReadEntryCoreAsync(entry, cache, cancellationToken).ConfigureAwait(false);
                        }
                        catch (SessionStoreException exception)
                        {
                            throw new CatalogSnapshotInvalidException(exception);
                        }

                        if (item is null) continue;
                        item = item.WithImageInputDisplayId();
                        var size = ItemSize(item);
                        if (size > request.MaxBytes)
                        {
                            // 单项超过窗口预算：记录位置与大小后跳过，由页面明示，不静默丢弃也不中断其余条目。
                            // An item above the window budget: record its position and size, then skip; the page surfaces it
                            // instead of dropping it silently or aborting the remaining entries.
                            overflow.Add(new HistoryWindowOverflow(entry.DisplayId, entry.DisplaySequence,
                                                                   entry.DisplayRecordIndex, size));
                            continue;
                        }

                        if (items.Count == request.MaxItems || size > request.MaxBytes - bytes) break;
                        items.Add(item);
                        displayPositions.Add((entry.DisplaySequence, entry.DisplayRecordIndex));
                        bytes += size;
                    }

                    bool hasEarlier;
                    bool hasLater;
                    if (predicate is null)
                    {
                        hasEarlier = backwards ? index >= 0 : start > 0;
                        hasLater   = backwards ? start < entries.Count - 1 : index < entries.Count;
                    }
                    else
                    {
                        hasEarlier = backwards
                            ? HasMatchingInRange(entries, 0, index, predicate)
                            : HasMatchingInRange(entries, 0, start - 1, predicate);
                        hasLater = backwards
                            ? HasMatchingInRange(entries, start + 1, entries.Count - 1, predicate)
                            : HasMatchingInRange(entries, index, entries.Count - 1, predicate);
                    }
                    if (backwards)
                    {
                        items.Reverse();
                        displayPositions.Reverse();
                    }

                    await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
                    if (!TryVerifyFileSnapshot())
                        throw new CatalogSnapshotInvalidException(
                            new SessionStoreException("Session log changed during window reading."));
                    return new HistoryWindow(items, displayPositions, hasEarlier, hasLater, _reliableUpperSequence,
                                             _batchReadBytes - initialBytes, _warning, overflow);
                }
                catch (CatalogSnapshotInvalidException) when (attempt == 0)
                {
                    await RebuildAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (CatalogSnapshotInvalidException exception)
                {
                    throw exception.StoreException;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static bool IsGroupEntryForRun(SessionCatalogEntry entry, string runId) =>
        !entry.IsProjectedInput &&
        string.Equals(entry.RunId ?? entry.TurnId, runId, StringComparison.Ordinal) &&
        entry.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool;

    private static bool HasMatchingInRange(IReadOnlyList<SessionCatalogEntry> entries, int start, int end,
                                           Func<SessionCatalogEntry, bool> predicate)
    {
        if (start < 0) start = 0;
        if (end >= entries.Count) end = entries.Count - 1;
        for (var i = start; i <= end; i++)
            if (predicate(entries[i])) return true;
        return false;
    }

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
        if (_contentDatabase is not null && _partialContent)
        {
            if (_contentRanges.TryGetValue(runId, out var contentRange))
            {
                range = BuildRangeFromSummary(contentRange, first, last);
                return true;
            }
            range = null!;
            return false;
        }
        if (_earlierSegments.Count == 0)
        {
            range = DescribeRunRange(runId, first, last);
            return true;
        }

        if (Volatile.Read(ref _runSummarySnapshot) is { } summarySnapshot &&
            summarySnapshot.Version == Volatile.Read(ref _version) &&
            summarySnapshot.Summaries.TryGetValue(runId, out var summary))
        {
            range = BuildRangeFromSummary(summary, first, last);
            return true;
        }

        range = null!;
        return false;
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
        if (_earlierSegments.Count > 0 &&
            Volatile.Read(ref _runSummarySnapshot) is { } summarySnapshot &&
            summarySnapshot.Version == Volatile.Read(ref _version) &&
            summarySnapshot.Summaries.TryGetValue(runId, out var summary))
        {
            return BuildRangeFromSummary(summary, first, last);
        }

        var entries = _entries;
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

        if (_earlierSegments.Count > 0)
        {
            // 未缓存异步跨段摘要前，若存在可能属于本组的较早分段且起点早于当前首端，则保守标记仍有更早条目。
            var earliestBound = first ?? runFirst;
            foreach (var seg in _earlierSegments)
            {
                if (seg.SingleGroupRunId is not null &&
                    !string.Equals(seg.SingleGroupRunId, runId, StringComparison.Ordinal))
                    continue;
                if (earliestBound is null ||
                    Compare(seg.StartSequence, seg.StartRecordIndex,
                            earliestBound.Value.Sequence, earliestBound.Value.RecordIndex) < 0)
                {
                    hasEarlier = true;
                    break;
                }
            }
        }

        if (first is null || last is null)
            return new RunHistoryRange(logicalKeys.Count, hasEarlier || logicalKeys.Count > 0, false, runFirst, runLast);
        return new RunHistoryRange(logicalKeys.Count, hasEarlier, hasLater, runFirst, runLast);
    }

    /// <summary>
    ///     <para>
    ///         判断已覆盖的两个展示位置之外是否仍有未覆盖的目录条目（含可重定位较早分段）；只读当前目录元数据，
    ///         不加门、不扫描磁盘，供页面在提交与淘汰后准确刷新两端标记。
    ///     </para>
    ///     <para>
    ///         Reports whether uncovered catalog entries remain beyond two covered display positions across both
    ///         resident entries and relocatable earlier segments; lock-free metadata check without disk I/O.
    ///     </para>
    /// </summary>
    internal (bool HasEarlier, bool HasLater) DescribeRange(long firstSequence, int firstRecordIndex,
                                                            long lastSequence, int lastRecordIndex)
    {
        var entries = _entries;
        var hasEarlier = (_contentFirst is { } head && head.CompareTo((firstSequence, firstRecordIndex)) < 0) ||
                         LowerBound(entries, firstSequence, firstRecordIndex) > 0 ||
                         (_earlierSegments.Count > 0 &&
                          Compare(_earlierSegments[0].StartSequence, _earlierSegments[0].StartRecordIndex,
                                  firstSequence, firstRecordIndex) < 0);
        var hasLater = UpperBound(entries, lastSequence, lastRecordIndex) < entries.Count ||
                       (_earlierSegments.Count > 0 &&
                        Compare(_earlierSegments[^1].EndSequence, _earlierSegments[^1].EndRecordIndex,
                                lastSequence, lastRecordIndex) > 0);
        return (hasEarlier, hasLater);
    }

    /// <summary>
    ///     <para>
    ///         判断指定首端坐标之前的全部可重定位分段是否均完全归属于给定已满过程组集合；
    ///         若分段为空或全部归属于已满组，主时间线即可跳过对该区间的冗余补读。
    ///     </para>
    ///     <para>
    ///         Returns whether every relocatable segment portion before the given start position is entirely owned by
    ///         the specified capped process groups, letting the main timeline skip redundant reads into them.
    ///     </para>
    /// </summary>
    internal bool AreEarlierSegmentsOwnedBy(long firstSequence, int firstRecordIndex, IReadOnlySet<string> ownedRuns)
    {
        if (_partialContent) return false;
        if (_earlierSegments.Count == 0) return true;
        foreach (var seg in _earlierSegments)
        {
            if (Compare(seg.StartSequence, seg.StartRecordIndex, firstSequence, firstRecordIndex) >= 0) break;
            if (seg.SingleGroupRunId is null || !ownedRuns.Contains(seg.SingleGroupRunId)) return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>
    ///         判断指定尾端坐标之后的全部可重定位分段是否均完全归属于给定已满过程组集合；
    ///         与 <see cref="AreEarlierSegmentsOwnedBy" /> 对称，防止旧段中途向后仍有主时间线消息时误判到达真实底部。
    ///     </para>
    ///     <para>
    ///         Returns whether every relocatable segment portion after the given end position is entirely owned by
    ///         the specified capped process groups, symmetrically preventing false bottom detection when non-group
    ///         entries remain inside earlier segments.
    ///     </para>
    /// </summary>
    internal bool AreLaterSegmentsOwnedBy(long lastSequence, int lastRecordIndex, IReadOnlySet<string> ownedRuns)
    {
        if (_earlierSegments.Count == 0) return true;
        for (var i = _earlierSegments.Count - 1; i >= 0; i--)
        {
            var seg = _earlierSegments[i];
            if (Compare(seg.EndSequence, seg.EndRecordIndex, lastSequence, lastRecordIndex) <= 0) break;
            if (seg.SingleGroupRunId is null || !ownedRuns.Contains(seg.SingleGroupRunId)) return false;
        }

        return true;
    }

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

    /// <summary>
    ///     <para>按目录元素读取单条展开后的历史项，供页面和整轮复制按需使用。</para>
    ///     <para>Reads one projected history item on demand from a catalog entry for pages and turn copy.</para>
    /// </summary>
    internal async Task<SessionHistoryItem?> ReadEntryItemAsync(
        SessionCatalogEntry entry, long expectedVersion, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EnsureNotDeletedAsync(cancellationToken).ConfigureAwait(false);
            if (_version != expectedVersion || !TryVerifyFileSnapshot())
            {
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                return null;
            }

            try
            {
                return await ReadEntryCoreAsync(entry, new Dictionary<long, SessionLogRecord[]>(), cancellationToken).ConfigureAwait(false);
            }
            catch (SessionStoreException)
            {
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<SessionHistoryItem?> ReadEntryCoreAsync(
        SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken,
        IReadOnlyDictionary<long, SessionCatalogBatch>? batchOverride = null)
    {
        if (entry.IsProjectedInput)
            return await ReadProjectedInputAsync(entry, cache, cancellationToken, batchOverride).ConfigureAwait(false);

        var record = await ReadRecordPayloadAsync(entry.SourceSequence, entry.SourceRecordIndex, cache, cancellationToken,
                                                  batchOverride)
                           .ConfigureAwait(false);
        if (record is null || record.Kind != "history")
            throw new SessionStoreException($"Catalog entry '{entry.Id}' does not match its history record.");
        return record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
            ?? throw new SessionStoreException("Catalog entry has an empty history payload.");
    }

    /// <summary>
    ///     <para>按输入来源读取一条目录投影的用户输入：来源为 <c>turn</c> 或 <c>run-amendment</c> 记录，绑定了正式历史时优先使用历史正文并按需补回图片输入。</para>
    ///     <para>Reads one catalog-projected user input from its source: a <c>turn</c> or <c>run-amendment</c> record, preferring the bound history body and restoring the image input when needed.</para>
    /// </summary>
    private async Task<SessionHistoryItem?> ReadProjectedInputAsync(
        SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken,
        IReadOnlyDictionary<long, SessionCatalogBatch>? batchOverride = null)
    {
        var source = await ReadRecordPayloadAsync(entry.SourceSequence, entry.SourceRecordIndex, cache, cancellationToken,
                                                  batchOverride)
                           .ConfigureAwait(false);
        if (source is null) return null;
        if (source.Kind is not ("turn" or "run-amendment"))
            throw new SessionStoreException($"Catalog entry '{entry.Id}' does not point at an input source.");
        if (entry.HistorySequence is not null)
        {
            var historyRecord = await ReadRecordPayloadAsync(entry.HistorySequence.Value,
                                                              entry.HistoryRecordIndex!.Value,
                                                              cache, cancellationToken, batchOverride).ConfigureAwait(false);
            if (historyRecord is null) return null;
            var history = historyRecord.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                          ?? throw new SessionStoreException("Catalog entry has an empty history payload.");
            if (entry.UseHistoryDirectly && history.ImageInput is not null) return history;
            if (entry.UseHistoryDirectly || (entry.UseHistoryWithImage && history.ImageInput is null))
            {
                var fact = await ReadFactInputAsync(entry, cache, cancellationToken, batchOverride).ConfigureAwait(false);
                return fact is null ? history : history with { ImageInput = fact };
            }
        }

        var textProperty = source.Kind == "turn" ? "userInput" : "displayText";
        var sourceText = source.Payload.TryGetProperty(textProperty, out var textValue)
            ? textValue.GetString()
            : null;
        var sourceImage = entry.FactSequence is not null
            ? await ReadFactInputAsync(entry, cache, cancellationToken, batchOverride).ConfigureAwait(false)
            : null;
        // 只有缺少绑定正式 history、直接从 turn／run-amendment 合成的条目才标记 IsProjectedInput = true；
        // 上方已绑定正式 history 的分支返回真实历史身份，供展示层按稳定 ID 去重。
        return new SessionHistoryItem
        {
            Id               = entry.Id,
            Sequence         = entry.Sequence,
            SessionId        = _sessionId,
            TurnId           = entry.TurnId,
            RunId            = entry.RunId,
            Kind             = SessionHistoryKind.User,
            Text             = sourceText,
            ImageInput       = sourceImage,
            IsProjectedInput = true
        };
    }

    private async Task<UserImageInput?> ReadFactInputAsync(SessionCatalogEntry entry,
                                                           Dictionary<long, SessionLogRecord[]> cache,
                                                           CancellationToken token,
                                                           IReadOnlyDictionary<long, SessionCatalogBatch>? batchOverride = null)
    {
        if (entry.FactSequence is null || entry.FactRecordIndex is null) return null;
        var fact = await ReadRecordPayloadAsync(entry.FactSequence.Value, entry.FactRecordIndex.Value, cache, token,
                                                batchOverride)
                         .ConfigureAwait(false);
        if (fact is null || fact.Kind != "user-input")
            throw new SessionStoreException($"Catalog entry '{entry.Id}' has a missing image input fact.");
        return fact.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)?.Input;
    }

    private async Task<SessionLogRecord?> ReadRecordPayloadAsync(
        long sequence, int recordIndex, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken,
        IReadOnlyDictionary<long, SessionCatalogBatch>? batchOverride = null)
    {
        if (cache.TryGetValue(sequence, out var cached))
        {
            if (recordIndex < 0 || recordIndex >= cached.Length)
                throw new SessionStoreException($"Catalog record {recordIndex} is outside batch {sequence}.");
            return cached[recordIndex];
        }

        var sourceBatches = batchOverride ?? _batches;
        if (recordIndex < 0 || !sourceBatches.TryGetValue(sequence, out var batch))
        {
            throw new SessionStoreException($"Catalog batch {sequence} is missing or invalid.");
        }

        if (batch.Offset < 0 || batch.Length < 0 ||
            batch.Offset > _capturedLength - batch.Length)
            throw new SessionStoreException($"Catalog batch {sequence} has an invalid byte span.");

        var bytes = new byte[batch.Length];
        Interlocked.Increment(ref _batchReadCount);
        await using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                                 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length < batch.Offset + batch.Length)
                throw new SessionStoreException("Session log was shortened below a cataloged batch.");
            stream.Position = batch.Offset;
            var read = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, cancellationToken)
                                   .ConfigureAwait(false);
            _batchReadBytes += read;
            if (read != bytes.Length)
                throw new SessionStoreException("Session log ended before a cataloged batch.");
        }

        var jsonLength = bytes.Length;
        if (jsonLength > 0 && bytes[^1] == (byte)'\n') jsonLength--;
        if (jsonLength > 0 && bytes[jsonLength - 1] == (byte)'\r') jsonLength--;
        var digest = Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, jsonLength)));
        if (batch.Digest.Length == 0)
        {
            // 目录建立时只记录区间；首次按需读取计算并缓存摘要，之后每次读取都核对。
            // The catalog records spans only; the first on-demand read computes and caches the digest, and every later read verifies it.
            if (batchOverride is null)
                _batches = new Dictionary<long, SessionCatalogBatch>(_batches)
                           { [sequence] = batch with { Digest = digest } };
        }
        else if (!string.Equals(digest, batch.Digest, StringComparison.Ordinal))
            throw new SessionStoreException($"Catalog batch {sequence} changed since it was indexed.");

        using var document = JsonDocument.Parse(bytes.AsMemory(0, jsonLength),
                                                new JsonDocumentOptions { MaxDepth = SessionLogScanner.MaxJsonDepth });
        var root = document.RootElement;
        if (root.GetProperty("format").GetString() != SessionLogFormat.FormatName ||
            root.GetProperty("sessionId").GetString() != _sessionId ||
            root.GetProperty("sequence").GetInt64() != sequence ||
            root.GetProperty("batchId").GetString() != $"{_sessionId}:{sequence:D20}")
            throw new SessionStoreException($"Catalog batch {sequence} has an invalid identity.");
        var records = root.GetProperty("records");
        var parsed = new SessionLogRecord[records.GetArrayLength()];
        for (var index = 0; index < parsed.Length; index++)
        {
            var record = records[index];
            var expectedId = $"{_sessionId}:{sequence:D20}:{index:D4}";
            if (record.GetProperty("id").GetString() != expectedId)
                throw new SessionStoreException($"Catalog record {index} does not match batch {sequence}.");
            parsed[index] = new SessionLogRecord(expectedId, record.GetProperty("kind").GetString()!,
                                                  record.GetProperty("payload").Clone());
        }
        cache.Clear();
        cache.Add(sequence, parsed);
        if (recordIndex >= parsed.Length)
            throw new SessionStoreException($"Catalog record {recordIndex} is outside batch {sequence}.");
        return parsed[recordIndex];
    }

    /// <summary>
    ///     <para>
    ///         核对按需读取前的文件快照：文件仍存在且未变短、身份一致；同长度但写入时间变化时逐批核对摘要，
    ///         任一不符即视为被替换并触发废弃重建。
    ///     </para>
    ///     <para>
    ///         Verifies the file snapshot before an on-demand read: the file still exists and has not shrunk and its
    ///         identity matches; when the length is unchanged but the write time moved, every batch digest is
    ///         rechecked, and any mismatch counts as a replacement that triggers a discard-rebuild.
    ///     </para>
    /// </summary>
    private bool TryVerifyFileSnapshot()
    {
        var info = new FileInfo(_path);
        if (!info.Exists || info.Length < _capturedLength) return false;
        if (!string.Equals(FileIdentityOf(_path), _fileIdentity, StringComparison.Ordinal)) return false;
        if (info.Length == _capturedLength && info.LastWriteTimeUtc.Ticks != _lastWriteTicks)
        {
            if (!VerifyBatchDigests()) return false;
            _lastWriteTicks = info.LastWriteTimeUtc.Ticks;
        }

        return true;
    }

    /// <summary>
    ///     <para>按目录记录逐批重算摘要；任何读取失败或摘要不符都返回 false。</para>
    ///     <para>Recomputes every cataloged batch digest; any read failure or mismatch returns false.</para>
    /// </summary>
    private bool VerifyBatchDigests()
    {
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024,
                                              FileOptions.Asynchronous | FileOptions.SequentialScan);
            var buffer = new byte[SessionLogFormat.MaxSnapshotBytes];
            foreach (var batch in _batches.Values)
            {
                if (batch.Length <= 0 || batch.Length > buffer.Length) return false;
                stream.Position = batch.Offset;
                var read = stream.ReadAtLeast(buffer.AsSpan(0, batch.Length), batch.Length, false);
                _batchReadBytes += read;
                if (read != batch.Length) return false;
                var length = batch.Length;
                if (buffer[length - 1] == (byte)'\n') length--;
                if (length > 0 && buffer[length - 1] == (byte)'\r') length--;
                var digest = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, length)));
                if (batch.Digest.Length == 0) return false;
                if (!string.Equals(digest, batch.Digest, StringComparison.Ordinal)) return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task EnsureNotDeletedAsync(CancellationToken cancellationToken)
    {
        var deleted = await SessionStoreTombstoneStore.TryLoadForReadsAsync(_directory, cancellationToken)
                                                      .ConfigureAwait(false);
        if (deleted is not null && deleted.Contains(_sessionId))
            throw new SessionStoreException($"Session '{_sessionId}' has been deleted and cannot be reopened.");
    }

    private async Task RebuildAsync(CancellationToken cancellationToken)
    {
        if (TestGate is not null) await TestGate(cancellationToken).ConfigureAwait(false);
        ArgumentException.ThrowIfNullOrWhiteSpace(_directory);
        var deleted = await SessionStoreTombstoneStore.TryLoadForReadsAsync(_directory, cancellationToken)
                                                      .ConfigureAwait(false);
        if (deleted is not null && deleted.Contains(_sessionId))
            throw new SessionStoreException($"Session '{_sessionId}' has been deleted and cannot be reopened.");
        SessionStorePaths.EnsureStoreLeaf(_directory, _path);
        if (!File.Exists(_path))
            throw new SessionStoreException($"Session log '{_path}' does not exist.");
        var length = new FileInfo(_path).Length;
        if (length > SessionLogFormat.MaxLogBytes)
            throw new SessionStoreException($"Session log '{_path}' exceeds the {SessionLogFormat.MaxLogBytes:N0}-byte limit.");

        var projection = new SessionStoreReader.ProjectionBuilder(_sessionId, _path);
        var userHistory = new SessionUserHistoryProjection();
        var maxEntries  = TestMaxCatalogEntries ?? MaxCatalogEntries;
        var catalog     = new CatalogBuilder(_sessionId, maxEntries);
        IReadOnlyList<SessionCatalogEntry>? recoveredEntries = null;
        var                               recoveredDropped  = 0;
        var                               recoveredSegments = new List<CatalogSegmentDescriptor>();
        var identity = FileIdentityOf(_path);
        var lastWrite = new FileInfo(_path).LastWriteTimeUtc.Ticks;
        var version = Interlocked.Increment(ref _version);
        var scan = await SessionLogScanner.ScanAsync(
                           _path, _sessionId, length, null, true,
                           (batch, token) =>
                           {
                               token.ThrowIfCancellationRequested();
                               userHistory.FindImageSources(batch);
                               projection.Apply(batch);
                               catalog.Apply(batch, null);
                               return ValueTask.CompletedTask;
                           }, cancellationToken, catalog.OnBatchSpan).ConfigureAwait(false);
        _batchReadBytes += scan.BytesRead;
        Interlocked.Increment(ref _fullScanCount);

        var entries = catalog.Entries;
        var batches = catalog.Batches;
        if (userHistory.HasImages)
        {
            var indexedScan = await SessionLogScanner.ScanAsync(
                                        _path, _sessionId, scan.CapturedLength, scan.LastSequence, false,
                                        (batch, token) =>
                                        {
                                            token.ThrowIfCancellationRequested();
                                            userHistory.Track(batch);
                                            return ValueTask.CompletedTask;
                                        }, cancellationToken).ConfigureAwait(false);
            _batchReadBytes += indexedScan.BytesRead;
            if (indexedScan.LastSequence != scan.LastSequence)
                throw new SessionStoreException($"Session log '{_path}' changed during user history recovery.");
            Interlocked.Increment(ref _fullScanCount);

            if (userHistory.RequiresRecovery)
            {
                var recovered = new CatalogBuilder(_sessionId, maxEntries);
                var recoveredScan = await SessionLogScanner.ScanAsync(
                                              _path, _sessionId, scan.CapturedLength, scan.LastSequence, false,
                                              (batch, token) =>
                                              {
                                                  token.ThrowIfCancellationRequested();
                                                  recovered.Apply(batch, userHistory);
                                                  return ValueTask.CompletedTask;
                                              }, cancellationToken, recovered.OnBatchSpan).ConfigureAwait(false);
                _batchReadBytes += recoveredScan.BytesRead;
                if (recoveredScan.LastSequence != scan.LastSequence)
                    throw new SessionStoreException($"Session log '{_path}' changed during user history recovery.");
                entries           = recovered.Entries;
                batches           = recovered.Batches;
                recoveredEntries  = entries;
                recoveredDropped  = recovered.DroppedEntries;
                recoveredSegments = recovered.EvictedSegments;
                Interlocked.Increment(ref _fullScanCount);
            }
        }

        var metadata = projection.BuildMetadata(scan.LastSequence);
        _logBoundProjectId  = metadata.ProjectId;
        _logAssignmentState = metadata.ProjectAssignmentState;
        var placements = await SessionPlacementOverlay.LoadAsync(_directory, cancellationToken).ConfigureAwait(false);
        metadata = SessionPlacementOverlay.Apply(metadata, placements);
        var dropped = catalog.DroppedEntries;
        var evictedSegments = catalog.EvictedSegments;
        var transitions     = catalog.ProjectTransitions;
        if (ReferenceEquals(entries, recoveredEntries))
        {
            dropped         = recoveredDropped;
            evictedSegments = recoveredSegments;
        }
        _metadata             = metadata;
        _entries              = entries;
        _batches              = dropped > 0 ? PruneBatches(batches, entries) : batches;
        _earlierSegments      = evictedSegments;
        _projectTransitions   = transitions;
        _cachedSegment        = null;
        Volatile.Write(ref _runSummarySnapshot, null);
        _fileIdentity         = identity;
        _capturedLength       = scan.CapturedLength;
        _lastWriteTicks       = lastWrite;
        _upperSequence        = scan.LastSequence;
        _reliableUpperSequence = scan.LastSequence;
        _warning              = scan.Warning;
        _truncatedEntries     = dropped;
        _truncationNotice     = DescribeTruncation(entries.Count, dropped);
        RefreshProjectionTracking(entries, userHistory.RequiresRecovery, userHistory.ImageTurnIds);
    }

    private void RefreshProjectionTracking(IReadOnlyList<SessionCatalogEntry> entries, bool requiresRecovery,
                                           IReadOnlyCollection<string>? imageTurns)
    {
        _requiresRecovery = requiresRecovery;
        _imageTurnIds     = imageTurns is { Count: > 0 }
            ? new HashSet<string>(imageTurns, StringComparer.Ordinal)
            : null;
        RefreshUnboundTurns(entries);
    }

    private void RefreshUnboundTurns(IReadOnlyList<SessionCatalogEntry> entries)
    {
        HashSet<string>? unboundTurns = null;
        foreach (var entry in entries)
        {
            if (entry.IsProjectedInput && entry.HistorySequence is null)
                (unboundTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.TurnId);
        }

        _unboundInputTurnIds = unboundTurns;
    }

    private static bool PrefixEntriesChanged(IReadOnlyList<SessionCatalogEntry> previous,
                                             IReadOnlyList<SessionCatalogEntry> current, long oldUpper)
    {
        var previousIndex = 0;
        var currentIndex  = 0;
        while (true)
        {
            var hasPrevious = previousIndex < previous.Count && previous[previousIndex].DisplaySequence <= oldUpper;
            var hasCurrent  = currentIndex < current.Count && current[currentIndex].DisplaySequence <= oldUpper;
            if (!hasPrevious && !hasCurrent) return false;
            if (hasPrevious != hasCurrent) return true;
            var left  = previous[previousIndex++];
            var right = current[currentIndex++];
            if (left.DisplaySequence != right.DisplaySequence ||
                left.DisplayRecordIndex != right.DisplayRecordIndex ||
                left.IsProjectedInput != right.IsProjectedInput ||
                left.HistorySequence != right.HistorySequence ||
                !string.Equals(left.DisplayId, right.DisplayId, StringComparison.Ordinal))
                return true;
        }
    }

    /// <summary>
    ///     <para>生成目录截断说明；未丢弃条目时为空。</para>
    ///     <para>Builds the catalog truncation notice; null when nothing was dropped.</para>
    /// </summary>
    private static string? DescribeTruncation(int retained, long dropped) =>
        dropped <= 0
            ? null
            : $"History catalog keeps only the latest {retained:N0} of {retained + dropped:N0} records; " +
              $"{dropped:N0} earlier records cannot be browsed.";

    /// <summary>
    ///     <para>只保留仍被目录条目引用（来源、绑定历史或图片事实）的批次，释放截断后不再需要的字节区间。</para>
    ///     <para>Keeps only batches still referenced by catalog entries (source, bound history, or image facts), releasing spans no longer needed after truncation.</para>
    /// </summary>
    private static IReadOnlyDictionary<long, SessionCatalogBatch> PruneBatches(
        IReadOnlyDictionary<long, SessionCatalogBatch> batches, IReadOnlyList<SessionCatalogEntry> entries)
    {
        var referenced = new HashSet<long>();
        foreach (var entry in entries)
        {
            referenced.Add(entry.SourceSequence);
            if (entry.HistorySequence is { } history) referenced.Add(history);
            if (entry.FactSequence is { } fact) referenced.Add(fact);
        }

        var pruned = new Dictionary<long, SessionCatalogBatch>();
        foreach (var pair in batches)
            if (referenced.Contains(pair.Key)) pruned[pair.Key] = pair.Value;
        return pruned;
    }

    private async Task<(long LastSequence, string? Warning)?> ScanSuffixAsync(
        long capturedLength, CancellationToken cancellationToken)
    {
        // 后缀本身不裁剪：上限作用于合并后的完整目录，避免只按后缀内部顺序丢弃。
        // The suffix is never trimmed on its own: the cap applies to the merged catalog so records are never dropped by suffix-internal order.
        var builder              = new CatalogBuilder(_sessionId, int.MaxValue);
        var needsRecoveryRebuild = false;
        long? lastNonUserHistorySeq = null;
        HashSet<string>?                        suffixNewTurns           = null;
        HashSet<string>?                        suffixImageTurns         = null;
        Dictionary<Guid, long>?                 pendingSuffixImages      = null;
        Dictionary<string, (int Count, long EarliestSeq)>? suffixDeferredAmendments = null;
        try
        {
            var scan = await SessionLogScanner.ScanAsync(
                                _path, _sessionId, capturedLength, null, true,
                                (batch, token) =>
                                {
                                    token.ThrowIfCancellationRequested();
                                    InspectSuffixBatch(batch, ref needsRecoveryRebuild, ref lastNonUserHistorySeq,
                                                       ref suffixNewTurns, ref suffixImageTurns,
                                                       ref pendingSuffixImages, ref suffixDeferredAmendments);
                                    if (!needsRecoveryRebuild) builder.Apply(batch, userHistory: null);
                                    return ValueTask.CompletedTask;
                                }, cancellationToken, builder.OnBatchSpan, _capturedLength, _reliableUpperSequence + 1,
                                _logBoundProjectId, _logAssignmentState).ConfigureAwait(false);
            if (needsRecoveryRebuild || pendingSuffixImages is { Count: > 0 })
                return null;
            if (suffixDeferredAmendments is not null)
            {
                foreach (var pair in suffixDeferredAmendments)
                {
                    if (pair.Value.Count > 0 && IsTrackedImageTurn(pair.Key, suffixImageTurns))
                        return null;
                }
            }

            MergeAppend(builder.Entries, builder.Batches, suffixImageTurns);
            return (scan.LastSequence, scan.Warning);
        }
        catch (SessionStoreException)
        {
            return null;
        }
    }

    private bool IsTrackedImageTurn(string turnId, HashSet<string>? suffixImageTurns) =>
        (_imageTurnIds is not null && _imageTurnIds.Contains(turnId)) ||
        (suffixImageTurns is not null && suffixImageTurns.Contains(turnId));

    /// <summary>
    ///     <para>
    ///         在后缀扫描中按轮次维度识别真正需要恢复重建的条件（与 <see cref="SessionUserHistoryProjection" />
    ///         语义对齐）：无关纯文本轮次的推迟 <c>run-amendment</c> 不触发全量扫描；当已有未绑定轮次收到正式
    ///         用户历史、恢复模式下新增含图轮次或记录、既往纯文本轮次首次追加图片、或含图轮次出现未配对／乱序
    ///         来源时返回重建信号，保证增量目录与完整恢复在相同前缀下保持一致。
    ///     </para>
    ///     <para>
    ///         Detects true recovery-rebuild triggers per turn during suffix scanning aligned with
    ///         <see cref="SessionUserHistoryProjection" />: deferred <c>run-amendment</c> records in unrelated plain-text
    ///         turns stay incremental, while formal user history for an unbound turn, image records arriving in recovery
    ///         mode, an earlier plain-text turn gaining its first image, or unpaired/out-of-order image-turn inputs
    ///         request a rebuild so incremental and full-recovery catalogs match on identical prefixes.
    ///     </para>
    /// </summary>
    private void InspectSuffixBatch(SessionLogBatch batch, ref bool needsRecoveryRebuild,
                                    ref long? lastNonUserHistorySeq, ref HashSet<string>? suffixNewTurns,
                                    ref HashSet<string>? suffixImageTurns,
                                    ref Dictionary<Guid, long>? pendingSuffixImages,
                                    ref Dictionary<string, (int Count, long EarliestSeq)>? suffixDeferredAmendments)
    {
        if (needsRecoveryRebuild) return;
        HashSet<string>? batchUserHistoryTurns  = null;
        HashSet<string>? batchInlineSourceTurns = null;

        // 第一遍收集本批新建 turn、user-input 与非注入 run-amendment 来源，用于准确判断同批配对。
        foreach (var record in batch.Records)
        {
            switch (record.Kind)
            {
                case "turn":
                {
                    var turnId = record.Payload.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    if (turnId is not null)
                        (suffixNewTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(turnId);
                    break;
                }
                case "user-input":
                {
                    var turnId = record.Payload.TryGetProperty("turnId", out var turnProp) ? turnProp.GetString() : null;
                    if (turnId is not null)
                    {
                        (suffixImageTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(turnId);
                        (batchInlineSourceTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(turnId);
                        // 已处于恢复模式时，新增含图轮次必须按输入来源坐标落位以与 SessionHistoryReader 保持一致；
                        // 若先前存在于后缀之前的纯文本轮次首次收到图片，也需重建纳入该轮次之前的 turn／run-amendment。
                        if (_requiresRecovery ||
                            ((_imageTurnIds is null || !_imageTurnIds.Contains(turnId)) &&
                             (suffixNewTurns is null || !suffixNewTurns.Contains(turnId))))
                        {
                            needsRecoveryRebuild = true;
                            return;
                        }
                    }

                    if (TryReadGuidProperty(record.Payload, "input", "id", out var imageId))
                        (pendingSuffixImages ??= [])[imageId] = batch.Sequence;
                    break;
                }
                case "run-amendment":
                {
                    // 带 canonicalMessageIndex 的 run-amendment 是上下文注入确认记录，不是新用户输入。
                    if (record.Payload.TryGetProperty("canonicalMessageIndex", out var canonicalProp) &&
                        canonicalProp.ValueKind != JsonValueKind.Null)
                        break;
                    var turnId = record.Payload.TryGetProperty("turnId", out var turnProp) ? turnProp.GetString() : null;
                    if (turnId is not null)
                        (batchInlineSourceTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(turnId);
                    break;
                }
            }
        }

        // 第二遍检查本批 history 记录与未绑定／含图轮次的对账与顺序约束。
        foreach (var record in batch.Records)
        {
            if (record.Kind != "history" ||
                !record.Payload.TryGetProperty("kind", out var kindProp) ||
                kindProp.GetString() is not { } kind ||
                string.Equals(kind, SessionHistoryKind.ProjectInstructions, StringComparison.Ordinal))
                continue;

            if (!string.Equals(kind, SessionHistoryKind.User, StringComparison.Ordinal))
            {
                lastNonUserHistorySeq = batch.Sequence;
                continue;
            }

            var turnId = record.Payload.TryGetProperty("turnId", out var turnProp) ? turnProp.GetString() : null;
            if (turnId is not null)
            {
                if (_unboundInputTurnIds is not null && _unboundInputTurnIds.Contains(turnId))
                {
                    needsRecoveryRebuild = true;
                    return;
                }

                if (_requiresRecovery && IsTrackedImageTurn(turnId, suffixImageTurns))
                {
                    needsRecoveryRebuild = true;
                    return;
                }

                (batchUserHistoryTurns ??= new HashSet<string>(StringComparer.Ordinal)).Add(turnId);
            }

            var hasHistoryImage = TryReadGuidProperty(record.Payload, "imageInput", "id", out var historyImageId);
            if (hasHistoryImage && pendingSuffixImages is not null &&
                pendingSuffixImages.Remove(historyImageId, out var imageSourceSeq))
            {
                if (lastNonUserHistorySeq is { } nonUserSeq && nonUserSeq >= imageSourceSeq)
                {
                    needsRecoveryRebuild = true;
                    return;
                }
            }
            else if (turnId is not null)
            {
                if (suffixDeferredAmendments is not null &&
                    suffixDeferredAmendments.TryGetValue(turnId, out var deferred) && deferred.Count > 0)
                {
                    if (IsTrackedImageTurn(turnId, suffixImageTurns) &&
                        lastNonUserHistorySeq is { } nonUserSeq && nonUserSeq >= deferred.EarliestSeq)
                    {
                        needsRecoveryRebuild = true;
                        return;
                    }

                    if (deferred.Count == 1) suffixDeferredAmendments.Remove(turnId);
                    else suffixDeferredAmendments[turnId] = (deferred.Count - 1, deferred.EarliestSeq);
                }
                else if (_imageTurnIds is not null && _imageTurnIds.Contains(turnId) &&
                         (batchInlineSourceTurns is null || !batchInlineSourceTurns.Contains(turnId)))
                {
                    // 既有含图轮次收到非同批来源的迟到或重复用户历史，交由标准恢复路径核对。
                    needsRecoveryRebuild = true;
                    return;
                }
            }
        }

        // 第三遍登记无同批正式用户历史的推迟 run-amendment；后缀末尾只对实际含图轮次触发重建。
        foreach (var record in batch.Records)
        {
            if (record.Kind != "run-amendment") continue;
            if (record.Payload.TryGetProperty("canonicalMessageIndex", out var canonicalProp) &&
                canonicalProp.ValueKind != JsonValueKind.Null)
                continue;
            var turnId = record.Payload.TryGetProperty("turnId", out var turnProp) ? turnProp.GetString() : null;
            if (turnId is null || (batchUserHistoryTurns is not null && batchUserHistoryTurns.Contains(turnId)))
                continue;
            suffixDeferredAmendments ??= new Dictionary<string, (int Count, long EarliestSeq)>(StringComparer.Ordinal);
            if (suffixDeferredAmendments.TryGetValue(turnId, out var existing))
                suffixDeferredAmendments[turnId] = (existing.Count + 1, existing.EarliestSeq);
            else
                suffixDeferredAmendments[turnId] = (1, batch.Sequence);
        }
    }

    private static bool TryReadGuidProperty(JsonElement payload, string containerName, string idName, out Guid value)
    {
        value = Guid.Empty;
        return payload.TryGetProperty(containerName, out var container) &&
               container.ValueKind == JsonValueKind.Object &&
               container.TryGetProperty(idName, out var idProp) &&
               idProp.ValueKind == JsonValueKind.String &&
               idProp.TryGetGuid(out value);
    }

    private void MergeAppend(IReadOnlyList<SessionCatalogEntry> appended,
                             IReadOnlyDictionary<long, SessionCatalogBatch> appendedBatches,
                             HashSet<string>? appendedImageTurns = null, bool replace = false)
    {
        var byId = new Dictionary<string, SessionCatalogEntry>(StringComparer.Ordinal);
        foreach (var entry in _entries) byId.TryAdd(entry.DisplayId, entry);
        foreach (var entry in appended)
        {
            if (replace) byId[entry.DisplayId] = entry;
            else byId.TryAdd(entry.DisplayId, entry);
        }

        var merged = byId.Values.OrderBy(entry => entry.DisplaySequence)
                                .ThenBy(entry => entry.DisplayRecordIndex)
                                .ThenBy(entry => entry.Sequence)
                                .ThenBy(entry => entry.RecordIndex)
                                .ToList();
        var batches = new Dictionary<long, SessionCatalogBatch>(_batches);
        foreach (var batch in appendedBatches) batches[batch.Key] = batch.Value;
        var dropped = TrimToCap(merged, TestMaxCatalogEntries ?? MaxCatalogEntries, batches, _earlierSegments);
        if (dropped > 0)
        {
            _cachedSegment = null;
            Volatile.Write(ref _runSummarySnapshot, null);
        }
        else if (appended.Count > 0)
        {
            Volatile.Write(ref _runSummarySnapshot, null);
        }
        _truncatedEntries += dropped;
        _truncationNotice  = DescribeTruncation(merged.Count, _truncatedEntries);
        _entries = merged;
        _batches = dropped > 0 ? PruneBatches(batches, merged) : batches;
        if (appendedImageTurns is { Count: > 0 })
        {
            _imageTurnIds ??= new HashSet<string>(StringComparer.Ordinal);
            foreach (var turnId in appendedImageTurns) _imageTurnIds.Add(turnId);
        }

        RefreshUnboundTurns(merged);
    }

    /// <summary>
    ///     <para>超过硬上限时一次丢弃最旧四分之一并登记可重定位分段描述符，避免永久丢失最早历史或每条搬移列表。</para>
    ///     <para>Drops the oldest quarter above the resident cap while recording a relocatable segment descriptor so earlier history stays reachable without per-record shifts.</para>
    /// </summary>
    private static int TrimToCap(List<SessionCatalogEntry> entries, int cap,
                                 IReadOnlyDictionary<long, SessionCatalogBatch>? batches = null,
                                 List<CatalogSegmentDescriptor>? segments = null)
    {
        var dropped = 0;
        while (entries.Count > cap)
        {
            var quarter = Math.Max(1, entries.Count / 4);
            if (batches is not null && segments is not null)
                RecordEvictedSegment(entries, quarter, batches, segments);
            entries.RemoveRange(0, quarter);
            dropped += quarter;
        }

        return dropped;
    }

    private static void RecordEvictedSegment(List<SessionCatalogEntry> entries, int count,
                                             IReadOnlyDictionary<long, SessionCatalogBatch> batches,
                                             List<CatalogSegmentDescriptor> segments)
    {
        if (count <= 0) return;
        var first = entries[0];
        var last  = entries[count - 1];
        if (!batches.TryGetValue(first.SourceSequence, out var firstBatch) ||
            !batches.TryGetValue(last.SourceSequence, out var lastBatch))
            return;

        string? singleGroupRunId = first.IsProjectedInput || first.Kind is not (SessionHistoryKind.Process or SessionHistoryKind.Tool)
            ? null
            : first.RunId ?? first.TurnId;
        if (singleGroupRunId is not null)
        {
            for (var i = 1; i < count; i++)
            {
                if (!IsGroupEntryForRun(entries[i], singleGroupRunId))
                {
                    singleGroupRunId = null;
                    break;
                }
            }
        }

        var descriptor = new CatalogSegmentDescriptor(
            firstBatch.Offset,
            lastBatch.Offset + lastBatch.Length,
            first.DisplaySequence,
            last.DisplaySequence,
            first.DisplayRecordIndex,
            last.DisplayRecordIndex,
            count,
            singleGroupRunId);
        segments.Add(descriptor);
        while (segments.Count > MaxRelocatableSegments)
        {
            // 分段描述符有界：超出上限时合并相邻的两个最旧分段；物化读取仍严格受 SegmentChunkCap 分块约束。
            var left  = segments[0];
            var right = segments[1];
            var mergedSingleRun = left.SingleGroupRunId is not null &&
                                  string.Equals(left.SingleGroupRunId, right.SingleGroupRunId, StringComparison.Ordinal)
                ? left.SingleGroupRunId
                : null;
            segments[0] = new CatalogSegmentDescriptor(
                left.StartOffset, right.EndOffset,
                left.StartSequence, right.EndSequence,
                left.StartRecordIndex, right.EndRecordIndex,
                left.EntryCount + right.EntryCount,
                mergedSingleRun);
            segments.RemoveAt(1);
        }
    }

    private sealed record CatalogSegmentDescriptor(
        long    StartOffset,
        long    EndOffset,
        long    StartSequence,
        long    EndSequence,
        int     StartRecordIndex,
        int     EndRecordIndex,
        int     EntryCount,
        string? SingleGroupRunId);

    private sealed record ProjectTransition(
        long                          Sequence,
        string?                       ProjectId,
        SessionProjectAssignmentState State);

    private sealed record MaterializedCatalogSegment(
        CatalogSegmentDescriptor                       Segment,
        IReadOnlyList<SessionCatalogEntry>             Entries,
        IReadOnlyDictionary<long, SessionCatalogBatch> Batches,
        bool                                           HasMoreEarlier,
        bool                                           HasMoreLater);

    private sealed class BoundedChunkBuilder(
        string                                 sessionId,
        Action<SessionCatalogEntry>            onEntry,
        Dictionary<long, SessionCatalogBatch>  batches)
    {
        private long   _pendingOffset;
        private int    _pendingLength;
        private string _pendingDigest = string.Empty;

        internal void OnBatchSpan(long offset, int length, string digest)
        {
            _pendingOffset = offset;
            _pendingLength = length;
            _pendingDigest = digest;
        }

        internal void Apply(SessionLogBatch batch, SessionUserHistoryProjection? userHistory)
        {
            batches[batch.Sequence] = new SessionCatalogBatch(batch.Sequence, _pendingOffset, _pendingLength,
                                                              _pendingDigest);
            for (var index = 0; index < batch.Records.Count; index++)
            {
                var record = batch.Records[index];
                if (record.Kind is "project-binding" or "project-assignment" or "project-unassignment")
                    continue;

                var input = userHistory is not null && userHistory.HasInput(batch.Sequence, index);
                var history = record.Kind == "history" &&
                              (userHistory is null || !userHistory.ReplacesHistory(batch.Sequence, index));
                if (!input && !history) continue;

                if (input)
                {
                    var inputProjection = userHistory!.DescribeInput(batch.Sequence, index);
                    var useHistoryDirectly = inputProjection.BoundHistoryId is not null &&
                                             (inputProjection.ImageId is null ||
                                              inputProjection.BoundHistoryImageId is not null);
                    var useHistoryWithImage = inputProjection.BoundHistoryId is not null &&
                                              inputProjection.ImageId is not null &&
                                              inputProjection.BoundHistoryImageId is null;
                    var factSequence = inputProjection.NeedsImageFact ? (long?)batch.Sequence : null;
                    var factIndex = inputProjection.NeedsImageFact ? index - 1 : (int?)null;
                    var historySeq = inputProjection.BoundHistoryPosition?.Sequence;
                    var historyIdx = inputProjection.BoundHistoryPosition?.Index;
                    var id = useHistoryDirectly || useHistoryWithImage
                        ? inputProjection.BoundHistoryId!
                        : inputProjection.SourceRecordId;
                    var effectiveImageId = inputProjection.ImageId ?? inputProjection.BoundHistoryImageId;
                    var displayId = effectiveImageId is { } imageId
                        ? SessionHistoryItem.ImageInputDisplayId(sessionId, imageId)
                        : id;
                    onEntry(new SessionCatalogEntry(
                                id, displayId, SessionHistoryKind.User, batch.Sequence, index, batch.Sequence,
                                index, inputProjection.TurnId, inputProjection.RunId, null, null, null, true,
                                batch.Sequence, index, historySeq, historyIdx, factSequence, factIndex,
                                useHistoryDirectly, useHistoryWithImage, effectiveImageId));
                    continue;
                }

                var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                           ?? throw new SessionStoreException($"Session '{sessionId}' has an empty history item.");
                var itemDisplayId = item.ImageInput is { } imageInput
                    ? SessionHistoryItem.ImageInputDisplayId(sessionId, imageInput.Id)
                    : item.Id;
                onEntry(new SessionCatalogEntry(item.Id, itemDisplayId, item.Kind, batch.Sequence, index,
                                                batch.Sequence, index, item.TurnId, item.RunId, item.InvocationId,
                                                item.CallId, item.ToolName, false, batch.Sequence, index, null,
                                                null, null, null, false, false, item.ImageInput?.Id));
            }
        }
    }

    private void ValidateCursor(SessionHistoryCursor cursor)
    {
        if (!string.Equals(cursor.SessionId, _sessionId, StringComparison.OrdinalIgnoreCase) ||
            cursor.UpperSequence < 1 || cursor.LastSequence < 1 || cursor.LastSequence > cursor.UpperSequence ||
            cursor.LastRecordIndex < 0)
            throw new SessionStoreException("The history cursor is invalid or belongs to a different session.");
    }

    private static int Compare(long leftSequence, int leftIndex, long rightSequence, int rightIndex)
    {
        var sequenceComparison = leftSequence.CompareTo(rightSequence);
        return sequenceComparison != 0 ? sequenceComparison : leftIndex.CompareTo(rightIndex);
    }

    private static int ItemSize(SessionHistoryItem item)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            JsonSerializer.Serialize(writer, item, SessionHistoryJsonContext.Default.SessionHistoryItem);
        }

        return buffer.WrittenCount;
    }

    private static string? FileIdentityOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1,
                                              FileOptions.None);
            var identity = SandboxFinalPathResolver.TryReadFileIdentity(stream.SafeFileHandle, path);
            return identity is null
                ? null
                : $"{identity.FinalPath}|{identity.VolumeSerialNumber}|{identity.FileIndexHigh}|{identity.FileIndexLow}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         测试注入点：在重建与追加核对前等待一次，供桌面并发验收阻塞读取；生产不设置。
    ///     </para>
    ///     <para>
    ///         Test seam awaited once before rebuild and append reconciliation to block reads for desktop concurrency
    ///         acceptance; production leaves it unset.
    ///     </para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestGate { get; set; }

    /// <summary>
    ///     <para>测试注入点：在目录页读取前等待一次，供桌面并发验收阻塞页读取本身；生产不设置。</para>
    ///     <para>
    ///         Test seam awaited once before a catalog page read to block the page read itself for desktop
    ///         concurrency acceptance; production leaves it unset.
    ///     </para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestPageGate { get; set; }

    /// <summary>
    ///     <para>测试注入点：在批量组摘要读取前等待或注入取消/失败，用于确定性验证后台刷新生命周期；生产不设置。</para>
    ///     <para>Test seam awaited before batch run-summary reads to test cancellation, re-entry, and failure deterministically; production leaves it unset.</para>
    /// </summary>
    internal Func<CancellationToken, Task>? TestSummaryGate { get; set; }
    internal Func<CancellationToken, Task>? TestAfterPageItem { get; set; }
    internal int? TestPageByteLimit { get; set; }

    /// <summary>
    ///     <para>测试注入点：改写目录条目硬上限，用于以小样本验证截断说明与批次裁剪；生产不设置。</para>
    ///     <para>Test seam overriding the catalog entry cap to verify the truncation notice and batch pruning on small samples; production leaves it unset.</para>
    /// </summary>
    internal int? TestMaxCatalogEntries { get; set; }

    /// <summary>
    ///     <para>测试注入点：以指定条目上限立即整体重建目录，用于验证截断说明与批次裁剪；生产不调用。</para>
    ///     <para>Test seam rebuilding the whole catalog at once under a given entry cap to verify truncation and pruning; never called in production.</para>
    /// </summary>
    internal async Task TestRebuildWithEntryCapAsync(int maxEntries, CancellationToken cancellationToken)
    {
        TestMaxCatalogEntries = maxEntries;
        if (_contentDatabase is not null)
        {
            await RefreshContentAsync(cancellationToken, force : true).ConfigureAwait(false);
            return;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class CatalogSnapshotInvalidException(SessionStoreException storeException) : Exception
    {
        internal SessionStoreException StoreException { get; } = storeException;
    }

    /// <summary>
    ///     <para>
    ///         测试注入点：改写某个批次的字节区间定位，用于验证按需读取的偏移与身份核对；生产不调用。
    ///     </para>
    ///     <para>
    ///         Test seam rewriting one batch's byte-span placement to exercise on-demand offset and identity checks;
    ///         never called in production.
    ///     </para>
    /// </summary>
    internal void TestOverrideBatchSpan(long sequence, long offset, int length)
    {
        _batches = new Dictionary<long, SessionCatalogBatch>(_batches)
                   { [sequence] = new SessionCatalogBatch(sequence, offset, length, string.Empty) };
    }

    private sealed class CatalogBuilder(string sessionId, int maxEntries)
    {
        private readonly List<SessionCatalogEntry> _entries = [];
        private readonly Dictionary<long, SessionCatalogBatch> _batches = [];
        private readonly List<CatalogSegmentDescriptor> _evictedSegments = [];
        private readonly List<ProjectTransition> _projectTransitions = [];
        private long _pendingOffset;
        private int  _pendingLength;
        private string _pendingDigest = string.Empty;
        private int  _dropped;
        private string? _lastProjectId;
        private SessionProjectAssignmentState _lastAssignmentState =
            SessionProjectAssignmentState.PendingInitialization;

        internal IReadOnlyList<SessionCatalogEntry> Entries => _entries;
        internal IReadOnlyDictionary<long, SessionCatalogBatch> Batches => _batches;
        internal List<CatalogSegmentDescriptor> EvictedSegments => _evictedSegments;
        internal List<ProjectTransition> ProjectTransitions => _projectTransitions;

        /// <summary>
        ///     <para>建目录期间因硬上限丢弃的条目数。</para>
        ///     <para>The number of entries dropped by the hard cap while building.</para>
        /// </summary>
        internal int DroppedEntries => _dropped;
        internal void OnBatchSpan(long offset, int length, string digest)
        {
            _pendingOffset = offset;
            _pendingLength = length;
            _pendingDigest = digest;
        }

        internal void Apply(SessionLogBatch batch, SessionUserHistoryProjection? userHistory)
        {
            _batches[batch.Sequence] = new SessionCatalogBatch(batch.Sequence, _pendingOffset, _pendingLength,
                                                                _pendingDigest);
            for (var index = 0; index < batch.Records.Count; index++)
            {
                var record = batch.Records[index];
                if (record.Kind is "project-binding" or "project-assignment" or "project-unassignment")
                {
                    if (record.Kind == "project-binding" &&
                        record.Payload.TryGetProperty("projectId", out var pid))
                    {
                        _lastProjectId       = pid.GetString();
                        _lastAssignmentState = SessionProjectAssignmentState.Project;
                    }
                    else if (record.Kind == "project-assignment")
                    {
                        _lastProjectId       = null;
                        _lastAssignmentState = SessionProjectAssignmentState.NoProject;
                    }
                    else if (record.Kind == "project-unassignment")
                    {
                        _lastProjectId       = null;
                        _lastAssignmentState = SessionProjectAssignmentState.NoProject;
                    }

                    _projectTransitions.Add(new ProjectTransition(batch.Sequence, _lastProjectId, _lastAssignmentState));
                    continue;
                }

                var input = userHistory is not null && userHistory.HasInput(batch.Sequence, index);
                var history = record.Kind == "history" &&
                              (userHistory is null || !userHistory.ReplacesHistory(batch.Sequence, index));
                if (!input && !history) continue;

                if (input)
                {
                    var inputProjection = userHistory!.DescribeInput(batch.Sequence, index);
                    var useHistoryDirectly = inputProjection.BoundHistoryId is not null &&
                                             (inputProjection.ImageId is null ||
                                              inputProjection.BoundHistoryImageId is not null);
                    var useHistoryWithImage = inputProjection.BoundHistoryId is not null &&
                                              inputProjection.ImageId is not null &&
                                              inputProjection.BoundHistoryImageId is null;
                    var factSequence = inputProjection.NeedsImageFact ? (long?)batch.Sequence : null;
                    var factIndex = inputProjection.NeedsImageFact ? index - 1 : (int?)null;
                    var historySeq = inputProjection.BoundHistoryPosition?.Sequence;
                    var historyIdx = inputProjection.BoundHistoryPosition?.Index;
                    var id = useHistoryDirectly || useHistoryWithImage
                        ? inputProjection.BoundHistoryId!
                        : inputProjection.SourceRecordId;
                    var effectiveImageId = inputProjection.ImageId ?? inputProjection.BoundHistoryImageId;
                    var displayId = effectiveImageId is { } imageId
                        ? SessionHistoryItem.ImageInputDisplayId(sessionId, imageId)
                        : id;
                    _entries.Add(new SessionCatalogEntry(
                                    id, displayId, SessionHistoryKind.User, batch.Sequence, index, batch.Sequence,
                                    index, inputProjection.TurnId, inputProjection.RunId, null, null, null, true,
                                    batch.Sequence, index, historySeq, historyIdx, factSequence, factIndex,
                                    useHistoryDirectly, useHistoryWithImage, effectiveImageId));
                    continue;
                }

                var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                           ?? throw new SessionStoreException($"Session '{sessionId}' has an empty history item.");
                var itemDisplayId = item.ImageInput is { } imageInput
                    ? SessionHistoryItem.ImageInputDisplayId(sessionId, imageInput.Id)
                    : item.Id;
                _entries.Add(new SessionCatalogEntry(item.Id, itemDisplayId, item.Kind, batch.Sequence, index,
                                                     batch.Sequence, index, item.TurnId, item.RunId, item.InvocationId,
                                                     item.CallId, item.ToolName, false, batch.Sequence, index, null,
                                                     null, null, null, false, false, item.ImageInput?.Id));
            }

            // 每个批次结束后检查一次上限：单批条目有限，不需要逐条搬移；被淘汰部分登记为可重定位分段。
            // The cap is checked once per batch: one batch holds a bounded number of entries; evicted ranges stay relocatable.
            _dropped += TrimToCap(_entries, maxEntries, _batches, _evictedSegments);
        }
    }
}
