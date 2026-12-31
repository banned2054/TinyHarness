using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R5;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;

namespace TinyHarness.Tests.SessionStorage.R6;

/// <summary>
///     <para>验证 R6-A Core 层统一权威打开、全新空目录初始化、生产 Completed 写门控与 S8 只读分流。</para>
///     <para>Verifies R6-A Core authoritative open, fresh empty-directory bootstrap, production Completed write gates, and S8 read-only routing.</para>
/// </summary>
[Platform("Win")]
public class StoreRuntimeBootstrapTests
{
    private static readonly string EmptyRootSha256 =
        Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty));

    [TestCase(false)]
    [TestCase(true)]
    public async Task EmptyOrMissingDirectoryBootstrapsToVerifiedS7(bool precreateEmptyDirectory)
    {
        using var parent = new TestTempDir();
        var root = precreateEmptyDirectory
            ? Directory.CreateDirectory(Path.Combine(parent.Root, "empty-store")).FullName
            : Path.Combine(parent.Root, "new-store");

        var opened = await SessionStoreRuntime.OpenOrInitializeAsync(root, CancellationToken.None);
        Assert.That(opened.WasInitialized, Is.True);
        Assert.That(opened.AccessState, Is.EqualTo(MigrationState.S7));
        Assert.That(opened.StoreEpoch, Is.EqualTo(1));
        Assert.That(opened.Warning, Is.Null);
        Assert.That(opened.IndexDisabled, Is.True);
        Assert.That(opened.IsReadOnly, Is.False);
        Assert.That(opened.Database.Mode, Is.EqualTo(SessionContentDatabaseMode.ProductionCompleted));
        Assert.That(opened.Database.ExpectedStoreIdentity, Is.EqualTo(opened.StoreIdentity));
        Assert.That(opened.Database.ExpectedStoreEpoch, Is.EqualTo(1));
        Assert.That(opened.LegacySourceFingerprint, Is.EqualTo(EmptyRootSha256));

        // 零 JSONL、零 session-index.db、零 SQLite 旁文件。
        var fileNames = Directory.GetFileSystemEntries(root)
                                 .Select(Path.GetFileName)
                                 .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                                 .ToArray();
        Assert.That(fileNames, Is.EquivalentTo(new[]
        {
            SessionContentMigrationMarkers.ContentFile,
            SessionStoreDatabase.DatabaseFileName,
            SessionStoreMigration.LeaseFileName,
            SessionStoreMigration.MarkerFileName
        }));

        // 核对三份权威证据内容与身份完全一致。
        var org = SessionContentMigrationMarkers.ParseOrganization(
            await File.ReadAllBytesAsync(Path.Combine(root, SessionStoreMigration.MarkerFileName)));
        var content = SessionContentMigrationMarkers.ParseContent(
            await File.ReadAllBytesAsync(Path.Combine(root, SessionContentMigrationMarkers.ContentFile)));
        Assert.That(org.Schema, Is.EqualTo(SessionContentMigrationMarkers.V2));
        Assert.That(org.StoreIdentity, Is.EqualTo(opened.StoreIdentity));
        Assert.That(org.UpgradedForContentMigrationId, Is.EqualTo(content.ContentMigrationId));
        Assert.That(org.Batches.Values.All(b => b.State == "switched" && b.SourceFingerprint == EmptyRootSha256), Is.True);
        Assert.That(content.Schema, Is.EqualTo(SessionContentMigrationMarkers.ContentSchema));
        Assert.That(content.State, Is.EqualTo(SessionContentSchema.ContentCutoverCompleted));
        Assert.That(content.StoreIdentity, Is.EqualTo(opened.StoreIdentity));
        Assert.That(content.OrganizationMigrationId, Is.EqualTo(org.MigrationId));
        Assert.That(content.SqliteSchemaVersion, Is.EqualTo(3));
        Assert.That(content.ContentFormatVersion, Is.EqualTo(1));
        Assert.That(content.LegacyRootSnapshot, Is.Not.Null);
        Assert.That(content.LegacyRootSnapshot!.LegacyFileFingerprints, Is.Empty);

        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='schema_version'"), Is.EqualTo("3"));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='content_format_version'"), Is.EqualTo("1"));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='content_cutover_state'"), Is.EqualTo("Completed"));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='store_identity'"), Is.EqualTo(opened.StoreIdentity));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='migration_id'"), Is.EqualTo(org.MigrationId));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='content_migration_id'"), Is.EqualTo(content.ContentMigrationId));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='content_migration_v1.source'"), Is.EqualTo(EmptyRootSha256));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='post_cutover_write_count'"), Is.EqualTo("0"));
        Assert.That(QueryScalar(root, "SELECT value FROM store_meta WHERE key='store_epoch'"), Is.EqualTo("1"));

        // 关闭重开后 Probe 与 Access 均稳定识别为 S7。
        var probe = await SessionContentMigrationProbe.InspectAsync(root, 0, CancellationToken.None);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S7));
        Assert.That(probe.Blocks, Is.Empty);
        Assert.That(probe.StoreEpoch, Is.EqualTo(1));

        var access = await SessionContentAccess.OpenAsync(root, CancellationToken.None);
        Assert.That(access.State, Is.EqualTo(MigrationState.S7));
        Assert.That(access.StoreIdentity, Is.EqualTo(opened.StoreIdentity));
        Assert.That(access.StoreEpoch, Is.EqualTo(1));

        var reopened = await SessionStoreRuntime.OpenOrInitializeAsync(root, CancellationToken.None);
        Assert.That(reopened.WasInitialized, Is.False);
        Assert.That(reopened.AccessState, Is.EqualTo(MigrationState.S7));
        Assert.That(reopened.StoreIdentity, Is.EqualTo(opened.StoreIdentity));
        Assert.That(reopened.StoreEpoch, Is.EqualTo(1));
    }

    [TestCase("zero-byte-db")]
    [TestCase("orphan-org-marker")]
    [TestCase("orphan-content-marker")]
    [TestCase("orphan-idle-lock")]
    [TestCase("unknown-file")]
    public async Task NonEmptyDirectoryIsNeverTreatedAsEmpty(string kind)
    {
        using var dir = new TestTempDir();
        switch (kind)
        {
            case "zero-byte-db" :
                File.WriteAllBytes(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName), []);
                break;
            case "orphan-org-marker" :
                File.WriteAllText(Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName), Upgraded);
                break;
            case "orphan-content-marker" :
                File.WriteAllText(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile), Completed);
                break;
            case "orphan-idle-lock" :
                File.WriteAllBytes(Path.Combine(dir.Root, SessionStoreMigration.LeaseFileName), []);
                break;
            case "unknown-file" :
                File.WriteAllText(Path.Combine(dir.Root, "notes.txt"), "do not overwrite");
                break;
        }

        var before = SnapshotDirectory(dir.Root);
        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None));
        Assert.That(ex, Is.Not.Null);
        Assert.That(SnapshotDirectory(dir.Root), Is.EqualTo(before));
    }

    [TestCase("after-database")]
    [TestCase("after-org-marker")]
    public async Task InterruptedInitializationRejectsSubsequentNormalOpen(string faultPoint)
    {
        using var parent = new TestTempDir();
        var root = Path.Combine(parent.Root, "interrupted-store");

        await Assert.ThrowsAsync<IOException>(() => SessionStoreRuntime.OpenOrInitializeAsync(
            root,
            CancellationToken.None,
            stage =>
            {
                if (stage == faultPoint)
                    throw new IOException($"Simulated crash at {stage}.");
            }));

        Assert.That(File.Exists(Path.Combine(root, SessionContentMigrationMarkers.ContentFile)), Is.False);
        var before = SnapshotDirectory(root);

        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => SessionStoreRuntime.OpenOrInitializeAsync(root, CancellationToken.None));
        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        Assert.That(SnapshotDirectory(root), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Repeat(10)]
    public async Task ConcurrentFirstOpenInitializesOnceOrReopensSameS7Identity(bool precreateEmptyDirectory)
    {
        using var parent = new TestTempDir();
        var root = precreateEmptyDirectory
            ? Directory.CreateDirectory(Path.Combine(parent.Root, "race-empty")).FullName
            : Path.Combine(parent.Root, "race-missing");

        var taskA = Task.Run(() => SessionStoreRuntime.OpenOrInitializeAsync(root, CancellationToken.None));
        var taskB = Task.Run(() => SessionStoreRuntime.OpenOrInitializeAsync(root, CancellationToken.None));
        var results = await Task.WhenAll(taskA, taskB);

        Assert.That(results.All(r => r.AccessState == MigrationState.S7), Is.True);
        Assert.That(results[0].StoreIdentity, Is.EqualTo(results[1].StoreIdentity));
        Assert.That(results.All(r => r.StoreEpoch == 1), Is.True);
        Assert.That(results.Count(r => r.WasInitialized), Is.EqualTo(1));

        var probe = await SessionContentMigrationProbe.InspectAsync(root, 0, CancellationToken.None);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S7));
        Assert.That(probe.Blocks, Is.Empty);
    }

    [Test]
    public async Task ProductionCompletedEnforcesIdentityEpochTombstoneAndIncrementsWriteCount()
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var sessionId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var store = new SessionContentIncrementalStore(runtime.Database))
        {
            await store.CreateSessionAsync(sessionId, dir.Root, "test-model", now, CancellationToken.None);
            Assert.That(ReadWriteCount(dir.Root), Is.EqualTo(1));

            var batch = new SessionContentBatchRequest(
                sessionId,
                "commit-1",
                ExpectedParentPosition : 0,
                now + 1,
                [new StartTurnWithUserMessageFact("turn-1", 0, "hi", "msg-0", 0, "disp-0", "evt-1")]);
            var receipt = await store.CommitBatchAsync(batch, CancellationToken.None);
            Assert.That(receipt.CommitPosition, Is.EqualTo(1));
            Assert.That(ReadWriteCount(dir.Root), Is.EqualTo(2));

            // 幂等重放不额外增加 post_cutover_write_count。
            var replay = await store.CommitBatchAsync(batch, CancellationToken.None);
            Assert.That(replay.WasIdempotentReplay, Is.True);
            Assert.That(ReadWriteCount(dir.Root), Is.EqualTo(2));
        }

        // 深浅校验拒绝错误的 store_identity。
        var wrongIdentityDb = SessionContentDatabase.ForProductionCompleted(
            dir.Root, new string('0', 32), runtime.StoreEpoch);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(
            () => wrongIdentityDb.OpenExistingV3Async(CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(
            () => wrongIdentityDb.OpenVerifiedV3ConnectionAsync(CancellationToken.None));
        var wrongIdWriteEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => wrongIdentityDb.EnsureProductionWritableAsync(CancellationToken.None));
        Assert.That(wrongIdWriteEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 深浅校验拒绝错误的 store_epoch。
        var wrongEpochDb = SessionContentDatabase.ForProductionCompleted(
            dir.Root, runtime.StoreIdentity, runtime.StoreEpoch + 1);
        var deepEpochEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => wrongEpochDb.OpenExistingV3Async(CancellationToken.None));
        Assert.That(deepEpochEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        var shallowEpochEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => wrongEpochDb.OpenVerifiedV3ConnectionAsync(CancellationToken.None));
        Assert.That(shallowEpochEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 墓碑阻断写入。
        ExecuteSql(dir.Root, $"INSERT INTO session_tombstone VALUES ('{sessionId}', 'pending', {now}, {now});");
        var tombstoneEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => runtime.Database.EnsureProductionWritableAsync(CancellationToken.None, sessionId));
        Assert.That(tombstoneEx!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        ExecuteSql(dir.Root, $"DELETE FROM session_tombstone WHERE session_id = '{sessionId}';");

        // 缺失持久化 store_epoch 时生产模式必须拒开。
        ExecuteSql(dir.Root, "DELETE FROM store_meta WHERE key = 'store_epoch';");
        var missingEpochEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => runtime.Database.OpenExistingV3Async(CancellationToken.None));
        Assert.That(missingEpochEx!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
    }

    [Test]
    public async Task ProductionS8IsStrictlyReadOnlyWithDriftWarningAndNoWritePragmas()
    {
        using var dir = new TestTempDir();
        var s7 = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var sessionId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await using (var s7Store = new SessionContentIncrementalStore(s7.Database))
        {
            await s7Store.CreateSessionAsync(sessionId, dir.Root, "test-model", now, CancellationToken.None);
            await s7Store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sessionId, "s7-commit-1", 0, now + 1,
                    [new StartTurnWithUserMessageFact("turn-1", 0, "hello s8", "msg-0", 0, "disp-0", "evt-1")]),
                CancellationToken.None);
            await s7Store.CheckpointTruncateAsync(CancellationToken.None);
        }

        // 引入旧根文件触发 S8 漂移。
        File.WriteAllText(Path.Combine(dir.Root, "sidebar-preferences.json"), "{}");
        var dbPath = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName);
        var dbHashBefore = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dbPath)));

        var s8 = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        Assert.That(s8.AccessState, Is.EqualTo(MigrationState.S8));
        Assert.That(s8.Warning, Is.EqualTo(SessionContentAccess.LegacyDriftWarning));
        Assert.That(s8.IsReadOnly, Is.True);
        Assert.That(s8.Database.Mode, Is.EqualTo(SessionContentDatabaseMode.ProductionReadOnlyS8));

        // 列表、详情与会话快照只读可用，且不会产生旁文件或修改主库字节。
        var list = await SessionContentIsolatedRuntime.ListSessionsAsync(s8.Database, 10, CancellationToken.None);
        Assert.That(list.Select(e => e.SessionId), Is.EqualTo(new[] { sessionId }));
        var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(s8.Database, sessionId, CancellationToken.None);
        Assert.That(detail, Is.Not.Null);
        Assert.That(File.Exists(dbPath + "-wal"), Is.False);
        Assert.That(File.Exists(dbPath + "-shm"), Is.False);

        // 连接必须为真只读且未执行任何写 PRAGMA。
        await using (var roConn = await s8.Database.OpenExistingV3Async(CancellationToken.None))
        {
            Assert.That(roConn.ConnectionString, Does.Contain("Mode=ReadOnly"));
            var directWriteEx = Assert.Throws<SqliteException>(() =>
            {
                using var cmd = roConn.CreateCommand();
                cmd.CommandText = "INSERT INTO store_meta (key, value) VALUES ('x', 'y');";
                cmd.ExecuteNonQuery();
            });
            Assert.That(directWriteEx!.SqliteErrorCode, Is.EqualTo(8));
            var txEx = Assert.Throws<SessionContentStoreException>(() => s8.Database.BeginVerifiedV3WriteTransaction(roConn));
            Assert.That(txEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
        }

        // 所有写入口均返回 ReadOnly。
        await using (var s8Store = new SessionContentIncrementalStore(s8.Database))
        {
            var createEx = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                s8Store.CreateSessionAsync(Guid.NewGuid().ToString("N"), dir.Root, "m", now, CancellationToken.None));
            Assert.That(createEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));

            var commitEx = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                s8Store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sessionId, "s8-blocked", 1, now + 2,
                        [new RecordControlEventFact("ping", "{}", "evt-2")]),
                    CancellationToken.None));
            Assert.That(commitEx!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
        }

        var dbHashAfter = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(dbPath)));
        Assert.That(dbHashAfter, Is.EqualTo(dbHashBefore));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LegacyS1AndS2RequireMigrationAndLeaveEveryByteUntouched(bool createS2)
    {
        using var dir = new TestTempDir();
        if (createS2)
            PreflightTests.CreateDatabase(dir.Root, v3 : false, extra : "");

        File.WriteAllText(Path.Combine(dir.Root, Store + SessionLogFormat.LogFileSuffix), "{\"stub\":true}\n");
        File.WriteAllText(Path.Combine(dir.Root, "projects.json"), "{}");
        var before = SnapshotDirectory(dir.Root);

        var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None));
        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        Assert.That(ex.Message, Does.Contain("Migration required"));
        Assert.That(ex.Message, Does.Contain(createS2 ? "S2" : "S1"));
        Assert.That(SnapshotDirectory(dir.Root), Is.EqualTo(before));
    }

    [Test]
    public async Task S3ToS6S9UnsupportedVersionAndConflictsAreRejected()
    {
        // S3: org v1 + content Importing + db v3 Importing
        using (var s3 = new TestTempDir())
        {
            MigrationImportTests.Seed(s3.Root, organization : true);
            await SessionContentMigrationImporter.ImportAsync(s3.Root, CancellationToken.None);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(s3.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
            Assert.That(ex.Message, Does.Contain("S3"));
        }

        // S4: org v1 + content Switching + db v3 Switching
        using (var s4 = new TestTempDir())
        {
            MigrationImportTests.Seed(s4.Root, organization : true);
            await SessionContentMigrationImporter.ImportAsync(s4.Root, CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(async () => await SessionContentCutover.SwitchAsync(
                s4.Root, CancellationToken.None, cut : p =>
                {
                    if (p == "after-internal-switching") throw new IOException("stop-s4");
                }));
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(s4.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
            Assert.That(ex.Message, Does.Contain("S4"));
        }

        // S5: org v2 + content Switching + db v3 Completed
        using (var s5 = new TestTempDir())
        {
            MigrationImportTests.Seed(s5.Root, organization : true);
            await SessionContentMigrationImporter.ImportAsync(s5.Root, CancellationToken.None);
            await Assert.ThrowsAsync<IOException>(async () => await SessionContentCutover.SwitchAsync(
                s5.Root, CancellationToken.None, cut : p =>
                {
                    if (p == "before-external-completed") throw new IOException("stop-s5");
                }));
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(s5.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
            Assert.That(ex.Message, Does.Contain("S5"));
        }

        // S6: org v2 + content Completed + db missing
        using (var s6 = new TestTempDir())
        {
            File.WriteAllText(Path.Combine(s6.Root, SessionStoreMigration.MarkerFileName), Upgraded);
            File.WriteAllText(Path.Combine(s6.Root, SessionContentMigrationMarkers.ContentFile), Completed);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(s6.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
            Assert.That(ex.Message, Does.Contain("S6"));
        }

        // 未知 schema_version=4
        using (var v4 = new TestTempDir())
        {
            await SessionStoreRuntime.OpenOrInitializeAsync(v4.Root, CancellationToken.None);
            ExecuteSql(v4.Root, "UPDATE store_meta SET value='4' WHERE key='schema_version';");
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(v4.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.UnsupportedVersion));
        }

        // 状态冲突：org v1 但库为 Completed
        using (var conflict = new TestTempDir())
        {
            await SessionStoreRuntime.OpenOrInitializeAsync(conflict.Root, CancellationToken.None);
            File.WriteAllText(Path.Combine(conflict.Root, SessionStoreMigration.MarkerFileName), Organization);
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(conflict.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
            Assert.That(ex.Message, Does.Contain("S9"));
        }

        // 打开失败：数据库文件被损坏为非 SQLite 字节，保留原错误码且不掩盖。
        using (var corrupt = new TestTempDir())
        {
            await SessionStoreRuntime.OpenOrInitializeAsync(corrupt.Root, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(corrupt.Root, SessionStoreDatabase.DatabaseFileName),
                               "not-a-sqlite-database"u8.ToArray());
            var ex = await Assert.ThrowsAsync<SessionContentStoreException>(
                () => SessionStoreRuntime.OpenOrInitializeAsync(corrupt.Root, CancellationToken.None));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            Assert.That(ex.SqliteErrorCode, Is.EqualTo(26));
        }
    }

    [Test]
    public async Task IsolatedNoneModeRemainsUnchanged()
    {
        using var dir = new TestTempDir();
        var db = new SessionContentDatabase(dir.Root);
        Assert.That(db.Mode, Is.EqualTo(SessionContentDatabaseMode.IsolatedNone));

        await db.CreateNewAsync(CancellationToken.None);
        Assert.That(QueryScalar(dir.Root, "SELECT value FROM store_meta WHERE key='content_cutover_state'"), Is.EqualTo("None"));
        Assert.That(QueryScalar(dir.Root, "SELECT value FROM store_meta WHERE key='post_cutover_write_count'"), Is.Null);

        await using var store = new SessionContentIncrementalStore(db);
        var sessionId = Guid.NewGuid().ToString("N");
        await store.CreateSessionAsync(sessionId, dir.Root, "test-model", 1000, CancellationToken.None);
        Assert.That(QueryScalar(dir.Root, "SELECT value FROM store_meta WHERE key='post_cutover_write_count'"), Is.Null);

        // 隔离 None 模式仍拒绝 Completed 库。
        using var prodDir = new TestTempDir();
        await SessionStoreRuntime.OpenOrInitializeAsync(prodDir.Root, CancellationToken.None);
        var isoOnProd = new SessionContentDatabase(prodDir.Root);
        var avail = await isoOnProd.ProbeAvailabilityAsync(CancellationToken.None);
        Assert.That(avail.Status, Is.EqualTo(SessionContentDatabaseStatus.CutoverBlocked));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => isoOnProd.OpenExistingV3Async(CancellationToken.None));
    }

    private static ulong ReadWriteCount(string root) =>
        ulong.Parse((string)QueryScalar(root, "SELECT value FROM store_meta WHERE key='post_cutover_write_count'")!);

    private static object? QueryScalar(string root, string sql)
    {
        var dbPath = Path.Combine(root, SessionStoreDatabase.DatabaseFileName);
        var hasWal = File.Exists(dbPath + "-wal");
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = hasWal ? dbPath : new Uri(dbPath).AbsoluteUri + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void ExecuteSql(string root, string sql)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, SessionStoreDatabase.DatabaseFileName),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString();
        using var conn = new SqliteConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static string[] SnapshotDirectory(string root)
    {
        var result = new List<string>();
        foreach (var path in Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                                      .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            var sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            result.Add($"{rel}:{sha}");
        }
        return result.ToArray();
    }
}
