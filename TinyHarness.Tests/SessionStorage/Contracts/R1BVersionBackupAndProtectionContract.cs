using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         R1-B 完整备份与隔离目录恢复验证契约：调用方必须显式声明测试侧冻结写入前提（不替代真实跨进程租约验收），
///         使用真实 SQLite 在线备份 API 捕获 WAL 未 checkpoint 提交，以备份库内 <c>session_attachment</c> 活跃行为权威来源
///         校验规范路径与原件哈希，解析并校验组织迁移标记与正文权威标记实际内容及 SHA-256；恢复验证执行深度 v3 结构、
///         标记内容解析一致性与 DB↔清单↔物理文件 1:1 双向对账。
///     </para>
///     <para>
///         R1-B complete backup and isolated restore verification contract: requires an explicit freeze precondition
///         argument (test-side model, not a substitute for real cross-process lease verification), uses real SQLite
///         online BackupDatabase for WAL commits, validates canonical DB attachment paths and hashes, parses and
///         checksums both marker files, and performs deep v3 structure, marker-content, and DB↔manifest↔file reconciliation on verify.
///     </para>
/// </summary>
public static class CompleteBackupV2Contract
{
    public const string ManifestFileName = "backup-manifest.json";
    public const string ContentAuthorityMarkerFileName = "session-content-authority.json";

    public static CompleteBackupManifest CreateBackup(
        string storeDirectory,
        string sourceDbPath,
        string backupDirectory,
        bool   hasExclusiveLeaseAndFrozenWrites)
    {
        if (!hasExclusiveLeaseAndFrozenWrites)
            throw new StorageContractException(
                StorageErrorCategory.LockConflictOrBusy,
                "Complete backup requires an explicit exclusive-lease and frozen-write precondition.");

        if (Directory.Exists(backupDirectory) && Directory.EnumerateFileSystemEntries(backupDirectory).Any())
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Backup target '{backupDirectory}' already exists and is not empty.");

        Directory.CreateDirectory(backupDirectory);
        var backupDbPath = Path.Combine(backupDirectory, SessionStoreDatabase.DatabaseFileName);

        using (var source = R1BSchemaContract.OpenConfiguredConnection(sourceDbPath, enableWal : true))
        {
            var destCs = new SqliteConnectionStringBuilder
            {
                DataSource = backupDbPath,
                Mode       = SqliteOpenMode.ReadWriteCreate,
                Pooling    = false
            }.ToString();
            using var destination = new SqliteConnection(destCs);
            destination.Open();
            source.BackupDatabase(destination);
            destination.Close();
        }

        string  storeIdentity;
        int     schemaVersion;
        int     contentFormatVersion;
        string  dbCutoverState;
        string? dbOrgMigrationId;
        string? dbContentMigrationId;
        BackupCommitSummary   commitSummary;
        List<DbAttachmentRow> dbAttachments;

        using (var snapConn = R1BSchemaContract.OpenConfiguredConnection(backupDbPath, enableWal : false))
        {
            try
            {
                R1BSchemaContract.VerifyV3SchemaStructure(snapConn);
            }
            catch (InvalidOperationException ex)
            {
                throw new StorageContractException(StorageErrorCategory.DataCorruption, ex.Message, ex);
            }

            storeIdentity = R1BSchemaContract.ReadMetaString(snapConn, null, SessionStoreDatabase.StoreIdentityKey)
                         ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Missing store_identity.");
            AttachmentPathGuard.RequireValidHex32(storeIdentity, "store_identity");

            if (!int.TryParse(R1BSchemaContract.ReadMetaString(snapConn, null, SessionStoreDatabase.SchemaVersionKey), out schemaVersion) ||
                !int.TryParse(R1BSchemaContract.ReadMetaString(snapConn, null, R1BSchemaContract.ContentFormatVersionKey), out contentFormatVersion))
                throw new StorageContractException(StorageErrorCategory.DataCorruption, "Missing or invalid schema/content version metadata.");

            // 不允许缺失 content_cutover_state 时静默默认为 None。
            dbCutoverState = R1BSchemaContract.ReadMetaString(snapConn, null, R1BSchemaContract.ContentCutoverStateKey)
                          ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Missing required content_cutover_state metadata.");
            if (dbCutoverState is not ("None" or "Importing" or "Switching" or "Completed"))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   $"Invalid content_cutover_state '{dbCutoverState}'.");

            dbOrgMigrationId     = R1BSchemaContract.ReadMetaString(snapConn, null, R1BSchemaContract.OrgMigrationIdKey);
            dbContentMigrationId = R1BSchemaContract.ReadMetaString(snapConn, null, R1BSchemaContract.ContentMigrationIdKey);
            if (dbOrgMigrationId is not null)
                AttachmentPathGuard.RequireValidHex32(dbOrgMigrationId, R1BSchemaContract.OrgMigrationIdKey);
            if (dbContentMigrationId is not null)
                AttachmentPathGuard.RequireValidHex32(dbContentMigrationId, R1BSchemaContract.ContentMigrationIdKey);

            commitSummary = ReadCommitSummary(snapConn);
            dbAttachments = ReadActiveDbAttachments(snapConn);
        }

        // 核对每个 DB 附件行指向所属 (session_id, attachment_id) 的规范路径，防止跨会话路径指向。
        var manifestAttachments = new List<BackupAttachmentManifestEntry>(dbAttachments.Count);
        foreach (var row in dbAttachments)
        {
            AttachmentPathGuard.RequireValidHex32(row.SessionId, "session_id");
            AttachmentPathGuard.RequireValidHex32(row.AttachmentId, "attachment_id");
            var expectedStoreRel = Path.Combine("content-v2", "images", row.SessionId, $"{row.AttachmentId}.original");
            if (!string.Equals(row.RelativePath.Replace('/', '\\'), expectedStoreRel.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase))
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Database attachment ({row.SessionId}, {row.AttachmentId}) path '{row.RelativePath}' does not match canonical path '{expectedStoreRel}'.");

            var srcFile = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, row.RelativePath);
            if (!File.Exists(srcFile))
                throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                                   $"Authoritative attachment '{row.RelativePath}' is missing during backup.");

            var bytes = File.ReadAllBytes(srcFile);
            AttachmentPathGuard.ValidateImageFormatAndChecksum(row.MimeType, bytes, row.ByteLength, row.Sha256);

            var backupRel = Path.Combine("attachments", row.SessionId, $"{row.AttachmentId}.original");
            var destFile  = AttachmentPathGuard.ResolveContainedRelativePath(backupDirectory, backupRel);
            Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
            File.WriteAllBytes(destFile, bytes);

            manifestAttachments.Add(new BackupAttachmentManifestEntry(
                row.SessionId, row.AttachmentId, backupRel, row.MimeType, row.ByteLength, row.Sha256));
        }

        // 解析、校验并复制组织迁移标记（v1 经真实生产路径，v2 经冻结协议）与正文权威标记，分别记录独立迁移身份。
        var markersDir       = Path.Combine(backupDirectory, "markers");
        var orgMarkerSrc     = SessionStoreMigration.MarkerPathFor(storeDirectory);
        var contentMarkerSrc = Path.Combine(storeDirectory, ContentAuthorityMarkerFileName);

        string? orgMarkerSha     = null;
        string? contentMarkerSha = null;

        ValidatedOrgMigrationMarker? parsedOrg = null;
        if (File.Exists(orgMarkerSrc))
        {
            var raw = File.ReadAllBytes(orgMarkerSrc);
            parsedOrg    = R1BMarkerProtocol.ReadAndValidateOrgMarkerFromDirectory(storeDirectory, raw, storeIdentity);
            orgMarkerSha = Convert.ToHexStringLower(SHA256.HashData(raw));
            Directory.CreateDirectory(markersDir);
            File.WriteAllBytes(Path.Combine(markersDir, SessionStoreMigration.MarkerFileName), raw);
        }

        ValidatedContentAuthorityMarker? parsedContent = null;
        if (File.Exists(contentMarkerSrc))
        {
            var raw = File.ReadAllBytes(contentMarkerSrc);
            parsedContent    = R1BMarkerProtocol.ParseAndValidateContentMarker(raw, storeIdentity, schemaVersion, contentFormatVersion);
            contentMarkerSha = Convert.ToHexStringLower(SHA256.HashData(raw));
            Directory.CreateDirectory(markersDir);
            File.WriteAllBytes(Path.Combine(markersDir, ContentAuthorityMarkerFileName), raw);
        }

        var backupKind = ValidateAndClassifyBackupState(
            dbCutoverState, dbOrgMigrationId, dbContentMigrationId, parsedOrg, parsedContent);

        var dbBytes = File.ReadAllBytes(backupDbPath);
        var dbSha   = Convert.ToHexStringLower(SHA256.HashData(dbBytes));

        var manifest = new CompleteBackupManifest(
            CompleteBackupManifest.CurrentFormatVersion,
            backupKind.ToString(),
            storeIdentity,
            schemaVersion,
            contentFormatVersion,
            dbCutoverState,
            parsedOrg!.MigrationId,
            parsedContent?.ContentMigrationId,
            orgMarkerSha,
            contentMarkerSha,
            DateTimeOffset.UtcNow,
            dbSha,
            dbBytes.Length,
            commitSummary,
            manifestAttachments);

        File.WriteAllBytes(Path.Combine(backupDirectory, ManifestFileName),
                           R1BMarkerProtocol.SerializeBackupManifest(manifest));
        return manifest;
    }

    /// <summary>
    ///     <para>
    ///         完整会话权威恢复前校验入口：严格要求备份用途为 <see cref="BackupKind.AuthoritativeRestorable" />（S7），
    ///         明确拒绝仅组织数据库备份（<see cref="BackupKind.OrganizationOnly" />，S2）与故障现场保全快照
    ///         （<see cref="BackupKind.FaultPreservationSnapshot" />，S3～S5）。
    ///     </para>
    ///     <para>
    ///         Full authoritative session-restore verification entry: strictly requires <see cref="BackupKind.AuthoritativeRestorable" />
    ///         (S7) and rejects <see cref="BackupKind.OrganizationOnly" /> (S2) and <see cref="BackupKind.FaultPreservationSnapshot" /> (S3–S5).
    ///     </para>
    /// </summary>
    public static CompleteBackupManifest VerifyForRestore(
        string  backupDirectory,
        string  expectedStoreIdentity,
        string? isolatedVerifyDir = null) =>
        VerifyForPurpose(backupDirectory, expectedStoreIdentity, BackupKind.AuthoritativeRestorable, isolatedVerifyDir);

    /// <summary>
    ///     <para>
    ///         按显式校验用途在隔离目录中核验备份：核对清单、精确版本、库身份、SQLite 完整性/外键/深度 v3 结构、
    ///         提交摘要、两份标记的实际内容解析（v1 经真实生产路径，v2 经冻结协议）与独立迁移身份交叉校验、
    ///         实际状态推导出的 <see cref="BackupKind" /> 与清单声明及调用方显式 <paramref name="requiredKind" /> 完全一致，
    ///         以及 DB↔清单↔物理文件 1:1 双向对账。
    ///     </para>
    ///     <para>
    ///         Verifies a backup in isolation for an explicit <paramref name="requiredKind" />: checks manifest, exact
    ///         versions, identity, SQLite integrity/foreign-keys/deep v3 structure, commit summary, parsed marker
    ///         contents (v1 via production path, v2 via frozen schema) and independent migration-id cross-checks,
    ///         re-derived <see cref="BackupKind" /> matching both manifest and <paramref name="requiredKind" />, and
    ///         strict 1:1 DB↔manifest↔file reconciliation.
    ///     </para>
    /// </summary>
    public static CompleteBackupManifest VerifyForPurpose(
        string     backupDirectory,
        string     expectedStoreIdentity,
        BackupKind requiredKind,
        string?    isolatedVerifyDir = null)
    {
        if (!Enum.IsDefined(requiredKind))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Invalid required backup kind '{requiredKind}'.");
        AttachmentPathGuard.RequireValidHex32(expectedStoreIdentity, nameof(expectedStoreIdentity));
        var manifestPath = Path.Combine(backupDirectory, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Backup manifest is missing.");

        var manifest = R1BMarkerProtocol.DeserializeBackupManifest(File.ReadAllBytes(manifestPath));

        if (manifest.BackupFormatVersion != CompleteBackupManifest.CurrentFormatVersion)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               $"Unsupported backup format '{manifest.BackupFormatVersion}'.");

        if (!Enum.TryParse<BackupKind>(manifest.BackupKind, ignoreCase : false, out var declaredBackupKind) ||
            !Enum.IsDefined(declaredBackupKind))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Invalid backup kind '{manifest.BackupKind}'.");

        if (manifest.SqliteSchemaVersion != StorageAuthorityStateEvaluator.SupportedSqliteSchemaVersion ||
            manifest.SessionContentFormatVersion != StorageAuthorityStateEvaluator.SupportedContentFormatVersion)
            throw new StorageContractException(
                StorageErrorCategory.UnsupportedVersion,
                $"Unsupported backup schema/content version ({manifest.SqliteSchemaVersion}/{manifest.SessionContentFormatVersion}).");

        if (!string.Equals(manifest.StoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Backup identity '{manifest.StoreIdentity}' does not match expected store '{expectedStoreIdentity}'.");

        // manifest 缺失必要组织迁移身份时绝不允许绕过迁移身份校验。
        if (!AttachmentPathGuard.IsValidHex32(manifest.OrganizationMigrationId))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Backup manifest is missing a valid 32-hex organizationMigrationId.");

        var backupDbPath = Path.Combine(backupDirectory, SessionStoreDatabase.DatabaseFileName);
        if (!File.Exists(backupDbPath))
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Backup database file is missing.");

        var actualDbBytes = File.ReadAllBytes(backupDbPath);
        var actualDbSha   = Convert.ToHexStringLower(SHA256.HashData(actualDbBytes));
        if (actualDbBytes.Length != manifest.DbByteLength ||
            !string.Equals(actualDbSha, manifest.DbSha256, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Backup database file size or SHA-256 does not match manifest.");

        var dbToInspect = backupDbPath;
        if (isolatedVerifyDir is not null)
        {
            Directory.CreateDirectory(isolatedVerifyDir);
            dbToInspect = Path.Combine(isolatedVerifyDir, SessionStoreDatabase.DatabaseFileName);
            File.Copy(backupDbPath, dbToInspect, overwrite : true);
        }

        string?               dbOrgMigrationId;
        string?               dbContentMigrationId;
        List<DbAttachmentRow> dbAttachments;
        using (var conn = R1BSchemaContract.OpenConfiguredConnection(dbToInspect, enableWal : false))
        {
            using (var integrityCmd = conn.CreateCommand())
            {
                integrityCmd.CommandText = "PRAGMA integrity_check;";
                var integrity = integrityCmd.ExecuteScalar() as string;
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"Backup SQLite integrity_check failed: {integrity}.");
            }

            using (var fkCmd = conn.CreateCommand())
            {
                fkCmd.CommandText = "PRAGMA foreign_key_check;";
                using var fkReader = fkCmd.ExecuteReader();
                if (fkReader.Read())
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       "Backup SQLite foreign_key_check detected dangling references.");
            }

            try
            {
                R1BSchemaContract.VerifyV3SchemaStructure(conn);
            }
            catch (InvalidOperationException ex)
            {
                throw new StorageContractException(StorageErrorCategory.DataCorruption, ex.Message, ex);
            }

            var dbIdentity = R1BSchemaContract.ReadMetaString(conn, null, SessionStoreDatabase.StoreIdentityKey);
            var dbSchema   = R1BSchemaContract.ReadMetaString(conn, null, SessionStoreDatabase.SchemaVersionKey);
            var dbContent  = R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentFormatVersionKey);
            var dbCutover  = R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentCutoverStateKey)
                          ?? throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                "Backup database is missing required content_cutover_state metadata.");
            if (!string.Equals(dbIdentity, expectedStoreIdentity, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   "Database internal store_identity contradicts backup manifest.");
            if (dbSchema != manifest.SqliteSchemaVersion.ToString() ||
                dbContent != manifest.SessionContentFormatVersion.ToString() ||
                dbCutover != manifest.DbCutoverState)
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Database internal version or cutover state contradicts backup manifest.");

            dbOrgMigrationId     = R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.OrgMigrationIdKey);
            dbContentMigrationId = R1BSchemaContract.ReadMetaString(conn, null, R1BSchemaContract.ContentMigrationIdKey);
            if (dbOrgMigrationId is not null)
                AttachmentPathGuard.RequireValidHex32(dbOrgMigrationId, R1BSchemaContract.OrgMigrationIdKey);
            if (dbContentMigrationId is not null)
                AttachmentPathGuard.RequireValidHex32(dbContentMigrationId, R1BSchemaContract.ContentMigrationIdKey);

            var actualSummary = ReadCommitSummary(conn);
            if (actualSummary != manifest.CommitSummary)
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   "Database commit summary contradicts backup manifest.");

            dbAttachments = ReadActiveDbAttachments(conn);
        }

        // 实际读取、核对 SHA-256 并解析组织迁移标记与正文权威标记内容。
        var markersDir    = Path.Combine(backupDirectory, "markers");
        var orgBackupPath = Path.Combine(markersDir, SessionStoreMigration.MarkerFileName);
        if (string.IsNullOrWhiteSpace(manifest.OrgMarkerSha256))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Backup manifest is missing required organization migration marker checksum.");
        if (!File.Exists(orgBackupPath))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Declared organization migration marker snapshot is missing from backup.");

        var orgRaw = File.ReadAllBytes(orgBackupPath);
        var orgSha = Convert.ToHexStringLower(SHA256.HashData(orgRaw));
        if (!string.Equals(orgSha, manifest.OrgMarkerSha256, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Organization migration marker checksum does not match backup manifest.");

        var parsedOrg = R1BMarkerProtocol.ReadAndValidateOrgMarkerFromDirectory(markersDir, orgRaw, expectedStoreIdentity);
        if (!string.Equals(parsedOrg.MigrationId, manifest.OrganizationMigrationId, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Organization migration marker MigrationId contradicts manifest.organizationMigrationId.");
        if (dbOrgMigrationId is not null &&
            !string.Equals(dbOrgMigrationId, manifest.OrganizationMigrationId, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Database store_meta migration_id contradicts manifest.organizationMigrationId.");

        ValidatedContentAuthorityMarker? parsedContent     = null;
        var                              contentBackupPath = Path.Combine(markersDir, ContentAuthorityMarkerFileName);
        if (manifest.ContentAuthorityMarkerSha256 is not null)
        {
            if (!File.Exists(contentBackupPath))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   "Declared content authority marker snapshot is missing from backup.");
            if (!AttachmentPathGuard.IsValidHex32(manifest.ContentMigrationId))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   "Backup manifest declares a content authority marker but is missing a valid 32-hex contentMigrationId.");

            var contentRaw = File.ReadAllBytes(contentBackupPath);
            var contentSha = Convert.ToHexStringLower(SHA256.HashData(contentRaw));
            if (!string.Equals(contentSha, manifest.ContentAuthorityMarkerSha256, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   "Content authority marker checksum does not match backup manifest.");

            parsedContent = R1BMarkerProtocol.ParseAndValidateContentMarker(
                contentRaw, expectedStoreIdentity, manifest.SqliteSchemaVersion, manifest.SessionContentFormatVersion);
            if (!string.Equals(parsedContent.ContentMigrationId, manifest.ContentMigrationId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Content authority marker contentMigrationId contradicts manifest.contentMigrationId.");
            if (!string.Equals(parsedContent.OrganizationMigrationId, manifest.OrganizationMigrationId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Content authority marker organizationMigrationId contradicts manifest.organizationMigrationId.");
        }
        else
        {
            if (File.Exists(contentBackupPath))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   "Unexpected undeclared content authority marker file found in backup.");
            if (manifest.ContentMigrationId is not null)
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Backup manifest declares contentMigrationId without a content authority marker.");
        }

        if (dbContentMigrationId is not null &&
            !string.Equals(dbContentMigrationId, manifest.ContentMigrationId, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Database store_meta content_migration_id contradicts manifest.contentMigrationId.");

        var actualBackupKind = ValidateAndClassifyBackupState(
            manifest.DbCutoverState, dbOrgMigrationId, dbContentMigrationId, parsedOrg, parsedContent);
        if (declaredBackupKind != actualBackupKind)
            throw new StorageContractException(
                StorageErrorCategory.InconsistentMigrationState,
                $"Backup manifest declares kind '{declaredBackupKind}' but marker/DB state resolves to '{actualBackupKind}'.");

        if (actualBackupKind != requiredKind)
            throw new StorageContractException(
                StorageErrorCategory.InconsistentMigrationState,
                $"Backup is classified as '{actualBackupKind}' and cannot be verified/restored for required purpose '{requiredKind}'.");

        // 严格双向 1:1 对账：manifest 无重复、无多余、无缺失、无跨 Session 交换，且每个物理文件通过路径与哈希校验。
        var manifestByKey = new Dictionary<(string SessionId, string AttachmentId), BackupAttachmentManifestEntry>();
        foreach (var entry in manifest.Attachments)
        {
            AttachmentPathGuard.RequireValidHex32(entry.SessionId, "manifest.sessionId");
            AttachmentPathGuard.RequireValidHex32(entry.AttachmentId, "manifest.attachmentId");
            if (!manifestByKey.TryAdd((entry.SessionId, entry.AttachmentId), entry))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Duplicate attachment entry ({entry.SessionId}, {entry.AttachmentId}) in backup manifest.");
        }

        var dbByKey = dbAttachments.ToDictionary(r => (r.SessionId, r.AttachmentId));
        if (manifestByKey.Count != dbByKey.Count)
            throw new StorageContractException(
                StorageErrorCategory.DataCorruption,
                $"Backup attachment count mismatch: database has {dbByKey.Count} active row(s), manifest has {manifestByKey.Count}.");

        foreach (var (key, dbRow) in dbByKey)
        {
            if (!manifestByKey.TryGetValue(key, out var mEntry))
                throw new StorageContractException(
                    StorageErrorCategory.AttachmentMissingOrDamaged,
                    $"Database active attachment ({key.SessionId}, {key.AttachmentId}) is missing from backup manifest.");

            if (mEntry.MimeType != dbRow.MimeType ||
                mEntry.ByteLength != dbRow.ByteLength ||
                !string.Equals(mEntry.Sha256, dbRow.Sha256, StringComparison.Ordinal))
                throw new StorageContractException(
                    StorageErrorCategory.DataCorruption,
                    $"Backup manifest metadata for ({key.SessionId}, {key.AttachmentId}) contradicts database session_attachment.");

            var expectedRel = Path.Combine("attachments", key.SessionId, $"{key.AttachmentId}.original");
            if (!string.Equals(mEntry.RelativePath, expectedRel, StringComparison.Ordinal))
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Backup attachment path '{mEntry.RelativePath}' does not match canonical path '{expectedRel}'.");

            var attPath = AttachmentPathGuard.ResolveContainedRelativePath(backupDirectory, mEntry.RelativePath);
            if (!File.Exists(attPath))
                throw new StorageContractException(StorageErrorCategory.AttachmentMissingOrDamaged,
                                                   $"Backup attachment '{mEntry.RelativePath}' is missing.");

            var bytes = File.ReadAllBytes(attPath);
            AttachmentPathGuard.ValidateImageFormatAndChecksum(dbRow.MimeType, bytes, dbRow.ByteLength, dbRow.Sha256);
        }

        return manifest;
    }

    private static BackupKind ValidateAndClassifyBackupState(
        string                           dbCutoverState,
        string?                          dbOrgMigrationId,
        string?                          dbContentMigrationId,
        ValidatedOrgMigrationMarker?     orgMarker,
        ValidatedContentAuthorityMarker? contentMarker)
    {
        if (orgMarker is null || !orgMarker.IsComplete)
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "v3 store backup requires a completed organization migration marker.");

        if (dbOrgMigrationId is not null &&
            !string.Equals(dbOrgMigrationId, orgMarker.MigrationId, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Database store_meta migration_id does not match organization migration marker.");

        if (dbCutoverState != "None" && string.IsNullOrEmpty(dbContentMigrationId))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               $"Database cutover state '{dbCutoverState}' requires store_meta content_migration_id.");

        if (dbCutoverState == "None" && dbContentMigrationId is not null)
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Database cutover state is None but store_meta content_migration_id is present.");

        if (contentMarker is not null)
        {
            if (!string.Equals(contentMarker.OrganizationMigrationId, orgMarker.MigrationId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Content authority marker organizationMigrationId does not match organization marker.");

            if (dbContentMigrationId is not null &&
                !string.Equals(contentMarker.ContentMigrationId, dbContentMigrationId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "Content authority marker contentMigrationId does not match database store_meta content_migration_id.");

            if (orgMarker.ProtocolVersion == 2 &&
                !string.Equals(orgMarker.UpgradedForContentMigrationId, contentMarker.ContentMigrationId, StringComparison.Ordinal))
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   "v2 organization marker upgradedForContentMigrationId does not match content authority marker.");
        }

        return (dbCutoverState, orgMarker.ProtocolVersion, contentMarker?.State) switch
        {
            // S2: 组织已迁（v1），会话正文与旧图片仍在 JSONL/.images -> 仅组织数据库备份，不可当作完整会话权威备份恢复。
            ("None", 1, null) => BackupKind.OrganizationOnly,

            // S3: 正文导入中（允许外部 Importing + 内部 None/Importing，切点 C1）-> 仅可保全的故障现场快照。
            ("None", 1, "Importing")      => BackupKind.FaultPreservationSnapshot,
            ("Importing", 1, "Importing") => BackupKind.FaultPreservationSnapshot,

            // S4: 切换进行中（切点 C2）-> 仅可保全的故障现场快照。
            ("Importing", 1, "Switching") => BackupKind.FaultPreservationSnapshot,
            ("Switching", 1, "Switching") => BackupKind.FaultPreservationSnapshot,

            // S5: 库已完成但外部正文标记停在 Switching（切点 C3，组织标记可能为 v1 或已升 v2）-> 仅可保全的故障现场快照。
            ("Completed", 1 or 2, "Switching") => BackupKind.FaultPreservationSnapshot,

            // S7: 正常新权威（必须使用 v2 组织标记以阻断 G1 旧客户端）-> 可直接恢复为完整会话正常权威状态。
            ("Completed", 2, "Completed") => BackupKind.AuthoritativeRestorable,

            _ => throw new StorageContractException(
                StorageErrorCategory.InconsistentMigrationState,
                $"Illegal backup marker/database state combination: dbCutover='{dbCutoverState}', " +
                $"orgMarkerVersion='v{orgMarker.ProtocolVersion}', contentMarkerState='{contentMarker?.State ?? "(none)"}'.")
        };
    }

    private static BackupCommitSummary ReadCommitSummary(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM session),
                (SELECT COUNT(*) FROM commit_batch),
                COALESCE((SELECT MAX(commit_position) FROM commit_batch), 0);
            """;
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return new BackupCommitSummary(reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static List<DbAttachmentRow> ReadActiveDbAttachments(SqliteConnection conn)
    {
        var list = new List<DbAttachmentRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT session_id, attachment_id, relative_path, mime_type, byte_length, sha256
            FROM session_attachment
            WHERE state = 'active'
            ORDER BY session_id, attachment_id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new DbAttachmentRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt32(4), reader.GetString(5)));
        return list;
    }

    private sealed record DbAttachmentRow(
        string SessionId,
        string AttachmentId,
        string RelativePath,
        string MimeType,
        int    ByteLength,
        string Sha256);
}

/// <summary>
///     <para>旧根目录在切换时刻的基线快照，递归包含受监控旧 JSONL、旧 JSON 及 <c>*.images/</c> 内部全部文件指纹。</para>
///     <para>Baseline snapshot of legacy store root entries captured at cutover, recursively fingerprinting legacy JSONL, JSON, and all files inside <c>*.images/</c>.</para>
/// </summary>
public sealed record LegacyRootSnapshot(
    IReadOnlyDictionary<string, string> LegacyFileFingerprints);

/// <summary>
///     <para>旧来源漂移检测报告。</para>
///     <para>Report of legacy-source drift detected after cutover.</para>
/// </summary>
public sealed record LegacyDriftReport(
    bool                  HasDrift,
    IReadOnlyList<string> UnexpectedOrModifiedPaths);

/// <summary>
///     <para>
///         在切换临界区内持续持有已确认迁移会话的传统 <c>&lt;sessionId&gt;.lock</c> 独占句柄集合；
///         明确区分“瞬时探测”与“临界区持续持锁”。
///     </para>
///     <para>
///         Holds exclusive handles on legacy <c>&lt;sessionId&gt;.lock</c> files across the cutover critical section,
///         distinguishing sustained lock holding from a one-shot probe.
///     </para>
/// </summary>
public sealed class LegacySessionLockSet : IDisposable
{
    private readonly List<FileStream> _streams;

    internal LegacySessionLockSet(List<FileStream> streams) => _streams = streams;

    public void Dispose()
    {
        foreach (var stream in _streams) stream.Dispose();
        _streams.Clear();
    }
}

/// <summary>
///     <para>
///         R1-B 旧客户端误写保护契约：包含临界区传统 <c>&lt;sessionId&gt;.lock</c> 持锁、切换前来源指纹复核、
///         仅针对已确认迁移集合的旧 JSONL 与旧 <c>.images</c> 归档隔离（支持部分归档失败后安全重试）、
///         G1 阻断标记（<c>tinyharness.session-store-migration/2</c>）及 G0 递归漂移检测。
///     </para>
///     <para>
///         R1-B legacy client miswrite protection contract: cutover-window legacy <c>&lt;sessionId&gt;.lock</c> holding,
///         pre-cutover source fingerprint re-verification, selective archiving of confirmed migrated JSONL and
///         <c>.images</c> directories (resumable after partial failure), G1 blocking marker, and G0 recursive drift detection.
///     </para>
/// </summary>
public static class LegacyClientProtectionContract
{
    public const string LegacyArchiveDirName      = ".legacy-jsonl-archive";
    public const string BlockingOrgMarkerSchemaV2 = OrgMigrationMarkerV2Document.CurrentSchema;

    private static readonly string[] WatchedLegacyJsonFiles =
    [
        "projects.json",
        "archived-sessions.json",
        "pinned-items.json"
    ];

    /// <summary>
    ///     <para>
    ///         在切换临界区持续独占打开全部已迁移会话的传统 <c>&lt;sessionId&gt;.lock</c>；
    ///         若任一锁被旧写者持有则立即释放已获取句柄并抛出 <see cref="StorageErrorCategory.LockConflictOrBusy" />。
    ///     </para>
    ///     <para>
    ///         Acquires and holds exclusive <c>&lt;sessionId&gt;.lock</c> handles for all migrated sessions across the
    ///         cutover critical section, releasing acquired handles and throwing <see cref="StorageErrorCategory.LockConflictOrBusy" />
    ///         if any legacy writer holds a lock.
    ///     </para>
    /// </summary>
    public static LegacySessionLockSet AcquireLegacySessionLocks(string storeDirectory, IReadOnlyList<string> sessionIds)
    {
        var acquired = new List<FileStream>(sessionIds.Count);
        try
        {
            foreach (var sessionId in sessionIds)
            {
                AttachmentPathGuard.RequireValidHex32(sessionId, nameof(sessionId));
                var lockPath = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, $"{sessionId}.lock");
                try
                {
                    acquired.Add(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                }
                catch (IOException ex)
                {
                    throw new StorageContractException(
                        StorageErrorCategory.LockConflictOrBusy,
                        $"Active legacy writer holds lock '{lockPath}'; aborting cutover.", ex);
                }
            }

            return new LegacySessionLockSet(acquired);
        }
        catch
        {
            foreach (var stream in acquired) stream.Dispose();
            throw;
        }
    }

    public static void ValidateMigrationId(string migrationId)
    {
        if (string.IsNullOrWhiteSpace(migrationId) ||
            migrationId.Length > 64 ||
            !migrationId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new StorageContractException(
                StorageErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid migrationId '{migrationId ?? "(null)"}': must be 1..64 ASCII letters, digits, '-' or '_'.");
    }

    /// <summary>
    ///     <para>
    ///         在持有传统会话锁的切换临界区内：先校验 migrationId 与归档目录归属边界，再在移动任何文件前对
    ///         全部已确认迁移会话的 JSONL 与 .images/ 目录执行完整预期指纹预检（缺失指纹一律拒绝，不跳过），
    ///         最后仅归档已确认迁移集合（支持部分归档失败后安全续作）并采集递归基线快照。
    ///     </para>
    ///     <para>
    ///         Inside the legacy-locked cutover window: validates migrationId and archive containment, pre-verifies
    ///         complete expected fingerprints for both JSONL and .images/ of every migrated session before moving any
    ///         file (refusing missing fingerprints), selectively archives only the confirmed set (resumable after
    ///         partial failure), and captures a recursive baseline snapshot.
    ///     </para>
    /// </summary>
    public static LegacyRootSnapshot QuarantineMigratedSourcesAndCaptureSnapshot(
        string                              storeDirectory,
        string                              migrationId,
        IReadOnlyList<string>               migratedSessionIds,
        IReadOnlyDictionary<string, string> expectedSourceFingerprints,
        Action<string>?                     injectArchiveFailureForSession = null)
    {
        ValidateMigrationId(migrationId);
        using var locks = AcquireLegacySessionLocks(storeDirectory, migratedSessionIds);

        var archiveDir       = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, Path.Combine(LegacyArchiveDirName, migrationId));
        var archiveImagesDir = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, Path.Combine(LegacyArchiveDirName, migrationId, "images"));

        // 1. 移动任何文件前，先对整个已迁移集合执行完整 JSONL + .images 指纹预检（缺失预期指纹一律拒绝）。
        foreach (var sid in migratedSessionIds)
        {
            var jsonlName = $"{sid}{SessionStoreWriter.LogFileSuffix}";
            if (!expectedSourceFingerprints.TryGetValue(jsonlName, out var expectedJsonlFp))
                throw new StorageContractException(
                    StorageErrorCategory.DataCorruption,
                    $"Missing expected JSONL fingerprint for migrated session '{sid}'.");

            var liveJsonl = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, jsonlName);
            var archJsonl = Path.Combine(archiveDir, jsonlName);
            var hasLiveJsonl = File.Exists(liveJsonl);
            var hasArchJsonl = File.Exists(archJsonl);
            if (hasLiveJsonl && hasArchJsonl)
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Both live and archived JSONL exist for '{jsonlName}'.");
            if (!hasLiveJsonl && !hasArchJsonl)
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Expected legacy source '{jsonlName}' disappeared before cutover.");

            var activeJsonl = hasLiveJsonl ? liveJsonl : archJsonl;
            AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, activeJsonl);
            if (!string.Equals(ComputeFileSha256(activeJsonl), expectedJsonlFp, StringComparison.Ordinal))
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Legacy source '{jsonlName}' changed before or during cutover; refusing cutover.");

            // 完整复核该会话对应的 .images/ 目录（支持空目录、已有文件增删改及部分归档续作校验）。
            var imgPrefix  = $"{sid}.images/";
            var expectedImgs = expectedSourceFingerprints
                .Where(kv => kv.Key.StartsWith(imgPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

            var liveImgDir = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, $"{sid}.images");
            var archImgDir = Path.Combine(archiveImagesDir, $"{sid}.images");
            var hasLiveImg = Directory.Exists(liveImgDir);
            var hasArchImg = Directory.Exists(archImgDir);
            if (hasLiveImg && hasArchImg)
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Both live and archived image directories exist for '{sid}.images'.");

            var actualImgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (hasLiveImg || hasArchImg)
            {
                var activeImgDir = hasLiveImg ? liveImgDir : archImgDir;
                CollectImageDirectoryFingerprints(storeDirectory, activeImgDir, imgPrefix, actualImgs);
            }

            if (expectedImgs.Count != actualImgs.Count ||
                expectedImgs.Any(kv => !actualImgs.TryGetValue(kv.Key, out var actual) ||
                                       !string.Equals(actual, kv.Value, StringComparison.Ordinal)))
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Legacy image sources for session '{sid}' do not match expected fingerprints (added, deleted, missing fingerprint, or modified).");
        }

        // 2. 全部预检通过后，再逐会话归档已确认迁移集合中的 .session.jsonl 与 .images 目录（支持部分失败后幂等续作）。
        foreach (var sid in migratedSessionIds)
        {
            injectArchiveFailureForSession?.Invoke(sid);

            var jsonlName = $"{sid}{SessionStoreWriter.LogFileSuffix}";
            var liveJsonl = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, jsonlName);
            var archJsonl = Path.Combine(archiveDir, jsonlName);
            if (File.Exists(liveJsonl))
            {
                Directory.CreateDirectory(archiveDir);
                AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, archiveDir);
                File.Move(liveJsonl, archJsonl);
            }

            var imgDirName = $"{sid}.images";
            var liveImgDir = AttachmentPathGuard.ResolveContainedRelativePath(storeDirectory, imgDirName);
            var archImgDir = Path.Combine(archiveImagesDir, imgDirName);
            if (Directory.Exists(liveImgDir))
            {
                Directory.CreateDirectory(archiveImagesDir);
                AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, archiveImagesDir);
                Directory.Move(liveImgDir, archImgDir);
            }
        }

        return CaptureLegacyRootSnapshot(storeDirectory);
    }

    /// <summary>
    ///     <para>递归采集当前 store 根目录中受监控旧路径（.session.jsonl、旧 JSON 及 *.images 内部全部文件）的指纹集合，拒绝重解析点越界。</para>
    ///     <para>Recursively captures fingerprints of watched legacy paths (.session.jsonl, legacy JSON, and all files inside *.images) while rejecting reparse points.</para>
    /// </summary>
    public static LegacyRootSnapshot CaptureLegacyRootSnapshot(string storeDirectory)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(storeDirectory, "*" + SessionStoreWriter.LogFileSuffix))
        {
            AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, file);
            map[Path.GetFileName(file)] = ComputeFileSha256(file);
        }

        foreach (var name in WatchedLegacyJsonFiles)
        {
            var path = Path.Combine(storeDirectory, name);
            if (File.Exists(path))
            {
                AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, path);
                map[name] = ComputeFileSha256(path);
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(storeDirectory, "*.images"))
        {
            var dirName = Path.GetFileName(dir);
            CollectImageDirectoryFingerprints(storeDirectory, dir, dirName + "/", map);
        }

        return new LegacyRootSnapshot(map);
    }

    private static void CollectImageDirectoryFingerprints(
        string storeDirectory, string imageDirectory, string keyPrefix, IDictionary<string, string> target)
    {
        AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, imageDirectory);
        var files = Directory.EnumerateFiles(imageDirectory, "*", SearchOption.AllDirectories).ToArray();
        if (files.Length == 0)
        {
            target[keyPrefix] = "empty-dir";
            return;
        }

        foreach (var file in files)
        {
            AttachmentPathGuard.EnsureContainedAndNotReparse(storeDirectory, file);
            var relInside = Path.GetRelativePath(imageDirectory, file).Replace('\\', '/');
            target[keyPrefix + relInside] = ComputeFileSha256(file);
        }
    }

    /// <summary>
    ///     <para>检测切换后旧客户端（如 G0）是否在根目录重建 .session.jsonl/.images、改写旧 JSON 或改动 .images 内部文件。</para>
    ///     <para>Detects whether a legacy client recreated .session.jsonl/.images, modified legacy JSON, or altered files inside .images after cutover.</para>
    /// </summary>
    public static LegacyDriftReport DetectLegacyDrift(string storeDirectory, LegacyRootSnapshot baseline)
    {
        var current = CaptureLegacyRootSnapshot(storeDirectory);
        var drifted = new List<string>();

        foreach (var (name, fp) in current.LegacyFileFingerprints)
        {
            if (!baseline.LegacyFileFingerprints.TryGetValue(name, out var expected) ||
                !string.Equals(expected, fp, StringComparison.Ordinal))
                drifted.Add(name);
        }

        foreach (var name in baseline.LegacyFileFingerprints.Keys)
        {
            if (!current.LegacyFileFingerprints.ContainsKey(name))
                drifted.Add(name);
        }

        drifted.Sort(StringComparer.OrdinalIgnoreCase);
        return new LegacyDriftReport(drifted.Count > 0, drifted);
    }

    public static string ComputeFileSha256(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
