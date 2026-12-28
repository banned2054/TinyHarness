using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using static TinyHarness.Tests.SessionStorage.R5.MigrationImportTests;

namespace TinyHarness.Tests.SessionStorage.R5;

[Platform("Win")]
public class DeletionTests
{
    private const string OtherSession = "33333333333333333333333333333333";
    private const string ProjectId = "44444444444444444444444444444444";

    private static async Task<(string TargetAttachment, string OtherAttachment)> SeedTwoSessionsS7Async(string root)
    {
        var orgExtra = $"""
            INSERT INTO project VALUES ('{ProjectId}','proj','{root.Replace("'", "''")}','{root.ToLowerInvariant().Replace("'", "''")}',1,1);
            INSERT INTO session_placement VALUES ('{Store}','{ProjectId}',1);
            INSERT INTO pinned_session VALUES ('{Store}',0);
            INSERT INTO archived_session VALUES ('{Store}');
            INSERT INTO session_order VALUES ('{Store}',0);
            INSERT INTO session_placement VALUES ('{OtherSession}','{ProjectId}',1);
            INSERT INTO pinned_session VALUES ('{OtherSession}',1);
            INSERT INTO session_order VALUES ('{OtherSession}',1);
            """;
        Seed(root, true, orgExtra);
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 5, 6, 7, 8 };
        var sha = Convert.ToHexStringLower(SHA256.HashData(png));

        string Attach(string sid)
        {
            var attId = Guid.NewGuid();
            var image = new UserImageAttachment(attId, 1, "image/png", png.Length, sha, 1, 1);
            var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]);
            var text = input.ValidateAndGetText();
            var imgFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, "turn2", null, 0, input).ToRecord();
            var turn2 = new SessionLogTurn("turn2", text, Now.AddSeconds(5)) { ImageInputId = input.Id };
            var msg = ("message", JsonSerializer.SerializeToElement(
                new SessionLogMessage(new() { Role = "User", Content = text, ImageInputId = input.Id }),
                Json.SessionLogMessage));
            var imgDir = Directory.CreateDirectory(Path.Combine(root, sid + ".images"));
            File.WriteAllBytes(Path.Combine(imgDir.FullName, attId.ToString("N") + ".original"), png);
            var path = Path.Combine(root, sid + SessionStoreWriter.LogFileSuffix);
            if (!File.Exists(path))
            {
                var identity = new SessionLogIdentity(sid, root,
                    new("test", "https://offline.invalid", ChatApiKind.ChatCompletions), Now);
                File.WriteAllText(path, Line(new()
                {
                    Format = SessionLogFormat.FormatName, SessionId = sid, WrittenUtc = Now, Sequence = 1,
                    BatchId = SessionStoreWriter.BatchId(sid, 1),
                    Records = [new SessionLogRecord(SessionStoreWriter.RecordId(sid, 1, 0), "identity",
                        JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity))]
                }) + Line(new()
                {
                    Format = SessionLogFormat.FormatName, SessionId = sid, WrittenUtc = Now, Sequence = 2,
                    BatchId = SessionStoreWriter.BatchId(sid, 2),
                    Records = [
                        new SessionLogRecord(SessionStoreWriter.RecordId(sid, 2, 0), imgFact.Kind, imgFact.Payload),
                        new SessionLogRecord(SessionStoreWriter.RecordId(sid, 2, 1), "turn",
                            JsonSerializer.SerializeToElement(turn2, Json.SessionLogTurn)),
                        new SessionLogRecord(SessionStoreWriter.RecordId(sid, 2, 2), "run",
                            JsonSerializer.SerializeToElement(new SessionLogRun("turn2", new() { Id = "run", StartedUtc = Now }), Json.SessionLogRun)),
                        new SessionLogRecord(SessionStoreWriter.RecordId(sid, 2, 3), Message("System", "system").Item1, Message("System", "system").Item2),
                        new SessionLogRecord(SessionStoreWriter.RecordId(sid, 2, 4), msg.Item1, msg.Item2)
                    ]
                }));
                File.WriteAllText(Path.Combine(root, sid + ".lock"), "");
            }
            else
            {
                File.AppendAllText(path, Line(Batch(3, (imgFact.Kind, imgFact.Payload),
                    ("turn", JsonSerializer.SerializeToElement(turn2, Json.SessionLogTurn)), msg)));
            }
            return Path.Combine(root, SessionContentAttachmentStore.GetCanonicalRelativePath(sid, attId.ToString("N")));
        }

        var targetAtt = Attach(Store);
        var otherAtt = Attach(OtherSession);

        // 构造派生 session-index.db 残留行用于验证删除清理。
        var indexStore = new SessionIndexStore(root);
        await indexStore.InitializeAsync(default);
        using (var idxDb = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = indexStore.DatabasePath, Pooling = false
        }.ToString()))
        {
            idxDb.Open();
            using var cmd = idxDb.CreateCommand();
            cmd.CommandText = $"""
                INSERT INTO session_summary VALUES ('{Store}','{root.Replace("'", "''")}','{ProjectId}',1,'target',1,1,1,1,NULL,1,1,1,NULL,0,NULL,0);
                INSERT INTO session_summary VALUES ('{OtherSession}','{root.Replace("'", "''")}','{ProjectId}',1,'other',1,1,1,1,NULL,1,1,1,NULL,0,NULL,0);
                """;
            cmd.ExecuteNonQuery();
        }

        await CutoverTests.ImportAndSwitchAsync(root);
        return (targetAtt, otherAtt);
    }

    private static long CountSessionIndexRows(string root, string sessionId)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, SessionIndexStore.DatabaseFileName), Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM session_summary WHERE lower(id) = $sid";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [TestCase("lease")]
    [TestCase("session-lock")]
    public async Task DeletionRespectsStoreLeaseAndLegacySessionLock(string lockKind)
    {
        using var dir = new TestTempDir();
        await SeedTwoSessionsS7Async(dir.Root);
        var lockFile = lockKind == "lease" ? SessionStoreMigration.LeaseFileName : Store + ".lock";
        using (var held = File.Open(Path.Combine(dir.Root, lockFile), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var err = await Assert.ThrowsAsync<MigrationFailure>(() =>
                SessionContentDeletion.DeleteAsync(dir.Root, Store, 100, default));
            Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.LockConflictOrBusy));
        }

        await SessionContentDeletion.DeleteAsync(dir.Root, Store, 100, default);
        Assert.That(Sql(dir.Root, $"SELECT state FROM session_tombstone WHERE session_id='{Store}'"), Is.EqualTo("deleted"));
    }

    [TestCase("after-pending")]
    [TestCase("before-attachments")]
    [TestCase("before-index")]
    [TestCase("before-org-tables")]
    [TestCase("before-content-tables")]
    [TestCase("before-mark-deleted")]
    [TestCase("before-final-commit")]
    public async Task DeletionIsResumableAcrossAllBreakpointsAndClearsAllStores(string cutPoint)
    {
        using var dir = new TestTempDir();
        using var preDeleteBackup = new TestTempDir();
        var (targetAtt, otherAtt) = await SeedTwoSessionsS7Async(dir.Root);
        await SessionContentBackupV2.CreateAsync(dir.Root, preDeleteBackup.Root, default);

        await Assert.ThrowsAsync<IOException>(() => SessionContentDeletion.DeleteAsync(
            dir.Root, Store, 200, default, cut: p => { if (p == cutPoint) throw new IOException(cutPoint); }));

        // pending 墓碑必须立即阻断目标会话访问且从列表中消失。
        Assert.That(Sql(dir.Root, $"SELECT state FROM session_tombstone WHERE session_id='{Store}'"), Is.EqualTo("pending"));
        var accessErr = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentAccess.OpenAsync(dir.Root, default, Store));
        Assert.That(accessErr!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        var visible = await SessionContentAccess.ListSessionsAsync(dir.Root, 10, default);
        Assert.That(visible.Select(x => x.SessionId), Is.EqualTo([OtherSession]));

        await SessionContentDeletion.ResumeAsync(dir.Root, Store, 201, default);
        Assert.That(Sql(dir.Root, $"SELECT state FROM session_tombstone WHERE session_id='{Store}'"), Is.EqualTo("deleted"));

        // 4 张组织表 + 19 张内容表全部清零。
        foreach (var table in new[] { "session_placement", "pinned_session", "archived_session", "session_order" })
            Assert.That(Sql(dir.Root, $"SELECT COUNT(*) FROM {table} WHERE session_id='{Store}'"), Is.Zero, table);
        foreach (var table in SessionContentSchema.V3Tables)
            Assert.That(Sql(dir.Root, $"SELECT COUNT(*) FROM {table} WHERE session_id='{Store}'"), Is.Zero, table);

        // 附件与派生 session-index.db 残留均已清零，另一会话毫发无损。
        Assert.That(File.Exists(targetAtt), Is.False);
        Assert.That(CountSessionIndexRows(dir.Root, Store), Is.Zero);
        Assert.That(File.Exists(otherAtt), Is.True);
        Assert.That(CountSessionIndexRows(dir.Root, OtherSession), Is.EqualTo(1));
        Assert.That(Sql(dir.Root, $"SELECT COUNT(*) FROM session WHERE session_id='{OtherSession}'"), Is.EqualTo(1));

        // 重复删除保持幂等。
        await SessionContentDeletion.DeleteAsync(dir.Root, Store, 202, default);

        // P1-1：通过真实 RestoreIsolatedAsync 入口验证旧备份无法覆盖当前删除墓碑。
        using (var restoredTarget = new TestTempDir())
        {
            var restoreErr = await Assert.ThrowsAsync<MigrationFailure>(() =>
                SessionContentRestoreDrill.RestoreIsolatedAsync(
                    preDeleteBackup.Root, restoredTarget.Root, BackupKind.AuthoritativeRestorable, default,
                    current: dir.Root));
            Assert.That(restoreErr!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }

        // 重开列表、旧源扫描过滤与旧备份恢复校验均防复活。
        var reopenedList = await SessionContentAccess.ListSessionsAsync(dir.Root, 10, default);
        Assert.That(reopenedList.Select(x => x.SessionId), Is.EqualTo([OtherSession]));
        using (var currentDb = SessionContentStoreEpoch.Open(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName)))
        using (var olderBackupDb = SessionContentStoreEpoch.Open(Path.Combine(preDeleteBackup.Root, SessionStoreDatabase.DatabaseFileName)))
        {
            Assert.That(SessionContentDeletion.FilterNonTombstoned([Store, OtherSession], currentDb),
                        Is.EqualTo([OtherSession]));
            var err = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentDeletion.VerifyRestorePreservesTombstones(currentDb, olderBackupDb));
            Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        }
    }

    [Test]
    public async Task MissingContentMarkerBlocksDeleteOfCompletedStore()
    {
        using var dir = new TestTempDir();
        await SeedTwoSessionsS7Async(dir.Root);
        File.Delete(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile));

        var err = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentDeletion.DeleteAsync(dir.Root, Store, 300, default));
        Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.InconsistentMigrationState));
        Assert.That(Sql(dir.Root, $"SELECT COUNT(*) FROM session WHERE session_id='{Store}'"), Is.EqualTo(1));
    }

    [Test]
    public async Task HardLinkedAttachmentBlocksDeleteAndProtectsExternalSentinel()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        var (targetAtt, _) = await SeedTwoSessionsS7Async(dir.Root);
        var sentinel = Path.Combine(outside.Root, "sentinel.bin");
        File.WriteAllBytes(sentinel, [10, 20, 30, 40]);
        File.Delete(targetAtt);
        File.CreateHardLink(targetAtt, sentinel);

        var err = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentDeletion.DeleteAsync(dir.Root, Store, 400, default));
        Assert.That(err!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        Assert.That(File.ReadAllBytes(sentinel), Is.EqualTo(new byte[] { 10, 20, 30, 40 }));
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task JunctionOnAttachmentSessionDirBlocksDeleteWithoutTouchingOutside()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        var (targetAtt, _) = await SeedTwoSessionsS7Async(dir.Root);
        var sentinel = Path.Combine(outside.Root, "keep.txt");
        File.WriteAllText(sentinel, "external-keep");
        var sessionDir = Path.GetDirectoryName(targetAtt)!;
        Directory.Delete(sessionDir, recursive: true);
        Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(sessionDir, outside.Root), Is.True);

        try
        {
            await Assert.CatchAsync<Exception>(() =>
                SessionContentDeletion.DeleteAsync(dir.Root, Store, 401, default));
            Assert.That(File.ReadAllText(sentinel), Is.EqualTo("external-keep"));
        }
        finally
        {
            Directory.Delete(sessionDir, recursive: false);
        }
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void OpenOrCreateRegularLockNoFollowRejectsHardLinkAndJunction()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        var sentinel = Path.Combine(outside.Root, "lock-sentinel.txt");
        File.WriteAllText(sentinel, "unchanged");

        // 硬链接锁文件必须被拒绝且不改写外部哨兵。
        var hardLock = Path.Combine(dir.Root, Store + ".lock");
        File.CreateHardLink(hardLock, sentinel);
        var hlErr = Assert.Throws<SessionContentStoreException>(() =>
            SessionMigrationReadHandles.OpenOrCreateRegularLockNoFollow(dir.Root, hardLock));
        Assert.That(hlErr!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        Assert.That(File.ReadAllText(sentinel), Is.EqualTo("unchanged"));

        // 目录联接点占位锁路径必须被拒绝且不跟随到外部目录。
        var juncLock = Path.Combine(dir.Root, OtherSession + ".lock");
        Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(juncLock, outside.Root), Is.True);
        try
        {
            var jErr = Assert.Throws<SessionContentStoreException>(() =>
                SessionMigrationReadHandles.OpenOrCreateRegularLockNoFollow(dir.Root, juncLock));
            Assert.That(jErr!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(File.ReadAllText(sentinel), Is.EqualTo("unchanged"));
        }
        finally
        {
            Directory.Delete(juncLock, recursive: false);
        }
    }
}
