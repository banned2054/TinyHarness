using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Windows.Input;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

/// <summary>
///     <para>
///         维护会话时间线的追底意图：跟随状态下内容增长后保持真实底部，只有用户主动滚动才改变追底状态。
///         布局钳制、焦点恢复和追底写入本身不携带用户来源，因而不会改变阅读意图。
///     </para>
///     <para>
///         Maintains the bottom-follow intent of a conversation timeline: while following, content growth keeps the
///         true bottom; only an explicit user scroll changes the state. Layout clamping, focus restoration and the
///         follow writes themselves carry no user source and therefore never change the reading intent.
///     </para>
/// </summary>
public sealed class BottomFollowScrollViewer : ScrollViewer
{
    private const double               BottomTolerance = 1;
    private const double               OffsetEpsilon   = 0.0001;
    private const double               AnchorEpsilon   = 0.01;
    private       bool                 _isFollowing    = true;
    private       double               _wheelStartY;
    private int _inputDirection;
    private bool _compensatedSinceReport;
    private       double               _gestureStartY;
    private       ScrollGestureEventArgs? _currentGesture;
    private       DispatcherOperation? _pendingFollow;
    private       DispatcherOperation? _pendingViewportReport;
    private       ScrollBar?           _verticalScrollBar;
    private       Control?             _readingAnchor;
    private       string?              _readingAnchorKey;
    private       double               _anchorContentY;
    private       double               _anchorOffsetY;
    private string? _anchorRun;
    private (string Run, string Key, double Y, long Session, long Input)? _folded;
    private long _inputGeneration;
    private long _anchorGeneration;
    private bool _awaitingRows;
    private long _sessionGeneration;
    private       bool                 _adjustingAnchor;
    private       DispatcherTimer?     _traceQuietTimer;
    private       SessionViewModel?    _traceLayoutSession;
    private       long                 _traceLayoutSelection;
    private       double               _reportedViewportHeight = double.NaN;
    private       double               _reportedOffsetY        = double.NaN;
    private       double               _reportedExtentHeight   = double.NaN;
    private       int                  _reportedGroupRevision  = -1;

    /// <summary>
    ///     <para>
    ///         视口变化命令：布局稳定后以 <see cref="TimelineViewport" /> 为参数调用，携带视口几何与可见顶层项的
    ///         排序键区间，驱动页面首屏补齐、双向预取与远离视口一端的淘汰。
    ///     </para>
    ///     <para>
    ///         The viewport-changed command: invoked with a <see cref="TimelineViewport" /> once layout settles, carrying
    ///         the viewport geometry and the sort-key range of visible top-level items to drive first-screen fill,
    ///         bidirectional prefetch, and eviction of the end away from the viewport.
    ///     </para>
    /// </summary>
    public static readonly StyledProperty<ICommand?> ViewportChangedCommandProperty =
        AvaloniaProperty.Register<BottomFollowScrollViewer, ICommand?>(nameof(ViewportChangedCommand));

    /// <summary>
    ///     <para>当前窗口之后是否仍有历史；存在时窗口底部不能开启追底。</para>
    ///     <para>Whether history exists after the current window; its bottom cannot enable following while true.</para>
    /// </summary>
    public static readonly StyledProperty<bool> HasLaterHistoryProperty =
        AvaloniaProperty.Register<BottomFollowScrollViewer, bool>(nameof(HasLaterHistory));

    public bool HasLaterHistory
    {
        get => GetValue(HasLaterHistoryProperty);
        set => SetValue(HasLaterHistoryProperty, value);
    }

    public ICommand? ViewportChangedCommand
    {
        get => GetValue(ViewportChangedCommandProperty);
        set => SetValue(ViewportChangedCommandProperty, value);
    }

    public BottomFollowScrollViewer()
    {
        // 窗口重新激活恢复焦点时，框架默认在获得焦点后 BringIntoView，会把视口拉回获得焦点的控件；
        // 键盘导航需要的可见性在 OnGotFocus 边界按导航方式单独处理。
        BringIntoViewOnFocusChange = false;
        AddHandler(PointerWheelChangedEvent, OnPointerWheelStarting, RoutingStrategies.Tunnel);
        AddHandler(PointerWheelChangedEvent, OnPointerWheelCompleted, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(ScrollGestureEvent, OnScrollGestureChanged, RoutingStrategies.Bubble, handledEventsToo: true);
        LayoutUpdated += OnLayoutUpdated;
    }

    static BottomFollowScrollViewer()
    {
        // 类处理器在同一控件的实例处理器之前运行，可在 presenter 修改偏移前采样。
        ScrollGestureEvent.AddClassHandler(typeof(ScrollContentPresenter), (sender, args) =>
        {
            if (sender is not ScrollContentPresenter presenter || args is not ScrollGestureEventArgs gesture) return;
            if (presenter.TemplatedParent is not BottomFollowScrollViewer viewer) return;
            viewer._gestureStartY = viewer.Offset.Y;
            viewer._currentGesture = gesture;
        }, RoutingStrategies.Bubble);
    }

    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (HistoryTrace.Enabled && change.Property == OffsetProperty) TraceViewport(0, 0);
        if (change.Property == HasLaterHistoryProperty && HasLaterHistory)
        {
            // 仅在从追底切换为暂停时重采锚点；用户已在手动阅读时保留现有锚点基准，
            // 避免刚提交前插但尚未布局时被覆写导致无法补偿偏移。
            if (_isFollowing)
            {
                SetFollowing(false);
                CaptureAnchor();
            }
            else
            {
                CancelPendingFollow();
            }
        }
        // 只有内容或视口尺寸变化才驱动追底；偏移本身不携带来源，不能用来推断用户意图。
        if (change.Property == ExtentProperty || change.Property == ViewportProperty)
        {
            // 时间线补页需要在本轮布局完成前更新位置，避免上报和绘制暂时落在旧偏移。
            if (ViewportChangedCommand is not null) FollowBottom();
            QueueFollow();
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_verticalScrollBar is not null) _verticalScrollBar.Scroll -= OnVerticalScrollBarScroll;
        _verticalScrollBar = e.NameScope.Find<ScrollBar>("PART_VerticalScrollBar");
        if (_verticalScrollBar is not null) _verticalScrollBar.Scroll += OnVerticalScrollBarScroll;
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (e.Source == this || e.Source is not Control control) return;
        // 只有键盘导航才把焦点控件滚入视口；窗口激活恢复焦点、指针点击和程序设置焦点都保持当前阅读位置。
        if (e.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;
        _inputGeneration++;
        _readingAnchor = null;
        _readingAnchorKey = null;
        control.BringIntoView();
    }

    /// <summary>
    ///     <para>
    ///         只有本控件实际处理并移动了视口的按键才更新追底意图；子控件处理的按键和未移动的位置变化不改变状态。
    ///     </para>
    ///     <para>
    ///         Updates follow intent only for keys this control actually handled and that moved the viewport; keys
    ///         handled by child controls and position changes without movement leave the state untouched.
    ///     </para>
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        var before = Offset.Y;
        base.OnKeyDown(e);
        if (HistoryTrace.Enabled) TraceViewport(4, 0);
        if (!e.Handled) return;
        if (Offset.Y != before)
        {
            NoteScrollInput(Offset.Y - before);
            SetFollowing(Offset.Y > before && IsAtBottom());
            CaptureAnchor();
            return;
        }
        // 在底部继续按向下翻页或方向键，是用户明确维持／返回底部的操作。
        if (e.Key is Key.PageDown or Key.Down && IsAtBottom()) SetFollowing(true);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // 切换会话沿用独立初始化：中止旧会话排队的追底，回到默认跟随状态。
        CancelPendingFollow();
        CancelPendingViewportReport();
        _traceQuietTimer?.Stop();
        _traceLayoutSession = null;
        _sessionGeneration++;
        _awaitingRows = false;
        _folded = null;
        _isFollowing = true;
        _readingAnchor = null;
        _readingAnchorKey = null;
        _wheelStartY = Offset.Y;
        ResetReportedViewport();
        QueueFollow();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_verticalScrollBar is not null)
        {
            _verticalScrollBar.Scroll -= OnVerticalScrollBarScroll;
            _verticalScrollBar.Scroll += OnVerticalScrollBarScroll;
        }
        _wheelStartY = Offset.Y;
        _readingAnchor = null;
        _readingAnchorKey = null;
        QueueFollow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingFollow();
        CancelPendingViewportReport();
        _traceQuietTimer?.Stop();
        _traceLayoutSession = null;
        _readingAnchor = null;
        _readingAnchorKey = null;
        ResetReportedViewport();
        if (_verticalScrollBar is not null) _verticalScrollBar.Scroll -= OnVerticalScrollBarScroll;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    ///     <para>
    ///         清空已上报的视口基准：重新挂载或切换会话后，下一帧布局必须重新上报，即使几何与之前相同。
    ///     </para>
    ///     <para>
    ///         Clears the reported viewport baseline: after reattachment or a session switch the next layout pass must
    ///         report again even when the geometry matches the previous one.
    ///     </para>
    /// </summary>
    private void ResetReportedViewport()
    {
        _reportedViewportHeight = double.NaN;
        _reportedOffsetY        = double.NaN;
        _inputDirection         = 0;
        _compensatedSinceReport = false;
        _reportedExtentHeight   = double.NaN;
        _reportedGroupRevision  = -1;
    }

    private void OnPointerWheelStarting(object? sender, PointerWheelEventArgs e)
    {
        _wheelStartY = Offset.Y;
        if (HistoryTrace.Enabled) TraceViewport(10, 0, e.Delta.Y);
    }

    /// <summary>
    ///     <para>
    ///         滚轮事件结束时按真实结果更新意图：只有本视口移动，或事件未被嵌套区域消费且处于底部继续向下滚，
    ///         才改变追底状态。
    ///     </para>
    ///     <para>
    ///         Updates intent from the real result once the wheel event completes: the state changes only when this
    ///         viewport moved, or when the event was not consumed by a nested scroller and the viewer is already at its
    ///         bottom while the wheel keeps scrolling down.
    ///     </para>
    /// </summary>
    private void OnPointerWheelCompleted(object? sender, PointerWheelEventArgs e)
    {
        if (HistoryTrace.Enabled) TraceViewport(1, 0);
        if (Offset.Y != _wheelStartY)
        {
            NoteScrollInput(Offset.Y - _wheelStartY);
            SetFollowing(Offset.Y > _wheelStartY && IsAtBottom());
            CaptureAnchor();
            return;
        }
        if (e.Handled || e.Delta.Y == 0) return;

        // 短会话没有可滚动空间时，只有明确的历史补读才改变阅读意图。
        if (e.Delta.Y > 0 && DataContext is SessionViewModel { HasEarlierHistory: true })
        {
            NoteScrollInput(-e.Delta.Y);
            SetFollowing(false);
            CaptureAnchor();
            return;
        }
        if (e.Delta.Y < 0 && IsAtBottom()) SetFollowing(true);
        RecordDirection(-e.Delta.Y);
    }

    private void NoteScrollInput(double movement)
    {
        if (!double.IsFinite(movement) || movement == 0 || !this.IsAttachedToVisualTree()) return;
        _inputGeneration++;
        _readingAnchor = null;
        _readingAnchorKey = null;
        _anchorRun = null;
        _folded = null;
        _awaitingRows = false;
        RecordDirection(movement);
    }

    private void RecordDirection(double movement)
    {
        if (!double.IsFinite(movement) || movement == 0 || !this.IsAttachedToVisualTree()) return;
        _inputDirection = Math.Sign(movement);
        QueueViewportReport();
    }

    private void OnScrollGestureChanged(object? sender, ScrollGestureEventArgs e)
    {
        if (!ReferenceEquals(_currentGesture, e)) return;
        _currentGesture = null;
        if (HistoryTrace.Enabled) TraceViewport(2, 0);
        if (Offset.Y != _gestureStartY)
        {
            NoteScrollInput(Offset.Y - _gestureStartY);
            SetFollowing(_inputDirection > 0 && IsAtBottom());
            CaptureAnchor();
            return;
        }
        // 拖动方向朝向底部且未被嵌套区域消费：在底部继续下拉同样视为明确返回底部。
        if (!e.Handled && e.Delta.Y > 0 && IsAtBottom()) SetFollowing(true);
    }

    /// <summary>
    ///     <para>
    ///         滚动条的 Scroll 事件只由滚动条自身命令和用户交互触发，视口同步不会引发它；滚动条在事件前已写入新值，
    ///         因此直接按新值换算的位置判定意图，即使偏移因已到边界没有变化。
    ///     </para>
    ///     <para>
    ///         ScrollBar.Scroll is raised only by the scroll bar's own commands and user interaction, never by viewport
    ///         synchronisation; the scroll bar has already stored the new value when it raises the event, so intent
    ///         follows the resulting position even when the offset did not change at a boundary.
    ///     </para>
    /// </summary>
    private void OnVerticalScrollBarScroll(object? sender, ScrollEventArgs e)
    {
        if (HistoryTrace.Enabled) TraceViewport(3, 0);
        var movement = e.NewValue - _reportedOffsetY;
        if (!double.IsFinite(movement) || movement == 0)
        {
            _inputGeneration++;
            _folded = null;
        }
        else NoteScrollInput(movement);
        SetFollowing(Math.Max(0, Extent.Height - Viewport.Height) - e.NewValue <= BottomTolerance);
        CaptureAnchor();
    }

    private bool IsAtBottom() => Math.Max(0, Extent.Height - Viewport.Height) - Offset.Y <= BottomTolerance;

    private void SetFollowing(bool following)
    {
        following &= !HasLaterHistory;
        if (_isFollowing == following) return;
        _isFollowing = following;
        if (following)
        {
            _readingAnchor = null;
            _readingAnchorKey = null;
        }
        // 用户离开底部后，已排队的追底不得再覆盖用户操作。
        else CancelPendingFollow();
    }

    private void CancelPendingFollow()
    {
        _pendingFollow?.Abort();
        _pendingFollow = null;
    }

    private void CancelPendingViewportReport()
    {
        _pendingViewportReport?.Abort();
        _pendingViewportReport = null;
    }

    /// <summary>
    ///     <para>合并布局期间的跟随请求，并在执行前重新检查用户是否已离开底部。</para>
    ///     <para>Coalesces follow requests during layout and rechecks whether the user has left the bottom before scrolling.</para>
    /// </summary>
    private void QueueFollow()
    {
        if (!_isFollowing || _pendingFollow is not null) return;

        // 等布局确定最终高度；只写纵向位置，保留水平阅读位置。
        var input = _inputGeneration;
        var session = _sessionGeneration;
        _pendingFollow = Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingFollow = null;
            if (input == _inputGeneration && session == _sessionGeneration) FollowBottom();
        }, DispatcherPriority.Loaded);
    }

    private void FollowBottom()
    {
        if (!_isFollowing) return;
        if (HasLaterHistory)
        {
            SetFollowing(false);
            CaptureAnchor();
            return;
        }
        var target = Math.Max(0, Extent.Height - Viewport.Height);
        if (Math.Abs(Offset.Y - target) <= OffsetEpsilon) return;
        SetCurrentValue(OffsetProperty, new Vector(Offset.X, target));
        if (HistoryTrace.Enabled) TraceViewport(5, 0);
    }

    /// <summary>
    ///     <para>
    ///         手动阅读时记录视口顶部附近的内容坐标位置；内容坐标不受滚动偏移影响，因此采样不会把用户滚动误记为内容位移。
    ///     </para>
    ///     <para>
    ///         Records the content-coordinate position near the viewport top while reading manually; content coordinates
    ///         ignore scroll offset, so sampling never mistakes scrolling for content movement.
    ///     </para>
    /// </summary>
    private void CaptureAnchor()
    {
        _readingAnchor = null;
        _readingAnchorKey = null;
        _awaitingRows = false;
        _anchorGeneration = _inputGeneration;
        _anchorContentY = double.NaN;
        if (_isFollowing || Content is not Visual root) return;

        var anchor = FindRow(root) ?? FindAnchor(root);
        if (anchor is null) return;
        // 锚定到拥有稳定数据键的外层条目视图，保证 Reset 重建容器后坐标基准一致。
        var owner = FindStableAnchorOwner(anchor);
        var target = owner ?? anchor;
        if (target.TranslatePoint(default, root) is not { } position) return;
        if (position.Y - Offset.Y >= Viewport.Height || position.Y + target.Bounds.Height <= Offset.Y)
        {
            _awaitingRows = true;
            return;
        }
        _awaitingRows = target is ProcessGroupView && target.Bounds.Height > Viewport.Height;
        if (_awaitingRows) return;
        _anchorRun = (target.FindAncestorOfType<ProcessRowsPresenter>()?.DataContext as ProcessGroupItemViewModel)?.RunId;
        _readingAnchor    = target;
        _readingAnchorKey = StableAnchorKey(target.DataContext);
        _anchorContentY   = position.Y;
        _anchorOffsetY    = Offset.Y;
        if (HistoryTrace.Enabled) TraceViewport(11, 0);
    }

    private static Control? FindStableAnchorOwner(Control control)
    {
        for (Visual? current = control; current is not null; current = current.GetVisualParent())
        {
            if (current is MessageView or ToolActivityView or ProcessGroupView or ProcessSegmentView)
                return (Control)current;
        }

        return null;
    }

    internal static string? StableAnchorKey(object? dataContext) => dataContext switch
    {
        MessageItemViewModel message    => $"m:{message.Id}:{message.HasProcessBody}",
        ProcessSegmentItemViewModel { SingleItem: { } single } => StableAnchorKey(single),
        ProcessSegmentItemViewModel { Items.Count: > 0 } segment => $"s:{StableAnchorKey(segment.Items[0])}",
        ToolActivityItemViewModel tool  => $"t:{tool.CallId}",
        ProcessGroupItemViewModel group => $"g:{group.RunId}",
        _                               => null
    };

    private static Control? FindAnchorByKey(Visual root, string key)
    {
        foreach (var descendant in root.GetVisualDescendants())
        {
            if (descendant is not Control { IsEffectivelyVisible: true } control) continue;
            if (control is ProcessSegmentView { DataContext: ProcessSegmentItemViewModel { IsSingleItem: true } }) continue;
            if (!string.Equals(StableAnchorKey(control.DataContext), key, StringComparison.Ordinal)) continue;
            if (control is MessageView or ToolActivityView or ProcessGroupView or ProcessSegmentView)
                return control;
        }

        return null;
    }

    /// <summary>
    ///     <para>
    ///         按阅读顺序寻找视口顶部附近最深的可见控件；找不到时回退到跨越视口顶边的祖先。
    ///     </para>
    ///     <para>
    ///         Finds the deepest visible control near the viewport top in reading order; falls back to the ancestor
    ///         crossing the viewport top edge when none qualifies.
    ///     </para>
    /// </summary>
    private Control? FindRow(Visual node)
    {
        Control? partial = null;
        foreach (var child in node.GetVisualChildren())
        {
            if (child is not Control { IsEffectivelyVisible: true } control || child is ScrollViewer ||
                child.TranslatePoint(default, this) is not { } point ||
                point.Y + child.Bounds.Height <= 0.5 || point.Y >= Viewport.Height - 0.5) continue;
            var row = child is ToolActivityView or MessageView ? control : FindRow(child);
            if (row is null) continue;
            if (row.TranslatePoint(default, this) is { Y: >= -0.5 }) return row;
            partial ??= row;
        }
        return partial;
    }

    private Control? FindAnchor(Visual node)
    {
        Control? fallback = null;
        foreach (var child in node.GetVisualChildren())
        {
            if (child is not Control { IsEffectivelyVisible: true } control) continue;
            if (control.TranslatePoint(default, this) is not { } point) continue;
            var top    = point.Y;
            var bottom = top + control.Bounds.Height;
            if (bottom <= 0.5 || top >= Math.Max(0, Viewport.Height - 0.5)) continue;

            var nested = control is ScrollViewer ? null : FindAnchor(control);
            if (top >= -0.5) return nested ?? control;
            fallback ??= nested ?? control;
        }
        return fallback;
    }

    /// <summary>
    ///     <para>
    ///         布局完成后先按阅读锚点补偿偏移，再向页面上报视口快照；补偿在追底或正在调整时跳过，上报只在
    ///         几何变化时执行。
    ///     </para>
    ///     <para>
    ///         After layout, compensates the offset by the reading anchor first and then reports the viewport snapshot
    ///         to the page; compensation is skipped while following or adjusting, and reporting only runs when the
    ///         geometry changed.
    ///     </para>
    /// </summary>
    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        var traceStart = HistoryTrace.Start();
        if (!_isFollowing && !_adjustingAnchor && CompensateAnchor())
        {
            // 锚点补偿刚改写 Offset，本轮 TranslatePoint 仍是旧坐标；等待下一轮布局完成后再上报视口。
            if (HistoryTrace.Enabled)
            {
                TraceViewport(7, HistoryTrace.Elapsed(traceStart));
                TraceLayoutState();
            }
            return;
        }
        var groupRevision = DataContext is SessionViewModel session ? session.GroupWindowRevision : 0;
        if (groupRevision != _reportedGroupRevision && _reportedGroupRevision >= 0)
        {
            // 组内翻页或展开切换后，子项模板/MarkdownRenderer 可能需额外布局轮次才测量完成；
            // 延迟至 Background 优先级再上报，避免用尚未撑开的中间高度误触发连续翻页。
            QueueViewportReport();
        }
        else
        {
            ReportViewport();
        }
        if (HistoryTrace.Enabled)
        {
            TraceViewport(7, HistoryTrace.Elapsed(traceStart));
            TraceLayoutState();
        }
    }

    private void QueueViewportReport()
    {
        if (_pendingViewportReport is not null) return;
        _pendingViewportReport = Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingViewportReport = null;
            if (!this.IsAttachedToVisualTree()) return;
            ReportViewport();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    ///     <para>
    ///         比较锚点的内容位置变化并补偿偏移，使手动阅读时视口内可见内容保持稳定；
    ///         已由框架自动锚定时让框架负责，避免重复补偿。
    ///     </para>
    ///     <para>
    ///         Compares the anchor's content position after layout and compensates the offset so visible content
    ///         stays stable while reading manually; defers to framework anchoring to avoid compensating twice.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>是否实际改写了滚动偏移。</para>
    ///     <para>Whether the scroll offset was adjusted.</para>
    /// </returns>
    private bool CompensateAnchor()
    {
        if (Content is not Visual root) return false;
        // 框架自身锚定（如 VirtualizingPanel）时由框架负责，仅刷新基准避免之后使用过期坐标。
        if (CurrentAnchor is not null)
        {
            CaptureAnchor();
            return false;
        }

        if (_awaitingRows || _anchorGeneration != _inputGeneration ||
            (_readingAnchorKey is null && FindRow(root) is not null))
        {
            CaptureAnchor();
            return false;
        }
        RestoreFolded(root);
        if (_readingAnchor is not { } anchor || !anchor.IsAttachedToVisualTree() || !anchor.IsEffectivelyVisible ||
            (_readingAnchorKey is not null && StableAnchorKey(anchor.DataContext) != _readingAnchorKey) ||
            anchor.TranslatePoint(default, root) is not { } position)
        {
            // 容器因 Reset 重建时按稳定逻辑键重新定位同一条目并继续补偿，避免阅读位置跳动。
            if (_readingAnchorKey is { } key &&
                FindAnchorByKey(root, key) is { } rebound &&
                rebound.TranslatePoint(default, root) is { } reboundPosition)
            {
                _readingAnchor = rebound;
                anchor         = rebound;
                position       = reboundPosition;
                if (HistoryTrace.Enabled) TraceViewport(12, 0);
            }
            else
            {
                if (_anchorRun is { } run && _readingAnchorKey is { } missing)
                {
                    var presenter = FindPresenter(root, run);
                    if (presenter?.ContainsRow(missing) == true)
                    {
                        _readingAnchor = null;
                        // 下一轮由视觉窗口按稳定键重新挂载。
                        return false;
                    }
                    _folded = (run, missing, _anchorContentY - _anchorOffsetY, _sessionGeneration, _inputGeneration);
                }
                if (HistoryTrace.Enabled) TraceViewport(13, 0);
                CaptureAnchor();
                return false;
            }
        }
        if (_readingAnchorKey is null && Math.Abs(position.Y - _anchorContentY) <= AnchorEpsilon)
        {
            _anchorOffsetY = Offset.Y;
            return false;
        }
        var relative = position.Y - Offset.Y;
        var delta = relative - (_anchorContentY - _anchorOffsetY);
        if (!double.IsFinite(delta) || Math.Abs(delta) <= AnchorEpsilon) return false;
        var maximum = Math.Max(0, Extent.Height - Viewport.Height);
        var target = Math.Clamp(Offset.Y + delta, 0, maximum);
        var adjustment = target - Offset.Y;
        if (Math.Abs(adjustment) <= OffsetEpsilon) return false;

        _adjustingAnchor = true;
        try
        {
            _compensatedSinceReport = true;
            SetCurrentValue(OffsetProperty, new Vector(Offset.X, target));
            if (HistoryTrace.Enabled) TraceViewport(6, 0, adjustment);
            return true;
        }
        finally
        {
            _adjustingAnchor = false;
        }
    }

    /// <summary>
    ///     <para>记录首个内容布局及 200 毫秒无布局更新后的采样，不将其视为实际绘制完成。</para>
    ///     <para>Records the first content layout and a sample after 200 ms without layout updates, not actual paint completion.</para>
    /// </summary>
    private static ProcessRowsPresenter? FindPresenter(Visual root, string run) =>
        root.GetVisualDescendants().OfType<ProcessRowsPresenter>()
            .FirstOrDefault(p => p.DataContext is ProcessGroupItemViewModel g && g.RunId == run);

    internal (string Key, double Y)? ReadingPosition(string run) =>
        !_isFollowing && !_awaitingRows && _anchorGeneration == _inputGeneration &&
        CurrentAnchor is null && _anchorRun == run && _readingAnchorKey is { } key
            ? (key, _anchorContentY - _anchorOffsetY) : null;

    private void RestoreFolded(Visual root)
    {
        if (_folded is not { } saved) return;
        if (saved.Session != _sessionGeneration || saved.Input != _inputGeneration)
        {
            _folded = null;
            return;
        }
        if (FindPresenter(root, saved.Run)?.ContainsRow(saved.Key) != true) return;
        _folded = null;
        _anchorRun = saved.Run;
        _readingAnchorKey = saved.Key;
        _readingAnchor = null;
        _anchorContentY = saved.Y;
        _anchorOffsetY = 0;
    }

    private void TraceLayoutState()
    {
        if (DataContext is not SessionViewModel { TraceFirstPageReady: true } session) return;
        if (!ReferenceEquals(_traceLayoutSession, session) || _traceLayoutSelection != session.TraceSelection)
        {
            _traceLayoutSession = session;
            _traceLayoutSelection = session.TraceSelection;
            TraceViewport(9, HistoryTrace.Elapsed(session.TraceSelectionStart));
        }
        if (_traceQuietTimer is null)
        {
            _traceQuietTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _traceQuietTimer.Tick += (_, _) =>
            {
                _traceQuietTimer.Stop();
                if (HistoryTrace.Enabled && DataContext is SessionViewModel current &&
                    ReferenceEquals(current, _traceLayoutSession) && current.TraceSelection == _traceLayoutSelection)
                    TraceViewport(8, HistoryTrace.Elapsed(current.TraceSelectionStart));
            };
        }
        _traceQuietTimer.Stop();
        _traceQuietTimer.Start();
    }

    /// <summary>
    ///     <para>采样滚动几何与匿名选择编号，不读取控件正文或历史标识。</para>
    ///     <para>Samples scroll geometry and anonymous selection numbers without reading control text or history identifiers.</para>
    /// </summary>
    private void TraceViewport(int source, double duration, double delta = 0)
    {
        if (DataContext is not SessionViewModel session) return;
        var point = _readingAnchor?.TranslatePoint(default, this);
        var kind = source switch
        {
            7 => TraceKind.Layout, 8 => TraceKind.StableLayout, 9 => TraceKind.FirstLayout,
            10 => TraceKind.Wheel, 11 => TraceKind.Anchor, 12 => TraceKind.Rebind,
            13 => TraceKind.LostAnchor, _ => TraceKind.Scroll
        };
        HistoryTrace.Record(new TraceEvent(kind,
                                           Session: session.TraceSession, Selection: session.TraceSelection,
                                           DurationMs: duration, Offset: Offset.Y, Extent: Extent.Height,
                                           Viewport: Viewport.Height, AnchorY: point?.Y ?? 0, AnchorValid: point.HasValue,
                                           AnchorError: point.HasValue ? point.Value.Y - (_anchorContentY - _anchorOffsetY) : 0,
                                           Following: _isFollowing, HasLater: HasLaterHistory, Source: source,
                                           Delta: delta, Revision: session.GroupWindowRevision,
                                           InstanceId: HistoryTrace.Instance(_readingAnchor?.DataContext),
                                           Owner: HistoryTrace.Instance(_readingAnchor),
                                           Row: _readingAnchorKey?.GetHashCode(StringComparison.Ordinal) ?? 0));
    }

    /// <summary>
    ///     <para>
    ///         向页面上报视口快照：几何与上次上报相比变化超过半 DIP 时才重新计算，可见键区间取所有与视口相交的
    ///         会话条目容器的排序键最小与最大值；嵌套条目按自身位置参与，结果只会不小于可见顶层项的区间。
    ///     </para>
    ///     <para>
    ///         Reports the viewport snapshot to the page: the keys are recomputed only when the geometry moved more than
    ///         half a DIP since the last report; the visible key range is the minimum and maximum sort key over every
    ///         conversation-item container intersecting the viewport; nested items take part by their own positions, so
    ///         the result never shrinks below the visible top-level range.
    ///     </para>
    /// </summary>
    private void ReportViewport()
    {
        var viewportHeight = Viewport.Height;
        var offsetY        = Offset.Y;
        var extentHeight   = Extent.Height;
        var groupRevision  = DataContext is SessionViewModel session ? session.GroupWindowRevision : 0;
        // 翻页替换后若几何尺寸完全相同，仍须依赖 GroupWindowRevision 重新上报视口，防止组内补读停滞。
        if (_inputDirection == 0 && Math.Abs(viewportHeight - _reportedViewportHeight) <= 0.5 &&
            Math.Abs(offsetY - _reportedOffsetY) <= 0.5 &&
            Math.Abs(extentHeight - _reportedExtentHeight) <= 0.5 &&
            groupRevision == _reportedGroupRevision)
            return;
        if (ViewportChangedCommand is null) return;

        _reportedViewportHeight = viewportHeight;
        _reportedOffsetY        = offsetY;
        _reportedExtentHeight   = extentHeight;
        _reportedGroupRevision  = groupRevision;
        long? firstKey = null, lastKey = null;
        List<GroupViewportSnapshot>? visibleGroups = null;
        HashSet<long>? visibleRows = null;
        if (Content is Visual root)
            foreach (var descendant in root.GetVisualDescendants())
            {
                if (descendant is not Control { DataContext: ConversationItemViewModel item } control ||
                    control.TranslatePoint(default, this) is not { } position)
                    continue;
                var top    = position.Y;
                var bottom = top + control.Bounds.Height;
                if (bottom <= 0.5 || top >= Math.Max(0, viewportHeight - 0.5)) continue;
                if (control.IsEffectivelyVisible)
                {
                    var row = control switch
                    {
                        MessageView or ToolActivityView => item,
                        ProcessSegmentView when item is ProcessSegmentItemViewModel
                            { IsExpanded: false, Items.Count: > 0 } segment => segment.Items[0],
                        _ => null
                    };
                    if (row is not null)
                        (visibleRows ??= []).Add(ConversationItemViewModel.LogOrderKey(row.Seq, row.RecordIndex));
                }
                var key = SessionViewModel.TimelineKey(item);
                if (firstKey is null || key < firstKey) firstKey = key;
                if (lastKey is null || key > lastKey) lastKey = key;
                if (control is ProcessGroupView && item is ProcessGroupItemViewModel group)
                {
                    // 补读以真实行窗口为界，进入占位区后仍能连续加载。
                    var start = top + group.EarlierSpacerHeight;
                    var end = bottom - group.LaterSpacerHeight;
                    (visibleGroups ??= []).Add(new GroupViewportSnapshot(group.RunId, start, end, viewportHeight));
                    if (HistoryTrace.Enabled)
                        HistoryTrace.Record(new TraceEvent(TraceKind.GroupBounds, InstanceId: HistoryTrace.Instance(group),
                                                           AnchorY: top, Height: bottom - top, Viewport: viewportHeight,
                                                           Offset: offsetY, Expanded: group.IsExpanded, Revision: groupRevision,
                                                           EarlierSpacer: group.EarlierSpacerHeight, LaterSpacer: group.LaterSpacerHeight));
                }
            }

        var input = _inputDirection;
        var compensated = _compensatedSinceReport;
        _inputDirection = 0;
        _compensatedSinceReport = false;
        if (ViewportChangedCommand.CanExecute(null))
            // 视图层始终传入非 null 列表（无可见组时为空列表），避免 VM 误退回无视图时的全时间线兜底分支。
            ViewportChangedCommand.Execute(new TimelineViewport(viewportHeight, offsetY, extentHeight,
                                                                firstKey, lastKey,
                                                                visibleGroups ?? (IReadOnlyList<GroupViewportSnapshot>)Array.Empty<GroupViewportSnapshot>())
            {
                InputDirection = input,
                AnchorAdjusted = compensated,
                VisibleRows = visibleRows
            });
    }
}
