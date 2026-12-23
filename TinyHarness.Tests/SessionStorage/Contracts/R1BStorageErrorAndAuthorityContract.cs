using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;


/// <summary>
///     <para>R1-B 存储错误分类（涵盖 SQLite、文件系统、预算超限、迁移/版本、附件、游标、提交结果未知及取消三阶段）。</para>
///     <para>R1-B storage error categories covering SQLite, filesystem, budget overflow, migration/version, attachments, cursors, uncertain commits, and cancellation phases.</para>
/// </summary>
public enum StorageErrorCategory
{
    LockConflictOrBusy,
    ReadOnly,
    DiskFull,
    PathTooLong,
    AccessDenied,
    IoFailure,
    BudgetExceeded,
    DataCorruption,
    UnsupportedVersion,
    IdentityOrOwnershipConflict,
    InconsistentMigrationState,
    AttachmentMissingOrDamaged,
    StaleOrInvalidCursor,
    UncertainCommitOutcome,
    CancelledBeforeExecution,
    CancelledDuringExecution,
    CancelledAfterCommit
}

/// <summary>
///     <para>针对每类存储错误的确定性处理决策。</para>
///     <para>Deterministic handling policy for each storage error category.</para>
/// </summary>
public sealed record StorageErrorPolicy(
    StorageErrorCategory Category,
    bool                 AllowsRetry,
    bool                 RequiresIdempotentCommitId,
    bool                 AllowsContinuedReads,
    bool                 AllowsContinuedWrites,
    bool                 RequiresReconcileByCommitId,
    bool                 RequiresRelocation,
    bool                 RequiresExplicitRecovery,
    bool                 MustPreserveOriginalError,
    bool                 AllowsSilentFallbackToLegacy);

/// <summary>
///     <para>携带 R1-B 错误分类的结构化异常，始终保留原始内部异常。</para>
///     <para>Structured exception carrying an R1-B error category while preserving the original inner exception.</para>
/// </summary>
public sealed class StorageContractException(
    StorageErrorCategory category, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public StorageErrorCategory Category { get; } = category;
}

/// <summary>
///     <para>R1-B 存储错误分类器与决策矩阵，严禁静默降级、回退旧源或将取消等待误判为事务已回滚。</para>
///     <para>R1-B storage error classifier and policy matrix; forbids silent fallback or treating cancellation as rollback.</para>
/// </summary>
public static class StorageErrorClassifierContract
{
    public static StorageErrorCategory ClassifySqliteErrorCode(int sqliteErrorCode) =>
        sqliteErrorCode switch
        {
            3 or 23  => StorageErrorCategory.AccessDenied,
            5 or 6   => StorageErrorCategory.LockConflictOrBusy,
            8        => StorageErrorCategory.ReadOnly,
            11 or 26 => StorageErrorCategory.DataCorruption,
            13       => StorageErrorCategory.DiskFull,
            19       => StorageErrorCategory.IdentityOrOwnershipConflict,
            10 or 14 => StorageErrorCategory.IoFailure,
            _        => StorageErrorCategory.IoFailure
        };

    public static StorageErrorCategory ClassifyCancellation(CancellationPhase phase) =>
        phase switch
        {
            CancellationPhase.BeforeExecution => StorageErrorCategory.CancelledBeforeExecution,
            CancellationPhase.DuringExecution => StorageErrorCategory.CancelledDuringExecution,
            CancellationPhase.AfterCommit     => StorageErrorCategory.CancelledAfterCommit,
            _                                 => StorageErrorCategory.UncertainCommitOutcome
        };

    public static StorageErrorPolicy GetPolicy(StorageErrorCategory category) =>
        category switch
        {
            StorageErrorCategory.LockConflictOrBusy =>
                new(category, AllowsRetry : true, RequiresIdempotentCommitId : true, AllowsContinuedReads : true,
                    AllowsContinuedWrites : true, RequiresReconcileByCommitId : false, RequiresRelocation : false,
                    RequiresExplicitRecovery : false, MustPreserveOriginalError : true, AllowsSilentFallbackToLegacy : false),
            StorageErrorCategory.ReadOnly =>
                new(category, false, false, true, false, false, false, false, true, false),
            StorageErrorCategory.DiskFull =>
                new(category, false, false, true, false, false, false, false, true, false),
            StorageErrorCategory.PathTooLong =>
                new(category, false, false, false, false, false, false, false, true, false),
            StorageErrorCategory.AccessDenied =>
                new(category, false, false, false, false, false, false, false, true, false),
            StorageErrorCategory.IoFailure =>
                new(category, false, false, false, false, true, false, false, true, false),
            StorageErrorCategory.BudgetExceeded =>
                new(category, false, false, true, true, false, false, false, true, false),
            StorageErrorCategory.DataCorruption =>
                new(category, false, false, false, false, false, false, true, true, false),
            StorageErrorCategory.UnsupportedVersion =>
                new(category, false, false, false, false, false, false, true, true, false),
            StorageErrorCategory.IdentityOrOwnershipConflict =>
                new(category, false, false, false, false, false, false, true, true, false),
            StorageErrorCategory.InconsistentMigrationState =>
                new(category, false, false, false, false, false, false, true, true, false),
            StorageErrorCategory.AttachmentMissingOrDamaged =>
                new(category, false, false, true, false, false, false, true, true, false),
            StorageErrorCategory.StaleOrInvalidCursor =>
                new(category, false, false, true, false, false, true, false, true, false),
            StorageErrorCategory.UncertainCommitOutcome =>
                new(category, false, true, false, false, true, false, false, true, false),
            StorageErrorCategory.CancelledBeforeExecution =>
                new(category, true, false, true, true, false, false, false, true, false),
            StorageErrorCategory.CancelledDuringExecution =>
                new(category, false, true, false, false, true, false, false, true, false),
            StorageErrorCategory.CancelledAfterCommit =>
                new(category, false, false, true, true, false, false, false, true, false),
            _ => throw new ArgumentOutOfRangeException(nameof(category))
        };
}

public enum CancellationPhase
{
    BeforeExecution,
    DuringExecution,
    AfterCommit
}

/// <summary>
///     <para>会话正文迁移状态（独立于既有组织数据迁移状态）。</para>
///     <para>Session-content migration state, distinct from legacy organization migration state.</para>
/// </summary>
public enum ContentMigrationState
{
    NotStarted,
    Importing,
    Switching,
    Completed,
    Damaged
}

/// <summary>
///     <para>数据库内部切换状态。</para>
///     <para>Database-internal cutover state stored in store_meta.</para>
/// </summary>
public enum DbCutoverState
{
    None,
    Importing,
    Switching,
    Completed
}

/// <summary>
///     <para>综合评估后的存储权威模式（覆盖 S1～S9 与切点 C1～C5）。</para>
///     <para>Evaluated storage authority state covering S1 through S9 and fault cutpoints C1 through C5.</para>
/// </summary>
public enum EvaluatedAuthorityState
{
    S1_PureLegacy,
    S2_OrgMigratedContentInJsonl,
    S3_ContentImporting,
    S4_CutoverSwitching,
    S5_DbCompletedMarkerPending,
    S6_MarkerCompletedDbIncompleteOrMissing,
    S7_NewContentAuthoritative,
    S8_CutoverCompletedWithLegacyDrift,
    S9_BlockedDamagedOrUnsupported
}

/// <summary>
///     <para>评估存储版本、迁移与切换状态所需的输入快照；PostCutoverWriteCount 为 null 表示无法证明无切换后写入。</para>
///     <para>Input snapshot for evaluating storage version, migration, and cutover authority; null PostCutoverWriteCount means post-cutover writes cannot be proven zero.</para>
/// </summary>
public sealed record AuthorityEvaluationInput(
    SessionStoreMigrationStatus OrgMigrationStatus,
    ContentMigrationState       ExternalContentMarkerState,
    bool                        DatabaseExists,
    int?                        SqliteSchemaVersion,
    int?                        ContentFormatVersion,
    DbCutoverState              DbInternalCutoverState,
    string?                     MarkerStoreIdentity,
    string?                     DbStoreIdentity,
    bool                        LegacySourceModifiedAfterCutover = false,
    long?                       PostCutoverWriteCount            = null);

/// <summary>
///     <para>存储权威状态评估结果与允许操作集合。</para>
///     <para>Evaluated authority state and permitted operations.</para>
/// </summary>
public sealed record AuthorityEvaluationDecision(
    EvaluatedAuthorityState State,
    bool                    AllowsNormalRead,
    bool                    AllowsNormalWrite,
    bool                    UsesNewContentDb,
    bool                    AllowsMigrationResume,
    bool                    RequiresBackupRestoreOnly,
    bool                    AllowsPreCutoverUndo,
    bool                    RequiresPostCutoverBackupAndAuthToRollback,
    string                  DiagnosticReason);

/// <summary>
///     <para>
///         R1-B 版本、切换与故障切点状态机评估器：严格校验枚举合法性、精确版本前提、完整且匹配的 32 位十六进制
///         StoreIdentity、组织迁移前提及数据库存在性；任何缺失、矛盾或未知状态均拒绝进入正常读写。
///     </para>
///     <para>
///         R1-B version, cutover, and fault-cutpoint state evaluator: strictly validates enum values, exact version
///         preconditions, complete matching 32-hex StoreIdentity, organization migration prerequisites, and database
///         presence; any missing, contradictory, or unknown state refuses normal reads/writes.
///     </para>
/// </summary>
public static class StorageAuthorityStateEvaluator
{
    public const int SupportedOrgSqliteSchemaVersion = SessionStoreDatabase.CurrentSchemaVersion; // 2
    public const int SupportedSqliteSchemaVersion    = R1BSchemaContract.TargetSchemaVersion;     // 3
    public const int SupportedContentFormatVersion   = R1BSchemaContract.TargetContentFormatVersion; // 1

    public static AuthorityEvaluationDecision Evaluate(AuthorityEvaluationInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        // 1. 非法枚举值或损坏标记直接进入 S9 全面阻断。
        if (!Enum.IsDefined(input.OrgMigrationStatus)         ||
            !Enum.IsDefined(input.ExternalContentMarkerState) ||
            !Enum.IsDefined(input.DbInternalCutoverState))
            return Blocked("Unrecognized migration or cutover state enum value.");

        if (input.OrgMigrationStatus is SessionStoreMigrationStatus.MarkerDamaged or
                                        SessionStoreMigrationStatus.DatabaseDamaged or
                                        SessionStoreMigrationStatus.DatabaseReplaced ||
            input.ExternalContentMarkerState == ContentMigrationState.Damaged)
            return Blocked("External marker or database is reported damaged/replaced.");

        // 2. 版本值域校验：禁止 <= 0 或大于支持版本；库不存在时不得携带库内版本/身份/状态。
        if (input.SqliteSchemaVersion is <= 0 or > SupportedSqliteSchemaVersion)
            return Blocked($"SqliteSchemaVersion '{input.SqliteSchemaVersion}' is invalid or unsupported.");
        if (input.ContentFormatVersion is <= 0 or > SupportedContentFormatVersion)
            return Blocked($"ContentFormatVersion '{input.ContentFormatVersion}' is invalid or unsupported.");
        if (input.PostCutoverWriteCount is < 0)
            return Blocked("PostCutoverWriteCount cannot be negative.");

        if (!input.DatabaseExists &&
            (input.SqliteSchemaVersion is not null ||
             input.ContentFormatVersion is not null ||
             input.DbInternalCutoverState != DbCutoverState.None ||
             input.DbStoreIdentity is not null))
            return Blocked("Database is absent but database-internal version, cutover state, or identity was supplied.");

        // 3. 库存在时必须有合法非空版本号与 32 位十六进制 StoreIdentity。
        if (input.DatabaseExists)
        {
            if (input.SqliteSchemaVersion is null ||
                !AttachmentPathGuard.IsValidHex32(input.DbStoreIdentity))
                return Blocked("Existing business database is missing a valid schema version or 32-hex StoreIdentity.");
        }

        // 外部标记存在（非 NotStarted）时，必须携带合法 32 位十六进制 MarkerStoreIdentity；
        // 外部标记缺失（NotStarted）时，不允许凭空携带 MarkerStoreIdentity。
        if (input.ExternalContentMarkerState != ContentMigrationState.NotStarted &&
            !AttachmentPathGuard.IsValidHex32(input.MarkerStoreIdentity))
            return Blocked("Content authority marker is present without a valid 32-hex StoreIdentity.");
        if (input.ExternalContentMarkerState == ContentMigrationState.NotStarted &&
            input.MarkerStoreIdentity is not null)
            return Blocked("ExternalContentMarkerState is NotStarted but MarkerStoreIdentity is non-null.");

        // 尚未完成正文切换时，绝不允许存在切换后写入计数或切换后旧来源漂移标记。
        if (input.ExternalContentMarkerState != ContentMigrationState.Completed &&
            (input.PostCutoverWriteCount is > 0 || input.LegacySourceModifiedAfterCutover))
            return Blocked("Post-cutover writes or post-cutover legacy drift cannot exist before content cutover is Completed.");

        // 两侧身份均非空时必须精确匹配。
        if (input.MarkerStoreIdentity is not null && input.DbStoreIdentity is not null &&
            !string.Equals(input.MarkerStoreIdentity, input.DbStoreIdentity, StringComparison.Ordinal))
            return new(EvaluatedAuthorityState.S9_BlockedDamagedOrUnsupported,
                       false, false, false, false, true, false, false,
                       "StoreIdentity mismatch between external marker and business database.");

        // 4. S1: 纯旧格式（无组织迁移、无正文标记、无业务库）
        if (input.OrgMigrationStatus == SessionStoreMigrationStatus.NotStarted &&
            input.ExternalContentMarkerState == ContentMigrationState.NotStarted &&
            !input.DatabaseExists &&
            input.MarkerStoreIdentity is null)
            return new(EvaluatedAuthorityState.S1_PureLegacy,
                       AllowsNormalRead : true, AllowsNormalWrite : true, UsesNewContentDb : false,
                       AllowsMigrationResume : true, RequiresBackupRestoreOnly : false,
                       AllowsPreCutoverUndo : false, RequiresPostCutoverBackupAndAuthToRollback : false,
                       "Pure legacy files and JSONL.");

        // 5. S2 及以上均以既有组织迁移 Completed 为必要前提（组织迁移未完成时不允许跳过直接进入内容状态）。
        if (input.OrgMigrationStatus != SessionStoreMigrationStatus.Completed)
            return Blocked($"Organization migration status '{input.OrgMigrationStatus}' is not Completed.");

        // 6. 外部标记 Completed：进入 S6（缺库/未完成）或 S7/S8（严格全字段校验）
        if (input.ExternalContentMarkerState == ContentMigrationState.Completed)
        {
            if (!input.DatabaseExists || input.DbInternalCutoverState != DbCutoverState.Completed)
                return new(EvaluatedAuthorityState.S6_MarkerCompletedDbIncompleteOrMissing,
                           false, false, false, false, true, false, true,
                           "External marker is Completed but database is missing or not Completed; restore from backup only.");

            // S7/S8 必须满足精确 v3 schema + v1 content format + 完整匹配身份。
            if (input.SqliteSchemaVersion != SupportedSqliteSchemaVersion ||
                input.ContentFormatVersion != SupportedContentFormatVersion ||
                !AttachmentPathGuard.IsValidHex32(input.MarkerStoreIdentity) ||
                !AttachmentPathGuard.IsValidHex32(input.DbStoreIdentity))
                return Blocked("Completed content authority requires exact v3 schema, v1 content format, and matching 32-hex identities.");

            if (input.LegacySourceModifiedAfterCutover)
                return new(EvaluatedAuthorityState.S8_CutoverCompletedWithLegacyDrift,
                           AllowsNormalRead : true, AllowsNormalWrite : false, UsesNewContentDb : true,
                           AllowsMigrationResume : false, RequiresBackupRestoreOnly : false,
                           AllowsPreCutoverUndo : false, RequiresPostCutoverBackupAndAuthToRollback : true,
                           "Legacy source changed after cutover; refuse silent merge/dual-write and surface drift alert.");

            // 切换后无论 PostCutoverWriteCount 为 null（未知）还是 >= 0，回退均必须经当前库备份与显式授权，绝不凭简单布尔绕过。
            return new(EvaluatedAuthorityState.S7_NewContentAuthoritative,
                       AllowsNormalRead : true, AllowsNormalWrite : true, UsesNewContentDb : true,
                       AllowsMigrationResume : false, RequiresBackupRestoreOnly : false,
                       AllowsPreCutoverUndo : false, RequiresPostCutoverBackupAndAuthToRollback : true,
                       input.PostCutoverWriteCount is null or > 0
                           ? "New SQLite content database is authoritative; rollback requires full backup of current DB and explicit authorization."
                           : "New SQLite content database is authoritative (zero verified post-cutover writes, still requires backup and explicit authorization to roll back).");
        }

        // 7. 切点 C3（S5）：DB 已提交 Completed，但外部标记停在 Switching
        if (input.ExternalContentMarkerState == ContentMigrationState.Switching &&
            input.DatabaseExists &&
            input.SqliteSchemaVersion == SupportedSqliteSchemaVersion &&
            input.ContentFormatVersion == SupportedContentFormatVersion &&
            input.DbInternalCutoverState == DbCutoverState.Completed)
            return new(EvaluatedAuthorityState.S5_DbCompletedMarkerPending,
                       false, false, false, true, false, false, true,
                       "Database committed Completed before external marker finalized (Cutpoint C3); resume cutover.");

        // 8. 切点 C2（S4）：切换进行中（外部标记 Switching，库存在且为 v3 Importing/Switching）
        if (input.ExternalContentMarkerState == ContentMigrationState.Switching &&
            input.DatabaseExists &&
            input.SqliteSchemaVersion == SupportedSqliteSchemaVersion &&
            input.ContentFormatVersion == SupportedContentFormatVersion &&
            input.DbInternalCutoverState is DbCutoverState.Importing or DbCutoverState.Switching)
            return new(EvaluatedAuthorityState.S4_CutoverSwitching,
                       false, false, false, true, false, true, false,
                       "Cutover is Switching (Cutpoint C2); production reads/writes blocked.");

        // 9. S3：导入进行中（严格要求外部标记为 Importing 且库存在、v3、库内状态为 None/Importing；
        // 外部标记缺失但库内为 Importing 属于无外部证明的不一致状态，拒绝静默续作）
        if (input.DatabaseExists &&
            input.SqliteSchemaVersion == SupportedSqliteSchemaVersion &&
            input.ContentFormatVersion == SupportedContentFormatVersion &&
            input.ExternalContentMarkerState == ContentMigrationState.Importing &&
            input.DbInternalCutoverState is DbCutoverState.None or DbCutoverState.Importing)
            return new(EvaluatedAuthorityState.S3_ContentImporting,
                       false, false, false, true, false, true, false,
                       "Content import in progress; resume or undo import after verifying legacy sources unchanged.");

        // 10. S2：组织已迁、正文仍在 JSONL（库为 v2 或 v3 且 DbCutoverState == None，外部正文标记缺失）
        if (input.ExternalContentMarkerState == ContentMigrationState.NotStarted &&
            input.DatabaseExists &&
            input.DbInternalCutoverState == DbCutoverState.None &&
            input.SqliteSchemaVersion is SupportedOrgSqliteSchemaVersion or SupportedSqliteSchemaVersion &&
            (input.SqliteSchemaVersion == SupportedOrgSqliteSchemaVersion
                ? input.ContentFormatVersion is null
                : input.ContentFormatVersion == SupportedContentFormatVersion))
            return new(EvaluatedAuthorityState.S2_OrgMigratedContentInJsonl,
                       AllowsNormalRead : true, AllowsNormalWrite : true, UsesNewContentDb : false,
                       AllowsMigrationResume : true, RequiresBackupRestoreOnly : false,
                       AllowsPreCutoverUndo : false, RequiresPostCutoverBackupAndAuthToRollback : false,
                       "Organization migrated in SQLite; session bodies remain in JSONL.");

        return Blocked("Contradictory or incomplete authority state combination.");
    }

    private static AuthorityEvaluationDecision Blocked(string reason) =>
        new(EvaluatedAuthorityState.S9_BlockedDamagedOrUnsupported,
            false, false, false, false, false, false, false, reason);
}

/// <summary>
///     <para>备份数据库内的提交摘要，用于核对备份快照的提交进度一致性。</para>
///     <para>Database commit summary captured in the backup manifest for snapshot verification.</para>
/// </summary>
public sealed record BackupCommitSummary(int SessionCount, long TotalCommitBatches, long MaxCommitPosition);

/// <summary>
///     <para>完整备份清单条目（单个外部附件，包含 MIME 与校验和）。</para>
///     <para>Manifest entry for one external attachment in a complete backup, including MIME type and checksum.</para>
/// </summary>
public sealed record BackupAttachmentManifestEntry(
    string SessionId,
    string AttachmentId,
    string RelativePath,
    string MimeType,
    int    ByteLength,
    string Sha256);

/// <summary>
///     <para>
///         备份用途分类：明确区分仅组织数据库备份（S2，不含旧 JSONL 与旧图片）、可直接恢复为完整会话正常权威状态的
///         完整备份（S7），以及仅用于保全/诊断/显式续作的故障现场快照备份（S3～S5）。
///     </para>
