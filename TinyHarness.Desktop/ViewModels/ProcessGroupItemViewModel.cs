using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using TinyHarness.Desktop.Utils;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>承载一次运行的标题与过程；回答正文由时间线独立展示。</para>
///     <para>Holds one run's header and process; answer bodies remain separate timeline items.</para>
/// </summary>
/// <remarks>
///     <para>
///         折叠态只维护条目顺序、摘要与计数，并把分段标记为待刷新；首次展开或变化后再次展开时一次构建分段。
///         已展开组的尾部追加只更新末段，更早位置或状态变化才按受影响范围刷新。组起点按日志原始位置维护，
///         供时间线排序直接读取，无需扫描组内条目。
///     </para>
///     <para>
///         While collapsed the group only maintains item order, summary and counts and marks segments stale; the
///         first expansion, or re-expansion after changes, builds them once. Once expanded a tail append updates
///         the last segment only, while earlier positions or state changes refresh the affected range. The run start
///         tracks the original log position so timeline sorting reads it without scanning the group.
///     </para>
/// </remarks>
public sealed class ProcessGroupItemViewModel : ConversationItemViewModel
{
    private readonly Dictionary<MessageItemViewModel, (bool HasBody, bool HasReasoning, bool IsInterrupted)>
        _messageStates = [];

    private readonly HashSet<ConversationItemViewModel> _observedItems = [];
    private readonly HashSet<string> _expandedMessages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expandedTools = new(StringComparer.Ordinal);
    private readonly HashSet<(Type, long, string?)> _expandedSegments = [];

    // 只保存日志坐标和 DIP，不引用已淘汰的控件、正文或 ViewModel。
    private readonly Dictionary<long, double> _measuredRows = [];
    private readonly Dictionary<long, double> _earlierHeights = [];
    private readonly Dictionary<long, double> _laterHeights = [];
    private double _earlierHeight;
    private double _laterHeight;
    internal double EarlierSpacerHeight { get; private set; }
    internal double LaterSpacerHeight { get; private set; }
    internal event Action<bool>? MeasuringWindow;

    internal void MeasureWindow(bool evictLater)
    {
        _measuredRows.Clear();
        if (IsExpanded) MeasuringWindow?.Invoke(evictLater);
    }

    internal void MeasureRow(ConversationItemViewModel item, double height)
    {
        if (item.Seq < 0 || !double.IsFinite(height) || height <= 0) return;
        var key = LogOrderKey(item.Seq, item.RecordIndex);
        // 正文和思考投影共享日志坐标。
        _measuredRows[key] = _measuredRows.GetValueOrDefault(key) + height;
    }

    internal void ReserveRow(ConversationItemViewModel item, bool later)
    {
        var key = LogOrderKey(item.Seq, item.RecordIndex);
        if (!_measuredRows.Remove(key, out var height)) return;
        if (later)
        {
            if (_laterHeights.TryAdd(key, height)) _laterHeight += height;
        }
        else if (_earlierHeights.TryAdd(key, height)) _earlierHeight += height;
    }

    internal void ReleaseRow(ConversationItemViewModel item)
    {
        var key = LogOrderKey(item.Seq, item.RecordIndex);
        if (_earlierHeights.Remove(key, out var before)) _earlierHeight -= before;
        if (_laterHeights.Remove(key, out var after)) _laterHeight -= after;
    }

    private void PublishSpacers()
    {
        if (!HasEarlierItems) _earlierHeights.Clear();
        if (!HasLaterItems) _laterHeights.Clear();
        if (_earlierHeights.Count == 0) _earlierHeight = 0;
        if (_laterHeights.Count == 0) _laterHeight = 0;
        if (EarlierSpacerHeight != _earlierHeight)
        {
            EarlierSpacerHeight = Math.Max(0, _earlierHeight);
            OnPropertyChanged(nameof(EarlierSpacerHeight));
        }
        if (LaterSpacerHeight != _laterHeight)
        {
            LaterSpacerHeight = Math.Max(0, _laterHeight);
            OnPropertyChanged(nameof(LaterSpacerHeight));
        }
    }

    internal void RememberExpansion(ConversationItemViewModel item)
    {
        // 只保存展开选择，不保留被淘汰的正文、工具结果或控件。
        if (item is MessageItemViewModel { ProcessReasoningExpanded: true } message)
            _expandedMessages.Add(message.Id);
        if (item is ToolActivityItemViewModel { IsExpanded: true } tool)
            _expandedTools.Add(tool.CallId);
    }

    internal void RestoreExpansion(ConversationItemViewModel item)
    {
        if (item is MessageItemViewModel message && _expandedMessages.Remove(message.Id))
            message.RestoreProcessReasoningExpansion();
        if (item is ToolActivityItemViewModel tool && _expandedTools.Remove(tool.CallId))
            tool.IsExpanded = true;
    }

    private readonly List<((Type ItemType, long Seq, string? Id) Old,
        (Type ItemType, long Seq, string? Id) New)> _replacedIdentities = [];

    private readonly HashSet<ProcessSegmentItemViewModel> _batchedSegments = [];
    private          (long Sequence, int RecordIndex, int SubOrder, bool FromRun)? _displayAnchor;
    private int  _batchDepth;
    private bool _isExpanded;
    private bool _isRunning;
    private bool _itemsOutOfOrder;
    private bool _segmentsStale;
    private bool _userToggled;

    public ProcessGroupItemViewModel(long seq, string runId, string? modelLabel, bool isRunning) : base(seq)
    {
        RunId       = runId;
        ModelLabel  = modelLabel ?? string.Empty;
        _isRunning  = isRunning;
        _isExpanded = isRunning;
        ToggleCommand = new RelayCommand(() =>
        {
            _userToggled = true;
            IsExpanded   = !IsExpanded;
        });
        Items.CollectionChanged += OnItemsChanged;
    }

    public string                                          RunId            { get; }
    public string                                          ModelLabel       { get; }
    public bool                                            HasRunModelLabel => !string.IsNullOrWhiteSpace(ModelLabel);
    public ObservableCollection<ConversationItemViewModel> Items            { get; } = new ConversationCollection();

    /// <summary>
    ///     <para>按正文边界分段后的展示投影；相邻思考和工具条目合并为独立折叠段。</para>
    ///     <para>
    ///         Display projection segmented at body boundaries; adjacent reasoning and tool items share a collapsible
    ///         segment.
    ///     </para>
    /// </summary>
    public ObservableCollection<ConversationItemViewModel> SegmentedItems { get; } = new ConversationCollection();

    public RelayCommand ToggleCommand { get; }
    public bool         HasItems      => Items.Count > 0 || _logicalItemCount > 0;
    public bool         IsRunning     => _isRunning;
    public string       Summary       => IsRunning ? "执行过程 · 运行中" : $"执行过程 · {LogicalItemCount} 项";

    private readonly HashSet<string> _truncatedIds = new(StringComparer.Ordinal);
    private long                     _residentBodyBytes;
    private int                      _logicalItemCount;
    private bool                     _hasEarlierItems;
    private bool                     _hasLaterItems;
    private (long Sequence, int RecordIndex)? _mountedFirst;
    private (long Sequence, int RecordIndex)? _mountedLast;

    /// <summary>
    ///     <para>组内已知逻辑条目总数（由目录范围与当前已挂载条目共同决定，驻留淘汰不减少该计数）。</para>
    ///     <para>Total known logical items in this group (from catalog range and mounted items; residency eviction never lowers it).</para>
    /// </summary>
    public int LogicalItemCount => Math.Max(_logicalItemCount, Items.Count);

    /// <summary>
    ///     <para>当前已挂载窗口之前是否仍有可从目录自动补读的组内条目。</para>
    ///     <para>Whether readable group entries remain in the catalog before the currently mounted window.</para>
    /// </summary>
    public bool HasEarlierItems => _hasEarlierItems;

    /// <summary>
    ///     <para>当前已挂载窗口之后是否仍有可从目录自动补读的组内条目。</para>
    ///     <para>Whether readable group entries remain in the catalog after the currently mounted window.</para>
    /// </summary>
    public bool HasLaterItems => _hasLaterItems;

    /// <summary>
    ///     <para>组内是否存在可从目录按需补读的未挂载条目。</para>
    ///     <para>Whether this group has unmounted catalog entries readable on demand.</para>
    /// </summary>
    public bool HasUnmountedCatalogItems => _hasEarlierItems || _hasLaterItems;

    /// <summary>
    ///     <para>组内当前已挂载目录范围的首端坐标。</para>
    ///     <para>The leading display coordinate of the currently mounted catalog range inside this group.</para>
    /// </summary>
    internal (long Sequence, int RecordIndex)? MountedFirstPosition => _mountedFirst;

    /// <summary>
    ///     <para>组内当前已挂载目录范围的尾端坐标。</para>
    ///     <para>The trailing display coordinate of the currently mounted catalog range inside this group.</para>
    /// </summary>
    internal (long Sequence, int RecordIndex)? MountedLastPosition => _mountedLast;

    /// <summary>
    ///     <para>更新过程组的逻辑范围、已挂载边界与两端可补读标记；未改变时不发出冗余通知。</para>
    ///     <para>Updates the group's logical range, mounted bounds, and bidirectional backfill flags; notifies only on change.</para>
    /// </summary>
    internal void SetCatalogRange(int logicalCount, bool hasEarlier, bool hasLater,
                                  (long Sequence, int RecordIndex)? mountedFirst,
                                  (long Sequence, int RecordIndex)? mountedLast)
    {
        var previousLogical = LogicalItemCount;
        var previousHasItems = HasItems;
        var rangeChanged = _hasEarlierItems != hasEarlier || _hasLaterItems != hasLater;
        _logicalItemCount = logicalCount;
        _hasEarlierItems  = hasEarlier;
        _hasLaterItems    = hasLater;
        _mountedFirst     = mountedFirst;
        _mountedLast      = mountedLast;
        PublishSpacers();

        if (rangeChanged)
        {
            OnPropertyChanged(nameof(HasEarlierItems));
            OnPropertyChanged(nameof(HasLaterItems));
            OnPropertyChanged(nameof(HasUnmountedCatalogItems));
        }

        if (LogicalItemCount != previousLogical)
        {
            OnPropertyChanged(nameof(LogicalItemCount));
            OnPropertyChanged(nameof(Summary));
        }

        if (HasItems != previousHasItems) OnPropertyChanged(nameof(HasItems));
    }

    /// <summary>
    ///     <para>
    ///         因单组展示上限未挂载的历史条目数；组头据此标注可展示范围，不伪装完整结果。活动 Run 组不受上限约束。
    ///     </para>
    ///     <para>
    ///         The number of history items not mounted because of the per-group display cap; the header labels the
    ///         displayable range from it instead of pretending completeness. The active run's group is exempt.
    ///     </para>
    /// </summary>
    public int TruncatedItemCount => _truncatedIds.Count;

    /// <summary>
    ///     <para>单组截断标注；未截断时为空。</para>
    ///     <para>The per-group truncation label; empty when nothing was truncated.</para>
    /// </summary>
    public string TruncationNote => TruncatedItemCount > 0 ? $"另有 {TruncatedItemCount} 项未展示（单组展示上限）" : string.Empty;

    /// <summary>
    ///     <para>是否有因单组上限未展示的条目；组头标注据此显示。</para>
    ///     <para>Whether any item stayed unmounted by the per-group cap; the header label follows it.</para>
    /// </summary>
    public bool HasTruncatedItems => TruncatedItemCount > 0;

    /// <summary>
    ///     <para>组内已挂载条目的常驻正文 UTF-8 字节数，供单组正文上限核对。</para>
    ///     <para>The resident body UTF-8 bytes of the group's mounted items, for the per-group body cap.</para>
    /// </summary>
    internal long ResidentBodyBytes => _residentBodyBytes;

    /// <summary>
    ///     <para>登记一条刚挂载条目的正文字节数。</para>
    ///     <para>Registers the body bytes of a freshly mounted item.</para>
    /// </summary>
    internal void NoteMountedBody(long bytes) => _residentBodyBytes += bytes;

    /// <summary>
    ///     <para>
    ///         记录一条因单组上限未挂载的条目；同一稳定身份只计一次，重复读取同一范围不重复累加标注。
    ///     </para>
    ///     <para>
    ///         Records one item left unmounted by the per-group cap; each stable identity counts once so re-reading the
    ///         same range never inflates the label.
    ///     </para>
    /// </summary>
    internal void NoteTruncatedItem(string id)
    {
        if (!_truncatedIds.Add(id)) return;
        OnPropertyChanged(nameof(TruncatedItemCount));
        OnPropertyChanged(nameof(TruncationNote));
        OnPropertyChanged(nameof(HasTruncatedItems));
    }

    /// <summary>
    ///     <para>清除无法回读的截断计数（例如组已绑定目录并转为按需双向补读后）。</para>
    ///     <para>Clears the unrecoverable truncation count (for example once the group is catalog-backed and pageable on demand).</para>
    /// </summary>
    internal void ClearTruncatedItems()
    {
        if (_truncatedIds.Count == 0) return;
        _truncatedIds.Clear();
        OnPropertyChanged(nameof(TruncatedItemCount));
        OnPropertyChanged(nameof(TruncationNote));
        OnPropertyChanged(nameof(HasTruncatedItems));
    }

    /// <summary>
    ///     <para>
    ///         恢复用户此前对该 Run 的展开选择：窗口淘汰后重新挂载时沿用，且视为用户显式选择，运行结束不自动收起。
    ///     </para>
    ///     <para>
    ///         Restores the user's earlier expansion choice for this run: it applies when the window remounts the group, and
    ///         counts as an explicit choice so completion never collapses it automatically.
    ///     </para>
    /// </summary>
    internal void RestoreExpansion(bool expanded)
    {
        _userToggled = true;
        IsExpanded   = expanded;
    }

    /// <summary>
    ///     <para>分段是否尚未反映当前条目；折叠态与批内保持待刷新。</para>
    ///     <para>Whether segments still fail to reflect the current items; pending while collapsed and inside batches.</para>
    /// </summary>
    internal bool HasPendingSegments => _segmentsStale;

    /// <summary>
    ///     <para>已经执行的分段构建次数，供投影基准对照。</para>
    ///     <para>Number of segment builds performed, for projection benchmarks.</para>
    /// </summary>
    internal int SegmentBuildCount { get; private set; }

    /// <summary>
    ///     <para>维护分段时累计访问的条目数，用于排查批处理内部的二次增长。</para>
    ///     <para>Cumulative items visited while maintaining segments, used to detect quadratic growth inside a batch.</para>
    /// </summary>
    internal long SegmentTraversalCount { get; private set; }

    /// <summary>
    ///     <para>
    ///         组内条目是否可能已偏离日志原始位置；跨批插入较早条目后置真，由批次收尾统一重排。
    ///     </para>
    ///     <para>
    ///         Whether the items may have diverged from original log order; a cross-batch earlier insert sets it and
    ///         the batch tail reorders once.
    ///     </para>
    /// </summary>
    internal bool NeedsLogOrderSort => _itemsOutOfOrder;

    /// <summary>
    ///     <para>外部改动（如工具卡片换位）把组内条目移到更早位置时，登记为该批末需要重排。</para>
    ///     <para>
    ///         Marks the group as needing a batch-tail reorder when an external change moves an item to an earlier
    ///         position.
    ///     </para>
    /// </summary>
    internal void MarkItemsOutOfOrder() => _itemsOutOfOrder = true;

    /// <summary>
    ///     <para>
    ///         组起点的日志排序键：已有正式记录时按真实日志位置；尚未落盘的临时或已中断组沿用显示锚点，
    ///         保持在所属轮次的原始位置而不伪造持久化序号；未锚定占位落到键空间末尾。
    ///     </para>
    ///     <para>
    ///         The group start's log sort key: uses the true log position once recorded; an unpersisted live or
    ///         interrupted group follows its display anchor so it stays at its original turn position without faking
    ///         a persisted sequence; an unanchored placeholder lands at the end of the key space.
    ///     </para>
    /// </summary>
    internal long StartKey => Seq >= 0
        ? ConversationItemViewModel.LogOrderKey(Seq, RecordIndex)
        : _displayAnchor is { } anchor
            ? ConversationItemViewModel.LogOrderKey(anchor.Sequence, anchor.RecordIndex, anchor.SubOrder)
            : long.MaxValue;

    /// <summary>
    ///     <para>未落盘过程组是否已绑定显示锚点。</para>
    ///     <para>Whether an unpersisted process group already has a display anchor.</para>
    /// </summary>
    internal bool HasDisplayAnchor => _displayAnchor is not null;

    /// <summary>
    ///     <para>当前显示锚点是否直接来自同一 Run 的正式历史位置。</para>
    ///     <para>Whether the current display anchor came directly from a recorded history item of the same run.</para>
    /// </summary>
    internal bool HasRunAnchor => _displayAnchor is { FromRun: true };

    /// <summary>
    ///     <para>未落盘过程组当前的显示锚点坐标与子位；已绑定正式日志位置或未锚定时为 null。</para>
    ///     <para>Current display-anchor coordinates and sub-order for an unpersisted group; null once located or unanchored.</para>
    /// </summary>
    internal (long Sequence, int RecordIndex, int SubOrder)? DisplayAnchor =>
        Seq < 0 && _displayAnchor is { } anchor ? (anchor.Sequence, anchor.RecordIndex, anchor.SubOrder) : null;

    /// <summary>
    ///     <para>
    ///         为尚未落盘的过程组登记时间线显示锚点，不改写 <see cref="ConversationItemViewModel.Seq" />；
    ///         组一旦绑定正式日志位置即忽略显示锚点。
    ///     </para>
    ///     <para>
    ///         Registers a timeline display anchor for an unpersisted process group without modifying
    ///         <see cref="ConversationItemViewModel.Seq" />; once the group binds to a real log position the display
    ///         anchor is ignored.
    ///     </para>
    /// </summary>
    internal void SetDisplayAnchor(long sequence, int recordIndex, int subOrder, bool fromRun)
    {
        if (Seq >= 0) return;
        _displayAnchor = (sequence, recordIndex, Math.Max(1, subOrder), fromRun);
    }

    /// <summary>
    ///     <para>展开时返回自身，供视图按需实例化分段内容模板；折叠时为 null。</para>
    ///     <para>
    ///         Returns the item itself while expanded so the view instantiates the segment content template on
    ///         demand; null while collapsed.
    ///     </para>
    /// </summary>
    public ProcessGroupItemViewModel? ExpandedContent => IsExpanded ? this : null;

    internal Action<ProcessGroupItemViewModel>? ExpansionChanged { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        private set
        {
            if (_isExpanded == value) return;

            _isExpanded = value;
            // 先在展开时补齐分段，再通知绑定，避免视图看到尚未构建的集合。
            if (value && _segmentsStale) RefreshSegments();
            OnPropertyChanged(nameof(IsExpanded));
            OnPropertyChanged(nameof(ExpandedContent));
            ExpansionChanged?.Invoke(this);
        }
    }

    /// <summary>
    ///     <para>运行结束时默认收起；用户显式选择过的展开状态在后续更新中保持。</para>
    ///     <para>Collapses on completion by default, preserving expansion explicitly chosen by the user.</para>
    /// </summary>
    public void Complete()
    {
        if (!SetProperty(ref _isRunning, false, nameof(IsRunning))) return;
        if (!_userToggled) IsExpanded = false;
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>
    ///     <para>
    ///         标记该组承载的运行处于活动态：组头显示运行中，用户未手动收起时保持展开，让运行中的工具条目直接可见。
    ///     </para>
    ///     <para>
    ///         Marks the group's run as active: the header shows running and the group stays expanded unless the user
    ///         collapsed it, so running tool rows are visible directly.
    ///     </para>
    /// </summary>
    internal void MarkRunning()
    {
        if (!_isRunning)
        {
            _isRunning = true;
            OnPropertyChanged(nameof(IsRunning));
        }

        if (!_userToggled) IsExpanded = true;
        OnPropertyChanged(nameof(Summary));
    }

    /// <summary>
    ///     <para>把组起点对齐到更早的有效日志位置；未知占位（负序号）由首个真实记录替换。</para>
    ///     <para>
    ///         Aligns the run start to an earlier valid log position; an unknown placeholder (negative sequence) is
    ///         replaced by the first real record.
    ///     </para>
    /// </summary>
    internal void AlignStart(long sequence, int recordIndex)
    {
        if (sequence < 0) return;
        _displayAnchor = null;
        if (Seq < 0)
        {
            SetLogPosition(sequence, recordIndex);
            return;
        }

        MoveToEarliest(sequence, recordIndex);
    }

    /// <summary>
    ///     <para>
    ///         按日志原始位置稳定重排组内条目；只在确实出现逆序或跨批插入时执行，并交给调用方一次重建分段。
    ///     </para>
    ///     <para>
    ///         Stably reorders the group's items by original log position; runs only after a real out-of-order or
    ///         cross-batch insert, leaving the caller to rebuild segments once.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>是否实际改动了条目顺序。</para>
    ///     <para>Whether the item order actually changed.</para>
    /// </returns>
    internal bool SortItemsInLogOrder()
    {
        _itemsOutOfOrder = false;
        if (Items.Count < 2) return false;

        var ordered = Items.Select((item, position) => (Item: item, Key: SortKey(item), Position: position))
                           .OrderBy(entry => entry.Key).ThenBy(entry => entry.Position)
                           .Select(entry => entry.Item).ToList();
        if (ordered.SequenceEqual(Items)) return false;

        // 排序本身就是集合重排；随后调用方按需重建一次分段，避免中途重分段。
        ConversationProjection.Synchronize(Items, ordered);
        _itemsOutOfOrder = false;
        RefreshStart(ordered);
        _segmentsStale = true;
        return true;
    }

    /// <summary>
    ///     <para>合并一批条目期间挂起逐条计数、摘要通知与跨项分段重建。</para>
    ///     <para>
    ///         Suspends per-item count and summary notifications and cross-item segment rebuilds while a batch of
    ///         items is merged.
    ///     </para>
    /// </summary>
    internal void BeginBatch() => _batchDepth++;

    private void BeginSegmentBatch(ProcessSegmentItemViewModel segment)
    {
        if (_batchedSegments.Add(segment)) segment.BeginSummaryBatch();
    }

    /// <summary>
    ///     <para>结束一批合并：摘要与计数只通知一次，展开组待刷新的分段在此重建一次。</para>
    ///     <para>
    ///         Ends a batch: summary and counts notify once, and pending segments of an expanded group rebuild once
    ///         here.
    ///     </para>
    /// </summary>
    /// <summary>
    ///     <para>批次收尾的一次性整理：先重排乱序条目，再重建待刷新的分段并通知一次计数与摘要。</para>
    ///     <para>
    ///         The batch-tail pass: reorders out-of-order items first, then rebuilds pending segments and notifies
    ///         counts and summary once.
    ///     </para>
    /// </summary>
    internal void CompleteBatch()
    {
        if (--_batchDepth > 0) return;

        if (_segmentsStale && _isExpanded) RefreshSegments();
        foreach (var segment in _batchedSegments) segment.CompleteSummaryBatch();
        _batchedSegments.Clear();
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(LogicalItemCount));
        OnPropertyChanged(nameof(Summary));
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        TrackObservations(args);
        if (args.Action == NotifyCollectionChangedAction.Replace && args.OldItems is not null &&
            args.NewItems is not null)
            for (var index = 0; index < Math.Min(args.OldItems.Count, args.NewItems.Count); index++)
                if (args.OldItems[index] is ConversationItemViewModel oldItem &&
                    args.NewItems[index] is ConversationItemViewModel newItem)
                    _replacedIdentities.Add((SegmentIdentity(oldItem), SegmentIdentity(newItem)));
        if (IsOutOfOrderChange(args)) _itemsOutOfOrder = true;

        if (_batchDepth == 0)
        {
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(LogicalItemCount));
            OnPropertyChanged(nameof(Summary));
        }

        if (!_isExpanded)
        {
            _segmentsStale = true;
            return;
        }

        // 已展开组总是先尝试尾部增量；批内其他结构变化推迟到批末重建一次。
        if (TryAppendTail(args)) return;

        _segmentsStale = true;
        if (_batchDepth == 0) RefreshSegments(args);
    }

    /// <summary>
    ///     <para>
    ///         以常数次比较判断一次集合变化是否让组内条目偏离日志顺序。
    ///     </para>
    ///     <para>
    ///         Decides with constant comparisons whether a collection change leaves the items out of log order.
    ///     </para>
    /// </summary>
    private bool IsOutOfOrderChange(NotifyCollectionChangedEventArgs args)
    {
        if (Items.Count < 2) return false;
        if (args.Action == NotifyCollectionChangedAction.Reset) return true;

        // 尾部追加只在追加项日志位置早于其前驱时才破坏顺序（跨批逆序补入常见于此）。
        if (args.Action == NotifyCollectionChangedAction.Add && args.NewStartingIndex == Items.Count - 1)
        {
            var last     = Items[^1];
            var previous = Items[^2];
            return ConversationItemViewModel.CompareLogPosition(previous.Seq, previous.RecordIndex, last.Seq,
                                                                last.RecordIndex) > 0;
        }

        // 只比较变更位置前后的相邻项，避免每条记录都全量扫描。
        var start = args.NewStartingIndex >= 0 ? args.NewStartingIndex : 0;
        var end   = Math.Min(start + 1, Items.Count - 1);
        for (var index = Math.Max(1, start); index <= end; index++)
            if (ConversationItemViewModel.CompareLogPosition(Items[index - 1].Seq, Items[index - 1].RecordIndex,
                                                             Items[index].Seq, Items[index].RecordIndex) > 0)
                return true;
        return false;
    }

    private void RefreshStart(List<ConversationItemViewModel> ordered)
    {
        var first = ordered[0];
        AlignStart(first.Seq, first.RecordIndex);
    }

    private static long SortKey(ConversationItemViewModel item) =>
        ConversationItemViewModel.LogOrderKey(item.Seq, item.RecordIndex);

    private void TrackObservations(NotifyCollectionChangedEventArgs args)
    {
        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (var item in _observedItems) item.PropertyChanged -= OnItemPropertyChanged;
            _observedItems.Clear();
            _messageStates.Clear();
            foreach (var item in Items) ObserveItem(item);
            return;
        }

        if (args.OldItems is not null)
            foreach (var item in args.OldItems.OfType<ConversationItemViewModel>())
                StopObservingItem(item);

        if (args.NewItems is not null)
            foreach (var item in args.NewItems.OfType<ConversationItemViewModel>())
                ObserveItem(item);
    }

    private void ObserveItem(ConversationItemViewModel item)
    {
        if (!_observedItems.Add(item)) return;

        item.PropertyChanged += OnItemPropertyChanged;
        if (item is MessageItemViewModel message) _messageStates[message] = MessageState(message);
    }

    private void StopObservingItem(ConversationItemViewModel item)
    {
        if (Items.Contains(item) || !_observedItems.Remove(item)) return;

        item.PropertyChanged -= OnItemPropertyChanged;
        if (item is MessageItemViewModel message) _messageStates.Remove(message);
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        // 延迟加载证实为空白的思考投影立即移出过程组，避免留下永久空白行。
        if (sender is MessageItemViewModel { IsProcessReasoningProjection: true, HasReasoning: false, HasProcessBody: false } projection &&
            args.PropertyName == nameof(MessageItemViewModel.HasReasoning))
        {
            projection.ReasoningSource?.DetachProcessReasoningProjection();
            Items.Remove(projection);
            return;
        }

        if (sender is MessageItemViewModel message &&
            args.PropertyName is nameof(MessageItemViewModel.HasProcessBody) or
                                 nameof(MessageItemViewModel.HasReasoning)
                              or nameof(MessageItemViewModel.HasStatusHint))
        {
            var state = MessageState(message);
            if (_messageStates.GetValueOrDefault(message) == state) return;

            _messageStates[message] = state;
            if (!_isExpanded || _batchDepth > 0)
            {
                _segmentsStale = true;
                return;
            }

            if (!TryRefreshMessageState(message)) RefreshSegments();
            return;
        }

        if (sender is ToolActivityItemViewModel tool &&
            args.PropertyName is nameof(ToolActivityItemViewModel.Name) or
                                 nameof(ToolActivityItemViewModel.InterruptedBeforeStart) or
                                 nameof(ToolActivityItemViewModel.IsRunning))
        {
            // 折叠期间不维护分段，标脏待下次展开时刷新；展开态不改变分段边界，直接原地更新所属分段。
            if (!_isExpanded)
            {
                _segmentsStale = true;
                return;
            }

            if (_segmentsStale) return;
            foreach (var segment in SegmentedItems.OfType<ProcessSegmentItemViewModel>())
                if (segment.Items.Contains(tool))
                {
                    if (args.PropertyName != nameof(ToolActivityItemViewModel.IsRunning))
                        segment.RefreshSummary();
                    else
                        segment.RefreshRunningState();
                    return;
                }
        }
    }

    /// <summary>
    ///     <para>尾部追加单个条目时只更新末段，不重扫整组。</para>
    ///     <para>Appends a single tail item by updating the last segment only, without rescanning the group.</para>
    /// </summary>
    private bool TryAppendTail(NotifyCollectionChangedEventArgs args)
    {
        if (_segmentsStale || _itemsOutOfOrder || args.Action != NotifyCollectionChangedAction.Add ||
            args.NewItems is not { Count: 1 } added || added[0] is not ConversationItemViewModel item ||
            args.NewStartingIndex != Items.Count - 1)
            return false;

        SegmentTraversalCount++;
        if (item is MessageItemViewModel { HasProcessBody: true } message)
        {
            if (message.GetProcessReasoningProjection() is { } reasoning) AppendToTailSegment(reasoning);
            SegmentedItems.Add(message);
            return true;
        }

        AppendToTailSegment(item);
        return true;
    }

    private void AppendToTailSegment(ConversationItemViewModel item)
    {
        if (SegmentedItems.Count > 0 && SegmentedItems[^1] is ProcessSegmentItemViewModel tail)
        {
            if (_batchDepth > 0) BeginSegmentBatch(tail);
            tail.AppendItem(item);
            return;
        }

        var segment = new ProcessSegmentItemViewModel([item]);
        if (_batchDepth > 0) BeginSegmentBatch(segment);
        SegmentedItems.Add(segment);
    }

    /// <summary>
    ///     <para>按受影响范围刷新分段：末项状态变化就地刷新，其余位置的结构变化重建分段。</para>
    ///     <para>
    ///         Refreshes segments within the affected range: a last-item state change refreshes in place, while a
    ///         structural change elsewhere rebuilds the segmentation.
    ///     </para>
    /// </summary>
    private bool TryRefreshMessageState(MessageItemViewModel message)
    {
        if (_segmentsStale) return false;

        if (TryRefreshTailMessage(message)) return true;

        foreach (var segment in SegmentedItems.OfType<ProcessSegmentItemViewModel>())
        {
            if (!segment.Items.Contains(message)) continue;

            if (message.HasProcessBody)
            {
                // 正文边界会改变分段结构，必须重建。
                RefreshSegments();
                return true;
            }

            SegmentTraversalCount++;
            segment.RefreshSummary();
            return true;
        }

        return SegmentedItems.Contains(message);
    }

    /// <summary>
    ///     <para>末项在过程条目与正文边界之间变化时，只调整末段并追加正文条目。</para>
    ///     <para>
    ///         When the last item turns into a body boundary or changes within the last segment, only the last
    ///         segment is adjusted and the body entry appended.
    ///     </para>
    /// </summary>
    private bool TryRefreshTailMessage(MessageItemViewModel message)
    {
        if (SegmentedItems.Count == 0 || Items.Count == 0 || !ReferenceEquals(Items[^1], message)) return false;

        SegmentTraversalCount++;
        if (ReferenceEquals(SegmentedItems[^1], message)) return true;
        if (SegmentedItems[^1] is not ProcessSegmentItemViewModel tail || !tail.Items.Contains(message)) return false;

        if (!message.HasProcessBody)
        {
            tail.RefreshSummary();
            return true;
        }

        var remaining = new List<ConversationItemViewModel>(tail.Items.Count);
        foreach (var item in tail.Items)
            if (!ReferenceEquals(item, message))
                remaining.Add(item);

        if (message.GetProcessReasoningProjection() is { } reasoning) remaining.Add(reasoning);
        if (remaining.Count == 0) SegmentedItems.RemoveAt(SegmentedItems.Count - 1);
        else tail.UpdateItems(remaining);

        SegmentedItems.Add(message);
        return true;
    }

    /// <summary>
    ///     <para>按正文边界更新分段，复用已有分段并保留拆分、合并及替换前的展开选择。</para>
    ///     <para>
    ///         Updates body-delimited segments, reusing segments and retaining expansion across splits, merges and
    ///         replacements.
    ///     </para>
    /// </summary>
    private void RefreshSegments(NotifyCollectionChangedEventArgs? change = null)
    {
        SegmentBuildCount++;
        SegmentTraversalCount += Items.Count;
        var previous = new Dictionary<(Type ItemType, long Seq, string? Id),
            (ProcessSegmentItemViewModel Segment, bool Expanded, bool UserToggled, bool AutoExpanded)>();
        foreach (var segment in SegmentedItems.OfType<ProcessSegmentItemViewModel>())
        foreach (var item in segment.Items)
        {
            var identity = SegmentIdentity(item);
            previous[identity] = (segment, segment.IsExpanded, segment.UserToggled, segment.AutoExpandedForRunning);
            if (segment.UserToggled && segment.IsExpanded) _expandedSegments.Add(identity);
        }

        if (change is
            {
                Action  : NotifyCollectionChangedAction.Replace, OldItems: { } oldItems,
                NewItems: { } newItems
            })
            for (var index = 0; index < oldItems.Count; index++)
                if (oldItems[index] is ConversationItemViewModel oldItem &&
                    newItems[index] is ConversationItemViewModel newItem &&
                    previous.TryGetValue(SegmentIdentity(oldItem), out var state))
                    previous[SegmentIdentity(newItem)] = state;

        // 批内替换的条目未携带集合通知，用登记的身份映射补回分段复用。
        foreach (var (oldIdentity, newIdentity) in _replacedIdentities)
            if (previous.TryGetValue(oldIdentity, out var state))
                previous[newIdentity] = state;
        _replacedIdentities.Clear();

        var                              desired  = new List<ConversationItemViewModel>();
        var                              reused   = new HashSet<ProcessSegmentItemViewModel>();
        List<ConversationItemViewModel>? adjacent = null;
        foreach (var item in Items)
        {
            if (item is MessageItemViewModel { HasProcessBody: true } message)
            {
                if (message.GetProcessReasoningProjection() is { } reasoning)
                    (adjacent ??= []).Add(reasoning);

                AppendSegment(adjacent);
                adjacent = null;
                desired.Add(message);
                continue;
            }

            (adjacent ??= []).Add(item);
        }

        AppendSegment(adjacent);
        ConversationProjection.SynchronizeWindow(SegmentedItems, desired);
        _segmentsStale = false;

        void AppendSegment(List<ConversationItemViewModel>? items)
        {
            if (items is null || items.Count == 0) return;

            ProcessSegmentItemViewModel? segment     = null;
            var                          expanded     = false;
            var                          userToggled  = false;
            var                          autoExpanded = false;
            foreach (var item in items)
            {
                var identity = SegmentIdentity(item);
                if (_expandedSegments.Remove(identity)) userToggled = expanded = true;
                if (!previous.TryGetValue(identity, out var state)) continue;

                expanded     |= state.Expanded;
                userToggled  |= state.UserToggled;
                autoExpanded |= state.AutoExpanded;
                if (segment is null && reused.Add(state.Segment)) segment = state.Segment;
            }

            if (segment is null) segment = new ProcessSegmentItemViewModel(items);
            else segment.UpdateItems(items);
            // 运行中工具的可见性不依赖替换前的收起选择；用户的显式切换始终优先。
            // Running tools stay visible regardless of the earlier collapsed choice; an explicit user toggle always wins.
            segment.RestoreExpansion(expanded, userToggled, autoExpanded);
            desired.Add(segment);
        }
    }

    private static (Type ItemType, long Seq, string? Id) SegmentIdentity(ConversationItemViewModel item) =>
        (item.GetType(), item.Seq, item switch
        {
            MessageItemViewModel message   => message.Id,
            ToolActivityItemViewModel tool => tool.CallId,
            _                              => null
        });

    private static (bool HasBody, bool HasReasoning, bool IsInterrupted) MessageState(
        MessageItemViewModel message) =>
        (message.HasProcessBody, message.HasReasoning, message.IsInterrupted);
}
