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

    /// <summary>
    ///     <para>读取会话尾部窗口与快照上界；不触发严格续聊恢复或扫描 <c>protocol_message</c>。</para>
    ///     <para>Reads the session tail window and snapshot upper bound without strict resume or scanning <c>protocol_message</c>.</para>
    /// </summary>
    internal static SessionContentTimelineWindowResult SelectTail(
        SqliteConnection          connection,
        SqliteTransaction?        tx,
        string                    sessionId,
        SessionContentWindowScope scope,
        int                       maxItems,
        int                       maxBodyBytes,
        long                      selectionGeneration       = 1,
        long                      activeSelectionGeneration = 1,
        long                      storeEpoch                = 1)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        ValidateScope(scope);
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);
        if (selectionGeneration != activeSelectionGeneration)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   "SelectionGeneration is stale.");

        var storeIdentity = ReadStoreIdentity(connection, readTx);
        var upper         = ReadLastCommitPosition(connection, readTx, sessionId);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes);
        using (var cmd = CreateBaseWindowCommand(connection, readTx, BuildTimelineWindowSql(scope, descending: true, includeBodyText: true),
                                                 sessionId, upper, scope, maxItems + 1L))
            acc.Consume(cmd);
        var (selected, oversized, hasMore) = acc.Finish(sqlOrderDescending: true);
        return BuildResult(storeIdentity, sessionId, selected, hasMore, hasLater: false,
                           scope, upper, selectionGeneration, storeEpoch, oversized);
    }

    /// <summary>
    ///     <para>按游标向更早方向读取（严格排除锚点），始终正序返回。</para>
    ///     <para>Reads earlier than the cursor anchor (strictly excluding the anchor), always returning forward order.</para>
    /// </summary>
    internal static SessionContentTimelineWindowResult ReadEarlier(
        SqliteConnection             connection,
        SqliteTransaction?           tx,
        SessionContentTimelineCursor cursor,
        int                          maxItems,
        int                          maxBodyBytes,
        long                         activeSelectionGeneration = 1,
        long                         storeEpoch                = 1,
        bool                         requireStrictRowVersion   = false)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        var storeIdentity = ValidateCursor(connection, readTx, cursor, activeSelectionGeneration, storeEpoch,
                                           requireStrictRowVersion);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes);
        using (var eqCmd = CreateBaseWindowCommand(connection, readTx,
                                                   BuildTimelineEqualKeyWindowSql(cursor.Scope, "<", true, true),
                                                   cursor.SessionId, cursor.SnapshotUpperCommitPosition, cursor.Scope, maxItems + 1L))
        {
            eqCmd.Parameters.AddWithValue("$bpos", cursor.AnchorPosition.CommitPosition);
            eqCmd.Parameters.AddWithValue("$bidx", cursor.AnchorPosition.EventIndex);
            acc.Consume(eqCmd);
        }
        if (!acc.HasMore)
        {
            using var crossCmd = CreateBaseWindowCommand(connection, readTx,
                                                         BuildTimelineCrossCommitWindowSql(cursor.Scope, "<", true, true),
                                                         cursor.SessionId, cursor.SnapshotUpperCommitPosition, cursor.Scope,
                                                         acc.RemainingItemSlots + 1L);
            crossCmd.Parameters.AddWithValue("$bpos", cursor.AnchorPosition.CommitPosition);
            acc.Consume(crossCmd);
        }
        var (selected, oversized, hasMore) = acc.Finish(sqlOrderDescending: true);
        return BuildResult(storeIdentity, cursor.SessionId, selected, hasMore, hasLater: true,
                           cursor.Scope, cursor.SnapshotUpperCommitPosition,
                           cursor.SelectionGeneration, storeEpoch, oversized);
    }

    /// <summary>
    ///     <para>按游标向更新方向读取（严格排除锚点），始终正序返回。</para>
    ///     <para>Reads later than the cursor anchor (strictly excluding the anchor), always returning forward order.</para>
    /// </summary>
    internal static SessionContentTimelineWindowResult ReadLater(
        SqliteConnection             connection,
        SqliteTransaction?           tx,
        SessionContentTimelineCursor cursor,
        int                          maxItems,
        int                          maxBodyBytes,
        long                         activeSelectionGeneration = 1,
        long                         storeEpoch                = 1,
        bool                         requireStrictRowVersion   = false)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        var storeIdentity = ValidateCursor(connection, readTx, cursor, activeSelectionGeneration, storeEpoch,
                                           requireStrictRowVersion);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes);
        using (var eqCmd = CreateBaseWindowCommand(connection, readTx,
                                                   BuildTimelineEqualKeyWindowSql(cursor.Scope, ">", false, true),
                                                   cursor.SessionId, cursor.SnapshotUpperCommitPosition, cursor.Scope, maxItems + 1L))
        {
            eqCmd.Parameters.AddWithValue("$bpos", cursor.AnchorPosition.CommitPosition);
            eqCmd.Parameters.AddWithValue("$bidx", cursor.AnchorPosition.EventIndex);
            acc.Consume(eqCmd);
        }
        if (!acc.HasMore)
        {
            using var crossCmd = CreateBaseWindowCommand(connection, readTx,
                                                         BuildTimelineCrossCommitWindowSql(cursor.Scope, ">", false, true),
                                                         cursor.SessionId, cursor.SnapshotUpperCommitPosition, cursor.Scope,
                                                         acc.RemainingItemSlots + 1L);
            crossCmd.Parameters.AddWithValue("$bpos", cursor.AnchorPosition.CommitPosition);
            acc.Consume(crossCmd);
        }
        var (selected, oversized, hasMore) = acc.Finish(sqlOrderDescending: false);
        return BuildResult(storeIdentity, cursor.SessionId, selected, hasEarlier: true, hasMore,
                           cursor.Scope, cursor.SnapshotUpperCommitPosition,
                           cursor.SelectionGeneration, storeEpoch, oversized);
    }

    /// <summary>
    ///     <para>围绕目标 <c>DisplayEntryId</c> 向两侧严格连续扩展读取。</para>
    ///     <para>Reads a strictly contiguous window expanding outward from the target <c>DisplayEntryId</c>.</para>
    /// </summary>
    internal static SessionContentTimelineWindowResult ReadAroundKey(
        SqliteConnection          connection,
        SqliteTransaction?        tx,
        string                    sessionId,
        SessionContentWindowScope scope,
        string                    displayEntryId,
        int                       beforeCount,
        int                       afterCount,
        int                       maxBodyBytes,
        long?                     snapshotUpperCommitPosition = null,
        long                      selectionGeneration         = 1,
        long                      activeSelectionGeneration   = 1,
        long                      storeEpoch                  = 1)
    {
        if (beforeCount < 0 || afterCount < 0 || maxBodyBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "Invalid window budget arguments.");
        ValidateScope(scope);
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);
        if (selectionGeneration != activeSelectionGeneration)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   "SelectionGeneration is stale.");

        var storeIdentity = ReadStoreIdentity(connection, readTx);
        var currentUpper  = ReadLastCommitPosition(connection, readTx, sessionId);
        var upper         = snapshotUpperCommitPosition ?? currentUpper;
        if (upper < 0 || upper > currentUpper)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   $"SnapshotUpperCommitPosition {upper} is outside current upper {currentUpper}.");

        SessionContentTimelineEntry target;
        long? targetByteLength;
        using (var tCmd = connection.CreateCommand())
        {
            tCmd.Transaction = readTx;
            tCmd.CommandText = BuildReadEntryByIdSql(includeBodyText: true);
            tCmd.Parameters.AddWithValue("$sid", sessionId);
            tCmd.Parameters.AddWithValue("$did", displayEntryId);
            using var tr = tCmd.ExecuteReader();
            if (!tr.Read())
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"Target DisplayEntryId '{displayEntryId}' not found.");
            targetByteLength = tr.IsDBNull(11) ? null : tr.GetInt64(11);
            var tFirstPos = new SessionContentTimelinePosition(tr.GetInt64(1), tr.GetInt32(2));
            var tRunId = tr.IsDBNull(6) ? null : tr.GetString(6);
            if (tFirstPos.CommitPosition > upper)
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"Target '{displayEntryId}' is beyond snapshot upper {upper}.");
            if (scope.IsRunInternal && !string.Equals(tRunId, scope.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"Target '{displayEntryId}' does not belong to run '{scope.RunId}'.");

            EnsureDisplayBodyScopeOrThrow(tr.IsDBNull(14) ? null : tr.GetString(14), displayEntryId);
            var tOmitted = targetByteLength is { } tb && tb > maxBodyBytes;
            target = CreateWindowEntry(tr, tOmitted || tr.IsDBNull(10) ? null : tr.GetString(10), tOmitted);
        }

        // 邻接候选先只取元数据与 byte_length（SQL 投影为 NULL 正文），按统一总预算算术选出连续范围后再单批回填正文。
        var beforeRaw = beforeCount > 0
            ? QueryMetadataNeighbors(connection, readTx, sessionId, scope, upper, target.FirstPosition, isEarlier: true, beforeCount, maxBodyBytes)
            : [];
        var hasEarlier = beforeRaw.Count > beforeCount;

        var afterRaw = afterCount > 0
            ? QueryMetadataNeighbors(connection, readTx, sessionId, scope, upper, target.FirstPosition, isEarlier: false, afterCount, maxBodyBytes)
            : [];
        var hasLater = afterRaw.Count > afterCount;

        var oversized = new List<SessionContentOversizedBodyItem>();
        var beforeSelected = new List<SessionContentTimelineEntry>();
        var afterSelected = new List<SessionContentTimelineEntry>();
        var beforeOversized = new List<SessionContentOversizedBodyItem>();
        var afterOversized = new List<SessionContentOversizedBodyItem>();
        long usedBytes = 0;

        if (target.IsBodyOmittedDueToBudget)
            oversized.Add(new SessionContentOversizedBodyItem(target.DisplayEntryId, (int)(targetByteLength ?? 0), maxBodyBytes));
        else
            usedBytes = targetByteLength ?? Utf8Bytes(target.BodyText);

        // 从目标向外严格连续交替扩展：超限单项按占位返回并继续，普通行超剩余预算即停在该侧边界，绝不跳过中间行。
        var bi = 0;
        var biLimit = Math.Min(beforeCount, beforeRaw.Count);
        var ai = 0;
        var aiLimit = Math.Min(afterCount, afterRaw.Count);
        while (bi < biLimit || ai < aiLimit)
        {
            var progressed = false;
            if (bi < biLimit)
            {
                var candidate = beforeRaw[bi];
                var bytes = candidate.BodyByteLength ?? 0;
                if (candidate.Entry.IsBodyOmittedDueToBudget)
                {
                    beforeOversized.Add(new SessionContentOversizedBodyItem(candidate.Entry.DisplayEntryId, (int)bytes, maxBodyBytes));
                    beforeSelected.Add(candidate.Entry);
                    bi++;
                    progressed = true;
                }
                else if (usedBytes + bytes <= maxBodyBytes)
                {
                    usedBytes += bytes;
                    beforeSelected.Add(candidate.Entry);
                    bi++;
                    progressed = true;
                }
                else
                {
                    hasEarlier = true;
                    bi = biLimit;
                }
            }

            if (ai < aiLimit)
            {
                var candidate = afterRaw[ai];
                var bytes = candidate.BodyByteLength ?? 0;
                if (candidate.Entry.IsBodyOmittedDueToBudget)
                {
                    afterOversized.Add(new SessionContentOversizedBodyItem(candidate.Entry.DisplayEntryId, (int)bytes, maxBodyBytes));
                    afterSelected.Add(candidate.Entry);
                    ai++;
                    progressed = true;
                }
                else if (usedBytes + bytes <= maxBodyBytes)
                {
                    usedBytes += bytes;
                    afterSelected.Add(candidate.Entry);
                    ai++;
                    progressed = true;
                }
                else
                {
                    hasLater = true;
                    ai = aiLimit;
                }
            }

            if (!progressed) break;
        }

        beforeSelected.Reverse();
        beforeOversized.Reverse();
        var selected = new List<SessionContentTimelineEntry>(beforeSelected.Count + 1 + afterSelected.Count);
        selected.AddRange(beforeSelected);
        selected.Add(target);
        selected.AddRange(afterSelected);

        var allOversized = new List<SessionContentOversizedBodyItem>(beforeOversized.Count + oversized.Count + afterOversized.Count);
        allOversized.AddRange(beforeOversized);
        allOversized.AddRange(oversized);
        allOversized.AddRange(afterOversized);

        FillSelectedBodiesInBatches(connection, readTx, sessionId, selected, target.DisplayEntryId, maxBodyBytes);
        return BuildResult(storeIdentity, sessionId, selected, hasEarlier, hasLater,
                           scope, upper, selectionGeneration, storeEpoch, allOversized);
    }

    /// <summary>
    ///     <para>批量按稳定 ID 读取正文；超限单项隔离至 <c>OversizedItems</c>。</para>
    ///     <para>Batch-reads bodies by display ID, isolating oversized items into <c>OversizedItems</c>.</para>
    /// </summary>
    internal static SessionContentBatchBodyReadResult ReadBodiesBatch(
        SqliteConnection      connection,
        SqliteTransaction?    tx,
        string                sessionId,
        IReadOnlyList<string> displayEntryIds,
        int                   maxSingleItemBytes) =>
        ReadBodiesCore(connection, tx, sessionId, displayEntryIds, maxSingleItemBytes, reasoning: false);

    /// <summary>
    ///     <para>
    ///         批量按稳定 ID 有界读取可见展示推理正文（仅 <c>assistant_reasoning</c> 来源域），供历史窗口按需展开推理。
    ///     </para>
    ///     <para>
    ///         Bounded batch read of visible display reasoning bodies (only the <c>assistant_reasoning</c> source scope) for on-demand window expansion.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         结果四态严格区分：已加载在 <c>Bodies</c> 中为对应正文；真实缺失（<c>reasoning_content_id</c> 为 NULL）在 <c>Bodies</c> 中键存在且值为 <c>null</c>；
    ///         超预算未加载项只出现在 <c>OversizedItems</c> 而不在 <c>Bodies</c>；未知 ID 两边均不出现。若引用被篡改为非可见推理来源域（含协议 <c>protocol_opaque</c>），按 <c>DataCorruption</c> 拒绝且不返回其内容。
    ///     </para>
    ///     <para>
    ///         Four states are strictly separated: loaded values appear in <c>Bodies</c>; true absence (NULL <c>reasoning_content_id</c>) maps to a null value in <c>Bodies</c>;
    ///         budget-omitted items appear only in <c>OversizedItems</c>; unknown IDs appear in neither. References tampered to a non-visible-reasoning scope (such as protocol <c>protocol_opaque</c>) fail with <c>DataCorruption</c> without exposing content.
    ///     </para>
    /// </remarks>
    internal static SessionContentBatchBodyReadResult ReadReasoningBatch(
        SqliteConnection      connection,
        SqliteTransaction?    tx,
        string                sessionId,
        IReadOnlyList<string> displayEntryIds,
        int                   maxSingleItemBytes) =>
        ReadBodiesCore(connection, tx, sessionId, displayEntryIds, maxSingleItemBytes, reasoning: true);

    private static SessionContentBatchBodyReadResult ReadBodiesCore(
        SqliteConnection      connection,
        SqliteTransaction?    tx,
        string                sessionId,
        IReadOnlyList<string> displayEntryIds,
        int                   maxSingleItemBytes,
        bool                  reasoning)
    {
        if (maxSingleItemBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxSingleItemBytes));
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);

        var bodies    = new Dictionary<string, string?>(StringComparer.Ordinal);
        var oversized = new List<SessionContentOversizedBodyItem>();
        if (displayEntryIds.Count == 0)
            return new SessionContentBatchBodyReadResult(bodies, oversized);

        // 单次批量查询，避免 N+1；超限项在 SQL 侧屏蔽 body_text，避免整段物化。
        using var cmd = connection.CreateCommand();
        cmd.Transaction = readTx;
        for (var i = 0; i < displayEntryIds.Count; i++)
            cmd.Parameters.AddWithValue($"$id{i}", displayEntryIds[i]);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$maxBytes", maxSingleItemBytes);
        cmd.CommandText = BuildReadBodiesBatchSql(displayEntryIds.Count, reasoning);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            if (reader.IsDBNull(1))
            {
                bodies[id] = null;
                continue;
            }

            var sourceScope = reader.IsDBNull(4) ? null : reader.GetString(4);
            if (reasoning)
            {
                if (!string.Equals(sourceScope, "assistant_reasoning", StringComparison.Ordinal))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Timeline reasoning reference for '{id}' has non-reasoning source scope '{sourceScope}'; refusing non-display payload.");
            }
            else
            {
                EnsureDisplayBodyScopeOrThrow(sourceScope, id);
            }

            var byteLen = reader.GetInt32(1);
            if (byteLen > maxSingleItemBytes)
            {
                oversized.Add(new SessionContentOversizedBodyItem(id, byteLen, maxSingleItemBytes));
                continue;
            }

            var body = reader.IsDBNull(2) ? null : reader.GetString(2);
            if (body is not null)
            {
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
                if (!string.Equals(actualSha, reader.GetString(3), StringComparison.Ordinal))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Content body for '{id}' failed SHA-256 integrity verification.");
            }
            bodies[id] = body;
        }

        return new SessionContentBatchBodyReadResult(bodies, oversized);
    }

    /// <summary>
    ///     <para>UTF-16 代理对安全的受限切片读取。</para>
    ///     <para>UTF-16 surrogate-pair-safe bounded body slice read.</para>
    /// </summary>
    internal static SessionContentBodySliceResult ReadItemBodySlice(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string displayEntryId, int charOffset, int maxChars) =>
        ReadItemBodySliceCore(connection, tx, sessionId, displayEntryId, charOffset, maxChars, reasoning: false);

    /// <summary>
    ///     <para>
    ///         对单条超限可见推理正文提供 UTF-16 代理对安全的受限分块切片（仅限 <c>assistant_reasoning</c> 正文）。
    ///     </para>
    ///     <para>
    ///         Bounded UTF-16 surrogate-safe chunked slicing of an oversized visible reasoning body (only <c>assistant_reasoning</c> content).
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>无可见推理或条目不存在时抛 <c>StaleOrInvalidCursor</c>；引用指向非推理来源域时抛 <c>DataCorruption</c> 而不暴露受保护内容。</para>
    ///     <para>Throws <c>StaleOrInvalidCursor</c> for missing reasoning/entry and <c>DataCorruption</c> without exposing content when pointing to a non-reasoning scope.</para>
    /// </remarks>
    internal static SessionContentBodySliceResult ReadReasoningBodySlice(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string displayEntryId, int charOffset, int maxChars) =>
        ReadItemBodySliceCore(connection, tx, sessionId, displayEntryId, charOffset, maxChars, reasoning: true);

    private static SessionContentBodySliceResult ReadItemBodySliceCore(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string displayEntryId, int charOffset, int maxChars, bool reasoning)
    {
        if (charOffset < 0) throw new ArgumentOutOfRangeException(nameof(charOffset));
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars));
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);

        // Microsoft.Data.Sqlite 11.0 的 GetTextReader/GetStream 回退分支会整段物化 BLOB；改用 BLOB substr 分块 + 有状态 UTF-8 Decoder。
        using (var lenCmd = connection.CreateCommand())
        {
            lenCmd.Transaction = readTx;
            lenCmd.CommandText = BuildReadBodyByteLengthSql(reasoning);
            lenCmd.Parameters.AddWithValue("$sid", sessionId);
            lenCmd.Parameters.AddWithValue("$did", displayEntryId);
            using var lr = lenCmd.ExecuteReader();
            if (!lr.Read() || lr.IsDBNull(0))
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"DisplayEntryId '{displayEntryId}' not found or has no {(reasoning ? "reasoning" : "body")} content.");
            var scope = lr.GetString(1);
            if (reasoning)
            {
                if (!string.Equals(scope, "assistant_reasoning", StringComparison.Ordinal))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Timeline reasoning slice for '{displayEntryId}' has non-reasoning source scope '{scope}'; refusing non-display payload.");
            }
            else
            {
                EnsureDisplayBodyScopeOrThrow(scope, displayEntryId);
            }
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = readTx;
        cmd.CommandText = BuildReadBodyChunkSql(reasoning);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$did", displayEntryId);
        var offsetParam = cmd.Parameters.AddWithValue("$byteOffset", 1L);
        cmd.Parameters.AddWithValue("$chunkBytes", BodySliceChunkBytes);

        var decoder = Encoding.UTF8.GetDecoder();
        var charBuffer = new char[BodySliceChunkBytes];
        var targetCount = maxChars == int.MaxValue ? int.MaxValue : maxChars + 1;
        var sliceChars = new StringBuilder(Math.Min(targetCount, 256));
        long byteOffset = 1;
        long utf16Pos = 0;

        while (sliceChars.Length < targetCount)
        {
            offsetParam.Value = byteOffset;
            var chunk = cmd.ExecuteScalar() as byte[];
            if (chunk is null || chunk.Length == 0) break;
            byteOffset += chunk.Length;
            var isLastChunk = chunk.Length < BodySliceChunkBytes;
            decoder.Convert(chunk, 0, chunk.Length, charBuffer, 0, charBuffer.Length, isLastChunk,
                            out _, out var charsDecoded, out _);

            for (var ci = 0; ci < charsDecoded && sliceChars.Length < targetCount; ci++)
            {
                if (utf16Pos >= charOffset)
                    sliceChars.Append(charBuffer[ci]);
                utf16Pos++;
            }
        }

        if (utf16Pos < charOffset)
            throw new ArgumentOutOfRangeException(nameof(charOffset), $"charOffset {charOffset} exceeds body length {utf16Pos}.");

        if (sliceChars.Length == 0)
            return new SessionContentBodySliceResult(string.Empty, charOffset, false);

        if (char.IsLowSurrogate(sliceChars[0]))
            throw new ArgumentOutOfRangeException(nameof(charOffset), "Slice offset cannot start on a UTF-16 low surrogate.");

        var len = sliceChars.Length;
        if (len > maxChars)
        {
            len = maxChars;
            if (len > 0 && char.IsHighSurrogate(sliceChars[len - 1]) && char.IsLowSurrogate(sliceChars[len]))
            {
                len--;
                if (len == 0)
                    throw new ArgumentOutOfRangeException(nameof(maxChars), "maxChars must be at least 2 at a surrogate pair boundary.");
            }
        }

        var text = sliceChars.ToString(0, len);
        return new SessionContentBodySliceResult(text, charOffset + len, sliceChars.Length > len);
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

    private static List<(SessionContentTimelineEntry Entry, long? BodyByteLength)> QueryMetadataNeighbors(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, SessionContentWindowScope scope,
        long upperCommitPos, SessionContentTimelinePosition anchorPos, bool isEarlier, int maxCount, int maxBodyBytes)
    {
        var wanted = maxCount + 1;
        var list = new List<(SessionContentTimelineEntry, long?)>();
        var cmp = isEarlier ? "<" : ">";

        using (var eqCmd = CreateBaseWindowCommand(connection, tx,
                                                   BuildTimelineEqualKeyWindowSql(scope, cmp, isEarlier, includeBodyText: false),
                                                   sessionId, upperCommitPos, scope, wanted))
        {
            eqCmd.Parameters.AddWithValue("$bpos", anchorPos.CommitPosition);
            eqCmd.Parameters.AddWithValue("$bidx", anchorPos.EventIndex);
            AppendMetadataRows(eqCmd, maxBodyBytes, list);
        }
        if (list.Count < wanted)
        {
            using var crossCmd = CreateBaseWindowCommand(connection, tx,
                                                         BuildTimelineCrossCommitWindowSql(scope, cmp, isEarlier, includeBodyText: false),
                                                         sessionId, upperCommitPos, scope, wanted - list.Count);
            crossCmd.Parameters.AddWithValue("$bpos", anchorPos.CommitPosition);
            AppendMetadataRows(crossCmd, maxBodyBytes, list);
        }
        return list;
    }

    private static void AppendMetadataRows(
        SqliteCommand cmd, int maxBodyBytes, List<(SessionContentTimelineEntry, long?)> list)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            EnsureDisplayBodyScopeOrThrow(reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetString(0));
            long? byteLength = reader.IsDBNull(11) ? null : reader.GetInt64(11);
            var omitted = byteLength is { } len && len > maxBodyBytes;
            list.Add((CreateWindowEntry(reader, null, omitted), byteLength));
        }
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

    private static void FillSelectedBodiesInBatches(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId,
        List<SessionContentTimelineEntry> selected, string excludeAlreadyLoadedId, int maxBodyBytes)
    {
        var ids = new List<string>();
        foreach (var entry in selected)
            if (!entry.IsBodyOmittedDueToBudget && !string.Equals(entry.DisplayEntryId, excludeAlreadyLoadedId, StringComparison.Ordinal))
                ids.Add(entry.DisplayEntryId);
        if (ids.Count == 0) return;

        var bodies = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (var start = 0; start < ids.Count; start += 400)
        {
            var count = Math.Min(400, ids.Count - start);
            var chunkIds = new List<string>(count);
            for (var i = 0; i < count; i++) chunkIds.Add(ids[start + i]);
            var batch = ReadBodiesBatch(connection, tx, sessionId, chunkIds, maxBodyBytes);
            foreach (var pair in batch.Bodies) bodies[pair.Key] = pair.Value;
        }

        for (var i = 0; i < selected.Count; i++)
        {
            var item = selected[i];
            if (!item.IsBodyOmittedDueToBudget && !string.Equals(item.DisplayEntryId, excludeAlreadyLoadedId, StringComparison.Ordinal))
                selected[i] = item with { BodyText = bodies.TryGetValue(item.DisplayEntryId, out var b) ? b : null };
        }
    }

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

    private static string ValidateCursor(
        SqliteConnection             connection,
        SqliteTransaction?           tx,
        SessionContentTimelineCursor cursor,
        long                         activeSelectionGeneration,
        long                         storeEpoch,
        bool                         requireStrictRowVersion)
    {
        ValidateScope(cursor.Scope);
        EnsureSessionReadable(connection, tx, cursor.SessionId);
        var storeIdentity = ReadStoreIdentity(connection, tx);
        if (!string.Equals(cursor.StoreIdentity, storeIdentity, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor StoreIdentity mismatch.");
        if (cursor.StoreEpoch != storeEpoch)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor StoreEpoch is stale.");
        if (cursor.SelectionGeneration != activeSelectionGeneration)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor SelectionGeneration is stale.");

        var currentUpper = ReadLastCommitPosition(connection, tx, cursor.SessionId);
        if (cursor.SnapshotUpperCommitPosition > currentUpper)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   $"Cursor snapshot upper {cursor.SnapshotUpperCommitPosition} exceeds current {currentUpper}.");

        // 锚点校验只查 timeline_entry 元数据，绝不读取 content_blob 正文。
        using (var aCmd = connection.CreateCommand())
        {
            aCmd.Transaction = tx;
            aCmd.CommandText = ReadEntryMetadataByIdSql;
            aCmd.Parameters.AddWithValue("$sid", cursor.SessionId);
            aCmd.Parameters.AddWithValue("$did", cursor.AnchorDisplayEntryId);
            using var ar = aCmd.ExecuteReader();
            if (!ar.Read())
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"Cursor anchor '{cursor.AnchorDisplayEntryId}' no longer exists.");
            var anchorPos = new SessionContentTimelinePosition(ar.GetInt64(1), ar.GetInt32(2));
            var anchorRunId = ar.IsDBNull(6) ? null : ar.GetString(6);
            var anchorRowVersion = ar.GetInt64(4);
            if (anchorPos != cursor.AnchorPosition)
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor anchor position mismatch.");
            if (anchorPos.CommitPosition > cursor.SnapshotUpperCommitPosition)
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor anchor exceeds snapshot upper bound.");
            if (cursor.Scope.IsRunInternal && !string.Equals(anchorRunId, cursor.Scope.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor, "Cursor anchor does not belong to requested run.");
            if (requireStrictRowVersion && anchorRowVersion != cursor.AnchorRowVersion)
                throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                       $"Cursor anchor row version {cursor.AnchorRowVersion} != current {anchorRowVersion}.");
        }
        return storeIdentity;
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
