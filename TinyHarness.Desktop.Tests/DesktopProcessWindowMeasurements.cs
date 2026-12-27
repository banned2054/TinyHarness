using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;
using NUnit.Framework;
using System.Diagnostics;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.ViewModels;
using static TinyHarness.Desktop.Tests.DesktopProcessWindowTests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopProcessWindowMeasurements
{
    [TestCase(1)]
    [TestCase(20)]
    public Task Measure(int runs) => Run(window =>
    {
        for (var iteration = 0; iteration < 6; iteration++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var samples = new List<double>();
            var peak = 0L;
            var rows = 0;
            var controls = 0;
            var builders = 0;
            var renderers = 0;
            var builds = 0;
            var visits = 0L;
            var error = 0d;
            var first = 0d;
            var stable = 0d;
            var pages = runs == 1 ? 5 : 1;
            for (var page = pages - 1; page >= 0; page--)
            {
                var groups = Enumerable.Range(0, runs).Select(i => Group(page * 400 + i * 100, runs == 1 ? 400 : 100, i)).ToArray();
                var panel = new StackPanel();
                foreach (var group in groups) panel.Children.Add(new ProcessGroupView { DataContext = group });
                var viewer = new BottomFollowScrollViewer { Content = panel };
                window.Content = viewer;
                Layout(window);
                var timer = Stopwatch.StartNew();
                foreach (var group in groups) Expand(group);
                if (page == pages - 1) first = timer.Elapsed.TotalMilliseconds;
                Layout(window);
                if (page == pages - 1) stable = timer.Elapsed.TotalMilliseconds;
                Assert.That(viewer.Offset.Y, Is.EqualTo(viewer.Extent.Height - viewer.Viewport.Height).Within(1));
                var presenters = panel.GetVisualDescendants().OfType<ProcessRowsPresenter>().ToArray();
                Assert.That(presenters.Length, Is.EqualTo(runs));
                Assert.That(presenters.Count(p => p.Created > 0), Is.LessThanOrEqualTo(3));
                var host = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>().First();
                for (var step = 0; step < 40 / pages; step++)
                {
                    timer.Restart();
                    host.RaiseEvent(new PointerWheelEventArgs(host, new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true),
                        window, default, 0, default, KeyModifiers.None, new Vector(0, 5)));
                    Layout(window);
                    samples.Add(timer.Elapsed.TotalMilliseconds);
                    var tree = panel.GetVisualDescendants().OfType<Control>().ToArray();
                    controls = Math.Max(controls, tree.Length);
                    rows = Math.Max(rows, tree.OfType<ProcessRowsPresenter>().Sum(p => p.Mounted));
                    renderers = Math.Max(renderers, tree.OfType<MarkdownRenderer>().Count());
                    builders = Math.Max(builders, groups.Sum(g => g.Items.OfType<MessageItemViewModel>().Count(m => m.HasMarkdownBuilder)));
                    peak = Math.Max(peak, GC.GetTotalMemory(false));
                    if (step != 3) continue;
                    var row = tree.First(c => c is MessageView or ToolActivityView && c.TranslatePoint(default, viewer) is { Y: >= 0 and < 480 });
                    var target = row.TranslatePoint(default, viewer)!.Value.Y;
                    panel.Children.Insert(0, new Border { Height = 73 });
                    Layout(window);
                    error = Math.Max(error, Math.Abs(row.TranslatePoint(default, viewer)!.Value.Y - target));
                }
                builds += groups.Sum(g => g.SegmentBuildCount);
                visits += groups.Sum(g => g.SegmentTraversalCount);
                window.Content = null;
                Layout(window);
            }
            samples.Sort();
            TestContext.Progress.WriteLine($"M5 {runs} flat {iteration} {first:F2} {stable:F2} {samples[19]:F2} {samples[37]:F2} " +
                $"{samples[39]:F2} {error:F2} {peak / 1048576d:F1} {rows} {controls} {renderers} {builders} {builds} {visits} {pages - 1}");
            Assert.That(error, Is.LessThanOrEqualTo(1));
        }
    });
}
