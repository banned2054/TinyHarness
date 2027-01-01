using Microsoft.Data.Sqlite;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R5;

namespace TinyHarness.Tests.SessionStorage.R6;

[Platform("Win")]
public class MaintenanceTests
{
    [TestCase("S1")]
    [TestCase("S2")]
    [TestCase("late-index")]
    [TestCase("reused")]
    [TestCase("reused-salt")]
    [TestCase("reused-combined")]
    [TestCase("shm-forged")]
    [TestCase("shm-past-end")]
    [TestCase("handoff-main")]
    [TestCase("shm-page")]
    [TestCase("shm-hash")]
    [TestCase("shm-short")]
    [TestCase("shm-backfill")]
    [TestCase("writer")]
    [TestCase("handoff-write")]
    [TestCase("cancel-sql")]
    [TestCase("cancel-checkpoint")]
    [TestCase("truncated")]
    [TestCase("truncated-no-shm")]
    [TestCase("truncated-bad-shm")]
    [TestCase("missing-receipt")]
    [TestCase("wrong-store")]
    [TestCase("missing-source")]
    [TestCase("wrong-source")]
    [TestCase("missing-binding")]
    [TestCase("wrong-trial")]
    [TestCase("drift")]
    [TestCase("busy")]
    [TestCase("missing-marker")]
    [TestCase("missing-origin")]
    [TestCase("wrong-identity")]
    [TestCase("unknown-sidecar")]
    [TestCase("missing-wal")]
    [TestCase("wrong-database")]
    [TestCase("S9")]
    [TestCase("S7")]
    [TestCase("S8")]
    [TestCase("journal")]
    [TestCase("wal-header")]
    [TestCase("wal-page")]
    [TestCase("wal-truncated")]
    [TestCase("shm-header")]
    [TestCase("shm-missing")]
    public async Task InterruptedImportWalRequiresVerifiedEvidenceAndReadOnlyInspection(string scenario)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        var log = MigrationImportTests.Seed(store.Root, scenario is "S2" or "wrong-source");
        var db = Path.Combine(store.Root, "session-store.db");
        var marker = Path.Combine(store.Root, "session-content-authority.json");
        var content = Path.Combine(store.Root, "content-v2");
        var receipt = Path.Combine(content, ".maintenance.v1");
        var source = Path.Combine(content, ".import-source.v1");
        var wal = db + "-wal";
        var shm = db + "-shm";
        var completed = scenario is "S7" or "S8";
        var captured = new Dictionary<string, byte[]>();
        var service = new SessionContentMaintenance(store.Root, phase =>
        {
            if (phase != "after" || completed && captured.Count != 0) return;
            var first = captured.Count == 0;
            // 在提交后复制真实边车，关闭连接后重建该时刻的现场。
            Capture(first ? [db, wal, shm] : [db, wal]);
            if (scenario == "late-index" && first) return;
            if (!completed) throw new IOException("Interrupted import");
        });
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Zero);
        var stopped = await service.MigrateAsync(backup.Root, default);
        Assert.That(stopped.State, Is.EqualTo(completed ? MigrationState.S7 : MigrationState.S3), stopped.ToString());
        Assert.That(captured.Count, Is.EqualTo(3));
        if (completed) captured.Remove(db);
        var reuse = scenario.StartsWith("reused", StringComparison.Ordinal) || scenario == "shm-forged";
        if (reuse || scenario is "wrong-database" or "shm-short")
        {
            if (scenario == "wrong-database")
                MigrationImportTests.Sql(store.Root, "UPDATE store_meta SET value='Switching' WHERE key='content_cutover_state'");
            using var connection = SessionContentStoreEpoch.Open(db, SqliteOpenMode.ReadWrite, live: true);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_autocheckpoint=0; PRAGMA user_version=1";
            command.ExecuteNonQuery();
            if (scenario == "shm-short")
            {
                command.CommandText = "INSERT INTO store_meta(key,value) VALUES('test_padding',hex(zeroblob(9000000)))";
                command.ExecuteNonQuery();
            }
            if (reuse)
            {
                if (scenario == "reused")
                {
                    command.CommandText = "PRAGMA user_version=4; PRAGMA user_version=5; PRAGMA user_version=6; PRAGMA user_version=7";
                    command.ExecuteNonQuery();
                }
                command.CommandText = "PRAGMA wal_checkpoint(RESTART)";
                Assert.That(command.ExecuteScalar(), Is.EqualTo(0));
                command.CommandText = "PRAGMA user_version=2";
                command.ExecuteNonQuery();
                Capture(shm);
                command.CommandText = "PRAGMA user_version=3";
                command.ExecuteNonQuery();
                Capture(db, wal);
                Assert.That(BinaryPrimitives.ReadUInt32BigEndian(captured[wal].AsSpan(12)), Is.Positive);
            }
            else Capture(db, wal, shm);
        }
        if (reuse || scenario == "late-index")
        {
            var indexed = BinaryPrimitives.ReadUInt32LittleEndian(captured[shm].AsSpan(16));
            var frameSize = 24 + (int)BinaryPrimitives.ReadUInt32BigEndian(captured[wal].AsSpan(8));
            Assert.That((captured[wal].Length - 32) / frameSize, Is.GreaterThan(indexed));
            if (scenario == "reused-salt") captured[wal][32 + (int)indexed * frameSize + 11] ^= 1;
            var bytes = captured[wal];
            var last = 32 + (int)indexed * frameSize;
            if (scenario == "reused")
            {
                Assert.That(bytes.Length, Is.GreaterThanOrEqualTo(last + 3 * frameSize));
                Assert.That(bytes.AsSpan(last + 8, 8).SequenceEqual(bytes.AsSpan(16, 8)), Is.True);
                Assert.That(bytes.AsSpan(last + frameSize + 8, 8).SequenceEqual(bytes.AsSpan(16, 8)), Is.False);
            }
            if (scenario == "reused-combined")
            {
                Assert.That(bytes.Length, Is.EqualTo(last + frameSize));
                Assert.That(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(last + 4)), Is.Positive);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(last + 8),
                    unchecked(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)) - 1));
                bytes[last + 12] ^= 1;
                bytes[last + 16] ^= 1;
            }
        }
        if (scenario is "shm-forged" or "shm-past-end")
        {
            var index = captured[shm];
            var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(index.AsSpan(16));
            var size = 24 + (int)BinaryPrimitives.ReadUInt32BigEndian(captured[wal].AsSpan(8));
            var frames = (captured[wal].Length - 32) / size;
            Assert.That(frames, Is.EqualTo(scenario == "shm-forged" ? count + 1 : count));
            // user_version 改写第 1 页。伪造正确探测位置的下一帧，但页号不匹配。
            var slot = 16384 + 383 * 2;
            while (BinaryPrimitives.ReadUInt16LittleEndian(index.AsSpan(slot)) != 0) slot += 2;
            if (scenario == "shm-forged")
            {
                Assert.That(BinaryPrimitives.ReadUInt32BigEndian(captured[wal].AsSpan(32 + count * size)), Is.EqualTo(1));
                BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(136 + count * 4), 2);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(slot), (ushort)(count + (scenario == "shm-forged" ? 1 : 10)));
        }
        foreach (var (path, bytes) in captured) await File.WriteAllBytesAsync(path, bytes);

        switch (scenario)
        {
            case "missing-receipt": File.Delete(receipt); break;
            case "wrong-store": ReplaceValue(receipt, store.Root, store.Root + "-other"); break;
            case "missing-source": File.Delete(source); break;
            case "wrong-source": ReplaceValue(source, MarkerTests.Store, new string('d', 32)); break;
            case "missing-binding": File.Delete(Path.Combine(content, ".organized.v1")); break;
            case "wrong-trial": File.AppendAllText(Path.Combine(backup.Root, "trial", Path.GetFileName(log)), " "); break;
            case "drift" or "S8": File.AppendAllText(log, " "); break;
            case "missing-marker": File.Delete(marker); break;
            case "missing-origin": File.Delete(Path.Combine(content, ".origin-source.v1")); break;
            case "wrong-identity":
                using (var json = JsonDocument.Parse(File.ReadAllText(marker)))
                    ReplaceValue(marker, json.RootElement.GetProperty("storeIdentity").GetString()!, new string('e', 32));
                break;
            case "unknown-sidecar": File.WriteAllText(db + "-unknown", "invalid"); break;
            case "missing-wal": File.Delete(wal); break;
            case "S9": File.WriteAllText(marker, "{}"); break;
            case "journal": File.WriteAllText(db + "-journal", "invalid"); break;
            case "wal-header": Flip(wal, 0); break;
            case "wal-page": Flip(wal, 100); break;
            case "wal-truncated": File.WriteAllBytes(wal, captured[wal][..32]); break;
            case "shm-header": Flip(shm, 12); break;
            case "shm-page": Flip(shm, 136); break;
            case "shm-hash":
                var offset = Array.FindIndex(captured[shm], 16384, 16384, b => b != 0);
                Assert.That(offset, Is.Positive);
                Flip(shm, offset);
                break;
            case "shm-backfill": Flip(shm, 99); break;
            case "shm-short":
                Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(captured[shm].AsSpan(16)), Is.GreaterThan(4062));
                File.WriteAllBytes(shm, captured[shm][..32768]);
                break;
            case "shm-missing": File.Delete(shm); break;
        }

        service = new SessionContentMaintenance(store.Root);
        var before = SnapshotFiles(store.Root);
        var saved = SnapshotFiles(backup.Root);
        var allowed = scenario is "S1" or "S2" or "late-index" or "reused" or "writer" or "handoff-write" or "handoff-main" or "cancel-sql" or
            "cancel-checkpoint" or "truncated" or "truncated-no-shm" or "truncated-bad-shm";
        using (var busy = scenario == "busy"
                   ? File.Open(Path.Combine(store.Root, SessionStoreMigration.LeaseFileName), FileMode.Open, FileAccess.Read, FileShare.None)
                   : null)
        {
            var result = await service.InspectAsync(default);
            Assert.That(result.State, Is.EqualTo(allowed ? MigrationState.S3 : MigrationState.S9), result.ToString());
            Assert.That(result.Actions, Is.EqualTo(allowed ? new[] { "status", "resume" } : new[] { "status" }));
            if (!allowed) Assert.That((await service.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
            else
            {
                Assert.That(result.Reason, Is.EqualTo("ImportWalRecoveryPending"));
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That((await service.ResumeAsync(backup.Root + "-other", default)).ExitCode, Is.Not.Zero);
            }
        }
        Assert.That(SnapshotFiles(store.Root), Is.EqualTo(before));
        Assert.That(SnapshotFiles(backup.Root), Is.EqualTo(saved));
        if (!allowed) return;

        if (scenario is "handoff-write" or "handoff-main")
        {
            if (scenario == "handoff-main")
            {
                var interrupt = new SessionContentMaintenance(store.Root, phase =>
                {
                    if (phase == "wal-truncated") throw new IOException("checkpoint interrupted");
                });
                Assert.That((await interrupt.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
                Assert.That(new FileInfo(wal).Length, Is.Zero);
            }
            static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
            var original = Hash(db);
            (string Main, string Wal) written = default;
            var changed = false;
            var locked = false;
            var checkpoint = false;
            var race = new SessionContentMaintenance(store.Root, phase =>
            {
                if (phase == "wal-exclusive") locked = true;
                if (phase == "wal-before-checkpoint") checkpoint = true;
                if (phase != "wal-opening") return;
                using (var other = SessionContentStoreEpoch.Open(db, SqliteOpenMode.ReadWrite, live: true))
                {
                    // 排除竞争连接自动检查点的影响，只观察恢复端是否截断 WAL。
                    const int noCheckpointOnClose = 1006;
                    Assert.That(SQLitePCL.raw.sqlite3_db_config(other.Handle!, noCheckpointOnClose, 1, out var state), Is.Zero);
                    Assert.That(state, Is.EqualTo(1));
                    using var command = other.CreateCommand();
                    if (scenario == "handoff-main")
                    {
                        command.CommandText = "UPDATE session SET title='changed'";
                        Assert.That(command.ExecuteNonQuery(), Is.Positive);
                        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                        Assert.That(command.ExecuteScalar(), Is.EqualTo(0));
                    }
                    else
                    {
                        command.CommandText = "PRAGMA user_version=99";
                        command.ExecuteNonQuery();
                    }
                }
                written = (Hash(db), Hash(wal));
                changed = true;
            });
            var rejected = await race.ResumeAsync(backup.Root, default);
            Assert.That(changed && locked && !checkpoint, Is.True, rejected.ToString());
            Assert.That(rejected.ExitCode, Is.Not.Zero);
            Assert.That((Hash(db), Hash(wal)), Is.EqualTo(written));
            if (scenario == "handoff-main")
            {
                Assert.That(written.Main, Is.Not.EqualTo(original));
                Assert.That(new FileInfo(wal).Length, Is.Zero);
            }
            else Assert.That(new FileInfo(wal).Length, Is.Positive);
            return;
        }

        var blocked = new List<int>();
        if (scenario == "writer")
            service = new SessionContentMaintenance(store.Root, phase =>
            {
                if (phase is not ("wal-verified" or "wal-exclusive" or "wal-before-checkpoint")) return;
                try
                {
                    using var other = SessionContentStoreEpoch.Open(db, SqliteOpenMode.ReadWrite, live: true);
                    other.DefaultTimeout = 1;
                    using var write = other.BeginTransaction(deferred: false);
                    using var update = other.CreateCommand();
                    update.Transaction = write;
                    update.CommandText = "UPDATE store_meta SET value='99' WHERE key='store_epoch'";
                    Assert.That(update.ExecuteNonQuery(), Is.EqualTo(1));
                    blocked.Add(0);
                }
                catch (SqliteException ex)
                {
                    blocked.Add(ex.SqliteErrorCode);
                }
            });
        if (scenario is "cancel-sql" or "cancel-checkpoint")
        {
            using var cancellation = new CancellationTokenSource();
            var interrupt = scenario == "cancel-sql" ? "wal-sql-progress" : "wal-before-checkpoint";
            var cancel = new SessionContentMaintenance(store.Root, phase =>
            {
                if (phase == interrupt) cancellation.Cancel();
            });
            var error = await Assert.ThrowsAsync<OperationCanceledException>(() => cancel.ResumeAsync(backup.Root, cancellation.Token));
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
            if (scenario == "cancel-sql") Assert.That(error.InnerException, Is.TypeOf<SqliteException>());
            Assert.That(new FileInfo(wal).Length, Is.Positive);
        }
        if (scenario.StartsWith("truncated", StringComparison.Ordinal))
        {
            var interrupt = new SessionContentMaintenance(store.Root, phase =>
            {
                if (phase == "wal-truncated") throw new IOException("checkpoint interrupted");
            });
            Assert.That((await interrupt.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
            Assert.That(new FileInfo(wal).Length, Is.Zero);
            if (scenario == "truncated-no-shm") File.Delete(shm);
            if (scenario == "truncated-bad-shm") File.WriteAllBytes(shm, new byte[32768]);
            var checkpoint = SnapshotFiles(store.Root);
            var inspected = await service.InspectAsync(default);
            Assert.That(SnapshotFiles(store.Root), Is.EqualTo(checkpoint));
            if (scenario == "truncated-bad-shm")
            {
                Assert.That(inspected.ExitCode, Is.EqualTo(9));
                Assert.That((await service.ResumeAsync(backup.Root, default)).ExitCode, Is.EqualTo(9));
                Assert.That(SnapshotFiles(store.Root), Is.EqualTo(checkpoint));
                return;
            }
            Assert.That(inspected.State, Is.EqualTo(MigrationState.S3), inspected.ToString());
        }

        var resumed = await service.ResumeAsync(backup.Root, default);
        if (scenario == "writer")
        {
            Assert.That(blocked, Has.Count.EqualTo(3));
            Assert.That(blocked[0], Is.AnyOf(5, 8, 14));
            Assert.That(blocked.Skip(1), Is.All.EqualTo(5));
        }
        Assert.That(resumed.State, Is.EqualTo(MigrationState.S7), resumed.ToString());
        Assert.That(resumed.Reconciled, Is.True);
        Assert.That(File.Exists(wal) || File.Exists(shm), Is.False);
        Assert.That((await service.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
        Assert.That((await service.InspectAsync(default)).State, Is.EqualTo(MigrationState.S7));
        Assert.That(MigrationImportTests.Sql(store.Root, "SELECT COUNT(*) FROM commit_batch"), Is.EqualTo(3));

        void Capture(params string[] paths)
        {
            foreach (var path in paths)
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                captured[path] = new byte[input.Length];
                input.ReadExactly(captured[path]);
            }
        }

        void Flip(string path, int offset)
        {
            var bytes = captured[path];
            bytes[offset] ^= 1;
            File.WriteAllBytes(path, bytes);
        }

        static void ReplaceValue(string path, string oldValue, string newValue)
        {
            var json = File.ReadAllText(path);
            var changed = json.Replace(JsonSerializer.Serialize(oldValue), JsonSerializer.Serialize(newValue), StringComparison.Ordinal);
            Assert.That(changed, Is.Not.EqualTo(json));
            File.WriteAllText(path, changed);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CliPreparesOldStoreWithoutGlobalLock(bool organized)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root, organized);
        var path = Path.Combine(store.Root, SessionStoreMigration.LeaseFileName);
        File.Delete(path);
        store.CreateDirectory(".pending-session-deletions");
        var before = SnapshotFiles(store.Root);
        var service = new SessionContentMaintenance(store.Root);
        var status = await service.InspectAsync(default);
        Assert.That(status.Reason, Is.EqualTo("MissingLock"));
        Assert.That(status.Actions, Is.EqualTo(new[] { "status", "prepare" }));
        await RunAsync(store.Root, "status", 2);
        await RunAsync(store.Root, "migrate", 2, "--backup-dir", backup.Root, "--yes");
        Assert.That(SnapshotFiles(store.Root), Is.EqualTo(before));
        await RunAsync(store.Root, "prepare", 0, "--backup-dir", backup.Root);
        Assert.That(File.Exists(path), Is.True);
        var prepared = await service.InspectAsync(default);
        Assert.That(prepared.Evidence?.Trial, Is.EqualTo(Path.Combine(backup.Root, "trial")));
        await RunAsync(store.Root, "migrate", 0, "--backup-dir", backup.Root, "--yes");
        Assert.That((await service.InspectAsync(default)).State, Is.EqualTo(MigrationState.S7));
    }

    [Test]
    public async Task PreparedStoreRetainsAllBlockersWhenRecheckingEvidence()
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root, false);
        var service = new SessionContentMaintenance(store.Root);
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Zero);
        File.Delete(Path.Combine(store.Root, MarkerTests.Store + ".lock"));
        store.CreateDirectory(Path.Combine(".pending-session-deletions", "unknown"));
        var status = await service.InspectAsync(default);
        Assert.That(status.Reason, Does.Contain("MissingLock").And.Contain("DeletionResidue"));
        Assert.That(status.Actions, Is.EqualTo(new[] { "status" }));
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
        Assert.That((await service.MigrateAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
    }

    [TestCase("missing")]
    [TestCase("race")]
    [TestCase("evidence")]
    public async Task MissingGlobalLockNeverBypassesSessionLocksOrEvidence(string mode)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root, false);
        var global = Path.Combine(store.Root, SessionStoreMigration.LeaseFileName);
        var session = Path.Combine(store.Root, MarkerTests.Store + ".lock");
        File.Delete(global);
        if (mode == "missing") File.Delete(session);
        if (mode == "evidence") store.CreateDirectory("content-v2");
        var exclusive = false;
        var service = new SessionContentMaintenance(store.Root, point =>
        {
            if (point != "global-lock-acquired") return;
            try
            {
                using var handle = File.OpenRead(global);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32)
            {
                exclusive = true;
            }
            File.Delete(session);
        });
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
        Assert.That(exclusive, Is.EqualTo(mode == "race"));
        Assert.That(File.Exists(global), Is.EqualTo(mode == "race"));
        Assert.That((await service.MigrateAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
        Assert.That(Directory.GetFileSystemEntries(backup.Root), Is.Empty);
    }

    [TestCase("file")]
    [TestCase("directory")]
    [TestCase("junction")]
    [TestCase("regular-file")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task UnsafeDeletionPathBlocksMaintenanceBackupAndCutover(string kind)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var outside = new TestTempDir();
        MigrationImportTests.Seed(store.Root);
        const string name = ".pending-session-deletions";
        var path = Path.Combine(store.Root, name);
        void AddResidue()
        {
            if (kind == "junction")
                Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(path, outside.Root), Is.True);
            else if (kind == "regular-file") File.WriteAllText(path, "");
            else
            {
                Directory.CreateDirectory(path);
                if (kind == "directory") Directory.CreateDirectory(Path.Combine(path, "unknown"));
                else File.WriteAllText(Path.Combine(path, "unknown"), "");
            }
        }
        void RemoveResidue()
        {
            if (kind == "regular-file") File.Delete(path);
            else Directory.Delete(path, recursive: kind != "junction");
        }
        var service = new SessionContentMaintenance(store.Root);
        AddResidue();
        try
        {
            Assert.That((await service.InspectAsync(default)).Reason, Does.Contain("DeletionResidue"));
            Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
            await Assert.ThrowsAsync<MigrationFailure>(() => SessionContentBackupV2.CreateAsync(store.Root, backup.Root, default));
            Assert.That(Directory.GetFileSystemEntries(backup.Root), Is.Empty);
        }
        finally { RemoveResidue(); }
        await SessionLegacyPreservation.CreateAsync(store.Root, backup.Root, default);
        await SessionContentMigrationImporter.ImportAsync(store.Root, default, backup.Root);
        AddResidue();
        try
        {
            await Assert.CatchAsync<SessionContentStoreException>(() => SessionContentCutover.SwitchAsync(store.Root, default));
        }
        finally { RemoveResidue(); }
        Assert.That((await service.InspectAsync(default)).State, Is.EqualTo(MigrationState.S3));
    }

    private static string[] SnapshotFiles(string root) =>
        Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order().Select(p =>
            p + File.GetLastWriteTimeUtc(p).Ticks + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    [Test]
    public async Task EmptyAndFreshStoresDoNotOfferMigrationOrRollback()
    {
        using var store = new TestTempDir();
        var service = new SessionContentMaintenance(store.Root);
        var before = Directory.GetLastWriteTimeUtc(store.Root);
        Assert.That((await service.InspectAsync(default)).ExitCode, Is.EqualTo(2));
        Assert.That(Directory.GetFileSystemEntries(store.Root), Is.Empty);
        Assert.That(Directory.GetLastWriteTimeUtc(store.Root), Is.EqualTo(before));
        await SessionStoreRuntime.OpenOrInitializeAsync(store.Root, default);
        Assert.That((await service.InspectAsync(default)).Actions, Is.EqualTo(new[] { "status" }));
    }

    [TestCase("missing")]
    [TestCase("mismatch")]
    [TestCase("replace")]
    [TestCase("organized")]
    public async Task RejectChangedOrganization(string change)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var other = new TestTempDir();
        MigrationImportTests.Seed(store.Root, change != "organized");
        var db = Path.Combine(backup.Root, "organization", "session-store.db");
        var attempted = false;
        var service = new SessionContentMaintenance(store.Root, point =>
        {
            if (point == "after-organize") throw new IOException();
            if (change != "replace" || point != "verified") return;
            attempted = true;
            File.Move(db, db + ".moved");
        });
        Assert.That((await service.InspectAsync(default)).Actions, Does.Not.Contain("migrate"));
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Zero);
        if (change == "missing") File.Delete(db);
        if (change == "mismatch")
        {
            MigrationImportTests.Seed(other.Root, true, $"INSERT INTO pinned_session VALUES ('{MarkerTests.Store}',0)");
            File.Copy(Path.Combine(other.Root, "session-store.db"), db, true);
        }
        if (change == "organized")
        {
            Assert.That((await service.MigrateAsync(backup.Root, default)).State, Is.EqualTo(MigrationState.S2));
            MigrationImportTests.Sql(store.Root, $"INSERT INTO pinned_session VALUES ('{MarkerTests.Store}',0)");
        }
        var before = SnapshotFiles(store.Root);
        var result = change == "organized" ? await service.ResumeAsync(backup.Root, default) :
            await service.MigrateAsync(backup.Root, default);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(SnapshotFiles(store.Root), Is.EqualTo(before));
        if (change == "replace") Assert.That(attempted && File.Exists(db), Is.True);
    }

    [Test]
    public async Task ProjectChangesAndInvalidBaseline()
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        var id = MarkerTests.Store;
        MigrationImportTests.Seed(store.Root, true,
            $"INSERT INTO project VALUES ('{id}','old','root','key',1,0,1,1); INSERT INTO project_order VALUES ('{id}',0)");
        var service = new SessionContentMaintenance(store.Root);
        await service.PrepareAsync(backup.Root, default);
        Assert.That((await service.MigrateAsync(backup.Root, default)).ExitCode, Is.Zero);
        MigrationImportTests.Sql(store.Root, "UPDATE project SET name='new'; UPDATE project_order SET position=1");
        var result = await service.PrepareRollbackAsync(backup.Root, default);
        Assert.That(result.Delta?.Organization, Does.Contain("changed project/" + id), result.ToString());
        Assert.That(result.Delta?.Organization, Does.Contain("changed project_order/" + id));
        File.AppendAllText(Directory.GetFiles(Path.Combine(store.Root, "content-v2"), "*.baseline").Single(), " ");
        Assert.That((await service.PrepareRollbackAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
    }

    private static async Task<string?> RunAsync(string root, string action, int code, params string[] args)
    {
        using var config = new TestTempDir();
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TinyHarness.exe"))
        {
            WorkingDirectory = config.Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["TINYHARNESS_USER_CONFIG_DIR"] = config.Root;
        start.Environment["TINYHARNESS_SESSION_STORE_DIR"] = root;
        foreach (var item in new[] { "session", "store", action, "--directory", root, "--json" }.Concat(args))
            start.ArgumentList.Add(item);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                await process.WaitForExitAsync();
            }
        }
        var output = await stdout;
        Assert.That(process.ExitCode, Is.EqualTo(code), output + await stderr);
        if (code == 2 && output.Length == 0)
        {
            Assert.That(await stderr, Does.Contain("--confirm-rollback"));
            return null;
        }
        using var result = JsonDocument.Parse(output);
        Assert.That(result.RootElement.GetProperty("exit_code").GetInt32(), Is.EqualTo(code));
        if (action == "preserve") Assert.That(result.RootElement.GetProperty("state").GetString(), Is.EqualTo("S8"));
        return result.RootElement.GetProperty("preview_hash").GetString();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CliRoundTrip(bool organization)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var target = new TestTempDir();
        var root = store.Root;
        var log = MigrationImportTests.Seed(root, organization);
        var original = File.ReadAllBytes(log);
        await RunAsync(root, "status", 0);
        await RunAsync(root, "prepare", 0, "--backup-dir", backup.Root);
        if (organization) await RunAsync(root, "migrate", 0, "--backup-dir", backup.Root, "--yes");
        else
        {
            var sidebar = Path.Combine(backup.Root, "sidebar.json");
            await File.WriteAllTextAsync(sidebar, """{"schema":"tinyharness.desktop-sidebar/1","stores":[]}""");
            await RunAsync(root, "migrate", 0, "--backup-dir", backup.Root, "--yes", "--sidebar-preferences", sidebar);
        }
        Assert.That(File.ReadAllBytes(Directory.GetFiles(root, Path.GetFileName(log), SearchOption.AllDirectories).Single()), Is.EqualTo(original));
        await RunAsync(root, "rollback", 2, "--backup-dir", backup.Root, "--restore-dir", target.Root, "--confirm-rollback");
        var proof = await RunAsync(root, "rollback", 0, "--backup-dir", backup.Root);
        await RunAsync(root, "rollback", 2, "--backup-dir", backup.Root, "--restore-dir", target.Root);
        Assert.That(Directory.EnumerateFileSystemEntries(target.Root), Is.Empty);
        await RunAsync(root, "rollback", 0, "--backup-dir", backup.Root, "--restore-dir", target.Root,
                       "--confirm-rollback", "--preview-hash", proof!);
        Assert.That((await new SessionContentMaintenance(target.Root).InspectAsync(default)).State,
                    Is.EqualTo(organization ? MigrationState.S2 : MigrationState.S1));
        Assert.That((await new SessionContentMaintenance(root).InspectAsync(default)).State, Is.EqualTo(MigrationState.S7));
        File.AppendAllText(log, " ");
        var before = SnapshotFiles(root);
        await RunAsync(root, "status", 8);
        using var drift = new TestTempDir();
        await RunAsync(root, "preserve", 0, "--backup-dir", drift.Root);
        await RunAsync(root, "preserve", 2, "--backup-dir", drift.Root);
        await SessionContentBackupV2.VerifyForPurpose(drift.Root, BackupKind.DriftedReadOnlySnapshot, default);
        Assert.That(SnapshotFiles(root), Is.EqualTo(before));
        await RunAsync(root, "resume", 8, "--backup-dir", backup.Root);
        File.WriteAllText(Path.Combine(root, SessionContentMigrationMarkers.ContentFile), "{}");
        before = SnapshotFiles(root);
        await RunAsync(root, "status", 9);
        await RunAsync(root, "prepare", 9, "--backup-dir", backup.Root);
        Assert.That(SnapshotFiles(root), Is.EqualTo(before));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task RejectUnverifiedPlacementBeforePublication(bool corrupt)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root, false);
        var service = new SessionContentMaintenance(store.Root, phase =>
        {
            if (phase == "organization-committed") throw new IOException("power loss");
        });
        await service.PrepareAsync(backup.Root, default);
        await service.MigrateAsync(backup.Root, default);
        var marker = Path.Combine(store.Root, SessionStoreMigration.MarkerFileName);
        var pending = File.ReadAllBytes(marker);
        Assert.That((await SessionStoreMigration.ReadMarkerAsync(store.Root, default)).Marker!.IsComplete, Is.False);
        MigrationImportTests.Sql(store.Root, corrupt
            ? "PRAGMA ignore_check_constraints=ON; INSERT INTO store_meta VALUES ('invalid', x'00'); PRAGMA ignore_check_constraints=OFF"
            : """
              UPDATE store_meta SET value=json_set(value,'$.expected_rows.SessionPlacement',999)
              WHERE key='maintenance_placement_v1'
              """);
        service = new SessionContentMaintenance(store.Root);
        Assert.That((await service.InspectAsync(default)).Actions, Does.Contain("resume"));
        var refused = await service.ResumeAsync(backup.Root, default);
        Assert.That(refused.ExitCode, Is.Not.Zero);
        Assert.That(File.ReadAllBytes(marker), Is.EqualTo(pending));
        Assert.That(File.Exists(Path.Combine(store.Root, "content-v2", ".organized.v1")), Is.False);
    }

    [TestCase("organization-committed", false)]
    [TestCase("organization-committed", true)]
    [TestCase("before-organization-marker", false)]
    [TestCase("before-organization-marker", true)]
    public async Task OrganizationPublicationGap(string point, bool tamper)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root, false);
        var hit = false;
        var service = new SessionContentMaintenance(store.Root, phase =>
        {
            if (phase != point) return;
            hit = true;
            throw new IOException("power loss");
        });
        await service.PrepareAsync(backup.Root, default);
        var stopped = await service.MigrateAsync(backup.Root, default);
        Assert.That(hit, Is.True, stopped.ToString());
        Assert.That(File.Exists(Path.Combine(store.Root, "content-v2", ".organized.v1")),
                    Is.EqualTo(point == "before-organization-marker"));
        service = new SessionContentMaintenance(store.Root);
        Assert.That((await service.InspectAsync(default)).Actions, Does.Contain("resume"));
        if (tamper) MigrationImportTests.Sql(store.Root, $"INSERT INTO pinned_session VALUES ('{MarkerTests.Store}',0)");
        var before = SnapshotFiles(store.Root);
        var resumed = await service.ResumeAsync(backup.Root, default);
        if (tamper)
        {
            Assert.That(resumed.ExitCode, Is.Not.Zero);
            Assert.That(SnapshotFiles(store.Root), Is.EqualTo(before));
        }
        else Assert.That(resumed.State, Is.EqualTo(MigrationState.S7), resumed.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FirstResumeMatchesUninterruptedImport(bool native)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var control = new TestTempDir();
        using var referenceBackup = new TestTempDir();
        var log = MigrationImportTests.Seed(store.Root, native);
        File.AppendAllText(log, MigrationImportTests.Line(MigrationImportTests.Batch(3,
            MigrationImportTests.Message("Assistant", "final reply"))));
        File.Copy(log, MigrationImportTests.Seed(control.Root, native), true);
        var reference = new SessionContentMaintenance(control.Root);
        await reference.PrepareAsync(referenceBackup.Root, default);
        var expected = await reference.MigrateAsync(referenceBackup.Root, default);
        Assert.That(expected.State, Is.EqualTo(MigrationState.S7), expected.ToString());

        var commits = 0;
        var interrupted = new SessionContentMaintenance(store.Root, phase =>
        {
            if (phase == "after" && ++commits == 2) throw new IOException("committed");
        });
        await interrupted.PrepareAsync(backup.Root, default);
        var stopped = await interrupted.MigrateAsync(backup.Root, default);
        Assert.That(stopped.State, Is.EqualTo(MigrationState.S3));
        Assert.That(commits, Is.EqualTo(2));
        const string batches = "SELECT json_group_array(json_array(commit_position,legacy_batch_id,payload_sha256) ORDER BY commit_position) FROM commit_batch";
        const string mapping = "SELECT value FROM store_meta WHERE key GLOB 'content_migration_v1.mapping.*'";
        var prefix = MigrationImportTests.Sql(store.Root, batches);
        var previous = MigrationImportTests.Sql(store.Root, mapping)!.ToString()!;
        Assert.That(MigrationImportTests.Sql(store.Root, "SELECT COUNT(*) FROM commit_batch"), Is.EqualTo(3));
        var resumed = await new SessionContentMaintenance(store.Root).ResumeAsync(backup.Root, default);
        Assert.That(resumed.State, Is.EqualTo(MigrationState.S7), resumed.ToString());
        Assert.That(MigrationImportTests.Sql(store.Root, batches + " WHERE commit_position<=3"), Is.EqualTo(prefix));
        Assert.That(MigrationImportTests.Sql(store.Root, mapping), Does.StartWith(previous[..^1] + ","));
        foreach (var sql in new[]
        {
            batches, mapping,
            "SELECT json_group_array(json_array(content_id,body_text,sha256) ORDER BY content_id) FROM content_blob",
            "SELECT json_group_array(json_array(turn_id,user_input_content_id,created_commit_pos) ORDER BY turn_order) FROM session_turn",
            "SELECT json_group_array(json_array(run_id,turn_id,status,steps) ORDER BY run_order) FROM session_run",
            "SELECT json_group_array(json_array(message_id,role,created_commit_pos) ORDER BY protocol_index) FROM protocol_message",
            "SELECT json_group_array(json_array(display_entry_id,entry_kind,primary_content_id) ORDER BY display_entry_id) FROM timeline_entry"
        })
            Assert.That(MigrationImportTests.Sql(store.Root, sql), Is.EqualTo(MigrationImportTests.Sql(control.Root, sql)), sql);
    }

    [TestCase("after-organize", "S2")]
    [TestCase("external", "S3", true)]
    [TestCase("after-external-switching", "S4", true)]
    [TestCase("after-internal-completed", "S5", true)]
    [TestCase("external", "S3")]
    [TestCase("after-external-switching", "S4")]
    [TestCase("after-internal-completed", "S5")]
    public async Task Interrupted(string point, string state, bool native = false)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var target = new TestTempDir();
        MigrationImportTests.Seed(store.Root, native);
        var service = new SessionContentMaintenance(store.Root, p => { if (p == point) throw new IOException(); });
        await RunAsync(store.Root, "prepare", 0, "--backup-dir", backup.Root);
        var result = await service.MigrateAsync(backup.Root, default);
        Assert.That(result.State.ToString(), Is.EqualTo(state), result.ToString());
        Assert.That((await service.InspectAsync(default)).Evidence?.Origin, Is.EqualTo(native ? "S2" : "S1"));
        if (native && state is "S4" or "S5")
        {
            var path = Path.Combine(backup.Root, "trial", "session-store.db");
            var original = File.ReadAllBytes(path);
            File.WriteAllText(path, "invalid");
            Assert.That((await service.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
            File.WriteAllBytes(path, original);
        }
        if (state is "S3" or "S4")
            await RunAsync(store.Root, "abort", 0, "--backup-dir", backup.Root, "--restore-dir", target.Root);
        await RunAsync(store.Root, "resume", 0, "--backup-dir", backup.Root);
        var count = MigrationImportTests.Sql(store.Root, "SELECT COUNT(*) FROM commit_batch");
        Assert.That((await service.ResumeAsync(backup.Root, default)).ExitCode, Is.Not.Zero);
        Assert.That(MigrationImportTests.Sql(store.Root, "SELECT COUNT(*) FROM commit_batch"), Is.EqualTo(count));
        Assert.That((await service.InspectAsync(default)).State, Is.EqualTo(MigrationState.S7));
    }

    [Test]
    public async Task RejectBeforeWrites([Values] bool organization,
        [Values("missing", "wrong", "tampered", "trial", "manifest")] string damage)
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var other = new TestTempDir();
        var log = MigrationImportTests.Seed(store.Root, organization);
        var service = new SessionContentMaintenance(store.Root);
        var prepared = await service.PrepareAsync(backup.Root, default);
        Assert.That(prepared.ExitCode, Is.Zero, prepared.ToString());
        string[] Snapshot() => Directory.GetFiles(store.Root, "*", SearchOption.AllDirectories).Order()
            .Select(p => p + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
        var before = Snapshot();
        var file = Path.Combine(backup.Root, damage == "trial" ? "trial" : "legacy", Path.GetFileName(log));
        if (damage == "missing") File.Delete(file);
        if (damage is "trial" or "tampered") File.AppendAllText(file, " ");
        if (damage == "manifest")
            File.AppendAllText(Path.Combine(backup.Root, organization ? "organization" : "legacy",
                                            organization ? BackupJson.Name : BackupJson.LegacyName), " ");
        var result = await service.MigrateAsync(damage == "wrong" ? other.Root : backup.Root, default);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(Snapshot(), Is.EqualTo(before));
    }

    [Test]
    public async Task NativeOrganizationDriftInvalidatesPreparation()
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        MigrationImportTests.Seed(store.Root);
        var service = new SessionContentMaintenance(store.Root);
        Assert.That((await service.PrepareAsync(backup.Root, default)).ExitCode, Is.Zero);
        MigrationImportTests.Sql(store.Root, $"INSERT INTO pinned_session VALUES ('{MarkerTests.Store}',0)");
        var result = await service.MigrateAsync(backup.Root, default);
        Assert.That(result.ExitCode, Is.Not.Zero);
        Assert.That(result.State, Is.EqualTo(MigrationState.S2));
        Assert.That(File.Exists(Path.Combine(store.Root, SessionContentMigrationMarkers.ContentFile)), Is.False);
    }

    [Test]
    public async Task PreviewIdentifiesChangesAndStopsResurrection()
    {
        using var store = new TestTempDir();
        using var backup = new TestTempDir();
        using var target = new TestTempDir();
        MigrationImportTests.Seed(store.Root);
        var service = new SessionContentMaintenance(store.Root);
        await RunAsync(store.Root, "prepare", 0, "--backup-dir", backup.Root);
        await RunAsync(store.Root, "migrate", 0, "--backup-dir", backup.Root, "--yes");
        var initial = await service.PrepareRollbackAsync(backup.Root, default);
        Assert.That(initial.Delta!.Changed, Is.Empty);
        Assert.That(initial.Delta.PostCutoverWriteCount, Is.Zero);
        var id = MarkerTests.Store;
        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, default);
        await SessionStoreRuntimeOrganization.SetSessionPinnedAsync(runtime.Database, id, true, default);
        var expired = await service.RollbackAsync(backup.Root, target.Root,
            new(true, "user", "test", PreviewHash: initial.PreviewHash), default);
        Assert.That(expired.ExitCode, Is.Not.Zero);
        Assert.That(Directory.GetFileSystemEntries(target.Root), Is.Empty);
        var preview = await service.PrepareRollbackAsync(backup.Root, default);
        Assert.That(preview.Delta?.Changed, Does.Contain(id), preview.ToString());
        var stale = await service.RollbackAsync(backup.Root, target.Root, new(true, "user", "test", initial.Delta, initial.PreviewHash), default);
        Assert.That(stale.ExitCode, Is.Not.Zero);
        await SessionContentDeletion.DeleteAsync(store.Root, id, 500, default);
        var rejected = await service.PrepareRollbackAsync(backup.Root, default);
        Assert.That(rejected.Delta?.Deleted, Does.Contain(id), rejected.ToString());
        Assert.That(rejected.ExitCode, Is.Not.Zero);
        Assert.That(Directory.GetFileSystemEntries(target.Root), Is.Empty);
    }

}
