using System.Reflection;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>R0 Desktop 长 Run 历史可达性基线诊断：统一验证条数预算、4 MiB 字节预算及短/长正文 874 项生命周期。</para>
///     <para>R0 Desktop long-run reachability baseline: unified tests for item budget, 4 MiB byte budget, and 874-item lifecycles.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopLongRunReachabilityBaselineTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);

    private static readonly SessionModelIdentity Model =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    private static readonly int[] KeyPositions = [1, 400, 401, 446, 474, 475, 486, 874];

    [TestCase(399)]
    [TestCase(400)]
    [TestCase(401)]
    public async Task SingleRunItemCountBoundary_ReconcilesMountedVsPersisted(int totalItems)
    {
        var tempRoot = CreateTempRoot("th-r0-desk-b");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"{totalItems:x32}";
            var expected  = await SeedSingleRunProcessAsync(storeRoot, sessionId, totalItems, bodyLength: 64);

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var group = ExpandSingleGroup(page);
            var match = AssertAndMatchGroup(group, expected);
            var miss  = MissingPositions(expected, match.MatchedIds);

            TestContext.Out.WriteLine(
                $"Boundary {totalItems}: expected={expected.Count}, groupItems={match.TotalRows}, " +
                $"messages={match.MessageRows}, tools={match.ToolRows}, missing={miss.Count}, " +
                $"truncated={group.TruncatedItemCount}, mountedRanges={FormatRanges(match.MatchedPositions)}, " +
                $"missingRanges={FormatRanges(miss)}, hasEarlier={page.HasEarlierHistory}, hasLater={page.HasLaterHistory}");

            if (totalItems <= 400)
            {
                Assert.That(miss.Count, Is.EqualTo(0));
                Assert.That(group.TruncatedItemCount, Is.EqualTo(0));
            }
            else
            {
                Assert.That(group.Items.Count, Is.LessThanOrEqualTo(400));
            }
        }
        finally
        {
            await DesktopSessionHistory.DeleteHistoryRootAsync(tempRoot);
        }
    }

    [TestCase(4 * 1024 * 1024 - 1, true)]
    [TestCase(4 * 1024 * 1024,     true)]
    [TestCase(4 * 1024 * 1024 + 1, false)]
    public async Task SingleRunByteBudgetBoundary_ReconcilesExactUtf8Bytes(long targetTotalBytes, bool expectAllMounted)
    {
        var tempRoot = CreateTempRoot("th-r0-desk-bytes");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"b{targetTotalBytes:x31}";
            const int totalItems = 128;

            var (expected, seededUtf8) = await SeedSingleRunExactBytesAsync(
                storeRoot, sessionId, totalItems, targetTotalBytes);

            // 关闭写者后通过真实 SessionHistoryCatalog 分页重读并独立复算 UTF-8 正文总量。
            var persisted = await ReadRunHistoryAsync(storeRoot, sessionId);
            var rereadUtf8 = persisted.Sum(ComputeResidentBytes);
            Assert.That(seededUtf8, Is.EqualTo(targetTotalBytes));
            Assert.That(persisted.Count, Is.EqualTo(totalItems));
            Assert.That(persisted.Select(i => i.Id), Is.EqualTo(expected.Select(e => e.Id)));
            Assert.That(rereadUtf8, Is.EqualTo(targetTotalBytes));

            var bytesById = persisted.ToDictionary(i => i.Id, ComputeResidentBytes, StringComparer.Ordinal);

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var group = ExpandSingleGroup(page);
            var match = AssertAndMatchGroup(group, expected);
            var miss  = MissingPositions(expected, match.MatchedIds);
            var mountedUtf8 = match.MatchedIds.Sum(id => bytesById[id]);

            TestContext.Out.WriteLine(
                $"ByteBoundary target={targetTotalBytes}: items={totalItems}, rereadBytes={rereadUtf8}, " +
                $"mounted={match.TotalRows}, mountedBytes={mountedUtf8}, residentBodyBytes={group.ResidentBodyBytes}, " +
                $"truncated={group.TruncatedItemCount}, mountedRanges={FormatRanges(match.MatchedPositions)}, " +
                $"missingRanges={FormatRanges(miss)}");

            Assert.That(group.ResidentBodyBytes, Is.EqualTo(mountedUtf8));
            if (expectAllMounted)
            {
                Assert.That(match.TotalRows, Is.EqualTo(totalItems));
                Assert.That(group.TruncatedItemCount, Is.EqualTo(0));
            }
            else
            {
                Assert.That(group.ResidentBodyBytes, Is.LessThanOrEqualTo(4L * 1024 * 1024));
                Assert.That(group.LogicalItemCount, Is.EqualTo(totalItems));
                Assert.That(group.HasEarlierItems, Is.True, "超过 4 MiB 驻留预算的更早条目保持可补读。");
                Assert.That(group.TruncatedItemCount, Is.Zero, "目录支撑的组不再永久截断。");
            }
        }
        finally
        {
            await DesktopSessionHistory.DeleteHistoryRootAsync(tempRoot);
        }
    }

    [Test]
    [Explicit("Opt-in R0 Desktop baseline diagnostic: 874 persisted process records reopen check.")]
    public async Task LongRun874_ReopenAndExpand_ReportsReachabilityOfKeyPositionsAndEdits()
    {
        var tempRoot = CreateTempRoot("th-r0-desk-874");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = "00000000000000000000000000000874";
            var expected  = await SeedLongRun874Async(storeRoot, sessionId);
            var editIds   = IdsForTool(expected, "apply_patch");
            var writeIds  = IdsForTool(expected, "write_file");

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var group = ExpandSingleGroup(page);
            var match = AssertAndMatchGroup(group, expected);
            var miss  = MissingPositions(expected, match.MatchedIds);

            TestContext.Out.WriteLine(
                $"Desktop874 ReopenOnly: expected={expected.Count}, groupItems={match.TotalRows}, " +
                $"messages={match.MessageRows}, tools={match.ToolRows}, truncated={group.TruncatedItemCount}, " +
                $"mountedRanges={FormatRanges(match.MatchedPositions)}, missingRanges={FormatRanges(miss)}, " +
                $"edits={editIds.Count(match.MatchedIds.Contains)}/{editIds.Count}, " +
                $"writes={writeIds.Count(match.MatchedIds.Contains)}/{writeIds.Count}");
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    [Test]
    [Explicit("Opt-in R0 Desktop lifecycle baseline: short-body 874-item active Run, settle, reopen, and bi-dir probes.")]
    public Task LongRun874_ActiveRunLifecycle_CompletionAndReopen_ReconcilesRanges() =>
        RunLongRun874LifecycleAsync("ShortBody874", "00000000000000000000000000000874", extraBodyBytes: 0);

    [Test]
    [Explicit("Opt-in R0 Desktop lifecycle baseline: long-body (~4.68 MiB) 874-item active Run, settle, reopen, and bi-dir probes.")]
    public Task LongRun874_LongBody_472MiB_ActiveCompletionAndReopen_ReconcilesRanges() =>
        RunLongRun874LifecycleAsync("LongBody874", "00000000000000000000000000004720", extraBodyBytes: 5_600);

    private static async Task RunLongRun874LifecycleAsync(string label, string sessionId, int extraBodyBytes)
    {
        var tempRoot = CreateTempRoot($"th-r0-{label.ToLowerInvariant()}");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var expected  = await SeedLongRun874Async(storeRoot, sessionId, extraBodyBytes);
            var editIds   = IdsForTool(expected, "apply_patch");
            var writeIds  = IdsForTool(expected, "write_file");

            // 通过真实 SessionHistoryCatalog 分页读取全部 874 条持久化历史作为活动事件回放输入。
            var liveItems = await ReadRunHistoryAsync(storeRoot, sessionId);
            var bytesById = liveItems.ToDictionary(i => i.Id, ComputeResidentBytes, StringComparer.Ordinal);
            var totalBytes = liveItems.Sum(ComputeResidentBytes);

            Assert.That(liveItems.Count, Is.EqualTo(874));
            Assert.That(liveItems.Select(i => i.Id), Is.EqualTo(expected.Select(e => e.Id)));
            Assert.That(liveItems.Count(i => i.Kind == SessionHistoryKind.Process), Is.EqualTo(402));
            Assert.That(liveItems.Count(i => i.Kind == SessionHistoryKind.Tool), Is.EqualTo(472));
            Assert.That(editIds.Count, Is.EqualTo(38));
            Assert.That(writeIds.Count, Is.EqualTo(8));
            TestContext.Out.WriteLine($"{label}: persisted={liveItems.Count}, totalResidentBytes={totalBytes}");

            // 阶段 1：活动 Run 实时回放与真实 SettleHistoryBudgetAsync 结算。
            HashSet<string> settledReachable;
            await using (var liveManager = new DesktopSessionManager())
            {
                var livePage = CreatePage(liveManager, storeRoot, tempRoot, sessionId);
                livePage.IsSelected = true;
                livePage.ApplyLiveEvent(new DesktopEvent("state", "run-1", "running"));

                for (var i = 0; i < liveItems.Count; i++)
                {
                    livePage.ApplyLiveEvent(new DesktopEvent("history", "run-1", History: liveItems[i]));
                    var count = i + 1;
                    if (count is 399 or 400 or 401 or 874)
                    {
                        var g = livePage.Items.OfType<ProcessGroupItemViewModel>().Single();
                        var m = AssertAndMatchGroup(g, expected);
                        var expectedPrefix = expected.Take(count).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
                        Assert.That(m.MatchedIds.SetEquals(expectedPrefix), Is.True,
                                    $"{label} Active-{count} must mount exact replayed prefix.");
                        Assert.That(g.ResidentBodyBytes, Is.EqualTo(m.MatchedIds.Sum(id => bytesById[id])));
                        LogStage(label, $"Active-{count}", g, m, editIds, writeIds);
                    }
                }

                // 测试侧模拟活动状态结束，然后调用真实 SettleHistoryBudgetAsync。
                typeof(SessionViewModel).GetField("_activeRunId", BindingFlags.Instance | BindingFlags.NonPublic)!
                                        .SetValue(livePage, null);
                await (Task)typeof(SessionViewModel).GetMethod("SettleHistoryBudgetAsync",
                    BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(livePage, null)!;

                var settledGroup = ExpandSingleGroup(livePage);
                var settledInit  = AssertAndMatchGroup(settledGroup, expected);
                Assert.That(settledGroup.ResidentBodyBytes, Is.EqualTo(settledInit.MatchedIds.Sum(id => bytesById[id])));
                LogStage(label, "Settled", settledGroup, settledInit, editIds, writeIds);

                settledReachable = await ProbeBidirectionalAsync(livePage, expected, settledInit.MatchedIds);
                LogReachable(label, "Settled-BiDir", expected, settledReachable, editIds, writeIds);
            }

            // 阶段 2：释放活动页面后重新打开同一会话并执行同样的双向视口补读。
            await using var manager = new DesktopSessionManager();
            var reopened = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(reopened);

            var reopenGroup = ExpandSingleGroup(reopened);
            var reopenInit  = AssertAndMatchGroup(reopenGroup, expected);
            Assert.That(reopenGroup.ResidentBodyBytes, Is.EqualTo(reopenInit.MatchedIds.Sum(id => bytesById[id])));
            LogStage(label, "Reopen", reopenGroup, reopenInit, editIds, writeIds);

            var reopenReachable = await ProbeBidirectionalAsync(reopened, expected, reopenInit.MatchedIds);
            LogReachable(label, "Reopen-BiDir", expected, reopenReachable, editIds, writeIds);

            // 集合分析：A = 收尾后可达，B = 重开后可达。
            var union     = new HashSet<string>(settledReachable, StringComparer.Ordinal);
            union.UnionWith(reopenReachable);
            var intersect = new HashSet<string>(settledReachable, StringComparer.Ordinal);
            intersect.IntersectWith(reopenReachable);
            var neither   = expected.Where(e => !union.Contains(e.Id)).Select(e => e.DisplayPos).ToList();

            TestContext.Out.WriteLine(
                $"{label} SetAnalysis: A={settledReachable.Count}, B={reopenReachable.Count}, " +
                $"Union={union.Count}, Intersect={intersect.Count}, " +
                $"Neither={neither.Count} ({FormatRanges(neither)}), " +
                $"UnreachableEdits={editIds.Count(id => !union.Contains(id))}/{editIds.Count}, " +
                $"UnreachableWrites={writeIds.Count(id => !union.Contains(id))}/{writeIds.Count}");

            foreach (var pos in KeyPositions)
            {
                var entry = expected[pos - 1];
                TestContext.Out.WriteLine(
                    $"  {label} pos={pos,3} kind={entry.Kind} tool={entry.ToolName ?? "-"} " +
                    $"settledA={settledReachable.Contains(entry.Id)} reopenB={reopenReachable.Contains(entry.Id)}");
            }
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    private static async Task<HashSet<string>> ProbeBidirectionalAsync(
        SessionViewModel             page,
        IReadOnlyList<ExpectedEntry> expected,
        HashSet<string>              initialIds)
    {
        var reachable = new HashSet<string>(initialIds, StringComparer.Ordinal);
        for (var round = 0; round < 2; round++)
        {
            page.UpdateViewport(new TimelineViewport(400, 0, 1000, null, null));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            var gTop = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            reachable.UnionWith(AssertAndMatchGroup(gTop, expected).MatchedIds);

            page.UpdateViewport(new TimelineViewport(400, 600, 1000, null, null));
            await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
            var gBot = page.Items.OfType<ProcessGroupItemViewModel>().Single();
            reachable.UnionWith(AssertAndMatchGroup(gBot, expected).MatchedIds);

            gBot.ToggleCommand.Execute(null);
            gBot.ToggleCommand.Execute(null);
            reachable.UnionWith(AssertAndMatchGroup(gBot, expected).MatchedIds);
        }

        return reachable;
    }

    private static async Task<List<SessionHistoryItem>> ReadRunHistoryAsync(string storeRoot, string sessionId)
    {
        var catalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(storeRoot), sessionId, CancellationToken.None))!;
        var items   = new List<SessionHistoryItem>();
        (long, int)? anchor = null;
        while (true)
        {
            var direction = anchor is null ? HistoryWindowDirection.Tail : HistoryWindowDirection.Earlier;
            var page = await catalog.ReadWindowAsync(new HistoryWindowRequest(direction, anchor, 200,
                SessionHistoryPagingLimits.MaxPageBytes), CancellationToken.None);
            items.InsertRange(0, page.Items.Where(item => item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool));
            if (!page.HasEarlier) return items;
            anchor = (page.Items[0].Sequence, page.RecordIndexes[0]);
        }
    }

    private static ProcessGroupItemViewModel ExpandSingleGroup(SessionViewModel page)
    {
        var group = page.Items.OfType<ProcessGroupItemViewModel>().SingleOrDefault();
        Assert.That(group, Is.Not.Null, "Expected a single process group.");
        if (!group!.IsExpanded) group.ToggleCommand.Execute(null);
        return group;
    }

    private static GroupMatchResult AssertAndMatchGroup(
        ProcessGroupItemViewModel    group,
        IReadOnlyList<ExpectedEntry> expected)
    {
        var match = MatchGroupItems(group, expected);
        Assert.That(match.TotalRows, Is.GreaterThan(0), "Mounted group must not be empty.");
        Assert.That(match.UnknownRows, Is.EqualTo(0), "No mounted row may be unmatched.");
        Assert.That(match.DuplicateRows, Is.EqualTo(0), "No expected ID may match twice.");
        Assert.That(match.OtherRows, Is.EqualTo(0), "No unexpected row types.");
        Assert.That(match.IsOrdered, Is.True, "Mounted items must preserve relative display order.");
        Assert.That(match.MatchedProcess + match.MatchedTool, Is.EqualTo(match.TotalRows),
                    "Direct row count must reconcile with identity-matched count.");
        return match;
    }

    private static void LogStage(
        string                    label,
        string                    stage,
        ProcessGroupItemViewModel group,
        GroupMatchResult          match,
        HashSet<string>           editIds,
        HashSet<string>           writeIds) =>
        TestContext.Out.WriteLine(
            $"{label} {stage}: mounted={match.TotalRows}, bodyBytes={group.ResidentBodyBytes}, " +
            $"ranges={FormatRanges(match.MatchedPositions)}, truncated={group.TruncatedItemCount}, " +
            $"edits={editIds.Count(match.MatchedIds.Contains)}, writes={writeIds.Count(match.MatchedIds.Contains)}");

    private static void LogReachable(
        string                       label,
        string                       stage,
        IReadOnlyList<ExpectedEntry> expected,
        HashSet<string>              reachable,
        HashSet<string>              editIds,
        HashSet<string>              writeIds)
    {
        var pos = expected.Where(e => reachable.Contains(e.Id)).Select(e => e.DisplayPos).ToList();
        TestContext.Out.WriteLine(
            $"{label} {stage}: reachable={reachable.Count}, ranges={FormatRanges(pos)}, " +
            $"edits={editIds.Count(reachable.Contains)}, writes={writeIds.Count(reachable.Contains)}");
    }

    private static HashSet<string> IdsForTool(IReadOnlyList<ExpectedEntry> expected, string toolName) =>
        expected.Where(e => e.ToolName == toolName).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

    private static List<int> MissingPositions(IReadOnlyList<ExpectedEntry> expected, HashSet<string> presentIds) =>
        expected.Where(e => !presentIds.Contains(e.Id)).Select(e => e.DisplayPos).ToList();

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
        DesktopSessionManager manager,
        string                storeRoot,
        string                workspaceRoot,
        string                sessionId) =>
        new(manager, new DesktopSessionFactory(), workspaceRoot, sessionId, storeRoot, dispatch: action =>
        {
            action();
            return ValueTask.CompletedTask;
        })
        {
            ModelOptions = [new ModelChoice("offline", "offline")]
        };

    private static async Task LoadPageAsync(SessionViewModel page)
    {
        page.IsSelected = true;
        await page.EnsureHistoryLoadedAsync();
        page.UpdateViewport(new TimelineViewport(600, 0, 600, null, null));
        await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static GroupMatchResult MatchGroupItems(
        ProcessGroupItemViewModel    group,
        IReadOnlyList<ExpectedEntry> expected)
    {
        var expectedById = expected.ToDictionary(e => e.Id, StringComparer.Ordinal);
        // 正式历史工具行的关联键为 "{RunId}:{InvocationId ?? CallId}"，不是原始 CallId。
        var toolByKey = expected
            .Where(e => e.Kind == SessionHistoryKind.Tool && e.RunId is not null)
            .ToDictionary(e => $"{e.RunId}:{e.InvocationId ?? e.CallId}", e => e, StringComparer.Ordinal);

        var matchedIds       = new HashSet<string>(StringComparer.Ordinal);
        var matchedPositions = new List<int>(group.Items.Count);
        var messageRows      = 0;
        var toolRows         = 0;
        var otherRows        = 0;
        var matchedProcess   = 0;
        var matchedTool      = 0;
        var unknownRows      = 0;
        var duplicateRows    = 0;
        var isOrdered        = true;
        var lastPos          = 0;

        foreach (var item in group.Items)
        {
            if (item is MessageItemViewModel msg)
            {
                messageRows++;
                if (expectedById.TryGetValue(msg.Id, out var entry))
                {
                    if (!matchedIds.Add(entry.Id)) duplicateRows++;
                    else
                    {
                        matchedProcess++;
                        matchedPositions.Add(entry.DisplayPos);
                        if (entry.DisplayPos < lastPos) isOrdered = false;
                        lastPos = entry.DisplayPos;
                    }
                }
                else
                {
                    unknownRows++;
                }
            }
            else if (item is ToolActivityItemViewModel tool)
            {
                toolRows++;
                if (toolByKey.TryGetValue(tool.CallId, out var entry))
                {
                    if (!matchedIds.Add(entry.Id)) duplicateRows++;
                    else
                    {
                        matchedTool++;
                        matchedPositions.Add(entry.DisplayPos);
                        if (entry.DisplayPos < lastPos) isOrdered = false;
                        lastPos = entry.DisplayPos;
                    }
                }
                else
                {
                    unknownRows++;
                }
            }
            else
            {
                otherRows++;
            }
        }

        return new GroupMatchResult(
            group.Items.Count, messageRows, toolRows, otherRows,
            matchedProcess, matchedTool, unknownRows, duplicateRows,
            isOrdered, matchedIds, matchedPositions);
    }

    private static string FormatRanges(IEnumerable<int> positions)
    {
        var sorted = positions.Distinct().OrderBy(p => p).ToArray();
        if (sorted.Length == 0) return "(none)";
        var parts = new List<string>();
        var start = sorted[0];
        var end   = sorted[0];
        for (var i = 1; i < sorted.Length; i++)
        {
            if (sorted[i] == end + 1) end = sorted[i];
            else
            {
                parts.Add(start == end ? $"{start}" : $"{start}-{end}");
                start = end = sorted[i];
            }
        }

        parts.Add(start == end ? $"{start}" : $"{start}-{end}");
        return string.Join(", ", parts);
    }

    private static long ComputeResidentBytes(SessionHistoryItem item) =>
        Utf8Bytes(item.Text) + Utf8Bytes(item.Reasoning) + Utf8Bytes(item.ArgumentsJson) + Utf8Bytes(item.Summary) +
        Utf8Bytes(item.Stdout) + Utf8Bytes(item.Stderr) + Utf8Bytes(item.PreparationError) +
        Utf8Bytes(item.NotStartedReason) + Utf8Bytes(item.State) + Utf8Bytes(item.OutputWarning);

    private static long Utf8Bytes(string? text) => text is null ? 0 : Encoding.UTF8.GetByteCount(text);

    private static async Task<List<ExpectedEntry>> SeedSingleRunProcessAsync(
        string storeRoot, string sessionId, int totalItems, int bodyLength)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop boundary test."));
        var turn = new SessionTurn("turn-1", "Boundary test", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var pad = new string('a', bodyLength);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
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

        var appended = await writer.AppendTimelineAsync(batch, CancellationToken.None);
        return appended
            .Select((rec, idx) => new ExpectedEntry(idx + 1, rec.Id, SessionHistoryKind.Process, run.Id, null, null, null, false))
            .ToList();
    }

    private static async Task<(List<ExpectedEntry> Expected, long ActualTotalBytes)> SeedSingleRunExactBytesAsync(
        string storeRoot, string sessionId, int totalItems, long targetTotalBytes)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop byte boundary test."));
        var turn = new SessionTurn("turn-1", "Byte boundary test", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var perItem = targetTotalBytes / totalItems;
        var rem     = targetTotalBytes % totalItems;

        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        var batch     = new List<SessionLogRecord>(totalItems);
        var totalUtf8 = 0L;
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
            totalUtf8 += ComputeResidentBytes(item);
            batch.Add(new SessionLogRecord(string.Empty, "history",
                JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem)));
        }

        var appended = await writer.AppendTimelineAsync(batch, CancellationToken.None);
        var expected = appended
            .Select((rec, idx) => new ExpectedEntry(idx + 1, rec.Id, SessionHistoryKind.Process, run.Id, null, null, null, false))
            .ToList();
        return (expected, totalUtf8);
    }

    private static async Task<List<ExpectedEntry>> SeedLongRun874Async(
        string storeRoot, string sessionId, int extraBodyBytes = 0)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop 874 reachability test."));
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

        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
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
                var appendedProc = await writer.AppendTimelineAsync(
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
            var appendedTool = await writer.AppendTimelineAsync(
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

    [TestCase(2_399)]
    [TestCase(2_400)]
    [TestCase(2_401)]
    [Explicit("Opt-in R0 Desktop scale boundary: 2,399 / 2,400 / 2,401 main timeline records.")]
    public async Task MainTimelineRecordBoundary_2399_2400_2401_ReconcilesWindowAndRecovery(int totalRecords)
    {
        var tempRoot = CreateTempRoot("th-r0-desk-2400");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"d{totalRecords:x31}";
            // 24 个 Run（顶层仅 24 项 << 600，每组约 100 项 << 400），独立触发 2,400 条主时间线记录边界。
            var expectedIds = await SeedMultiRunProcessRecordsAsync(storeRoot, sessionId, runCount: 24, totalRecords);

            var catalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(storeRoot), sessionId, CancellationToken.None))!;
            Assert.That(catalog.EntryCount, Is.EqualTo(totalRecords));

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var initialMountedCount = CollectMountedRecordIds(page, expectedIds).Count;
            var initialResident     = page.ResidentRecordCount;
            var initialTopLevel     = page.Items.Count;
            var initialWindowed     = page.IsWindowedHistory;
            var initialHasEarlier   = page.HasEarlierHistory;
            var initialHasLater     = page.HasLaterHistory;

            // 尝试向头部与尾部双向补读，验证是否存在可恢复路径与不可达范围。
            var seenIds = new HashSet<string>(CollectMountedRecordIds(page, expectedIds), StringComparer.Ordinal);
            for (var step = 0; step < 30 && page.HasEarlierHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 0, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }
            var afterEarlierHasEarlier = page.HasEarlierHistory;
            var afterEarlierHasLater   = page.HasLaterHistory;

            for (var step = 0; step < 30 && page.HasLaterHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 49_400, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }

            var missing = Enumerable.Range(1, totalRecords).Where(pos => !seenIds.Contains(expectedIds[pos - 1])).ToList();

            TestContext.Out.WriteLine(
                $"MainTimeline2400Boundary {totalRecords}: persisted={totalRecords}, catalog={catalog.EntryCount}, " +
                $"initialWindowed={initialWindowed}, initialMounted={initialMountedCount}, initialResident={initialResident}, " +
                $"initialTopLevel={initialTopLevel}, initialHasEarlier={initialHasEarlier}, initialHasLater={initialHasLater}, " +
                $"afterEarlier=(hasEarlier:{afterEarlierHasEarlier}, hasLater:{afterEarlierHasLater}), " +
                $"finalHasLater={page.HasLaterHistory}, totalReachable={seenIds.Count}/{totalRecords}, " +
                $"unreachableCount={missing.Count}, unreachableRanges={FormatRanges(missing)}");

            // 注意：MountedRecordCount 对每个 ProcessGroupItemViewModel 额外计入 +1（组头本身），
            // 因此 24 个 Run 的 2,399 / 2,400 条记录总计 2,423 / 2,424 > 2,400，会在补齐后触发单组淘汰；
            // 而 2,401 条在首屏即超过 FullTimelineRecords(2,400)，直接进入尾窗模式（仅挂载尾页 200 条）。
            Assert.That(initialResident, Is.LessThanOrEqualTo(2_400));
            Assert.That(missing.Count, Is.EqualTo(0), "All records around 2,400 boundary must be recoverable via bidirectional paging.");
            if (totalRecords > 2_400)
            {
                Assert.That(initialWindowed, Is.True);
                Assert.That(initialHasEarlier, Is.True);
                Assert.That(initialMountedCount, Is.LessThanOrEqualTo(SessionHistoryPagingLimits.MaxPageItems));
            }
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    [TestCase(599)]
    [TestCase(600)]
    [TestCase(601)]
    [Explicit("Opt-in R0 Desktop scale boundary: 599 / 600 / 601 top-level items.")]
    public async Task MainWindowTopLevelBoundary_599_600_601_ReconcilesEvictionAndRecovery(int totalTopLevel)
    {
        var tempRoot = CreateTempRoot("th-r0-desk-600");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"e{totalTopLevel:x31}";
            var expectedIds = await SeedTopLevelFinalMessagesAsync(storeRoot, sessionId, totalTopLevel, bodyBytesPerItem: 32);

            var catalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(storeRoot), sessionId, CancellationToken.None))!;
            Assert.That(catalog.EntryCount, Is.EqualTo(totalTopLevel));

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var initialMountedCount = CollectMountedRecordIds(page, expectedIds).Count;
            var initialTopLevel     = page.Items.Count;
            var initialResident     = page.ResidentRecordCount;
            var initialWindowed     = page.IsWindowedHistory;
            var initialHasEarlier   = page.HasEarlierHistory;
            var initialHasLater     = page.HasLaterHistory;
            var evictedInitially    = initialMountedCount < totalTopLevel;

            var seenIds = new HashSet<string>(CollectMountedRecordIds(page, expectedIds), StringComparer.Ordinal);
            for (var step = 0; step < 15 && page.HasEarlierHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 0, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }
            for (var step = 0; step < 15 && page.HasLaterHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 49_400, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }

            var missing = Enumerable.Range(1, totalTopLevel).Where(pos => !seenIds.Contains(expectedIds[pos - 1])).ToList();

            TestContext.Out.WriteLine(
                $"TopLevel600Boundary {totalTopLevel}: persisted={totalTopLevel}, catalog={catalog.EntryCount}, " +
                $"initialWindowed={initialWindowed}, initialMounted={initialMountedCount}, initialTopLevel={initialTopLevel}, " +
                $"initialResident={initialResident}, evicted={evictedInitially}, initialHasEarlier={initialHasEarlier}, " +
                $"initialHasLater={initialHasLater}, totalReachable={seenIds.Count}/{totalTopLevel}, " +
                $"unreachableCount={missing.Count}, unreachableRanges={FormatRanges(missing)}");

            // 注意：SessionViewModel.Items 含 1 项非历史占位/系统顶层项，因此 599 条 Final 消息对应 600 个顶层项不淘汰，
            // 600 条与 601 条分别达到 601 / 602 > 600 触发顶层项淘汰；被淘汰项均可通过双向补读完全恢复。
            Assert.That(initialTopLevel, Is.LessThanOrEqualTo(600));
            Assert.That(missing.Count, Is.EqualTo(0), "All top-level items around 600 boundary must be recoverable.");
            if (totalTopLevel <= 599)
            {
                Assert.That(initialMountedCount, Is.EqualTo(totalTopLevel));
                Assert.That(evictedInitially, Is.False);
            }
            else
            {
                Assert.That(evictedInitially, Is.True);
            }
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    [TestCase(32L * 1024 * 1024 - 1)]
    [TestCase(32L * 1024 * 1024)]
    [TestCase(32L * 1024 * 1024 + 1)]
    [Explicit("Opt-in R0 Desktop scale boundary: 32 MiB - 1 / 32 MiB / 32 MiB + 1 main window body bytes.")]
    public async Task MainWindowBodyBytesBoundary_32MiB_ReconcilesEvictionAndRecovery(long targetTotalBytes)
    {
        var tempRoot = CreateTempRoot("th-r0-desk-32m");
        try
        {
            var storeRoot = CreateStoreRoot(tempRoot);
            var sessionId = $"f{targetTotalBytes:x31}";
            const int totalItems = 64; // 每条约 512 KiB，64 顶层项 << 600 且不进过程组（无 4 MiB 组上限干扰）。
            var (expectedIds, actualSeededBytes) = await SeedTopLevelExactBytesAsync(storeRoot, sessionId, totalItems, targetTotalBytes);
            Assert.That(actualSeededBytes, Is.EqualTo(targetTotalBytes));

            var catalog = (await SessionHistoryCatalog.OpenContentAsync(await DesktopSessionHistory.DatabaseAsync(storeRoot), sessionId, CancellationToken.None))!;
            Assert.That(catalog.EntryCount, Is.EqualTo(totalItems));

            await using var manager = new DesktopSessionManager();
            var page = CreatePage(manager, storeRoot, tempRoot, sessionId);
            await LoadPageAsync(page);

            var initialMountedCount = CollectMountedRecordIds(page, expectedIds).Count;
            var initialTopLevel     = page.Items.Count;
            var initialResident     = page.ResidentRecordCount;
            var initialBodyBytes    = page.ResidentBodyBytes;
            var initialHasEarlier   = page.HasEarlierHistory;
            var initialHasLater     = page.HasLaterHistory;
            var evictedInitially    = initialMountedCount < totalItems;

            var seenIds = new HashSet<string>(CollectMountedRecordIds(page, expectedIds), StringComparer.Ordinal);
            for (var step = 0; step < 15 && page.HasEarlierHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 0, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }
            for (var step = 0; step < 15 && page.HasLaterHistory; step++)
            {
                page.UpdateViewport(new TimelineViewport(600, 49_400, 50_000, null, null));
                await page.HistoryPumpCompletion.WaitAsync(TimeSpan.FromSeconds(30));
                seenIds.UnionWith(CollectMountedRecordIds(page, expectedIds));
            }

            var missing = Enumerable.Range(1, totalItems).Where(pos => !seenIds.Contains(expectedIds[pos - 1])).ToList();

            TestContext.Out.WriteLine(
                $"MainWindow32MiBBoundary target={targetTotalBytes}: persisted={totalItems}, catalog={catalog.EntryCount}, " +
                $"initialMounted={initialMountedCount}, initialTopLevel={initialTopLevel}, initialResident={initialResident}, " +
                $"initialBodyBytes={initialBodyBytes}, evicted={evictedInitially}, initialHasEarlier={initialHasEarlier}, " +
                $"initialHasLater={initialHasLater}, totalReachable={seenIds.Count}/{totalItems}, " +
                $"unreachableCount={missing.Count}, unreachableRanges={FormatRanges(missing)}");

            Assert.That(missing.Count, Is.EqualTo(0), "All items around 32 MiB boundary must be recoverable.");
            if (targetTotalBytes <= 32L * 1024 * 1024)
            {
                Assert.That(initialMountedCount, Is.EqualTo(totalItems));
                Assert.That(initialBodyBytes, Is.EqualTo(targetTotalBytes));
                Assert.That(evictedInitially, Is.False);
            }
            else
            {
                Assert.That(initialBodyBytes, Is.LessThanOrEqualTo(32L * 1024 * 1024));
                Assert.That(evictedInitially, Is.True);
            }
        }
        finally
        {
            TryDelete(tempRoot);
        }
    }

    private static List<string> CollectMountedRecordIds(SessionViewModel page, IReadOnlyList<string> knownIds)
    {
        var known = knownIds.ToHashSet(StringComparer.Ordinal);
        var found = new List<string>();
        foreach (var item in page.Items)
        {
            if (item is MessageItemViewModel msg && known.Contains(msg.Id))
            {
                found.Add(msg.Id);
            }
            else if (item is ProcessGroupItemViewModel group)
            {
                foreach (var child in group.Items)
                {
                    if (child is MessageItemViewModel childMsg && known.Contains(childMsg.Id))
                        found.Add(childMsg.Id);
                }
            }
        }

        return found;
    }

    private static async Task<List<string>> SeedMultiRunProcessRecordsAsync(
        string storeRoot, string sessionId, int runCount, int totalRecords)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop 2400 boundary test."));
        for (var r = 1; r <= runCount; r++)
        {
            var turn = new SessionTurn($"turn-{r}", $"Turn {r}", FixedUtc);
            var run  = new SessionRun($"run-{r}", sessionId, turn.Id, FixedUtc);
            session.AddTurn(turn);
            turn.AddRun(run);
        }

        var ids = new List<string>(totalRecords);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        var perRun = totalRecords / runCount;
        var rem    = totalRecords % runCount;
        var seq    = 0;
        for (var r = 1; r <= runCount; r++)
        {
            var count = perRun + (r <= rem ? 1 : 0);
            var batch = new SessionLogRecord[count];
            for (var i = 0; i < count; i++)
            {
                seq++;
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = $"turn-{r}", RunId = $"run-{r}",
                    Kind = SessionHistoryKind.Process, Text = $"r{r}-step-{seq}"
                };
                batch[i] = new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }

            var appended = await writer.AppendTimelineAsync(batch, CancellationToken.None);
            foreach (var rec in appended) ids.Add(rec.Id);
        }

        return ids;
    }

    private static async Task<List<string>> SeedTopLevelFinalMessagesAsync(
        string storeRoot, string sessionId, int totalItems, int bodyBytesPerItem)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop 600 top-level boundary test."));
        var turn = new SessionTurn("turn-1", "Top-level boundary", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var pad = new string('f', bodyBytesPerItem);
        var ids = new List<string>(totalItems);
        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        const int batchSize = 200;
        for (var start = 1; start <= totalItems; start += batchSize)
        {
            var count = Math.Min(batchSize, totalItems - start + 1);
            var batch = new SessionLogRecord[count];
            for (var i = 0; i < count; i++)
            {
                var ordinal = start + i;
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                    Kind = SessionHistoryKind.Final, Text = $"reply-{ordinal}:{pad}"
                };
                batch[i] = new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }

            var appended = await writer.AppendTimelineAsync(batch, CancellationToken.None);
            foreach (var rec in appended) ids.Add(rec.Id);
        }

        return ids;
    }

    private static async Task<(List<string> Ids, long ActualTotalBytes)> SeedTopLevelExactBytesAsync(
        string storeRoot, string sessionId, int totalItems, long targetTotalBytes)
    {
        var session = new ChatSession(sessionId, Path.GetDirectoryName(storeRoot)!, Model, FixedUtc);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("R0 Desktop 32 MiB boundary test."));
        var turn = new SessionTurn("turn-1", "32 MiB boundary", FixedUtc);
        var run  = new SessionRun("run-1", sessionId, turn.Id, FixedUtc);
        session.AddTurn(turn);
        turn.AddRun(run);

        var perItem = targetTotalBytes / totalItems;
        var rem     = targetTotalBytes % totalItems;
        var ids     = new List<string>(totalItems);
        var totalUtf8 = 0L;

        using var writer = await DesktopSessionHistory.TimelineWriterAsync(storeRoot, sessionId);
        await writer.CommitAsync(session, context, CancellationToken.None);

        // 每批 4 条（~2 MiB << 8 MiB 单批上限），避免命中批次体积上限。
        const int batchSize = 4;
        for (var start = 0; start < totalItems; start += batchSize)
        {
            var count = Math.Min(batchSize, totalItems - start);
            var batch = new SessionLogRecord[count];
            for (var i = 0; i < count; i++)
            {
                var index   = start + i;
                var desired = perItem + (index < rem ? 1 : 0);
                var text    = index == 0 && desired >= 3
                    ? "中" + new string('b', (int)desired - 3)
                    : new string('b', (int)desired);
                var item = new SessionHistoryItem
                {
                    Id = string.Empty, SessionId = sessionId, TurnId = turn.Id, RunId = run.Id,
                    Kind = SessionHistoryKind.Final, Text = text
                };
                totalUtf8 += ComputeResidentBytes(item);
                batch[i] = new SessionLogRecord(string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
            }

            var appended = await writer.AppendTimelineAsync(batch, CancellationToken.None);
            foreach (var rec in appended) ids.Add(rec.Id);
        }

        return (ids, totalUtf8);
    }

    private static void TryDelete(string path)
    {
        if (!Directory.Exists(path)) return;
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex)
        {
            TestContext.Error.WriteLine($"Cleanup failed for '{path}': {ex.Message}");
        }
    }

    private sealed record GroupMatchResult(
        int             TotalRows,
        int             MessageRows,
        int             ToolRows,
        int             OtherRows,
        int             MatchedProcess,
        int             MatchedTool,
        int             UnknownRows,
        int             DuplicateRows,
        bool            IsOrdered,
        HashSet<string> MatchedIds,
        List<int>       MatchedPositions);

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
