using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.Contracts;

namespace TinyHarness.Tests.SessionStorage.R2A;

/// <summary>
///     <para>
///         验证隔离业务库 v2 → v3 建库、升级、重开、PRAGMA 与版本护栏、规范全定义核验、
///         <c>store_identity</c> 与 <c>schema_cookie</c> 漂移检测及中途故障整事务回滚。
///     </para>
///     <para>
///         Verifies isolated database v2-to-v3 creation, upgrade, reopening, PRAGMA and version guards, canonical
///         full-definition schema checks, <c>store_identity</c> and <c>schema_cookie</c> drift detection, and full
///         rollback on mid-upgrade faults.
///     </para>
/// </summary>
public sealed class R2ASchemaAndLifecycleTests
{
    private const string SessionA = "11111111111111111111111111111111";
    private const string Project1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private static R2ATestWorkspace CreateWorkspace() => new("schema");

    private static void ExecuteRaw(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(SessionSqlite.ConnectionString(dbPath, SqliteOpenMode.ReadWrite, 5));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string ReadJournalModeRaw(string dbPath)
    {
        using var conn = new SqliteConnection(SessionSqlite.ConnectionString(dbPath, SqliteOpenMode.ReadWrite, 5));
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    [Test]
    public async Task CoreV2AndV3CanonicalSchemas_MatchSessionStoreDatabaseAndFrozenContract()
    {
        Assert.That(SessionContentSchema.V3Tables, Is.EqualTo(R1BSchemaContract.V3Tables));
        Assert.That(SessionContentSchema.V3Indexes, Is.EqualTo(R1BSchemaContract.V3Indexes));
        Assert.That(SessionContentSchema.V3Triggers, Is.EqualTo(R1BSchemaContract.V3Triggers));
        Assert.That(SessionContentSchema.V3UpgradeSql.Replace("\r\n", "\n", StringComparison.Ordinal),
                    Is.EqualTo(R1BSchemaContract.V3UpgradeSql.Replace("\r\n", "\n", StringComparison.Ordinal)));

        // 验证规范 v2 基准与真实 SessionStoreDatabase 初始化产物完全一致。
        using var ws = CreateWorkspace();
        var v2 = new SessionStoreDatabase(ws.RootPath, isBusinessStore : false);
        await v2.InitializeAsync(CancellationToken.None);
        await using var conn = await v2.OpenAsync(SqliteOpenMode.ReadWrite, false, CancellationToken.None);
        var identity = SessionContentSchema.VerifyV2UpgradePreconditions(conn, tx : null);
        Assert.That(identity, Does.Match("^[0-9a-f]{32}$"));
    }

    [Test]
    public async Task ProbeAvailability_DoesNotCreateDatabaseOrLease_AndRejectsViewOnlyForeignDatabase()
    {
        using var ws = CreateWorkspace();
        var root = ws.RootPath;
        var db   = new SessionContentDatabase(root);

        var missing = await db.ProbeAvailabilityAsync(CancellationToken.None);
        Assert.That(missing.Status, Is.EqualTo(SessionContentDatabaseStatus.Missing));
        Assert.That(File.Exists(db.DatabasePath), Is.False);
        Assert.That(File.Exists(Path.Combine(root, SessionStoreMigration.LeaseFileName)), Is.False);

        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => db.UpgradeExistingV2Async(CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => db.OpenExistingV3Async(CancellationToken.None));
        Assert.That(File.Exists(db.DatabasePath), Is.False);

        // 仅含 VIEW 而无表的外部库不得被误判为空库 NeedsSchema。
        await using (var raw = new SqliteConnection(SessionSqlite.ConnectionString(db.DatabasePath, SqliteOpenMode.ReadWriteCreate, 5)))
        {
            await raw.OpenAsync();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "CREATE VIEW foreign_view AS SELECT 1 AS x;";
            cmd.ExecuteNonQuery();
        }

        var viewOnly = await db.ProbeAvailabilityAsync(CancellationToken.None);
        Assert.That(viewOnly.Status, Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => db.CreateNewAsync(CancellationToken.None));

        File.Delete(db.DatabasePath);
        await File.WriteAllBytesAsync(db.DatabasePath, []);
        var blank = await db.ProbeAvailabilityAsync(CancellationToken.None);
        Assert.That(blank.Status, Is.EqualTo(SessionContentDatabaseStatus.NeedsSchema));

        await File.WriteAllTextAsync(db.DatabasePath, "not-a-sqlite-db");
        var damaged = await db.ProbeAvailabilityAsync(CancellationToken.None);
        Assert.That(damaged.Status, Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => db.CreateNewAsync(CancellationToken.None));
        Assert.That(await File.ReadAllTextAsync(db.DatabasePath), Is.EqualTo("not-a-sqlite-db"));
    }

    [Test]
    public async Task CreateNew_RefusesSecondCreate_AndLegacyV2DatabaseReportsUnsupported()
    {
        using var ws = CreateWorkspace();
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        // 重复 CreateNewAsync 必须拒绝，绝不在已有 v3 上调 v2 初始化。
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => db.CreateNewAsync(CancellationToken.None));

        // 生产 v2 SessionStoreDatabase 必须将 v3 判为 Unsupported。
        var legacyV2 = new SessionStoreDatabase(ws.RootPath, isBusinessStore : false);
        Assert.That((await legacyV2.GetAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionStoreDatabaseStatus.Unsupported));

        await using var conn = await new SessionContentDatabase(ws.RootPath).OpenExistingV3Async(CancellationToken.None);
        Assert.That(conn.DefaultTimeout, Is.EqualTo(SessionContentDatabase.ExpectedProviderTimeoutSeconds));
        Assert.That(SessionContentSchema.ReadMetaString(conn, null, SessionStoreDatabase.SchemaVersionKey), Is.EqualTo("3"));
        Assert.That(SessionContentSchema.ReadMetaString(conn, null, SessionContentSchema.ContentFormatVersionKey), Is.EqualTo("1"));
        Assert.That(SessionContentSchema.ReadMetaString(conn, null, SessionContentSchema.ContentCutoverStateKey), Is.EqualTo("None"));
    }

    [Test]
    public async Task RegularV3Operations_RejectUnsupportedVersionAndNonNoneCutoverWithoutMutatingJournal_AndDetectReplacedStoreIdentity()
    {
        using var ws1 = CreateWorkspace();
        using var ws2 = CreateWorkspace();
        var db = new SessionContentDatabase(ws1.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await using (await db.OpenExistingV3Async(CancellationToken.None)) { }

        // 1. 切回 DELETE journal 并篡改 schema_version=99 -> 所有常规入口拒绝且不改写 journal。
        ExecuteRaw(db.DatabasePath, "PRAGMA journal_mode=DELETE; UPDATE store_meta SET value = '99' WHERE key = 'schema_version';");
        Assert.That(ReadJournalModeRaw(db.DatabasePath), Is.EqualTo("delete").IgnoreCase);

        var attachments = new SessionContentAttachmentStore(db);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            attachments.MarkSessionTombstonePendingAsync(SessionA, 1000, CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            attachments.ScanOrphanFilesAsync(CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            attachments.ReclaimOrphanFilesAsync(CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            db.OpenExistingV3Async(CancellationToken.None));
        Assert.That(ReadJournalModeRaw(db.DatabasePath), Is.EqualTo("delete").IgnoreCase);

        // 2. 恢复 schema_version=3 但将 content_cutover_state 改为 Switching / Importing / Completed ->
        //    隔离普通入口全部拒绝且不改写 journal 或写入墓碑。
        foreach (var blockedState in new[] { "Switching", "Importing", "Completed" })
        {
            ExecuteRaw(db.DatabasePath,
                       $"UPDATE store_meta SET value = '3' WHERE key = 'schema_version'; " +
                       $"UPDATE store_meta SET value = '{blockedState}' WHERE key = 'content_cutover_state';");
            Assert.That((await db.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                        Is.EqualTo(SessionContentDatabaseStatus.CutoverBlocked));
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                attachments.MarkSessionTombstonePendingAsync(SessionA, 1001, CancellationToken.None));
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                db.OpenExistingV3Async(CancellationToken.None));
            Assert.That(ReadJournalModeRaw(db.DatabasePath), Is.EqualTo("delete").IgnoreCase);
        }

        // 确认拒绝期间未写入任何墓碑行。
        using (var rawCheck = new SqliteConnection(SessionSqlite.ConnectionString(db.DatabasePath, SqliteOpenMode.ReadWrite, 5)))
        {
            rawCheck.Open();
            using var cmd = rawCheck.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM session_tombstone;";
            Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(0L));
        }

        // 3. 替换为 store_identity 不同的另一个 v3 库 -> 必须拒绝。
        var otherDb = new SessionContentDatabase(ws2.RootPath);
        await otherDb.CreateNewAsync(CancellationToken.None);
        ExecuteRaw(otherDb.DatabasePath, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;");
        File.Copy(otherDb.DatabasePath, db.DatabasePath, overwrite : true);

        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            db.OpenVerifiedV3ConnectionAsync(CancellationToken.None));
    }

    [Test]
    public async Task UpgradeExistingV2_PreservesData_RejectsResidualContentMetaAndTamperedV2Tombstone_AndRollsBackOnFault()
    {
        using var ws1 = CreateWorkspace();
        using var ws2 = CreateWorkspace();
        using var ws3 = CreateWorkspace();
        using var ws4 = CreateWorkspace();

        // 1. v2 库残留 content_format_version -> 拒绝升级，不静默覆盖。
        var v2Res = new SessionStoreDatabase(ws1.RootPath, isBusinessStore : false);
        await v2Res.InitializeAsync(CancellationToken.None);
        ExecuteRaw(v2Res.DatabasePath,
                   "INSERT INTO store_meta (key, value) VALUES ('content_format_version', '1');");
        var dbRes = new SessionContentDatabase(ws1.RootPath);
        Assert.That((await dbRes.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => dbRes.UpgradeExistingV2Async(CancellationToken.None));

        // 2. v2 墓碑表结构被篡改（去掉 CHECK 约束）-> 拒绝升级。
        var v2Bad = new SessionStoreDatabase(ws2.RootPath, isBusinessStore : false);
        await v2Bad.InitializeAsync(CancellationToken.None);
        ExecuteRaw(v2Bad.DatabasePath, """
            DROP TABLE session_tombstone;
            CREATE TABLE session_tombstone (
                session_id    TEXT NOT NULL PRIMARY KEY,
                state         TEXT NOT NULL,
                requested_utc INTEGER NOT NULL,
                updated_utc   INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX ix_session_tombstone_state ON session_tombstone (state, session_id);
            """);
        var dbBad = new SessionContentDatabase(ws2.RootPath);
        Assert.That((await dbBad.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => dbBad.UpgradeExistingV2Async(CancellationToken.None));

        // 3. v2 库中存在未授权额外触发器 -> 升级前必须拒绝。
        var v2ExtraTrig = new SessionStoreDatabase(ws4.RootPath, isBusinessStore : false);
        await v2ExtraTrig.InitializeAsync(CancellationToken.None);
        ExecuteRaw(v2ExtraTrig.DatabasePath,
                   "CREATE TRIGGER trg_rogue_v2 AFTER INSERT ON project BEGIN SELECT 1; END;");
        var dbExtraTrig = new SessionContentDatabase(ws4.RootPath);
        Assert.That((await dbExtraTrig.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => dbExtraTrig.UpgradeExistingV2Async(CancellationToken.None));

        // 4. 合法 v2 库：先验证中途注入失败完整回滚，再正常升级并保留组织数据/归属/墓碑/身份。
        var v2Ok = new SessionStoreDatabase(ws3.RootPath, isBusinessStore : false);
        await v2Ok.InitializeAsync(CancellationToken.None);
        ExecuteRaw(v2Ok.DatabasePath, $"""
            INSERT INTO project (id, name, root_path, root_key, revision, is_deleting, created_utc, updated_utc)
            VALUES ('{Project1}', 'Alpha', 'C:\work\alpha', 'c:\work\alpha', 1, 0, 1000, 1000);
            INSERT INTO session_placement (session_id, project_id, updated_utc)
            VALUES ('{SessionA}', '{Project1}', 1000);
            INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc)
            VALUES ('22222222222222222222222222222222', 'deleted', 1000, 1000);
            """);

        string? originalIdentity;
        await using (var preConn = await v2Ok.OpenAsync(SqliteOpenMode.ReadWrite, false, CancellationToken.None))
            originalIdentity = SessionContentSchema.ReadMetaString(preConn, null, SessionStoreDatabase.StoreIdentityKey);

        var dbOk = new SessionContentDatabase(ws3.RootPath);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            dbOk.UpgradeExistingV2Async(
                CancellationToken.None,
                afterDdlFaultHook : (_, _) => throw new IOException("Simulated crash after DDL.")));

        Assert.That((await dbOk.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.NeedsV3Upgrade));

        await dbOk.UpgradeExistingV2Async(CancellationToken.None);
        await using var conn = await dbOk.OpenExistingV3Async(CancellationToken.None);
        Assert.That(SessionContentSchema.ReadMetaString(conn, null, SessionStoreDatabase.StoreIdentityKey),
                    Is.EqualTo(originalIdentity));

        using (var projCmd = conn.CreateCommand())
        {
            projCmd.CommandText = "SELECT name FROM project WHERE id = $id;";
            projCmd.Parameters.AddWithValue("$id", Project1);
            Assert.That(projCmd.ExecuteScalar(), Is.EqualTo("Alpha"));
        }

        using (var placeCmd = conn.CreateCommand())
        {
            placeCmd.CommandText = "SELECT project_id FROM session_placement WHERE session_id = $sid;";
            placeCmd.Parameters.AddWithValue("$sid", SessionA);
            Assert.That(placeCmd.ExecuteScalar(), Is.EqualTo(Project1));
        }

        using (var tombCmd = conn.CreateCommand())
        {
            tombCmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id = '22222222222222222222222222222222';";
            Assert.That(tombCmd.ExecuteScalar(), Is.EqualTo("deleted"));
        }
    }

    [Test]
    public async Task CanonicalSchemaVerification_RejectsWhenZeroTrigger_WhereAndZeroIndex_UnauthorizedExtraTrigger_AndSchemaCookieDrift()
    {
        using var ws = CreateWorkspace();
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await using (await db.OpenExistingV3Async(CancellationToken.None)) { }

        // 反例 1：同名触发器增加 WHEN 0 使其永不触发。
        ExecuteRaw(db.DatabasePath, """
            DROP TRIGGER trg_content_blob_no_update;
            CREATE TRIGGER trg_content_blob_no_update
            BEFORE UPDATE ON content_blob
            WHEN 0
            BEGIN
                SELECT RAISE(ABORT, 'content_blob is append-only and cannot be updated.');
            END;
            """);

        await Assert.ThrowsAsync<SessionStoreDatabaseException>(async () =>
        {
            await using var _ = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        });

        // 恢复触发器，再构造反例 2：未授权额外触发器（如 INSERT 后篡改投影）-> 必须拒绝。
        ExecuteRaw(db.DatabasePath, """
            DROP TRIGGER trg_content_blob_no_update;
            CREATE TRIGGER trg_content_blob_no_update
            BEFORE UPDATE ON content_blob
            BEGIN
                SELECT RAISE(ABORT, 'content_blob is append-only and cannot be updated.');
            END;
            CREATE TRIGGER trg_rogue_after_insert
            AFTER INSERT ON protocol_message
            BEGIN
                DELETE FROM protocol_message_part WHERE session_id = NEW.session_id AND message_id = NEW.message_id;
            END;
            """);

        Assert.That((await db.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(async () =>
        {
            await using var _ = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        });

        // 移除额外触发器，再构造反例 3：部分索引追加 AND 0。
        ExecuteRaw(db.DatabasePath, """
            DROP TRIGGER trg_rogue_after_insert;
            DROP INDEX ix_timeline_session_run_pos;
            CREATE INDEX ix_timeline_session_run_pos
                ON timeline_entry (session_id, run_id, first_commit_position, first_event_index)
                WHERE run_id IS NOT NULL AND 0;
            """);

        Assert.That((await db.ProbeAvailabilityAsync(CancellationToken.None)).Status,
                    Is.EqualTo(SessionContentDatabaseStatus.Damaged));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(async () =>
        {
            await using var _ = await db.OpenExistingV3Async(CancellationToken.None);
        });
    }
}
