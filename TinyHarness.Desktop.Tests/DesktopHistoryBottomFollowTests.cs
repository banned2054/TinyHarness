using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.ComponentModel;
using System.Xml.Linq;
using TinyHarness.Desktop.Presentation.Views.Conversation;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopHistoryBottomFollowTests
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp)));

    [Test]
    public void LocalBottomDoesNotFollowAndRealBottomRestoresFollowing()
    {
        Run((window, viewer, tail, state) =>
        {
            state.HasLaterHistory = true;
            Assert.That(viewer.HasLaterHistory, Is.True, "绑定传递局部窗口状态。");
            Wheel(window, viewer, -2);
            var localBottom = viewer.Offset.Y;
            Grow(window, viewer, tail, 300);
            Assert.That(viewer.Offset.Y, Is.EqualTo(localBottom).Within(1), "局部底部向下滚后，新增内容不能拉走阅读位置。");

            Wheel(window, viewer, -30);
            var nextBottom = viewer.Offset.Y;
            Grow(window, viewer, tail, 200);
            Assert.That(viewer.Offset.Y, Is.EqualTo(nextBottom).Within(1), "多次到达局部底部仍不能开启追底。");

            state.HasLaterHistory = false;
            Grow(window, viewer, tail, 100);
            Assert.That(viewer.Offset.Y, Is.EqualTo(nextBottom).Within(1), "载入真实尾部本身不会夺走阅读位置。");
            Wheel(window, viewer, -30);
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
            Grow(window, viewer, tail, 300);
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1), "用户回到真实尾部后恢复追底。");
        });
    }

    [Test]
    public void LaterHistoryCancelsQueuedFollow()
    {
        Run((window, viewer, tail, state) =>
        {
            var before = viewer.Offset.Y;
            tail.Height += 300;
            viewer.UpdateLayout();
            window.UpdateLayout();
            state.HasLaterHistory = true;
            Dispatcher.UIThread.RunJobs();
            Assert.That(viewer.Offset.Y, Is.EqualTo(before).Within(1), "局部窗口出现后，已经排队的追底也必须取消。");
        });
    }

    [Test]
    public void SwitchingFromPartialHistoryToNewSessionStartsFollowing()
    {
        Run((window, viewer, tail, state) =>
        {
            state.HasLaterHistory = true;
            Grow(window, viewer, tail, 300);
            viewer.DataContext = new HistoryState();
            Dispatcher.UIThread.RunJobs();
            Assert.That(viewer.HasLaterHistory, Is.False);
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1), "切换到真实尾部的会话应重新初始化追底。");
            Grow(window, viewer, tail, 200);
            Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
        });
    }

    [Test]
    public void SwitchingBetweenPartialWindowsKeepsFollowingDisabled()
    {
        Run((window, viewer, tail, state) =>
        {
            state.HasLaterHistory = true;
            viewer.DataContext = new HistoryState { HasLaterHistory = true };
            Dispatcher.UIThread.RunJobs();
            var before = viewer.Offset.Y;
            Grow(window, viewer, tail, 200);
            Assert.That(viewer.Offset.Y, Is.EqualTo(before).Within(1));
            ((HistoryState)viewer.DataContext!).HasLaterHistory = false;
            Grow(window, viewer, tail, 200);
            Assert.That(viewer.Offset.Y, Is.EqualTo(before).Within(1), "读到真实尾部时仍须由用户返回底部。");
        });
    }

    [Test]
    public void MainWindowBindsLaterHistoryToTimeline()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TinyHarness.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        XNamespace conversation = "using:TinyHarness.Desktop.Presentation.Views.Conversation";
        var viewer = XDocument.Load(Path.Combine(root!.FullName, "TinyHarness.Desktop", "Presentation", "Views", "MainWindow.axaml"))
                              .Descendants(conversation + nameof(BottomFollowScrollViewer)).Single();
        Assert.That((string?)viewer.Attribute("HasLaterHistory"), Is.EqualTo("{Binding HasLaterHistory}"));
    }

    private static double Bottom(ScrollViewer viewer) => Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);

    private static void Grow(Window window, BottomFollowScrollViewer viewer, Border tail, double amount)
    {
        tail.Height += amount;
        viewer.UpdateLayout();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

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

    private static void Run(Action<Window, BottomFollowScrollViewer, Border, HistoryState> body)
    {
        Session.Value.Dispatch(() =>
        {
            var window = new Window { Width = 640, Height = 640 };
            var panel = new StackPanel();
            for (var index = 0; index < 15; index++) panel.Children.Add(new Border { Height = 100, Width = 500 });
            var tail = new Border { Height = 200, Width = 500 };
            panel.Children.Add(tail);
            var state = new HistoryState();
            var viewer = new BottomFollowScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = panel,
                DataContext = state
            };
            viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty, new Binding(nameof(HistoryState.HasLaterHistory)));
            window.Content = viewer;
            window.Show();
            try
            {
                viewer.UpdateLayout();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                Assert.That(viewer.Offset.Y, Is.EqualTo(Bottom(viewer)).Within(1));
                body(window, viewer, tail, state);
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

    private sealed class HistoryState : INotifyPropertyChanged
    {
        private bool _hasLaterHistory;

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
}
