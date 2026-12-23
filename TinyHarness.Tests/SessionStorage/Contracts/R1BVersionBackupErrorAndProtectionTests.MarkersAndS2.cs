using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

public sealed partial class R1BVersionBackupErrorAndProtectionTests
{
    private static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    [Test]
    public async Task Round3_P1_02_RealProductionV1Marker_S2S3Compatibility_S7Rejection_AndFrozenV2RoundTrip()
    {
        var root     = CreateTempDir("prod-v1-v2");
        var storeDir = Path.Combine(root, "store");
        Directory.CreateDirectory(storeDir);

        try
        {
            // A. 使用真实生产 SessionStoreMigration.MigrateAsync 在独立临时目录生成真实合法 v1 标记与 v2 业务库。
            var orgMig = await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(storeDir), CancellationToken.None);
            var prodMarkerRead = await SessionStoreMigration.ReadMarkerAsync(storeDir, CancellationToken.None);
            Assert.That(prodMarkerRead.Status, Is.EqualTo(SessionStoreMarkerReadStatus.Present));
            Assert.That(prodMarkerRead.Marker, Is.Not.Null);
            Assert.That(prodMarkerRead.Marker!.IsComplete, Is.True);

            var v1Raw = await File.ReadAllBytesAsync(SessionStoreMigration.MarkerPathFor(storeDir));
            var v1Text = Encoding.UTF8.GetString(v1Raw);
            // 核实真实生产 JSON 使用 camelCase、batches，且不含 IsComplete 属性。
            Assert.That(v1Text, Does.Contain("\"schema\""));
            Assert.That(v1Text, Does.Contain("\"migrationId\""));
            Assert.That(v1Text, Does.Contain("\"batches\""));
            Assert.That(v1Text, Does.Not.Contain("isComplete").IgnoreCase);

            var dbPath = SessionStoreDatabase.PathFor(storeDir);
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true))
                R1BSchemaContract.UpgradeV2ToV3(conn);

            // A1. S2（dbCutover=None, 真实生产 v1 标记, 无正文标记）-> 仅分类为 OrganizationOnly，默认完整会话恢复入口拒绝，仅显式组织库用途校验通过！
            var s2Backup   = Path.Combine(root, "bkp-s2");
            var s2Manifest = CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, s2Backup, true);
            Assert.That(s2Manifest.BackupKind, Is.EqualTo(BackupKind.OrganizationOnly.ToString()));
            Assert.That(s2Manifest.OrganizationMigrationId, Is.EqualTo(orgMig.MigrationId));
            Assert.That(s2Manifest.ContentMigrationId, Is.Null);
            var s2RefuseFull = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(s2Backup, orgMig.StoreIdentity));
            Assert.That(s2RefuseFull!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));
            var s2Verified = CompleteBackupV2Contract.VerifyForPurpose(s2Backup, orgMig.StoreIdentity, BackupKind.OrganizationOnly);
            Assert.That(s2Verified.OrganizationMigrationId, Is.EqualTo(orgMig.MigrationId));

            // E. 组织迁移与正文迁移拥有不同的历史 32-hex 身份。
            var contentMigId = "dddddddddddddddddddddddddddddddd";
            Assert.That(contentMigId, Is.Not.EqualTo(orgMig.MigrationId));
            var nowMs = DateTimeOffset.UtcNow.AddSeconds(5).ToUnixTimeMilliseconds();

            // A2. S3（dbCutover=Importing, 真实生产 v1 标记, contentMarker=Importing）-> 仅允许作为故障现场保全快照！
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true))
            {
                R1BSchemaContract.ExecuteNonQuery(conn, $"""
                    UPDATE store_meta SET value = 'Importing' WHERE key = '{R1BSchemaContract.ContentCutoverStateKey}';
                    INSERT INTO store_meta (key, value) VALUES ('{R1BSchemaContract.ContentMigrationIdKey}', '{contentMigId}');
                    """);
            }
            var contentMarkerPath = Path.Combine(storeDir, CompleteBackupV2Contract.ContentAuthorityMarkerFileName);
            await File.WriteAllBytesAsync(contentMarkerPath, R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = contentMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Importing",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowMs - 1000,
                UpdatedUtcMs            = nowMs
            }));

            var s3Backup   = Path.Combine(root, "bkp-s3");
            var s3Manifest = CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, s3Backup, true);
            Assert.That(s3Manifest.BackupKind, Is.EqualTo(BackupKind.FaultPreservationSnapshot.ToString()));
            // 默认正常恢复必须拒绝中间态/故障现场备份！
            var refuseNormal = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(s3Backup, orgMig.StoreIdentity));
            Assert.That(refuseNormal!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));
            // 显式允许故障现场快照核验时通过。
            var s3Diag = CompleteBackupV2Contract.VerifyForPurpose(s3Backup, orgMig.StoreIdentity, BackupKind.FaultPreservationSnapshot);
            Assert.That(s3Diag.ContentMigrationId, Is.EqualTo(contentMigId));

            // A3. S7 阶段仍使用 v1 组织标记 -> 必须拒绝（S7 要求 v2 阻断 G1 旧客户端）！
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true))
            {
                R1BSchemaContract.ExecuteNonQuery(conn,
                    $"UPDATE store_meta SET value = 'Completed' WHERE key = '{R1BSchemaContract.ContentCutoverStateKey}';");
            }
            await File.WriteAllBytesAsync(contentMarkerPath, R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = contentMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Completed",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowMs - 1000,
                UpdatedUtcMs            = nowMs
            }));
            var s7WithV1Ex = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, Path.Combine(root, "bkp-s7-v1"), true));
            Assert.That(s7WithV1Ex!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            // D. 冻结 v2 组织标记往返（保留原 v1 三批次指纹 + 独立正文迁移身份 + 阻断真实生产 SessionStoreAuthority）。
            var v2Doc   = R1BMarkerProtocol.PromoteV1ToV2(prodMarkerRead.Marker!, contentMigId, DateTimeOffset.FromUnixTimeMilliseconds(nowMs));
            var v2Bytes = R1BMarkerProtocol.SerializeOrgMarkerV2(v2Doc);
            var parsedV2 = R1BMarkerProtocol.ParseAndValidateOrgMarkerV2(v2Bytes, orgMig.StoreIdentity);
            Assert.That(parsedV2.ProtocolVersion, Is.EqualTo(2));
            Assert.That(parsedV2.MigrationId, Is.EqualTo(orgMig.MigrationId));
            Assert.That(parsedV2.UpgradedForContentMigrationId, Is.EqualTo(contentMigId));
            Assert.That(parsedV2.IsComplete, Is.True);
            foreach (var batch in SessionStoreMigrationMarker.BatchOrder)
                Assert.That(parsedV2.SourceFingerprints[batch], Is.EqualTo(prodMarkerRead.Marker!.SourceFingerprints[batch]));

            await File.WriteAllBytesAsync(SessionStoreMigration.MarkerPathFor(storeDir), v2Bytes);
            // 真实生产 G1 SessionStoreAuthority 面对冻结 v2 标记必须返回 Blocked。
            var g1Block = await SessionStoreAuthority.ResolveAsync(storeDir, CancellationToken.None);
            Assert.That(g1Block.Mode, Is.EqualTo(SessionStoreMode.Blocked));

            // S7（v2 组织标记 + Completed 正文标记 + 不同 org/content 迁移身份）-> 完整备份与恢复全部通过！
            var s7Backup   = Path.Combine(root, "bkp-s7");
            var s7Manifest = CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, s7Backup, true);
            Assert.That(s7Manifest.BackupKind, Is.EqualTo(BackupKind.AuthoritativeRestorable.ToString()));
            var s7Verified = CompleteBackupV2Contract.VerifyForRestore(s7Backup, orgMig.StoreIdentity);
            Assert.That(s7Verified.OrganizationMigrationId, Is.EqualTo(orgMig.MigrationId));
            Assert.That(s7Verified.ContentMigrationId, Is.EqualTo(contentMigId));
        }
        finally
        {
            Directory.Delete(root, recursive : true);
        }
    }

    [Test]
    public void Round3_P1_02_MarkerJsonValidation_RejectsIncompleteBatchesMissingBatchesUnknownVersionAndMalformedJson()
    {
        var dir = CreateTempDir("marker-json-neg");
        try
        {
            const string orgId     = "11111111111111111111111111111111";
            const string contentId = "22222222222222222222222222222222";

            // B. 有效 JSON 但组织迁移批次未完成（v1 与 v2 均拒绝）。
            var pendingV1Json = $$"""
                {
                  "schema": "tinyharness.session-store-migration/1",
                  "migrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000,
                  "batches": {
                    "organizationState": { "state": "switched", "sourceFingerprint": "fp1" },
                    "projectCatalog": { "state": "switched", "sourceFingerprint": "fp2" },
                    "sessionPlacement": { "state": "pending", "sourceFingerprint": null }
                  },
                  "lastError": null
                }
                """;
            File.WriteAllText(SessionStoreMigration.MarkerPathFor(dir), pendingV1Json);
            var pendingV1Ex = Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ReadAndValidateOrgMarkerFromDirectory(dir, Encoding.UTF8.GetBytes(pendingV1Json), StoreIdA));
            Assert.That(pendingV1Ex!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            var pendingV2Json = $$"""
                {
                  "schema": "tinyharness.session-store-migration/2",
                  "migrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000,
                  "batches": {
                    "organizationState": { "state": "switched", "sourceFingerprint": "fp1" },
                    "projectCatalog": { "state": "switched", "sourceFingerprint": "fp2" },
                    "sessionPlacement": { "state": "pending", "sourceFingerprint": null }
                  },
                  "lastError": null,
                  "upgradedForContentMigrationId": "{{contentId}}",
                  "upgradedUtcMs": 1700000002000
                }
                """;
            var pendingV2Ex = Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateOrgMarkerV2(Encoding.UTF8.GetBytes(pendingV2Json), StoreIdA));
            Assert.That(pendingV2Ex!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            // C1. 必要批次缺失（缺少 projectCatalog）。
            var missingBatchV2 = $$"""
                {
                  "schema": "tinyharness.session-store-migration/2",
                  "migrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000,
                  "batches": {
                    "organizationState": { "state": "switched", "sourceFingerprint": "fp1" },
                    "sessionPlacement": { "state": "switched", "sourceFingerprint": "fp3" }
                  },
                  "lastError": null,
                  "upgradedForContentMigrationId": "{{contentId}}",
                  "upgradedUtcMs": 1700000002000
                }
                """;
            Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateOrgMarkerV2(Encoding.UTF8.GetBytes(missingBatchV2), StoreIdA));

            // C2. 来源状态不一致（switched 但无 sourceFingerprint）。
            var missingFpV2 = $$"""
                {
                  "schema": "tinyharness.session-store-migration/2",
                  "migrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000,
                  "batches": {
                    "organizationState": { "state": "switched", "sourceFingerprint": "fp1" },
                    "projectCatalog": { "state": "switched", "sourceFingerprint": null },
                    "sessionPlacement": { "state": "switched", "sourceFingerprint": "fp3" }
                  },
                  "lastError": null,
                  "upgradedForContentMigrationId": "{{contentId}}",
                  "upgradedUtcMs": 1700000002000
                }
                """;
            Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateOrgMarkerV2(Encoding.UTF8.GetBytes(missingFpV2), StoreIdA));

            // C3. 未知版本 schema -> UnsupportedVersion。
            var unknownVerJson = $$"""{"schema":"tinyharness.session-store-migration/99","migrationId":"{{orgId}}"}""";
            var unknownEx = Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ReadAndValidateOrgMarkerFromDirectory(dir, Encoding.UTF8.GetBytes(unknownVerJson), StoreIdA));
            Assert.That(unknownEx!.Category, Is.EqualTo(StorageErrorCategory.UnsupportedVersion));

            // C4. 重复属性 / 大小写错误（PascalCase） / 未知字段 / 错误类型 -> 全部拒绝。
            var dupPropContent = $$"""
                {
                  "schema": "tinyharness.session-content-authority/1",
                  "contentMigrationId": "{{contentId}}",
                  "contentMigrationId": "{{orgId}}",
                  "organizationMigrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "state": "Completed",
                  "sqliteSchemaVersion": 3,
                  "contentFormatVersion": 1,
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000
                }
                """;
            Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateContentMarker(Encoding.UTF8.GetBytes(dupPropContent), StoreIdA, 3, 1));

            var wrongCaseContent = $$"""
                {
                  "schema": "tinyharness.session-content-authority/1",
                  "ContentMigrationId": "{{contentId}}",
                  "organizationMigrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "state": "Completed",
                  "sqliteSchemaVersion": 3,
                  "contentFormatVersion": 1,
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000
                }
                """;
            Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateContentMarker(Encoding.UTF8.GetBytes(wrongCaseContent), StoreIdA, 3, 1));

            var wrongTypeContent = $$"""
                {
                  "schema": "tinyharness.session-content-authority/1",
                  "contentMigrationId": "{{contentId}}",
                  "organizationMigrationId": "{{orgId}}",
                  "storeIdentity": "{{StoreIdA}}",
                  "state": "Completed",
                  "sqliteSchemaVersion": "3",
                  "contentFormatVersion": 1,
                  "startedUtcMs": 1700000000000,
                  "updatedUtcMs": 1700000001000
                }
                """;
            Assert.Throws<StorageContractException>(() =>
                R1BMarkerProtocol.ParseAndValidateContentMarker(Encoding.UTF8.GetBytes(wrongTypeContent), StoreIdA, 3, 1));
        }
        finally
        {
            Directory.Delete(dir, recursive : true);
        }
    }

    [Test]
    public async Task Round3_P1_02_HashConsistentSemanticConflicts_MissingManifestIdsSwappedMarkersAndIllegalStateMatrix()
    {
        var root      = CreateTempDir("semantic-conflicts");
        var storeDir  = Path.Combine(root, "store");
        var backupDir = Path.Combine(root, "backup-s7");
        Directory.CreateDirectory(storeDir);

        try
        {
            var orgMig       = await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(storeDir), CancellationToken.None);
            var v1Read       = await SessionStoreMigration.ReadMarkerAsync(storeDir, CancellationToken.None);
            var dbPath       = SessionStoreDatabase.PathFor(storeDir);
            var contentMigId = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
            var otherMigId   = "ffffffffffffffffffffffffffffffff";
            var nowUtc       = DateTimeOffset.UtcNow.AddSeconds(5);

            using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true))
            {
                R1BSchemaContract.UpgradeV2ToV3(conn);
                R1BSchemaContract.ExecuteNonQuery(conn, $"""
                    UPDATE store_meta SET value = 'Completed' WHERE key = '{R1BSchemaContract.ContentCutoverStateKey}';
                    INSERT INTO store_meta (key, value) VALUES ('{R1BSchemaContract.ContentMigrationIdKey}', '{contentMigId}');
                    """);
            }

            var v2Doc = R1BMarkerProtocol.PromoteV1ToV2(v1Read.Marker!, contentMigId, nowUtc);
            await File.WriteAllBytesAsync(SessionStoreMigration.MarkerPathFor(storeDir), R1BMarkerProtocol.SerializeOrgMarkerV2(v2Doc));
            var contentDoc = new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = contentMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Completed",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowUtc.ToUnixTimeMilliseconds() - 1000,
                UpdatedUtcMs            = nowUtc.ToUnixTimeMilliseconds()
            };
            await File.WriteAllBytesAsync(
                Path.Combine(storeDir, CompleteBackupV2Contract.ContentAuthorityMarkerFileName),
                R1BMarkerProtocol.SerializeContentMarker(contentDoc));

            var baselineManifest = CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, backupDir, true);
            var manifestPath     = Path.Combine(backupDir, CompleteBackupV2Contract.ManifestFileName);
            var orgBackupPath    = Path.Combine(backupDir, "markers", SessionStoreMigration.MarkerFileName);
            var cntBackupPath    = Path.Combine(backupDir, "markers", CompleteBackupV2Contract.ContentAuthorityMarkerFileName);
            var origManifestRaw  = await File.ReadAllBytesAsync(manifestPath);
            var origOrgRaw       = await File.ReadAllBytesAsync(orgBackupPath);
            var origCntRaw       = await File.ReadAllBytesAsync(cntBackupPath);

            // F. manifest 缺失必要迁移身份（OrganizationMigrationId=null 或 ContentMigrationId=null），且文件哈希全部自洽 -> 拒绝！
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with { OrganizationMigrationId = null }));
            var missingOrgIdEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(missingOrgIdEx!.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with { ContentMigrationId = null }));
            var missingCntIdEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(missingCntIdEx!.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));

            // G & I. 同一 Store 下将正文标记替换为另一迁移过程的标记，并同步更新 manifest SHA-256（外层哈希完全自洽）-> 内部语义校验拒绝！
            var foreignContentBytes = R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = otherMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Completed",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowUtc.ToUnixTimeMilliseconds() - 1000,
                UpdatedUtcMs            = nowUtc.ToUnixTimeMilliseconds()
            });
            await File.WriteAllBytesAsync(cntBackupPath, foreignContentBytes);
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with
                {
                    ContentMigrationId           = otherMigId,
                    ContentAuthorityMarkerSha256 = Sha256Hex(foreignContentBytes)
                }));
            var swappedContentEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(swappedContentEx!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));
            Assert.That(swappedContentEx.Message, Does.Contain("content_migration_id"));

            // 还原正文标记，改为替换组织标记为同 Store 下另一迁移过程的标记，且同步更新 manifest SHA-256 与 OrganizationMigrationId（外层哈希自洽）-> 拒绝！
            await File.WriteAllBytesAsync(cntBackupPath, origCntRaw);
            var foreignOrgDoc = R1BMarkerProtocol.PromoteV1ToV2(v1Read.Marker! with { MigrationId = otherMigId }, contentMigId, nowUtc);
            var foreignOrgBytes = R1BMarkerProtocol.SerializeOrgMarkerV2(foreignOrgDoc);
            await File.WriteAllBytesAsync(orgBackupPath, foreignOrgBytes);
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with
                {
                    OrganizationMigrationId = otherMigId,
                    OrgMarkerSha256         = Sha256Hex(foreignOrgBytes)
                }));
            var swappedOrgEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(swappedOrgEx!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            // 还原基线，再测 H：自身哈希自洽但内部 DB/外部标记状态矛盾（DB=Completed 但外部标记=Importing -> 非法组合拒绝；DB=Completed 但外部标记=Switching -> 切点 C3 拒绝正常恢复）。
            await File.WriteAllBytesAsync(orgBackupPath, origOrgRaw);
            await File.WriteAllBytesAsync(cntBackupPath, origCntRaw);
            await File.WriteAllBytesAsync(manifestPath, origManifestRaw);

            var importingCntBytes = R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = contentMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Importing",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowUtc.ToUnixTimeMilliseconds() - 1000,
                UpdatedUtcMs            = nowUtc.ToUnixTimeMilliseconds()
            });
            await File.WriteAllBytesAsync(cntBackupPath, importingCntBytes);
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with
                {
                    BackupKind                   = BackupKind.FaultPreservationSnapshot.ToString(),
                    ContentAuthorityMarkerSha256 = Sha256Hex(importingCntBytes)
                }));
            var illegalMatrixEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForPurpose(backupDir, orgMig.StoreIdentity, BackupKind.FaultPreservationSnapshot));
            Assert.That(illegalMatrixEx!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            // 合法切点 C3（DB=Completed + Ext=Switching，哈希自洽）：正常恢复拒绝，故障保全校验通过！
            var switchingCntBytes = R1BMarkerProtocol.SerializeContentMarker(new ContentAuthorityMarkerDocument
            {
                Schema                  = ContentAuthorityMarkerDocument.CurrentSchema,
                ContentMigrationId      = contentMigId,
                OrganizationMigrationId = orgMig.MigrationId,
                StoreIdentity           = orgMig.StoreIdentity,
                State                   = "Switching",
                SqliteSchemaVersion     = 3,
                ContentFormatVersion    = 1,
                StartedUtcMs            = nowUtc.ToUnixTimeMilliseconds() - 1000,
                UpdatedUtcMs            = nowUtc.ToUnixTimeMilliseconds()
            });
            await File.WriteAllBytesAsync(cntBackupPath, switchingCntBytes);
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                baselineManifest with
                {
                    BackupKind                   = BackupKind.FaultPreservationSnapshot.ToString(),
                    ContentAuthorityMarkerSha256 = Sha256Hex(switchingCntBytes)
                }));
            Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            var c3Diag = CompleteBackupV2Contract.VerifyForPurpose(backupDir, orgMig.StoreIdentity, BackupKind.FaultPreservationSnapshot);
            Assert.That(c3Diag.BackupKind, Is.EqualTo(BackupKind.FaultPreservationSnapshot.ToString()));
        }
        finally
        {
            Directory.Delete(root, recursive : true);
        }
    }

    [Test]
    public async Task Round4_P1_S2OrganizationOnlyBackup_WithLegacyJsonlAndImages_RefusesFullRestoreEvenIfManifestTampered()
    {
        var root      = CreateTempDir("s2-org-only");
        var storeDir  = Path.Combine(root, "store");
        var backupDir = Path.Combine(root, "bkp-s2-org-only");
        var verifyDir = Path.Combine(root, "isolated-verify");
        Directory.CreateDirectory(storeDir);

        try
        {
            // 1. 在测试目录放置具有代表性的旧会话 JSONL 与旧 .images 目录，并用真实生产代码建立 S2 组织迁移状态。
            var legacyJsonl  = Path.Combine(storeDir, $"{SessionId1}{SessionStoreWriter.LogFileSuffix}");
            var legacyImgDir = Path.Combine(storeDir, $"{SessionId1}.images");
            Directory.CreateDirectory(legacyImgDir);
            await File.WriteAllTextAsync(legacyJsonl, "{\"kind\":\"identity\",\"sessionId\":\"" + SessionId1 + "\"}\n");
            await File.WriteAllBytesAsync(Path.Combine(legacyImgDir, $"{AttId1}.original"), MinimalPng);

            var orgMig = await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(storeDir), CancellationToken.None);
            var dbPath = SessionStoreDatabase.PathFor(storeDir);
            using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbPath, enableWal : true))
                R1BSchemaContract.UpgradeV2ToV3(conn);

            // 2. 创建当前 S2 组织库备份（不含旧 JSONL 与旧图片），验证其明确分类为 OrganizationOnly。
            var manifest = CompleteBackupV2Contract.CreateBackup(storeDir, dbPath, backupDir, hasExclusiveLeaseAndFrozenWrites : true);
            Assert.That(manifest.BackupKind, Is.EqualTo(BackupKind.OrganizationOnly.ToString()));
            Assert.That(manifest.OrganizationMigrationId, Is.EqualTo(orgMig.MigrationId));
            Assert.That(manifest.ContentMigrationId, Is.Null);
            Assert.That(File.Exists(Path.Combine(backupDir, $"{SessionId1}{SessionStoreWriter.LogFileSuffix}")), Is.False);

            // 3. 组织数据库及真实生产 v1 标记自身通过显式 OrganizationOnly 用途校验。
            var orgVerified = CompleteBackupV2Contract.VerifyForPurpose(backupDir, orgMig.StoreIdentity, BackupKind.OrganizationOnly, verifyDir);
            Assert.That(orgVerified.BackupKind, Is.EqualTo(BackupKind.OrganizationOnly.ToString()));

            // 4. 默认完整会话恢复入口与故障保全入口均必须拒绝 S2 OrganizationOnly 备份。
            var refuseFull = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(refuseFull!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            var refuseFault = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForPurpose(backupDir, orgMig.StoreIdentity, BackupKind.FaultPreservationSnapshot));
            Assert.That(refuseFault!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));

            // 5. 即使篡改 manifest.BackupKind 为 AuthoritativeRestorable，校验入口仍必须依据实际库与标记重新判定并拒绝！
            var manifestPath = Path.Combine(backupDir, CompleteBackupV2Contract.ManifestFileName);
            await File.WriteAllBytesAsync(manifestPath, R1BMarkerProtocol.SerializeBackupManifest(
                manifest with { BackupKind = BackupKind.AuthoritativeRestorable.ToString() }));
            var tamperedEx = Assert.Throws<StorageContractException>(() =>
                CompleteBackupV2Contract.VerifyForRestore(backupDir, orgMig.StoreIdentity));
            Assert.That(tamperedEx!.Category, Is.EqualTo(StorageErrorCategory.InconsistentMigrationState));
        }
        finally
        {
            Directory.Delete(root, recursive : true);
        }
    }
}
