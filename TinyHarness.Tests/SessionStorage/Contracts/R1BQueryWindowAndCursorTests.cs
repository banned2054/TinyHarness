namespace TinyHarness.Tests.SessionStorage.Contracts;

/// <summary>
///     <para>
///         验证 R1-B 查询窗口与游标契约：双向无重无漏正序分页、超长单 Run 独立窗口与分段定位、
///         统一 UTF-8 正文预算与超大项可前进占位及 Unicode 代理对安全切片、工具终态单调性与原地结算
///         RowVersion 一致性/重定位、历史补读不覆盖较新实时终态、游标作用域与跨身份拒绝及整轮复制。
///     </para>
///     <para>
///         Verifies R1-B query window and cursor contracts: bidirectional no-dup/no-gap forward paging,
///         independent long-run windows and segment seeking, uniform UTF-8 body budgets with forward-progress
///         oversized placeholders and surrogate-safe slicing, tool terminal monotonicity and RowVersion consistency,
///         live-delta reconciliation, cursor scope and stale/cross-identity rejection, and turn copy.
///     </para>
/// </summary>
public sealed class R1BQueryWindowAndCursorTests
{
    private const string StoreId   = "99999999999999999999999999999999";
    private const string SessionId = "33333333333333333333333333333333";

    [Test]
    public void BidirectionalPaging_HasNoDuplicatesNoGapsAndAlwaysReturnsForwardOrder()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        for (var i = 1; i <= 25; i++)
            store.AppendEntry(i, 0, $"disp-{i:D3}", "t1", "r1", null, "process", $"s-{i}", $"body-{i}");

        var backwardCollected = new List<TimelineEntryRecord>();
        var page              = store.SelectTail(TimelineWindowScope.Main, maxItems : 6, maxBodyBytes : 1024 * 1024);
        while (true)
        {
            AssertForwardOrder(page.Items);
            backwardCollected.InsertRange(0, page.Items);
            if (!page.HasEarlier) break;
            page = store.ReadEarlier(page.EarlierCursor!, maxItems : 6, maxBodyBytes : 1024 * 1024);
        }

        Assert.That(backwardCollected.Select(x => x.DisplayEntryId).ToArray(),
                    Is.EqualTo(Enumerable.Range(1, 25).Select(i => $"disp-{i:D3}").ToArray()));

        var forwardCollected = new List<TimelineEntryRecord>(page.Items);
        while (page.HasLater)
        {
            page = store.ReadLater(page.LaterCursor!, maxItems : 6, maxBodyBytes : 1024 * 1024);
            AssertForwardOrder(page.Items);
            forwardCollected.AddRange(page.Items);
        }

        Assert.That(forwardCollected.Select(x => x.DisplayEntryId).ToArray(),
                    Is.EqualTo(Enumerable.Range(1, 25).Select(i => $"disp-{i:D3}").ToArray()));

        var emptyLater = store.ReadLater(page.LaterCursor!, maxItems : 6, maxBodyBytes : 1024 * 1024);
        Assert.That(emptyLater.Items, Is.Empty);
        Assert.That(emptyLater.HasLater, Is.False);
    }

    [Test]
    public void SingleLongRun874_SupportsIndependentRunWindowAndSegmentSeeking()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        store.AppendEntry(1, 0, "u-1", "t1", null, null, "user", "prompt", "do big task");
        for (var i = 1; i <= 874; i++)
        {
            var isEdit = i is >= 401 and <= 446;
            var kind   = isEdit || i % 2 == 0 ? "tool" : "process";
            store.AppendEntry(i + 1, 0, $"r1-item-{i:D4}", "t1", "run-long",
                              kind == "tool" ? $"inv-{i:D4}" : null,
                              kind, isEdit ? "apply_patch" : $"step-{i}", $"content-{i}");
        }
        store.AppendEntry(876, 0, "final-1", "t1", "run-long", null, "final", "done", "final answer");
        store.AppendEntry(877, 0, "u-2", "t2", null, null, "user", "followup", "next");

        var segments = store.DescribeRunSegments("run-long", segmentSize : 100);
        Assert.That(segments, Has.Count.EqualTo(9));
        Assert.That(segments[4].StartOrdinal, Is.EqualTo(400));

        var around401 = store.ReadAroundKey(TimelineWindowScope.ForRun("run-long"), "r1-item-0401",
                                            beforeCount : 2, afterCount : 5);
        AssertForwardOrder(around401.Items);
        Assert.That(around401.HasEarlier, Is.True);
        Assert.That(around401.HasLater, Is.True);
        Assert.That(around401.Items.Select(x => x.DisplayEntryId), Does.Contain("r1-item-0401"));
        Assert.That(around401.Items.Select(x => x.DisplayEntryId), Does.Contain("r1-item-0406"));
        Assert.That(around401.Items.All(x => x.RunId == "run-long"), Is.True);
    }

    [Test]
    public void P2_02_OversizedItems_NeverExceedWindowByteBudgetAndStillAllowForwardAndBackwardProgress()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        // 首条超大、中间连续两条超大、末条超大，以及多字节中文和 UTF-16 代理对（😀）。
        store.AppendEntry(1, 0, "d-1", "t1", "r1", null, "process", "big-first", new string('中', 40));   // 120 UTF-8 bytes
        store.AppendEntry(2, 0, "d-2", "t1", "r1", null, "process", "ok-mid", "small-2");
        store.AppendEntry(3, 0, "d-3", "t1", "r1", null, "process", "big-mid1", new string('A', 200));
        store.AppendEntry(4, 0, "d-4", "t1", "r1", null, "process", "big-mid2", new string('B', 200));
        store.AppendEntry(5, 0, "d-5", "t1", "r1", null, "process", "ok-tail", "small-5");
        store.AppendEntry(6, 0, "d-6", "t1", "r1", null, "process", "big-last", "😀😀😀😀" + new string('Z', 100));

        // 零值与负值预算必须拒绝。
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SelectTail(TimelineWindowScope.Main, 2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.SelectTail(TimelineWindowScope.Main, 2, -10));

        // 预算 = 50 UTF-8 bytes，每页最多 2 项：从尾到头完整遍历不死循环、不漏项、不返回超限正文。
        var backwardIds = new List<string>();
        var page        = store.SelectTail(TimelineWindowScope.Main, maxItems : 2, maxBodyBytes : 50);
        while (true)
        {
            AssertForwardOrder(page.Items);
            foreach (var item in page.Items)
            {
                if (item.BodyText is not null)
                    Assert.That(System.Text.Encoding.UTF8.GetByteCount(item.BodyText), Is.LessThanOrEqualTo(50));
            }
            backwardIds.InsertRange(0, page.Items.Select(i => i.DisplayEntryId));
            if (!page.HasEarlier) break;
            page = store.ReadEarlier(page.EarlierCursor!, maxItems : 2, maxBodyBytes : 50);
        }
        Assert.That(backwardIds, Is.EqualTo(new[] { "d-1", "d-2", "d-3", "d-4", "d-5", "d-6" }));

        // ReadAroundKey 同样遵守 50 字节预算：d-3 被省略正文并报告在 OversizedItems 中。
        var around = store.ReadAroundKey(TimelineWindowScope.Main, "d-3", beforeCount : 1, afterCount : 1, maxBodyBytes : 50);
        Assert.That(around.OversizedItems.Select(o => o.DisplayEntryId), Does.Contain("d-3"));
        Assert.That(around.Items.Single(i => i.DisplayEntryId == "d-3").IsBodyOmittedDueToBudget, Is.True);
        Assert.That(around.Items.Single(i => i.DisplayEntryId == "d-3").BodyText, Is.Null);

        // ReadItemBodySlice 不得切坏 UTF-16 代理对，且在代理对起始处 maxChars=1 时明确拒绝（不返回空串伪装结束）。
        var slice3 = store.ReadItemBodySlice("d-6", charOffset : 0, maxChars : 3);
        Assert.That(slice3, Is.EqualTo("😀"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadItemBodySlice("d-6", charOffset : 0, maxChars : 1));
        Assert.Throws<ArgumentException>(() => store.ReadItemBodySlice("d-6", charOffset : 1, maxChars : 2));
    }

    [Test]
    public void Round2_P1_05_And_P2_01_ReadAroundKey_EnforcesTotalBudgetContiguityAndBidirectionalOmittedBodyMerge()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        // 前一行 80B、目标行 80B、后一行 80B，总预算 100B：目标行必在结果中，总返回正文 <= 100B，且无内部跳行缺口。
        store.AppendEntry(1, 0, "d-1", "t1", "r1", null, "process", "s1", new string('a', 10));
        store.AppendEntry(2, 0, "d-2", "t1", "r1", null, "process", "s2", new string('b', 80));
        store.AppendEntry(3, 0, "d-3", "t1", "r1", null, "process", "s3", new string('c', 80));
        store.AppendEntry(4, 0, "d-4", "t1", "r1", null, "process", "s4", new string('d', 80));
        store.AppendEntry(5, 0, "d-5", "t1", "r1", null, "process", "s5", new string('e', 10));

        // 整数溢出边界（int.MaxValue）不得抛出 OverflowException。
        var around = store.ReadAroundKey(TimelineWindowScope.Main, "d-3",
                                         beforeCount : int.MaxValue, afterCount : int.MaxValue, maxBodyBytes : 100);
        Assert.That(around.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "d-3" }));
        Assert.That(around.HasEarlier, Is.True);
        Assert.That(around.HasLater, Is.True);
        var totalReturnedBytes = around.Items.Sum(i => i.BodyText is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(i.BodyText));
        Assert.That(totalReturnedBytes, Is.LessThanOrEqualTo(100));

        // 从 around 的前后游标补读全部剩余记录，验证无遗漏、无重复且每页总字节 <= 100。
        var allIds = new List<string>(around.Items.Select(i => i.DisplayEntryId));
        var back   = around;
        while (back.HasEarlier)
        {
            back = store.ReadEarlier(back.EarlierCursor!, maxItems : 10, maxBodyBytes : 100);
            Assert.That(back.Items.Sum(i => i.BodyText is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(i.BodyText)),
                        Is.LessThanOrEqualTo(100));
            allIds.InsertRange(0, back.Items.Select(i => i.DisplayEntryId));
        }
        var fwd = around;
        while (fwd.HasLater)
        {
            fwd = store.ReadLater(fwd.LaterCursor!, maxItems : 10, maxBodyBytes : 100);
            Assert.That(fwd.Items.Sum(i => i.BodyText is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(i.BodyText)),
                        Is.LessThanOrEqualTo(100));
            allIds.AddRange(fwd.Items.Select(i => i.DisplayEntryId));
        }
        Assert.That(allIds, Is.EqualTo(new[] { "d-1", "d-2", "d-3", "d-4", "d-5" }));

        // 同版本完整正文 vs 预算省略正文双向安全合并，均保留完整正文。
        var loadedV1  = new TimelineEntryRecord("t-1", new TimelinePosition(1, 0), 2, 2, "t1", "r1", "inv-1", "tool", "done", "full body", ToolOutcome : ToolOutcomeState.ConfirmedResult);
        var omittedV1 = loadedV1 with { BodyText = null, IsBodyOmittedDueToBudget = true };
        Assert.That(TimelineWindowContractStore.ReconcileEntry(loadedV1, omittedV1).BodyText, Is.EqualTo("full body"));
        Assert.That(TimelineWindowContractStore.ReconcileEntry(omittedV1, loadedV1).BodyText, Is.EqualTo("full body"));

        // 新版本省略正文与旧版本完整正文合并：不得用旧版本正文回填新版本行！
        var oldLoaded = new TimelineEntryRecord("t-1", new TimelinePosition(1, 0), 1, 1, "t1", "r1", "inv-1", "tool", "running", "old body", ToolOutcome : ToolOutcomeState.UnknownResult);
        var newOmitted = new TimelineEntryRecord("t-1", new TimelinePosition(1, 0), 2, 2, "t1", "r1", "inv-1", "tool", "done", null, ToolOutcome : ToolOutcomeState.ConfirmedResult, IsBodyOmittedDueToBudget : true);
        var mergedNew = TimelineWindowContractStore.ReconcileEntry(oldLoaded, newOmitted);
        Assert.That(mergedNew.RowVersion, Is.EqualTo(2));
        Assert.That(mergedNew.IsBodyOmittedDueToBudget, Is.True);
        Assert.That(mergedNew.BodyText, Is.Null);

        // P2-02: 归属（TurnId/RunId/InvocationId）或版本/位置方向矛盾必须拒绝。
        var wrongRun = loadedV1 with { RunId = "r-other" };
        Assert.Throws<ContractViolationException>(() => TimelineWindowContractStore.ReconcileEntry(loadedV1, wrongRun));

        var badMonotonic = loadedV1 with { RowVersion = 3, LastSettledCommitPosition = 1 };
        Assert.Throws<ContractViolationException>(() => TimelineWindowContractStore.ReconcileEntry(loadedV1, badMonotonic));
    }

    [Test]
    public void InPlaceToolSettlement_PreservesFirstPositionAndDetectsRowVersionChangesAndLiveReconciliation()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        store.AppendEntry(1, 0, "tool-1", "t1", "r1", "inv-1", "tool", "running", null, outcome : ToolOutcomeState.UnknownResult);
        store.AppendEntry(2, 0, "tool-2", "t1", "r1", "inv-2", "tool", "running", null, outcome : ToolOutcomeState.UnknownResult);
        store.AppendEntry(3, 0, "proc-3", "t1", "r1", null, "process", "step", "thinking");

        var tail = store.SelectTail(TimelineWindowScope.Main, maxItems : 2, maxBodyBytes : 1024 * 1024);
        Assert.That(tail.SnapshotUpperCommitPosition, Is.EqualTo(3));
        Assert.That(tail.Items[0].DisplayEntryId, Is.EqualTo("tool-2"));
        Assert.That(tail.Items[0].RowVersion, Is.EqualTo(1));
        var staleHistoricalTool2 = tail.Items[0];

        var settledTool1 = store.SettleEntryInPlace("tool-1", 4, "confirmed", "ok-1", ToolOutcomeState.ConfirmedResult);
        var settledTool2 = store.SettleEntryInPlace("tool-2", 4, "confirmed", "ok-2", ToolOutcomeState.ConfirmedResult);
        Assert.That(settledTool2.FirstPosition, Is.EqualTo(staleHistoricalTool2.FirstPosition));
        Assert.That(settledTool2.RowVersion, Is.EqualTo(2));

        var staleEx = Assert.Throws<StorageContractException>(() =>
            store.ReadEarlier(tail.EarlierCursor!, maxItems : 2, maxBodyBytes : 1024 * 1024, requireStrictRowVersion : true));
        Assert.That(staleEx!.Category, Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var earlier = store.ReadEarlier(tail.EarlierCursor!, maxItems : 2, maxBodyBytes : 1024 * 1024, requireStrictRowVersion : false);
        Assert.That(earlier.ContainsPostSnapshotSettlements, Is.True);
        Assert.That(earlier.PostSnapshotSettledEntryIds, Does.Contain("tool-1"));
        Assert.That(earlier.Items[0].RowVersion, Is.EqualTo(2));
        Assert.That(earlier.Items[0].ToolOutcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));

        var reconciled = TimelineWindowContractStore.ReconcileEntry(settledTool2, staleHistoricalTool2);
        Assert.That(reconciled.RowVersion, Is.EqualTo(2));
        Assert.That(reconciled.ToolOutcome, Is.EqualTo(ToolOutcomeState.ConfirmedResult));
        Assert.That(reconciled.BodyText, Is.EqualTo("ok-2"));
    }

    [Test]
    public void P2_03_ToolSettlementMonotonicity_RejectsNonToolAndDowngradeAndIdempotentSamePosition()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        store.AppendEntry(1, 0, "proc-1", "t1", "r1", null, "process", "p", "body");
        store.AppendEntry(2, 0, "tool-1", "t1", "r1", "inv-1", "tool", "inflight", null, outcome : ToolOutcomeState.UnknownResult);

        // 非工具行不可被工具结算更新。
        var nonToolEx = Assert.Throws<ContractViolationException>(() =>
            store.SettleEntryInPlace("proc-1", 3, "hack", "x", ToolOutcomeState.ConfirmedResult));
        Assert.That(nonToolEx!.Kind, Is.EqualTo(ContractErrorKind.IllegalStateTransition));

        // 合法结算 -> ConfirmedResult (RowVersion=2)。
        var settled = store.SettleEntryInPlace("tool-1", 3, "done", "ok", ToolOutcomeState.ConfirmedResult);
        Assert.That(settled.RowVersion, Is.EqualTo(2));

        // 同位置同内容重放幂等：不递增 RowVersion。
        var replay = store.SettleEntryInPlace("tool-1", 3, "done", "ok", ToolOutcomeState.ConfirmedResult);
        Assert.That(replay.RowVersion, Is.EqualTo(2));

        // 同位置冲突内容拒绝。
        var conflictSamePos = Assert.Throws<ContractViolationException>(() =>
            store.SettleEntryInPlace("tool-1", 3, "done", "DIFFERENT", ToolOutcomeState.ConfirmedResult));
        Assert.That(conflictSamePos!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));

        // 已确认终态不可被更高提交位置降级为 Pending 或 UnknownResult。
        var downgradeEx = Assert.Throws<ContractViolationException>(() =>
            store.SettleEntryInPlace("tool-1", 4, "revert", null, ToolOutcomeState.UnknownResult));
        Assert.That(downgradeEx!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));

        // ReconcileEntry 也不允许更高 RowVersion 降级已确认终态。
        var fakeHigherDowngrade = settled with { RowVersion = 99, LastSettledCommitPosition = 99, ToolOutcome = ToolOutcomeState.UnknownResult };
        var reconcileEx = Assert.Throws<ContractViolationException>(() =>
            TimelineWindowContractStore.ReconcileEntry(settled, fakeHigherDowngrade));
        Assert.That(reconcileEx!.Kind, Is.EqualTo(ContractErrorKind.TerminalStateConflict));
    }

    [Test]
    public void StaleAndCrossIdentityAndCrossRunScopeCursors_AreRejected()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        store.AppendEntry(1, 0, "r1-1", "t1", "run-1", null, "process", "s1", "b1");
        store.AppendEntry(2, 0, "r1-2", "t1", "run-1", null, "process", "s2", "b2");
        store.AppendEntry(3, 0, "r2-1", "t1", "run-2", null, "process", "s3", "b3");

        var run1Tail   = store.SelectTail(TimelineWindowScope.ForRun("run-1"), 1, 1024 * 1024);
        var run1Cursor = run1Tail.EarlierCursor!;

        // P2-04: 篡改游标 Scope 把 run-1 的锚点用于 run-2 -> 拒绝！
        var swappedRunCursor = run1Cursor with { Scope = TimelineWindowScope.ForRun("run-2") };
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(swappedRunCursor, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        // P2-04: 锚点位置超过 SnapshotUpperCommitPosition -> 拒绝！
        var badUpper = run1Cursor with { SnapshotUpperCommitPosition = 1 };
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(badUpper, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        // P2-04: Run 内作用域缺少 RunId -> 拒绝！
        Assert.That(Assert.Throws<StorageContractException>(() => store.SelectTail(new TimelineWindowScope(true, null), 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var wrongStore = run1Cursor with { StoreIdentity = "00000000000000000000000000000000" };
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(wrongStore, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var wrongSession = run1Cursor with { SessionId = "44444444444444444444444444444444" };
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(wrongSession, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        store.AdvanceSelectionGeneration();
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(run1Cursor, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        var freshTail = store.SelectTail(TimelineWindowScope.Main, 1, 1024 * 1024);
        store.AdvanceStoreEpoch();
        Assert.That(Assert.Throws<StorageContractException>(() => store.ReadEarlier(freshTail.EarlierCursor!, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));

        store.MarkSessionDeleted();
        Assert.That(Assert.Throws<StorageContractException>(() => store.SelectTail(TimelineWindowScope.Main, 1, 1024))!.Category,
                    Is.EqualTo(StorageErrorCategory.StaleOrInvalidCursor));
    }

    [Test]
    public void BatchBodies_IsolatesOversizedItemAndSupportsSlicedRead_AndTurnCopyAlignsWithDesktopSemantics()
    {
        var store = new TimelineWindowContractStore(StoreId, SessionId);
        // 同一 Turn 下两个不同 Run：run-1 应与 run-2 隔离；纯思考空白正文应被排除。
        store.AppendEntry(1, 0, "p-r1", "t1", "run-1", null, "process", "p1", "old run note");
        store.AppendEntry(2, 0, "p-think", "t1", "run-2", null, "process", "think", "   ", reasoningText : "secret thought");
        store.AppendEntry(3, 0, "p-r2", "t1", "run-2", null, "process", "p2", "first step", reasoningText : "secret thought");
        store.AppendEntry(4, 0, "tool-1", "t1", "run-2", "inv-1", "tool", "big tool", new string('X', 500));
        store.AppendEntry(5, 0, "f-1", "t1", "run-2", null, "final", "f1", "persisted final");

        var batch = store.ReadBodiesBatch(["p-r2", "tool-1", "f-1"], maxSingleItemBytes : 100);
        Assert.That(batch.Bodies["p-r2"], Is.EqualTo("first step"));
        Assert.That(batch.Bodies["f-1"], Is.EqualTo("persisted final"));
        Assert.That(batch.OversizedItems, Has.Count.EqualTo(1));
        Assert.That(batch.OversizedItems[0].DisplayEntryId, Is.EqualTo("tool-1"));
        Assert.That(store.ReadItemBodySlice("tool-1", 10, 20), Is.EqualTo(new string('X', 20)));

        // P2-07: 按 run-2 作用域复制，与已落盘 f-1 同 ID 的未落盘段必须去重，新未落盘段合并，排除 run-1、纯思考与工具。
        var unflushed = new[]
        {
            new UnflushedReplySegment("f-1", new TimelinePosition(5, 0), "t1", "run-2", "final", "persisted final"),
            new UnflushedReplySegment("f-stream", new TimelinePosition(6, 0), "t1", "run-2", "final", "streaming tail")
        };
        var copied = store.ReadTurnCopy("t1", "run-2", new TimelinePosition(6, 0), unflushed);
        Assert.That(copied, Is.EqualTo("first step\n\npersisted final\n\nstreaming tail"));
        Assert.That(copied, Does.Not.Contain("old run note"));
        Assert.That(copied, Does.Not.Contain("secret thought"));
        Assert.That(copied, Does.Not.Contain("XXXXX"));

        // P2-07: 已取消请求返回 null。
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.That(store.ReadTurnCopy("t1", "run-2", new TimelinePosition(6, 0), unflushed, cancellationToken : cts.Token), Is.Null);

        // P2-07: 超限返回明确 BudgetExceeded（而非笼统 IoFailure）。
        var budgetEx = Assert.Throws<StorageContractException>(() =>
            store.ReadTurnCopy("t1", "run-2", new TimelinePosition(6, 0), unflushed, maxBytes : 10));
        Assert.That(budgetEx!.Category, Is.EqualTo(StorageErrorCategory.BudgetExceeded));
    }

    private static void AssertForwardOrder(IReadOnlyList<TimelineEntryRecord> items)
    {
        for (var i = 1; i < items.Count; i++)
            Assert.That(items[i].FirstPosition > items[i - 1].FirstPosition, Is.True,
                        $"Expected strictly forward order at index {i}.");
    }
}
