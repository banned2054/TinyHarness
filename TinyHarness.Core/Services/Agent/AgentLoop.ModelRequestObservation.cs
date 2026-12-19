using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;

namespace TinyHarness.Core.Services.Agent;

public sealed partial class AgentLoop
{
    /// <summary>
    ///     <para>为一个逻辑请求累计有界观测；只读取 SDK 事件，不推断传输或服务端内部阶段。</para>
    ///     <para>
    ///         Accumulates bounded observations for one logical request from SDK events without inferring transport or
    ///         server internals.
    ///     </para>
    /// </summary>
    private sealed class ModelRequestObservation(
        int requestNumber, bool summaryRequest, int estimatedInputTokens, int messageCount, StreamAccumulator response,
        TimeProvider? timeProvider = null)
    {
        private const long ActivityRefreshIntervalMilliseconds = 1_000;
        private const int  MaxTrackedToolCalls                 = 16;

        private readonly TimeProvider           _timeProvider     = timeProvider ?? TimeProvider.System;
        private readonly long                   _startedTimestamp = (timeProvider ?? TimeProvider.System).GetTimestamp();
        private readonly List<ObservedToolCall> _phaseToolCalls   = [];
        private          long?                  _firstStreamEvent;
        private          long?                  _firstReasoning;
        private          long?                  _firstText;
        private          long?                  _lastStreamEvent;
        private          long?                  _phaseStarted;
        private          long?                  _lastPublishedActivity;
        private          ModelRequestPhase      _phase;
        private          ObservedToolCall?      _currentToolCall;
        private          int                    _phaseToolCallCount;
        private          bool                   _interleavedToolCalls;
        private          bool                   _toolCallTrackingOverflowed;
        private          bool                   _announcedInitialToolName;
        private          bool                   _pendingActivityPublish;
        private          int                    _publishedPhases;

        private long ElapsedMilliseconds =>
            Math.Max(0, (long)_timeProvider.GetElapsedTime(_startedTimestamp).TotalMilliseconds);

        /// <summary>
        ///     <para>记录流活动并指示是否应发布阶段更新；结束事件不会伪造首个 SDK 响应。</para>
        ///     <para>
        ///         Records stream activity and indicates whether a phase update should be published; synthetic end events
        ///         do not invent an SDK response.
        ///     </para>
        /// </summary>
        internal bool Observe(ChatStreamEvent value)
        {
            if (value.Kind == ChatStreamEventKind.End) return false;

            var now                 = ElapsedMilliseconds;
            var previousPhase       = _phase;
            var previousActiveName  = _currentToolCall?.Name;
            var previousStreamEvent = _lastStreamEvent;
            _firstStreamEvent     ??= now;
            _lastStreamEvent        = now;
            switch (value.Kind)
            {
                case ChatStreamEventKind.ReasoningDelta when !string.IsNullOrEmpty(value.ReasoningDelta) :
                case ChatStreamEventKind.ReasoningItem :
                    _firstReasoning ??= now;
                    _phase          =   ModelRequestPhase.ReceivingReasoning;
                    ResetToolPhaseTracking();
                    break;
                case ChatStreamEventKind.ContentDelta when value.ContentDelta.Length > 0 :
                    _firstText ??= now;
                    _phase     =   ModelRequestPhase.ReceivingText;
                    ResetToolPhaseTracking();
                    break;
                case ChatStreamEventKind.ToolCallDelta :
                case ChatStreamEventKind.ToolCallActivity :
                    if (_phase != ModelRequestPhase.ReceivingTools) ResetToolPhaseTracking();
                    _phase = ModelRequestPhase.ReceivingTools;
                    ObserveToolCall(value, now);
                    break;
                default :
                    if (_phase == ModelRequestPhase.WaitingForResponse) _phase = ModelRequestPhase.ReceivingResponse;
                    break;
            }

            if (_phase != previousPhase) _phaseStarted = now;

            var phaseBit     = 1 << (int)_phase;
            var firstOfPhase = (_publishedPhases & phaseBit) == 0;
            var phaseChanged = _phase != previousPhase;
            // 仅允许同一阶段内首个匿名工具调用首次获得函数名时立即补发一次，避免高频切换或交错绕过每秒限频。
            var initialNameResolved = _phase == ModelRequestPhase.ReceivingTools &&
                                      !_interleavedToolCalls &&
                                      !_announcedInitialToolName &&
                                      _phaseToolCallCount == 1 &&
                                      previousActiveName is null &&
                                      _currentToolCall?.Name is not null;
            // 持续接收工具参数、隐藏思考、压缩摘要正文或协议心跳期间按秒刷新活动时间，避免界面误判为静默等待。
            // 普通可见正文经 AssistantTextDelta 直接刷新界面，不额外产生每秒边界事件。
            var supportsPeriodicRefresh = _phase is ModelRequestPhase.ReceivingTools or
                                                    ModelRequestPhase.ReceivingReasoning or
                                                    ModelRequestPhase.ReceivingResponse ||
                                          (_phase == ModelRequestPhase.ReceivingText &&
                                           (summaryRequest || value.Kind != ChatStreamEventKind.ContentDelta ||
                                            value.ContentDelta.Length == 0));
            var periodicRefresh = supportsPeriodicRefresh &&
                                  ((_lastPublishedActivity is { } lastPublished &&
                                    now - lastPublished >= ActivityRefreshIntervalMilliseconds) ||
                                   (previousStreamEvent is { } previousEvent &&
                                    now - previousEvent >= ActivityRefreshIntervalMilliseconds));
            if (!firstOfPhase && !phaseChanged && !initialNameResolved && !periodicRefresh)
            {
                if (supportsPeriodicRefresh) _pendingActivityPublish = true;
                return false;
            }

            if (_phase == ModelRequestPhase.ReceivingTools && _currentToolCall?.Name is not null)
                _announcedInitialToolName = true;
            _publishedPhases        |= phaseBit;
            _lastPublishedActivity  =  now;
            _pendingActivityPublish =  false;
            return true;
        }

        /// <summary>
        ///     <para>
        ///         若存在因限频合并而尚未发布的最新活动状态，返回距离下次 1 秒刷新点还需等待的时长；
        ///         无待补发状态时返回 <see langword="null" />。仅在流读取挂起且主循环不再并发调用
        ///         <see cref="Observe" /> 时读取。
        ///     </para>
        ///     <para>
        ///         Returns the remaining wait until the next 1-second refresh point when a throttled activity state is
        ///         pending publication, or <see langword="null" /> when nothing is pending. Called only while stream
        ///         reads are suspended and <see cref="Observe" /> cannot run concurrently.
        ///     </para>
        /// </summary>
        internal TimeSpan? GetPendingActivityFlushDelay()
        {
            if (!_pendingActivityPublish) return null;
            var remaining = _lastPublishedActivity is { } lastPublished
                ? ActivityRefreshIntervalMilliseconds - (ElapsedMilliseconds - lastPublished)
                : 0;
            return remaining <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(remaining);
        }

        /// <summary>
        ///     <para>
        ///         取出一次待补发的最新活动快照并清除待补发标记；严格保留最近一次真实流事件时间，
        ///         绝不把补发时刻伪装成新数据到达时刻。
        ///     </para>
        ///     <para>
        ///         Consumes a pending deferred activity snapshot and clears the pending flag while preserving the last
        ///         real stream event timestamp, never disguising the flush time as newly arrived model data.
        ///     </para>
        /// </summary>
        internal ModelRequestProgress? TryTakePendingActivityFlush()
        {
            if (!_pendingActivityPublish) return null;
            _pendingActivityPublish = false;
            _lastPublishedActivity  = ElapsedMilliseconds;
            return Snapshot();
        }

        /// <summary>
        ///     <para>生成可展示和落盘的观测快照，不包含正文、推理文本、opaque 或请求头。</para>
        ///     <para>Creates a displayable and persistable observation snapshot without text, reasoning, opaque data or headers.</para>
        /// </summary>
        internal ModelRequestProgress Snapshot(string? outcome = null, bool partialText = false) =>
            new(requestNumber, summaryRequest, ElapsedMilliseconds, outcome, partialText)
            {
                Phase                         = _phase,
                EstimatedInputTokens          = estimatedInputTokens,
                InputMessageCount             = messageCount,
                FirstStreamEventMilliseconds  = _firstStreamEvent,
                FirstReasoningMilliseconds    = _firstReasoning,
                FirstTextMilliseconds         = _firstText,
                LastStreamEventMilliseconds   = _lastStreamEvent,
                PhaseStartedMilliseconds      = _phaseStarted,
                ActiveToolName                = _phase == ModelRequestPhase.ReceivingTools && !_interleavedToolCalls
                    ? _currentToolCall?.Name
                    : null,
                ActiveToolStartedMilliseconds = _phase == ModelRequestPhase.ReceivingTools && !_interleavedToolCalls
                    ? _currentToolCall?.StartedAt
                    : null,
                ObservedToolCallCount         = _phase == ModelRequestPhase.ReceivingTools ? _phaseToolCallCount : 0,
                HasInterleavedToolCalls       = _phase == ModelRequestPhase.ReceivingTools && _interleavedToolCalls,
                ToolCallTrackingOverflowed    = _phase == ModelRequestPhase.ReceivingTools && _toolCallTrackingOverflowed,
                ReasoningCharacters           = response.ReasoningCharacters,
                TextCharacters                = response.TextCharacters,
                InputTokens                   = response.InputTokens,
                OutputTokens                  = response.OutputTokens,
                CachedInputTokens             = response.CachedInputTokens,
                ReasoningTokens               = response.ReasoningTokens
            };

        private void ResetToolPhaseTracking()
        {
            _phaseToolCalls.Clear();
            _currentToolCall            = null;
            _phaseToolCallCount         = 0;
            _interleavedToolCalls       = false;
            _toolCallTrackingOverflowed = false;
            _announcedInitialToolName   = false;
        }

        /// <summary>
        ///     <para>
        ///         按协议调用身份（优先 CallId，其次流槽位索引）有界追踪当前阶段的工具调用，区分同名独立调用、
        ///         先匿名后命名以及多工具交错，不依赖函数名判定身份；超过上限后进入降级聚合态，不再递增无法
        ///         确认的精确计数，也不再为未追踪片段反复分配对象。
        ///     </para>
        ///     <para>
        ///         Tracks tool calls in the current phase with bounded state by protocol identity (CallId first, then
        ///         stream index), distinguishing same-named calls, anonymous-then-named calls and interleaving without
        ///         using function names as identity; once the cap is exceeded, degrades to aggregated reporting without
        ///         inflating unverified counts or allocating per fragment.
        ///     </para>
        /// </summary>
        private void ObserveToolCall(ChatStreamEvent value, long now)
        {
            // 已超过有界追踪上限：本阶段保持降级聚合展示，不再重复扫描、递增虚假计数或分配对象。
            if (_toolCallTrackingOverflowed) return;

            var incomingIndex  = value.ToolCallIndex;
            var incomingCallId = string.IsNullOrWhiteSpace(value.ToolCallId) ? null : value.ToolCallId;
            var incomingName   = string.IsNullOrWhiteSpace(value.ToolCallFunctionName) ? null : value.ToolCallFunctionName;

            var matched = MatchTrackedToolCall(incomingIndex, incomingCallId, incomingName);
            if (matched is not null)
            {
                if (incomingCallId is not null && matched.CallId is null) matched.CallId = incomingCallId;
                if (incomingIndex is not null && matched.Index is null) matched.Index = incomingIndex;
                if (incomingName is not null && matched.Name is null) matched.Name = incomingName;
                if (_currentToolCall is not null && !ReferenceEquals(_currentToolCall, matched))
                    _interleavedToolCalls = true;
                _currentToolCall = matched;
                return;
            }

            if (_phaseToolCalls.Count < MaxTrackedToolCalls)
            {
                _phaseToolCallCount++;
                var created = new ObservedToolCall(incomingIndex, incomingCallId, incomingName, now);
                _phaseToolCalls.Add(created);
                _currentToolCall = created;
                return;
            }

            // 达到有界追踪上限后拒绝把后续片段误计为新调用：保留确认下界（MaxTrackedToolCalls）并降级为多工具聚合。
            _toolCallTrackingOverflowed = true;
            _interleavedToolCalls       = true;
            _currentToolCall            = null;
        }

        private ObservedToolCall? MatchTrackedToolCall(int? index, string? callId, string? name)
        {
            if (callId is not null)
            {
                foreach (var entry in _phaseToolCalls)
                    if (string.Equals(entry.CallId, callId, StringComparison.Ordinal))
                        return entry;
                if (index is not null)
                    foreach (var entry in _phaseToolCalls)
                        if (entry.Index == index && entry.CallId is null)
                            return entry;
                return TryMatchSingleAnonymousEntry(name);
            }

            if (index is not null)
            {
                foreach (var entry in _phaseToolCalls)
                    if (entry.Index == index)
                        return entry;
                return TryMatchSingleAnonymousEntry(name);
            }

            // 无 CallId 与索引的合成事件：空名称或首个匿名条目升级视为延续当前调用，否则按名称匹配已有无身份条目。
            if (_currentToolCall is not null)
            {
                if (name is null || _currentToolCall.Name is null ||
                    string.Equals(_currentToolCall.Name, name, StringComparison.Ordinal))
                    return _currentToolCall;
                foreach (var entry in _phaseToolCalls)
                    if (entry.Index is null && entry.CallId is null &&
                        string.Equals(entry.Name, name, StringComparison.Ordinal))
                        return entry;
            }

            return null;
        }

        private ObservedToolCall? TryMatchSingleAnonymousEntry(string? incomingName) =>
            _phaseToolCalls.Count == 1 &&
            _phaseToolCalls[0].Index is null &&
            _phaseToolCalls[0].CallId is null &&
            (_phaseToolCalls[0].Name is null || incomingName is null ||
             string.Equals(_phaseToolCalls[0].Name, incomingName, StringComparison.Ordinal))
                ? _phaseToolCalls[0]
                : null;

        private sealed class ObservedToolCall(int? index, string? callId, string? name, long startedAt)
        {
            internal int?    Index     { get; set; } = index;
            internal string? CallId    { get; set; } = callId;
            internal string? Name      { get; set; } = name;
            internal long    StartedAt { get; }      = startedAt;
        }
    }
}
