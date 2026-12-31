using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupV2;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentRestoreDrill;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentStoreEpoch;

using static TinyHarness.Tests.SessionStorage.R5.BackupV2Tests;

namespace TinyHarness.Tests.SessionStorage.R5;

public class RestoreDrillTests
{
    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ConcurrentReplacementCannotRedirectStagedWrites()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        var sentinel = outside.WriteFile("sentinel", "keep");
        dir.WriteFile("payload", "private");
        var target = Path.Combine(dir.Root, "backup");
        var failure = await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupFiles.GuardAsync(() => SessionContentBackupFiles.PublishAsync(target, async temp =>
            {
                await Task.Run(() =>
                {
                    Assert.Catch<IOException>(() => Directory.Move(temp, temp + "-moved"));
                    var images = Directory.CreateDirectory(Path.Combine(temp, "images")).FullName;
                    Directory.Delete(images);
                    Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(images, outside.Root), Is.True);
                });
                return await SessionContentBackupFiles.TransferAsync(dir.Root, "payload", "image", default, temp,
                                                                     "images/nested/new");
            }, default)));
        Assert.That(failure!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
        Assert.That(failure.Data["Cleanup"], Is.Null);
        Assert.That(File.ReadAllText(sentinel), Is.EqualTo("keep"));
        Assert.That(Directory.GetFileSystemEntries(outside.Root), Is.EqualTo(new[] { sentinel }));
        Assert.That(Directory.GetDirectories(dir.Root), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CleanupFailurePreservesPrimaryError(bool cancel)
    {
        using var dir = new TestTempDir();
        using var stop = new CancellationTokenSource();
        FileStream? held = null;
        try
        {
            var error = await Assert.CatchAsync<Exception>(() =>
                SessionContentBackupFiles.GuardAsync(() => SessionContentBackupFiles.PublishAsync<int>(
                    Path.Combine(dir.Root, "backup"), temp =>
                    {
                        held = File.Open(Path.Combine(temp, "secret"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        if (cancel) stop.Cancel();
                        stop.Token.ThrowIfCancellationRequested();
                        throw new IOException("secret " + temp, unchecked((int)0x80070070));
                    }, stop.Token)));
            if (cancel) Assert.That(((OperationCanceledException)error!).CancellationToken, Is.EqualTo(stop.Token));
            else
            {
                var primary = (MigrationFailure)error!;
                Assert.That(primary.Category, Is.EqualTo(SessionContentErrorCategory.DiskFull));
                Assert.That(primary.Diagnostic.RootHResult, Is.EqualTo(unchecked((int)0x80070070)));
            }
            Assert.That(error!.Data["Cleanup"], Is.TypeOf<MigrationDiagnostic>());
            Assert.That(error.ToString(), Does.Not.Contain(dir.Root).And.Not.Contain("secret"));
        }
        finally
        {
            held?.Dispose();
        }
    }

    [Test]
    public async Task PeakBudgetAndPartialCopyFailure()
    {
        using var dir = new TestTempDir();
        dir.WriteBytes("data", new byte[131072]);
        var peak = SessionContentBackupFiles.PeakBytes(4096, [new("img", "attachment", 1024, "")], 512);
        Assert.That(peak, Is.EqualTo(2 * 4096 + 1024 + 4096 + 512 + 65536));
        var failure = await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupFiles.GuardAsync(() => SessionContentBackupFiles.PublishAsync(
                Path.Combine(dir.Root, "out"), temp =>
                    SessionContentBackupFiles.TransferAsync(dir.Root, "data", "image", default, temp, afterWrite: bytes =>
                    {
                        Assert.That(bytes, Is.GreaterThan(0).And.LessThan(131072));
                        throw new IOException("full", unchecked((int)0x80070070));
                    }), default)));
        Assert.That(failure!.Category, Is.EqualTo(SessionContentErrorCategory.DiskFull));
        Assert.That(Directory.GetDirectories(dir.Root), Is.Empty);
    }

    [Test]
    public void MultiByteVfsThresholdsIncludePrefixAndJournal()
    {
        var path = new string('测', 82);
        Assert.That(SessionContentBackupFiles.NeedsLongVfs(path[..^1]), Is.False);
        Assert.That(SessionContentBackupFiles.NeedsLongVfs(path), Is.True);
        var limit = 32767 - 4 - "-mj HHHHHH9XX".Length - 1;
        var last = path + new string('x', limit - 246);
        Assert.That(SessionContentBackupFiles.NeedsLongVfs(last), Is.True);
        Assert.Throws<SessionContentStoreException>(() => SessionContentBackupFiles.NeedsLongVfs(last + "x"));
    }

    [Test]
    public async Task ReopenedEpochInvalidatesRealCursor()
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "restore");
        Seed(source.Root, epoch: "5");
        await CreateAsync(source.Root, backup, default);
        using (var db = Open(Path.Combine(source.Root, Database), SqliteOpenMode.ReadWrite))
        {
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE store_meta SET value='12' WHERE key='store_epoch'";
            command.ExecuteNonQuery();
        }
        var original = File.ReadAllBytes(Path.Combine(source.Root, Original));
        var before = File.ReadAllBytes(Path.Combine(backup, Database));
        using var snapshot = Open(Path.Combine(backup, Database));
        var tail = SessionContentQueryStore.SelectTail(snapshot, null, Store, SessionContentWindowScope.Main,
                                                       2, 4096, selectionGeneration: 1, activeSelectionGeneration: 1,
                                                       storeEpoch: Read(snapshot));
        Assert.That(await RestoreIsolatedAsync(backup, target, Full, default, source.Root), Is.EqualTo(13));
        using var restored = Open(Path.Combine(target, Database));
        Assert.That(Read(restored), Is.EqualTo(13));
        var error = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadEarlier(restored, null, tail.EarlierCursor!, 2, 4096,
                                                 activeSelectionGeneration: 1, storeEpoch: Read(restored)));
        Assert.That(error!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        Assert.That(File.ReadAllBytes(Path.Combine(source.Root, Original)), Is.EqualTo(original));
        Assert.That(File.ReadAllBytes(Path.Combine(target, Original)), Is.EqualTo(original));
        Assert.That(File.ReadAllBytes(Path.Combine(backup, Database)), Is.EqualTo(before));
        await VerifyForRestore(Directory.GetDirectories(dir.Root, "pre-restore-*").Single(), default);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DefaultCursorReadsPersistentEpoch(bool run)
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root);
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "restore");
        await CreateAsync(source.Root, backup, default);
        var scope = run ? SessionContentWindowScope.ForRun(Content) : SessionContentWindowScope.Main;
        using var original = Open(Path.Combine(backup, Database));
        var cursor = SessionContentQueryStore.SelectTail(original, null, Store, scope, 2, 4096).EarlierCursor!;
        Assert.That(cursor.StoreEpoch, Is.EqualTo(1));
        await RestoreIsolatedAsync(backup, target, Full, default);
        using var db = Open(Path.Combine(target, Database), SqliteOpenMode.ReadWrite);
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode";
        Assert.That(command.ExecuteScalar(), Is.EqualTo("wal"));
        var stale = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadEarlier(db, null, cursor, 2, 4096));
        Assert.That(stale!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        var fresh = SessionContentQueryStore.SelectTail(db, null, Store, scope, 2, 4096).EarlierCursor!;
        Assert.That(fresh.StoreEpoch, Is.EqualTo(2));
        var earlier = SessionContentQueryStore.ReadEarlier(db, null, fresh, 2, 4096);
        Assert.That(earlier.LaterCursor!.StoreEpoch, Is.EqualTo(2));
        var later = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadLater(db, null, earlier.LaterCursor with { StoreEpoch = 1 }, 2, 4096));
        Assert.That(later!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
    }

    [Test]
    public async Task MissingLegacyEvidenceBlocksPublication()
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root);
        source.WriteFile("projects.json", "{}");
        var actual = await SessionLegacyRootSnapshot.CaptureAsync(source.Root, default);
        source.WriteFile(Marker, Completed.Replace("\"legacyFileFingerprints\":{}",
            $"\"legacyFileFingerprints\":{{\"projects.json\":\"{actual.LegacyFileFingerprints["projects.json"]}\"}}"));
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "restore");
        await CreateAsync(source.Root, backup, default);
        await VerifyForRestore(backup, default);
        await RestoreIsolatedAsync(backup, target, Full, default);
        Assert.That(File.Exists(Path.Combine(target, "projects.json")), Is.True);

        // 若备份中缺失所记录的剩余旧根证据，恢复与发布必须阻断且不产生目标目录。
        using var blockedTarget = new TestTempDir();
        var blockedPath = Path.Combine(blockedTarget.Root, "restore");
        File.Delete(Path.Combine(backup, "legacy-root", "projects.json"));
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(backup, default));
        await Assert.ThrowsAsync<MigrationFailure>(() => RestoreIsolatedAsync(backup, blockedPath, Full, default));
        Assert.That(Directory.Exists(blockedPath), Is.False);
    }

    [TestCase("0")]
    [TestCase("+2")]
    [TestCase("01")]
    [TestCase("9223372036854775808")]
    [TestCase("9223372036854775807")]
    public async Task InvalidEpochOrOverflow(string value)
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root, epoch: value);
        var backup = Path.Combine(dir.Root, "backup");
        var target = Path.Combine(dir.Root, "target");
        if (value == "9223372036854775807")
        {
            await CreateAsync(source.Root, backup, default);
            await Assert.ThrowsAsync<MigrationFailure>(() => RestoreIsolatedAsync(backup, target, Full, default));
        }
        else await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(source.Root, backup, default));
        Assert.That(Directory.Exists(target), Is.False);
        Assert.That(Directory.GetDirectories(dir.Root, ".pending-*"), Is.Empty);
    }

    [Test]
    public async Task RejectOverlapNonEmptyAndInterrupted()
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root);
        var backup = Path.Combine(dir.Root, "backup");
        await CreateAsync(source.Root, backup, default);
        foreach (var target in new[] { backup, Path.Combine(backup, "nested"), dir.Root, source.Root })
            await Assert.ThrowsAsync<MigrationFailure>(() => RestoreIsolatedAsync(backup, target, Full, default, source.Root));
        var nonEmpty = dir.CreateDirectory("occupied");
        dir.WriteFile("occupied/keep", "x");
        await Assert.ThrowsAsync<MigrationFailure>(() => RestoreIsolatedAsync(backup, nonEmpty, Full, default));
        var pending = Path.Combine(dir.Root, SessionContentBackupFiles.Pending + "aborted");
        Directory.Move(backup, pending);
        await Assert.ThrowsAsync<MigrationFailure>(() => VerifyForRestore(pending, default));
    }

    [Test]
    public async Task LockContentionMissingLocksAndCancellation()
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root);
        var session = source.WriteFile(Store + ".lock", "");
        var target = Path.Combine(dir.Root, "backup");
        foreach (var path in new[] { session, Path.Combine(source.Root, SessionStoreMigration.LeaseFileName) })
        {
            using var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var failure = await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(source.Root, target, default));
            Assert.That(failure!.Category, Is.EqualTo(SessionContentErrorCategory.LockConflictOrBusy));
        }
        await Assert.CatchAsync<OperationCanceledException>(() => CreateAsync(source.Root, target, new CancellationToken(true)));
        // 非 S8（如 S2）缺失传统会话锁时仍必须阻断普通备份且不得创建缺失锁。
        using var s2Source = new TestTempDir();
        Seed(s2Source.Root, 2);
        s2Source.WriteFile(Store + SessionLogFormat.LogFileSuffix, "legacy");
        await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(s2Source.Root, target, default));
        Assert.That(File.Exists(Path.Combine(s2Source.Root, Store + ".lock")), Is.False);
        Assert.That(Directory.GetFileSystemEntries(dir.Root), Is.Empty);
    }

    [Test]
    public async Task LongDestinationAndRestore()
    {
        using var source = new TestTempDir();
        using var dir = new TestTempDir();
        Seed(source.Root);
        var parent = dir.CreateDirectory(Path.Combine(new string('测', 120), new string('b', 120)));
        var backup = Path.Combine(parent, "backup");
        var target = Path.Combine(parent, "restore");
        await CreateAsync(source.Root, backup, default);
        Assert.That(await RestoreIsolatedAsync(backup, target, Full, default), Is.EqualTo(2));
    }

    [TestCase("pending")]
    [TestCase("residue")]
    [TestCase("recovery")]
    [TestCase("epoch")]
    public async Task RejectUnsafeOrganizationState(string mode)
    {
        using var source = new TestTempDir();
        using var target = new TestTempDir();
        PreflightTests.CreateDatabase(source.Root, false, mode switch
        {
            "pending" => $"INSERT INTO session_tombstone VALUES ('{Store}','pending',1,1)",
            "epoch" => "INSERT INTO store_meta VALUES ('store_epoch','1')",
            _ => ""
        });
        if (mode == "residue") source.CreateDirectory(Path.Combine(".pending-session-deletions", "unknown"));
        if (mode == "recovery") source.WriteFile(SessionStoreRestoreRecovery.RecordFileName, "{}");
        await Assert.ThrowsAsync<MigrationFailure>(() => CreateAsync(source.Root, target.Root, default));
        Assert.That(Directory.GetFileSystemEntries(target.Root), Is.Empty);
    }

    [Test]
    public async Task CancelBeforePublication()
    {
        using var dir = new TestTempDir();
        using var stop = new CancellationTokenSource();
        var cancelled = await Assert.CatchAsync<OperationCanceledException>(() =>
            SessionContentBackupFiles.PublishAsync(Path.Combine(dir.Root, "target"), async temp =>
            {
                await File.WriteAllTextAsync(Path.Combine(temp, "partial"), "x");
                stop.Cancel();
                return 0;
            }, stop.Token));
        Assert.That(cancelled!.Data["Cleanup"], Is.Null);
        Assert.That(Directory.GetFileSystemEntries(dir.Root), Is.Empty);
    }

    [Test]
    public async Task PlatformAndSpaceFailures()
    {
        using var dir = new TestTempDir();
        Assert.Throws<SessionContentStoreException>(() => SessionMigrationReadHandles.RequireSupportedPlatform(false));
        var space = Assert.Throws<SessionContentStoreException>(() => SessionContentBackupFiles.Budget(dir.Root, long.MaxValue));
        Assert.That(space!.Category, Is.EqualTo(SessionContentErrorCategory.DiskFull));
        var failure = await Assert.ThrowsAsync<MigrationFailure>(() =>
            SessionContentBackupFiles.GuardAsync(() => SessionContentBackupFiles.PublishAsync<int>(
                Path.Combine(dir.Root, "out"), _ => throw new IOException("private", unchecked((int)0x80070070)), default)));
        Assert.That(failure!.Category, Is.EqualTo(SessionContentErrorCategory.DiskFull));
        Assert.That(failure.ToString(), Does.Not.Contain("private"));
        Assert.That(Directory.GetFileSystemEntries(dir.Root), Is.Empty);
    }
}
