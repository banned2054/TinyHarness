using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using TinyHarness.Core.Exceptions;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentBackupFiles;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>统一生产权威打开与空目录初始化的不可变结果。</para>
///     <para>Immutable result of unified production authoritative open or fresh empty-directory initialization.</para>
/// </summary>
internal sealed record SessionStoreRuntimeResult(
    SessionContentDatabase Database,
    MigrationState AccessState,
    string StoreIdentity,
    long StoreEpoch,
    string? Warning,
    MigrationDiagnostic? Diagnostic,
    string LegacySourceFingerprint,
    SessionContentAuthority Authority,
    ImmutableHashSet<string> DeletedSessions,
    bool IndexDisabled,
    bool WasInitialized)
{
    internal bool IsReadOnly => AccessState == MigrationState.S8 || Database.IsReadOnly;
}

/// <summary>
///     <para>
///         SQLite v3 会话存储的统一权威打开与全新空目录初始化入口：
///         严格区分“不存在/严格空目录”与“任何非空目录”，在互斥租约下原子初始化全部三份 S7 权威证据，
///         并在重开时经 <see cref="SessionContentMigrationProbe" /> 与 <see cref="SessionContentAccess" /> 复核。
///     </para>
///     <para>
///         Unified entry point for authoritative SQLite v3 store open and empty-directory bootstrap:
///         distinguishes nonexistent or strictly empty directories from any non-empty directory, atomically
///         initializes all three S7 authority artifacts under the store lease, and reopens through
///         <see cref="SessionContentMigrationProbe" /> and <see cref="SessionContentAccess" />.
///     </para>
/// </summary>
internal static class SessionStoreRuntime
{
    private const int SharingViolationHResult = 32;
    private const int LockViolationHResult    = 33;
    private const int PosixWouldBlockHResult  = 11;

    private static readonly string[] RecognizedLegacyJsonNames =
    [
        "projects.json",
        "pinned-items.json",
        "archived-sessions.json",
        "sidebar-preferences.json"
    ];

    /// <summary>
    ///     <para>打开已存在权威存储，或在目录不存在/严格为空时执行原子 S7 初始化并重开校验。</para>
    ///     <para>Opens an existing authoritative store, or atomically initializes S7 on a nonexistent or strictly empty directory and verifies by reopening.</para>
    /// </summary>
    internal static Task<SessionStoreRuntimeResult> OpenOrInitializeAsync(
        string storeDirectory, CancellationToken cancellationToken) =>
        OpenOrInitializeAsync(storeDirectory, cancellationToken, afterBootstrapStageFaultHook : null);

    /// <summary>
    ///     <para>带可选初始化阶段故障钩子的权威打开与初始化入口（仅用于中断恢复测试）。</para>
    ///     <para>Authoritative open/initialize entry point with an optional bootstrap-stage fault hook for interruption tests.</para>
    /// </summary>
    internal static async Task<SessionStoreRuntimeResult> OpenOrInitializeAsync(
        string storeDirectory,
        CancellationToken cancellationToken,
        Action<string>? afterBootstrapStageFaultHook)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Root(storeDirectory);

        // 先执行无写探测；任何已包含文件的目录都不会在此阶段创建锁或改写内容。
        var presence = InspectDirectoryPresence(root);
        if (presence == DirectoryPresence.NonEmpty)
            return await OpenExistingAsync(root, cancellationToken).ConfigureAwait(false);

        if (presence == DirectoryPresence.NonEmptyBusyLease)
        {
            await WaitForActiveBootstrapLeaseAsync(root, cancellationToken).ConfigureAwait(false);
            if (HasOnlyLockFile(root))
                throw CreateSanitizedException(
                    Error.InconsistentMigrationState,
                    "Store directory contains only an incomplete migration lock after concurrent initialization ended.",
                    MigrationState.S9);

            return await OpenExistingAsync(root, cancellationToken).ConfigureAwait(false);
        }

        // 仅对确认不存在或严格为空的目录创建目录并获取互斥租约后复查。
        Directory.CreateDirectory(root);
        string? initializedIdentity = null;
        await using (var lease = await SessionStoreMigration.AcquireLeaseAsync(root, cancellationToken)
                                                            .ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (HasOnlyLockFile(root))
            {
                initializedIdentity = await InitializeEmptyLockedAsync(
                    root, cancellationToken, afterBootstrapStageFaultHook).ConfigureAwait(false);
            }
        }

        if (initializedIdentity is null)
            return await OpenExistingAsync(root, cancellationToken).ConfigureAwait(false);

        // 释放全部句柄后关闭重开，强制经 Probe 与 Access 双重确认进入稳定 S7。
        var probe = await SessionContentMigrationProbe.InspectAsync(root, 0, cancellationToken)
                                                      .ConfigureAwait(false);
        // 并发首开者可能刚接手租约复查目录。仅重试稳定 S7 的单一锁冲突。
        var deadline = Environment.TickCount64 + 1500;
        while (probe.Authority.State == MigrationState.S7 && probe.Blocks.Count == 1 &&
               probe.Blocks.Contains(ProbeBlock.BusyLock) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(30, cancellationToken).ConfigureAwait(false);
            probe = await SessionContentMigrationProbe.InspectAsync(root, 0, cancellationToken).ConfigureAwait(false);
        }
        if (probe.Authority.State != MigrationState.S7 || !probe.Blocks.IsEmpty || probe.StoreEpoch != 1)
            throw CreateSanitizedException(
                Error.InconsistentMigrationState,
                $"Fresh store initialization failed probe verification: state={probe.Authority.State}, " +
                $"blocks=[{string.Join(",", probe.Blocks)}], epoch={probe.StoreEpoch?.ToString() ?? "(null)"}.",
                probe.Authority.State,
                probe.Diagnostic);

        var reopened = await OpenExistingAsync(root, cancellationToken).ConfigureAwait(false);
        if (reopened.AccessState != MigrationState.S7 ||
            !string.Equals(reopened.StoreIdentity, initializedIdentity, StringComparison.Ordinal) ||
            reopened.StoreEpoch != 1)
            throw CreateSanitizedException(
                Error.InconsistentMigrationState,
                $"Fresh store initialization failed access reopen verification: state={reopened.AccessState}, epoch={reopened.StoreEpoch}.",
                reopened.AccessState);

        return reopened with { WasInitialized = true };
    }

    /// <summary>
    ///     <para>
    ///         仅打开已存在的存储目录并按权威状态分流：S7 返回可读写生产句柄，S8 返回真只读句柄与漂移报警，
    ///         S1/S2 提示需要迁移且不改写任何文件，S3～S6/S9/损坏/未知版本拒绝常规读写。
    ///     </para>
    ///     <para>
    ///         Opens an existing store directory without creating files: routes S7 to read/write, S8 to strict
    ///         read-only with drift warning, S1/S2 to migration-required refusal, and S3–S6/S9/damage/unsupported
    ///         versions to sanitized refusal.
    ///     </para>
    /// </summary>
    internal static async Task<SessionStoreRuntimeResult> OpenExistingAsync(
        string storeDirectory, CancellationToken cancellationToken, string? sessionId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Root(storeDirectory);

        SessionContentEvaluationResult evaluated;
        try
        {
            evaluated = await SessionContentAccess.EvaluateAsync(
                root, cancellationToken, sessionId, allowNonCutoverStates : true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is SessionContentStoreException or SessionStoreDatabaseException
                                      or SqliteException or IOException or UnauthorizedAccessException)
        {
            var category = SessionContentErrorClassifier.ClassifyException(ex);
            var diagnostic = MigrationDiagnostic.From(category, ex);
            throw new SessionContentStoreException(
                category,
                $"Failed to open session store ({diagnostic}).",
                ex);
        }

        switch (evaluated.State)
        {
            case MigrationState.S7 :
            {
                var db = SessionContentDatabase.ForProductionCompleted(
                    root, evaluated.StoreIdentity!, evaluated.StoreEpoch!.Value);
                return new(
                    db,
                    MigrationState.S7,
                    evaluated.StoreIdentity!,
                    evaluated.StoreEpoch.Value,
                    Warning : null,
                    Diagnostic : null,
                    evaluated.LegacySourceFingerprint,
                    evaluated.Authority,
                    evaluated.DeletedSessions,
                    IndexDisabled : true,
                    WasInitialized : false);
            }
            case MigrationState.S8 :
            {
                var db = SessionContentDatabase.ForProductionReadOnlyS8(
                    root, evaluated.StoreIdentity!, evaluated.StoreEpoch!.Value);
                return new(
                    db,
                    MigrationState.S8,
                    evaluated.StoreIdentity!,
                    evaluated.StoreEpoch.Value,
                    SessionContentAccess.LegacyDriftWarning,
                    Diagnostic : null,
                    evaluated.LegacySourceFingerprint,
                    evaluated.Authority,
                    evaluated.DeletedSessions,
                    IndexDisabled : true,
                    WasInitialized : false);
            }
            case MigrationState.S1 :
            {
                if (HasRecognizedLegacyFiles(evaluated.EntryNames))
                    throw CreateSanitizedException(
                        Error.InconsistentMigrationState,
                        "Migration required: legacy session store (S1) must be migrated to SQLite v3 before opening; existing files were not modified.",
                        MigrationState.S1);

                throw CreateSanitizedException(
                    Error.InconsistentMigrationState,
                    "Store directory is not empty and contains unrecognized files; refusing to initialize as an empty store.",
                    MigrationState.S9);
            }
            case MigrationState.S2 :
                throw CreateSanitizedException(
                    Error.InconsistentMigrationState,
                    "Migration required: legacy session store (S2) must be migrated to SQLite v3 before opening; existing files were not modified.",
                    MigrationState.S2);
            default :
                throw CreateSanitizedException(
                    Error.InconsistentMigrationState,
                    $"Store state {evaluated.State} ({evaluated.Authority.Reason ?? "blocked"}) does not allow normal read/write access.",
                    evaluated.State);
        }
    }

    private static async Task<string> InitializeEmptyLockedAsync(
        string root, CancellationToken cancellationToken, Action<string>? afterBootstrapStageFaultHook)
    {
        var orgMigrationId = Guid.NewGuid().ToString("N");
        var contentMigrationId = Guid.NewGuid().ToString("N");
        var nowUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var emptySnapshot = await SessionLegacyRootSnapshot.CaptureAsync(root, cancellationToken)
                                                           .ConfigureAwait(false);
        SessionContentMigrationMarkers.Require(
            emptySnapshot.LegacyFileFingerprints.IsEmpty,
            Error.InconsistentMigrationState);
        var emptyFingerprint = emptySnapshot.Fingerprint();

        // 1. 先原子建立 v3 Completed 数据库并截断关闭 WAL，确保无残留旁文件。
        var bootstrapDb = new SessionContentDatabase(root);
        var storeIdentity = await bootstrapDb.CreateNewProductionCompletedLockedAsync(
            orgMigrationId, contentMigrationId, emptyFingerprint, cancellationToken).ConfigureAwait(false);
        afterBootstrapStageFaultHook?.Invoke("after-database");

        // 2. 再发布组织迁移 v2 标记（三批次 switched 且绑定正文迁移 ID）。
        var switchedBatch = new OrganizationBatch("switched", emptyFingerprint);
        var batches = ImmutableDictionary<string, OrganizationBatch>.Empty
            .Add("organizationState", switchedBatch)
            .Add("projectCatalog", switchedBatch)
            .Add("sessionPlacement", switchedBatch);
        var orgMarker = new OrganizationMarker(
            Schema : SessionContentMigrationMarkers.V2,
            MigrationId : orgMigrationId,
            StoreIdentity : storeIdentity,
            StartedUtcMs : nowUtcMs,
            UpdatedUtcMs : nowUtcMs,
            Batches : batches,
            LastError : null,
            UpgradedForContentMigrationId : contentMigrationId,
            UpgradedUtcMs : nowUtcMs);
        await SessionContentMigrationMarkers.WriteOrganizationMarkerAsync(root, orgMarker, cancellationToken)
                                            .ConfigureAwait(false);
        afterBootstrapStageFaultHook?.Invoke("after-org-marker");

        // 3. 最后发布正文权威完成标记，确保任何中断都不会留下伪 S7。
        var contentMarker = new ContentAuthorityMarker(
            Schema : SessionContentMigrationMarkers.ContentSchema,
            ContentMigrationId : contentMigrationId,
            OrganizationMigrationId : orgMigrationId,
            StoreIdentity : storeIdentity,
            State : SessionContentSchema.ContentCutoverCompleted,
            SqliteSchemaVersion : SessionContentSchema.TargetSchemaVersion,
            ContentFormatVersion : SessionContentSchema.TargetContentFormatVersion,
            StartedUtcMs : nowUtcMs,
            UpdatedUtcMs : nowUtcMs,
            LegacyRootSnapshot : emptySnapshot);
        await SessionContentMigrationMarkers.WriteContentMarkerAsync(root, contentMarker, cancellationToken)
                                            .ConfigureAwait(false);
        afterBootstrapStageFaultHook?.Invoke("after-content-marker");

        return storeIdentity;
    }

    private static DirectoryPresence InspectDirectoryPresence(string root)
    {
        if (!Directory.Exists(root))
        {
            if (File.Exists(root))
                throw CreateSanitizedException(
                    Error.DataCorruption,
                    "Store path exists as a file rather than a directory.",
                    MigrationState.S9);

            return DirectoryPresence.Missing;
        }

        SessionLegacyRootSnapshot.CheckPath(root);
        var hasAny = false;
        var hasLock = false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            hasAny = true;
            if (string.Equals(Path.GetFileName(entry), SessionStoreMigration.LeaseFileName,
                              StringComparison.OrdinalIgnoreCase))
            {
                hasLock = true;
                break;
            }
        }

        if (!hasAny) return DirectoryPresence.Empty;
        if (hasLock && IsLeaseActivelyHeld(root)) return DirectoryPresence.NonEmptyBusyLease;
        return DirectoryPresence.NonEmpty;
    }

    private static bool IsLeaseActivelyHeld(string root)
    {
        var lockPath = Resolve(root, SessionStoreMigration.LeaseFileName);
        try
        {
            SessionLegacyRootSnapshot.CheckPath(lockPath);
            using var probe = SessionMigrationReadHandles.Read(lockPath, exclusive : true);
            return false;
        }
        catch (FileNotFoundException)
        {
            // 枚举与探测之间锁文件已消失，说明无活动初始化持有租约。
            return false;
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is SharingViolationHResult or LockViolationHResult
                                         or PosixWouldBlockHResult)
        {
            return true;
        }
    }

    private static async Task WaitForActiveBootstrapLeaseAsync(string root, CancellationToken cancellationToken)
    {
        await using var lease = await SessionStoreMigration.AcquireLeaseAsync(root, cancellationToken)
                                                           .ConfigureAwait(false);
    }

    private static bool HasOnlyLockFile(string root)
    {
        var sawLock = false;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            SessionLegacyRootSnapshot.CheckPath(entry);
            var name = Path.GetFileName(entry);
            if (!string.Equals(name, SessionStoreMigration.LeaseFileName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (File.GetAttributes(entry).HasFlag(FileAttributes.Directory))
                return false;

            SessionMigrationReadHandles.VerifyTargetRegularFile(entry);
            sawLock = true;
        }

        return sawLock;
    }

    private static bool HasRecognizedLegacyFiles(ImmutableHashSet<string> entryNames)
    {
        foreach (var name in entryNames)
        {
            if (name.EndsWith(SessionLogFormat.LogFileSuffix, StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".images", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(SessionStorePaths.LegacyIndexDatabaseFileName, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(SessionStorePaths.LegacyIndexDatabaseFileName + "-", StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var jsonName in RecognizedLegacyJsonNames)
                if (name.Equals(jsonName, StringComparison.OrdinalIgnoreCase))
                    return true;
        }

        return false;
    }

    private static SessionContentStoreException CreateSanitizedException(
        Error category, string message, MigrationState state, MigrationDiagnostic? diagnostic = null)
    {
        var suffix = diagnostic is null
            ? $"state={state}"
            : $"state={state}, {diagnostic}";
        return new SessionContentStoreException(category, $"{message} ({suffix})");
    }

    private enum DirectoryPresence
    {
        Missing,
        Empty,
        NonEmpty,
        NonEmptyBusyLease
    }
}
