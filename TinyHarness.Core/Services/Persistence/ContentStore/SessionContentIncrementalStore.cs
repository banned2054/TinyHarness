using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         基于真实 SQLite <c>BEGIN IMMEDIATE</c> 事务的增量会话正文存储：
///         单实例惰性复用已核验 v3 连接（保留 <c>Pooling=false</c> 与确定性释放），仅以单次新增事实为输入，
///         不扫描、复制或序列化历史前缀；在事务内核验版本/身份/墓碑、提交头与父位置、检查阻断门禁、
///         单活动 Run、五维工具状态机（T1～T15）、完整协议切点与 MCP 图片观察原子意图，并同事务写入权威事件、
///         正文引用、当前投影与五类双向事件槽。
///     </para>
///     <para>
///         Incremental SQLite session-content store backed by <c>BEGIN IMMEDIATE</c> transactions: lazily reuses one
///         verified v3 connection per instance (preserving <c>Pooling=false</c> and deterministic disposal), accepts
///         only newly produced facts without scanning or copying historical prefixes, and enforces inspection gates,
///         parent-position concurrency, single active run, the five-dimensional tool state machine (T1–T15),
///         verified protocol boundaries, and atomic MCP image-observation intents in one transaction.
///     </para>
/// </summary>
internal sealed partial class SessionContentIncrementalStore : IAsyncDisposable, IDisposable
{
    private const string CanonicalBatchDomain = "th.incremental-batch.v1";

    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true);

    private readonly SessionContentDatabase _database;
    private readonly SemaphoreSlim          _connectionGate = new(1, 1);
    private readonly Lock                   _poisonLock     = new();
    private          SqliteConnection?      _activeConnection;
    private          (string SessionId, string RunId, long CommitPos, int UnsettledCount)? _unsettledCache;
    private readonly Dictionary<string, SessionGateCache> _gateCache = new(StringComparer.Ordinal);
    private          bool                   _isWritePoisoned;
    private          bool                   _disposed;

    private sealed class SessionGateCache
    {
        public long DataVersion { get; set; }
        public bool ToolProjectionVerified { get; set; }
        public List<(long RecoveryCommitPos, int RewoundBoundary)>? RecoveryWindows { get; set; }
        public Dictionary<string, long>? OpenUnknownMcpObservations { get; set; }
    }

    internal SessionContentIncrementalStore(SessionContentDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    internal SessionContentDatabase Database => _database;

    /// <summary>
    ///     <para>当前已打开的活跃连接（未打开时为 <c>null</c>）；仅供隔离诊断探针挂载原生 profiling。</para>
    ///     <para>The currently open active connection, or null when not yet opened; used only by isolated diagnostic probes for native profiling.</para>
    /// </summary>
    internal SqliteConnection? ActiveConnectionForDiagnostics => _activeConnection;

    /// <summary>
    ///     <para>可选的单次提交分段计时接收器；仅由隔离性能诊断探针设置，正常存储操作保持 <c>null</c>。</para>
    ///     <para>Optional per-commit stage-timing sink set only by isolated performance probes; null during normal operation.</para>
    /// </summary>
    internal SessionContentCommitStageTimings? CommitStageTimings { get; set; }

    /// <summary>
    ///     <para>写入器是否因不确定提交结果或事务中取消而进入毒化停写态。</para>
    ///     <para>Whether this writer is poisoned after an uncertain commit outcome or mid-commit cancellation.</para>
    /// </summary>
    internal bool IsWritePoisoned
    {
        get
        {
            lock (_poisonLock) return _isWritePoisoned;
        }
    }

    /// <summary>
    ///     <para>释放当前持有的 SQLite 连接与并发门禁，确保 Windows 文件句柄确定性关闭。</para>
    ///     <para>Closes any active SQLite connection and releases the gate deterministically.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseActiveConnectionUnsafe();
        _connectionGate.Dispose();
    }

    /// <summary>
    ///     <para>异步释放当前持有的 SQLite 连接与并发门禁。</para>
    ///     <para>Asynchronously closes any active SQLite connection and releases the gate.</para>
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _connectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeConnection is not null)
            {
                await _activeConnection.DisposeAsync().ConfigureAwait(false);
                _activeConnection = null;
            }
        }
        finally
        {
            _connectionGate.Release();
            _connectionGate.Dispose();
        }
    }

    /// <summary>
    ///     <para>在当前活跃连接上执行显式 <c>PRAGMA wal_checkpoint(TRUNCATE)</c> 以观测真实落盘体积。</para>
    ///     <para>Runs an explicit <c>PRAGMA wal_checkpoint(TRUNCATE)</c> on the active connection.</para>
    /// </summary>
    internal async Task CheckpointTruncateAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var conn = await EnsureActiveConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    /// <summary>
    ///     <para>在隔离 v3 业务库内创建新会话根记录（拒绝对已墓碑会话复活）。</para>
    ///     <para>Creates a new session root row in the isolated v3 database (rejecting tombstoned sessions).</para>
    /// </summary>
    internal async Task CreateSessionAsync(
        string sessionId, string workspaceRoot, string initialModelId, long createdUtcMs,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNotPoisoned();
        cancellationToken.ThrowIfCancellationRequested();
        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        if (string.IsNullOrWhiteSpace(workspaceRoot) || workspaceRoot.Length > 2048)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Invalid workspace root '{workspaceRoot}'.");
        if (string.IsNullOrWhiteSpace(initialModelId))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Initial model ID cannot be empty.");

        await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _database.EnsureProductionWritableAsync(cancellationToken, sessionId).ConfigureAwait(false);
            var connection = await EnsureActiveConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var tx   = _database.BeginVerifiedV3WriteTransaction(connection, stageTimings : null, cancellationToken);
            using var cmd  = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session (
                    session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
                ) VALUES ($sid, $ws, $model, $utc, $utc, $utc);
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$ws", workspaceRoot);
            cmd.Parameters.AddWithValue("$model", initialModelId);
            cmd.Parameters.AddWithValue("$utc", createdUtcMs);
            cmd.ExecuteNonQuery();
            _database.RecordProductionWriteInTransaction(connection, tx);
            tx.Commit();
        }
        catch (Exception ex) when (ex is not SessionContentStoreException and not OperationCanceledException)
        {
            CloseActiveConnectionUnsafe();
            throw WrapException(ex, duringCommit : false);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    /// <summary>
    ///     <para>
    ///         在 <c>BEGIN IMMEDIATE</c> 事务内提交单个增量业务批次：先冻结请求快照，再按全字段
    ///         （含 <c>ExpectedParentPosition</c>）计算无歧义摘要并核对幂等/冲突；新提交校验头尾一致、父位置、
    ///         检查阻断门禁、单活动 Run、五维状态机与协议切点，同事务落盘权威事件、正文引用、当前投影与五类双向槽位。
    ///         明确区分 <c>tx.Commit()</c> 失败/不确定（毒化停写）与 <c>tx.Commit()</c> 成功后的后置取消
    ///         （<c>CancelledAfterCommit</c>，不毒化写通道）。
    ///     </para>
    ///     <para>
    ///         Commits one incremental business batch inside <c>BEGIN IMMEDIATE</c>: freezes the request snapshot before
    ///         hashing/awaiting, validates full-field idempotency and conflicts, enforces gates and invariants, and
    ///         distinguishes uncertain commit failures (poisoning) from post-commit cancellation (<c>CancelledAfterCommit</c>
    ///         without poisoning).
    ///     </para>
    /// </summary>
    internal async Task<SessionContentCommitReceipt> CommitBatchAsync(
        SessionContentBatchRequest                   request,
        CancellationToken                            cancellationToken,
        Action<SqliteConnection, SqliteTransaction>? beforeCommitFaultHook = null,
        Action?                                      afterCommitUncertainHook = null)
    {
        var stageClock = CommitStageTimings;
        stageClock?.Reset();
        var stageStart = System.Diagnostics.Stopwatch.GetTimestamp();

        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureNotPoisoned();

        if (cancellationToken.IsCancellationRequested)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.CancelledBeforeExecution,
                $"Commit '{request.CommitId}' was cancelled before execution.");

        ValidateRequestShape(request);

        // 先冻结全部外部可变集合（Facts / PatchFiles / DeclaredTools / DeclaredToolCallIds），防止异步等待期间被修改。
        var frozenRequest      = FreezeRequestSnapshot(request);
        var expectedSlotCount  = CountAuthoritativeSlots(frozenRequest.Facts);
        if (expectedSlotCount <= 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Batch '{frozenRequest.CommitId}' must contain at least one real authoritative fact slot (placeholders are prohibited).");

        var canonicalPayload   = BuildCanonicalBatchPayload(frozenRequest);
        var expectedPayloadSha = SessionContentBatchCommitter.ComputeSha256Hex(canonicalPayload);

        if (stageClock is not null)
            stageClock.PrepareTicks = System.Diagnostics.Stopwatch.GetTimestamp() - stageStart;

        try
        {
            var gateStart = System.Diagnostics.Stopwatch.GetTimestamp();
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (stageClock is not null)
                stageClock.GateWaitTicks = System.Diagnostics.Stopwatch.GetTimestamp() - gateStart;
        }
        catch (OperationCanceledException oce)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.CancelledBeforeExecution,
                $"Commit '{frozenRequest.CommitId}' was cancelled while waiting for connection gate.",
                oce);
        }

        var enteredCommitPhase = false;
        var committed          = false;
        SessionContentCommitReceipt receipt;

        try
        {
            EnsureNotPoisoned();
            await _database.EnsureProductionWritableAsync(cancellationToken, frozenRequest.SessionId)
                           .ConfigureAwait(false);
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var connection = await EnsureActiveConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var tx   = _database.BeginVerifiedV3WriteTransaction(connection, stageClock, cancellationToken);
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            var gateCache  = RefreshGateCacheForDataVersion(connection, tx, frozenRequest.SessionId);
            var t2 = System.Diagnostics.Stopwatch.GetTimestamp();

            if (stageClock is not null)
            {
                stageClock.OpenAndBeginTicks = t1 - t0;
                stageClock.DataVersionTicks  = t2 - t1;
            }

            // 1. 先检查已有 CommitId 重放（含 ExpectedParentPosition、槽与五类事实双向校验）。
            var existingReplay = SessionContentBatchCommitter.TryVerifyExistingBatchReplayInTransaction(
                connection, tx, frozenRequest.SessionId, frozenRequest.CommitId, expectedSlotCount, expectedPayloadSha);
            if (stageClock is not null)
                stageClock.ReplayPrecheckTicks = System.Diagnostics.Stopwatch.GetTimestamp() - t2;
            if (existingReplay is not null)
            {
                if (frozenRequest.ExpectedParentPosition is { } expectedParent &&
                    existingReplay.CommitPosition - 1 != expectedParent)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"CommitId '{frozenRequest.CommitId}' replay parent mismatch: expected parent {expectedParent}, actual {existingReplay.CommitPosition - 1}.");

                return existingReplay;
            }

            // 2. 新提交核对提交头与 ExpectedParentPosition（乐观并发父位置竞争检查）。
            var t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            var sessionRow = ReadSessionRow(connection, tx, frozenRequest.SessionId);
            if (frozenRequest.ExpectedParentPosition is { } parentPos &&
                sessionRow.LastCommitPosition != parentPos)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Parent commit position conflict for session '{frozenRequest.SessionId}': expected {parentPos}, actual {sessionRow.LastCommitPosition}.");

            var activeUnsettled = ResolveInitialUnsettledCount(connection, tx, frozenRequest.SessionId, sessionRow);
            var t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            long writeFactsTicks = 0;
            receipt = SessionContentBatchCommitter.CommitNewBatchPrecheckedInTransaction(
                connection,
                tx,
                frozenRequest.SessionId,
                frozenRequest.CommitId,
                expectedSlotCount,
                canonicalPayload,
                expectedPayloadSha,
                frozenRequest.WrittenUtcMs,
                sessionRow.LastCommitPosition,
                (c, t, pos) =>
                {
                    if (stageClock is null)
                    {
                        ApplyIncrementalFacts(c, t, frozenRequest.SessionId, pos, frozenRequest.WrittenUtcMs,
                                              frozenRequest.Facts, ref sessionRow, ref activeUnsettled, gateCache);
                        return;
                    }

                    var wf0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    ApplyIncrementalFacts(c, t, frozenRequest.SessionId, pos, frozenRequest.WrittenUtcMs,
                                          frozenRequest.Facts, ref sessionRow, ref activeUnsettled, gateCache);
                    writeFactsTicks = System.Diagnostics.Stopwatch.GetTimestamp() - wf0;
                }, preserveActivity : frozenRequest.Facts.All(f => f is RecordControlEventFact { EventKind: "session-title" }))
                with { CanonicalPayloadBytes = canonicalPayload.Length };
            var t5 = System.Diagnostics.Stopwatch.GetTimestamp();

            if (stageClock is not null)
            {
                stageClock.SessionAndParentTicks = t4 - t3;
                stageClock.CommitBodyTicks       = t5 - t4;
                stageClock.WriteFactsTicks       = writeFactsTicks;
            }

            if (beforeCommitFaultHook is not null)
            {
                var hookStart = System.Diagnostics.Stopwatch.GetTimestamp();
                beforeCommitFaultHook(connection, tx);
                if (stageClock is not null)
                    stageClock.BeforeCommitHookTicks = System.Diagnostics.Stopwatch.GetTimestamp() - hookStart;
            }

            if (cancellationToken.IsCancellationRequested)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.CancelledDuringExecution,
                    $"Commit '{frozenRequest.CommitId}' was cancelled during execution before commit.");

            enteredCommitPhase = true;
            var txCommitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (stageClock is not null)
                stageClock.TxCommitStartTimestamp = txCommitStart;
            try
            {
                _database.RecordProductionWriteInTransaction(connection, tx);
                tx.Commit();
                if (stageClock is not null)
                {
                    stageClock.TxCommitEndTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    stageClock.TxCommitTicks = stageClock.TxCommitEndTimestamp - txCommitStart;
                }
                committed = true;
                _unsettledCache = sessionRow.ActiveRunId is not null && activeUnsettled is not null
                    ? (frozenRequest.SessionId, sessionRow.ActiveRunId, receipt.CommitPosition, activeUnsettled.Value)
                    : null;
            }
            catch (Exception commitEx)
            {
                MarkPoisoned(commitEx);
                CloseActiveConnectionUnsafe();
                if (commitEx is SessionContentStoreException) throw;
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.UncertainCommitOutcome,
                    $"Commit '{frozenRequest.CommitId}' outcome is uncertain at commit boundary: {commitEx.Message}",
                    commitEx);
            }
        }
        catch (SessionContentStoreException ex)
        {
            _gateCache.Remove(frozenRequest.SessionId);
            if (ex.Category is SessionContentErrorCategory.UncertainCommitOutcome or
                SessionContentErrorCategory.CancelledDuringExecution)
            {
                MarkPoisoned(ex);
                CloseActiveConnectionUnsafe();
            }
            else if (_activeConnection is { State: not System.Data.ConnectionState.Open })
            {
                CloseActiveConnectionUnsafe();
            }
            throw;
        }
        catch (Exception ex)
        {
            _gateCache.Remove(frozenRequest.SessionId);
            if (enteredCommitPhase)
            {
                MarkPoisoned(ex);
                CloseActiveConnectionUnsafe();
            }
            else if (ex is SqliteException or IOException or AggregateException ||
                     _activeConnection is { State: not System.Data.ConnectionState.Open })
            {
                CloseActiveConnectionUnsafe();
            }
            // 回滚后保留非存储异常的原始类型，不将逻辑错误误判为磁盘故障。
            var category = SessionContentErrorClassifier.TryClassifyException(ex, enteredCommitPhase);
            if (category is null) throw;
            throw new SessionContentStoreException(category.Value, ex.Message, ex);
        }
        finally
        {
            _connectionGate.Release();
        }

        // tx.Commit() 已确定落盘成功：后置取消抛出 CancelledAfterCommit 且绝不毒化写通道；
        // 非取消类后置异常（例如模拟响应丢失）才视为 UncertainCommitOutcome 并毒化。
        if (committed)
        {
            if (afterCommitUncertainHook is not null)
            {
                try
                {
                    afterCommitUncertainHook();
                }
                catch (OperationCanceledException oce)
                {
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.CancelledAfterCommit,
                        $"Commit '{frozenRequest.CommitId}' succeeded on disk before cancellation was observed.",
                        oce,
                        committedReceipt : receipt);
                }
                catch (Exception postEx)
                {
                    MarkPoisoned(postEx);
                    CloseActiveConnectionUnsafe();
                    if (postEx is SessionContentStoreException) throw;
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.UncertainCommitOutcome,
                        $"Commit '{frozenRequest.CommitId}' response lost after commit boundary: {postEx.Message}",
                        postEx);
                }
            }

            if (cancellationToken.IsCancellationRequested)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.CancelledAfterCommit,
                    $"Commit '{frozenRequest.CommitId}' succeeded on disk before cancellation was observed.",
                    committedReceipt : receipt);
        }

        return receipt;
    }

    /// <summary>
    ///     <para>
    ///         只读核对指定 <c>CommitId</c> 是否已在磁盘真实生效（用于响应丢失或毒化停写后重开核对，
    ///         绝不触发写入或重放工具）。
    ///     </para>
    ///     <para>
    ///         Read-only check whether a <c>CommitId</c> actually landed on disk (used after lost responses or writer
    ///         poisoning without mutating state or replaying tools).
    ///     </para>
    /// </summary>
    internal async Task<SessionContentCommitReceipt?> FindCommitByIdAsync(
        string sessionId, string commitId, CancellationToken cancellationToken)
    {
        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        try
        {
            await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var readTx = connection.BeginTransaction(deferred : true);
            using var cmd = connection.CreateCommand();
            cmd.Transaction = readTx;
            cmd.CommandText = """
                SELECT commit_position, typeof(commit_position)
                FROM commit_batch
                WHERE session_id = $sid AND commit_id = $cid;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$cid", commitId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            if (!string.Equals(reader.GetString(1), "integer", StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "commit_batch.commit_position is not an integer.");
            return new SessionContentCommitReceipt(sessionId, commitId, reader.GetInt64(0), WasIdempotentReplay : true);
        }
        catch (Exception ex) when (ex is not SessionContentStoreException and not OperationCanceledException)
        {
            throw WrapException(ex, duringCommit : false);
        }
    }

    /// <summary>
    ///     <para>
    ///         直接从磁盘 SQLite 权威事件表与投影表交叉核验并重构会话完整状态与五维资格快照
    ///         （校验提交头、确认位点与 <c>tool_call_event</c> 权威轨迹，任何可变投影被篡改或洗白均升级为
    ///         <c>Corrupted</c> 并阻断 <c>CanStrictResume</c> 与 <c>CanDispatchSideEffects</c>）。
    ///     </para>
    ///     <para>
    ///         Reconstructs a verified session state and five-dimensional eligibility snapshot directly from SQLite,
    ///         cross-checking commit head, authoritative acknowledgement watermark, and <c>tool_call_event</c> history
    ///         so tampered mutable projections are flagged <c>Corrupted</c> and block resumption/dispatch.
    ///     </para>
    /// </summary>
    internal async Task<SessionContentSessionSnapshot> ReadSessionSnapshotAsync(
        string sessionId, CancellationToken cancellationToken)
    {
        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        try
        {
            await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var readTx = connection.BeginTransaction(deferred : true);
            return ReadSessionSnapshotInTransaction(connection, readTx, sessionId);
        }
        catch (Exception ex) when (ex is not SessionContentStoreException and not OperationCanceledException)
        {
            throw WrapException(ex, duringCommit : false);
        }
    }

    internal static SessionContentSessionSnapshot ReadSessionSnapshotInTransaction(
        SqliteConnection connection, SqliteTransaction readTx, string sessionId)
    {
        if (SessionContentBatchCommitter.IsSessionTombstoned(connection, readTx, sessionId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Session '{sessionId}' is tombstoned.");

        // 1. 校验 session.last_commit_position 与 commit_batch 尾部一致。
        VerifySessionCommitHeadMatchesLedger(connection, readTx, sessionId);

        var session = ReadSessionRow(connection, readTx, sessionId);

        // 2. 反洗白校验：session.acknowledged_through_commit_position 必须精确等于 inspection_acknowledgement 最大值。
        var authAckPos = ReadAuthoritativeAckPosition(connection, readTx, sessionId);
        if (session.AcknowledgedThroughCommitPosition != authAckPos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' acknowledged_through_commit_position ({session.AcknowledgedThroughCommitPosition}) " +
                $"does not match authoritative inspection_acknowledgement watermark ({authAckPos}).");

        var runs           = ReadRunSnapshots(connection, readTx, sessionId);
        var patches        = ReadPatchFilesByInvocation(connection, readTx, sessionId);
        var authToolEvents = ReadAuthoritativeToolEventSummaries(connection, readTx, sessionId);
        var tools          = ReadToolCallSnapshots(connection, readTx, sessionId, authAckPos, patches, authToolEvents);
        var unackedHostObs = ReadUnacknowledgedHostMcpObservations(connection, readTx, sessionId, authAckPos);

        var unackedTools = tools
                          .Where(t => t.RequiresInspection)
                          .Select(t => $"{t.RunId}:{t.InvocationId}")
                          .ToArray();
        var hasCorrupted       = tools.Any(t => t.Outcome == SessionContentToolOutcome.Corrupted);
        var requiresInspection = unackedTools.Length > 0 || unackedHostObs.Count > 0;

        var protoCount    = CountActiveProtocolMessages(connection, readTx, sessionId);
        var toolEvtCount  = (int)CountRows(connection, readTx, "tool_call_event", sessionId);
        var timelineCount = (int)CountRows(connection, readTx, "timeline_entry", sessionId);

        return new SessionContentSessionSnapshot(
            session.SessionId,
            session.WorkspaceRoot,
            session.InitialModelId,
            session.LastCommitPosition,
            session.CompleteProtocolBoundary,
            authAckPos,
            session.ActiveRunId,
            RequiresInspection : requiresInspection,
            CanStrictResume : !hasCorrupted,
            CanDispatchSideEffects : !hasCorrupted && !requiresInspection,
            UnacknowledgedUnknownInvocations : unackedTools,
            UnacknowledgedHostMcpObservations : unackedHostObs,
            Runs : runs,
            ToolCalls : tools,
            ProtocolMessageCount : protoCount,
            ToolCallEventCount : toolEvtCount,
            TimelineEntryCount : timelineCount);
    }

    private async Task<SqliteConnection> EnsureActiveConnectionAsync(CancellationToken cancellationToken)
    {
        if (_activeConnection is not null) return _activeConnection;
        _activeConnection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        return _activeConnection;
    }

    private SessionGateCache RefreshGateCacheForDataVersion(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var dvCmd = SessionContentCommandCache.Rent(connection, tx, "PRAGMA data_version;");
        var dv = Convert.ToInt64(dvCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

        if (_gateCache.TryGetValue(sessionId, out var existing) && existing.DataVersion == dv)
            return existing;

        var fresh = new SessionGateCache { DataVersion = dv };
        _gateCache[sessionId] = fresh;
        return fresh;
    }

    internal async Task<SessionContentToolOutcome?> ReadToolCallOutcomeAsync(
        string sessionId, string runId, string invocationId, CancellationToken cancellationToken)
    {
        SessionContentBatchCommitter.ValidateSessionId(sessionId);
        try
        {
            await using var connection = await _database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var readTx = connection.BeginTransaction(deferred : true);

            if (SessionContentBatchCommitter.IsSessionTombstoned(connection, readTx, sessionId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Session '{sessionId}' is tombstoned.");

            bool se;
            string rawOutcome;
            long lastPos;
            using (var cmd = connection.CreateCommand())
            {
                cmd.Transaction = readTx;
                cmd.CommandText = """
                    SELECT side_effects, outcome, last_outcome_commit_position
                    FROM tool_call
                    WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
                    """;
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$rid", runId);
                cmd.Parameters.AddWithValue("$iid", invocationId);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) return null;
                se         = reader.GetInt32(0) == 1;
                rawOutcome = reader.GetString(1);
                lastPos    = reader.GetInt64(2);
            }

            var authToolEvents = ReadAuthoritativeToolEventSummaries(connection, readTx, sessionId);
            if (!authToolEvents.TryGetValue((runId, invocationId), out var auth) ||
                !string.Equals(auth.LatestOutcomeAfter, rawOutcome, StringComparison.Ordinal) ||
                lastPos != auth.LatestCommitPosition ||
                (auth.SawPrepared && se != auth.PreparedSideEffects) ||
                (!auth.SawPrepared && se) ||
                (se && string.Equals(rawOutcome, "ConfirmedResult", StringComparison.Ordinal) && !auth.SawIntentCommitted))
            {
                return SessionContentToolOutcome.Corrupted;
            }

            return Enum.Parse<SessionContentToolOutcome>(rawOutcome);
        }
        catch (Exception ex) when (ex is not SessionContentStoreException and not OperationCanceledException)
        {
            throw WrapException(ex, duringCommit : false);
        }
    }

    private void CloseActiveConnectionUnsafe()
    {
        _gateCache.Clear();
        _unsettledCache = null;
        var conn = Interlocked.Exchange(ref _activeConnection, null);
        conn?.Dispose();
    }

    private int? ResolveInitialUnsettledCount(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, SessionRowState sessionState)
    {
        if (sessionState.ActiveRunId is null) return 0;
        if (_unsettledCache is { } cached &&
            string.Equals(cached.SessionId, sessionId, StringComparison.Ordinal) &&
            string.Equals(cached.RunId, sessionState.ActiveRunId, StringComparison.Ordinal) &&
            cached.CommitPos == sessionState.LastCommitPosition)
            return cached.UnsettledCount;

        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT COUNT(*) FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND lifecycle != 'Settled';
            """, "$sid", "$rid");
        cmd[0] = sessionId;
        cmd[1] = sessionState.ActiveRunId;
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    internal static void ApplyImportedFacts(
        SqliteConnection connection, SqliteTransaction tx, SessionContentBatchRequest batch, long position)
    {
        var row = ReadSessionRow(connection, tx, batch.SessionId);
        // 仅复原已有意图证据，不制造授权记录，也不进入运行时调度。
        if (batch.Facts is [CommitExecutionIntentFact intent])
        {
            var call = ReadToolCallRow(connection, tx, batch.SessionId, intent.RunId, intent.InvocationId);
            VerifyToolOwnership(call, intent.TurnId, intent.CallId, intent.ToolName);
            SessionContentMigrationMarkers.Require(call.SideEffects && call.Capability == intent.Capability &&
                call.Lifecycle == SessionContentToolLifecycle.Prepared && call.Outcome == SessionContentToolOutcome.Pending &&
                row.ActiveRunId == intent.RunId && row.CompleteProtocolBoundary == intent.CompleteProtocolBoundary);
            var index = 0;
            WriteIntentEvidence(connection, tx, batch.SessionId, position, ref index, intent, new(), new(), call);
            return;
        }
        // 旧日志中晚到 history 可能落在 Run 已结束之后的批次；仅在导入路径按已验证归属补齐终态结算。
        InTransactionWriteState? importedTxState = null;
        if (row.ActiveRunId is null && batch.Facts is [SettleToolConfirmedResultFact or SettleToolUnknownResultFact])
        {
            var (lateTurnId, lateRunId) = batch.Facts[0] switch
            {
                SettleToolConfirmedResultFact c => (c.TurnId, c.RunId),
                SettleToolUnknownResultFact u   => (u.TurnId, u.RunId),
                _                               => (null, null)
            };
            if (lateTurnId is not null && lateRunId is not null)
            {
                using var checkRun = connection.CreateCommand();
                checkRun.Transaction = tx;
                checkRun.CommandText = "SELECT 1 FROM session_run WHERE session_id = $sid AND turn_id = $tid AND run_id = $rid LIMIT 1;";
                checkRun.Parameters.AddWithValue("$sid", batch.SessionId);
                checkRun.Parameters.AddWithValue("$tid", lateTurnId);
                checkRun.Parameters.AddWithValue("$rid", lateRunId);
                SessionContentMigrationMarkers.Require(checkRun.ExecuteScalar() is not null);
                row = row with { ActiveRunId = lateRunId };
                importedTxState = new InTransactionWriteState { VerifiedActiveRun = (lateTurnId, lateRunId) };
            }
        }
        int? unsettled = null;
        ApplyIncrementalFacts(connection, tx, batch.SessionId, position, batch.WrittenUtcMs, batch.Facts,
                              ref row, ref unsettled, new SessionGateCache(), importedTxState);
    }

    private static void ApplyIncrementalFacts(
        SqliteConnection                  connection,
        SqliteTransaction                 tx,
        string                            sessionId,
        long                              commitPosition,
        long                              writtenUtcMs,
        IReadOnlyList<SessionContentFact> facts,
        ref SessionRowState               sessionState,
        ref int?                          activeRunUnsettledCount,
        SessionGateCache                  gateCache,
        InTransactionWriteState?          initialTxState = null)
    {
        var nextEventIndex         = 0;
        var nextTimelineEventIndex = 0;
        var txState                = initialTxState ?? new InTransactionWriteState();

        // 同批声明必须先于协议写入，但时间线先展示助手正文，再按声明顺序展示工具。
        if (facts.Count > 1 && facts[0] is DeclareToolCallFact &&
            facts[^1] is AppendProtocolMessageFact { Role: "Assistant", DisplayEntryId: not null, DeclaredTools.Count: > 0 } assistant &&
            facts.Take(facts.Count - 1).All(fact => fact is DeclareToolCallFact or RecordControlEventFact))
            nextTimelineEventIndex = 1 + (assistant.AdditionalDisplayEntries?.Count ?? 0);
        var reserveAssistant = nextTimelineEventIndex > 0;

        foreach (var fact in facts)
        {
            switch (fact)
            {
                case StartTurnWithUserMessageFact f :
                    ApplyStartTurnWithUserMessage(connection, tx, sessionId, commitPosition, ref nextEventIndex, ref nextTimelineEventIndex, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    if (f.InitialRunId is not null) activeRunUnsettledCount = 0;
                    break;
                case StartRunFact f :
                    ApplyStartRun(connection, tx, sessionId, commitPosition, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    activeRunUnsettledCount = 0;
                    break;
                case DeclareToolCallFact f :
                    ApplyDeclareToolCall(connection, tx, sessionId, commitPosition, ref nextEventIndex, ref nextTimelineEventIndex, writtenUtcMs, f, ref sessionState, txState);
                    if (activeRunUnsettledCount is not null) activeRunUnsettledCount++;
                    break;
                case PrepareToolCallFact f :
                    ApplyPrepareToolCall(connection, tx, sessionId, commitPosition, ref nextEventIndex, f, ref sessionState, txState);
                    break;
                case FailToolPreparationFact f :
                    ApplyFailToolPreparation(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, txState);
                    if (activeRunUnsettledCount is not null) activeRunUnsettledCount = Math.Max(0, activeRunUnsettledCount.Value - 1);
                    break;
                case AuthorizeToolCallFact f :
                    ApplyAuthorizeToolCall(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, txState);
                    if (f.Status == SessionContentAuthorizationStatus.ExplicitlyDenied && activeRunUnsettledCount is not null)
                        activeRunUnsettledCount = Math.Max(0, activeRunUnsettledCount.Value - 1);
                    break;
                case CommitExecutionIntentFact f :
                    ApplyCommitExecutionIntent(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    break;
                case SettleToolKnownNotStartedFact f :
                    ApplySettleKnownNotStarted(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    if (activeRunUnsettledCount is not null) activeRunUnsettledCount = Math.Max(0, activeRunUnsettledCount.Value - 1);
                    break;
                case SettleToolConfirmedResultFact f :
                    ApplySettleConfirmedResult(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    if (activeRunUnsettledCount is not null) activeRunUnsettledCount = Math.Max(0, activeRunUnsettledCount.Value - 1);
                    break;
                case SettleToolUnknownResultFact f :
                    ApplySettleUnknownResult(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, gateCache, txState);
                    if (activeRunUnsettledCount is not null) activeRunUnsettledCount = Math.Max(0, activeRunUnsettledCount.Value - 1);
                    break;
                case AppendProtocolMessageFact f :
                    ApplyAppendProtocolMessage(connection, tx, sessionId, commitPosition, ref nextEventIndex,
                                               ref nextTimelineEventIndex, writtenUtcMs, f, ref sessionState,
                                               activeRunUnsettledCount, gateCache, txState, reserveAssistant);
                    break;
                case FinishRunFact f :
                    ApplyFinishRun(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, ref sessionState, txState);
                    activeRunUnsettledCount = 0;
                    break;
                case RecoverSessionFact f :
                    ApplyRecoverSession(connection, tx, sessionId, commitPosition, ref nextEventIndex, f, ref sessionState, gateCache, txState);
                    activeRunUnsettledCount = 0;
                    break;
                case AcknowledgeInspectionFact f :
                    ApplyAcknowledgeInspection(connection, tx, sessionId, commitPosition, ref nextEventIndex, f, ref sessionState);
                    break;
                case RecordHostMcpImageObservationFact f :
                    ApplyHostMcpObservation(connection, tx, sessionId, commitPosition, ref nextEventIndex, f, gateCache);
                    break;
                case RecordControlEventFact f :
                    ApplyControlEvent(connection, tx, sessionId, commitPosition, ref nextEventIndex, f);
                    break;
                case RecordImageInputFact f :
                    ApplyRecordImageInput(connection, tx, sessionId, commitPosition, writtenUtcMs, f.ImageInput);
                    break;
                case RecordCompactionCheckpointFact f :
                    ApplyRecordCompactionCheckpoint(connection, tx, sessionId, commitPosition, ref nextEventIndex, writtenUtcMs, f, sessionState, gateCache);
                    break;
                case RecordModelRequestFact f :
                    ApplyRecordModelRequest(connection, tx, sessionId, commitPosition, ref nextEventIndex, f);
                    break;
                case RecordAmendmentTimelineEntryFact f :
                    ApplyRecordAmendmentTimelineEntry(connection, tx, sessionId, commitPosition, ref nextTimelineEventIndex, writtenUtcMs, f);
                    break;
                case RecordImportedTimelineEntryFact f :
                    ApplyRecordImportedTimelineEntry(connection, tx, sessionId, commitPosition, ref nextTimelineEventIndex, writtenUtcMs, f);
                    break;
                default :
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"Unsupported incremental fact type '{fact.GetType().Name}'.");
            }
        }
    }

    private void EnsureNotPoisoned()
    {
        if (IsWritePoisoned)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.UncertainCommitOutcome,
                "Incremental store writer is poisoned after an uncertain commit outcome; reopen and reconcile by CommitId.");
    }

    private string? _poisonReason;
    internal string? PoisonReason
    {
        get
        {
            lock (_poisonLock) return _poisonReason;
        }
    }

    private void MarkPoisoned(Exception cause)
    {
        // 派发线程可能在写入器捕获异常前观察到停写状态。
        lock (_poisonLock)
        {
            _poisonReason ??= cause.Message;
            _isWritePoisoned = true;
        }
    }

    private static SessionContentStoreException WrapException(Exception ex, bool duringCommit)
    {
        var category = SessionContentErrorClassifier.ClassifyException(ex, duringCommit);
        return new SessionContentStoreException(category, ex.Message, ex);
    }

    private sealed record SessionRowState(
        string  SessionId,
        string  WorkspaceRoot,
        string  InitialModelId,
        long    LastCommitPosition,
        int     CompleteProtocolBoundary,
        long    AcknowledgedThroughCommitPosition,
        string? ActiveRunId);

    private sealed class InTransactionWriteState
    {
        public (string TurnId, string RunId)? VerifiedActiveRun;
        public Dictionary<(string RunId, string InvocationId), ToolCallRow>? ToolCalls;
        public int? NextProtocolIndex;
        public OpenProtocolTail? OpenTail;

        public void SetToolCall(string runId, ToolCallRow row)
        {
            ToolCalls ??= new Dictionary<(string, string), ToolCallRow>();
            ToolCalls[(runId, row.InvocationId)] = row;
        }

        public bool TryGetToolCall(string runId, string invocationId, out ToolCallRow row)
        {
            if (ToolCalls is not null && ToolCalls.TryGetValue((runId, invocationId), out row!))
                return true;
            row = null!;
            return false;
        }
    }

    private sealed record ToolCallRow(
        string                            InvocationId,
        string                            TurnId,
        string                            CallId,
        string                            ToolName,
        string?                           Capability,
        bool                              SideEffects,
        string                            DisplayEntryId,
        SessionContentToolLifecycle       Lifecycle,
        SessionContentToolOutcome         Outcome,
        SessionContentAuthorizationStatus AuthorizationStatus,
        bool                              HasDurableIntent,
        bool                              RequiresMcpImageObservationIntent,
        bool                              HasMcpImageObservationIntent,
        long                              RowVersion);
}
