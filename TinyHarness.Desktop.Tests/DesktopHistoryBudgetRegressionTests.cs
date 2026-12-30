using System.Reflection;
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
public sealed class DesktopHistoryBudgetRegressionTests
{
    [Test]
    public void EvictedGroup_ReplaysAllToolFactsAndTruncatedRecords()
    {
        var page = new SessionViewModel(null!, null!, Path.GetTempPath());
        page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 1 };
        var started = Tool("started", 1, "Started", null, false);
        var finished = Tool("finished", 2, "ConfirmedResult", "complete", true);
        var omitted = new SessionHistoryItem
        {
            Id = "omitted", Sequence = 3, SessionId = "session", TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Process, Text = "omitted content"
        };

        page.ApplyHistoryBatch([started, finished, omitted]);
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.TruncatedItemCount, Is.EqualTo(1));
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Single().ResultText, Is.EqualTo("complete"));

        typeof(SessionViewModel).GetMethod("EvictTopLevel", BindingFlags.Instance | BindingFlags.NonPublic)!
                                .Invoke(page, [group]);
        page.TestHistoryBudget = HistoryBudget.Default;
        page.ApplyHistoryBatch([started, finished, omitted]);

        group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Single().ResultText, Is.EqualTo("complete"));
        Assert.That(group.Items.OfType<MessageItemViewModel>().Single().Content, Is.EqualTo("omitted content"));
        Assert.That(group.TruncatedItemCount, Is.Zero);
    }

    [Test]
    public void ToolSettlement_IncreasesResidentBodyAccounting()
    {
        var page = new SessionViewModel(null!, null!, Path.GetTempPath());
        page.ApplyHistory(Tool("started", 1, "Started", null, false));
        var before = page.ResidentBodyBytes;
        page.ApplyHistory(Tool("finished", 2, "ConfirmedResult", new string('x', 3000), true));
        Assert.That(page.ResidentBodyBytes, Is.GreaterThan(before));
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Single().ResidentBodyBytes,
                    Is.EqualTo(page.ResidentBodyBytes));
    }

    [Test]
    public async Task CompletedRun_EnforcesGroupBudgetAndCanReplayAfterEviction()
    {
        var root = Path.Combine(Path.GetTempPath(), "history-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sessionId = Guid.NewGuid().ToString("N");
            var identity = new SessionModelIdentity("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);
            var session = new ChatSession(sessionId, root, identity);
            var turn = new SessionTurn("turn", "question");
            turn.AddRun(new SessionRun("run", sessionId, "turn"));
            session.AddTurn(turn);
            using (var writer = await DesktopSessionHistory.TimelineWriterAsync(root, sessionId))
            {
                await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
                var history = Enumerable.Range(0, 4).Select(index => new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = "turn", RunId = "run",
                    Kind = SessionHistoryKind.Process, Text = $"note {index}"
                });
                await writer.AppendTimelineAsync(history.Select(item => new SessionLogRecord(
                    string.Empty, "history", JsonSerializer.SerializeToElement(
                        item, SessionHistoryJsonContext.Default.SessionHistoryItem))).ToArray(), CancellationToken.None);
            }

            var catalog = await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(root), sessionId, CancellationToken.None);
            Assert.That(catalog, Is.Not.Null);
            var window = await catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                200, SessionHistoryPagingLimits.MaxPageBytes), CancellationToken.None);
            var notes = window.Items.Where(item => item.Kind == SessionHistoryKind.Process).ToArray();
            Assert.That(notes, Has.Length.EqualTo(4));
            var page = new SessionViewModel(null!, null!, root);
            typeof(SessionViewModel).GetField("_catalog", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .SetValue(page, catalog);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 2 };
            page.ApplyLiveEvent(new DesktopEvent("state", "run", "running"));
            foreach (var note in notes) page.ApplyLiveEvent(new DesktopEvent("history", "run", History: note));
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(group.Items, Has.Count.EqualTo(4));

            typeof(SessionViewModel).GetField("_activeRunId", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .SetValue(page, null);
            var settle = (Task)typeof(SessionViewModel).GetMethod("SettleHistoryBudgetAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            await settle;
            Assert.That(group.Items, Has.Count.EqualTo(2));
            Assert.That(group.LogicalItemCount, Is.EqualTo(4));
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(group.HasLaterItems, Is.False);
            Assert.That(group.TruncatedItemCount, Is.Zero, "目录支撑的组按驻留预算淘汰，不记为永久截断。");

            typeof(SessionViewModel).GetMethod("EvictTopLevel", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .Invoke(page, [group]);
            page.TestHistoryBudget = HistoryBudget.Default;
            page.ApplyHistoryBatch(notes);
            group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(group.Items.OfType<MessageItemViewModel>().Select(item => item.Content),
                        Is.EquivalentTo(new[] { "note 0", "note 1", "note 2", "note 3" }));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task PureLiveSession_ReloadsEvictedHistoryFromRealLog()
    {
        var root = Path.Combine(Path.GetTempPath(), "history-live-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sessionId = Guid.NewGuid().ToString("N");
            var identity = new SessionModelIdentity("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);
            var session = new ChatSession(sessionId, root, identity);
            var turn = new SessionTurn("turn", "question");
            turn.AddRun(new SessionRun("run", sessionId, "turn"));
            session.AddTurn(turn);
            using (var writer = await DesktopSessionHistory.TimelineWriterAsync(root, sessionId))
            {
                await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
                var records = Enumerable.Range(0, 30).Select(index => new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = "turn", RunId = "run",
                    Kind = SessionHistoryKind.User, Text = $"live {index}"
                });
                await writer.AppendTimelineAsync(records.Select(item => new SessionLogRecord(
                    string.Empty, "history", JsonSerializer.SerializeToElement(
                        item, SessionHistoryJsonContext.Default.SessionHistoryItem))).ToArray(), CancellationToken.None);
            }

            var catalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(root), sessionId, CancellationToken.None))!;
            var window = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                200, SessionHistoryPagingLimits.MaxPageBytes), CancellationToken.None);
            var live = window.Items.Where(item => item.Text?.StartsWith("live ", StringComparison.Ordinal) == true).ToArray();
            Assert.That(live, Has.Length.EqualTo(30));
            await using var manager = new DesktopSessionManager();
            var page = new SessionViewModel(manager, new DesktopSessionFactory(), root, sessionId, root)
            {
                IsSelected = true,
                TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 10, WindowRecords = 10 }
            };
            page.ApplyLiveEvent(new DesktopEvent("state", "run", "running"));
            foreach (var item in live) page.ApplyLiveEvent(new DesktopEvent("history", "run", History: item));
            Assert.That(page.WindowCoverage.First, Is.Null);
            typeof(SessionViewModel).GetField("_activeRunId", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .SetValue(page, null);
            await (Task)typeof(SessionViewModel).GetMethod("SettleHistoryBudgetAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            Assert.That(page.ResidentRecordCount, Is.LessThanOrEqualTo(10));
            Assert.That(page.HasEarlierHistory, Is.True);
            Assert.That(page.WindowCoverage.First, Is.Not.Null);

            for (var attempt = 0; attempt < 8 && page.HasEarlierHistory; attempt++)
            {
                page.UpdateViewport(new TimelineViewport(400, 0, 5000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "live 0"), Is.True);
            Assert.That(page.HasLaterHistory, Is.True);
            for (var attempt = 0; attempt < 8 && page.HasLaterHistory; attempt++)
            {
                page.UpdateViewport(new TimelineViewport(400, 4600, 5000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "live 29"), Is.True);
            Assert.That(page.HasLaterHistory, Is.False);

            page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 10, WindowRecords = 5 };
            page.ApplyLiveEvent(new DesktopEvent("state", "next-run", "running"));
            page.ApplyLiveEvent(new DesktopEvent("history", "next-run", History: new SessionHistoryItem
            {
                Id = "unpersisted", Sequence = 9999, SessionId = sessionId, TurnId = "next", RunId = "next-run",
                Kind = SessionHistoryKind.User, Text = "pending live"
            }));
            Assert.That(page.ResidentRecordCount, Is.LessThanOrEqualTo(5));
            Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "pending live"), Is.True);
            Assert.That(page.HasEarlierHistory, Is.True);

            var gapPage = new SessionViewModel(manager, new DesktopSessionFactory(), root, sessionId, root)
            {
                IsSelected = true,
                TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 10, WindowRecords = 20 }
            };
            gapPage.ApplyLiveEvent(new DesktopEvent("state", "run", "running"));
            foreach (var item in live.Take(5).Concat(live.TakeLast(5)))
                gapPage.ApplyLiveEvent(new DesktopEvent("history", "run", History: item));
            typeof(SessionViewModel).GetField("_activeRunId", BindingFlags.Instance | BindingFlags.NonPublic)!
                                    .SetValue(gapPage, null);
            await (Task)typeof(SessionViewModel).GetMethod("SettleHistoryBudgetAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(gapPage, null)!;
            var firstTailIndex = window.Items.ToList().FindIndex(item => item.Id == live[25].Id);
            Assert.That(gapPage.WindowCoverage.First,
                        Is.EqualTo((live[25].Sequence, window.RecordIndexes[firstTailIndex])));
            Assert.That(gapPage.HasEarlierHistory, Is.True, "未挂载的中间区间不能被当作已覆盖。");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static SessionHistoryItem Tool(string id, long sequence, string state, string? text, bool succeeded) => new()
    {
        Id = id, Sequence = sequence, SessionId = "session", TurnId = "turn", RunId = "run",
        Kind = SessionHistoryKind.Tool, ToolName = "read_file", InvocationId = "call", State = state,
        Text = text, Succeeded = succeeded
    };
}
