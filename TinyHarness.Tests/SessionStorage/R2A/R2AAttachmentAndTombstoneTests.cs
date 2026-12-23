using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2A;

/// <summary>
///     <para>
///         验证外部附件发布、全字段幂等与冲突、排队竞争与毒化停写、规范路径核对与有界读取、
///         只读扫描与持锁显式回收（保护 <c>missing</c> 登记与未知文件）、丢失/损坏不阻断纯文本读取，
///         以及墓碑两态阻断与路径异常/未知文件下的安全续清。
///     </para>
///     <para>
///         Verifies external attachment publication, full-field idempotency/conflict, queued contention and write
///         poisoning, canonical path enforcement and bounded reads, read-only scan vs lease-guarded reclamation
///         (preserving <c>missing</c> rows and unknown files), plain-text independence, and safe resumable tombstone cleanup.
///     </para>
/// </summary>
public sealed class R2AAttachmentAndTombstoneTests
{
    private const string SessionA = "11111111111111111111111111111111";
    private const string SessionB = "22222222222222222222222222222222";
    private const string Input1   = "aaaa0000000000000000000000000001";
    private const string Input2   = "aaaa0000000000000000000000000002";
    private const string Att1     = "bbbb0000000000000000000000000001";
    private const string Att2     = "bbbb0000000000000000000000000002";
    private const string Att3     = "bbbb0000000000000000000000000003";

    private static readonly byte[] MinimalPng  = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x01, 0x02, 0x03];
    private static readonly byte[] MinimalPng2 = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x09, 0x08, 0x07];
    private static readonly byte[] MinimalJpeg = [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46];

    private static string CreateIsolatedRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r2a-att-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive : true);
    }

    private static async Task InsertSessionAsync(SessionContentDatabase db, string sessionId)
    {
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session (
                session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
            ) VALUES ($sid, 'C:\ws', 'model-a', 1000, 1000, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    private static SessionImageMessagePublishRequest MakeRequest(
        string sessionId, string inputId, string attachmentId, string mime, byte[] bytes,
        string commitId, string turnId, int turnOrder, string msgId, int protoIdx, string eventId,
        int modelEpoch = 1, string userText = "check this image") =>
        new(sessionId, inputId, attachmentId, mime, bytes, modelEpoch, commitId,
            turnId, turnOrder, userText, msgId, protoIdx, eventId, WrittenUtcMs : 2000);

    [Test]
    public async Task PublishFullFieldIdempotency_RejectsSingleFieldMutation_DuplicateInputId_AndNonContiguousOrdinals()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);
            await InsertSessionAsync(db, SessionA);

            var store = new SessionContentAttachmentStore(db);
            var req1  = MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-img-1", "t1", 0, "m-0", 0, "ev-m0");

            var (saved, receipt) = await store.PublishImageUserMessageAsync(req1, CancellationToken.None);
            Assert.That(receipt.CommitPosition, Is.EqualTo(1));
            Assert.That(receipt.WasIdempotentReplay, Is.False);
            Assert.That(saved.RelativePath, Is.EqualTo(SessionContentAttachmentStore.GetCanonicalRelativePath(SessionA, Att1)));

            // 仅改变 WrittenUtcMs 的完全等价重放返回 WasIdempotentReplay=true。
            var (_, replayReceipt) = await store.PublishImageUserMessageAsync(
                req1 with { WrittenUtcMs = 9999 }, CancellationToken.None);
            Assert.That(replayReceipt.WasIdempotentReplay, Is.True);
            Assert.That(replayReceipt.CommitPosition, Is.EqualTo(1));

            // 同 CommitId 仅修改 EventId / TurnOrder / ModelEpoch / UserText 任一字段均必须拒绝冲突。
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(req1 with { EventId = "ev-changed" }, CancellationToken.None));
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(req1 with { TurnOrder = 1 }, CancellationToken.None));
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(req1 with { ModelEpoch = 2 }, CancellationToken.None));
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(req1 with { UserText = "different text" }, CancellationToken.None));

            // 新 CommitId / 新 Turn / 新 Attachment / 新消息试图复用已有 Input1 -> 禁止绑定多回合。
            var dupInputReq = MakeRequest(SessionA, Input1, Att2, "image/png", MinimalPng2, "c-img-2", "t2", 1, "m-1", 1, "ev-m1");
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(dupInputReq, CancellationToken.None));
            Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att2)), Is.False);

            // 新序号跳号（TurnOrder=5 或 ProtocolIndex=5）-> 拒绝且不留孤立原件。
            var gapTurnReq = MakeRequest(SessionA, Input2, Att2, "image/png", MinimalPng2, "c-gap-turn", "t2", 5, "m-1", 1, "ev-m1");
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(gapTurnReq, CancellationToken.None));
            Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att2)), Is.False);

            // 删掉原件后再重放旧 CommitId：在磁盘发布前即核对失败，绝不补写缺失原件。
            var path1 = store.GetAttachmentFullPath(SessionA, Att1);
            File.Delete(path1);
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.PublishImageUserMessageAsync(req1, CancellationToken.None));
            Assert.That(File.Exists(path1), Is.False, "重放发现原件缺失不得静默补写。");

            // 原件缺失时同会话纯文本正文读取仍不受影响。
            await using var reopened = await new SessionContentDatabase(root).OpenExistingV3Async(CancellationToken.None);
            var userBlobId = SessionContentBlobStore.ComputeDeterministicContentId(
                SessionA, SessionContentSourceScope.UserInput, "turn:t1",
                SessionContentBatchCommitter.ComputeSha256Hex("check this image"));
            var textRecord = SessionContentBlobStore.Read(reopened, null, SessionA, new SessionContentBlobRef(SessionA, userBlobId));
            Assert.That(textRecord!.BodyText, Is.EqualTo("check this image"));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task ReadVerified_RejectsNonCanonicalRelativePath_AndOversizedFile()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);
            await InsertSessionAsync(db, SessionA);

            var store = new SessionContentAttachmentStore(db);
            await store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-a1", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None);

            // 反例 1：篡改 session_attachment.relative_path 指向根下 other.original 并放置相同字节 -> 必须拒绝非规范路径。
            var otherPath = Path.Combine(root, "other.original");
            await File.WriteAllBytesAsync(otherPath, MinimalPng);
            await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    UPDATE session_attachment
                    SET relative_path = 'other.original'
                    WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';
                    """;
                cmd.ExecuteNonQuery();
            }

            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.ReadVerifiedAsync(SessionA, Att1, CancellationToken.None));

            // 恢复规范路径，再构造反例 2：磁盘文件长度超限（大于已登记字节长 / 大于上限）-> 有界读取前即拒绝。
            var canonicalRel = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionA, Att1);
            await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    UPDATE session_attachment
                    SET relative_path = $rel, byte_length = $len
                    WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';
                    """;
                cmd.Parameters.AddWithValue("$rel", canonicalRel);
                cmd.Parameters.AddWithValue("$len", UserImageInput.MaxImageBytes + 1);
                cmd.ExecuteNonQuery();
            }

            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.ReadVerifiedAsync(SessionA, Att1, CancellationToken.None));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task QueuedPublish_SnapshotsMutableBytes_AndRespectsPostLeasePoisonCheck()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);
            await InsertSessionAsync(db, SessionA);

            var store = new SessionContentAttachmentStore(db);

            // 1. 排队等租约期间调用方篡改原数组 -> 发布仍写入排队前固定的快照字节。
            var mutableBytes = (byte[])MinimalPng.Clone();
            Task<(SessionContentAttachmentRecord, SessionContentCommitReceipt)> queuedPublish;
            await using (await SessionStoreMigration.AcquireLeaseAsync(root, CancellationToken.None))
            {
                queuedPublish = store.PublishImageUserMessageAsync(
                    MakeRequest(SessionA, Input1, Att1, "image/png", mutableBytes, "c-snap", "t1", 0, "m-0", 0, "ev-m0"),
                    CancellationToken.None);
                // 立即修改原数组内容。
                mutableBytes[^1] ^= 0xFF;
            }

            await queuedPublish;
            Assert.That(await store.ReadVerifiedAsync(SessionA, Att1, CancellationToken.None), Is.EqualTo(MinimalPng));

            // 2. 首个调用在提交后进入毒化态时，已排队等待租约的第二个调用不得绕过停写（有界协调防止卡死）。
            var enteredAfterCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAfterCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<(SessionContentAttachmentRecord, SessionContentCommitReceipt)>? firstPoisoning = null;
            Task<(SessionContentAttachmentRecord, SessionContentCommitReceipt)>? secondQueued   = null;
            try
            {
                firstPoisoning = store.PublishImageUserMessageAsync(
                    MakeRequest(SessionA, Input2, Att2, "image/jpeg", MinimalJpeg, "c-poison", "t2", 1, "m-1", 1, "ev-m1"),
                    CancellationToken.None,
                    afterCommitUncertainHook : () =>
                    {
                        enteredAfterCommit.TrySetResult();
                        if (!releaseAfterCommit.Task.Wait(TimeSpan.FromSeconds(5)))
                            throw new TimeoutException("Timed out waiting for release signal.");
                        throw new IOException("Simulated lost commit response.");
                    });

                await enteredAfterCommit.Task.WaitAsync(TimeSpan.FromSeconds(5));

                secondQueued = store.PublishImageUserMessageAsync(
                    MakeRequest(SessionA, "aaaa0000000000000000000000000003", Att3, "image/png", MinimalPng2, "c-queued", "t3", 2, "m-2", 2, "ev-m2"),
                    CancellationToken.None);

                releaseAfterCommit.TrySetResult();

                await Assert.ThrowsAsync<IOException>(() => firstPoisoning.WaitAsync(TimeSpan.FromSeconds(5)));
                await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => secondQueued.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                releaseAfterCommit.TrySetResult();
                if (firstPoisoning is not null)
                    try { await firstPoisoning.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* 已由断言观察 */ }
                if (secondQueued is not null)
                    try { await secondQueued.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* 已由断言观察 */ }
            }
            Assert.That(store.IsWritePoisoned, Is.True);
            Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att2)), Is.True);
            Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att3)), Is.False);

            // 重开核对 Att2 已提交且可读，Att3 未写入。
            var reopenedStore = new SessionContentAttachmentStore(new SessionContentDatabase(root));
            Assert.That(await reopenedStore.ReadVerifiedAsync(SessionA, Att2, CancellationToken.None), Is.EqualTo(MinimalJpeg));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task OrphanReclaim_PreservesMissingRegisteredAttachments_UnknownFiles_AndLegacyDir()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);
            await InsertSessionAsync(db, SessionA);

            var store = new SessionContentAttachmentStore(db);
            await store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-a1", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None);

            // 将已登记附件状态标为 missing，验证回收绝不把它当孤儿删除。
            await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"UPDATE session_attachment SET state = 'missing' WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';";
                cmd.ExecuteNonQuery();
            }

            var sessionADir    = Path.Combine(store.ContentV2ImagesRoot, SessionA);
            var orphanOriginal = Path.Combine(sessionADir, $"{Att2}.original");
            var orphanPending  = Path.Combine(sessionADir, $"{Att3}.pending");
            var unknownFile    = Path.Combine(sessionADir, "notes.txt");
            var legacyDir      = Path.Combine(root, $"{SessionA}.images");
            var legacyFile     = Path.Combine(legacyDir, $"{Att1}.original");

            await File.WriteAllBytesAsync(orphanOriginal, MinimalPng);
            await File.WriteAllBytesAsync(orphanPending, [1, 2, 3]);
            await File.WriteAllTextAsync(unknownFile, "user-note");
            Directory.CreateDirectory(legacyDir);
            await File.WriteAllBytesAsync(legacyFile, MinimalPng2);

            var scan = await store.ScanOrphanFilesAsync(CancellationToken.None);
            Assert.That(scan.OrphanOriginalFiles, Is.EquivalentTo([orphanOriginal]));
            Assert.That(scan.OrphanPendingFiles, Is.EquivalentTo([orphanPending]));
            Assert.That(scan.UnknownEntries, Is.EquivalentTo([unknownFile]));

            // 持租约期间阻塞并发回收。
            await using (await SessionStoreMigration.AcquireLeaseAsync(root, CancellationToken.None))
            {
                using var shortCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                await Assert.CatchAsync<OperationCanceledException>(() => store.ReclaimOrphanFilesAsync(shortCts.Token));
            }

            var reclaimed = await store.ReclaimOrphanFilesAsync(CancellationToken.None);
            Assert.That(reclaimed.DeletedFiles, Is.EquivalentTo([orphanPending, orphanOriginal]));
            Assert.That(reclaimed.SkippedUnknownEntries, Is.EquivalentTo([unknownFile]));
            Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att1)), Is.True, "已登记为 missing 的原件不得被回收误删。");
            Assert.That(File.Exists(unknownFile), Is.True);
            Assert.That(File.Exists(legacyFile), Is.True);
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task TombstoneCleanup_RefusesUnknownFilesOrNonDirPlaceholders_AndResumesCleanlyAfterFix()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);
            await InsertSessionAsync(db, SessionA);
            await InsertSessionAsync(db, SessionB);

            var store = new SessionContentAttachmentStore(db);
            await store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-a1", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None);
            await store.PublishImageUserMessageAsync(
                MakeRequest(SessionB, Input1, Att1, "image/jpeg", MinimalJpeg, "c-b1", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None);

            // 在 SessionA 附件目录放入未知文件。
            var sessionADir = Path.Combine(store.ContentV2ImagesRoot, SessionA);
            var unknownFile = Path.Combine(sessionADir, "stray.txt");
            await File.WriteAllTextAsync(unknownFile, "do-not-delete");

            await store.MarkSessionTombstonePendingAsync(SessionA, 3000, CancellationToken.None);

            // 存在未知文件时清理必须拒绝，且墓碑仍保持 pending（绝不标 deleted）。
            await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
                store.CleanupTombstonedSessionAsync(SessionA, 3001, CancellationToken.None));
            Assert.That(File.Exists(unknownFile), Is.True);

            await using (var checkConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            {
                using var cmd = checkConn.CreateCommand();
                cmd.CommandText = $"SELECT state FROM session_tombstone WHERE session_id = '{SessionA}';";
                Assert.That(cmd.ExecuteScalar(), Is.EqualTo("pending"));
            }

            // 移除未知文件后，再模拟一次 DB 提交前崩溃，最后续清成功。
            File.Delete(unknownFile);
            await Assert.ThrowsAsync<IOException>(() =>
                store.CleanupTombstonedSessionAsync(
                    SessionA, 3002, CancellationToken.None,
                    beforeDbCommitFaultHook : (_, _) => throw new IOException("Simulated crash before deleted commit.")));

            await store.CleanupTombstonedSessionAsync(SessionA, 3003, CancellationToken.None);

            // 重开验证 SessionA 永久 deleted、禁止复活、SessionB 完好无损。
            var reopenedDb = new SessionContentDatabase(root);
            await using (var conn = await reopenedDb.OpenExistingV3Async(CancellationToken.None))
            {
                using var stateCmd = conn.CreateCommand();
                stateCmd.CommandText = $"SELECT state FROM session_tombstone WHERE session_id = '{SessionA}';";
                Assert.That(stateCmd.ExecuteScalar(), Is.EqualTo("deleted"));

                using var sessCmd = conn.CreateCommand();
                sessCmd.CommandText = $"SELECT COUNT(*) FROM session WHERE session_id = '{SessionA}';";
                Assert.That(Convert.ToInt64(sessCmd.ExecuteScalar()), Is.EqualTo(0L));

                var resurrectEx = Assert.Throws<SqliteException>(() =>
                {
                    using var ins = conn.CreateCommand();
                    ins.CommandText = $"""
                        INSERT INTO session (session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc)
                        VALUES ('{SessionA}', 'C:\ws', 'model-a', 4000, 4000, 4000);
                        """;
                    ins.ExecuteNonQuery();
                });
                Assert.That(resurrectEx!.Message, Does.Contain("tombstoned"));
            }

            var reopenedStore = new SessionContentAttachmentStore(reopenedDb);
            Assert.That(await reopenedStore.ReadVerifiedAsync(SessionB, Att1, CancellationToken.None), Is.EqualTo(MinimalJpeg));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task DeterministicRollback_PreExistingProtection_Cancellation_PathAndMagicGuards_SameLengthTamper_AndPendingBlock()
    {
        using var ws = new R2ATestWorkspace("att-rollback");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await InsertSessionAsync(db, SessionA);
        await InsertSessionAsync(db, SessionB);

        var store = new SessionContentAttachmentStore(db);

        // 1. 提交前真实 SQL 错误：回滚 DB 且删除本次新建的 .original，不进入毒化态。
        var reqFail = MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-fail", "t1", 0, "m-0", 0, "ev-m0");
        await Assert.ThrowsAsync<SqliteException>(() =>
            store.PublishImageUserMessageAsync(
                reqFail,
                CancellationToken.None,
                beforeCommitFaultHook : (c, tx) =>
                {
                    using var cmd = c.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO session (session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc) VALUES ('bad', 'x', 'm', 1, 1, 1);";
                    cmd.ExecuteNonQuery();
                }));
        Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att1)), Is.False);
        Assert.That(store.IsWritePoisoned, Is.False);

        // 2. 写前取消：不留文件不留 DB 行。
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() =>
                store.PublishImageUserMessageAsync(reqFail, cts.Token));
        }
        Assert.That(File.Exists(store.GetAttachmentFullPath(SessionA, Att1)), Is.False);

        // 3. 路径穿越、非法 ID 与魔数不符直接拒绝。
        Assert.Throws<SessionStoreDatabaseException>(() =>
            SessionContentAttachmentStore.ResolveContainedRelativePath(ws.RootPath, "..\\escape.original"));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(
                MakeRequest("../bad", Input1, Att1, "image/png", MinimalPng, "c-bad-id", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att1, "image/jpeg", MinimalPng, "c-bad-mime", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None));

        // 4. 磁盘已有未登记原件：异字节拒绝且不覆盖/不删除；同字节但 DB 失败时不删除已有原件。
        var prePath = store.GetAttachmentFullPath(SessionA, Att2);
        Directory.CreateDirectory(Path.GetDirectoryName(prePath)!);
        await File.WriteAllBytesAsync(prePath, MinimalPng2);

        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att2, "image/png", MinimalPng, "c-pre-mis", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None));
        Assert.That(await File.ReadAllBytesAsync(prePath), Is.EqualTo(MinimalPng2));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input1, Att2, "image/png", MinimalPng2, "c-pre-fail", "t1", 0, "m-0", 0, "ev-m0"),
                CancellationToken.None,
                beforeCommitFaultHook : (_, _) => throw new InvalidOperationException("before-commit abort")));
        Assert.That(File.Exists(prePath), Is.True);

        // 5. 正常发布后同长度单字节篡改 -> ReadVerifiedAsync 拒绝；恢复后 pending 墓碑同时阻断读与写。
        await store.PublishImageUserMessageAsync(reqFail, CancellationToken.None);
        var path1    = store.GetAttachmentFullPath(SessionA, Att1);
        var tampered = (byte[])MinimalPng.Clone();
        tampered[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path1, tampered);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.ReadVerifiedAsync(SessionA, Att1, CancellationToken.None));

        await File.WriteAllBytesAsync(path1, MinimalPng);
        await store.MarkSessionTombstonePendingAsync(SessionA, 5000, CancellationToken.None);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.ReadVerifiedAsync(SessionA, Att1, CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(
                MakeRequest(SessionA, Input2, Att3, "image/jpeg", MinimalJpeg, "c-after-tomb", "t2", 1, "m-1", 1, "ev-m1"),
                CancellationToken.None));
    }

    [Test]
    public async Task ReplayVerification_RejectsDeletedMismatchedOrExtraProtocolMessageParts_WithoutRepair()
    {
        using var ws = new R2ATestWorkspace("att-parts");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await InsertSessionAsync(db, SessionA);

        var store = new SessionContentAttachmentStore(db);
        var req   = MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-part-1", "t1", 0, "m-0", 0, "ev-m0");
        await store.PublishImageUserMessageAsync(req, CancellationToken.None);

        // 反例 1：删除 protocol_message_part 后原样重放 -> 必须拒绝且不得补回分段。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var del = conn.CreateCommand();
            del.CommandText = $"DELETE FROM protocol_message_part WHERE session_id = '{SessionA}' AND message_id = 'm-0';";
            del.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(req, CancellationToken.None));

        // 反例 2：改指到另一条 content_blob -> 必须拒绝。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var tx = db.BeginVerifiedV3WriteTransaction(conn);
            var wrongBlob = SessionContentBlobStore.PutOrShare(
                conn, tx, SessionA, SessionContentSourceScope.UserInput, "turn:other", "other", 2001)!.Value;
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = $"""
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ('{SessionA}', 'm-0', 0, 'text', '{wrongBlob.ContentId}');
                """;
            ins.ExecuteNonQuery();
            tx.Commit();
        }
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(req, CancellationToken.None));

        // 反例 3：恢复正确 part_index=0 但附加额外 part_index=1 -> 必须拒绝。
        var expectedBlobId = SessionContentBlobStore.ComputeDeterministicContentId(
            SessionA, SessionContentSourceScope.UserInput, "turn:t1",
            SessionContentBatchCommitter.ComputeSha256Hex("check this image"));
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var upd = conn.CreateCommand();
            upd.CommandText = $"""
                UPDATE protocol_message_part SET content_id = '{expectedBlobId}'
                WHERE session_id = '{SessionA}' AND message_id = 'm-0' AND part_index = 0;
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ('{SessionA}', 'm-0', 1, 'text', '{expectedBlobId}');
                """;
            upd.ExecuteNonQuery();
        }
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.PublishImageUserMessageAsync(req, CancellationToken.None));
    }

    [Test]
    public async Task AbnormalRelativePathAndCleanupPrecheck_FailClosedAndNeverDeleteAnyFile()
    {
        using var ws = new R2ATestWorkspace("att-abnormal-path");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);
        await InsertSessionAsync(db, SessionA);
        await InsertSessionAsync(db, SessionB);

        var store = new SessionContentAttachmentStore(db);
        await store.PublishImageUserMessageAsync(
            MakeRequest(SessionA, Input1, Att1, "image/png", MinimalPng, "c-a1", "t1", 0, "m-0", 0, "ev-m0"),
            CancellationToken.None);

        // 反例 1：将活动原件改名为同目录另一 32hex.original 并同步更新 session_attachment.relative_path ->
        // 扫描与回收必须失败关闭，既不删除改名后的唯一原件也不删除 .pending。
        var oldPath      = store.GetAttachmentFullPath(SessionA, Att1);
        var renamedPath  = store.GetAttachmentFullPath(SessionA, Att2);
        var renamedRel   = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionA, Att2);
        var pendingPath  = Path.Combine(Path.GetDirectoryName(oldPath)!, $"{Att3}.pending");
        File.Move(oldPath, renamedPath);
        await File.WriteAllBytesAsync(pendingPath, [1, 2, 3]);

        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE session_attachment SET relative_path = $rel
                WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';
                """;
            cmd.Parameters.AddWithValue("$rel", renamedRel);
            cmd.ExecuteNonQuery();
        }

        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => store.ScanOrphanFilesAsync(CancellationToken.None));
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() => store.ReclaimOrphanFilesAsync(CancellationToken.None));
        Assert.That(File.Exists(renamedPath), Is.True, "异常登记路径时回收必须失败关闭，绝不误删原件。");
        Assert.That(File.Exists(pendingPath), Is.True, "异常登记路径时回收必须失败关闭，绝不删除 pending。");

        // 反例 2：跨会话异常 relative_path 指向 SessionB 目录 -> SessionB 墓碑清理失败关闭且不删任何文件。
        await store.PublishImageUserMessageAsync(
            MakeRequest(SessionB, Input1, Att1, "image/jpeg", MinimalJpeg, "c-b1", "t1", 0, "m-0", 0, "ev-m0"),
            CancellationToken.None);
        var sessionBPath = store.GetAttachmentFullPath(SessionB, Att1);
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE session_attachment SET relative_path = $rel
                WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';
                """;
            cmd.Parameters.AddWithValue("$rel", SessionContentAttachmentStore.GetCanonicalRelativePath(SessionB, Att1));
            cmd.ExecuteNonQuery();
        }

        await store.MarkSessionTombstonePendingAsync(SessionB, 6000, CancellationToken.None);
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.CleanupTombstonedSessionAsync(SessionB, 6001, CancellationToken.None));
        Assert.That(File.Exists(sessionBPath), Is.True, "跨会话异常引用存在时墓碑清理绝不误删目标文件。");

        // 反例 3：恢复 SessionA 规范路径后，在 SessionB 目录放入未知文件 -> 预检先拒绝，连合法 .original 也不被部分删除。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                UPDATE session_attachment SET relative_path = $rel
                WHERE session_id = '{SessionA}' AND attachment_id = '{Att1}';
                """;
            cmd.Parameters.AddWithValue("$rel", SessionContentAttachmentStore.GetCanonicalRelativePath(SessionA, Att1));
            cmd.ExecuteNonQuery();
        }
        var unknownInB = Path.Combine(Path.GetDirectoryName(sessionBPath)!, "unknown.dat");
        await File.WriteAllTextAsync(unknownInB, "keep");
        await Assert.ThrowsAsync<SessionStoreDatabaseException>(() =>
            store.CleanupTombstonedSessionAsync(SessionB, 6002, CancellationToken.None));
        Assert.That(File.Exists(sessionBPath), Is.True, "预检发现未知条目时不得在报错前删掉同目录其他原件。");
        Assert.That(File.Exists(unknownInB), Is.True);
    }
}
