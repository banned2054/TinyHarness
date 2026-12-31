using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static readonly AsyncLocal<Action<int>?> BodyMaterialized = new();

    // 与 .NET string.IsNullOrWhiteSpace（char.IsWhiteSpace）一致的 Unicode 空白码点；SQLite trim 默认只去 ASCII 空格。
    // 仅用于窗口元数据判定 HasReasoning，不物化思考正文，也不改变索引查找路径。
    private const string UnicodeWhitespaceChars =
        "char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288)";

    private static string? ObserveBody(string? body)
    {
        if (body is not null) BodyMaterialized.Value?.Invoke(Encoding.UTF8.GetByteCount(body));
        return body;
    }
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

    // 声明分段正文只从所属 tool_call 的 arguments_content_id 读取（绝不用 p.content_id 覆盖事实参数引用）；
    // 15..18 列附加原始引用与事实标识供 C# 核对一致性，前 0..14 列保持原有索引顺序。
    internal const string StrictResumePartsSql = """
        SELECT p.message_id, p.part_index, p.part_kind, CAST(b.body_text AS BLOB), p.protocol_item_id,
               p.phase, p.opaque_sha256, p.run_id, p.invocation_id, p.tool_call_id, p.tool_name,
               CASE WHEN p.part_kind = 'tool_call_declaration' THEN tc.arguments_content_id ELSE p.content_id END,
               b.byte_length, b.sha256, b.source_scope,
               p.content_id, tc.session_id, tc.call_id, tc.tool_name
        FROM protocol_message_part p
        JOIN protocol_message m ON m.session_id = p.session_id AND m.message_id = p.message_id
        LEFT JOIN tool_call tc ON p.part_kind = 'tool_call_declaration'
            AND tc.session_id = p.session_id AND tc.run_id = p.run_id AND tc.invocation_id = p.invocation_id
        LEFT JOIN content_blob b ON b.session_id = p.session_id
            AND b.content_id = CASE WHEN p.part_kind = 'tool_call_declaration' THEN tc.arguments_content_id ELSE p.content_id END
        WHERE p.session_id = $sid AND m.protocol_index < $boundary
        ORDER BY m.protocol_index ASC, p.part_index ASC;
        """;

    internal const string ReadTurnCopyForRunSql = """
        SELECT t.display_entry_id, t.first_commit_position, t.first_event_index, t.entry_kind, CAST(b.body_text AS BLOB), b.byte_length, b.source_scope
        FROM timeline_entry t
        LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.primary_content_id
        WHERE t.session_id = $sid AND t.turn_id = $tid AND t.run_id = $rid
          AND t.entry_kind IN ('process', 'final')
          AND t.first_commit_position <= $upper
        ORDER BY t.first_commit_position ASC, t.first_event_index ASC;
        """;

    internal const string ReadTurnCopyForTurnSql = """
        SELECT t.display_entry_id, t.first_commit_position, t.first_event_index, t.entry_kind, CAST(b.body_text AS BLOB), b.byte_length, b.source_scope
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
                   CASE WHEN b.byte_length <= $maxBytes THEN CAST(b.body_text AS BLOB) ELSE NULL END,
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
        var toolHasNoResult = "t.entry_kind = 'tool' AND tc.outcome IN ('Pending','KnownNotStarted')";
        var bodyExpr = includeBodyText ? $"CASE WHEN {toolHasNoResult} THEN NULL ELSE CAST(b.body_text AS BLOB) END" : "NULL";
        var lengthExpr = $"CASE WHEN {toolHasNoResult} THEN NULL ELSE b.byte_length END";
        var hasReasoningExpr =
            $"CASE WHEN t.reasoning_content_id IS NULL OR rb.byte_length = 0 THEN 0 " +
            $"WHEN trim(rb.body_text, {UnicodeWhitespaceChars}) <> '' THEN 1 ELSE 0 END";
        return $"""
            SELECT t.display_entry_id, t.first_commit_position, t.first_event_index,
                   t.last_settled_commit_position, t.row_version, t.turn_id,
                   CASE WHEN t.entry_kind='user' AND t.run_id IS NULL AND
                             (t.display_entry_id LIKE '%:amend:%' OR (t.image_input_id IS NOT NULL AND EXISTS (
                                 SELECT 1 FROM session_control_event a WHERE a.session_id=t.session_id
                                   AND a.commit_position=t.first_commit_position AND a.event_kind='run-amendment'))) THEN
                       (SELECT r.run_id FROM session_control_event e JOIN session_run r
                          ON r.session_id=e.session_id AND r.turn_id=t.turn_id AND r.run_id=json_extract(e.payload_json,'$.runId')
                        WHERE e.session_id=t.session_id AND e.commit_position=t.first_commit_position
                          AND e.event_kind='run-amendment' AND
                          (t.display_entry_id=t.session_id || ':amend:' || json_extract(e.payload_json,'$.id')
                           OR t.image_input_id=replace(json_extract(e.payload_json,'$.imageInputId'),'-','')))
                   WHEN t.entry_kind='user' AND (t.image_input_id IS NOT NULL OR t.display_entry_id=t.session_id || ':turn:' || t.turn_id || ':user') THEN
                       (SELECT r.run_id FROM session_run r WHERE r.session_id=t.session_id AND r.turn_id=t.turn_id
                        ORDER BY r.run_order LIMIT 1)
                   ELSE t.run_id END,
                   t.invocation_id, t.entry_kind, t.summary_text, {bodyExpr}, {lengthExpr},
                   tc.outcome, {hasReasoningExpr}, b.source_scope,
                   tc.business_succeeded, tc.call_id, tc.tool_name, tc.capability,
                   tc.authorization_status, tc.approval_outcome, tc.not_started_reason, tc.preparation_error,
                   CASE WHEN tc.arguments_content_id IS NULL THEN 0 ELSE 1 END,
                   CASE WHEN tc.invocation_id IS NOT NULL THEN (
                       SELECT e.payload_json FROM tool_call_event e
                       WHERE e.session_id=t.session_id AND e.commit_position BETWEEN t.first_commit_position AND t.last_settled_commit_position
                             AND e.run_id=t.run_id AND e.invocation_id=t.invocation_id AND e.event_kind='Prepared'
                       LIMIT 1
                   ) ELSE NULL END, CASE WHEN t.entry_kind='user' THEN t.image_input_id END,
                   json_extract(failed.payload_json, '$.mcpServerId'),
                   json_extract(failed.payload_json, '$.mcpOriginalToolName'),
                   tc.exit_code, tc.timed_out, tc.output_truncated, tc.output_incomplete, tc.output_warning
            FROM timeline_entry t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.primary_content_id
            LEFT JOIN content_blob rb ON rb.session_id = t.session_id AND rb.content_id = t.reasoning_content_id
            LEFT JOIN tool_call tc ON tc.session_id = t.session_id AND tc.run_id = t.run_id AND tc.invocation_id = t.invocation_id
            LEFT JOIN tool_call_event failed ON tc.preparation_error IS NOT NULL AND failed.session_id=t.session_id
                AND failed.commit_position=tc.last_outcome_commit_position AND failed.run_id=t.run_id
                AND failed.invocation_id=t.invocation_id AND failed.event_kind='KnownNotStarted'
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
        if (scope.ProcessGroupOnly) sb.Append(" AND t.entry_kind IN ('process','tool')");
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
        if (scope.ProcessGroupOnly) sb.Append(" AND t.entry_kind IN ('process','tool')");
        AppendWindowOrderAndLimit(sb, descending);
        return sb.ToString();
    }

    internal static string BuildTimelineCrossCommitWindowSql(
        SessionContentWindowScope scope, string cmpCommitOp, bool descending, bool includeBodyText = true)
    {
        ValidateCmpOp(cmpCommitOp);
        var sb = new StringBuilder(TimelineWindowSelectFrom(includeBodyText));
        sb.AppendLine();
        // 向前翻页只给索引一个上界，避免每页从快照尾部重新扫描到锚点。
        sb.Append("WHERE t.session_id = $sid AND t.first_commit_position <= ");
        if (cmpCommitOp == "<") sb.Append("min($upper, $bpos - 1)");
        else sb.Append("$upper AND t.first_commit_position ").Append(cmpCommitOp).Append(" $bpos");
        if (scope.IsRunInternal)
            sb.Append(" AND t.run_id = $rid");
        if (scope.ProcessGroupOnly) sb.Append(" AND t.entry_kind IN ('process','tool')");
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
        storeEpoch = SessionContentStoreEpoch.Read(connection, readTx, storeEpoch);
        EnsureSessionReadable(connection, readTx, sessionId);
        if (selectionGeneration != activeSelectionGeneration)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   "SelectionGeneration is stale.");

        var storeIdentity = ReadStoreIdentity(connection, readTx);
        var upper         = ReadLastCommitPosition(connection, readTx, sessionId);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes, scope, sessionId);
        using (var cmd = CreateBaseWindowCommand(connection, readTx, BuildTimelineWindowSql(scope, descending: true, includeBodyText: true),
                                                 sessionId, upper, scope, maxItems + 1L))
            acc.Consume(cmd);
        var (selected, oversized, hasMore) = acc.Finish(sqlOrderDescending: true);
        return BuildResult(storeIdentity, sessionId, selected, hasMore, hasLater: false,
                           acc.CursorScope, upper, selectionGeneration, storeEpoch, oversized);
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
        storeEpoch = SessionContentStoreEpoch.Read(connection, readTx, storeEpoch);
        var storeIdentity = ValidateCursor(connection, readTx, cursor, activeSelectionGeneration, storeEpoch,
                                           requireStrictRowVersion);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes, cursor.Scope, cursor.SessionId);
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
                           acc.CursorScope, cursor.SnapshotUpperCommitPosition,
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
        storeEpoch = SessionContentStoreEpoch.Read(connection, readTx, storeEpoch);
        var storeIdentity = ValidateCursor(connection, readTx, cursor, activeSelectionGeneration, storeEpoch,
                                           requireStrictRowVersion);

        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes, cursor.Scope, cursor.SessionId);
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
                           acc.CursorScope, cursor.SnapshotUpperCommitPosition,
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
        storeEpoch = SessionContentStoreEpoch.Read(connection, readTx, storeEpoch);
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

        scope = scope.Images is null ? scope with { Images = new ImageLocations(sessionId) } : scope;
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
            targetByteLength = scope.Images!.WindowBytes(tCmd, tr, scope.ImageReadCancellation);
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
            target = CreateWindowEntry(tr, tOmitted || tr.IsDBNull(10) ? null : ObserveBody(StrictUtf8.GetString(tr.GetFieldValue<byte[]>(10))), tOmitted);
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
                           scope.Images!.ForCursor(scope), upper, selectionGeneration, storeEpoch, allOversized);
    }

    /// <summary>
    ///     <para>
    ///         描述长 Run 内部有界分段范围（命中 <c>ix_timeline_session_run_pos</c> 的 LIMIT 索引范围扫描，最多返回 <paramref name="maxSegments" /> 段，
    ///         最多读取 <c>segmentSize * maxSegments</c> 个位置键，绝不遍历整个 Run）。可通过位置键 <paramref name="afterCommitPosition" /> 直达深段。
    ///     </para>
    ///     <para>
    ///         Describes a bounded page of run-internal segments via an indexed LIMIT range search on <c>ix_timeline_session_run_pos</c>
    ///         (at most <paramref name="maxSegments" /> segments and <c>segmentSize * maxSegments</c> position keys, never traversing the whole run).
    ///         The position key <paramref name="afterCommitPosition" /> jumps directly to deep segments without OFFSET.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<SessionContentRunSegmentDescriptor> DescribeRunSegments(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string runId, int segmentSize,
        long? afterCommitPosition = null, int afterEventIndex = 0, int maxSegments = 64)
    {
        if (segmentSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(segmentSize), "Segment size must be positive.");
        if (maxSegments is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(maxSegments), "maxSegments must be within 1..1024.");
        if (afterCommitPosition is < 0 || afterEventIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(afterCommitPosition), "Position key must be non-negative.");

        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);

        var positions = new List<SessionContentTimelinePosition>();
        var positionBudget = (long)segmentSize * maxSegments;
        if (afterCommitPosition is null)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = readTx;
            cmd.CommandText = DescribeRunSegmentsSql;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$rid", runId);
            cmd.Parameters.AddWithValue("$limit", positionBudget);
            AppendSegmentPositions(cmd, positions, positionBudget);
        }
        else
        {
            using (var eqCmd = connection.CreateCommand())
            {
                eqCmd.Transaction = readTx;
                eqCmd.CommandText = DescribeRunSegmentsSameCommitAfterSql;
                eqCmd.Parameters.AddWithValue("$sid", sessionId);
                eqCmd.Parameters.AddWithValue("$rid", runId);
                eqCmd.Parameters.AddWithValue("$afterPos", afterCommitPosition.Value);
                eqCmd.Parameters.AddWithValue("$afterEventIndex", afterEventIndex);
                eqCmd.Parameters.AddWithValue("$limit", positionBudget);
                AppendSegmentPositions(eqCmd, positions, positionBudget);
            }
            if (positions.Count < positionBudget)
            {
                using var laterCmd = connection.CreateCommand();
                laterCmd.Transaction = readTx;
                laterCmd.CommandText = DescribeRunSegmentsLaterCommitSql;
                laterCmd.Parameters.AddWithValue("$sid", sessionId);
                laterCmd.Parameters.AddWithValue("$rid", runId);
                laterCmd.Parameters.AddWithValue("$afterPos", afterCommitPosition.Value);
                laterCmd.Parameters.AddWithValue("$limit", positionBudget - positions.Count);
                AppendSegmentPositions(laterCmd, positions, positionBudget);
            }
        }

        var result = new List<SessionContentRunSegmentDescriptor>();
        var segIdx = 0;
        for (var start = 0; start < positions.Count; start += segmentSize)
        {
            var count = Math.Min(segmentSize, positions.Count - start);
            result.Add(new SessionContentRunSegmentDescriptor(
                segIdx++, start, count, positions[start], positions[start + count - 1]));
        }
        return result;
    }

    private static void AppendSegmentPositions(SqliteCommand cmd, List<SessionContentTimelinePosition> positions, long positionBudget)
    {
        using var reader = cmd.ExecuteReader();
        while (positions.Count < positionBudget && reader.Read())
            positions.Add(new SessionContentTimelinePosition(reader.GetInt64(0), reader.GetInt32(1)));
    }

    /// <summary>
    ///     <para>
    ///         按位置键直达长 Run 内任意深段起点并执行有界读取（含起点位置键，走 <c>ix_timeline_session_run_pos</c> 范围定位，不用 OFFSET，不从头翻页）。
    ///     </para>
    ///     <para>
    ///         Jumps directly to any deep run segment start position key and reads a bounded window (inclusive of the start key,
    ///         positioned via <c>ix_timeline_session_run_pos</c> range seek with no OFFSET and no page-by-page walk).
    ///     </para>
    /// </summary>
    internal static SessionContentTimelineWindowResult ReadSegmentAtPosition(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string runId,
        long startCommitPosition, int startEventIndex, int maxItems, int maxBodyBytes,
        long? snapshotUpperCommitPosition = null, long selectionGeneration = 1, long storeEpoch = 1)
    {
        ValidateBudgetArgs(maxItems, maxBodyBytes);
        if (startCommitPosition < 0 || startEventIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(startCommitPosition), "Start position key must be non-negative.");
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        storeEpoch = SessionContentStoreEpoch.Read(connection, readTx, storeEpoch);
        EnsureSessionReadable(connection, readTx, sessionId);

        var storeIdentity = ReadStoreIdentity(connection, readTx);
        var currentUpper = ReadLastCommitPosition(connection, readTx, sessionId);
        var upper = snapshotUpperCommitPosition ?? currentUpper;
        if (upper < 0 || upper > currentUpper)
            throw new SessionContentStoreException(SessionContentErrorCategory.StaleOrInvalidCursor,
                                                   $"SnapshotUpperCommitPosition {upper} is outside current upper {currentUpper}.");

        var scope = SessionContentWindowScope.ForRun(runId);
        var acc = new WindowBudgetAccumulator(maxItems, maxBodyBytes, scope, sessionId);
        using (var eqCmd = connection.CreateCommand())
        {
            eqCmd.Transaction = readTx;
            eqCmd.CommandText = BuildReadSegmentStartSql(equalCommit: true);
            eqCmd.Parameters.AddWithValue("$sid", sessionId);
            eqCmd.Parameters.AddWithValue("$rid", runId);
            eqCmd.Parameters.AddWithValue("$upper", upper);
            eqCmd.Parameters.AddWithValue("$startPos", startCommitPosition);
            eqCmd.Parameters.AddWithValue("$startEventIndex", startEventIndex);
            eqCmd.Parameters.AddWithValue("$limit", maxItems + 1L);
            acc.Consume(eqCmd);
        }
        if (!acc.HasMore)
        {
            using var laterCmd = connection.CreateCommand();
            laterCmd.Transaction = readTx;
            laterCmd.CommandText = BuildReadSegmentStartSql(equalCommit: false);
            laterCmd.Parameters.AddWithValue("$sid", sessionId);
            laterCmd.Parameters.AddWithValue("$rid", runId);
            laterCmd.Parameters.AddWithValue("$upper", upper);
            laterCmd.Parameters.AddWithValue("$startPos", startCommitPosition);
            laterCmd.Parameters.AddWithValue("$limit", acc.RemainingItemSlots + 1L);
            acc.Consume(laterCmd);
        }

        // 同一读快照内做有界前驱探测：先跨 commit 范围找，再在同 commit 内按 event_index 找，命中即生成 EarlierCursor。
        var hasEarlier = ScalarExists(connection, readTx, ReadSegmentEarlierCommitProbeSql, sessionId,
                                      ("$rid", runId), ("$upper", upper), ("$startPos", startCommitPosition));
        if (!hasEarlier && startEventIndex > 0)
            hasEarlier = ScalarExists(connection, readTx, ReadSegmentSameCommitEarlierProbeSql, sessionId,
                                      ("$rid", runId), ("$upper", upper), ("$startPos", startCommitPosition),
                                      ("$startEventIndex", startEventIndex));

        var (selected, oversized, hasMore) = acc.Finish(sqlOrderDescending: false);
        return BuildResult(storeIdentity, sessionId, selected, hasEarlier, hasMore,
                           acc.CursorScope, upper, selectionGeneration, storeEpoch, oversized);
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

            var body = reader.IsDBNull(2) ? null : reader.GetFieldValue<byte[]>(2);
            if (body is not null)
            {
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(body));
                if (body.Length != reader.GetInt64(1) || !string.Equals(actualSha, reader.GetString(3), StringComparison.Ordinal))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Content body for '{id}' failed SHA-256 integrity verification.");
            }
            bodies[id] = body is null ? null : ObserveBody(StrictUtf8.GetString(body));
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

    /// <summary>
    ///     <para>整轮复制：合并已落盘回复与未落盘内存段，排除纯思考与工具，超 8 MiB 抛出 <c>BudgetExceeded</c>。</para>
    ///     <para>Turn copy merging persisted replies and unflushed segments, excluding thinking-only and tools, enforcing 8 MiB budget.</para>
    /// </summary>
    internal static string? ReadTurnCopy(
        SqliteConnection                                     connection,
        SqliteTransaction?                                   tx,
        string                                               sessionId,
        string                                               turnId,
        string?                                              runId,
        long                                                 throughCommitPosition,
        IReadOnlyList<SessionContentUnflushedReplySegment>?  unflushedSegments = null,
        CancellationToken                                    cancellationToken = default,
        int                                                  maxBytes          = MaxTurnCopyBytes,
        int                                                  throughEventIndex = int.MaxValue)
    {
        if (maxBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");
        if (cancellationToken.IsCancellationRequested) return null;
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);

        var effectiveMaxBytes = (long)Math.Min(maxBytes, MaxTurnCopyBytes);
        var upper = new SessionContentTimelinePosition(throughCommitPosition, throughEventIndex);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var segments = new List<(SessionContentTimelinePosition Pos, string Text)>();
        long totalBytes = 0;

        void TryAdd(string did, SessionContentTimelinePosition pos, string text)
        {
            if (!seenIds.Add(did)) return;
            var bytes = Encoding.UTF8.GetByteCount(text);
            var separator = segments.Count == 0 ? 0L : 2L;
            if (totalBytes + separator + bytes > effectiveMaxBytes)
                throw new SessionContentStoreException(SessionContentErrorCategory.BudgetExceeded,
                                                       $"Turn copy text exceeds the {effectiveMaxBytes:N0}-byte budget.");
            totalBytes += separator + bytes;
            segments.Add((pos, text));
        }

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = readTx;
            cmd.CommandText = runId is not null ? ReadTurnCopyForRunSql : ReadTurnCopyForTurnSql;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$tid", turnId);
            if (runId is not null) cmd.Parameters.AddWithValue("$rid", runId);
            cmd.Parameters.AddWithValue("$upper", throughCommitPosition);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (cancellationToken.IsCancellationRequested) return null;
                var pos = new SessionContentTimelinePosition(reader.GetInt64(1), reader.GetInt32(2));
                if (pos.CompareTo(upper) > 0) continue;
                var did = reader.GetString(0);
                if (seenIds.Contains(did)) continue;
                EnsureDisplayBodyScopeOrThrow(reader.IsDBNull(6) ? null : reader.GetString(6), did);
                var kind = reader.GetString(3);
                var byteLen = reader.IsDBNull(5) ? 0L : reader.GetInt64(5);
                if (byteLen == 0) continue;

                if (kind == "process")
                {
                    if (byteLen <= effectiveMaxBytes - totalBytes)
                    {
                        var body = reader.IsDBNull(4) ? null : StrictUtf8.GetString(reader.GetFieldValue<byte[]>(4));
                        if (string.IsNullOrWhiteSpace(body)) continue;
                        TryAdd(did, pos, body!);
                    }
                    else
                    {
                        // 超剩余预算的 process 先按分块字节验证是否纯空白（排除语义优先），非纯空白立即拒绝而不物化正文。
                        if (IsBodyAllWhitespace(connection, readTx, sessionId, did)) continue;
                        throw new SessionContentStoreException(SessionContentErrorCategory.BudgetExceeded,
                                                               $"Turn copy text exceeds the {effectiveMaxBytes:N0}-byte budget.");
                    }
                }
                else
                {
                    var separator = segments.Count == 0 ? 0L : 2L;
                    if (totalBytes + separator + byteLen > effectiveMaxBytes)
                        throw new SessionContentStoreException(SessionContentErrorCategory.BudgetExceeded,
                                                               $"Turn copy text exceeds the {effectiveMaxBytes:N0}-byte budget.");
                    var body = reader.IsDBNull(4) ? null : StrictUtf8.GetString(reader.GetFieldValue<byte[]>(4));
                    if (string.IsNullOrEmpty(body)) continue;
                    TryAdd(did, pos, body);
                }
            }
        }

        if (unflushedSegments is not null)
        {
            foreach (var seg in unflushedSegments)
            {
                if (cancellationToken.IsCancellationRequested) return null;
                if (!string.Equals(seg.TurnId, turnId, StringComparison.Ordinal)) continue;
                if (runId is not null && !string.Equals(seg.RunId, runId, StringComparison.Ordinal)) continue;
                if (seg.Position.CompareTo(upper) > 0) continue;
                if (seg.Kind is not ("process" or "final")) continue;
                if (seg.Kind == "process" && string.IsNullOrWhiteSpace(seg.BodyText)) continue;
                if (string.IsNullOrEmpty(seg.BodyText)) continue;
                TryAdd(seg.DisplayEntryId, seg.Position, seg.BodyText);
            }
        }

        return string.Join("\n\n", segments.OrderBy(s => s.Pos).Select(s => s.Text));
    }

    /// <summary>
    ///     <para>读取严格续聊恢复快照：仅返回 <c>complete_protocol_boundary</c> 内的完整消息及未确认副作用调用。</para>
    ///     <para>Reads the strict resume snapshot containing only messages inside <c>complete_protocol_boundary</c> and unsettled side-effect calls.</para>
    /// </summary>
    internal static SessionContentStrictResumeSnapshot ReadStrictResumeSnapshot(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId)
    {
        using var ownedTx = tx is null ? connection.BeginTransaction(deferred: true) : null;
        var readTx = tx ?? ownedTx;
        EnsureSessionReadable(connection, readTx, sessionId);

        string workspaceRoot;
        string initialModelId;
        long   lastCommitPos;
        int    completeBoundary;
        long   ackPos;
        string? activeRunId;

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = readTx;
            cmd.CommandText = """
                SELECT workspace_root, initial_model_id, last_commit_position,
                       complete_protocol_boundary, acknowledged_through_commit_position, active_run_id
                FROM session
                WHERE session_id = $sid;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Session '{sessionId}' does not exist.");
            workspaceRoot    = reader.GetString(0);
            initialModelId   = reader.GetString(1);
            lastCommitPos    = reader.GetInt64(2);
            completeBoundary = reader.GetInt32(3);
            ackPos           = reader.GetInt64(4);
            activeRunId      = reader.IsDBNull(5) ? null : reader.GetString(5);
        }

        using (var ledgerCmd = connection.CreateCommand())
        {
            ledgerCmd.Transaction = readTx;
            ledgerCmd.CommandText = "SELECT COALESCE(MAX(commit_position), 0), COUNT(*) FROM commit_batch WHERE session_id = $sid;";
            ledgerCmd.Parameters.AddWithValue("$sid", sessionId);
            using var ledgerReader = ledgerCmd.ExecuteReader();
            ledgerReader.Read();
            if (ledgerReader.GetInt64(0) != lastCommitPos || ledgerReader.GetInt64(1) != lastCommitPos)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Session '{sessionId}' last_commit_position ({lastCommitPos}) diverges from commit_batch ledger.");
        }

        if (completeBoundary < 0 || ackPos < 0 || ackPos > lastCommitPos)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Session '{sessionId}' has invalid boundary/ack watermark ({completeBoundary}, {ackPos}, {lastCommitPos}).");

        // 核对 session.acknowledged_through_commit_position 与权威 inspection_acknowledgement 一致。
        using (var ackCmd = connection.CreateCommand())
        {
            ackCmd.Transaction = readTx;
            ackCmd.CommandText = """
                SELECT COALESCE(MAX(acknowledged_through_commit_position), 0)
                FROM inspection_acknowledgement
                WHERE session_id = $sid;
                """;
            ackCmd.Parameters.AddWithValue("$sid", sessionId);
            var authAckPos = Convert.ToInt64(ackCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (authAckPos != ackPos)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session '{sessionId}' acknowledged_through_commit_position ({ackPos}) diverges from inspection_acknowledgement ({authAckPos}).");
        }

        // 读取 session.recovered 恢复窗口，用于过滤已被逻辑回退的物理协议行。
        var recoveryWindows = new List<(long RecoveryCommitPos, int RewoundBoundary)>();
        using (var winCmd = connection.CreateCommand())
        {
            winCmd.Transaction = readTx;
            winCmd.CommandText = """
                SELECT commit_position, payload_json
                FROM session_control_event
                WHERE session_id = $sid AND event_kind = 'audit'
                ORDER BY commit_position ASC, event_index ASC;
                """;
            winCmd.Parameters.AddWithValue("$sid", sessionId);
            using var wr = winCmd.ExecuteReader();
            while (wr.Read())
            {
                var json = wr.GetString(1);
                if (!json.Contains("session.recovered", StringComparison.Ordinal)) continue;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("event", out var ev) &&
                    ev.GetString() == "session.recovered" &&
                    doc.RootElement.TryGetProperty("rewoundBoundary", out var rb) &&
                    int.TryParse(rb.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
                {
                    recoveryWindows.Add((wr.GetInt64(0), bound));
                }
            }
        }

        var partsByMessage = new Dictionary<string, List<SessionContentProtocolPartSnapshot>>(StringComparer.Ordinal);
        using (var partCmd = connection.CreateCommand())
        {
            partCmd.Transaction = readTx;
            partCmd.CommandText = StrictResumePartsSql;
            partCmd.Parameters.AddWithValue("$sid", sessionId);
            partCmd.Parameters.AddWithValue("$boundary", completeBoundary);
            using var reader = partCmd.ExecuteReader();
            while (reader.Read())
            {
                var mid = reader.GetString(0);
                var partIndex = reader.GetInt32(1);
                if (!partsByMessage.TryGetValue(mid, out var list))
                    partsByMessage[mid] = list = [];
                if (partIndex != list.Count)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Protocol message '{mid}' has missing part content or non-contiguous part_index at {partIndex}.");

                var partKind = reader.GetString(2);
                var sourceScope = reader.IsDBNull(14) ? null : reader.GetString(14);
                var bodyText = reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3);
                string? outToolCallId;
                string? outToolName;

                if (partKind == "tool_call_declaration")
                {
                    // 声明必须存在所属 tool_call 事实行（即使外键被外部关闭也不能把丢失事实洗成普通正文）。
                    if (reader.IsDBNull(16))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Tool declaration part '{mid}' at {partIndex} has no associated tool_call fact row.");

                    var rawPartContentId = reader.IsDBNull(15) ? null : reader.GetString(15);
                    var factArgsContentId = reader.IsDBNull(11) ? null : reader.GetString(11);
                    var partToolCallId = reader.IsDBNull(9) ? null : reader.GetString(9);
                    var partToolName = reader.IsDBNull(10) ? null : reader.GetString(10);
                    var factCallId = reader.GetString(17);
                    var factToolName = reader.GetString(18);

                    // p.content_id 为 NULL 时委托给事实参数引用；非 NULL 时必须与事实参数引用完全相同，禁止跨调用串换。
                    if (rawPartContentId is not null &&
                        !string.Equals(rawPartContentId, factArgsContentId, StringComparison.Ordinal))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Tool declaration part '{mid}' at {partIndex} content ref '{rawPartContentId}' diverges from tool_call arguments ref '{factArgsContentId ?? "(null)"}'.");

                    // DDL 允许分段上的 tool_call_id/tool_name 省略为 NULL；非 NULL 时须与所属事实精确一致。
                    if (partToolCallId is not null && !string.Equals(partToolCallId, factCallId, StringComparison.Ordinal))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Tool declaration part '{mid}' tool_call_id '{partToolCallId}' does not match tool_call call_id '{factCallId}'.");
                    if (partToolName is not null && !string.Equals(partToolName, factToolName, StringComparison.Ordinal))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Tool declaration part '{mid}' tool_name '{partToolName}' does not match tool_call tool_name '{factToolName}'.");

                    if (factArgsContentId is null)
                    {
                        // 契约允许工具参数本身为 NULL：仅当正文/长度/SHA/来源域也全为 NULL 时按缺失参数原样恢复。
                        if (bodyText is not null || !reader.IsDBNull(12) || !reader.IsDBNull(13) || sourceScope is not null)
                            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                                   $"Tool declaration part '{mid}' has inconsistent content columns for NULL arguments ref.");
                    }
                    else
                    {
                        if (bodyText is null || reader.IsDBNull(12))
                            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                                   $"Protocol message '{mid}' has missing part content or non-contiguous part_index at {partIndex}.");
                        EnsureResumePartScopeAllowed(partKind, sourceScope, mid);
                        VerifyResumePartBodyIntegrity(bodyText, reader.GetInt64(12), reader.GetString(13), factArgsContentId);
                    }

                    outToolCallId = factCallId;
                    outToolName = factToolName;
                }
                else
                {
                    if (bodyText is null || reader.IsDBNull(11) || reader.IsDBNull(12))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Protocol message '{mid}' has missing part content or non-contiguous part_index at {partIndex}.");
                    EnsureResumePartScopeAllowed(partKind, sourceScope, mid);
                    VerifyResumePartBodyIntegrity(bodyText, reader.GetInt64(12), reader.GetString(13), reader.GetString(11));
                    outToolCallId = reader.IsDBNull(9) ? null : reader.GetString(9);
                    outToolName = reader.IsDBNull(10) ? null : reader.GetString(10);
                }

                list.Add(new SessionContentProtocolPartSnapshot(
                    partIndex,
                    partKind,
                    bodyText is null ? null : StrictUtf8.GetString(bodyText),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    outToolCallId,
                    outToolName)
                {
                    SourceScope = sourceScope
                });
            }
        }

        var messages = new List<SessionContentProtocolMessageSnapshot>();
        var physicalCount = 0;
        var createdCommitPosByMessageId = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var cposCmd = connection.CreateCommand())
        {
            cposCmd.Transaction = readTx;
            cposCmd.CommandText = """
                SELECT message_id, created_commit_pos
                FROM protocol_message
                WHERE session_id = $sid AND protocol_index < $boundary;
                """;
            cposCmd.Parameters.AddWithValue("$sid", sessionId);
            cposCmd.Parameters.AddWithValue("$boundary", completeBoundary);
            using var cr = cposCmd.ExecuteReader();
            while (cr.Read()) createdCommitPosByMessageId[cr.GetString(0)] = cr.GetInt64(1);
        }

        using (var msgCmd = connection.CreateCommand())
        {
            msgCmd.Transaction = readTx;
            msgCmd.CommandText = StrictResumeMessagesSql;
            msgCmd.Parameters.AddWithValue("$sid", sessionId);
            msgCmd.Parameters.AddWithValue("$boundary", completeBoundary);
            using var reader = msgCmd.ExecuteReader();
            while (reader.Read())
            {
                var mid = reader.GetString(0);
                var protocolIndex = reader.GetInt32(1);
                if (protocolIndex != physicalCount || !partsByMessage.TryGetValue(mid, out var parts) || parts.Count == 0)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Strict resume boundary {completeBoundary} has missing protocol message or part at index {protocolIndex} ({mid}).");
                physicalCount++;

                // 先校验物理序号连续，再过滤已被 session.recovered 回退窗口覆盖的逻辑回退行。
                var createdPos = createdCommitPosByMessageId.TryGetValue(mid, out var cp) ? cp : 0L;
                var rewound = false;
                foreach (var (recPos, bound) in recoveryWindows)
                    if (recPos > createdPos && protocolIndex >= bound)
                    {
                        rewound = true;
                        break;
                    }
                if (rewound) continue;

                messages.Add(new SessionContentProtocolMessageSnapshot(
                    mid,
                    protocolIndex,
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    parts));
            }
        }

        if (physicalCount != completeBoundary)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Strict resume expected {completeBoundary} boundary messages but found {physicalCount}; refusing silent truncation.");

        var corruptedTools = ScalarCountWhere(connection, readTx,
            "SELECT COUNT(*) FROM tool_call WHERE session_id = $sid AND outcome = 'Corrupted';", sessionId);
        if (corruptedTools > 0)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Session '{sessionId}' contains {corruptedTools} Corrupted tool projection row(s).");

        // 核对 tool_call 与不可变 tool_call_event 一致（反洗白）。
        var authToolEvents = SessionContentIncrementalStore.ReadAuthoritativeToolEventSummaries(connection, readTx, sessionId);
        using (var tcCmd = connection.CreateCommand())
        {
            tcCmd.Transaction = readTx;
            tcCmd.CommandText = """
                SELECT run_id, invocation_id, side_effects, outcome, last_outcome_commit_position
                FROM tool_call
                WHERE session_id = $sid;
                """;
            tcCmd.Parameters.AddWithValue("$sid", sessionId);
            using var tr = tcCmd.ExecuteReader();
            while (tr.Read())
            {
                var rid     = tr.GetString(0);
                var iid     = tr.GetString(1);
                var se      = tr.GetInt32(2) == 1;
                var outcome = tr.GetString(3);
                var lastPos = tr.GetInt64(4);
                if (!authToolEvents.TryGetValue((rid, iid), out var auth) ||
                    !string.Equals(auth.LatestOutcomeAfter, outcome, StringComparison.Ordinal) ||
                    lastPos != auth.LatestCommitPosition ||
                    (auth.SawPrepared && se != auth.PreparedSideEffects) ||
                    (!auth.SawPrepared && se) ||
                    (se && string.Equals(outcome, "ConfirmedResult", StringComparison.Ordinal) && !auth.SawIntentCommitted))
                {
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool call ({rid}, {iid}) projection diverges from immutable tool_call_event ledger.");
                }
            }
        }

        var unsettled = new List<string>();
        using (var unkCmd = connection.CreateCommand())
        {
            unkCmd.Transaction = readTx;
            unkCmd.CommandText = StrictResumeUnsettledUnknownSql;
            unkCmd.Parameters.AddWithValue("$sid", sessionId);
            unkCmd.Parameters.AddWithValue("$ackPos", ackPos);
            using var reader = unkCmd.ExecuteReader();
            while (reader.Read())
                unsettled.Add(reader.GetString(0));
        }

        // 纳入未确认的 Unknown 宿主图片预读观察阻断（复用权威实现，查询真实 event_kind = 'image-observation'）。
        unsettled.AddRange(
            SessionContentIncrementalStore.ReadUnacknowledgedHostMcpObservations(connection, readTx, sessionId, ackPos));

        return new SessionContentStrictResumeSnapshot(
            sessionId, workspaceRoot, initialModelId, lastCommitPos,
            completeBoundary, ackPos, activeRunId, messages, unsettled);
    }

    /// <summary>
    ///     <para>执行 <c>EXPLAIN QUERY PLAN</c> 并返回详细计划行，用于索引命中验证。</para>
    ///     <para>Executes <c>EXPLAIN QUERY PLAN</c> and returns detail rows for index verification.</para>
    /// </summary>
    internal static IReadOnlyList<string> ExplainQueryPlan(
        SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var lines = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            lines.Add(reader.GetString(3));
        return lines;
    }

    /// <summary>
    ///     <para>同一会话快照内按需定位图片，只保留主键、长度和附件数量。</para>
    ///     <para>Locates images lazily within one session snapshot, retaining only keys, lengths and attachment counts.</para>
    /// </summary>
    internal sealed class ImageLocations(string sessionId)
    {
        private Dictionary<string, (string ContentId, long Bytes, int AttachmentCount)>? _locations;

        internal (string ContentId, long Bytes, int AttachmentCount) Get(string inputId) =>
            _locations is not null && _locations.TryGetValue(inputId, out var location)
                ? location
                : throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Missing image metadata for '{inputId}'.");

        internal SessionContentWindowScope ForCursor(SessionContentWindowScope scope) =>
            scope with { Images = _locations is null ? null : this, ImageReadCancellation = default };

        internal long? WindowBytes(SqliteCommand command, SqliteDataReader reader, CancellationToken token)
        {
            long? body = reader.IsDBNull(11) ? null : reader.GetInt64(11);
            if (reader.IsDBNull(25)) return body;
            EnsureLoaded(command.Connection!, command.Transaction, token);
            return (body ?? 0) + Get(reader.GetString(25)).Bytes;
        }

        internal void EnsureLoaded(SqliteConnection connection, SqliteTransaction? tx, CancellationToken token)
        {
            if (_locations is not null) return;
            var locations = new Dictionary<string, (string ContentId, long Bytes, int AttachmentCount)>(StringComparer.Ordinal);
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT substr(source_owner_id,9), content_id, byte_length FROM content_blob
                WHERE session_id=$sid AND source_scope='user_input' AND source_owner_id GLOB 'imgmeta:*'
                """;
            command.Parameters.AddWithValue("$sid", sessionId);
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var id = reader.GetString(0);
                    if (!locations.TryAdd(id, (reader.GetString(1), reader.GetInt64(2), 0)))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                            $"Duplicate image metadata for '{id}'.");
                }
            }
            command.CommandText = "SELECT input_id FROM session_attachment WHERE session_id=$sid";
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var id = reader.GetString(0);
                    if (locations.TryGetValue(id, out var item))
                        locations[id] = (item.ContentId, item.Bytes, item.AttachmentCount + 1);
                }
            }
            _locations = locations;
        }
    }

    private sealed class WindowBudgetAccumulator(int maxItems, int maxBodyBytes, SessionContentWindowScope scope, string sessionId)
    {
        private readonly ImageLocations _images = scope.Images ?? new ImageLocations(sessionId);
        internal SessionContentWindowScope CursorScope => _images.ForCursor(scope);
        public List<SessionContentTimelineEntry> Selected { get; } = new(Math.Min(maxItems, 64));
        public List<SessionContentOversizedBodyItem> Oversized { get; } = [];
        public long UsedBytes { get; private set; }
        public bool HasMore { get; private set; }
        public int RemainingItemSlots => Math.Max(0, maxItems - Selected.Count);

        public void Consume(SqliteCommand cmd)
        {
            // 同批查询正好填满窗口时仍须探测跨批查询是否真的还有行。
            if (HasMore) return;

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
                var byteLength = _images.WindowBytes(cmd, reader, scope.ImageReadCancellation);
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

                var body = reader.IsDBNull(10) ? null : ObserveBody(StrictUtf8.GetString(reader.GetFieldValue<byte[]>(10)));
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
            AppendMetadataRows(eqCmd, maxBodyBytes, list, scope);
        }
        if (list.Count < wanted)
        {
            using var crossCmd = CreateBaseWindowCommand(connection, tx,
                                                         BuildTimelineCrossCommitWindowSql(scope, cmp, isEarlier, includeBodyText: false),
                                                         sessionId, upperCommitPos, scope, wanted - list.Count);
            crossCmd.Parameters.AddWithValue("$bpos", anchorPos.CommitPosition);
            AppendMetadataRows(crossCmd, maxBodyBytes, list, scope);
        }
        return list;
    }

    private static void AppendMetadataRows(
        SqliteCommand cmd, int maxBodyBytes, List<(SessionContentTimelineEntry, long?)> list, SessionContentWindowScope scope)
    {
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            EnsureDisplayBodyScopeOrThrow(reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetString(0));
            var byteLength = scope.Images!.WindowBytes(cmd, reader, scope.ImageReadCancellation);
            var omitted = byteLength is { } len && len > maxBodyBytes;
            list.Add((CreateWindowEntry(reader, null, omitted), byteLength));
        }
    }

    private static bool ScalarExists(
        SqliteConnection connection, SqliteTransaction? tx, string sql, string sessionId,
        params (string Name, object Value)[] extra)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        foreach (var (name, value) in extra) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar() is not null;
    }

    private static SessionContentTimelineEntry CreateWindowEntry(SqliteDataReader reader, string? bodyText, bool omitted)
    {
        using var prepared = reader.IsDBNull(24) ? null : JsonDocument.Parse(reader.GetString(24));
        string? Field(string key) =>
            prepared is not null && prepared.RootElement.TryGetProperty(key, out var value) ? value.GetString() : null;
        using var paths = Field("targetPaths") is { } json ? JsonDocument.Parse(json) : null;
        return new SessionContentTimelineEntry(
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
            HasReasoning = reader.GetInt32(13) == 1,
            BusinessSucceeded = reader.IsDBNull(15) ? null : reader.GetBoolean(15),
            CallId = reader.IsDBNull(16) ? null : reader.GetString(16),
            ToolName = reader.IsDBNull(17) ? null : reader.GetString(17),
            Capability = reader.IsDBNull(18) ? null : reader.GetString(18),
            Approval = !reader.IsDBNull(19) && reader.GetString(19) == "ExplicitlyDenied" &&
                       (reader.IsDBNull(20) || reader.GetString(20) == "denied") ? "Denied" :
                !reader.IsDBNull(20) ? reader.GetString(20) : null,
            NotStartedReason = reader.IsDBNull(21) ? null : reader.GetString(21),
            PreparationError = reader.IsDBNull(22) ? null : reader.GetString(22),
            HasArguments = reader.GetInt32(23) == 1,
            McpServerId = reader.IsDBNull(26) ? null : reader.GetString(26),
            McpOriginalToolName = reader.IsDBNull(27) ? null : reader.GetString(27),
            ImageInputId = reader.IsDBNull(25) ? null : reader.GetString(25),
            PreparationSummary = Field("summary"),
            ExecutionPolicy = Field("executionPolicy"),
            TargetPaths = paths?.RootElement.EnumerateArray().Select(path => path.GetString()!).ToArray(),
            ExitCode = reader.IsDBNull(28) ? null : reader.GetInt32(28),
            TimedOut = !reader.IsDBNull(29) && reader.GetBoolean(29),
            OutputTruncated = !reader.IsDBNull(30) && reader.GetBoolean(30),
            OutputIncomplete = !reader.IsDBNull(31) && reader.GetBoolean(31),
            OutputWarning = reader.IsDBNull(32) ? null : reader.GetString(32)
        };
    }

    private static void FillSelectedBodiesInBatches(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId,
        List<SessionContentTimelineEntry> selected, string excludeAlreadyLoadedId, int maxBodyBytes)
    {
        var ids = new List<string>();
        foreach (var entry in selected)
            if (!entry.IsBodyOmittedDueToBudget &&
                !(entry.Kind == "tool" && entry.ToolOutcome is (SessionContentToolOutcome.Pending or SessionContentToolOutcome.KnownNotStarted)) &&
                !string.Equals(entry.DisplayEntryId, excludeAlreadyLoadedId, StringComparison.Ordinal))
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

    private static bool IsBodyAllWhitespace(
        SqliteConnection connection, SqliteTransaction? tx, string sessionId, string displayEntryId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = BuildReadBodyChunkSql();
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$did", displayEntryId);
        var offsetParam = cmd.Parameters.AddWithValue("$byteOffset", 1L);
        cmd.Parameters.AddWithValue("$chunkBytes", BodySliceChunkBytes);

        var decoder = Encoding.UTF8.GetDecoder();
        var charBuffer = new char[BodySliceChunkBytes];
        long byteOffset = 1;
        while (true)
        {
            offsetParam.Value = byteOffset;
            var chunk = cmd.ExecuteScalar() as byte[];
            if (chunk is null || chunk.Length == 0) return true;
            byteOffset += chunk.Length;
            var isLastChunk = chunk.Length < BodySliceChunkBytes;
            decoder.Convert(chunk, 0, chunk.Length, charBuffer, 0, charBuffer.Length, isLastChunk,
                            out _, out var charsDecoded, out _);
            for (var i = 0; i < charsDecoded; i++)
                if (!char.IsWhiteSpace(charBuffer[i]))
                    return false;
        }
    }

    internal static string ReadStoreIdentity(SqliteConnection connection, SqliteTransaction? tx)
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

    internal static long ReadLastCommitPosition(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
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

    internal static void EnsureSessionReadable(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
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

    private static long ScalarCountWhere(SqliteConnection connection, SqliteTransaction? tx, string sql, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     <para>
    ///         合并历史补读与实时增量的同一条目版本：校验不可变归属、拒绝版本/位置方向矛盾与终态降级，
    ///         同版本区分预算省略与真实正文并双向保留已加载正文，绝不以旧版本正文回填新版本。
    ///     </para>
    ///     <para>
    ///         Reconciles historical backfill with a live row version: validates immutable ownership, rejects contradictory
    ///         version/position pairs and terminal downgrades, merges loaded vs budget-omitted bodies bidirectionally at the same
    ///         version, and never backfills a newer version from an older version's body.
    ///     </para>
    /// </summary>
    internal static SessionContentTimelineEntry ReconcileEntry(SessionContentTimelineEntry existing, SessionContentTimelineEntry incoming)
    {
        ArgumentNullException.ThrowIfNull(existing);
        ArgumentNullException.ThrowIfNull(incoming);
        if (!string.Equals(existing.DisplayEntryId, incoming.DisplayEntryId, StringComparison.Ordinal) ||
            existing.FirstPosition != incoming.FirstPosition ||
            !string.Equals(existing.Kind, incoming.Kind, StringComparison.Ordinal) ||
            !string.Equals(existing.TurnId, incoming.TurnId, StringComparison.Ordinal) ||
            !string.Equals(existing.RunId, incoming.RunId, StringComparison.Ordinal) ||
            !string.Equals(existing.InvocationId, incoming.InvocationId, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Cannot reconcile timeline entries with different immutable ownership.");

        if ((incoming.RowVersion > existing.RowVersion && incoming.LastSettledCommitPosition <= existing.LastSettledCommitPosition) ||
            (incoming.RowVersion < existing.RowVersion && incoming.LastSettledCommitPosition >= existing.LastSettledCommitPosition) ||
            (incoming.RowVersion == existing.RowVersion && incoming.LastSettledCommitPosition != existing.LastSettledCommitPosition))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   "Contradictory RowVersion and LastSettledCommitPosition direction.");

        static bool IsTerminal(SessionContentToolOutcome outcome) =>
            outcome is SessionContentToolOutcome.ConfirmedResult or SessionContentToolOutcome.KnownNotStarted;

        if (incoming.RowVersion > existing.RowVersion)
        {
            if (existing.Kind == "tool" && IsTerminal(existing.ToolOutcome) && incoming.ToolOutcome != existing.ToolOutcome)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Higher RowVersion cannot flip terminal outcome '{existing.ToolOutcome}'.");
            return incoming;
        }

        if (incoming.RowVersion < existing.RowVersion)
        {
            if (incoming.Kind == "tool" && IsTerminal(incoming.ToolOutcome) && existing.ToolOutcome != incoming.ToolOutcome)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "Older version terminal outcome contradicts current settled row.");
            return existing;
        }

        if (incoming.ToolOutcome != existing.ToolOutcome || !string.Equals(incoming.Summary, existing.Summary, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   "Conflicting status or summary at identical RowVersion.");

        if (existing.IsBodyOmittedDueToBudget && !incoming.IsBodyOmittedDueToBudget) return incoming;
        if (!existing.IsBodyOmittedDueToBudget && incoming.IsBodyOmittedDueToBudget) return existing;
        if (existing.IsBodyOmittedDueToBudget) return existing;

        if (!string.Equals(incoming.BodyText, existing.BodyText, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   "Conflicting loaded body text at identical RowVersion.");
        return existing;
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

    internal static void EnsureDisplayBodyScopeOrThrow(string? scope, string displayEntryId)
    {
        // NULL 引用/真实缺失不读正文；只有非空正文引用必须落在展示白名单内。
        if (scope is null) return;
        if (!IsDisplayPrimaryScope(scope))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Timeline primary content '{displayEntryId}' has non-display source scope '{scope}'; refusing body read.");
    }

    private static void EnsureResumePartScopeAllowed(string partKind, string? sourceScope, string messageId)
    {
        if (partKind is "text" or "assistant_text_item" or "tool_result")
        {
            if (sourceScope is null || !IsDisplayPrimaryScope(sourceScope))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Protocol text part '{messageId}' ({partKind}) references non-text source scope '{sourceScope ?? "(null)"}'; refusing opaque as plain text.");
            return;
        }

        if (partKind == "tool_call_declaration")
        {
            if (sourceScope != "tool_arguments")
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Tool declaration part '{messageId}' has invalid source scope '{sourceScope ?? "(null)"}'; expected 'tool_arguments'.");
            return;
        }

        if (partKind == "reasoning")
        {
            if (sourceScope != "assistant_reasoning")
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Protocol reasoning part '{messageId}' has invalid source scope '{sourceScope ?? "(null)"}'; expected 'assistant_reasoning'.");
            return;
        }

        if (partKind == "opaque_reasoning")
        {
            if (sourceScope != "protocol_opaque")
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Protocol opaque_reasoning part '{messageId}' has invalid source scope '{sourceScope ?? "(null)"}'; expected 'protocol_opaque'.");
            return;
        }

        if (sourceScope is "protocol_opaque" or "audit_summary")
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Protocol part '{messageId}' ({partKind}) references restricted source scope '{sourceScope}'.");
    }

    private static void VerifyResumePartBodyIntegrity(byte[] actualBytes, long byteLength, string sha256, string contentId)
    {
        var actualSha = Convert.ToHexStringLower(SHA256.HashData(actualBytes));
        if (actualBytes.Length != byteLength || !string.Equals(actualSha, sha256, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Protocol part content blob '{contentId}' failed byte length or SHA-256 verification.");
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
