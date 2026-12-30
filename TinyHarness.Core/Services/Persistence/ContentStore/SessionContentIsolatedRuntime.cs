using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>隔离 SQLite v3 会话列表摘要（首屏读取，不触发完整协议恢复）。</para>
///     <para>Isolated SQLite v3 session list summary for first-screen reads without full protocol recovery.</para>
/// </summary>
internal sealed record SessionContentListEntry(
    string         SessionId,
    string         WorkspaceRoot,
    string         InitialModelId,
    string?        Title,
    bool           TitlePendingGeneration,
    long           LastCommitPosition,
    int            CompleteProtocolBoundary,
    long           AcknowledgedThroughCommitPosition,
    string?        ActiveRunId,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset LastActivityUtc);

/// <summary>
///     <para>
///         持有跨进程会话执行锁的隔离 v3 写入器包装器：
///         同 Session 互斥由操作系统独占文件锁保障，进程异常退出时由内核自动释放。
///     </para>
///     <para>
///         Isolated v3 writer wrapper holding the cross-process session execution lock:
///         same-session mutual exclusion is enforced by an OS exclusive file lock that is released on crash.
///     </para>
/// </summary>
internal sealed class SessionContentLockedWriter : IIncrementalSessionStoreWriter
{
    private readonly IIncrementalSessionStoreWriter _inner;
    private readonly FileStream                     _lockStream;
    private          int                            _disposed;

    internal SessionContentLockedWriter(SessionContentStoreWriter inner, FileStream lockStream)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(lockStream);
        _inner      = inner;
        _lockStream = lockStream;
        SessionId   = inner.SessionId;
    }

    public bool IsHealthy => _inner.IsHealthy;
    public string? WriteFailure => _inner.WriteFailure;
    public string SessionId { get; }
    public string SnapshotPath => _inner.SnapshotPath;
    public string StoreDirectory => _inner.StoreDirectory;
    internal SessionContentDatabase Database => ((SessionContentStoreWriter)_inner).Database;
    public long CommitSequence => _inner.CommitSequence;
    public int PersistedModelSelectionCount => _inner.PersistedModelSelectionCount;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            _inner.Dispose();
        }
        finally
        {
            _lockStream.Dispose();
        }
    }

    public Task CommitAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        _inner.CommitAsync(session, context, cancellationToken);

    public Task CommitBeforeMcpApprovalAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        _inner.CommitBeforeMcpApprovalAsync(session, context, cancellationToken);

    public Task CommitControlAsync(
        ChatSession session, ConversationContext context,
        IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken) =>
        _inner.CommitControlAsync(session, context, records, cancellationToken);

    public Task CommitExecutionIntentAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        _inner.CommitExecutionIntentAsync(session, context, cancellationToken);

    public Task<IReadOnlyList<SessionLogRecord>> AppendRecordsAsync(
        IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken) =>
        _inner.AppendRecordsAsync(records, cancellationToken);

    public IRunRecorder? CreateRunRecorder(
        string sessionId, string turnId, string runId,
        Func<CancellationToken, Task> commitInitialContext,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted) =>
        _inner.CreateRunRecorder(sessionId, turnId, runId, commitInitialContext, historyItemCommitted);

    public Task CommitExecutionIntentDeltaAsync(
        ChatSession session, SessionRun run, ToolExecutionDelta delta,
        int completeProtocolBoundary, string pendingInspectionReason, CancellationToken cancellationToken) =>
        _inner.CommitExecutionIntentDeltaAsync(session, run, delta, completeProtocolBoundary, pendingInspectionReason,
                                               cancellationToken);

    public Task CommitInspectionAcknowledgementAsync(
        ChatSession session, DateTimeOffset acknowledgedUtc, CancellationToken cancellationToken) =>
        _inner.CommitInspectionAcknowledgementAsync(session, acknowledgedUtc, cancellationToken);

    public Task<SessionContentCommitReceipt> CommitHostMcpObservationAsync(
        string? runId, SessionContentMcpImageObservationFact observation, CancellationToken cancellationToken) =>
        _inner.CommitHostMcpObservationAsync(runId, observation, cancellationToken);

    public Task<IReadOnlyList<Guid>> SaveImagesAsync(
        PreparedUserImageInput images, CancellationToken cancellationToken) =>
        _inner.SaveImagesAsync(images, cancellationToken);

    public Task<byte[]> ReadImageAsync(UserImageAttachment image, CancellationToken cancellationToken) =>
        _inner.ReadImageAsync(image, cancellationToken);

    public Task RollbackNewImagesAsync(IReadOnlyList<Guid> attachmentIds, Exception cause) =>
        _inner.RollbackNewImagesAsync(attachmentIds, cause);

    public Task CommitVisionModelRequestAsync(VisionModelRequestRecord record, CancellationToken cancellationToken) =>
        _inner.CommitVisionModelRequestAsync(record, cancellationToken);
}

/// <summary>
///     <para>
///         R3-D 隔离 SQLite v3 运行时入口：提供建库/打开、跨进程同 Session 执行锁、
///         首屏列表与轻量详情读取（不触发完整协议恢复）以及严格续聊恢复。
///     </para>
///     <para>
///         R3-D isolated SQLite v3 runtime entry point providing database open/create, cross-process same-session
///         execution locking, first-screen list and lightweight detail reads (without full protocol recovery),
///         and strict resume loading.
///     </para>
/// </summary>
internal static class SessionContentIsolatedRuntime
{
    /// <summary>
    ///     <para>在隔离目录中打开或新建 v3 业务库。</para>
    ///     <para>Opens or creates a v3 business database inside an isolated directory.</para>
    /// </summary>
    internal static async Task<SessionContentDatabase> OpenOrCreateDatabaseAsync(
        string storeDirectory, CancellationToken cancellationToken)
    {
        var db           = new SessionContentDatabase(storeDirectory);
        var availability = await db.ProbeAvailabilityAsync(cancellationToken).ConfigureAwait(false);
        if (availability.Status == SessionContentDatabaseStatus.Missing)
            await db.CreateNewAsync(cancellationToken).ConfigureAwait(false);
        else if (availability.Status != SessionContentDatabaseStatus.AvailableV3)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Isolated v3 database at '{storeDirectory}' is not available (status={availability.Status}, detail={availability.Detail}).",
                availability.Error);
        return db;
    }

    /// <summary>
    ///     <para>获取跨进程同 Session 独占执行锁；锁已被持有时抛出 <see cref="SessionStoreException" />。</para>
    ///     <para>Acquires the cross-process exclusive execution lock for a session; throws <see cref="SessionStoreException" /> if already held.</para>
    /// </summary>
    internal static FileStream AcquireSessionLock(string storeDirectory, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new ArgumentException("A session id must contain exactly 32 hexadecimal characters.",
                                        nameof(sessionId));

        Directory.CreateDirectory(storeDirectory);
        var normalizedId = sessionId.ToLowerInvariant();
        var lockPath     = Path.Combine(storeDirectory, $"{normalizedId}.lock");
        SessionStorePaths.EnsureStoreLeaf(storeDirectory, lockPath);
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new SessionStoreException($"Session '{normalizedId}' is already open by another writer.", ex);
        }
    }

    /// <summary>
    ///     <para>获取执行锁并创建绑定到隔离 v3 存储的写入器；释放写入器时自动释放锁。</para>
    ///     <para>Acquires the execution lock and creates a writer bound to the isolated v3 store; disposing the writer releases the lock.</para>
    /// </summary>
    internal static SessionContentLockedWriter CreateLockedWriter(
        SessionContentIncrementalStore       store,
        string                               sessionId,
        IReadOnlyDictionary<string, string>? knownSecrets = null,
        bool                                 ownsStore    = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        var lockStream = AcquireSessionLock(store.Database.StoreDirectory, sessionId);
        try
        {
            var writer = new SessionContentStoreWriter(store, sessionId, knownSecrets, ownsStore);
            return new SessionContentLockedWriter(writer, lockStream);
        }
        catch
        {
            lockStream.Dispose();
            throw;
        }
    }

    /// <summary>
    ///     <para>读取首屏会话列表摘要，仅查询 <c>session</c> 表索引，不触发完整协议恢复。</para>
    ///     <para>Reads first-screen session list summaries from the session table index without full protocol recovery.</para>
    /// </summary>
    internal static async Task<IReadOnlyList<SessionContentListEntry>> ListSessionsAsync(
        SessionContentDatabase db, int limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var       cmd  = conn.CreateCommand();
        cmd.CommandText = SessionContentQueryStore.ListSessionsFirstPageSql;
        cmd.Parameters.AddWithValue("$upperActivity", long.MaxValue);
        cmd.Parameters.AddWithValue("$limit", limit);

        var results = new List<SessionContentListEntry>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            results.Add(ReadListEntry(reader));
        return results;
    }

    /// <summary>
    ///     <para>按会话 ID 读取轻量详情元数据，不触发完整协议恢复。</para>
    ///     <para>Reads lightweight detail metadata for a session id without full protocol recovery.</para>
    /// </summary>
    internal static async Task<SessionContentListEntry?> ReadSessionDetailAsync(
        SessionContentDatabase db, string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var       cmd  = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.session_id, s.workspace_root, s.initial_model_id, s.title, s.title_pending_generation,
                   s.last_commit_position, s.complete_protocol_boundary, s.acknowledged_through_commit_position,
                   s.active_run_id, s.created_utc, s.updated_utc, s.last_activity_utc
            FROM session s
            WHERE s.session_id = $sid
              AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId.ToLowerInvariant());

        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadListEntry(reader)
            : null;
    }

    /// <summary>
    ///     <para>严格读取持久化会话快照供 <see cref="SessionResume.Restore" /> 续聊使用。</para>
    ///     <para>Reads a strict persisted session snapshot for <see cref="SessionResume.Restore" /> continuation.</para>
    /// </summary>
    internal static Task<PersistedSession> ReadPersistedSessionAsync(
        SessionContentDatabase db, string sessionId, CancellationToken cancellationToken) =>
        SessionContentResumeReader.ReadPersistedSessionAsync(db, sessionId, cancellationToken);

    private static SessionContentListEntry ReadListEntry(SqliteDataReader reader) => new(
        SessionId                         : reader.GetString(0),
        WorkspaceRoot                     : reader.GetString(1),
        InitialModelId                    : reader.GetString(2),
        Title                             : reader.IsDBNull(3) ? null : reader.GetString(3),
        TitlePendingGeneration            : reader.GetInt64(4) != 0,
        LastCommitPosition                : reader.GetInt64(5),
        CompleteProtocolBoundary          : reader.GetInt32(6),
        AcknowledgedThroughCommitPosition : reader.GetInt64(7),
        ActiveRunId                       : reader.IsDBNull(8) ? null : reader.GetString(8),
        CreatedUtc                        : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)),
        UpdatedUtc                        : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(10)),
        LastActivityUtc                   : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)));
}

#if DEBUG
/// <summary>
///     <para>仅供 Debug 双进程隔离探针共用的严格路径校验器，拒绝重解析点、越界路径与非本轮临时根。</para>
///     <para>Shared strict path validator for Debug dual-process probes; rejects reparse points, escapes, and non-run roots.</para>
/// </summary>
internal static class R3DProbePaths
{
    internal static bool TryValidateIsolatedRoot(string root, out string fullRoot, out string? error)
    {
        fullRoot = string.Empty;
        error    = null;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
        {
            error = $"Isolated root must be fully qualified: '{root}'.";
            return false;
        }

        fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var leafName = Path.GetFileName(fullRoot);
        var lastDash = leafName.LastIndexOf('-');
        if (!leafName.StartsWith("r3d-", StringComparison.OrdinalIgnoreCase) ||
            lastDash < 4 ||
            !Guid.TryParseExact(leafName[(lastDash + 1)..], "N", out _))
        {
            error = $"Isolated root must be a run-scoped 'r3d-*-<32-hex-guid>' directory: '{fullRoot}'.";
            return false;
        }

        var directParent = Path.GetDirectoryName(fullRoot);
        if (string.IsNullOrEmpty(directParent) ||
            !string.Equals(Path.GetFileName(directParent), ".tmp", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Isolated root direct parent must be '.tmp': '{fullRoot}'.";
            return false;
        }

        var tempParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())));
        if (string.IsNullOrEmpty(tempParent) ||
            !string.Equals(fullRoot, tempParent, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Isolated root '{fullRoot}' must match parent of child TEMP '{tempParent}'.";
            return false;
        }

        if (!Directory.Exists(fullRoot))
        {
            error = $"Isolated root does not exist: '{fullRoot}'.";
            return false;
        }

        for (var current = fullRoot; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            if ((Directory.Exists(current) || File.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            {
                error = $"Isolated root ancestor must not be a reparse point: '{current}'.";
                return false;
            }
            if (string.Equals(Path.GetFileName(current), ".tmp", StringComparison.OrdinalIgnoreCase))
                break;
        }

        return true;
    }

    internal static string EnsureChildPath(string fullRoot, string relativeName)
    {
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativeName));
        if (!combined.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Derived path escapes isolated root: '{combined}'.");
        if ((Directory.Exists(combined) || File.Exists(combined)) &&
            (File.GetAttributes(combined) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Derived path must not be a reparse point: '{combined}'.");
        return combined;
    }

    internal static bool TryPreflightProbe(string fullRoot, string mode, string tag, out string? error)
    {
        error = null;
        try
        {
            var storeDir = EnsureChildPath(fullRoot, "isolated-store");
            _ = EnsureChildPath(fullRoot, "workspace");
            var effectsDir = EnsureChildPath(fullRoot, "effects");
            var readyFile  = EnsureChildPath(fullRoot, $"{tag}.ready");
            _ = EnsureChildPath(fullRoot, $"{tag}.release");

            if (Directory.Exists(storeDir))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(storeDir))
                {
                    if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    {
                        error = $"Entry inside isolated-store must not be a reparse point: '{entry}'.";
                        return false;
                    }
                }
            }

            if (File.Exists(readyFile))
            {
                error = $"Ready target already exists: '{readyFile}'.";
                return false;
            }

            if (mode is "hold-and-write" or "crash-hold" or "crash-after-tool-side-effect")
            {
                var sessionFile = EnsureChildPath(fullRoot, $"{tag}.session");
                if (File.Exists(sessionFile))
                {
                    error = $"Session signal target already exists: '{sessionFile}'.";
                    return false;
                }
            }

            if (mode == "crash-after-tool-side-effect")
            {
                var approvedFile = EnsureChildPath(fullRoot, $"{tag}.approved");
                var markerFile   = EnsureChildPath(effectsDir, "side-effect-marker.txt");
                if (File.Exists(approvedFile) || Directory.Exists(approvedFile) ||
                    File.Exists(markerFile) || Directory.Exists(markerFile))
                {
                    error = "Pre-existing target for crash-after-tool-side-effect is forbidden.";
                    return false;
                }
            }

            if (mode == "inspect-confirm-and-continue")
            {
                var afterAckMarker = EnsureChildPath(effectsDir, "after-ack-marker.txt");
                if (File.Exists(afterAckMarker) || Directory.Exists(afterAckMarker))
                {
                    error = $"Pre-existing after-ack marker target is forbidden: '{afterAckMarker}'.";
                    return false;
                }
            }

            return true;
        }
        catch (InvalidOperationException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
#endif
