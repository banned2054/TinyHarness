using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
[NonParallelizable]
public sealed class DesktopHistoryViewportDemandTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    [Test]
    public async Task OverlappingPrefetch_StopsAndReversesOnlyWhenReadingDirectionChanges()
    {
        using var data = await Data.CreateAsync();
        var page = data.Page;
        var reads = 0;
        page.CatalogForTests!.TestPageGate = _ =>
        {
            if (++reads > 20) throw new InvalidOperationException("prefetch loop");
            return Task.CompletedTask;
        };

        await ReportAsync(page, new TimelineViewport(400, 0, 1500, null, null));
        Assert.That(page.HasLaterHistory, Is.True);
        Assert.That(page.HistoryNotice, Is.Empty);
        var first = page.WindowCoverage.First;
        var settledReads = reads;

        // 布局变化仍处于双端预取区，不应把刚淘汰的一端重新读回。
        await ReportAsync(page, new TimelineViewport(400, 1, 1501, null, null));
        Assert.That(reads, Is.EqualTo(settledReads));
        Assert.That(page.WindowCoverage.First, Is.EqualTo(first));

        // 相同布局中的偏移变化代表用户转向，可读回较新历史。
        await ReportAsync(page, new TimelineViewport(400, 300, 1501, null, null));
        Assert.That(reads, Is.GreaterThan(settledReads));
        Assert.That(page.WindowCoverage.First, Is.Not.EqualTo(first));
        Assert.That(page.HistoryNotice, Is.Empty);
    }

    [Test]
    public async Task DirectionChangesWhileReadIsInFlight_PumpUsesLatestViewport()
    {
        using var data = await Data.CreateAsync();
        var page = data.Page;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        page.CatalogForTests!.TestPageGate = async token =>
        {
            if (++reads > 20) throw new InvalidOperationException("prefetch loop");
            if (reads != 1) return;
            started.TrySetResult();
            await release.Task.WaitAsync(token);
        };

        page.UpdateViewport(new TimelineViewport(400, 0, 1500, null, null));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        page.UpdateViewport(new TimelineViewport(400, 300, 1500, null, null));
        release.TrySetResult();
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(reads, Is.GreaterThanOrEqualTo(2));
        Assert.That(page.HasLaterHistory, Is.False);
        Assert.That(page.HistoryNotice, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UncoveredViewport_FillsAndAllowsReverseWithVisibleKeys(bool sameFirstKey)
    {
        using var data = await Data.CreateAsync();
        var page = data.Page;
        await ReportAsync(page, new TimelineViewport(20_000, 0, 200, null, null));
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.HasLaterHistory, Is.True);

        var keys = page.Items.Select(SessionViewModel.TimelineKey).Distinct().Order().ToArray();
        await ReportAsync(page, new TimelineViewport(400, 0, 1500, keys[0], keys[2]));
        var last = page.WindowCoverage.Last;
        await ReportAsync(page, new TimelineViewport(400, 100, 1500, sameFirstKey ? keys[0] : keys[1], keys[3]));
        Assert.That(page.WindowCoverage.Last, Is.Not.EqualTo(last));
        Assert.That(page.HistoryNotice, Is.Empty);
    }

    [Test]
    public async Task FailedRead_RetriesOnViewportChange_AndClearsFailureNotice()
    {
        using var data = await Data.CreateAsync();
        var page = data.Page;
        var reads = 0;
        page.CatalogForTests!.TestPageGate = _ =>
        {
            reads++;
            throw new InvalidOperationException("blocked history read");
        };
        var viewport = new TimelineViewport(400, 0, 3000, null, null);
        await ReportAsync(page, viewport);
        Assert.That(page.HistoryNotice, Does.Contain("blocked history read"));
        var failedReads = reads;
        await ReportAsync(page, viewport);
        Assert.That(reads, Is.EqualTo(failedReads));

        page.CatalogForTests.TestPageGate = _ =>
        {
            reads++;
            return Task.CompletedTask;
        };
        await ReportAsync(page, viewport with { OffsetY = 1 });
        Assert.That(reads, Is.GreaterThan(failedReads));
        Assert.That(page.HistoryNotice, Is.Empty);
        Assert.That(page.Notice, Is.Empty);
    }

    private static async Task ReportAsync(SessionViewModel page, TimelineViewport viewport)
    {
        page.UpdateViewport(viewport);
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class Data(string root, DesktopSessionManager manager, SessionViewModel page) : IDisposable
    {
        public SessionViewModel Page { get; } = page;

        public static async Task<Data> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "history-demand-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var store = Path.Combine(root, "sessions");
            Directory.CreateDirectory(store);
            var session = new ChatSession(Guid.NewGuid().ToString("N"), root, Identity);
            using (var writer = new SessionStoreWriter(store, session.Id))
            {
                await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
                var items = Enumerable.Range(0, 120).Select(index => new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = session.Id, TurnId = "turn-seed", RunId = "run-seed",
                    Kind = SessionHistoryKind.Final, Text = $"reply {index}"
                });
                await writer.AppendRecordsAsync(items.Select(item => new SessionLogRecord(
                    string.Empty, "history", JsonSerializer.SerializeToElement(
                        item, SessionHistoryJsonContext.Default.SessionHistoryItem))).ToArray(), CancellationToken.None);
            }

            var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), root, session.Id, store,
                dispatch: action => { action(); return ValueTask.CompletedTask; })
            {
                UseLegacyCatalogForTests = true,
                ModelOptions = [new ModelChoice("offline", "offline")],
                TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 40, WindowRecords = 20 }
            };
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            return new Data(root, manager, page);
        }

        public void Dispose()
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Directory.Delete(root, recursive: true);
        }
    }
}
