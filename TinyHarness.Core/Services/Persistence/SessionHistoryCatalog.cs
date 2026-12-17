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

    internal int FullScanCount => Volatile.Read(ref _fullScanCount);
    internal int CatalogVersion => (int)Interlocked.Read(ref _version);
    internal int BatchReadCount => Volatile.Read(ref _batchReadCount);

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
                await RebuildAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            var identity = FileIdentityOf(_path);
            if (!string.Equals(identity, _fileIdentity, StringComparison.Ordinal) ||
                info.Length < _capturedLength ||
                (info.Length == _capturedLength &&
                 info.LastWriteTimeUtc.Ticks != _lastWriteTicks))
            {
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
                if (_version == beforeVersion) await RebuildAsync(cancellationToken).ConfigureAwait(false);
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
            return new SessionHistoryItem
            {
                Id         = entry.Id,
                Sequence   = entry.Sequence,
                SessionId  = _sessionId,
                TurnId     = entry.TurnId,
                RunId      = entry.RunId,
                Kind       = SessionHistoryKind.User,
                Text       = sourceText,
                ImageInput = sourceImage
            };
        }

        var record = await ReadRecordPayloadAsync(entry.SourceSequence, entry.SourceRecordIndex, cache, cancellationToken)
                           .ConfigureAwait(false);
        if (record is null || record.Kind != "history")
            throw new SessionStoreException($"Catalog entry '{entry.Id}' does not match its history record.");
        return record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
            ?? throw new SessionStoreException("Catalog entry has an empty history payload.");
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
        var catalog = new CatalogBuilder(_sessionId);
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
                var recovered = new CatalogBuilder(_sessionId);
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
                entries = recovered.Entries;
                batches = recovered.Batches;
                Interlocked.Increment(ref _fullScanCount);
            }
        }

        var metadata = projection.BuildMetadata(scan.LastSequence);
        _logBoundProjectId  = metadata.ProjectId;
        _logAssignmentState = metadata.ProjectAssignmentState;
        var placements = await SessionPlacementOverlay.LoadAsync(_directory, cancellationToken).ConfigureAwait(false);
        metadata = SessionPlacementOverlay.Apply(metadata, placements);
        _metadata             = metadata;
        _entries              = entries;
        _batches              = batches;
        _fileIdentity         = identity;
        _capturedLength       = scan.CapturedLength;
        _lastWriteTicks       = lastWrite;
        _upperSequence        = scan.LastSequence;
        _reliableUpperSequence = scan.LastSequence;
        _warning              = scan.Warning;
    }

    private async Task<(long LastSequence, string? Warning)?> ScanSuffixAsync(
        long capturedLength, CancellationToken cancellationToken)
    {
        var builder = new CatalogBuilder(_sessionId);
        try
        {
            var scan = await SessionLogScanner.ScanAsync(
                                _path, _sessionId, capturedLength, null, true,
                                (batch, token) =>
                                {
                                    token.ThrowIfCancellationRequested();
                                    builder.Apply(batch, userHistory: null);
                                    return ValueTask.CompletedTask;
                                }, cancellationToken, builder.OnBatchSpan, _capturedLength, _reliableUpperSequence + 1,
                                _logBoundProjectId, _logAssignmentState).ConfigureAwait(false);
            MergeAppend(builder.Entries, builder.Batches);
            return (scan.LastSequence, scan.Warning);
        }
        catch (SessionStoreException)
        {
            return null;
        }
    }

    private void MergeAppend(IReadOnlyList<SessionCatalogEntry> appended,
                             IReadOnlyDictionary<long, SessionCatalogBatch> appendedBatches, bool replace = false)
    {
        var byId = new Dictionary<string, SessionCatalogEntry>(StringComparer.Ordinal);
        foreach (var entry in _entries) byId.TryAdd(entry.Id, entry);
        foreach (var entry in appended)
        {
            if (replace) byId[entry.Id] = entry;
            else byId.TryAdd(entry.Id, entry);
        }

        _entries = byId.Values.OrderBy(entry => entry.DisplaySequence)
                          .ThenBy(entry => entry.DisplayRecordIndex)
                          .ThenBy(entry => entry.Sequence)
                          .ThenBy(entry => entry.RecordIndex)
                          .ToArray();
        var batches = new Dictionary<long, SessionCatalogBatch>(_batches);
        foreach (var batch in appendedBatches) batches[batch.Key] = batch.Value;
        _batches = batches;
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

    private sealed class CatalogBuilder(string sessionId)
    {
        private readonly List<SessionCatalogEntry> _entries = [];
        private readonly Dictionary<long, SessionCatalogBatch> _batches = [];
        private long _pendingOffset;
        private int  _pendingLength;
        private string _pendingDigest = string.Empty;

        internal IReadOnlyList<SessionCatalogEntry> Entries => _entries;
        internal IReadOnlyDictionary<long, SessionCatalogBatch> Batches => _batches;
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
                    _entries.Add(new SessionCatalogEntry(
                                    id, SessionHistoryKind.User, batch.Sequence, index, batch.Sequence, index,
                                    inputProjection.TurnId, inputProjection.RunId, null, null, null, true,
                                    batch.Sequence, index, historySeq, historyIdx, factSequence, factIndex,
                                    useHistoryDirectly, useHistoryWithImage, inputProjection.ImageId));
                    continue;
                }

                var item = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                           ?? throw new SessionStoreException($"Session '{sessionId}' has an empty history item.");
                _entries.Add(new SessionCatalogEntry(item.Id, item.Kind, batch.Sequence, index, batch.Sequence, index,
                                                     item.TurnId, item.RunId, item.InvocationId, item.CallId,
                                                     item.ToolName, false, batch.Sequence, index, null, null, null,
                                                     null, false, false, item.ImageInput?.Id));
            }
        }
    }
}
