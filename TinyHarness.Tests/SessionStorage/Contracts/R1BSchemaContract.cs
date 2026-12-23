using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

public static partial class R1BSchemaContract
{
    /// <summary>
    ///     <para>打开带外键、WAL、FULL 同步与有界忙等待的真实 SQLite 测试连接。</para>
    ///     <para>Opens a real SQLite test connection with foreign keys, WAL, FULL synchronous mode, and bounded busy timeout.</para>
    /// </summary>
    public static SqliteConnection OpenConfiguredConnection(string databasePath, bool enableWal = true)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource     = databasePath,
            Mode           = SqliteOpenMode.ReadWriteCreate,
            Pooling        = false,
            DefaultTimeout = 5
        }.ToString();

        var connection = new SqliteConnection(cs);
        connection.Open();
        ExecuteNonQuery(connection, "PRAGMA foreign_keys = ON;");
        ExecuteNonQuery(connection, "PRAGMA busy_timeout = 5000;");
        if (enableWal && databasePath != ":memory:")
        {
            ExecuteNonQuery(connection, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(connection, "PRAGMA synchronous = FULL;");
        }
        return connection;
    }

    /// <summary>
    ///     <para>
    ///         在真实 SQLite 业务库上执行 v2 → v3 单事务原子升级：先校验 v2 前提且不存在任何已占用的 v3 同名对象，
    ///         再执行 DDL、更新元数据并做深度结构验证；任何失败整事务回滚，不部分推进版本号。
    ///     </para>
    ///     <para>
    ///         Atomically upgrades a real v2 SQLite business database to v3 inside one transaction: verifies v2
    ///         preconditions and absence of pre-existing conflicting v3 objects, applies DDL, updates metadata, and
    ///         validates schema structure deeply; any failure rolls back without partially advancing versions.
    ///     </para>
    /// </summary>
    public static void UpgradeV2ToV3(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var tx = connection.BeginTransaction();
        var currentVersion = ReadMetaString(connection, tx, SessionStoreDatabase.SchemaVersionKey);
        if (currentVersion != "2")
            throw new InvalidOperationException(
                $"Expected v2 business database before upgrading to v3, found schema_version='{currentVersion ?? "(null)"}'.");

        var existingTables   = ReadMasterNames(connection, tx, "table");
        var existingIndexes  = ReadMasterNames(connection, tx, "index");
        var existingTriggers = ReadMasterNames(connection, tx, "trigger");

        var missingV2 = RequiredV2Tables.Where(t => !existingTables.Contains(t)).ToArray();
        if (missingV2.Length > 0)
            throw new InvalidOperationException(
                $"v2 precondition failed: missing required v2 table(s) [{string.Join(",", missingV2)}].");

        var conflictingTables   = V3Tables.Where(existingTables.Contains).ToArray();
        var conflictingIndexes  = V3Indexes.Where(existingIndexes.Contains).ToArray();
        var conflictingTriggers = V3Triggers.Where(existingTriggers.Contains).ToArray();
        if (conflictingTables.Length > 0 || conflictingIndexes.Length > 0 || conflictingTriggers.Length > 0)
            throw new InvalidOperationException(
                $"v2 database already contains conflicting v3 object(s): tables=[{string.Join(",", conflictingTables)}], " +
                $"indexes=[{string.Join(",", conflictingIndexes)}], triggers=[{string.Join(",", conflictingTriggers)}].");

        ExecuteNonQuery(connection, V3UpgradeSql, tx);
        UpsertMeta(connection, tx, SessionStoreDatabase.SchemaVersionKey, TargetSchemaVersion.ToString());
        UpsertMeta(connection, tx, ContentFormatVersionKey, TargetContentFormatVersion.ToString());
        UpsertMeta(connection, tx, ContentCutoverStateKey, "None");

        VerifyV3SchemaStructure(connection, tx);
        tx.Commit();
    }

    /// <summary>
    ///     <para>
    ///         深度核对 v3 业务库结构：完整对象清单、关键表的主键列顺序、复合外键精确列映射、关键唯一索引及其列顺序，
    ///         以及关键不可变与事件槽触发器定义；避免仅凭同名对象把损坏或不兼容结构判为合法。
    ///     </para>
    ///     <para>
    ///         Deeply verifies v3 schema structure: object lists, exact PK column order on core tables, exact composite FK
    ///         column mappings, unique-index flags and column lists, and critical trigger definitions.
    ///     </para>
    /// </summary>
    public static void VerifyV3SchemaStructure(SqliteConnection connection, SqliteTransaction? tx = null)
    {
        var tables   = ReadMasterNames(connection, tx, "table");
        var indexes  = ReadMasterNames(connection, tx, "index");
        var triggers = ReadMasterNames(connection, tx, "trigger");

        var missingV2       = RequiredV2Tables.Where(t => !tables.Contains(t)).ToArray();
        var missingTables   = V3Tables.Where(t => !tables.Contains(t)).ToArray();
        var missingIndexes  = V3Indexes.Where(i => !indexes.Contains(i)).ToArray();
        var missingTriggers = V3Triggers.Where(tr => !triggers.Contains(tr)).ToArray();

        if (missingV2.Length > 0 || missingTables.Length > 0 || missingIndexes.Length > 0 || missingTriggers.Length > 0)
            throw new InvalidOperationException(
                $"v3 schema incomplete: v2Missing=[{string.Join(",", missingV2)}], " +
                $"tables=[{string.Join(",", missingTables)}], indexes=[{string.Join(",", missingIndexes)}], " +
                $"triggers=[{string.Join(",", missingTriggers)}].");

        // 1. 核对关键表的主键列与精确顺序。
        RequirePrimaryKeyColumns(connection, tx, "session", "session_id");
        RequirePrimaryKeyColumns(connection, tx, "commit_batch", "session_id", "commit_position");
        RequirePrimaryKeyColumns(connection, tx, "batch_event_slot", "session_id", "commit_position", "event_index");
        RequirePrimaryKeyColumns(connection, tx, "tool_call", "session_id", "run_id", "invocation_id");
        RequirePrimaryKeyColumns(connection, tx, "tool_call_event", "session_id", "commit_position", "event_index");
        RequirePrimaryKeyColumns(connection, tx, "session_control_event", "session_id", "commit_position", "event_index");
        RequirePrimaryKeyColumns(connection, tx, "timeline_entry", "session_id", "display_entry_id");
        RequirePrimaryKeyColumns(connection, tx, "session_attachment", "session_id", "attachment_id");

        // 2. 核对复合外键精确列映射（不只检查目标表名）。
        RequireCompositeForeignKey(connection, tx, "timeline_entry", "tool_call",
            ("session_id", "session_id"), ("run_id", "run_id"),
            ("invocation_id", "invocation_id"), ("display_entry_id", "display_entry_id"));
        RequireCompositeForeignKey(connection, tx, "tool_call_event", "batch_event_slot",
            ("session_id", "session_id"), ("commit_position", "commit_position"),
            ("event_index", "event_index"), ("event_id", "event_id"));
        RequireCompositeForeignKey(connection, tx, "session_control_event", "batch_event_slot",
            ("session_id", "session_id"), ("commit_position", "commit_position"),
            ("event_index", "event_index"), ("event_id", "event_id"));
        RequireCompositeForeignKey(connection, tx, "protocol_message", "batch_event_slot",
            ("session_id", "session_id"), ("created_commit_pos", "commit_position"),
            ("created_event_index", "event_index"), ("event_id", "event_id"));
        RequireCompositeForeignKey(connection, tx, "inspection_acknowledgement", "batch_event_slot",
            ("session_id", "session_id"), ("commit_position", "commit_position"),
            ("event_index", "event_index"), ("event_id", "event_id"));
        RequireCompositeForeignKey(connection, tx, "context_checkpoint", "batch_event_slot",
            ("session_id", "session_id"), ("created_commit_pos", "commit_position"),
            ("created_event_index", "event_index"), ("event_id", "event_id"));
        RequireCompositeForeignKey(connection, tx, "session_attachment", "session_image_input",
            ("session_id", "session_id"), ("input_id", "input_id"));
        RequireCompositeForeignKey(connection, tx, "content_blob", "session",
            ("session_id", "session_id"));

        // 3. 核对关键唯一索引是否真正唯一且包含预期列。
        RequireUniqueIndex(connection, tx, "timeline_entry", "ux_timeline_tool_invocation",
            "session_id", "run_id", "invocation_id");
        RequireUniqueConstraintColumns(connection, tx, "commit_batch", "session_id", "commit_id");
        RequireUniqueConstraintColumns(connection, tx, "tool_call", "session_id", "run_id", "invocation_id", "display_entry_id");

        // 4. 核对关键触发器 SQL 确实包含核心拦截目标与 RAISE(ABORT。
        RequireTriggerDefinitionContains(connection, tx, "trg_commit_batch_reject_tombstoned_insert", "BEFORE INSERT ON commit_batch", "session_tombstone", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_control_event_no_update", "BEFORE UPDATE ON session_control_event", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_protocol_message_slot_match", "BEFORE INSERT ON protocol_message", "protocol_message", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_protocol_message_no_update", "BEFORE UPDATE ON protocol_message", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_inspection_ack_slot_match", "BEFORE INSERT ON inspection_acknowledgement", "inspection_acknowledgement", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_context_checkpoint_slot_match", "BEFORE INSERT ON context_checkpoint", "context_checkpoint", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_context_checkpoint_immutable_identity", "BEFORE UPDATE ON context_checkpoint", "NEW.event_id IS NOT OLD.event_id", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_tool_call_immutable_identity", "BEFORE UPDATE ON tool_call", "NEW.invocation_id IS NOT OLD.invocation_id", "RAISE(ABORT");
        RequireTriggerDefinitionContains(connection, tx, "trg_timeline_entry_immutable_identity", "BEFORE UPDATE ON timeline_entry", "NEW.display_entry_id IS NOT OLD.display_entry_id", "RAISE(ABORT");
    }

    /// <summary>
    ///     <para>
    ///         在真实 SQLite 事务内执行完整业务批次提交：必须显式提供 <paramref name="writeEvents" /> 写入事件槽与对应权威事实，
    ///         提交前双向核对事件槽连续性（0..event_count-1）与五类权威事实表的精确 1:1 映射，禁止使用仅限测试准备的
    ///         <c>session_lifecycle</c> 占位槽；任何失败整事务回滚。
    ///     </para>
    ///     <para>
    ///         Executes a complete atomic business batch commit in real SQLite: requires explicit <paramref name="writeEvents" />
    ///         to populate event slots and authoritative facts, bidirectionally verifying contiguous slots (0..event_count-1)
    ///         and exact 1:1 fact mappings across the five authoritative event tables while rejecting test-only
    ///         <c>session_lifecycle</c> placeholder slots; any failure rolls back completely.
    ///     </para>
    /// </summary>
    public static ContractCommitReceipt CommitBatchIdempotently(
        SqliteConnection                                  connection,
        string                                            sessionId,
        string                                            commitId,
        int                                               eventCount,
        string                                            canonicalPayload,
        long                                              writtenUtcMs,
        Action<SqliteConnection, SqliteTransaction, long> writeEvents) =>
        CommitBatchCore(connection, sessionId, commitId, eventCount, canonicalPayload, writtenUtcMs,
                        writeEvents, allowTestLifecyclePlaceholder : false);

    /// <summary>
    ///     <para>
    ///         仅用于测试数据准备的生命周期批次种子辅助：显式登记测试专用 <c>session_lifecycle</c> 占位槽，
    ///         与完整业务提交入口 <see cref="CommitBatchIdempotently" /> 严格隔离。
    ///     </para>
    ///     <para>
    ///         Test-setup-only lifecycle batch seeder: explicitly reserves test-only <c>session_lifecycle</c> placeholder
    ///         slots, strictly isolated from the full business commit entry <see cref="CommitBatchIdempotently" />.
    ///     </para>
    /// </summary>
    public static ContractCommitReceipt SeedTestLifecycleBatch(
        SqliteConnection connection,
        string           sessionId,
        string           commitId,
        int              eventCount,
        string           canonicalPayload,
        long             writtenUtcMs) =>
        CommitBatchCore(connection, sessionId, commitId, eventCount, canonicalPayload, writtenUtcMs,
            (c, tx, pos) =>
            {
                for (var i = 0; i < eventCount; i++)
                    ReserveEventSlot(c, tx, sessionId, pos, i, $"{commitId}:lifecycle:{i}", "session_lifecycle");
            },
            allowTestLifecyclePlaceholder : true);

    private static ContractCommitReceipt CommitBatchCore(
        SqliteConnection                                  connection,
        string                                            sessionId,
        string                                            commitId,
        int                                               eventCount,
        string                                            canonicalPayload,
        long                                              writtenUtcMs,
        Action<SqliteConnection, SqliteTransaction, long> writeEvents,
        bool                                              allowTestLifecyclePlaceholder)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(writeEvents);
        if (eventCount <= 0)
            throw new ContractViolationException(ContractErrorKind.IllegalStateTransition, "eventCount must be positive.");
        var payloadSha = ComputeSha256Hex(canonicalPayload);

        using var tx = connection.BeginTransaction();

        if (IsSessionTombstoned(connection, tx, sessionId))
            throw new ContractViolationException(
                ContractErrorKind.InvalidRunLifecycle,
                $"Session '{sessionId}' is tombstoned (pending or deleted); commits are prohibited.");

        (long Position, int EventCount, string PayloadSha)? existingBatch = null;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = tx;
            lookup.CommandText = """
                SELECT commit_position, event_count, payload_sha256
                FROM commit_batch
                WHERE session_id = $sid AND commit_id = $cid;
                """;
            lookup.Parameters.AddWithValue("$sid", sessionId);
            lookup.Parameters.AddWithValue("$cid", commitId);
            using var reader = lookup.ExecuteReader();
            if (reader.Read())
                existingBatch = (reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2));
        }

        if (existingBatch is { } existing)
        {
            if (existing.EventCount != eventCount ||
                !string.Equals(existing.PayloadSha, payloadSha, StringComparison.Ordinal))
                throw new ContractViolationException(
                    ContractErrorKind.DuplicateCommitConflict,
                    $"SQLite commit_batch conflict for CommitId '{commitId}' in session '{sessionId}'.");

            // 同事务核验已有批次的事件槽与事实边界：防止测试准备占位批次通过幂等重放冒充完整业务提交，
            // 且不重新执行 writeEvents 回调、不重复写入任何业务事实。
            VerifyBatchEventSlotsAndFacts(connection, tx, sessionId, existing.Position, existing.EventCount,
                                          allowTestLifecyclePlaceholder);
            tx.Commit();
            return new ContractCommitReceipt(sessionId, commitId, existing.Position, true);
        }

        long nextPosition;
        using (var posCmd = connection.CreateCommand())
        {
            posCmd.Transaction = tx;
            posCmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
            posCmd.Parameters.AddWithValue("$sid", sessionId);
            var scalar = posCmd.ExecuteScalar();
            if (scalar is null or DBNull)
                throw new ContractViolationException(ContractErrorKind.UnknownSessionOrRun,
                                                     $"Session '{sessionId}' does not exist in SQLite.");
            nextPosition = Convert.ToInt64(scalar) + 1;
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc)
                VALUES ($sid, $pos, $cid, $cnt, $sha, $utc);
                """;
            insert.Parameters.AddWithValue("$sid", sessionId);
            insert.Parameters.AddWithValue("$pos", nextPosition);
            insert.Parameters.AddWithValue("$cid", commitId);
            insert.Parameters.AddWithValue("$cnt", eventCount);
            insert.Parameters.AddWithValue("$sha", payloadSha);
            insert.Parameters.AddWithValue("$utc", writtenUtcMs);
            insert.ExecuteNonQuery();
        }

        using (var advance = connection.CreateCommand())
        {
            advance.Transaction = tx;
            advance.CommandText = """
                UPDATE session
                SET last_commit_position = $pos, updated_utc = $utc, last_activity_utc = $utc
                WHERE session_id = $sid;
                """;
            advance.Parameters.AddWithValue("$pos", nextPosition);
            advance.Parameters.AddWithValue("$utc", writtenUtcMs);
            advance.Parameters.AddWithValue("$sid", sessionId);
            advance.ExecuteNonQuery();
        }

        writeEvents(connection, tx, nextPosition);
        VerifyBatchEventSlotsAndFacts(connection, tx, sessionId, nextPosition, eventCount,
                                      allowTestLifecyclePlaceholder);

        tx.Commit();
        return new ContractCommitReceipt(sessionId, commitId, nextPosition, false);
    }

    /// <summary>
    ///     <para>在批提交事务内为权威事件登记唯一事件槽位。</para>
    ///     <para>Reserves a unique event slot inside a batch commit transaction for an authoritative event.</para>
    /// </summary>
    public static void ReserveEventSlot(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        long commitPosition, int eventIndex, string eventId, string eventTable)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
            VALUES ($sid, $pos, $idx, $eid, $tbl);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        cmd.Parameters.AddWithValue("$idx", eventIndex);
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$tbl", eventTable);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    ///     <para>受控删除收尾：仅允许在会话已落 pending 墓碑后，按外键逆序清理业务表行并将墓碑推进至 deleted。</para>
    ///     <para>Controlled deletion cleanup: allowed only after a pending tombstone exists, deleting business rows in reverse FK order and advancing tombstone to deleted.</para>
    /// </summary>
    public static void ExecuteControlledSessionCleanup(SqliteConnection connection, string sessionId, long updatedUtcMs)
    {
        using var tx = connection.BeginTransaction();
        using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
            check.Parameters.AddWithValue("$sid", sessionId);
            var state = check.ExecuteScalar() as string;
            if (state != "pending")
                throw new ContractViolationException(ContractErrorKind.InvalidRunLifecycle,
                                                     $"Controlled cleanup requires a 'pending' tombstone for session '{sessionId}'.");
        }

        string[] deleteOrder =
        [
            "session_control_event",
            "session_attachment",
            "timeline_entry",
            "context_checkpoint_retained_span",
            "context_checkpoint",
            "model_request",
            "inspection_acknowledgement",
            "tool_patch_file",
            "tool_call_event",
            "protocol_message_part",
            "tool_call",
            "protocol_message",
            "session_run",
            "session_turn",
            "session_image_input",
            "content_blob",
            "batch_event_slot",
            "commit_batch",
            "session"
        ];

        foreach (var table in deleteOrder)
        {
            using var del = connection.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {table} WHERE session_id = $sid;";
            del.Parameters.AddWithValue("$sid", sessionId);
            del.ExecuteNonQuery();
        }

        using (var markDeleted = connection.CreateCommand())
        {
            markDeleted.Transaction = tx;
            markDeleted.CommandText = """
                UPDATE session_tombstone SET state = 'deleted', updated_utc = $utc
                WHERE session_id = $sid;
                """;
            markDeleted.Parameters.AddWithValue("$utc", updatedUtcMs);
            markDeleted.Parameters.AddWithValue("$sid", sessionId);
            markDeleted.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public static string ComputeSha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static void ExecuteNonQuery(SqliteConnection connection, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static string? ReadMetaString(SqliteConnection connection, SqliteTransaction? tx, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM store_meta WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static bool IsSessionTombstoned(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_tombstone WHERE session_id = $sid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return cmd.ExecuteScalar() is not null;
    }

    private static void VerifyBatchEventSlotsAndFacts(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long commitPosition, int expectedCount,
        bool allowTestLifecyclePlaceholder)
    {
        var slots = new List<(int Index, string EventId, string EventTable)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT event_index, event_id, event_table FROM batch_event_slot
                WHERE session_id = $sid AND commit_position = $pos
                ORDER BY event_index ASC;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$pos", commitPosition);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) slots.Add((reader.GetInt32(0), reader.GetString(1), reader.GetString(2)));
        }

        if (slots.Count != expectedCount)
            throw new ContractViolationException(
                ContractErrorKind.IllegalStateTransition,
                $"Commit batch ({sessionId}, {commitPosition}) declared event_count={expectedCount} but recorded {slots.Count} event slot(s).");

        var slotCountsByTable = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < expectedCount; i++)
        {
            if (slots[i].Index != i)
                throw new ContractViolationException(
                    ContractErrorKind.IllegalStateTransition,
                    $"Commit batch ({sessionId}, {commitPosition}) event_index is not contiguous at position {i}.");

            var slot = slots[i];
            slotCountsByTable[slot.EventTable] = slotCountsByTable.GetValueOrDefault(slot.EventTable) + 1;

            if (slot.EventTable == "session_lifecycle")
            {
                if (!allowTestLifecyclePlaceholder)
                    throw new ContractViolationException(
                        ContractErrorKind.IllegalStateTransition,
                        $"Full business commit ({sessionId}, pos={commitPosition}) cannot use test-only 'session_lifecycle' placeholder slot '{slot.EventId}'.");
                continue;
            }

            // 方向 1（槽位 → 事实）：每个权威事件槽必须精确对应目标表中的 1 条同身份事实行。
            var matchedRows = slot.EventTable switch
            {
                "tool_call_event" => CountMatchingRows(connection, tx,
                    "SELECT COUNT(*) FROM tool_call_event WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "session_control_event" => CountMatchingRows(connection, tx,
                    "SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "protocol_message" => CountMatchingRows(connection, tx,
                    "SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid AND created_commit_pos = $pos AND created_event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "inspection_acknowledgement" => CountMatchingRows(connection, tx,
                    "SELECT COUNT(*) FROM inspection_acknowledgement WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "context_checkpoint" => CountMatchingRows(connection, tx,
                    "SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid AND created_commit_pos = $pos AND created_event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                _ => 0
            };

            if (matchedRows != 1)
                throw new ContractViolationException(
                    ContractErrorKind.IllegalStateTransition,
                    $"Event slot ({sessionId}, pos={commitPosition}, idx={slot.Index}, table='{slot.EventTable}', id='{slot.EventId}') matched {matchedRows} authoritative fact row(s); expected exactly 1.");
        }

        // 方向 2（事实 → 槽位）：核对五类权威事实表在本批次内没有任何未登记槽位的额外事实行。
        VerifyBatchTableFactCount(connection, tx, sessionId, commitPosition, "tool_call_event", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("tool_call_event"));
        VerifyBatchTableFactCount(connection, tx, sessionId, commitPosition, "session_control_event", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("session_control_event"));
        VerifyBatchTableFactCount(connection, tx, sessionId, commitPosition, "protocol_message", "created_commit_pos",
                                  slotCountsByTable.GetValueOrDefault("protocol_message"));
        VerifyBatchTableFactCount(connection, tx, sessionId, commitPosition, "inspection_acknowledgement", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("inspection_acknowledgement"));
        VerifyBatchTableFactCount(connection, tx, sessionId, commitPosition, "context_checkpoint", "created_commit_pos",
                                  slotCountsByTable.GetValueOrDefault("context_checkpoint"));
    }

    private static long CountMatchingRows(
        SqliteConnection connection, SqliteTransaction tx, string sql,
        string sessionId, long commitPosition, int eventIndex, string eventId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        cmd.Parameters.AddWithValue("$idx", eventIndex);
        cmd.Parameters.AddWithValue("$eid", eventId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void VerifyBatchTableFactCount(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long commitPosition,
        string tableName, string commitPosColumn, int expectedSlotCount)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE session_id = $sid AND {commitPosColumn} = $pos;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        var actualCount = Convert.ToInt64(cmd.ExecuteScalar());
        if (actualCount != expectedSlotCount)
            throw new ContractViolationException(
                ContractErrorKind.IllegalStateTransition,
                $"Bidirectional slot/fact mismatch for '{tableName}' in batch ({sessionId}, pos={commitPosition}): " +
                $"expected {expectedSlotCount} fact row(s) matching reserved slots, found {actualCount}.");
    }

    private static void UpsertMeta(SqliteConnection connection, SqliteTransaction tx, string key, string value)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO store_meta (key, value) VALUES ($key, $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$val", value);
        cmd.ExecuteNonQuery();
    }

    private static void RequirePrimaryKeyColumns(
        SqliteConnection connection, SqliteTransaction? tx, string tableName, params string[] expectedPkCols)
    {
        var pkCols = new List<(int PkOrder, string Name)>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var pk = reader.GetInt32(5);
            if (pk > 0) pkCols.Add((pk, reader.GetString(1)));
        }

        var actual = pkCols.OrderBy(p => p.PkOrder).Select(p => p.Name).ToArray();
        if (!actual.SequenceEqual(expectedPkCols, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"Table '{tableName}' PK mismatch: expected ({string.Join(", ", expectedPkCols)}), got ({string.Join(", ", actual)}).");
    }

    private static void RequireCompositeForeignKey(
        SqliteConnection connection, SqliteTransaction? tx, string tableName, string targetTable,
        params (string From, string To)[] expectedMapping)
    {
        var byFkId = new Dictionary<int, List<(int Seq, string Table, string From, string To)>>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA foreign_key_list({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetInt32(0);
            if (!byFkId.TryGetValue(id, out var list)) byFkId[id] = list = [];
            list.Add((reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        foreach (var group in byFkId.Values)
        {
            if (group.Count == 0 || !string.Equals(group[0].Table, targetTable, StringComparison.Ordinal))
                continue;
            var actual = group.OrderBy(g => g.Seq).Select(g => (g.From, g.To)).ToArray();
            if (actual.SequenceEqual(expectedMapping))
                return;
        }

        var desc = string.Join(", ", expectedMapping.Select(m => $"{m.From}->{m.To}"));
        throw new InvalidOperationException(
            $"Table '{tableName}' is missing exact composite FK to '{targetTable}' ({desc}).");
    }

    private static void RequireUniqueIndex(
        SqliteConnection connection, SqliteTransaction? tx, string tableName, string indexName,
        params string[] expectedCols)
    {
        var foundUnique = false;
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"PRAGMA index_list({tableName});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), indexName, StringComparison.Ordinal))
                {
                    foundUnique = reader.GetInt32(2) == 1;
                    break;
                }
            }
        }

        if (!foundUnique)
            throw new InvalidOperationException($"Index '{indexName}' on '{tableName}' is missing or not UNIQUE.");

        var actualCols = ReadIndexColumns(connection, tx, indexName);
        if (!actualCols.SequenceEqual(expectedCols, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"Unique index '{indexName}' column mismatch: expected ({string.Join(", ", expectedCols)}), got ({string.Join(", ", actualCols)}).");
    }

    private static void RequireUniqueConstraintColumns(
        SqliteConnection connection, SqliteTransaction? tx, string tableName, params string[] expectedCols)
    {
        var uniqueIndexes = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"PRAGMA index_list({tableName});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (reader.GetInt32(2) == 1) uniqueIndexes.Add(reader.GetString(1));
        }

        foreach (var idx in uniqueIndexes)
        {
            if (ReadIndexColumns(connection, tx, idx).SequenceEqual(expectedCols, StringComparer.Ordinal))
                return;
        }

        throw new InvalidOperationException(
            $"Table '{tableName}' is missing UNIQUE constraint over ({string.Join(", ", expectedCols)}).");
    }

    private static string[] ReadIndexColumns(SqliteConnection connection, SqliteTransaction? tx, string indexName)
    {
        var cols = new List<(int Seq, string Name)>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA index_info('{indexName}');";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) cols.Add((reader.GetInt32(0), reader.GetString(2)));
        return cols.OrderBy(c => c.Seq).Select(c => c.Name).ToArray();
    }

    private static void RequireTriggerDefinitionContains(
        SqliteConnection connection, SqliteTransaction? tx, string triggerName, params string[] requiredFragments)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", triggerName);
        var sql = cmd.ExecuteScalar() as string
               ?? throw new InvalidOperationException($"Trigger '{triggerName}' is missing.");

        foreach (var fragment in requiredFragments)
        {
            if (!sql.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Trigger '{triggerName}' definition is missing required clause '{fragment}'.");
        }
    }

    private static HashSet<string> ReadMasterNames(SqliteConnection connection, SqliteTransaction? tx, string type)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = $type;";
        cmd.Parameters.AddWithValue("$type", type);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0));
        return result;
    }
}
