using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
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
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>R4-A 组内双向分页、驻留预算、淘汰重读、实时保护与滚动锚点验收测试。</para>
///     <para>R4-A acceptance tests for in-group bidirectional paging, residency budgets, eviction reload, live protection, and scroll anchoring.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopLongRunGroupPagingTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

    private static readonly SessionModelIdentity Model =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    private static readonly Lazy<HeadlessUnitTestSession> HeadlessSession = new(
        () => HeadlessUnitTestSession.StartNew(typeof(DesktopBottomFollowTests.HeadlessApp)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    ///     <para>
    ///         用小预算（50 项与 100 项）对 874 条持久化长 Run 反复双向淘汰遍历，按显示 ID 正反核对全部 874 条
    ///         无遗漏、无重复、有序，并核对全部 46 次编辑／写入（38 apply_patch + 8 write_file）。
    ///     </para>
    ///     <para>
    ///         Round-trips an 874-item persisted long run under small residency budgets (50 and 100 items) with repeated
    ///         bidirectional eviction, reconciling all 874 entries forward and reverse with zero gaps, duplicates, or
    ///         reordering and verifying all 46 edits/writes (38 apply_patch + 8 write_file).
    ///     </para>
    /// </summary>
    [TestCase(50)]
    [TestCase(100)]
    public async Task LongRun874_SmallBudgetBidirectionalEviction_TraversesAll874AndAll46EditWrites(int groupBudget)
    {
        var tempRoot = CreateTempRoot($"th-r4a-bidir-{groupBudget}");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"a874{groupBudget:x28}";
            var expected  = await SeedLongRun874Async(storeRoot, sessionId);
            var editIds   = expected.Where(e => e.ToolName == "apply_patch").Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var writeIds  = expected.Where(e => e.ToolName == "write_file").Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var allIds    = expected.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            Assert.That(expected, Has.Count.EqualTo(874));
            Assert.That(editIds, Has.Count.EqualTo(38));
            Assert.That(writeIds, Has.Count.EqualTo(8));

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = groupBudget };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(group.LogicalItemCount, Is.EqualTo(874));
            Assert.That(group.Items.Count, Is.LessThanOrEqualTo(groupBudget));
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(group.HasLaterItems, Is.False);
            Assert.That(group.TruncatedItemCount, Is.Zero);
            Assert.That(page.HistoryNotice, Is.Empty);

            // 展开组后，公共 HasEarlierHistory 反映组内更早欠读；尾部可见故 HasLaterHistory 仍为 false。
            group.ToggleCommand.Execute(null);
            Assert.That(page.HasEarlierHistory, Is.True);
            Assert.That(page.HasLaterHistory, Is.False);

            // 方向一（尾部 -> 起点）：反复滚动到顶部，多轮淘汰远端并验证每步有序不重不超预算。
            var seenReverse = new HashSet<string>(CollectAndAssertGroup(group, expected, groupBudget), StringComparer.Ordinal);
            var sawLocalMiddle = false;
            var reverseSteps = 0;
            while (group.HasEarlierItems && reverseSteps++ < 60)
            {
                page.UpdateViewport(new TimelineViewport(600, 0, 12_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenReverse.UnionWith(CollectAndAssertGroup(group, expected, groupBudget));
                if (group.HasLaterItems)
                {
                    sawLocalMiddle = true;
                    Assert.That(page.HasLaterHistory, Is.True, "组内尾部被淘汰后，局部末端不得冒充真实底部。");
                }
            }

            Assert.That(group.HasEarlierItems, Is.False, "反向遍历应抵达第 1 条。");
            Assert.That(sawLocalMiddle, Is.True, "小预算多轮淘汰必须经历局部中段状态。");
            Assert.That(seenReverse.SetEquals(allIds), Is.True,
                        $"反向遍历缺失 {allIds.Count - seenReverse.Count} 条。");
            Assert.That(editIds.All(seenReverse.Contains), Is.True);
            Assert.That(writeIds.All(seenReverse.Contains), Is.True);

            // 方向二（起点 -> 尾部）：反复滚动到底部，多轮淘汰较早端并再次核对全集与 46 次编辑/写入。
            var seenForward = new HashSet<string>(CollectAndAssertGroup(group, expected, groupBudget), StringComparer.Ordinal);
            var forwardSteps = 0;
            while (group.HasLaterItems && forwardSteps++ < 60)
            {
                page.UpdateViewport(new TimelineViewport(600, 11_400, 12_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenForward.UnionWith(CollectAndAssertGroup(group, expected, groupBudget));
            }

            Assert.That(group.HasLaterItems, Is.False, "正向遍历应回到真实末尾第 874 条。");
            Assert.That(page.HasLaterHistory, Is.False);
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(seenForward.SetEquals(allIds), Is.True,
                        $"正向遍历缺失 {allIds.Count - seenForward.Count} 条。");
            Assert.That(editIds.All(seenForward.Contains), Is.True);
            Assert.That(writeIds.All(seenForward.Contains), Is.True);
            Assert.That(page.HistoryNotice, Is.Empty);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>
    ///         验证 874 条活动 Run 收尾与重开两条路径对齐尾部驻留窗口（475-874），且双向补读后两条路径均能
    ///         完整覆盖全部 874 条与全部 46 次编辑／写入。
    ///     </para>
    ///     <para>
    ///         Verifies that active-run completion and cold reopen both settle on the tail window (475-874) and that
    ///         bidirectional backfill reaches all 874 entries and all 46 edits/writes on both paths.
    ///     </para>
    /// </summary>
    [Test]
    public async Task LongRun874_ActiveCompletionAndReopen_AlignTailAndReachAll874()
    {
        var tempRoot = CreateTempRoot("th-r4a-life-874");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000b874";
            var expected  = await SeedLongRun874Async(storeRoot, sessionId);
            var allIds    = expected.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var editWriteIds = expected.Where(e => e.IsEditOrWrite).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var liveItems = await ReadRunHistoryAsync(storeRoot, sessionId);
            Assert.That(liveItems, Has.Count.EqualTo(874));

            // 路径 A：活动 Run 实时写入 874 条 -> 结束并结算 -> 双向补读。
            HashSet<string> settledReachable;
            await using (var liveManager = new DesktopSessionManager())
            {
                var livePage = CreatePage(liveManager, storeRoot, tempRoot, sessionId);
                livePage.IsSelected = true;
                livePage.ApplyLiveEvent(new DesktopEvent("state", "run-1", "running"));
                foreach (var item in liveItems)
                    livePage.ApplyLiveEvent(new DesktopEvent("history", "run-1", History: item));

                var activeGroup = livePage.Items.OfType<ProcessGroupItemViewModel>().Single();
                Assert.That(activeGroup.Items, Has.Count.EqualTo(874), "活动 Run 期间豁免驻留预算。");

                typeof(SessionViewModel).GetField("_activeRunId", BindingFlags.Instance | BindingFlags.NonPublic)!
                                        .SetValue(livePage, null);
                await (Task)typeof(SessionViewModel).GetMethod("SettleHistoryBudgetAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(livePage, null)!;

                Assert.That(activeGroup.Items, Has.Count.EqualTo(400));
                Assert.That(activeGroup.LogicalItemCount, Is.EqualTo(874));
                Assert.That(activeGroup.HasEarlierItems, Is.True);
                Assert.That(activeGroup.HasLaterItems, Is.False);
                Assert.That(activeGroup.TruncatedItemCount, Is.Zero);
                // 确认收敛在尾部（475-874）。
                var settledTailIds = CollectAndAssertGroup(activeGroup, expected, 400);
                Assert.That(settledTailIds.Contains(expected[^1].Id), Is.True, "收尾后应保留真实末尾记录。");

                if (!activeGroup.IsExpanded) activeGroup.ToggleCommand.Execute(null);
                settledReachable = await TraverseBothEndsAsync(livePage, activeGroup, expected, 400);
            }

            // 路径 B：重新冷开 -> 双向补读。
            HashSet<string> reopenReachable;
            await using (var manager = new DesktopSessionManager())
            {
                var reopened = CreatePage(manager, storeRoot, tempRoot, sessionId);
                reopened.IsSelected = true;
                await reopened.EnsureHistoryLoadedAsync();
                await reopened.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

                var reopenGroup = reopened.Items.OfType<ProcessGroupItemViewModel>().Single();
                Assert.That(reopenGroup.Items, Has.Count.EqualTo(400));
                Assert.That(reopenGroup.LogicalItemCount, Is.EqualTo(874));
                Assert.That(reopenGroup.HasEarlierItems, Is.True);
                Assert.That(reopenGroup.HasLaterItems, Is.False);
                Assert.That(reopenGroup.TruncatedItemCount, Is.Zero);

                reopenGroup.ToggleCommand.Execute(null);
                reopenReachable = await TraverseBothEndsAsync(reopened, reopenGroup, expected, 400);
            }

            var missingSettled = expected.Where(e => !settledReachable.Contains(e.Id)).Select(e => e.DisplayPos).ToArray();
            var missingReopen  = expected.Where(e => !reopenReachable.Contains(e.Id)).Select(e => e.DisplayPos).ToArray();
            Assert.That(settledReachable.SetEquals(allIds), Is.True,
                        $"settledReachable={settledReachable.Count}/874, missing={string.Join(",", missingSettled.Take(20))} (total {missingSettled.Length})");
            Assert.That(reopenReachable.SetEquals(allIds), Is.True,
                        $"reopenReachable={reopenReachable.Count}/874, missing={string.Join(",", missingReopen.Take(20))} (total {missingReopen.Length})");
            Assert.That(editWriteIds.All(settledReachable.Contains), Is.True);
            Assert.That(editWriteIds.All(reopenReachable.Contains), Is.True);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>驻留淘汰后按稳定行键（编辑工具键与首条过程消息 ID）重定位并加载连续窗口，同时维持驻留上限。</para>
    ///     <para>After residency eviction, relocates by stable row key (edit tool key and first process message id) and loads a contiguous window within budget.</para>
    /// </summary>
    [Test]
    public async Task LongRun874_RelocateByStableKey_ReloadsEvictedTargetsWithinBudget()
    {
        var tempRoot = CreateTempRoot("th-r4a-relocate");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000c874";
            var expected  = await SeedLongRun874Async(storeRoot, sessionId);
            var edit401   = expected[400]; // pos 401 (apply_patch)
            var editKey   = $"{edit401.RunId}:{edit401.InvocationId ?? edit401.CallId}";
            var firstProc = expected[0];
            var lastItem  = expected[^1];

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 50 };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            group.ToggleCommand.Execute(null);
            var initialIds = CollectAndAssertGroup(group, expected, 50);
            Assert.That(initialIds.Contains(edit401.Id), Is.False, "尾窗不应已挂载第 401 条编辑。");

            // 定位第 401 条编辑工具（中段）。
            Assert.That(await page.ReloadGroupAroundKeyAsync("run-1", editKey), Is.True);
            var midIds = CollectAndAssertGroup(group, expected, 50);
            Assert.That(midIds.Contains(edit401.Id), Is.True, "重定位后目标编辑工具必须在屏。");
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(group.HasLaterItems, Is.True);
            Assert.That(page.HasLaterHistory, Is.True);

            // 定位第 1 条过程消息（头部）。
            Assert.That(await page.ReloadGroupAroundKeyAsync("run-1", firstProc.Id), Is.True);
            var headIds = CollectAndAssertGroup(group, expected, 50);
            Assert.That(headIds.Contains(firstProc.Id), Is.True);
            Assert.That(group.HasEarlierItems, Is.False);
            Assert.That(group.HasLaterItems, Is.True);

            // 定位第 874 条（尾部）。
            var lastKey = lastItem.Kind == SessionHistoryKind.Tool
                ? $"{lastItem.RunId}:{lastItem.InvocationId ?? lastItem.CallId}"
                : lastItem.Id;
            Assert.That(await page.ReloadGroupAroundKeyAsync("run-1", lastKey), Is.True);
            var tailIds = CollectAndAssertGroup(group, expected, 50);
            Assert.That(tailIds.Contains(lastItem.Id), Is.True);
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(group.HasLaterItems, Is.False);
            Assert.That(page.HasLaterHistory, Is.False);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>覆盖 401 条与 4 MiB + 1 字节边界：驻留不超过上限，较早条目无永久截断且可自动补读全集。</para>
    ///     <para>Covers the 401-item and 4 MiB + 1 byte boundaries: residency stays within budget and earlier entries reload without permanent truncation.</para>
    /// </summary>
    [Test]
    public async Task Boundaries_401Items_And_4MiBPlus1_ReloadAllEntriesWithinResidencyBudget()
    {
        var tempRoot = CreateTempRoot("th-r4a-bounds");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);

            // 401 条。
            var session401 = "00000000000000000000000000000401";
            var expected401 = await SeedSingleRunProcessAsync(storeRoot, session401, 401, bodyLength: 64);
            await using (var manager = new DesktopSessionManager())
            {
                var page = CreatePage(manager, storeRoot, tempRoot, session401);
                page.IsSelected = true;
                await page.EnsureHistoryLoadedAsync();
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

                var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
                Assert.That(group.Items, Has.Count.EqualTo(400));
                Assert.That(group.LogicalItemCount, Is.EqualTo(401));
                Assert.That(group.HasEarlierItems, Is.True);
                Assert.That(group.HasLaterItems, Is.False);
                Assert.That(group.TruncatedItemCount, Is.Zero);

                group.ToggleCommand.Execute(null);
                var seen = await TraverseBothEndsAsync(page, group, expected401, 400);
                Assert.That(seen.SetEquals(expected401.Select(e => e.Id)), Is.True);
            }

            // 4 MiB + 1 字节（128 条）。
            const long targetBytes = 4L * 1024 * 1024 + 1;
            var session4M = "00000000000000000000000000400001";
            var expected4M = await SeedSingleRunExactBytesAsync(storeRoot, session4M, 128, targetBytes);
            await using (var manager = new DesktopSessionManager())
            {
                var page = CreatePage(manager, storeRoot, tempRoot, session4M);
                page.IsSelected = true;
                await page.EnsureHistoryLoadedAsync();
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

                var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
                Assert.That(group.ResidentBodyBytes, Is.LessThanOrEqualTo(4L * 1024 * 1024));
                Assert.That(group.LogicalItemCount, Is.EqualTo(128));
                Assert.That(group.HasEarlierItems, Is.True);
                Assert.That(group.TruncatedItemCount, Is.Zero);

                group.ToggleCommand.Execute(null);
                var seen = new HashSet<string>(CollectAndAssertGroup(group, expected4M, 400), StringComparer.Ordinal);
                page.UpdateViewport(new TimelineViewport(600, 0, 12_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                Assert.That(group.ResidentBodyBytes, Is.LessThanOrEqualTo(4L * 1024 * 1024));
                seen.UnionWith(CollectAndAssertGroup(group, expected4M, 400));
                Assert.That(seen.SetEquals(expected4M.Select(e => e.Id)), Is.True);
            }
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>尚未写入目录的实时条目在驻留淘汰与反向补读中受保护，不会被丢弃。</para>
    ///     <para>Live uncommitted items absent from the catalog stay protected during residency eviction and earlier backfill.</para>
    /// </summary>
    [Test]
    public async Task LiveUncommittedItems_AreProtectedFromGroupEviction()
    {
        var tempRoot = CreateTempRoot("th-r4a-live-protect");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000d010";
            await SeedSingleRunProcessAsync(storeRoot, sessionId, 12, bodyLength: 32);

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 5 };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(group.Items, Has.Count.EqualTo(5));

            // 追加 2 条尚未落盘进 JSONL 的实时过程消息。
            page.ApplyLiveEvent(new DesktopEvent("history", "run-1", History: new SessionHistoryItem
            {
                Id = "live-uncommitted-1", Sequence = 9998, SessionId = sessionId, TurnId = "turn-1", RunId = "run-1",
                Kind = SessionHistoryKind.Process, Text = "live pending 1"
            }));
            page.ApplyLiveEvent(new DesktopEvent("history", "run-1", History: new SessionHistoryItem
            {
                Id = "live-uncommitted-2", Sequence = 9999, SessionId = sessionId, TurnId = "turn-1", RunId = "run-1",
                Kind = SessionHistoryKind.Process, Text = "live pending 2"
            }));

            // 展开并向更早方向触发组内补读：即使超出 5 项驻留预算，未提交实时项也必须保留。
            group.ToggleCommand.Execute(null);
            page.UpdateViewport(new TimelineViewport(600, 0, 12_000, null, null));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var contents = group.Items.OfType<MessageItemViewModel>().Select(m => m.Content).ToArray();
            Assert.That(contents, Does.Contain("live pending 1"));
            Assert.That(contents, Does.Contain("live pending 2"));
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>
    ///         Headless 实测：展开长过程组时保持单个时间线滚动条；中段补读与远端淘汰后有效锚点相对 Y 偏差 ≤ 1 DIP；
    ///         局部窗口末端不触发追底，回到真实尾部并由用户滚到底部后恢复追底。
    ///     </para>
    ///     <para>
    ///         Headless check: expanding a long process group keeps a single timeline scrollbar; mid-group backfill and
    ///         far-end eviction keep valid anchor Y delta ≤ 1 DIP; the local window bottom never follows, and explicit
    ///         scrolling at the true tail restores following.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Headless_SingleScrollViewer_MidReadingAnchorWithin1Dip_AndLocalBottomDoesNotFollow()
    {
        var tempRoot = CreateTempRoot("th-r4a-headless");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000e874";
            await SeedSingleRunProcessAsync(storeRoot, sessionId, 120, bodyLength: 48);

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 40 };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(group.HasLaterItems, Is.False);

            await HeadlessSession.Value.Dispatch(() =>
            {
                var viewer = new BottomFollowScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
                    DataContext                   = page,
                    Content                       = new ProcessGroupView { DataContext = group }
                };
                viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty, new Binding(nameof(SessionViewModel.HasLaterHistory)));
                var window = new Window { Width = 800, Height = 400, Content = viewer };
                window.Show();
                try
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var collapsedExtent = viewer.Extent.Height;

                    // 展开过程组与全部过程段，确认仅有一个时间线滚动条且高度真实增长。
                    group.ToggleCommand.Execute(null);
                    foreach (var segment in group.SegmentedItems.OfType<ProcessSegmentItemViewModel>())
                        if (!segment.IsExpanded) segment.ToggleCommand.Execute(null);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Assert.That(window.GetVisualDescendants().OfType<BottomFollowScrollViewer>().Count(), Is.EqualTo(1));
                    Assert.That(viewer.Extent.Height, Is.GreaterThan(collapsedExtent));

                    // 手动滚动离开底部到真实中段（过程组头已滚出视口上方，且仍远离顶部/底部边界）。
                    var maxOffset = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                    Wheel(window, viewer, 1);
                    while (viewer.Offset.Y > maxOffset * 0.5 && viewer.Offset.Y > 150)
                        Wheel(window, viewer, 1);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    var offsetBefore = viewer.Offset.Y;
                    Assert.That(offsetBefore, Is.GreaterThan(100), "中段阅读测试应先让组头滚出视口上方。");

                    var keptIds = group.Items.Take(group.Items.Count - 15)
                                             .OfType<MessageItemViewModel>()
                                             .Select(m => m.Id)
                                             .ToHashSet(StringComparer.Ordinal);
                    var msgViews = viewer.GetVisualDescendants().OfType<MessageView>().ToArray();
                    var anchor = msgViews.FirstOrDefault(v => v.DataContext is MessageItemViewModel msg &&
                                                              keptIds.Contains(msg.Id) &&
                                                              v.TranslatePoint(default, viewer) is { Y: >= 0 } p &&
                                                              p.Y < viewer.Viewport.Height - 4);
                    Assert.That(anchor, Is.Not.Null,
                                $"视口中段应存在可见且不会被淘汰的 MessageView 锚点（msgViews={msgViews.Length}, offset={viewer.Offset.Y:F1}, extent={viewer.Extent.Height:F1}, viewport={viewer.Viewport.Height:F1}, segs={group.SegmentedItems.Count}）。");
                    var anchorYBefore = anchor!.TranslatePoint(default, viewer)!.Value.Y;

                    // 模拟更早补读：在组头部插入 15 条并从尾部淘汰，核对锚点相对 Y 偏差 ≤ 1 DIP。
                    group.BeginBatch();
                    for (var i = 0; i < 15; i++)
                        group.Items.Insert(0, new MessageItemViewModel(
                            new ConversationMessage(1 + i, $"prepend-{i}", MessageRole.Assistant, $"Prepend {i}", FixedUtc)));
                    for (var i = 0; i < 15; i++)
                        group.Items.RemoveAt(group.Items.Count - 1);
                    group.CompleteBatch();

                    // 进入局部中段（存在更晚历史）：强制关闭追底。
                    var groupSet = typeof(ProcessGroupItemViewModel).GetMethod("SetCatalogRange",
                        BindingFlags.Instance | BindingFlags.NonPublic)!;
                    groupSet.Invoke(group, [120, true, true, (1L, 0), (1L, 39)]);
                    typeof(SessionViewModel).GetMethod("NotifyWindowEnds",
                        BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null);

                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();

                    var anchorYAfter = anchor!.TranslatePoint(default, viewer)?.Y;
                    Assert.That(anchorYAfter, Is.Not.Null, "有效锚点控件应保持挂载。");
                    var delta = Math.Abs(anchorYAfter!.Value - anchorYBefore);
                    TestContext.Out.WriteLine($"Headless mid-reading anchor delta: {delta:F3} DIP (before={anchorYBefore:F2}, after={anchorYAfter:F2}, offsetBefore={offsetBefore:F1}, offsetAfter={viewer.Offset.Y:F1}, maxOffset={maxOffset:F1})");
                    Assert.That(delta, Is.LessThanOrEqualTo(1.0), $"有效锚点偏差 {delta:F3} DIP 超过 1 DIP。");

                    // 局部窗口末端向下滚动并追加内容：不得开启追底。
                    Wheel(window, viewer, -100);
                    var localBottom = viewer.Offset.Y;
                    group.Items.Add(new MessageItemViewModel(
                        new ConversationMessage(200, "tail-growth", MessageRole.Assistant, "Tail growth", FixedUtc)));
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.That(viewer.Offset.Y, Is.EqualTo(localBottom).Within(1.0), "局部末端不得触发追底。");
                    return true;
                }
                finally
                {
                    window.Content = null;
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }, CancellationToken.None);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>采集 874 条合成长 Run 的冷开、首次展开与双向滚动指标（5 次重复报中位数与范围）。</para>
    ///     <para>Measures cold open, first expand, and bidirectional scroll metrics for a synthetic 874-item long run (5 repeats, median and range).</para>
    /// </summary>
    [Test]
    [Explicit("R4-A comparable baseline/after probe: synthetic 874-item cold open, expand, and scroll metrics.")]
    public async Task Probe_LongRun874_ColdOpenExpandAndScroll_Metrics()
    {
        var tempRoot = CreateTempRoot("th-r4a-probe");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000a874";
            var expected  = await SeedLongRun874Async(storeRoot, sessionId, extraBodyBytes: 0);
            var fileBytes = new FileInfo(Path.Combine(storeRoot, sessionId + SessionStoreWriter.LogFileSuffix)).Length;

            const int runs = 5;
            var coldOpenMs    = new List<double>(runs);
            var firstExpandMs = new List<double>(runs);
            var scrollBackMs  = new List<double>(runs);
            var initialMountedCounts = new List<int>(runs);
            var reachableCounts = new List<int>(runs);
            var editWriteReachableCounts = new List<int>(runs);
            var editWriteIds = expected.Where(e => e.IsEditOrWrite).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
            var expectedIds  = expected.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

            for (var run = 0; run < runs; run++)
            {
                await using var manager = new DesktopSessionManager();
                var page = CreatePage(manager, storeRoot, tempRoot, sessionId);

                var swOpen = Stopwatch.StartNew();
                page.IsSelected = true;
                var swMeta = Stopwatch.StartNew();
                await page.EnsureMetadataLoadedAsync();
                swMeta.Stop();
                var swFirst = Stopwatch.StartNew();
                await page.EnsureHistoryLoadedAsync();
                swFirst.Stop();
                var swPump = Stopwatch.StartNew();
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                swPump.Stop();
                swOpen.Stop();
                coldOpenMs.Add(swOpen.Elapsed.TotalMilliseconds);
                if (run == 0)
                    TestContext.Out.WriteLine($"  run0 breakdown: meta={swMeta.Elapsed.TotalMilliseconds:F2}ms, first={swFirst.Elapsed.TotalMilliseconds:F2}ms, pump={swPump.Elapsed.TotalMilliseconds:F2}ms, fullScans={page.CatalogForTests?.FullScanCount}, batchReads={page.CatalogForTests?.BatchReadCount}");

                var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
                initialMountedCounts.Add(group.Items.Count);

                var swExpand = Stopwatch.StartNew();
                if (!group.IsExpanded) group.ToggleCommand.Execute(null);
                swExpand.Stop();
                firstExpandMs.Add(swExpand.Elapsed.TotalMilliseconds);

                var reachable = new HashSet<string>(CollectGroupIds(group, expected), StringComparer.Ordinal);
                var swScroll = Stopwatch.StartNew();
                for (var step = 0; step < 8 && group.HasEarlierItems; step++)
                {
                    page.UpdateViewport(new TimelineViewport(600, 0, 12_000, null, null));
                    await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                    reachable.UnionWith(CollectGroupIds(group, expected));
                }
                for (var step = 0; step < 8 && group.HasLaterItems; step++)
                {
                    page.UpdateViewport(new TimelineViewport(600, 11_400, 12_000, null, null));
                    await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                    reachable.UnionWith(CollectGroupIds(group, expected));
                }
                swScroll.Stop();
                scrollBackMs.Add(swScroll.Elapsed.TotalMilliseconds);
                reachableCounts.Add(reachable.Count(expectedIds.Contains));
                editWriteReachableCounts.Add(editWriteIds.Count(reachable.Contains));
            }

            var layoutMetrics = await MeasureHeadlessExpandAndScrollAsync(storeRoot, tempRoot, sessionId);

            TestContext.Out.WriteLine($"Probe874: fileBytes={fileBytes}, persisted={expected.Count}, repeats={runs}");
            TestContext.Out.WriteLine($"  coldOpenMs:    median={Median(coldOpenMs):F2} [{coldOpenMs.Min():F2}..{coldOpenMs.Max():F2}]");
            TestContext.Out.WriteLine($"  firstExpandMs: median={Median(firstExpandMs):F2} [{firstExpandMs.Min():F2}..{firstExpandMs.Max():F2}]");
            TestContext.Out.WriteLine($"  scrollBiDirMs: median={Median(scrollBackMs):F2} [{scrollBackMs.Min():F2}..{scrollBackMs.Max():F2}]");
            TestContext.Out.WriteLine($"  initialMounted={initialMountedCounts[^1]}, reachable={reachableCounts[^1]}/{expected.Count}, editWrite={editWriteReachableCounts[^1]}/{editWriteIds.Count}");
            TestContext.Out.WriteLine($"  headless: scrollViewerCount={layoutMetrics.ScrollViewerCount}, expandLayoutMs={layoutMetrics.ExpandLayoutMs:F2}, extentBefore={layoutMetrics.ExtentBefore:F1}, extentAfter={layoutMetrics.ExtentAfter:F1}, wheelAnchorDelta={layoutMetrics.WheelAnchorDelta:F3}");
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    private static async Task<(int ScrollViewerCount, double ExpandLayoutMs, double ExtentBefore, double ExtentAfter, double WheelAnchorDelta)>
        MeasureHeadlessExpandAndScrollAsync(string storeRoot, string workspaceRoot, string sessionId)
    {
        await using var manager = new DesktopSessionManager();
        var page = CreatePage(manager, storeRoot, workspaceRoot, sessionId);
        page.IsSelected = true;
        await page.EnsureHistoryLoadedAsync();
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();

        return await HeadlessSession.Value.Dispatch(() =>
        {
            var viewer = new BottomFollowScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
                DataContext                   = page,
                Content                       = new ProcessGroupView { DataContext = group }
            };
            viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty, new Binding(nameof(SessionViewModel.HasLaterHistory)));
            var window = new Window { Width = 800, Height = 640, Content = viewer };
            window.Show();
            try
            {
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var extentBefore = viewer.Extent.Height;

                var sw = Stopwatch.StartNew();
                if (!group.IsExpanded) group.ToggleCommand.Execute(null);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                sw.Stop();
                var extentAfter = viewer.Extent.Height;
                var scrollViewerCount = window.GetVisualDescendants().OfType<BottomFollowScrollViewer>().Count();

                Wheel(window, viewer, 6);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var anchor = viewer.GetVisualDescendants().OfType<Control>()
                                   .FirstOrDefault(c => c.DataContext is ProcessSegmentItemViewModel or MessageItemViewModel or ToolActivityItemViewModel &&
                                                        c.TranslatePoint(default, viewer) is { Y: >= 10 } p && p.Y < viewer.Viewport.Height - 20);
                var yBefore = anchor?.TranslatePoint(default, viewer)?.Y ?? 0;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var yAfter = anchor?.TranslatePoint(default, viewer)?.Y ?? 0;

                return (scrollViewerCount, sw.Elapsed.TotalMilliseconds, extentBefore, extentAfter, Math.Abs(yAfter - yBefore));
            }
            finally
            {
                window.Content = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    private static void Wheel(Window window, BottomFollowScrollViewer viewer, int steps)
    {
        var presenter = viewer.GetVisualDescendants().OfType<ScrollContentPresenter>()
                              .First(item => item.FindAncestorOfType<BottomFollowScrollViewer>() == viewer);
        for (var index = 0; index < Math.Abs(steps); index++)
        {
            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
            presenter.RaiseEvent(new PointerWheelEventArgs(presenter, pointer, window, default, 0, default,
                                                           KeyModifiers.None, new Vector(0, steps > 0 ? 1 : -1)));
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>
    ///     <para>
    ///         真实生产绑定 + 真实 JSONL 目录 + 真实滚轮驱动 Headless 集成验收：前后长消息 + 两个展开长组。
    ///         滚动进入目标组后仅自动补读该组、远端视口外组保持不动且不劫持主时间线或追底；按稳定逻辑键重找控件
    ///         测得锚点相对 Y 偏差 ≤ 1 DIP；局部末端不开启追底。
    ///     </para>
    ///     <para>
    ///         Real-binding, real-catalog, real-wheel-driven Headless integration test: long messages before/between/after
    ///         two expanded long groups. Scrolling into the target group auto-pages only that group while the off-screen
    ///         group stays untouched and never hijacks the timeline or bottom-follow; re-locating the anchor by stable key
    ///         measures delta ≤ 1 DIP; a local group end never enables following.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Headless_RealScroll_TwoExpandedGroupsWithLargeMessages_TargetsOnlyVisibleGroup_AndAnchorWithin1Dip()
    {
        var tempRoot = CreateTempRoot("th-r4a-real-2g");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000f002";
            await SeedTwoLongGroupsWithLargeMessagesAsync(storeRoot, sessionId,
                                                          beforeMessages: 25, groupAItems: 120,
                                                          middleMessages: 40, groupBItems: 120,
                                                          afterMessages: 25);

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 30 };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            var groupA = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == "run-a");
            var groupB = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == "run-b");
            Assert.That(groupA.HasEarlierItems, Is.True);
            Assert.That(groupB.HasEarlierItems, Is.True);

            var groupBInitialIds = groupB.Items.OfType<MessageItemViewModel>().Select(m => m.Id).ToArray();
            var groupBInitialFirst = groupB.MountedFirstPosition;

            await HeadlessSession.Value.Dispatch(() =>
            {
                var viewer = CreateRealTimelineViewer(page);
                var window = new Window { Width = 800, Height = 500, Content = viewer };
                window.Show();
                try
                {
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.That(window.GetVisualDescendants().OfType<BottomFollowScrollViewer>().Count(), Is.EqualTo(1));

                    // 展开两个长组，均保持默认尾部驻留 30 项。
                    groupA.ToggleCommand.Execute(null);
                    groupB.ToggleCommand.Execute(null);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    // 确认 Group A 确实位于前段长消息之后（非时间线顶部 0 位置）。
                    var groupAView = FindGroupView(viewer, "run-a");
                    Assert.That(groupAView, Is.Not.Null);
                    var groupATopFromContent = viewer.Offset.Y + groupAView!.TranslatePoint(default, viewer)!.Value.Y;
                    Assert.That(groupATopFromContent, Is.GreaterThan(2_000), "Group A 前方应有大段消息。");

                    // 使用测试门控暂停 Group A 的真实异步读取，以便在真实补读提交前捕获稳定锚点。
                    var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var readRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var blockNext   = true;
                    page.CatalogForTests!.TestPageGate = async token =>
                    {
                        if (!blockNext) return;
                        blockNext = false;
                        readEntered.TrySetResult();
                        await readRelease.Task.WaitAsync(token);
                    };

                    var groupABeforeFirst = groupA.MountedFirstPosition;
                    // 滚动进入 Group A 顶部附近（Group B 仍在下方视口外）。
                    viewer.Offset = new Vector(0, Math.Max(0, groupATopFromContent + 400));
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    PumpUntil(window, () => readEntered.Task.IsCompleted, TimeSpan.FromSeconds(10), layoutEachTick: false);
                    Assert.That(readEntered.Task.IsCompleted, Is.True, "真实滚动进入 Group A 后必须自动发起补读。");

                    // 在真实页提交前捕获 Group A 内可见消息的稳定逻辑键与相对 Y。
                    var anchorView = viewer.GetVisualDescendants().OfType<MessageView>()
                                           .FirstOrDefault(v => v.DataContext is MessageItemViewModel msg &&
                                                                groupA.Items.Contains(msg) &&
                                                                v.TranslatePoint(default, viewer) is { Y: >= 10 } p &&
                                                                p.Y < viewer.Viewport.Height - 20);
                    Assert.That(anchorView, Is.Not.Null, "真实补读提交前必须存在 Group A 内可见锚点消息。");
                    var anchorId      = ((MessageItemViewModel)anchorView!.DataContext!).Id;
                    var anchorYBefore = anchorView.TranslatePoint(default, viewer)!.Value.Y;

                    // 放行真实异步读取并等待补读提交 + 锚点补偿完成。
                    readRelease.TrySetResult();
                    PumpUntil(window, () => !Equals(groupA.MountedFirstPosition, groupABeforeFirst),
                              TimeSpan.FromSeconds(10), layoutEachTick: false);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    PumpUntil(window, () => page.HistoryPumpCompletion.IsCompleted,
                              TimeSpan.FromSeconds(10), layoutEachTick: false);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Assert.That(groupA.MountedFirstPosition, Is.Not.EqualTo(groupABeforeFirst),
                                "真实滚轮进入 Group A 后必须自动触发 Group A 更早补读。");
                    Assert.That(groupA.Items.Count, Is.LessThanOrEqualTo(30));
                    Assert.That(groupA.HasLaterItems, Is.True, "Group A 远端尾部应已按驻留预算淘汰。");

                    // 远端视口外的 Group B 必须保持原样未被劫持。
                    Assert.That(groupB.MountedFirstPosition, Is.EqualTo(groupBInitialFirst),
                                "视口外的 Group B 不得被 Group A 的滚动触发补读。");
                    Assert.That(groupB.Items.OfType<MessageItemViewModel>().Select(m => m.Id).ToArray(),
                                Is.EqualTo(groupBInitialIds));

                    // 按稳定逻辑键重找控件（兼容 Reset 容器重建），无条件核对真实翻页后的锚点偏差 ≤ 1 DIP。
                    var rebound = viewer.GetVisualDescendants().OfType<MessageView>()
                                        .FirstOrDefault(v => v.DataContext is MessageItemViewModel msg &&
                                                             msg.Id == anchorId);
                    Assert.That(rebound, Is.Not.Null, $"补读后必须能按稳定键 {anchorId} 重新找到锚点控件。");
                    var anchorYAfter = rebound!.TranslatePoint(default, viewer)!.Value.Y;
                    var anchorDelta  = Math.Abs(anchorYAfter - anchorYBefore);
                    TestContext.Out.WriteLine($"RealScroll GroupA anchor delta={anchorDelta:F3} DIP (before={anchorYBefore:F2}, after={anchorYAfter:F2}, movedFirst={groupABeforeFirst}->{groupA.MountedFirstPosition})");
                    Assert.That(anchorDelta, Is.LessThanOrEqualTo(1.0));

                    // 处于局部中段的 Group A 可见时，HasLaterHistory 必须为 true，禁止追底。
                    Assert.That(page.HasLaterHistory, Is.True, "可见 Group A 尚有更晚条目时不得开启追底。");

                    // 向下滚至 Group A 局部末端，验证自动向更晚方向补读并恢复至 Group A 尾部。
                    var groupAMiddleLast = groupA.MountedLastPosition;
                    var groupAEnd        = FindGroupView(viewer, "run-a");
                    Assert.That(groupAEnd, Is.Not.Null);
                    var groupAEndPoint   = groupAEnd!.TranslatePoint(default, viewer);
                    Assert.That(groupAEndPoint, Is.Not.Null);
                    var localBottomTarget = Math.Max(0, viewer.Offset.Y + groupAEndPoint!.Value.Y +
                                                        groupAEnd!.Bounds.Height - viewer.Viewport.Height + 10);
                    viewer.Offset = new Vector(0, localBottomTarget);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    PumpUntil(window, () => page.HistoryPumpCompletion.IsCompleted, TimeSpan.FromSeconds(10), layoutEachTick: false);
                    if (groupA.HasLaterItems && Equals(groupA.MountedLastPosition, groupAMiddleLast))
                    {
                        Wheel(window, viewer, -2);
                        PumpUntil(window, () => !Equals(groupA.MountedLastPosition, groupAMiddleLast) ||
                                                !groupA.HasLaterItems,
                                  TimeSpan.FromSeconds(10), layoutEachTick: false);
                        PumpUntil(window, () => page.HistoryPumpCompletion.IsCompleted, TimeSpan.FromSeconds(10), layoutEachTick: false);
                    }
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    Assert.That(groupA.MountedLastPosition, Is.Not.EqualTo(groupAMiddleLast),
                                "真实滚轮至 Group A 局部末端后必须自动向更晚方向补读。");
                    Assert.That(groupB.MountedFirstPosition, Is.EqualTo(groupBInitialFirst),
                                "双向补读 Group A 期间，视口外的 Group B 仍保持不动。");

                    // 滚到时间线真实尾部（此时 Group A 在上方视口外）：不得劫持底部 HasLaterHistory。
                    var trueBottom = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                    viewer.Offset = new Vector(0, trueBottom);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();
                    PumpUntil(window, () => page.HistoryPumpCompletion.IsCompleted, TimeSpan.FromSeconds(10), layoutEachTick: false);
                    window.UpdateLayout();
                    Dispatcher.UIThread.RunJobs();

                    Assert.That(page.HasLaterHistory, Is.False,
                                "滑到真实尾部后，上方视口外的 Group A 不得继续劫持追底状态。");
                    return true;
                }
                finally
                {
                    window.Content = null;
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }, CancellationToken.None);
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    /// <summary>
    ///     <para>
    ///         缩小目录上限制造多段（含超过 64 次淘汰合并）的单 Run 真实日志：验证 Desktop 组内逻辑计数精确、
    ///         双向自动补读跨全部段抵达真实首尾并正确停止／反向继续、已落盘早段条目可淘汰、按稳定键（含工具键）
    ///         可重定位，且主时间线在真实首端不会误报仍有更早历史。
    ///     </para>
    ///     <para>
    ///         On a real single-run log under a shrunk catalog cap forcing merged segments, verifies exact Desktop
    ///         group logical counting, bidirectional auto-paging stopping cleanly at true ends and reversing, eviction
    ///         of persisted earlier-segment items, stable-key relocation (including tool keys), and accurate main-timeline
    ///         HasEarlierHistory at the true earliest row.
    ///     </para>
    /// </summary>
    [Test]
    public async Task SingleRun_ShrunkCatalogCap_MultiSegment_GroupPagingCountRelocateAndBounds()
    {
        const int catalogCap = 40;
        const int totalItems = 900;
        var tempRoot = CreateTempRoot("th-r4a-desktop-multiseg");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "0000000000000000000000000000f005";
            var session   = new ChatSession(sessionId, tempRoot, Model, FixedUtc);
            var context   = new ConversationContext();
            context.Append(ChatMessage.System("R4-A multi-segment single-run test."));
            var turn = new SessionTurn("turn-1", "Multi-segment run", FixedUtc);
            var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
            session.AddTurn(turn);
            turn.AddRun(run);

            var expectedLogicalKeys = new HashSet<string>(StringComparer.Ordinal);
            var processIds          = new List<string>();
            var intentRecords       = new List<ToolCallRecord>();
            for (var toolNum = 1; toolNum <= totalItems / 20; toolNum++)
            {
                intentRecords.Add(new ToolCallRecord
                {
                    CallId       = $"call-{toolNum}",
                    InvocationId = $"inv-{toolNum}",
                    ToolName     = "read_file",
                    Capability   = "fs.read",
                    SideEffects  = true,
                    Summary      = $"tool {toolNum}",
                    State        = ToolCallExecutionState.UnknownResult
                });
            }
            run.RecordExecutionIntent(intentRecords.ToArray());
            using (var writer = new SessionStoreWriter(storeRoot, sessionId))
            {
                await writer.CommitAsync(session, context, CancellationToken.None);
                for (var start = 1; start <= totalItems; start += 10)
                {
                    var records = new SessionLogRecord[10];
                    for (var i = 0; i < 10; i++)
                    {
                        var idx = start + i;
                        SessionHistoryItem item;
                        if (idx % 20 == 0)
                        {
                            var toolNum = idx / 20;
                            var callId  = $"call-{toolNum}";
                            var invId   = $"inv-{toolNum}";
                            item = new SessionHistoryItem
                            {
                                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                                Kind = SessionHistoryKind.Tool, CallId = callId, InvocationId = invId,
                                ToolName = "read_file", Capability = "fs.read", Summary = $"tool {toolNum}",
                                State = "ConfirmedResult", Succeeded = true
                            };
                            expectedLogicalKeys.Add($"{run.Id}:{invId}");
                        }
                        else
                        {
                            item = new SessionHistoryItem
                            {
                                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                                Kind = SessionHistoryKind.Process, Text = $"proc-{idx}"
                            };
                        }

                        records[i] = new SessionLogRecord(
                            string.Empty, "history",
                            JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
                    }

                    var appended = await writer.AppendRecordsAsync(records, CancellationToken.None);
                    for (var i = 0; i < appended.Count; i++)
                    {
                        var idx = start + i;
                        if (idx % 20 != 0)
                        {
                            processIds.Add(appended[i].Id);
                            expectedLogicalKeys.Add(appended[i].Id);
                        }
                    }
                }
            }

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = 50, WindowRecords = 200 };
            page.IsSelected = true;
            await page.EnsureHistoryLoadedAsync();
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

            // 缩小目录上限触发多段淘汰与 >64 合并，然后通过真实组内分页验证跨段语义。
            var catalog = page.CatalogForTests!;
            await catalog.TestRebuildWithEntryCapAsync(catalogCap, CancellationToken.None);
            Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(catalogCap));
            Assert.That(catalog.RelocatableSegmentCount, Is.LessThanOrEqualTo(64));

            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == run.Id);
            group.ToggleCommand.Execute(null);

            // 反向遍历到真实最早记录（跨全部合并段）。
            var seenReverse = new HashSet<string>(StringComparer.Ordinal);
            void CollectKeys()
            {
                Assert.That(group.Items.Count, Is.LessThanOrEqualTo(50));
                Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(catalogCap));
                Assert.That(page.KnownCatalogFactCount, Is.LessThanOrEqualTo(page.ResidentRecordCount),
                            "已落盘事实集合必须严格受限于仍挂载条目，不得随遍历历史无界增长。");
                foreach (var child in group.Items)
                {
                    if (child is MessageItemViewModel msg) seenReverse.Add(msg.Id);
                    else if (child is ToolActivityItemViewModel tool) seenReverse.Add(tool.CallId);
                }
            }

            CollectKeys();
            var steps = 0;
            while (group.HasEarlierItems && steps++ < 80)
            {
                page.UpdateViewport(new TimelineViewport(500, 0, 5000, null, null,
                                                         [new GroupViewportSnapshot(run.Id, 0, 4000, 500)]));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                CollectKeys();
            }

            Assert.That(group.LogicalItemCount, Is.EqualTo(expectedLogicalKeys.Count),
                        "Desktop 组头逻辑计数必须包含最早合并段并精确去重工具。");
            Assert.That(group.HasEarlierItems, Is.False, "到达最早第 1 条后不得继续报有更早记录。");
            Assert.That(group.HasLaterItems, Is.True, "停在最早端时必须报有更晚记录。");
            Assert.That(seenReverse.Contains(processIds[0]), Is.True, "最早合并段首条进程记录必须可达。");
            Assert.That(seenReverse.Contains($"{run.Id}:inv-1"), Is.True, "最早合并段工具记录必须可达。");

            // 反向回滚至真实尾部，验证可逆向继续并在真实末尾精确停止。
            var seenForward = new HashSet<string>(StringComparer.Ordinal);
            void CollectForwardKeys()
            {
                Assert.That(group.Items.Count, Is.LessThanOrEqualTo(50));
                Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(catalogCap));
                Assert.That(page.KnownCatalogFactCount, Is.LessThanOrEqualTo(page.ResidentRecordCount),
                            "正向回遍历期间已落盘事实集合必须保持有界。");
                foreach (var child in group.Items)
                {
                    if (child is MessageItemViewModel msg) seenForward.Add(msg.Id);
                    else if (child is ToolActivityItemViewModel tool) seenForward.Add(tool.CallId);
                }
            }

            CollectForwardKeys();
            steps = 0;
            while (group.HasLaterItems && steps++ < 80)
            {
                page.UpdateViewport(new TimelineViewport(500, 4500, 5000, null, null,
                                                         [new GroupViewportSnapshot(run.Id, -4000, 500, 500)]));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                CollectForwardKeys();
            }

            Assert.That(group.HasLaterItems, Is.False, "回到真实尾部后必须停止更晚补读。");
            Assert.That(group.HasEarlierItems, Is.True);
            Assert.That(seenForward.Contains(processIds[^1]), Is.True);
            Assert.That(seenReverse.SetEquals(expectedLogicalKeys), Is.True, "反向遍历必须覆盖全部去重逻辑条目。");
            Assert.That(seenForward.SetEquals(expectedLogicalKeys), Is.True, "正向遍历必须覆盖全部去重逻辑条目。");

            // 验证从尾部按稳定键重定位到最早合并段（进程 + 工具）且不突破驻留预算；再经下一页淘汰证明已落盘保护有效。
            Assert.That(await page.ReloadGroupAroundKeyAsync(run.Id, processIds[0]), Is.True);
            Assert.That(group.Items.OfType<MessageItemViewModel>().Any(m => m.Id == processIds[0]), Is.True);
            Assert.That(group.Items.Count, Is.LessThanOrEqualTo(50));
            Assert.That(group.HasEarlierItems, Is.False);
            Assert.That(group.HasLaterItems, Is.True);

            Assert.That(await page.ReloadGroupAroundKeyAsync(run.Id, $"{run.Id}:inv-1"), Is.True);
            Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Any(t => t.CallId == $"{run.Id}:inv-1"), Is.True);
            Assert.That(group.Items.Count, Is.LessThanOrEqualTo(50));

            // 确认重定位读回的早段已落盘条目不被误保护：继续向更晚翻页后应被正常淘汰出驻留集合。
            for (var i = 0; i < 4 && group.HasLaterItems; i++)
            {
                page.UpdateViewport(new TimelineViewport(500, 4500, 5000, null, null,
                                                         [new GroupViewportSnapshot(run.Id, -4000, 500, 500)]));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            }
            Assert.That(group.Items.OfType<MessageItemViewModel>().Any(m => m.Id == processIds[0]), Is.False,
                        "早段已落盘条目在远离视口后必须被正常淘汰。");
            Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(catalogCap));
            Assert.That(page.KnownCatalogFactCount, Is.LessThanOrEqualTo(page.ResidentRecordCount));
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    private static async Task<(DesktopSessionManager Manager, SessionViewModel Page, SessionHistoryCatalog Catalog,
        ProcessGroupItemViewModel OldGroup, List<string> OldIds)>
        SeedMountedOldSegmentGroupAsync(string tempRoot, string sessionId)
    {
        const int catalogCap = 40;
        const int oldGroupCount = 50;
        const int otherRunCount = 70;
        var storeRoot = CreateStoreRoot(tempRoot);
        var session   = new ChatSession(sessionId, tempRoot, Model, FixedUtc);
        var context   = new ConversationContext();
        context.Append(ChatMessage.System("R4-A background summary lifecycle test."));
        var oldTurn = new SessionTurn("turn-old", "Old group turn", FixedUtc);
        var oldRun  = new SessionRun("run-old", sessionId, oldTurn.Id, FixedUtc);
        session.AddTurn(oldTurn);
        oldTurn.AddRun(oldRun);
        for (var r = 1; r <= otherRunCount; r++)
        {
            var turn = new SessionTurn($"turn-{r:D2}", $"Turn {r}", FixedUtc);
            var run  = new SessionRun($"run-{r:D2}", sessionId, turn.Id, FixedUtc);
            session.AddTurn(turn);
            turn.AddRun(run);
        }

        var oldIds = new List<string>(oldGroupCount);
        using (var writer = new SessionStoreWriter(storeRoot, sessionId))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            var oldRecords = new SessionLogRecord[oldGroupCount];
            for (var i = 0; i < oldGroupCount; i++)
            {
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = oldTurn.Id, RunId = oldRun.Id,
                    Kind = SessionHistoryKind.Process, Text = $"old-{i + 1}"
                };
                oldRecords[i] = new SessionLogRecord(
                    string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }
            foreach (var rec in await writer.AppendRecordsAsync(oldRecords, CancellationToken.None))
                oldIds.Add(rec.Id);

            var otherRecords = new SessionLogRecord[otherRunCount];
            for (var r = 1; r <= otherRunCount; r++)
            {
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = $"turn-{r:D2}", RunId = $"run-{r:D2}",
                    Kind = SessionHistoryKind.Process, Text = $"other-{r:D2}"
                };
                otherRecords[r - 1] = new SessionLogRecord(
                    string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }
            await writer.AppendRecordsAsync(otherRecords, CancellationToken.None);
        }

        var manager = new DesktopSessionManager();
        var page    = CreatePage(manager, storeRoot, tempRoot, sessionId);
        page.TestHistoryBudget = HistoryBudget.Default with
        {
            FullTimelineRecords = 300,
            WindowRecords       = 300,
            WindowTopLevelItems = 200,
            GroupItems          = 20
        };
        page.IsSelected = true;
        await page.EnsureHistoryLoadedAsync();
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));

        var catalog = page.CatalogForTests!;
        await catalog.TestRebuildWithEntryCapAsync(catalogCap, CancellationToken.None);
        Assert.That(await page.ReloadGroupAroundKeyAsync("run-old", oldIds[0]), Is.True);
        var oldGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single(g => g.RunId == "run-old");
        Assert.That(oldGroup.LogicalItemCount, Is.EqualTo(oldGroupCount));
        Assert.That(oldGroup.HasLaterItems, Is.True);

        // 挤出 Core 快照中的 run-old，确保后续触发展开时进入后台刷新路径。
        var evictorRunIds = Enumerable.Range(71, 70).Select(i => $"evictor-{i:D2}").ToArray();
        await catalog.EnsureRunRangeSummariesAsync(evictorRunIds, CancellationToken.None);
        Assert.That(catalog.TryGetExactRunRange("run-old", oldGroup.MountedFirstPosition,
                                                oldGroup.MountedLastPosition, out _), Is.False);
        return (manager, page, catalog, oldGroup, oldIds);
    }

    private static BottomFollowScrollViewer CreateRealTimelineViewer(SessionViewModel page)
    {
        var itemsControl = new ItemsControl
        {
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<object>((item, _) => item switch
            {
                ProcessGroupItemViewModel => new ProcessGroupView(),
                MessageItemViewModel      => new MessageView(),
                _                         => new Border()
            })
        };
        itemsControl.Bind(ItemsControl.ItemsSourceProperty, new Binding(nameof(SessionViewModel.Items)));

        var viewer = new BottomFollowScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = ScrollBarVisibility.Auto,
            DataContext                   = page,
            Content                       = itemsControl
        };
        viewer.Bind(BottomFollowScrollViewer.HasLaterHistoryProperty, new Binding(nameof(SessionViewModel.HasLaterHistory)));
        viewer.Bind(BottomFollowScrollViewer.ViewportChangedCommandProperty, new Binding(nameof(SessionViewModel.ViewportChangedCommand)));
        return viewer;
    }

    private static void PumpUntil(Window window, Func<bool> condition, TimeSpan timeout, bool layoutEachTick = true)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            Dispatcher.UIThread.RunJobs();
            if (layoutEachTick) window.UpdateLayout();
            if (!condition()) Thread.Sleep(5);
        }
    }

    private static ProcessGroupView? FindGroupView(Visual root, string runId) =>
        root.GetVisualDescendants().OfType<ProcessGroupView>()
            .FirstOrDefault(view => view.DataContext is ProcessGroupItemViewModel g && g.RunId == runId);

    private static async Task SeedTwoLongGroupsWithLargeMessagesAsync(
        string storeRoot, string sessionId,
        int beforeMessages, int groupAItems, int middleMessages, int groupBItems, int afterMessages)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R4-A two-group real scroll integration test."));
        var turn0 = new SessionTurn("turn-0", "Turn 0", FixedUtc);
        var run0  = new SessionRun("run-0", sessionId, turn0.Id, FixedUtc);
        var turnA = new SessionTurn("turn-a", "Turn A", FixedUtc);
        var runA  = new SessionRun("run-a", sessionId, turnA.Id, FixedUtc);
        var turnB = new SessionTurn("turn-b", "Turn B", FixedUtc);
        var runB  = new SessionRun("run-b", sessionId, turnB.Id, FixedUtc);
        session.AddTurn(turn0);
        turn0.AddRun(run0);
        session.AddTurn(turnA);
        turnA.AddRun(runA);
        session.AddTurn(turnB);
        turnB.AddRun(runB);

        var tallText = string.Join('\n', Enumerable.Range(1, 6).Select(line => $"Line {line}: tall message block."));
        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        async Task AppendAsync(string turnId, string runId, string kind, int count, string prefix)
        {
            var batch = new SessionLogRecord[count];
            for (var i = 0; i < count; i++)
            {
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId,
                    Kind = kind, Text = $"{prefix} {i + 1}\n{tallText}"
                };
                batch[i] = new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }

            await writer.AppendRecordsAsync(batch, CancellationToken.None);
        }

        await AppendAsync("turn-0", "run-0", SessionHistoryKind.Final, beforeMessages, "before");
        await AppendAsync("turn-a", "run-a", SessionHistoryKind.Process, groupAItems, "groupA");
        await AppendAsync("turn-a", "run-a", SessionHistoryKind.Final, middleMessages, "middle");
        await AppendAsync("turn-b", "run-b", SessionHistoryKind.Process, groupBItems, "groupB");
        await AppendAsync("turn-b", "run-b", SessionHistoryKind.Final, afterMessages, "after");
    }

    private static async Task<HashSet<string>> TraverseBothEndsAsync(
        SessionViewModel page, ProcessGroupItemViewModel group, IReadOnlyList<ExpectedEntry> expected, int maxResident)
    {
        var seen = new HashSet<string>(CollectAndAssertGroup(group, expected, maxResident), StringComparer.Ordinal);
        for (var step = 0; step < 30 && group.HasEarlierItems; step++)
        {
            page.UpdateViewport(new TimelineViewport(600, 0, 12_000, null, null));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            seen.UnionWith(CollectAndAssertGroup(group, expected, maxResident));
        }
        for (var step = 0; step < 30 && group.HasLaterItems; step++)
        {
            page.UpdateViewport(new TimelineViewport(600, 11_400, 12_000, null, null));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            seen.UnionWith(CollectAndAssertGroup(group, expected, maxResident));
        }

        return seen;
    }

    private static HashSet<string> CollectAndAssertGroup(
        ProcessGroupItemViewModel group, IReadOnlyList<ExpectedEntry> expected, int maxResident)
    {
        Assert.That(group.Items.Count, Is.LessThanOrEqualTo(maxResident),
                    $"组内驻留 {group.Items.Count} 超过预算 {maxResident}。");
        var expectedById = expected.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var toolByKey = expected.Where(e => e.Kind == SessionHistoryKind.Tool && e.RunId is not null)
                                .ToDictionary(e => $"{e.RunId}:{e.InvocationId ?? e.CallId}", StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var lastPos = 0;
        foreach (var item in group.Items)
        {
            ExpectedEntry entry;
            if (item is MessageItemViewModel msg)
            {
                Assert.That(expectedById.TryGetValue(msg.Id, out entry!), Is.True, $"未知消息 {msg.Id}");
            }
            else if (item is ToolActivityItemViewModel tool)
            {
                Assert.That(toolByKey.TryGetValue(tool.CallId, out entry!), Is.True, $"未知工具 {tool.CallId}");
            }
            else
            {
                Assert.Fail($"意外条目类型 {item.GetType().Name}");
                continue;
            }

            Assert.That(ids.Add(entry.Id), Is.True, $"重复条目 {entry.Id}");
            Assert.That(entry.DisplayPos, Is.GreaterThan(lastPos), $"顺序乱序：{entry.DisplayPos} <= {lastPos}");
            lastPos = entry.DisplayPos;
        }

        return ids;
    }

    private static HashSet<string> CollectGroupIds(ProcessGroupItemViewModel group, IReadOnlyList<ExpectedEntry> expected)
    {
        var expectedById = expected.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var toolByKey = expected.Where(e => e.Kind == SessionHistoryKind.Tool && e.RunId is not null)
                                .ToDictionary(e => $"{e.RunId}:{e.InvocationId ?? e.CallId}", StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in group.Items)
        {
            if (item is MessageItemViewModel msg && expectedById.ContainsKey(msg.Id))
                ids.Add(msg.Id);
            else if (item is ToolActivityItemViewModel tool && toolByKey.TryGetValue(tool.CallId, out var entry))
                ids.Add(entry.Id);
        }

        return ids;
    }

    private static async Task<List<SessionHistoryItem>> ReadRunHistoryAsync(string storeRoot, string sessionId)
    {
        var catalog = (await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None))!;
        var items   = new List<SessionHistoryItem>();
        SessionHistoryCursor? cursor = null;
        while (true)
        {
            var pageResult = await catalog.ReadPageAsync(200, cursor, CancellationToken.None);
            foreach (var item in pageResult.Items)
                if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                    items.Add(item);
            if (pageResult.NextCursor is null) break;
            cursor = pageResult.NextCursor;
        }

        return items;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 0 ? (sorted[mid - 1] + sorted[mid]) / 2.0 : sorted[mid];
    }

    private static string CreateTempRoot(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static string CreateStoreRoot(string tempRoot)
    {
        var storeRoot = Path.Combine(tempRoot, "sessions");
        Directory.CreateDirectory(storeRoot);
        return storeRoot;
    }

    private static SessionViewModel CreatePage(
        DesktopSessionManager manager, string storeRoot, string workspaceRoot, string sessionId) =>
        new(manager, new DesktopSessionFactory(), workspaceRoot, sessionId, storeRoot, dispatch: action =>
        {
            action();
            return ValueTask.CompletedTask;
        })
        {
            ModelOptions = [new ModelChoice("offline", "offline")]
        };

    private static async Task<List<ExpectedEntry>> SeedSingleRunProcessAsync(
        string storeRoot, string sessionId, int totalItems, int bodyLength)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R4-A boundary test."));
        var turn = new SessionTurn("turn-1", "Boundary test", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var pad = new string('a', bodyLength);
        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        var batch = new List<SessionLogRecord>(totalItems);
        for (var i = 1; i <= totalItems; i++)
        {
            var item = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                Kind = SessionHistoryKind.Process, Text = $"Step {i}: {pad}"
            };
            batch.Add(new SessionLogRecord(string.Empty, "history",
                JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem)));
        }

        var appended = await writer.AppendRecordsAsync(batch, CancellationToken.None);
        return appended
            .Select((rec, idx) => new ExpectedEntry(idx + 1, rec.Id, SessionHistoryKind.Process, run.Id, null, null, null, false))
            .ToList();
    }

    private static async Task<List<ExpectedEntry>> SeedSingleRunExactBytesAsync(
        string storeRoot, string sessionId, int totalItems, long targetTotalBytes)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R4-A byte boundary test."));
        var turn = new SessionTurn("turn-1", "Byte boundary test", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var perItem = targetTotalBytes / totalItems;
        var rem     = targetTotalBytes % totalItems;

        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        var batch = new List<SessionLogRecord>(totalItems);
        for (var i = 0; i < totalItems; i++)
        {
            var desired = perItem + (i < rem ? 1 : 0);
            var text    = i == 0 && desired >= 3
                ? "中" + new string('a', (int)desired - 3)
                : new string('a', (int)desired);
            var item = new SessionHistoryItem
            {
                Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                Kind = SessionHistoryKind.Process, Text = text
            };
            batch.Add(new SessionLogRecord(string.Empty, "history",
                JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem)));
        }

        var appended = await writer.AppendRecordsAsync(batch, CancellationToken.None);
        return appended
            .Select((rec, idx) => new ExpectedEntry(idx + 1, rec.Id, SessionHistoryKind.Process, run.Id, null, null, null, false))
            .ToList();
    }

    private static async Task<List<ExpectedEntry>> SeedLongRun874Async(
        string storeRoot, string sessionId, int extraBodyBytes = 0)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R4-A 874 long-run synthetic test."));
        var turn = new SessionTurn("turn-1", "Implement refactor and verify.", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        const int processCount    = 402;
        const int totalCalls      = 472;
        const int notStartedCount = 3;
        const int editCount       = 38;
        const int writeCount      = 8;
        var executedCount         = totalCalls - notStartedCount;
        var totalGroup            = processCount + totalCalls;

        var expected        = new List<ExpectedEntry>(totalGroup);
        var records         = new List<ToolCallRecord>(totalCalls);
        var processWritten  = 0;
        var toolsWritten    = 0;
        var editsRemaining  = editCount;
        var writesRemaining = writeCount;

        using var writer = new SessionStoreWriter(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        for (var pos = 1; pos <= totalGroup; pos++)
        {
            var placeEditOrWrite = pos > 400 && (editsRemaining > 0 || writesRemaining > 0) && toolsWritten < totalCalls;
            var writeTool = placeEditOrWrite || (toolsWritten < totalCalls && (processWritten >= processCount || pos % 2 == 0));

            if (!writeTool)
            {
                processWritten++;
                var procText = extraBodyBytes > 0
                    ? $"Process step {processWritten}: " + new string('p', extraBodyBytes)
                    : $"Process step {processWritten}: inspecting files and state.";
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                    Kind = SessionHistoryKind.Process, Text = procText
                };
                var appendedProc = await writer.AppendRecordsAsync(
                    [new SessionLogRecord(string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                    CancellationToken.None);
                expected.Add(new ExpectedEntry(pos, appendedProc[0].Id, SessionHistoryKind.Process, run.Id, null, null, null, false));
                continue;
            }

            toolsWritten++;
            var isNotStarted = toolsWritten > executedCount;
            string toolName;
            bool   isEditOrWrite = false;
            if (placeEditOrWrite && editsRemaining > 0)
            {
                toolName      = "apply_patch";
                isEditOrWrite = true;
                editsRemaining--;
            }
            else if (placeEditOrWrite && writesRemaining > 0)
            {
                toolName      = "write_file";
                isEditOrWrite = true;
                writesRemaining--;
            }
            else
            {
                toolName = isNotStarted ? "run_shell" : "read_file";
            }

            var callId       = $"call-{toolsWritten}";
            var invocationId = $"inv-{toolsWritten}";
            var finalState   = isNotStarted ? ToolCallExecutionState.KnownNotStarted : ToolCallExecutionState.ConfirmedResult;
            var reason       = isNotStarted ? "cancelled before dispatch" : null;

            var intentRecord = new ToolCallRecord
            {
                CallId           = callId,
                InvocationId     = invocationId,
                ToolName         = toolName,
                Capability       = isNotStarted ? "shell.execute" : "fs.read",
                SideEffects      = !isNotStarted,
                Summary          = $"{toolName} #{toolsWritten}",
                NotStartedReason = null,
                State            = isNotStarted ? ToolCallExecutionState.KnownNotStarted : ToolCallExecutionState.UnknownResult
            };
            records.Add(intentRecord);
            run.RecordExecutionIntent(records.ToArray());
            await writer.CommitAsync(session, context, CancellationToken.None);

            var toolItem = new SessionHistoryItem
            {
                Id               = string.Empty,
                SessionId        = sessionId,
                TurnId           = turn.Id,
                RunId            = run.Id,
                Kind             = SessionHistoryKind.Tool,
                CallId           = callId,
                InvocationId     = invocationId,
                ToolName         = toolName,
                Capability       = isNotStarted ? "shell.execute" : "fs.read",
                Summary          = $"{toolName} #{toolsWritten}",
                NotStartedReason = reason,
                State            = finalState.ToString(),
                Succeeded        = isNotStarted ? null : true,
                Stdout           = isNotStarted
                    ? null
                    : extraBodyBytes > 0
                        ? $"ok:{toolName}:{toolsWritten}:" + new string('o', extraBodyBytes)
                        : $"ok:{toolName}:{toolsWritten}"
            };
            var appendedTool = await writer.AppendRecordsAsync(
                [new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(toolItem, SessionHistoryJsonContext.Default.SessionHistoryItem))],
                CancellationToken.None);
            intentRecord.State            = finalState;
            intentRecord.NotStartedReason = reason;
            run.RecordExecutionIntent(records.ToArray());
            await writer.CommitAsync(session, context, CancellationToken.None);
            expected.Add(new ExpectedEntry(pos, appendedTool[0].Id, SessionHistoryKind.Tool, run.Id, toolName, callId, invocationId, isEditOrWrite));
        }

        return expected;
    }

    private static void TryDelete(string path)
    {
        if (!Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception ex) { TestContext.Error.WriteLine($"Cleanup failed for '{path}': {ex.Message}"); }
    }

    private sealed record ExpectedEntry(
        int     DisplayPos,
        string  Id,
        string  Kind,
        string? RunId,
        string? ToolName,
        string? CallId,
        string? InvocationId,
        bool    IsEditOrWrite);
}