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
    bool   WasIdempotentReplay,
    int    CanonicalPayloadBytes = 0);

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
        Action<SqliteConnection, SqliteTransaction, long> writeFacts,
        string? legacyBatchId = null)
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
                connection, tx, sessionId, commitId, eventCount, payloadSha, tombstoneAlreadyChecked : true) is { } replayReceipt)
            return replayReceipt;

        var currentHead = ReadAndVerifySessionCommitHead(connection, tx, sessionId);
        return WriteNewBatchCore(connection, tx, sessionId, commitId, eventCount, payloadSha, writtenUtcMs,
                                 checked(currentHead + 1), writeFacts, legacyBatchId);
    }

    /// <summary>
    ///     <para>
    ///         在调用方已于同一 <c>BEGIN IMMEDIATE</c> 事务内完成墓碑与 <c>commit_id</c> 重放检查、并已读取会话行
    ///         <paramref name="verifiedHeadPosition" /> 的前提下写入新批次：仍核对账本尾与头一致后插入提交账本并推进会话头。
    ///         专供 <see cref="SessionContentIncrementalStore.CommitBatchAsync" /> 避免同一事务内重复预检。
    ///     </para>
    ///     <para>
    ///         Writes a new batch after the caller already checked tombstone and commit_id replay and read the session head
    ///         inside the same BEGIN IMMEDIATE transaction; still verifies ledger-tail alignment before inserting and advancing.
    ///     </para>
    /// </summary>
    internal static SessionContentCommitReceipt CommitNewBatchPrecheckedInTransaction(
        SqliteConnection                                  connection,
        SqliteTransaction                                 tx,
        string                                            sessionId,
        string                                            commitId,
        int                                               eventCount,
        string                                            canonicalPayload,
        string                                            payloadSha256,
        long                                              writtenUtcMs,
        long                                              verifiedHeadPosition,
        Action<SqliteConnection, SqliteTransaction, long> writeFacts, bool preserveActivity)
    {
        ArgumentNullException.ThrowIfNull(writeFacts);
        ValidateSessionId(sessionId);
        var ledgerTail = ReadLedgerTailPosition(connection, tx, sessionId);
        if (verifiedHeadPosition != ledgerTail)
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' commit head drift: session.last_commit_position={verifiedHeadPosition} " +
                $"does not match commit_batch tail={ledgerTail}.");

        return WriteNewBatchCore(connection, tx, sessionId, commitId, eventCount, payloadSha256, writtenUtcMs,
                                 checked(verifiedHeadPosition + 1), writeFacts, preserveActivity : preserveActivity);
    }

    /// <summary>
    ///     <para>在事务内为五类权威事件表预留事件槽；无条件拒绝 <c>session_lifecycle</c> 占位槽或未知表名。</para>
    ///     <para>Reserves an event slot inside a transaction for one of the five authoritative fact tables; rejects <c>session_lifecycle</c>.</para>
    /// </summary>
    private const string InsertCommitBatchSql = """
        INSERT INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc, legacy_batch_id)
        VALUES ($sid, $pos, $cid, $cnt, $sha, $utc, $legacy);
        """;

    private const string AdvanceSessionHeadSql = """
        UPDATE session
        SET last_commit_position = $pos, updated_utc = $utc, last_activity_utc = CASE WHEN $preserve THEN last_activity_utc ELSE $utc END
        WHERE session_id = $sid;
        """;

    private const string LedgerTailSql = """
        SELECT commit_position, typeof(commit_position)
        FROM commit_batch
        WHERE session_id = $sid
        ORDER BY commit_position DESC
        LIMIT 1;
        """;

    private static SessionContentCommitReceipt WriteNewBatchCore(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string commitId,
        int eventCount, string payloadSha, long writtenUtcMs, long nextPosition,
        Action<SqliteConnection, SqliteTransaction, long> writeFacts, string? legacyBatchId = null, bool preserveActivity = false)
    {
        var insert = SessionContentCommandCache.Rent(connection, tx, InsertCommitBatchSql,
                                                     "$sid", "$pos", "$cid", "$cnt", "$sha", "$utc", "$legacy");
        insert[0] = sessionId;
        insert[1] = nextPosition;
        insert[2] = commitId;
        insert[3] = eventCount;
        insert[4] = payloadSha;
        insert[5] = writtenUtcMs;
        insert[6] = (object?)legacyBatchId ?? DBNull.Value;
        insert.ExecuteNonQuery();

        var advance = SessionContentCommandCache.Rent(connection, tx, AdvanceSessionHeadSql,
                                                      "$pos", "$utc", "$sid", "$preserve");
        advance[0] = nextPosition;
        advance[1] = writtenUtcMs;
        advance[2] = sessionId;
        advance[3] = preserveActivity ? 1 : 0;
        advance.ExecuteNonQuery();

        writeFacts(connection, tx, nextPosition);
        VerifyBatchSlotsAndFacts(connection, tx, sessionId, nextPosition, eventCount);
        return new SessionContentCommitReceipt(sessionId, commitId, nextPosition, WasIdempotentReplay : false);
    }

    private static long ReadLedgerTailPosition(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var tailCmd = SessionContentCommandCache.Rent(connection, tx, LedgerTailSql, "$sid");
        tailCmd[0] = sessionId;
        using var reader = tailCmd.ExecuteReader();
        if (!reader.Read()) return 0L;

        RequireSqliteInteger(reader.GetString(1), "commit_batch.commit_position");
        return reader.GetInt64(0);
    }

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

        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            INSERT INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
            VALUES ($sid, $pos, $idx, $eid, $tbl);
            """, "$sid", "$pos", "$idx", "$eid", "$tbl");
        cmd[0] = sessionId;
        cmd[1] = commitPosition;
        cmd[2] = eventIndex;
        cmd[3] = eventId;
        cmd[4] = eventTable;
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
    private const string VerifyLedgerAndDirection2Sql = """
        SELECT b.event_count, typeof(b.event_count),
            (SELECT COUNT(*) FROM tool_call_event WHERE session_id = $sid AND commit_position = $pos),
            (SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND commit_position = $pos),
            (SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid AND created_commit_pos = $pos),
            (SELECT COUNT(*) FROM inspection_acknowledgement WHERE session_id = $sid AND commit_position = $pos),
            (SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid AND created_commit_pos = $pos)
        FROM commit_batch b
        WHERE b.session_id = $sid AND b.commit_position = $pos;
        """;

    private const string VerifySlotsWithMatchSql = """
        SELECT s.event_index, typeof(s.event_index), s.event_id, s.event_table,
               CASE s.event_table
                 WHEN 'tool_call_event' THEN (SELECT COUNT(*) FROM tool_call_event f WHERE f.session_id = s.session_id AND f.commit_position = s.commit_position AND f.event_index = s.event_index AND f.event_id = s.event_id)
                 WHEN 'session_control_event' THEN (SELECT COUNT(*) FROM session_control_event f WHERE f.session_id = s.session_id AND f.commit_position = s.commit_position AND f.event_index = s.event_index AND f.event_id = s.event_id)
                 WHEN 'protocol_message' THEN (SELECT COUNT(*) FROM protocol_message f WHERE f.session_id = s.session_id AND f.created_commit_pos = s.commit_position AND f.created_event_index = s.event_index AND f.event_id = s.event_id)
                 WHEN 'inspection_acknowledgement' THEN (SELECT COUNT(*) FROM inspection_acknowledgement f WHERE f.session_id = s.session_id AND f.commit_position = s.commit_position AND f.event_index = s.event_index AND f.event_id = s.event_id)
                 WHEN 'context_checkpoint' THEN (SELECT COUNT(*) FROM context_checkpoint f WHERE f.session_id = s.session_id AND f.created_commit_pos = s.commit_position AND f.created_event_index = s.event_index AND f.event_id = s.event_id)
                 ELSE 0 END
        FROM batch_event_slot s
        WHERE s.session_id = $sid AND s.commit_position = $pos
        ORDER BY s.event_index ASC;
        """;

    internal static void VerifyBatchSlotsAndFacts(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long commitPosition, int? expectedEventCount = null)
    {
        long ledgerEventCount;
        long actualToolEvents, actualControlEvents, actualProtocolMsgs, actualAcks, actualCheckpoints;
        var ledgerCmd = SessionContentCommandCache.Rent(connection, tx, VerifyLedgerAndDirection2Sql, "$sid", "$pos");
        ledgerCmd[0] = sessionId;
        ledgerCmd[1] = commitPosition;
        using (var ledgerReader = ledgerCmd.ExecuteReader())
        {
            if (!ledgerReader.Read())
                throw new SessionStoreDatabaseException(
                    $"Commit batch ({sessionId}, pos={commitPosition}) does not exist in commit_batch.");

            RequireSqliteInteger(ledgerReader.GetString(1), "commit_batch.event_count");
            ledgerEventCount    = ledgerReader.GetInt64(0);
            actualToolEvents    = ledgerReader.GetInt64(2);
            actualControlEvents = ledgerReader.GetInt64(3);
            actualProtocolMsgs  = ledgerReader.GetInt64(4);
            actualAcks          = ledgerReader.GetInt64(5);
            actualCheckpoints   = ledgerReader.GetInt64(6);
        }

        if (ledgerEventCount <= 0)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) has invalid non-positive event_count={ledgerEventCount}.");

        if (expectedEventCount is not null && ledgerEventCount != expectedEventCount.Value)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) ledger event_count={ledgerEventCount} " +
                $"does not match expected {expectedEventCount.Value}.");

        // 不以不可信 ledgerEventCount 预分配容量；单条 SQL 内完成方向 1（槽位 → 事实）逐槽精确匹配计数。
        int expectedToolSlots = 0, expectedControlSlots = 0, expectedProtocolSlots = 0,
            expectedAckSlots = 0, expectedCheckpointSlots = 0;
        var slotCount = 0;
        var slotCmd = SessionContentCommandCache.Rent(connection, tx, VerifySlotsWithMatchSql, "$sid", "$pos");
        slotCmd[0] = sessionId;
        slotCmd[1] = commitPosition;
        using (var reader = slotCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                RequireSqliteInteger(reader.GetString(1), "batch_event_slot.event_index");
                var slotIndex  = reader.GetInt64(0);
                var eventId    = reader.GetString(2);
                var eventTable = reader.GetString(3);
                var matched    = reader.GetInt64(4);

                if (slotIndex != slotCount)
                    throw new SessionStoreDatabaseException(
                        $"Commit batch ({sessionId}, pos={commitPosition}) event_index is not contiguous at expected index {slotCount} (got {slotIndex}).");

                switch (eventTable)
                {
                    case "tool_call_event"            : expectedToolSlots++; break;
                    case "session_control_event"      : expectedControlSlots++; break;
                    case "protocol_message"           : expectedProtocolSlots++; break;
                    case "inspection_acknowledgement" : expectedAckSlots++; break;
                    case "context_checkpoint"         : expectedCheckpointSlots++; break;
                    default :
                        throw new SessionStoreDatabaseException(
                            $"Commit batch ({sessionId}, pos={commitPosition}) slot {slotIndex} uses disallowed event_table '{eventTable}' " +
                            $"(event_id='{eventId}').");
                }

                if (matched != 1)
                    throw new SessionStoreDatabaseException(
                        $"Event slot ({sessionId}, pos={commitPosition}, idx={slotIndex}, table='{eventTable}', id='{eventId}') " +
                        $"matched {matched} authoritative fact row(s); expected exactly 1.");

                slotCount++;
            }
        }

        if (slotCount != ledgerEventCount)
            throw new SessionStoreDatabaseException(
                $"Commit batch ({sessionId}, pos={commitPosition}) declared event_count={ledgerEventCount} " +
                $"but recorded {slotCount} event slot(s).");

        // 方向 2（事实 → 槽位）：核对五类权威表在该批次内的事实行数与槽位计数精确一致。
        RequireBatchFactCount("tool_call_event", actualToolEvents, expectedToolSlots, sessionId, commitPosition);
        RequireBatchFactCount("session_control_event", actualControlEvents, expectedControlSlots, sessionId, commitPosition);
        RequireBatchFactCount("protocol_message", actualProtocolMsgs, expectedProtocolSlots, sessionId, commitPosition);
        RequireBatchFactCount("inspection_acknowledgement", actualAcks, expectedAckSlots, sessionId, commitPosition);
        RequireBatchFactCount("context_checkpoint", actualCheckpoints, expectedCheckpointSlots, sessionId, commitPosition);
    }

    private static void RequireBatchFactCount(
        string tableName, long actual, int expectedCount, string sessionId, long commitPosition)
    {
        if (actual != expectedCount)
            throw new SessionStoreDatabaseException(
                $"Bidirectional slot/fact mismatch for '{tableName}' in batch ({sessionId}, pos={commitPosition}): " +
                $"expected {expectedCount} row(s), found {actual}.");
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
        string            expectedPayloadSha256,
        bool              tombstoneAlreadyChecked = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tx);
        ValidateSessionId(sessionId);

        if (!tombstoneAlreadyChecked && IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' is tombstoned (pending or deleted); replay and commits are prohibited.");

        (long Position, long EventCount, string PayloadSha)? existingBatch = null;
        var lookup = SessionContentCommandCache.Rent(connection, tx, """
            SELECT commit_position, typeof(commit_position), event_count, typeof(event_count), payload_sha256
            FROM commit_batch
            WHERE session_id = $sid AND commit_id = $cid;
            """, "$sid", "$cid");
        lookup[0] = sessionId;
        lookup[1] = commitId;
        using (var reader = lookup.ExecuteReader())
        {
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
        var cmd = SessionContentCommandCache.Rent(connection, tx,
                                                  "SELECT 1 FROM session_tombstone WHERE session_id = $sid LIMIT 1;", "$sid");
        cmd[0] = sessionId;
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
        var headCmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT last_commit_position, typeof(last_commit_position)
            FROM session
            WHERE session_id = $sid;
            """, "$sid");
        headCmd[0] = sessionId;
        using (var reader = headCmd.ExecuteReader())
        {
            if (!reader.Read())
                throw new SessionStoreDatabaseException($"Session '{sessionId}' does not exist.");

            RequireSqliteInteger(reader.GetString(1), "session.last_commit_position");
            sessionHead = reader.GetInt64(0);
        }

        if (sessionHead < 0)
            throw new SessionStoreDatabaseException(
                $"Session '{sessionId}' has invalid negative last_commit_position={sessionHead}.");

        var expectedTail = ReadLedgerTailPosition(connection, tx, sessionId);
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

}
