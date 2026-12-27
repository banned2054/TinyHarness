using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.Xml.Linq;
using TinyHarness.Desktop.Presentation.Views.Conversation;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         会话时间线追底与手动阅读状态的回归：区分用户主动滚动与框架被动变化，覆盖焦点恢复、布局变化、
///         嵌套滚动与生命周期。
///     </para>
///     <para>
///         Regressions for conversation timeline bottom-following and manual reading state: separates explicit user
///         scrolling from framework-driven changes and covers focus restoration, layout changes, nested scrolling and
///         lifecycle.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopBottomFollowTests
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)), LazyThreadSafetyMode.ExecutionAndPublication);

    // ---------- A. 用户追底意图 ----------

    [Test]
    public void InitialLoadLandsAtTheBottomAndSuccessiveGrowthKeepsIt()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "初始内容加载后位于真实底部。");

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "底部新增内容保持追底。");

            AppendBottom(window, t, 600);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "连续增长保持追底。");
        });
    }

    [Test]
    public void WheelUpWithoutMovementKeepsShortTimelineFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 0, tailHeight: 0);
            var panel = (StackPanel)t.Viewer.Content!;
            Assert.That(panel.Children.Sum(child => child.Bounds.Height), Is.LessThan(t.Viewer.Viewport.Height));
            Assert.That(Bottom(t.Viewer), Is.Zero);
            Wheel(window, t.Viewer, 1);
            Assert.That(t.Viewer.Offset.Y, Is.Zero);
            AppendBottom(window, t, 500);
            Assert.That(Bottom(t.Viewer), Is.Positive);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
            Wheel(window, t.Viewer, 1);
            var reading = t.Viewer.Offset.Y;
            Assert.That(reading, Is.LessThan(Bottom(t.Viewer) - 1));
            AppendBottom(window, t, 500);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1));
        });
    }

    [Test]
    public void WheelUpPausesFollowingAndWheelDownRestoresIt()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 3);
            var reading = t.Viewer.Offset.Y;
            Assert.That(reading, Is.LessThan(Bottom(t.Viewer)), "向上滚轮离开底部。");

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "手动阅读时底部新增内容不拉回底部。");

            Wheel(window, t.Viewer, -40);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "向下滚回真实底部。");

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "返回底部后恢复追底。");
        });
    }

    [Test]
    public void UserScrollCancelsAnAlreadyQueuedFollow()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));

            // 底部增长会排队追底；在任务执行前用户主动向上滚，旧任务不得覆盖用户操作。
            AppendBottom(window, t, 400, flush: false);
            Wheel(window, t.Viewer, 4, flush: false);
            Drain();

            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer) - 1), "排队的追底不得覆盖用户刚滚到的位置。");
            var chosen = t.Viewer.Offset.Y;
            AppendBottom(window, t, 200);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(chosen).Within(1), "用户离开底部后保持手动阅读。");
        });
    }

    [Test]
    public void ProgrammaticOffsetChangeDoesNotCancelFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            t.Viewer.Offset = new Vector(0, 200);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(200).Within(1));

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "非用户偏移变化不改变追底意图。");
        });
    }

    [Test]
    public void GeometryClampWhileReadingDoesNotResumeFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)));

            // 尾部内容缩短，布局钳制被动到达新的几何底部。
            AppendBottom(window, t, -1000);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "布局钳制被动到达新的底部。");

            AppendBottom(window, t, 800);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer) - 1),
                        "Reading 状态下几何已到新底部，内容再增长不追底。");
        });
    }

    [Test]
    public void ExplicitDownwardScrollAtTheClampedBottomResumesFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            AppendBottom(window, t, -1000);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));

            Wheel(window, t.Viewer, -1);
            AppendBottom(window, t, 1200);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "明确向下滚回底部后恢复追底。");
        });
    }

    [Test]
    public void ScrollbarCommandsAndThumbDragChangeFollowIntent()
    {
        Run(window =>
        {
            var t         = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            var scrollBar = VerticalBar(t.Viewer);

            scrollBar.LineUp();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)), "滚动条命令向上滚动。");
            var reading = t.Viewer.Offset.Y;
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "滚动条操作进入手动阅读。");

            scrollBar.PageDown();
            Drain();
            scrollBar.PageDown();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "滚动条回到底部恢复追底。");

            // 拖动滑块向上离开底部。
            var thumb = scrollBar.GetVisualDescendants().OfType<Thumb>().Single();
            thumb.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragDeltaEvent, Vector = new Vector(0, -40) });
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)), "拖动滑块向上应移动视口。");
            var dragged = t.Viewer.Offset.Y;
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(dragged).Within(1), "拖动滑块后保持手动阅读。");
        });
    }

    [Test]
    public void TouchGestureAndInertiaChangeFollowIntent()
    {
        Run(window =>
        {
            var t         = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            var presenter = TopPresenter(t.Viewer);

            // 触控手势向上滚：内容向下移动（负 delta）。
            presenter.RaiseEvent(new ScrollGestureEventArgs(1, new Vector(0, -200)));
            Drain();
            var first = t.Viewer.Offset.Y;
            Assert.That(first, Is.LessThan(Bottom(t.Viewer)), "触控手势移动视口。");

            // 同一轮手势的惯性事件继续移动视口。
            presenter.RaiseEvent(new ScrollGestureEventArgs(1, new Vector(0, -100)));
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(first), "惯性延续继续移动视口。");
            presenter.RaiseEvent(new ScrollGestureEndedEventArgs(1));
            Drain();

            var reading = t.Viewer.Offset.Y;
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "触控及惯性向上后保持手动阅读。");

            // 向下触控手势回到真实底部。
            presenter.RaiseEvent(new ScrollGestureEventArgs(2, new Vector(0, 4000)));
            presenter.RaiseEvent(new ScrollGestureEndedEventArgs(2));
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "触控回到底部后恢复追底。");
        });
    }

    [Test]
    public void GestureReturnsToStartingBottomWithinSameSequence()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, 900, 400);
            var presenter = TopPresenter(t.Viewer);
            presenter.RaiseEvent(new ScrollGestureEventArgs(73, new Vector(0, -200)));
            Drain();
            presenter.RaiseEvent(new ScrollGestureEventArgs(73, new Vector(0, 200)));
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
            AppendBottom(window, t, 300);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
        });
    }

    [Test]
    public void GestureRoundTripResumesFollowingAfterOtherInput()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, 900, 400);
            Wheel(window, t.Viewer, 2);
            var presenter = TopPresenter(t.Viewer);
            presenter.RaiseEvent(new ScrollGestureEventArgs(71, new Vector(0, -200)));
            Drain();
            presenter.RaiseEvent(new ScrollGestureEventArgs(71, new Vector(0, 200)));
            Drain();
            var reading = t.Viewer.Offset.Y;
            AppendBottom(window, t, 300);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1));
            presenter.RaiseEvent(new ScrollGestureEventArgs(71, new Vector(0, 4000)));
            Drain();
            AppendBottom(window, t, 300);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
        });
    }

    [Test]
    public void InnerGestureDoesNotResumeOuterFollowingAtClampedBottom()
    {
        Run(window =>
        {
            var (outer, inner) = BuildNestedTimeline(window);
            Wheel(window, outer, 3);
            AppendBottomToPanel(window, outer, -700);
            Assert.That(outer.Offset.Y, Is.EqualTo(Bottom(outer)).Within(1));
            TopPresenter(inner).RaiseEvent(new ScrollGestureEventArgs(72, new Vector(0, -100)));
            Drain();
            var reading = outer.Offset.Y;
            AppendBottomToPanel(window, outer, 500);
            Assert.That(outer.Offset.Y, Is.EqualTo(reading).Within(1));
        });
    }

    [Test]
    public void GestureChainsFromInnerBoundaryToOuterAndPausesFollowing()
    {
        Run(window =>
        {
            var (outer, inner) = BuildNestedTimeline(window);
            var presenter = TopPresenter(inner);
            presenter.RaiseEvent(new ScrollGestureEventArgs(74, new Vector(0, -4000)));
            Drain();
            Assert.That(inner.Offset.Y, Is.Zero.Within(1));
            var before = outer.Offset.Y;
            presenter.RaiseEvent(new ScrollGestureEventArgs(74, new Vector(0, -150)));
            Drain();
            Assert.That(outer.Offset.Y, Is.LessThan(before));
            var reading = outer.Offset.Y;
            AppendBottomToPanel(window, outer, 400);
            Assert.That(outer.Offset.Y, Is.EqualTo(reading).Within(1));
        });
    }

    [Test]
    public void InnerScrollDoesNotMoveOuterReadingAnchor()
    {
        Run(window =>
        {
            var (outer, inner) = BuildNestedTimeline(window);
            outer.Offset = new Vector(0, 650);
            Drain();
            Wheel(window, outer, 1);
            var reading = outer.Offset.Y;
            var innerBefore = inner.Offset.Y;
            var anchor = (Control?)typeof(BottomFollowScrollViewer).GetField("_readingAnchor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(outer);
            Assert.That(anchor, Is.SameAs(inner));
            Wheel(window, inner, 2);
            Assert.That(inner.Offset.Y, Is.LessThan(innerBefore));
            inner.UpdateLayout();
            window.UpdateLayout();
            Drain();
            Assert.That(outer.Offset.Y, Is.EqualTo(reading).Within(1));
        });
    }

    [Test]
    public void KeyboardScrollingChangesFollowIntentOnlyWhenItActuallyScrolls()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            t.Viewer.Focusable = true;
            t.Viewer.Focus();
            Drain();

            window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)), "PageUp 向上翻页。");
            var reading = t.Viewer.Offset.Y;
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "键盘上滚后进入手动阅读。");

            window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
            Drain();
            window.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "PageDown 回到底部。");
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "键盘返回底部后恢复追底。");

            window.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)), "方向键上滚进入手动阅读。");
        });
    }

    [Test]
    public void InnerScrollViewerHandledKeyDoesNotChangeTimelineState()
    {
        Run(window =>
        {
            var (timeline, reasoning) = BuildNestedTimeline(window);
            Assert.That(timeline.Offset.Y, Is.EqualTo(Bottom(timeline)).Within(1));

            // 内部滚动区滚到顶部边界后继续按 PageUp，内部自行处理，外层应保持追底意图。
            reasoning.Focusable = true;
            reasoning.Focus();
            Drain();
            for (var i = 0; i < 8; i++)
            {
                window.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
                Drain();
            }
            Assert.That(reasoning.Offset.Y, Is.Zero.Within(1));
            AppendBottomToPanel(window, timeline, 400);
            Assert.That(timeline.Offset.Y, Is.EqualTo(Bottom(timeline)).Within(1), "内部按键不改变外层追底意图。");
        });
    }

    // ---------- B. 焦点与窗口恢复 ----------

    [Test]
    public void FocusRestoreAboveViewportDoesNotJumpIntoView()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            var reading = t.Viewer.Offset.Y;
            Assert.That(reading, Is.LessThan(Bottom(t.Viewer)));

            // 目标按钮位于视口上方；以非键盘导航方式取得焦点，等价于窗口激活时框架恢复焦点。
            t.HeaderButton.Focus();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "恢复焦点不改变阅读位置。");

            var focusManager = window.FocusManager!;
            focusManager.Focus(null);
            focusManager.Focus(t.HeaderButton);
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "失焦／恢复焦点不把上方按钮拉回视口。");
        });
    }

    [Test]
    public void FocusRestoreBelowViewportDoesNotJumpIntoView()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 20);
            var reading = t.Viewer.Offset.Y;
            Assert.That(reading, Is.LessThan(Bottom(t.Viewer) - 1), "向上滚动进入手动阅读。");

            // 目标按钮位于视口下方。
            t.BottomButton.Focus();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "恢复焦点不把下方控件拉回视口。");
        });
    }

    [Test]
    public void FollowStateSurvivesRepeatedFocusRestorationAndContinues()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));

            for (var i = 0; i < 3; i++)
            {
                var focusManager = window.FocusManager!;
                focusManager.Focus(null);
                focusManager.Focus(t.HeaderButton);
                Drain();
            }
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "恢复焦点仍保持真实底部。");

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "切回后继续追底。");
        });
    }

    [Test]
    public void ReadingPositionSurvivesRepeatedFocusRestoration()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 20);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer) - 1));
            var reading = t.Viewer.Offset.Y;

            for (var i = 0; i < 5; i++)
            {
                var focusManager = window.FocusManager!;
                focusManager.Focus(null);
                focusManager.Focus(t.BottomButton);
                Drain();
            }
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "重复失活恢复不产生累积偏移。");
        });
    }

    [Test]
    public void KeyboardTabNavigationKeepsTheFocusedControlVisible()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 20);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer) - 1));

            // 下方按钮原本在视口外，Tab 导航取得焦点后应滚入视口。
            t.BottomButton.Focus(NavigationMethod.Tab);
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.GreaterThan(0), "Tab 导航使位于视口下方的焦点控件可见。");
            var bounds = t.BottomButton.TranslatePoint(default, t.Viewer);
            Assert.That(bounds, Is.Not.Null);
            Assert.That(bounds!.Value.Y, Is.LessThanOrEqualTo(t.Viewer.Viewport.Height + 1));
            Assert.That(bounds.Value.Y + t.BottomButton.Bounds.Height, Is.GreaterThanOrEqualTo(-1));
        });
    }

    [Test]
    public void DirectionalFocusKeepsTheFocusedControlVisible()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 20);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer) - 1));

            t.BottomButton.Focus(NavigationMethod.Directional);
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.GreaterThan(0), "方向导航使焦点控件可见。");
        });
    }

    // ---------- C. 布局变化 ----------

    [Test]
    public void ContentGrowthBelowReadingPositionDoesNotMoveViewport()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            var reading = t.Viewer.Offset.Y;

            AppendBottom(window, t, 600);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "阅读位置下方增长保持视口不动。");
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)), "不被拉到底部。");
        });
    }

    [Test]
    public void ShrinkAboveReaderDoesNotSubtractFrameworkClampTwice()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 1500, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            var before = t.Viewer.Offset.Y;
            var y = t.Anchor.TranslatePoint(default, t.Viewer)!.Value.Y;
            var shrink = Bottom(t.Viewer) - before + 233;
            t.Header.Height -= shrink;
            window.UpdateLayout();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(before - shrink).Within(1));
            Assert.That(t.Anchor.TranslatePoint(default, t.Viewer)!.Value.Y, Is.EqualTo(y).Within(1));
        });
    }

    [Test]
    public void ContentInsertedAboveReadingPositionKeepsVisibleContentStable()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            var reading       = t.Viewer.Offset.Y;
            var visibleBefore = t.Anchor.TranslatePoint(default, t.Viewer)!.Value.Y;

            // 在阅读位置上方插入内容：应等量补偿偏移，保持屏幕上可见内容相对位置稳定。
            PrependAbove(window, t, 500);
            var visibleAfter = t.Anchor.TranslatePoint(default, t.Viewer)!.Value.Y;

            Assert.That(visibleAfter, Is.EqualTo(visibleBefore).Within(1), "上方插入后可见锚点的屏幕位置保持稳定。");
            Assert.That(t.Viewer.Offset.Y, Is.GreaterThan(reading), "偏移增加以补偿上方插入的内容。");
        });
    }

    [Test]
    public void ExpandingContentWhileFollowingKeepsBottom()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            PrependAbove(window, t, 1000);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "Following 展开上方大量内容后保持底部。");

            AppendBottom(window, t, 1800);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "Following 展开下方大量内容后保持底部。");
        });
    }

    [Test]
    public void FollowingStateStaysAtTheBottomAfterCollapsingContent()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 900);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));

            AppendBottom(window, t, -1400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "内容缩短后仍位于新的真实底部。");

            AppendBottom(window, t, 800);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "继续追底。");
        });
    }

    [Test]
    public void ViewportHeightChangesFollowOnlyWhileFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            window.Height = 700;
            window.UpdateLayout();
            t.Viewer.UpdateLayout();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "Following 时窗口变大保持底部。");

            Wheel(window, t.Viewer, 6);
            var reading = t.Viewer.Offset.Y;
            window.Height = 900;
            window.UpdateLayout();
            t.Viewer.UpdateLayout();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1), "Reading 时窗口变大保持阅读位置。");
        });
    }

    [Test]
    public void HorizontalReadingPositionIsPreservedByVerticalFollowing()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0, extraWidth: 400);
            // 内容比视口更宽时才能设置水平偏移。
            t.Viewer.Offset = new Vector(20, t.Viewer.Offset.Y);
            Assert.That(t.Viewer.Offset.X, Is.GreaterThan(0));
            Drain();

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.X, Is.EqualTo(20).Within(1), "纵向追底保留水平位置。");
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
        });
    }

    // ---------- D. 生命周期与嵌套滚动 ----------

    [Test]
    public void SwitchingSessionResetsStaleFollowIntentAndPendingScroll()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            Wheel(window, t.Viewer, 6);
            Assert.That(t.Viewer.Offset.Y, Is.LessThan(Bottom(t.Viewer)));

            t.Viewer.DataContext = new object();
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "切换会话回到默认追底。");

            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));
        });
    }

    [Test]
    public void DetachingStopsStaleQueuedFollow()
    {
        Run(window =>
        {
            var t      = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            var before = t.Viewer.Offset.Y;
            AppendBottom(window, t, 400, flush: false);
            window.Content = null;
            Drain();
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(before).Within(1), "卸载后不执行旧追底回调。");
        });
    }

    [Test]
    public void ScrollBarStillChangesFollowIntentAfterReattachment()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 400);
            window.Content = null;
            Drain();
            window.Content = t.Viewer;
            window.UpdateLayout();
            Drain();
            var bar = VerticalBar(t.Viewer);
            bar.LineUp();
            Drain();
            var reading = t.Viewer.Offset.Y;
            Assert.That(reading, Is.LessThan(Bottom(t.Viewer)));
            AppendBottom(window, t, 400);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(reading).Within(1));
        });
    }

    [Test]
    public void NestedScrollRegionsKeepIndependentFollowState()
    {
        Run(window =>
        {
            var (timeline, reasoning) = BuildNestedTimeline(window);
            Assert.That(timeline.Offset.Y, Is.EqualTo(Bottom(timeline)).Within(1));
            Assert.That(reasoning.Offset.Y, Is.EqualTo(Bottom(reasoning)).Within(1));

            // 内层滚动区未到边界时的滚动只影响内层，外层保持追底。
            Wheel(window, reasoning, 1);
            Assert.That(reasoning.Offset.Y, Is.LessThan(Bottom(reasoning) - 1), "内层滚动进入手动阅读。");
            Assert.That(timeline.Offset.Y, Is.EqualTo(Bottom(timeline)).Within(1), "内层滚动不改变外层追底。");

            AppendBottomToPanel(window, timeline, 400);
            Assert.That(timeline.Offset.Y, Is.EqualTo(Bottom(timeline)).Within(1), "内层操作后外层继续追底。");
            var reasoningReading = reasoning.Offset.Y;
            AppendBottomToPanel(window, reasoning, 400);
            Assert.That(reasoning.Offset.Y, Is.EqualTo(reasoningReading).Within(1), "内层保持手动阅读位置。");

            // 外层滚动进入阅读，内层保持自身状态且外层不因内层增长而跳动。
            Wheel(window, timeline, 4);
            var timelineReading = timeline.Offset.Y;
            Assert.That(timelineReading, Is.LessThan(Bottom(timeline) - 1), "外层滚动进入手动阅读。");
            AppendBottomToPanel(window, reasoning, 400);
            Assert.That(timeline.Offset.Y, Is.EqualTo(timelineReading).Within(1), "内层增长不改变外层阅读位置。");

            // 内层到边界后继续滚动会链式带动外层，属于用户主动滚动外层。
            Wheel(window, reasoning, 40);
            Assert.That(reasoning.Offset.Y, Is.Zero.Within(1), "内层滚动到顶部边界。");
            Assert.That(timeline.Offset.Y, Is.LessThan(timelineReading), "边界后继续滚动链式作用于外层。");
            var chained = timeline.Offset.Y;
            AppendBottomToPanel(window, timeline, 400);
            Assert.That(timeline.Offset.Y, Is.EqualTo(chained).Within(1), "链式滚动外层同样进入手动阅读，不拉回底部。");
        });
    }

    [Test]
    public void TimelineViewDisablesFocusBringIntoViewAndReasoningUsesTheFollowControl()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TinyHarness.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        var        views        = Path.Combine(root!.FullName, "TinyHarness.Desktop", "Presentation", "Views");
        XNamespace conversation = "using:TinyHarness.Desktop.Presentation.Views.Conversation";
        var timeline = XDocument.Load(Path.Combine(views, "MainWindow.axaml"))
                                .Descendants(conversation + nameof(BottomFollowScrollViewer)).Single();
        Assert.That((string?)timeline.Attribute("Grid.Row"), Is.EqualTo("1"));
        Assert.That((string?)timeline.Attribute("BringIntoViewOnFocusChange"), Is.EqualTo("False"),
                    "主时间线关闭焦点恢复触发的自动滚动，键盘导航由控件自身保留。");

        var reasoning = XDocument.Load(Path.Combine(views, "Conversation", "MessageView.axaml"))
                                 .Descendants(conversation + nameof(BottomFollowScrollViewer)).Single();
        Assert.That((string?)reasoning.Attribute("IsVisible"), Is.EqualTo("{Binding IsReasoningExpanded}"));
        Assert.That((string?)reasoning.Attribute("BringIntoViewOnFocusChange"), Is.EqualTo("False"));
    }

    [Test]
    public void FractionalPixelRoundingStillCountsAsTheBottom()
    {
        Run(window =>
        {
            var t = BuildTimeline(window, headerHeight: 900, tailHeight: 0);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1));

            // 略高于底部的浮点误差仍视为追底状态。
            t.Viewer.Offset = new Vector(0, Bottom(t.Viewer) - 0.5);
            Drain();
            AppendBottom(window, t, 500);
            Assert.That(t.Viewer.Offset.Y, Is.EqualTo(Bottom(t.Viewer)).Within(1), "浮点误差范围内仍继续追底。");
        });
    }

    [Test]
    public void WidthReflowKeepsBottomWhenFollowingAndReadingAnchorWhenManual()
    {
        Run(window =>
        {
            // 可换行文本列：宽度变化引起高度重排，对应侧栏折叠/展开导致的会话区重排。
            var items = new StackPanel();
            for (var index = 0; index < 12; index++)
                items.Children.Add(new TextBlock
                {
                    Text         = $"消息 {index} " + new string('字', 120),
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin       = new Thickness(0, 0, 0, 8)
                });
            var viewer = new BottomFollowScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
                Content                       = items
            };
            var host = new Border { Width = 420, Height = 400, Child = viewer };
            window.Content = host;
            window.UpdateLayout();
            Drain();

            Assert.That(Bottom(viewer), Is.GreaterThan(0), "内容应可滚动。");
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1), "初始加载位于底部。");

            // 侧栏展开 -> 会话区变窄：换行增多，仍处于追底。
            host.Width = 320;
            window.UpdateLayout();
            viewer.UpdateLayout();
            Drain();
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1), "列变窄重排后仍追底。");

            // 手动上滚进入阅读，再切到更宽列：阅读锚点保持。
            Wheel(window, viewer, 20);
            var anchor = items.Children.OfType<TextBlock>().First(child =>
            {
                var y = child.TranslatePoint(default, viewer)?.Y;
                return y >= 0 && y < viewer.Viewport.Height - 1;
            });
            var before = anchor.TranslatePoint(default, viewer)!.Value.Y;
            host.Width = 560;
            window.UpdateLayout();
            viewer.UpdateLayout();
            Drain();
            Assert.That(viewer.Offset.Y, Is.LessThan(Bottom(viewer) - 1), "阅读状态不因宽度变化恢复追底。");
            Assert.That(anchor.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(before).Within(2),
                        "换行重排后当前阅读行保持可见。");
        });
    }

    // ---------- 辅助 ----------

    private sealed class Timeline
    {
        public required BottomFollowScrollViewer Viewer { get; init; }
        public required Border                  Header { get; init; }
        public required Border                  Tail { get; init; }
        public required Button                  HeaderButton { get; init; }
        public required Button                  Anchor { get; init; }
        public required Button                  BottomButton { get; init; }
    }

    private static double Bottom(ScrollViewer viewer) => Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);

    private static ScrollBar VerticalBar(ScrollViewer viewer) =>
        viewer.GetVisualDescendants().OfType<ScrollBar>().Single(bar => bar.Orientation == Orientation.Vertical);

    private static ScrollContentPresenter TopPresenter(ScrollViewer viewer) =>
        viewer.GetVisualDescendants().OfType<ScrollContentPresenter>()
              .First(presenter => presenter.FindAncestorOfType<BottomFollowScrollViewer>() == viewer);

    private static Timeline BuildTimeline(Window window, double headerHeight, double tailHeight, double extraWidth = 0)
    {
        var panel  = new StackPanel();
        var header = new Border { Height = headerHeight, Width = 600 + extraWidth };
        panel.Children.Add(header);

        var headerButton = new Button { Content = "头部按钮", Height = 60, Focusable = true, Width = 300 };
        panel.Children.Add(headerButton);

        var anchor = new Button { Content = "锚点消息", Height = 100, Focusable = true, Width = 400 };
        panel.Children.Add(anchor);

        for (var i = 0; i < 3; i++)
            panel.Children.Add(new Button { Content = $"中间消息 {i}", Height = 100, Focusable = true, Width = 400 });

        var bottomButton = new Button { Content = "底部按钮", Height = 100, Focusable = true, Width = 400 };
        panel.Children.Add(bottomButton);

        var tail = new Border { Height = tailHeight, Width = 600 + extraWidth };
        panel.Children.Add(tail);

        var viewer = new BottomFollowScrollViewer
        {
            HorizontalScrollBarVisibility = extraWidth > 0 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
            Content                       = panel
        };
        window.Content = viewer;
        viewer.UpdateLayout();
        window.UpdateLayout();
        Drain();
        return new Timeline
        {
            Viewer = viewer, Header = header, Tail = tail, HeaderButton = headerButton, Anchor = anchor,
            BottomButton = bottomButton
        };
    }

    private static (BottomFollowScrollViewer Timeline, BottomFollowScrollViewer Reasoning)
        BuildNestedTimeline(Window window)
    {
        var reasoningPanel = new StackPanel();
        reasoningPanel.Children.Add(new Border { Height = 500, Width = 400 });
        for (var i = 0; i < 4; i++)
            reasoningPanel.Children.Add(new Button { Content = $"思考 {i}", Height = 100, Focusable = true, Width = 300 });
        reasoningPanel.Children.Add(new Border { Height = 200, Width = 400 });
        var reasoning = new BottomFollowScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
            Height                        = 300,
            Content                       = reasoningPanel
        };

        var outer = new StackPanel();
        outer.Children.Add(new Border { Height = 700, Width = 500 });
        outer.Children.Add(reasoning);
        outer.Children.Add(new Border { Height = 700, Width = 500 });

        var timeline = new BottomFollowScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
            Content                       = outer
        };
        window.Content = timeline;
        timeline.UpdateLayout();
        window.UpdateLayout();
        Drain();
        return (timeline, reasoning);
    }

    private static void PrependAbove(Window window, Timeline timeline, double delta)
    {
        timeline.Header.Height += delta;
        timeline.Viewer.UpdateLayout();
        window.UpdateLayout();
        Drain();
    }

    private static void AppendBottom(Window window, Timeline timeline, double delta, bool flush = true)
    {
        timeline.Tail.Height = Math.Max(0, timeline.Tail.Height + delta);
        timeline.Viewer.UpdateLayout();
        window.UpdateLayout();
        if (flush) Drain();
    }

    private static void AppendBottomToPanel(Window window, ScrollViewer viewer, double delta)
    {
        if (viewer.Content is not Panel panel || panel.Children[^1] is not Border tail)
            throw new InvalidOperationException("控件结构与本测试预期不符。");
        tail.Height = Math.Max(0, tail.Height + delta);
        viewer.UpdateLayout();
        window.UpdateLayout();
        Drain();
    }

    private static void Wheel(Window window, ScrollViewer viewer, int steps, bool flush = true)
    {
        var presenter = TopPresenter(viewer);
        for (var i = 0; i < Math.Abs(steps); i++)
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, window, default, 0,
                                                           default, KeyModifiers.None,
                                                           new Vector(0, steps > 0 ? 1 : -1)));
            if (flush) Drain();
        }
    }

    private static void Drain() => Dispatcher.UIThread.RunJobs();

    private static void Run(Action<Window> body)
    {
        Session.Value.Dispatch(() =>
        {
            var window = new Window { Width = 640, Height = 640 };
            window.Show();
            try
            {
                body(window);
                return true;
            }
            finally
            {
                window.Content = null;
                window.Close();
                Drain();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    public sealed class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
