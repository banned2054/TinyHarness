using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         隔离 SQLite v3 查询后端：直接以真实 SQL 与首批索引实现会话列表/首屏元数据、尾窗、双向/围绕键游标、
///         长 Run 独立窗口与分段定位、批量正文与代理对安全切片、整轮复制与严格续聊快照读取。
///     </para>
///     <para>
///         Isolated SQLite v3 query backend executing real SQL against the initial indexes for session list and
///         first-screen metadata, tail reads, bidirectional/around-key cursors, independent long-run windows and
///         segments, batch body reads with surrogate-safe slicing, turn copy, and strict resume snapshots.
///     </para>
/// </summary>
internal static class SessionContentQueryStore
{
    internal const int MaxTurnCopyBytes = 8 * 1024 * 1024;
    internal const int BodySliceChunkBytes = 65_536;

    private const string SessionListColumns = """
        SELECT s.session_id, s.workspace_root, s.initial_model_id, s.title, s.title_pending_generation,
               s.last_commit_position, s.complete_protocol_boundary, s.acknowledged_through_commit_position,
               s.active_run_id, s.created_utc, s.updated_utc, s.last_activity_utc
        FROM session s
        """ + "\n";

    internal static readonly string ListSessionsFirstPageSql =
        SessionListColumns + """
        WHERE s.last_activity_utc <= $upperActivity
          AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
        ORDER BY s.last_activity_utc DESC, s.session_id ASC
        LIMIT $limit;
        """;

    internal static readonly string ListSessionsSameActivityKeysetSql =
        SessionListColumns + "\n" + """
        WHERE s.last_activity_utc = $afterActivity
          AND s.session_id > $afterSessionId
          AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
        ORDER BY s.last_activity_utc DESC, s.session_id ASC
        LIMIT $limit;
        """;

    internal static readonly string ListSessionsOlderActivitySql =
        SessionListColumns + "\n" + """
        WHERE s.last_activity_utc < $afterActivity
          AND s.last_activity_utc <= $upperActivity
          AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
        ORDER BY s.last_activity_utc DESC, s.session_id ASC
        LIMIT $limit;
        """;

    internal const string DescribeRunSegmentsSql = """
        SELECT first_commit_position, first_event_index
        FROM timeline_entry
        WHERE session_id = $sid AND run_id = $rid
        ORDER BY first_commit_position ASC, first_event_index ASC
        LIMIT $limit;
        """;

    internal const string DescribeRunSegmentsSameCommitAfterSql = """
        SELECT first_commit_position, first_event_index
        FROM timeline_entry
        WHERE session_id = $sid AND run_id = $rid
          AND first_commit_position = $afterPos AND first_event_index > $afterEventIndex
        ORDER BY first_commit_position ASC, first_event_index ASC
        LIMIT $limit;
        """;

    internal const string DescribeRunSegmentsLaterCommitSql = """
        SELECT first_commit_position, first_event_index
        FROM timeline_entry
        WHERE session_id = $sid AND run_id = $rid AND first_commit_position > $afterPos
        ORDER BY first_commit_position ASC, first_event_index ASC
        LIMIT $limit;
        """;

    internal const string ReadSegmentEarlierCommitProbeSql = """
        SELECT 1 FROM timeline_entry
        WHERE session_id = $sid AND run_id = $rid AND first_commit_position <= $upper AND first_commit_position < $startPos
        LIMIT 1;
        """;

    internal const string ReadSegmentSameCommitEarlierProbeSql = """
        SELECT 1 FROM timeline_entry
        WHERE session_id = $sid AND run_id = $rid AND first_commit_position = $startPos
          AND first_commit_position <= $upper AND first_event_index < $startEventIndex
        LIMIT 1;
        """;

    internal const string ReadEntryMetadataByIdSql = """
        SELECT display_entry_id, first_commit_position, first_event_index,
               last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
        FROM timeline_entry
        WHERE session_id = $sid AND display_entry_id = $did;
        """;

    internal const string StrictResumeMessagesSql = """
        SELECT message_id, protocol_index, run_id, role, tool_call_id, tool_name, image_input_id
        FROM protocol_message
        WHERE session_id = $sid AND protocol_index < $boundary
        ORDER BY protocol_index ASC;
        """;

    internal const string StrictResumeUnsettledUnknownSql = """
        SELECT invocation_id
        FROM tool_call
        WHERE session_id = $sid AND side_effects = 1 AND outcome = 'UnknownResult'
          AND last_outcome_commit_position > $ackPos
        ORDER BY last_outcome_commit_position ASC;
        """;

    internal const string StrictResumePartsSql = """
        SELECT p.message_id, p.part_index, p.part_kind, b.body_text, p.protocol_item_id,
               p.phase, p.opaque_sha256, p.run_id, p.invocation_id, p.tool_call_id, p.tool_name,
               p.content_id, b.byte_length, b.sha256, b.source_scope
        FROM protocol_message_part p
        JOIN protocol_message m ON m.session_id = p.session_id AND m.message_id = p.message_id
        LEFT JOIN content_blob b ON b.session_id = p.session_id AND b.content_id = p.content_id
        WHERE p.session_id = $sid AND m.protocol_index < $boundary
        ORDER BY m.protocol_index ASC, p.part_index ASC;
        """;

    internal const string ReadTurnCopyForRunSql = """
        SELECT t.display_entry_id, t.first_commit_position, t.first_event_index, t.entry_kind, b.body_text, b.byte_length, b.source_scope
        FROM timeline_entry t
        LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.primary_content_id
        WHERE t.session_id = $sid AND t.turn_id = $tid AND t.run_id = $rid
          AND t.entry_kind IN ('process', 'final')
          AND t.first_commit_position <= $upper
        ORDER BY t.first_commit_position ASC, t.first_event_index ASC;
        """;

    internal const string ReadTurnCopyForTurnSql = """
        SELECT t.display_entry_id, t.first_commit_position, t.first_event_index, t.entry_kind, b.body_text, b.byte_length, b.source_scope
        FROM timeline_entry t
        LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.primary_content_id
        WHERE t.session_id = $sid AND t.turn_id = $tid
          AND t.entry_kind IN ('process', 'final')
          AND t.first_commit_position <= $upper
        ORDER BY t.first_commit_position ASC, t.first_event_index ASC;
        """;

    internal static string BuildReadBodyByteLengthSql(bool reasoning = false)
    {
        var joinCol = reasoning ? "t.reasoning_content_id" : "t.primary_content_id";
        return $"""
            SELECT b.byte_length, b.source_scope
            FROM timeline_entry t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = {joinCol}
            WHERE t.session_id = $sid AND t.display_entry_id = $did;
            """;
    }

    // 对 BLOB 做 SQLite substr 分块切片，只取回小块字节，绕开 GetStream/GetTextReader 的整段缓存回退。
    internal static string BuildReadBodyChunkSql(bool reasoning = false)
    {
        var joinCol = reasoning ? "t.reasoning_content_id" : "t.primary_content_id";
        return $"""
            SELECT substr(CAST(b.body_text AS BLOB), $byteOffset, $chunkBytes)
            FROM timeline_entry t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = {joinCol}
            WHERE t.session_id = $sid AND t.display_entry_id = $did;
            """;
    }

    internal static string BuildReadBodiesBatchSql(int idCount, bool reasoning = false)
    {
        if (idCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(idCount), "Batch body read requires at least one ID.");
        var joinCol = reasoning ? "t.reasoning_content_id" : "t.primary_content_id";
        var paramNames = new string[idCount];
        for (var i = 0; i < idCount; i++)
            paramNames[i] = $"$id{i}";
        return $"""
            SELECT t.display_entry_id,
                   b.byte_length,
                   CASE WHEN b.byte_length <= $maxBytes THEN b.body_text ELSE NULL END,
                   b.sha256,
                   b.source_scope
            FROM timeline_entry t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = {joinCol}
            WHERE t.session_id = $sid AND t.display_entry_id IN ({string.Join(", ", paramNames)});
            """;
    }

    internal static string BuildReadEntryByIdSql(bool includeBodyText = true)
    {
        return TimelineWindowSelectFrom(includeBodyText) + "\n" +
               "WHERE t.session_id = $sid AND t.display_entry_id = $did;";
    }

    private static string TimelineWindowSelectFrom(bool includeBodyText)
    {
        var bodyExpr = includeBodyText ? "b.body_text" : "NULL";
        return $"""
            SELECT t.display_entry_id, t.first_commit_position, t.first_event_index,
                   t.last_settled_commit_position, t.row_version, t.turn_id, t.run_id,
                   t.invocation_id, t.entry_kind, t.summary_text, {bodyExpr}, b.byte_length,
                   tc.outcome, CASE WHEN t.reasoning_content_id IS NULL THEN 0 ELSE 1 END, b.source_scope
            FROM timeline_entry t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.primary_content_id
            LEFT JOIN tool_call tc ON tc.session_id = t.session_id AND tc.run_id = t.run_id AND tc.invocation_id = t.invocation_id
            """;
    }

    internal static string BuildTimelineWindowSql(
        SessionContentWindowScope scope, bool descending, bool includeBodyText = true)
    {
        var sb = new StringBuilder(TimelineWindowSelectFrom(includeBodyText));
        sb.AppendLine();
        sb.Append("WHERE t.session_id = $sid AND t.first_commit_position <= $upper");
        if (scope.IsRunInternal)
            sb.Append(" AND t.run_id = $rid");
        AppendWindowOrderAndLimit(sb, descending);
        return sb.ToString();
    }

    internal static string BuildTimelineEqualKeyWindowSql(
        SessionContentWindowScope scope, string cmpEventOp, bool descending, bool includeBodyText = true)
    {
        ValidateCmpOp(cmpEventOp);
        var sb = new StringBuilder(TimelineWindowSelectFrom(includeBodyText));
        sb.AppendLine();
        sb.Append("WHERE t.session_id = $sid AND t.first_commit_position = $bpos");
        sb.Append(" AND t.first_commit_position <= $upper AND t.first_event_index ").Append(cmpEventOp).Append(" $bidx");
        if (scope.IsRunInternal)
            sb.Append(" AND t.run_id = $rid");
        AppendWindowOrderAndLimit(sb, descending);
        return sb.ToString();
    }

    internal static string BuildTimelineCrossCommitWindowSql(
        SessionContentWindowScope scope, string cmpCommitOp, bool descending, bool includeBodyText = true)
    {
        ValidateCmpOp(cmpCommitOp);
        var sb = new StringBuilder(TimelineWindowSelectFrom(includeBodyText));
        sb.AppendLine();
        sb.Append("WHERE t.session_id = $sid AND t.first_commit_position <= $upper AND t.first_commit_position ").Append(cmpCommitOp).Append(" $bpos");
        if (scope.IsRunInternal)
            sb.Append(" AND t.run_id = $rid");
        AppendWindowOrderAndLimit(sb, descending);
        return sb.ToString();
    }

    internal static string BuildReadSegmentStartSql(bool equalCommit)
    {
        var sb = new StringBuilder(TimelineWindowSelectFrom(includeBodyText: true));
        sb.AppendLine();
        sb.Append("WHERE t.session_id = $sid AND t.run_id = $rid AND t.first_commit_position <= $upper");
        sb.Append(equalCommit
                      ? " AND t.first_commit_position = $startPos AND t.first_event_index >= $startEventIndex"
                      : " AND t.first_commit_position > $startPos");
        sb.Append(" ORDER BY t.first_commit_position ASC, t.first_event_index ASC LIMIT $limit;");
        return sb.ToString();
    }

    private static void AppendWindowOrderAndLimit(StringBuilder sb, bool descending)
    {
        var dir = descending ? "DESC" : "ASC";
        sb.Append(CultureInfo.InvariantCulture,
                  $" ORDER BY t.first_commit_position {dir}, t.first_event_index {dir} LIMIT $limit;");
    }

    private static void ValidateCmpOp(string cmpOp)
    {
        if (cmpOp is not ("<" or ">"))
            throw new ArgumentException("Keyset comparison operator must be '<' or '>'.", nameof(cmpOp));
    }

    /// <summary>
    ///     <para>
    ///         按 <c>(last_activity_utc DESC, session_id ASC)</c> 稳定键集分页读取有界会话元数据列表（最多 <paramref name="limit" /> 条，禁 OFFSET）。
    ///         首页以首条元数据的活跃度锁定快照上界，后续页通过 <see cref="SessionContentSessionListCursor.UpperLastActivityUtc" /> 固定上界。
    ///     </para>
    ///     <para>
    ///         Reads a bounded session metadata page (at most <paramref name="limit" /> rows, no OFFSET) by the stable keyset
    ///         <c>(last_activity_utc DESC, session_id ASC)</c>. The first page pins its snapshot activity upper bound so later pages stay stable.
    ///     </para>
    /// </summary>
    internal static SessionContentSessionListPage ListSessions(
        SqliteConnection connection, SqliteTransaction? tx = null, int limit = 50, SessionContentSessionListCursor? cursor = null)
    {
        if (limit <= 0 || limit > 10_000)
            throw new ArgumentOutOfRangeException(nameof(limit), "Session list page size must be within 1..10,000.");
        if (cursor is not null && cursor.LastActivityUtc > cursor.UpperLastActivityUtc)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   "Session list cursor activity exceeds its snapshot upper bound.");
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;

        var fetchLimit = limit + 1L;
        var items = new List<SessionContentSessionListItem>();

        if (cursor is null)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = readTx;
            cmd.CommandText = ListSessionsFirstPageSql;
            cmd.Parameters.AddWithValue("$upperActivity", long.MaxValue);
            cmd.Parameters.AddWithValue("$limit", fetchLimit);
            AppendSessionListItems(cmd, items);
        }
        else
        {
            // 拆分同时间戳并列组游标续页与更早时间戳两段纯索引范围查询，消除 OR 残余过滤与并列组从头扫描。
            using (var eqCmd = connection.CreateCommand())
            {
                eqCmd.Transaction = readTx;
                eqCmd.CommandText = ListSessionsSameActivityKeysetSql;
                eqCmd.Parameters.AddWithValue("$afterActivity", cursor.LastActivityUtc);
                eqCmd.Parameters.AddWithValue("$afterSessionId", cursor.SessionId);
                eqCmd.Parameters.AddWithValue("$limit", fetchLimit);
                AppendSessionListItems(eqCmd, items);
            }

            if (items.Count < fetchLimit)
            {
                using var olderCmd = connection.CreateCommand();
                olderCmd.Transaction = readTx;
                olderCmd.CommandText = ListSessionsOlderActivitySql;
                olderCmd.Parameters.AddWithValue("$afterActivity", cursor.LastActivityUtc);
                olderCmd.Parameters.AddWithValue("$upperActivity", cursor.UpperLastActivityUtc);
                olderCmd.Parameters.AddWithValue("$limit", fetchLimit - items.Count);
                AppendSessionListItems(olderCmd, items);
            }
        }

        var hasMore = items.Count > limit;
        if (hasMore) items.RemoveRange(limit, items.Count - limit);
        var snapshotUpper = cursor?.UpperLastActivityUtc ?? (items.Count > 0 ? items[0].LastActivityUtc : 0L);
        var last = items.Count > 0 ? items[^1] : null;
        var nextCursor = hasMore && last is not null
            ? new SessionContentSessionListCursor(last.LastActivityUtc, last.SessionId, snapshotUpper)
            : null;
        return new SessionContentSessionListPage(items, hasMore, nextCursor);
    }

    private static void AppendSessionListItems(SqliteCommand cmd, List<SessionContentSessionListItem> items)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            items.Add(new SessionContentSessionListItem(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt32(4) == 1,
                reader.GetInt64(5),
                reader.GetInt32(6),
                reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetInt64(11)));
        }
    }

    private sealed class WindowBudgetAccumulator(int maxItems, int maxBodyBytes)
    {
        public List<SessionContentTimelineEntry> Selected { get; } = new(Math.Min(maxItems, 64));
        public List<SessionContentOversizedBodyItem> Oversized { get; } = [];
        public long UsedBytes { get; private set; }
        public bool HasMore { get; private set; }
        public int RemainingItemSlots => Math.Max(0, maxItems - Selected.Count);

        public void Consume(SqliteCommand cmd)
        {
            if (HasMore || RemainingItemSlots == 0)
            {
                HasMore = true;
                return;
            }

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // 先读整数 byte_length 决定预算取舍，未通过预算或超出条数的行绝不调用 GetString(body)。
                if (Selected.Count >= maxItems)
                {
                    HasMore = true;
                    return;
                }

                EnsureDisplayBodyScopeOrThrow(reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetString(0));
                long? byteLength = reader.IsDBNull(11) ? null : reader.GetInt64(11);
                if (byteLength is { } len && len > maxBodyBytes)
                {
                    var omittedEntry = CreateWindowEntry(reader, null, omitted: true);
                    Oversized.Add(new SessionContentOversizedBodyItem(omittedEntry.DisplayEntryId, (int)len, maxBodyBytes));
                    Selected.Add(omittedEntry);
                    continue;
                }

                var itemBytes = byteLength ?? 0L;
                if (Selected.Count > 0 && UsedBytes + itemBytes > maxBodyBytes)
                {
                    HasMore = true;
                    return;
                }

                var body = reader.IsDBNull(10) ? null : reader.GetString(10);
                UsedBytes += itemBytes;
                Selected.Add(CreateWindowEntry(reader, body, omitted: false));
            }
        }

        public (List<SessionContentTimelineEntry> Items, List<SessionContentOversizedBodyItem> Oversized, bool HasMore) Finish(
            bool sqlOrderDescending)
        {
            if (sqlOrderDescending)
            {
                Selected.Reverse();
                Oversized.Reverse();
            }
            return (Selected, Oversized, HasMore);
        }
    }

    private static SqliteCommand CreateBaseWindowCommand(
        SqliteConnection connection, SqliteTransaction? tx, string sql,
        string sessionId, long upperCommitPos, SessionContentWindowScope scope, long limit)
    {
        var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$upper", upperCommitPos);
        if (scope.IsRunInternal) cmd.Parameters.AddWithValue("$rid", scope.RunId!);
        cmd.Parameters.AddWithValue("$limit", limit);
        return cmd;
    }

    private static SessionContentTimelineEntry CreateWindowEntry(SqliteDataReader reader, string? bodyText, bool omitted) =>
        new SessionContentTimelineEntry(
            reader.GetString(0),
            new SessionContentTimelinePosition(reader.GetInt64(1), reader.GetInt32(2)),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8),
            reader.IsDBNull(9) ? string.Empty : reader.GetString(9),
            bodyText,
            ReasoningText: null,
            reader.IsDBNull(12) ? SessionContentToolOutcome.Pending : Enum.Parse<SessionContentToolOutcome>(reader.GetString(12)),
            omitted)
        {
            HasReasoning = reader.GetInt32(13) == 1
        };

    private static string ReadStoreIdentity(SqliteConnection connection, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM store_meta WHERE key = 'store_identity';";
        var val = cmd.ExecuteScalar();
        if (val is not string s || string.IsNullOrEmpty(s))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   "Missing store_identity in store_meta.");
        return s;
    }

    private static long ReadLastCommitPosition(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var val = cmd.ExecuteScalar();
        if (val is null or DBNull)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Session '{sessionId}' does not exist.");
        return Convert.ToInt64(val, CultureInfo.InvariantCulture);
    }

    private static void EnsureSessionReadable(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_tombstone WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        if (cmd.ExecuteScalar() is not null)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   $"Session '{sessionId}' has been tombstoned.");
    }

    private static SessionContentTimelineWindowResult BuildResult(
        string                                  storeIdentity,
        string                                  sessionId,
        List<SessionContentTimelineEntry>       selected,
        bool                                    hasEarlier,
        bool                                    hasLater,
        SessionContentWindowScope               scope,
        long                                    upper,
        long                                    selectionGeneration,
        long                                    storeEpoch,
        List<SessionContentOversizedBodyItem>   oversized)
    {
        var postSettled = selected.Where(e => e.LastSettledCommitPosition > upper)
                                  .Select(e => e.DisplayEntryId)
                                  .ToArray();

        SessionContentTimelineCursor? earlierCursor = selected.Count > 0 && hasEarlier
            ? new SessionContentTimelineCursor(storeIdentity, sessionId, selectionGeneration, storeEpoch, upper, scope,
                                               selected[0].FirstPosition, selected[0].DisplayEntryId, selected[0].RowVersion)
            : null;
        SessionContentTimelineCursor? laterCursor = selected.Count > 0 && hasLater
            ? new SessionContentTimelineCursor(storeIdentity, sessionId, selectionGeneration, storeEpoch, upper, scope,
                                               selected[^1].FirstPosition, selected[^1].DisplayEntryId, selected[^1].RowVersion)
            : null;

        return new SessionContentTimelineWindowResult(
            selected, hasEarlier, hasLater, earlierCursor, laterCursor, upper,
            postSettled.Length > 0, postSettled, oversized);
    }

    // 展示主正文允许的 source_scope 白名单（契约 §3.4）：排除 protocol_opaque、audit_summary 等非展示正文域。
    private static bool IsDisplayPrimaryScope(string scope) => scope is
        "user_input" or "assistant_text" or "tool_arguments" or
        "tool_protocol_result" or "tool_ui_result" or "project_instructions";

    private static void EnsureDisplayBodyScopeOrThrow(string? scope, string displayEntryId)
    {
        // NULL 引用/真实缺失不读正文；只有非空正文引用必须落在展示白名单内。
        if (scope is null) return;
        if (!IsDisplayPrimaryScope(scope))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Timeline primary content '{displayEntryId}' has non-display source scope '{scope}'; refusing body read.");
    }

    private static int Utf8Bytes(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    private static void ValidateBudgetArgs(int maxItems, int maxBodyBytes)
    {
        if (maxItems <= 0) throw new ArgumentOutOfRangeException(nameof(maxItems), "maxItems must be positive.");
        if (maxBodyBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "maxBodyBytes must be positive.");
    }

    private static void ValidateScope(SessionContentWindowScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.IsRunInternal && string.IsNullOrWhiteSpace(scope.RunId))
            throw new ArgumentException("Run-internal scope requires a non-empty RunId.", nameof(scope));
    }
}
