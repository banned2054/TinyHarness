using Microsoft.Data.Sqlite;
using System.Text;
using System.Security.Cryptography;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using Query = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentQueryStore;

namespace TinyHarness.Core.Services.Persistence;

internal sealed partial class SessionHistoryCatalog
{
    private SessionContentDatabase? _contentDatabase;
    private string? _storeIdentity;
    private static long _nextSelection;
    private long _selection;
    private (long, int)? _contentFirst;
    private bool _partialContent;
    private Query.ImageLocations? _imageLocations;
    private Dictionary<Guid, List<(string Id, ImageObservationReference Image)>> _imageReferences = [];
    internal long ContentWindowImageReferencesVisited { get; private set; }
    internal Func<CancellationToken, Task>? TestBeforeWindowRead { get; set; }
    internal Func<SqliteConnection, IDisposable>? TestWindowMeasurement { get; set; }
    private Dictionary<string, RunHistorySummary> _contentRanges = new(StringComparer.Ordinal);

    internal int ContentRowsRead { get; private set; }
    internal bool IsContentCatalog => _contentDatabase is not null;
    internal int ContentBodiesMaterialized { get; private set; }
    internal long ContentBodyBytesMaterialized { get; private set; }

    internal async Task<IReadOnlyList<string>> FindCommittedContentIdsAsync(
        IReadOnlyCollection<string> ids, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using var tx = connection.BeginTransaction(deferred: true);
            CheckContentSnapshot(connection, tx);
            var found = new List<string>();
            foreach (var chunk in ids.Chunk(400))
            {
                token.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.Parameters.AddWithValue("$sid", _sessionId);
                command.Parameters.AddWithValue("$upper", _upperSequence);
                var names = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++)
                {
                    names[i] = "$id" + i;
                    command.Parameters.AddWithValue(names[i], chunk[i]);
                }
                command.CommandText = "SELECT display_entry_id FROM timeline_entry WHERE session_id=$sid " +
                                      "AND first_commit_position <= $upper AND display_entry_id IN (" +
                                      string.Join(',', names) + ")";
                using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false)) found.Add(reader.GetString(0));
            }
            tx.Commit();
            await VerifyContentIdentityAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return found;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>显式绑定隔离业务库。目录仅保存展示坐标和身份，正文随窗口读取。</para>
    ///     <para>Binds an isolated database explicitly. The catalog retains display positions and identities only, fetching bodies per window.</para>
    /// </summary>
    internal static async Task<SessionHistoryCatalog> OpenContentAsync(
        SessionContentDatabase database, string sessionId, CancellationToken token)
    {
        var catalog = new SessionHistoryCatalog(database.StoreDirectory, database.DatabasePath, sessionId)
        {
            _contentDatabase = database,
            _selection = Interlocked.Increment(ref _nextSelection)
        };
        await catalog.RefreshContentAsync(token).ConfigureAwait(false);
        return catalog;
    }

    private long CheckContentSnapshot(SqliteConnection connection, SqliteTransaction tx)
    {
        Query.EnsureSessionReadable(connection, tx, _sessionId);
        var identity = Query.ReadStoreIdentity(connection, tx);
        var upper = Query.ReadLastCommitPosition(connection, tx, _sessionId);
        if ((_storeIdentity is not null && _storeIdentity != identity) || upper < _upperSequence)
            throw new SessionStoreException("会话存储快照已失效。");
        _storeIdentity = identity;
        return upper;
    }

    private async Task VerifyContentIdentityAsync(CancellationToken token)
    {
        await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
        using var tx = connection.BeginTransaction(deferred: true);
        CheckContentSnapshot(connection, tx);
        token.ThrowIfCancellationRequested();
    }

    internal Task<string?> ReadContentReasoningAsync(string id, int maxBytes, CancellationToken token) =>
        ReadBoundContentAsync((connection, tx) =>
        {
            var result = Query.ReadReasoningBatch(connection, tx, _sessionId, [id], maxBytes);
            if (result.OversizedItems.Count > 0) throw new SessionStoreException("思考正文超过单页读取预算。");
            return result.Bodies[id];
        }, token);

    internal Task<string?> ReadContentTurnCopyAsync(
        string turn, string? run, (long Sequence, int RecordIndex) through,
        IReadOnlyList<SessionContentUnflushedReplySegment> pending, CancellationToken token) =>
        ReadBoundContentAsync((connection, tx) => Query.ReadTurnCopy(connection, tx, _sessionId, turn, run,
            through.Sequence, pending, token, throughEventIndex: through.RecordIndex), token);

    private Task<T> ReadBoundContentAsync<T>(Func<SqliteConnection, SqliteTransaction, T> read, CancellationToken token) =>
        Task.Run(async () =>
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                T result;
                await using (var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false))
                {
                    using var tx = connection.BeginTransaction(deferred: true);
                    CheckContentSnapshot(connection, tx);
                    result = read(connection, tx);
                    token.ThrowIfCancellationRequested();
                    tx.Commit();
                }
                if (TestPageGate is not null) await TestPageGate(token).ConfigureAwait(false);
                await VerifyContentIdentityAsync(token).ConfigureAwait(false);
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }, token);

    private Task RefreshContentAsync(CancellationToken token, bool force = false) => Task.Run(async () =>
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using var tx = connection.BeginTransaction(deferred: true);
            var upper = CheckContentSnapshot(connection, tx);
            if (!force && _version != 0 && upper == _upperSequence) return;
            if (TestGate is not null) await TestGate(token).ConfigureAwait(false);
            var limit = Math.Min(TestMaxCatalogEntries ?? int.MaxValue, SessionHistoryPagingLimits.MaxPageItems + 1);

            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT t.display_entry_id, t.entry_kind, t.first_commit_position, t.first_event_index,
                       t.turn_id, t.run_id, t.invocation_id, c.call_id, c.tool_name
                FROM timeline_entry t
                LEFT JOIN tool_call c ON c.session_id=t.session_id AND c.run_id=t.run_id AND c.invocation_id=t.invocation_id
                WHERE t.session_id=$sid AND t.first_commit_position <= $upper
                ORDER BY t.first_commit_position DESC, t.first_event_index DESC LIMIT $limit
                """;
            command.Parameters.AddWithValue("$limit", limit + 1);
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            using var reader = command.ExecuteReader();
            var entries = new List<SessionCatalogEntry>();
            string? Optional(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var id = reader.GetString(0);
                var seq = reader.GetInt64(2);
                var index = reader.GetInt32(3);
                entries.Add(new SessionCatalogEntry(id, id, reader.GetString(1), seq, index, seq, index,
                                                    reader.GetString(4), Optional(5), Optional(6), Optional(7), Optional(8),
                                                    false, seq, index, null, null, null, null, false, false, null));
            }
            reader.Close();
            entries.Reverse();
            var partial = entries.Count > limit;
            if (partial) entries.RemoveAt(0);
            (long, int)? first = null;
            if (partial)
            {
                command.CommandText = """
                    SELECT first_commit_position, first_event_index FROM timeline_entry
                    WHERE session_id=$sid ORDER BY first_commit_position, first_event_index LIMIT 1
                    """;
                using var head = command.ExecuteReader();
                if (head.Read()) first = (head.GetInt64(0), head.GetInt32(1));
            }
            token.ThrowIfCancellationRequested();
            var ranges = ReadContentRanges(connection, tx, _contentRanges.Keys, upper, token);
            var images = new Query.ImageLocations(_sessionId);
            var references = new Dictionary<Guid, List<(string Id, ImageObservationReference Image)>>();
            var metadata = ReadContentMetadata(connection, tx, upper, entries, images, references, token);
            _imageReferences = references;
            _imageLocations = images;
            _partialContent = partial;
            _contentFirst = first;
            _contentRanges = ranges;
            _metadata = metadata;
            _entries = entries;
            _upperSequence = _reliableUpperSequence = upper;
            Interlocked.Increment(ref _version);
        }
        finally
        {
            _gate.Release();
        }
    }, token);

    private SessionContentTimelineCursor ResolveContentCursor(
        SqliteConnection connection, SqliteTransaction tx, SessionContentWindowScope scope, HistoryWindowRequest request)
    {
        var (seq, index) = request.Anchor ?? throw new ArgumentException("缺少窗口锚点。", nameof(request));
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            SELECT display_entry_id, row_version, entry_kind FROM timeline_entry
            WHERE session_id=$sid AND first_commit_position=$seq AND first_event_index=$idx
            """;
        command.Parameters.AddWithValue("$sid", _sessionId);
        command.Parameters.AddWithValue("$seq", seq);
        command.Parameters.AddWithValue("$idx", index);
        using var reader = command.ExecuteReader();
        if (!reader.Read() || (scope.ProcessGroupOnly && reader.GetString(2) is not ("process" or "tool")))
            throw new SessionStoreException("窗口锚点已失效。");
        var epoch = SessionContentStoreEpoch.Read(connection, tx, _contentDatabase!.ExpectedStoreEpoch ?? 1);
        if (_contentDatabase.ExpectedStoreEpoch is { } expectedEpoch && epoch != expectedEpoch)
            throw new SessionStoreException("会话存储快照已失效。");
        return new SessionContentTimelineCursor(_storeIdentity!, _sessionId, _selection, epoch, _upperSequence,
                                                scope, new(seq, index), reader.GetString(0), reader.GetInt64(1));
    }

    private string ResolveContentTarget(SqliteConnection connection, SqliteTransaction tx, string? runId, string? key)
    {
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        var sql = "SELECT display_entry_id FROM timeline_entry WHERE session_id=$sid AND first_commit_position <= $upper";
        command.Parameters.AddWithValue("$sid", _sessionId);
        command.Parameters.AddWithValue("$upper", _upperSequence);
        if (runId is not null)
        {
            sql += " AND run_id=$run AND entry_kind IN ('process','tool')";
            command.Parameters.AddWithValue("$run", runId);
        }
        if (key is null)
            command.CommandText = sql + " ORDER BY first_commit_position DESC, first_event_index DESC LIMIT 1";
        else
        {
            command.CommandText = sql + " AND display_entry_id=$key";
            command.Parameters.AddWithValue("$key", key);
            if (command.ExecuteScalar() is string id) return id;
            if (!key.StartsWith(runId + ":", StringComparison.Ordinal)) throw new SessionStoreException("窗口定位记录已失效。");
            command.CommandText = sql + " AND invocation_id=$inv";
            command.Parameters.AddWithValue("$inv", key[(runId!.Length + 1)..]);
        }
        return command.ExecuteScalar() as string ?? throw new SessionStoreException("窗口定位记录已失效。");
    }

    private void CacheContentRanges(
        SqliteConnection connection, SqliteTransaction tx, IReadOnlyList<SessionContentTimelineEntry> rows,
        CancellationToken token)
    {
        var runs = rows.Where(row => row.RunId is not null && row.Kind is ("process" or "tool"))
                       .Select(row => row.RunId!).Distinct(StringComparer.Ordinal).ToArray();
        var missing = runs.Where(run => !_contentRanges.ContainsKey(run));
        RetainContentRanges(runs, ReadContentRanges(connection, tx, missing, _upperSequence, token));
    }

    private void RetainContentRanges(IEnumerable<string> requested, Dictionary<string, RunHistorySummary> ranges)
    {
        // 本次请求必须完整保留，其余位置才用于旧摘要。
        foreach (var run in requested)
            if (_contentRanges.TryGetValue(run, out var summary)) ranges[run] = summary;
        foreach (var pair in _contentRanges)
        {
            if (ranges.Count >= MaxCachedRunSummaries) break;
            ranges.TryAdd(pair.Key, pair.Value);
        }
        _contentRanges = ranges;
    }

    private Dictionary<string, RunHistorySummary> ReadContentRanges(
        SqliteConnection connection, SqliteTransaction tx, IEnumerable<string> runs, long upper, CancellationToken token)
    {
        var ranges = new Dictionary<string, RunHistorySummary>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            token.ThrowIfCancellationRequested();
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            const string filter = """
                FROM timeline_entry WHERE session_id=$sid AND run_id=$run AND first_commit_position <= $upper
                AND entry_kind IN ('process','tool')
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$run", run);
            command.Parameters.AddWithValue("$upper", upper);
            command.CommandText = "SELECT count(*) " + filter;
            var count = Convert.ToInt32(command.ExecuteScalar());
            (long, int) Edge(bool last)
            {
                command.CommandText = "SELECT first_commit_position, first_event_index " + filter +
                    (last ? " ORDER BY first_commit_position DESC, first_event_index DESC LIMIT 1"
                          : " ORDER BY first_commit_position, first_event_index LIMIT 1");
                using var reader = command.ExecuteReader();
                if (!reader.Read()) throw new SessionStoreException("过程组范围已失效。");
                return (reader.GetInt64(0), reader.GetInt32(1));
            }
            ranges.Add(run, count == 0 ? new RunHistorySummary(0, null, null)
                                       : new RunHistorySummary(count, Edge(false), Edge(true)));
        }
        return ranges;
    }

    private async Task EnsureContentRunRangesAsync(IReadOnlyCollection<string> runIds, CancellationToken token)
    {
        if (runIds.All(_contentRanges.ContainsKey)) return;
        if (TestSummaryGate is not null) await TestSummaryGate(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var missing = runIds.Where(run => !_contentRanges.ContainsKey(run)).Distinct(StringComparer.Ordinal).ToArray();
            if (missing.Length == 0) return;
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using var tx = connection.BeginTransaction(deferred: true);
            CheckContentSnapshot(connection, tx);
            RetainContentRanges(runIds, ReadContentRanges(connection, tx, missing, _upperSequence, token));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>按窗口行版本在同一快照内读取工具参数、输出与补丁，共用正文预算。</para>
    ///     <para>Reads tool arguments, output and patches for a window row version in one snapshot under a shared body budget.</para>
    /// </summary>
    internal Task<SessionHistoryItem> ReadContentToolDetailsAsync(SessionHistoryItem item, int maxBytes, CancellationToken token) =>
        ReadBoundContentAsync((connection, tx) =>
        {
            if (maxBytes is < 1 or > SessionHistoryPagingLimits.MaxPageBytes)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (item.SessionId != _sessionId || item.Kind != SessionHistoryKind.Tool ||
                item.ContentRow is not { } row || item.RunId is null || item.InvocationId is null)
                throw new SessionStoreException("无效的工具展示记录。");

            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT c.arguments_content_id, c.stdout_content_id, c.stderr_content_id,
                       p.file_index, p.target_path, p.operation, p.patch_state, p.diff_content_id
                FROM timeline_entry t JOIN tool_call c USING(session_id, run_id, invocation_id, display_entry_id)
                LEFT JOIN tool_patch_file p USING(session_id, run_id, invocation_id)
                WHERE t.session_id=$sid AND t.display_entry_id=$id AND t.row_version=$version
                      AND t.run_id=$run AND t.invocation_id=$inv
                ORDER BY p.file_index
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$id", item.Id);
            command.Parameters.AddWithValue("$version", row.RowVersion);
            command.Parameters.AddWithValue("$run", item.RunId);
            command.Parameters.AddWithValue("$inv", item.InvocationId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new SessionStoreException("工具详情已失效。");

            var remaining = maxBytes;
            var owner = SessionContentBlobStore.FormatToolInvocationOwner(item.RunId, item.InvocationId);
            using var size = connection.CreateCommand();
            size.Transaction = tx;
            size.CommandText = "SELECT octet_length(body_text) FROM content_blob WHERE session_id=$sid AND content_id=$cid";
            size.Parameters.AddWithValue("$sid", _sessionId);
            var contentId = size.Parameters.Add("$cid", SqliteType.Text);
            string? Body(int column, SessionContentSourceScope scope, string expectedOwner)
            {
                token.ThrowIfCancellationRequested();
                if (reader.IsDBNull(column)) return null;
                var id = reader.GetString(column);
                contentId.Value = id;
                if (size.ExecuteScalar() is not long length || length > remaining)
                    throw new SessionStoreException("工具详情正文缺失或超过读取预算。");
                var blob = SessionContentBlobStore.Read(connection, tx, _sessionId, new SessionContentBlobRef(_sessionId, id));
                if (blob is null || blob.Scope != scope || blob.SourceOwnerId != expectedOwner)
                    throw new SessionStoreException("工具详情正文归属校验失败。");
                remaining -= blob.ByteLength;
                return blob.BodyText;
            }

            var arguments = Body(0, SessionContentSourceScope.ToolArguments, owner);
            var stdout = Body(1, SessionContentSourceScope.ToolStdout, owner);
            var stderr = Body(2, SessionContentSourceScope.ToolStderr, owner);
            List<PatchChange>? patches = null;
            do
            {
                if (reader.IsDBNull(3)) break;
                var diff = Body(7, SessionContentSourceScope.ToolPatchDiff, $"{owner}:file:{reader.GetInt32(3)}");
                (patches ??= []).Add(new PatchChange(reader.GetString(4), reader.GetString(5), diff ?? string.Empty,
                                                     reader.GetString(6)));
            } while (reader.Read());
            return item with { ArgumentsJson = arguments, Stdout = stdout, Stderr = stderr, PatchChanges = patches };
        }, token);

    internal async Task<string?> ReadContentToolArgumentsAsync(string displayId, int maxBytes, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using (var tx = connection.BeginTransaction(deferred: true))
            {
                CheckContentSnapshot(connection, tx);
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    SELECT b.byte_length, CASE WHEN b.byte_length <= $max THEN b.body_text ELSE NULL END,
                           b.source_scope, b.source_owner_id, b.sha256, c.run_id, c.invocation_id
                    FROM timeline_entry t JOIN tool_call c ON c.session_id=t.session_id AND c.run_id=t.run_id
                         AND c.invocation_id=t.invocation_id
                    LEFT JOIN content_blob b ON b.session_id=c.session_id AND b.content_id=c.arguments_content_id
                    WHERE t.session_id=$sid AND t.display_entry_id=$id
                    """;
                command.Parameters.AddWithValue("$sid", _sessionId);
                command.Parameters.AddWithValue("$id", displayId);
                command.Parameters.AddWithValue("$max", maxBytes);
                using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false)) throw new SessionStoreException("工具详情已失效。");
                if (!reader.IsDBNull(0) && reader.GetInt64(0) > maxBytes)
                    throw new SessionStoreException("工具参数超过单页读取预算。");
                var result = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (result is not null)
                {
                    var data = Encoding.UTF8.GetBytes(result);
                    var owner = SessionContentBlobStore.FormatToolInvocationOwner(reader.GetString(5), reader.GetString(6));
                    if (reader.GetString(2) != "tool_arguments" || reader.GetString(3) != owner ||
                        reader.GetInt64(0) != data.Length ||
                        !string.Equals(reader.GetString(4), Convert.ToHexStringLower(SHA256.HashData(data)), StringComparison.Ordinal))
                        throw new SessionStoreException("工具参数身份或完整性校验失败。");
                }
                await reader.DisposeAsync().ConfigureAwait(false);
                tx.Commit();
                if (TestPageGate is not null) await TestPageGate(token).ConfigureAwait(false);
                await VerifyContentIdentityAsync(token).ConfigureAwait(false);
                return result;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<byte[]> ReadContentImageAsync(UserImageAttachment image, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using (var tx = connection.BeginTransaction(deferred: true))
            {
                CheckContentSnapshot(connection, tx);
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                command.CommandText = """
                    SELECT mime_type, byte_length, sha256 FROM session_attachment
                    WHERE session_id=$sid AND attachment_id=$aid AND state='active'
                    """;
                command.Parameters.AddWithValue("$sid", _sessionId);
                command.Parameters.AddWithValue("$aid", image.Id.ToString("N"));
                using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false) ||
                    reader.GetString(0) != image.MimeType || reader.GetInt32(1) != image.ByteLength ||
                    !string.Equals(reader.GetString(2), image.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new SessionStoreException("图片附件身份或元数据已失效。");
            }
            var result = await new SessionContentAttachmentStore(_contentDatabase).ReadVerifiedAsync(
                _sessionId, image.Id.ToString("N"), token).ConfigureAwait(false);
            await VerifyContentIdentityAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>在同一快照内分块校验并输出展示正文或工具参数。</para>
    ///     <para>Verifies and streams display text or tool arguments in chunks from one snapshot.</para>
    /// </summary>
    internal async IAsyncEnumerable<string> StreamDisplayTextAsync(
        SessionHistoryItem item, bool arguments, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
        using var tx = connection.BeginTransaction(deferred: true);
        CheckContentSnapshot(connection, tx);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        var content = arguments ? "c.arguments_content_id" : "t.primary_content_id";
        command.CommandText = $"""
            SELECT b.content_id, b.byte_length, b.sha256, b.source_scope, b.source_owner_id
            FROM timeline_entry t
            LEFT JOIN tool_call c ON c.session_id=t.session_id AND c.run_id=t.run_id AND c.invocation_id=t.invocation_id
            JOIN content_blob b ON b.session_id=t.session_id AND b.content_id={content}
            WHERE t.session_id=$sid AND t.display_entry_id=$id AND t.row_version=$version
                  AND octet_length(b.body_text)=b.byte_length
            """;
        command.Parameters.AddWithValue("$sid", _sessionId);
        command.Parameters.AddWithValue("$id", item.Id);
        command.Parameters.AddWithValue("$version", item.ContentRow!.RowVersion);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
            throw new SessionStoreException("展示记录已失效。");
        var id = reader.GetString(0);
        var length = reader.GetInt64(1);
        var expected = reader.GetString(2);
        if (arguments)
        {
            var owner = SessionContentBlobStore.FormatToolInvocationOwner(item.RunId!, item.InvocationId!);
            if (reader.GetString(3) != "tool_arguments" || reader.GetString(4) != owner)
                throw new SessionStoreException("工具参数身份校验失败。");
        }
        else Query.EnsureDisplayBodyScopeOrThrow(reader.GetString(3), item.Id);
        reader.Close();

        // 先验证完整性再输出，避免损坏参数部分写入终端。两次读取共享同一只读事务。
        command.CommandText = """
            SELECT substr(CAST(body_text AS BLOB), $offset, $size)
            FROM content_blob WHERE session_id=$sid AND content_id=$content
            """;
        command.Parameters.AddWithValue("$content", id);
        command.Parameters.AddWithValue("$size", Query.BodySliceChunkBytes);
        var offset = command.Parameters.AddWithValue("$offset", 1L);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var decoder = new UTF8Encoding(false, true).GetDecoder();
        var buffer = new char[Query.BodySliceChunkBytes + 2];
        for (var pass = 0; pass < 2; pass++)
        {
            long position = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                offset.Value = position + 1;
                if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not byte[] bytes ||
                    bytes.Length != Math.Min(Query.BodySliceChunkBytes, length - position))
                    throw new SessionStoreException("展示正文长度校验失败。");
                position += bytes.Length;
                if (pass == 0) hash.AppendData(bytes);
                else
                {
                    var count = decoder.GetChars(bytes, buffer, position == length);
                    yield return new string(buffer, 0, count);
                }
            } while (position < length);

            if (pass == 0 && Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                throw new SessionStoreException("展示正文完整性校验失败。");
        }
    }

    internal Task<HistoryWindow> ReadSequentialWindowAsync(
        string? firstKey, (long, int)? after, CancellationToken token) =>
        ReadContentWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Later, after,
            SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes), null, firstKey, token,
            sequential: true);

    private Task<HistoryWindow> ReadContentWindowAsync(
        HistoryWindowRequest request, string? runId, string? stableKey, CancellationToken token,
        bool sequential = false) => Task.Run(async () =>
    {
        if (request.MaxItems is < 1 or > SessionHistoryPagingLimits.MaxPageItems)
            throw new ArgumentOutOfRangeException(nameof(request));
        if (request.MaxBytes is < 1 or > SessionHistoryPagingLimits.MaxPageBytes)
            throw new ArgumentOutOfRangeException(nameof(request));
        if (!sequential && (request.Direction == HistoryWindowDirection.Tail
                ? request.Anchor is not null
                : request.Anchor is not { Sequence: >= 1, RecordIndex: >= 0 }))
            throw new ArgumentException("Only earlier/later windows take a valid anchor.", nameof(request));
        if (TestBeforeWindowRead is not null) await TestBeforeWindowRead(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            Query.BodyMaterialized.Value = bytesRead =>
            {
                ContentBodiesMaterialized++;
                ContentBodyBytesMaterialized += bytesRead;
            };
            await using var connection = await _contentDatabase!.OpenVerifiedV3ConnectionAsync(token).ConfigureAwait(false);
            using var tx = connection.BeginTransaction(deferred: true);
            var current = CheckContentSnapshot(connection, tx);
            using var measurement = TestWindowMeasurement?.Invoke(connection);
            var scope = runId is null ? SessionContentWindowScope.Main
                                      : SessionContentWindowScope.ForRun(runId) with { ProcessGroupOnly = true };
            scope = scope with { Images = _imageLocations, ImageReadCancellation = token };
            var count = request.MaxItems;
            var bytes = request.MaxBytes;
            SessionContentTimelineWindowResult page;
            if (stableKey is not null || (request.Direction == HistoryWindowDirection.Tail && current != _upperSequence))
            {
                var target = ResolveContentTarget(connection, tx, runId, stableKey);
                var before = sequential ? 0 : stableKey is null ? count - 1 : count / 2;
                page = Query.ReadAroundKey(connection, tx, _sessionId, scope, target, before,
                                           count - before - 1, bytes, _upperSequence, _selection, _selection);
            }
            else if (request.Direction == HistoryWindowDirection.Tail)
            {
                page = Query.SelectTail(connection, tx, _sessionId, scope, count, bytes, _selection, _selection);
            }
            else
            {
                var cursor = ResolveContentCursor(connection, tx, scope, request);
                page = request.Direction == HistoryWindowDirection.Earlier
                    ? Query.ReadEarlier(connection, tx, cursor, count, bytes, _selection)
                    : Query.ReadLater(connection, tx, cursor, count, bytes, _selection);
            }

            if (!sequential && _partialContent) CacheContentRanges(connection, tx, page.Items, token);
            var pageRevisions = sequential ? [] : ReadContentRunRevisions(connection, tx, _upperSequence,
                                                       page.Items.Select(item => item.RunId), token);
            var imageInputs = new Dictionary<string, (UserImageInput Input, long Bytes)>(StringComparer.Ordinal);
            var used = page.Items.Sum(row => (long)Encoding.UTF8.GetByteCount(row.BodyText ?? string.Empty));
            foreach (var row in page.Items.Where(row => !row.IsBodyOmittedDueToBudget && row.Kind == SessionHistoryKind.User))
            {
                token.ThrowIfCancellationRequested();
                if (row.ImageInputId is not { } inputId) continue;
                var location = _imageLocations!.Get(inputId);
                if (location.Bytes > bytes - used)
                    throw new SessionStoreException("图片元数据缺失或与窗口选行预算不一致。");
                var metadataBytes = location.Bytes;
                used += metadataBytes;
                var (fact, attachments) = SessionContentResumeReader.LoadVerifiedImageInput(connection, tx, _sessionId,
                                                                                          inputId, location);
                ContentImageInputsValidated++;
                ContentImageAttachmentRowsValidated += attachments.Count;
                ContentImageMetadataUtf8Bytes += metadataBytes;
                imageInputs[row.DisplayEntryId] = (fact.Input, metadataBytes);
            }
            foreach (var (input, _) in imageInputs.Values)
            {
                if (!_imageReferences.TryGetValue(input.Id, out var references)) continue;
                foreach (var (_, image) in references)
                {
                    token.ThrowIfCancellationRequested();
                    ContentWindowImageReferencesVisited++;
                    if (!input.Attachments.Any(attachment => attachment.Id == image.ImageId &&
                        attachment.Number == image.Number && attachment.Sha256 == image.Sha256))
                        throw new SessionStoreException("图片观察引用与图片输入不一致。");
                }
            }
            tx.Commit();
            measurement?.Dispose();
            tx.Dispose();
            await connection.DisposeAsync().ConfigureAwait(false);
            if (TestPageGate is not null) await TestPageGate(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 重新按路径打开连接，避免原文件句柄掩盖数据库替换。
            await VerifyContentIdentityAsync(token).ConfigureAwait(false);
            if (!sequential)
            {
                var knownRuns = _metadata.RunRevisions.Select(run => run.RunId).ToHashSet(StringComparer.Ordinal);
                _metadata = _metadata with
                {
                    RunRevisions = _metadata.RunRevisions.Concat(pageRevisions.Where(run => knownRuns.Add(run.RunId))).ToArray()
                };
            }
            ContentRowsRead += page.Items.Count;
            var items = new List<SessionHistoryItem>();
            var positions = new List<(long, int)>();
            var overflow = new List<HistoryWindowOverflow>();
            foreach (var row in page.Items)
            {
                token.ThrowIfCancellationRequested();
                if (runId is not null && row.Kind is not (SessionHistoryKind.Process or SessionHistoryKind.Tool)) continue;
                var (seq, index) = row.FirstPosition;
                if (row.IsBodyOmittedDueToBudget && !sequential)
                {
                    var size = page.OversizedItems.First(o => o.DisplayEntryId == row.DisplayEntryId).ActualUtf8Bytes;
                    overflow.Add(new HistoryWindowOverflow(row.DisplayEntryId, seq, index, size));
                    continue;
                }
                imageInputs.TryGetValue(row.DisplayEntryId, out var imageInput);
                items.Add(new SessionHistoryItem
                {
                    Id = row.DisplayEntryId, Sequence = seq, SessionId = _sessionId, TurnId = row.TurnId,
                    RunId = row.RunId, Kind = row.Kind, InvocationId = row.InvocationId, CallId = row.CallId,
                    ToolName = row.ToolName, McpServerId = row.McpServerId, McpOriginalToolName = row.McpOriginalToolName,
                    Text = row.Kind == SessionHistoryKind.Tool && row.ToolOutcome is
                        (SessionContentToolOutcome.Pending or SessionContentToolOutcome.KnownNotStarted) ? null : row.BodyText,
                    Summary = row.PreparationSummary ?? (row.Kind == SessionHistoryKind.Tool ? row.Summary : null),
                    Capability = row.Capability, Approval = row.Approval, NotStartedReason = row.NotStartedReason,
                    TargetPaths = row.TargetPaths, ExecutionPolicy = row.ExecutionPolicy,
                    ExitCode = row.ExitCode, TimedOut = row.TimedOut, OutputTruncated = row.OutputTruncated,
                    OutputIncomplete = row.OutputIncomplete, OutputWarning = row.OutputWarning,
                    PreparationError = row.PreparationError,
                    ImageInput = imageInput.Input, ImageMetadataBytes = imageInput.Bytes,
                    State = row.InvocationId is null ? null : row.ToolOutcome.ToString(),
                    ContentRow = row, Succeeded = row.BusinessSucceeded
                });
                positions.Add((seq, index));
            }
            token.ThrowIfCancellationRequested();
            return new HistoryWindow(items, positions, page.HasEarlier, page.HasLater, page.SnapshotUpperCommitPosition,
                                     used, null, overflow);
        }
        finally
        {
            Query.BodyMaterialized.Value = null;
            _gate.Release();
        }
    }, token);
}
