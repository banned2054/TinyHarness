using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.ComponentModel;
using System.Windows.Input;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopHistoryFollowFrameTests
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp)));

    [Test]
    public void PrependingPagesKeepsTailAtBottomBeforeDispatcherJobs()
    {
        Session.Value.Dispatch(() =>
        {
            var window = new Window { Width = 640, Height = 640 };
            var panel = new StackPanel();
            var tail = new Border { Height = 120, Width = 500 };
            panel.Children.Add(tail);
            var state = new ViewportState();
            var viewer = new BottomFollowScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
                DataContext = state
            };
            viewer.Bind(BottomFollowScrollViewer.ViewportChangedCommandProperty, new Binding(nameof(ViewportState.Command)));
            window.Content = viewer;
            window.Show();
            try
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                for (var page = 0; page < 5; page++)
                {
                    for (var item = 0; item < 5; item++)
                        panel.Children.Insert(0, new Border { Height = 100, Width = 500 });
                    window.UpdateLayout();
                    var bottom = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                    Assert.That(viewer.Offset.Y, Is.EqualTo(bottom).Within(1), $"page {page}: layout before dispatcher");
                    var tailBottom = tail.TranslatePoint(new Point(0, tail.Bounds.Height), viewer);
                    Assert.That(tailBottom, Is.Not.Null);
                    if (bottom > 0)
                        Assert.That(tailBottom!.Value.Y, Is.EqualTo(viewer.Viewport.Height).Within(1), $"page {page}: tail position");
                    Assert.That(state.Command.LastViewport, Is.Not.Null);
                    Assert.That(state.Command.LastViewport!.OffsetY, Is.EqualTo(bottom).Within(1), $"page {page}: reported offset");
                    Dispatcher.UIThread.RunJobs();
                }
                return true;
            }
            finally
            {
                window.Content = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    [Test]
    public void BoundTimelinePreservesReadingAndRequiresRealBottomToResume()
    {
        Session.Value.Dispatch(() =>
        {
            var window = new Window { Width = 640, Height = 640 };
            var panel = new StackPanel();
            for (var index = 0; index < 30; index++) panel.Children.Add(new Border { Height = 100, Width = 500 });
            var tail = new Border { Height = 100, Width = 500 };
            panel.Children.Add(tail);
            var state = new ViewportState();
            var viewer = new BottomFollowScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
                DataContext = state
            };
            viewer.Bind(BottomFollowScrollViewer.ViewportChangedCommandProperty, new Binding(nameof(ViewportState.Command)));
            viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty, new Binding(nameof(ViewportState.HasLaterHistory)));
            window.Content = viewer;
            window.Show();
            try
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Wheel(window, viewer, 4);
                window.UpdateLayout();
                var anchor = panel.Children.OfType<Control>().First(child =>
                {
                    var y = child.TranslatePoint(default, viewer)?.Y;
                    return y >= 0 && y < viewer.Viewport.Height - 1;
                });
                var before = anchor.TranslatePoint(default, viewer)!.Value.Y;
                panel.Children.Insert(0, new Border { Height = 500, Width = 500 });
                tail.Height += 200;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                Assert.That(anchor.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(before).Within(1));
                Assert.That(viewer.Offset.Y, Is.LessThan(Bottom(viewer) - 1));

                Wheel(window, viewer, -100);
                Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
                tail.Height += 200;
                window.UpdateLayout();
                Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
                Assert.That(tail.TranslatePoint(new Point(0, tail.Bounds.Height), viewer)!.Value.Y,
                            Is.EqualTo(viewer.Viewport.Height).Within(1));

                state.HasLaterHistory = true;
                var localBottom = viewer.Offset.Y;
                tail.Height += 300;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.That(viewer.Offset.Y, Is.EqualTo(localBottom).Within(1));
                Wheel(window, viewer, -100);
                localBottom = viewer.Offset.Y;
                tail.Height += 200;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.That(viewer.Offset.Y, Is.EqualTo(localBottom).Within(1));
                state.HasLaterHistory = false;
                tail.Height += 100;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.That(viewer.Offset.Y, Is.EqualTo(localBottom).Within(1));
                Wheel(window, viewer, -100);
                tail.Height += 100;
                window.UpdateLayout();
                Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
                return true;
            }
            finally
            {
                window.Content = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static double Bottom(ScrollViewer viewer) => Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);

    private static void Wheel(Window window, BottomFollowScrollViewer viewer, int steps)
    {
        var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>()
                              .First(item => item.FindAncestorOfType<BottomFollowScrollViewer>() == viewer);
        for (var index = 0; index < Math.Abs(steps); index++)
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, window, default, 0, default,
                                                           KeyModifiers.None, new Vector(0, steps > 0 ? 1 : -1)));
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class ViewportState : INotifyPropertyChanged
    {
        private bool _hasLaterHistory;
        public ViewportCommand Command { get; } = new();
        public bool HasLaterHistory
        {
            get => _hasLaterHistory;
            set
            {
                _hasLaterHistory = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasLaterHistory)));
            }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class ViewportCommand : ICommand
    {
        public TimelineViewport? LastViewport { get; private set; }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => LastViewport = (TimelineViewport?)parameter;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
