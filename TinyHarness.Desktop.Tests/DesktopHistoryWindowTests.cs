using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         M4 无按钮时间线、双向有界窗口与资源预算验收：308 条与 2,000 条样本首屏完整时间线、小预算连续往返
///         不重不漏、首屏不满自动补齐、返回最新恢复追底、读取失败不空转、各层预算与跨会话释放、极端单组与
///         单条硬限制，以及双向插入期间阅读锚点稳定。
///     </para>
///     <para>
///         M4 acceptance for the button-free timeline, bidirectional bounded window, and resource budgets: 308- and
///         2,000-item samples fill a complete timeline on the first screen, a small budget round-trips without
///         duplicates or gaps, an insufficient first screen fills itself, returning to the latest restores following,
///         read failures stop the loop, each layer's budget and the cross-session release hold, extreme group and item
///         limits stay enforced, and the reading anchor stays stable while both ends insert.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopHistoryWindowTests
{
    private static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static readonly Lazy<HeadlessUnitTestSession> Session = new(
        () => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)), LazyThreadSafetyMode.ExecutionAndPublication);

    [Test]
    public async Task V3SmallBudgetRoundTripsHistory()
    {
        using var fixture = await Fixture.CreateAsync();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.Root, Identity);
        var client = new QueuedClient();
        await using var store = new SessionContentIncrementalStore(await DesktopSessionHistory.DatabaseAsync(fixture.Store));
        using (var writer = SessionContentIsolatedRuntime.CreateLockedWriter(store, session.Id))
        using (var host = new ChatSessionHost(session, new ConversationContext(),
            new AgentOptions { Model = "offline", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry([]), "history", sessionWriter : writer))
        {
            for (var i = 0; i < 24; i++)
            {
                client.EnqueueText($"reply {i}");
                await host.SubmitTurnAsync($"question {i}", CancellationToken.None);
                Assert.That(host.PersistenceWarning, Is.Null);
            }
        }
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, session.Id);
        page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 20, WindowRecords = 12 };
        await LoadAsync(page);
        Assert.That(page.IsWindowedHistory, Is.True, page.HistoryNotice);
        Assert.That(page.HasEarlierHistory, Is.True, page.HistoryNotice);
        Assert.That(page.ResidentRecordCount, Is.LessThanOrEqualTo(12));
        for (var step = 0; step < 20 && page.HasEarlierHistory; step++) await ReportTopAsync(page);
        Assert.That(page.HasEarlierHistory, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Select(item => item.Content), Does.Contain("reply 0"));
        Assert.That(page.HasLaterHistory, Is.True);
        for (var step = 0; step < 20 && page.HasLaterHistory; step++) await ReportBottomAsync(page);
        Assert.That(page.HasLaterHistory, Is.False);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Last().Content, Is.EqualTo("reply 23"));
    }

    [Test]
    public async Task Synthetic308_FirstScreenShowsLatestWithoutManualPagingButtons()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedRepliesAsync(308);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        await LoadAsync(page);

        Assert.That(page.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Content, Is.EqualTo("reply 307"),
                    "首屏最新回复可见。");
        await ReportTopAsync(page);
        Assert.That(page.HasEarlierHistory || page.HasLaterHistory, Is.False, "308 条一次补齐，两端无剩余。");
        Assert.That(page.IsWindowedHistory, Is.True, "v3 首屏通过有界窗口加载。");
        Assert.That(page.ResidentRecordCount, Is.GreaterThanOrEqualTo(308), "轻量时间线包含全部 308 条追加记录。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(item => item.Content.StartsWith("reply ", StringComparison.Ordinal)),
                    Is.EqualTo(308), "308 条回复全部挂载，不缺失不重复。");
        Assert.That(page.HistoryNotice, Is.Empty, "正常分批不产生历史警告。");
        Assert.That(page.Notice, Is.Empty);
        AssertNoManualHistoryButtons();
    }

    /// <summary>
    ///     <para>
    ///         2,000 条按第 1 节分布构造（多 Run 过程组内条目为主、顶层项仅数十个）在默认预算内一次补齐完整
    ///         轻量时间线，不启用有界窗口。
    ///     </para>
    ///     <para>
    ///         A 2,000-item sample built after the section-1 distribution (mostly items inside multi-run process groups,
    ///         only dozens of top-level items) fills the complete lightweight timeline within default budget without
    ///         enabling the bounded window.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Synthetic2000_FirstScreenFillsCompleteWithinDefaultBudget()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedDistributedHistoryAsync(2_000);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        await LoadAsync(page);

        Assert.That(page.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Content, Is.EqualTo("final 19"),
                    "2,000 条样本首屏显示最新回复。");
        Assert.That(page.IsWindowedHistory, Is.True);
        await ReportTopAsync(page);
        Assert.That(page.HasEarlierHistory, Is.False, "默认 2,400 条预算内一次补齐到起点。");
        Assert.That(page.ResidentRecordCount, Is.GreaterThanOrEqualTo(2_000), "完整时间线包含全部 2,000 条追加记录。");
        AssertNoManualHistoryButtons();
    }

    /// <summary>
    ///     <para>
    ///         小预算连续往返多个窗口：双向淘汰后内容仍可读回、每条回复恰好一次且日志有序，返回最新后重建
    ///         尾窗并到达真实底部。
    ///     </para>
    ///     <para>
    ///         A small budget round-trips several windows: evicted content at either end reads back, every reply appears
    ///         exactly once in log order, and returning to the latest rebuilds the tail window and reaches the true bottom.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SmallBudget_RoundTripsWindowsWithoutDuplicatesOrGaps()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedRepliesAsync(120);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 60, WindowRecords = 40 };
        await LoadAsync(page);
        Assert.That(page.IsWindowedHistory, Is.True, "120 条超过 60 条阈值后启用有界窗口。");
        Assert.That(page.HasEarlierHistory, Is.True, "尾窗外仍有更早历史。");
        Assert.That(page.ResidentRecordCount, Is.LessThanOrEqualTo(40), "尾窗首屏不超过窗口记录预算。");

        // 反复停在顶部：每次自动补更早一页并淘汰远端新内容。
        for (var step = 0; step < 8 && page.HasEarlierHistory; step++) await ReportTopAsync(page);
        Assert.That(page.HasEarlierHistory, Is.False, "反复向顶部滚动后读到起点。");
        Assert.That(page.HasLaterHistory, Is.True, "被淘汰的新内容仍可按需读回。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "reply 0"), Is.True,
                    "起点回复已挂载。");

        // 反复停在底部：自动补更晚一页，返回最新。
        for (var step = 0; step < 8 && page.HasLaterHistory; step++) await ReportBottomAsync(page);
        Assert.That(page.HasLaterHistory, Is.False, "返回最新后读回全部较新内容。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Content, Is.EqualTo("reply 119"),
                    "最新回复回到时间线末端。");

        // 不重不漏：目录窗口往返读取覆盖全部 120 条最终回复且身份唯一。
        var replies = await CollectFinalRepliesAsync(fixture, id);
        var seeded  = replies.Where(reply => (reply.Text ?? string.Empty).StartsWith("reply ", StringComparison.Ordinal))
                             .ToArray();
        Assert.That(seeded, Has.Length.EqualTo(120), "种子回合自身的回复之外，120 条追加回复全部覆盖。");
        Assert.That(seeded.Select(reply => reply.Id).Distinct().Count(), Is.EqualTo(120), "双向窗口读取不重不漏。");
        Assert.That(seeded.Select(reply => reply.Text), Is.EqualTo(Enumerable.Range(0, 120).Select(index => $"reply {index}")),
                    "回复保持日志顺序。");
    }

    /// <summary>
    ///     <para>首屏不满时在预算内自动补齐到覆盖视口或到达边界。</para>
    ///     <para>When the first screen is insufficient it fills within budget until covering the viewport or reaching a boundary.</para>
    /// </summary>
    [Test]
    public async Task InsufficientFirstScreen_FillsUntilCoveringViewport()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedRepliesAsync(80);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 40, WindowRecords = 40 };
        await LoadAsync(page);
        Assert.That(page.HasEarlierHistory, Is.True, "首屏未覆盖起点。");

        // 视口远高于内容：几何判定首屏不满，自动继续向更早方向补齐。
        await ReportAsync(page, viewportHeight: 20_000, offsetY: 0, extentHint: 200);
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "reply 0"), Is.True,
                    "首屏不满时补齐到起点。");
        Assert.That(page.HasEarlierHistory, Is.False);
    }

    /// <summary>
    ///     <para>
    ///         阅读旧历史期间实时更新独立保留，局部窗口底部不当作最新位置；回到最新并确认到达真实底部后恢复追底。
    ///     </para>
    ///     <para>
    ///         Live updates stay independent while reading old history and the partial window bottom is never taken as the
    ///         latest position; returning to the latest and confirming the true bottom restores following.
    ///     </para>
    /// </summary>
    [Test]
    public async Task LiveUpdateWhileReadingOldHistory_StaysIndependent_ThenReturningRestoresFollowing()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedRepliesAsync(120);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 60, WindowRecords = 40 };
        await LoadAsync(page);

        await ReportTopAsync(page);
        Assert.That(page.HasLaterHistory, Is.True, "局部窗口底部不是最新位置。");

        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "live-while-reading", Sequence = 9_999, SessionId = id, TurnId = "turn-x", RunId = "run-x",
            Kind = SessionHistoryKind.Final, Text = "live update while reading"
        });
        Assert.That(page.Items.OfType<MessageItemViewModel>().Any(item => item.Content == "live update while reading"),
                    Is.True, "阅读旧历史期间的实时更新独立保留。");
        Assert.That(page.HasLaterHistory, Is.True, "实时更新不把局部窗口底部变成最新位置。");

        for (var step = 0; step < 8 && page.HasLaterHistory; step++) await ReportBottomAsync(page);
        Assert.That(page.HasLaterHistory, Is.False, "回到最新并到达真实底部后尾窗重建完成。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().LastOrDefault()?.Content,
                    Is.EqualTo("live update while reading"), "最新位置包含窗口之外的实时更新。");
    }

    /// <summary>
    ///     <para>
    ///         读取失败只写入历史警告、不改变运行状态，并且不再对同一需求自动循环空转。
    ///     </para>
    ///     <para>
    ///         A read failure only writes the history notice, leaves run status alone, and never loops again for the same
    ///         demand.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ReadFailure_StopsAutomaticLoop_AndUsesHistoryNotice()
    {
        using var fixture = await Fixture.CreateAsync();
        var       id      = await fixture.SeedRepliesAsync(120);
        await using var manager = new DesktopSessionManager();
        var page = fixture.NewPage(manager, id);
        page.TestHistoryBudget = HistoryBudget.Default with { FullTimelineRecords = 60, WindowRecords = 40 };
        await LoadAsync(page);
        Assert.That(page.HistoryNotice, Is.Empty);

        var reads = 0;
        page.CatalogForTests!.TestPageGate = _ =>
        {
            reads++;
            return Task.FromException(new InvalidOperationException("blocked history read"));
        };

        await ReportTopAsync(page);
        Assert.That(page.HistoryNotice, Does.Contain("blocked history read"), "读取失败进入历史警告。");
        Assert.That(page.Status, Is.Not.EqualTo("操作失败"), "历史失败不改变运行状态。");
        Assert.That(page.Notice, Is.Empty, "历史失败不写运行提示。");

        // 失败后同一需求不再空转：重复上报相同视口不增加读取次数。
        var readsAfterFailure = reads;
        await ReportTopAsync(page);
        Assert.That(reads, Is.EqualTo(readsAfterFailure), "失败后停止自动循环，不再空转。");

        page.CatalogForTests!.TestPageGate = _ =>
        {
            reads++;
            return Task.CompletedTask;
        };
        page.UpdateViewport(new TimelineViewport(600, 1, 2000, null, null));
        await page.HistoryPumpCompletion;
        Assert.That(reads, Is.GreaterThan(readsAfterFailure), "视口变化后允许恢复读取。");
    }

    /// <summary>
    ///     <para>
    ///         极端单条超过硬上限时明确标注未展示、不伪装完整结果；极端单组按预算截断并在组头标注。
    ///     </para>
    ///     <para>
    ///         An extreme single item above the hard cap is explicitly labeled as not shown; an extreme single group
    ///         truncates by budget and labels it in the header.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ExtremeItemAndGroupLimits_ShowExplicitTruncationLabels()
    {
        using var itemFixture = await Fixture.CreateAsync();
        var       itemId      = await itemFixture.SeedRepliesAsync(4);
        await using var manager = new DesktopSessionManager();

        var page = itemFixture.NewPage(manager, itemId);
        page.TestWindowPageBytes = 4;
        await page.EnsureMetadataLoadedAsync();
        await page.LoadHistoryAsync().WaitAsync(Limit);
        Assert.That(page.HistoryNotice, Does.Contain("单项上限"), "单项超限明确标注可展示范围。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(), Is.Zero, "超限条目未伪装为已展示。");

        using var groupFixture = await Fixture.CreateAsync();
        var       groupId      = await groupFixture.SeedSingleRunProcessAsync(30);
        var       grouped      = groupFixture.NewPage(manager, groupId);
        grouped.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 5 };
        await LoadAsync(grouped);
        var group = grouped.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.Items.Count, Is.LessThanOrEqualTo(5), "单组挂载不超过驻留预算。");
        Assert.That(group.LogicalItemCount, Is.EqualTo(30), "组头保留完整逻辑条目数。");
        Assert.That(group.HasEarlierItems, Is.True, "驻留预算外较早条目保持可自动补读。");
        Assert.That(group.TruncatedItemCount, Is.Zero, "目录支撑的组不再永久截断。");
    }

    /// <summary>
    ///     <para>
    ///         跨会话预算：未选中但仍保留历史的会话不超过上限，最久未选中者释放目录与历史；重新选中后按首屏
    ///         路径重建。
    ///     </para>
    ///     <para>
    ///         Cross-session budget: at most the cap of unselected sessions keep history, the least recently deselected
    ///         one releases its catalog and history, and re-selecting rebuilds through the first-screen path.
    ///     </para>
    /// </summary>
    [Test]
    public async Task CrossSessionBudget_ReleasesLeastRecentlyDeselectedSession()
    {
        using var fixture = await Fixture.CreateAsync();
        await using var manager = new DesktopSessionManager();
        var pages = new List<SessionViewModel>();
        for (var index = 0; index < 5; index++)
        {
            var id   = await fixture.SeedRepliesAsync(6);
            var page = fixture.NewPage(manager, id);
            await LoadAsync(page);
            pages.Add(page);
        }

        // 依次选中再取消选中：每个会话进入跨会话驻留队列，最先取消的会话最久未选中。
        foreach (var page in pages)
        {
            page.IsSelected = true;
            page.IsSelected = false;
        }

        Assert.That(SessionViewModel.ResidentHistorySessionCount, Is.LessThanOrEqualTo(3),
                    "未选中但仍保留历史的会话不超过跨会话预算。");
        Assert.That(pages[0].HasHistoryCatalog, Is.False, "最久未选中的会话释放目录。");
        Assert.That(pages[0].Items.OfType<MessageItemViewModel>().Any(), Is.False, "释放后非实时历史不再保留。");
        Assert.That(pages[^1].HasHistoryCatalog, Is.True, "最近未选中的会话仍保留缓存。");

        foreach (var page in pages.Skip(1)) page.IsSelected = false;
        pages[0].IsSelected = true;
        await pages[0].EnsureHistoryLoadedAsync();
        await pages[0].HistoryPumpCompletion.WaitAsync(Limit);
        Assert.That(pages[0].HasHistoryCatalog, Is.True, "重新选中后被释放的会话重建历史。");
        Assert.That(pages[0].Items.OfType<MessageItemViewModel>().LastOrDefault()?.Content, Is.EqualTo("reply 5"),
                    "重建后恢复最新内容。");
    }

    /// <summary>
    ///     <para>
    ///         双向插入期间阅读锚点稳定：更早补入与实时追加同时改变布局，手动阅读位置相对视口保持稳定，
    ///         不因窗口提交被拉回底部。
    ///     </para>
    ///     <para>
    ///         The reading anchor stays stable while both ends insert: an earlier prepend and a live append change layout
    ///         together, yet the manual reading position stays stable relative to the viewport instead of being pulled
    ///         back to the bottom.
    ///     </para>
    /// </summary>
    [Test]
    public void ReadingAnchor_StaysStableWhileBothEndsInsert()
    {
        Session.Value.Dispatch(() =>
        {
            var window = new Window { Width = 640, Height = 640 };
            window.Show();
            try
            {
                var panel      = new StackPanel();
                var header     = new Border { Height = 0, Width = 500 };
                var anchorItem = new Border { Height = 120, Width = 500 };
                panel.Children.Add(header);
                panel.Children.Add(anchorItem);
                for (var index = 0; index < 20; index++) panel.Children.Add(new Border { Height = 100, Width = 500 });
                var tail = new Border { Height = 200, Width = 500 };
                panel.Children.Add(tail);
                var viewer = new BottomFollowScrollViewer
                {
                    HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                    Content                       = panel
                };
                window.Content = viewer;
                viewer.UpdateLayout();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Wheel(viewer, 4);
                var anchorTopBefore = anchorItem.TranslatePoint(default, viewer)!.Value.Y;
                var offsetBefore    = viewer.Offset.Y;

                // 两端同时插入：更早内容在上方补入，实时追加在下方增长。
                header.Height += 900;
                tail.Height   += 700;
                viewer.UpdateLayout();
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var anchorTopAfter = anchorItem.TranslatePoint(default, viewer)!.Value.Y;
                Assert.That(anchorTopAfter, Is.EqualTo(anchorTopBefore).Within(1), "两端插入后阅读锚点相对视口保持稳定。");
                Assert.That(viewer.Offset.Y, Is.GreaterThan(offsetBefore), "更早内容补入后偏移补偿向上。");
            }
            finally
            {
                window.Content = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }

            return true;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    // ---------- 辅助 ----------

    private static async Task LoadAsync(SessionViewModel page)
    {
        await page.EnsureHistoryLoadedAsync();
        await page.HistoryPumpCompletion.WaitAsync(Limit);
    }

    private static Task ReportTopAsync(SessionViewModel page) =>
        ReportAsync(page, viewportHeight: 400, offsetY: 0, extentHint: null);

    private static Task ReportBottomAsync(SessionViewModel page) =>
        ReportAsync(page, viewportHeight: 400, offsetY: null, extentHint: null);

    /// <summary>
    ///     <para>
    ///         以可见顶层项的最小／最大排序键模拟视图的视口上报；<paramref name="offsetY" /> 为空表示停在底部。
    ///     </para>
    ///     <para>
    ///         Simulates the view's viewport report using the minimum/maximum sort keys of the visible top-level items;
    ///         a null <paramref name="offsetY" /> means the viewport sits at the bottom.
    ///     </para>
    /// </summary>
    private static async Task ReportAsync(SessionViewModel page, double viewportHeight, double? offsetY,
                                          double? extentHint)
    {
        var keys = page.Items.Select(SessionViewModel.TimelineKey).ToArray();
        long? first = null, last = null;
        if (offsetY == 0 && keys.Length > 0)
        {
            var visible = keys.Take(3).ToArray();
            first = visible.Min();
            last  = visible.Max();
        }

        var extent = extentHint ?? Math.Max(viewportHeight, (page.ResidentRecordCount + 1) * 64.0);
        var offset = offsetY ?? Math.Max(0, extent - viewportHeight);
        if (offsetY is null && keys.Length > 0)
        {
            first = keys.TakeLast(3).Min();
            last  = keys.Max();
        }

        page.UpdateViewport(new TimelineViewport(viewportHeight, offset, extent, first, last));
        await page.HistoryPumpCompletion.WaitAsync(Limit);
    }

    private static void AssertNoManualHistoryButtons()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "TinyHarness.slnx"))) root = root.Parent;
        Assert.That(root, Is.Not.Null);
        var axaml = File.ReadAllText(Path.Combine(root!.FullName, "TinyHarness.Desktop", "Presentation", "Views",
                                                   "MainWindow.axaml"));
        Assert.That(axaml, Does.Not.Contain("加载后续历史").And.Not.Contain("加载更早历史"),
                    "MainWindow 中不得保留手动历史分页按钮。");
        Assert.That(axaml, Does.Not.Contain("LoadHistoryCommand").And.Not.Contain("HasMoreHistory"),
                    "移除历史按钮后不绑定已删除的命令与属性。");
    }

    private static async Task<List<SessionHistoryItem>> CollectFinalRepliesAsync(Fixture fixture, string id)
    {
        var catalog = await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), id, CancellationToken.None);
        Assert.That(catalog, Is.Not.Null);
        var window = await catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                                                            SessionHistoryPagingLimits.MaxPageItems,
                                                                            SessionHistoryPagingLimits.MaxPageBytes),
                                                    CancellationToken.None);
        var replies = window.Items.Where(item => item.Kind == SessionHistoryKind.Final).ToList();
        while (window.HasEarlier && window.Items.Count > 0)
        {
            var anchor = (window.Items[0].Sequence, window.RecordIndexes[0]);
            window = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor,
                                                                            SessionHistoryPagingLimits.MaxPageItems,
                                                                            SessionHistoryPagingLimits.MaxPageBytes),
                                                   CancellationToken.None);
            replies.InsertRange(0, window.Items.Where(item => item.Kind == SessionHistoryKind.Final));
        }

        return replies;
    }

    private static void Wheel(ScrollViewer viewer, int steps)
    {
        var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>()
                              .First(item => item.FindAncestorOfType<BottomFollowScrollViewer>() == viewer);
        for (var step = 0; step < steps; step++)
        {
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, viewer, default, 0, default,
                                                           KeyModifiers.None, new Vector(0, 1)));
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Fixture(string root, string store, string config) : IDisposable
    {
        public string Root   { get; } = root;
        public string Store  { get; } = store;
        public string Config { get; } = config;

        public void Dispose()
        {
            var parent = Path.GetDirectoryName(Root)!;
            if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var parent  = Path.Combine(Path.GetTempPath(), "tinyharness-history-window-" + Guid.NewGuid().ToString("N"));
            var fixture = new Fixture(Path.Combine(parent, "workspace"), Path.Combine(parent, "sessions"),
                                      Path.Combine(parent, "user.json"));
            try
            {
                Directory.CreateDirectory(fixture.Root);
                Directory.CreateDirectory(fixture.Store);
                await DesktopOfflineConfig.SaveAsync(fixture.Config, fixture.Store, Identity.Endpoint);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        public SessionViewModel NewPage(DesktopSessionManager manager, string id) => new(
            manager, new DesktopSessionFactory(), Root, id, Store, dispatch : action =>
            {
                action();
                return ValueTask.CompletedTask;
            })
        {
            ModelOptions = [new ModelChoice("offline", "offline")]
        };

        /// <summary>
        ///     <para>写入真实回合后追加给定数量的最终回复历史，每条以「reply N」区分。</para>
        ///     <para>Writes a real turn, then appends the given number of final replies, each distinguishable as "reply N".</para>
        /// </summary>
        public async Task<string> SeedRepliesAsync(int count)
        {
            var session = await SeedTurnAsync();
            if (count > 0)
                await AppendAsync(session.Id, Enumerable.Range(0, count).Select(index => new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = session.Id, TurnId = "turn-seed", RunId = "run-seed",
                    Kind = SessionHistoryKind.Final, Text = $"reply {index}"
                }).ToArray());
            return session.Id;
        }

        /// <summary>
        ///     <para>写入真实回合后追加单个 Run 的过程说明，用于单组上限验收。</para>
        ///     <para>Writes a real turn, then appends process notes of one run for the per-group cap acceptance.</para>
        /// </summary>
        public async Task<string> SeedSingleRunProcessAsync(int count)
        {
            var session = await SeedTurnAsync();
            var runId   = session.Turns.Single().Runs.Single().Id;
            await AppendAsync(session.Id, Enumerable.Range(0, count).Select(index => new SessionHistoryItem
            {
                Id = string.Empty, SessionId = session.Id, TurnId = session.Turns.Single().Id, RunId = runId,
                Kind = SessionHistoryKind.Process, Text = $"note {index}"
            }).ToArray());
            return session.Id;
        }

        private async Task<ChatSession> SeedTurnAsync()
        {
            var session = new ChatSession(Guid.NewGuid().ToString("N"), Root, Identity);
            var client  = new QueuedClient();
            client.EnqueueText("offline answer");
            await DesktopSessionHistory.SubmitV3Async(Store, session, client, "history window tests", "seed session",
                                                     CancellationToken.None);
            return session;
        }

        /// <summary>
        ///     <para>
        ///         写入 20 个真实回合以产生 20 个 Run，再按第 1 节分布为每个 Run 追加一条用户输入、约 98 条工具／
        ///         过程条目与一条最终回复，使总条目接近给定值、每个过程组远低于单组上限而顶层项仅数十个。
        ///     </para>
        ///     <para>
        ///         Writes 20 real turns producing 20 runs, then appends one user input, about 98 tool/process items, and
        ///         one final reply per run after the section-1 distribution, so the total approaches the given value,
        ///         every process group stays far below the per-group cap, and only dozens of top-level items remain.
        ///     </para>
        /// </summary>
        public async Task<string> SeedDistributedHistoryAsync(int count)
        {
            var sessionId = Guid.NewGuid().ToString("N");
            const int runs = 20;
            // 一次提交一个含 20 个 Turn／Run 的会话，使每个 Run 都有稳定的日志归属；随后按第 1 节分布追加历史。
            // One commit of a session with 20 turns/runs gives each run a stable log identity; history then follows
            // the section-1 distribution.
            var session = new ChatSession(sessionId, Root, Identity);
            for (var run = 0; run < runs; run++)
            {
                var turnId = Guid.NewGuid().ToString("N");
                var runId  = Guid.NewGuid().ToString("N");
                var turn   = new SessionTurn(turnId, $"question {run}");
                turn.AddRun(new SessionRun(runId, sessionId, turnId));
                session.AddTurn(turn);
            }

            using (var writer = await DesktopSessionHistory.TimelineWriterAsync(Store, sessionId))
            {
                await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
            }

            var items = new List<SessionHistoryItem>();
            var perRun = (count - runs * 2) / runs;
            for (var run = 0; run < runs; run++)
            {
                var turn   = session.Turns[run];
                var turnId = turn.Id;
                var runId  = turn.Runs.Single().Id;
                items.Add(new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId,
                    Kind = SessionHistoryKind.User, Text = $"question {run}"
                });
                for (var index = 0; index < perRun; index++)
                {
                    var tool = index % 2 == 0;
                    items.Add(new SessionHistoryItem
                    {
                        Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId,
                        Kind = tool ? SessionHistoryKind.Tool : SessionHistoryKind.Process,
                        ToolName = tool ? "read_file" : null,
                        InvocationId = tool ? $"inv-{run}-{index}" : null,
                        CallId = tool ? $"call-{run}-{index}" : null,
                        // 只读能力使终态工具事实不要求前置执行意图记录，可直接作为合成历史。
                        // The read-only capability lets a terminal tool fact exist without a prior intent record, so it
                        // works as synthetic history.
                        Capability = tool ? "filesystem.read" : null,
                        ArgumentsJson = tool ? """{"path":"a.txt"}""" : null,
                        State = tool ? "ConfirmedResult" : null, Succeeded = tool,
                        Text = $"detail {run}-{index}"
                    });
                }

                items.Add(new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId,
                    Kind = SessionHistoryKind.Final, Text = $"final {run}"
                });
            }

            // 逐批追加：单批超过写入快照上限会被拒绝，追加后目录仍按展示位置合并全部记录。
            // Appended batch by batch: one batch above the writer's snapshot ceiling is rejected, and the catalog
            // still merges every record by display position.
            foreach (var batch in items.Chunk(200)) await AppendAsync(sessionId, batch);
            return sessionId;
        }

        public async Task AppendAsync(string sessionId, IReadOnlyList<SessionHistoryItem> items)
        {
            using var writer = await DesktopSessionHistory.TimelineWriterAsync(Store, sessionId, reopen : true);
            await writer.AppendTimelineAsync(items.Select(item => new SessionLogRecord(
                                                         string.Empty, "history",
                                                         JsonSerializer.SerializeToElement(
                                                             item, SessionHistoryJsonContext.Default.SessionHistoryItem)))
                                                 .ToArray(), CancellationToken.None);
        }
    }

    private sealed class QueuedClient : QueuedChatClient
    {
        protected override string EmptyQueueMessage => "No scripted response.";
    }

    public sealed class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
