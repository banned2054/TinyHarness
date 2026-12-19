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
internal sealed class SessionHistoryCatalog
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

    private readonly string _directory;
    private readonly string _path;
    private readonly string _sessionId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<SessionCatalogEntry> _entries = [];
    private IReadOnlyDictionary<long, SessionCatalogBatch> _batches = new Dictionary<long, SessionCatalogBatch>();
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
        var path = Path.Combine(directory, sessionId + SessionStoreWriter.LogFileSuffix);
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
        if (limit is < 1 or > SessionHistoryReader.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(limit),
                                                  $"Page limit must be between 1 and {SessionHistoryReader.MaxPageItems}.");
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
                        if (size > (TestPageByteLimit ?? SessionHistoryReader.MaxPageBytes) - pageBytes)
                        {
                            if (items.Count == 0)
                                throw new SessionStoreException(
                                    $"A single history item exceeds the {SessionHistoryReader.MaxPageBytes:N0}-byte page budget; it cannot be returned without omission.");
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
                        warning = $"Page stopped at the {SessionHistoryReader.MaxPageBytes:N0}-byte UTF-8 item budget; continue with NextCursor.";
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
    internal async Task<HistoryWindow> ReadWindowAsync(HistoryWindowRequest request, CancellationToken cancellationToken)
    {
        if (request.MaxItems is < 1 or > SessionHistoryReader.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window item budget must be between 1 and {SessionHistoryReader.MaxPageItems}.");
        if (request.MaxBytes is < 1 or > SessionHistoryReader.MaxPageBytes)
            throw new ArgumentOutOfRangeException(nameof(request),
                                                  $"Window byte budget must be between 1 and {SessionHistoryReader.MaxPageBytes}.");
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

                    var hasEarlier = backwards ? index >= 0 : start > 0;
                    var hasLater   = backwards ? start < entries.Count - 1 : index < entries.Count;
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

    /// <summary>
    ///     <para>
    ///         判断已覆盖的两个展示位置之外是否仍有未覆盖的目录条目；只读当前目录快照，不加门，供页面在
    ///         淘汰后刷新两端标记。
    ///     </para>
    ///     <para>
    ///         Reports whether uncovered catalog entries remain beyond two covered display positions; reads the current
    ///         snapshot without the gate so the page can refresh both end flags after eviction.
    ///     </para>
    /// </summary>
    internal (bool HasEarlier, bool HasLater) DescribeRange(long firstSequence, int firstRecordIndex,
                                                            long lastSequence, int lastRecordIndex)
    {
        var entries = _entries;
        return (LowerBound(entries, firstSequence, firstRecordIndex) > 0,
                UpperBound(entries, lastSequence, lastRecordIndex) < entries.Count);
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
        SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken)
    {
        if (entry.IsProjectedInput)
            return await ReadProjectedInputAsync(entry, cache, cancellationToken).ConfigureAwait(false);

        var record = await ReadRecordPayloadAsync(entry.SourceSequence, entry.SourceRecordIndex, cache, cancellationToken)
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
        SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken)
    {
        var source = await ReadRecordPayloadAsync(entry.SourceSequence, entry.SourceRecordIndex, cache, cancellationToken)
                           .ConfigureAwait(false);
        if (source is null) return null;
        if (source.Kind is not ("turn" or "run-amendment"))
            throw new SessionStoreException($"Catalog entry '{entry.Id}' does not point at an input source.");
        if (entry.HistorySequence is not null)
        {
            var historyRecord = await ReadRecordPayloadAsync(entry.HistorySequence.Value,
                                                              entry.HistoryRecordIndex!.Value,
                                                              cache, cancellationToken).ConfigureAwait(false);
            if (historyRecord is null) return null;
            var history = historyRecord.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                          ?? throw new SessionStoreException("Catalog entry has an empty history payload.");
            if (entry.UseHistoryDirectly && history.ImageInput is not null) return history;
            if (entry.UseHistoryDirectly || (entry.UseHistoryWithImage && history.ImageInput is null))
            {
                var fact = await ReadFactInputAsync(entry, cache, cancellationToken).ConfigureAwait(false);
                return fact is null ? history : history with { ImageInput = fact };
            }
        }

        var textProperty = source.Kind == "turn" ? "userInput" : "displayText";
        var sourceText = source.Payload.TryGetProperty(textProperty, out var textValue)
            ? textValue.GetString()
            : null;
        var sourceImage = entry.FactSequence is not null
            ? await ReadFactInputAsync(entry, cache, cancellationToken).ConfigureAwait(false)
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

    private async Task<UserImageInput?> ReadFactInputAsync(SessionCatalogEntry entry, Dictionary<long, SessionLogRecord[]> cache, CancellationToken token)
    {
        if (entry.FactSequence is null || entry.FactRecordIndex is null) return null;
        var fact = await ReadRecordPayloadAsync(entry.FactSequence.Value, entry.FactRecordIndex.Value, cache, token)
                         .ConfigureAwait(false);
        if (fact is null || fact.Kind != "user-input")
            throw new SessionStoreException($"Catalog entry '{entry.Id}' has a missing image input fact.");
        return fact.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)?.Input;
    }

    private async Task<SessionLogRecord?> ReadRecordPayloadAsync(
        long sequence, int recordIndex, Dictionary<long, SessionLogRecord[]> cache, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(sequence, out var cached))
        {
            if (recordIndex < 0 || recordIndex >= cached.Length)
                throw new SessionStoreException($"Catalog record {recordIndex} is outside batch {sequence}.");
            return cached[recordIndex];
        }
        if (recordIndex < 0 || !_batches.TryGetValue(sequence, out var batch))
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
            var buffer = new byte[SessionStoreWriter.MaxSnapshotBytes];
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
        if (length > SessionStoreWriter.MaxLogBytes)
            throw new SessionStoreException($"Session log '{_path}' exceeds the {SessionStoreWriter.MaxLogBytes:N0}-byte limit.");

        var projection = new SessionStoreReader.ProjectionBuilder(_sessionId, _path);
        var userHistory = new SessionUserHistoryProjection();
        var maxEntries  = TestMaxCatalogEntries ?? MaxCatalogEntries;
        var catalog     = new CatalogBuilder(_sessionId, maxEntries);
        IReadOnlyList<SessionCatalogEntry>? recoveredEntries = null;
        var                               recoveredDropped  = 0;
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
                Interlocked.Increment(ref _fullScanCount);
            }
        }

        var metadata = projection.BuildMetadata(scan.LastSequence);
        _logBoundProjectId  = metadata.ProjectId;
        _logAssignmentState = metadata.ProjectAssignmentState;
        var placements = await SessionPlacementOverlay.LoadAsync(_directory, cancellationToken).ConfigureAwait(false);
        metadata = SessionPlacementOverlay.Apply(metadata, placements);
        var dropped = catalog.DroppedEntries;
        if (ReferenceEquals(entries, recoveredEntries)) dropped = recoveredDropped;
        _metadata             = metadata;
        _entries              = entries;
        _batches              = dropped > 0 ? PruneBatches(batches, entries) : batches;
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
        var dropped = TrimToCap(merged, TestMaxCatalogEntries ?? MaxCatalogEntries);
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
    ///     <para>超过硬上限时一次丢弃最旧四分之一并返回丢弃数，避免每条记录都搬移列表。</para>
    ///     <para>Drops the oldest quarter at once above the hard cap and returns the count, avoiding a list shift per record.</para>
    /// </summary>
    private static int TrimToCap(List<SessionCatalogEntry> entries, int cap)
    {
        var dropped = 0;
        while (entries.Count > cap)
        {
            var quarter = Math.Max(1, entries.Count / 4);
            entries.RemoveRange(0, quarter);
            dropped += quarter;
        }

        return dropped;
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
        private long _pendingOffset;
        private int  _pendingLength;
        private string _pendingDigest = string.Empty;
        private int  _dropped;

        internal IReadOnlyList<SessionCatalogEntry> Entries => _entries;
        internal IReadOnlyDictionary<long, SessionCatalogBatch> Batches => _batches;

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

            // 每个批次结束后检查一次上限：单批条目有限，不需要逐条搬移。
            // The cap is checked once per batch: one batch holds a bounded number of entries, so no per-record shift is needed.
            _dropped += TrimToCap(_entries, maxEntries);
        }
    }
}
