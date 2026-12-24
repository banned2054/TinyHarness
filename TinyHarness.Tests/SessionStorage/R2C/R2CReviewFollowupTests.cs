using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2C;

[TestFixture]
public sealed class R2CReviewFollowupTests
{
    [Test]
    public async Task SegmentDeepWindow_HasEarlierCursor_ReversesWithoutGaps_AndFirstSegmentStopsAtBoundary()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), rid, 2500);

        // 深段起点 entry-2001（first_commit_position = 2002）。
        var deepWin = SessionContentQueryStore.ReadSegmentAtPosition(
            conn, null, sid, rid, startCommitPosition: 2002, startEventIndex: 0,
            maxItems: 50, maxBodyBytes: 1024 * 1024);
        Assert.That(deepWin.Items.Count, Is.EqualTo(50));
        Assert.That(deepWin.Items[0].DisplayEntryId, Is.EqualTo("entry-2001"));
        Assert.That(deepWin.HasEarlier, Is.True, "Deep segment window must report earlier items and supply EarlierCursor.");
        Assert.That(deepWin.EarlierCursor, Is.Not.Null);

        var earlierPages = new List<List<string>>();
        var backWin = deepWin;
        var earlierCursor = deepWin.EarlierCursor!;
        while (true)
        {
            backWin = SessionContentQueryStore.ReadEarlier(
                conn, null, earlierCursor, maxItems: 64, maxBodyBytes: 1024 * 1024);
            earlierPages.Add(backWin.Items.Select(i => i.DisplayEntryId).ToList());
            if (!backWin.HasEarlier)
            {
                Assert.That(backWin.EarlierCursor, Is.Null);
                break;
            }
            Assert.That(backWin.EarlierCursor, Is.Not.Null);
            earlierCursor = backWin.EarlierCursor!;
        }
        earlierPages.Reverse();
        var earlierIds = earlierPages.SelectMany(x => x).ToList();

        var laterIds = new List<string>();
        var laterWin = SessionContentQueryStore.ReadLater(
            conn, null, deepWin.LaterCursor!, maxItems: 64, maxBodyBytes: 1024 * 1024);
        laterIds.AddRange(laterWin.Items.Select(i => i.DisplayEntryId));
        while (laterWin.HasLater)
        {
            laterWin = SessionContentQueryStore.ReadLater(
                conn, null, laterWin.LaterCursor!, maxItems: 64, maxBodyBytes: 1024 * 1024);
            laterIds.AddRange(laterWin.Items.Select(i => i.DisplayEntryId));
        }

        Assert.That(earlierIds, Is.EqualTo(Enumerable.Range(1, 2000).Select(i => $"entry-{i}")));
        var combined = earlierIds
            .Concat(deepWin.Items.Select(i => i.DisplayEntryId))
            .Concat(laterIds).ToList();
        Assert.That(combined, Is.EqualTo(Enumerable.Range(1, 2500).Select(i => $"entry-{i}")));

        // 首段边界：Run 首行 entry-1 位于 pos=2（entry-0 为 user 行不属于 Run 内部窗口），无 Run 内前驱。
        var firstWin = SessionContentQueryStore.ReadSegmentAtPosition(
            conn, null, sid, rid, startCommitPosition: 2, startEventIndex: 0,
            maxItems: 10, maxBodyBytes: 1024 * 1024);
        Assert.That(firstWin.Items[0].DisplayEntryId, Is.EqualTo("entry-1"));
        Assert.That(firstWin.HasEarlier, Is.False);
        Assert.That(firstWin.EarlierCursor, Is.Null);

        // 同一 commit 内位置键带非零 event_index 的前驱探测分支（手工构造同 commit 第二条 timeline 行位置键探测）。
        var crossOnlyProbe = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.ReadSegmentSameCommitEarlierProbeSql,
            ("$sid", sid), ("$rid", rid), ("$upper", 2002L), ("$startPos", 2002L), ("$startEventIndex", 5));
        Assert.That(string.Join(" | ", crossOnlyProbe), Does.Contain("ix_timeline_session_run_pos").And.Not.Contain("SCAN "));
    }

    [Test]
    public async Task ReasoningOnDemand_DistinguishesMissingLoadedUnloaded_AndBlocksOpaqueScope()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(), 4);

        const string shortReasoning = "短推理🚀";
        var bigReasoning = "🚀" + string.Concat(Enumerable.Repeat("中文🚀推理段", 80)); // 远超 64 字节预算且含多字节与代理对
        var shortCid = SetReasoningBlob(conn, sid, "entry-1", "reasoning:short", SessionContentSourceScope.AssistantReasoning, shortReasoning);
        Assert.That(shortCid, Is.Not.Empty);
        var bigCid = SetReasoningBlob(conn, sid, "entry-3", "reasoning:big", SessionContentSourceScope.AssistantReasoning, bigReasoning);
        Assert.That(bigCid, Is.Not.Empty);
        // entry-2 保持 reasoning_content_id = NULL（真实缺失）；entry-4 稍后篡改为 protocol_opaque 引用。

        var tail = SessionContentQueryStore.SelectTail(
            conn, null, sid, SessionContentWindowScope.Main, maxItems: 10, maxBodyBytes: 65536);
        Assert.That(tail.Items.Single(i => i.DisplayEntryId == "entry-1").HasReasoning, Is.True);
        Assert.That(tail.Items.Single(i => i.DisplayEntryId == "entry-1").ReasoningText, Is.Null);
        Assert.That(tail.Items.Single(i => i.DisplayEntryId == "entry-2").HasReasoning, Is.False);

        var batch = SessionContentQueryStore.ReadReasoningBatch(
            conn, null, sid, ["entry-1", "entry-2", "entry-3", "missing-id"], maxSingleItemBytes: 64);

        // 已加载：entry-1 在 Bodies 且正文非空；同时不在 OversizedItems。
        Assert.That(batch.Bodies["entry-1"], Is.EqualTo(shortReasoning));
        Assert.That(batch.OversizedItems.Select(o => o.DisplayEntryId), Does.Not.Contain("entry-1"));
        // 真实缺失：entry-2 在 Bodies 中键存在且值为 null，不在 OversizedItems。
        Assert.That(batch.Bodies.ContainsKey("entry-2"), Is.True);
        Assert.That(batch.Bodies["entry-2"], Is.Null);
        Assert.That(batch.OversizedItems.Select(o => o.DisplayEntryId), Does.Not.Contain("entry-2"));
        // 超预算未加载：entry-3 只在 OversizedItems 且报告精确字节长，不在 Bodies。
        Assert.That(batch.Bodies.ContainsKey("entry-3"), Is.False);
        var ov = batch.OversizedItems.Single(o => o.DisplayEntryId == "entry-3");
        Assert.That(ov.ActualUtf8Bytes, Is.EqualTo(Encoding.UTF8.GetByteCount(bigReasoning)));
        Assert.That(ov.BudgetBytes, Is.EqualTo(64));
        // 未知 ID：两边均不存在。
        Assert.That(batch.Bodies.ContainsKey("missing-id"), Is.False);
        Assert.That(batch.OversizedItems.Select(o => o.DisplayEntryId), Does.Not.Contain("missing-id"));

        // 超预算可见推理经分块切片完整重建且不切断代理对。
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionContentQueryStore.ReadReasoningBodySlice(conn, null, sid, "entry-3", 0, 1));
        Assert.That(SessionContentQueryStore.ReadReasoningBodySlice(conn, null, sid, "entry-3", 0, 2).Text, Is.EqualTo("🚀"));

        var rebuilt = new StringBuilder();
        var offset = 0;
        while (true)
        {
            var slice = SessionContentQueryStore.ReadReasoningBodySlice(conn, null, sid, "entry-3", offset, 7);
            rebuilt.Append(slice.Text);
            offset = slice.NextCharOffset;
            if (!slice.HasMore) break;
            Assert.That(slice.Text.Length, Is.GreaterThan(0));
        }
        Assert.That(rebuilt.ToString(), Is.EqualTo(bigReasoning));

        // 无推理条目切片：明确缺失错误（StaleOrInvalidCursor）。
        var missingEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadReasoningBodySlice(conn, null, sid, "entry-2", 0, 2))!;
        Assert.That(missingEx.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));

        // 防止把受保护协议 opaque（protocol_opaque）当作可见推理暴露：即使 FK 引用被改指向 opaque blob 也拒绝且不泄露原文。
        const string opaqueSecret = "OPAQUE-PROTECTED-SECRET-DO-NOT-EXPOSE";
        var opaqueCid = SetReasoningBlob(conn, sid, "entry-4", "opaque:secret", SessionContentSourceScope.ProtocolOpaque, opaqueSecret);
        var batchEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadReasoningBatch(conn, null, sid, ["entry-1", "entry-4"], 4096))!;
        Assert.That(batchEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(batchEx.Message, Does.Not.Contain(opaqueSecret));

        var sliceEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadReasoningBodySlice(conn, null, sid, "entry-4", 0, 32))!;
        Assert.That(sliceEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(sliceEx.Message, Does.Not.Contain(opaqueSecret));
        Assert.That(opaqueCid, Is.Not.EqualTo(shortCid));
    }

    [Test]
    public async Task ListHugeTieGroup_PagesCompleteAndDeepSeekVmStepsStayFlat()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        const int count = 20_000;
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                     last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                     created_utc, updated_utc, last_activity_utc)
                VALUES ($sid, 'C:\work', 'gpt-test', 'Tie', 0, 0, 0, 0, 1, 1, 777777);
                """;
            var pSid = cmd.Parameters.AddWithValue("$sid", "");
            for (var i = 0; i < count; i++)
            {
                pSid.Value = i.ToString("D32");
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var expectedIds = Enumerable.Range(0, count).Select(i => i.ToString("D32")).ToList();

        // 同值并列组远大于页大小（37）：验证跨并列组页不会被 OR/< 条件丢行或重复。
        var paged = new List<string>();
        var pageSizes = new List<int>();
        SessionContentSessionListCursor? cursor = null;
        while (true)
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 37, cursor: cursor);
            pageSizes.Add(page.Items.Count);
            paged.AddRange(page.Items.Select(i => i.SessionId));
            if (!page.HasMore)
            {
                Assert.That(page.NextCursor, Is.Null);
                break;
            }
            Assert.That(page.NextCursor, Is.Not.Null);
            cursor = page.NextCursor;
            Assert.That(pageSizes.Count, Is.LessThan(1000));
        }
        Assert.That(paged.Count, Is.EqualTo(count));
        Assert.That(paged.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(count));
        Assert.That(paged, Is.EqualTo(expectedIds));

        // 同值并列组内浅页（序号 5 后）与深页（序号 19000 后）的 SQLite VM 指令步数对比（progress handler nOps=1）。
        var shallowCursor = new SessionContentSessionListCursor(777_777L, expectedIds[5], 777_777L);
        var deepCursor = new SessionContentSessionListCursor(777_777L, expectedIds[19_000], 777_777L);

        _ = SessionContentQueryStore.ListSessions(conn, limit: 50, cursor: shallowCursor);
        _ = SessionContentQueryStore.ListSessions(conn, limit: 50, cursor: deepCursor);

        var shallowSteps = MeasureVmSteps(conn, () =>
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 50, cursor: shallowCursor);
            Assert.That(page.Items[0].SessionId, Is.EqualTo(expectedIds[6]));
        });
        var deepSteps = MeasureVmSteps(conn, () =>
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 50, cursor: deepCursor);
            Assert.That(page.Items.Count, Is.EqualTo(50));
            Assert.That(page.Items[0].SessionId, Is.EqualTo(expectedIds[19_001]));
        });
        TestContext.Out.WriteLine($"[VM steps list tie 20000] shallow={shallowSteps}, deep(offset 19000)={deepSteps}");

        Assert.That(deepSteps, Is.LessThan(100_000L), "Deep tie page scanned/filtered earlier tie rows instead of direct keyset seek.");
        Assert.That(deepSteps, Is.LessThan(shallowSteps * 3 + 20_000L));
    }

    [Test]
    public async Task TimelineSameCommitHugeEvents_PageBothWaysCompleteAndVmStepsStayFlat()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 20);

        const long tieCommitPos = 22;
        const int tieCount = 10_000;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            R2CTestWorkspace.InsertCommitBatch(conn, tx, sid, tieCommitPos, "tie-commit-22", 1, now);
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO timeline_entry (
                        session_id, display_entry_id, first_commit_position, first_event_index,
                        last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                        entry_kind, summary_text)
                    VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, NULL, 'process', 'tie');
                    """;
                var pDid = cmd.Parameters.AddWithValue("$did", "");
                var pIdx = cmd.Parameters.AddWithValue("$eidx", 0);
                cmd.Parameters.AddWithValue("$sid", sid);
                cmd.Parameters.AddWithValue("$pos", tieCommitPos);
                cmd.Parameters.AddWithValue("$tid", tid);
                cmd.Parameters.AddWithValue("$rid", rid);
                for (var k = 0; k < tieCount; k++)
                {
                    pDid.Value = $"tie-{k:D5}";
                    pIdx.Value = k;
                    cmd.ExecuteNonQuery();
                }
            }
            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = "UPDATE session SET last_commit_position = $pos WHERE session_id = $sid;";
                upd.Parameters.AddWithValue("$pos", tieCommitPos);
                upd.Parameters.AddWithValue("$sid", sid);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var expectedAll = Enumerable.Range(0, 21).Select(i => $"entry-{i}")
            .Concat(Enumerable.Range(0, tieCount).Select(k => $"tie-{k:D5}")).ToList();

        var protoTail = SessionContentQueryStore.SelectTail(
            conn, null, sid, SessionContentWindowScope.Main, maxItems: 37, maxBodyBytes: 65536);
        var protoCursor = protoTail.EarlierCursor!;

        // 反向跨同 commit 万级 event_index 并列组分页至起点，必须无缺口、无丢失并列行。
        var backPages = new List<List<string>>();
        var backCursor = protoCursor;
        while (true)
        {
            var page = SessionContentQueryStore.ReadEarlier(conn, null, backCursor, 37, 65536);
            backPages.Add(page.Items.Select(i => i.DisplayEntryId).ToList());
            if (!page.HasEarlier) break;
            Assert.That(page.EarlierCursor, Is.Not.Null);
            backCursor = page.EarlierCursor!;
        }
        backPages.Reverse();
        // 反向各页拼在 protoTail（尾部 37 条）之前，应恰好还原完整全集 10,021 条（含万级同 commit event_index 并列）。
        var backCombined = backPages.SelectMany(x => x).Concat(protoTail.Items.Select(i => i.DisplayEntryId)).ToList();
        Assert.That(backCombined, Is.EqualTo(expectedAll));

        // 正向从 tie-00000 起（around 的 before=5 恰好取到 tie-00000..tie-00004）走到尾，核对与全集切片完全一致。
        var aroundStart = SessionContentQueryStore.ReadAroundKey(
            conn, null, sid, SessionContentWindowScope.Main, "tie-00005", beforeCount: 5, afterCount: 10, maxBodyBytes: 65536);
        Assert.That(aroundStart.Items[0].DisplayEntryId, Is.EqualTo("tie-00000"));
        var forwardIds = aroundStart.Items.Select(i => i.DisplayEntryId).ToList();
        var fwdCursor = aroundStart.LaterCursor!;
        var hasLater = aroundStart.HasLater;
        while (hasLater)
        {
            var next = SessionContentQueryStore.ReadLater(conn, null, fwdCursor, 41, 65536);
            forwardIds.AddRange(next.Items.Select(i => i.DisplayEntryId));
            hasLater = next.HasLater;
            if (hasLater) fwdCursor = next.LaterCursor!;
        }
        Assert.That(forwardIds, Is.EqualTo(expectedAll.Skip(21)));

        // 同 commit 内浅锚点（event_index=100）与深锚点（event_index=9900）的 ReadEarlier VM 步数对比。
        var shallowAnchor = protoCursor with
        {
            AnchorPosition = new SessionContentTimelinePosition(tieCommitPos, 100),
            AnchorDisplayEntryId = "tie-00100",
            AnchorRowVersion = 1
        };
        var deepAnchor = protoCursor with
        {
            AnchorPosition = new SessionContentTimelinePosition(tieCommitPos, 9900),
            AnchorDisplayEntryId = "tie-09900",
            AnchorRowVersion = 1
        };

        _ = SessionContentQueryStore.ReadEarlier(conn, null, shallowAnchor, 25, 65536);
        _ = SessionContentQueryStore.ReadEarlier(conn, null, deepAnchor, 25, 65536);

        var shallowSteps = MeasureVmSteps(conn, () =>
            SessionContentQueryStore.ReadEarlier(conn, null, shallowAnchor, 25, 65536));
        var deepSteps = MeasureVmSteps(conn, () =>
        {
            var page = SessionContentQueryStore.ReadEarlier(conn, null, deepAnchor, 25, 65536);
            Assert.That(page.Items.Count, Is.EqualTo(25));
            Assert.That(page.Items.Select(i => i.DisplayEntryId),
                        Is.EqualTo(Enumerable.Range(9875, 25).Select(k => $"tie-{k:D5}")));
        });
        TestContext.Out.WriteLine($"[VM steps timeline same-commit 10000] shallow(ev=100)={shallowSteps}, deep(ev=9900)={deepSteps}");

        Assert.That(deepSteps, Is.LessThan(100_000L), "Deep same-commit ReadEarlier scanned/filtered earlier event_index rows.");
        Assert.That(deepSteps, Is.LessThan(shallowSteps * 3 + 20_000L));
    }

    [Test]
    public async Task PrimaryOpaqueScopeTamper_IsBlockedBeforeBodyReadAcrossAllDisplayExits()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 6);

        var cleanBatch = SessionContentQueryStore.ReadBodiesBatch(conn, null, sid, ["entry-2", "entry-3"], 4096);
        Assert.That(cleanBatch.Bodies["entry-3"], Is.EqualTo("entry-body-3"));
        Assert.That(SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-3", 0, 8).Text, Is.EqualTo("entry-bo"));

        var tailBefore = SessionContentQueryStore.SelectTail(
            conn, null, sid, SessionContentWindowScope.Main, maxItems: 2, maxBodyBytes: 4096);
        var cursorBefore = tailBefore.EarlierCursor!;

        const string secret = "OPAQUE-SECRET-PAYLOAD-MUST-NEVER-LEAK-ABCXYZ987654";
        string opaqueCid;
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            opaqueCid = SessionContentBlobStore.PutOrShare(
                conn, tx, sid, SessionContentSourceScope.ProtocolOpaque, "opaque:protected-test", secret,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value.ContentId;
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            // 仅改指向同会话已有 protocol_opaque 行：DDL 外键（session_id, primary_content_id）完全允许！
            upd.CommandText = "UPDATE timeline_entry SET primary_content_id = $cid WHERE session_id = $sid AND display_entry_id = 'entry-3';";
            upd.Parameters.AddWithValue("$cid", opaqueCid);
            upd.Parameters.AddWithValue("$sid", sid);
            Assert.That(upd.ExecuteNonQuery(), Is.EqualTo(1));
            tx.Commit();
        }

        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, 10, 4096), secret);
        // 即使因页预算本来会成为省略占位，非展示来源域仍须阻断而不是静默隐藏或读取。
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, 10, 4), secret);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadEarlier(conn, null, cursorBefore, 10, 4096), secret);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadLater(conn, null,
                cursorBefore with { AnchorDisplayEntryId = "entry-1", AnchorPosition = new SessionContentTimelinePosition(2, 0) },
                10, 4096), secret);
        // 围绕键：篡改行既作为目标也作为邻接行各验证一次。
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadAroundKey(conn, null, sid, SessionContentWindowScope.Main, "entry-3", 2, 2, 4096), secret);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadAroundKey(conn, null, sid, SessionContentWindowScope.Main, "entry-2", 2, 2, 4096), secret);
        // 批量正文与切片。
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadBodiesBatch(conn, null, sid, ["entry-2", "entry-3"], 4096), secret);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-3", 0, 10), secret);
        // 整轮复制（含小预算路径，不得先走分块空白扫描读 opaque 字节）。
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue), secret);
        // maxBytes=30 恰好装下前两条合法正文但装不下第 3 条；若先判预算会抛 BudgetExceeded，此处证明先判来源域。
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue, maxBytes: 30), secret);
    }

    [Test]
    public async Task PrimaryNonDisplayScopes_WhitelistAllowsLegitimateDisplayScopes()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 3);

        var scopes = new (SessionContentSourceScope Scope, string Expected)[]
        {
            (SessionContentSourceScope.UserInput, "合法用户正文"),
            (SessionContentSourceScope.AssistantText, "合法助手正文"),
            (SessionContentSourceScope.ToolArguments, "{\"path\":\"a.cs\"}"),
            (SessionContentSourceScope.ToolProtocolResult, "模型可见工具结果"),
            (SessionContentSourceScope.ToolUiResult, "UI 可见工具结果"),
            (SessionContentSourceScope.ProjectInstructions, "项目规则展示摘要")
        };

        foreach (var (scope, expected) in scopes)
        {
            SetPrimaryBlob(conn, sid, "entry-2", $"display:{scope}", scope, expected);
            var tail = SessionContentQueryStore.SelectTail(
                conn, null, sid, SessionContentWindowScope.Main, 10, 4096);
            Assert.That(tail.Items.Single(i => i.DisplayEntryId == "entry-2").BodyText, Is.EqualTo(expected), scope.ToString());
            Assert.That(SessionContentQueryStore.ReadBodiesBatch(conn, null, sid, ["entry-2"], 4096).Bodies["entry-2"],
                        Is.EqualTo(expected), scope.ToString());
            Assert.That(SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-2", 0, expected.Length).Text,
                        Is.EqualTo(expected), scope.ToString());
            Assert.That(SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue),
                        Does.Contain(expected), scope.ToString());
        }

        // 非展示 audit_summary 域同样不属于正文白名单，批量/窗口均应拒绝。
        const string auditOnly = "AUDIT-ONLY-SUMMARY-NOT-DISPLAY-BODY";
        SetPrimaryBlob(conn, sid, "entry-2", "audit:primary", SessionContentSourceScope.AuditSummary, auditOnly);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadBodiesBatch(conn, null, sid, ["entry-2"], 4096), auditOnly);
        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, 10, 4096), auditOnly);
    }

    [Test]
    public async Task StrictResume_TextPartPointingToProtocolOpaque_IsRejectedNotReturnedAsPlainText()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(), 3);

        var before = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sid);
        Assert.That(before.EffectiveMessages, Has.Count.EqualTo(4));
        Assert.That(before.EffectiveMessages[0].Parts[0].PartKind, Is.EqualTo("text"));

        const string secret = "STRICT-RESUME-OPAQUE-BYTES-MUST-NOT-BECOME-PLAIN-TEXT-555";
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            var opaqueCid = SessionContentBlobStore.PutOrShare(
                conn, tx, sid, SessionContentSourceScope.ProtocolOpaque, "opaque:strict-resume-test", secret,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value.ContentId;
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE protocol_message_part SET content_id = $cid
                WHERE session_id = $sid AND part_kind = 'text'
                  AND message_id = (SELECT message_id FROM protocol_message WHERE session_id = $sid AND protocol_index = 0);
                """;
            upd.Parameters.AddWithValue("$cid", opaqueCid);
            upd.Parameters.AddWithValue("$sid", sid);
            Assert.That(upd.ExecuteNonQuery(), Is.EqualTo(1));
            tx.Commit();
        }

        AssertDataCorruptionNoSecret(() =>
            SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sid), secret);
    }

    private static void AssertDataCorruptionNoSecret(Action action, string secret)
    {
        var ex = Assert.Throws<SessionContentStoreException>(action)!;
        Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(ex.Message, Does.Not.Contain(secret), "Error message must never include protected body text.");
        Assert.That(ex.ToString(), Does.Not.Contain(secret), "Exception ToString/stack context must not leak body text.");
    }

    private static void SetPrimaryBlob(
        SqliteConnection conn, string sessionId, string displayEntryId,
        string ownerId, SessionContentSourceScope scope, string text)
    {
        using var tx = conn.BeginTransaction(deferred: false);
        var cid = SessionContentBlobStore.PutOrShare(
            conn, tx, sessionId, scope, ownerId, text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value.ContentId;
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE timeline_entry SET primary_content_id = $cid WHERE session_id = $sid AND display_entry_id = $did;";
        upd.Parameters.AddWithValue("$cid", cid);
        upd.Parameters.AddWithValue("$sid", sessionId);
        upd.Parameters.AddWithValue("$did", displayEntryId);
        Assert.That(upd.ExecuteNonQuery(), Is.EqualTo(1));
        tx.Commit();
    }

    private static string SetReasoningBlob(
        SqliteConnection conn, string sessionId, string displayEntryId,
        string ownerId, SessionContentSourceScope scope, string text)
    {
        using var tx = conn.BeginTransaction(deferred: false);
        var cid = SessionContentBlobStore.PutOrShare(
            conn, tx, sessionId, scope, ownerId, text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())!.Value.ContentId;
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE timeline_entry SET reasoning_content_id = $cid WHERE session_id = $sid AND display_entry_id = $did;";
        upd.Parameters.AddWithValue("$cid", cid);
        upd.Parameters.AddWithValue("$sid", sessionId);
        upd.Parameters.AddWithValue("$did", displayEntryId);
        upd.ExecuteNonQuery();
        tx.Commit();
        return cid;
    }

    private static long MeasureVmSteps(SqliteConnection connection, Action action)
    {
        var setter = ProgressHandlerSetterHolder.Setter;
        var handle = connection.Handle ?? throw new InvalidOperationException("Sqlite connection handle is null.");
        var dbHandle = handle.DangerousGetHandle();
        long steps = 0;
        ProgressCallback callback = _ =>
        {
            steps++;
            return 0; // 0 表示继续执行；非 0 会中断 SQL，本测试绝不中断被测查询。
        };
        var callbackPtr = Marshal.GetFunctionPointerForDelegate(callback);
        setter(dbHandle, 1, callbackPtr, IntPtr.Zero);
        try
        {
            action();
            return steps;
        }
        finally
        {
            setter(dbHandle, 0, IntPtr.Zero, IntPtr.Zero);
            GC.KeepAlive(callback);
        }
    }

    private static class ProgressHandlerSetterHolder
    {
        public static readonly Lazy<ProgressHandlerSetter> LazySetter = new(() =>
        {
            var nativeName = OperatingSystem.IsWindows() ? "e_sqlite3.dll" : OperatingSystem.IsLinux() ? "libe_sqlite3.so" : "libe_sqlite3.dylib";
            var ridNativePath = Path.Combine(AppContext.BaseDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native", nativeName);
            var nativePath = File.Exists(ridNativePath)
                ? ridNativePath
                : Directory.GetFiles(AppContext.BaseDirectory, nativeName, SearchOption.AllDirectories).First();
            var module = NativeLibrary.Load(nativePath);
            var export = NativeLibrary.GetExport(module, "sqlite3_progress_handler");
            return Marshal.GetDelegateForFunctionPointer<ProgressHandlerSetter>(export);
        });

        public static ProgressHandlerSetter Setter => LazySetter.Value;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ProgressHandlerSetter(IntPtr db, int nOps, IntPtr progressCallback, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ProgressCallback(IntPtr userData);
}
