using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.Contracts;

namespace TinyHarness.Tests.SessionStorage.R2A;

/// <summary>
///     <para>
///         验证事务内批次双向槽位/事实校验、提交头与账本尾一致、严格整型校验、单批多 <c>protocol_message</c>、
///         新提交与重放均拒绝 <c>session_lifecycle</c> 占位槽、只追加/不可变触发器、跨会话外键隔离，以及
///         旧 JSONL 确认行映射到 SQLite 严格早于本行位置的正反例。
///     </para>
///     <para>
///         Verifies in-transaction bidirectional slot/fact validation, session-head vs ledger-tail alignment, strict
///         integer type checks, multi-<c>protocol_message</c> batches, <c>session_lifecycle</c> rejection on commit
///         and replay, append-only/immutability triggers, cross-session FK isolation, and real SQLite ack-position
///         mapping positive/negative proofs.
///     </para>
/// </summary>
public sealed class R2ABatchSlotAndAckContractTests
{
    private const string SessionA = "11111111111111111111111111111111";
    private const string SessionB = "22222222222222222222222222222222";

    private static string CreateIsolatedRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r2a-batch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive : true);
    }

    private static void InsertSession(SqliteConnection conn, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session (
                session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
            ) VALUES ($sid, 'C:\ws', 'model-a', 1000, 1000, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    private static long ScalarInt64(SqliteConnection conn, string sql, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Test]
    public async Task CommitBatch_SupportsMultiProtocolMessages_IdempotentReplay_AndRejectsConflictOrBadSlots()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            var callbackCount = 0;
            void WriteTwoMessages(SqliteConnection c, SqliteTransaction tx, long pos)
            {
                callbackCount++;
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-m0", "protocol_message");
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 1, "ev-m1", "protocol_message");
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES
                        ('{SessionA}', 'msg-0', 0, NULL, 'User', {pos}, 0, 'ev-m0'),
                        ('{SessionA}', 'msg-1', 1, NULL, 'Assistant', {pos}, 1, 'ev-m1');
                    """;
                cmd.ExecuteNonQuery();
            }

            await using (var conn = await db.OpenExistingV3Async(CancellationToken.None))
            {
                InsertSession(conn, SessionA);

                var first = SessionContentBatchCommitter.CommitBatch(
                    conn, SessionA, "commit-multi-msg", 2, "payload-2msg", 1001, WriteTwoMessages);
                Assert.That(first.CommitPosition, Is.EqualTo(1));
                Assert.That(first.WasIdempotentReplay, Is.False);
                Assert.That(callbackCount, Is.EqualTo(1));

                var replay = SessionContentBatchCommitter.CommitBatch(
                    conn, SessionA, "commit-multi-msg", 2, "payload-2msg", 1999, WriteTwoMessages);
                Assert.That(replay.CommitPosition, Is.EqualTo(1));
                Assert.That(replay.WasIdempotentReplay, Is.True);
                Assert.That(callbackCount, Is.EqualTo(1));

                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.CommitBatch(
                        conn, SessionA, "commit-multi-msg", 2, "payload-TAMPERED", 2000, WriteTwoMessages));

                // 漏槽拒绝并回滚。
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.CommitBatch(conn, SessionA, "commit-short", 2, "short", 2001, (c, tx, pos) =>
                    {
                        SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-s0", "session_control_event");
                        using var cmd = c.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = $$"""
                            INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                            VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-s0', 'audit', NULL, '{}');
                            """;
                        cmd.ExecuteNonQuery();
                    }));

                // 仅预留槽不写事实拒绝并回滚。
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.CommitBatch(conn, SessionA, "commit-ghost", 1, "ghost", 2002, (c, tx, pos) =>
                    {
                        SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-g0", "session_control_event");
                    }));

                // 错表触发器拒绝并回滚。
                Assert.Throws<SqliteException>(() =>
                    SessionContentBatchCommitter.CommitBatch(conn, SessionA, "commit-wrong-table", 1, "wrong", 2003, (c, tx, pos) =>
                    {
                        SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-w0", "session_control_event");
                        using var cmd = c.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = $"""
                            INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                            VALUES ('{SessionA}', 'msg-bad', 2, NULL, 'User', {pos}, 0, 'ev-w0');
                            """;
                        cmd.ExecuteNonQuery();
                    }));

                Assert.That(ScalarInt64(conn, "SELECT last_commit_position FROM session WHERE session_id = $sid;", SessionA),
                            Is.EqualTo(1L));
            }

            await using (var reopened = await new SessionContentDatabase(root).OpenExistingV3Async(CancellationToken.None))
            {
                Assert.That(ScalarInt64(reopened, "SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid;", SessionA),
                            Is.EqualTo(2L));
                Assert.That(ScalarInt64(reopened, "SELECT COUNT(*) FROM batch_event_slot WHERE session_id = $sid;", SessionA),
                            Is.EqualTo(2L));
            }
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task BatchVerification_RejectsHeadDrift_NonIntegerOrHugeEventCount_DeletedSlotReplay_AndExtraUnslottedFact()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            await using var conn = await db.OpenExistingV3Async(CancellationToken.None);
            InsertSession(conn, SessionA);

            SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-1", 1, "p-1", 1000, (c, tx, pos) =>
            {
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-1", "session_control_event");
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $$"""
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-1', 'audit', NULL, '{}');
                    """;
                cmd.ExecuteNonQuery();
            });

            // 反例 1：提交头 last_commit_position 与账本尾断层（头=5 但账本尾=1）-> 新提交拒绝。
            using (var drift = conn.CreateCommand())
            {
                drift.CommandText = $"UPDATE session SET last_commit_position = 5 WHERE session_id = '{SessionA}';";
                drift.ExecuteNonQuery();
            }

            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-after-drift", 1, "p-drift", 1001, (c, tx, pos) =>
                {
                    SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-d", "session_control_event");
                }));

            // 恢复提交头。
            using (var fixHead = conn.CreateCommand())
            {
                fixHead.CommandText = $"UPDATE session SET last_commit_position = 1 WHERE session_id = '{SessionA}';";
                fixHead.ExecuteNonQuery();
            }

            // 反例 2：删掉已有批次的槽与事实（模拟库损坏）后重放同一 CommitId -> 拒绝。
            using (var dropSlot = conn.CreateCommand())
            {
                dropSlot.CommandText = $"""
                    DELETE FROM session_control_event WHERE session_id = '{SessionA}' AND commit_position = 1;
                    DELETE FROM batch_event_slot WHERE session_id = '{SessionA}' AND commit_position = 1;
                    """;
                dropSlot.ExecuteNonQuery();
            }

            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-1", 1, "p-1", 1002, (_, _, _) => { }));

            // 反例 3：SQLite REAL event_count (1.5) 与超大 event_count (999999999) 均拒绝且不 OOM。
            using (var rawReal = conn.CreateCommand())
            {
                rawReal.CommandText = $"""
                    DROP TRIGGER trg_commit_batch_no_update;
                    UPDATE commit_batch SET event_count = 1.5 WHERE session_id = '{SessionA}' AND commit_position = 1;
                    """;
                rawReal.ExecuteNonQuery();
            }

            using (var tx1 = SessionContentDatabase.BeginImmediateTransaction(conn))
            {
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.VerifyBatchSlotsAndFacts(conn, tx1, SessionA, 1));
            }

            using (var rawHuge = conn.CreateCommand())
            {
                rawHuge.CommandText = $"UPDATE commit_batch SET event_count = 999999999 WHERE session_id = '{SessionA}' AND commit_position = 1;";
                rawHuge.ExecuteNonQuery();
            }

            using (var tx2 = SessionContentDatabase.BeginImmediateTransaction(conn))
            {
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.VerifyBatchSlotsAndFacts(conn, tx2, SessionA, 1));
            }

            // 反例 4（方向 2 额外事实）：临时关闭外键插入一条未登记槽位的 session_control_event，双向核验必须捕获拒绝。
            using (var extraFact = conn.CreateCommand())
            {
                extraFact.CommandText = $$"""
                    UPDATE commit_batch SET event_count = 1 WHERE session_id = '{{SessionA}}' AND commit_position = 1;
                    INSERT INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
                    VALUES ('{{SessionA}}', 1, 0, 'ev-1', 'session_control_event');
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', 1, 0, 'ev-1', 'audit', NULL, '{}');
                    PRAGMA foreign_keys = OFF;
                    DROP TRIGGER trg_control_event_slot_match;
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', 1, 99, 'ev-extra-unslotted', 'audit', NULL, '{}');
                    PRAGMA foreign_keys = ON;
                    """;
                extraFact.ExecuteNonQuery();
            }

            using (var tx3 = SessionContentDatabase.BeginImmediateTransaction(conn))
            {
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBatchCommitter.VerifyBatchSlotsAndFacts(conn, tx3, SessionA, 1, expectedEventCount : 1));
            }
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task CommitBatch_RejectsSessionLifecyclePlaceholder_OnBothNewCommitAndIdempotentReplay()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            await using var conn = await db.OpenExistingV3Async(CancellationToken.None);
            InsertSession(conn, SessionA);

            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-life-new", 1, "life", 1000, (c, tx, pos) =>
                {
                    SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-life", "session_lifecycle");
                }));

            var seeded = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed-only", 1, "seed-payload", 1001);
            Assert.That(seeded.CommitPosition, Is.EqualTo(1));

            var called = 0;
            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-seed-only", 1, "seed-payload", 1002,
                    (_, _, _) => called++));
            Assert.That(called, Is.EqualTo(0));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    private sealed record OrderedLegacyRecord(string Kind, string State);

    private sealed record OrderedLegacySourceBatch(long Sequence, IReadOnlyList<OrderedLegacyRecord> Records);

    private static IReadOnlyList<LegacySourceBatchDescriptor> ExtractLegacyDescriptors(
        IReadOnlyList<OrderedLegacySourceBatch> batches) =>
        batches.Select(b => new LegacySourceBatchDescriptor(
            b.Sequence,
            IntroducesUnknownRisk : b.Records.Any(r =>
                (r.Kind == "image-observation" && r.State == "Unknown") ||
                (r.Kind == "tool-intent" && r.State == "UnknownResult")),
            HasInspectionAcknowledgement : b.Records.Any(r =>
                r.Kind == "session-state" && r.State == "InspectionAcknowledged")))
               .ToArray();

    [Test]
    public async Task InspectionAcknowledgement_RealPositionPlannerAndSqlCheck_EnforceStrictPriorCoverageAndReopen()
    {
        using var ws = new R2ATestWorkspace("batch-ack");

        // 1. 从有顺序的实际来源记录提取风险/确认：拒绝同批风险+确认歧义、无前缀确认与来源序号断序。
        var ambiguousSource = ExtractLegacyDescriptors(
        [
            new OrderedLegacySourceBatch(1, [new("image-observation", "Unknown")]),
            new OrderedLegacySourceBatch(2, [new("tool-intent", "UnknownResult"), new("session-state", "InspectionAcknowledged")])
        ]);
        Assert.Throws<SessionStoreDatabaseException>(() =>
            SessionContentBatchCommitter.PlanLegacyAcknowledgementPositions(ambiguousSource));

        var noPrefixSource = ExtractLegacyDescriptors(
        [
            new OrderedLegacySourceBatch(1, [new("session-state", "InspectionAcknowledged")])
        ]);
        Assert.Throws<SessionStoreDatabaseException>(() =>
            SessionContentBatchCommitter.PlanLegacyAcknowledgementPositions(noPrefixSource));

        var gapSource = ExtractLegacyDescriptors(
        [
            new OrderedLegacySourceBatch(1, [new("image-observation", "Unknown")]),
            new OrderedLegacySourceBatch(3, [new("session-state", "InspectionAcknowledged")])
        ]);
        Assert.Throws<SessionStoreDatabaseException>(() =>
            SessionContentBatchCommitter.PlanLegacyAcknowledgementPositions(gapSource));

        // 2. 合法连续来源记录序列：src 1（未知风险）→ src 2（纯确认）→ src 3（后续新未知风险）。
        var plans = SessionContentBatchCommitter.PlanLegacyAcknowledgementPositions(
            ExtractLegacyDescriptors(
            [
                new OrderedLegacySourceBatch(1, [new("image-observation", "Unknown")]),
                new OrderedLegacySourceBatch(2, [new("session-state", "InspectionAcknowledged")]),
                new OrderedLegacySourceBatch(3, [new("image-observation", "Unknown")])
            ]));

        Assert.That(plans, Has.Count.EqualTo(3));
        Assert.That(plans[0].TargetCommitPosition, Is.EqualTo(1));
        Assert.That(plans[1].TargetCommitPosition, Is.EqualTo(2));
        Assert.That(plans[1].AcknowledgedThroughTargetPosition, Is.EqualTo(1));
        Assert.That(plans[2].TargetCommitPosition, Is.EqualTo(3));

        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        await using (var conn = await db.OpenExistingV3Async(CancellationToken.None))
        {
            InsertSession(conn, SessionA);

            var r1 = SessionContentBatchCommitter.CommitBatch(conn, SessionA, "src-1", 1, "risk-1", 1000, (c, tx, pos) =>
            {
                Assert.That(pos, Is.EqualTo(plans[0].TargetCommitPosition));
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-r1", "session_control_event");
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $$"""
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-r1', 'image-observation', NULL, '{"state":"Unknown"}');
                    """;
                cmd.ExecuteNonQuery();
            });

            // 同位 SQL CHECK 反例：acknowledged_through_commit_position == commit_position 直接被 SQLite 拒绝。
            var samePosEx = Assert.Throws<SqliteException>(() =>
                SessionContentBatchCommitter.CommitBatch(conn, SessionA, "bad-same-pos", 1, "bad-same", 1001, (c, tx, pos) =>
                {
                    SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-bad", "inspection_acknowledgement");
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = $"""
                        INSERT INTO inspection_acknowledgement (
                            session_id, acknowledgement_id, commit_position, event_index, event_id,
                            acknowledged_through_commit_position, acknowledged_utc
                        ) VALUES ('{SessionA}', 'ack-bad', {pos}, 0, 'ev-ack-bad', {pos}, 1001);
                        """;
                    cmd.ExecuteNonQuery();
                }));
            Assert.That(samePosEx!.SqliteErrorCode, Is.EqualTo(19));

            var ackThrough = plans[1].AcknowledgedThroughTargetPosition!.Value;
            var rAck = SessionContentBatchCommitter.CommitBatch(conn, SessionA, "src-2", 1, "ack-through-1", 1002, (c, tx, pos) =>
            {
                Assert.That(pos, Is.EqualTo(plans[1].TargetCommitPosition));
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-1", "inspection_acknowledgement");
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    INSERT INTO inspection_acknowledgement (
                        session_id, acknowledgement_id, commit_position, event_index, event_id,
                        acknowledged_through_commit_position, acknowledged_utc
                    ) VALUES ('{SessionA}', 'ack-1', {pos}, 0, 'ev-ack-1', {ackThrough}, 1002);
                    UPDATE session SET acknowledged_through_commit_position = {ackThrough} WHERE session_id = '{SessionA}';
                    """;
                cmd.ExecuteNonQuery();
            });

            var rRiskAfter = SessionContentBatchCommitter.CommitBatch(conn, SessionA, "src-3", 1, "risk-2", 1003, (c, tx, pos) =>
            {
                Assert.That(pos, Is.EqualTo(plans[2].TargetCommitPosition));
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-r2", "session_control_event");
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $$"""
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-r2', 'image-observation', NULL, '{"state":"Unknown"}');
                    """;
                cmd.ExecuteNonQuery();
            });

            Assert.That(r1.CommitPosition, Is.EqualTo(1));
            Assert.That(rAck.CommitPosition, Is.EqualTo(2));
            Assert.That(rRiskAfter.CommitPosition, Is.EqualTo(3));
        }

        await using (var reopened = await new SessionContentDatabase(ws.RootPath).OpenExistingV3Async(CancellationToken.None))
        {
            var persistedAck = ScalarInt64(reopened, "SELECT acknowledged_through_commit_position FROM session WHERE session_id = $sid;", SessionA);
            Assert.That(persistedAck, Is.EqualTo(1L));

            var coveredRisks = ScalarInt64(reopened,
                "SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND commit_position <= 1;", SessionA);
            var uncoveredRisks = ScalarInt64(reopened,
                "SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND commit_position > 1;", SessionA);
            Assert.That(coveredRisks, Is.EqualTo(1L));
            Assert.That(uncoveredRisks, Is.EqualTo(1L));

            var tamperAck = Assert.Throws<SqliteException>(() =>
            {
                using var cmd = reopened.CreateCommand();
                cmd.CommandText = $"UPDATE inspection_acknowledgement SET acknowledged_through_commit_position = 3 WHERE session_id = '{SessionA}';";
                cmd.ExecuteNonQuery();
            });
            Assert.That(tamperAck!.Message, Does.Contain("append-only"));
        }
    }

    [Test]
    public async Task CrossSessionOwnership_AndAppendOnlyTriggers_AreEnforcedInRealSqlite()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            await using var conn = await db.OpenExistingV3Async(CancellationToken.None);
            InsertSession(conn, SessionA);
            InsertSession(conn, SessionB);

            SessionContentBatchCommitter.CommitBatch(conn, SessionA, "c-a1", 1, "p-a1", 1000, (c, tx, pos) =>
            {
                var blob = SessionContentBlobStore.PutOrShare(
                    c, tx, SessionA, SessionContentSourceScope.UserInput, "turn:t1", "hello", 1000)!;
                using var turnCmd = c.CreateCommand();
                turnCmd.Transaction = tx;
                turnCmd.CommandText = $"""
                    INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                    VALUES ('{SessionA}', 't1', 0, '{blob.Value.ContentId}', {pos}, 1000);
                    """;
                turnCmd.ExecuteNonQuery();

                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-a1", "protocol_message");
                using var msgCmd = c.CreateCommand();
                msgCmd.Transaction = tx;
                msgCmd.CommandText = $"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES ('{SessionA}', 'm-a1', 0, NULL, 'User', {pos}, 0, 'ev-a1');
                    """;
                msgCmd.ExecuteNonQuery();
            });

            // 先令 SessionB 拥有合法的 commit_position=1，排除 started_commit_pos 外键失败的假阳性。
            SessionContentBatchCommitter.CommitBatch(conn, SessionB, "c-b1", 1, "p-b1", 1000, (c, tx, pos) =>
            {
                SessionContentBatchCommitter.ReserveEventSlot(c, tx, SessionB, pos, 0, "ev-b1", "protocol_message");
                using var msgCmd = c.CreateCommand();
                msgCmd.Transaction = tx;
                msgCmd.CommandText = $"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES ('{SessionB}', 'm-b1', 0, NULL, 'User', {pos}, 0, 'ev-b1');
                    """;
                msgCmd.ExecuteNonQuery();
            });

            // SessionB 试图引用属于 SessionA 的 turn 't1' -> 精确命中 (session_id, turn_id) 跨会话外键拒绝。
            var crossFk = Assert.Throws<SqliteException>(() =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                    VALUES ('{SessionB}', 't1', 'r-cross', 0, 1, 1001);
                    """;
                cmd.ExecuteNonQuery();
            });
            Assert.That(crossFk!.SqliteErrorCode, Is.EqualTo(19));

            var immutableSession = Assert.Throws<SqliteException>(() =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"UPDATE session SET workspace_root = 'C:\\hijack' WHERE session_id = '{SessionA}';";
                cmd.ExecuteNonQuery();
            });
            Assert.That(immutableSession!.Message, Does.Contain("immutable"));

            var appendOnlySlot = Assert.Throws<SqliteException>(() =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"UPDATE batch_event_slot SET event_id = 'tampered' WHERE session_id = '{SessionA}';";
                cmd.ExecuteNonQuery();
            });
            Assert.That(appendOnlySlot!.Message, Does.Contain("append-only"));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }
}
