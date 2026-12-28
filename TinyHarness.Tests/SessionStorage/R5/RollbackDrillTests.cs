using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using static TinyHarness.Tests.SessionStorage.R5.MigrationImportTests;

namespace TinyHarness.Tests.SessionStorage.R5;

[Platform("Win")]
public class RollbackDrillTests
{
    [TestCase("S3")]
    [TestCase("S4-importing")]
    [TestCase("S4-switching")]
    public async Task AbortBeforeCutoverRestoresIsolatedLegacyCopy(string stage)
    {
        using var dir = new TestTempDir();
        using var preservation = new TestTempDir();
        using var orgBackup = new TestTempDir();
        using var restored = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root);
        await SessionLegacyPreservation.CreateAsync(dir.Root, preservation.Root, default);
        await SessionContentBackupV2.CreateAsync(dir.Root, orgBackup.Root, default);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        if (stage == "S4-importing")
            await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
                dir.Root, default, cut: p => { if (p == "after-external-switching") throw new IOException("stop"); }));
        else if (stage == "S4-switching")
            await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
                dir.Root, default, cut: p => { if (p == "after-internal-switching") throw new IOException("stop"); }));

        // F2：S2 撤销必须联合匹配 OrganizationOnly 备份，且重开判定为 S2（含 session-store.db）。
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.AbortImportAsync(dir.Root, preservation.Root, restored.Root, default));

        var result = await SessionContentRollbackDrill.AbortImportAsync(
            dir.Root, preservation.Root, restored.Root, default, orgBackup.Root);
        Assert.That(result.PostCutoverWriteCount, Is.Zero);
        Assert.That(File.Exists(Path.Combine(restored.Root, Store + SessionStoreWriter.LogFileSuffix)), Is.True);
        Assert.That(File.Exists(Path.Combine(restored.Root, SessionStoreDatabase.DatabaseFileName)), Is.True);
        var reopened = await SessionContentMigrationProbe.InspectAsync(restored.Root, 0, default);
        Assert.That(reopened.Authority.State, Is.EqualTo(MigrationState.S2));
        // 禁止删除原标记或覆盖原库。
        Assert.That(File.Exists(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile)), Is.True);
        Assert.That(File.Exists(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName)), Is.True);
    }

    [Test]
    public async Task AbortRejectsSourceDriftAndS5()
    {
        using var dir = new TestTempDir();
        using var preservation = new TestTempDir();
        using var restored = new TestTempDir();
        var (logPath, _, _) = CutoverTests.SeedWithImageAndJson(dir.Root);
        await SessionLegacyPreservation.CreateAsync(dir.Root, preservation.Root, default);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);

        // 源漂移必须拒绝撤销（Authority.Evaluate 对源指纹不符的 S3 判为 S9 / InconsistentMigrationState）。
        var original = File.ReadAllText(logPath);
        File.AppendAllText(logPath, "\n");
        var driftErr = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.AbortImportAsync(dir.Root, preservation.Root, restored.Root, default));
        Assert.That(driftErr!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        File.WriteAllText(logPath, original);

        // 推进至 S5 后严禁撤销或回退。
        await Assert.ThrowsAsync<IOException>(() => SessionContentCutover.SwitchAsync(
            dir.Root, default, cut: p => { if (p == "after-internal-completed") throw new IOException("s5"); }));
        Assert.That((await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default)).Authority.State,
                    Is.EqualTo(MigrationState.S5));
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.AbortImportAsync(dir.Root, preservation.Root, restored.Root, default));
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, preservation.Root, Path.Combine(restored.Root, "auth"),
                Path.Combine(restored.Root, "out"), new(true, "ops", "drill"), default));
    }

    [TestCase(0UL)]
    [TestCase(3UL)]
    public async Task S7RollbackRequiresAuthorizationMatchingBackupAndBacksUpFirst(ulong writeCount)
    {
        using var dir = new TestTempDir();
        using var legacyBackup = new TestTempDir();
        using var orgBackup = new TestTempDir();
        using var wrongOrgBackup = new TestTempDir();
        using var wrongBackup = new TestTempDir();
        using var otherSource = new TestTempDir();
        using var authBackup = new TestTempDir();
        using var restored = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root);
        await SessionLegacyPreservation.CreateAsync(dir.Root, legacyBackup.Root, default);
        await SessionContentBackupV2.CreateAsync(dir.Root, orgBackup.Root, default);

        // 同源异库：复制同一份旧源但使用不同 StoreIdentity 的 S2 组织库备份，必须被拒绝。
        CutoverTests.SeedWithImageAndJson(otherSource.Root);
        using (var otherDb = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(otherSource.Root, SessionStoreDatabase.DatabaseFileName), Pooling = false
        }.ToString()))
        {
            otherDb.Open();
            using var cmd = otherDb.CreateCommand();
            cmd.CommandText = $"UPDATE store_meta SET value='{Org}' WHERE key='store_identity'";
            cmd.ExecuteNonQuery();
        }
        var otherOrgPath = Path.Combine(otherSource.Root, SessionStoreMigration.MarkerFileName);
        File.WriteAllText(otherOrgPath, File.ReadAllText(otherOrgPath).Replace(Store, Org));
        await SessionLegacyPreservation.CreateAsync(otherSource.Root, wrongBackup.Root, default);
        await SessionContentBackupV2.CreateAsync(otherSource.Root, wrongOrgBackup.Root, default);

        var marker = await CutoverTests.ImportAndSwitchAsync(dir.Root);
        if (writeCount > 0)
        {
            using var db = SessionContentCutover.OpenReadWriteStoreConnection(dir.Root);
            db.Open();
            using var tx = SessionContentDatabase.BeginImmediateTransaction(db);
            for (ulong i = 0; i < writeCount; i++)
                SessionContentCutover.IncrementPostCutoverWriteCountInTransaction(db, tx);
            tx.Commit();
            SessionContentCutover.CheckpointWalTruncate(db);
        }

        // 缺少或未确认授权必须拒绝。
        var unauth = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, legacyBackup.Root, authBackup.Root,
                restored.Root, authorization: null, default, orgBackup.Root));
        Assert.That(unauth!.Category, Is.EqualTo(SessionContentErrorCategory.AccessDenied));
        var denied = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, legacyBackup.Root, authBackup.Root,
                restored.Root, new(false, "ops", "not confirmed"), default, orgBackup.Root));
        Assert.That(denied!.Category, Is.EqualTo(SessionContentErrorCategory.AccessDenied));

        // 错配旧格式备份、缺失 S2 组织库备份、同源异库 S2 备份均必须拒绝。
        var mismatch = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, wrongBackup.Root, authBackup.Root,
                restored.Root, new(true, "ops", "drill"), default, orgBackup.Root));
        Assert.That(mismatch!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        var missingOrg = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, legacyBackup.Root, authBackup.Root,
                restored.Root, new(true, "ops", "drill"), default, organizationBackupDirectory: null));
        Assert.That(missingOrg!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        var diffIdentityOrg = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, legacyBackup.Root, authBackup.Root,
                restored.Root, new(true, "ops", "drill"), default, wrongOrgBackup.Root));
        Assert.That(diffIdentityOrg!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        // 授权回退成功：先创建并核验权威备份，再联合恢复 S2 组织库与旧副本；重开判定为 S2，原标记/原库/归档保留。
        var contentPath = Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile);
        var orgPath = Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName);
        var beforeContent = File.ReadAllBytes(contentPath);
        var beforeOrg = File.ReadAllBytes(orgPath);

        var result = await SessionContentRollbackDrill.RollbackAsync(
            dir.Root, legacyBackup.Root, authBackup.Root, restored.Root,
            new(true, "r5d-operator", "isolated rollback drill"), default, orgBackup.Root);
        Assert.That(result.SourceState, Is.EqualTo(MigrationState.S7));
        Assert.That(result.PostCutoverWriteCount, Is.EqualTo(writeCount));
        Assert.That(result.PotentiallyLostDeltaSummary, Does.Contain($"postCutoverWriteCount={writeCount}"));
        Assert.That(File.Exists(Path.Combine(restored.Root, Store + SessionStoreWriter.LogFileSuffix)), Is.True);
        Assert.That(File.Exists(Path.Combine(restored.Root, SessionStoreDatabase.DatabaseFileName)), Is.True);
        var restoredProbe = await SessionContentMigrationProbe.InspectAsync(restored.Root, 0, default);
        Assert.That(restoredProbe.Authority.State, Is.EqualTo(MigrationState.S2));

        var verifiedAuth = await SessionContentBackupV2.VerifyForRestore(authBackup.Root, default);
        Assert.That(verifiedAuth.ContentMigrationId, Is.EqualTo(marker.ContentMigrationId));
        Assert.That(File.ReadAllBytes(contentPath), Is.EqualTo(beforeContent));
        Assert.That(File.ReadAllBytes(orgPath), Is.EqualTo(beforeOrg));
        await SessionLegacyArchive.VerifyAsync(dir.Root, marker.ContentMigrationId, default);
    }

    [Test]
    public async Task RollbackRejectsLegacyBackupContainingTombstonedSession()
    {
        using var dir = new TestTempDir();
        using var legacyBackup = new TestTempDir();
        using var orgBackup = new TestTempDir();
        using var authBackup = new TestTempDir();
        using var restored = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root);
        await SessionLegacyPreservation.CreateAsync(dir.Root, legacyBackup.Root, default);
        await SessionContentBackupV2.CreateAsync(dir.Root, orgBackup.Root, default);
        await CutoverTests.ImportAndSwitchAsync(dir.Root);
        await SessionContentDeletion.DeleteAsync(dir.Root, Store, 500, default);

        var err = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, legacyBackup.Root, authBackup.Root,
                restored.Root, new(true, "ops", "must not resurrect"), default, orgBackup.Root));
        Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public async Task S2RollbackWithPreExistingDeletedTombstoneSucceeds()
    {
        const string deletedId = "55555555555555555555555555555555";
        using var dir = new TestTempDir();
        using var legacyBackup = new TestTempDir();
        using var orgBackup = new TestTempDir();
        using var authBackup = new TestTempDir();
        using var restored = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root, true, $"INSERT INTO session_tombstone VALUES ('{deletedId}','deleted',1,1);");
        await SessionLegacyPreservation.CreateAsync(dir.Root, legacyBackup.Root, default);
        await SessionContentBackupV2.CreateAsync(dir.Root, orgBackup.Root, default);
        await CutoverTests.ImportAndSwitchAsync(dir.Root);

        // F1：候选 S2 组织库为 v2（无 session 表）且保留 deleted 墓碑时，回退必须成功并重开为 S2。
        var result = await SessionContentRollbackDrill.RollbackAsync(
            dir.Root, legacyBackup.Root, authBackup.Root, restored.Root,
            new(true, "ops", "f1 pre-existing tombstone"), default, orgBackup.Root);
        Assert.That(result.SourceState, Is.EqualTo(MigrationState.S7));
        Assert.That(Sql(restored.Root, $"SELECT state FROM session_tombstone WHERE session_id='{deletedId}'"), Is.EqualTo("deleted"));
        var probe = await SessionContentMigrationProbe.InspectAsync(restored.Root, 0, default);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S2));
    }

    [Test]
    public async Task S1BackupWithIdenticalContentIsRejectedForS2OriginStore()
    {
        using var dir = new TestTempDir();
        using var s1Mirror = new TestTempDir();
        using var s1Backup = new TestTempDir();
        using var orgBackup = new TestTempDir();
        using var authBackup = new TestTempDir();
        using var restored = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root, organization: true);
        await SessionContentBackupV2.CreateAsync(dir.Root, orgBackup.Root, default);

        // 构造内容指纹完全一致但来源为 S1 的旧备份（无组织库与组织标记）。
        CutoverTests.SeedWithImageAndJson(s1Mirror.Root, organization: false);
        foreach (var file in Directory.EnumerateFiles(dir.Root))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(SessionStoreWriter.LogFileSuffix, StringComparison.OrdinalIgnoreCase) || name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && name != SessionStoreMigration.MarkerFileName)
                File.Copy(file, Path.Combine(s1Mirror.Root, name), overwrite: true);
        }
        var s1ImgDir = Directory.GetDirectories(s1Mirror.Root, "*.images").Single();
        Directory.Delete(s1ImgDir, true);
        var s2ImgDir = Directory.GetDirectories(dir.Root, "*.images").Single();
        Directory.CreateDirectory(s1ImgDir);
        foreach (var img in Directory.EnumerateFiles(s2ImgDir))
            File.Copy(img, Path.Combine(s1ImgDir, Path.GetFileName(img)), overwrite: true);
        await SessionLegacyPreservation.CreateAsync(s1Mirror.Root, s1Backup.Root, default);

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        var abortErr = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.AbortImportAsync(dir.Root, s1Backup.Root, restored.Root, default));
        Assert.That(abortErr!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));

        await SessionContentCutover.SwitchAsync(dir.Root, default);
        var rbErr = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentRollbackDrill.RollbackAsync(dir.Root, s1Backup.Root, authBackup.Root,
                restored.Root, new(true, "ops", "f2 mismatch"), default));
        Assert.That(rbErr!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
    }

    [Test]
    public async Task S1ImportInterruptedAfterOrganizePreservesOriginForAbortAndRollback()
    {
        using var dir = new TestTempDir();
        using var s1Backup = new TestTempDir();
        using var abortTarget = new TestTempDir();
        using var authBackup = new TestTempDir();
        using var rollbackTarget = new TestTempDir();
        CutoverTests.SeedWithImageAndJson(dir.Root, organization: false);
        await SessionLegacyPreservation.CreateAsync(dir.Root, s1Backup.Root, default);

        // 模拟 S1 组织迁移完成、正文外标发布前中断。
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(
            dir.Root, default, s1Backup.Root, cut: p => { if (p == "after-organize") throw new IOException("stop-after-org"); }));
        Assert.That(File.Exists(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile)), Is.False);
        Assert.That((await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, default)).Authority.State,
                    Is.EqualTo(MigrationState.S2));

        // 续作导入后 OriginState 仍必须为 S1，无需伪造 OrganizationOnly 备份即可撤销与回退。
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        var abortRes = await SessionContentRollbackDrill.AbortImportAsync(dir.Root, s1Backup.Root, abortTarget.Root, default);
        Assert.That(abortRes.SourceState, Is.EqualTo(MigrationState.S3));
        Assert.That((await SessionContentMigrationProbe.InspectAsync(abortTarget.Root, 0, default)).Authority.State,
                    Is.EqualTo(MigrationState.S1));

        await SessionContentCutover.SwitchAsync(dir.Root, default);
        var rbRes = await SessionContentRollbackDrill.RollbackAsync(
            dir.Root, s1Backup.Root, authBackup.Root, rollbackTarget.Root,
            new(true, "ops", "s1 origin preserved across interrupt"), default);
        Assert.That(rbRes.SourceState, Is.EqualTo(MigrationState.S7));
        Assert.That((await SessionContentMigrationProbe.InspectAsync(rollbackTarget.Root, 0, default)).Authority.State,
                    Is.EqualTo(MigrationState.S1));
    }
}
