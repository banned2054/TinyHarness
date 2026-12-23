using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>单次业务批次提交收据，标识分配的提交位置及是否命中幂等重放。</para>
///     <para>Receipt for a business batch commit, recording the assigned commit position and idempotent-replay flag.</para>
/// </summary>
internal sealed record SessionContentCommitReceipt(
    string SessionId,
    string CommitId,
    long   CommitPosition,
    bool   WasIdempotentReplay);

/// <summary>
///     <para>旧 JSONL 源批次的最小风险与确认事实描述，用于确定性来源到 SQLite 目标位置映射。</para>
///     <para>Minimal risk and acknowledgement descriptor of a legacy JSONL source batch for deterministic SQLite position mapping.</para>
/// </summary>
internal sealed record LegacySourceBatchDescriptor(
    long Sequence,
    bool IntroducesUnknownRisk,
    bool HasInspectionAcknowledgement);

/// <summary>
///     <para>单条来源批次映射后的 SQLite 目标批次计划（不补造占位事实）。</para>
///     <para>Planned SQLite target commit position and acknowledgement coverage for one legacy source batch.</para>
/// </summary>
internal sealed record MappedLegacyAckBatchPlan(
    long  SourceSequence,
    long  TargetCommitPosition,
    long? AcknowledgedThroughTargetPosition);

/// <summary>
///     <para>
///         事务内批次提交与双向事件槽校验器：按 <c>(session_id, commit_position)</c> 有界核对提交头与账本尾一致、
///         严格整型列类型、连续槽位下标 <c>0..event_count-1</c> 以及五类权威事实表与 <c>batch_event_slot</c> 的精确双向 1:1 映射；
///         新提交与幂等重放均无条件拒绝仅限测试准备的 <c>session_lifecycle</c> 占位槽。
///     </para>
///     <para>
///         In-transaction batch committer and bidirectional slot/fact verifier: checks session head vs ledger tail
///         alignment without scanning history, strict SQLite integer types, contiguous slot indexes <c>0..event_count-1</c>,
///         and exact bidirectional 1:1 mappings across the five authoritative fact tables bounded to
///         <c>(session_id, commit_position)</c>; unconditionally rejects <c>session_lifecycle</c> slots on commit and replay.
///     </para>
/// </summary>
internal static class SessionContentBatchCommitter
{
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true);

    private static readonly HashSet<string> AllowedAuthoritativeTables = new(StringComparer.Ordinal)
    {
        "tool_call_event",
        "session_control_event",
        "protocol_message",
        "inspection_acknowledgement",
        "context_checkpoint"
    };

    /// <summary>
    ///     <para>
    ///         在 <c>BEGIN IMMEDIATE</c> 写事务内执行一次原子业务批次提交：先校验墓碑阻断与 <c>commit_id</c> 幂等/冲突，
    ///         有界核对提交头与账本尾无断层后分配递增 <c>commit_position</c>，执行 <paramref name="writeFacts" />，
    ///         最后双向核对槽位与权威事实。
    ///     </para>
    ///     <para>
    ///         Executes an atomic business batch commit inside <c>BEGIN IMMEDIATE</c>: verifies tombstones,
    ///         <c>commit_id</c> idempotency/conflict, and session-head vs ledger-tail alignment before allocating the
    ///         next <c>commit_position</c>, invoking <paramref name="writeFacts" />, and verifying slots and facts.
    ///     </para>
    /// </summary>
    internal static SessionContentCommitReceipt CommitBatch(
        SqliteConnection                                  connection,
        string                                            sessionId,
        string                                            commitId,
        int                                               eventCount,
        string                                            canonicalPayload,
        long                                              writtenUtcMs,
        Action<SqliteConnection, SqliteTransaction, long> writeFacts)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var tx = SessionContentDatabase.BeginImmediateTransaction(connection);
        var receipt = CommitBatchInTransaction(
            connection, tx, sessionId, commitId, eventCount, canonicalPayload, writtenUtcMs, writeFacts);
        tx.Commit();
        return receipt;
    }

    /// <summary>
    ///     <para>在调用方已开启的 <c>BEGIN IMMEDIATE</c> 事务内执行批次提交与双向核验。</para>
    ///     <para>Executes a batch commit and bidirectional verification inside a caller-owned <c>BEGIN IMMEDIATE</c> transaction.</para>
    /// </summary>
    internal static SessionContentCommitReceipt CommitBatchInTransaction(
        SqliteConnection                                  connection,
        SqliteTransaction                                 tx,
        string                                            sessionId,
        string                                            commitId,
        int                                               eventCount,
        string                                            canonicalPayload,
        long                                              writtenUtcMs,
        Action<SqliteConnection, SqliteTransaction, long> writeFacts)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(writeFacts);
        ValidateSessionId(sessionId);
        if (string.IsNullOrWhiteSpace(commitId) || commitId.Length > 128)
            throw new SessionStoreDatabaseException($"Invalid CommitId '{commitId}'.");
        if (eventCount <= 0)
            throw new SessionStoreDatabaseException($"eventCount must be positive, got {eventCount}.");
        ArgumentNullException.ThrowIfNull(canonicalPayload);

        var payloadSha = ComputeSha256Hex(canonicalPayload);

        if (IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' is tombstoned (pending or deleted); commits are prohibited.");

        if (TryVerifyExistingBatchReplayInTransaction(
                connection, tx, sessionId, commitId, eventCount, payloadSha) is { } replayReceipt)
            return replayReceipt;

        var currentHead  = ReadAndVerifySessionCommitHead(connection, tx, sessionId);
        var nextPosition = checked(currentHead + 1);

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

        writeFacts(connection, tx, nextPosition);
        VerifyBatchSlotsAndFacts(connection, tx, sessionId, nextPosition, eventCount);
        return new SessionContentCommitReceipt(sessionId, commitId, nextPosition, WasIdempotentReplay : false);
    }

    /// <summary>
    ///     <para>在事务内为五类权威事件表预留事件槽；无条件拒绝 <c>session_lifecycle</c> 占位槽或未知表名。</para>
    ///     <para>Reserves an event slot inside a transaction for one of the five authoritative fact tables; rejects <c>session_lifecycle</c>.</para>
    /// </summary>
    internal static void ReserveEventSlot(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        long commitPosition, int eventIndex, string eventId, string eventTable)
    {
        if (!AllowedAuthoritativeTables.Contains(eventTable))
            throw new SessionStoreDatabaseException(
                $"Event table '{eventTable}' is not an allowed authoritative fact table (session_lifecycle placeholders are prohibited).");
        if (eventIndex < 0)
            throw new SessionStoreDatabaseException($"eventIndex must be non-negative, got {eventIndex}.");
        if (string.IsNullOrWhiteSpace(eventId))
            throw new SessionStoreDatabaseException("eventId cannot be empty.");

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
    ///     <para>
    ///         按 <c>(session_id, commit_position)</c> 有界核验账本整型 <c>event_count</c>、连续槽位下标、
    ///         拒绝 <c>session_lifecycle</c> 以及五类权威事实表与槽位的精确双向 1:1 对应；
    ///         不依据不可信的 <c>event_count</c> 预分配大集合，并严格核验 SQLite 整型类型。
    ///     </para>
    ///     <para>
    ///         Bounded to <c>(session_id, commit_position)</c>, verifies integer ledger <c>event_count</c>, contiguous
    ///         slot indexes, absence of <c>session_lifecycle</c>, and exact bidirectional 1:1 fact mappings without
    ///         pre-allocating collections from untrusted counts or accepting SQLite REAL rounding.
    ///     </para>
    /// </summary>
    internal static void VerifyBatchSlotsAndFacts(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long commitPosition, int? expectedEventCount = null)
    {
        long ledgerEventCount;
        using (var ledgerCmd = connection.CreateCommand())
        {
            ledgerCmd.Transaction = tx;
            ledgerCmd.CommandText = """
                SELECT event_count, typeof(event_count)
                FROM commit_batch
                WHERE session_id = $sid AND commit_position = $pos;
                """;
            ledgerCmd.Parameters.AddWithValue("$sid", sessionId);
            ledgerCmd.Parameters.AddWithValue("$pos", commitPosition);
            using var reader = ledgerCmd.ExecuteReader();
            if (!reader.Read())
                throw new SessionStoreDatabaseException(
                    $"Commit batch ({sessionId}, pos={commitPosition}) does not exist in commit_batch.");

            RequireSqliteInteger(reader.GetString(1), "commit_batch.event_count");
            ledgerEventCount = reader.GetInt64(0);
        }

        if (ledgerEventCount <= 0)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) has invalid non-positive event_count={ledgerEventCount}.");

        if (expectedEventCount is not null && ledgerEventCount != expectedEventCount.Value)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) ledger event_count={ledgerEventCount} " +
                $"does not match expected {expectedEventCount.Value}.");

        // 不以不可信 ledgerEventCount 预分配容量，逐行读取并校验严格整型下标。
        var slots = new List<(long Index, string EventId, string EventTable)>();
        using (var slotCmd = connection.CreateCommand())
        {
            slotCmd.Transaction = tx;
            slotCmd.CommandText = """
                SELECT event_index, typeof(event_index), event_id, event_table
                FROM batch_event_slot
                WHERE session_id = $sid AND commit_position = $pos
                ORDER BY event_index ASC;
                """;
            slotCmd.Parameters.AddWithValue("$sid", sessionId);
            slotCmd.Parameters.AddWithValue("$pos", commitPosition);
            using var reader = slotCmd.ExecuteReader();
            while (reader.Read())
            {
                RequireSqliteInteger(reader.GetString(1), "batch_event_slot.event_index");
                slots.Add((reader.GetInt64(0), reader.GetString(2), reader.GetString(3)));
            }
        }

        if (slots.Count != ledgerEventCount)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) declared event_count={ledgerEventCount} " +
                $"but recorded {slots.Count} event slot(s).");

        var slotCountsByTable = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (slot.Index != i)
                throw new SessionStoreDatabaseException(
                    $"Commit batch ({sessionId}, pos={commitPosition}) event_index is not contiguous at expected index {i} (got {slot.Index}).");

            if (!AllowedAuthoritativeTables.Contains(slot.EventTable))
                throw new SessionStoreDatabaseException(
                    $"Commit batch ({sessionId}, pos={commitPosition}) slot {slot.Index} uses disallowed event_table '{slot.EventTable}' " +
                    $"(event_id='{slot.EventId}').");

            slotCountsByTable[slot.EventTable] = slotCountsByTable.GetValueOrDefault(slot.EventTable) + 1;

            // 方向 1（槽位 → 事实）：每个槽位必须在目标权威事实表中精确匹配 1 行。
            var matched = slot.EventTable switch
            {
                "tool_call_event" => CountMatchingFact(connection, tx,
                    "SELECT COUNT(*) FROM tool_call_event WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "session_control_event" => CountMatchingFact(connection, tx,
                    "SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "protocol_message" => CountMatchingFact(connection, tx,
                    "SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid AND created_commit_pos = $pos AND created_event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "inspection_acknowledgement" => CountMatchingFact(connection, tx,
                    "SELECT COUNT(*) FROM inspection_acknowledgement WHERE session_id = $sid AND commit_position = $pos AND event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                "context_checkpoint" => CountMatchingFact(connection, tx,
                    "SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid AND created_commit_pos = $pos AND created_event_index = $idx AND event_id = $eid;",
                    sessionId, commitPosition, slot.Index, slot.EventId),
                _ => 0
            };

            if (matched != 1)
                throw new SessionStoreDatabaseException(
                    $"Event slot ({sessionId}, pos={commitPosition}, idx={slot.Index}, table='{slot.EventTable}', id='{slot.EventId}') " +
                    $"matched {matched} authoritative fact row(s); expected exactly 1.");
        }

        // 方向 2（事实 → 槽位）：核对五类权威事实表在该批次内没有任何未登记槽位的额外事实行。
        VerifyFactTableBatchCount(connection, tx, sessionId, commitPosition, "tool_call_event", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("tool_call_event"));
        VerifyFactTableBatchCount(connection, tx, sessionId, commitPosition, "session_control_event", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("session_control_event"));
        VerifyFactTableBatchCount(connection, tx, sessionId, commitPosition, "protocol_message", "created_commit_pos",
                                  slotCountsByTable.GetValueOrDefault("protocol_message"));
        VerifyFactTableBatchCount(connection, tx, sessionId, commitPosition, "inspection_acknowledgement", "commit_position",
                                  slotCountsByTable.GetValueOrDefault("inspection_acknowledgement"));
        VerifyFactTableBatchCount(connection, tx, sessionId, commitPosition, "context_checkpoint", "created_commit_pos",
                                  slotCountsByTable.GetValueOrDefault("context_checkpoint"));
    }

    /// <summary>
    ///     <para>
    ///         在已开启的 <c>BEGIN IMMEDIATE</c> 事务内核验已有 <c>commit_id</c> 的公共重放条件：
    ///         核对墓碑阻断、提交头与账本尾一致、严格整型列、事件数与载荷哈希，以及槽位与五类权威事实双向 1:1 对应；
    ///         若 <c>commit_id</c> 尚未存在则返回 <c>null</c>。
    ///     </para>
    ///     <para>
    ///         Shared in-transaction replay verifier inside <c>BEGIN IMMEDIATE</c>: validates tombstones, session-head
    ///         vs ledger-tail alignment, strict integer types, event count, payload digest, and bidirectional slot/fact
    ///         integrity; returns <c>null</c> when <c>commit_id</c> does not exist yet.
    ///     </para>
    /// </summary>
    internal static SessionContentCommitReceipt? TryVerifyExistingBatchReplayInTransaction(
        SqliteConnection  connection,
        SqliteTransaction tx,
        string            sessionId,
        string            commitId,
        int               expectedEventCount,
        string            expectedPayloadSha256)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tx);
        ValidateSessionId(sessionId);

        if (IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' is tombstoned (pending or deleted); replay and commits are prohibited.");

        (long Position, long EventCount, string PayloadSha)? existingBatch = null;
        using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = tx;
            lookup.CommandText = """
                SELECT commit_position, typeof(commit_position), event_count, typeof(event_count), payload_sha256
                FROM commit_batch
                WHERE session_id = $sid AND commit_id = $cid;
                """;
            lookup.Parameters.AddWithValue("$sid", sessionId);
            lookup.Parameters.AddWithValue("$cid", commitId);
            using var reader = lookup.ExecuteReader();
            if (reader.Read())
            {
                RequireSqliteInteger(reader.GetString(1), "commit_batch.commit_position");
                RequireSqliteInteger(reader.GetString(3), "commit_batch.event_count");
                existingBatch = (reader.GetInt64(0), reader.GetInt64(2), reader.GetString(4));
            }
        }

        if (existingBatch is null) return null;

        // 重放同样核对提交头与账本尾一致，拒绝带头尾断层的损坏库通过重放。
        _ = ReadAndVerifySessionCommitHead(connection, tx, sessionId);

        if (existingBatch.Value.EventCount != expectedEventCount ||
            !string.Equals(existingBatch.Value.PayloadSha, expectedPayloadSha256, StringComparison.Ordinal))
            throw new SessionStoreDatabaseException(
                $"CommitId conflict for '{commitId}' in session '{sessionId}': payload or event count mismatch.");

        VerifyBatchSlotsAndFacts(connection, tx, sessionId, existingBatch.Value.Position, expectedEventCount);
        return new SessionContentCommitReceipt(sessionId, commitId, existingBatch.Value.Position, WasIdempotentReplay : true);
    }

    /// <summary>
    ///     <para>
    ///         将连续有序的旧 JSONL 源批次规划为连续的 SQLite 目标批次位置与严格早于本行的确认覆盖上界：
    ///         拒绝任何来源序号断序（分段规划须显式给出 <paramref name="expectedFirstSourceSequence" /> 与
    ///         <paramref name="baseTargetCommitPosition" />）；纯确认批次映射到此前真实已落库前缀末尾（不补造占位事实）；
    ///         无先前真实前缀的确认或同批混有新增未知风险与确认一律拒绝。
    ///     </para>
    ///     <para>
    ///         Plans contiguous legacy JSONL source batches into contiguous SQLite target commit positions with strict
    ///         prior acknowledgement bounds: rejects source sequence gaps (requiring explicit prefix bounds when
    ///         segmented), maps pure-ack batches to the end of the proven prior prefix without fabricating placeholders,
    ///         and rejects acknowledgements without a prior prefix or mixed with new unknown risk in the same batch.
    ///     </para>
    /// </summary>
    internal static IReadOnlyList<MappedLegacyAckBatchPlan> PlanLegacyAcknowledgementPositions(
        IReadOnlyList<LegacySourceBatchDescriptor> sourceBatches,
        long                                       baseTargetCommitPosition = 0,
        long                                       expectedFirstSourceSequence = 1)
    {
        ArgumentNullException.ThrowIfNull(sourceBatches);
        if (baseTargetCommitPosition < 0)
            throw new SessionStoreDatabaseException("baseTargetCommitPosition cannot be negative.");
        if (expectedFirstSourceSequence < 1)
            throw new SessionStoreDatabaseException("expectedFirstSourceSequence must be >= 1.");

        var plans              = new List<MappedLegacyAckBatchPlan>(sourceBatches.Count);
        var expectedSourceSeq  = expectedFirstSourceSequence;
        var currentTargetPos   = baseTargetCommitPosition;

        foreach (var batch in sourceBatches)
        {
            if (batch.Sequence != expectedSourceSeq)
                throw new SessionStoreDatabaseException(
                    $"Legacy source sequence gap or out-of-order batch: expected {expectedSourceSeq}, got {batch.Sequence}.");
            expectedSourceSeq = checked(expectedSourceSeq + 1);

            if (batch.HasInspectionAcknowledgement)
            {
                if (batch.IntroducesUnknownRisk)
                    throw new SessionStoreDatabaseException(
                        $"Unsafe legacy conversion at source sequence {batch.Sequence}: batch introduces new unknown risk alongside an inspection acknowledgement without provable intra-batch coverage.");

                if (currentTargetPos < 1)
                    throw new SessionStoreDatabaseException(
                        $"Unsafe legacy conversion at source sequence {batch.Sequence}: inspection acknowledgement has no prior committed prefix (refusing to fabricate placeholders).");

                var ackTargetPos = checked(currentTargetPos + 1);
                plans.Add(new MappedLegacyAckBatchPlan(
                    batch.Sequence, ackTargetPos, AcknowledgedThroughTargetPosition : currentTargetPos));
                currentTargetPos = ackTargetPos;
            }
            else
            {
                var nextPos = checked(currentTargetPos + 1);
                plans.Add(new MappedLegacyAckBatchPlan(batch.Sequence, nextPos, AcknowledgedThroughTargetPosition : null));
                currentTargetPos = nextPos;
            }
        }

        return plans;
    }

    internal static bool IsSessionTombstoned(SqliteConnection connection, SqliteTransaction? tx, string sessionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM session_tombstone WHERE session_id = $sid LIMIT 1;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return cmd.ExecuteScalar() is not null;
    }

    internal static string ComputeSha256Hex(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(text)));

    internal static void ValidateSessionId(string sessionId)
    {
        if (sessionId is not { Length: 32 } || !sessionId.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            throw new SessionStoreDatabaseException(
                $"Session identifier '{sessionId}' must be 32 lowercase hexadecimal characters.");
    }

    private static long ReadAndVerifySessionCommitHead(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        long sessionHead;
        using (var headCmd = connection.CreateCommand())
        {
            headCmd.Transaction = tx;
            headCmd.CommandText = """
                SELECT last_commit_position, typeof(last_commit_position)
                FROM session
                WHERE session_id = $sid;
                """;
            headCmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = headCmd.ExecuteReader();
            if (!reader.Read())
                throw new SessionStoreDatabaseException($"Session '{sessionId}' does not exist.");

            RequireSqliteInteger(reader.GetString(1), "session.last_commit_position");
            sessionHead = reader.GetInt64(0);
        }

        if (sessionHead < 0)
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' has invalid negative last_commit_position={sessionHead}.");

        // O(log N) 主键尾定位核对：确认 session.last_commit_position 与 commit_batch 账本尾精确一致，无断层。
        long? ledgerTail = null;
        using (var tailCmd = connection.CreateCommand())
        {
            tailCmd.Transaction = tx;
            tailCmd.CommandText = """
                SELECT commit_position, typeof(commit_position)
                FROM commit_batch
                WHERE session_id = $sid
                ORDER BY commit_position DESC
                LIMIT 1;
                """;
            tailCmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = tailCmd.ExecuteReader();
            if (reader.Read())
            {
                RequireSqliteInteger(reader.GetString(1), "commit_batch.commit_position");
                ledgerTail = reader.GetInt64(0);
            }
        }

        var expectedTail = ledgerTail ?? 0L;
        if (sessionHead != expectedTail)
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' commit head drift: session.last_commit_position={sessionHead} does not match commit_batch tail={expectedTail}.");

        return sessionHead;
    }

    private static void RequireSqliteInteger(string sqliteType, string columnName)
    {
        if (!string.Equals(sqliteType, "integer", StringComparison.Ordinal))
            throw new SessionStoreDatabaseException(
                $"Expected SQLite integer storage class for '{columnName}', found '{sqliteType}'.");
    }

    private static long CountMatchingFact(
        SqliteConnection connection, SqliteTransaction tx, string sql,
        string sessionId, long commitPosition, long eventIndex, string eventId)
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

    private static void VerifyFactTableBatchCount(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long commitPosition,
        string tableName, string commitPosColumn, int expectedCount)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT COUNT(*) FROM {tableName} WHERE session_id = $sid AND {commitPosColumn} = $pos;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$pos", commitPosition);
        var actual = Convert.ToInt64(cmd.ExecuteScalar());
        if (actual != expectedCount)
            throw new SessionStoreDatabaseException(
                $"Bidirectional slot/fact mismatch for '{tableName}' in batch ({sessionId}, pos={commitPosition}): " +
                $"expected {expectedCount} row(s), found {actual}.");
    }
}
