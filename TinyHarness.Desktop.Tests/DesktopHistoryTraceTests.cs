using System.Text.Json;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using NUnit.Framework;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopHistoryTraceTests
{
    [Test]
    public void TimestampIsCapturedBeforeBackgroundWrite()
    {
        using var temp = new TestTempDir();
        var before = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
        using (var trace = HistoryTrace.Open(temp.Root)!)
        {
            trace.Enqueue(new TraceEvent(TraceKind.Scroll));
            var after = Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
            trace.Dispose();
            using var entry = JsonDocument.Parse(File.ReadLines(Directory.GetFiles(temp.Root).Single()).First());
            Assert.That(entry.RootElement.GetProperty("timestamp_ms").GetDouble(), Is.InRange(before, after));
        }
    }

    [Test]
    public void VisualWindowContainsOnlyNumericResidency()
    {
        Assert.That(HistoryTrace.Enabled, Is.False);
        using var temp = new TestTempDir();
        using (var trace = HistoryTrace.Open(temp.Root)!)
            trace.Enqueue(new TraceEvent(TraceKind.VisualWindow, Count: 400, Mounted: 17, Headers: 1,
                                         Renderers: 5, Builders: 4, Created: 40, Removed: 23));
        using var entry = JsonDocument.Parse(File.ReadLines(Directory.GetFiles(temp.Root).Single()).First());
        var root = entry.RootElement;
        Assert.That(root.GetProperty("mounted").GetInt32(), Is.EqualTo(17));
        Assert.That(root.GetProperty("builders").GetInt32(), Is.EqualTo(4));
        Assert.That(root.GetProperty("renderers").GetInt32(), Is.EqualTo(5));
        Assert.That(root.GetProperty("headers").GetInt32(), Is.EqualTo(1));
        Assert.That(root.GetProperty("blocks").GetInt32(), Is.Zero);
    }

    [Test]
    public void IoFailureDoesNotEscapeShutdown()
    {
        var trace = new HistoryTrace(new FailingStream());
        trace.Enqueue(new TraceEvent(TraceKind.Page));
        Assert.DoesNotThrow(trace.Dispose);
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("sensitive error"));

        public override ValueTask DisposeAsync() => ValueTask.FromException(new IOException("sensitive disposal error"));
    }

    [Test]
    public async Task NormalHistoryLoadEmitsAnonymousCorrelatedEvents()
    {
        using var temp = new TestTempDir();
        var store = Path.Combine(temp.Root, "store");
        var output = Path.Combine(temp.Root, "trace");
        Directory.CreateDirectory(store);
        Directory.CreateDirectory(output);
        var id = Guid.NewGuid().ToString("N");
        var session = new ChatSession(id, temp.Root, new SessionModelIdentity("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions));
        using (var writer = await DesktopSessionHistory.TimelineWriterAsync(store, id))
        {
            await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
            var items = Enumerable.Range(0, 220).Select(i => new SessionHistoryItem
            {
                Id = string.Empty, SessionId = id, TurnId = "turn", RunId = "run", Kind = SessionHistoryKind.Final,
                Text = "private message " + i
            }).ToArray();
            foreach (var batch in items.Chunk(100))
                await writer.AppendTimelineAsync(batch.Select(item => new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))).ToArray(), CancellationToken.None);
        }
        HistoryTrace.Initialize(output);
        try
        {
            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), temp.Root, id, store,
                dispatch: action => { action(); return ValueTask.CompletedTask; });
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
            await page.HistoryPumpCompletion;
            using var headless = HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp));
            await headless.Dispatch(async () =>
            {
                var viewer = new BottomFollowScrollViewer { DataContext = page, Content = new Border { Height = 1500 } };
                var window = new Window { Width = 500, Height = 500, Content = viewer };
                window.Show();
                try
                {
                    window.UpdateLayout();
                    viewer.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    viewer.Offset = new Vector(0, 100);
                    await Task.Delay(500);
                    return true;
                }
                finally { window.Close(); }
            }, CancellationToken.None);
        }
        finally { HistoryTrace.Shutdown(); }
        var text = await File.ReadAllTextAsync(Directory.GetFiles(output).Single());
        Assert.That(text, Does.Not.Contain(id).And.Not.Contain(temp.Root).And.Not.Contain("private message"));
        var entries = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var events = entries.Select(d => d.RootElement).ToArray();
            Assert.That(events[^1].GetProperty("count").GetInt32(), Is.Zero);
            Assert.That(events[^1].GetProperty("event").GetString(), Is.EqualTo("Summary"));
            Assert.That(events.All(e => e.TryGetProperty("anchor_error", out _)), Is.True);
            foreach (var kind in new[] { "Selection", "Catalog", "Page", "Projection", "FirstPage", "Fresh", "FirstLayout", "StableLayout", "Scroll" })
                Assert.That(events.Any(e => e.GetProperty("event").GetString() == kind), Is.True, kind);
            Assert.That(events.Where(e => e.GetProperty("event").GetString() is "Page" or "Catalog")
                              .All(e => e.GetProperty("session").GetInt64() > 0 && e.GetProperty("selection").GetInt64() == 1), Is.True);
        }
        finally { foreach (var entry in entries) entry.Dispose(); }
    }

    [Test]
    public void MissingDirectoryDoesNotEnableOrCreateIt()
    {
        using var temp = new TestTempDir();
        var missing = Path.Combine(temp.Root, "missing");
        Assert.That(HistoryTrace.Open(null), Is.Null);
        Assert.That(HistoryTrace.Open(missing), Is.Null);
        Assert.That(Directory.Exists(missing), Is.False);
    }

    [Test]
    public void RunsUseDistinctFilesAndDisposeFlushesFixedFields()
    {
        using var temp = new TestTempDir();
        using (var first = HistoryTrace.Open(temp.Root)!)
        {
            first.Enqueue(new TraceEvent(TraceKind.Page, Session: 7, Selection: 2, Direction: 1,
                                         DurationMs: 2.5, Bytes: 123, Count: 4));
        }
        using (var second = HistoryTrace.Open(temp.Root)!)
            second.Enqueue(new TraceEvent(TraceKind.Layout, Session: 3, Offset: 9, AnchorY: 4, AnchorValid: true));

        var files = Directory.GetFiles(temp.Root, "*.jsonl");
        Assert.That(files, Has.Length.EqualTo(2));
        var documents = files.SelectMany(File.ReadAllLines).Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var page = documents.Single(d => d.RootElement.GetProperty("event").GetString() == "Page").RootElement;
            Assert.That(page.GetProperty("session").GetInt64(), Is.EqualTo(7));
            Assert.That(page.GetProperty("bytes").GetInt64(), Is.EqualTo(123));
            Assert.That(documents.Count(d => d.RootElement.GetProperty("event").GetString() == "Summary"), Is.EqualTo(2));
            Assert.That(string.Join('\n', files.SelectMany(File.ReadAllLines)), Does.Not.Contain(temp.Root));
        }
        finally { foreach (var document in documents) document.Dispose(); }
    }

    [Test]
    public void LimitDropsExcessAndReportsItAtShutdown()
    {
        using var temp = new TestTempDir();
        using (var trace = HistoryTrace.Open(temp.Root)!)
            for (var i = 0; i < 30000; i++) trace.Enqueue(new TraceEvent(TraceKind.Scroll));
        var lines = File.ReadAllLines(Directory.GetFiles(temp.Root).Single());
        Assert.That(lines.Length, Is.LessThanOrEqualTo(20001));
        using var summary = JsonDocument.Parse(lines[^1]);
        Assert.That(summary.RootElement.GetProperty("event").GetString(), Is.EqualTo("Summary"));
        Assert.That(summary.RootElement.GetProperty("count").GetInt32(), Is.GreaterThanOrEqualTo(10000));
    }
}
