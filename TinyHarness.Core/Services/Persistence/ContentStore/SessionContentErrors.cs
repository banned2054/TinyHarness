using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>冻结的 17 类存储错误分类，覆盖 SQLite、文件系统、预算超限、版本/迁移、附件、游标、不确定提交与取消三阶段。</para>
///     <para>
///         Frozen 17 storage error categories covering SQLite, file system, budget overflow, version/migration,
///         attachments, cursors, uncertain commits, and the three cancellation phases.
///     </para>
/// </summary>
internal enum SessionContentErrorCategory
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
///     <para>取消发生的阶段：执行前、执行中或已提交后。</para>
///     <para>Phase at which cancellation occurred: before execution, during execution, or after commit.</para>
/// </summary>
internal enum SessionContentCancellationPhase
{
    BeforeExecution,
    DuringExecution,
    AfterCommit
}

/// <summary>
///     <para>针对每类存储错误的确定性操作边界决策。</para>
///     <para>Deterministic operational boundary policy for each storage error category.</para>
/// </summary>
internal sealed record SessionContentErrorPolicy(
    SessionContentErrorCategory Category,
    bool                        AllowsRetry,
    bool                        RequiresIdempotentCommitId,
    bool                        AllowsContinuedReads,
    bool                        AllowsContinuedWrites,
    bool                        RequiresReconcileByCommitId,
    bool                        RequiresRelocation,
    bool                        RequiresExplicitRecovery,
    bool                        MustPreserveOriginalError,
    bool                        AllowsSilentFallbackToLegacy);

/// <summary>
///     <para>携带 17 类存储错误分类与原始上下文的结构化异常；始终保留原始异常与 SQLite 错误码。</para>
///     <para>
///         Structured exception carrying one of the 17 storage error categories and operational policy while
///         preserving the original inner exception and optional SQLite error code.
///     </para>
/// </summary>
internal sealed class SessionContentStoreException : Exception
{
    internal SessionContentStoreException(
        SessionContentErrorCategory  category,
        string                       message,
        Exception?                   innerException   = null,
        int?                         sqliteErrorCode  = null,
        SessionContentCommitReceipt? committedReceipt = null)
        : base(message, innerException)
    {
        Category         = category;
        Policy           = SessionContentErrorClassifier.GetPolicy(category);
        SqliteErrorCode  = sqliteErrorCode ?? FindSqliteErrorCode(innerException);
        CommittedReceipt = committedReceipt;
    }

    internal SessionContentErrorCategory Category { get; }
    internal SessionContentErrorPolicy Policy { get; }
    internal int? SqliteErrorCode { get; }
    internal SessionContentCommitReceipt? CommittedReceipt { get; }

    private static int? FindSqliteErrorCode(Exception? ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is SqliteException sqliteEx)
                return sqliteEx.SqliteErrorCode;
        return null;
    }
}

/// <summary>
///     <para>17 类存储错误分类器与决策矩阵；严禁静默降级、回退旧 JSONL 或将取消等待误判为事务已回滚。</para>
///     <para>
///         Classifier and policy matrix for the 17 storage error categories; forbids silent fallback to legacy JSONL
///         or treating cancellation as a proven rollback.
///     </para>
/// </summary>
internal static class SessionContentErrorClassifier
{
    private const int Win32DiskFullHResult       = unchecked((int)0x80070070);
    private const int Win32HandleDiskFullHResult = unchecked((int)0x80070027);

    internal static SessionContentErrorCategory? ClassifySqliteErrorCode(int sqliteErrorCode) =>
        sqliteErrorCode switch
        {
            3 or 23  => SessionContentErrorCategory.AccessDenied,
            5 or 6   => SessionContentErrorCategory.LockConflictOrBusy,
            8        => SessionContentErrorCategory.ReadOnly,
            11 or 26 => SessionContentErrorCategory.DataCorruption,
            13       => SessionContentErrorCategory.DiskFull,
            19       => SessionContentErrorCategory.IdentityOrOwnershipConflict,
            10 or 14 => SessionContentErrorCategory.IoFailure,
            _        => null
        };

    internal static SessionContentErrorCategory ClassifyCancellation(SessionContentCancellationPhase phase) =>
        phase switch
        {
            SessionContentCancellationPhase.BeforeExecution => SessionContentErrorCategory.CancelledBeforeExecution,
            SessionContentCancellationPhase.DuringExecution => SessionContentErrorCategory.CancelledDuringExecution,
            SessionContentCancellationPhase.AfterCommit     => SessionContentErrorCategory.CancelledAfterCommit,
            _                                               => SessionContentErrorCategory.UncertainCommitOutcome
        };

    internal static SessionContentErrorCategory ClassifyException(Exception exception, bool duringCommit = false) =>
        TryClassifyException(exception, duringCommit) ?? SessionContentErrorCategory.IoFailure;

    internal static SessionContentErrorCategory? TryClassifyException(Exception exception, bool duringCommit)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is SessionContentStoreException typed)
            return typed.Category;

        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case SqliteException sqliteEx :
                    var cat = ClassifySqliteErrorCode(sqliteEx.SqliteErrorCode);
                    return duringCommit && cat is null or SessionContentErrorCategory.IoFailure
                        ? SessionContentErrorCategory.UncertainCommitOutcome
                        : cat;
                case InvalidDataException :
                    return SessionContentErrorCategory.DataCorruption;
                case PathTooLongException :
                    return SessionContentErrorCategory.PathTooLong;
                case UnauthorizedAccessException :
                    return SessionContentErrorCategory.AccessDenied;
                case IOException ioEx when ioEx.HResult is Win32DiskFullHResult or Win32HandleDiskFullHResult :
                    return SessionContentErrorCategory.DiskFull;
                case IOException :
                    return duringCommit
                        ? SessionContentErrorCategory.UncertainCommitOutcome
                        : SessionContentErrorCategory.IoFailure;
                case OperationCanceledException :
                    return duringCommit
                        ? SessionContentErrorCategory.CancelledDuringExecution
                        : SessionContentErrorCategory.CancelledBeforeExecution;
            }
        }

        if (exception is SessionStoreDatabaseException dbEx)
        {
            if (duringCommit)
                return SessionContentErrorCategory.UncertainCommitOutcome;

            return ClassifySessionStoreDatabaseMessage(dbEx.Message);
        }

        return duringCommit
            ? SessionContentErrorCategory.UncertainCommitOutcome
            : null;
    }

    private static SessionContentErrorCategory ClassifySessionStoreDatabaseMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return SessionContentErrorCategory.DataCorruption;

        if (message.Contains("content_cutover_state", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cutover", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("residual v3 metadata", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("conflicting v3 object", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.InconsistentMigrationState;

        if (message.Contains("schema_version", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("schema version", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("newer than supported", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("content_format_version", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unsupported", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.UnsupportedVersion;

        if (message.Contains("attachment", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("external image", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("mime", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing on disk", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.AttachmentMissingOrDamaged;

        if (message.Contains("cursor", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.StaleOrInvalidCursor;

        if (message.Contains("budget", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("exceeds maximum", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.BudgetExceeded;

        if (message.Contains("body integrity", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("commit head drift", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("matched 0 authoritative", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("expected sqlite integer", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("storage class", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("schema incomplete", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("schema definition mismatch", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unauthorized extra trigger", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("missing 'store_meta'", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("invalid or missing", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not an integer", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("pragma", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("corrupt", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("is not an existing regular file", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.DataCorruption;

        if (message.Contains("store identity mismatch", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("tombstone", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("replay", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("conflict", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("belongs to", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("cannot create a new isolated v3 database", StringComparison.OrdinalIgnoreCase))
            return SessionContentErrorCategory.IdentityOrOwnershipConflict;

        return SessionContentErrorCategory.DataCorruption;
    }

    internal static SessionContentErrorPolicy GetPolicy(SessionContentErrorCategory category) =>
        category switch
        {
            SessionContentErrorCategory.LockConflictOrBusy =>
                new(category, AllowsRetry : true, RequiresIdempotentCommitId : true, AllowsContinuedReads : true,
                    AllowsContinuedWrites : true, RequiresReconcileByCommitId : false, RequiresRelocation : false,
                    RequiresExplicitRecovery : false, MustPreserveOriginalError : true, AllowsSilentFallbackToLegacy : false),
            SessionContentErrorCategory.ReadOnly =>
                new(category, false, false, true, false, false, false, false, true, false),
            SessionContentErrorCategory.DiskFull =>
                new(category, false, false, true, false, false, false, false, true, false),
            SessionContentErrorCategory.PathTooLong =>
                new(category, false, false, false, false, false, false, false, true, false),
            SessionContentErrorCategory.AccessDenied =>
                new(category, false, false, false, false, false, false, false, true, false),
            SessionContentErrorCategory.IoFailure =>
                new(category, false, false, false, false, true, false, false, true, false),
            SessionContentErrorCategory.BudgetExceeded =>
                new(category, false, false, true, true, false, false, false, true, false),
            SessionContentErrorCategory.DataCorruption =>
                new(category, false, false, false, false, false, false, true, true, false),
            SessionContentErrorCategory.UnsupportedVersion =>
                new(category, false, false, false, false, false, false, true, true, false),
            SessionContentErrorCategory.IdentityOrOwnershipConflict =>
                new(category, false, false, false, false, false, false, true, true, false),
            SessionContentErrorCategory.InconsistentMigrationState =>
                new(category, false, false, false, false, false, false, true, true, false),
            SessionContentErrorCategory.AttachmentMissingOrDamaged =>
                new(category, false, false, true, false, false, false, true, true, false),
            SessionContentErrorCategory.StaleOrInvalidCursor =>
                new(category, false, false, true, false, false, true, false, true, false),
            SessionContentErrorCategory.UncertainCommitOutcome =>
                new(category, false, true, false, false, true, false, false, true, false),
            SessionContentErrorCategory.CancelledBeforeExecution =>
                new(category, true, false, true, true, false, false, false, true, false),
            SessionContentErrorCategory.CancelledDuringExecution =>
                new(category, false, true, false, false, true, false, false, true, false),
            SessionContentErrorCategory.CancelledAfterCommit =>
                new(category, false, false, true, true, false, false, false, true, false),
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unknown storage error category.")
        };
}
