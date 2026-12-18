using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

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
    private       double               _gestureStartY;
    private       ScrollGestureEventArgs? _currentGesture;
    private       DispatcherOperation? _pendingFollow;
    private       ScrollBar?           _verticalScrollBar;
    private       Control?             _readingAnchor;
    private       double               _anchorContentY;
    private       bool                 _adjustingAnchor;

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
        // 只有内容或视口尺寸变化才驱动追底；偏移本身不携带来源，不能用来推断用户意图。
        if (change.Property == ExtentProperty || change.Property == ViewportProperty) QueueFollow();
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
        if (!e.Handled) return;
        if (Offset.Y != before)
        {
            SetFollowing(IsAtBottom());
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
        _isFollowing = true;
        _readingAnchor = null;
        _wheelStartY = Offset.Y;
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
        QueueFollow();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingFollow();
        _readingAnchor = null;
        if (_verticalScrollBar is not null) _verticalScrollBar.Scroll -= OnVerticalScrollBarScroll;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnPointerWheelStarting(object? sender, PointerWheelEventArgs e) => _wheelStartY = Offset.Y;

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
        if (Offset.Y != _wheelStartY)
        {
            SetFollowing(IsAtBottom());
            CaptureAnchor();
            return;
        }
        if (!e.Handled && e.Delta.Y < 0 && IsAtBottom()) SetFollowing(true);
    }

    private void OnScrollGestureChanged(object? sender, ScrollGestureEventArgs e)
    {
        if (!ReferenceEquals(_currentGesture, e)) return;
        _currentGesture = null;
        if (Offset.Y != _gestureStartY)
        {
            SetFollowing(IsAtBottom());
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
        SetFollowing(Math.Max(0, Extent.Height - Viewport.Height) - e.NewValue <= BottomTolerance);
        CaptureAnchor();
    }

    private bool IsAtBottom() => Math.Max(0, Extent.Height - Viewport.Height) - Offset.Y <= BottomTolerance;

    private void SetFollowing(bool following)
    {
        if (_isFollowing == following) return;
        _isFollowing = following;
        if (following) _readingAnchor = null;
        // 用户离开底部后，已排队的追底不得再覆盖用户操作。
        else CancelPendingFollow();
    }

    private void CancelPendingFollow()
    {
        _pendingFollow?.Abort();
        _pendingFollow = null;
    }

    /// <summary>
    ///     <para>合并布局期间的跟随请求，并在执行前重新检查用户是否已离开底部。</para>
    ///     <para>Coalesces follow requests during layout and rechecks whether the user has left the bottom before scrolling.</para>
    /// </summary>
    private void QueueFollow()
    {
        if (!_isFollowing || _pendingFollow is not null) return;

        // 等布局确定最终高度；只写纵向位置，保留水平阅读位置。
        _pendingFollow = Dispatcher.UIThread.InvokeAsync(() =>
        {
            _pendingFollow = null;
            if (!_isFollowing) return;
            var target = Math.Max(0, Extent.Height - Viewport.Height);
            if (Math.Abs(Offset.Y - target) <= OffsetEpsilon) return;
            SetCurrentValue(OffsetProperty, new Vector(Offset.X, target));
        }, DispatcherPriority.Loaded);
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
        _anchorContentY = double.NaN;
        if (_isFollowing || Content is not Visual root) return;

        var anchor = FindAnchor(root);
        if (anchor is null || anchor.TranslatePoint(default, root) is not { } position) return;
        _readingAnchor = anchor;
        _anchorContentY = position.Y;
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
    ///         布局完成后比较锚点的内容位置变化并补偿偏移，使手动阅读时视口内可见内容保持稳定；
    ///         已由框架自动锚定时让框架负责，避免重复补偿。
    ///     </para>
    ///     <para>
    ///         Compares the anchor's content position after layout and compensates the offset so visible content
    ///         stays stable while reading manually; defers to framework anchoring to avoid compensating twice.
    ///     </para>
    /// </summary>
    private void OnLayoutUpdated(object? sender, EventArgs e)
    {
        if (_isFollowing || _adjustingAnchor) return;
        if (Content is not Visual root) return;
        // 框架自身锚定（如 VirtualizingPanel）时由框架负责，仅刷新基准避免之后使用过期坐标。
        if (CurrentAnchor is not null)
        {
            CaptureAnchor();
            return;
        }

        if (_readingAnchor is not { } anchor || !anchor.IsAttachedToVisualTree() || !anchor.IsEffectivelyVisible ||
            anchor.TranslatePoint(default, root) is not { } position)
        {
            CaptureAnchor();
            return;
        }
        var delta = position.Y - _anchorContentY;
        _anchorContentY = position.Y;
        if (double.IsNaN(delta) || Math.Abs(delta) <= AnchorEpsilon) return;

        var maximum = Math.Max(0, Extent.Height - Viewport.Height);
        var target  = Math.Clamp(Offset.Y + delta, 0, maximum);
        if (Math.Abs(target - Offset.Y) <= OffsetEpsilon) return;

        _adjustingAnchor = true;
        try
        {
            SetCurrentValue(OffsetProperty, new Vector(Offset.X, target));
        }
        finally
        {
            _adjustingAnchor = false;
        }
    }
}
