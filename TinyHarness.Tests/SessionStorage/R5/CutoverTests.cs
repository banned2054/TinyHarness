using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using static TinyHarness.Tests.SessionStorage.R5.MigrationImportTests;

namespace TinyHarness.Tests.SessionStorage.R5;

[Platform("Win")]
public class CutoverTests
{
    private static readonly byte[] SamplePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

    internal static (string LogPath, string ImagePath, string LegacyJsonPath) SeedWithImageAndJson(
        string root, bool organization = true, string extra = "")
    {
        var logPath = Seed(root, organization, extra);
        var sha = Convert.ToHexStringLower(SHA256.HashData(SamplePng));
        var attId = Guid.NewGuid();
        var image = new UserImageAttachment(attId, 1, "image/png", SamplePng.Length, sha, 1, 1);
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]);
        var text = input.ValidateAndGetText();
        var imgFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, "turn2", null, 0, input).ToRecord();
        var turn2 = new SessionLogTurn("turn2", text, Now.AddSeconds(5)) { ImageInputId = input.Id };
        var msg = ("message", JsonSerializer.SerializeToElement(
            new SessionLogMessage(new() { Role = "User", Content = text, ImageInputId = input.Id }),
            Json.SessionLogMessage));

        var imgDir = Directory.CreateDirectory(Path.Combine(root, Store + ".images"));
        var imgPath = Path.Combine(imgDir.FullName, attId.ToString("N") + ".original");
        File.WriteAllBytes(imgPath, SamplePng);
        File.AppendAllText(logPath, Line(Batch(3, (imgFact.Kind, imgFact.Payload),
            ("turn", JsonSerializer.SerializeToElement(turn2, Json.SessionLogTurn)), msg)));

        var legacyJsonPath = Path.Combine(root, "sidebar-preferences.json");
        File.WriteAllText(legacyJsonPath, "{}");
        return (logPath, imgPath, legacyJsonPath);
    }

    internal static async Task<ContentAuthorityMarker> ImportAndSwitchAsync(
        string root, bool organization = true, string? preservation = null)
    {
        await SessionContentMigrationImporter.ImportAsync(root, default, preservation);
        return await SessionContentCutover.SwitchAsync(root, default, preservationDirectory: preservation);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DualSourceCutoverReachesS7AndVerifiesArchiveAndEpoch(bool organization)
    {
        using var dir = new TestTempDir();
        using var preservation = new TestTempDir();
        var (logPath, imgPath, legacyJsonPath) = SeedWithImageAndJson(dir.Root, organization);
        await SessionLegacyPreservation.CreateAsync(dir.Root, preservation.Root, default);

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default, preservation.Root);
        var beforeEpoch = (long)Convert.ToInt64(Sql(dir.Root,
            "SELECT COALESCE((SELECT value FROM store_meta WHERE key='store_epoch'), '1')"));

        // 读取切换前游标，验证切换后 epoch 递增使旧游标失效。
        SessionContentTimelineCursor oldCursor;
        using (var db = SessionContentStoreEpoch.Open(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName)))
        {
            var tail = SessionContentQueryStore.SelectTail(
                db, null, Store, SessionContentWindowScope.Main, 1, 4096);
            oldCursor = tail.EarlierCursor!;
            Assert.That(oldCursor.StoreEpoch, Is.EqualTo(beforeEpoch));
        }

        var marker = await SessionContentCutover.SwitchAsync(dir.Root, default, preservationDirectory: preservation.Root);
        Assert.That(marker.State, Is.EqualTo("Completed"));
        Assert.That(marker.LegacyRootSnapshot, Is.Not.Null);
        Assert.That(marker.LegacyRootSnapshot!.LegacyFileFingerprints.Keys, Is.EquivalentTo(["sidebar-preferences.json"]));
        Assert.That(File.Exists(logPath), Is.False);
        Assert.That(File.Exists(imgPath), Is.False);
        Assert.That(Directory.Exists(Path.Combine(dir.Root, Store + ".images")), Is.False);
        Assert.That(File.Exists(legacyJsonPath), Is.True);

        var archiveRoot = SessionLegacyArchive.ArchiveRootFor(dir.Root, marker.ContentMigrationId);
        Assert.That(File.Exists(Path.Combine(archiveRoot, Store + SessionLogFormat.LogFileSuffix)), Is.True);
        Assert.That(File.Exists(Path.Combine(archiveRoot, "images", Store + ".images", Path.GetFileName(imgPath))), Is.True);

        var probe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S7));
        Assert.That(probe.Blocks, Is.Empty);
        Assert.That(probe.StoreEpoch, Is.EqualTo(beforeEpoch + 1));

        // 组织标记已升级为 v2 并保留全部 v1 事实。
        var orgBytes = File.ReadAllBytes(Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName));
        var org = SessionContentMigrationMarkers.ParseOrganization(orgBytes);
        Assert.That(org.Schema, Is.EqualTo(SessionContentMigrationMarkers.V2));
        Assert.That(org.UpgradedForContentMigrationId, Is.EqualTo(marker.ContentMigrationId));
        Assert.That(org.Batches.Count, Is.EqualTo(3));

        // 旧游标因 epoch 递增必须失效。
        using (var db = SessionContentStoreEpoch.Open(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName)))
        {
            var err = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadEarlier(db, null, oldCursor, 10, 4096));
            Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        }
    }

    [TestCase("before-external-switching", "S3", "Importing")]
    [TestCase("before-external-completed", "S5", "Switching")]
    public async Task DeletionResiduePreventsMarkerPublication(string point, string state, string marker)
    {
        using var dir = new TestTempDir();
        Seed(dir.Root);
        var pending = dir.CreateDirectory(".pending-session-deletions");
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        var path = Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile);
        byte[]? before = null;
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentCutover.SwitchAsync(dir.Root, default, cut =>
        {
            if (cut != point) return;
            before = File.ReadAllBytes(path);
            var unknown = Path.Combine(pending, "unknown");
            if (state == "S3") File.WriteAllText(unknown, "unexpected");
            else Directory.CreateDirectory(unknown);
        }));
        Assert.That(before, Is.Not.Null);
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
        Assert.That(SessionContentMigrationMarkers.ParseContent(before!).State, Is.EqualTo(marker));
        var probe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(probe.Authority.State.ToString(), Is.EqualTo(state));
        Assert.That(probe.Blocks, Does.Contain(ProbeBlock.DeletionResidue));
    }

    [TestCase("before-external-switching", "S3", 0)]
    [TestCase("after-external-switching", "S4", 0)]
    [TestCase("after-internal-switching", "S4", 0)]
    [TestCase("after-internal-completed", "S5", 1)]
    [TestCase("before-org-v2", "S5", 1)]
    [TestCase("after-org-v2", "S5", 1)]
    [TestCase("archive-manifest", "S5", 1)]
    [TestCase("before-external-completed", "S5", 1)]
    public async Task CutoverBreakpointsResumeCleanlyWithSingleEpochAdvance(
        string cutPoint, string expectedStateName, long expectedEpochDelta)
    {
        var expectedState = Enum.Parse<MigrationState>(expectedStateName);
        using var dir = new TestTempDir();
        SeedWithImageAndJson(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        var initialEpoch = Convert.ToInt64(Sql(dir.Root,
            "SELECT COALESCE((SELECT value FROM store_meta WHERE key='store_epoch'), '1')"));
        var initialBatches = Convert.ToInt64(Sql(dir.Root, "SELECT COUNT(*) FROM commit_batch"));

        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == cutPoint) throw new IOException(cutPoint); }));

        var midProbe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(midProbe.Authority.State, Is.EqualTo(expectedState));
        Assert.That(Convert.ToInt64(Sql(dir.Root,
            "SELECT COALESCE((SELECT value FROM store_meta WHERE key='store_epoch'), '1')")),
            Is.EqualTo(initialEpoch + expectedEpochDelta));

        var completed = await SessionContentCutover.ResumeAsync(dir.Root, default);
        Assert.That(completed.State, Is.EqualTo("Completed"));

        var finalProbe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(finalProbe.Authority.State, Is.EqualTo(MigrationState.S7));
        Assert.That(finalProbe.Blocks, Is.Empty);
        // 严禁重复导入或多次递增 store_epoch。
        Assert.That(finalProbe.StoreEpoch, Is.EqualTo(initialEpoch + 1));
        Assert.That(Convert.ToInt64(Sql(dir.Root, "SELECT COUNT(*) FROM commit_batch")), Is.EqualTo(initialBatches));
    }

    [Test]
    public async Task S3WithDatabaseNoneIsRejectedBySwitch()
    {
        using var dir = new TestTempDir();
        Seed(dir.Root);
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(
            dir.Root, default, cut: p => { if (p == "external") throw new IOException("external"); }));

        var probe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S3));

        var err = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentCutover.SwitchAsync(dir.Root, default));
        Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
    }

    [Test]
    public async Task ArchiveResumeAfterFirstFileAndConflictStopsImmediately()
    {
        using var dir = new TestTempDir();
        var (logPath, imgPath, _) = SeedWithImageAndJson(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        // 按字典序，1111...images/... 先于 1111...session.jsonl；在第一个文件（图片）归档后中断。
        var imgRel = Path.GetRelativePath(dir.Root, imgPath).Replace('\\', '/');
        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == $"archive-after:{imgRel}") throw new IOException("mid-archive"); }));
        Assert.That(File.Exists(imgPath), Is.False);
        Assert.That(File.Exists(logPath), Is.True);
        var mid = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(mid.Authority.State, Is.EqualTo(MigrationState.S5));

        // 制造源与归档双边并存冲突，续作必须立即停止。
        var contentMarker = SessionContentMigrationMarkers.ParseContent(
            File.ReadAllBytes(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile)));
        var archivedImg = Path.Combine(
            SessionLegacyArchive.ArchiveRootFor(dir.Root, contentMarker.ContentMigrationId), "images", imgRel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(imgPath)!);
        File.Copy(archivedImg, imgPath);
        var conflict = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentCutover.ResumeAsync(dir.Root, default));
        Assert.That(conflict!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 移除人工制造的冲突副本后恢复完成。
        File.Delete(imgPath);
        await SessionContentCutover.ResumeAsync(dir.Root, default);
        var finalProbe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(finalProbe.Authority.State, Is.EqualTo(MigrationState.S7));
    }

    [Test]
    public async Task ConcurrentExtraFileInLegacyRootStopsS5Archive()
    {
        using var dir = new TestTempDir();
        SeedWithImageAndJson(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == "archive-manifest") throw new IOException("stop"); }));

        File.WriteAllText(Path.Combine(dir.Root, "concurrent-extra.json"), "{}");
        var err = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentCutover.ResumeAsync(dir.Root, default));
        Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public async Task S7BlocksG1DetectsG0DriftAsS8AndDisablesSessionIndex()
    {
        using var dir = new TestTempDir();
        var (_, _, legacyJsonPath) = SeedWithImageAndJson(dir.Root);
        await ImportAndSwitchAsync(dir.Root);

        // P1-3：真实切换产物（含剩余旧根 JSON 与附件）经权威备份 v2 隔离恢复后，重开判定必须仍为 S7。
        using var s7Backup = new TestTempDir();
        using var s7Restored = new TestTempDir();
        var s7Manifest = await SessionContentBackupV2.CreateAsync(dir.Root, s7Backup.Root, default);
        Assert.That(s7Manifest.BackupKind, Is.EqualTo(BackupKind.AuthoritativeRestorable.ToString()));
        await SessionContentBackupV2.VerifyForRestore(s7Backup.Root, default);
        await SessionContentRestoreDrill.RestoreIsolatedAsync(
            s7Backup.Root, s7Restored.Root, BackupKind.AuthoritativeRestorable, default);
        Assert.That(File.Exists(Path.Combine(s7Restored.Root, "sidebar-preferences.json")), Is.True);
        var restoredProbe = await SessionContentMigrationProbe.InspectAsync(s7Restored.Root, 0, default);
        Assert.That(restoredProbe.Authority.State, Is.EqualTo(MigrationState.S7));

        // 1. G1 双重阻断：权威库 schema_version = 3 与组织迁移标记 tinyharness.session-store-migration/2 共同生效；
        //    旧 SessionStoreDatabase 判 Unsupported，SessionStoreAuthority 判 Blocked，旧路径读取/归属叠加即拒且不落盘旧日志。
        Assert.That(Sql(dir.Root, "SELECT value FROM store_meta WHERE key='schema_version'"), Is.EqualTo("3"));
        var markerBytes = File.ReadAllBytes(Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName));
        var orgMarker = SessionContentMigrationMarkers.ParseOrganization(markerBytes);
        Assert.That(orgMarker.Schema, Is.EqualTo(SessionContentMigrationMarkers.V2));
        var legacyDb = new SessionStoreDatabase(dir.Root);
        Assert.That((await legacyDb.GetAvailabilityAsync(default)).Status, Is.EqualTo(SessionStoreDatabaseStatus.Unsupported));
        Assert.That((await SessionStoreAuthority.ResolveAsync(dir.Root, default)).Mode, Is.EqualTo(SessionStoreMode.Blocked));
        var legacyReadFailure = await Assert.ThrowsAsync<SessionStoreMigrationException>(() =>
            SessionStoreReader.ReadAsync(dir.Root, Store, default));
        Assert.That(legacyReadFailure!.Kind, Is.EqualTo(SessionStoreFailureKind.Conflict));
        var runtime = await SessionStoreRuntime.OpenExistingAsync(dir.Root, default);
        Assert.That(runtime.AccessState, Is.EqualTo(MigrationState.S7));
        Assert.That(runtime.IsReadOnly, Is.False);
        Assert.That(runtime.IndexDisabled, Is.True);
        Assert.That(File.Exists(Path.Combine(dir.Root, Store + SessionLogFormat.LogFileSuffix)), Is.False);

        // 2. 隔离 S7 停用独立 session-index.db，直接查 v3 session 表。
        var access = await SessionContentAccess.RequireWritableAsync(dir.Root, default);
        Assert.That(access.State, Is.EqualTo(MigrationState.S7));
        Assert.That(access.IndexDisabled, Is.True);
        Assert.Throws<SessionContentStoreException>(() => SessionContentAccess.EnsureSessionIndexDisabled(access));
        var list = await SessionContentAccess.ListSessionsAsync(dir.Root, 10, default);
        Assert.That(list.Select(x => x.SessionId), Is.EqualTo([Store]));
        Assert.That(File.Exists(Path.Combine(dir.Root, SessionStorePaths.LegacyIndexDatabaseFileName)), Is.False);

        // 3. G0 重建日志 / 图片 / 修改旧 JSON 均触发 S8：新库只读 + 报警 + 阻断写，不自动清理。
        var recreatedLog = Path.Combine(dir.Root, Store + SessionLogFormat.LogFileSuffix);
        File.WriteAllText(recreatedLog, "g0-log");
        await AssertDriftS8Async();
        File.Delete(recreatedLog);

        var recreatedImgDir = Directory.CreateDirectory(Path.Combine(dir.Root, Store + ".images"));
        File.WriteAllBytes(Path.Combine(recreatedImgDir.FullName, "extra.bin"), [1, 2, 3]);
        await AssertDriftS8Async();
        Directory.Delete(recreatedImgDir.FullName, true);

        File.WriteAllText(legacyJsonPath, "{\"changed\":true}");
        await AssertDriftS8Async();

        // P1-3：S8 允许安全备份（DriftedReadOnlySnapshot），且不得通过默认权威恢复校验 VerifyForRestore。
        using var s8Backup = new TestTempDir();
        var s8Manifest = await SessionContentBackupV2.CreateAsync(dir.Root, s8Backup.Root, default);
        Assert.That(s8Manifest.BackupKind, Is.EqualTo(BackupKind.DriftedReadOnlySnapshot.ToString()));
        await SessionContentBackupV2.VerifyForPurpose(s8Backup.Root, BackupKind.DriftedReadOnlySnapshot, default);
        await Assert.ThrowsAsync<MigrationFailure>(() => SessionContentBackupV2.VerifyForRestore(s8Backup.Root, default));

        async Task AssertDriftS8Async()
        {
            var s8 = await SessionContentAccess.OpenAsync(dir.Root, default);
            Assert.That(s8.State, Is.EqualTo(MigrationState.S8));
            Assert.That(s8.Warning, Is.EqualTo(SessionContentAccess.LegacyDriftWarning));
            Assert.That(s8.IndexDisabled, Is.True);
            var writeErr = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionContentAccess.RequireWritableAsync(dir.Root, default));
            Assert.That(writeErr!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
            Assert.That(writeErr.Message, Does.Contain(SessionContentAccess.LegacyDriftWarning));
        }
    }

    [TestCase("missing")]
    [TestCase("replaced")]
    public async Task C4AndS9RejectCutoverAndResume(string mode)
    {
        using var dir = new TestTempDir();
        Seed(dir.Root);
        await ImportAndSwitchAsync(dir.Root);
        var dbPath = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName);
        if (mode == "missing")
        {
            File.Delete(dbPath);
        }
        else
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"UPDATE store_meta SET value='{Org}' WHERE key='store_identity'";
            cmd.ExecuteNonQuery();
        }

        var probe = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default);
        Assert.That(probe.Authority.State, Is.EqualTo(mode == "missing" ? MigrationState.S6 : MigrationState.S9));
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentCutover.SwitchAsync(dir.Root, default));
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentCutover.ResumeAsync(dir.Root, default));
    }

    [Test]
    public async Task S4ResumeReRunsFullReconciliationAndRejectsTamperedTarget()
    {
        using var dir = new TestTempDir();
        SeedWithImageAndJson(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == "after-internal-switching") throw new IOException("stop-s4"); }));
        Assert.That(Sql(dir.Root, "SELECT value FROM store_meta WHERE key='content_cutover_state'"), Is.EqualTo("Switching"));

        // 篡改已发布的附件原件字节（源未变）；S4 续作进入完成事务前必须重跑全量对账并拒绝。
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName), Pooling = false
        }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT relative_path FROM session_attachment LIMIT 1";
            var relPath = (string)cmd.ExecuteScalar()!;
            var targetAtt = Path.Combine(dir.Root, relPath.Replace('/', Path.DirectorySeparatorChar));
            var bytes = File.ReadAllBytes(targetAtt);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(targetAtt, bytes);
        }

        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentCutover.ResumeAsync(dir.Root, default));
        Assert.That(Sql(dir.Root, "SELECT value FROM store_meta WHERE key='content_cutover_state'"), Is.EqualTo("Switching"));
    }

    [TestCase("delete-entry")]
    [TestCase("change-type")]
    [TestCase("remap-path")]
    public async Task ArchiveManifestTamperingIsRejected(string mode)
    {
        using var dir = new TestTempDir();
        SeedWithImageAndJson(dir.Root);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == "archive-manifest") throw new IOException("stop-manifest"); }));

        var contentMarker = SessionContentMigrationMarkers.ParseContent(
            File.ReadAllBytes(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile)));
        var manifestPath = Path.Combine(
            SessionLegacyArchive.ArchiveRootFor(dir.Root, contentMarker.ContentMigrationId),
            SessionLegacyArchive.ManifestFileName);
        var manifest = JsonSerializer.Deserialize(
            File.ReadAllBytes(manifestPath),
            SessionContentMigrationJsonContext.Default.SessionLegacyArchiveManifest)!;

        var mutated = mode switch
        {
            "delete-entry" => manifest with { Entries = manifest.Entries.Skip(1).ToArray() },
            "change-type" => manifest with
            {
                Entries = manifest.Entries.Select((e, i) => i == 0 ? e with { IsDirectory = !e.IsDirectory } : e).ToArray()
            },
            "remap-path" => manifest with
            {
                Entries = manifest.Entries.Select(e => e.SourceRelativePath.EndsWith(SessionLogFormat.LogFileSuffix, StringComparison.OrdinalIgnoreCase)
                    ? e with { ArchiveRelativePath = "other.session.jsonl" }
                    : e).ToArray()
            },
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        File.WriteAllBytes(manifestPath,
            JsonSerializer.SerializeToUtf8Bytes(mutated, SessionContentMigrationJsonContext.Default.SessionLegacyArchiveManifest));

        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionLegacyArchive.VerifyAsync(dir.Root, contentMarker.ContentMigrationId, default));
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentCutover.ResumeAsync(dir.Root, default));
    }

    [Test]
    public async Task S8LocklessExtraLogBackupSucceedsAndRejectsDualManifestTampering()
    {
        const string extraSession = "66666666666666666666666666666666";
        using var dir = new TestTempDir();
        using var s8Backup = new TestTempDir();
        Seed(dir.Root);
        await ImportAndSwitchAsync(dir.Root);

        // F5：G0 新建另一会话日志且无对应 .lock 文件触发 S8，只读备份必须成功且不得新建 .lock。
        File.WriteAllText(Path.Combine(dir.Root, extraSession + SessionLogFormat.LogFileSuffix), "g0-extra");
        var missingLock = Path.Combine(dir.Root, extraSession + ".lock");
        Assert.That(File.Exists(missingLock), Is.False);

        var manifest = await SessionContentBackupV2.CreateAsync(dir.Root, s8Backup.Root, default);
        Assert.That(manifest.BackupKind, Is.EqualTo(BackupKind.DriftedReadOnlySnapshot.ToString()));
        Assert.That(File.Exists(missingLock), Is.False);
        await SessionContentBackupV2.VerifyForPurpose(s8Backup.Root, BackupKind.DriftedReadOnlySnapshot, default);

        // F3：双字段联合篡改清单（Legacy 改为空快照 + BackupKind 改为 AuthoritativeRestorable）必须被拒。
        var manifestPath = Path.Combine(s8Backup.Root, BackupJson.Name);
        var tampered = manifest with
        {
            BackupKind = BackupKind.AuthoritativeRestorable.ToString(),
            Legacy = new(System.Collections.Immutable.ImmutableDictionary<string, string>.Empty)
        };
        File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(tampered, BackupJson.Default.SessionContentBackupManifest));
        await Assert.ThrowsAsync<MigrationFailure>(() => SessionContentBackupV2.VerifyForRestore(s8Backup.Root, default));
        await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupV2.VerifyForPurpose(s8Backup.Root, BackupKind.AuthoritativeRestorable, default));
    }

    [TestCase("missing-kind")]
    [TestCase("missing-fp")]
    [TestCase("s8-evidence-on-s7")]
    [TestCase("no-evidence-on-s8")]
    public async Task S8BackupRejectsMissingOrContradictoryEvidence(string mode)
    {
        using var dir = new TestTempDir();
        using var backup = new TestTempDir();
        Seed(dir.Root);
        await ImportAndSwitchAsync(dir.Root);

        if (mode != "s8-evidence-on-s7")
            File.WriteAllText(Path.Combine(dir.Root, "extra-drift.json"), "{}");

        var created = await SessionContentBackupV2.CreateAsync(dir.Root, backup.Root, default);
        var backupDbPath = Path.Combine(backup.Root, SessionStoreDatabase.DatabaseFileName);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupDbPath, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = mode switch
            {
                "missing-kind" => "DELETE FROM store_meta WHERE key='backup_snapshot_kind'",
                "missing-fp" => "DELETE FROM store_meta WHERE key='backup_observed_legacy_fingerprint'",
                "s8-evidence-on-s7" => """
                    INSERT OR REPLACE INTO store_meta(key,value) VALUES
                        ('backup_snapshot_kind','DriftedReadOnlySnapshot'),
                        ('backup_observed_legacy_fingerprint','0000000000000000000000000000000000000000000000000000000000000000')
                    """,
                "no-evidence-on-s8" => "DELETE FROM store_meta WHERE key IN ('backup_snapshot_kind','backup_observed_legacy_fingerprint')",
                _ => throw new ArgumentOutOfRangeException(nameof(mode))
            };
            cmd.ExecuteNonQuery();
        }

        // 重新计算并同步清单中 session-store.db 的长度与 SHA-256，确保绕过普通文件散列校验并直达漂移证据判定。
        var dbBytes = File.ReadAllBytes(backupDbPath);
        var dbSha = Convert.ToHexStringLower(SHA256.HashData(dbBytes));
        var updatedFiles = created.Files.Select(f => f.Path == SessionStoreDatabase.DatabaseFileName
            ? f with { Length = dbBytes.LongLength, Sha256 = dbSha }
            : f).ToArray();
        var manifestPath = Path.Combine(backup.Root, BackupJson.Name);

        var claimedDrifted = created with { BackupKind = BackupKind.DriftedReadOnlySnapshot.ToString(), Files = updatedFiles };
        File.WriteAllBytes(manifestPath,
            JsonSerializer.SerializeToUtf8Bytes(claimedDrifted, BackupJson.Default.SessionContentBackupManifest));
        var driftErr = await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupV2.VerifyForPurpose(backup.Root, BackupKind.DriftedReadOnlySnapshot, default));
        Assert.That(driftErr!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        Assert.That(driftErr.InnerException, Is.TypeOf<SessionContentStoreException>());

        var claimedAuth = created with { BackupKind = BackupKind.AuthoritativeRestorable.ToString(), Files = updatedFiles };
        File.WriteAllBytes(manifestPath,
            JsonSerializer.SerializeToUtf8Bytes(claimedAuth, BackupJson.Default.SessionContentBackupManifest));
        var restoreErr = await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupV2.VerifyForRestore(backup.Root, default));
        Assert.That(restoreErr!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        Assert.That(restoreErr.InnerException, Is.TypeOf<SessionContentStoreException>());
    }
}
