using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupV2;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentRestoreDrill;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentStoreEpoch;

namespace TinyHarness.Tests.SessionStorage.R5;

public class BackupV2Tests
{
    [TestCase("write")]
    [TestCase("cancel")]
    [TestCase("cleanup")]
    public async Task SidecarCleanupPreservesPrimaryAndContinues(string mode)
    {
        using var dir = new TestTempDir();
        using var pin = new SessionMigrationReadHandles();
        using var stop = new CancellationTokenSource();
        var path = Path.Combine(dir.Root, Database);
        pin.CreateDatabase(path).Dispose();
        FileStream? held = null;
        try
        {
            var error = await Assert.CatchAsync<Exception>(() => SessionContentBackupFiles.GuardAsync(() =>
            {
                pin.WithSidecars(path, () =>
                {
                    // 阻止首个旁文件删除，其余两个仍须独立清理。
                    held = File.Open(path + "-journal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (mode == "cancel") stop.Cancel();
                    stop.Token.ThrowIfCancellationRequested();
                    if (mode == "write") throw new IOException("secret " + path, unchecked((int)0x80070070));
                });
                return Task.FromResult(0);
            }));

            Assert.That(File.Exists(path + "-journal"), Is.True);
            Assert.That(File.Exists(path + "-wal"), Is.False);
            Assert.That(File.Exists(path + "-shm"), Is.False);
            Assert.That(error!.ToString(), Does.Not.Contain(dir.Root).And.Not.Contain("secret"));
            if (mode == "cancel")
                Assert.That(((OperationCanceledException)error).CancellationToken, Is.EqualTo(stop.Token));
            if (mode == "write")
            {
                var failure = (MigrationFailure)error;
                Assert.That(failure.Category, Is.EqualTo(SessionContentErrorCategory.DiskFull));
                Assert.That(failure.Diagnostic.RootHResult, Is.EqualTo(unchecked((int)0x80070070)));
            }
            var cleanup = mode == "cleanup" ? ((MigrationFailure)error).Diagnostic : (MigrationDiagnostic)error.Data["Cleanup"]!;
            Assert.That(cleanup.RootHResult & 0xffff, Is.EqualTo(32));
            Assert.That(cleanup.ToString(), Does.Not.Contain(dir.Root));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [TestCase(false, "-journal")]
    [TestCase(false, "-wal")]
    [TestCase(false, "-shm")]
    [TestCase(true, "-journal")]
    [TestCase(true, "-wal")]
    [TestCase(true, "-shm")]
    public async Task SidecarsRemainReservedAfterLastCheck(bool restore, string suffix)
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        Seed(source.Root);
        var sentinel = outside.WriteFile("sentinel", "unchanged");
        var before = File.ReadAllBytes(sentinel);
        var alias = Path.Combine(outside.Root, "alias");
        File.CreateHardLink(alias, sentinel);
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "restore");
        var attempted = false;
        void Race(string path)
        {
            var sidecar = path + suffix;
            Assert.That(File.Exists(sidecar), Is.True);
            Assert.Catch<IOException>(() => File.Open(sidecar, FileMode.CreateNew).Dispose());
            Assert.Catch<IOException>(() => File.CreateHardLink(sidecar, sentinel));
            Assert.Catch<IOException>(() => File.Move(alias, sidecar, true));
            Assert.Catch<IOException>(() => File.Delete(sidecar));
            attempted = true;
        }

        if (restore)
        {
            await CreateAsync(source.Root, backup, default);
            await RestoreIsolatedAsync(backup, target, Full, default, beforeSqliteWrite: Race);
            var path = Path.Combine(target, Database);
            using var pin = SessionMigrationReadHandles.Pin(target);
            pin.PinLive(path);
            pin.WithSidecars(path, () =>
            {
                using var connection = OpenRestored(path, pin);
                using var command = connection.CreateCommand();
                command.CommandText = "PRAGMA journal_mode";
                Assert.That(command.ExecuteScalar(), Is.EqualTo("wal"));
                command.CommandText = "PRAGMA synchronous";
                Assert.That(command.ExecuteScalar(), Is.EqualTo(2));
                command.CommandText = "PRAGMA foreign_keys";
                Assert.That(command.ExecuteScalar(), Is.EqualTo(1));
                Assert.That(Read(connection), Is.EqualTo(2));
            });
        }
        else await CreateAsync(source.Root, backup, default, beforeSqliteWrite: Race);
        Assert.That(attempted, Is.True);
        Assert.That(File.ReadAllBytes(sentinel), Is.EqualTo(before));
        Assert.That(File.Exists(Path.Combine(restore ? target : backup, Database + suffix)), Is.False);
    }

    [TestCase(false, "")]
    [TestCase(false, "-journal")]
    [TestCase(false, "-wal")]
    [TestCase(false, "-shm")]
    [TestCase(true, "")]
    [TestCase(true, "-journal")]
    [TestCase(true, "-wal")]
    [TestCase(true, "-shm")]
    public async Task RejectLinkedDatabaseAndSidecarsBeforeSqliteWrite(bool restore, string suffix)
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        Seed(source.Root);
        Seed(outside.Root, epoch: "77");
        var sentinel = Path.Combine(outside.Root, Database);
        var before = File.ReadAllBytes(sentinel);
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "target");
        var attempted = false;
        var linked = false;
        void Replace(string path)
        {
            attempted = true;
            if (restore && suffix.Length == 0) File.Move(path, path + ".old");
            File.CreateHardLink(path + suffix, sentinel);
            linked = true;
        }

        MigrationFailure? failure;
        if (restore)
        {
            await CreateAsync(source.Root, backup, default);
            failure = await Assert.ThrowsAsync<MigrationFailure>(() =>
                RestoreIsolatedAsync(backup, target, Full, default, beforeDatabaseWrite: Replace));
        }
        else failure = await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(source.Root, target, default, Replace));
        Assert.That(attempted, Is.True);
        // Windows 可能在目录共享检查时就拒绝建立硬链接。
        if (!linked) Assert.That(failure!.Diagnostic.RootHResult & 0xffff, Is.EqualTo(32));
        else Assert.That(failure!.Category, Is.AnyOf(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                     SessionContentErrorCategory.IoFailure));
        Assert.That(File.ReadAllBytes(sentinel), Is.EqualTo(before));
        Assert.That(Directory.Exists(target), Is.False);
        Assert.That(Directory.GetDirectories(dir.Root, ".pending-*"), Is.Empty);
    }

    [TestCase("")]
    [TestCase("-journal")]
    [TestCase("-wal")]
    [TestCase("-shm")]
    public void ExistingHardLinkBlocksDatabaseWrite(string suffix)
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        using var pin = new SessionMigrationReadHandles();
        Seed(outside.Root, epoch: "77");
        var sentinel = Path.Combine(outside.Root, Database);
        var before = File.ReadAllBytes(sentinel);
        var path = Path.Combine(dir.Root, Database);
        File.CreateHardLink(path + suffix, sentinel);
        if (suffix.Length == 0)
            Assert.Throws<IOException>(() => pin.CreateDatabase(path).Dispose());
        else
        {
            pin.CreateDatabase(path).Dispose();
            Assert.Throws<SessionContentStoreException>(() => OpenRestored(path, pin, initialize: true).Dispose());
        }
        Assert.That(File.ReadAllBytes(sentinel), Is.EqualTo(before));
    }


    internal const string Database = SessionStoreDatabase.DatabaseFileName;
    internal const string Marker = SessionContentMigrationMarkers.ContentFile;
    internal const BackupKind Full = BackupKind.AuthoritativeRestorable;
    internal static readonly string Original = SessionContentAttachmentStore.GetCanonicalRelativePath(Store, Content);
    internal static readonly string Archived = $"attachments/{Store}/{Content}.original";

    internal static void Seed(string root, int state = 7, string epoch = "1")
    {
        Directory.CreateDirectory(root);
        var snapshot = ParseContent(Completed).LegacyRootSnapshot!;
        var cutover = state >= 5 ? "Completed" : "Importing";
        PreflightTests.CreateDatabase(root, true, $"""
            UPDATE store_meta SET value='{cutover}' WHERE key='content_cutover_state';
            INSERT INTO store_meta VALUES ('content_migration_id','{Content}'),('store_epoch','{epoch}'),
                ('content_migration_v1.source','{snapshot.Fingerprint()}');
            """);
        if (state == 7) File.WriteAllText(Path.Combine(root, SessionStoreMigration.MarkerFileName), Upgraded);
        var marker = state == 7 ? Completed :
            Completed[..Completed.IndexOf(",", Completed.IndexOf("updatedUtcMs", StringComparison.Ordinal),
                                         StringComparison.Ordinal)].Replace("Completed", state == 3 ? "Importing" : "Switching") + "}";
        File.WriteAllText(Path.Combine(root, Marker), marker);
        if (state != 7) return;

        using var db = Open(Path.Combine(root, Database), SqliteOpenMode.ReadWrite);
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(db, Store, Org, Content, 4);
        var path = Path.Combine(root, Original);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] bytes = [1, 2, 3];
        File.WriteAllBytes(path, bytes);
        using var command = db.CreateCommand();
        command.CommandText = $"""
            INSERT INTO session_image_input VALUES ('{Store}','{Org}',0,1,1);
            INSERT INTO session_attachment VALUES ('{Store}','{Org}','{Content}','{Original}','image/png',3,
                '{Convert.ToHexStringLower(SHA256.HashData(bytes))}','active',1);
            """;
        command.ExecuteNonQuery();
    }

    [Test]
    public async Task WalCommitWithoutLegacyFiles()
    {
        using var source = new TestTempDir();
        using var backup = new TestTempDir();
        PreflightTests.CreateDatabase(source.Root, false, "");
        File.WriteAllText(Path.Combine(source.Root, Store + SessionStoreWriter.LogFileSuffix), "private");
        File.WriteAllText(Path.Combine(source.Root, Store + ".lock"), "");
        Directory.CreateDirectory(Path.Combine(source.Root, Store + ".images"));
        var path = Path.Combine(source.Root, Database);
        var before = File.ReadAllBytes(path);
        using var db = Open(path, SqliteOpenMode.ReadWrite);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA wal_autocheckpoint=0; INSERT INTO store_meta VALUES ('wal_test','committed')";
        command.ExecuteNonQuery();
        var manifest = await CreateAsync(source.Root, backup.Root, default);
        Assert.That(manifest.Files, Has.Length.EqualTo(2));
        Assert.That(new FileInfo(path + "-wal").Length, Is.GreaterThan(32));
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        Assert.That(SHA256.HashData(stream), Is.EqualTo(SHA256.HashData(before)));
        using var copy = Open(Path.Combine(backup.Root, Database));
        Assert.That(SessionContentSchema.ReadMetaString(copy, null, "wal_test"), Is.EqualTo("committed"));
        await VerifyForPurpose(backup.Root, BackupKind.OrganizationOnly, default);
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(backup.Root, default));
        using var target = new TestTempDir();
        await RestoreIsolatedAsync(backup.Root, target.Root, BackupKind.OrganizationOnly, default);
        using var restored = Open(Path.Combine(target.Root, Database));
        Assert.That(SessionContentSchema.ReadMetaString(restored, null, "store_epoch"), Is.Null);
    }

    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    public async Task FaultCannotBePromoted(int state)
    {
        using var source = new TestTempDir();
        using var backup = new TestTempDir();
        using var target = new TestTempDir();
        Seed(source.Root, state);
        await CreateAsync(source.Root, backup.Root, default);
        await RestoreIsolatedAsync(backup.Root, target.Root, BackupKind.FaultPreservationSnapshot, default);
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(backup.Root, default));
        var path = Path.Combine(backup.Root, BackupJson.Name);
        File.WriteAllText(path, File.ReadAllText(path).Replace("FaultPreservationSnapshot", Full.ToString()));
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(backup.Root, default));
    }

    [TestCase("missing")]
    [TestCase("hash")]
    [TestCase("marker")]
    [TestCase("duplicate")]
    [TestCase("unknown")]
    [TestCase("version")]
    [TestCase("utf8")]
    [TestCase("database")]
    public async Task RejectDamagedSnapshot(string damage)
    {
        using var source = new TestTempDir();
        using var backup = new TestTempDir();
        Seed(source.Root);
        await CreateAsync(source.Root, backup.Root, default);
        var image = Path.Combine(backup.Root, Archived);
        var path = Path.Combine(backup.Root, BackupJson.Name);
        var json = File.ReadAllText(path);
        switch (damage)
        {
            case "missing": File.Delete(image); break;
            case "hash": File.WriteAllBytes(image, [4, 5, 6]); break;
            case "marker": File.WriteAllText(Path.Combine(backup.Root, Marker), Completed.Replace(Content, Store)); break;
            case "duplicate": File.WriteAllText(path, json.Insert(1, "\"schema\":\"x\",")); break;
            case "unknown": File.WriteAllText(path, json.Insert(1, "\"extra\":0,")); break;
            case "version": File.WriteAllText(path, json.Replace("/2\"", "/3\"")); break;
            case "utf8": File.WriteAllBytes(path, [255]); break;
            case "database": File.WriteAllBytes(Path.Combine(backup.Root, Database), [0]); break;
        }
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(backup.Root, default));
    }
}
