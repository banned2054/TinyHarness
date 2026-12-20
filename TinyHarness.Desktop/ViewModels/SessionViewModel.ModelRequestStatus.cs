using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>
///         管理会话底栏的模型请求阶段与计时反馈：严格区分等待首个响应、接收思考或正文、接收工具参数、
///         静默等待与审批／工具执行，仅在会话选中且请求在途时以 1 秒节拍刷新，避免高频刷新与计时器泄漏。
///     </para>
///     <para>
///         Manages model-request phase and elapsed-time feedback in the session status bar: strictly distinguishes
///         waiting for the first response, receiving reasoning or text, receiving tool arguments, silent waiting, and
///         approval/tool execution, ticking at 1 Hz only while the session is selected and a request is in flight.
///     </para>
/// </summary>
public sealed partial class SessionViewModel
{
    private const long SilentWaitThresholdSeconds = 5;
    private const int  MaxRememberedFinishedRuns  = 16;

    private static readonly TimeSpan ModelRequestTickInterval = TimeSpan.FromSeconds(1);

    private readonly HashSet<string> _finishedRunIds   = new(StringComparer.Ordinal);
    private readonly Queue<string>   _finishedRunOrder = new();
    // 单个活动 Run 已完成对账（实时发布或目录确认／挂载）的正式用户历史身份集合：
    // 与活动 Run 生命周期严格绑定（切换 Run 或运行结束时清空），生产上限受 SessionRunControl.MaxAcceptedAmendments + 1（257）
    // 约束，不因固定较小容量而中途清空丢失已确认身份。
    private          string?         _reconciledUserHistoryRunId;
    private readonly HashSet<string> _reconciledUserHistoryIds = new(StringComparer.Ordinal);

    private TimeProvider         _clock = TimeProvider.System;
    private ActiveModelRequest?  _activeModelRequest;
    private ITimer?              _modelRequestTimer;
    private int                  _modelRequestTimerGeneration;
    private int                  _modelRequestTickPending;
    private int                  _highestFinishedRequestNumber;
    private bool                 _cancelRequestedForActiveRun;
    private bool                 _pauseRequestedForActiveRun;

    /// <summary>
    ///     <para>测试接缝：注入可控时钟以即时验证等待计时、静默切换与计时器回收；生产不设置。</para>
    ///     <para>
    ///         Test seam injecting a controllable clock to verify waiting timers, silent transitions and timer cleanup
    ///         without real delays; production leaves it unset.
    ///     </para>
    /// </summary>
    internal TimeProvider? TestTimeProvider
    {
        get => _clock;
        set
        {
            StopModelRequestTimer();
            _clock = value ?? TimeProvider.System;
            if (_activeModelRequest is not null && IsSelected) EnsureModelRequestTimerStarted();
        }
    }

    /// <summary>
    ///     <para>测试观察点：当前是否存在正在运行的请求状态刷新计时器。</para>
    ///     <para>Test probe indicating whether a live request-status refresh timer is currently active.</para>
    /// </summary>
    internal bool HasActiveModelRequestTimer => _modelRequestTimer is not null;

    /// <summary>
    ///     <para>测试观察点：当前登记的活跃 Run 锚点映射数量，用于验证淘汰与收尾后无泄漏。</para>
    ///     <para>Test probe reporting the tracked active run-anchor count to verify cleanup after eviction and run end.</para>
    /// </summary>
    internal int TrackedRunAnchorCount => _activeRunAnchor is null ? 0 : 1;

    /// <summary>
    ///     <para>测试观察点：当前登记的活动 Run 用户消息锚点（Run、批次序号、批内位置），用于核对目录重载校正。</para>
    ///     <para>Test probe for the tracked active-run user anchor (run, sequence, in-batch index), to verify the catalog-reload correction.</para>
    /// </summary>
    internal (string RunId, long Sequence, int RecordIndex)? ActiveRunAnchorForTests => _activeRunAnchor;

    private sealed class ActiveModelRequest
    {
        internal string?           RunId                   { get; init; }
        internal int               RequestNumber           { get; init; }
        internal bool              SummaryRequest          { get; init; }
        internal ModelRequestPhase Phase                   { get; set; }
        internal string?           ActiveToolName          { get; set; }
        internal DateTimeOffset?   ActiveToolStartedAt     { get; set; }
        internal int               ObservedToolCallCount      { get; set; }
        internal bool              HasInterleavedToolCalls    { get; set; }
        internal bool              ToolCallTrackingOverflowed { get; set; }
        internal DateTimeOffset    StartedAt                  { get; set; }
        internal DateTimeOffset?   LastDataAt              { get; set; }
        internal DateTimeOffset?   PhaseStartedAt          { get; set; }
        internal bool              HasReceivedData         => LastDataAt is not null;
    }

    /// <summary>
    ///     <para>记录已结束的 Run 标识（有界保留最近批次），防止旧 Run 迟到事件污染空闲态或下一 Run。</para>
    ///     <para>
    ///         Records a finished run identity (bounded to recent runs) so late events from an older run cannot pollute
    ///         idle state or the next run.
    ///     </para>
    /// </summary>
    private void RememberFinishedRun(string? runId)
    {
        if (string.IsNullOrEmpty(runId)) return;
        if (!_finishedRunIds.Add(runId)) return;
        _finishedRunOrder.Enqueue(runId);
        while (_finishedRunOrder.Count > MaxRememberedFinishedRuns)
            _finishedRunIds.Remove(_finishedRunOrder.Dequeue());
    }

    /// <summary>
    ///     <para>
    ///         判断带 Run 归属的实时事件是否已过期：优先依据界面已绑定的活动 Run 与宿主实时活动 Run 身份判定；
    ///         二者皆为空时仅以可靠终态事实（有界近期结束集合与宿主线程安全终态查询）拒绝已结束 Run，
    ///         绝不依据模型标签或过程组状态推断终态。<see langword="null" /> 表示合法全局事件，不在此拦截。
    ///     </para>
    ///     <para>
    ///         Determines whether a run-scoped live event is stale: prefers the UI-bound active run and the host's live
    ///         active run identity; when neither is bound, rejects only runs proven terminal via the bounded finished
    ///         set or thread-safe host terminal lookup, never inferring completion from model labels or group state.
    ///         Null represents a legitimate global event and is allowed through.
    ///     </para>
    /// </summary>
    private bool IsStaleLiveRun(string? runId)
    {
        if (string.IsNullOrEmpty(runId)) return false;
        if (_activeRunId is not null)
            return !string.Equals(runId, _activeRunId, StringComparison.Ordinal);
        if (_runtime?.Host.ActiveRunId is { } hostActiveRunId)
            return !string.Equals(runId, hostActiveRunId, StringComparison.Ordinal);
        return IsFinishedRun(runId);
    }

    /// <summary>
    ///     <para>判断指定 Run 是否为当前会话正在运行的活动 Run（含已持久化但尚未收到 RunStarted 的当前 Run）。</para>
    ///     <para>
    ///         Determines whether the given run is this session's currently active run (including a persisted run whose
    ///         RunStarted event has not yet arrived).
    ///     </para>
    /// </summary>
    private bool IsCurrentActiveRun(string? runId)
    {
        if (string.IsNullOrEmpty(runId)) return false;
        var currentRunId = _activeRunId ?? _runtime?.Host.ActiveRunId;
        return currentRunId is not null && string.Equals(runId, currentRunId, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>
    ///         仅依据有界近期结束集合与宿主线程安全终态事实判定某个 Run 是否已结束，不依赖展示标签或过程组状态，
    ///         也不维护无限增长的额外集合。
    ///     </para>
    ///     <para>
    ///         Checks whether a run has finished solely from the bounded recent-finished set and thread-safe host
    ///         terminal state, without relying on display labels or process-group state or growing an unbounded set.
    ///     </para>
    /// </summary>
    private bool IsFinishedRun(string? runId)
    {
        if (string.IsNullOrEmpty(runId)) return false;
        if (_finishedRunIds.Contains(runId)) return true;
        return _runtime?.Host.IsFinishedRun(runId) == true;
    }

    /// <summary>
    ///     <para>绑定当前活动 Run 标识；切换到新 Run 时同步重置已完成模型请求序号高水位。</para>
    ///     <para>Binds the active run identity and resets the highest finished model-request number when the run changes.</para>
    /// </summary>
    private void BindActiveRun(string? runId)
    {
        if (string.IsNullOrEmpty(runId)) return;
        if (string.Equals(_activeRunId, runId, StringComparison.Ordinal)) return;
        // 首条实时用户历史或目录确认可能先于 RunStarted 到达：同一 Run 保留已对账身份，切换 Run 时清空。
        if (_reconciledUserHistoryRunId is not null &&
            !string.Equals(_reconciledUserHistoryRunId, runId, StringComparison.Ordinal))
        {
            _reconciledUserHistoryRunId = null;
            _reconciledUserHistoryIds.Clear();
        }

        _activeRunId                  = runId;
        _highestFinishedRequestNumber = 0;
    }

    private void ClearActiveRunTracking()
    {
        _activeRunId                  = null;
        _highestFinishedRequestNumber = 0;
        _reconciledUserHistoryRunId   = null;
        _reconciledUserHistoryIds.Clear();
    }

    /// <summary>
    ///     <para>
    ///         登记当前活动 Run 一条已完成对账（实时到达或目录已确认／挂载）的正式用户历史身份；
    ///         其他 Run 的调用会被忽略，不会覆盖或污染当前活动 Run 的集合。
    ///     </para>
    ///     <para>
    ///         Records one reconciled formal user-history identity (arrived live or confirmed/mounted from the catalog)
    ///         for the active run; calls for another run are ignored so they never overwrite or pollute the active set.
    ///     </para>
    /// </summary>
    private void RememberReconciledActiveRunUserHistory(string? runId, string historyId)
    {
        if (string.IsNullOrEmpty(runId) || string.IsNullOrEmpty(historyId)) return;
        if (_activeRunId is not null && !string.Equals(_activeRunId, runId, StringComparison.Ordinal)) return;
        if (!string.Equals(_reconciledUserHistoryRunId, runId, StringComparison.Ordinal))
        {
            _reconciledUserHistoryRunId = runId;
            _reconciledUserHistoryIds.Clear();
        }

        _reconciledUserHistoryIds.Add(historyId);
    }

    /// <summary>
    ///     <para>判断该正式用户历史是否已在当前活动 Run 中完成过对账；已对账记录不得再次消费待确认占位。</para>
    ///     <para>
    ///         Returns whether this formal user history has already been reconciled in the active run; reconciled
    ///         records must never consume a pending placeholder again.
    ///     </para>
    /// </summary>
    private bool IsReconciledActiveRunUserHistory(SessionHistoryItem item)
    {
        var runId = item.RunId ?? item.TurnId;
        return !string.IsNullOrEmpty(runId) &&
               string.Equals(_reconciledUserHistoryRunId, runId, StringComparison.Ordinal) &&
               _reconciledUserHistoryIds.Contains(item.Id);
    }

    /// <summary>
    ///     <para>
    ///         应用模型请求观测事件：忽略已结束 Run、旧 Run 或已结束／过期请求序号的快照；请求结束时停止计时、
    ///         清空活动状态并退出陈旧的请求文案；仅非摘要的真实工具调用活动结束时间线首发等待提示，纯协议响应、
    ///         隐藏思考与上下文压缩均不提前结束等待提示。
    ///     </para>
    ///     <para>
    ///         Applies a model-request observation event: ignores snapshots from finished or older runs and finished or
    ///         stale request numbers; stops the timer, clears active state and exits stale request wording on finish;
    ///         only non-summary tool-call activity clears the initial timeline waiting hint, while pure protocol
    ///         framing, hidden reasoning and compaction keep it intact.
    ///     </para>
    /// </summary>
    private void ApplyModelRequestState(string? runId, DesktopModelRequestState state)
    {
        if (IsStaleLiveRun(runId)) return;
        if (runId is not null && _activeRunId is null) BindActiveRun(runId);

        var trackingRunId = runId ?? _activeRunId;

        if (state.IsFinished)
        {
            if (state.RequestNumber > _highestFinishedRequestNumber)
                _highestFinishedRequestNumber = state.RequestNumber;

            if (_activeModelRequest is { } finishedTarget &&
                (finishedTarget.RunId is null || runId is null || finishedTarget.RunId == runId) &&
                state.RequestNumber >= finishedTarget.RequestNumber)
            {
                ClearModelRequestProgress();
                if (state.Outcome == "completed" && !_cancelRequestedForActiveRun && !_pauseRequestedForActiveRun)
                {
                    foreach (var entry in _receivingTools) entry.Row.SetPendingStatus("等待执行");
                }
                else
                    InterruptReceivingTools();
                if (!_cancelRequestedForActiveRun && !_pauseRequestedForActiveRun && _approval is null)
                    Status = "运行中";
            }

            return;
        }

        if (state.RequestNumber <= _highestFinishedRequestNumber) return;
        if (_cancelRequestedForActiveRun || _pauseRequestedForActiveRun || _approval is not null) return;

        if (_activeModelRequest is { } current &&
            (current.RunId is null || runId is null || current.RunId == runId) &&
            state.RequestNumber < current.RequestNumber)
        {
            return;
        }

        var now           = _clock.GetUtcNow();
        var rawStartedAt  = now - TimeSpan.FromMilliseconds(Math.Max(0, state.ElapsedMilliseconds));
        var isSameRequest = _activeModelRequest is { } existing &&
                            existing.RequestNumber == state.RequestNumber &&
                            existing.RunId == (runId ?? existing.RunId);
        // 同一请求的起点只能维持或向前校准，避免异步派发延迟把起点向后推移导致耗时倒退或静默缩水。
        var startedAt = isSameRequest && rawStartedAt > _activeModelRequest!.StartedAt
            ? _activeModelRequest.StartedAt
            : rawStartedAt;
        DateTimeOffset? lastDataAt = state.LastStreamEventMilliseconds is { } lastMs
            ? startedAt + TimeSpan.FromMilliseconds(Math.Max(0, lastMs))
            : state.FirstStreamEventMilliseconds is { } firstMs
                ? startedAt + TimeSpan.FromMilliseconds(Math.Max(0, firstMs))
                : null;
        DateTimeOffset? phaseStartedAt = state.PhaseStartedMilliseconds is { } phaseMs
            ? startedAt + TimeSpan.FromMilliseconds(Math.Max(0, phaseMs))
            : null;
        var isReceivingTools = state.Phase == ModelRequestPhase.ReceivingTools;
        var isOverflowed     = isReceivingTools && state.ToolCallTrackingOverflowed;
        var isInterleaved    = isReceivingTools && (state.HasInterleavedToolCalls || isOverflowed);
        DateTimeOffset? activeToolStartedAt = isReceivingTools && !isInterleaved &&
                                              state.ActiveToolStartedMilliseconds is { } toolMs
            ? startedAt + TimeSpan.FromMilliseconds(Math.Max(0, toolMs))
            : null;

        if (isSameRequest)
        {
            var active        = _activeModelRequest!;
            var previousPhase = active.Phase;
            active.StartedAt                  = startedAt;
            active.Phase                      = state.Phase;
            active.HasInterleavedToolCalls    = isInterleaved;
            active.ToolCallTrackingOverflowed = isOverflowed;
            active.ObservedToolCallCount      = isReceivingTools ? Math.Max(0, state.ObservedToolCallCount) : 0;
            active.ActiveToolName             = isReceivingTools && !isInterleaved ? state.ActiveToolName : null;
            active.ActiveToolStartedAt        = activeToolStartedAt;
            if (lastDataAt is not null && (active.LastDataAt is null || lastDataAt > active.LastDataAt))
                active.LastDataAt = lastDataAt;
            if (phaseStartedAt is not null) active.PhaseStartedAt = phaseStartedAt;
            else if (previousPhase != state.Phase) active.PhaseStartedAt = lastDataAt ?? now;
        }
        else
        {
            _toolPreviewOverflowed = false;
            _activeModelRequest = new ActiveModelRequest
            {
                RunId                      = trackingRunId,
                RequestNumber              = state.RequestNumber,
                SummaryRequest             = state.SummaryRequest,
                Phase                      = state.Phase,
                HasInterleavedToolCalls    = isInterleaved,
                ToolCallTrackingOverflowed = isOverflowed,
                ObservedToolCallCount      = isReceivingTools ? Math.Max(0, state.ObservedToolCallCount) : 0,
                ActiveToolName             = isReceivingTools && !isInterleaved ? state.ActiveToolName : null,
                ActiveToolStartedAt        = activeToolStartedAt,
                StartedAt                  = startedAt,
                LastDataAt                 = lastDataAt,
                PhaseStartedAt             = phaseStartedAt ?? lastDataAt
            };
        }

        // 确认收到非摘要的真实工具调用活动后结束首发等待提示；纯协议响应、隐藏思考和压缩摘要仍保持原语义。
        if (!state.SummaryRequest && state.Phase == ModelRequestPhase.ReceivingTools)
        {
            IsAwaitingResponse = false;
            ShowReceivingTools(trackingRunId ?? "unidentified-run", state);
        }

        RefreshModelRequestStatus();
        if (IsSelected) EnsureModelRequestTimerStarted();
    }

    /// <summary>
    ///     <para>流式正文或思考增量到达时刷新最近收到数据的时刻与阶段，避免流式输出期间误报静默等待。</para>
    ///     <para>
    ///         Updates the last-data timestamp and phase when streamed text or reasoning arrives so active streaming is
    ///         never misreported as a silent wait.
    ///     </para>
    /// </summary>
    private void NoteModelStreamDelta(string? runId, ModelRequestPhase phase)
    {
        if (IsStaleLiveRun(runId) || _activeModelRequest is not { } active ||
            _cancelRequestedForActiveRun || _pauseRequestedForActiveRun || _approval is not null)
            return;
        if (runId is not null && active.RunId is not null && runId != active.RunId) return;

        var now = _clock.GetUtcNow();
        active.LastDataAt = now;
        if (active.Phase != phase)
        {
            active.Phase                      = phase;
            active.ActiveToolName             = null;
            active.ActiveToolStartedAt        = null;
            active.ObservedToolCallCount      = 0;
            active.HasInterleavedToolCalls    = false;
            active.ToolCallTrackingOverflowed = false;
            active.PhaseStartedAt             = now;
        }

        RefreshModelRequestStatus();
    }

    /// <summary>
    ///     <para>会话选中状态变化时启停 1 秒计时器；后台未选中会话不持有计时器，切回后立即刷新真实耗时。</para>
    ///     <para>
    ///         Starts or stops the 1-second timer on selection changes; unselected sessions keep no timer and refresh
    ///         the true elapsed time immediately upon reselection.
    ///     </para>
    /// </summary>
    private void OnModelRequestSelectionChanged(bool selected)
    {
        if (!selected)
        {
            StopModelRequestTimer();
            return;
        }

        if (_activeModelRequest is null || _cancelRequestedForActiveRun || _pauseRequestedForActiveRun ||
            _approval is not null)
            return;
        RefreshModelRequestStatus();
        EnsureModelRequestTimerStarted();
    }

    /// <summary>
    ///     <para>清空当前活动模型请求状态并释放计时器；供请求结束、工具启动、审批、取消、暂停、失败与关闭调用。</para>
    ///     <para>
    ///         Clears active model-request state and disposes its timer; called on finish, tool start, approval, cancel,
    ///         pause, error and shutdown.
    ///     </para>
    /// </summary>
    internal void ClearModelRequestProgress()
    {
        _activeModelRequest = null;
        StopModelRequestTimer();
    }

    private void EnsureModelRequestTimerStarted()
    {
        if (_modelRequestTimer is not null) return;
        var generation = Interlocked.Increment(ref _modelRequestTimerGeneration);
        _modelRequestTimer = _clock.CreateTimer(OnModelRequestTimerCallback, generation,
                                                ModelRequestTickInterval, ModelRequestTickInterval);
    }

    private void StopModelRequestTimer()
    {
        Interlocked.Increment(ref _modelRequestTimerGeneration);
        var timer = _modelRequestTimer;
        _modelRequestTimer = null;
        timer?.Dispose();
    }

    private void OnModelRequestTimerCallback(object? state)
    {
        if (state is not int generation || generation != Volatile.Read(ref _modelRequestTimerGeneration)) return;
        if (Interlocked.CompareExchange(ref _modelRequestTickPending, 1, 0) != 0) return;

        ValueTask dispatched;
        try
        {
            dispatched = _dispatch(() =>
            {
                try
                {
                    if (generation != Volatile.Read(ref _modelRequestTimerGeneration) ||
                        _activeModelRequest is null || !IsSelected ||
                        _cancelRequestedForActiveRun || _pauseRequestedForActiveRun || _approval is not null)
                        return;
                    RefreshModelRequestStatus();
                }
                finally
                {
                    Volatile.Write(ref _modelRequestTickPending, 0);
                }
            });
        }
        catch (Exception)
        {
            Volatile.Write(ref _modelRequestTickPending, 0);
            return;
        }

        if (!dispatched.IsCompletedSuccessfully) _ = ObserveModelRequestTickAsync(dispatched.AsTask());
    }

    private async Task ObserveModelRequestTickAsync(Task tick)
    {
        try
        {
            await tick.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 窗口关闭或调度器退出时忽略未完成刷新并重置重入标志。
            Volatile.Write(ref _modelRequestTickPending, 0);
        }
    }

    private void RefreshModelRequestStatus()
    {
        if (_activeModelRequest is not { } active) return;
        Status = FormatModelRequestStatus(active, _clock.GetUtcNow()) +
                 (_toolPreviewOverflowed && active.Phase == ModelRequestPhase.ReceivingTools ? " · 仅展示前 64 个工具预览" : "");
    }

    /// <summary>
    ///     <para>
    ///         将活动模型请求快照格式化为底栏状态文案：明确区分总请求耗时与距上次收到数据时长，
    ///         绝不根据正文猜测工具调用或虚构进度与 token 数。
    ///     </para>
    ///     <para>
    ///         Formats an active model-request snapshot for the status bar: clearly separates total request elapsed time
    ///         from time since the last received data, never guessing tool calls from text or fabricating progress or
    ///         token counts.
    ///     </para>
    /// </summary>
    private static string FormatModelRequestStatus(ActiveModelRequest active, DateTimeOffset now)
    {
        var totalSeconds = WholeSeconds(now - active.StartedAt);
        var idleSeconds  = active.LastDataAt is { } last ? WholeSeconds(now - last) : totalSeconds;
        var phaseSeconds = active.PhaseStartedAt is { } phaseStart ? WholeSeconds(now - phaseStart) : totalSeconds;
        var isSilent     = active.HasReceivedData && idleSeconds >= SilentWaitThresholdSeconds;

        if (active.SummaryRequest)
        {
            if (!active.HasReceivedData)
                return totalSeconds > 0 ? $"正在压缩上下文 · 已等待 {FormatElapsedSeconds(totalSeconds)}" : "正在压缩上下文";
            if (isSilent)
                return $"正在压缩上下文 · 距上次收到数据 {FormatElapsedSeconds(idleSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";
            return totalSeconds > 0 ? $"正在压缩上下文 · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}" : "正在压缩上下文";
        }

        if (!active.HasReceivedData || active.Phase == ModelRequestPhase.WaitingForResponse)
            return totalSeconds > 0 ? $"等待模型响应 · 已等待 {FormatElapsedSeconds(totalSeconds)}" : "等待模型响应";

        if (active.Phase == ModelRequestPhase.ReceivingTools)
        {
            if (active.HasInterleavedToolCalls || active.ToolCallTrackingOverflowed)
            {
                var multiLabel = active.ToolCallTrackingOverflowed
                    ? active.ObservedToolCallCount > 0
                        ? $"正在接收多个工具参数（超过 {active.ObservedToolCallCount} 个调用）"
                        : "正在接收多个工具参数"
                    : active.ObservedToolCallCount > 1
                        ? $"正在接收多个工具参数（{active.ObservedToolCallCount} 个调用）"
                        : "正在接收多个工具参数";
                if (isSilent)
                    return $"{multiLabel} · 距上次收到数据 {FormatElapsedSeconds(idleSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";
                if (phaseSeconds > 0 && totalSeconds > phaseSeconds)
                    return $"{multiLabel} · 参数阶段 {FormatElapsedSeconds(phaseSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";
                if (phaseSeconds > 0)
                    return $"{multiLabel} · 参数阶段 {FormatElapsedSeconds(phaseSeconds)}";
                return totalSeconds > 0 ? $"{multiLabel} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}" : multiLabel;
            }

            var toolName    = string.IsNullOrWhiteSpace(active.ActiveToolName) ? null : active.ActiveToolName;
            var isMultiTool = active.ObservedToolCallCount > 1;
            var label = (toolName, isMultiTool) switch
            {
                ({ } name, true)  => $"正在接收工具参数（{name}，第 {active.ObservedToolCallCount} 个调用）",
                ({ } name, false) => $"正在接收工具参数（{name}）",
                (null, true)      => $"正在接收工具参数（第 {active.ObservedToolCallCount} 个调用）",
                _                 => "正在接收工具参数"
            };
            if (isSilent)
                return $"{label} · 距上次收到数据 {FormatElapsedSeconds(idleSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";

            if (isMultiTool)
            {
                var activeToolSeconds = active.ActiveToolStartedAt is { } toolStart
                    ? WholeSeconds(now - toolStart)
                    : (long?)null;
                var parts = new List<string>(4) { label };
                if (activeToolSeconds is > 0) parts.Add($"当前工具 {FormatElapsedSeconds(activeToolSeconds.Value)}");
                if (phaseSeconds > 0) parts.Add($"参数阶段 {FormatElapsedSeconds(phaseSeconds)}");
                if (totalSeconds > phaseSeconds) parts.Add($"请求已耗时 {FormatElapsedSeconds(totalSeconds)}");
                return string.Join(" · ", parts);
            }

            var singleToolSeconds = active.ActiveToolStartedAt is { } singleStart
                ? WholeSeconds(now - singleStart)
                : phaseSeconds;
            if (singleToolSeconds > 0 && totalSeconds > singleToolSeconds)
                return $"{label} · 已接收 {FormatElapsedSeconds(singleToolSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";
            if (singleToolSeconds > 0)
                return $"{label} · 已接收 {FormatElapsedSeconds(singleToolSeconds)}";
            return totalSeconds > 0 ? $"{label} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}" : label;
        }

        if (isSilent)
        {
            var silentLabel = active.Phase == ModelRequestPhase.ReceivingReasoning ? "模型思考中" : "模型响应中";
            return $"{silentLabel} · 距上次收到数据 {FormatElapsedSeconds(idleSeconds)} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}";
        }

        var activeLabel = active.Phase switch
        {
            ModelRequestPhase.ReceivingReasoning => "正在接收思考",
            ModelRequestPhase.ReceivingText      => "正在接收回复",
            _                                    => "模型响应中"
        };
        return totalSeconds > 0 ? $"{activeLabel} · 请求已耗时 {FormatElapsedSeconds(totalSeconds)}" : activeLabel;
    }

    private static long WholeSeconds(TimeSpan duration) =>
        duration <= TimeSpan.Zero ? 0 : (long)duration.TotalSeconds;

    private static string FormatElapsedSeconds(long seconds)
    {
        if (seconds < 60) return $"{seconds} 秒";
        var minutes   = seconds / 60;
        var remainder = seconds % 60;
        return remainder == 0 ? $"{minutes} 分钟" : $"{minutes} 分 {remainder} 秒";
    }
}
