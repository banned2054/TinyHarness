using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;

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
    private readonly ConcurrentDictionary<Guid, byte[]>   _stagedImages = new();
    private readonly string                               _writerEpoch = Guid.NewGuid().ToString("N")[..12];

    private bool    _sessionCreated;
    private long    _lastCommittedPosition;
    private int     _persistedTurnCount;
    private int     _persistedProtocolIndex;
    private int     _persistedCompleteProtocolBoundary;
    private int     _persistedLogicalCompleteBoundary;
    private int     _persistedUnrecoveredTailCount;
    private int     _persistedHiddenProtocolCount;
    private string? _activeRunId;
    private string? _activeTurnId;
    private long    _nextCommitOrdinal;
    private long    _nextEventOrdinal;
    private string? _lastSubmittedCommitId;
    private string? _writeFailure;
    private bool    _poisoned;
    private bool    _disposed;

    private SessionContentRunRecorder? _activeRecorder;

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

    public bool    IsHealthy      => !_poisoned && !_incrementalStore.IsWritePoisoned;
    public string? WriteFailure   => _writeFailure;
    public string  SnapshotPath   => _incrementalStore.Database.DatabasePath;
    public string  StoreDirectory => _incrementalStore.Database.StoreDirectory;
    public long    CommitSequence => _lastCommittedPosition;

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
        _activeRunId  = null;
        _activeTurnId = null;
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

    public Task<IReadOnlyList<Guid>> SaveImagesAsync(
        PreparedUserImageInput images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(images);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureHealthy();

        var added = new List<Guid>(images.Input.Attachments.Length);
        foreach (var attachment in images.Input.Attachments)
        {
            if (!images.Originals.TryGetValue(attachment.Id, out var bytes))
                throw new InvalidDataException($"Missing image bytes for attachment '{attachment.Id}'.");
            var sha = Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan()));
            if (!string.Equals(sha, attachment.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Image SHA-256 mismatch for attachment '{attachment.Id}'.");
            if (_stagedImages.TryAdd(attachment.Id, bytes.ToArray()))
                added.Add(attachment.Id);
        }

        return Task.FromResult<IReadOnlyList<Guid>>(added);
    }

    public Task<byte[]> ReadImageAsync(UserImageAttachment image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();
        if (!_stagedImages.TryGetValue(image.Id, out var bytes))
            throw new FileNotFoundException($"Isolated image attachment '{image.Id}' is not available in this session.");
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(sha, image.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Isolated image attachment '{image.Id}' failed SHA-256 verification.");
        var copy = new byte[bytes.Length];
        bytes.CopyTo(copy, 0);
        return Task.FromResult(copy);
    }

    public Task RollbackNewImagesAsync(IReadOnlyList<Guid> attachmentIds, Exception cause)
    {
        foreach (var id in attachmentIds)
            _stagedImages.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    public IRunRecorder CreateRunRecorder(
        string                                                  sessionId,
        string                                                  turnId,
        string                                                  runId,
        Func<CancellationToken, Task>                           commitInitialContext,
        Func<SessionHistoryItem, CancellationToken, ValueTask>? historyItemCommitted)
    {
        var recorder = new SessionContentRunRecorder(this, sessionId, turnId, runId, commitInitialContext,
                                                     _knownSecrets, historyItemCommitted);
        _activeRecorder = recorder;
        return recorder;
    }

    public async Task CommitAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        EnsureMatchingSession(session);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureHealthy();
            await EnsureSessionCreatedLockedAsync(session, cancellationToken).ConfigureAwait(false);

            var facts = new List<SessionContentFact>();
            var nextProtocolIndex            = _persistedProtocolIndex;
            var nextCompleteProtocolBoundary = _persistedCompleteProtocolBoundary;
            var nextLogicalCompleteBoundary  = _persistedLogicalCompleteBoundary;
            var nextUnrecoveredTailCount     = _persistedUnrecoveredTailCount;
            var nextHiddenProtocolCount      = _persistedHiddenProtocolCount;
            var nextTurnCount                = _persistedTurnCount;
            string? pendingActiveRunId       = _activeRunId;
            string? pendingActiveTurnId      = _activeTurnId;
            string? finishedRunId            = null;
            string? committedUserDisplayId   = null;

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

            // 2. 新回合与首条用户消息：仅按逻辑完整边界检查新 User 是否已真正写入上下文，绝不以末尾角色猜测。
            if (nextTurnCount < session.Turns.Count &&
                context.Messages.Count > nextLogicalCompleteBoundary &&
                context.Messages[nextLogicalCompleteBoundary].Role == ChatRole.User)
            {
                var turn = session.Turns[nextTurnCount];

                // 仅当存在尚未恢复的未配对尾部（nextUnrecoveredTailCount > 0）时才提交 RecoverSessionFact。
                if (nextUnrecoveredTailCount > 0 && nextTurnCount > 0)
                {
                    var prevTurn = session.Turns[nextTurnCount - 1];
                    var prevRun  = prevTurn.Runs.Count > 0 ? prevTurn.Runs[^1] : null;
                    if (prevRun is not null)
                    {
                        facts.Add(new RecoverSessionFact(
                            prevRun.Id,
                            nextCompleteProtocolBoundary,
                            "Rewind unpaired protocol tail after earlier interrupted run.",
                            NextEventIdLocked()));
                        nextHiddenProtocolCount  += nextUnrecoveredTailCount;
                        nextUnrecoveredTailCount  = 0;
                    }
                }

                var initialRun = turn.Runs.Count > 0 ? turn.Runs[0] : null;
                committedUserDisplayId = FormatUserDisplayEntryId(turn.Id);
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
                    InitialModelSelectionRevision : initialRun?.ModelSelection?.Revision));
                nextProtocolIndex++;
                nextCompleteProtocolBoundary = nextProtocolIndex;
                nextLogicalCompleteBoundary++;
                nextUnrecoveredTailCount     = 0;
                nextTurnCount++;
                if (initialRun is not null)
                {
                    pendingActiveRunId  = initialRun.Id;
                    pendingActiveTurnId = turn.Id;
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
                        CompletionAuditEventId : NextEventIdLocked()));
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
                ApplyConfirmedCommitAsyncState(nextProtocolIndex, nextCompleteProtocolBoundary,
                                               nextLogicalCompleteBoundary, nextUnrecoveredTailCount,
                                               nextHiddenProtocolCount, nextTurnCount, pendingActiveRunId,
                                               pendingActiveTurnId, finishedRunId, committedUserDisplayId,
                                               committedReceipt.CommitPosition);
                throw;
            }

            // 仅在 SQLite 确认后推进全部内存游标与已确认投影。
            ApplyConfirmedCommitAsyncState(nextProtocolIndex, nextCompleteProtocolBoundary,
                                           nextLogicalCompleteBoundary, nextUnrecoveredTailCount,
                                           nextHiddenProtocolCount, nextTurnCount, pendingActiveRunId,
                                           pendingActiveTurnId, finishedRunId, committedUserDisplayId,
                                           receipt.CommitPosition);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ApplyConfirmedCommitAsyncState(
        int     nextProtocolIndex,
        int     nextCompleteProtocolBoundary,
        int     nextLogicalCompleteBoundary,
        int     nextUnrecoveredTailCount,
        int     nextHiddenProtocolCount,
        int     nextTurnCount,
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
        _activeRunId                       = pendingActiveRunId;
        _activeTurnId                      = pendingActiveTurnId;
        if (finishedRunId is not null) _finishedRunIds.Add(finishedRunId);
        if (committedUserDisplayId is not null && _activeRecorder is { } recorder)
            recorder.NotifyInitialUserCommitted(committedUserDisplayId, commitPosition);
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

            var facts = BuildControlEventFactsLocked(records);
            await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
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
            var facts   = BuildControlEventFactsLocked(records);
            var receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);
            var bound   = new SessionLogRecord[records.Count];
            for (var i = 0; i < records.Count; i++)
                bound[i] = records[i] with { Id = $"{SessionId}:{receipt.CommitPosition:D20}:{i:D4}" };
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
                    SessionStoreWriter.ValidateControlRecord(record);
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
                    SessionStoreWriter.ValidateControlRecord(record);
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
                default :
                    throw new NotSupportedException(
                        $"Control record kind '{record.Kind}' is not supported on this incremental store writer.");
            }
        }

        return facts;
    }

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
            if (_incrementalStore.IsWritePoisoned ||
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
