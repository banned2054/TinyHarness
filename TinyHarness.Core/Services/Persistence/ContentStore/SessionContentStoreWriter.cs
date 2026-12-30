using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         隔离 SQLite v3 增量写入接缝：支持事务 A 原子执行意图提交、检查确认与隔离图片输入暂存，
///         全部游标与内存投影仅在 SQLite 事务确认后推进。
///     </para>
///     <para>
///         Isolated SQLite v3 incremental writer seam supporting atomic Transaction A execution-intent commits,
///         inspection acknowledgement, and isolated image attachment staging; all cursors and in-memory projections
///         advance strictly after SQLite confirmation.
///     </para>
/// </summary>
internal interface IIncrementalSessionStoreWriter : ISessionStoreWriter
{
    /// <summary>
    ///     <para>在 MCP 启动审批允许追加消息前建立回合和运行记录。</para>
    ///     <para>Persists the turn and run before MCP startup approval can accept amendments.</para>
    /// </summary>
    Task CommitBeforeMcpApprovalAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken);

    Task CommitExecutionIntentDeltaAsync(
        ChatSession        session,
        SessionRun         run,
        ToolExecutionDelta delta,
        int                completeProtocolBoundary,
        string             pendingInspectionReason,
        CancellationToken  cancellationToken);

    Task CommitInspectionAcknowledgementAsync(
        ChatSession       session,
        DateTimeOffset    acknowledgedUtc,
        CancellationToken cancellationToken);

    Task<SessionContentCommitReceipt> CommitHostMcpObservationAsync(
        string?                               runId,
        SessionContentMcpImageObservationFact observation,
        CancellationToken                     cancellationToken);

    Task<IReadOnlyList<Guid>> SaveImagesAsync(PreparedUserImageInput images, CancellationToken cancellationToken);

    Task<byte[]> ReadImageAsync(UserImageAttachment image, CancellationToken cancellationToken);

    Task RollbackNewImagesAsync(IReadOnlyList<Guid> attachmentIds, Exception cause);

    Task CommitVisionModelRequestAsync(VisionModelRequestRecord record, CancellationToken cancellationToken);
}

/// <summary>
///     <para>单次已确认增量批次的只读观测记录（含真实规范载荷字节数），仅在显式挂载观察钩子时传递。</para>
///     <para>Read-only observation of one confirmed incremental batch (including canonical payload bytes), emitted only when an observer is attached.</para>
/// </summary>
internal sealed record SessionContentCommittedBatchObservation(
    long CommitPosition,
    int  FactCount,
    int  CanonicalPayloadBytes);

/// <summary>
///     <para>
///         基于隔离 SQLite v3 <see cref="SessionContentIncrementalStore" /> 的 Core 运行时写入适配层。
///         仅用于显式隔离接入（生产默认仍走旧 JSONL），提供完整事务 A/B、控制与授权审计、检查确认及重开恢复，
///         全部游标与内存投影仅在 SQLite 事务确认后推进。
///     </para>
///     <para>
///         Core runtime writer adapter backed by the isolated SQLite v3
///         <see cref="SessionContentIncrementalStore" />. Used strictly via explicit isolated wiring (leaving
///         production JSONL defaults untouched), providing Transaction A/B, control and grant-audit persistence,
///         inspection acknowledgement, and reopen recovery with confirm-before-advance cursors.
///     </para>
/// </summary>
internal sealed class SessionContentStoreWriter : IIncrementalSessionStoreWriter
{
    private readonly SessionContentIncrementalStore       _incrementalStore;
    private readonly bool                                 _ownsStore;
    private readonly IReadOnlyDictionary<string, string>? _knownSecrets;
    private readonly SecretRedactor                       _redactor;
    private readonly SemaphoreSlim                        _gate = new(1, 1);
    private readonly HashSet<string>                      _finishedRunIds = new(StringComparer.Ordinal);
    private readonly string                               _writerEpoch = Guid.NewGuid().ToString("N")[..12];

    private bool    _sessionCreated;
    private long    _lastCommittedPosition;
    private int     _persistedTurnCount;
    private int     _persistedModelSelectionCount;
    private int     _persistedInstructionRecordCount;
    private string? _lastPersistedCompactionKey;
    private int     _persistedProtocolIndex;
    private int     _persistedCompleteProtocolBoundary;
    private int     _persistedLogicalCompleteBoundary;
    private int     _persistedUnrecoveredTailCount;
    private int     _persistedHiddenProtocolCount;
    private string? _activeRunId;
    private string? _activeTurnId;
    private string? _pendingRecoveryRunId;
    private long    _nextCommitOrdinal;
    private long    _nextEventOrdinal;
    private string? _lastSubmittedCommitId;
    private string? _writeFailure;
    private volatile bool _poisoned;
    private bool    _disposed;

    private SessionContentRunRecorder? _activeRecorder;
    private SessionTurn? _pendingUserTurn;
    private long _pendingUserPosition;

    internal SessionContentStoreWriter(
        SessionContentIncrementalStore       incrementalStore,
        string                               sessionId,
        IReadOnlyDictionary<string, string>? knownSecrets = null,
        bool                                 ownsStore    = false)
    {
        ArgumentNullException.ThrowIfNull(incrementalStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
            throw new ArgumentException("A session id must contain exactly 32 hexadecimal characters.",
                                        nameof(sessionId));

        _incrementalStore = incrementalStore;
        SessionId         = sessionId.ToLowerInvariant();
        _knownSecrets     = knownSecrets;
        _redactor         = new SecretRedactor(knownSecrets);
        _ownsStore        = ownsStore;
    }

    internal string SessionId { get; }

    internal SessionContentIncrementalStore IncrementalStore => _incrementalStore;

    /// <summary>
    ///     <para>可选的事务提交前故障注入钩子（仅用于隔离测试）。</para>
    ///     <para>Optional pre-commit fault injection hook for isolated tests.</para>
    /// </summary>
    internal Action<SqliteConnection, SqliteTransaction>? BeforeCommitFaultHook { get; set; }

    /// <summary>
    ///     <para>可选的事务提交后响应丢失注入钩子（仅用于隔离测试）。</para>
    ///     <para>Optional post-commit uncertain-response fault hook for isolated tests.</para>
    /// </summary>
    internal Action? AfterCommitUncertainHook { get; set; }

    /// <summary>
    ///     <para>可选的已确认批次观察钩子（未设置时不保留任何历史批次列表）。</para>
    ///     <para>Optional observer invoked after each confirmed batch; retains no history in memory when unset.</para>
    /// </summary>
    internal Action<SessionContentCommittedBatchObservation>? BatchCommittedObserver { get; set; }

    /// <summary>
    ///     <para>最近一次发起提交使用的稳定 <c>CommitId</c>，供响应丢失后重开只读核对使用。</para>
    ///     <para>The most recent stable <c>CommitId</c> submitted by this writer, used for read-only reconciliation after lost responses.</para>
    /// </summary>
    internal string? LastSubmittedCommitId => Volatile.Read(ref _lastSubmittedCommitId);

    internal int PersistedProtocolIndex => _persistedProtocolIndex;

    public bool    IsHealthy                    => !_poisoned && !_incrementalStore.IsWritePoisoned;
    public string? WriteFailure                 => _poisoned ? _writeFailure : _incrementalStore.PoisonReason ?? _writeFailure;
    public string  SnapshotPath                 => _incrementalStore.Database.DatabasePath;
    internal SessionContentDatabase Database     => _incrementalStore.Database;
    public string  StoreDirectory               => _incrementalStore.Database.StoreDirectory;
    public long    CommitSequence               => _lastCommittedPosition;
    public int     PersistedModelSelectionCount => _persistedModelSelectionCount;

    /// <summary>
    ///     <para>重开隔离业务库中既有会话并从磁盘 SQLite 续种提交游标与边界，绝不依赖旧内存状态。</para>
    ///     <para>Reopens an existing session in the isolated v3 database and seeds cursors directly from SQLite.</para>
    /// </summary>
    internal static async Task<SessionContentStoreWriter> OpenExistingAsync(
        SessionContentIncrementalStore       incrementalStore,
        string                               sessionId,
        IReadOnlyDictionary<string, string>? knownSecrets      = null,
        bool                                 ownsStore         = false,
        CancellationToken                    cancellationToken = default)
    {
        await incrementalStore.Database.EnsureProductionWritableAsync(cancellationToken, sessionId)
                                       .ConfigureAwait(false);
        var snapshot = await incrementalStore.ReadSessionSnapshotAsync(sessionId, cancellationToken)
                                             .ConfigureAwait(false);
        var writer = new SessionContentStoreWriter(incrementalStore, sessionId, knownSecrets, ownsStore)
        {
            _sessionCreated        = true,
            _lastCommittedPosition = snapshot.LastCommitPosition,
            _activeRunId           = snapshot.ActiveRunId
        };

        await using var conn = await incrementalStore.Database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                     .ConfigureAwait(false);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM session_turn WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", writer.SessionId);
            writer._persistedTurnCount = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT event_kind, COUNT(*)
                FROM session_control_event
                WHERE session_id = $sid AND event_kind IN ('model-selection', 'project-instructions')
                GROUP BY event_kind;
                """;
            cmd.Parameters.AddWithValue("$sid", writer.SessionId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var kind  = reader.GetString(0);
                var count = reader.GetInt32(1);
                if (kind == "model-selection") writer._persistedModelSelectionCount = count;
                else if (kind == "project-instructions") writer._persistedInstructionRecordCount = count;
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT cp.fold_start_message_index, cp.fold_end_message_index, b.sha256
                FROM context_checkpoint cp
                JOIN content_blob b ON b.session_id = cp.session_id AND b.content_id = cp.summary_content_id
                WHERE cp.session_id = $sid AND cp.status = 'active'
                ORDER BY cp.checkpoint_ordinal DESC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$sid", writer.SessionId);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
                writer._lastPersistedCompactionKey = $"{reader.GetInt32(0)}:{reader.GetInt32(1)}:{reader.GetString(2)}";
        }

        var (nextProtoIdx, hiddenCount, logicalComplete, unrecoveredTail) =
            SessionContentIncrementalStore.ReadProtocolCursorState(conn, writer.SessionId, snapshot.CompleteProtocolBoundary);
        writer._persistedProtocolIndex            = nextProtoIdx;
        writer._persistedCompleteProtocolBoundary = snapshot.CompleteProtocolBoundary;
        writer._persistedHiddenProtocolCount      = hiddenCount;
        writer._persistedLogicalCompleteBoundary  = logicalComplete;
        writer._persistedUnrecoveredTailCount     = unrecoveredTail;

        foreach (var run in snapshot.Runs)
        {
            if (run.Status is not null || run.IsDetachedByRecovery)
                writer._finishedRunIds.Add(run.RunId);
            if (string.Equals(run.RunId, snapshot.ActiveRunId, StringComparison.Ordinal))
                writer._activeTurnId = run.TurnId;
        }

        if (snapshot.ActiveRunId is not null)
        {
            writer._pendingRecoveryRunId = snapshot.ActiveRunId;
        }
        else if (unrecoveredTail > 0 && snapshot.Runs.Count > 0)
        {
            writer._pendingRecoveryRunId = snapshot.Runs[^1].RunId;
        }

        return writer;
    }

    /// <summary>
    ///     <para>显式恢复崩溃遗留的悬空活动 Run 与未配对协议尾部，不补造 Run 终态，保留全部未知副作用与阻断。</para>
    ///     <para>Explicitly recovers a dangling active run and unpaired protocol tail without fabricating run status.</para>
    /// </summary>
    internal async Task<SessionContentCommitReceipt> RecoverDanglingRunAsync(
        string            previousRunId,
        int               rewoundToProtocolBoundary,
        string            reason,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var fact = new RecoverSessionFact(previousRunId, rewoundToProtocolBoundary, reason, NextEventIdLocked());
            SessionContentCommitReceipt receipt;
            try
            {
                receipt = await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
            }
            catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                ApplyConfirmedRecoveryLocked(previousRunId);
                throw;
            }

            ApplyConfirmedRecoveryLocked(previousRunId);
            return receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ApplyConfirmedRecoveryLocked(string previousRunId)
    {
        _activeRunId          = null;
        _activeTurnId         = null;
        _pendingRecoveryRunId = null;
        _finishedRunIds.Add(previousRunId);
        // 显式恢复将当前未恢复尾部逻辑隐藏，清零未恢复尾部计数并累入已隐藏偏移。
        _persistedHiddenProtocolCount  += _persistedUnrecoveredTailCount;
        _persistedUnrecoveredTailCount  = 0;
    }

    /// <summary>
    ///     <para>提交宿主独立 MCP 图片预读观察事实（无工具调用 ID，状态为 Unknown 时阻断副作用派发）。</para>
    ///     <para>Commits a standalone host MCP image pre-read observation fact (blocks side-effect dispatch while Unknown).</para>
    /// </summary>
    public async Task<SessionContentCommitReceipt> CommitHostMcpObservationAsync(
        string?                               runId,
        SessionContentMcpImageObservationFact observation,
        CancellationToken                     cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var fact = new RecordHostMcpImageObservationFact(runId, observation, NextEventIdLocked());
            return await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>将已验证的用户图片原件原子写入外部附件目录；中途失败时自动回滚清理本次新建文件。</para>
    ///     <para>Atomically persists validated user image originals to the external attachment directory, rolling back newly created files on failure.</para>
    /// </summary>
    public async Task<IReadOnlyList<Guid>> SaveImagesAsync(
        PreparedUserImageInput images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(images);
        cancellationToken.ThrowIfCancellationRequested();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var added = new List<Guid>(images.Input.Attachments.Length);
        try
        {
            EnsureHealthy();
            await _incrementalStore.Database.EnsureProductionWritableAsync(cancellationToken, SessionId)
                                            .ConfigureAwait(false);
            var storeRoot = _incrementalStore.Database.StoreDirectory;
            foreach (var attachment in images.Input.Attachments)
            {
                if (!images.Originals.TryGetValue(attachment.Id, out var bytes))
                    throw new InvalidDataException($"Missing image bytes for attachment '{attachment.Id}'.");

                var bytesArray = bytes.ToArray();
                var expectedSha = attachment.Sha256.ToLowerInvariant();
                SessionContentAttachmentStore.ValidateImageBytes(
                    attachment.MimeType, bytesArray, attachment.ByteLength, expectedSha);

                var attIdHex   = attachment.Id.ToString("N");
                var relPath    = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionId, attIdHex);
                var finalPath  = SessionContentAttachmentStore.ResolveContainedRelativePath(storeRoot, relPath);
                var sessionDir = Path.GetDirectoryName(finalPath)!;
                SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                    storeRoot, sessionDir, createMissingDirectories : true);

                if (File.Exists(finalPath))
                {
                    SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                        storeRoot, finalPath, createMissingDirectories : false);
                    await SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(
                        finalPath, attachment.MimeType, attachment.ByteLength, expectedSha, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                string? pendingPath = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    pendingPath = Path.Combine(sessionDir, $"{Guid.NewGuid():N}.pending");
                    SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                        storeRoot, pendingPath, createMissingDirectories : false);

                    await using (var stream = new FileStream(
                        pendingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough))
                    {
                        await stream.WriteAsync(bytesArray, cancellationToken).ConfigureAwait(false);
                        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        stream.Flush(flushToDisk : true);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                        storeRoot, finalPath, createMissingDirectories : false);
                    File.Move(pendingPath, finalPath, overwrite : false);
                    pendingPath = null;
                    added.Add(attachment.Id);
                }
                finally
                {
                    if (pendingPath is not null && File.Exists(pendingPath))
                    {
                        SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                            storeRoot, pendingPath, createMissingDirectories : false);
                        File.Delete(pendingPath);
                    }
                }
            }

            return added;
        }
        catch (Exception ex) when (added.Count > 0)
        {
            await RollbackNewImagesAsync(added, ex).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>先经只读事务核验会话未墓碑且附件状态为 <c>active</c>，再有界读取并校验外部图片原件。</para>
    ///     <para>Verifies the session is not tombstoned and the attachment is <c>active</c> in a read-only transaction before bounded verified disk read.</para>
    /// </summary>
    public async Task<byte[]> ReadImageAsync(UserImageAttachment image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();

        var storeRoot   = _incrementalStore.Database.StoreDirectory;
        var attIdHex    = image.Id.ToString("N");
        var expectedSha = image.Sha256.ToLowerInvariant();
        var relPath     = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionId, attIdHex);

        try
        {
            // 读盘前先经单次只读事务核验会话未墓碑且附件状态为 active，防止暴露孤立或已删除原件。
            await using (var conn = await _incrementalStore.Database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                           .ConfigureAwait(false))
            {
                using var readTx = conn.BeginTransaction(deferred : true);
                using (var sCmd = conn.CreateCommand())
                {
                    sCmd.Transaction = readTx;
                    sCmd.CommandText = "SELECT COUNT(*) FROM session_tombstone WHERE session_id = $sid;";
                    sCmd.Parameters.AddWithValue("$sid", SessionId);
                    if (Convert.ToInt64(sCmd.ExecuteScalar(), CultureInfo.InvariantCulture) > 0)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Session '{SessionId}' is tombstoned; refusing to read image attachment '{image.Id}'.");
                }

                using (var aCmd = conn.CreateCommand())
                {
                    aCmd.Transaction = readTx;
                    aCmd.CommandText = """
                        SELECT relative_path, mime_type, byte_length, sha256, state
                        FROM session_attachment
                        WHERE session_id = $sid AND attachment_id = $aid;
                        """;
                    aCmd.Parameters.AddWithValue("$sid", SessionId);
                    aCmd.Parameters.AddWithValue("$aid", attIdHex);
                    using var reader = aCmd.ExecuteReader();
                    if (!reader.Read())
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.AttachmentMissingOrDamaged,
                            $"Image attachment '{image.Id}' is not registered in session '{SessionId}'.");

                    var dbRelPath = reader.GetString(0);
                    var dbMime    = reader.GetString(1);
                    var dbLength  = reader.GetInt32(2);
                    var dbSha     = reader.GetString(3);
                    var dbState   = reader.GetString(4);
                    if (!string.Equals(dbState, "active", StringComparison.Ordinal))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.AttachmentMissingOrDamaged,
                            $"Image attachment '{image.Id}' is in state '{dbState}', expected 'active'.");
                    if (!string.Equals(dbRelPath, relPath, StringComparison.Ordinal) ||
                        !string.Equals(dbMime, image.MimeType, StringComparison.Ordinal) ||
                        dbLength != image.ByteLength ||
                        !string.Equals(dbSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.AttachmentMissingOrDamaged,
                            $"Image attachment '{image.Id}' metadata does not match registered row.");
                }
            }

            var fullPath = SessionContentAttachmentStore.ResolveContainedRelativePath(storeRoot, relPath);
            SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                storeRoot, fullPath, createMissingDirectories : false);
            return await SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(
                fullPath, image.MimeType, image.ByteLength, expectedSha, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not SessionContentStoreException)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.AttachmentMissingOrDamaged,
                $"External image attachment '{image.Id}' is missing or damaged: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>在确定未提交失败后删除未被数据库引用的新建外部图片；不确定提交结果时保守保留。</para>
    ///     <para>Deletes newly staged external images unreferenced by the database after definite failures; retains them conservatively on uncertain outcomes.</para>
    /// </summary>
    public async Task RollbackNewImagesAsync(IReadOnlyList<Guid> attachmentIds, Exception cause)
    {
        if (attachmentIds is not { Count: > 0 }) return;

        // 不确定提交结果时保守保留原件，避免误删可能已落盘事务引用的附件。
        if (cause is SessionContentStoreException
            {
                Category : SessionContentErrorCategory.UncertainCommitOutcome or
                           SessionContentErrorCategory.CancelledDuringExecution or
                           SessionContentErrorCategory.CancelledAfterCommit
            })
        {
            return;
        }

        var storeRoot = _incrementalStore.Database.StoreDirectory;
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var conn = await _incrementalStore.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None)
                                                          .ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT attachment_id FROM session_attachment WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", SessionId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) referenced.Add(reader.GetString(0));
        }
        catch
        {
            // DB 无法确认无引用时保守保留外部原件，绝不误删已引用文件。
            return;
        }

        List<Exception>? cleanupErrors = null;
        foreach (var id in attachmentIds)
        {
            var attIdHex = id.ToString("N");
            if (referenced.Contains(attIdHex)) continue;
            try
            {
                var relPath  = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionId, attIdHex);
                var fullPath = SessionContentAttachmentStore.ResolveContainedRelativePath(storeRoot, relPath);
                SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                    storeRoot, fullPath, createMissingDirectories : false);
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch (Exception cleanupEx)
            {
                (cleanupErrors ??= []).Add(cleanupEx);
            }
        }

        if (cleanupErrors is { Count: > 0 })
            throw new AggregateException([cause, ..cleanupErrors]);
    }

    /// <summary>
    ///     <para>提交单次辅助视觉模型请求的用量与结果审计事实。</para>
    ///     <para>Commits usage and outcome audit facts for a single auxiliary vision model request.</para>
    /// </summary>
    public async Task CommitVisionModelRequestAsync(
        VisionModelRequestRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var trust = SessionContentRunRecorder.ClassifyUsageTrustLevel(
                record.Outcome, record.InputTokens, record.CachedInputTokens,
                record.OutputTokens, record.ReasoningTokens);
            var fact = new RecordModelRequestFact(
                RequestId : $"{record.RunId}:vision:{record.ObservationId}",
                RunId : record.RunId,
                RequestKind : "vision",
                ModelId : record.ModelId,
                Protocol : record.ChatApi == ChatApiKind.Responses ? "responses" : "chat-completions",
                Outcome : record.Outcome,
                StartedUtcMs : record.StartedUtcMs,
                EndedUtcMs : Math.Max(record.StartedUtcMs, record.EndedUtcMs),
                RawInputTokens : record.InputTokens,
                RawCachedInputTokens : record.CachedInputTokens,
                RawOutputTokens : record.OutputTokens,
                RawReasoningTokens : record.ReasoningTokens,
                UsageTrustLevel : trust,
                EstimatedBudgetTokens : record.EstimatedBudgetTokens > 0 ? record.EstimatedBudgetTokens : null,
                AuditEventId : NextEventIdLocked());
            await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    ///     <para>将当前上下文压缩检查点与保留原话片段作为独立批次落盘，并在命中敏感信息时扣留摘要。</para>
    ///     <para>Persists the current context compaction checkpoint and retained spans in an independent batch, withholding sensitive summaries.</para>
    /// </summary>
    internal async Task CommitCompactionCheckpointAsync(
        ConversationContext context, ContextChange? change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.Position.HasState) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var fact = await BuildCompactionCheckpointFactLockedAsync(context, change, cancellationToken)
                           .ConfigureAwait(false);
            var key = ComputeCompactionKey(context.Position.FoldStartMessageIndex,
                                           context.Position.FoldEndMessageIndex,
                                           context.State.Summary);
            try
            {
                await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
            }
            catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                _lastPersistedCompactionKey = key;
                throw;
            }

            _lastPersistedCompactionKey = key;
        }
        finally
        {
            _gate.Release();
        }
    }

    public IRunRecorder CreateRunRecorder(
        string                                                  sessionId,
        string                                                  turnId,
        string                                                  runId,
        Func<CancellationToken, Task>                           commitInitialContext,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted) =>
        CreateRunRecorder(sessionId, turnId, runId, commitInitialContext, historyItemCommitted, historyPublishError : null);

    internal IRunRecorder CreateRunRecorder(
        string                                                  sessionId,
        string                                                  turnId,
        string                                                  runId,
        Func<CancellationToken, Task>                           commitInitialContext,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted,
        Action<Exception>?                                      historyPublishError)
    {
        var recorder = new SessionContentRunRecorder(this, sessionId, turnId, runId, commitInitialContext,
                                                     _knownSecrets, historyItemCommitted, historyPublishError);
        _activeRecorder = recorder;
        return recorder;
    }

    public Task CommitAsync(ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, false, cancellationToken);

    public Task CommitBeforeMcpApprovalAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        CommitCoreAsync(session, context, true, cancellationToken);

    private async Task CommitCoreAsync(
        ChatSession session, ConversationContext context, bool beforeMcpApproval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        EnsureMatchingSession(session);

        List<SessionHistoryItem>? ruleItems = null;
        SessionContentRunRecorder? publisher = null;
        long publishedPosition = 0;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            for (var i = _persistedLogicalCompleteBoundary; i < context.Messages.Count; i++)
            {
                var message = context.Messages[i];
                if (message.TextItems is null) continue;
                try
                {
                    new PersistedMessage
                    {
                        Role = message.Role.ToString(), Content = message.Content, TextItems = message.TextItems
                    }.ValidateTextItems();
                }
                catch (InvalidDataException ex)
                {
                    throw new SessionStoreException($"Invalid text items at message {i}: {ex.Message}", ex);
                }
            }
            await EnsureSessionCreatedLockedAsync(session, cancellationToken).ConfigureAwait(false);

            // 若重开时存在悬空 active_run_id，或正在推进新回合/项目指令且存在未配对尾部，
            // 先以独立前置批次脱离并回退；仅在给当前活动 Run 补写 FinishRunFact 时不误脱离。
            var advancingToNewTurnOrInstructions =
                _persistedTurnCount < session.Turns.Count ||
                _persistedInstructionRecordCount < context.ProjectInstructionRecords.Count;
            if (_pendingRecoveryRunId is not null || (_persistedUnrecoveredTailCount > 0 && advancingToNewTurnOrInstructions))
            {
                var recoveryRunId = _pendingRecoveryRunId ?? _activeRunId ??
                                    (_persistedTurnCount > 0 && _persistedTurnCount <= session.Turns.Count &&
                                     session.Turns[_persistedTurnCount - 1].Runs.Count > 0
                                        ? session.Turns[_persistedTurnCount - 1].Runs[^1].Id
                                        : null);
                if (recoveryRunId is not null)
                {
                    var recoveryFact = new RecoverSessionFact(
                        recoveryRunId,
                        _persistedCompleteProtocolBoundary,
                        "Detach dangling active run and rewind unpaired protocol tail before continuing.",
                        NextEventIdLocked());
                    try
                    {
                        await CommitFactsLockedAsync([recoveryFact], cancellationToken).ConfigureAwait(false);
                    }
                    catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
                    {
                        ApplyConfirmedRecoveryLocked(recoveryRunId);
                        throw;
                    }

                    ApplyConfirmedRecoveryLocked(recoveryRunId);
                }
            }

            var facts = new List<SessionContentFact>();
            var nextProtocolIndex            = _persistedProtocolIndex;
            var nextCompleteProtocolBoundary = _persistedCompleteProtocolBoundary;
            var nextLogicalCompleteBoundary  = _persistedLogicalCompleteBoundary;
            var nextUnrecoveredTailCount     = _persistedUnrecoveredTailCount;
            var nextHiddenProtocolCount      = _persistedHiddenProtocolCount;
            var nextTurnCount                = _persistedTurnCount;
            var nextModelSelectionCount      = _persistedModelSelectionCount;
            var nextInstructionRecordCount   = _persistedInstructionRecordCount;
            string? nextCompactionKey        = _lastPersistedCompactionKey;
            string? pendingActiveRunId       = _activeRunId;
            string? pendingActiveTurnId      = _activeTurnId;
            string? finishedRunId            = null;
            string? committedUserDisplayId   = null;

            // 无选择记录的旧会话仍需保留首次绑定的端点和协议，不能从后续切换反推。
            if (_lastCommittedPosition == 0 && session.ModelSelections.Count == 0)
            {
                facts.Add(new RecordControlEventFact(
                    "audit",
                    SessionContentResumeReader.SerializeInitialModelAudit(session.InitialModel),
                    NextEventIdLocked()));
            }

            // 从旧会话恢复的保守阻断可能没有对应的 v3 工具事件，首次落库时单独保留。
            if (_lastCommittedPosition == 0 && session.InspectionAcknowledgedUtc is null &&
                session.PendingInspectionReason is { Length: > 0 } reason)
            {
                var marker = new System.Text.Json.Nodes.JsonObject
                {
                    ["event"] = "inspection.pending",
                    ["reason"] = _redactor.Redact(reason)
                };
                facts.Add(new RecordControlEventFact("audit", marker.ToJsonString(), NextEventIdLocked()));
            }

            // 0. 当本批将落盘首条上下文或已有协议历史时，同批补齐尚未落盘的模型选择（避免空上下文预提交多出独立批次）。
            var precommitTurn = nextTurnCount < session.Turns.Count &&
                                (session.Turns[nextTurnCount].ImageInput is not null ||
                                 (beforeMcpApproval && session.Turns[nextTurnCount].Runs is [{ IsFinished: false }, ..]));
            var canFlushModelSelections = nextProtocolIndex > 0 || context.Messages.Count > 0 || precommitTurn;
            while (canFlushModelSelections && nextModelSelectionCount < session.ModelSelections.Count)
            {
                var sel = session.ModelSelections[nextModelSelectionCount];
                sel.Validate();
                var selJson = JsonSerializer.Serialize(sel, SessionLogJsonContext.Default.SessionModelSelection);
                facts.Add(new RecordControlEventFact("model-selection", selJson, NextEventIdLocked(), sel.Revision));
                nextModelSelectionCount++;
            }

            // 1. 首次提交系统提示（若尚未落盘且上下文已写入 System 消息）。
            if (nextProtocolIndex == 0 &&
                context.Messages.Count > 0 &&
                context.Messages[0].Role == ChatRole.System)
            {
                facts.Add(new AppendProtocolMessageFact(
                    RunId : null,
                    MessageId : FormatMessageId(0),
                    ProtocolIndex : 0,
                    Role : "System",
                    TextContent : context.Messages[0].Content,
                    AdvanceCompleteBoundary : true,
                    EventId : NextEventIdLocked()));
                nextProtocolIndex            = 1;
                nextCompleteProtocolBoundary = 1;
                nextLogicalCompleteBoundary  = 1;
                nextUnrecoveredTailCount     = 0;
            }

            while (nextInstructionRecordCount < context.ProjectInstructionRecords.Count)
            {
                var inst = context.ProjectInstructionRecords[nextInstructionRecordCount];
                var stored = inst.Action == "scopes-tracked" ? inst with { Snapshot = inst.Snapshot with { Documents = [] } } : inst;
                var instJson = JsonSerializer.Serialize(stored, SessionLogJsonContext.Default.ProjectInstructionRecord);
                facts.Add(new RecordControlEventFact("project-instructions", instJson, NextEventIdLocked()));
                if (inst.Action == "rules-applied" &&
                    inst.CanonicalMessageIndex is { } instMsgIdx &&
                    instMsgIdx == nextLogicalCompleteBoundary &&
                    instMsgIdx < context.Messages.Count)
                {
                    var turnAlreadyPersisted = false;
                    for (var t = 0; t < nextTurnCount && t < session.Turns.Count; t++)
                        if (string.Equals(session.Turns[t].Id, inst.TurnId, StringComparison.Ordinal))
                        {
                            turnAlreadyPersisted = true;
                            break;
                        }

                    facts.Add(new AppendProtocolMessageFact(
                        RunId : turnAlreadyPersisted && string.Equals(pendingActiveRunId, inst.RunId, StringComparison.Ordinal)
                            ? inst.RunId
                            : null,
                        MessageId : FormatMessageId(nextProtocolIndex),
                        ProtocolIndex : nextProtocolIndex,
                        Role : "User",
                        TextContent : context.Messages[instMsgIdx].Content,
                        AdvanceCompleteBoundary : true,
                        EventId : NextEventIdLocked()));
                    (ruleItems ??= []).Add(new SessionHistoryItem
                    {
                        SessionId = SessionId, TurnId = inst.TurnId, RunId = inst.RunId,
                        Id = FormatProjectInstructionsDisplayEntryId(inst.Revision, nextProtocolIndex),
                        Kind = SessionHistoryKind.ProjectInstructions, Sequence = 0,
                        Text = ProjectInstructionHistorySummary(inst)
                    });
                    nextProtocolIndex++;
                    nextCompleteProtocolBoundary = nextProtocolIndex;
                    nextLogicalCompleteBoundary++;
                    nextUnrecoveredTailCount = 0;
                }

                nextInstructionRecordCount++;
            }

            // 工具发现期间即可追加消息，须先建立回合和展示行，进入上下文后再提交协议消息。
            var pendingTurn = _pendingUserTurn;
            var hasUser = context.Messages.Count > nextLogicalCompleteBoundary &&
                          context.Messages[nextLogicalCompleteBoundary].Role == ChatRole.User;
            if (pendingTurn is { } accepted && hasUser)
            {
                var message = context.Messages[nextLogicalCompleteBoundary];
                if (message.ImageInput?.Input.Id != accepted.ImageInput?.Input.Id ||
                    (accepted.ImageInput is null && message.Content != accepted.UserInput))
                    throw new SessionStoreException("The user message does not match the pending turn.");
                committedUserDisplayId = accepted.ImageInput is { } input
                    ? SessionHistoryItem.ImageInputDisplayId(SessionId, input.Input.Id)
                    : FormatUserDisplayEntryId(accepted.Id);
                facts.Add(new AppendProtocolMessageFact(null, FormatMessageId(nextProtocolIndex), nextProtocolIndex,
                                                       "User", context.Messages[nextLogicalCompleteBoundary].Content,
                                                       AdvanceCompleteBoundary : true, EventId : NextEventIdLocked(),
                                                       ImageInputId : accepted.ImageInput?.Input.Id.ToString("N")));
                nextProtocolIndex++;
                nextCompleteProtocolBoundary = nextProtocolIndex;
                nextLogicalCompleteBoundary++;
                pendingTurn = null;
            }
            else if (nextTurnCount < session.Turns.Count && (hasUser || precommitTurn))
            {
                var turn = session.Turns[nextTurnCount];

                var initialRun = turn.Runs.Count > 0 ? turn.Runs[0] : null;
                committedUserDisplayId = turn.ImageInput is { } image
                    ? SessionHistoryItem.ImageInputDisplayId(SessionId, image.Input.Id)
                    : FormatUserDisplayEntryId(turn.Id);
                facts.Add(new StartTurnWithUserMessageFact(
                    TurnId : turn.Id,
                    TurnOrder : nextTurnCount,
                    UserText : turn.UserInput,
                    MessageId : FormatMessageId(nextProtocolIndex),
                    ProtocolIndex : nextProtocolIndex,
                    DisplayEntryId : committedUserDisplayId,
                    EventId : NextEventIdLocked(),
                    InitialRunId : initialRun?.Id,
                    InitialRunOrder : initialRun is null ? null : 0,
                    InitialModelSelectionRevision : initialRun?.ModelSelection?.Revision,
                    ImageInput : BuildContentImageInputFact(turn.ImageInput),
                    DeferProtocol : !hasUser));
                if (hasUser)
                {
                    nextProtocolIndex++;
                    nextCompleteProtocolBoundary = nextProtocolIndex;
                    nextLogicalCompleteBoundary++;
                    nextUnrecoveredTailCount = 0;
                }
                else pendingTurn = turn;
                nextTurnCount++;
                if (initialRun is not null)
                {
                    pendingActiveRunId  = initialRun.Id;
                    pendingActiveTurnId = turn.Id;
                }
            }

            if (ruleItems is not null)
                foreach (var item in ruleItems)
                    facts.Add(new RecordImportedTimelineEntryFact(item.TurnId!, item.RunId, item.Id, item.Kind, item.Text));

            // 2.5 若上下文存在尚未落盘的新压缩检查点（例如直接调用 CommitAsync），同批持久化。
            if (context.Position.HasState)
            {
                var cpKey = ComputeCompactionKey(context.Position.FoldStartMessageIndex,
                                                 context.Position.FoldEndMessageIndex,
                                                 context.State.Summary);
                if (!string.Equals(cpKey, nextCompactionKey, StringComparison.Ordinal))
                {
                    facts.Add(await BuildCompactionCheckpointFactLockedAsync(context, change : null, cancellationToken)
                                  .ConfigureAwait(false));
                    nextCompactionKey = cpKey;
                }
            }

            // 3. 若活动 Run 已在宿主异常路径终结且尚未落盘收尾，则补齐单条 FinishRunFact。
            if (pendingActiveRunId is not null &&
                pendingActiveTurnId is not null &&
                !_finishedRunIds.Contains(pendingActiveRunId))
            {
                var activeRun = FindRun(session, pendingActiveTurnId, pendingActiveRunId);
                if (activeRun is { IsFinished: true, Result: { } result })
                {
                    facts.Add(new FinishRunFact(
                        TurnId : activeRun.TurnId,
                        RunId : activeRun.Id,
                        Status : result.Status.ToString(),
                        ErrorRedacted : _redactor.RedactNullable(result.Error),
                        FinalMessageId : null,
                        Steps : result.Steps,
                        ToolExecutions : result.ToolExecutions,
                        CompletionAuditEventId : NextEventIdLocked(),
                        InputTokens : result.InputTokens,
                        OutputTokens : result.OutputTokens,
                        BudgetJson : result.Budget is null
                            ? null
                            : JsonSerializer.Serialize(result.Budget, SessionLogJsonContext.Default.RunBudgetSnapshot)));
                    finishedRunId       = activeRun.Id;
                    pendingActiveRunId  = null;
                    pendingActiveTurnId = null;
                }
            }

            if (facts.Count == 0) return;

            SessionContentCommitReceipt receipt;
            try
            {
                receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionContentStoreException ex) when (
                ex is
                {
                    Category         : SessionContentErrorCategory.CancelledAfterCommit,
                    CommittedReceipt : { } committedReceipt
                })
            {
                _pendingUserTurn = finishedRunId is null ? pendingTurn : null;
                ApplyConfirmedCommitAsyncState(nextProtocolIndex, nextCompleteProtocolBoundary,
                                               nextLogicalCompleteBoundary, nextUnrecoveredTailCount,
                                               nextHiddenProtocolCount, nextTurnCount,
                                               nextModelSelectionCount, nextInstructionRecordCount, nextCompactionKey,
                                               pendingActiveRunId, pendingActiveTurnId, finishedRunId,
                                               committedUserDisplayId, committedReceipt.CommitPosition);
                throw;
            }

            // 仅在 SQLite 确认后推进全部内存游标与已确认投影。
            _pendingUserTurn = finishedRunId is null ? pendingTurn : null;
            ApplyConfirmedCommitAsyncState(nextProtocolIndex, nextCompleteProtocolBoundary,
                                           nextLogicalCompleteBoundary, nextUnrecoveredTailCount,
                                           nextHiddenProtocolCount, nextTurnCount,
                                           nextModelSelectionCount, nextInstructionRecordCount, nextCompactionKey,
                                           pendingActiveRunId, pendingActiveTurnId, finishedRunId,
                                           committedUserDisplayId, receipt.CommitPosition);
            publisher = _activeRecorder;
            publishedPosition = receipt.CommitPosition;
        }
        finally
        {
            _gate.Release();
        }

        if (ruleItems is not null && publisher is not null)
            foreach (var item in ruleItems)
                await publisher.PublishHistoryItemAsync(item with { Sequence = publishedPosition }, cancellationToken)
                               .ConfigureAwait(false);
    }

    private string ProjectInstructionHistorySummary(ProjectInstructionRecord record)
    {
        var snapshot = record.Snapshot;
        var sources = snapshot.Documents.Count == 0
            ? snapshot.Omissions.Count == 0 ? "no source documents (empty rules)" : "no source bodies loaded"
            : string.Join("; ", snapshot.Documents.Select(d => $"source: {d.SourcePath} (scope: {d.ScopeDirectory})"));
        var notices = ProjectInstructionRenderer.BudgetNotices(snapshot);
        var budget = notices.Count == 0 ? string.Empty : "\n" + string.Join('\n', notices);
        return _redactor.Redact($"Project instructions {record.Action}: revision {record.Revision}; " +
                                $"{snapshot.Documents.Count} document(s); {sources}; reason {record.Reason}.{budget}");
    }

    private void ApplyConfirmedCommitAsyncState(
        int     nextProtocolIndex,
        int     nextCompleteProtocolBoundary,
        int     nextLogicalCompleteBoundary,
        int     nextUnrecoveredTailCount,
        int     nextHiddenProtocolCount,
        int     nextTurnCount,
        int     nextModelSelectionCount,
        int     nextInstructionRecordCount,
        string? nextCompactionKey,
        string? pendingActiveRunId,
        string? pendingActiveTurnId,
        string? finishedRunId,
        string? committedUserDisplayId,
        long    commitPosition)
    {
        _persistedProtocolIndex            = nextProtocolIndex;
        _persistedCompleteProtocolBoundary = nextCompleteProtocolBoundary;
        _persistedLogicalCompleteBoundary  = nextLogicalCompleteBoundary;
        _persistedUnrecoveredTailCount     = nextUnrecoveredTailCount;
        _persistedHiddenProtocolCount      = nextHiddenProtocolCount;
        _persistedTurnCount                = nextTurnCount;
        _persistedModelSelectionCount      = nextModelSelectionCount;
        _persistedInstructionRecordCount   = nextInstructionRecordCount;
        _lastPersistedCompactionKey        = nextCompactionKey;
        _activeRunId                       = pendingActiveRunId;
        _activeTurnId                      = pendingActiveTurnId;
        if (finishedRunId is not null) _finishedRunIds.Add(finishedRunId);
        if (committedUserDisplayId is not null && _activeRecorder is { } recorder)
            recorder.NotifyInitialUserCommitted(committedUserDisplayId, _pendingUserPosition > 0 ? _pendingUserPosition : commitPosition);
        if (_pendingUserTurn is null) _pendingUserPosition = 0;
        else if (_pendingUserPosition == 0) _pendingUserPosition = commitPosition;
    }

    public async Task CommitExecutionIntentDeltaAsync(
        ChatSession        session,
        SessionRun         run,
        ToolExecutionDelta delta,
        int                completeProtocolBoundary,
        string             pendingInspectionReason,
        CancellationToken  cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(delta);
        EnsureMatchingSession(session);

        var record = delta.PrimaryRecord;
        var invocationId = record.InvocationId
                        ?? throw new InvalidOperationException("Incremental execution intent requires a non-null InvocationId.");

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            // 核验内存逻辑边界与已确认逻辑完整边界一致并映射为 SQLite 权威物理完整边界（不依赖历史尾部前后偏移猜测）。
            if (completeProtocolBoundary != _persistedLogicalCompleteBoundary)
                throw new InvalidOperationException(
                    $"Logical complete protocol boundary ({completeProtocolBoundary}) does not match confirmed logical boundary ({_persistedLogicalCompleteBoundary}).");
            var physicalBoundary = _persistedCompleteProtocolBoundary;
            var mcpObsEventId = delta.McpImageObservationIntent is null ? null : NextEventIdLocked();
            var fact = new CommitExecutionIntentFact(
                TurnId : run.TurnId,
                RunId : run.Id,
                InvocationId : invocationId,
                CallId : record.CallId,
                ToolName : record.ToolName,
                Capability : record.Capability,
                CompleteProtocolBoundary : physicalBoundary,
                PendingInspectionReason : pendingInspectionReason,
                EventId : NextEventIdLocked(),
                McpImageObservationIntent : delta.McpImageObservationIntent,
                McpObservationEventId : mcpObsEventId);

            try
            {
                await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
                _activeRecorder?.MarkIntentCommitted(invocationId, delta.McpImageObservationIntent);
            }
            catch (SessionContentStoreException ex) when (
                ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                // TxA 已真实落盘且随后观察到取消：游标已在 CommitFactsLockedAsync 推进，此处同步意图标记。
                _activeRecorder?.MarkIntentCommitted(invocationId, delta.McpImageObservationIntent);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CommitInspectionAcknowledgementAsync(
        ChatSession session, DateTimeOffset acknowledgedUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        EnsureMatchingSession(session);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            if (_lastCommittedPosition <= 0)
                throw new InvalidOperationException("Cannot acknowledge inspection before any batch has been committed.");

            var fact = new AcknowledgeInspectionFact(
                AcknowledgementId : $"ack-{Guid.NewGuid():N}",
                AcknowledgedThroughCommitPosition : _lastCommittedPosition,
                AcknowledgedUtcMs : acknowledgedUtc.ToUnixTimeMilliseconds(),
                EventId : NextEventIdLocked());

            await CommitFactsLockedAsync([fact], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task CommitExecutionIntentAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "Use CommitExecutionIntentDeltaAsync on the incremental SQLite store writer.");

    public async Task CommitControlAsync(
        ChatSession                     session,
        ConversationContext             context,
        IReadOnlyList<SessionLogRecord> records,
        CancellationToken               cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(records);
        EnsureMatchingSession(session);
        if (records.Count == 0) return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            await EnsureSessionCreatedLockedAsync(session, cancellationToken).ConfigureAwait(false);

            if (_pendingRecoveryRunId is not null)
            {
                var recoveryRunId = _pendingRecoveryRunId;
                var recoveryFact  = new RecoverSessionFact(
                    recoveryRunId,
                    _persistedCompleteProtocolBoundary,
                    "Detach dangling active run before committing control records.",
                    NextEventIdLocked());
                try
                {
                    await CommitFactsLockedAsync([recoveryFact], cancellationToken).ConfigureAwait(false);
                }
                catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
                {
                    ApplyConfirmedRecoveryLocked(recoveryRunId);
                    throw;
                }

                ApplyConfirmedRecoveryLocked(recoveryRunId);
            }

            var facts = new List<SessionContentFact>(records.Count + 2);
            var nextProtocolIndex            = _persistedProtocolIndex;
            var nextCompleteProtocolBoundary = _persistedCompleteProtocolBoundary;
            var nextLogicalCompleteBoundary  = _persistedLogicalCompleteBoundary;
            var nextModelSelectionCount      = _persistedModelSelectionCount;

            // 若尚未落盘初始种子模型选择，同批补齐模型选择修订链。
            while (nextModelSelectionCount < session.ModelSelections.Count)
            {
                var sel = session.ModelSelections[nextModelSelectionCount];
                sel.Validate();
                var selJson = JsonSerializer.Serialize(sel, SessionLogJsonContext.Default.SessionModelSelection);
                facts.Add(new RecordControlEventFact("model-selection", selJson, NextEventIdLocked(), sel.Revision));
                nextModelSelectionCount++;
            }

            // 空会话首次提交控制记录且上下文已有 System 消息时，同批补写 System 协议消息以便重开恢复。
            if (nextProtocolIndex == 0 &&
                context.Messages.Count > 0 &&
                context.Messages[0].Role == ChatRole.System)
            {
                facts.Add(new AppendProtocolMessageFact(
                    RunId : null,
                    MessageId : FormatMessageId(0),
                    ProtocolIndex : 0,
                    Role : "System",
                    TextContent : context.Messages[0].Content,
                    AdvanceCompleteBoundary : true,
                    EventId : NextEventIdLocked()));
                nextProtocolIndex            = 1;
                nextCompleteProtocolBoundary = 1;
                nextLogicalCompleteBoundary  = 1;
            }

            var addedModelSelections = 0;
            foreach (var record in records)
            {
                if (record is null)
                    throw new SessionStoreException("The control record batch contains a null record.");

                if (record.Kind == "model-selection") addedModelSelections++;

                var built = BuildControlEventFactsLocked([record]);
                facts.AddRange(built);

                // run-amendment 生效时（携带 CanonicalMessageIndex），同批追加规范 User 协议消息并推进完整边界。
                if (record.Kind == "run-amendment")
                {
                    var amendment = record.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)
                                 ?? throw new SessionStoreException("Missing run-amendment payload.");
                    if (amendment.CanonicalMessageIndex is { } msgIdx &&
                        msgIdx == nextLogicalCompleteBoundary &&
                        msgIdx < context.Messages.Count &&
                        context.Messages[msgIdx].Role == ChatRole.User)
                    {
                        var imgIdHex = amendment.ImageInputId?.ToString("N");
                        facts.Add(new AppendProtocolMessageFact(
                            RunId : null,
                            MessageId : FormatMessageId(nextProtocolIndex),
                            ProtocolIndex : nextProtocolIndex,
                            Role : "User",
                            TextContent : context.Messages[msgIdx].Content,
                            TurnIdForTimeline : null,
                            DisplayEntryId : null,
                            TimelineEntryKind : null,
                            AdvanceCompleteBoundary : true,
                            EventId : NextEventIdLocked(),
                            ImageInputId : imgIdHex));
                        nextProtocolIndex++;
                        nextCompleteProtocolBoundary = nextProtocolIndex;
                        nextLogicalCompleteBoundary++;
                    }
                }
            }

            if (facts.Count == 0) return;

            try
            {
                await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                _persistedProtocolIndex            = nextProtocolIndex;
                _persistedCompleteProtocolBoundary = nextCompleteProtocolBoundary;
                _persistedLogicalCompleteBoundary  = nextLogicalCompleteBoundary;
                _persistedModelSelectionCount      = nextModelSelectionCount + addedModelSelections;
                throw;
            }

            _persistedProtocolIndex            = nextProtocolIndex;
            _persistedCompleteProtocolBoundary = nextCompleteProtocolBoundary;
            _persistedLogicalCompleteBoundary  = nextLogicalCompleteBoundary;
            _persistedModelSelectionCount      = nextModelSelectionCount + addedModelSelections;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<SessionLogRecord>> AppendRecordsAsync(
        IReadOnlyList<SessionLogRecord> records, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
            throw new ArgumentException("At least one record is required.", nameof(records));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var facts = BuildControlEventFactsLocked(records);
            string? acceptedAmendmentDisplayId = null;
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (record.Kind != "run-amendment") continue;
                var amendment = record.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment);
                if (amendment is { CanonicalMessageIndex: null })
                {
                    var displayId = amendment.ImageInputId is { } imgId
                        ? $"{SessionId}:image-input:{imgId:N}"
                        : FormatAmendmentDisplayEntryId(amendment.Id);
                    acceptedAmendmentDisplayId ??= displayId;
                    facts.Add(new RecordAmendmentTimelineEntryFact(
                        amendment.TurnId,
                        displayId,
                        amendment.DisplayText ?? amendment.Text,
                        amendment.ImageInputId?.ToString("N")));
                }
            }

            long commitPos;
            if (facts.Count > 0)
            {
                var receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
                commitPos = receipt.CommitPosition;
            }
            else
            {
                commitPos = _lastCommittedPosition;
            }

            // 发现工具期间已持久化输入。延迟发布时沿用原展示身份与提交位置。
            await using var lookup = facts.Count == 0
                ? await Database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false)
                : null;
            using var position = lookup?.CreateCommand();
            if (position is not null)
            {
                position.CommandText = """
                    SELECT first_commit_position FROM timeline_entry
                    WHERE session_id=$sid AND turn_id=$turn AND display_entry_id=$id AND entry_kind='user'
                    """;
                position.Parameters.AddWithValue("$sid", SessionId);
                position.Parameters.Add("$turn", SqliteType.Text);
                position.Parameters.Add("$id", SqliteType.Text);
            }
            var bound = new SessionLogRecord[records.Count];
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                var id     = $"{SessionId}:{commitPos:D20}:{i:D4}";
                if (position is not null && record.Kind == "history" &&
                    record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem) is
                        { Kind: SessionHistoryKind.User, Id.Length: > 0 } item)
                {
                    position.Parameters["$turn"].Value = item.TurnId;
                    position.Parameters["$id"].Value = item.Id;
                    if (await position.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long sequence)
                        throw new SessionStoreException("Deferred user history has no committed timeline entry.");
                    bound[i] = record with
                    {
                        Id = id,
                        Payload = JsonSerializer.SerializeToElement(item with { Sequence = sequence },
                                                                   SessionHistoryJsonContext.Default.SessionHistoryItem)
                    };
                    continue;
                }
                if (record.Kind == "history" && acceptedAmendmentDisplayId is not null &&
                    record.Payload.ValueKind == JsonValueKind.Object)
                {
                    var buffer = new System.Buffers.ArrayBufferWriter<byte>(256);
                    using (var writer = new Utf8JsonWriter(buffer))
                    {
                        writer.WriteStartObject();
                        var wroteId  = false;
                        var wroteSeq = false;
                        foreach (var prop in record.Payload.EnumerateObject())
                        {
                            if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                            {
                                writer.WriteString(prop.Name, acceptedAmendmentDisplayId);
                                wroteId = true;
                            }
                            else if (string.Equals(prop.Name, "sequence", StringComparison.OrdinalIgnoreCase))
                            {
                                writer.WriteNumber(prop.Name, commitPos);
                                wroteSeq = true;
                            }
                            else
                            {
                                prop.WriteTo(writer);
                            }
                        }
                        if (!wroteId) writer.WriteString("id", acceptedAmendmentDisplayId);
                        if (!wroteSeq) writer.WriteNumber("sequence", commitPos);
                        writer.WriteEndObject();
                    }
                    using var doc = JsonDocument.Parse(buffer.WrittenMemory);
                    bound[i] = record with { Id = id, Payload = doc.RootElement.Clone() };
                    continue;
                }

                bound[i] = record with { Id = id };
            }

            return bound;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task<SessionContentCommitReceipt> CommitRecorderBatchAsync(
        IReadOnlyList<SessionContentFact> facts,
        int                               protocolMessagesAppended,
        string?                           finishedRunId,
        CancellationToken                 cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(facts);
        if (facts.Count == 0)
            throw new ArgumentException("At least one incremental fact is required.", nameof(facts));

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            var advancesCompleteBoundary = false;
            for (var i = 0; i < facts.Count; i++)
                if (facts[i] is AppendProtocolMessageFact { AdvanceCompleteBoundary: true })
                {
                    advancesCompleteBoundary = true;
                    break;
                }

            SessionContentCommitReceipt receipt;
            try
            {
                receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
            }
            catch (SessionContentStoreException ex) when (
                ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                AdvanceRecorderProtocolAndRunStateLocked(protocolMessagesAppended, advancesCompleteBoundary, finishedRunId);
                throw;
            }

            // 仅在 SQLite 确认后推进协议序号、完整边界与 Run 终态状态。
            AdvanceRecorderProtocolAndRunStateLocked(protocolMessagesAppended, advancesCompleteBoundary, finishedRunId);
            return receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void AdvanceRecorderProtocolAndRunStateLocked(
        int protocolMessagesAppended, bool advancesCompleteBoundary, string? finishedRunId)
    {
        _persistedProtocolIndex        += protocolMessagesAppended;
        _persistedUnrecoveredTailCount += protocolMessagesAppended;
        if (advancesCompleteBoundary)
        {
            _persistedCompleteProtocolBoundary  = _persistedProtocolIndex;
            _persistedLogicalCompleteBoundary  += _persistedUnrecoveredTailCount;
            _persistedUnrecoveredTailCount      = 0;
        }

        if (finishedRunId is not null)
        {
            _finishedRunIds.Add(finishedRunId);
            if (string.Equals(_activeRunId, finishedRunId, StringComparison.Ordinal))
            {
                _activeRunId  = null;
                _activeTurnId = null;
            }
        }
    }

    internal string NextEventId()
    {
        var ordinal = Interlocked.Increment(ref _nextEventOrdinal);
        return $"{SessionId}:evt:{_writerEpoch}:{ordinal:D8}";
    }

    internal string FormatMessageId(int protocolIndex) =>
        $"{SessionId}:msg:{protocolIndex:D10}";

    internal string FormatUserDisplayEntryId(string turnId) =>
        $"{SessionId}:turn:{turnId}:user";

    internal string FormatToolDisplayEntryId(string runId, string invocationId) =>
        $"{SessionId}:run:{runId}:tool:{invocationId}";

    internal string FormatAssistantDisplayEntryId(string runId, int protocolIndex, int partIndex) =>
        $"{SessionId}:run:{runId}:asst:{protocolIndex:D10}:{partIndex:D4}";

    internal bool IsRunFinished(string runId) => _finishedRunIds.Contains(runId);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsStore) _incrementalStore.Dispose();
        _gate.Dispose();
    }

    private List<SessionContentFact> BuildControlEventFactsLocked(IReadOnlyList<SessionLogRecord> records)
    {
        var facts = new List<SessionContentFact>(records.Count);
        foreach (var record in records)
        {
            if (record is null)
                throw new SessionStoreException("The control record batch contains a null record.");

            switch (record.Kind)
            {
                case "work-item" :
                {
                    var item = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionWorkItem)
                            ?? throw new SessionStoreException("Missing work-item payload.");
                    item.Validate();
                    facts.Add(new RecordControlEventFact(
                        "work-item", record.Payload.GetRawText(), NextEventIdLocked(), item.Revision));
                    break;
                }
                case "permission-selection" :
                {
                    SessionLogFormat.ValidateControlRecord(record);
                    long? rev = record.Payload.TryGetProperty("revision", out var revProp) &&
                                revProp.TryGetInt64(out var parsedRev)
                        ? parsedRev
                        : null;
                    facts.Add(new RecordControlEventFact(
                        "permission-selection", record.Payload.GetRawText(), NextEventIdLocked(), rev));
                    break;
                }
                case "permission-migration" :
                {
                    SessionLogFormat.ValidateControlRecord(record);
                    long? rev = record.Payload.TryGetProperty("revision", out var revProp) &&
                                revProp.TryGetInt64(out var parsedRev)
                        ? parsedRev
                        : null;
                    facts.Add(new RecordControlEventFact(
                        "permission-migration", record.Payload.GetRawText(), NextEventIdLocked(), rev));
                    break;
                }
                case "permission-grant-event" :
                {
                    var grantEvent = record.Payload.Deserialize(
                                         PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)
                                  ?? throw new SessionStoreException("Missing permission-grant-event payload.");
                    var redacted = grantEvent with
                    {
                        Targets = grantEvent.Targets.Select(_redactor.Redact).ToArray(),
                        Reason  = _redactor.RedactNullable(grantEvent.Reason)
                    };
                    var json = JsonSerializer.Serialize(redacted,
                                                        PermissionPersistenceJsonContext.Default
                                                           .PermissionGrantEventRecord);
                    facts.Add(new RecordControlEventFact("permission-grant-event", json, NextEventIdLocked()));
                    break;
                }
                case "model-selection" :
                {
                    var sel = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionModelSelection)
                           ?? throw new SessionStoreException("Missing model-selection payload.");
                    sel.Validate();
                    facts.Add(new RecordControlEventFact(
                        "model-selection", record.Payload.GetRawText(), NextEventIdLocked(), sel.Revision));
                    break;
                }
                case "project-instructions" :
                {
                    var inst = record.Payload.Deserialize(SessionLogJsonContext.Default.ProjectInstructionRecord)
                            ?? throw new SessionStoreException("Missing project-instructions payload.");
                    facts.Add(new RecordControlEventFact(
                        "project-instructions", record.Payload.GetRawText(), NextEventIdLocked()));
                    break;
                }
                case "run-amendment" :
                {
                    var amendment = record.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)
                                 ?? throw new SessionStoreException("Missing run-amendment payload.");
                    amendment.Validate();
                    facts.Add(new RecordControlEventFact(
                        "run-amendment", record.Payload.GetRawText(), NextEventIdLocked()));
                    break;
                }
                case "session-title" :
                {
                    var title = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionTitle)
                             ?? throw new SessionStoreException("Missing session-title payload.");
                    title.Validate();
                    facts.Add(new RecordControlEventFact(
                        "session-title", record.Payload.GetRawText(), NextEventIdLocked()));
                    break;
                }
                case "user-input" :
                {
                    var imgFact = record.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)
                               ?? throw new SessionStoreException("Missing user-input payload.");
                    imgFact.ValidateAndGetText();
                    var contentFact = BuildContentImageInputFact(imgFact);
                    if (contentFact is not null) facts.Add(new RecordImageInputFact(contentFact));
                    break;
                }
                case "history" :
                {
                    // 增量存储的 timeline_entry 由主事实同批维护；补充输入延迟历史占位不重复写入控制表。
                    break;
                }
                default :
                    throw new NotSupportedException(
                        $"Control record kind '{record.Kind}' is not supported on this incremental store writer.");
            }
        }

        return facts;
    }

    internal string FormatAmendmentDisplayEntryId(string amendmentId) =>
        $"{SessionId}:amend:{amendmentId}";

    internal string FormatProjectInstructionsDisplayEntryId(string revision, int protocolIndex) =>
        $"{SessionId}:projinst:{revision}:{protocolIndex:D10}";

    private SessionContentImageInputFact? BuildContentImageInputFact(SessionImageInputFact? fact)
    {
        if (fact is null) return null;
        fact.ValidateAndGetText();
        var inputIdHex  = fact.Input.Id.ToString("N");
        var metadata    = JsonSerializer.Serialize(fact, SessionImageJsonContext.Default.SessionImageInputFact);
        var attachments = new SessionContentImageAttachmentInput[fact.Input.Attachments.Length];
        for (var i = 0; i < fact.Input.Attachments.Length; i++)
        {
            var att      = fact.Input.Attachments[i];
            var attIdHex = att.Id.ToString("N");
            var relPath  = SessionContentAttachmentStore.GetCanonicalRelativePath(SessionId, attIdHex);
            attachments[i] = new SessionContentImageAttachmentInput(
                attIdHex, relPath, att.MimeType, att.ByteLength, att.Sha256.ToLowerInvariant());
        }

        return new SessionContentImageInputFact(inputIdHex, (int)fact.ModelEpoch, metadata, attachments);
    }

    private async Task<RecordCompactionCheckpointFact> BuildCompactionCheckpointFactLockedAsync(
        ConversationContext context, ContextChange? change, CancellationToken cancellationToken)
    {
        var position = context.Position;
        var state    = context.State;

        // 读取磁盘上有效（未回退）协议消息映射：logicalIndex -> (MessageId, PhysicalProtocolIndex)。
        var activeMsgs = new List<(string MessageId, int PhysicalIndex)>();
        await using (var conn = await _incrementalStore.Database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                       .ConfigureAwait(false))
        {
            using var readTx = conn.BeginTransaction(deferred : true);
            var windows = new List<(long RecoveryCommitPos, int RewoundBoundary)>();
            using (var wCmd = conn.CreateCommand())
            {
                wCmd.Transaction = readTx;
                wCmd.CommandText = """
                    SELECT commit_position, payload_json
                    FROM session_control_event
                    WHERE session_id = $sid AND event_kind = 'audit'
                    ORDER BY commit_position ASC, event_index ASC;
                    """;
                wCmd.Parameters.AddWithValue("$sid", SessionId);
                using var wr = wCmd.ExecuteReader();
                while (wr.Read())
                {
                    var json = wr.GetString(1);
                    if (!json.Contains("session.recovered", StringComparison.Ordinal)) continue;
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("event", out var ev) && ev.GetString() == "session.recovered" &&
                        doc.RootElement.TryGetProperty("rewoundBoundary", out var rb) &&
                        int.TryParse(rb.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
                        windows.Add((wr.GetInt64(0), bound));
                }
            }

            using var mCmd = conn.CreateCommand();
            mCmd.Transaction = readTx;
            mCmd.CommandText = """
                SELECT message_id, protocol_index, created_commit_pos
                FROM protocol_message
                WHERE session_id = $sid
                ORDER BY protocol_index ASC;
                """;
            mCmd.Parameters.AddWithValue("$sid", SessionId);
            using var mr = mCmd.ExecuteReader();
            while (mr.Read())
            {
                var mid  = mr.GetString(0);
                var pIdx = mr.GetInt32(1);
                var cPos = mr.GetInt64(2);
                var rewound = false;
                foreach (var (recPos, bound) in windows)
                    if (recPos > cPos && pIdx >= bound)
                    {
                        rewound = true;
                        break;
                    }
                if (!rewound) activeMsgs.Add((mid, pIdx));
            }
        }

        var spans = new List<SessionContentRetainedSpanInput>(state.RetainedUserMessages.Count);
        foreach (var retained in state.RetainedUserMessages)
        {
            if (retained.MessageIndex < 0 || retained.MessageIndex >= activeMsgs.Count ||
                retained.MessageIndex >= context.Messages.Count)
                throw new InvalidDataException(
                    $"Retained user message index {retained.MessageIndex} is outside persisted protocol history ({activeMsgs.Count}).");

            var (msgId, physIdx) = activeMsgs[retained.MessageIndex];
            var sourceText = context.Messages[retained.MessageIndex].Content;
            int startOffset;
            if (string.Equals(sourceText, retained.Content, StringComparison.Ordinal))
            {
                startOffset = 0;
            }
            else if (sourceText.EndsWith(retained.Content, StringComparison.Ordinal))
            {
                startOffset = sourceText.Length - retained.Content.Length;
            }
            else
            {
                throw new InvalidDataException(
                    $"Retained user message at index {retained.MessageIndex} is neither the full message nor a suffix of the canonical message.");
            }

            var endOffset = startOffset + retained.Content.Length;
            var excerptSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(retained.Content)));
            spans.Add(new SessionContentRetainedSpanInput(
                msgId, physIdx, "utf16_code_unit", startOffset, endOffset, excerptSha));
        }

        var summaryText = state.Summary;
        if (context.ContainsDerivedContentCredential(summaryText) || _redactor.ContainsKnownSecret(summaryText))
        {
            var withheld = ConversationContext.WithheldCompactionSummary;
            summaryText = TokenEstimator.EstimateText(withheld) <= TokenEstimator.EstimateText(summaryText)
                ? withheld
                : "…";
        }

        var checkpointId = $"cp-{Guid.NewGuid():N}";
        return new RecordCompactionCheckpointFact(
            CheckpointId : checkpointId,
            FoldStartMessageIndex : position.FoldStartMessageIndex,
            FoldEndMessageIndex : position.FoldEndMessageIndex,
            ModelSelectionRevision : context.CheckpointModelSelectionRevision,
            SummaryText : summaryText,
            RetainedSpans : spans,
            EventId : NextEventIdLocked(),
            AuditEventId : change is null ? null : NextEventIdLocked(),
            BeforeTokens : change?.BeforeTokens,
            AfterTokens : change?.AfterTokens);
    }

    private static string ComputeCompactionKey(int foldStart, int foldEnd, string summary) =>
        $"{foldStart}:{foldEnd}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(summary)))}";

    private async Task EnsureSessionCreatedLockedAsync(ChatSession session, CancellationToken cancellationToken)
    {
        if (_sessionCreated) return;
        await _incrementalStore.CreateSessionAsync(
            SessionId,
            session.WorkspaceRoot,
            session.InitialModel.ModelId,
            session.CreatedUtc.ToUnixTimeMilliseconds(),
            cancellationToken).ConfigureAwait(false);
        _sessionCreated = true;
    }

    private async Task<SessionContentCommitReceipt> CommitFactsLockedAsync(
        IReadOnlyList<SessionContentFact> facts, CancellationToken cancellationToken)
    {
        var commitId = NextCommitIdLocked();
        Volatile.Write(ref _lastSubmittedCommitId, commitId);
        var request = new SessionContentBatchRequest(
            SessionId,
            commitId,
            ExpectedParentPosition : _lastCommittedPosition,
            WrittenUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Facts : facts);

        try
        {
            var receipt = await _incrementalStore.CommitBatchAsync(
                request,
                cancellationToken,
                BeforeCommitFaultHook,
                AfterCommitUncertainHook).ConfigureAwait(false);

            _lastCommittedPosition = receipt.CommitPosition;
            BatchCommittedObserver?.Invoke(
                new SessionContentCommittedBatchObservation(receipt.CommitPosition, facts.Count,
                                                            receipt.CanonicalPayloadBytes));
            return receipt;
        }
        catch (SessionContentStoreException ex) when (
            ex is
            {
                Category         : SessionContentErrorCategory.CancelledAfterCommit,
                CommittedReceipt : { } committedReceipt
            })
        {
            // 事务已真实提交后才观察到取消：必须推进本地游标且不得毒化写入器。
            _lastCommittedPosition = committedReceipt.CommitPosition;
            BatchCommittedObserver?.Invoke(
                new SessionContentCommittedBatchObservation(committedReceipt.CommitPosition, facts.Count,
                                                            committedReceipt.CanonicalPayloadBytes));
            throw;
        }
        catch (Exception ex)
        {
            _writeFailure = ex.Message;
            // 补充输入提交失败后不能继续派发旧轮次，其他确定回滚仍允许按各自契约恢复。
            if (_incrementalStore.IsWritePoisoned ||
                (ex is SessionContentStoreException { Category: SessionContentErrorCategory.IoFailure or SessionContentErrorCategory.DiskFull } &&
                 facts.Any(f => f is RecordControlEventFact { EventKind: "run-amendment" })) ||
                ex is SessionContentStoreException
                {
                    Category: SessionContentErrorCategory.UncertainCommitOutcome or
                              SessionContentErrorCategory.CancelledDuringExecution
                })
                _poisoned = true;
            throw;
        }
    }

    private void EnsureMatchingSession(ChatSession session)
    {
        if (!string.Equals(session.Id, SessionId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The writer and session ids differ.", nameof(session));
    }

    private void EnsureHealthy()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsHealthy)
            throw new SessionStoreException(_writeFailure ?? "The isolated session content writer is poisoned.");
    }

    private string NextCommitIdLocked()
    {
        var ordinal = ++_nextCommitOrdinal;
        return $"{SessionId}:commit:{_writerEpoch}:{ordinal.ToString("D8", CultureInfo.InvariantCulture)}";
    }

    private string NextEventIdLocked() => NextEventId();

    private static SessionRun? FindRun(ChatSession session, string turnId, string runId)
    {
        for (var i = session.Turns.Count - 1; i >= 0; i--)
        {
            var turn = session.Turns[i];
            if (!string.Equals(turn.Id, turnId, StringComparison.Ordinal)) continue;
            for (var j = turn.Runs.Count - 1; j >= 0; j--)
            {
                var run = turn.Runs[j];
                if (string.Equals(run.Id, runId, StringComparison.Ordinal)) return run;
            }
        }

        return null;
    }
}
