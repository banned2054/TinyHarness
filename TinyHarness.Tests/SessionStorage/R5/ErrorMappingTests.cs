using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;
using Kind = TinyHarness.Core.Exceptions.SessionStoreFailureKind;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R5;

/// <summary>
///     <para>覆盖旧分类、阶段细分和安全诊断出口。</para>
///     <para>Covers legacy categories, phases and safe diagnostics.</para>
/// </summary>
public class ErrorMappingTests
{
    [Test]
    public void EveryLegacyKindAndTargetCategory()
    {
        var seen = new HashSet<Error>();
        var kinds = new HashSet<Kind>();
        void Check(Kind kind, Error category, MigrationContext context = MigrationContext.Database,
                   Exception? cause = null, SessionContentCancellationPhase? phase = null)
        {
            cause ??= new SessionStoreMigrationException("body token=secret", kind);
            var mapped = SessionContentMigrationErrors.Map(kind, cause, context, phase);
            Assert.That(mapped.Category, Is.EqualTo(category));
            Assert.That(mapped.InnerException, Is.SameAs(cause));
            Assert.That(mapped.Message, Does.Contain(kind.ToString()).And.Not.Contain("secret").And.Not.Contain("body"));
            if (cause is SqliteException sqlite) Assert.That(mapped.SqliteErrorCode, Is.EqualTo(sqlite.SqliteErrorCode));
            kinds.Add(kind);
            seen.Add(category);
        }

        Check(Kind.Missing, Error.DataCorruption);
        Check(Kind.Damaged, Error.DataCorruption);
        Check(Kind.Unsupported, Error.UnsupportedVersion);
        Check(Kind.PermissionDenied, Error.AccessDenied);
        Check(Kind.Locked, Error.LockConflictOrBusy);
        Check(Kind.ReadOnly, Error.ReadOnly);
        Check(Kind.Conflict, Error.IdentityOrOwnershipConflict);
        Check(Kind.MigrationRequired, Error.InconsistentMigrationState);
        Check(Kind.Missing, Error.InconsistentMigrationState, MigrationContext.Marker);
        Check(Kind.Damaged, Error.AttachmentMissingOrDamaged, MigrationContext.Attachment);
        Check(Kind.Conflict, Error.StaleOrInvalidCursor, MigrationContext.Cursor);
        Check(Kind.IoFailure, Error.IoFailure);
        Check(Kind.IoFailure, Error.DiskFull, cause: new SqliteException("secret", 13));
        Check(Kind.IoFailure, Error.PathTooLong, cause: new PathTooLongException("secret"));
        Check(Kind.IoFailure, Error.BudgetExceeded, MigrationContext.Budget);
        Check(Kind.IoFailure, Error.UncertainCommitOutcome, MigrationContext.Commit);
        Check(Kind.IoFailure, Error.CancelledBeforeExecution, phase: SessionContentCancellationPhase.BeforeExecution);
        Check(Kind.IoFailure, Error.CancelledDuringExecution, phase: SessionContentCancellationPhase.DuringExecution);
        Check(Kind.IoFailure, Error.CancelledAfterCommit, phase: SessionContentCancellationPhase.AfterCommit);
        Assert.That(kinds, Is.EquivalentTo(Enum.GetValues<Kind>()));
        Assert.That(seen, Is.EquivalentTo(Enum.GetValues<Error>()));
    }

    [Test]
    public void NestedDiagnosticsKeepCodesWithoutRenderingTheExceptionChain()
    {
        var sqlite = new SqliteException("token=secret", 19, 2067);
        var cause = new SessionStoreBackupException("private body", Kind.IoFailure, new IOException("api-key", sqlite));
        var failure = SessionContentMigrationErrors.Map(Kind.IoFailure, cause, MigrationContext.Database);
        Assert.That(failure.InnerException, Is.SameAs(cause));
        Assert.That(failure.Diagnostic.OriginalKind, Is.EqualTo(Kind.IoFailure));
        Assert.That(failure.Diagnostic.HResult, Is.EqualTo(cause.HResult));
        Assert.That(failure.Diagnostic.RootHResult, Is.EqualTo(sqlite.HResult));
        Assert.That(failure.Diagnostic.SqliteErrorCode, Is.EqualTo(19));
        Assert.That(failure.Diagnostic.SqliteExtendedErrorCode, Is.EqualTo(2067));
        foreach (var text in new[] { failure.Message, failure.ToString(), failure.Diagnostic.ToString() })
            Assert.That(text, Does.Not.Contain("secret").And.Not.Contain("private body").And.Not.Contain("api-key"));
    }
}
