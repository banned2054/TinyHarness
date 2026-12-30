using System.ComponentModel;
using System.Text;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>视图上报的单个可见过程组的视口相对边界与到自身两端的距离。</para>
///     <para>Per-group viewport-relative bounds and distances to the group's own ends reported by the view.</para>
/// </summary>
public sealed record GroupViewportSnapshot(
    string RunId,
    double TopY,
    double BottomY,
    double ViewportHeight)
{
    public double DistanceToTop    => Math.Max(0, -TopY);
    public double DistanceToBottom => Math.Max(0, BottomY - ViewportHeight);
}

/// <summary>
///     <para>视图上报的时间线视口快照：视口高度、偏移、内容总高、可见顶层项的排序键区间，以及可见过程组自身边界。</para>
///     <para>
///         The timeline viewport snapshot reported by the view: viewport height, offset, extent, the sort-key range
///         of the visible top-level items, and the bounds of visible process groups.
///     </para>
/// </summary>
public sealed record TimelineViewport(
    double                                ViewportHeight,
    double                                OffsetY,
    double                                ExtentHeight,
    long?                                 FirstVisibleKey,
    long?                                 LastVisibleKey,
    IReadOnlyList<GroupViewportSnapshot>? VisibleGroups = null)
{
    internal int InputDirection { get; init; }
    internal bool AnchorAdjusted { get; init; }
    internal IReadOnlySet<long>? VisibleRows { get; init; }
}

/// <summary>
///     <para>历史展示各层预算：完整时间线阈值、窗口记录与顶层项上限、常驻正文、单组条目与正文上限。</para>
///     <para>
///         Per-layer history display budgets: the full-timeline threshold, window record and top-level caps, resident
///         body bytes, and the per-group item and body caps.
///     </para>
/// </summary>
internal sealed record HistoryBudget(
    int  FullTimelineRecords,
    int  WindowRecords,
    int  WindowTopLevelItems,
    long WindowBodyBytes,
    int  GroupItems,
    long GroupBodyBytes)
{
    internal static readonly HistoryBudget Default = new(2_400, 2_400, 600, 32L * 1024 * 1024, 400, 4L * 1024 * 1024);
}

/// <summary>
///     <para>
///         会话历史的展示窗口：首屏从目录尾部呈现最新内容，预算内自动补齐完整轻量时间线；超出预算时维护
///         已挂载窗口的首尾位置、两端标记与远离视口一端的淘汰，同会话只保留一个在途读取，历史警告与运行
///         状态分别维护。
///     </para>
///     <para>
///         The display window of session history: the first screen shows the latest content from the catalog tail and
///         fills the complete lightweight timeline within budget; above budget it maintains the mounted window's ends,
///         the end flags, and eviction of the end away from the viewport, keeps one in-flight read per session, and
///         maintains history notices apart from run status.
///     </para>
/// </remarks>
/// <remarks>
///     <para>
///         窗口首尾表示当前已挂载的范围；目录中位于首尾之外的记录通过相邻窗口读取挂载，因此被淘汰的内容仍可
///         按需读回。每条方向的高水位记录本次窗口重建以来该端到达过的最远目录位置，用于判定无进展并停止
///         自动循环。
///     </para>
///     <para>
///         The window ends describe the currently mounted range; catalog records outside them mount through adjacent
///         window reads, so evicted content reads back on demand. Each direction's high-water mark records the farthest
///         catalog position reached since the window was rebuilt, which is how no-progress is detected to stop the
///         automatic loop.
///     </para>
/// </remarks>
public sealed partial class SessionViewModel
{
    private const int    MaxPageItems             = SessionHistoryPagingLimits.MaxPageItems;
    private const int    MaxPageBytes             = SessionHistoryPagingLimits.MaxPageBytes;
    private const double MinimumPrefetchDistance  = 1200;
    private const int    ShrunkPrefetchPageItems  = 50;
    private const double PrefetchShrinkRatio      = 0.75;
    private const int    MaxCachedHistorySessions = 3;

    // 跨会话预算：未选中但仍保留目录与窗口的会话，按最近未选中顺序排队；超出上限时释放最久未选中者。
    // Cross-session budget: unselected sessions that still keep a catalog and window, queued by deselection order; the
    // least recently deselected one is released above the cap.
    private static readonly List<SessionViewModel> ResidentHistorySessions = [];
    private static readonly object                 ResidentHistoryGate     = new();

    private HistoryBudget                              _budget = HistoryBudget.Default;
    private (long Sequence, int RecordIndex)?          _windowFirst;
    private (long Sequence, int RecordIndex)?          _windowLast;
    private bool                                       _hasEarlierHistory;
    private bool                                       _hasLaterHistory;
    private bool                                       _publishedHasEarlier;
    private bool                                       _publishedHasLater;
    private bool                                       _windowed;
    private bool                                       _earlierStalled;
    private bool                                       _laterStalled;
    private bool                                       _historyReadFailed;
    private long                                       _residentBodyBytes;
    private int                                        _catalogVersion;
    private string                                     _historyNotice        = string.Empty;
    private string                                     _historyLimitNotice   = string.Empty;
    private string                                     _historyFailureNotice = string.Empty;
    private string                                     _mountedGroupSummaryFailureNotice = string.Empty;
    private Task?                                      _viewportPump;
    private Task?                                      _pumpDriver;
    private TimelineViewport?                          _viewport;
    private HistoryWindowDirection?                    _prefetchDirection;
    private readonly HashSet<(long Sequence, int Index)>         _overflowPositions   = [];
    private readonly HashSet<(string RunId, HistoryWindowDirection Direction)> _stalledGroups = [];
    private readonly Dictionary<string, HistoryWindowDirection> _groupPrefetchDirections = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fullGroupsAtBatchStart = new(StringComparer.Ordinal);
    private readonly HashSet<string> _budgetCappedGroups = new(StringComparer.Ordinal);
    private          int             _groupWindowRevision;

    /// <summary>
    ///     <para>组内分页或展开状态变更计数：翻页后几何完全相同时视图仍据此重新上报视口。</para>
    ///     <para>Revision counter for group-window commits and expansion changes so views re-report even when geometry is unchanged.</para>
    /// </summary>
    internal int GroupWindowRevision => _groupWindowRevision;
    private readonly Dictionary<ConversationItemViewModel, long> _residentItemBytes   = [];
    private sealed class MountedDetailResidency(int version, bool projected, PropertyChangedEventHandler handler)
    {
        internal int Version { get; } = version;
        internal bool Projected { get; } = projected;
        internal PropertyChangedEventHandler Handler { get; } = handler;
        internal WeakReference<ProcessGroupItemViewModel>? Group { get; set; }
        internal WeakReference<ProcessGroupItemViewModel>? SuppressedByGroup { get; set; }
        internal long DetailBytes { get; set; }
        internal bool SuppressedForGroupBudget { get; set; }
    }

    private readonly Dictionary<ConversationItemViewModel, MountedDetailResidency> _detailResidency = [];
    private int _nextMountedDetailVersion;
    private readonly Dictionary<ProcessGroupItemViewModel, HashSet<string>> _groupHistoryIds = [];
    private readonly Dictionary<ToolActivityItemViewModel, HashSet<string>> _toolHistoryIds = [];
    private SessionHistoryCatalog? _factCatalog;
    private long _factCatalogVersion = -1;
    private HashSet<string> _catalogFactIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownCatalogFactIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int CatalogVersion, int LogicalCount, (long Sequence, int RecordIndex)? First, (long Sequence, int RecordIndex)? Last)>
        _mountedGroupSummaries = new(StringComparer.Ordinal);
    private Task? _mountedGroupSummaryRefresh;
    private CancellationTokenSource? _mountedGroupSummaryCancellation;
    private int  _mountedGroupSummaryGeneration;
    private bool _mountedGroupSummaryDirty;
    private bool _mountedGroupSummaryFailed;
    private readonly Dictionary<string, HistoryWindowDirection> _committedGroupDirections = new(StringComparer.Ordinal);
    private bool _applyingMountedGroupSummaries;

    /// <summary>
    ///     <para>最近一次后台挂载组摘要刷新任务；测试用于确定性等待刷新完成或取消收尾。</para>
    ///     <para>Most recent background mounted-group summary refresh task; tests await it deterministically.</para>
    /// </summary>
    internal Task MountedGroupSummaryCompletion => _mountedGroupSummaryRefresh ?? Task.CompletedTask;

    /// <summary>
    ///     <para>当前按挂载生命周期保留的已确认组摘要数量（严格受限于仍挂载的组）。</para>
    ///     <para>Count of confirmed group summaries retained strictly for currently mounted groups.</para>
    /// </summary>
    internal int MountedGroupSummaryCount => _mountedGroupSummaries.Count;

    /// <summary>
    ///     <para>当前保留的跨段已落盘事实 ID 集合大小（仅限于仍挂载且不在最新驻留目录快照中的条目）。</para>
    ///     <para>Count of retained persisted fact ids from earlier segments (bounded to still-mounted entries outside the current resident snapshot).</para>
    /// </summary>
    internal int KnownCatalogFactCount => _knownCatalogFactIds.Count;
    private readonly HashSet<ConversationItemViewModel>          _windowMountedItems  = [];
    private readonly Dictionary<string, bool>                    _expandedRuns        = new(StringComparer.Ordinal);
    private bool                                                 _mountingWindow;
    private bool                                                 _mountingGroupWindow;
    private bool                                                 _groupPageAwaitingViewport;

    private readonly record struct WindowDemand(string? RunId, HistoryWindowDirection Direction, int MaxItems);

    /// <summary>
    ///     <para>目录起点之前是否仍有未挂载的历史（含已展开过程组内可补读的更早条目）；由窗口提交与淘汰后刷新。</para>
    ///     <para>Whether unmounted history remains before the window start (including earlier entries inside expanded groups); refreshed after window commits and eviction.</para>
    /// </summary>
    public bool HasEarlierHistory => _hasEarlierHistory || HasExpandedGroupWithEarlierItems();

    /// <summary>
    ///     <para>窗口终点之后是否仍有未挂载的历史（被淘汰的新内容、尚未读取的追加或已展开过程组内未挂载的较新条目）。</para>
    ///     <para>Whether unmounted history remains after the window end (evicted newer content, unread appends, or unmounted newer entries inside expanded groups).</para>
    /// </summary>
    public bool HasLaterHistory => _hasLaterHistory || HasExpandedGroupWithLaterItems();

    /// <summary>
    ///     <para>
    ///         历史读取警告：目录截断、单项超限或读取失败；与运行状态分开维护，正常分批不产生提示。
    ///     </para>
    ///     <para>
    ///         History read notices: catalog truncation, oversized items, or read failures; maintained apart from run
    ///         status, and normal paging never produces one.
    ///     </para>
    /// </summary>
    public string HistoryNotice
    {
        get => _historyNotice;
        private set
        {
            if (SetProperty(ref _historyNotice, value)) OnPropertyChanged(nameof(HasHistoryNotice));
        }
    }

    public bool HasHistoryNotice => HistoryNotice.Length > 0;

    /// <summary>
    ///     <para>视口上报命令：视图在布局与滚动后传入 <see cref="TimelineViewport" />，驱动自动补齐与预取。</para>
    ///     <para>The viewport report command: the view passes a <see cref="TimelineViewport" /> after layout and scrolling to drive auto-fill and prefetch.</para>
    /// </summary>
    public RelayCommand<TimelineViewport?> ViewportChangedCommand { get; private set; } = null!;

    /// <summary>
    ///     <para>测试注入点：缩小各层预算以强制启用有界窗口；生产不设置。</para>
    ///     <para>Test seam shrinking the per-layer budgets to force the bounded window; production leaves it unset.</para>
    /// </summary>
    internal HistoryBudget? TestHistoryBudget
    {
        get => _budget;
        set
        {
            _budget = value ?? HistoryBudget.Default;
            _budgetCappedGroups.Clear();
            if (_catalog is not null) _windowed = ActiveContentDatabase is not null || _catalog.EntryCount > _budget.FullTimelineRecords;
        }
    }

    /// <summary>
    ///     <para>
    ///         测试注入点：改写单次窗口读取的投影字节预算，用于以小样例验证单项超限报告；生产不设置则使用 8 MiB。
    ///     </para>
    ///     <para>
    ///         Test seam overriding one window read's projection byte budget to verify oversized-item reports on small
    ///         samples; production leaves it unset and uses 8 MiB.
    ///     </para>
    /// </summary>
    internal int? TestWindowPageBytes { get; set; }

    /// <summary>
    ///     <para>当前已挂载的历史记录数（顶层项加组内条目），供预算测试核对。</para>
    ///     <para>The number of currently mounted history records (top-level items plus group items), for budget tests.</para>
    /// </summary>
    internal int ResidentRecordCount => MountedRecordCount();

    internal long ResidentBodyBytes => _residentBodyBytes;

    internal void EvictTopLevelForTests(ConversationItemViewModel item) => EvictTopLevel(item);

    internal bool HasToolResidencyForTests(ToolActivityItemViewModel tool) =>
        _tools.ContainsValue(tool) || _runningTools.ContainsValue(tool) || _toolHistoryIds.ContainsKey(tool) ||
        _detailResidency.ContainsKey(tool) || _residentItemBytes.ContainsKey(tool) || _windowMountedItems.Contains(tool);

    /// <summary>
    ///     <para>当前窗口是否处于有界模式。</para>
    ///     <para>Whether the window currently runs in bounded mode.</para>
    /// </summary>
    internal bool IsWindowedHistory => _windowed;

    /// <summary>
    ///     <para>是否仍持有历史目录；跨会话预算释放缓存后为 false。</para>
    ///     <para>Whether the history catalog is still held; false after the cross-session budget releases the cache.</para>
    /// </summary>
    internal bool HasHistoryCatalog => _catalog is not null;

    /// <summary>
    ///     <para>当前窗口覆盖的首尾位置；测试用于核对覆盖推进与淘汰边界。</para>
    ///     <para>The covered ends of the current window; tests use them to check coverage advance and eviction bounds.</para>
    /// </summary>
    internal ((long Sequence, int RecordIndex)? First, (long Sequence, int RecordIndex)? Last) WindowCoverage =>
        (_windowFirst, _windowLast);

    /// <summary>
    ///     <para>最近一次补齐任务；测试用它等待自动补齐、预取与淘汰结束。</para>
    ///     <para>The most recent fill task; tests await it to wait for automatic fill, prefetch, and eviction to settle.</para>
    /// </summary>
    internal Task HistoryPumpCompletion => _pumpDriver ?? Task.CompletedTask;

    /// <summary>
    ///     <para>跨会话预算下当前仍保留历史的未选中会话数。</para>
    ///     <para>The number of unselected sessions still keeping history under the cross-session budget.</para>
    /// </summary>
    internal static int ResidentHistorySessionCount
    {
        get
        {
            lock (ResidentHistoryGate) return ResidentHistorySessions.Count;
        }
    }

    /// <summary>
    ///     <para>
    ///         测试接缝：在当前需求上运行补齐泵并返回其任务，与视图上报触发的自动补齐等价；生产不调用。
    ///     </para>
    ///     <para>
    ///         Test seam running the fill pump for the current demand and returning its task, equivalent to what a
    ///         viewport report drives; never called in production.
    ///     </para>
    /// </summary>
    internal Task PumpHistoryAsync() => _pumpDriver = PumpViewportAsync();

    /// <summary>
    ///     <para>记录视图上报的视口快照，并在几何变化时清除无进展标记，按当前需求启动或加入预取。</para>
    ///     <para>
    ///         Records the viewport snapshot reported by the view, clears no-progress flags when the geometry moved, and
    ///         starts or joins prefetching for the current demand.
    ///     </para>
    /// </summary>
    /// <param name="viewport">
    ///     <para>视口几何与可见键区间。</para>
    ///     <para>The viewport geometry and visible key range.</para>
    /// </param>
    internal void UpdateViewport(TimelineViewport viewport)
    {
        if (viewport.InputDirection != 0 || !ViewportEquals(_viewport, viewport))
        {
            if (_viewport is { } previous)
            {
                // 锚点键反映阅读方向；同一项内滚动时，仅在布局尺寸不变时使用偏移。
                var movement = previous.FirstVisibleKey is { } oldKey && viewport.FirstVisibleKey is { } newKey
                    ? newKey.CompareTo(oldKey) : 0;
                if (movement == 0 && previous.ExtentHeight == viewport.ExtentHeight &&
                    previous.ViewportHeight == viewport.ViewportHeight)
                    movement = viewport.OffsetY.CompareTo(previous.OffsetY);
                // 布局补偿会改变首行和偏移。已翻页的组只接受用户输入或尺寸稳定时的滚动换向。
                var input = viewport.InputDirection;
                if (input == 0 && !viewport.AnchorAdjusted && previous.ExtentHeight == viewport.ExtentHeight &&
                    previous.ViewportHeight == viewport.ViewportHeight)
                    input = viewport.OffsetY.CompareTo(previous.OffsetY);
                if (input != 0) movement = input;
                if (movement != 0)
                {
                    var direction = movement < 0 ? HistoryWindowDirection.Earlier : HistoryWindowDirection.Later;
                    _prefetchDirection = direction;
                    if (viewport.VisibleGroups is { } visible)
                        foreach (var group in visible)
                        {
                            if (input != 0 && (_committedGroupDirections.ContainsKey(group.RunId) ||
                                               _viewportPump is { IsCompleted: false }))
                                _committedGroupDirections[group.RunId] = direction;
                            _groupPrefetchDirections[group.RunId] = direction;
                        }
                }
            }
            _viewport = viewport;
            // 视口变化是新信息：之前判为无进展或失败的方向重新允许自动请求。
            // A viewport change is new information: directions previously stalled or failed may be requested again.
            _earlierStalled = false;
            _laterStalled   = false;
            _stalledGroups.Clear();
            _historyReadFailed = false;
            _mountedGroupSummaryFailed = false;
            // 可见组集合变化可能改变公共 HasEarlierHistory/HasLaterHistory（避免视口外组劫持追底）。
            NotifyWindowEnds();
        }

        // 新视口上报解除上一页组内分页的等待门禁，允许视图完成锚点补偿后再按需预取下一页。
        _groupPageAwaitingViewport = false;
        _pumpDriver = PumpViewportAsync();
    }

    private static bool ViewportEquals(TimelineViewport? left, TimelineViewport right)
    {
        if (left is null) return false;
        if (left.ViewportHeight != right.ViewportHeight ||
            left.OffsetY != right.OffsetY ||
            left.ExtentHeight != right.ExtentHeight ||
            left.FirstVisibleKey != right.FirstVisibleKey ||
            left.LastVisibleKey != right.LastVisibleKey)
            return false;
        var leftGroups  = left.VisibleGroups;
        var rightGroups = right.VisibleGroups;
        if (ReferenceEquals(leftGroups, rightGroups)) return true;
        if (leftGroups is null || rightGroups is null || leftGroups.Count != rightGroups.Count) return false;
        for (var i = 0; i < leftGroups.Count; i++)
        {
            var a = leftGroups[i];
            var b = rightGroups[i];
            if (!string.Equals(a.RunId, b.RunId, StringComparison.Ordinal) ||
                Math.Abs(a.TopY - b.TopY) > 0.5 ||
                Math.Abs(a.BottomY - b.BottomY) > 0.5 ||
                Math.Abs(a.ViewportHeight - b.ViewportHeight) > 0.5)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>
    ///         共享首屏加载：建立目录后先呈现最新内容；条目数在完整时间线阈值内时后台补齐到起点，否则启用
    ///         有界窗口等待视口上报。首屏提交不因选择代次变化而丢弃，与 M3 的共享首屏语义一致。
    ///     </para>
    ///     <para>
    ///         The shared first-screen load: after the catalog is built it shows the latest content first; within the
    ///         full-timeline threshold it fills to the start in the background, otherwise it enables the bounded window and
    ///         waits for viewport reports. The first-screen commit is never dropped by a selection change, matching M3.
    ///     </para>
    /// </summary>
    private async Task LoadFirstHistoryAsync()
    {
        if (Id is null || StoreDirectory is null) return;
        await EnsureMetadataLoadedAsync();
        if (_catalog is not { } catalog) return;
        var generation = _historyGeneration;
        // 目录条目数决定首屏策略：预算内一次补齐完整时间线，超预算只呈现尾部并启用双向窗口。
        // The catalog entry count decides the first-screen strategy: within budget the complete timeline is filled at
        // once; above budget only the tail is shown and the bidirectional window is enabled.
        _windowed = ActiveContentDatabase is not null || catalog.EntryCount > _budget.FullTimelineRecords;
        _catalogVersion = catalog.CatalogVersion;
        // 窗口模式首屏只读取窗口预算内的尾部条目，避免先超量加载再整体淘汰。
        // In windowed mode the first screen reads only a tail within the window budget, avoiding an oversized load
        // followed by wholesale eviction.
        var firstItems = _windowed ? Math.Clamp(_budget.WindowRecords, 1, MaxPageItems) : MaxPageItems;
        if (ActiveContentDatabase is not null) firstItems = Math.Min(firstItems, 50);
        await ReadAndCommitWindowAsync(HistoryWindowDirection.Tail, firstItems, CancellationToken.None,
                                       requireSelected: false);
        _historyLoaded = true;
        NotifyWindowEnds();
        if (generation != _historyGeneration) return;
        _pumpDriver = PumpViewportAsync();
    }

    /// <summary>
    ///     <para>
    ///         按当前需求补齐历史：加入同一在途读取，并在其结束后重新评估，直到没有需求、无进展或失败。
    ///     </para>
    ///     <para>
    ///         Fills history for the current demand: joins the single in-flight read and re-evaluates after it ends,
    ///         until there is no demand, no progress, or a failure.
    ///     </para>
    /// </summary>
    private async Task PumpViewportAsync()
    {
        var generation = _historyGeneration;
        while (true)
        {
            var task = _viewportPump ??= RunViewportPumpAsync();
            try
            {
                await task;
            }
            finally
            {
                // 只清除本次观察到的任务：期间可能已被新泵替换。
                // Only clears the task this call observed: a new pump may already have replaced it.
                if (ReferenceEquals(_viewportPump, task)) _viewportPump = null;
            }

            // 期间切换过会话则不再自动续泵：切回后由视口上报或显式加载重新评估。
            // Never continue automatically after a session switch in between: a viewport report or an explicit load
            // re-evaluates after switching back.
            if (generation != _historyGeneration || _viewportPump is not null || CurrentDemand() is null) return;
        }
    }

    /// <summary>
    ///     <para>
    ///         预取泵：每轮按最新视口与两端标记选择一个方向读取并提交一页；取消与切换代次不进入提示，
    ///         读取失败只写入历史警告并停止自动循环，直到视口或目录变化。
    ///     </para>
    ///     <para>
    ///         The prefetch pump: each round picks one direction from the latest viewport and end flags, then reads and
    ///         commits one page; cancellation and selection generations never surface, while read failures only write
    ///         the history notice and stop the automatic loop until the viewport or catalog changes.
    ///     </para>
    /// </summary>
    private async Task RunViewportPumpAsync()
    {
        var cancellation = _viewportCancellation ??= new CancellationTokenSource();
        var token        = cancellation.Token;
        var generation   = _historyGeneration;
        try
        {
            while (generation == _historyGeneration && CurrentDemand() is { } demand)
            {
                if (demand.RunId is { } runId)
                {
                    if (!await ReadAndCommitGroupWindowAsync(runId, demand.Direction, demand.MaxItems, token)) return;
                    // 组内分页每次仅提交一页，避免一次泵循环连续跨过并淘汰中间页；待视口上报后再续读。
                    _groupPageAwaitingViewport = true;
                    return;
                }

                if (!await ReadAndCommitWindowAsync(demand.Direction, demand.MaxItems, token)) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 正常取消（切换会话）：清空在途状态，允许后续重试，不进入提示。
            // A normal cancellation (session switch): clear the in-flight state, allow retries, and raise no notice.
        }
        catch (SessionStoreException) when (generation != _historyGeneration)
        {
            // 切换后的迟到失败按迟到结果丢弃。
            // A late failure after a switch counts as a late result and is discarded.
        }
        catch (Exception exception)
        {
            // 读取失败：历史警告独立于运行状态，不把会话标为「操作失败」，并停止自动循环直到视口或目录变化。
            // A read failure: the history notice stays apart from run status, the session is not marked as failed, and
            // the automatic loop stops until the viewport or catalog changes.
            _historyReadFailed    = true;
            _historyFailureNotice = exception.Message;
            RefreshHistoryNotice();
        }
        finally
        {
            if (ReferenceEquals(_viewportCancellation, cancellation))
            {
                _viewportCancellation = null;
                cancellation.Dispose();
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         计算当前需求：完整时间线模式持续补齐到起点；窗口模式在首屏不满或接近任一端时预取，重叠区域
    ///         保持阅读方向，无进展或失败的方向不再自动请求。
    ///     </para>
    ///     <para>
    ///         Computes the current demand: full-timeline mode keeps filling to the start; window mode prefetches when the
    ///         first screen is insufficient or either end is near, retaining the reading direction in overlapping
    ///         prefetch regions. A stalled or failed direction is never requested automatically again.
    ///     </para>
    /// </summary>
    private WindowDemand? CurrentDemand()
    {
        if (_catalog is null || !_historyLoaded || _historyReadFailed) return null;
        var pageSize = _residentBodyBytes > _budget.WindowBodyBytes * PrefetchShrinkRatio
            ? ShrunkPrefetchPageItems
            : MaxPageItems;
        pageSize = Math.Min(pageSize, Math.Clamp(_budget.WindowRecords, 1, MaxPageItems));

        // 视口已上报时优先服务已展开过程组在两端的可补读缺口，保持单滚动条与阅读锚点一致。
        if (_viewport is { } viewport && TrySelectGroupDemand(viewport, pageSize) is { } groupDemand)
            return groupDemand;

        var earlier = _hasEarlierHistory && !_earlierStalled;
        var later   = _hasLaterHistory && !_laterStalled;
        if (!_windowed)
        {
            // 完整时间线：预算内补齐到起点，不依赖视口。
            // Full timeline: fill to the start within budget without relying on the viewport.
            if (earlier) return new WindowDemand(null, HistoryWindowDirection.Earlier, pageSize);
            return later ? new WindowDemand(null, HistoryWindowDirection.Later, pageSize) : null;
        }

        // 窗口模式等待视图上报视口后再决定方向与距离。
        // Window mode waits for the view's viewport report before deciding direction and distance.
        if (_viewport is not { } windowViewport) return null;
        var threshold   = Math.Max(2 * windowViewport.ViewportHeight, MinimumPrefetchDistance);
        var toTop       = Math.Max(0, windowViewport.OffsetY);
        var toBottom    = Math.Max(0, windowViewport.ExtentHeight - windowViewport.ViewportHeight - windowViewport.OffsetY);
        var uncovered   = windowViewport.ExtentHeight < windowViewport.ViewportHeight;
        var nearEarlier = uncovered || toTop <= threshold;
        var nearLater   = toBottom <= threshold;
        if (nearEarlier && nearLater)
        {
            // 双端预取区重叠时固定方向，避免淘汰对端后又立即将其读回。
            _prefetchDirection ??= earlier && (!later || toTop <= toBottom)
                ? HistoryWindowDirection.Earlier
                : HistoryWindowDirection.Later;
            if (_prefetchDirection == HistoryWindowDirection.Earlier)
                return earlier ? new WindowDemand(null, HistoryWindowDirection.Earlier, pageSize) : null;
            return later ? new WindowDemand(null, HistoryWindowDirection.Later, pageSize) : null;
        }

        if (nearEarlier && earlier)
        {
            _prefetchDirection = HistoryWindowDirection.Earlier;
            return new WindowDemand(null, HistoryWindowDirection.Earlier, pageSize);
        }
        if (!nearLater || !later) return null;
        _prefetchDirection = HistoryWindowDirection.Later;
        return new WindowDemand(null, HistoryWindowDirection.Later, pageSize);
    }

    private WindowDemand? TrySelectGroupDemand(TimelineViewport viewport, int pageSize)
    {
        if (_groupPageAwaitingViewport) return null;
        var threshold     = Math.Max(2 * viewport.ViewportHeight, MinimumPrefetchDistance);
        // 组内单页最多取驻留预算的一半（默认 400/2=200，小预算亦保持滑动重叠），防止整页替换直接淘汰当前阅读锚点。
        var groupPageSize = Math.Clamp(Math.Min(pageSize, Math.Max(1, _budget.GroupItems / 2)), 1, MaxPageItems);

        if (viewport.VisibleGroups is { } visibleGroups)
        {
            if (visibleGroups.Count == 0) return null;
            WindowDemand? bestDemand   = null;
            var           bestDistance = double.MaxValue;
            foreach (var snapshot in visibleGroups)
            {
                if (!_processGroups.TryGetValue(snapshot.RunId, out var group) ||
                    !group.IsExpanded ||
                    group.RunId == _activeRunId ||
                    !group.HasUnmountedCatalogItems)
                    continue;

                var earlier = group.HasEarlierItems &&
                              !_stalledGroups.Contains((group.RunId, HistoryWindowDirection.Earlier));
                var later   = group.HasLaterItems &&
                              !_stalledGroups.Contains((group.RunId, HistoryWindowDirection.Later));
                if (!earlier && !later) continue;

                var distTop       = snapshot.DistanceToTop;
                var distBottom    = snapshot.DistanceToBottom;
                var inEarlierZone = distTop <= threshold;
                var inLaterZone   = distBottom <= threshold;
                if (!inEarlierZone && !inLaterZone) continue;

                HistoryWindowDirection chosen;
                double                 chosenDistance;
                // 从组外进入占位区或拖动跨过整页时，先读回覆盖视口的内容。
                var aboveWindow = group.EarlierSpacerHeight > 0 && snapshot.TopY >= viewport.ViewportHeight;
                var belowWindow = group.LaterSpacerHeight > 0 && snapshot.BottomY <= 0;
                if (aboveWindow || belowWindow)
                {
                    if (aboveWindow ? !earlier : !later) continue;
                    chosen = aboveWindow ? HistoryWindowDirection.Earlier : HistoryWindowDirection.Later;
                    chosenDistance = 0;
                }
                else if (inEarlierZone && inLaterZone)
                {
                    // 双端预取区重叠时严格遵守当前方向：该方向到头或停滞后不再反向反弹，避免乒乓淘汰。
                    if (!_committedGroupDirections.TryGetValue(group.RunId, out var preferred) &&
                        !_groupPrefetchDirections.TryGetValue(group.RunId, out preferred))
                    {
                        preferred = distTop <= distBottom
                            ? HistoryWindowDirection.Earlier
                            : HistoryWindowDirection.Later;
                        _groupPrefetchDirections[group.RunId] = preferred;
                    }

                    if (preferred == HistoryWindowDirection.Earlier)
                    {
                        if (!earlier) continue;
                        chosen         = HistoryWindowDirection.Earlier;
                        chosenDistance = distTop;
                    }
                    else
                    {
                        if (!later) continue;
                        chosen         = HistoryWindowDirection.Later;
                        chosenDistance = distBottom;
                    }
                }
                else if (inEarlierZone)
                {
                    if (!earlier) continue;
                    chosen                                = HistoryWindowDirection.Earlier;
                    chosenDistance                        = distTop;
                    _groupPrefetchDirections[group.RunId] = chosen;
                }
                else
                {
                    if (!later) continue;
                    chosen                                = HistoryWindowDirection.Later;
                    chosenDistance                        = distBottom;
                    _groupPrefetchDirections[group.RunId] = chosen;
                }

                if (!aboveWindow && !belowWindow &&
                    _committedGroupDirections.TryGetValue(group.RunId, out var allowed) && allowed != chosen)
                    continue;

                var limit = GroupReadLimit(group, viewport, chosen, groupPageSize);
                if (limit == 0) continue;
                if (chosenDistance < bestDistance)
                {
                    bestDistance = chosenDistance;
                    bestDemand   = new WindowDemand(group.RunId, chosen, limit);
                }
            }

            return bestDemand;
        }

        // 无视觉树可见组信息的纯 VM 调用方退回全时间线距离判断。
        var toTop       = Math.Max(0, viewport.OffsetY);
        var toBottom    = Math.Max(0, viewport.ExtentHeight - viewport.ViewportHeight - viewport.OffsetY);
        var uncovered   = viewport.ExtentHeight < viewport.ViewportHeight;
        var nearTop     = uncovered || toTop <= threshold;
        var nearBottom  = toBottom <= threshold;
        if (!nearTop && !nearBottom) return null;

        foreach (var group in Items.OfType<ProcessGroupItemViewModel>())
        {
            if (!group.IsExpanded || group.RunId == _activeRunId || !group.HasUnmountedCatalogItems) continue;
            var earlier = group.HasEarlierItems && !_stalledGroups.Contains((group.RunId, HistoryWindowDirection.Earlier));
            var later   = group.HasLaterItems   && !_stalledGroups.Contains((group.RunId, HistoryWindowDirection.Later));
            if (!earlier && !later) continue;

            if (nearTop && nearBottom)
            {
                _prefetchDirection ??= earlier && (!later || toTop <= toBottom)
                    ? HistoryWindowDirection.Earlier
                    : HistoryWindowDirection.Later;
                if (_prefetchDirection == HistoryWindowDirection.Earlier)
                    return earlier ? new WindowDemand(group.RunId, HistoryWindowDirection.Earlier, groupPageSize) : null;
                return later ? new WindowDemand(group.RunId, HistoryWindowDirection.Later, groupPageSize) : null;
            }

            if (nearTop && earlier)
            {
                _prefetchDirection = HistoryWindowDirection.Earlier;
                return new WindowDemand(group.RunId, HistoryWindowDirection.Earlier, groupPageSize);
            }

            if (nearBottom && later)
            {
                _prefetchDirection = HistoryWindowDirection.Later;
                return new WindowDemand(group.RunId, HistoryWindowDirection.Later, groupPageSize);
            }
        }

        return null;
    }

    private bool HasExpandedGroupWithEarlierItems()
    {
        if (_viewport is { VisibleGroups: { } visibleGroups })
            return visibleGroups.Any(snapshot =>
                _processGroups.TryGetValue(snapshot.RunId, out var group) &&
                group.IsExpanded && group.HasEarlierItems);
        return Items.OfType<ProcessGroupItemViewModel>().Any(group => group.IsExpanded && group.HasEarlierItems);
    }

    private bool HasExpandedGroupWithLaterItems()
    {
        if (_viewport is { VisibleGroups: { } visibleGroups })
            return visibleGroups.Any(snapshot =>
                _processGroups.TryGetValue(snapshot.RunId, out var group) &&
                group.IsExpanded && group.HasLaterItems);
        return Items.OfType<ProcessGroupItemViewModel>().Any(group => group.IsExpanded && group.HasLaterItems);
    }

    private void OnGroupExpansionChanged(ProcessGroupItemViewModel group)
    {
        HistoryTrace.Item(TraceKind.Group, group, group.IsExpanded);
        _groupWindowRevision++;
        if (_catalog is { } catalog && group.RunId != _activeRunId)
        {
            RefreshGroupRange(group);
            if (catalog.HasRelocatableEarlier &&
                !catalog.TryGetExactRunRange(group.RunId, group.MountedFirstPosition, group.MountedLastPosition, out _))
                ScheduleMountedGroupSummaryRefresh(catalog);
        }
        if (!group.IsExpanded)
        {
            _stalledGroups.Remove((group.RunId, HistoryWindowDirection.Earlier));
            _stalledGroups.Remove((group.RunId, HistoryWindowDirection.Later));
            _groupPrefetchDirections.Remove(group.RunId);
            _committedGroupDirections.Remove(group.RunId);
        }
        NotifyWindowEnds();
        if (group.IsExpanded && _viewport is not null && group.HasUnmountedCatalogItems)
        {
            _groupPageAwaitingViewport = false;
            _pumpDriver = PumpViewportAsync();
        }
    }

    private void ScheduleMountedGroupSummaryRefresh(SessionHistoryCatalog catalog)
    {
        if (_applyingMountedGroupSummaries || _mountedGroupSummaryFailed) return;
        if (_mountedGroupSummaryRefresh is { IsCompleted: false })
        {
            if (_mountedGroupSummaryGeneration == _historyGeneration)
            {
                // 同代次在途期间有新需求到达：标脏待当前轮次结束后按最新挂载集合再跑一次。
                _mountedGroupSummaryDirty = true;
                return;
            }

            // 切会话返回（A->B->A）后旧代次任务仍在收尾：取消旧请求并保留当前新代次需求。
            var staleCancellation = _mountedGroupSummaryCancellation;
            _mountedGroupSummaryCancellation = null;
            _mountedGroupSummaryRefresh      = null;
            staleCancellation?.Cancel();
        }

        var generation   = _historyGeneration;
        var cancellation = new CancellationTokenSource();
        _mountedGroupSummaryGeneration   = generation;
        _mountedGroupSummaryCancellation = cancellation;
        _mountedGroupSummaryDirty        = false;
        _mountedGroupSummaryRefresh      = RefreshMountedGroupSummariesCoreAsync(catalog, generation, cancellation);
    }

    private async Task RefreshMountedGroupSummariesCoreAsync(
        SessionHistoryCatalog catalog, int generation, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            while (generation == _historyGeneration && ReferenceEquals(_catalog, catalog) && !token.IsCancellationRequested)
            {
                _mountedGroupSummaryDirty = false;
                var runIds = CollectMountedGroupRunIds(extraRunId: null);
                if (runIds is null || runIds.Count == 0) return;

                await catalog.EnsureRunRangeSummariesAsync(runIds, token);
                if (generation != _historyGeneration || !ReferenceEquals(_catalog, catalog) ||
                    token.IsCancellationRequested)
                    return;

                if (_mountedGroupSummaryFailureNotice.Length > 0)
                {
                    _mountedGroupSummaryFailureNotice = string.Empty;
                    RefreshHistoryNotice();
                }

                _applyingMountedGroupSummaries = true;
                try
                {
                    RefreshAllGroupRanges();
                    NotifyWindowEnds();
                }
                finally
                {
                    _applyingMountedGroupSummaries = false;
                }

                if (!_mountedGroupSummaryDirty) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 切换会话或被新代次取代后的正常取消：不污染新代次，也不写入错误提示。
        }
        catch (SessionStoreException) when (generation != _historyGeneration || token.IsCancellationRequested)
        {
            // 旧代次迟到失败直接丢弃。
        }
        catch (Exception exception)
        {
            // 仅在仍属当前代次与同一目录时上报历史读取警告并停下自动重试，保留已确认挂载摘要。
            if (generation == _historyGeneration && ReferenceEquals(_catalog, catalog) && !token.IsCancellationRequested)
            {
                _mountedGroupSummaryFailed        = true;
                _mountedGroupSummaryFailureNotice = exception.Message;
                RefreshHistoryNotice();
            }
        }
        finally
        {
            if (ReferenceEquals(_mountedGroupSummaryCancellation, cancellation))
            {
                _mountedGroupSummaryCancellation = null;
                _mountedGroupSummaryRefresh      = null;
            }
            cancellation.Dispose();
        }
    }

    private async Task TryEnsureRunRangeSummariesAsync(
        SessionHistoryCatalog catalog, IReadOnlyCollection<string> runIds, int generation, CancellationToken token)
    {
        try
        {
            await catalog.EnsureRunRangeSummariesAsync(runIds, token);
            if (generation == _historyGeneration && ReferenceEquals(_catalog, catalog) &&
                _mountedGroupSummaryFailureNotice.Length > 0)
            {
                _mountedGroupSummaryFailureNotice = string.Empty;
                RefreshHistoryNotice();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // 摘要预热失败仅标记摘要通道并保留已确认摘要，不阻断前台页提交或主时间线读取。
            if (generation == _historyGeneration && ReferenceEquals(_catalog, catalog))
            {
                _mountedGroupSummaryFailed        = true;
                _mountedGroupSummaryFailureNotice = exception.Message;
                RefreshHistoryNotice();
            }
        }
    }

    private HashSet<string>? CollectMountedGroupRunIds(string? extraRunId,
                                                       IReadOnlyList<SessionHistoryItem>? windowItems = null)
    {
        HashSet<string>? runIds = null;
        if (!string.IsNullOrEmpty(extraRunId) && extraRunId != _activeRunId)
            (runIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(extraRunId);

        foreach (var group in Items.OfType<ProcessGroupItemViewModel>())
            if (group.RunId != _activeRunId)
                (runIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(group.RunId);

        if (windowItems is not null)
            foreach (var item in windowItems)
            {
                if (item.Kind is not (SessionHistoryKind.Process or SessionHistoryKind.Tool)) continue;
                var itemRunId = item.RunId ?? item.TurnId;
                if (string.IsNullOrEmpty(itemRunId) || itemRunId == _activeRunId) continue;
                (runIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(itemRunId);
            }

        return runIds;
    }

    /// <summary>
    ///     <para>
    ///         读取并提交一个窗口：首屏之外先核对追加，使淘汰的新内容与实时落盘记录进入目录；提交前核对选择
    ///         代次，切换后的迟到页丢弃。该方向未把高水位推得更远时判定无进展并停止自动循环。
    ///     </para>
    ///     <para>
    ///         Reads and commits one window: outside the first screen it reconciles appends first so evicted newer content
    ///         and recorded live items enter the catalog; the selection generation is checked before commit and late pages
    ///         after a switch are discarded. A direction that fails to push its high-water mark further counts as no
    ///         progress and stops the automatic loop.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>是否取得进展且未被代次丢弃。</para>
    ///     <para>Whether progress was made and the generation still matched.</para>
    /// </returns>
    private async Task<bool> ReadAndCommitWindowAsync(HistoryWindowDirection direction, int maxItems,
                                                      CancellationToken token, bool requireSelected = true)
    {
        var catalog    = _catalog!;
        var generation = _historyGeneration;
        var traceSelection = TraceSelection;
        var traceSelectionStart = TraceSelectionStart;
        if (direction != HistoryWindowDirection.Tail)
        {
            var freshStart = HistoryTrace.Start();
            await catalog.EnsureFreshAsync(token);
            if (HistoryTrace.Enabled)
                HistoryTrace.Record(new TraceEvent(TraceKind.Fresh, Session: TraceSession, Selection: traceSelection,
                                                   Direction: (int)direction, DurationMs: HistoryTrace.Elapsed(freshStart)));
            if (requireSelected && generation != _historyGeneration) return false;
            if (SyncCatalogVersion(catalog, preferEarlier : direction == HistoryWindowDirection.Earlier) &&
                ((direction == HistoryWindowDirection.Earlier && !_hasEarlierHistory) ||
                 (direction == HistoryWindowDirection.Later && !_hasLaterHistory)))
                return true;
        }

        var anchor = direction switch
        {
            HistoryWindowDirection.Earlier => _windowFirst,
            HistoryWindowDirection.Later   => _windowLast,
            _                              => null
        };
        var traceStart = HistoryTrace.Start();
        var window = await catalog.ReadSegmentedWindowAsync(
                                                       new HistoryWindowRequest(direction, anchor, maxItems,
                                                                                TestWindowPageBytes ?? MaxPageBytes),
                                                       token);
        if (HistoryTrace.Enabled)
            HistoryTrace.Record(new TraceEvent(TraceKind.Page, Session: TraceSession, Selection: traceSelection,
                                               Direction: (int)direction, DurationMs: HistoryTrace.Elapsed(traceStart),
                                               Bytes: window.BytesRead, Count: window.Items.Count, HasLater: window.HasLater));
        if (requireSelected && generation != _historyGeneration) return false;
        if (_historyFailureNotice.Length > 0)
        {
            _historyFailureNotice = string.Empty;
            RefreshHistoryNotice();
        }
        // 无进展的窗口不提交：提交会把对端内容淘汰后再判为无效，白白损失已挂载内容。
        // A window with no progress is never committed: committing would evict the other end before it is judged
        // useless and lose mounted content for nothing.
        if (!WouldAdvance(window, direction))
        {
            Stall(direction);
            return false;
        }

        if (catalog.HasRelocatableEarlier)
        {
            var groupRuns = CollectMountedGroupRunIds(extraRunId: null, window.Items);
            if (groupRuns is not null)
                await TryEnsureRunRangeSummariesAsync(catalog, groupRuns, generation, token);
            if (requireSelected && generation != _historyGeneration) return false;
        }

        var projectionStart = HistoryTrace.Start();
        var allocated = HistoryTrace.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
        if (catalog.IsContentCatalog) ApplyCatalogRunLabels(catalog.Metadata);
        CommitWindow(window, direction);
        ReattachDetachedProjectedDetails();
        TrimCompletedGroupsToBudget(Items.OfType<ProcessGroupItemViewModel>(), evictLaterFirst: direction == HistoryWindowDirection.Earlier);
        TrimWindowToBudget(direction);
        PruneKnownCatalogFactIds();
        RefreshEndFlags();
        // ReadWindowAsync 内部若因文件变化触发了目录重建，提交后立即同步目录版本与连续覆盖范围，
        // 避免滞后到下一次请求才感知尾部实时覆盖或真实缺口。
        SyncCatalogVersion(catalog, preferEarlier : direction == HistoryWindowDirection.Earlier);
        if (HistoryTrace.Enabled)
        {
            HistoryTrace.Record(new TraceEvent(TraceKind.Projection, Session: TraceSession, Selection: traceSelection,
                                               Direction: (int)direction, DurationMs: HistoryTrace.Elapsed(projectionStart),
                                               Count: window.Items.Count, AllocatedBytes: GC.GetAllocatedBytesForCurrentThread() - allocated,
                                               Gc0: GC.CollectionCount(0), Gc1: GC.CollectionCount(1), Gc2: GC.CollectionCount(2),
                                               HasLater: HasLaterHistory, ProcessAllocatedBytes: GC.GetTotalAllocatedBytes(false),
                                               HeapBytes: GC.GetTotalMemory(false)));
            if (direction == HistoryWindowDirection.Tail)
            {
                TraceFirstPageReady = true;
                HistoryTrace.Record(new TraceEvent(TraceKind.FirstPage, Session: TraceSession, Selection: traceSelection,
                                                   DurationMs: HistoryTrace.Elapsed(traceSelectionStart), Count: window.Items.Count));
            }
        }
        // 内容未覆盖视口时已向一端补齐：暂停自动请求另一端，避免两端互相淘汰而空转。
        // Content does not cover the viewport and one end was filled: the automatic request for the other end is
        // paused so the two ends never evict each other in a loop.
        if (UncoveredViewport())
        {
            if (direction == HistoryWindowDirection.Earlier) _laterStalled = true;
            else _earlierStalled = true;
        }

        return true;
    }

    /// <summary>
    ///     <para>
    ///         判断一个窗口是否会把指定一端的覆盖位置推得更远；首屏总是推进，其余方向以边界是否严格前移为准。
    ///     </para>
    ///     <para>
    ///         Decides whether a window would push the covered position of the given end further; the first screen
    ///         always advances, other directions count only when the bound strictly moves.
    ///     </para>
    /// </summary>
    private bool WouldAdvance(HistoryWindow window, HistoryWindowDirection direction)
    {
        switch (direction)
        {
            case HistoryWindowDirection.Tail:
                return true;
            case HistoryWindowDirection.Earlier:
                return EarliestPosition(window) is { } earliest &&
                       (_windowFirst is not { } first || IsEarlier(earliest, first));
            default:
                var latest = LatestPosition(window);
                return latest is { } bound && (_windowLast is not { } last || IsEarlier(last, bound));
        }
    }

    private void Stall(HistoryWindowDirection direction)
    {
        if (direction == HistoryWindowDirection.Earlier) _earlierStalled = true;
        else _laterStalled = true;
    }

    /// <summary>
    ///     <para>当前上报的视口是否未被内容覆盖（内容总高小于视口高度）。</para>
    ///     <para>Whether the reported viewport is not covered by content (extent height below viewport height).</para>
    /// </summary>
    private bool UncoveredViewport() =>
        _viewport is { } viewport && viewport.ExtentHeight < viewport.ViewportHeight;

    private static bool IsEarlier((long Sequence, int RecordIndex) left, (long Sequence, int RecordIndex) right) =>
        ConversationItemViewModel.CompareLogPosition(left.Sequence, left.RecordIndex, right.Sequence,
                                                     right.RecordIndex) < 0;

    /// <summary>
    ///     <para>
    ///         提交一个窗口：按 M2 批次归并条目并使用目录给出的真实批内位置，推进对应一端的覆盖位置与标记，
    ///         淘汰远离视口的一端回到预算内，并维护历史警告与读取警告。
    ///     </para>
    ///     <para>
    ///         Commits one window: merges items as one M2 batch with the catalog's true in-batch positions, advances the
    ///         covered position and flag at that end, evicts the end away from the viewport back within budget, and
    ///         maintains history notices and read warnings.
    ///     </para>
    /// </summary>
    private void CommitWindow(HistoryWindow window, HistoryWindowDirection direction)
    {
        switch (direction)
        {
            case HistoryWindowDirection.Tail:
                _windowFirst       = EarliestPosition(window) ?? _windowFirst;
                _windowLast        = LatestPosition(window)  ?? _windowLast;
                _hasEarlierHistory = window.HasEarlier;
                _hasLaterHistory   = window.HasLater;
                break;
            case HistoryWindowDirection.Earlier:
                _windowFirst       = EarliestPosition(window) ?? _windowFirst;
                _hasEarlierHistory = window.HasEarlier;
                break;
            default:
                _windowLast      = LatestPosition(window) ?? _windowLast;
                _hasLaterHistory = window.HasLater;
                break;
        }

        EnsureCatalogFactIds();
        ApplyHistoryWindow(window.Items, window.DisplayPositions, window.UpperSequence,
                           direction == HistoryWindowDirection.Earlier);
        TrimCompletedGroupsToBudget(Items.OfType<ProcessGroupItemViewModel>(), evictLaterFirst: false);
        foreach (var overflow in window.Overflow) _overflowPositions.Add((overflow.Sequence, overflow.RecordIndex));
        RefreshAllGroupRanges();
        TrimWindowToBudget(direction);
        PruneKnownCatalogFactIds();
        RefreshEndFlags();
        PublishHistoryNotices();
        var warning = _catalog?.Warning ?? window.Warning;
        if (!string.IsNullOrEmpty(_runError) || !string.IsNullOrEmpty(warning))
            Notice = string.Join('\n', new[] { _runError, warning }.Where(value => !string.IsNullOrEmpty(value)));
        NotifyWindowEnds();
    }

    /// <summary>
    ///     <para>
    ///         读取并提交单个过程组（Run）的相邻窗口：推进组内已挂载范围、按驻留预算淘汰远离本次读取的一端，
    ///         并同步组内逻辑范围与主时间线两端标记。
    ///     </para>
    ///     <para>
    ///         Reads and commits an adjacent window for one process group (run): advances its mounted bounds, evicts the
    ///         end away from this read back within residency budgets, and refreshes both the group range and timeline end flags.
    ///     </para>
    /// </summary>
    private async Task<bool> ReadAndCommitGroupWindowAsync(string runId, HistoryWindowDirection direction,
                                                           int maxItems, CancellationToken token)
    {
        if (_catalog is not { } catalog || !_processGroups.TryGetValue(runId, out var group) || !group.IsExpanded)
            return false;
        var generation = _historyGeneration;
        await catalog.EnsureFreshAsync(token);
        if (IsGroupReadStale(generation, catalog, runId, group)) return false;
        if (SyncCatalogVersion(catalog, preferEarlier: direction == HistoryWindowDirection.Earlier))
            RefreshGroupRange(group);

        var anchor = direction == HistoryWindowDirection.Earlier
            ? group.MountedFirstPosition
            : group.MountedLastPosition;
        if (anchor is null)
        {
            _stalledGroups.Add((runId, direction));
            return false;
        }

        void TraceGroup(TraceKind kind, int count)
        {
            if (!HistoryTrace.Enabled) return;
            HistoryTrace.Record(new TraceEvent(kind, Session: TraceSession, Selection: TraceSelection,
                                               InstanceId: HistoryTrace.Instance(group), Direction: (int)direction,
                                               Count: count, Bytes: group.ResidentBodyBytes, Revision: GroupWindowRevision,
                                               First: Position(group.MountedFirstPosition), Last: Position(group.MountedLastPosition),
                                               Offset: _viewport?.OffsetY ?? 0, HasLater: group.HasLaterItems));

            static long Position((long Sequence, int RecordIndex)? value) =>
                value is { } p ? ConversationItemViewModel.LogOrderKey(p.Sequence, p.RecordIndex) : -1;
        }

        TraceGroup(TraceKind.GroupRequest, maxItems);
        var window = await catalog.ReadRunWindowAsync(
                         runId,
                         new HistoryWindowRequest(direction, anchor, maxItems, TestWindowPageBytes ?? MaxPageBytes),
                         token);
        TraceGroup(TraceKind.GroupRead, window.Items.Count);
        if (IsGroupReadStale(generation, catalog, runId, group)) return false;
        if (_historyFailureNotice.Length > 0)
        {
            _historyFailureNotice = string.Empty;
            RefreshHistoryNotice();
        }

        if (!WouldAdvanceGroup(group, window, direction))
        {
            _stalledGroups.Add((runId, direction));
            return false;
        }

        if (catalog.HasRelocatableEarlier)
        {
            var groupRuns = CollectMountedGroupRunIds(extraRunId: runId);
            if (groupRuns is not null)
                await TryEnsureRunRangeSummariesAsync(catalog, groupRuns, generation, token);
            if (IsGroupReadStale(generation, catalog, runId, group)) return false;
        }

        if (_viewport is { VisibleGroups: not null } latest)
        {
            // 异步读取期间用户可能已离开、换向或接近待淘汰的条目。
            var current = TrySelectGroupDemand(latest, maxItems);
            if (current is null || current.Value.RunId != runId || current.Value.Direction != direction ||
                current.Value.MaxItems < window.Items.Count)
                return false;
            _committedGroupDirections[runId] = direction;
        }
        if (catalog.IsContentCatalog) ApplyCatalogRunLabels(catalog.Metadata);
        CommitGroupWindow(group, window, direction);
        TraceGroup(TraceKind.GroupCommit, group.Items.Count);
        SyncCatalogVersion(catalog, preferEarlier: direction == HistoryWindowDirection.Earlier);
        if (UncoveredViewport())
        {
            if (direction == HistoryWindowDirection.Earlier) _stalledGroups.Add((runId, HistoryWindowDirection.Later));
            else _stalledGroups.Add((runId, HistoryWindowDirection.Earlier));
        }

        return true;
    }

    internal Task<bool> ReadGroupWindowForTestsAsync(string runId, HistoryWindowDirection direction, int count,
                                                     CancellationToken token = default) =>
        ReadAndCommitGroupWindowAsync(runId, direction, count, token);

    internal Task<bool> ReadTailWindowForTestsAsync(int count, CancellationToken token = default) =>
        ReadAndCommitWindowAsync(HistoryWindowDirection.Tail, count, token, requireSelected: false);

    /// <summary>
    ///     <para>测试入口：立即按当前过程组预算淘汰条目，用于核对投影详情的组内记账。</para>
    ///     <para>Test entry that immediately enforces the current group budget to verify projected-detail accounting.</para>
    /// </summary>
    internal void EnforceGroupBudgetForTests(ProcessGroupItemViewModel group) =>
        TrimGroupToBudget(group, evictLaterFirst: false, protectedKey: null);

    private int GroupReadLimit(ProcessGroupItemViewModel group, TimelineViewport viewport,
                               HistoryWindowDirection direction, int requested)
    {
        if (viewport.VisibleRows is not { Count: > 0 } visible) return requested;
        var available = Math.Max(0, _budget.GroupItems - group.Items.Count);
        for (var i = 0; i < group.Items.Count && available < requested; i++)
        {
            var child = group.Items[direction == HistoryWindowDirection.Later ? i : group.Items.Count - 1 - i];
            if (visible.Contains(ConversationItemViewModel.LogOrderKey(child.Seq, child.RecordIndex))) break;
            available++;
        }
        return Math.Min(available, requested);
    }

    private bool IsGroupReadStale(int generation, SessionHistoryCatalog catalog, string runId,
                                  ProcessGroupItemViewModel expectedGroup) =>
        generation != _historyGeneration ||
        !ReferenceEquals(_catalog, catalog) ||
        !_processGroups.TryGetValue(runId, out var current) ||
        !ReferenceEquals(current, expectedGroup) ||
        !expectedGroup.IsExpanded;

    private static bool WouldAdvanceGroup(ProcessGroupItemViewModel group, HistoryWindow window,
                                          HistoryWindowDirection direction) =>
        direction switch
        {
            HistoryWindowDirection.Tail => true,
            HistoryWindowDirection.Earlier => EarliestPosition(window) is { } earliest &&
                                              (group.MountedFirstPosition is not { } first || IsEarlier(earliest, first)),
            _ => LatestPosition(window) is { } latest &&
                 (group.MountedLastPosition is not { } last || IsEarlier(last, latest))
        };

    private void CommitGroupWindow(ProcessGroupItemViewModel group, HistoryWindow window,
                                   HistoryWindowDirection direction, string? protectedKey = null)
    {
        var isPrepend = direction == HistoryWindowDirection.Earlier;
        _historyBatchOpen    = true;
        _mountingWindow      = true;
        _mountingGroupWindow = true;
        EnsureCatalogFactIds();
        if (isPrepend) _timelineNeedsSort = true;
        try
        {
            BeginGroupBatch(group);
            for (var index = 0; index < window.Items.Count; index++)
            {
                var item     = window.Items[index];
                var position = window.DisplayPositions[index];
                RememberKnownCatalogFact(item);
                ApplyHistory(item, isPrepend, position.RecordIndex, position.Sequence,
                             window.UpperSequence);
            }

            foreach (var overflow in window.Overflow)
                _overflowPositions.Add((overflow.Sequence, overflow.RecordIndex));

            AttachProjectedDetails(group);
            var evictLaterFirst = direction == HistoryWindowDirection.Earlier;
            TrimGroupToBudget(group, evictLaterFirst, protectedKey);
        }
        finally
        {
            _mountingGroupWindow = false;
            _mountingWindow      = false;
            _historyBatchOpen    = false;
            CompleteHistoryBatch();
            PruneKnownCatalogFactIds();
        }

        RefreshGroupRange(group);
        _groupWindowRevision++;
        PublishHistoryNotices();
        NotifyWindowEnds();
    }

    /// <summary>
    ///     <para>
    ///         在组内驻留被淘汰后，按稳定展示键（消息 ID 或工具键）重新定位并围绕该键加载连续窗口；目标键
    ///         受保护不被本轮预算淘汰。
    ///     </para>
    ///     <para>
    ///         After residency eviction inside a group, relocates by stable display key (message id or tool key) and
    ///         loads a contiguous window centered on it; the target key is protected from eviction during the commit.
    ///     </para>
    /// </summary>
    internal async Task<bool> ReloadGroupAroundKeyAsync(string runId, string stableKey,
                                                        CancellationToken cancellationToken = default)
    {
        if (_catalog is not { } catalog) return false;
        await catalog.EnsureFreshAsync(cancellationToken);
        var maxItems = Math.Clamp(_budget.GroupItems, 1, MaxPageItems);
        var window = await catalog.ReadRunWindowAroundAsync(runId, stableKey, maxItems,
                                                            TestWindowPageBytes ?? MaxPageBytes, cancellationToken);
        if (window is null) return false;
        if (catalog.HasRelocatableEarlier)
        {
            var groupRuns = CollectMountedGroupRunIds(extraRunId: runId);
            if (groupRuns is not null)
                await catalog.EnsureRunRangeSummariesAsync(groupRuns, cancellationToken);
        }

        if (catalog.IsContentCatalog) ApplyCatalogRunLabels(catalog.Metadata);
        var group = _processGroups.TryGetValue(runId, out var existing)
            ? existing
            : EnsureProcessGroup(runId, window.DisplayPositions.Count > 0 ? window.DisplayPositions[0].Sequence : 0,
                                 window.DisplayPositions.Count > 0 ? window.DisplayPositions[0].RecordIndex : 0);

        // 先释放既有可淘汰目录子项，确保围绕目标键加载的窗口保持连续且不混入旧区间残片。
        if (group.RunId != _activeRunId && group.Items.Count > 0)
        {
            BeginGroupBatch(group);
            group.BeginBatch();
            try
            {
                for (var i = group.Items.Count - 1; i >= 0; i--)
                {
                    var child = group.Items[i];
                    if (IsGroupChildProtected(child, protectedKey: null)) continue;
                    EvictGroupChildAt(group, i, markUnbackedTruncated: false);
                }
            }
            finally
            {
                group.CompleteBatch();
            }
        }

        CommitGroupWindow(group, window, HistoryWindowDirection.Tail, protectedKey: stableKey);
        return true;
    }

    private static (long Sequence, int RecordIndex)? EarliestPosition(HistoryWindow window)
    {
        if (window.Items.Count > 0) return window.DisplayPositions[0];
        (long Sequence, int RecordIndex)? earliest = null;
        foreach (var overflow in window.Overflow)
            if (earliest is null ||
                ConversationItemViewModel.CompareLogPosition(overflow.Sequence, overflow.RecordIndex,
                                                             earliest.Value.Sequence, earliest.Value.RecordIndex) < 0)
                earliest = (overflow.Sequence, overflow.RecordIndex);
        return earliest;
    }

    private static (long Sequence, int RecordIndex)? LatestPosition(HistoryWindow window)
    {
        if (window.Items.Count > 0) return window.DisplayPositions[^1];
        (long Sequence, int RecordIndex)? latest = null;
        foreach (var overflow in window.Overflow)
            if (latest is null ||
                ConversationItemViewModel.CompareLogPosition(overflow.Sequence, overflow.RecordIndex,
                                                             latest.Value.Sequence, latest.Value.RecordIndex) > 0)
                latest = (overflow.Sequence, overflow.RecordIndex);
        return latest;
    }

    /// <summary>
    ///     <para>
    ///         把窗口条目作为一次 M2 批次归并，传递目录的完整展示坐标与快照上界，并标记这些条目由窗口读取挂载，
    ///         供覆盖边界与淘汰核对。
    ///     </para>
    ///     <para>
    ///         Merges the window items as one M2 batch with the catalog's complete display coordinates and snapshot
    ///         upper bound, marking them as mounted by window reads for covered-bound and eviction checks.
    ///     </para>
    /// </summary>
    private void ApplyHistoryWindow(IReadOnlyList<SessionHistoryItem> items,
                                    IReadOnlyList<(long Sequence, int RecordIndex)> displayPositions,
                                    long catalogUpperSequence, bool isPrepend)
    {
        if (items.Count == 0) return;
        _historyBatchOpen = true;
        _mountingWindow   = true;
        if (isPrepend)
        {
            _timelineNeedsSort = true;
            _fullGroupsAtBatchStart.Clear();
            foreach (var group in Items.OfType<ProcessGroupItemViewModel>())
            {
                if (group.RunId != _activeRunId && IsGroupAtResidencyBudget(group))
                    _fullGroupsAtBatchStart.Add(group.RunId);
            }
        }
        try
        {
            for (var index = 0; index < items.Count; index++)
            {
                var item     = items[index];
                var position = displayPositions[index];
                RememberKnownCatalogFact(item);
                ApplyHistory(item, isPrepend, position.RecordIndex, position.Sequence, catalogUpperSequence);
            }
        }
        finally
        {
            _fullGroupsAtBatchStart.Clear();
            _mountingWindow   = false;
            _historyBatchOpen = false;
            CompleteHistoryBatch();
        }
    }

    private void NotifyWindowEnds()
    {
        var earlier = HasEarlierHistory;
        var later   = HasLaterHistory;
        if (earlier != _publishedHasEarlier)
        {
            _publishedHasEarlier = earlier;
            OnPropertyChanged(nameof(HasEarlierHistory));
        }

        if (later != _publishedHasLater)
        {
            _publishedHasLater = later;
            OnPropertyChanged(nameof(HasLaterHistory));
        }
    }

    /// <summary>
    ///     <para>
    ///         把目录截断说明与单项超限位置并入历史限制说明；读取失败单独一类，两者都不进入运行状态。
    ///     </para>
    ///     <para>
    ///         Folds the catalog truncation notice and oversized positions into the history limit notice; read failures
    ///         are their own class, and neither touches run status.
    ///     </para>
    /// </summary>
    private void PublishHistoryNotices()
    {
        var parts = new List<string>();
        if (_catalog?.TruncationNotice is { } truncation) parts.Add(truncation);
        if (_overflowPositions.Count > 0)
            parts.Add($"{_overflowPositions.Count} 条记录超过 {TestWindowPageBytes ?? MaxPageBytes:N0} 字节单项上限，未展示。");
        _historyLimitNotice = string.Join('\n', parts);
        RefreshHistoryNotice();
    }

    /// <summary>
    ///     <para>合并限制说明与读取失败两类历史警告；正常分批两者皆为空，不产生提示。</para>
    ///     <para>Merges the limit notice and the read-failure notice; normal paging leaves both empty and raises no notice.</para>
    /// </summary>
    private void RefreshHistoryNotice()
    {
        var notice = string.Join('\n',
                                   new[] { _historyLimitNotice, _historyFailureNotice, _mountedGroupSummaryFailureNotice }
                                       .Where(line => line.Length > 0));
        HistoryNotice = notice.Length == 0 ? string.Empty : _factory.Redact(notice);
    }

    /// <summary>
    ///     <para>
    ///         超预算时启用有界窗口并淘汰远离视口一端的整条顶层项；刚向某一端补齐时先淘汰另一端，避免把刚
    ///         挂载的阅读范围立即丢弃而空转。该端最外项属于可见区间、活动 Run 组或流式消息时改从另一端淘汰，
    ///         两端都不可淘汰时停止并允许暂时超出预算。
    ///     </para>
    ///     <para>
    ///         Above budget the bounded window is enabled and whole top-level items at the end away from the viewport are
    ///         evicted; right after filling one end the other end goes first, so freshly mounted reading content is not
    ///         discarded immediately. When the chosen end's outermost item belongs to the visible range, the active run's
    ///         group, or the streaming message the other end is used, and when neither end is evictable the loop stops
    ///         and the window may stay above budget.
    ///     </para>
    /// </summary>
    /// <param name="direction">
    ///     <para>刚提交的窗口方向；首屏与尾部读取按视口距离决定。</para>
    ///     <para>The window direction just committed; the first screen and tail reads decide by viewport distance.</para>
    /// </param>
    private void TrimWindowToBudget(HistoryWindowDirection direction)
    {
        if (!OverWindowBudget()) return;
        _windowed = true;
        var laterFirst = direction switch
        {
            HistoryWindowDirection.Earlier => true,
            HistoryWindowDirection.Later   => false,
            _                              => EvictLaterFirst()
        };
        // 只从选定的远端淘汰；该端最外项受保护时停止并允许暂时超出预算，不改淘汰另一端而把刚补齐的内容丢掉。
        // Only the chosen far end is trimmed; when its outermost item is protected trimming stops and the window may
        // stay above budget, instead of evicting the other end and discarding what was just filled.
        EvictFromEnd(laterFirst);

        // 覆盖位置随剩余挂载项更新：被淘汰块落在新边界之外，相邻读取随后能把它读回。
        // Covered positions follow the remaining mounted items: the evicted block lies beyond the new bounds and
        // adjacent reads bring it back.
        if (!ReconcileCatalogCoverage(laterFirst))
        {
            if (ExtremeWindowPosition(latest: false) is { } first) _windowFirst = first;
            if (ExtremeWindowPosition(latest: true) is { } last) _windowLast = last;
        }
        RefreshEndFlags();
    }

    /// <summary>
    ///     <para>
    ///         选择优先淘汰的一端：视口已知时淘汰距离更远的一端，视口未知时先淘汰更早一端以保留最新内容。
    ///     </para>
    ///     <para>
    ///         Chooses the end to evict first: the farther end when the viewport is known, and the earlier end when it is
    ///         unknown so the latest content stays.
    ///     </para>
    /// </summary>
    private bool EvictLaterFirst()
    {
        if (_viewport is not { } viewport) return false;
        var toTop    = Math.Max(0, viewport.OffsetY);
        var toBottom = Math.Max(0, viewport.ExtentHeight - viewport.ViewportHeight - viewport.OffsetY);
        return toTop < toBottom;
    }

    private bool OverWindowBudget() =>
        MountedRecordCount() > _budget.WindowRecords ||
        Items.Count - _pendingUserMessages.Count > _budget.WindowTopLevelItems ||
        _residentBodyBytes > _budget.WindowBodyBytes;

    private int MountedRecordCount()
    {
        var count = 0;
        foreach (var item in Items)
        {
            // 待确认的用户占位尚未落盘：它不代表已挂载的日志记录，不计入历史淘汰预算。
            // An unconfirmed user placeholder is not recorded yet: it is not a mounted log record and stays out of
            // the history eviction budget.
            if (item is MessageItemViewModel { IsPendingConfirmation: true }) continue;
            count += item is ProcessGroupItemViewModel group ? 1 + group.Items.Count : 1;
        }

        return count;
    }

    /// <summary>
    ///     <para>
    ///         从指定一端逐项淘汰，直到回到预算或该端最外项受保护；返回是否淘汰了至少一项。
    ///     </para>
    ///     <para>
    ///         Evicts item by item from the given end until back within budget or the outermost item there is protected;
    ///         returns whether at least one item was evicted.
    ///     </para>
    /// </summary>
    private bool EvictFromEnd(bool laterEnd)
    {
        var evicted = 0;
        while (OverWindowBudget() && EvictOutermost(laterEnd)) evicted++;
        return evicted > 0;
    }

    /// <summary>
    ///     <para>
    ///         尝试淘汰指定一端最外侧的顶层项并返回是否淘汰；最外项受保护时该端不可淘汰。
    ///     </para>
    ///     <para>
    ///         Tries to evict the outermost top-level item at the given end and reports whether one was evicted; an end
    ///         whose outermost item is protected is not evictable.
    ///     </para>
    /// </summary>
    private bool EvictOutermost(bool laterEnd)
    {
        if (OutermostTopLevel(laterEnd) is not { } candidate) return false;
        if (IsProtectedFromEviction(candidate)) return false;
        EvictTopLevel(candidate);
        return true;
    }

    /// <summary>
    ///     <para>
    ///         指定一端最外侧的顶层项：更晚一端不越过活动 Run 组或流式消息所在组。
    ///     </para>
    ///     <para>
    ///         The outermost top-level item at the given end; the later end never crosses the active run's group or the
    ///         group holding the streaming message.
    ///     </para>
    /// </summary>
    private ConversationItemViewModel? OutermostTopLevel(bool laterEnd)
    {
        if (!laterEnd) return Items.Count > 0 ? Items[0] : null;
        var limit = ProtectedTailStart();
        return limit > 0 ? Items[limit - 1] : null;
    }

    /// <summary>
    ///     <para>
    ///         仍由窗口读取挂载的条目中最边缘的位置：更早一端取最小，更晚一端取活动 Run 组之前的最大；实时
    ///         路径挂载的条目不参与，避免把读取范围之外的位置误判为已覆盖。
    ///     </para>
    ///     <para>
    ///         The outermost position among items still mounted by window reads: the minimum for the earlier end, the
    ///         maximum before the active run's group for the later end; live-mounted items never take part, so positions
    ///         outside the read range are never mistaken as covered.
    ///     </para>
    /// </summary>
    private (long Sequence, int RecordIndex)? ExtremeWindowPosition(bool latest)
    {
        (long Sequence, int RecordIndex)? found = null;
        var foundKey      = latest ? long.MinValue : long.MaxValue;
        var protectedTail = ProtectedTailStart();
        for (var index = 0; index < protectedTail; index++)
        {
            var top = Items[index];
            if (top is ProcessGroupItemViewModel group)
                foreach (var child in group.Items)
                    Consider(child);
            else
                Consider(top);
        }

        return found;

        void Consider(ConversationItemViewModel item)
        {
            if (item.Seq < 0 || !_windowMountedItems.Contains(item)) return;
            var key = ConversationItemViewModel.LogOrderKey(item.Seq, item.RecordIndex);
            if (latest ? key <= foundKey : key >= foundKey) return;
            foundKey = key;
            found    = (item.Seq, item.RecordIndex);
        }
    }

    /// <summary>
    ///     <para>
    ///         受保护的顶层项：可见键区间内的顶层项、活动 Run 的过程组、承载流式消息的过程组。
    ///     </para>
    ///     <para>Protected top-level items: entries within the visible key range, the active run's group, and the group holding the streaming message.</para>
    /// </summary>
    private bool IsProtectedFromEviction(ConversationItemViewModel item)
    {
        if (item is ProcessGroupItemViewModel group &&
            (group.RunId == _activeRunId || (_stream is not null && group.Items.Contains(_stream))))
            return true;
        // 实时条目只有在目录确认存在后才能释放，否则淘汰可能丢失尚未可靠落盘的内容。
        if (item is ProcessGroupItemViewModel candidate && _groupHistoryIds.TryGetValue(candidate, out var ids))
        {
            if (!FactsAreCataloged(ids)) return true;
        }
        else if (item is MessageItemViewModel message && !_windowMountedItems.Contains(message) &&
                 !FactsAreCataloged([message.Id])) return true;
        if (_viewport is not { FirstVisibleKey: { } first, LastVisibleKey: { } last }) return false;
        var key = TimelineKey(item);
        return key >= first && key <= last;
    }

    /// <summary>
    ///     <para>
    ///         受保护顶层项在时间线中的最早起点索引：活动 Run 组、流式消息所在组与待确认用户占位都算最新内容，
    ///         其后的条目不属于它们。没有任何受保护项时返回 <see cref="Items" /> 的数量（即整个时间线都可淘汰）。
    ///     </para>
    ///     <para>
    ///         The earliest top-level index of protected items: the active run's group, the group holding the streaming
    ///         message and either unconfirmed user placeholder all count as latest content, and nothing before their
    ///         first index is protected by this bound. Returns the item count when there is no such item (the whole
    ///         timeline is evictable).
    ///     </para>
    /// </summary>
    private int ProtectedTailStart()
    {
        var start = Items.Count;
        for (var index = Items.Count - 1; index >= 0; index--)
            if (IsProtectedLatest(Items[index]))
                start = index;

        return start;

        bool IsProtectedLatest(ConversationItemViewModel item)
        {
            if (item is MessageItemViewModel { IsPendingConfirmation: true }) return true;
            return item is ProcessGroupItemViewModel group &&
                   (group.RunId == _activeRunId || (_stream is not null && group.Items.Contains(_stream)));
        }
    }

    /// <summary>
    ///     <para>
    ///         淘汰一条顶层项：组连同子项一起移除，展开选择按 Run 记忆；历史条目从去重集合与工具索引移除，
    ///         使之后重新读取时能重建条目。
    ///     </para>
    ///     <para>
    ///         Evicts one top-level item: a group leaves with all children and its expansion is remembered per run;
    ///         history items leave the deduplication set and tool index so a later read can rebuild them.
    ///     </para>
    /// </summary>
    private void EvictTopLevel(ConversationItemViewModel item)
    {
        switch (item)
        {
            case ProcessGroupItemViewModel group:
                _expandedRuns[group.RunId] = group.IsExpanded;
                ReleaseProjectedDetails(group, suppressForGroupBudget: false);
                foreach (var child in group.Items) ForgetMountedItem(child);
                group.NoteMountedBody(-group.ResidentBodyBytes);
                group.Items.Clear();
                if (_groupHistoryIds.Remove(group, out var ids))
                    foreach (var id in ids) _historyIds.Remove(id);
                if (_processGroups.TryGetValue(group.RunId, out var mapped) && ReferenceEquals(mapped, group))
                    _processGroups.Remove(group.RunId);
                _mountedGroupSummaries.Remove(group.RunId);
                _committedGroupDirections.Remove(group.RunId);
                if (group.RunId != _activeRunId) ClearRunAnchorIfMatches(group.RunId);
                break;
            case MessageItemViewModel message:
                ForgetMountedItem(message);
                if (!IsRunning && message.RunId is { } messageRunId && messageRunId != _activeRunId)
                    ClearRunAnchorIfMatches(messageRunId);
                break;
        }

        Items.Remove(item);
        PruneKnownCatalogFactIds();
    }

    private void ForgetMountedItem(ConversationItemViewModel item)
    {
        if (_residentItemBytes.Remove(item, out var bytes)) _residentBodyBytes -= bytes;
        if (_detailResidency.Remove(item, out var detail))
        {
            item.PropertyChanged -= detail.Handler;
            if (detail.Projected && detail.Group?.TryGetTarget(out var owner) == true && Items.Contains(owner))
            {
                owner.NoteMountedBody(-detail.DetailBytes);
                if (item is MessageItemViewModel message)
                {
                    if (message.ProcessReasoningProjection is { } projection) owner.Items.Remove(projection);
                    message.DetachProcessReasoningProjection();
                }
            }
        }
        _windowMountedItems.Remove(item);
        switch (item)
        {
            case MessageItemViewModel { IsProcessReasoningProjection: true }:
                break;
            case MessageItemViewModel message:
                _historyIds.Remove(message.Id);
                break;
            case ToolActivityItemViewModel tool:
                _tools.Remove(tool.CallId);
                _runningTools.Remove(tool.CallId);
                _toolHistoryIds.Remove(tool);
                break;
        }
    }

    /// <summary>
    ///     <para>
    ///         目录版本变化时先按最新目录与已挂载的连续历史对账窗口覆盖，再刷新两端标记：已实时挂载且连续覆盖的
    ///         新正式历史会推进覆盖边界，避免误报 <see cref="HasLaterHistory" /> 并关闭追底；真实缺口仍保留在覆盖之外。
    ///     </para>
    ///     <para>
    ///         When the catalog version advances, reconciles contiguous mounted coverage before refreshing end flags:
    ///         already-mounted live formal history advances coverage without falsely raising
    ///         <see cref="HasLaterHistory" /> or disabling bottom-follow, while genuine gaps stay outside coverage.
    ///     </para>
    /// </summary>
    private bool SyncCatalogVersion(SessionHistoryCatalog catalog, bool preferEarlier)
    {
        if (catalog.CatalogVersion == _catalogVersion) return false;
        _catalogVersion = catalog.CatalogVersion;
        _earlierStalled = false;
        _laterStalled   = false;
        _stalledGroups.Clear();
        ReconcileCatalogCoverage(preferEarlier);
        RefreshAllGroupRanges();
        RefreshEndFlags();
        return true;
    }

    /// <summary>
    ///     <para>
    ///         按当前目录快照重算主时间线两端标记：排除已挂载过程组自身拥有的组内未挂载记录，
    ///         避免把组内缺口误报为主时间线缺口；组内缺口在组展开时并入公共两端属性。
    ///     </para>
    ///     <para>
    ///         Recomputes main-timeline end flags from the current catalog snapshot, excluding unmounted entries owned
    ///         by an already-mounted process group so in-group gaps are not misreported as main-timeline gaps; expanded
    ///         groups contribute their flags to the public end properties.
    ///     </para>
    /// </summary>
    private void RefreshEndFlags()
    {
        if (_catalog is not { } catalog || _windowFirst is not { } first || _windowLast is not { } last) return;
        var (hasEarlier, hasLater) =
            catalog.DescribeRange(first.Sequence, first.RecordIndex, last.Sequence, last.RecordIndex);
        if (hasEarlier || hasLater)
        {
            // 仅当已挂载的过程组达到驻留上限（或刚因预算裁剪）时，才把该组的未挂载条目视为组内缺口，
            // 避免未满组（如 200/400）提前停止主时间线补齐。
            var ownedRuns = _processGroups.Values
                                          .Where(group => group.HasUnmountedCatalogItems && IsGroupAtResidencyBudget(group))
                                          .Select(group => group.RunId)
                                          .ToHashSet(StringComparer.Ordinal);
            if (ownedRuns.Count > 0)
            {
                var entries = catalog.SnapshotEntries().Entries;
                if (hasEarlier)
                {
                    hasEarlier = !catalog.AreEarlierSegmentsOwnedBy(first.Sequence, first.RecordIndex, ownedRuns);
                    if (!hasEarlier)
                        foreach (var entry in entries)
                        {
                            if (ConversationItemViewModel.CompareLogPosition(
                                    entry.DisplaySequence, entry.DisplayRecordIndex, first.Sequence, first.RecordIndex) >= 0)
                                break;
                            if (ownedRuns.Contains(entry.RunId ?? entry.TurnId) &&
                                !entry.IsProjectedInput &&
                                entry.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                                continue;
                            hasEarlier = true;
                            break;
                        }
                }

                if (hasLater)
                {
                    hasLater = !catalog.AreLaterSegmentsOwnedBy(last.Sequence, last.RecordIndex, ownedRuns);
                    if (!hasLater)
                        for (var i = entries.Count - 1; i >= 0; i--)
                        {
                            var entry = entries[i];
                            if (ConversationItemViewModel.CompareLogPosition(
                                    entry.DisplaySequence, entry.DisplayRecordIndex, last.Sequence, last.RecordIndex) <= 0)
                                break;
                            if (ownedRuns.Contains(entry.RunId ?? entry.TurnId) &&
                                !entry.IsProjectedInput &&
                                entry.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                                continue;
                            hasLater = true;
                            break;
                        }
                }
            }
        }

        // DescribeRange 已基于完整逻辑范围（含可重定位较早分段）计算两端标记，
        // 当覆盖起点到达真实最早记录时不再被 HasRelocatableEarlier 误覆写为 true。
        _hasEarlierHistory = hasEarlier;
        _hasLaterHistory   = hasLater;
        NotifyWindowEnds();
    }

    /// <summary>
    ///     <para>顶层项的时间线排序键：过程组取组起点，其余条目取自身日志位置。</para>
    ///     <para>The timeline sort key of a top-level item: a group uses its start, any other item its own log position.</para>
    /// </summary>
    internal static long TimelineKey(ConversationItemViewModel item) =>
        item is ProcessGroupItemViewModel group
            ? group.StartKey
            : ConversationItemViewModel.LogOrderKey(item.Seq, item.RecordIndex);

    /// <summary>
    ///     <para>登记一条刚挂载的历史条目的常驻正文与去重身份。</para>
    ///     <para>Registers a freshly mounted history item's resident body and identity.</para>
    /// </summary>
    private long RegisterMountedItem(ConversationItemViewModel item, SessionHistoryItem history,
                                     ProcessGroupItemViewModel? group = null, bool projected = false)
    {
        var bytes = ResidentBytes(history);
        _residentItemBytes[item] = bytes;
        _residentBodyBytes += bytes;
        var version = ++_nextMountedDetailVersion;
        PropertyChangedEventHandler handler = (_, args) =>
        {
            var text = item switch
            {
                MessageItemViewModel when args.PropertyName == nameof(MessageItemViewModel.Reasoning) =>
                    ((MessageItemViewModel)item).Reasoning,
                ToolActivityItemViewModel when args.PropertyName == nameof(ToolActivityItemViewModel.ArgumentsText) =>
                    ((ToolActivityItemViewModel)item).ArgumentsText,
                _ => null
            };
            if (text is not null) UpdateMountedDetail(item, version, text);
        };
        var residency = new MountedDetailResidency(version, projected, handler);
        if (group is not null) residency.Group = new WeakReference<ProcessGroupItemViewModel>(group);
        _detailResidency[item] = residency;
        item.PropertyChanged += handler;
        if (item is MessageItemViewModel message)
        {
            message.ReasoningLoadCurrent = () => IsMountedDetailCurrent(item, version);
            message.ReasoningLoaded = text => UpdateMountedDetail(item, version, text);
        }
        if (item is ToolActivityItemViewModel tool)
        {
            tool.ArgumentsLoadCurrent = () => IsMountedDetailCurrent(item, version);
            tool.ArgumentsLoaded = text => UpdateMountedDetail(item, version, text);
        }
        // 只有窗口读取挂载的条目参与覆盖边界计算；实时路径挂载的条目位置可能在读取范围之外。
        // Only items mounted by window reads take part in covered-bound computation; live-mounted items may sit
        // outside the read range.
        if (_mountingWindow) _windowMountedItems.Add(item);
        return bytes;
    }

    private bool IsMountedDetailCurrent(ConversationItemViewModel item, int version) =>
        _detailResidency.TryGetValue(item, out var residency) && residency.Version == version &&
        _residentItemBytes.ContainsKey(item);

    private void UpdateMountedDetail(ConversationItemViewModel item, int version, string text)
    {
        if (!IsMountedDetailCurrent(item, version) || !_detailResidency.TryGetValue(item, out var residency) ||
            !_residentItemBytes.TryGetValue(item, out var currentBytes))
            return;

        var nextDetailBytes = Bytes(text);
        var delta = nextDetailBytes - residency.DetailBytes;
        if (delta == 0) return;
        residency.DetailBytes = nextDetailBytes;
        _residentItemBytes[item] = currentBytes + delta;
        _residentBodyBytes += delta;
        if (residency.Group?.TryGetTarget(out var owner) == true && Items.Contains(owner))
        {
            owner.NoteMountedBody(delta);
            TrimGroupToBudget(owner, evictLaterFirst: false, protectedKey: null);
        }
        TrimWindowToBudget(HistoryWindowDirection.Tail);
    }

    private void ReleaseProjectedDetails(ProcessGroupItemViewModel group, bool suppressForGroupBudget)
    {
        foreach (var (item, residency) in _detailResidency)
        {
            if (!residency.Projected || residency.Group?.TryGetTarget(out var owner) != true || !ReferenceEquals(owner, group))
                continue;
            group.NoteMountedBody(-residency.DetailBytes);
            residency.Group = null;
            residency.SuppressedForGroupBudget = suppressForGroupBudget;
            residency.SuppressedByGroup = null;
            if (item is MessageItemViewModel message) message.DetachProcessReasoningProjection();
        }
    }

    private void AttachProjectedDetails(ProcessGroupItemViewModel group)
    {
        foreach (var (item, residency) in _detailResidency.ToArray())
        {
            if (!residency.Projected || item is not MessageItemViewModel message || message.RunId != group.RunId ||
                !Items.Contains(group))
                continue;

            if (residency.SuppressedForGroupBudget)
            {
                if (residency.SuppressedByGroup?.TryGetTarget(out var suppressedGroup) == true &&
                    ReferenceEquals(suppressedGroup, group))
                    continue;

                residency.SuppressedForGroupBudget = false;
                residency.SuppressedByGroup = null;
            }

            if (residency.Group?.TryGetTarget(out var current) == true && ReferenceEquals(current, group)) continue;
            if (residency.Group?.TryGetTarget(out current) == true && Items.Contains(current))
                current.NoteMountedBody(-residency.DetailBytes);
            residency.Group = new WeakReference<ProcessGroupItemViewModel>(group);
            var projection = message.GetProcessReasoningProjection();
            if (projection is null) continue;
            if (!group.Items.Contains(projection))
            {
                group.Items.Add(projection);
                BeginGroupBatch(group);
                group.MarkItemsOutOfOrder();
            }
            group.NoteMountedBody(residency.DetailBytes);
        }
    }

    private void ReattachDetachedProjectedDetails()
    {
        foreach (var (item, residency) in _detailResidency.ToArray())
        {
            if (!residency.Projected || residency.Group is not null ||
                item is not MessageItemViewModel message || message.RunId is not { } runId || !Items.Contains(message))
                continue;

            var group = EnsureProcessGroup(runId, message.Seq, message.RecordIndex);
            AttachProjectedDetails(group);
        }
    }

    /// <summary>
    ///     <para>登记一条挂载进过程组的条目：正文同时计入会话窗口与该组的上限。</para>
    ///     <para>Registers an item mounted into a process group: its body counts towards both the session window and that group's caps.</para>
    /// </summary>
    private void MountGroupItem(ProcessGroupItemViewModel group, ConversationItemViewModel item,
                                SessionHistoryItem history)
    {
        group.ReleaseRow(item);
        group.NoteMountedBody(RegisterMountedItem(item, history, group));
    }

    private void RememberGroupFact(ProcessGroupItemViewModel group, string id)
    {
        if (!_groupHistoryIds.TryGetValue(group, out var ids))
            _groupHistoryIds[group] = ids = new HashSet<string>(StringComparer.Ordinal);
        ids.Add(id);
    }

    private void RememberToolFact(ToolActivityItemViewModel tool, string id)
    {
        if (!_toolHistoryIds.TryGetValue(tool, out var ids))
            _toolHistoryIds[tool] = ids = new HashSet<string>(StringComparer.Ordinal);
        ids.Add(id);
    }

    private void UpdateToolBytes(ProcessGroupItemViewModel group, ToolActivityItemViewModel tool,
                                 SessionHistoryItem history)
    {
        var previous = _residentItemBytes.GetValueOrDefault(tool);
        var retained = Bytes(tool.ArgumentsText) + Bytes(tool.ResultText) + Bytes(tool.ErrorReason);
        var current = Math.Max(previous, Math.Max(ResidentBytes(history), retained));
        _residentItemBytes[tool] = current;
        _residentBodyBytes += current - previous;
        group.NoteMountedBody(current - previous);
    }

    private void RememberKnownCatalogFact(SessionHistoryItem item)
    {
        if (_catalog is null) return;
        if (!ReferenceEquals(_factCatalog, _catalog))
        {
            _knownCatalogFactIds.Clear();
            _catalogFactIds = new HashSet<string>(StringComparer.Ordinal);
            _factCatalog    = _catalog;
            _factCatalogVersion = -1;
        }

        // 仅记录不在当前驻留目录快照中的已落盘 ID，避免与 _catalogFactIds 重复占用。
        if (!string.IsNullOrEmpty(item.Id) && !_catalogFactIds.Contains(item.Id))
            _knownCatalogFactIds.Add(item.Id);
    }

    private void PruneKnownCatalogFactIds()
    {
        if (_knownCatalogFactIds.Count == 0) return;
        // 只保留仍处于挂载去重集合中且不在当前驻留快照里的 ID，确保跳过、合并与淘汰后集合严格有界。
        _knownCatalogFactIds.RemoveWhere(id => _catalogFactIds.Contains(id) || !_historyIds.Contains(id));
    }

    private void RefreshCatalogFactIdsSnapshot(SessionHistoryCatalog catalog)
    {
        var snapshot = catalog.SnapshotEntries();
        if (ReferenceEquals(_factCatalog, catalog) && _factCatalogVersion == snapshot.Version) return;
        var nextIds = snapshot.Entries.Select(entry => entry.DisplayId).ToHashSet(StringComparer.Ordinal);
        if (!ReferenceEquals(_factCatalog, catalog))
        {
            _knownCatalogFactIds.Clear();
            _mountedGroupSummaries.Clear();
        }
        else if (_catalogFactIds.Count > 0)
        {
            // 若旧快照中的已落盘条目因目录滚动淘汰而滑入更早分段但仍挂载在屏，迁移至 _knownCatalogFactIds 以保持可淘汰性。
            foreach (var oldId in _catalogFactIds)
                if (!nextIds.Contains(oldId) && _historyIds.Contains(oldId))
                    _knownCatalogFactIds.Add(oldId);
        }

        _catalogFactIds     = nextIds;
        _factCatalog        = catalog;
        _factCatalogVersion = snapshot.Version;
        PruneKnownCatalogFactIds();
    }

    private bool FactsAreCataloged(IEnumerable<string> ids)
    {
        if (_catalog is not { } catalog) return false;
        RefreshCatalogFactIdsSnapshot(catalog);
        return ids.All(id => _catalogFactIds.Contains(id) || _knownCatalogFactIds.Contains(id));
    }

    // 只把相邻且仍有归属的目录事实算作覆盖，实时尾部与正在阅读的旧窗口之间可能存在空洞。
    private bool ReconcileCatalogCoverage(bool preferEarlier)
    {
        if (_catalog is not { } catalog) return false;
        var entries = catalog.SnapshotEntries().Entries;
        var ranges = new List<((long Sequence, int RecordIndex) First, (long Sequence, int RecordIndex) Last)>();
        (long Sequence, int RecordIndex)? start = null, end = null;
        var hasVisibleEntry = false;
        foreach (var entry in entries)
        {
            var position = (entry.DisplaySequence, entry.DisplayRecordIndex);
            if (_historyIds.Contains(entry.DisplayId) || _overflowPositions.Contains(position))
            {
                start ??= position;
                end = position;
                if (entry.Kind != SessionHistoryKind.ProjectInstructions || _overflowPositions.Contains(position))
                    hasVisibleEntry = true;
            }
            else if (start is { } first && end is { } last)
            {
                if (hasVisibleEntry) ranges.Add((first, last));
                start = end = null;
                hasVisibleEntry = false;
            }
        }
        if (start is { } tailFirst && end is { } tailLast && hasVisibleEntry) ranges.Add((tailFirst, tailLast));
        if (ranges.Count == 0) return false;

        if (_windowFirst is { } oldFirst && _windowLast is { } oldLast)
        {
            var overlapping = ranges.Where(range => !IsEarlier(range.Last, oldFirst) && !IsEarlier(oldLast, range.First))
                                    .ToList();
            if (overlapping.Count > 0)
            {
                ranges = overlapping;
            }
            else
            {
                // 以下两种情形允许迁移覆盖区间：
                // 1) 目录因未绑定输入对账重建而整体迁移坐标，旧覆盖区间在当前目录中已无任何条目；
                // 2) 页面本就位于真实尾部（!_hasLaterHistory）且处于尾部结算（!preferEarlier），
                //    小预算实时淘汰已移走旧区间内的全部挂载项，当前仅剩最新尾部在屏。
                var oldRangeStillInCatalog = entries.Any(entry =>
                    !IsEarlier((entry.DisplaySequence, entry.DisplayRecordIndex), oldFirst) &&
                    !IsEarlier(oldLast, (entry.DisplaySequence, entry.DisplayRecordIndex)));
                var tailWindowEvictedOldRange = !preferEarlier && !_hasLaterHistory;
                if (oldRangeStillInCatalog && !tailWindowEvictedOldRange) return false;
            }
        }
        var selected = preferEarlier ? ranges[0] : ranges[^1];
        _windowFirst = selected.First;
        _windowLast = selected.Last;
        return true;
    }

    private async Task SettleHistoryBudgetAsync()
    {
        try
        {
            var catalog = _catalog;
            if (catalog is null && Id is { } sessionId && StoreDirectory is { } directory)
            {
                var generation = _historyGeneration;
                var loaded = await OpenCatalogAsync(directory, sessionId);
                if (generation != _historyGeneration) return;
                catalog = _catalog ?? loaded;
                _catalog = catalog;
            }
            if (catalog is null) return;
            await catalog.EnsureFreshAsync(CancellationToken.None);
            if (!ReferenceEquals(_catalog, catalog)) return;
            if (catalog.IsContentCatalog)
            {
                var generation = _historyGeneration;
                var ids = _historyIds.ToArray();
                var committed = await catalog.FindCommittedContentIdsAsync(ids, CancellationToken.None);
                if (generation != _historyGeneration || !ReferenceEquals(_catalog, catalog)) return;
                EnsureCatalogFactIds();
                foreach (var id in committed)
                    if (_historyIds.Contains(id) && !_catalogFactIds.Contains(id)) _knownCatalogFactIds.Add(id);
            }
            _catalogVersion = catalog.CatalogVersion;
            if (ReconcileCatalogCoverage(preferEarlier: false) && _historyLoad is null)
                _historyLoaded = true;
            ConstrainCompletedGroups(Items.OfType<ProcessGroupItemViewModel>());
            if (catalog.HasRelocatableEarlier)
            {
                var mountedRuns = CollectMountedGroupRunIds(extraRunId: null);
                if (mountedRuns is not null)
                    await catalog.EnsureRunRangeSummariesAsync(mountedRuns, CancellationToken.None);
                if (!ReferenceEquals(_catalog, catalog)) return;
            }
            RefreshAllGroupRanges();
            TrimWindowToBudget(HistoryWindowDirection.Tail);
            RefreshEndFlags();
        }
        catch (Exception exception)
        {
            _historyReadFailed = true;
            _historyFailureNotice = exception.Message;
            RefreshHistoryNotice();
        }
    }

    private void ConstrainCompletedGroups(IEnumerable<ProcessGroupItemViewModel> groups) =>
        TrimCompletedGroupsToBudget(groups, evictLaterFirst: false);

    private void TrimCompletedGroupsToBudget(IEnumerable<ProcessGroupItemViewModel> groups, bool evictLaterFirst)
    {
        foreach (var group in groups)
            TrimGroupToBudget(group, evictLaterFirst, protectedKey: null);
    }

    /// <summary>
    ///     <para>
    ///         将已结束过程组收敛至驻留预算（默认 400 项／4 MiB）：目录支撑的组按读取方向淘汰远端，
    ///         释放已淘汰项的去重与工具索引使其可按需重读；未落盘、流式或受保护项不会被淘汰。
    ///     </para>
    ///     <para>
    ///         Trims a completed process group back within residency budgets (400 items / 4 MiB by default): for a
    ///         catalog-backed group, evicts the far end relative to the read direction and forgets evicted ids so they
    ///         reload on demand; unpersisted, streaming, and protected items are never evicted.
    ///     </para>
    /// </summary>
    private void TrimGroupToBudget(ProcessGroupItemViewModel group, bool evictLaterFirst, string? protectedKey)
    {
        if (group.RunId == _activeRunId) return;
        var hasCatalog = _catalog is not null;
        if (!hasCatalog)
        {
            if (!_groupHistoryIds.TryGetValue(group, out var unbackedIds) || !FactsAreCataloged(unbackedIds)) return;
        }
        else
        {
            // 确保目录事实集合已更新到最新快照，避免误淘汰尚未落盘的实时条目。
            EnsureCatalogFactIds();
        }

        if (group.Items.Count <= _budget.GroupItems && group.ResidentBodyBytes <= _budget.GroupBodyBytes)
        {
            if (hasCatalog)
            {
                group.ClearTruncatedItems();
                if (group.Items.Count < _budget.GroupItems && group.ResidentBodyBytes < _budget.GroupBodyBytes &&
                    !_budgetCappedGroups.Contains(group.RunId))
                    _budgetCappedGroups.Remove(group.RunId);
            }
            return;
        }

        var batched = false;
        try
        {
            // 淘汰任一端前必须先恢复日志顺序，防止刚前插但暂居末尾的条目被误当成更晚远端淘汰。
            if (group.Items.Count > 1 && group.NeedsLogOrderSort)
            {
                if (!batched)
                {
                    group.BeginBatch();
                    batched = true;
                }
                group.SortItemsInLogOrder();
            }

            if (hasCatalog) group.MeasureWindow(evictLaterFirst);
            while (group.Items.Count > 0 &&
                   (group.Items.Count > _budget.GroupItems || group.ResidentBodyBytes > _budget.GroupBodyBytes))
            {
                var candidateIndex = evictLaterFirst ? group.Items.Count - 1 : 0;
                var child          = group.Items[candidateIndex];
                if (hasCatalog && IsGroupChildProtected(child, protectedKey)) break;
                if (protectedKey is null && group.IsExpanded &&
                    _viewport?.VisibleRows?.Contains(ConversationItemViewModel.LogOrderKey(child.Seq, child.RecordIndex)) == true)
                    break;

                if (!batched)
                {
                    group.BeginBatch();
                    batched = true;
                }

                if (hasCatalog) group.ReserveRow(child, evictLaterFirst);
                EvictGroupChildAt(group, candidateIndex, markUnbackedTruncated: !hasCatalog);
            }
        }
        finally
        {
            if (batched)
            {
                group.CompleteBatch();
                if (hasCatalog) _budgetCappedGroups.Add(group.RunId);
            }
        }

        if (hasCatalog)
        {
            group.ClearTruncatedItems();
            PruneKnownCatalogFactIds();
            RefreshGroupRange(group);
        }
    }

    internal void EvictGroupChildAt(ProcessGroupItemViewModel group, int index, bool markUnbackedTruncated)
    {
        var child = group.Items[index];
        group.RememberExpansion(child);
        HistoryTrace.Item(TraceKind.Evict, child, owner: group);
        if (child is MessageItemViewModel { IsProcessReasoningProjection: true } projection)
        {
            if (projection.ReasoningSource is { } source && _detailResidency.TryGetValue(source, out var detail) &&
                detail.Group?.TryGetTarget(out var owner) == true && ReferenceEquals(owner, group))
            {
                group.NoteMountedBody(-detail.DetailBytes);
                detail.Group = null;
                detail.SuppressedForGroupBudget = true;
                detail.SuppressedByGroup = new WeakReference<ProcessGroupItemViewModel>(group);
                source.DetachProcessReasoningProjection();
            }
            group.Items.RemoveAt(index);
            return;
        }

        var childIds = new List<string>(2);
        if (child is MessageItemViewModel message)
        {
            childIds.Add(message.Id);
        }
        else if (child is ToolActivityItemViewModel tool && _toolHistoryIds.TryGetValue(tool, out var toolIds))
        {
            childIds.AddRange(toolIds);
        }

        if (markUnbackedTruncated)
            foreach (var id in childIds) group.NoteTruncatedItem(id);

        var bytes = _residentItemBytes.GetValueOrDefault(child);
        group.Items.RemoveAt(index);
        ForgetMountedItem(child);
        group.NoteMountedBody(-bytes);

        if (_groupHistoryIds.TryGetValue(group, out var groupIds))
        {
            foreach (var id in childIds) groupIds.Remove(id);
            if (groupIds.Count == 0) _groupHistoryIds.Remove(group);
        }

        // 无目录支撑时保留旧语义（阻止重读）；目录支撑时必须移除去重身份（含工具全部历史 ID）以便双向补读与重定位。
        foreach (var id in childIds)
        {
            if (markUnbackedTruncated) _historyIds.Add(id);
            else _historyIds.Remove(id);
        }
    }

    private bool IsGroupAtResidencyBudget(ProcessGroupItemViewModel group) =>
        group.Items.Count >= _budget.GroupItems ||
        group.ResidentBodyBytes >= _budget.GroupBodyBytes ||
        _budgetCappedGroups.Contains(group.RunId);

    private bool IsGroupChildProtected(ConversationItemViewModel child, string? protectedKey)
    {
        if (ReferenceEquals(child, _stream)) return true;
        if (child is ToolActivityItemViewModel { IsRunning: true }) return true;
        if (protectedKey is not null)
        {
            if (child is MessageItemViewModel pm && string.Equals(pm.Id, protectedKey, StringComparison.Ordinal))
                return true;
            if (child is ToolActivityItemViewModel pt &&
                (string.Equals(pt.CallId, protectedKey, StringComparison.Ordinal) ||
                 (_toolHistoryIds.TryGetValue(pt, out var ptIds) && ptIds.Contains(protectedKey))))
                return true;
        }

        // 实时未提交内容保护：任何尚未出现在当前目录快照且从未从磁盘目录读回的条目都不得被淘汰。
        if (child is MessageItemViewModel message)
            return !IsKnownCatalogFact(message.Id);
        if (child is ToolActivityItemViewModel tool)
            return !_toolHistoryIds.TryGetValue(tool, out var toolIds) || toolIds.Count == 0 ||
                   !toolIds.All(IsKnownCatalogFact);
        return true;
    }

    private bool IsKnownCatalogFact(string id) =>
        _catalogFactIds.Contains(id) || _knownCatalogFactIds.Contains(id);

    private void EnsureCatalogFactIds()
    {
        if (_catalog is not { } catalog) return;
        RefreshCatalogFactIdsSnapshot(catalog);
    }

    private void RefreshAllGroupRanges()
    {
        if (_catalog is null) return;
        foreach (var group in Items.OfType<ProcessGroupItemViewModel>())
            if (group.RunId != _activeRunId) RefreshGroupRange(group);
    }

    private void RefreshGroupRange(ProcessGroupItemViewModel group)
    {
        if (_catalog is not { } catalog) return;
        (long Sequence, int RecordIndex)? first = null;
        (long Sequence, int RecordIndex)? last  = null;
        var firstKey = long.MaxValue;
        var lastKey  = long.MinValue;
        foreach (var child in group.Items)
        {
            if (child.Seq < 0) continue;
            var lowKey = ConversationItemViewModel.LogOrderKey(child.Seq, child.RecordIndex);
            if (lowKey < firstKey)
            {
                firstKey = lowKey;
                first    = (child.Seq, child.RecordIndex);
            }

            var highSeq = child.Seq;
            var highIdx = child.RecordIndex;
            if (!catalog.IsContentCatalog && child is ToolActivityItemViewModel tool &&
                ConversationItemViewModel.CompareLogPosition(tool.SettledSequence, tool.SettledRecordIndex,
                                                             highSeq, highIdx) > 0)
            {
                highSeq = tool.SettledSequence;
                highIdx = tool.SettledRecordIndex;
            }

            var highKey = ConversationItemViewModel.LogOrderKey(highSeq, highIdx);
            if (highKey > lastKey)
            {
                lastKey = highKey;
                last    = (highSeq, highIdx);
            }
        }

        if (catalog.TryGetExactRunRange(group.RunId, first, last, out var exactRange))
        {
            _mountedGroupSummaries[group.RunId] = (catalog.CatalogVersion, exactRange.LogicalCount,
                                                   exactRange.First, exactRange.Last);
            group.SetCatalogRange(exactRange.LogicalCount, exactRange.HasEarlier, exactRange.HasLater, first, last);
            return;
        }

        // 未命中当前版本不可变摘要快照时保留已确认挂载摘要，避免同步回退 _entries 覆写旧段组计数与 HasLater。
        if (_mountedGroupSummaries.TryGetValue(group.RunId, out var retained))
        {
            bool hasEarlier;
            bool hasLater;
            if (first is null || last is null)
            {
                hasEarlier = retained.LogicalCount > 0;
                hasLater   = false;
            }
            else
            {
                hasEarlier = retained.First is { } rf && IsEarlier(rf, first.Value);
                hasLater   = retained.Last is { } rl && IsEarlier(last.Value, rl);
            }

            group.SetCatalogRange(retained.LogicalCount, hasEarlier, hasLater, first, last);
            if (retained.CatalogVersion != catalog.CatalogVersion)
                ScheduleMountedGroupSummaryRefresh(catalog);
            return;
        }

        var fallback = catalog.DescribeRunRange(group.RunId, first, last);
        group.SetCatalogRange(fallback.LogicalCount, fallback.HasEarlier, fallback.HasLater, first, last);
        if (catalog.HasRelocatableEarlier)
            ScheduleMountedGroupSummaryRefresh(catalog);
    }

    /// <summary>
    ///     <para>
    ///         判断过程组是否还能挂载一条历史记录：活动 Run 组与组内分页批次直接放行（由批末按驻留预算淘汰远端）；
    ///         目录支撑的主时间线前插批次在组已满时跳过并释放去重身份，保持可按需补读；无目录支撑时沿用截断计数。
    ///     </para>
    ///     <para>
    ///         Decides whether a process group can mount one history record: active runs and in-group paging batches
    ///         always accept (evicting the far end at batch end within residency budgets); catalog-backed main-timeline
    ///         prepends skip once full while forgetting the dedup id so entries stay reloadable; unbacked groups keep
    ///         the legacy truncation count.
    ///     </para>
    /// </summary>
    private bool GroupAcceptsHistoryItem(ProcessGroupItemViewModel group, SessionHistoryItem history,
                                         bool isPrepend = false)
    {
        if (group.RunId == _activeRunId) return true;
        if (_catalog is not null)
        {
            if (_mountingGroupWindow || !isPrepend) return true;
            // 仅跳过批开始前已满的组；未满组接收整批后再在批末按远端裁剪，避免正向遍历制造组内缺口。
            if (!_fullGroupsAtBatchStart.Contains(group.RunId)) return true;
            _historyIds.Remove(history.Id);
            _knownCatalogFactIds.Remove(history.Id);
            if (_groupHistoryIds.TryGetValue(group, out var groupIds)) groupIds.Remove(history.Id);
            return false;
        }

        var unbackedBytes = ResidentBytes(history);
        if (group.Items.Count < _budget.GroupItems && group.ResidentBodyBytes + unbackedBytes <= _budget.GroupBodyBytes)
            return true;
        group.NoteTruncatedItem(history.Id);
        return false;
    }

    /// <summary>
    ///     <para>估算一条历史记录在视图模型中保留的展示字符串 UTF-8 字节数。</para>
    ///     <para>Estimates the UTF-8 bytes of the display strings one history record keeps in view models.</para>
    /// </summary>
    private static long ResidentBytes(SessionHistoryItem item) =>
        Bytes(item.Text) + Bytes(item.Reasoning) + Bytes(item.ArgumentsJson) + Bytes(item.Summary) +
        Bytes(item.Stdout) + Bytes(item.Stderr) + Bytes(item.PreparationError) + Bytes(item.NotStartedReason) +
        Bytes(item.State) + Bytes(item.OutputWarning) + item.ImageMetadataBytes;

    private static long Bytes(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    /// <summary>
    ///     <para>
    ///         取消旧视口的预取请求、清空排队状态并前进选择代次；迟到结果按代次丢弃，无进展与失败标记随新
    ///         代次重置，窗口保留已挂载内容并在切回后重新评估。
    ///     </para>
    ///     <para>
    ///         Cancels the old viewport's prefetch requests, clears queued state, and advances the selection generation on
    ///         a session switch; late results are discarded by generation, and stall or failure flags reset with the new
    ///         generation, while the window keeps its mounted content and re-evaluates after switching back.
    ///     </para>
    /// </summary>
    internal void CancelViewportLoads()
    {
        _historyGeneration++;
        var cancellation = _viewportCancellation;
        var summaryCancellation = _mountedGroupSummaryCancellation;
        _viewportCancellation            = null;
        _mountedGroupSummaryCancellation = null;
        _mountedGroupSummaryRefresh      = null;
        _mountedGroupSummaryDirty        = false;
        _mountedGroupSummaryFailed       = false;
        _viewportPump         = null;
        _pumpDriver           = null;
        _viewport             = null;
        _prefetchDirection    = null;
        _earlierStalled       = false;
        _laterStalled         = false;
        _stalledGroups.Clear();
        _groupPrefetchDirections.Clear();
        _committedGroupDirections.Clear();
        _groupPageAwaitingViewport = false;
        _historyReadFailed    = false;
        // 在途读取持有同一实例并自行释放；此处只触发取消，不释放以避免与读取竞争。
        // The in-flight read owns the same instance and disposes it; only trigger cancellation here to avoid racing it.
        cancellation?.Cancel();
        summaryCancellation?.Cancel();
    }

    /// <summary>
    ///     <para>选中会话时退出跨会话驻留队列：选中会话不受未选中缓存上限约束。</para>
    ///     <para>Leaves the cross-session residency queue on selection: selected sessions are not bound by the unselected cache cap.</para>
    /// </summary>
    private void LeaveResidentHistory()
    {
        lock (ResidentHistoryGate) ResidentHistorySessions.Remove(this);
    }

    /// <summary>
    ///     <para>
    ///         取消选中时进入跨会话驻留队列末尾；超过上限时释放最久未选中会话的目录与全部非实时历史。
    ///     </para>
    ///     <para>
    ///         Enters the end of the cross-session residency queue on deselection; above the cap the least recently
    ///         deselected session releases its catalog and all non-live history.
    ///     </para>
    /// </summary>
    private void JoinResidentHistory()
    {
        SessionViewModel? released;
        lock (ResidentHistoryGate)
        {
            ResidentHistorySessions.Remove(this);
            ResidentHistorySessions.Add(this);
            released = null;
            while (ResidentHistorySessions.Count > MaxCachedHistorySessions)
            {
                var oldest = ResidentHistorySessions[0];
                ResidentHistorySessions.RemoveAt(0);
                released ??= oldest;
            }
        }

        released?.ReleaseHistoryCache();
    }

    /// <summary>
    ///     <para>
    ///         释放本会话的历史缓存：淘汰全部历史挂载条目（活动 Run 组、流式消息与其后内容保留），丢弃目录并
    ///         重置窗口状态；再次选中时按首屏路径重建。仍挂载的活动 Run 子项保持登记，不从去重集合移除。
    ///     </para>
    ///     <para>
    ///         Releases this session's history cache: evicts every history-mounted item (keeping the active run's group,
    ///         the streaming message, and anything after it), drops the catalog, and resets the window state; the next
    ///         selection rebuilds through the first-screen path. Still-mounted children of the active run stay registered
    ///         and are never removed from the deduplication set.
    ///     </para>
    /// </summary>
    private void ReleaseHistoryCache()
    {
        _catalog           = null;
        _factCatalog       = null;
        _catalogFactIds.Clear();
        _factCatalogVersion = -1;
        _historyLoaded     = false;
        _windowed          = false;
        _windowFirst       = null;
        _windowLast        = null;
        _catalogVersion    = 0;
        _hasEarlierHistory = false;
        _hasLaterHistory   = false;
        _overflowPositions.Clear();
        _stalledGroups.Clear();
        _groupPrefetchDirections.Clear();
        _committedGroupDirections.Clear();
        _budgetCappedGroups.Clear();
        _groupPageAwaitingViewport = false;
        _expandedRuns.Clear();
        // 仅在活动运行仍进行时保留其用户消息锚点，使后台运行中发生跨会话缓存回收后，
        // 新创建的未落盘过程组仍能稳定落位；空闲时立即释放。
        if (!IsRunning && _activeRunId is null)
        {
            _activeRunAnchor = null;
            ClearActiveRunTracking();
        }
        else if (_activeRunId is { } activeRunId &&
                 _activeRunAnchor is { } anchor &&
                 !string.Equals(anchor.RunId, activeRunId, StringComparison.Ordinal))
            _activeRunAnchor = null;
        _historyLimitNotice               = string.Empty;
        _historyFailureNotice             = string.Empty;
        _mountedGroupSummaryFailureNotice = string.Empty;
        // 清空共享加载任务：再次选中时按首屏路径重新建立元数据与目录。
        // Clears the shared load tasks: the next selection rebuilds metadata and the catalog through the first-screen path.
        _historyLoad  = null;
        _metadataLoad = null;
        var protectedTail = ProtectedTailStart();
        for (var index = protectedTail - 1; index >= 0; index--) EvictTopLevel(Items[index]);
        RefreshHistoryNotice();
        NotifyWindowEnds();
    }
}
