using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         在真实 Microsoft.Data.Sqlite 引擎上验证 R1-B schema v2 → v3 升级与结构校验、PK/UNIQUE/FK/CHECK 约束、
///         墓碑对新建/已有会话的写入阻断与受控清理、统一批次事件槽与事务回滚、工具与时间线 DisplayEntryId 一致性、
///         可空复合外键反例、content_blob/session_image_input 归属及事务层 CommitId 幂等/冲突检测。
///     </para>
///     <para>
///         Verifies R1-B schema v2-to-v3 upgrade and structure checks, PK/UNIQUE/FK/CHECK constraints, tombstone write
///         blocking and controlled cleanup, unified batch event slots and rollback, tool/timeline DisplayEntryId
///         consistency, nullable composite FK anti-examples, content_blob/session_image_input ownership, and
///         transaction-layer CommitId idempotency/conflict on real SQLite.
///     </para>
/// </summary>
public sealed class R1BSchemaAndPersistenceTests
{
    private const string SessionA = "11111111111111111111111111111111";
    private const string SessionB = "22222222222222222222222222222222";
    private const string InputId1 = "aaaa0000000000000000000000000001";

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r1b-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task<(string Dir, string DbPath)> CreateUpgradedV3DatabaseAsync()
    {
        var dir = CreateTempDir();
        var v2  = new SessionStoreDatabase(dir);
        await v2.InitializeAsync(CancellationToken.None);

        using var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true);
        R1BSchemaContract.UpgradeV2ToV3(conn);
        return (dir, v2.DatabasePath);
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

    private static void InsertBlob(
        SqliteConnection conn, string sessionId, string contentId, string scope, string owner, string text)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO content_blob (
                session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc
            ) VALUES ($sid, $cid, $scope, $owner, $text, $len, $sha, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$cid", contentId);
        cmd.Parameters.AddWithValue("$scope", scope);
        cmd.Parameters.AddWithValue("$owner", owner);
        cmd.Parameters.AddWithValue("$text", text);
        cmd.Parameters.AddWithValue("$len", System.Text.Encoding.UTF8.GetByteCount(text));
        cmd.Parameters.AddWithValue("$sha", R1BSchemaContract.ComputeSha256Hex(text));
        cmd.ExecuteNonQuery();
    }

    [Test]
    public async Task V2ToV3Upgrade_PreservesV2TablesAndCreatesAllV3ObjectsAndMetadata()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            Assert.That(R1BSchemaContract.ReadMetaString(conn, null, SessionStoreDatabase.SchemaVersionKey), Is.EqualTo("3"));
            Assert.That(R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentFormatVersionKey), Is.EqualTo("1"));
            Assert.That(R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentCutoverStateKey), Is.EqualTo("None"));

            R1BSchemaContract.ExecuteNonQuery(conn,
                $"INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc) VALUES ('{SessionB}', 'deleted', 1, 1);");

            Assert.Throws<InvalidOperationException>(() => R1BSchemaContract.UpgradeV2ToV3(conn));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task P2_06_V2ToV3Upgrade_RejectsPreExistingIncompatibleV3TableAndRollsBackVersion()
    {
        var dir = CreateTempDir();
        try
        {
            var v2 = new SessionStoreDatabase(dir);
            await v2.InitializeAsync(CancellationToken.None);

            using var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true);
            // 在 v2 库中预先注入一张同名但结构不兼容的 session 表。
            R1BSchemaContract.ExecuteNonQuery(conn, "CREATE TABLE session (bad_col TEXT);");

            Assert.Throws<InvalidOperationException>(() => R1BSchemaContract.UpgradeV2ToV3(conn));
            // 升级失败后必须整事务回滚：schema_version 仍为 2，且未写入 content_format_version。
            Assert.That(R1BSchemaContract.ReadMetaString(conn, null, SessionStoreDatabase.SchemaVersionKey), Is.EqualTo("2"));
            Assert.That(R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentFormatVersionKey), Is.Null);
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task SqlConstraints_EnforceOwnershipUniquenessAndR1AIdentities()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            InsertSession(conn, SessionB);

            // 非 32 位小写十六进制 session_id 被 SQL CHECK 原生拒绝。
            var badHexEx = Assert.Throws<SqliteException>(() => InsertSession(conn, "ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ"));
            Assert.That(badHexEx!.SqliteErrorCode, Is.EqualTo(19));

            var r1 = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-1", 2, "turn-1", 1001);
            Assert.That(r1.CommitPosition, Is.EqualTo(1));

            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hello");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1001);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1001);
                """);

            // 1. 跨会话归属外键被 SQLite 拒绝。
            var fkEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionB}', 't1', 'r-bad', 0, 1, 1001);
                """));
            Assert.That(fkEx!.SqliteErrorCode, Is.EqualTo(19));

            // 2. MessageId 与 ProtocolIndex 唯一性（通过完整业务提交与事件槽精确绑定）。
            var rProto = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-proto-1", 1, "proto-1", 1001, (c, tx, pos) =>
            {
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-msg-0", "protocol_message");
                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES ('{{SessionA}}', 'm-0', 0, 'r1', 'User', {{pos}}, 0, 'ev-msg-0');
                    """, tx);
            });
            Assert.That(rProto.CommitPosition, Is.EqualTo(2));
            var dupProtoEx = Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-proto-dup", 1, "proto-dup", 1001, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-msg-dup", "protocol_message");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                        VALUES ('{{SessionA}}', 'm-dup', 0, 'r1', 'Assistant', {{pos}}, 0, 'ev-msg-dup');
                        """, tx);
                }));
            Assert.That(dupProtoEx!.SqliteErrorCode, Is.EqualTo(19));

            // 3. InvocationId 联合唯一，但允许不同 InvocationId 复用同一协议 CallId。
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, lifecycle, outcome,
                    authorization_status, last_outcome_commit_position, row_version
                ) VALUES
                    ('{SessionA}', 't1', 'r1', 'inv-1', 'call_same', 0, 0, 'read_file', 'filesystem.read', 0, 'disp-1', 'Declared', 'Pending', 'NotRequired', 1, 1),
                    ('{SessionA}', 't1', 'r1', 'inv-2', 'call_same', 1, 1, 'read_file', 'filesystem.read', 0, 'disp-2', 'Declared', 'Pending', 'NotRequired', 1, 1);
                """);

            var dupInvEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, lifecycle, outcome,
                    authorization_status, last_outcome_commit_position, row_version
                ) VALUES
                    ('{SessionA}', 't1', 'r1', 'inv-1', 'call_other', 2, 1, 'read_file', 'filesystem.read', 0, 'disp-3', 'Declared', 'Pending', 'NotRequired', 1, 1);
                """));
            Assert.That(dupInvEx!.SqliteErrorCode, Is.EqualTo(19));

            // 4. DisplayEntryId 与首次显示位置唯一性，且同一 InvocationId 不可分裂为多条 timeline_entry。
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
                ) VALUES ('{SessionA}', 'disp-1', 1, 0, 1, 1, 't1', 'r1', 'inv-1', 'tool');
                """);
            var dupPosEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
                ) VALUES ('{SessionA}', 'disp-2', 1, 0, 1, 1, 't1', 'r1', 'inv-2', 'tool');
                """));
            Assert.That(dupPosEx!.SqliteErrorCode, Is.EqualTo(19));

            // P1-04 反例：tool_call(inv-1, disp-1) 绝不允许 timeline_entry(inv-1, wrong) 写入！
            var mismatchDispEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
                ) VALUES ('{SessionA}', 'wrong', 1, 1, 1, 1, 't1', 'r1', 'inv-1', 'tool');
                """));
            Assert.That(mismatchDispEx!.SqliteErrorCode, Is.EqualTo(19));

            // P2-01 反例：非工具行携带 run_id=NULL + invocation_id='ghost' 被 SQL CHECK 直接拒绝！
            var ghostInvEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
                ) VALUES ('{SessionA}', 'disp-user', 1, 2, 1, 1, 't1', NULL, 'ghost', 'user');
                """));
            Assert.That(ghostInvEx!.SqliteErrorCode, Is.EqualTo(19));

            // P2-05 反例：content_blob 必须归属已存在 session；session_attachment 必须归属已存在 session_image_input。
            var orphanBlobEx = Assert.Throws<SqliteException>(() =>
                InsertBlob(conn, "33333333333333333333333333333333", "b-orphan", "user_input", "turn:t1", "x"));
            Assert.That(orphanBlobEx!.SqliteErrorCode, Is.EqualTo(19));

            var danglingImgEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_attachment (
                    session_id, input_id, attachment_id, relative_path, mime_type, byte_length, sha256, state, created_utc
                ) VALUES ('{SessionA}', '{InputId1}', 'bbbb0000000000000000000000000001', 'rel', 'image/png', 10,
                          '{R1BSchemaContract.ComputeSha256Hex("x")}', 'active', 1001);
                """));
            Assert.That(danglingImgEx!.SqliteErrorCode, Is.EqualTo(19));

            // 验证 EXPLAIN QUERY PLAN 命中 Run 内窗口索引。
            using (var planCmd = conn.CreateCommand())
            {
                planCmd.CommandText = """
                    EXPLAIN QUERY PLAN
                    SELECT display_entry_id FROM timeline_entry
                    WHERE session_id = $sid AND run_id = $rid
                    ORDER BY first_commit_position, first_event_index
                    LIMIT 50;
                    """;
                planCmd.Parameters.AddWithValue("$sid", SessionA);
                planCmd.Parameters.AddWithValue("$rid", "r1");
                var planLines = new List<string>();
                using var reader = planCmd.ExecuteReader();
                while (reader.Read()) planLines.Add(reader.GetString(3));
                Assert.That(string.Join(" | ", planLines), Does.Contain("ix_timeline_session_run_pos"));
            }

            // 5. InspectionAcknowledgement 必须满足 1 <= acknowledged_through_commit_position < commit_position。
            var rAck = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-ack-1", 1, "ack-1", 1002, (c, tx, pos) =>
            {
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-1", "inspection_acknowledgement");
                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO inspection_acknowledgement (
                        session_id, acknowledgement_id, commit_position, event_index, event_id, acknowledged_through_commit_position, acknowledged_utc
                    ) VALUES ('{{SessionA}}', 'ack-1', {{pos}}, 0, 'ev-ack-1', 1, 1002);
                    """, tx);
            });
            Assert.That(rAck.CommitPosition, Is.EqualTo(3));
            var badAckEx = Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-ack-bad", 1, "ack-bad", 1003, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-bad", "inspection_acknowledgement");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO inspection_acknowledgement (
                            session_id, acknowledgement_id, commit_position, event_index, event_id, acknowledged_through_commit_position, acknowledged_utc
                        ) VALUES ('{{SessionA}}', 'ack-bad', {{pos}}, 0, 'ev-ack-bad', {{pos}}, 1003);
                        """, tx);
                }));
            Assert.That(badAckEx!.SqliteErrorCode, Is.EqualTo(19));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task P1_02_Tombstone_BlocksExistingSessionCommitsAndAllowsControlledCleanup()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            var c1 = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-1", 1, "init", 1000);
            Assert.That(c1.CommitPosition, Is.EqualTo(1));
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                """);

            // 1. 已有会话写入 pending 墓碑。
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc)
                VALUES ('{SessionA}', 'pending', 1001, 1001);
                """);

            // 2. 尝试经事务层新增提交与直接 SQL 插入 commit_batch 均必须被拒绝，且原始提交位置不变。
            var txEx = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-2", 1, "after-pending", 1002));
            Assert.That(txEx!.Kind, Is.EqualTo(ContractErrorKind.InvalidRunLifecycle));

            var sqlEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc)
                VALUES ('{SessionA}', 2, 'c-raw', 1, '{R1BSchemaContract.ComputeSha256Hex("raw")}', 1002);
                """));
            Assert.That(sqlEx!.Message, Does.Contain("tombstoned"));

            using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
                checkCmd.Parameters.AddWithValue("$sid", SessionA);
                Assert.That(Convert.ToInt64(checkCmd.ExecuteScalar()), Is.EqualTo(1));
            }

            // 3. 受控删除收尾：允许清理全部业务表行并推进 pending -> deleted。
            R1BSchemaContract.ExecuteControlledSessionCleanup(conn, SessionA, 1003);

            using (var verifyDeleted = conn.CreateCommand())
            {
                verifyDeleted.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
                verifyDeleted.Parameters.AddWithValue("$sid", SessionA);
                Assert.That(verifyDeleted.ExecuteScalar(), Is.EqualTo("deleted"));
            }

            // 4. deleted 后禁止复活 session。
            var resurrectEx = Assert.Throws<SqliteException>(() => InsertSession(conn, SessionA));
            Assert.That(resurrectEx!.Message, Does.Contain("tombstoned"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task P1_03_UnifiedEventSlots_RejectCrossTableCollisionAndRollbackIncompleteBatch()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed", 1, "seed", 1000);
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1000);
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, lifecycle, outcome,
                    authorization_status, last_outcome_commit_position, row_version
                ) VALUES ('{SessionA}', 't1', 'r1', 'inv-1', 'c1', 0, 0, 'read_file', 'filesystem.read', 0, 'disp-1', 'Declared', 'Pending', 'NotRequired', 1, 1);
                """);

            // 反例 1：同一 (session, commit_position=2, event_index=0) 试图同时写入 tool_call_event 与 session_control_event。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-collide", 1, "collide", 1001, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-tool-0", "tool_call_event");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO tool_call_event (session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json)
                        VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-tool-0', 'r1', 'inv-1', 'Declared', 'Pending', '{}');
                        """, tx);
                    // 试图占用同一 event_index=0 写入 session_control_event -> 被触发器拒绝并整事务回滚！
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                        VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-tool-0', 'audit', NULL, '{}');
                        """, tx);
                }));

            // 校验整事务已完全回滚：last_commit_position 仍为 1，commit_batch 无 pos=2。
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT last_commit_position FROM session WHERE session_id = $sid;";
                cmd.Parameters.AddWithValue("$sid", SessionA);
                Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1));
            }

            // 反例 2：声明 event_count=2 但只登记 1 个事件槽 -> 事务校验拒绝并回滚！
            var incompleteEx = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-short", 2, "short", 1002, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-only-0", "session_lifecycle");
                }));
            Assert.That(incompleteEx!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

            // 反例 3（Round-2 P1-01A）：事件槽 event_id='expected' 但 tool_call_event.event_id='other' -> SQL FK/触发器拒绝并回滚。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-bad-id", 1, "bad-id", 1003, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "expected", "tool_call_event");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO tool_call_event (session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json)
                        VALUES ('{{SessionA}}', {{pos}}, 0, 'other', 'r1', 'inv-1', 'Declared', 'Pending', '{}');
                        """, tx);
                }));

            // 反例 4（Round-2 P1-01C）：只预留 tool_call_event 或 session_control_event 槽位不写入实际事件 -> 事务校验拒绝并回滚。
            var missingToolFact = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-empty-tool", 1, "empty-tool", 1004, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ghost-tool", "tool_call_event");
                }));
            Assert.That(missingToolFact!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

            var missingCtrlFact = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-empty-ctrl", 1, "empty-ctrl", 1005, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ghost-ctrl", "session_control_event");
                }));
            Assert.That(missingCtrlFact!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

            // 校验以上全部失败后 commit_batch 仍只有 1 条记录。
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM commit_batch WHERE session_id = $sid;";
                cmd.Parameters.AddWithValue("$sid", SessionA);
                Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(1));
            }

            // 合法混合事件批次（slot 0=tool_call_event, slot 1=session_control_event）成功提交。
            var mixed = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-mixed", 2, "mixed", 1006, (c, tx, pos) =>
            {
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-t0", "tool_call_event");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "ev-c1", "session_control_event");
                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO tool_call_event (session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 0, 'ev-t0', 'r1', 'inv-1', 'Declared', 'Pending', '{}');
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 1, 'ev-c1', 'audit', NULL, '{"ok":true}');
                    """, tx);
            });
            Assert.That(mixed.CommitPosition, Is.EqualTo(2));

            // 反例 5（Round-2 P1-01B）：已有控制事件 UPDATE 移入工具事件槽或修改 payload -> SQL 触发器直接拒绝！
            var moveCtrlEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE session_control_event SET event_index = 0 WHERE session_id = '{SessionA}' AND commit_position = 2 AND event_index = 1;"));
            Assert.That(moveCtrlEx!.Message, Does.Contain("append-only"));

            var editCtrlEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE session_control_event SET payload_json = '{{\"tampered\":true}}' WHERE session_id = '{SessionA}' AND commit_position = 2 AND event_index = 1;"));
            Assert.That(editCtrlEx!.Message, Does.Contain("append-only"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task Round2_P1_02_ImmutablePrimaryKeyTriggers_RejectRenamingStandaloneRows_WhileAllowingNormalSettlement()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-1", 1, "init", 1000);
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1000);
                -- 无下游引用的独立 tool_call 与 timeline_entry 记录。
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, lifecycle, outcome,
                    authorization_status, last_outcome_commit_position, row_version
                ) VALUES ('{SessionA}', 't1', 'r1', 'inv-solo', 'c1', 0, 0, 'read_file', 'filesystem.read', 0, 'disp-solo', 'Declared', 'Pending', 'NotRequired', 1, 1);
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind
                ) VALUES ('{SessionA}', 'disp-user', 1, 0, 1, 1, 't1', NULL, NULL, 'user');
                """);

            // 直接更新主键 invocation_id / display_entry_id / run_id 均被触发器拒绝（即使无下游 FK 引用）。
            var renameInv = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE tool_call SET invocation_id = 'renamed' WHERE session_id = '{SessionA}' AND run_id = 'r1' AND invocation_id = 'inv-solo';"));
            Assert.That(renameInv!.Message, Does.Contain("immutable"));

            var renameDisp = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE timeline_entry SET display_entry_id = 'changed' WHERE session_id = '{SessionA}' AND display_entry_id = 'disp-user';"));
            Assert.That(renameDisp!.Message, Does.Contain("immutable"));

            // NULL -> non-NULL 修改 timeline_entry.run_id 也必须被 IS NOT 语义拦截。
            var mutateNullRun = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE timeline_entry SET run_id = 'r1' WHERE session_id = '{SessionA}' AND display_entry_id = 'disp-user';"));
            Assert.That(mutateNullRun!.Message, Does.Contain("immutable"));

            // 正常工具结算更新（lifecycle / outcome / row_version）仍允许成功。
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                UPDATE tool_call SET lifecycle = 'Settled', outcome = 'ConfirmedResult', business_succeeded = 1, row_version = 2
                WHERE session_id = '{SessionA}' AND run_id = 'r1' AND invocation_id = 'inv-solo';
                """);
            using var verifyCmd = conn.CreateCommand();
            verifyCmd.CommandText = "SELECT row_version FROM tool_call WHERE session_id = $sid AND invocation_id = 'inv-solo';";
            verifyCmd.Parameters.AddWithValue("$sid", SessionA);
            Assert.That(Convert.ToInt64(verifyCmd.ExecuteScalar()), Is.EqualTo(2));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task Round2_P2_03_VerifyV3SchemaStructure_RejectsNonUniqueIndexOrTamperedTrigger()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);

            // 1. 把 ux_timeline_tool_invocation 替换为非唯一普通索引 -> 深度结构验证必须拒绝！
            R1BSchemaContract.ExecuteNonQuery(conn, "DROP INDEX ux_timeline_tool_invocation;");
            R1BSchemaContract.ExecuteNonQuery(conn, "CREATE INDEX ux_timeline_tool_invocation ON timeline_entry (session_id, run_id, invocation_id);");
            Assert.Throws<InvalidOperationException>(() => R1BSchemaContract.VerifyV3SchemaStructure(conn));

            // 恢复唯一索引，再把不可变触发器替换为空操作触发器 -> 必须拒绝！
            R1BSchemaContract.ExecuteNonQuery(conn, "DROP INDEX ux_timeline_tool_invocation;");
            R1BSchemaContract.ExecuteNonQuery(conn, "CREATE UNIQUE INDEX ux_timeline_tool_invocation ON timeline_entry (session_id, run_id, invocation_id) WHERE invocation_id IS NOT NULL;");
            R1BSchemaContract.ExecuteNonQuery(conn, "DROP TRIGGER trg_tool_call_immutable_identity;");
            R1BSchemaContract.ExecuteNonQuery(conn, "CREATE TRIGGER trg_tool_call_immutable_identity BEFORE UPDATE ON tool_call BEGIN SELECT 1; END;");
            Assert.Throws<InvalidOperationException>(() => R1BSchemaContract.VerifyV3SchemaStructure(conn));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task SqlTriggers_PreventTombstonedSessionResurrectionAndAppendOnlyUpdates()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);

            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc)
                VALUES ('{SessionA}', 'deleted', 100, 200);
                """);
            var resurrectEx = Assert.Throws<SqliteException>(() => InsertSession(conn, SessionA));
            Assert.That(resurrectEx!.Message, Does.Contain("tombstoned"));

            InsertSession(conn, SessionB);
            R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionB, "c-1", 1, "init", 1001);
            InsertBlob(conn, SessionB, "b-1", "user_input", "turn:t1", "verbatim");

            var batchUpdateEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE commit_batch SET event_count = 99 WHERE session_id = '{SessionB}' AND commit_position = 1;"));
            Assert.That(batchUpdateEx!.Message, Does.Contain("append-only"));

            var blobUpdateEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE content_blob SET body_text = 'tampered' WHERE session_id = '{SessionB}' AND content_id = 'b-1';"));
            Assert.That(blobUpdateEx!.Message, Does.Contain("append-only"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task TransactionLayer_CommitIdIdempotentReplayAndPayloadConflict_InRealSqlite()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);

            var first = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "commit-alpha", 2, "payload-v1", 2000);
            Assert.That(first.CommitPosition, Is.EqualTo(1));
            Assert.That(first.WasIdempotentReplay, Is.False);

            var replay = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "commit-alpha", 2, "payload-v1", 2999);
            Assert.That(replay.CommitPosition, Is.EqualTo(1));
            Assert.That(replay.WasIdempotentReplay, Is.True);

            var ex = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "commit-alpha", 2, "payload-TAMPERED", 3000));
            Assert.That(ex!.Kind, Is.EqualTo(ContractErrorKind.DuplicateCommitConflict));

            var second = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "commit-beta", 1, "payload-v2", 3001);
            Assert.That(second.CommitPosition, Is.EqualTo(2));
            Assert.That(second.WasIdempotentReplay, Is.False);
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    private static (long LastCommitPos, long Batches, long Slots, long Messages, long Acks, long Checkpoints, long ToolEvents, long ControlEvents)
        ReadSessionCounters(SqliteConnection conn, string sessionId)
    {
        long Scalar(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        return (
            Scalar("SELECT last_commit_position FROM session WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM commit_batch WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM batch_event_slot WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM inspection_acknowledgement WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM context_checkpoint WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM tool_call_event WHERE session_id = $sid;"),
            Scalar("SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid;")
        );
    }

    [Test]
    public async Task Round3_P1_01_ProtocolMessageSlots_EnforceExactOneToOneMappingAndFullRollback()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed", 1, "seed", 1000);
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1000);
                """);

            var baseline = ReadSessionCounters(conn, SessionA);

            // A. 两个 protocol_message 槽位只有一条实际消息 -> 拒绝并完整回滚（复现 Reviewer 反例）。
            var missingSecondEx = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-two-slots-one-msg", 2, "p-a", 1001, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "e0", "protocol_message");
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "e1", "protocol_message");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                        VALUES ('{{SessionA}}', 'm-0', 0, 'r1', 'User', {{pos}}, 0, 'e0');
                        """, tx);
                }));
            Assert.That(missingSecondEx!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // B1. 两个槽位和两条消息，但第二条消息重复绑定同一 event_id / event_index -> 拒绝并完整回滚。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-dup-map", 2, "p-b1", 1002, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "e0", "protocol_message");
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "e1", "protocol_message");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                        VALUES
                            ('{{SessionA}}', 'm-0', 0, 'r1', 'User', {{pos}}, 0, 'e0'),
                            ('{{SessionA}}', 'm-1', 1, 'r1', 'Assistant', {{pos}}, 0, 'e0');
                        """, tx);
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // B2. 两个槽位和两条消息，但 event_id 与槽位交叉错配 -> 拒绝并完整回滚。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-swap-map", 2, "p-b2", 1003, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "e0", "protocol_message");
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "e1", "protocol_message");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                        VALUES
                            ('{{SessionA}}', 'm-0', 0, 'r1', 'User', {{pos}}, 0, 'e1'),
                            ('{{SessionA}}', 'm-1', 1, 'r1', 'Assistant', {{pos}}, 1, 'e0');
                        """, tx);
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // D. 存在业务事实但没有对应合法槽位（未登记槽位或槽位归属其他表类型）-> 拒绝并完整回滚。
            Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                VALUES ('{SessionA}', 'm-unslotted', 0, 'r1', 'User', 1, 0, 'c-seed:lifecycle:0');
                """));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // C. 两个槽位和两条正确关联的 protocol_message（单批多消息）-> 成功。
            var ok = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-two-msgs-ok", 2, "p-c", 1004, (c, tx, pos) =>
            {
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "e0", "protocol_message");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "e1", "protocol_message");
                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES
                        ('{{SessionA}}', 'm-0', 0, 'r1', 'User', {{pos}}, 0, 'e0'),
                        ('{{SessionA}}', 'm-1', 1, 'r1', 'Assistant', {{pos}}, 1, 'e1');
                    """, tx);
            });
            Assert.That(ok.CommitPosition, Is.EqualTo(2));
            Assert.That(ok.WasIdempotentReplay, Is.False);

            // 验证 protocol_message 不可原地 UPDATE 篡改。
            var updEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE protocol_message SET event_id = 'tampered' WHERE session_id = '{SessionA}' AND message_id = 'm-0';"));
            Assert.That(updEx!.Message, Does.Contain("append-only"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task Round3_P1_01_AckCheckpointLifecycleAndMixedBatch_EnforceBidirectionalIntegrityAndIdempotency()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);
            R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed", 1, "seed", 1000);
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            InsertBlob(conn, SessionA, "b-sum1", "compaction_summary", "checkpoint:cp-1", "summary");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1000);
                INSERT INTO tool_call (
                    session_id, turn_id, run_id, invocation_id, call_id, declaration_ordinal, round_index,
                    tool_name, capability, side_effects, display_entry_id, lifecycle, outcome,
                    authorization_status, last_outcome_commit_position, row_version
                ) VALUES ('{SessionA}', 't1', 'r1', 'inv-1', 'c1', 0, 0, 'read_file', 'filesystem.read', 0, 'disp-1', 'Declared', 'Pending', 'NotRequired', 1, 1);
                """);

            var baseline = ReadSessionCounters(conn, SessionA);

            // E1. inspection_acknowledgement 缺失事实 -> 拒绝并完整回滚。
            Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-ack-missing", 1, "ack-m", 1001, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-missing", "inspection_acknowledgement");
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // E2. inspection_acknowledgement 身份错配 -> 拒绝并完整回滚。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-ack-mismatch", 1, "ack-x", 1002, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-ack-expected", "inspection_acknowledgement");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO inspection_acknowledgement (
                            session_id, acknowledgement_id, commit_position, event_index, event_id, acknowledged_through_commit_position, acknowledged_utc
                        ) VALUES ('{{SessionA}}', 'ack-1', {{pos}}, 0, 'ev-ack-wrong', 1, 1002);
                        """, tx);
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // F1. context_checkpoint 缺失事实 -> 拒绝并完整回滚。
            Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-cp-missing", 1, "cp-m", 1003, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-cp-missing", "context_checkpoint");
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // F2. context_checkpoint 身份错配 -> 拒绝并完整回滚。
            Assert.Throws<SqliteException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-cp-mismatch", 1, "cp-x", 1004, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-cp-expected", "context_checkpoint");
                    R1BSchemaContract.ExecuteNonQuery(c, $$"""
                        INSERT INTO context_checkpoint (
                            session_id, checkpoint_id, checkpoint_ordinal, fold_start_message_index, fold_end_message_index,
                            summary_content_id, status, created_commit_pos, created_event_index, event_id
                        ) VALUES ('{{SessionA}}', 'cp-1', 1, 0, 2, 'b-sum1', 'active', {{pos}}, 0, 'ev-cp-wrong');
                        """, tx);
                }));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // G. 完整业务提交入口禁止使用空 session_lifecycle 占位伪造成功 -> 拒绝并完整回滚。
            var fakeLifecycleEx = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-fake-lifecycle", 1, "fake", 1005, (c, tx, pos) =>
                {
                    R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-fake-life", "session_lifecycle");
                }));
            Assert.That(fakeLifecycleEx!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(baseline));

            // H. 合法混合业务批次（5 类权威事件同批提交）成功提交并可幂等重放。
            Action<SqliteConnection, SqliteTransaction, long> writeMixed = (c, tx, pos) =>
            {
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-mix-msg", "protocol_message");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 1, "ev-mix-tool", "tool_call_event");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 2, "ev-mix-ctrl", "session_control_event");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 3, "ev-mix-ack", "inspection_acknowledgement");
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 4, "ev-mix-cp", "context_checkpoint");

                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES ('{{SessionA}}', 'm-mix', 0, 'r1', 'Assistant', {{pos}}, 0, 'ev-mix-msg');
                    INSERT INTO tool_call_event (session_id, commit_position, event_index, event_id, run_id, invocation_id, event_kind, outcome_after, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 1, 'ev-mix-tool', 'r1', 'inv-1', 'Declared', 'Pending', '{}');
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
                    VALUES ('{{SessionA}}', {{pos}}, 2, 'ev-mix-ctrl', 'audit', NULL, '{"ok":true}');
                    INSERT INTO inspection_acknowledgement (session_id, acknowledgement_id, commit_position, event_index, event_id, acknowledged_through_commit_position, acknowledged_utc)
                    VALUES ('{{SessionA}}', 'ack-mix', {{pos}}, 3, 'ev-mix-ack', 1, 1006);
                    INSERT INTO context_checkpoint (session_id, checkpoint_id, checkpoint_ordinal, fold_start_message_index, fold_end_message_index, summary_content_id, status, created_commit_pos, created_event_index, event_id)
                    VALUES ('{{SessionA}}', 'cp-mix', 1, 0, 1, 'b-sum1', 'active', {{pos}}, 4, 'ev-mix-cp');
                    """, tx);
            };

            var first = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-mixed-5", 5, "mixed-payload", 1006, writeMixed);
            Assert.That(first.CommitPosition, Is.EqualTo(2));
            Assert.That(first.WasIdempotentReplay, Is.False);

            var replay = R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-mixed-5", 5, "mixed-payload", 1099, writeMixed);
            Assert.That(replay.CommitPosition, Is.EqualTo(2));
            Assert.That(replay.WasIdempotentReplay, Is.True);

            var afterMixed = ReadSessionCounters(conn, SessionA);
            Assert.That(afterMixed, Is.EqualTo((2L, 2L, 6L, 1L, 1L, 1L, 1L, 1L)));

            // 验证 context_checkpoint 允许 status 合法推进，但禁止改写 event_id 或 slot 绑定。
            R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE context_checkpoint SET status = 'superseded' WHERE session_id = '{SessionA}' AND checkpoint_id = 'cp-mix';");
            var cpTamperEx = Assert.Throws<SqliteException>(() => R1BSchemaContract.ExecuteNonQuery(conn,
                $"UPDATE context_checkpoint SET event_id = 'tampered' WHERE session_id = '{SessionA}' AND checkpoint_id = 'cp-mix';"));
            Assert.That(cpTamperEx!.Message, Does.Contain("immutable"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task Round4_P2_TestPlaceholderBatch_CannotBypassBusinessCommitViaIdempotentReplay()
    {
        var (dir, dbPath) = await CreateUpgradedV3DatabaseAsync();
        try
        {
            using var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true);
            InsertSession(conn, SessionA);

            // A. SeedTestLifecycleBatch 写入测试占位批次。
            var seeded = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed-placeholder", 2, "seed-payload", 1000);
            Assert.That(seeded.CommitPosition, Is.EqualTo(1));
            Assert.That(seeded.WasIdempotentReplay, Is.False);

            var afterSeed = ReadSessionCounters(conn, SessionA);

            // B & C. 完整业务提交入口使用完全相同的 SessionId、CommitId、eventCount 和 canonicalPayload 重放 -> 必须拒绝且不执行 writeEvents 回调！
            var businessCallbackCount = 0;
            var bypassEx = Assert.Throws<ContractViolationException>(() =>
                R1BSchemaContract.CommitBatchIdempotently(conn, SessionA, "c-seed-placeholder", 2, "seed-payload", 1001,
                    (_, _, _) => businessCallbackCount++));
            Assert.That(bypassEx!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));
            Assert.That(businessCallbackCount, Is.EqualTo(0));

            // D. 验证原始批次、槽位、事件数量与 last_commit_position 全部保持原状。
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(afterSeed));

            // F. 测试准备入口自身的合法幂等重放仍然符合原有契约且不重复写入槽位。
            var seedReplay = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionA, "c-seed-placeholder", 2, "seed-payload", 1002);
            Assert.That(seedReplay.CommitPosition, Is.EqualTo(1));
            Assert.That(seedReplay.WasIdempotentReplay, Is.True);
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(afterSeed));

            // E. 合法完整业务提交使用相同身份和载荷重放仍然成功，不重复写入事实，不执行第二次回调。
            InsertBlob(conn, SessionA, "b-u1", "user_input", "turn:t1", "hi");
            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
                VALUES ('{SessionA}', 't1', 0, 'b-u1', 1, 1000);
                INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
                VALUES ('{SessionA}', 't1', 'r1', 0, 1, 1000);
                """);

            var validCallbackCount = 0;
            void WriteValidBusinessMessage(SqliteConnection c, SqliteTransaction tx, long pos)
            {
                validCallbackCount++;
                R1BSchemaContract.ReserveEventSlot(c, tx, SessionA, pos, 0, "ev-biz-0", "protocol_message");
                R1BSchemaContract.ExecuteNonQuery(c, $$"""
                    INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, created_commit_pos, created_event_index, event_id)
                    VALUES ('{{SessionA}}', 'm-biz-0', 0, 'r1', 'User', {{pos}}, 0, 'ev-biz-0');
                    """, tx);
            }

            var bizFirst = R1BSchemaContract.CommitBatchIdempotently(
                conn, SessionA, "c-biz-1", 1, "biz-payload", 1003, WriteValidBusinessMessage);
            Assert.That(bizFirst.CommitPosition, Is.EqualTo(2));
            Assert.That(bizFirst.WasIdempotentReplay, Is.False);
            Assert.That(validCallbackCount, Is.EqualTo(1));

            var afterBiz = ReadSessionCounters(conn, SessionA);
            var bizReplay = R1BSchemaContract.CommitBatchIdempotently(
                conn, SessionA, "c-biz-1", 1, "biz-payload", 1004, WriteValidBusinessMessage);
            Assert.That(bizReplay.CommitPosition, Is.EqualTo(2));
            Assert.That(bizReplay.WasIdempotentReplay, Is.True);
            Assert.That(validCallbackCount, Is.EqualTo(1));
            Assert.That(ReadSessionCounters(conn, SessionA), Is.EqualTo(afterBiz));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }
}
