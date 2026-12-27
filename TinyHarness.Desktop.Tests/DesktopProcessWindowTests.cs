using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopProcessWindowTests
{
    internal static Task Run(Action<Window> body) => DesktopCollapsedVisualTreeTests.Run(window =>
    {
        window.Width = 800;
        body(window);
    });

    internal static void Layout(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    internal static ProcessGroupItemViewModel Group(int first, int count, int run)
    {
        var group = new ProcessGroupItemViewModel(first, $"run-{run}", "model", false);
        for (var i = first; i < first + count; i++)
        {
            if (i % 100 < 90)
            {
                var tool = new ToolActivityItemViewModel(new ToolActivity(i, $"call-{i}", "read_file", "{}",
                    ToolActivityStatus.Succeeded, "result", null, DateTimeOffset.UnixEpoch));
                if (i % 41 == 0) tool.ToggleDetailsCommand.Execute(null);
                group.Items.Add(tool);
            }
            else
            {
                var body = i % 100 == 99 ? string.Concat(Enumerable.Repeat("**Markdown** text ", 120)) : $"text {i}";
                group.Items.Add(new MessageItemViewModel(new ConversationMessage(i, $"m-{i}", MessageRole.Assistant,
                    body, DateTimeOffset.UnixEpoch)));
            }
        }
        return group;
    }

    internal static void Expand(ProcessGroupItemViewModel group)
    {
        group.ToggleCommand.Execute(null);
        foreach (var segment in group.SegmentedItems.OfType<ProcessSegmentItemViewModel>())
            if (segment.HasMultipleItems && !segment.IsExpanded) segment.ToggleCommand.Execute(null);
    }

    [Test]
    public Task ActiveGroupBoundsMeasurementsDuringScrollWithoutCollectionChanges() => Run(window =>
    {
        var group = new ProcessGroupItemViewModel(1, "active", "model", true);
        for (var i = 0; i < 920; i++)
            group.Items.Add(new ToolActivityItemViewModel(new ToolActivity(i + 2, $"active-{i}", "read_file", "{}",
                ToolActivityStatus.Succeeded, "ok", null, DateTimeOffset.UnixEpoch)));
        if (!group.IsExpanded) group.ToggleCommand.Execute(null);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        if (!segment.IsExpanded) segment.ToggleCommand.Execute(null);

        var viewer = new BottomFollowScrollViewer { Content = new ProcessGroupView { DataContext = group } };
        window.Content = viewer;
        Layout(window);
        var presenter = viewer.GetVisualDescendants().OfType<ProcessRowsPresenter>().Single();
        var host = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        var peak = 0;
        foreach (var direction in new[] { 1, -1, 1, -1 })
        {
            for (var step = 0; step < 400; step++)
            {
                var before = viewer.Offset.Y;
                var row = presenter.GetVisualDescendants().OfType<ToolActivityView>()
                    .First(c => c.TranslatePoint(default, viewer) is { Y: >= 0 and < 480 });
                var y = row.TranslatePoint(default, viewer)!.Value.Y;
                var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                host.RaiseEvent(new PointerWheelEventArgs(host, pointer, window, default, 0, default,
                    KeyModifiers.None, new Vector(0, direction * 4)));
                var expected = y + before - viewer.Offset.Y;
                Layout(window);
                Assert.That(presenter.CachedHeightCount, Is.LessThanOrEqualTo(800));
                peak = Math.Max(peak, presenter.CachedHeightCount);
                if (direction > 0 ? viewer.Offset.Y <= 1 : viewer.Offset.Y >= viewer.Extent.Height - viewer.Viewport.Height - 1)
                    break;
                Assert.That(row.IsAttachedToVisualTree(), Is.True);
                Assert.That(row.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(expected).Within(1));
            }
            Assert.That(viewer.Offset.Y, Is.EqualTo(direction > 0 ? 0 : viewer.Extent.Height - viewer.Viewport.Height).Within(1));
            Assert.That(presenter.CachedHeightCount, Is.EqualTo(800));
        }
        Assert.That(peak, Is.EqualTo(800));
        Assert.That(group.Items.Count, Is.EqualTo(920));
    });

    [Test]
    public Task LargeSegment() => Run(window =>
    {
        var group = Group(0, 400, 0);
        foreach (var message in group.Items.OfType<MessageItemViewModel>().ToArray()) group.Items.Remove(message);
        var viewer = new ScrollViewer { Content = new ProcessGroupView { DataContext = group } };
        window.Content = viewer;
        Expand(group);
        Layout(window);
        Assert.That(group.SegmentedItems.Count, Is.EqualTo(1));
        var keys = new HashSet<long>();
        for (var i = 0; i < 100; i++)
        {
            var rows = viewer.GetVisualDescendants().OfType<ToolActivityView>().ToArray();
            Assert.That(rows.Length, Is.LessThan(150));
            keys.UnionWith(rows.Select(r => ((ToolActivityItemViewModel)r.DataContext!).Seq));
            if (viewer.Offset.Y >= viewer.Extent.Height - viewer.Viewport.Height - 1) break;
            viewer.Offset += new Vector(0, 400);
            Layout(window);
        }
        Assert.That(keys.Count, Is.EqualTo(360));

        // 全部行已经实际测量，直接比较组高及尾行位置，不使用窗口内部的估高修正。
        var view = (ProcessGroupView)viewer.Content!;
        var height = view.Bounds.Height;
        var last = viewer.GetVisualDescendants().OfType<ToolActivityView>().Last();
        var y = last.TranslatePoint(default, viewer)!.Value.Y;
        Assert.That(y, Is.InRange(0d, viewer.Viewport.Height));
        viewer.Offset = default;
        Layout(window);
        Assert.That(last.IsAttachedToVisualTree(), Is.False);
        viewer.Offset = new Vector(0, viewer.Extent.Height - viewer.Viewport.Height);
        Layout(window);
        var rebound = viewer.GetVisualDescendants().OfType<ToolActivityView>()
            .Single(row => ReferenceEquals(row.DataContext, group.Items[^1]));
        Assert.That(view.Bounds.Height, Is.EqualTo(height).Within(1));
        Assert.That(rebound.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(y).Within(1));
    });

    [TestCase(1)]
    [TestCase(20)]
    public Task EveryResidentPageIsReachable(int runs) => Run(window =>
    {
        var seen = new HashSet<long>();
        var size = runs == 1 ? 400 : 100;
        for (var first = 0; first < 2000; first += size)
        {
            var group = Group(first, size, runs == 1 ? 0 : first / size);
            var viewer = new ScrollViewer { Content = new ProcessGroupView { DataContext = group } };
            window.Content = viewer;
            Expand(group);
            Layout(window);
            var presenter = viewer.GetVisualDescendants().OfType<ProcessRowsPresenter>().Single();
            for (var step = 0; step < 300; step++)
            {
                var keys = presenter.GetVisualDescendants().Where(c => c is ToolActivityView or MessageView)
                    .Cast<Control>().Select(c => ((ConversationItemViewModel)c.DataContext!).Seq).ToArray();
                Assert.That(keys, Is.Unique);
                seen.UnionWith(keys);
                Assert.That(presenter.Mounted, Is.LessThan(size));
                Assert.That(group.Items.Count, Is.EqualTo(size));
                if (viewer.Offset.Y >= viewer.Extent.Height - viewer.Viewport.Height - 1) break;
                viewer.Offset += new Vector(0, 360);
                Layout(window);
            }
        }
        Assert.That(seen, Is.EquivalentTo(Enumerable.Range(0, 2000).Select(i => (long)i)));
    });

    [Test]
    public Task RepeatedExpansionAndRoundTripsReleaseRows() => Run(window =>
    {
        var group = Group(0, 400, 0);
        var viewer = new ScrollViewer { Content = new ProcessGroupView { DataContext = group } };
        window.Content = viewer;
        for (var cycle = 0; cycle < 10; cycle++)
        {
            Expand(group);
            Layout(window);
            var presenter = viewer.GetVisualDescendants().OfType<ProcessRowsPresenter>().Single();
            if (cycle < 3)
            {
                foreach (var direction in new[] { 1, -1 })
                {
                    for (var i = 0; i < 300; i++)
                    {
                        viewer.Offset += new Vector(0, direction * 420);
                        Layout(window);
                        Assert.That(presenter.Mounted, Is.LessThan(100));
                        Assert.That(presenter.Created - presenter.Removed, Is.EqualTo(presenter.Mounted));
                        if (direction > 0 ? viewer.Offset.Y >= viewer.Extent.Height - viewer.Viewport.Height - 1
                                          : viewer.Offset.Y <= 1) break;
                    }
                }
            }
            group.ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(presenter.Mounted, Is.Zero);
            Assert.That(group.Items.OfType<MessageItemViewModel>().Any(m => m.HasMarkdownBuilder), Is.False);
        }
    });
}
