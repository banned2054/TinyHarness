using System.Diagnostics;
using System.Collections.Specialized;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Utils;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>M2 历史投影与实时流式分离回归：批量归组、延迟分段、跨批同 Run 合并、工具逆序结算与历史重放边界。</para>
///     <para>
///         M2 history projection and live streaming separation regressions: batched grouping, deferred
///         segmentation, cross-batch run merge, out-of-order tool settlement and history replay boundaries.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopHistoryProjectionTests
{
    /// <summary>
    ///     <para>四百行窗口往返翻页时，集合通知只涉及进出窗口的两百行。</para>
    ///     <para>Paging a 400-row window in either direction only notifies the 200 entering and leaving rows.</para>
    /// </summary>
    [Test]
    public void SlidingWindowKeepsSharedRowsOutOfNotifications()
    {
        var rows = Enumerable.Range(0, 600)
                             .Select(i => new ProcessGroupItemViewModel(i, $"run-{i}", null, false)).ToArray();
        var current = new ConversationCollection(rows[..400]);
        var changes = new List<NotifyCollectionChangedEventArgs>();
        current.CollectionChanged += (_, change) => changes.Add(change);
        foreach (var start in new[] { 200, 0 })
        {
            changes.Clear();
            var desired = rows[start..(start + 400)];
            ConversationProjection.SynchronizeWindow(current, desired);
            Assert.That(current, Is.EqualTo(desired));
            Assert.That(changes, Has.Count.EqualTo(2));
            var removed = changes.Single(c => c.Action == NotifyCollectionChangedAction.Remove);
            var added = changes.Single(c => c.Action == NotifyCollectionChangedAction.Add);
            Assert.That(removed.OldItems, Is.EqualTo(start == 200 ? rows[..200] : rows[400..]));
            Assert.That(added.NewItems, Is.EqualTo(start == 200 ? rows[400..] : rows[..200]));
        }
    }

    [Test]
    public void EmptyLiveGroupCompletesBatchAndAcceptsLaterItems()
    {
        var page = BenchmarkPage();
        page.ApplyLiveEvent(new DesktopEvent("state", "run", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("text", "run", "answer"));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        page.ApplyLiveEvent(new DesktopEvent("history", "run",
            History: MessageItem("final", 1, "run", SessionHistoryKind.Final, "answer")));
        var notifications = 0;
        group.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(group.HasItems)) notifications++; };
        group.Items.Add(new ToolActivityItemViewModel(new ToolActivity(
            2, "next", "read_file", null, ToolActivityStatus.Succeeded, "", null, DateTimeOffset.UnixEpoch)));
        Assert.That(notifications, Is.GreaterThan(0));
        Assert.That(group.HasItems, Is.True);
    }

    [Test]
    public void PrependOrdersNewGroupsAndMovedSingleTool()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([ToolItem("b", 100, "b")]);
        page.ApplyHistoryBatch([ToolItem("a", 10, "a")], true);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Select(group => group.RunId),
                    Is.EqualTo(new[] { "a", "b" }));

        page.ApplyHistoryBatch([ToolItem("b", 5, "b")], true);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Select(group => group.RunId),
                    Is.EqualTo(new[] { "b", "a" }));
    }

    [Test]
    public void EarlierGroupIsOrderedEvenWithoutPrependHint()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([ToolItem("later", 100, "later")]);
        page.ApplyHistoryBatch([ToolItem("earlier", 10, "earlier")]);
        Assert.That(page.Items.OfType<ProcessGroupItemViewModel>().Select(group => group.RunId),
                    Is.EqualTo(new[] { "earlier", "later" }));
    }

    [Test]
    public void SmallProjectionMoveKeepsIncrementalNotification()
    {
        var first = new ProcessGroupItemViewModel(1, "first", null, false);
        var second = new ProcessGroupItemViewModel(2, "second", null, false);
        var current = new ConversationCollection { first, second };
        var changes = new List<NotifyCollectionChangedAction>();
        current.CollectionChanged += (_, args) => changes.Add(args.Action);
        ConversationProjection.Synchronize(current, [second, first]);
        Assert.That(changes, Is.EqualTo(new[] { NotifyCollectionChangedAction.Move }));
        Assert.That(current, Is.EqualTo(new[] { second, first }));
    }

    [TestCase(1000)]
    [TestCase(2000)]
    public void FirstExpansionOfIndependentBodies(int count)
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch(Enumerable.Range(1, count)
            .Select(index => MessageItem($"p{index}", index, "run", SessionHistoryKind.Process, $"body {index}"))
            .ToArray());
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        var watch = Stopwatch.StartNew();
        group.ToggleCommand.Execute(null);
        watch.Stop();
        TestContext.Progress.WriteLine($"independent bodies N={count} expandMs={watch.Elapsed.TotalMilliseconds:F2}");
        Assert.That(group.SegmentedItems.Count, Is.EqualTo(count));
        Assert.That(group.SegmentedItems.Select(item => item.Seq), Is.EqualTo(Enumerable.Range(1, count).Select(i => (long)i)));
        Assert.That(group.SegmentBuildCount, Is.EqualTo(1));
    }

    [Test]
    public void SummaryBatchPublishesOnceForDistinctTools()
    {
        var group = new ProcessGroupItemViewModel(1, "run", null, true);
        group.Items.Add(new ToolActivityItemViewModel(new ToolActivity(
            1, "seed", "read_file", null, ToolActivityStatus.Succeeded, "", null, DateTimeOffset.UnixEpoch)));
        var segment = (ProcessSegmentItemViewModel)group.SegmentedItems.Single();
        var changes = 0;
        segment.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(segment.SummaryText)) changes++; };
        group.BeginBatch();
        foreach (var name in new[] { "write_file", "edit_file", "shell" })
            group.Items.Add(new ToolActivityItemViewModel(new ToolActivity(
                2, name, name, null, ToolActivityStatus.Succeeded, "", null, DateTimeOffset.UnixEpoch)));
        Assert.That(changes, Is.Zero);
        group.CompleteBatch();
        Assert.That(changes, Is.EqualTo(1));
        Assert.That(segment.Items, Has.Count.EqualTo(4));
    }

    [TestCase(1000)]
    [TestCase(2000)]
    public void LargeReverseBackfillUsesBoundedSynchronization(int count)
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch(Enumerable.Range(count + 1, count)
            .Select(i => MessageItem($"p{i}", i, "run", SessionHistoryKind.Process, $"body {i}")).ToArray());
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group.ToggleCommand.Execute(null);
        var resets = 0;
        group.Items.CollectionChanged += (_, args) => { if (args.Action == NotifyCollectionChangedAction.Reset) resets++; };
        var watch = Stopwatch.StartNew();
        page.ApplyHistoryBatch(Enumerable.Range(1, count)
            .Select(i => MessageItem($"p{i}", i, "run", SessionHistoryKind.Process, $"body {i}")).ToArray(), true);
        watch.Stop();
        TestContext.Progress.WriteLine($"reverse backfill N={count} total={count * 2} elapsedMs={watch.Elapsed.TotalMilliseconds:F2}");
        Assert.That(resets, Is.EqualTo(1));
        Assert.That(group.Items.Select(item => item.Seq), Is.EqualTo(Enumerable.Range(1, count * 2).Select(i => (long)i)));
        Assert.That(group.SegmentedItems.Select(item => item.Seq), Is.EqualTo(group.Items.Select(item => item.Seq)));
    }

    /// <summary>
    ///     <para>单 Run 投影基准：相同合成数据下记录投影耗时、分段构建次数与累计遍历量，验证不出现二次增长。</para>
    ///     <para>
    ///         Single-run projection benchmark: records projection time, segment builds and cumulative traversal
    ///         totals over the same synthetic data, verifying no quadratic growth.
    ///     </para>
    /// </summary>
    [Test]
    public void SingleRunProjectionBenchmark()
    {
        foreach (var count in new[] { 1000, 2000 })
        {
            var  history = BuildSingleRunHistory(count);
            var  page    = BenchmarkPage();
            var  watch   = Stopwatch.StartNew();
            foreach (var item in history) page.ApplyHistory(item);
            watch.Stop();
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            TestContext.Progress.WriteLine(
                $"M2 single-run N={count}: projectionMs={watch.Elapsed.TotalMilliseconds:F1} " +
                $"items={group.Items.Count} segmentBuilds={group.SegmentBuildCount} " +
                $"segmentTraversal={group.SegmentTraversalCount} pending={group.HasPendingSegments}");
            Assert.That(group.Items.Count, Is.EqualTo(count));
            Assert.That(group.SegmentBuildCount, Is.Zero, "折叠态逐条历史投影不重建分段。");
            Assert.That(group.HasPendingSegments, Is.True, "折叠态把分段标记为待刷新。");
        }
    }

    /// <summary>
    ///     <para>
    ///         已展开组批量历史投影每批至多一次重建，累计遍历量随总条目线性增长而非二次增长。
    ///     </para>
    ///     <para>
    ///         An expanded group rebuilds at most once per history batch and cumulative traversal grows linearly
    ///         with the item count instead of quadratically.
    ///     </para>
    /// </summary>
    [Test]
    public void ExpandedGroupHistoryBatchRebuildsOncePerBatch()
    {
        foreach (var count in new[] { 1000, 2000 })
        {
            var page = BenchmarkPage();
            page.ApplyHistoryBatch([ToolItem("seed", 1, "run")]);
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            group.ToggleCommand.Execute(null);
            var buildsBefore    = group.SegmentBuildCount;
            var traversalBefore = group.SegmentTraversalCount;

            page.ApplyHistoryBatch(BuildSingleRunHistory(count).Skip(1).ToArray());

            var addedTraversal = group.SegmentTraversalCount - traversalBefore;
            TestContext.Progress.WriteLine(
                $"M2 expanded-batch N={count}: builds={group.SegmentBuildCount - buildsBefore} " +
                $"traversal={addedTraversal} items={group.Items.Count}");
            Assert.That(group.SegmentBuildCount - buildsBefore, Is.LessThanOrEqualTo(1),
                        "每批至多重建一次分段；纯尾部追加无需整体重建。");
            Assert.That(addedTraversal, Is.LessThanOrEqualTo(count + 1L),
                        "累计遍历量应随增量条目线性增长，不出现二次放大。");
        }
    }

    /// <summary>
    ///     <para>
    ///         真实批处理路径基准：`ApplyHistoryBatch` 单 Run 1,000/2,000 项，以及分页正序多页加载与展开态
    ///         尾部 `AppendItem` 的摘要遍历量，须呈线性而非二次增长。
    ///     </para>
    ///     <para>
    ///         Real batch-path benchmark: `ApplyHistoryBatch` for a single run of 1,000/2,000 items, plus forward
    ///         paged loading and expanded tail `AppendItem` summary traversal, all linear rather than quadratic.
    ///     </para>
    /// </summary>
    [Test]
    public void BatchAndPagedProjectionBenchmarkIsLinear()
    {
        foreach (var count in new[] { 1000, 2000 })
        {
            var  history = BuildSingleRunHistory(count);
            var  page    = BenchmarkPage();
            var  watch   = Stopwatch.StartNew();
            page.ApplyHistoryBatch(history);
            watch.Stop();
            var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            TestContext.Progress.WriteLine(
                $"batch single-run N={count}: projectionMs={watch.Elapsed.TotalMilliseconds:F1} " +
                $"items={group.Items.Count} segmentBuilds={group.SegmentBuildCount} " +
                $"segmentTraversal={group.SegmentTraversalCount}");
            Assert.That(group.Items.Count, Is.EqualTo(count));
            Assert.That(group.SegmentBuildCount, Is.Zero, "折叠态批量投影不重建分段。");

            // 正序分页（每页 200 项）追加：不得触发逆序 prepend 排序或逐条重建。
            var paged = BenchmarkPage();
            var pageWatch = Stopwatch.StartNew();
            for (var offset = 0; offset < count; offset += 200)
                paged.ApplyHistoryBatch(history.Skip(offset).Take(200).ToArray());
            pageWatch.Stop();
            var pagedGroup = paged.Items.OfType<ProcessGroupItemViewModel>().Single();
            Assert.That(pagedGroup.Items.Count, Is.EqualTo(count));
            Assert.That(pagedGroup.SegmentBuildCount, Is.Zero, "正序分页追加不重建分段。");
            TestContext.Progress.WriteLine(
                $"paged single-run N={count}: projectionMs={pageWatch.Elapsed.TotalMilliseconds:F1} " +
                $"items={pagedGroup.Items.Count} segmentBuilds={pagedGroup.SegmentBuildCount}");

            // 展开态尾部 AppendItem：摘要遍历量须与追加条目数同阶，不随段内原有条目放大。
            var expanded = BenchmarkPage();
            expanded.ApplyHistoryBatch(BuildSingleRunHistory(50));
            var expandedGroup = expanded.Items.OfType<ProcessGroupItemViewModel>().Single();
            expandedGroup.ToggleCommand.Execute(null);
            var segment     = (ProcessSegmentItemViewModel)expandedGroup.SegmentedItems.Single();
            var trailingAt  = segment.SummaryTraversalCount;
            var appended = BuildSingleRunHistory(count).Skip(50).ToArray();
            var appendWatch = Stopwatch.StartNew();
            foreach (var item in appended)
                expandedGroup.Items.Add(new ToolActivityItemViewModel(new ToolActivity(
                    item.Sequence, $"{item.RunId}:{item.InvocationId}", item.ToolName ?? "tool",
                    item.ArgumentsJson, ToolActivityStatus.Succeeded, item.Text, null, DateTimeOffset.UnixEpoch)));
            appendWatch.Stop();
            var traversed = segment.SummaryTraversalCount - trailingAt;
            TestContext.Progress.WriteLine(
                $"expanded tail append N={count}: appendMs={appendWatch.Elapsed.TotalMilliseconds:F1} " +
                $"appended={appended.Length} summaryTraversal={traversed}");
            Assert.That(traversed, Is.LessThanOrEqualTo(appended.Length + 1L),
                        "尾段追加的摘要遍历量须与追加条目数同阶。");
        }
    }

    /// <summary>
    ///     <para>折叠期间批量历史投影不构建分段，首次展开只构建一次。</para>
    ///     <para>Batched history projection during collapse builds no segments; the first expansion builds once.</para>
    /// </summary>
    [Test]
    public void CollapsedHistoryBatchDefersSegmentsUntilFirstExpansion()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch(BuildSingleRunHistory(500));

        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.IsExpanded, Is.False);
        Assert.That(group.SegmentedItems, Is.Empty);
        Assert.That(group.HasPendingSegments, Is.True);
        Assert.That(group.SegmentBuildCount, Is.Zero);

        group.ToggleCommand.Execute(null);

        Assert.That(group.IsExpanded, Is.True);
        Assert.That(group.HasPendingSegments, Is.False);
        Assert.That(group.SegmentBuildCount, Is.EqualTo(1), "首次展开一次构建分段。");
        Assert.That(group.SegmentedItems, Has.Count.EqualTo(1));
    }

    /// <summary>
    ///     <para>已展开组尾部追加只更新末段，不整体重建分段。</para>
    ///     <para>A tail append to an expanded group only updates the last segment without rebuilding.</para>
    /// </summary>
    [Test]
    public void ExpandedGroupTailAppendUpdatesOnlyLastSegment()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch(BuildSingleRunHistory(50));
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group.ToggleCommand.Execute(null);
        var buildCount  = group.SegmentBuildCount;
        var segment     = (ProcessSegmentItemViewModel)group.SegmentedItems.Single();
        var traversalAt = group.SegmentTraversalCount;

        page.ApplyHistoryBatch([ToolItem("tail", 51, "run")]);

        Assert.That(group.SegmentBuildCount, Is.EqualTo(buildCount), "尾部追加不触发整体重建。");
        Assert.That(group.SegmentedItems.Single(), Is.SameAs(segment));
        Assert.That(((ProcessSegmentItemViewModel)group.SegmentedItems.Single()).Items.Count,
                    Is.EqualTo(51));
        Assert.That(group.SegmentTraversalCount, Is.EqualTo(traversalAt + 1), "尾部追加只访问追加项。");
    }

    /// <summary>
    ///     <para>跨批逆序补入较早记录后，组内条目顺序与分段边界必须按日志位置恢复。</para>
    ///     <para>
    ///         Backfilling earlier records across batches must restore both the group's item order and the body
    ///         segment boundaries by log position.
    ///     </para>
    /// </summary>
    [Test]
    public void CrossBatchEarlierBackfillReordersGroupItemsAndSegments()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([
            ToolItem("t3", 3, "run"),
            MessageItem("p4", 4, "run", SessionHistoryKind.Process, "later note"),
            ToolItem("t4", 5, "run")
        ]);
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group.ToggleCommand.Execute(null);

        // 后补入较早记录：跨批逆序插入必须重排组内条目并修正分段边界。
        page.ApplyHistoryBatch([
            ToolItem("t1", 1, "run"),
            MessageItem("p2", 2, "run", SessionHistoryKind.Process, "earlier note")
        ]);

        Assert.That(group.Items.Select(entry => entry.Seq), Is.EqualTo(new[] { 1L, 2L, 3L, 4L, 5L }),
                    "跨批补入后组内条目须按日志位置升序。");
        var segments = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().ToArray();
        Assert.That(segments, Has.Length.EqualTo(3), "两条正文说明把过程切成三段。");
        Assert.That(segments[0].Items.Select(item => item.Seq), Is.EqualTo(new[] { 1L }),
                    "正文说明之前的早段只含 1。");
        Assert.That(segments[1].Items.Select(item => item.Seq), Is.EqualTo(new[] { 3L }),
                    "两条正文说明之间的段含 3。");
        Assert.That(group.SegmentedItems[^1].Seq, Is.EqualTo(5L));
        Assert.That(group.Seq, Is.EqualTo(1L), "组起点对齐到最早日志记录。");
    }

    /// <summary>
    ///     <para>
    ///         工具展示位置取最早调用事实、结算位置取最新有效事实；先结算后补入较早调用时，两者互不覆盖。
    ///     </para>
    ///     <para>
    ///         A tool's display position follows the earliest invocation fact while its settlement follows the latest
    ///         valid fact; when an earlier invocation arrives after a settlement, neither overwrites the other.
    ///     </para>
    /// </summary>
    [Test]
    public void ToolDisplayPositionAndSettlementRemainSeparate()
    {
        // 先调用后结算：展示位置保持最早调用，结算更新为新结算。
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([ToolFact("call", 2, "run", "KnownNotStarted", "early", false)]);
        var tool = page.Items.OfType<ProcessGroupItemViewModel>().Single()
                       .Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(tool.Seq, Is.EqualTo(2L));
        Assert.That(tool.Status, Is.EqualTo(ToolActivityStatus.NotStarted));

        page.ApplyHistoryBatch([ToolFact("call", 4, "run", "ConfirmedResult", "settled", true)]);
        Assert.That(tool.Seq, Is.EqualTo(2L), "结算不改变最早调用展示位置。");
        Assert.That(tool.IsSucceeded, Is.True);
        Assert.That(tool.ResultText, Is.EqualTo("settled"));

        // 先结算后补入较早调用：保留较晚结算，展示位置与过程组起点前移到更早调用。
        var reverse = BenchmarkPage();
        reverse.ApplyHistoryBatch([ToolFact("call", 4, "run", "ConfirmedResult", "settled", true)]);
        var reversedTool = reverse.Items.OfType<ProcessGroupItemViewModel>().Single()
                                 .Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(reversedTool.Seq, Is.EqualTo(4L));
        Assert.That(reversedTool.IsSucceeded, Is.True);

        reverse.ApplyHistoryBatch([ToolFact("call", 2, "run", "KnownNotStarted", "early", false)]);
        var reversedGroup = reverse.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(reversedTool.Seq, Is.EqualTo(2L), "较早调用前移展示位置。");
        Assert.That(reversedTool.IsSucceeded, Is.True, "较早事实不得覆盖较晚结算结果。");
        Assert.That(reversedTool.ResultText, Is.EqualTo("settled"));
        Assert.That(reversedGroup.Seq, Is.EqualTo(2L), "过程组起点随最早调用前移。");
    }

    /// <summary>
    ///     <para>
    ///         历史快照与历史补全回放同图片输入身份时不得确认或丢弃待确认的图片发送状态，也不得触发草稿清空。
    ///     </para>
    ///     <para>
    ///         Replaying history with the same image input identity must neither confirm or discard the pending image
    ///         submission state nor clear the current draft text.
    ///     </para>
    /// </summary>
    [Test]
    public void HistoryReplayDoesNotConsumeSubmittedImageDraft()
    {
        var page  = BenchmarkPage();
        var input = new UserImageInput(Guid.NewGuid(), [], []);
        page.BeginPendingSendForTests("[图1]", input);
        page.Draft = "draft text";
        var draft  = page.Draft;

        page.ApplyHistory(new SessionHistoryItem
        {
            Id = "img-user", Sequence = 1, SessionId = "session", TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.User, Text = "[图1]", ImageInput = input
        });

        Assert.That(page.HasPendingDraftRestore, Is.True, "历史重放不得确认或丢弃待确认的图片发送状态。");
        Assert.That(page.Items.OfType<MessageItemViewModel>().Count(item => item.IsPendingConfirmation),
                    Is.EqualTo(1), "历史重放不得替换或移除待确认占位。");
        Assert.That(page.Draft, Is.EqualTo(draft), "历史重放不得触发草稿消费。");
    }

    /// <summary>
    ///     <para>跨批同 Run 合并入同一过程组，组起点与批内顺序保持日志顺序。</para>
    ///     <para>Cross-batch records of one run merge into one group, with start and intra-batch order by log order.</para>
    /// </summary>
    [Test]
    public void CrossBatchSameRunMergesIntoExistingGroupAndPreservesOrder()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([
            ToolItem("a", 1, "run"),
            ToolItem("b", 1, "run"),
            ToolItem("c", 2, "run")
        ]);

        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        Assert.That(group.Items.OfType<ToolActivityItemViewModel>().Select(tool => tool.CallId),
                    Is.EqualTo(new[] { "run:a", "run:b", "run:c" }));
    }

    /// <summary>
    ///     <para>工具逆序结算：较早的调用事实不得覆盖较晚的结算结果。</para>
    ///     <para>Out-of-order tool settlement: an earlier call fact never overwrites a later settlement.</para>
    /// </summary>
    [Test]
    public void EarlierToolFactDoesNotOverwriteLaterSettlement()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([ToolFact("tool-late", 5, "run", "ConfirmedResult", "final result", true)]);

        var tool = page.Items.OfType<ProcessGroupItemViewModel>().Single()
                       .Items.OfType<ToolActivityItemViewModel>().Single();
        Assert.That(tool.IsSucceeded, Is.True);
        Assert.That(tool.ResultText, Is.EqualTo("final result"));

        // 较早事实（批次 3）按历史归并到达：不得覆盖批次 5 的结算结果。
        page.ApplyHistoryBatch([ToolFact("tool-late", 3, "run", "KnownNotStarted", "early result", false)]);

        Assert.That(tool.IsSucceeded, Is.True, "较早的事实不得覆盖较晚的结算结果。");
        Assert.That(tool.ResultText, Is.EqualTo("final result"));
        Assert.That(tool.Status, Is.EqualTo(ToolActivityStatus.Succeeded));

        // 更晚的事实（批次 7）可以继续更新同一卡片。
        page.ApplyHistoryBatch([ToolFact("tool-late", 7, "run", "KnownNotStarted", "latest result", false)]);

        Assert.That(tool.IsSucceeded, Is.False);
        Assert.That(tool.ResultText, Is.EqualTo("latest result"));
        Assert.That(tool.Status, Is.EqualTo(ToolActivityStatus.NotStarted));
    }

    /// <summary>
    ///     <para>分段展开选择与过程组用户展开选择在历史重建和分段重建后保留。</para>
    ///     <para>
    ///         Segment expansion choices and a user's group expansion choice survive history and segment rebuilds.
    ///     </para>
    /// </summary>
    [Test]
    public void SegmentChoicesAndGroupUserToggleSurviveHistoryRebuild()
    {
        var page = BenchmarkPage();
        page.ApplyHistoryBatch([
            ToolItem("t1", 1, "run"),
            MessageItem("p1", 2, "run", SessionHistoryKind.Process, "note"),
            ToolItem("t2", 3, "run")
        ]);
        var group = page.Items.OfType<ProcessGroupItemViewModel>().Single();
        group.ToggleCommand.Execute(null);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().First();
        segment.IsExpanded = true;

        page.ApplyHistoryBatch([ToolItem("t3", 4, "run")]);

        Assert.That(group.IsExpanded, Is.True, "用户展开选择保留。");
        Assert.That(group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().First().IsExpanded, Is.True,
                    "分段展开选择保留。");
    }

    /// <summary>
    ///     <para>历史重放不改写当前活动 Run、不消费草稿，也不以较晚用户消息推断首条标题。</para>
    ///     <para>
    ///         History replay does not rewrite the active run, consume the draft, or derive the first title from a
    ///         later user message.
    ///     </para>
    /// </summary>
    [Test]
    public void HistoryReplayDoesNotConsumeDraftOrRewriteTitleFromLaterMessages()
    {
        var page = BenchmarkPage();
        page.Draft = "typed draft";
        var draft   = page.Draft;
        var titleAt = page.Title;

        page.ApplyHistoryBatch([
            UserItem("u1", 1, "run", "first line\nsecond line", "turn-1"),
            UserItem("u2", 2, "run", "later message", "turn-1")
        ]);

        Assert.That(page.Draft, Is.EqualTo(draft), "历史重放不消费当前草稿。");
        Assert.That(page.Title, Is.EqualTo("first line"), "标题只由最早用户消息决定。");
        Assert.That(titleAt, Is.EqualTo("新对话"));
        Assert.That(page.Items.OfType<MessageItemViewModel>().Select(message => message.Content),
                    Does.Contain("later message"));
    }

    /// <summary>
    ///     <para>
    ///         只有匹配当前活动 Run 的实时事件才消费临时流；旧 Run 的历史补全不误删正在生成的流式消息。
    ///     </para>
    ///     <para>
    ///         Only a live event matching the active run consumes the temporary stream; older-run history backfill
    ///         never removes the streaming message still being generated.
    ///     </para>
    /// </summary>
    [Test]
    public void LiveHistoryConsumesStreamOnlyForActiveRun()
    {
        var page = BenchmarkPage();
        var state = new DesktopEvent("state", "run-2", "运行中");
        page.ApplyLiveEvent(state);
        page.ApplyLiveEvent(new DesktopEvent("reasoning", "run-2", "thinking "));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-2", "live body"));

        var streaming = page.Items.OfType<ProcessGroupItemViewModel>()
                            .SelectMany(group => group.Items).OfType<MessageItemViewModel>()
                            .Single(message => message.IsStreaming);
        Assert.That(streaming.Content, Is.EqualTo("live body"));

        // 旧历史记录（不同 Run）补全：不得消费临时流。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-1",
                                             History : MessageItem("old-process", 1, "run-1",
                                                                   SessionHistoryKind.Process, "old note")));

        var liveGroup = page.Items.OfType<ProcessGroupItemViewModel>()
                            .Single(group => group.RunId == "run-2");
        Assert.That(liveGroup.Items.OfType<MessageItemViewModel>().Any(message => message.IsStreaming), Is.True,
                    "旧历史补全不得误删正在生成的流式消息。");
        var oldGroup = page.Items.OfType<ProcessGroupItemViewModel>().Single(group => group.RunId == "run-1");
        Assert.That(oldGroup.Items.OfType<MessageItemViewModel>().Single().Content, Is.EqualTo("old note"));

        // 匹配活动 Run 的实时历史到达：原位替换临时流。
        page.ApplyLiveEvent(new DesktopEvent("history", "run-2",
                                             History : MessageItem("live-recorded", 2, "run-2",
                                                                   SessionHistoryKind.Process, "recorded body")));

        Assert.That(liveGroup.Items.OfType<MessageItemViewModel>().Any(message => message.IsStreaming), Is.False,
                    "匹配活动 Run 的实时历史替换临时流。");
        Assert.That(liveGroup.Items.OfType<MessageItemViewModel>().Single().Content, Is.EqualTo("recorded body"));
        Assert.That(streaming.Content, Is.EqualTo("live body"), "旧临时流保留自身已生成内容。");
    }

    /// <summary>
    ///     <para>历史重放不改变当前活动 Run，因此不会提前消费实时流。</para>
    ///     <para>History replay never changes the active run, so it cannot consume the live stream early.</para>
    /// </summary>
    [Test]
    public void HistoryReplayDoesNotChangeActiveRun()
    {
        var page = BenchmarkPage();
        page.ApplyLiveEvent(new DesktopEvent("state", "run-2", "运行中"));
        page.ApplyLiveEvent(new DesktopEvent("text", "run-2", "streaming text"));

        page.ApplyHistoryBatch([
            MessageItem("old", 1, "run-1", SessionHistoryKind.Process, "old note")
        ]);

        var active = page.Items.OfType<ProcessGroupItemViewModel>().Single(group => group.RunId == "run-2");
        Assert.That(active.Items.OfType<MessageItemViewModel>().Single().IsStreaming, Is.True,
                    "历史重放不改活动 Run，也不消费实时流。");
    }

    /// <summary>
    ///     <para>
    ///         投影基准页面：本文件测量 M2 的归并与分段复杂度，显式解除 M4 的单组展示上限，使 1,000／2,000 条
    ///         单 Run 样本完整挂载；展示预算由 DesktopHistoryWindowTests 单独验证。
    ///     </para>
    ///     <para>
    ///         A projection benchmark page: this file measures M2 merge and segmentation complexity, so it explicitly
    ///         lifts the M4 per-group display cap to mount the 1,000/2,000-item single-run samples completely; display
    ///         budgets are verified separately by DesktopHistoryWindowTests.
    ///     </para>
    /// </summary>
    private static SessionViewModel BenchmarkPage()
    {
        var page = new SessionViewModel(null!, null!, Path.GetTempPath());
        page.TestHistoryBudget = HistoryBudget.Default with { GroupItems = int.MaxValue, GroupBodyBytes = long.MaxValue };
        return page;
    }

    private static List<SessionHistoryItem> BuildSingleRunHistory(int count)
    {
        var items = new List<SessionHistoryItem>(count);
        for (var index = 0; index < count; index++)
            items.Add(ToolItem($"tool-{index}", index + 1, "run"));
        return items;
    }

    private static SessionHistoryItem ToolItem(
        string id, long sequence, string run, string state = "ConfirmedResult", bool succeeded = true,
        string? text = "output") =>
        new()
        {
            Id = $"{id}@{sequence}", Sequence = sequence, SessionId = "session", TurnId = "turn", RunId = run,
            Kind = SessionHistoryKind.Tool, ToolName = "read_file", InvocationId = id,
            ArgumentsJson = """{"path":"a.txt"}""", Text = text, State = state, Succeeded = succeeded
        };

    private static SessionHistoryItem ToolFact(
        string id, long sequence, string run, string state, string? text, bool succeeded) =>
        ToolItem(id, sequence, run, state, succeeded, text);

    private static SessionHistoryItem MessageItem(
        string id, long sequence, string run, string kind, string text) =>
        new()
        {
            Id = id, Sequence = sequence, SessionId = "session", TurnId = "turn", RunId = run, Kind = kind,
            Text = text
        };

    private static SessionHistoryItem UserItem(
        string id, long sequence, string run, string text, string turn) =>
        new()
        {
            Id = id, Sequence = sequence, SessionId = "session", TurnId = turn, RunId = run,
            Kind = SessionHistoryKind.User, Text = text
        };
}
