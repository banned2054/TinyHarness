using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;
using Kind = TinyHarness.Core.Exceptions.SessionStoreFailureKind;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>使用固定操作类别，避免将原始输入拼入诊断。</para>
///     <para>Identifies operations without including raw input in diagnostics.</para>
/// </summary>
internal enum MigrationContext { Database, Marker, Attachment, Cursor, Budget, Commit }

/// <summary>
///     <para>仅将固定分类和原码写入诊断消息，原异常供内部核对。</para>
///     <para>Exposes fixed diagnostics and retains the original exception for internal inspection.</para>
/// </summary>
internal sealed record MigrationDiagnostic(
    Error Category, Kind? OriginalKind, int HResult, int RootHResult, int? SqliteErrorCode, int? SqliteExtendedErrorCode)
{
    internal static MigrationDiagnostic From(Error category, Exception cause, Kind? kind = null)
    {
        SqliteException? sqlite = null;
        var root = cause;
        for (var item = cause; item != null; item = item.InnerException)
        {
            root = item;
            sqlite ??= item as SqliteException;
            kind ??= item switch
            {
                SessionStoreMigrationException migration => migration.Kind,
                SessionStoreBackupException backup => backup.Kind,
                _ => null
            };
        }
        return new(category, kind, cause.HResult, root.HResult, sqlite?.SqliteErrorCode, sqlite?.SqliteExtendedErrorCode);
    }
}

/// <summary>
///     <para>保留内部异常供核对，文本输出仅包含结构化原码。</para>
///     <para>Retains the cause for inspection and renders only structured codes.</para>
/// </summary>
internal sealed class MigrationFailure(MigrationDiagnostic diagnostic, MigrationContext context, Exception cause)
    : Exception($"Migration {context} failed ({diagnostic}).", cause)
{
    internal MigrationDiagnostic Diagnostic => diagnostic;
    internal Error Category => diagnostic.Category;
    internal int? SqliteErrorCode => diagnostic.SqliteErrorCode;
    public override string ToString() => Message;
}

/// <summary>
///     <para>转换旧分类和执行阶段。</para>
///     <para>Maps legacy failures and execution phases.</para>
/// </summary>
internal static class SessionContentMigrationErrors
{
    /// <summary>
    ///     <para>根据来源和失败阶段转换旧错误。</para>
    ///     <para>Maps legacy failures by source and phase.</para>
    /// </summary>
    internal static MigrationFailure Map(
        Kind kind, Exception cause, MigrationContext context, SessionContentCancellationPhase? cancellation = null)
    {
        var category = kind switch
        {
            Kind.Missing or Kind.Damaged when context == MigrationContext.Attachment => Error.AttachmentMissingOrDamaged,
            Kind.Missing or Kind.Conflict when context == MigrationContext.Cursor => Error.StaleOrInvalidCursor,
            Kind.Missing when context == MigrationContext.Marker => Error.InconsistentMigrationState,
            Kind.Missing or Kind.Damaged => Error.DataCorruption,
            Kind.Unsupported => Error.UnsupportedVersion,
            Kind.Locked => Error.LockConflictOrBusy,
            Kind.PermissionDenied => Error.AccessDenied,
            Kind.ReadOnly => Error.ReadOnly,
            Kind.Conflict => Error.IdentityOrOwnershipConflict,
            Kind.MigrationRequired => Error.InconsistentMigrationState,
            Kind.IoFailure when context == MigrationContext.Budget => Error.BudgetExceeded,
            Kind.IoFailure => SessionContentErrorClassifier.ClassifyException(cause, context == MigrationContext.Commit),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        if (cancellation.HasValue) category = SessionContentErrorClassifier.ClassifyCancellation(cancellation.Value);
        return new(MigrationDiagnostic.From(category, cause, kind), context, cause);
    }
}
