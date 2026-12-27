using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using NUnit.Framework;
using SkiaSharp;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.ViewModels;
using static TinyHarness.Desktop.Tests.DesktopProcessWindowTests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopVariableHeightAnchorTests
{
    [TestCase(false)]
    [TestCase(true)]
    public Task ReflowAndDecodedImageRespectIntent(bool follow) => DesktopCollapsedVisualTreeTests.RunAsync(async window =>
    {
        var stream = MessageItemViewModel.CreateStreaming();
        stream.AppendText("**heading**");
        var markdown = new MessageView { DataContext = stream };
        var image = new Border { Height = 0 };
        var panel = new StackPanel { Children = { markdown, image } };
        foreach (var item in Group(90, 9, 0).Items)
            panel.Children.Add(new MessageView { DataContext = item, MinHeight = 90 });

        var viewer = new BottomFollowScrollViewer { Content = panel };
        var sidebar = new Border { Width = 180 };
        DockPanel.SetDock(sidebar, Dock.Left);
        window.Content = new DockPanel { Children = { sidebar, viewer } };
        Layout(window);
        if (!follow) Wheel(window, viewer);
        Layout(window);
        var row = panel.Children.OfType<MessageView>().First(c => c.TranslatePoint(default, viewer) is { Y: >= 0 and < 480 });
        var target = row.TranslatePoint(default, viewer)!.Value.Y;
        void Check()
        {
            Layout(window);
            Assert.That(row.IsAttachedToVisualTree(), Is.True);
            if (follow) Assert.That(viewer.Offset.Y, Is.EqualTo(viewer.Extent.Height - viewer.Viewport.Height).Within(1));
            else Assert.That(row.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(target).Within(1));
        }

        var initial = markdown.Bounds.Height;
        stream.AppendText(string.Concat(Enumerable.Repeat("\n\n* **wrapped** body of Markdown", 12)));
        var timeout = System.Diagnostics.Stopwatch.StartNew();
        while (markdown.Bounds.Height <= initial && timeout.Elapsed < TimeSpan.FromSeconds(3))
        {
            Thread.Sleep(10);
            Layout(window);
        }
        Check();
        Assert.That(markdown.Bounds.Height, Is.GreaterThan(initial));
        sidebar.IsVisible = false;
        Check();
        foreach (var width in new[] { 510, 640, 460, 710 })
        {
            window.Width = width;
            Check();
        }
        foreach (var scale in new[] { 1.25, 1.5, 1.0 })
        {
            window.SetRenderScaling(scale);
            Check();
        }

        var decode = Task.Run(() =>
        {
            using var bitmap = SKBitmap.Decode(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            return bitmap.Height * 120d / bitmap.Width;
        });
        panel.Children.Insert(0, new Border { Height = 115 });
        image.Height = await decode;
        stream.AppendText("\n\nmore");
        Check();

        for (var i = 0; i < 10; i++)
        {
            Thread.Sleep(10);
            Check();
        }
        var before = viewer.Offset.Y;
        panel.Children.Add(new Border { Height = 150 });
        Wheel(window, viewer);
        Layout(window);
        Assert.That(viewer.Offset.Y, Is.LessThan(before));
        var manual = viewer.Offset.Y;
        panel.Children.Add(new Border { Height = 160 });
        Layout(window);
        Assert.That(viewer.Offset.Y, Is.EqualTo(manual).Within(1));
    });

    [TestCase(false)]
    [TestCase(true)]
    public Task JumpWhileDecoding(bool follow) => DesktopCollapsedVisualTreeTests.RunAsync(async window =>
    {
        var group = Group(0, 390, 0);
        Expand(group);
        var viewer = new BottomFollowScrollViewer { Content = new ProcessGroupView { DataContext = group } };
        window.Content = viewer;
        Layout(window);
        var thumb = viewer.GetVisualDescendants().OfType<ScrollBar>()
            .Single(b => b.Orientation == Orientation.Vertical && b.TemplatedParent == viewer)
            .GetVisualDescendants().OfType<Thumb>().Single();
        Control Visible() => viewer.GetVisualDescendants().OfType<Control>()
            .First(c => c is ToolActivityView or MessageView && c.TranslatePoint(default, viewer) is { Y: >= 0 and < 480 });
        void Drag(double distance)
        {
            thumb.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragDeltaEvent, Vector = new Vector(0, distance) });
            Layout(window);
        }

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decode = Task.Run(async () =>
        {
            await release.Task;
            using var bitmap = SKBitmap.Decode(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="));
            return bitmap.Height * 80d / bitmap.Width;
        });
        var tail = Visible();
        var bottom = viewer.Offset.Y;
        Drag(-240);
        var middle = Visible();
        Assert.That(tail.IsAttachedToVisualTree(), Is.False);
        Assert.That(viewer.Offset.Y, Is.LessThan(bottom - 1500));
        var offset = viewer.Offset.Y;
        Drag(follow ? 600 : 130);
        Assert.That(viewer.Offset.Y, Is.GreaterThan(offset + 1000));
        Assert.That(middle.IsAttachedToVisualTree(), Is.False);
        var anchor = Visible();
        var key = BottomFollowScrollViewer.StableAnchorKey(anchor.DataContext);
        var y = anchor.TranslatePoint(default, viewer)!.Value.Y;
        window.Width = 530;
        window.SetRenderScaling(1.25);
        Layout(window);
        var previous = viewer.GetVisualDescendants().OfType<Control>()
            .Last(c => c is ToolActivityView or MessageView && c.TranslatePoint(default, viewer) is { Y: < 0 });
        release.SetResult();
        previous.MinHeight = previous.Bounds.Height + await decode;
        Layout(window);
        if (follow)
            Assert.That(viewer.Offset.Y, Is.EqualTo(viewer.Extent.Height - viewer.Viewport.Height).Within(1));
        else
        {
            var restored = viewer.GetVisualDescendants().OfType<Control>().Single(c =>
                c is ToolActivityView or MessageView && BottomFollowScrollViewer.StableAnchorKey(c.DataContext) == key);
            Assert.That(restored.TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(y).Within(1));
        }
    });

    [TestCase(false)]
    [TestCase(true)]
    public Task SingleSegmentRestoresChildKey(bool reasoning) => Run(window =>
    {
        var group = Group(0, 90, 0);
        group.Items.Add(new MessageItemViewModel(new ConversationMessage(100, "boundary", MessageRole.Assistant,
            "boundary", DateTimeOffset.UnixEpoch)));
        ConversationItemViewModel child = reasoning
            ? new MessageItemViewModel(new ConversationMessage(101, "thought", MessageRole.Assistant, "",
                DateTimeOffset.UnixEpoch, Reasoning: "thinking"))
            : new ToolActivityItemViewModel(new ToolActivity(101, "single", "read_file", "{}", ToolActivityStatus.Succeeded,
                "ok", null, DateTimeOffset.UnixEpoch));
        group.Items.Add(child);
        Expand(group);
        var viewer = new BottomFollowScrollViewer { Content = new StackPanel
        {
            Children = { new ProcessGroupView { DataContext = group }, new Border { Height = 500 } }
        }};
        window.Content = viewer;
        Layout(window);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Last();
        var single = segment.SingleItem!;
        var key = BottomFollowScrollViewer.StableAnchorKey(single)!;
        Assert.That(BottomFollowScrollViewer.StableAnchorKey(segment), Is.EqualTo(key));
        Control Row() => viewer.GetVisualDescendants().OfType<Control>()
            .Single(c => c is ToolActivityView or MessageView && ReferenceEquals(c.DataContext, single));
        var tail = (Border)((StackPanel)viewer.Content!).Children[^1];
        tail.Height += Row().TranslatePoint(default, viewer)!.Value.Y + 145;
        Layout(window);
        Wheel(window, viewer);
        Layout(window);
        var original = Row();
        Assert.That(viewer.ReadingPosition(group.RunId)?.Key, Is.EqualTo(key));
        var y = original.TranslatePoint(default, viewer)!.Value.Y;
        Assert.That(y, Is.InRange(0d, 480d));
        group.ToggleCommand.Execute(null);
        Layout(window);
        Assert.That(original.IsAttachedToVisualTree(), Is.False);
        window.Width = 560;
        group.ToggleCommand.Execute(null);
        Layout(window);
        Assert.That(viewer.ReadingPosition(group.RunId)?.Key, Is.EqualTo(key));
        Assert.That(Row().TranslatePoint(default, viewer)!.Value.Y, Is.EqualTo(y).Within(1));
    });

    private static void Wheel(Window window, BottomFollowScrollViewer viewer)
    {
        var host = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
        host.RaiseEvent(new PointerWheelEventArgs(host, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true),
                                                 window, default, 0, default, KeyModifiers.None, new Vector(0, 3)));
    }
}
