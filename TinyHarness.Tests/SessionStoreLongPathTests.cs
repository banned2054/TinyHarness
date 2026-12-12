using Microsoft.Data.Sqlite;
using System.Text;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>验证 Windows 长路径下的业务库写入、在线备份和同目录恢复。</para>
///     <para>Exercises business database writes, online backup and in-place restore on long Windows paths.</para>
/// </summary>
[Platform("Win")]
public class SessionStoreLongPathTests
{
    /// <summary>
    ///     <para>主库路径为 252 个字符时，回滚日志名首次越过传统 Windows 路径上限。</para>
    ///     <para>At 252 characters for the database, the rollback journal first exceeds the legacy Windows path limit.</para>
    /// </summary>
    [TestCase(251, false)]
    [TestCase(252, true)]
    public void ConnectionString_ReservesRoomForRollbackJournal(int length, bool extended)
    {
        var path    = @"C:\data\".PadRight(length, 'a');
        var options = ConnectionOptions(path);
        Assert.That(options.DataSource, Is.EqualTo(extended ? @"\\?\" + path : path));
        Assert.That(options.Vfs ?? "", Is.EqualTo(extended ? "win32-longpath" : ""));
    }

    /// <summary>
    ///     <para>长 UNC 文件名只转换一次，不访问网络共享。</para>
    ///     <para>Converts a long UNC filename just once without accessing a network share.</para>
    /// </summary>
    [Test]
    public void ConnectionString_LongUncPath_PreservesExistingPrefix()
    {
        var share    = Path.Combine(@"server\share", new string('a', 240), "store.db");
        var extended = @"\\?\UNC\" + share;
        foreach (var path in new[] { @"\\" + share, extended })
        {
            var options = ConnectionOptions(path);
            Assert.That(options.DataSource, Is.EqualTo(extended));
            Assert.That(options.Vfs, Is.EqualTo("win32-longpath"));
        }
    }

    [Test]
    public async Task Restore_LongStore_ReopensWithBackedUpState()
    {
        using var dir = new TestTempDir();
        await AssertRestoreAsync(LongDirectory(dir.Root), Path.Combine(dir.Root, "backup"));
    }

    [Test]
    public async Task Restore_LongBackupDirectory_ReopensWithBackedUpState()
    {
        using var dir = new TestTempDir();
        await AssertRestoreAsync(Path.Combine(dir.Root, "store"), LongDirectory(dir.Root));
    }

    [Test]
    public async Task Restore_OnlyPendingCopyExceedsDefaultVfsLimit_ReopensWithBackedUpState()
    {
        // 为 TestTempDir 的目录名和两级各一个汉字预留空间，只有 TEMP 放不下时才使用测试输出目录。
        const int targetBytes = 1010;
        var temp      = Path.GetTempPath();
        var tempRoot  = Path.Combine(temp, "tinyharness-m3-" + Guid.Empty.ToString("N"));
        var minPath   = SessionStoreDatabase.PathFor(LongDirectory(tempRoot, 1));
        using var dir = new TestTempDir(Encoding.UTF8.GetByteCount(minPath) <= targetBytes
            ? temp
            : TestContext.CurrentContext.TestDirectory);

        // 两级中文目录每增加一对汉字占六字节。主库约 1010 字节，恢复副本再增加 45 字节。
        var rootBytes     = Encoding.UTF8.GetByteCount(SessionStoreDatabase.PathFor(dir.Root));
        var segmentLength = (targetBytes - rootBytes - 2) / 6;
        Assert.That(segmentLength, Is.Positive, "TEMP 和测试输出目录均过长，无法构造仅恢复副本超限的路径。");

        var store    = LongDirectory(dir.Root, segmentLength);
        var database = SessionStoreDatabase.PathFor(store);
        var pending =
            SessionStoreRestoreRecovery.NewPendingCopyPath(database, SessionStoreRestoreRecovery.RestoreOperation);
        Assert.That(Encoding.UTF8.GetByteCount(database + "-journal"), Is.LessThan(1040));
        Assert.That(Encoding.UTF8.GetByteCount(pending), Is.GreaterThan(1040));

        await AssertRestoreAsync(store, Path.Combine(dir.Root, "backup"));
    }

    private static SqliteConnectionStringBuilder ConnectionOptions(string path) =>
        new(SessionSqlite.ConnectionString(path, SqliteOpenMode.ReadWrite));

    private static string LongDirectory(string root, int segmentLength = 180) =>
        Path.Combine(root, new string('存', segmentLength), new string('储', segmentLength));

    private static async Task AssertRestoreAsync(string store, string backup)
    {
        var token     = TestContext.CurrentContext.CancellationToken;
        var sessionId = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(store);
        await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(store), token);
        await SessionStoreOrganizationStore.SetSessionArchivedAsync(store, sessionId, true, token);
        var snapshot = await SessionStoreBackup.CreateAsync(store, backup, token);
        Assert.That(snapshot.Path, Is.EqualTo(SessionStoreDatabase.PathFor(backup)));
        var bytes = await File.ReadAllBytesAsync(snapshot.Path, token);

        await SessionStoreOrganizationStore.SetSessionArchivedAsync(store, sessionId, false, token);
        var changed = await SessionStoreOrganizationStore.LoadAsync(store, token);
        Assert.That(changed.ArchivedSessionIds, Does.Not.Contain(sessionId));
        await SessionStoreBackup.RestoreAsync(store, backup, token);

        Assert.That(File.Exists(SessionStoreRestoreRecovery.RecordPathFor(store)), Is.False);
        Assert.That(Directory.EnumerateFiles(store, "*.restore-*.tmp"), Is.Empty);
        Assert.That(Directory.GetFiles(store, "*" + SessionStoreBackup.PreRestoreSuffix + "*"), Has.Length.EqualTo(1));
        var restored = await SessionStoreOrganizationStore.LoadAsync(store, token);
        Assert.That(restored.ArchivedSessionIds, Does.Contain(sessionId));
        Assert.That(await File.ReadAllBytesAsync(snapshot.Path, token), Is.EqualTo(bytes));
    }
}
