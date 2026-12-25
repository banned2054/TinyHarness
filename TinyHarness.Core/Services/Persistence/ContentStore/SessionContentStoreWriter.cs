using Microsoft.Data.Sqlite;
using System.Globalization;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         隔离 SQLite v3 写入接缝标记接口：当前仅用于无副作用增量写入路径，
///         副作用执行意图提交一律硬阻断。
///     </para>
///     <para>
///         Internal isolated SQLite v3 writer seam: currently serves side-effect-free incremental writes only,
///         hard-blocking side-effect execution intent commits.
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
///         仅用于显式隔离无副作用接入（生产默认仍走旧 JSONL），硬阻断一切真实副作用派发（含事务 A 与 MCP 预读），
///         全部游标与内存投影仅在 SQLite 事务确认后推进。
///     </para>
///     <para>
///         Core runtime writer adapter backed by the isolated SQLite v3
///         <see cref="SessionContentIncrementalStore" />. Used strictly via explicit isolated side-effect-free wiring
///         (leaving production JSONL defaults untouched); hard-blocks all real side-effect dispatch (including TxA and
///         MCP pre-read) and advances cursors and projections strictly after SQLite commit confirmation.
///     </para>
/// </summary>
internal sealed class SessionContentStoreWriter : IIncrementalSessionStoreWriter
{
    internal const string SideEffectBlockedMessage =
        "Side-effect tool execution is hard-blocked on the isolated incremental store seam.";

    private readonly SessionContentIncrementalStore       _incrementalStore;
    private readonly bool                                 _ownsStore;
    private readonly IReadOnlyDictionary<string, string>? _knownSecrets;
    private readonly SecretRedactor                       _redactor;
    private readonly SemaphoreSlim                        _gate = new(1, 1);
    private readonly HashSet<string>                      _finishedRunIds = new(StringComparer.Ordinal);

    private bool    _sessionCreated;
    private long    _lastCommittedPosition;
    private int     _persistedTurnCount;
    private int     _persistedProtocolIndex;
    private string? _activeRunId;
    private string? _activeTurnId;
    private long    _nextCommitOrdinal;
    private long    _nextEventOrdinal;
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

    internal int PersistedProtocolIndex => _persistedProtocolIndex;

    public bool    IsHealthy      => !_poisoned && !_incrementalStore.IsWritePoisoned;
    public string? WriteFailure   => _writeFailure;
    public string  SnapshotPath   => _incrementalStore.Database.DatabasePath;
    public string  StoreDirectory => _incrementalStore.Database.StoreDirectory;
    public long    CommitSequence => _lastCommittedPosition;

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
            var nextProtocolIndex = _persistedProtocolIndex;
            var nextTurnCount = _persistedTurnCount;
            string? pendingActiveRunId = _activeRunId;
            string? pendingActiveTurnId = _activeTurnId;
            string? finishedRunId = null;
            string? committedUserDisplayId = null;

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
                nextProtocolIndex = 1;
            }

            // 2. 新回合与首条用户消息（仅当用户消息已进入上下文时提交，避免空批次或提前推进）。
            if (nextTurnCount < session.Turns.Count && context.Messages.Count > nextProtocolIndex)
            {
                var turn = session.Turns[nextTurnCount];
                var userMessage = context.Messages[nextProtocolIndex];
                if (userMessage.Role == ChatRole.User)
                {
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
                    nextTurnCount++;
                    if (initialRun is not null)
                    {
                        pendingActiveRunId  = initialRun.Id;
                        pendingActiveTurnId = turn.Id;
                    }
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

            var receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);

            // 仅在 SQLite 确认后推进全部内存游标与已确认投影。
            _persistedProtocolIndex = nextProtocolIndex;
            _persistedTurnCount     = nextTurnCount;
            _activeRunId            = pendingActiveRunId;
            _activeTurnId           = pendingActiveTurnId;
            if (finishedRunId is not null) _finishedRunIds.Add(finishedRunId);
            if (committedUserDisplayId is not null && _activeRecorder is { } recorder)
                recorder.NotifyInitialUserCommitted(committedUserDisplayId, receipt.CommitPosition);
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task CommitExecutionIntentDeltaAsync(
        ChatSession        session,
        SessionRun         run,
        ToolExecutionDelta delta,
        int                completeProtocolBoundary,
        string             pendingInspectionReason,
        CancellationToken  cancellationToken) =>
        throw new NotSupportedException(SideEffectBlockedMessage);

    public Task CommitExecutionIntentAsync(
        ChatSession session, ConversationContext context, CancellationToken cancellationToken) =>
        throw new NotSupportedException(SideEffectBlockedMessage);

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
            var receipt = await CommitFactsLockedAsync(facts, cancellationToken).ConfigureAwait(false);

            // 仅在 SQLite 确认后推进协议序号与 Run 终态状态。
            _persistedProtocolIndex += protocolMessagesAppended;
            if (finishedRunId is not null)
            {
                _finishedRunIds.Add(finishedRunId);
                if (string.Equals(_activeRunId, finishedRunId, StringComparison.Ordinal))
                {
                    _activeRunId  = null;
                    _activeTurnId = null;
                }
            }

            return receipt;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal string NextEventId()
    {
        var ordinal = Interlocked.Increment(ref _nextEventOrdinal);
        return $"{SessionId}:evt:{ordinal:D8}";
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
        return $"{SessionId}:commit:{ordinal.ToString("D8", CultureInfo.InvariantCulture)}";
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
