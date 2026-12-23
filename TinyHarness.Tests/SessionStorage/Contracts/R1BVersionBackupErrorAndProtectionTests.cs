using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         验证 R1-B 权威状态机全组合矩阵（P1-01）、真实 SQLite WAL 在线备份与 session_attachment 双向对账（P1-05）、
///         存储错误分类与取消三阶段决策，以及基于真实生产 SessionStoreDatabase/SessionStoreAuthority 的旧客户端保护、
///         旧图片目录归档、递归漂移检测与部分归档恢复（P1-07）。
///     </para>
///     <para>
///         Verifies R1-B authority state matrix (P1-01), real SQLite WAL online backup with bidirectional
///         session_attachment reconciliation (P1-05), storage error classification and cancellation phases, and
///         legacy-client protection with image archiving, recursive drift detection, and partial-archive resume (P1-07).
///     </para>
/// </summary>
public sealed partial class R1BVersionBackupErrorAndProtectionTests
{
    private const string StoreIdA   = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string StoreIdB   = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SessionId1 = "55555555555555555555555555555555";
    private const string SessionId2 = "66666666666666666666666666666666";
    private const string InputId1   = "10000000000000000000000000000001";
    private const string AttId1     = "20000000000000000000000000000001";
    private const string AttId2     = "20000000000000000000000000000002";

    private static readonly byte[] MinimalPng  = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x10, 0x20, 0x30];
    private static readonly byte[] MinimalPng2 = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x40, 0x50, 0x60];

    private static string CreateTempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r1b-{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void AuthorityStateMatrix_CoversCutpointsAndPreventsInferringContentMigrationFromSchemaAlone()
    {
        // S1: 纯旧格式合法。
        var s1 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.NotStarted, ContentMigrationState.NotStarted,
            DatabaseExists : false, SqliteSchemaVersion : null, ContentFormatVersion : null,
            DbCutoverState.None, null, null));
        Assert.That(s1.State, Is.EqualTo(EvaluatedAuthorityState.S1_PureLegacy));
        Assert.That(s1.AllowsNormalRead && s1.AllowsNormalWrite && !s1.UsesNewContentDb, Is.True);

        // S2：org 已完成且 DB 已升至 v3（或 v2），只要内容外部标记缺失（MarkerStoreIdentity=null）且 DB 内部切换态为 None，正文仍以 JSONL 为准。
        var s2V3 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted,
            DatabaseExists : true, SqliteSchemaVersion : 3, ContentFormatVersion : 1,
            DbCutoverState.None, null, StoreIdA));
        Assert.That(s2V3.State, Is.EqualTo(EvaluatedAuthorityState.S2_OrgMigratedContentInJsonl));
        Assert.That(s2V3.UsesNewContentDb, Is.False);
        Assert.That(s2V3.AllowsNormalWrite, Is.True);

        var s2V2 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted,
            DatabaseExists : true, SqliteSchemaVersion : 2, ContentFormatVersion : null,
            DbCutoverState.None, null, StoreIdA));
        Assert.That(s2V2.State, Is.EqualTo(EvaluatedAuthorityState.S2_OrgMigratedContentInJsonl));
        Assert.That(s2V2.UsesNewContentDb, Is.False);

        // 切点 C3（S5）：DB 已提交 Completed，外部标记停在 Switching。
        var c3 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.Switching,
            DatabaseExists : true, SqliteSchemaVersion : 3, ContentFormatVersion : 1,
            DbCutoverState.Completed, StoreIdA, StoreIdA));
        Assert.That(c3.State, Is.EqualTo(EvaluatedAuthorityState.S5_DbCompletedMarkerPending));
        Assert.That(c3.AllowsNormalRead || c3.AllowsNormalWrite, Is.False);
        Assert.That(c3.AllowsMigrationResume, Is.True);

        // 切点 C4（S6）：外部标记 Completed 但库缺失 -> 禁止重导旧源，仅允许从备份恢复。
        var c4 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed,
            DatabaseExists : false, SqliteSchemaVersion : null, ContentFormatVersion : null,
            DbCutoverState.None, StoreIdA, null));
        Assert.That(c4.State, Is.EqualTo(EvaluatedAuthorityState.S6_MarkerCompletedDbIncompleteOrMissing));
        Assert.That(c4.AllowsMigrationResume, Is.False);
        Assert.That(c4.RequiresBackupRestoreOnly, Is.True);

        // S7：切换后无论 PostCutoverWriteCount 为 null（未知）还是 0 还是 >0，均不允许无备份无授权直接回退。
        var s7UnknownWrites = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed,
            true, 3, 1, DbCutoverState.Completed, StoreIdA, StoreIdA,
            LegacySourceModifiedAfterCutover : false, PostCutoverWriteCount : null));
        Assert.That(s7UnknownWrites.State, Is.EqualTo(EvaluatedAuthorityState.S7_NewContentAuthoritative));
        Assert.That(s7UnknownWrites.AllowsNormalWrite, Is.True);
        Assert.That(s7UnknownWrites.AllowsPreCutoverUndo, Is.False);
        Assert.That(s7UnknownWrites.RequiresPostCutoverBackupAndAuthToRollback, Is.True);

        // S8：切换后旧来源发生变化 -> 拒绝静默合并或双写。
        var s8 = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed,
            true, 3, 1, DbCutoverState.Completed, StoreIdA, StoreIdA,
            LegacySourceModifiedAfterCutover : true));
        Assert.That(s8.State, Is.EqualTo(EvaluatedAuthorityState.S8_CutoverCompletedWithLegacyDrift));
        Assert.That(s8.AllowsNormalRead, Is.True);
        Assert.That(s8.AllowsNormalWrite, Is.False);
    }

    [TestCase("missing-marker-id", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, 1, DbCutoverState.Completed, null, StoreIdA)]
    [TestCase("missing-db-id", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, 1, DbCutoverState.Completed, StoreIdA, null)]
    [TestCase("empty-id", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, 1, DbCutoverState.Completed, "", StoreIdA)]
    [TestCase("mismatched-ids", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, 1, DbCutoverState.Completed, StoreIdA, StoreIdB)]
    [TestCase("null-schema-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, null, 1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("null-content-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, null, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("zero-schema-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 0, 1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("negative-content-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 3, -1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("old-v2-claims-completed", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 2, 1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("future-schema-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.Completed, true, 99, 1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("org-not-completed-content-completed", SessionStoreMigrationStatus.InProgress, ContentMigrationState.Completed, true, 3, 1, DbCutoverState.Completed, StoreIdA, StoreIdA)]
    [TestCase("db-absent-but-has-version", SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted, false, 3, 1, DbCutoverState.None, null, null)]
    [TestCase("switching-without-db", SessionStoreMigrationStatus.Completed, ContentMigrationState.Switching, false, null, null, DbCutoverState.None, StoreIdA, null, false, null)]
    [TestCase("importing-with-v2-schema", SessionStoreMigrationStatus.Completed, ContentMigrationState.Importing, true, 2, null, DbCutoverState.Importing, StoreIdA, StoreIdA, false, null)]
    [TestCase("s2-with-post-cutover-writes", SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted, true, 3, 1, DbCutoverState.None, null, StoreIdA, false, 3L)]
    [TestCase("s2-with-post-cutover-drift", SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted, true, 3, 1, DbCutoverState.None, null, StoreIdA, true, null)]
    [TestCase("not-started-with-marker-id", SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted, true, 3, 1, DbCutoverState.None, StoreIdA, StoreIdA, false, null)]
    [TestCase("db-importing-without-external-marker", SessionStoreMigrationStatus.Completed, ContentMigrationState.NotStarted, true, 3, 1, DbCutoverState.Importing, null, StoreIdA, false, null)]
    public void P1_01_InvalidOrContradictoryAuthorityStates_AreStrictlyBlockedFromNormalReadsAndWrites(
        string                      caseName,
        SessionStoreMigrationStatus orgStatus,
        ContentMigrationState       extState,
        bool                        dbExists,
        int?                        schemaVer,
        int?                        contentVer,
        DbCutoverState              dbCutover,
        string?                     markerId,
        string?                     dbId,
        bool                        legacyDrift       = false,
        long?                       postCutoverWrites = null)
    {
        var decision = StorageAuthorityStateEvaluator.Evaluate(new AuthorityEvaluationInput(
            orgStatus, extState, dbExists, schemaVer, contentVer, dbCutover, markerId, dbId,
            legacyDrift, postCutoverWrites));

        Assert.That(decision.State, Is.EqualTo(EvaluatedAuthorityState.S9_BlockedDamagedOrUnsupported), caseName);
        Assert.That(decision.AllowsNormalRead, Is.False, caseName);
        Assert.That(decision.AllowsNormalWrite, Is.False, caseName);
        Assert.That(decision.UsesNewContentDb, Is.False, caseName);
        Assert.That(decision.AllowsMigrationResume, Is.False, caseName);
    }

    [Test]
    public async Task P1_05_RealSqliteWalOnlineBackup_BidirectionalDbAttachmentReconciliationAndNegativeCases()
    {
        var root      = CreateTempDir("backup");
        var storeDir  = Path.Combine(root, "store");
        var backupDir = Path.Combine(root, "backup-v2");
        var verifyDir = Path.Combine(root, "isolated-verify");
        Directory.CreateDirectory(storeDir);

        try
        {
            // 使用真实生产 SessionStoreMigration.MigrateAsync 生成真实 v2 业务库与真实 v1 组织迁移标记。
            var orgResult = await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(storeDir), CancellationToken.None);
            var v1Read    = await SessionStoreMigration.ReadMarkerAsync(storeDir, CancellationToken.None);
            Assert.That(v1Read.Status, Is.EqualTo(SessionStoreMarkerReadStatus.Present));
            Assert.That(v1Read.Marker!.IsComplete, Is.True);

            var v2              = new SessionStoreDatabase(storeDir);
            var storeIdentity   = orgResult.StoreIdentity;
            var contentMigId    = "cccccccccccccccccccccccccccccccc"; // 与历史组织迁移身份独立
            var cutoverTimeUtc  = DateTimeOffset.UtcNow.AddSeconds(5);

            using (var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true))
            {
                R1BSchemaContract.UpgradeV2ToV3(conn);
                R1BSchemaContract.ExecuteNonQuery(conn, $"""
                    UPDATE store_meta SET value = 'Completed' WHERE key = '{R1BSchemaContract.ContentCutoverStateKey}';
                    INSERT INTO store_meta (key, value) VALUES ('{R1BSchemaContract.ContentMigrationIdKey}', '{contentMigId}');
                    """);

                // 将真实 v1 组织标记无损升级为冻结 v2 标记，并写入配套正文权威标记。
                var v2Doc = R1BMarkerProtocol.PromoteV1ToV2(v1Read.Marker!, contentMigId, cutoverTimeUtc);
                await File.WriteAllBytesAsync(SessionStoreMigration.MarkerPathFor(storeDir),
                                              R1BMarkerProtocol.SerializeOrgMarkerV2(v2Doc));
                await File.WriteAllBytesAsync(
                    Path.Combine(storeDir, CompleteBackupV2Contract.ContentAuthorityMarkerFileName),
                    R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
                    {
                        Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                        ContentMigrationId      = contentMigId,
                        OrganizationMigrationId = orgResult.MigrationId,
                        StoreIdentity           = storeIdentity,
                        State                   = "Completed",
                        SqliteSchemaVersion     = 3,
                        ContentFormatVersion    = 1,
                        StartedUtcMs            = cutoverTimeUtc.ToUnixTimeMilliseconds() - 1000,
                        UpdatedUtcMs            = cutoverTimeUtc.ToUnixTimeMilliseconds()
                    }));

                // 关闭自动 checkpoint，在 WAL 中提交会话、批次及真实 session_attachment 行。
                R1BSchemaContract.ExecuteNonQuery(conn, "PRAGMA wal_autocheckpoint = 0;");
                R1BSchemaContract.ExecuteNonQuery(conn, $"""
                    INSERT INTO session (
                        session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
                    ) VALUES
                        ('{SessionId1}', 'C:\ws', 'model-wal', 1000, 1000, 1000),
                        ('{SessionId2}', 'C:\ws', 'model-wal', 1000, 1000, 1000);
                    """);
                R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionId1, "wal-commit-1", 1, "wal-data-1", 1001);
                R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionId2, "wal-commit-2", 1, "wal-data-2", 1001);

                var attachments = new SessionAttachmentContractStore(storeDir);
                var a1 = attachments.SaveAttachment(SessionId1, InputId1, AttId1, "image/png", MinimalPng);
                var a2 = attachments.SaveAttachment(SessionId2, InputId1, AttId2, "image/png", MinimalPng2);

                R1BSchemaContract.ExecuteNonQuery(conn, $"""
                    INSERT INTO session_image_input (session_id, input_id, model_epoch, created_commit_pos, created_utc)
                    VALUES ('{SessionId1}', '{InputId1}', 0, 1, 1001), ('{SessionId2}', '{InputId1}', 0, 1, 1001);
                    INSERT INTO session_attachment (session_id, input_id, attachment_id, relative_path, mime_type, byte_length, sha256, state, created_utc)
                    VALUES
                        ('{SessionId1}', '{InputId1}', '{AttId1}', '{a1.RelativePath.Replace("'", "''")}', 'image/png', {a1.ByteLength}, '{a1.Sha256}', 'active', 1001),
                        ('{SessionId2}', '{InputId1}', '{AttId2}', '{a2.RelativePath.Replace("'", "''")}', 'image/png', {a2.ByteLength}, '{a2.Sha256}', 'active', 1001);
                    """);

                // 缺少排他租约与冻结写入前提时，拒绝创建完整备份。
                var noLeaseEx = Assert.Throws<StorageContractException>(() =>
                    CompleteBackupV2Contract.CreateBackup(storeDir, v2.DatabasePath, backupDir, hasExclusiveLeaseAndFrozenWrites : false));
                Assert.That(noLeaseEx!.Category, Is.EqualTo(StorageErrorCategory.LockConflictOrBusy));

                // 在活动 WAL 连接仍打开时创建完整备份（完全以 DB session_attachment 为权威依据）。
                var manifest = CompleteBackupV2Contract.CreateBackup(storeDir, v2.DatabasePath, backupDir, hasExclusiveLeaseAndFrozenWrites : true);
                Assert.That(manifest.Attachments, Has.Count.EqualTo(2));
                Assert.That(manifest.CommitSummary.TotalCommitBatches, Is.EqualTo(2));
                Assert.That(manifest.OrganizationMigrationId, Is.EqualTo(orgResult.MigrationId));
                Assert.That(manifest.ContentMigrationId, Is.EqualTo(contentMigId));
                Assert.That(manifest.BackupKind, Is.EqualTo(BackupKind.AuthoritativeRestorable.ToString()));
                Assert.That(manifest.OrgMarkerSha256, Is.Not.Null);
                Assert.That(manifest.ContentAuthorityMarkerSha256, Is.Not.Null);
            }

            // 1. 隔离目录校验通过，且备份库包含 WAL 未 checkpoint 提交、标记校验与全部附件。
            var verified = CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity, verifyDir);
            Assert.That(verified.StoreIdentity, Is.EqualTo(storeIdentity));
            var manifestPath         = Path.Combine(backupDir, CompleteBackupV2Contract.ManifestFileName);
            var originalManifestJson = await File.ReadAllBytesAsync(manifestPath);

            // Round-2 P1-03: 替换组织标记或正文标记内容但保留文件 -> 校验和与解析均拒绝！
            var backupOrgMarker = Path.Combine(backupDir, "markers", SessionStoreMigration.MarkerFileName);
            var origOrgBytes    = await File.ReadAllBytesAsync(backupOrgMarker);
            await File.WriteAllTextAsync(backupOrgMarker, "{not-valid-json");
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));
            await File.WriteAllBytesAsync(backupOrgMarker, origOrgBytes);

            var backupContentMarker = Path.Combine(backupDir, "markers", CompleteBackupV2Contract.ContentAuthorityMarkerFileName);
            var origContentBytes    = await File.ReadAllBytesAsync(backupContentMarker);
            await File.WriteAllBytesAsync(backupContentMarker,
                R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
                {
                    Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                    ContentMigrationId      = contentMigId,
                    OrganizationMigrationId = orgResult.MigrationId,
                    StoreIdentity           = StoreIdB,
                    State                   = "Completed",
                    SqliteSchemaVersion     = 3,
                    ContentFormatVersion    = 1,
                    StartedUtcMs            = cutoverTimeUtc.ToUnixTimeMilliseconds() - 1000,
                    UpdatedUtcMs            = cutoverTimeUtc.ToUnixTimeMilliseconds()
                }));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));
            await File.WriteAllBytesAsync(backupContentMarker, origContentBytes);

            // 2. 反例：从 manifest 删除一个仍被 DB 引用的附件 -> 拒绝。
            var missingEntryManifest = verified with { Attachments = [verified.Attachments[0]] };
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(missingEntryManifest));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));

            // 3. 反例：向 manifest 添加 DB 中不存在的冒充附件 -> 拒绝。
            var phantom            = verified.Attachments[0] with { AttachmentId = "30000000000000000000000000000009" };
            var extraEntryManifest = verified with { Attachments = [.. verified.Attachments, phantom] };
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(extraEntryManifest));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));

            // 4. 反例：manifest 中重复附件条目 -> 拒绝。
            var dupEntryManifest = verified with { Attachments = [verified.Attachments[0], verified.Attachments[0]] };
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(dupEntryManifest));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));

            // 5. 反例：交换两个 Session 的附件归属 -> 拒绝。
            var swapped = new[]
            {
                verified.Attachments[0] with { Sha256 = verified.Attachments[1].Sha256 },
                verified.Attachments[1] with { Sha256 = verified.Attachments[0].Sha256 }
            };
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(verified with { Attachments = swapped }));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));

            // 6. 反例：清单相对路径目录穿越 -> 拒绝。
            var traversal = new[]
            {
                verified.Attachments[0] with { RelativePath = "..\\escape.original" },
                verified.Attachments[1]
            };
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(verified with { Attachments = traversal }));
            Assert.Throws<StorageContractException>(() => CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));

            // 还原清单，校验错误 StoreIdentity 与缺失清单拒绝。
            await File.WriteAllBytesAsync(manifestPath, originalManifestJson);
            var wrongIdEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, StoreIdB));
            Assert.That(wrongIdEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

            File.Delete(manifestPath);
            var missingManifestEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, storeIdentity));
            Assert.That(missingManifestEx!.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            // Round-2 P1-03: 缺失 content_cutover_state 元数据或 DB 附件路径指向另一会话 -> CreateBackup 直接拒绝！
            var badBackupDir = Path.Combine(root, "backup-bad");
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true))
            {
                R1BSchemaContract.ExecuteNonQuery(conn,
                    $"UPDATE session_attachment SET relative_path = 'content-v2/images/{SessionId2}/{AttId2}.original' WHERE session_id = '{SessionId1}' AND attachment_id = '{AttId1}';");
            }
            var crossAttEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.CreateBackup(storeDir, v2.DatabasePath, badBackupDir, hasExclusiveLeaseAndFrozenWrites : true));
            Assert.That(crossAttEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            Directory.Delete(badBackupDir, recursive : true);

            using (var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true))
            {
                R1BSchemaContract.ExecuteNonQuery(conn,
                    $"DELETE FROM store_meta WHERE key = '{R1BSchemaContract.ContentCutoverStateKey}';");
            }
            var missingMetaEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.CreateBackup(storeDir, v2.DatabasePath, badBackupDir, hasExclusiveLeaseAndFrozenWrites : true));
            Assert.That(missingMetaEx!.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
        }
        finally
        {
            Directory.Delete(root, recursive : true);
        }
    }

    [Test]
    public void ErrorClassificationMatrix_EnforcesNoSilentFallbackAndCancellationSemantics()
    {
        foreach (var category in Enum.GetValues<StorageErrorCategory>())
        {
            var policy = StorageErrorClassifierContract.GetPolicy(category);
            Assert.That(policy.AllowsSilentFallbackToLegacy, Is.False,
                        $"Category {category} must never silently fall back to legacy.");
            Assert.That(policy.MustPreserveOriginalError, Is.True,
                        $"Category {category} must preserve original error.");
        }

        Assert.That(StorageErrorClassifierContract.ClassifySqliteErrorCode(5), Is.EqualTo(StorageErrorCategory.LockConflictOrBusy));
        Assert.That(StorageErrorClassifierContract.ClassifySqliteErrorCode(8), Is.EqualTo(StorageErrorCategory.ReadOnly));
        Assert.That(StorageErrorClassifierContract.ClassifySqliteErrorCode(11), Is.EqualTo(StorageErrorCategory.DataCorruption));
        Assert.That(StorageErrorClassifierContract.ClassifySqliteErrorCode(13), Is.EqualTo(StorageErrorCategory.DiskFull));
        Assert.That(StorageErrorClassifierContract.ClassifySqliteErrorCode(19), Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));

        var busyPolicy = StorageErrorClassifierContract.GetPolicy(StorageErrorCategory.LockConflictOrBusy);
        Assert.That(busyPolicy.AllowsRetry && busyPolicy.RequiresIdempotentCommitId, Is.True);

        var uncertainPolicy = StorageErrorClassifierContract.GetPolicy(StorageErrorCategory.UncertainCommitOutcome);
        Assert.That(!uncertainPolicy.AllowsRetry && uncertainPolicy.RequiresReconcileByCommitId, Is.True);

        var cancelDuring = StorageErrorClassifierContract.GetPolicy(
            StorageErrorClassifierContract.ClassifyCancellation(CancellationPhase.DuringExecution));
        Assert.That(!cancelDuring.AllowsRetry && cancelDuring.RequiresReconcileByCommitId, Is.True);

        var cancelBefore = StorageErrorClassifierContract.GetPolicy(
            StorageErrorClassifierContract.ClassifyCancellation(CancellationPhase.BeforeExecution));
        Assert.That(cancelBefore.AllowsContinuedWrites && !cancelBefore.RequiresReconcileByCommitId, Is.True);

        var cancelAfter = StorageErrorClassifierContract.GetPolicy(
            StorageErrorClassifierContract.ClassifyCancellation(CancellationPhase.AfterCommit));
        Assert.That(!cancelAfter.AllowsRetry && cancelAfter.AllowsContinuedWrites, Is.True);
    }

    [Test]
    public async Task P1_07_LegacyClientProtection_CoversProductionG1BlockImageArchivePartialResumeAndDeepG0Drift()
    {
        var dir = CreateTempDir("legacy-protect");
        try
        {
            // 1. 真实生产 SessionStoreDatabase（G1）面对 v3 业务库必须判定 Unsupported。
            var v2Db = new SessionStoreDatabase(dir);
            await v2Db.InitializeAsync(CancellationToken.None);
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(v2Db.DatabasePath, enableWal : true))
                R1BSchemaContract.UpgradeV2ToV3(conn);

            var g1Availability = await v2Db.GetAvailabilityAsync(CancellationToken.None);
            Assert.That(g1Availability.Status, Is.EqualTo(SessionStoreDatabaseStatus.Unsupported));

            // 2. 真实生产 SessionStoreAuthority（G1）面对 migration/2 标记必须判定 Blocked。
            var markerPath = SessionStoreMigration.MarkerPathFor(dir);
            await File.WriteAllTextAsync(markerPath,
                $$"""{"schema":"{{LegacyClientProtectionContract.BlockingOrgMarkerSchemaV2}}","migrationId":"m1"}""");
            var g1Resolution = await SessionStoreAuthority.ResolveAsync(dir, CancellationToken.None);
            Assert.That(g1Resolution.Mode, Is.EqualTo(SessionStoreMode.Blocked));

            // 准备两个已迁移会话（含旧 JSONL 与旧 .images 目录）以及一个未列入迁移集合的会话。
            var s1Jsonl = Path.Combine(dir, $"{SessionId1}{SessionStoreWriter.LogFileSuffix}");
            var s2Jsonl = Path.Combine(dir, $"{SessionId2}{SessionStoreWriter.LogFileSuffix}");
            var s1ImgDir = Path.Combine(dir, $"{SessionId1}.images");
            var s2ImgDir = Path.Combine(dir, $"{SessionId2}.images");
            Directory.CreateDirectory(s1ImgDir);
            Directory.CreateDirectory(s2ImgDir);
            await File.WriteAllTextAsync(s1Jsonl, "{\"s\":1}\n");
            await File.WriteAllTextAsync(s2Jsonl, "{\"s\":2}\n");
            await File.WriteAllBytesAsync(Path.Combine(s1ImgDir, $"{AttId1}.original"), MinimalPng);
            await File.WriteAllBytesAsync(Path.Combine(s2ImgDir, $"{AttId2}.original"), MinimalPng2);

            var expectedFps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [$"{SessionId1}{SessionStoreWriter.LogFileSuffix}"] = LegacyClientProtectionContract.ComputeFileSha256(s1Jsonl),
                [$"{SessionId2}{SessionStoreWriter.LogFileSuffix}"] = LegacyClientProtectionContract.ComputeFileSha256(s2Jsonl),
                [$"{SessionId1}.images/{AttId1}.original"]          = LegacyClientProtectionContract.ComputeFileSha256(Path.Combine(s1ImgDir, $"{AttId1}.original")),
                [$"{SessionId2}.images/{AttId2}.original"]          = LegacyClientProtectionContract.ComputeFileSha256(Path.Combine(s2ImgDir, $"{AttId2}.original"))
            };

            // Round-2 P1-04: 非法 migrationId 与缺失 JSONL/图片指纹均必须拒绝！
            Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "../escape", [SessionId1], expectedFps));
            Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1], new Dictionary<string, string>()));
            Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1], new Dictionary<string, string>
                    {
                        [$"{SessionId1}{SessionStoreWriter.LogFileSuffix}"] = expectedFps[$"{SessionId1}{SessionStoreWriter.LogFileSuffix}"]
                    }));

            // Round-2 P1-04: 归档前修改/新增图片 -> 预检拒绝且不移动任何文件！
            var s1ImgFile = Path.Combine(s1ImgDir, $"{AttId1}.original");
            await File.WriteAllBytesAsync(s1ImgFile, MinimalPng2);
            Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1, SessionId2], expectedFps));
            Assert.That(File.Exists(s1Jsonl), Is.True); // 预检失败未移动任何文件
            await File.WriteAllBytesAsync(s1ImgFile, MinimalPng);

            // 3. 临界区持锁：旧写者持有 SessionId1.lock 时，切点拒绝继续。
            using (var held = new FileStream(Path.Combine(dir, $"{SessionId1}.lock"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                var lockEx = Assert.Throws<StorageContractException>(() =>
                    LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                        dir, "mig-001", [SessionId1, SessionId2], expectedFps));
                Assert.That(lockEx!.Category, Is.EqualTo(StorageErrorCategory.LockConflictOrBusy));
            }

            // 4. 切换前来源发生变化 -> 拒绝切换！
            await File.AppendAllTextAsync(s1Jsonl, "{\"late-write\":true}\n");
            var driftBeforeCutoverEx = Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1, SessionId2], expectedFps));
            Assert.That(driftBeforeCutoverEx!.Category, Is.EqualTo(StorageErrorCategory.IdentityOrOwnershipConflict));
            // 恢复原内容以继续后续测试。
            await File.WriteAllTextAsync(s1Jsonl, "{\"s\":1}\n");

            // 5. 部分归档失败后可安全重试续作；但若已归档副本被替换则拒绝续作！
            Assert.Throws<IOException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1, SessionId2], expectedFps,
                    injectArchiveFailureForSession : sid => { if (sid == SessionId2) throw new IOException("disk hiccup"); }));
            Assert.That(File.Exists(s1Jsonl), Is.False);
            Assert.That(File.Exists(s2Jsonl), Is.True);

            var archivedS1 = Path.Combine(dir, LegacyClientProtectionContract.LegacyArchiveDirName, "mig-001",
                                          $"{SessionId1}{SessionStoreWriter.LogFileSuffix}");
            await File.WriteAllTextAsync(archivedS1, "{\"tampered\":true}\n");
            Assert.Throws<StorageContractException>(() =>
                LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                    dir, "mig-001", [SessionId1, SessionId2], expectedFps));
            await File.WriteAllTextAsync(archivedS1, "{\"s\":1}\n");

            var baseline = LegacyClientProtectionContract.QuarantineMigratedSourcesAndCaptureSnapshot(
                dir, "mig-001", [SessionId1, SessionId2], expectedFps);
            Assert.That(File.Exists(s2Jsonl), Is.False);
            Assert.That(Directory.Exists(s1ImgDir), Is.False);
            Assert.That(Directory.Exists(s2ImgDir), Is.False);
            Assert.That(File.Exists(Path.Combine(dir, LegacyClientProtectionContract.LegacyArchiveDirName, "mig-001", "images",
                                                 $"{SessionId1}.images", $"{AttId1}.original")), Is.True);
            Assert.That(LegacyClientProtectionContract.DetectLegacyDrift(dir, baseline).HasDrift, Is.False);

            // 6. 模拟 G0 重建 .images 目录并向其内部新增/修改文件 -> 递归漂移检测必须发现具体文件路径！
            var rogueImgDir = Path.Combine(dir, "77777777777777777777777777777777.images");
            Directory.CreateDirectory(rogueImgDir);
            var rogueImgFile = Path.Combine(rogueImgDir, $"{AttId1}.original");
            await File.WriteAllBytesAsync(rogueImgFile, MinimalPng);

            var drift1 = LegacyClientProtectionContract.DetectLegacyDrift(dir, baseline);
            Assert.That(drift1.HasDrift, Is.True);
            Assert.That(drift1.UnexpectedOrModifiedPaths, Does.Contain($"77777777777777777777777777777777.images/{AttId1}.original"));

            // 将含 .images 的目录作为新基线，验证修改已有 .images 目录内部文件也能被精确检测（非仅 "dir"）。
            var snapWithImgDir = LegacyClientProtectionContract.CaptureLegacyRootSnapshot(dir);
            await File.WriteAllBytesAsync(rogueImgFile, MinimalPng2);
            var drift2 = LegacyClientProtectionContract.DetectLegacyDrift(dir, snapWithImgDir);
            Assert.That(drift2.HasDrift, Is.True);
            Assert.That(drift2.UnexpectedOrModifiedPaths, Does.Contain($"77777777777777777777777777777777.images/{AttId1}.original"));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task R1ACompatibility_StateMachineReceiptsAlignWithR1BSqliteCommitBatch()
    {
        var dir = CreateTempDir("r1a-compat");
        try
        {
            var v2 = new SessionStoreDatabase(dir);
            await v2.InitializeAsync(CancellationToken.None);
            using var conn = R1BSchemaContract.OpenConfiguredConnection(v2.DatabasePath, enableWal : true);
            R1BSchemaContract.UpgradeV2ToV3(conn);

            var sm = new ReferenceContractStateMachine();
            var r1aInit = sm.Commit(new ContractCommitRequest(SessionId1, "c-init", [
                new SessionCreatedEvent(SessionId1, @"C:\ws", "model-a"),
                new TurnCreatedEvent("t1", "hi"),
                new RunStartedEvent("t1", "r1", 1)
            ]));

            R1BSchemaContract.ExecuteNonQuery(conn, $"""
                INSERT INTO session (
                    session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
                ) VALUES ('{SessionId1}', 'C:\ws', 'model-a', 1000, 1000, 1000);
                """);
            var r1bInit = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionId1, "c-init", 3, "init-payload", 1000);
            Assert.That(r1bInit.CommitPosition, Is.EqualTo(r1aInit.CommitPosition));
            Assert.That(r1bInit.WasIdempotentReplay, Is.EqualTo(r1aInit.WasIdempotentReplay));

            var r1aReplay = sm.Commit(new ContractCommitRequest(SessionId1, "c-init", [
                new SessionCreatedEvent(SessionId1, @"C:\ws", "model-a"),
                new TurnCreatedEvent("t1", "hi"),
                new RunStartedEvent("t1", "r1", 1)
            ]));
            var r1bReplay = R1BSchemaContract.SeedTestLifecycleBatch(conn, SessionId1, "c-init", 3, "init-payload", 1001);
            Assert.That(r1bReplay.CommitPosition, Is.EqualTo(r1aReplay.CommitPosition));
            Assert.That(r1bReplay.WasIdempotentReplay, Is.True);
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }
}
