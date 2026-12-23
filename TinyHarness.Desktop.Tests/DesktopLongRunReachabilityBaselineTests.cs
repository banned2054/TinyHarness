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
            TryDelete(tempRoot);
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
                Assert.That(group.TruncatedItemCount, Is.GreaterThan(0));
            }
        }
        finally
        {
            TryDelete(tempRoot);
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
        var catalog = (await SessionHistoryCatalog.LoadAsync(storeRoot, sessionId, CancellationToken.None))!;
        var items   = new List<SessionHistoryItem>();
        SessionHistoryCursor? cursor = null;
        while (true)
        {
            var pageResult = await catalog.ReadPageAsync(200, cursor, CancellationToken.None);
            foreach (var item in pageResult.Items)
            {
                if (item.Kind is SessionHistoryKind.Process or SessionHistoryKind.Tool)
                    items.Add(item);
            }

            if (pageResult.NextCursor is null) break;
            cursor = pageResult.NextCursor;
        }

        return items;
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

        using var writer = new SessionStoreWriter(storeRoot, sessionId);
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

        var appended = await writer.AppendRecordsAsync(batch, CancellationToken.None);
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
