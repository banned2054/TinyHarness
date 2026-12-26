using System.Collections.ObjectModel;
using Avalonia.Media;
using TinyHarness.Desktop.Utils;

namespace TinyHarness.Desktop.ViewModels;

/// <summary>
///     <para>把正文消息之间连续的思考和工具活动作为一个可折叠过程段展示。</para>
///     <para>Groups consecutive reasoning and tool activity between body messages into a collapsible segment.</para>
/// </summary>
/// <remarks>
///     <para>
///         摘要与首图标由增量状态维护：追加条目只更新计数与有序去重标题，批量替换时一次重算，不再逐次遍历整段。
///     </para>
///     <para>
///         The summary and leading icon are maintained incrementally: appending updates counters and ordered deduped
///         tool titles only, while a batch replacement recomputes once instead of scanning the segment each time.
///     </para>
/// </remarks>
public sealed class ProcessSegmentItemViewModel : ConversationItemViewModel
{
    private readonly List<string> _toolTitles = [];
    private readonly HashSet<string> _toolTitleSet = new(StringComparer.Ordinal);
    private bool _isExpanded;
    private bool _isGrouped;
    private bool _hasInterrupted;
    private bool _hasReasoning;
    private bool _hasRunningTool;
    private bool _receivingArguments;
    private bool _autoExpandedForRunning;
    private bool _userToggled;
    private string _summaryText = string.Empty;
    private ConversationItemViewModel? _singleItem;
    private ToolActivityItemViewModel? _firstTool;

    // 摘要状态签名：标题集合或状态位变化才递增，用于跳过内容未变的重复拼接。
    private int  _summaryRevision;
    private int  _publishedSummaryRevision = -1;
    private int _summaryBatchDepth;

    /// <summary>
    ///     <para>根据时间线顺序创建过程段，并默认收起；段内已有运行中工具时自动展开，让“运行中…”无需点击即可见。</para>
    ///     <para>Creates a process segment in timeline order and collapses it by default; a segment already holding a running tool expands so the running row is visible without a click.</para>
    /// </summary>
    public ProcessSegmentItemViewModel(IReadOnlyList<ConversationItemViewModel> items) : base(
        items.Count > 0 ? items[0].Seq : -1)
    {
        Items       = new ConversationCollection(items);
        _singleItem = Items.Count == 1 ? Items[0] : null;
        _isGrouped  = Items.Count > 1;
        ToggleCommand = new RelayCommand(() =>
        {
            _userToggled            = true;
            _autoExpandedForRunning = false;
            IsExpanded              = !IsExpanded;
        });
        RefreshSummary();
    }

    /// <summary>
    ///     <para>段内原始条目，按时间线顺序排列。</para>
    ///     <para>Contains the original segment items in timeline order.</para>
    /// </summary>
    public ObservableCollection<ConversationItemViewModel> Items { get; }

    /// <summary>
    ///     <para>段内是否仍有运行中的工具；折叠态段头据此体现运行态。</para>
    ///     <para>Whether the segment still holds a running tool; a collapsed header reflects the running state from it.</para>
    /// </summary>
    public bool HasRunningTool => _hasRunningTool;

    /// <summary>
    ///     <para>用户是否手动切换过本段的展开状态；此后运行态不再自动展开或收起。</para>
    ///     <para>Whether the user toggled this segment's expansion; running state never expands or collapses it automatically afterwards.</para>
    /// </summary>
    internal bool UserToggled => _userToggled;

    /// <summary>
    ///     <para>此前是否因运行中工具自动展开；分段重建时据此在工具结束后按既有规则收起。</para>
    ///     <para>Whether this segment was auto-expanded for a running tool; a rebuild collapses it again once the tool finished.</para>
    /// </summary>
    internal bool AutoExpandedForRunning => _autoExpandedForRunning;

    /// <summary>
    ///     <para>
    ///         按段内工具的运行态刷新展开：出现运行中工具且用户未手动切换时自动展开；此前因运行中自动展开、
    ///         工具已结束且用户未手动切换时按既有规则收起。
    ///     </para>
    ///     <para>
    ///         Refreshes expansion from the tools' running state: a running tool expands the segment unless the user
    ///         toggled it; an earlier auto-expansion collapses again once the tool finished and the user never toggled.
    ///     </para>
    /// </summary>
    internal void RefreshRunningState()
    {
        var running = false;
        var receiving = false;
        foreach (var item in Items)
        {
            if (item is not ToolActivityItemViewModel tool) continue;
            receiving |= tool.IsReceivingArguments;
            if (!tool.IsRunning) continue;
            running = true;
            break;
        }

        receiving &= !running;
        running |= receiving;
        if (running == _hasRunningTool && receiving == _receivingArguments) return;
        _receivingArguments = receiving;
        _hasRunningTool = running;
        _summaryRevision++;
        OnPropertyChanged(nameof(HasRunningTool));
        // 段头摘要同步体现运行态，折叠时也能看出仍在执行。
        // The header summary reflects the running state at once, so a collapsed row still shows execution.
        PublishSummary();
        if (_userToggled) return;
        if (running)
        {
            _autoExpandedForRunning = true;
            IsExpanded              = true;
        }
        else if (_autoExpandedForRunning)
        {
            _autoExpandedForRunning = false;
            IsExpanded              = false;
        }
    }

    /// <summary>
    ///     <para>
    ///         分段重建后沿用替换前的展开选择：运行中工具仍自动展开，此前因运行中自动展开而工具已结束的段收起，
    ///         其余按用户或既有状态恢复。
    ///     </para>
    ///     <para>
    ///         Restores the expansion choice from before a segment rebuild: running tools still expand, a segment that
    ///         was auto-expanded for a now-finished tool collapses, and everything else follows the user or prior state.
    ///     </para>
    /// </summary>
    internal void RestoreExpansion(bool expanded, bool userToggled, bool autoExpanded)
    {
        _userToggled            = userToggled;
        _autoExpandedForRunning = autoExpanded;
        if (!_userToggled && _hasRunningTool)
        {
            _autoExpandedForRunning = true;
            IsExpanded              = true;
            return;
        }

        if (!_userToggled && _autoExpandedForRunning && !_hasRunningTool)
        {
            _autoExpandedForRunning = false;
            IsExpanded              = false;
            return;
        }

        IsExpanded = expanded;
    }

    /// <summary>
    ///     <para>段内条目的展开状态。</para>
    ///     <para>Whether the segment items are expanded.</para>
    /// </summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (!SetProperty(ref _isExpanded, value)) return;
            HistoryTrace.Item(TraceKind.Segment, this, value);
            if (_isGrouped) OnPropertyChanged(nameof(ExpandedContent));
        }
    }

    /// <summary>
    ///     <para>段内是否仅含一条过程项；此时视图省去外层折叠头并直接展示该条目。</para>
    ///     <para>Whether the segment holds only one process item, rendered directly without an outer disclosure header.</para>
    /// </summary>
    public bool IsSingleItem => _singleItem is not null;

    /// <summary>
    ///     <para>仅含一条过程项时返回该条目，供视图直接渲染；多条或空段返回 null。</para>
    ///     <para>Returns the sole process item for direct rendering when count is one; null otherwise.</para>
    /// </summary>
    public ConversationItemViewModel? SingleItem => _singleItem;

    /// <summary>
    ///     <para>段内是否包含两条及以上过程项，需要合并为可折叠过程段。</para>
    ///     <para>Whether the segment holds two or more items and should render as a collapsible group.</para>
    /// </summary>
    public bool HasMultipleItems => _isGrouped;

    /// <summary>
    ///     <para>包含两条及以上过程项时返回自身，供视图挂载外层折叠头；单条或空段返回 null。</para>
    ///     <para>Returns the segment itself when two or more items are grouped so the view mounts the header; null otherwise.</para>
    /// </summary>
    public ProcessSegmentItemViewModel? GroupedContent => _isGrouped ? this : null;

    /// <summary>
    ///     <para>多条过程段处于展开态时返回自身，供视图按需实例化段内条目模板；折叠或单条直出时为 null。</para>
    ///     <para>
    ///         Returns the segment itself while a multi-item segment is expanded so the view instantiates the item
    ///         list template on demand; null when collapsed or rendered as a single item.
    ///     </para>
    /// </summary>
    public ProcessSegmentItemViewModel? ExpandedContent => _isGrouped && _isExpanded ? this : null;

    /// <summary>
    ///     <para>切换过程段的展开状态。</para>
    ///     <para>Toggles the segment's expanded state.</para>
    /// </summary>
    public RelayCommand ToggleCommand { get; }

    /// <summary>
    ///     <para>收起行简要概括思考、去重后的工具类型与中断状态。</para>
    ///     <para>Briefly summarizes reasoning, deduplicated tool types, and interruption state on the collapsed row.</para>
    /// </summary>
    public string SummaryText
    {
        get => _summaryText;
        private set => SetProperty(ref _summaryText, value);
    }

    /// <summary>
    ///     <para>
    ///         段内摘要与首图标维护时累计访问的条目数，用于排查批处理内部的二次增长。
    ///     </para>
    ///     <para>
    ///         Cumulative items visited while maintaining the summary and leading icon, used to detect quadratic
    ///         growth inside a batch.
    ///     </para>
    /// </summary>
    internal long SummaryTraversalCount { get; private set; }

    /// <summary>
    ///     <para>优先使用段内首个工具的图标，没有工具时显示思考图标。</para>
    ///     <para>Uses the first tool icon when present, otherwise shows the reasoning icon.</para>
    /// </summary>
    public StreamGeometry LeadingIconStroke =>
        _firstTool?.IconStroke ?? ToolCallText.ThinkingIconStroke;

    /// <summary>
    ///     <para>段内首个工具或思考图标的填充路径；纯描边图标时为空。</para>
    ///     <para>Fill path for the first tool or reasoning icon; null for outline-only icons.</para>
    /// </summary>
    public StreamGeometry? LeadingIconFill =>
        _firstTool is not null ? _firstTool.IconFill
            : _hasReasoning
                ? ToolCallText.ThinkingIconFill
                : null;

    /// <summary>
    ///     <para>
    ///         增量更新段内条目，保留展开选择和未变化条目的控件。
    ///     </para>
    ///     <para>
    ///         Updates segment items incrementally, retaining expansion and controls for unchanged items.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         集合同步与摘要重算都是整段遍历，统一计入 <see cref="SummaryTraversalCount" />。
    ///     </para>
    ///     <para>
    ///         Both the collection sync and the summary recomputation walk the whole segment, so both are counted in
    ///         <see cref="SummaryTraversalCount" />.
    ///     </para>
    /// </remarks>
    internal void UpdateItems(IReadOnlyList<ConversationItemViewModel> items)
    {
        SummaryTraversalCount += ConversationProjection.SynchronizeWindow(Items, items);
        RefreshSummary();
        RefreshPresentation();
    }

    /// <summary>
    ///     <para>
    ///         在段尾追加一条过程项并增量更新摘要，不替换分段实例，也不重扫整段。
    ///     </para>
    ///     <para>
    ///         Appends one process item at the segment tail and updates the summary incrementally without replacing
    ///         the segment or rescanning its items.
    ///     </para>
    /// </summary>
    internal void AppendItem(ConversationItemViewModel item)
    {
        Items.Add(item);
        SummaryTraversalCount++;
        Accumulate(item);
        RefreshRunningState();
        PublishSummary();
        RefreshPresentation();
    }

    /// <summary>
    ///     <para>
    ///         进入批处理：期间累积的摘要变化推迟到 <see cref="CompleteSummaryBatch" /> 统一发布一次。
    ///     </para>
    ///     <para>
    ///         Enters batch mode: accumulated summary changes are deferred and published once by
    ///         <see cref="CompleteSummaryBatch" />.
    ///     </para>
    /// </summary>
    internal void BeginSummaryBatch() => _summaryBatchDepth++;

    /// <summary>
    ///     <para>结束批处理并发布一次摘要；未变化时跳过拼接。</para>
    ///     <para>Ends batch mode and publishes the summary once, skipping the join when nothing changed.</para>
    /// </summary>
    internal void CompleteSummaryBatch()
    {
        if (--_summaryBatchDepth > 0) return;

        PublishSummary();
    }

    /// <summary>
    ///     <para>
    ///         重算段内摘要与首图标：先按当前条目重建增量状态，再发布一次摘要，避免逐项扫描。
    ///     </para>
    ///     <para>
    ///         Recomputes the summary and leading icon: rebuilds the incremental state from the current items and
    ///         publishes it once instead of scanning per item.
    ///     </para>
    /// </summary>
    internal void RefreshSummary()
    {
        _toolTitles.Clear();
        _toolTitleSet.Clear();
        _firstTool       = null;
        _hasReasoning    = false;
        _hasInterrupted  = false;
        _summaryRevision = 0;
        // 重算后整体状态可能以不同顺序给出同样数量的变化，故强制发布一次。
        _publishedSummaryRevision = -1;
        SummaryTraversalCount    += Items.Count;
        foreach (var item in Items) Accumulate(item);
        RefreshRunningState();
        PublishSummary();
    }

    private void Accumulate(ConversationItemViewModel item)
    {
        switch (item)
        {
            case ToolActivityItemViewModel tool:
                if (tool.InterruptedBeforeStart && !_hasInterrupted)
                {
                    _hasInterrupted = true;
                    _summaryRevision++;
                }

                if (_firstTool is null)
                {
                    _firstTool = tool;
                    _summaryRevision++;
                }

                if (_toolTitleSet.Add(tool.Title))
                {
                    _toolTitles.Add(tool.Title);
                    _summaryRevision++;
                }

                break;
            case MessageItemViewModel message:
                if (message.HasReasoning && !_hasReasoning)
                {
                    _hasReasoning = true;
                    _summaryRevision++;
                }

                if (message.IsInterrupted && !_hasInterrupted)
                {
                    _hasInterrupted = true;
                    _summaryRevision++;
                }

                break;
        }
    }

    private void PublishSummary()
    {
        if (_summaryBatchDepth > 0 || _summaryRevision == _publishedSummaryRevision) return;

        _publishedSummaryRevision = _summaryRevision;
        var labels = new List<string>(_toolTitles.Count + 3);
        if (_hasReasoning) labels.Add("已思考");
        labels.AddRange(_toolTitles);
        // 折叠态段头也体现运行态：运行中工具无需展开即可看出仍在执行。
        // A collapsed header also reflects the running state so a running tool is visible without expanding.
        if (_hasRunningTool) labels.Add(_receivingArguments ? "正在接收参数" : "运行中");
        if (_hasInterrupted) labels.Add("已中断");

        SummaryText           =  labels.Count == 0 ? "执行过程" : string.Join(" · ", labels);
        SummaryTraversalCount += labels.Count;
        OnPropertyChanged(nameof(LeadingIconStroke));
        OnPropertyChanged(nameof(LeadingIconFill));
    }

    /// <summary>
    ///     <para>同步单条直出与多条合并折叠两种展示态，切换时先卸载旧分支再挂载新分支。</para>
    ///     <para>Synchronizes single-item direct display and multi-item grouped display, unloading the old branch before mounting the new one.</para>
    /// </summary>
    private void RefreshPresentation()
    {
        var singleItem = Items.Count == 1 ? Items[0] : null;
        var isGrouped  = Items.Count > 1;
        if (ReferenceEquals(singleItem, _singleItem) && isGrouped == _isGrouped) return;

        var wasExpandedContent = _isGrouped && _isExpanded;
        if (!isGrouped && _isGrouped)
        {
            _isGrouped = false;
            OnPropertyChanged(nameof(HasMultipleItems));
            OnPropertyChanged(nameof(GroupedContent));
            if (wasExpandedContent) OnPropertyChanged(nameof(ExpandedContent));
        }

        if (!ReferenceEquals(singleItem, _singleItem))
        {
            var wasSingle = _singleItem is not null;
            _singleItem = singleItem;
            if (wasSingle != (_singleItem is not null)) OnPropertyChanged(nameof(IsSingleItem));
            OnPropertyChanged(nameof(SingleItem));
        }

        if (isGrouped && !_isGrouped)
        {
            _isGrouped = true;
            OnPropertyChanged(nameof(HasMultipleItems));
            OnPropertyChanged(nameof(GroupedContent));
            if (_isExpanded) OnPropertyChanged(nameof(ExpandedContent));
        }
    }
}
