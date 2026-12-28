using Microsoft.Data.Sqlite;
using System.Globalization;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>会话正文业务库的运行模式：隔离 None、生产 S7 Completed 可读写、生产 S8 只读。</para>
///     <para>Operating mode of a session-content database: isolated None, production S7 Completed read/write, or production S8 read-only.</para>
/// </summary>
internal enum SessionContentDatabaseMode
{
    IsolatedNone,
    ProductionCompleted,
    ProductionReadOnlyS8
}

/// <summary>
///     <para>隔离会话正文业务库（schema v3）的探测状态。</para>
///     <para>Probed availability status of an isolated session-content business database (schema v3).</para>
/// </summary>
internal enum SessionContentDatabaseStatus
{
    AvailableV3,
    CutoverBlocked,
    Missing,
    NeedsSchema,
    NeedsV3Upgrade,
    OlderThanV2,
    Unsupported,
    Damaged,
    Failed
}

/// <summary>
///     <para>隔离会话正文业务库的无创建探测结果。</para>
///     <para>Non-creating probe result for an isolated session-content business database.</para>
/// </summary>
internal sealed record SessionContentDatabaseAvailability(
    SessionContentDatabaseStatus Status,
    int?                         SchemaVersion,
    string?                      Detail,
    Exception?                   Error = null)
{
    internal static readonly SessionContentDatabaseAvailability OkV3 =
        new(SessionContentDatabaseStatus.AvailableV3, SessionContentSchema.TargetSchemaVersion, null);
}

/// <summary>
///     <para>
///         隔离单业务库的 SQLite v3 存储基础层：显式绑定隔离存储根目录，复用 <see cref="SessionStoreDatabase" />
///         （<c>isBusinessStore: false</c>）、<see cref="SessionSqlite" /> 连接策略与 <see cref="SessionStorePaths" />
///         路径校验，严格拆分升级专用 v2 连接与常规 v3 连接，拒绝在核验通过前修改 journal 模式或文件；
///         首次打开与 <c>PRAGMA schema_cookie</c> 变化时执行完整规范定义核验，写事务内重核元数据与身份一致性。
///     </para>
///     <para>
///         Isolated single-database SQLite v3 foundation: explicitly binds an isolated store root, reuses
///         <see cref="SessionStoreDatabase" /> (<c>isBusinessStore: false</c>), <see cref="SessionSqlite" /> connection
///         policy, and <see cref="SessionStorePaths" /> path guards; strictly separates upgrade-only v2 connections from
///         regular v3 connections, never mutating journal mode or files before validation passes; performs full canonical
///         schema verification on first open and whenever <c>PRAGMA schema_cookie</c> changes, and re-verifies metadata
///         and store identity inside every write transaction.
///     </para>
/// </summary>
internal sealed class SessionContentDatabase
{
    private int _strictResumeReadCount;
    internal int StrictResumeReadCount => Volatile.Read(ref _strictResumeReadCount);
    internal void CountStrictResumeRead() => Interlocked.Increment(ref _strictResumeReadCount);
    internal const int ExpectedBusyTimeoutMs = 5000;
    internal const int ExpectedProviderTimeoutSeconds = 5;

    /// <summary>
    ///     <para>v3 写连接自动检查点页数上限（8,192 页约 32 MiB）：保持 <c>synchronous=FULL</c> 不变，避免默认 1,000 页阈值在高页数写入批次中频繁于 <c>COMMIT</c> 内同步执行检查点而放大尾延迟，同时将 WAL 峰值约束在有界范围。</para>
    ///     <para>Auto-checkpoint page limit for v3 write connections (8,192 pages, ~32 MiB): keeps synchronous=FULL unchanged, avoids frequent synchronous checkpoints inside COMMIT with the default 1,000-page threshold, and bounds WAL growth.</para>
    /// </summary>
    internal const int ExpectedWalAutoCheckpointPages = 8192;

    private readonly SessionStoreDatabase       _v2Database;
    private readonly SessionContentDatabaseMode _mode;
    private readonly string?                    _expectedStoreIdentity;
    private readonly long?                      _expectedStoreEpoch;
    private readonly Lock                       _stateLock = new();
    private          string?                    _verifiedStoreIdentity;
    private          long?                      _verifiedSchemaCookie;

    /// <summary>
    ///     <para>绑定隔离存储根目录（必须为绝对路径）；构造不访问文件系统。</para>
    ///     <para>Binds an isolated store root directory (must be absolute); construction performs no file-system I/O.</para>
    /// </summary>
    internal SessionContentDatabase(string storeDirectory)
        : this(storeDirectory, SessionContentDatabaseMode.IsolatedNone, expectedStoreIdentity : null, expectedStoreEpoch : null)
    {
    }

    private SessionContentDatabase(
        string                     storeDirectory,
        SessionContentDatabaseMode mode,
        string?                    expectedStoreIdentity,
        long?                      expectedStoreEpoch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        if (!Path.IsPathFullyQualified(storeDirectory))
            throw new SessionStoreDatabaseException(
                $"Isolated session-content store directory '{storeDirectory}' must be an absolute path.");

        if (mode != SessionContentDatabaseMode.IsolatedNone)
        {
            if (!SessionContentMigrationMarkers.IsId(expectedStoreIdentity))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    "Production session-content database requires a 32-character lowercase hex store identity.");
            if (expectedStoreEpoch is not > 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.InconsistentMigrationState,
                    "Production session-content database requires a positive persisted store_epoch.");
        }

        StoreDirectory         = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storeDirectory));
        DatabasePath           = SessionStoreDatabase.PathFor(StoreDirectory);
        _v2Database            = new SessionStoreDatabase(StoreDirectory, isBusinessStore : false);
        _mode                  = mode;
        _expectedStoreIdentity = expectedStoreIdentity;
        _expectedStoreEpoch    = expectedStoreEpoch;
        _verifiedStoreIdentity = expectedStoreIdentity;
    }

    /// <summary>
    ///     <para>创建绑定 S7 权威身份与代次的生产可读写业务库句柄；构造不访问文件系统。</para>
    ///     <para>Creates a production read/write database handle pinned to an S7 store identity and epoch without file I/O.</para>
    /// </summary>
    internal static SessionContentDatabase ForProductionCompleted(
        string storeDirectory, string expectedStoreIdentity, long expectedStoreEpoch) =>
        new(storeDirectory, SessionContentDatabaseMode.ProductionCompleted, expectedStoreIdentity, expectedStoreEpoch);

    /// <summary>
    ///     <para>创建绑定 S8 权威身份与代次的生产只读业务库句柄；禁止一切写入与写 PRAGMA。</para>
    ///     <para>Creates a production read-only database handle pinned to an S8 store identity and epoch; forbids writes and write PRAGMAs.</para>
    /// </summary>
    internal static SessionContentDatabase ForProductionReadOnlyS8(
        string storeDirectory, string expectedStoreIdentity, long expectedStoreEpoch) =>
        new(storeDirectory, SessionContentDatabaseMode.ProductionReadOnlyS8, expectedStoreIdentity, expectedStoreEpoch);

    internal string StoreDirectory { get; }
    internal string DatabasePath { get; }
    internal SessionContentDatabaseMode Mode => _mode;
    internal string? ExpectedStoreIdentity => _expectedStoreIdentity;
    internal long? ExpectedStoreEpoch => _expectedStoreEpoch;
    internal bool IsReadOnly => _mode == SessionContentDatabaseMode.ProductionReadOnlyS8;

    /// <summary>
    ///     <para>
    ///         无创建只读探测：不创建库文件、不创建租约文件、不切换 journal 模式、不改写不支持或损坏的库。
    ///     </para>
    ///     <para>
    ///         Non-creating read-only probe: never creates the database or lease file, never switches journal mode,
    ///         and never modifies an unsupported or damaged database.
    ///     </para>
    /// </summary>
    internal async Task<SessionContentDatabaseAvailability> ProbeAvailabilityAsync(CancellationToken cancellationToken)
    {
        var leaf = ReadLeafState(out var leafDetail);
        switch (leaf)
        {
            case LeafState.Missing :
                return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Missing, null, null);
            case LeafState.Unreadable :
                return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Failed, null, leafDetail);
            case LeafState.NotRegular :
                return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Damaged, null, leafDetail);
        }

        try
        {
            await using var connection = IsReadOnly
                ? OpenReadOnlyS8RawConnection()
                : await _v2Database
                       .OpenAsync(SqliteOpenMode.ReadWrite, configureForWrite : false, cancellationToken)
                       .ConfigureAwait(false);
            return InspectConnection(connection, tx : null);
        }
        catch (Exception ex) when ((ex is SessionStoreDatabaseException or SqliteException) &&
                                   SessionStoreDatabase.IndicatesDamage(ex))
        {
            return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Damaged, null, ex.Message, ex);
        }
        catch (Exception ex) when (ex is SessionStoreDatabaseException or SqliteException)
        {
            return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Failed, null, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                      or PathTooLongException)
        {
            return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.Failed, null, ex.Message, ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         显式首次建库（仅允许缺失或确认空白的隔离目录）：先获取 store 租约并在锁内复核状态，
    ///         再通过 <c>SessionStoreDatabase(root, isBusinessStore: false).InitializeAsync</c> 建立 v2，
    ///         随后在 <c>BEGIN IMMEDIATE</c> 事务内原子升级至 v3 并完成规范结构核验。
    ///     </para>
    ///     <para>
    ///         Explicit initial creation (allowed only when missing or confirmed empty): acquires the store lease,
    ///         re-verifies state under lease, initializes v2 via <c>SessionStoreDatabase(root, false)</c>, then
    ///         atomically upgrades to v3 inside <c>BEGIN IMMEDIATE</c> with canonical structural verification.
    ///     </para>
    /// </summary>
    internal async Task CreateNewAsync(
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? afterDdlFaultHook = null)
    {
        Directory.CreateDirectory(StoreDirectory);
        await using var lease = await AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);
        await CreateNewLockedAsync(cancellationToken, afterDdlFaultHook).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>在调用方已持有 store 租约时创建全新隔离 v3（None）业务库；内部不再重复获取租约。</para>
    ///     <para>Creates a new isolated v3 (None) database while the caller already holds the store lease.</para>
    /// </summary>
    internal async Task CreateNewLockedAsync(
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? afterDdlFaultHook = null)
    {
        var availability = await ProbeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        switch (availability.Status)
        {
            case SessionContentDatabaseStatus.Missing :
            case SessionContentDatabaseStatus.NeedsSchema :
                break;
            default :
                throw new SessionStoreDatabaseException(
                    $"Cannot create a new isolated v3 database at '{DatabasePath}' while status is {availability.Status}: " +
                    $"{availability.Detail ?? "database already exists"}.");
        }

        // 仅在确认缺失或空白时复用 v2 建库入口；绝不对已有 v2/v3 调用 InitializeAsync。
        await _v2Database.InitializeAsync(cancellationToken).ConfigureAwait(false);
        await UpgradeV2ToV3LockedAsync(cancellationToken, afterDdlFaultHook).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         在调用方已持有 store 租约且确认目录严格为空时，复用冻结 DDL 创建全新生产 <c>Completed</c> v3 业务库，
    ///         写入组织/正文迁移 ID、空根指纹、<c>post_cutover_write_count='0'</c> 与 <c>store_epoch='1'</c>，
    ///         并在提交后执行 TRUNCATE 检查点以确保无残留旁文件。
    ///     </para>
    ///     <para>
    ///         Creates a fresh production <c>Completed</c> v3 database from the frozen DDL while the caller holds
    ///         the store lease, populates authority metadata with <c>store_epoch='1'</c>, and truncates WAL on exit.
    ///     </para>
    /// </summary>
    internal async Task<string> CreateNewProductionCompletedLockedAsync(
        string            orgMigrationId,
        string            contentMigrationId,
        string            emptySourceFingerprint,
        CancellationToken cancellationToken)
    {
        SessionContentMigrationMarkers.Require(SessionContentMigrationMarkers.IsId(orgMigrationId));
        SessionContentMigrationMarkers.Require(SessionContentMigrationMarkers.IsId(contentMigrationId));
        SessionContentMigrationMarkers.Require(
            emptySourceFingerprint is { Length: 64 } && emptySourceFingerprint.All(char.IsAsciiHexDigitLower));

        var availability = await ProbeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        if (availability.Status is not SessionContentDatabaseStatus.Missing)
            throw new SessionStoreDatabaseException(
                $"Cannot bootstrap a new production v3 database at '{DatabasePath}' while status is {availability.Status}: " +
                $"{availability.Detail ?? "database already exists"}.");

        await _v2Database.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var identity = await UpgradeV2ToV3LockedAsync(
            cancellationToken,
            afterDdlFaultHook : null,
            completedBootstrap : (orgMigrationId, contentMigrationId, emptySourceFingerprint))
            .ConfigureAwait(false);
        return identity;
    }

    /// <summary>
    ///     <para>
    ///         显式升级已有 v2 业务库至 v3：先无创建探测（绝不改写不支持/损坏库，绝不丢库建空），
    ///         再持 store 租约复核并在 <c>BEGIN IMMEDIATE</c> 事务内重核 v2 前提、执行 v3 DDL、写入元数据并深度核验。
    ///     </para>
    ///     <para>
    ///         Explicitly upgrades an existing v2 business database to v3: probes without creation first, then under
    ///         the store lease re-verifies inside <c>BEGIN IMMEDIATE</c>, applies v3 DDL, writes metadata, and runs
    ///         canonical structural verification.
    ///     </para>
    /// </summary>
    internal async Task UpgradeExistingV2Async(
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? afterDdlFaultHook = null)
    {
        var preCheck = await ProbeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        EnsureUpgradableStatus(preCheck);

        await using var lease = await AcquireStoreLeaseAsync(cancellationToken).ConfigureAwait(false);
        var lockedCheck = await ProbeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        EnsureUpgradableStatus(lockedCheck);

        await UpgradeV2ToV3LockedAsync(cancellationToken, afterDdlFaultHook).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         重开已有 v3 业务库：单次打开并先只读核验版本、身份与规范 schema（拒绝前绝不改写 journal 模式），
    ///         通过后再启用写配置（WAL、FULL、外键、busy_timeout=5000）并返回连接，不重复全扫。
    ///     </para>
    ///     <para>
    ///         Reopens an existing v3 business database in one pass: validates version, store identity, and canonical
    ///         schema before enabling write PRAGMAs (WAL, FULL, foreign keys, busy_timeout=5000), never mutating a
    ///         rejected database or running duplicate deep scans.
    ///     </para>
    /// </summary>
    internal Task<SqliteConnection> OpenExistingV3Async(CancellationToken cancellationToken) =>
        OpenVerifiedV3ConnectionAsync(forceDeepSchemaCheck : true, cancellationToken);

    /// <summary>
    ///     <para>
    ///         打开常规 v3 操作连接：在启用写 PRAGMA 前先核验当前连接的 v3 版本、格式、切换态与一致的
    ///         <c>store_identity</c>；仅在首次打开或 <c>PRAGMA schema_cookie</c> 变化时执行完整规范 schema 核验。
    ///     </para>
    ///     <para>
    ///         Opens a regular v3 operation connection: validates v3 version, format, cutover state, and consistent
    ///         <c>store_identity</c> before enabling write PRAGMAs; performs full canonical schema verification only on
    ///         first open or when <c>PRAGMA schema_cookie</c> changes.
    ///     </para>
    /// </summary>
    internal Task<SqliteConnection> OpenVerifiedV3ConnectionAsync(CancellationToken cancellationToken) =>
        OpenVerifiedV3ConnectionAsync(forceDeepSchemaCheck : false, cancellationToken);

    private const int MinProviderTimeoutGranularityMs = 1000;

    /// <summary>
    ///     <para>
    ///         在已核验的 v3 连接上启动 <c>BEGIN IMMEDIATE</c> 写事务，并在事务内重核 v3 元数据、一致的
    ///         <c>store_identity</c> 与 <c>PRAGMA schema_cookie</c>（变化时触发完整规范 schema 核验）。
    ///     </para>
    ///     <para>
    ///         Starts a <c>BEGIN IMMEDIATE</c> write transaction on a v3 connection and re-verifies v3 metadata,
    ///         consistent <c>store_identity</c>, and <c>PRAGMA schema_cookie</c> (running full canonical verification
    ///         if the cookie changed).
    ///     </para>
    /// </summary>
    /// <summary>
    ///     <para>阻止 S8 只读模式发起任何写入（含事务外外部附件落盘）。</para>
    ///     <para>Blocks any write attempt (including out-of-transaction attachment staging) under read-only S8 mode.</para>
    /// </summary>
    internal void EnsureNotReadOnly()
    {
        if (IsReadOnly)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.ReadOnly,
                $"{SessionContentAccess.LegacyDriftWarning}: store is open in read-only S8 mode; writes are forbidden.");
    }

    /// <summary>
    ///     <para>
    ///         生产写前门控：S8 立即拒写；生产 <c>Completed</c> 模式复核 S7 权威状态、墓碑未阻断，
    ///         且当前 <c>store_identity</c> 与持久化 <c>store_epoch</c> 与绑定值一致；隔离 <c>None</c> 模式为无操作。
    ///     </para>
    ///     <para>
    ///         Pre-write production gate: rejects S8, re-verifies S7 authority, tombstones, identity, and epoch in
    ///         production <c>Completed</c> mode, and is a no-op in isolated <c>None</c> mode.
    ///     </para>
    /// </summary>
    internal async Task EnsureProductionWritableAsync(
        CancellationToken cancellationToken, string? sessionId = null)
    {
        EnsureNotReadOnly();
        if (_mode != SessionContentDatabaseMode.ProductionCompleted) return;

        var access = await SessionContentAccess.RequireWritableAsync(StoreDirectory, cancellationToken, sessionId)
                                               .ConfigureAwait(false);
        if (!string.Equals(access.StoreIdentity, _expectedStoreIdentity, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Store identity mismatch before write: expected '{_expectedStoreIdentity}', found '{access.StoreIdentity}'.");
        if (access.StoreEpoch != _expectedStoreEpoch!.Value)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Store epoch mismatch before write: expected {_expectedStoreEpoch.Value}, found {access.StoreEpoch}.");
    }

    /// <summary>
    ///     <para>
    ///         事务内生产写入收尾门控：复核 <c>Completed</c>、身份与持久化代次并原子递增
    ///         <c>post_cutover_write_count</c>；隔离 <c>None</c> 模式不改动该计数。
    ///     </para>
    ///     <para>
    ///         In-transaction production write gate: re-checks <c>Completed</c>, store identity, and persisted epoch
    ///         and atomically increments <c>post_cutover_write_count</c>; no-op in isolated <c>None</c> mode.
    ///     </para>
    /// </summary>
    internal void RecordProductionWriteInTransaction(SqliteConnection connection, SqliteTransaction tx)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tx);
        EnsureNotReadOnly();
        if (_mode != SessionContentDatabaseMode.ProductionCompleted) return;

        VerifyProductionState(connection, tx);
        SessionContentCutover.IncrementPostCutoverWriteCountInTransaction(connection, tx);
    }

    internal SessionContentWriteTransaction BeginVerifiedV3WriteTransaction(
        SqliteConnection connection,
        SessionContentCommitStageTimings? stageTimings = null,
        CancellationToken cancellationToken = default,
        Action<SqliteConnection, SqliteTransaction?>? restoreBusyTimeoutFaultHook = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        EnsureNotReadOnly();
        // 统一单调时间预算（ExpectedBusyTimeoutMs = 5000ms）：覆盖门禁等待与 SQLite BEGIN IMMEDIATE。
        // 空闲路径（gateElapsedMs == 0）零额外 PRAGMA、不改动 DefaultTimeout。
        // 取舍：Microsoft.Data.Sqlite 的 DefaultTimeout 最小非无限粒度为 1s（0 表示无限等待），
        // 门禁等待后若剩余预算 < 1000ms 无法避免 provider 重试越界或超时后成功，故保守直接返回 LockConflictOrBusy（无毒化）。
        var beginStart = System.Diagnostics.Stopwatch.GetTimestamp();
        SessionContentWriteFairnessGate.Lease gateLease = default;
        SqliteTransaction? tx = null;
        var loweredBusyTimeout    = false;
        var savedDefaultTimeout   = connection.DefaultTimeout;
        var loweredDefaultTimeout = false;
        try
        {
            gateLease = SessionContentWriteFairnessGate.Acquire(
                connection, DatabasePath, ExpectedBusyTimeoutMs, cancellationToken);

            var gateElapsedMs = (int)System.Diagnostics.Stopwatch.GetElapsedTime(beginStart).TotalMilliseconds;
            var remainingMs   = ExpectedBusyTimeoutMs - gateElapsedMs;
            if (remainingMs <= 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.LockConflictOrBusy,
                    $"Unified write lock budget ({ExpectedBusyTimeoutMs}ms) exhausted after waiting {gateElapsedMs}ms on cross-process write gate for '{DatabasePath}'.");

            if (gateElapsedMs > 0 && remainingMs < MinProviderTimeoutGranularityMs)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.LockConflictOrBusy,
                    $"Remaining unified write lock budget ({remainingMs}ms after {gateElapsedMs}ms gate wait) is below provider minimum timeout granularity ({MinProviderTimeoutGranularityMs}ms) for '{DatabasePath}'; conservatively failing with Busy to avoid exceeding {ExpectedBusyTimeoutMs}ms budget.");

            if (gateElapsedMs > 0 && remainingMs < ExpectedBusyTimeoutMs)
            {
                SetConnectionBusyTimeout(connection, tx : null, remainingMs);
                loweredBusyTimeout = true;

                // remainingMs >= 1000，故 boundedSeconds = remainingMs / 1000 >= 1 且 boundedSeconds * 1000 <= remainingMs：
                // SQLite busy_timeout 返回后 provider 检查 elapsed >= boundedSeconds*1000 立即终止，绝不二次重试越界。
                var boundedSeconds = remainingMs / 1000;
                if (boundedSeconds < savedDefaultTimeout)
                {
                    connection.DefaultTimeout = boundedSeconds;
                    loweredDefaultTimeout     = true;
                }
            }

            Exception? beginFailure = null;
            try
            {
                tx = connection.BeginTransaction(deferred : false);
            }
            catch (Exception ex)
            {
                beginFailure = ex;
            }

            Exception? restoreFailure = null;
            if (loweredDefaultTimeout)
            {
                try
                {
                    connection.DefaultTimeout = savedDefaultTimeout;
                }
                catch (Exception ex)
                {
                    restoreFailure = ex;
                }
            }

            if (loweredBusyTimeout)
            {
                try
                {
                    restoreBusyTimeoutFaultHook?.Invoke(connection, tx);
                    // BeginTransaction 成功后必须在活跃事务内绑定 tx 执行 PRAGMA busy_timeout 恢复。
                    SetConnectionBusyTimeout(connection, tx, ExpectedBusyTimeoutMs);
                }
                catch (Exception ex)
                {
                    restoreFailure = restoreFailure is null
                        ? ex
                        : new AggregateException("Multiple failures restoring connection timeout configuration.", restoreFailure, ex);
                }
            }

            if (restoreFailure is not null)
            {
                // 严格顺序：1) 释放活跃事务；2) 释放跨进程门禁（必须在 Close 触发连接绑定 Mutex 释放之前）；
                // 3) 关闭配置状态未知的连接禁止复用；最后同时保留主错误与恢复错误。
                Exception? txDisposeFailure = null;
                if (tx is not null)
                {
                    try
                    {
                        tx.Dispose();
                    }
                    catch (Exception ex)
                    {
                        txDisposeFailure = ex;
                    }
                    finally
                    {
                        tx = null;
                    }
                }

                try
                {
                    gateLease.Release();
                }
                finally
                {
                    gateLease = default;
                    CloseUnknownConfigConnection(connection);
                }

                var errors = new List<Exception>(3);
                if (beginFailure is not null) errors.Add(beginFailure);
                errors.Add(restoreFailure);
                if (txDisposeFailure is not null) errors.Add(txDisposeFailure);

                if (errors.Count == 1)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(errors[0]).Throw();

                throw new AggregateException(
                    $"Write transaction begin/restore failed for '{DatabasePath}'; connection closed because timeout configuration is unknown.",
                    errors);
            }

            if (beginFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(beginFailure).Throw();

            if (stageTimings is not null)
                stageTimings.ActiveTxStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        catch
        {
            // 确保先释放活跃事务再释放跨进程门禁，防止异常路径泄漏 SQLite 写事务。
            try { tx?.Dispose(); }
            finally { gateLease.Release(); }
            throw;
        }
        finally
        {
            if (stageTimings is not null)
                stageTimings.BeginImmediateSqlTicks = System.Diagnostics.Stopwatch.GetTimestamp() - beginStart;
        }

        var verifyStart = stageTimings is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
        try
        {
            VerifyV3OnConnection(connection, tx!, forceDeepSchemaCheck : false);
            return new SessionContentWriteTransaction(tx!, gateLease);
        }
        catch
        {
            try { tx!.Dispose(); }
            finally { gateLease.Release(); }
            throw;
        }
        finally
        {
            if (stageTimings is not null)
                stageTimings.BeginTxMetaVerifyTicks = System.Diagnostics.Stopwatch.GetTimestamp() - verifyStart;
        }
    }

    private static void SetConnectionBusyTimeout(SqliteConnection connection, SqliteTransaction? tx, int timeoutMs)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA busy_timeout={timeoutMs};";
        cmd.ExecuteNonQuery();
    }

    private static void CloseUnknownConfigConnection(SqliteConnection connection)
    {
        try
        {
            connection.Close();
        }
        catch
        {
            // 连接已处于异常状态时尽力关闭以阻止复用；调用方仍会收到主错误与恢复错误。
        }
    }

    /// <summary>
    ///     <para>在已有连接上启动 <c>BEGIN IMMEDIATE</c> 写事务。</para>
    ///     <para>Starts a <c>BEGIN IMMEDIATE</c> write transaction on an open connection.</para>
    /// </summary>
    internal static SqliteTransaction BeginImmediateTransaction(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.BeginTransaction(deferred : false);
    }

    /// <summary>
    ///     <para>获取隔离存储根的 store 级租约（外层调用一次，内部禁止重入）。</para>
    ///     <para>Acquires the store-level lease for the isolated root (acquire once at the outer boundary; never re-enter).</para>
    /// </summary>
    internal async Task<SessionStoreMigrationLease> AcquireStoreLeaseAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await SessionStoreMigration.AcquireLeaseAsync(StoreDirectory, cancellationToken)
                                              .ConfigureAwait(false);
        }
        catch (SessionStoreMigrationException ex)
        {
            throw new SessionStoreDatabaseException(
                $"Could not acquire store lease for isolated content database '{DatabasePath}': {ex.Message}", ex);
        }
    }

    private async Task<SqliteConnection> OpenVerifiedV3ConnectionAsync(
        bool forceDeepSchemaCheck, CancellationToken cancellationToken)
    {
        var leaf = ReadLeafState(out var leafDetail);
        if (leaf != LeafState.Regular)
            throw new SessionStoreDatabaseException(
                $"Isolated v3 database '{DatabasePath}' is not an existing regular file ({leaf}): {leafDetail ?? "missing"}.");

        if (IsReadOnly)
        {
            var readOnlyConn = OpenReadOnlyS8RawConnection();
            try
            {
                using (var verifyTx = readOnlyConn.BeginTransaction(deferred : true))
                    VerifyV3OnConnection(readOnlyConn, verifyTx, forceDeepSchemaCheck);

                // S8 只读模式严禁执行任何写 PRAGMA。
                return readOnlyConn;
            }
            catch
            {
                await readOnlyConn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        // 先按 configureForWrite=false 打开并核验版本/身份/结构，防止在拒绝不支持或损坏库之前改写 journal 模式。
        var connection = await _v2Database
                              .OpenAsync(SqliteOpenMode.ReadWrite, configureForWrite : false, cancellationToken)
                              .ConfigureAwait(false);
        try
        {
            // 在同一只读事务快照内完成 schema_version cookie 读取与规范结构深验，防止并发 DDL 污染缓存。
            using (var verifyTx = connection.BeginTransaction(deferred : true))
                VerifyV3OnConnection(connection, verifyTx, forceDeepSchemaCheck);

            ConfigureAndVerifyWritePragmas(connection);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private SqliteConnection OpenReadOnlyS8RawConnection()
    {
        var hasWal = File.Exists(DatabasePath + "-wal");
        var hasShm = File.Exists(DatabasePath + "-shm");
        if (hasWal != hasShm)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.InconsistentMigrationState,
                $"Read-only S8 database '{DatabasePath}' has an inconsistent WAL/SHM sidecar pair.");

        return SessionContentStoreEpoch.Open(DatabasePath, SqliteOpenMode.ReadOnly, live : hasWal);
    }

    private async Task<SqliteConnection> OpenV2ConnectionForUpgradeLockedAsync(CancellationToken cancellationToken)
    {
        var leaf = ReadLeafState(out var leafDetail);
        if (leaf != LeafState.Regular)
            throw new SessionStoreDatabaseException(
                $"Isolated v2 database '{DatabasePath}' is not an existing regular file ({leaf}): {leafDetail ?? "missing"}.");

        // 升级专用连接同样先只读核验 v2 前提，再启用写 PRAGMA。
        var connection = await _v2Database
                              .OpenAsync(SqliteOpenMode.ReadWrite, configureForWrite : false, cancellationToken)
                              .ConfigureAwait(false);
        try
        {
            SessionContentSchema.VerifyV2UpgradePreconditions(connection, tx : null);
            ConfigureAndVerifyWritePragmas(connection);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string> UpgradeV2ToV3LockedAsync(
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? afterDdlFaultHook,
        (string OrgMigrationId, string ContentMigrationId, string EmptySourceFingerprint)? completedBootstrap = null)
    {
        await using var connection = await OpenV2ConnectionForUpgradeLockedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string v2Identity;
            using (var tx = BeginImmediateTransaction(connection))
            {
                // 在 BEGIN IMMEDIATE 写事务内重新核对 v2 前提、无残留 v3 元数据与无同名 v3 冲突。
                v2Identity = SessionContentSchema.VerifyV2UpgradePreconditions(connection, tx);

                using (var ddl = connection.CreateCommand())
                {
                    ddl.Transaction = tx;
                    ddl.CommandText = SessionContentSchema.V3UpgradeSql;
                    ddl.ExecuteNonQuery();
                }

                SessionContentSchema.UpsertMeta(connection, tx, SessionStoreDatabase.SchemaVersionKey,
                                                SessionContentSchema.TargetSchemaVersion.ToString(CultureInfo.InvariantCulture));
                SessionContentSchema.UpsertMeta(connection, tx, SessionContentSchema.ContentFormatVersionKey,
                                                SessionContentSchema.TargetContentFormatVersion.ToString(CultureInfo.InvariantCulture));

                if (completedBootstrap is { } bootstrap)
                {
                    SessionContentSchema.UpsertMeta(connection, tx, "migration_id", bootstrap.OrgMigrationId);
                    SessionContentSchema.UpsertMeta(connection, tx, SessionContentSchema.ContentMigrationIdKey,
                                                    bootstrap.ContentMigrationId);
                    SessionContentSchema.UpsertMeta(connection, tx, SessionContentSchema.ContentCutoverStateKey,
                                                    SessionContentSchema.ContentCutoverCompleted);
                    SessionContentSchema.UpsertMeta(connection, tx, SessionContentMigrationJournal.FingerprintKey,
                                                    bootstrap.EmptySourceFingerprint);
                    SessionContentSchema.UpsertMeta(connection, tx, SessionContentCutover.PostCutoverWriteCountKey, "0");
                    SessionContentSchema.UpsertMeta(connection, tx, "store_epoch", "1");
                }
                else
                {
                    SessionContentSchema.UpsertMeta(connection, tx, SessionContentSchema.ContentCutoverStateKey,
                                                    SessionContentSchema.ContentCutoverNone);
                }

                // 仅供测试注入中途 DDL/元数据后失败以证明整事务回滚。
                afterDdlFaultHook?.Invoke(connection, tx);

                SessionContentSchema.VerifyV3Structure(
                    connection, tx,
                    expectedStoreIdentity : v2Identity,
                    requireNormalIsolatedCutoverNone : completedBootstrap is null);
                // 与深验在同一事务内读取 schema_version cookie，避免提交后另一 DDL 的 cookie 被误缓存为已验证。
                var cookie = ReadPragmaInt64(connection, "PRAGMA schema_version;", tx);
                tx.Commit();

                lock (_stateLock)
                {
                    _verifiedStoreIdentity = v2Identity;
                    _verifiedSchemaCookie  = cookie;
                }
            }

            if (completedBootstrap is not null)
                SessionContentCutover.CheckpointWalTruncate(connection);

            return v2Identity;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException
                                      or NotSupportedException or PathTooLongException)
        {
            throw new SessionStoreDatabaseException(
                $"Failed to upgrade isolated database '{DatabasePath}' from v2 to v3: {ex.Message}", ex);
        }
    }

    private void VerifyV3OnConnection(SqliteConnection connection, SqliteTransaction? tx, bool forceDeepSchemaCheck)
    {
        var requireIsolatedNone = _mode == SessionContentDatabaseMode.IsolatedNone;
        string? expectedIdentity;
        long?   cachedCookie;
        lock (_stateLock)
        {
            expectedIdentity = requireIsolatedNone ? _verifiedStoreIdentity : _expectedStoreIdentity;
            cachedCookie     = _verifiedSchemaCookie;
        }

        var currentCookie = ReadPragmaInt64(connection, "PRAGMA schema_version;", tx);
        string verifiedIdentity;
        string cutoverState;
        if (forceDeepSchemaCheck || cachedCookie is null || cachedCookie.Value != currentCookie)
        {
            if (!TableExists(connection, tx, SessionStoreDatabase.MetaTableName))
                throw new SessionStoreDatabaseException(
                    $"Isolated v3 database '{DatabasePath}' is missing '{SessionStoreDatabase.MetaTableName}'.");

            (verifiedIdentity, cutoverState) = SessionContentSchema.VerifyV3Structure(
                connection, tx, expectedIdentity, requireIsolatedNone);
        }
        else
        {
            (verifiedIdentity, cutoverState) = SessionContentSchema.VerifyV3Metadata(
                connection, tx, expectedIdentity, requireIsolatedNone);
        }

        if (!requireIsolatedNone)
            VerifyProductionState(cutoverState, connection, tx);

        lock (_stateLock)
        {
            _verifiedStoreIdentity = verifiedIdentity;
            _verifiedSchemaCookie  = currentCookie;
        }
    }

    private void VerifyProductionState(SqliteConnection connection, SqliteTransaction? tx)
    {
        var (verifiedIdentity, cutoverState) = SessionContentSchema.VerifyV3Metadata(
            connection, tx, _expectedStoreIdentity, requireNormalIsolatedCutoverNone : false);
        if (!string.Equals(verifiedIdentity, _expectedStoreIdentity, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Store identity mismatch: expected '{_expectedStoreIdentity}', found '{verifiedIdentity}'.");

        VerifyProductionState(cutoverState, connection, tx);
    }

    private void VerifyProductionState(string cutoverState, SqliteConnection connection, SqliteTransaction? tx)
    {
        if (!string.Equals(cutoverState, SessionContentSchema.ContentCutoverCompleted, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.InconsistentMigrationState,
                $"Production v3 database requires cutover state '{SessionContentSchema.ContentCutoverCompleted}', found '{cutoverState}'.");

        var epoch = SessionContentStoreEpoch.ReadRequired(connection, tx);
        if (epoch != _expectedStoreEpoch!.Value)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Store epoch mismatch: expected {_expectedStoreEpoch.Value}, found {epoch}.");
    }

    private static void ConfigureAndVerifyWritePragmas(SqliteConnection connection)
    {
        if (connection.DefaultTimeout != ExpectedProviderTimeoutSeconds)
            throw new SessionStoreDatabaseException(
                $"Expected SQLite provider DefaultTimeout={ExpectedProviderTimeoutSeconds}s, got {connection.DefaultTimeout}s.");

        using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA busy_timeout={ExpectedBusyTimeoutMs}; " +
                                 $"PRAGMA wal_autocheckpoint={ExpectedWalAutoCheckpointPages}; " +
                                 "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;";
            pragma.ExecuteNonQuery();
        }

        var journalMode = ReadPragmaString(connection, "PRAGMA journal_mode;");
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
            throw new SessionStoreDatabaseException($"Expected PRAGMA journal_mode=wal, got '{journalMode}'.");

        var synchronous = ReadPragmaInt64(connection, "PRAGMA synchronous;");
        if (synchronous != 2)
            throw new SessionStoreDatabaseException($"Expected PRAGMA synchronous=FULL (2), got {synchronous}.");

        var foreignKeys = ReadPragmaInt64(connection, "PRAGMA foreign_keys;");
        if (foreignKeys != 1)
            throw new SessionStoreDatabaseException($"Expected PRAGMA foreign_keys=ON (1), got {foreignKeys}.");

        var busyTimeout = ReadPragmaInt64(connection, "PRAGMA busy_timeout;");
        if (busyTimeout != ExpectedBusyTimeoutMs)
            throw new SessionStoreDatabaseException(
                $"Expected PRAGMA busy_timeout={ExpectedBusyTimeoutMs}, got {busyTimeout}.");

        var walAutoCheckpoint = ReadPragmaInt64(connection, "PRAGMA wal_autocheckpoint;");
        if (walAutoCheckpoint != ExpectedWalAutoCheckpointPages)
            throw new SessionStoreDatabaseException(
                $"Expected PRAGMA wal_autocheckpoint={ExpectedWalAutoCheckpointPages}, got {walAutoCheckpoint}.");
    }

    private static void EnsureUpgradableStatus(SessionContentDatabaseAvailability availability)
    {
        if (availability.Status == SessionContentDatabaseStatus.NeedsV3Upgrade) return;

        throw availability.Status switch
        {
            SessionContentDatabaseStatus.Missing => new SessionStoreDatabaseException(
                "Isolated business database is missing; refusing to invent an empty database during upgrade."),
            SessionContentDatabaseStatus.NeedsSchema => new SessionStoreDatabaseException(
                "Isolated business database has no schema yet; use CreateNewAsync instead of UpgradeExistingV2Async."),
            SessionContentDatabaseStatus.AvailableV3 => new SessionStoreDatabaseException(
                "Isolated business database is already at schema version 3."),
            SessionContentDatabaseStatus.Unsupported => new SessionStoreDatabaseException(
                $"Isolated business database schema version {availability.SchemaVersion} is newer than supported version {SessionContentSchema.TargetSchemaVersion}; refusing to downgrade or modify."),
            _ => new SessionStoreDatabaseException(
                $"Isolated business database cannot be upgraded while status is {availability.Status}: {availability.Detail ?? "no detail"}.",
                availability.Error!)
        };
    }

    private SessionContentDatabaseAvailability InspectConnection(SqliteConnection connection, SqliteTransaction? tx)
    {
        // 核对全部非内部对象（含 view、index、trigger），防止仅有视图等对象的外来库被误判为空库。
        var objectCount = CountAllUserSchemaObjects(connection, tx);
        if (objectCount == 0)
            return new SessionContentDatabaseAvailability(SessionContentDatabaseStatus.NeedsSchema, null, null);

        if (!TableExists(connection, tx, SessionStoreDatabase.MetaTableName))
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.Damaged,
                null,
                $"The database has schema object(s) but no '{SessionStoreDatabase.MetaTableName}' table.");

        var versionText = SessionContentSchema.ReadMetaString(connection, tx, SessionStoreDatabase.SchemaVersionKey);
        if (string.IsNullOrWhiteSpace(versionText) ||
            !int.TryParse(versionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version))
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.Damaged,
                null,
                $"The '{SessionStoreDatabase.MetaTableName}' table has no readable '{SessionStoreDatabase.SchemaVersionKey}' integer.");

        if (version > SessionContentSchema.TargetSchemaVersion)
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.Unsupported,
                version,
                $"Business schema version {version} is newer than supported version {SessionContentSchema.TargetSchemaVersion}.");

        if (version < 2)
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.OlderThanV2,
                version,
                $"Business schema version {version} is older than v2; upgrade to v2 first.");

        if (version == 2)
        {
            try
            {
                SessionContentSchema.VerifyV2UpgradePreconditions(connection, tx);
                return new SessionContentDatabaseAvailability(
                    SessionContentDatabaseStatus.NeedsV3Upgrade,
                    2,
                    "Business schema version 2 is ready to upgrade to v3.");
            }
            catch (SessionStoreDatabaseException ex)
            {
                return new SessionContentDatabaseAvailability(
                    SessionContentDatabaseStatus.Damaged,
                    2,
                    ex.Message,
                    ex);
            }
        }

        // version == 3：先区分识别到的切换态与当前模式允许的状态，并在同一事务快照内核验。
        try
        {
            var requireIsolatedNone = _mode == SessionContentDatabaseMode.IsolatedNone;
            string? expectedIdentity;
            lock (_stateLock) expectedIdentity = requireIsolatedNone ? _verifiedStoreIdentity : _expectedStoreIdentity;

            using var readTx = tx is null ? connection.BeginTransaction(deferred : true) : null;
            var effectiveTx = tx ?? readTx!;
            var (verifiedIdentity, cutoverState) = SessionContentSchema.VerifyV3Structure(
                connection, effectiveTx, expectedIdentity, requireNormalIsolatedCutoverNone : false);
            var cookie = ReadPragmaInt64(connection, "PRAGMA schema_version;", effectiveTx);

            var expectedCutover = requireIsolatedNone
                ? SessionContentSchema.ContentCutoverNone
                : SessionContentSchema.ContentCutoverCompleted;
            if (cutoverState != expectedCutover)
                return new SessionContentDatabaseAvailability(
                    SessionContentDatabaseStatus.CutoverBlocked,
                    3,
                    $"v3 database is in cutover state '{cutoverState}' and does not allow mode {_mode}.");

            if (!requireIsolatedNone)
                VerifyProductionState(cutoverState, connection, effectiveTx);

            lock (_stateLock)
            {
                _verifiedStoreIdentity = verifiedIdentity;
                _verifiedSchemaCookie  = cookie;
            }

            return SessionContentDatabaseAvailability.OkV3;
        }
        catch (SessionContentStoreException ex)
        {
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.Damaged,
                3,
                ex.Message,
                ex);
        }
        catch (SessionStoreDatabaseException ex)
        {
            return new SessionContentDatabaseAvailability(
                SessionContentDatabaseStatus.Damaged,
                3,
                ex.Message,
                ex);
        }
    }

    private static string ReadPragmaString(SqliteConnection connection, string pragmaSql, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = pragmaSql;
        return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static long ReadPragmaInt64(SqliteConnection connection, string pragmaSql, SqliteTransaction? tx = null)
    {
        var cmd = SessionContentCommandCache.Rent(connection, tx, pragmaSql, Array.Empty<string>());
        var scalar = cmd.ExecuteScalar();
        if (scalar is null or DBNull)
            throw new SessionStoreDatabaseException($"PRAGMA '{pragmaSql}' returned no value.");
        return Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    private static long CountAllUserSchemaObjects(SqliteConnection connection, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static bool TableExists(SqliteConnection connection, SqliteTransaction? tx, string tableName)
    {
        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $name LIMIT 1;", "$name");
        cmd[0] = tableName;
        return cmd.ExecuteScalar() is not null;
    }

    private LeafState ReadLeafState(out string? detail)
    {
        detail = null;
        try
        {
            var attributes = File.GetAttributes(DatabasePath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0)
                return LeafState.Regular;
            detail = $"Business database '{DatabasePath}' is a directory or reparse point, not a regular file.";
            return LeafState.NotRegular;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return LeafState.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                      or PathTooLongException)
        {
            detail = $"Business database '{DatabasePath}' cannot be inspected: {ex.Message}";
            return LeafState.Unreadable;
        }
    }

    private enum LeafState
    {
        Regular,
        Missing,
        NotRegular,
        Unreadable
    }
}
