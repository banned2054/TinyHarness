using Microsoft.Data.Sqlite;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentCutover;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.MigrationState;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentMaintenance
{
    private sealed record ImportWalObservation(MigrationProbeReport Report, string Digest, string[] Progress);

    /// <summary>
    ///     <para>只读核验中断导入。仅续作在同一独占租约内让 SQLite 检查点并关闭边车。</para>
    ///     <para>Inspects an interrupted import read-only. Only resume lets SQLite checkpoint and close
    ///     the sidecars under the same exclusive lease.</para>
    /// </summary>
    private async Task<MaintenanceResult> InspectImportWalAsync(string? requestedBackup, CancellationToken token)
    {
        using var sidecars = SessionMigrationReadHandles.PinForPublish(_root);
        using var lease = new Lease(_root, token, recoverySidecars: sidecars);
        var names = Names(_root);
        var hasIndex = names.Contains(Database + "-shm");
        Require(names.Contains(Database + "-wal") &&
                !names.Any(name => name.StartsWith(Database + "-", StringComparison.OrdinalIgnoreCase) &&
                                   name != Database + "-wal" && name != Database + "-shm"));
        var content = Resolve(_root, "content-v2");
        using var directory = SessionMigrationReadHandles.PinForPublish(content);
        using var receipt = SessionMigrationReadHandles.Read(Resolve(content, FileName));
        using var orgFile = SessionMigrationReadHandles.Read(Resolve(_root, Organization));
        using var markerFile = SessionMigrationReadHandles.Read(Resolve(_root, ContentFile));
        var sourcePath = Resolve(_root, SessionContentMigrationImporter.SourceEvidenceRelativePath);
        using var sourceFile = SessionMigrationReadHandles.Read(sourcePath);
        var marker = ParseContent(await ReadMarkerBytesAsync(_root, ContentFile, token));
        Require(marker.State == "Importing");
        var org = ParseOrganization(await ReadMarkerBytesAsync(_root, Organization, token));
        var entry = await ReadAsync(content, token);
        var backup = Root(entry.Backup);
        Require(entry.Store == _root && entry.Backup == backup && (requestedBackup == null || requestedBackup == backup));
        Separate(_root, backup);
        var snapshot = await SessionLegacyRootSnapshot.CaptureAsync(_root, token);
        using var sources = SessionMigrationSourcePins.TryAcquire(_root, snapshot, token) ?? throw new InvalidDataException();
        var imported = await SessionContentMigrationImporter.ReadSourceEvidenceAsync(sourcePath, token);
        Require(imported == new ImportSourceEvidence(marker.ContentMigrationId, org.MigrationId, org.StoreIdentity,
                                                     snapshot.Fingerprint(), entry.Origin));
        var originPath = Resolve(content, ".origin-source.v1");
        using var origin = entry.Origin == "S1" ? SessionMigrationReadHandles.Read(originPath) : null;
        using var binding = entry.Origin == "S1" ? SessionMigrationReadHandles.Read(Resolve(content, ".organized.v1")) : null;
        if (origin != null)
            Require(await SessionContentMigrationImporter.ReadOriginEvidenceAsync(originPath, token) ==
                    new MigrationOriginEvidence("S1", entry.Fingerprint));

        using var backupPin = SessionMigrationReadHandles.PinForPublish(backup);
        using var pins = new EvidencePins();
        pins.Hold(Resolve(backup, "legacy"), token);
        pins.Hold(Resolve(backup, "trial"), token);
        if (entry.Origin == "S2") pins.Hold(Resolve(backup, "organization"), token);

        var path = Resolve(_root, Database);
        ImportWalObservation observed;
        byte[] mainHash, walHash;
        // 三个只读句柄拒绝写入与替换，防止只读连接改写共享内存或重建索引。
        using (var main = SessionMigrationReadHandles.Read(path))
        using (var wal = SessionMigrationReadHandles.Read(path + "-wal"))
        using (var shm = hasIndex ? SessionMigrationReadHandles.Read(path + "-shm") : null)
        {
            await ValidateWalAsync(wal, shm, token, main.Length);
            using var db = SessionContentStoreEpoch.Open(path, live: wal.Length != 0);
            observed = await ObserveAsync(db);
            await VerifyAsync(S3, backup, entry, token, observed);
            if (binding != null)
                Require(await ReadAsync(content, token, ".organized.v1") == (entry with
                {
                    Identity = org.StoreIdentity, OrganizationId = org.MigrationId, OrganizationDigest = observed.Digest
                }));
            sources.VerifyEntries(token);
            if (requestedBackup == null)
                return new(S3, "Legacy", ["status", "resume"], "ImportWalRecoveryPending", null, null, entry);
            mainHash = await SHA256.HashDataAsync(main, token);
            wal.Position = 0;
            walHash = await SHA256.HashDataAsync(wal, token);
            cut?.Invoke("wal-verified");
        }

        // 从只读句柄切到 SQLite 写锁不是原子操作。排他锁内必须重验 WAL 和全部进度。
        cut?.Invoke("wal-opening");
        token.ThrowIfCancellationRequested();
        using var writable = SessionContentStoreEpoch.Open(path, SqliteOpenMode.ReadWrite, live: true);
        // 复核失败或取消时，关闭连接也不能隐式执行检查点。
        SetCheckpointOnClose(writable, false);
        using (var command = writable.CreateCommand())
        {
            // 先接入现有共享索引。无 SHM 的空 WAL 走私有索引，避免按未固定的路径新建 SHM。
            if (hasIndex)
            {
                command.CommandText = "PRAGMA schema_version";
                _ = command.ExecuteScalar();
            }
            command.CommandText = "PRAGMA locking_mode=EXCLUSIVE";
            Require(command.ExecuteScalar() as string == "exclusive");
            // IMMEDIATE 实际取得写锁，排他模式在结束事务后保持排斥，允许随后执行检查点。
            using var writer = writable.BeginTransaction(deferred: false);
            writer.Commit();
        }
        cut?.Invoke("wal-exclusive");
        using (var main = ReadLive(path))
        using (var wal = ReadLive(path + "-wal"))
        using (var shm = hasIndex ? ReadLive(path + "-shm") : null)
        {
            // 交接期间另一连接可能已写入正文并再次截断 WAL。
            var lockedMainHash = await SHA256.HashDataAsync(main, token);
            Require(mainHash.SequenceEqual(lockedMainHash));
            var lockedHash = await SHA256.HashDataAsync(wal, token);
            Require(walHash.SequenceEqual(lockedHash));
            wal.Position = 0;
            await ValidateWalAsync(wal, shm, token, main.Length);
        }
        var current = await ObserveAsync(writable);
        Require(current.Digest == observed.Digest &&
                current.Report.StoreEpoch == observed.Report.StoreEpoch &&
                current.Progress.SequenceEqual(observed.Progress) &&
                current.Report.Deleted.SetEquals(observed.Report.Deleted));
        sources.VerifyEntries(token);
        cut?.Invoke("wal-before-checkpoint");
        // 这是最后一个可取消点。检查点一旦开始，先完成 SQLite 收尾，再由上层继续响应取消。
        token.ThrowIfCancellationRequested();
        CheckpointWalTruncate(writable);
        cut?.Invoke("wal-truncated");
        SetCheckpointOnClose(writable, true);
        // SQLite 最后一个连接负责清理，直到检查点完成才释放边车的防替换句柄。
        sidecars.Dispose();
        return new(S3, "Legacy", ["status", "resume"], null, null, null, entry);

        static FileStream ReadLive(string file) =>
            new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, FileOptions.Asynchronous);

        static void SetCheckpointOnClose(SqliteConnection db, bool enabled)
        {
            const int noCheckpointOnClose = 1006; // SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE
            var value = enabled ? 0 : 1;
            Require(SQLitePCL.raw.sqlite3_db_config(db.Handle!, noCheckpointOnClose, value, out var state) == 0 && state == value);
        }

        async Task<ImportWalObservation> ObserveAsync(SqliteConnection db)
        {
            using var registration = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            using var tx = db.BeginTransaction(deferred: true);
            var facts = ReadDatabaseFacts(db, tx);
            var authority = SessionContentAuthority.Evaluate(org, marker, facts, snapshot);
            Require(facts.Cutover == "Importing" && authority.State == S3);
            EnsureNoPendingTombstones(db, tx);
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "PRAGMA quick_check(1)";
            System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
            if (cut != null)
                SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 128, _ =>
                {
                    try
                    {
                        cut("wal-sql-progress");
                        return token.IsCancellationRequested ? 1 : 0;
                    }
                    catch (Exception ex)
                    {
                        failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        return 1;
                    }
                }, null);
            try
            {
                Require(command.ExecuteScalar() as string == "ok");
            }
            finally
            {
                if (cut != null) SQLitePCL.raw.sqlite3_progress_handler(db.Handle, 0, null, null);
                failure?.Throw();
            }
            command.CommandText = "PRAGMA foreign_key_check";
            Require(command.ExecuteScalar() == null);
            var deleted = SessionContentDeletion.ReadTombstonedSessionIds(db, tx);
            var (source, ids) = await SessionContentMigrationImporter.RebuildAndVerifySourceAsync(
                _root, db, tx, org, marker, snapshot, [.. deleted], token);
            foreach (var id in ids)
            {
                token.ThrowIfCancellationRequested();
                var maps = new SessionContentMigrationJournal(id, source).Load(db, tx);
                Require(!deleted.Contains(id) || maps.Length == 0);
            }
            command.CommandText = "SELECT key, value FROM store_meta WHERE key GLOB 'content_migration_v1.*' ORDER BY key";
            using var reader = command.ExecuteReader();
            var progress = new List<string>();
            while (reader.Read())
            {
                progress.Add(reader.GetString(0));
                progress.Add(reader.GetString(1));
            }
            return new(new MigrationProbeReport(authority, ImmutableHashSet<ProbeBlock>.Empty, deleted,
                                                source.Fingerprint, 0, null, null, source.Epoch),
                       source.OrganizationDigest, progress.ToArray());
        }
    }

    /// <summary>
    ///     <para>核对 Windows SQLite 索引双头和已提交帧的滚动校验，防止静默回退到更短的前缀。</para>
    ///     <para>Checks both Windows SQLite index headers and committed frame checksums to prevent silent prefix loss.</para>
    /// </summary>
    private static async Task ValidateWalAsync(FileStream wal, FileStream? shm, CancellationToken token, long? mainLength = null)
    {
        var truncated = wal.Length == 0;
        if (truncated) Require(mainLength > 0);
        if (shm == null || shm.Length == 0)
        {
            Require(truncated);
            return;
        }

        // 第一个 32 KiB 块前 136 字节是双头和检查点信息，其余块从页号表起始。
        const int blockSize = 32768, firstOffset = 136, hashOffset = 16384;
        var index = new byte[blockSize];
        await shm.ReadExactlyAsync(index, token);
        var count = Little(index, 16);
        var backfill = Little(index, 96);
        var attempted = Little(index, 128);
        Require(shm.Length % blockSize == 0 && shm.Length / blockSize * 4096 - firstOffset / 4 >= count &&
                index.AsSpan(0, 48).SequenceEqual(index.AsSpan(48, 48)) &&
                Little(index, 0) == 3007000 && index[12] == 1 && index[13] == 0 &&
                backfill <= attempted && attempted <= count && Little(index, 100) == 0);
        for (var offset = 104; offset < 120; offset += 4)
            Require(Little(index, offset) == uint.MaxValue || Little(index, offset) <= count);
        uint a = 0, b = 0;
        Add(index, 0, 40);
        Require(a == Little(index, 40) && b == Little(index, 44));
        var pageSize = BinaryPrimitives.ReadUInt16LittleEndian(index.AsSpan(14));
        var pages = Little(index, 20);
        if (truncated)
        {
            // TRUNCATE 后索引可能保留上一代的页数，或已由 SQLite 重新初始化。
            Require(count == 0 && (pages == 0 && pageSize == 0 ||
                    pageSize != 0 && (long)pages * (pageSize == 1 ? 65536 : pageSize) == mainLength));
            return;
        }

        var header = new byte[32];
        await wal.ReadExactlyAsync(header, token);
        var size = Big(header, 8);
        Require(Big(header, 0) == 0x377f0682 && Big(header, 4) == 3007000 &&
                size is >= 512 and <= 65536 && (size & (size - 1)) == 0 &&
                pageSize == (size == 65536 ? 1 : size) &&
                index.AsSpan(32, 8).SequenceEqual(header.AsSpan(16, 8)) &&
                wal.Length >= 32L + count * (24L + size) && (wal.Length - 32) % (24L + size) == 0);
        var lastA = Little(index, 24);
        var lastB = Little(index, 28);
        a = b = 0;
        Add(header, 0, 24);
        Require(a == Big(header, 24) && b == Big(header, 28));
        var frame = new byte[24 + size];
        var slots = new ushort[8192];
        var start = firstOffset;
        var local = 0;
        for (uint i = 0; i < count; i++)
        {
            await wal.ReadExactlyAsync(frame, token);
            Require(Big(frame, 0) > 0 && frame.AsSpan(8, 8).SequenceEqual(header.AsSpan(16, 8)));
            if (start + local * 4 == hashOffset)
            {
                ValidateSlots();
                await shm.ReadExactlyAsync(index, token);
                Array.Clear(slots);
                start = local = 0;
            }
            var page = Big(frame, 0);
            Require(Little(index, start + local * 4) == page);
            var slot = (int)(unchecked(page * 383) & 8191);
            while (slots[slot] != 0) slot = (slot + 1) & 8191;
            slots[slot] = (ushort)++local;
            if (i + 1 == backfill) Require(Big(frame, 4) != 0);
            Add(frame, 0, 8);
            Add(frame, 24, frame.Length);
            Require(a == Big(frame, 16) && b == Big(frame, 20));
        }
        if (count != 0)
        {
            Require(Big(frame, 4) != 0 && Big(frame, 4) == pages && a == lastA && b == lastB);
        }

        // 强杀可能发生在提交帧落盘与发布新索引头之间。允许最多一笔完整校验的未发布提交。
        // SQLite 重用 WAL 时，旧代尾部不会立即截断。
        var committed = false;
        var linked = false;
        var indexing = true;
        uint generation = 0, salt = Big(header, 20);
        while (wal.Position < wal.Length)
        {
            await wal.ReadExactlyAsync(frame, token);
            Require(Big(frame, 0) > 0);
            var age = unchecked(Big(header, 16) - Big(frame, 8));
            var nextSalt = Big(frame, 12);
            Require(age >= generation && age <= Big(header, 12));
            if (age == 0) Require(!committed);
            Add(frame, 0, 8);
            Add(frame, 24, frame.Length);
            var matches = a == Big(frame, 16) && b == Big(frame, 20);
            if (age != generation)
            {
                // 旧代必须同时换盐，且绝不能延续前一段的校验链。后续同代帧仍须连续验证。
                // 旧段首帧缺少前驱，必须由至少一帧同代后继验证链路。孤帧即使标记提交也拒绝。
                Require((generation == 0 || linked) && nextSalt != salt && nextSalt != Big(header, 20) && !matches &&
                        (generation == 0 && count > 0 || committed));
                linked = false;
                generation = age;
                salt = nextSalt;
                a = Big(frame, 16);
                b = Big(frame, 20);
            }
            else
            {
                Require(nextSalt == salt && matches);
                linked = true;
                // 未发布的索引只能是已校验当前代帧的连续前缀，按相同的开放寻址规则插入。
                if (age == 0 && indexing)
                {
                    if (start + local * 4 == hashOffset)
                    {
                        ValidateSlots();
                        if (shm.Position == shm.Length) indexing = false;
                        else
                        {
                            await shm.ReadExactlyAsync(index, token);
                            Array.Clear(slots);
                            start = local = 0;
                        }
                    }
                    if (indexing)
                    {
                        var page = Big(frame, 0);
                        var slot = (int)(unchecked(page * 383) & 8191);
                        while (slots[slot] != 0) slot = (slot + 1) & 8191;
                        if (BinaryPrimitives.ReadUInt16LittleEndian(index.AsSpan(hashOffset + slot * 2)) == 0)
                            indexing = false;
                        else
                        {
                            Require(Little(index, start + local * 4) == page);
                            slots[slot] = (ushort)++local;
                        }
                    }
                }
            }
            committed = Big(frame, 4) != 0;
        }
        ValidateSlots();
        Require(generation == 0 || linked && committed);
        Require(count > 0 || Big(header, 12) > 0 && committed);

        void ValidateSlots()
        {
            for (var i = 0; i < slots.Length; i++)
            {
                var actual = BinaryPrimitives.ReadUInt16LittleEndian(index.AsSpan(hashOffset + i * 2));
                Require(actual == slots[i]);
            }
        }

        static uint Big(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
        static uint Little(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

        void Add(byte[] data, int start, int end)
        {
            for (var i = start; i < end; i += 8)
            {
                a = unchecked(a + Little(data, i) + b);
                b = unchecked(b + Little(data, i + 4) + a);
            }
        }
    }
}
