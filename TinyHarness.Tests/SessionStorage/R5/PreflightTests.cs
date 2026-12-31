using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>比较预检前后的完整目录和数据库字节。</para>
///     <para>Compares the entire tree and database bytes across preflight.</para>
/// </summary>
[Platform("Win")]
public class PreflightTests
{
    private static string[] Manifest(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                 .Order(StringComparer.Ordinal).Select(path => Directory.Exists(path) ? path :
                     path + Convert.ToHexString(SHA256.HashData(ReadShared(path)))).ToArray();

    private static byte[] ReadShared(string path)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var buffer = new MemoryStream();
        file.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void AssertReleased(string root)
    {
        foreach (var file in Directory.EnumerateFiles(root))
        {
            using var handle = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
        }
    }

    private static async Task<MigrationProbeReport> Inspect(string root, long bytes = 0, string? expected = null)
    {
        var before = Manifest(root);
        var result = await SessionContentMigrationProbe.InspectAsync(root, bytes, CancellationToken.None, expected);
        Assert.That(Manifest(root), Is.EqualTo(before));
        return result;
    }

    internal static void CreateDatabase(string root, bool v3, string extra)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, SessionStoreDatabase.DatabaseFileName), Pooling = false
        };
        using var db = new SqliteConnection(options.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;" + SessionContentSchema.CanonicalV2SchemaSql +
                              (v3 ? SessionContentSchema.V3UpgradeSql : "") + $"""
            INSERT INTO store_meta VALUES ('schema_version','{(v3 ? 3 : 2)}'),('store_identity','{Store}'),
                                          ('created_utc','1'),('migration_id','{Org}');
            """ + (v3 ? "INSERT INTO store_meta VALUES ('content_format_version','1'),('content_cutover_state','None');" : "") +
                              extra;
        command.ExecuteNonQuery();
        File.WriteAllText(Path.Combine(root, SessionStoreMigration.MarkerFileName), Organization);
        File.WriteAllText(Path.Combine(root, SessionStoreMigration.LeaseFileName), "");
    }

    [Test]
    public async Task MissingAndBusyLocksSpaceAndCancellation()
    {
        using var dir = new TestTempDir();
        var root = dir.Root;
        File.WriteAllText(Path.Combine(root, Store + SessionLogFormat.LogFileSuffix), "legacy");
        var missing = await Inspect(root, long.MaxValue);
        Assert.That(missing.Authority.State, Is.EqualTo(MigrationState.S1));
        Assert.That(missing.Blocks, Is.EquivalentTo(new[] { ProbeBlock.MissingLock, ProbeBlock.Space }));
        File.WriteAllText(Path.Combine(root, SessionStoreMigration.LeaseFileName), "");
        Assert.That((await Inspect(root)).Blocks, Does.Contain(ProbeBlock.MissingLock));
        var path = Path.Combine(root, Store + ".lock");
        File.WriteAllText(path, "");
        Assert.That((await Inspect(root)).Blocks, Is.Empty);
        foreach (var file in new[] { path, Path.Combine(root, SessionStoreMigration.LeaseFileName) })
        {
            using var held = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var report = await SessionContentMigrationProbe.InspectAsync(root, 0, CancellationToken.None);
            Assert.That(report.Blocks, Does.Contain(ProbeBlock.BusyLock));
            Assert.That(report.Allowed, Is.EqualTo(MigrationOperation.Diagnose));
        }
        await Assert.CatchAsync<OperationCanceledException>(() =>
            SessionContentMigrationProbe.InspectAsync(root, 0, new CancellationToken(true)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OrganizationOnlyAndReplacement(bool v3)
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, v3, $"INSERT INTO session_tombstone VALUES ('{Content}','deleted',1,1);");
        var report = await Inspect(dir.Root, expected: Store);
        Assert.That(report.Authority.State, Is.EqualTo(MigrationState.S2), report.Error?.ToString());
        Assert.That(report.Blocks, Is.Empty);
        Assert.That(report.Deleted, Does.Contain(Content));
        Assert.That((await Inspect(dir.Root, expected: Org)).Authority.State, Is.EqualTo(MigrationState.S9));
        Directory.CreateDirectory(Path.Combine(dir.Root, ".pending-session-deletions"));
        Assert.That((await Inspect(dir.Root)).Blocks, Is.Empty);
        File.WriteAllText(Path.Combine(dir.Root, ".pending-session-deletions", "unknown"), "");
        Assert.That((await Inspect(dir.Root)).Blocks, Does.Contain(ProbeBlock.DeletionResidue));
        File.WriteAllText(Path.Combine(dir.Root, "session-store.db-wal"), "uncheckpointed");
        Assert.That((await Inspect(dir.Root)).Blocks, Does.Contain(ProbeBlock.DatabaseSidecar));
    }

    [Test]
    public async Task PendingDeletionBlocksImport()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, $"INSERT INTO session_tombstone VALUES ('{Store}','pending',1,1);");
        var report = await Inspect(dir.Root);
        Assert.That(report.Blocks, Does.Contain(ProbeBlock.PendingDeletion));
        Assert.That(report.Allowed, Is.EqualTo(MigrationOperation.Diagnose));
    }

    [TestCase(false, "content_migration_v1.source")]
    [TestCase(true, "content_migration_v1.progress")]
    [TestCase(true, "content_migration_id")]
    public async Task ResidualKeysFailClosed(bool v3, string key)
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, v3, $"INSERT INTO store_meta VALUES ('{key}','{Store}');");
        Assert.That((await Inspect(dir.Root)).Authority.State, Is.EqualTo(MigrationState.S9));
    }

    [Test]
    public async Task CompletedDatabaseCanOnlyBeDiagnosedAndDriftBlocksWrites()
    {
        using var dir = new TestTempDir();
        var root = dir.Root;
        CreateDatabase(root, true, $"""
            UPDATE store_meta SET value='Completed' WHERE key='content_cutover_state';
            INSERT INTO store_meta VALUES ('content_migration_id','{Content}'),('content_migration_v1.source','{new string('0', 64)}');
            """);
        File.WriteAllText(Path.Combine(root, SessionStoreMigration.MarkerFileName), Upgraded);
        File.WriteAllText(Path.Combine(root, SessionContentMigrationMarkers.ContentFile), Completed);
        Assert.That((await Inspect(root)).Authority.State, Is.EqualTo(MigrationState.S7));
        File.WriteAllText(Path.Combine(root, Store + SessionLogFormat.LogFileSuffix), "recreated");
        var logOnly = await Inspect(root);
        Assert.That(logOnly.Authority.State, Is.EqualTo(MigrationState.S8));
        Assert.That(logOnly.Allowed, Is.EqualTo(MigrationOperation.Diagnose | MigrationOperation.ReadContent));
        Directory.CreateDirectory(Path.Combine(root, Store + ".images"));
        var drift = await Inspect(root);
        Assert.That(drift.Blocks, Does.Contain(ProbeBlock.MissingLock));
        Assert.That(drift.Authority.State, Is.EqualTo(MigrationState.S8));
        Assert.That(drift.Authority.Reason, Is.EqualTo("LegacySourceModifiedAfterCutover"));
        Assert.That(drift.Allowed, Is.EqualTo(MigrationOperation.Diagnose | MigrationOperation.ReadContent));
        File.WriteAllText(Path.Combine(root, "projects.json"), "{}");
        Assert.That((await Inspect(root)).Authority.State, Is.EqualTo(MigrationState.S8));
        File.WriteAllText(Path.Combine(root, SessionContentMigrationMarkers.ContentFile), "{");
        Assert.That((await Inspect(root)).Authority.State, Is.EqualTo(MigrationState.S9));
    }

    [TestCase("damaged")]
    [TestCase("pending")]
    [TestCase("replaced")]
    public async Task RestoreWindowIsNeverSettledByInspection(string phase)
    {
        using var dir = new TestTempDir();
        var root = dir.Root;
        var record = Path.Combine(root, SessionStoreRestoreRecovery.RecordFileName);
        if (phase == "damaged")
            File.WriteAllText(record, "{");
        else
        {
            CreateDatabase(root, false, "");
            var database = Path.Combine(root, SessionStoreDatabase.DatabaseFileName);
            var pending = SessionStoreRestoreRecovery.NewPendingCopyPath(database, "restore");
            File.Copy(database, pending);
            await SessionStoreRestoreRecovery.WriteAsync(root, "restore", pending, [], CancellationToken.None);
            Assert.That(await SessionStoreRestoreRecovery.ReadAsync(root, CancellationToken.None), Is.Not.Null);
            if (phase == "replaced") File.Move(pending, database, true);
        }
        var report = await Inspect(root);
        Assert.That(report.Blocks, Does.Contain(ProbeBlock.RestorePending));
        Assert.That(report.Allowed, Is.EqualTo(MigrationOperation.Diagnose));
        AssertReleased(root);
    }

    [TestCase("a.images")]
    [TestCase(SessionStoreMigration.MarkerFileName)]
    [TestCase(SessionStoreDatabase.DatabaseFileName)]
    [TestCase(SessionContentMigrationMarkers.ContentFile)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ReplacementBetweenCheckAndReadIsRejected(string leaf)
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        var target = Path.Combine(dir.Root, leaf);
        var original = Path.Combine(outside.Root, "saved");
        var directory = leaf == "a.images";
        if (directory) Directory.CreateDirectory(target);
        if (leaf == SessionContentMigrationMarkers.ContentFile) File.WriteAllText(target, Completed);
        var replaced = false;

        void Replace(string path)
        {
            if (!path.Equals(target, StringComparison.OrdinalIgnoreCase) || replaced) return;
            // 将原件移到独立目录，避免同目录重命名被父目录保护提前拒绝。
            if (directory)
            {
                Directory.Move(path, original);
                Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(path, original), Is.True);
            }
            else
            {
                File.Move(path, original);
                File.WriteAllText(path, "unexpected replacement");
            }
            replaced = true;
        }

        try
        {
            var report = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, CancellationToken.None, beforeOpen: Replace);
            Assert.That(replaced, Is.True);
            Assert.That(report.Error, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
            Assert.That(report.Allowed, Is.EqualTo(MigrationOperation.Diagnose));
            AssertReleased(dir.Root);
        }
        finally
        {
            if (directory && replaced) Directory.Delete(target);
        }
    }

    [Test]
    public async Task S2CompetingSessionAndLeaseWithInsufficientSpace()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        var name = Store + ".lock";
        File.WriteAllText(Path.Combine(dir.Root, name), "");
        foreach (var leaf in new[] { name, SessionStoreMigration.LeaseFileName })
        {
            var before = Manifest(dir.Root);
            using (File.Open(Path.Combine(dir.Root, leaf), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var report = await SessionContentMigrationProbe.InspectAsync(dir.Root, long.MaxValue, CancellationToken.None);
                Assert.That(report.Authority.State, Is.EqualTo(MigrationState.S2));
                Assert.That(report.Blocks, Is.EquivalentTo(new[] { ProbeBlock.BusyLock, ProbeBlock.Space }));
                Assert.That(report.Allowed, Is.EqualTo(MigrationOperation.Diagnose));
                Assert.That(report.Diagnostic!.HResult & 0xffff, Is.AnyOf(32, 33, 11));
            }
            Assert.That(Manifest(dir.Root), Is.EqualTo(before));
            AssertReleased(dir.Root);
        }
    }

    [TestCase("-shm")]
    [TestCase("-journal")]
    public async Task SidecarRemainsUnchanged(string suffix)
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        File.WriteAllText(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName + suffix), "evidence");
        Assert.That((await Inspect(dir.Root)).Blocks, Does.Contain(ProbeBlock.DatabaseSidecar));
        AssertReleased(dir.Root);
    }

    [Test]
    public async Task LiveUncheckpointedCommitRemainsInWal()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        var path = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName);
        var before = ReadShared(path);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA wal_autocheckpoint=0; INSERT INTO store_meta VALUES ('pending_test','1')";
            command.ExecuteNonQuery();
            Assert.That(new FileInfo(path + "-wal").Length, Is.GreaterThan(32));
            Assert.That(ReadShared(path), Is.EqualTo(before));
            Assert.That((await Inspect(dir.Root)).Blocks, Does.Contain(ProbeBlock.DatabaseSidecar));
            command.CommandText = "SELECT value FROM store_meta WHERE key='pending_test'";
            Assert.That(command.ExecuteScalar(), Is.EqualTo("1"));
        }
        AssertReleased(dir.Root);
    }

    [Test]
    public async Task InterruptedSqlReleasesLocksAndDatabase()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, true, "");
        File.WriteAllText(Path.Combine(dir.Root, Store + ".lock"), "");
        var before = Manifest(dir.Root);
        using var source = new CancellationTokenSource();
        var cancelled = await Assert.CatchAsync<OperationCanceledException>(() =>
            SessionContentMigrationProbe.InspectAsync(dir.Root, 0, source.Token, onSqlProgress: source.Cancel));
        Assert.That(cancelled!.CancellationToken, Is.EqualTo(source.Token));
        Assert.That(Manifest(dir.Root), Is.EqualTo(before));
        AssertReleased(dir.Root);
        Assert.That((await Inspect(dir.Root)).Authority.State, Is.EqualTo(MigrationState.S2));
    }

    [Test]
    public async Task ProgressFailureEscapesManagedBoundaryAndReleasesAllHandles()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, true, "");
        File.WriteAllText(Path.Combine(dir.Root, Store + ".lock"), "");
        var before = Manifest(dir.Root);
        var expected = new IOException("Injected progress failure");
        void FailProgress() => throw expected;

        var error = await Assert.ThrowsAsync<IOException>(() =>
            SessionContentMigrationProbe.InspectAsync(dir.Root, 0, CancellationToken.None, onSqlProgress: FailProgress));
        Assert.That(error, Is.SameAs(expected));
        Assert.That(error!.StackTrace, Does.Contain(nameof(FailProgress)));
        AssertReleased(dir.Root);
        Assert.That(Manifest(dir.Root), Is.EqualTo(before));
        Assert.That((await Inspect(dir.Root)).Authority.State, Is.EqualTo(MigrationState.S2));
    }

    [Test]
    public async Task DatabaseRemainsPinnedDuringSecondMarkerRead()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        var before = Manifest(dir.Root);
        var database = Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName);
        var moved = Path.Combine(outside.Root, SessionStoreDatabase.DatabaseFileName);
        var marker = Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName);
        var reads = 0;
        var blocked = false;

        void ReplaceAfterHash(string path)
        {
            if (!path.Equals(marker, StringComparison.OrdinalIgnoreCase) || ++reads != 2) return;
            try
            {
                File.Move(database, moved);
                File.WriteAllText(database, "replacement");
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
            {
                blocked = true;
            }
        }

        var report = await SessionContentMigrationProbe.InspectAsync(dir.Root, 0, CancellationToken.None,
                                                                      beforeOpen: ReplaceAfterHash);
        Assert.That(reads, Is.EqualTo(2));
        Assert.That(blocked, Is.True);
        Assert.That(File.Exists(moved), Is.False);
        Assert.That(report.Authority.State, Is.EqualTo(MigrationState.S2));
        Assert.That(Manifest(dir.Root), Is.EqualTo(before));
        AssertReleased(dir.Root);
        File.Move(database, moved);
        Assert.That(File.Exists(moved), Is.True);
    }

    [Test]
    public async Task DatabaseErrorsExposeOnlyCodes()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        File.WriteAllText(Path.Combine(dir.Root, SessionStoreDatabase.DatabaseFileName), new string('x', 4096));
        var report = await Inspect(dir.Root);
        Assert.That(report.Diagnostic!.SqliteErrorCode, Is.EqualTo(26));
        Assert.That(report.Diagnostic.SqliteExtendedErrorCode, Is.EqualTo(26));
        Assert.That(report.Diagnostic.HResult, Is.Not.Zero);
        AssertReleased(dir.Root);
    }

    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("abc")]
    [TestCase("01")]
    [TestCase("+1")]
    [TestCase("9223372036854775808")]
    public async Task RejectNonCanonicalEpoch(string value)
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, true, $"INSERT INTO store_meta VALUES ('store_epoch','{value}')");
        Assert.That((await Inspect(dir.Root)).Authority.State, Is.EqualTo(MigrationState.S9));
        AssertReleased(dir.Root);
    }

    [Test]
    public async Task PersistentEpochInvalidatesOlderCursor()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, true, "INSERT INTO store_meta VALUES ('store_epoch','9223372036854775807')");
        var report = await Inspect(dir.Root);
        Assert.That(report.StoreEpoch, Is.EqualTo(long.MaxValue));
        await using var workspace = await R2CTestWorkspace.CreateAsync();
        await using var connection = await workspace.OpenAsync();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(connection, Store, Org, Content, 4);
        var tail = SessionContentQueryStore.SelectTail(connection, null, Store, SessionContentWindowScope.Main,
                                                       2, 4096, selectionGeneration: 1, activeSelectionGeneration: 1, storeEpoch: 1);
        var failure = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadEarlier(connection, null, tail.EarlierCursor!, 2, 4096,
                                                 activeSelectionGeneration: 1, storeEpoch: report.StoreEpoch!.Value));
        Assert.That(failure!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
    }

    [Test]
    public async Task OversizedAndGrowingMarkersAreBounded()
    {
        using var dir = new TestTempDir();
        CreateDatabase(dir.Root, false, "");
        var path = Path.Combine(dir.Root, SessionStoreMigration.MarkerFileName);
        using (var file = File.OpenWrite(path)) file.SetLength(SessionContentMigrationMarkers.MaxMarkerBytes + 1);
        Assert.That((await Inspect(dir.Root)).Error, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));
        AssertReleased(dir.Root);
        using var stream = new GrowingMarker();
        var error = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentMigrationProbe.ReadBoundedAsync(stream, CancellationToken.None));
        Assert.That(error!.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));
        using var source = new CancellationTokenSource();
        using var cancelled = new GrowingMarker(source);
        await Assert.CatchAsync<OperationCanceledException>(() =>
            SessionContentMigrationProbe.ReadBoundedAsync(cancelled, source.Token));
    }

    /// <summary>
    ///     <para>在首次读取时增长，模拟读取长度后发生的写入。</para>
    ///     <para>Grows on first read to simulate a write after the length check.</para>
    /// </summary>
    private sealed class GrowingMarker(CancellationTokenSource? cancellation = null) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteByte(1);
            Position = 0;
            cancellation?.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
