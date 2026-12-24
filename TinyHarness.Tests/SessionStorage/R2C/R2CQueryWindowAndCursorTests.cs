using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2C;

[TestFixture]
public sealed class R2CQueryWindowAndCursorTests
{
    [Test]
    public async Task ListSessions_And_SelectTail_WorkWithoutProtocolRecovery()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 8);

        var sessions = SessionContentQueryStore.ListSessions(conn, limit: 10);
        Assert.That(sessions.Items, Has.Count.EqualTo(1));
        Assert.That(sessions.HasMore, Is.False);
        Assert.That(sessions.Items[0].SessionId, Is.EqualTo(sid));
        Assert.That(sessions.Items[0].Title, Is.EqualTo("R2-C Session"));
        Assert.That(sessions.Items[0].LastCommitPosition, Is.EqualTo(9));

        var tail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 3, maxBodyBytes: 4096);
        Assert.That(tail.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-6", "entry-7", "entry-8" }));
        Assert.That(tail.HasEarlier, Is.True);
        Assert.That(tail.HasLater, Is.False);
        Assert.That(tail.EarlierCursor, Is.Not.Null);
    }

    [Test]
    public async Task Bidirectional_Paging_And_AroundKey_AreStrictlyContiguousAndForwardOrdered()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 10);

        var tail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 3, maxBodyBytes: 4096);
        Assert.That(tail.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-8", "entry-9", "entry-10" }));

        var earlier = SessionContentQueryStore.ReadEarlier(
            conn, tx: null, tail.EarlierCursor!, maxItems: 3, maxBodyBytes: 4096);
        Assert.That(earlier.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-5", "entry-6", "entry-7" }));
        Assert.That(earlier.HasEarlier, Is.True);
        Assert.That(earlier.HasLater, Is.True);

        var later = SessionContentQueryStore.ReadLater(
            conn, tx: null, earlier.LaterCursor!, maxItems: 3, maxBodyBytes: 4096);
        Assert.That(later.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-8", "entry-9", "entry-10" }));

        var around = SessionContentQueryStore.ReadAroundKey(
            conn, tx: null, sid, SessionContentWindowScope.Main, "entry-5", beforeCount: 2, afterCount: 2, maxBodyBytes: 4096);
        Assert.That(around.Items.Select(i => i.DisplayEntryId),
                    Is.EqualTo(new[] { "entry-3", "entry-4", "entry-5", "entry-6", "entry-7" }));
    }

    [Test]
    public async Task DescribeRunSegments_And_RunInternalWindow_IsolateRunScope()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 9);

        var segments = SessionContentQueryStore.DescribeRunSegments(conn, tx: null, sid, rid, segmentSize: 4);
        Assert.That(segments, Has.Count.EqualTo(3));
        Assert.That(segments.Select(s => s.Count), Is.EqualTo(new[] { 4, 4, 1 }));

        var runTail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.ForRun(rid), maxItems: 2, maxBodyBytes: 4096);
        Assert.That(runTail.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-8", "entry-9" }));
        Assert.That(runTail.Items.All(i => i.RunId == rid), Is.True);
    }

    [Test]
    public async Task BatchBodyRead_IsolatesOversized_And_SlicePreservesSurrogatePairs()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 2, bodyPrefix: "ab😀cd-");

        var batch = SessionContentQueryStore.ReadBodiesBatch(
            conn, tx: null, sid, ["entry-1", "entry-2"], maxSingleItemBytes: 8);
        Assert.That(batch.OversizedItems, Has.Count.EqualTo(2));

        var slice1 = SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 0, maxChars: 3);
        Assert.That(slice1.Text, Is.EqualTo("ab"));
        Assert.That(slice1.NextCharOffset, Is.EqualTo(2));
        Assert.That(slice1.HasMore, Is.True);

        var slice2 = SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 2, maxChars: 2);
        Assert.That(slice2.Text, Is.EqualTo("😀"));
        Assert.That(slice2.NextCharOffset, Is.EqualTo(4));
        Assert.That(slice2.HasMore, Is.True);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 3, maxChars: 2));
    }

    [Test]
    public async Task ReadTurnCopy_MergesUnflushed_ExcludesThinkingOnly_And_RespectsCancellation()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 2);

        var unflushed = new[]
        {
            new SessionContentUnflushedReplySegment("entry-2", new SessionContentTimelinePosition(3, 0), tid, rid, "final", "dup-should-skip"),
            new SessionContentUnflushedReplySegment("entry-unflushed", new SessionContentTimelinePosition(4, 0), tid, rid, "final", "streamed-tail"),
            new SessionContentUnflushedReplySegment("entry-blank", new SessionContentTimelinePosition(5, 0), tid, rid, "process", "   ")
        };

        var beforeThrough = SessionContentQueryStore.ReadTurnCopy(
            conn, tx: null, sid, tid, rid, throughCommitPosition: 3, unflushedSegments: unflushed);
        Assert.That(beforeThrough, Is.EqualTo("entry-body-1\n\nentry-body-2"));

        var copy = SessionContentQueryStore.ReadTurnCopy(
            conn, tx: null, sid, tid, rid, throughCommitPosition: 4, unflushedSegments: unflushed);
        Assert.That(copy, Is.EqualTo("entry-body-1\n\nentry-body-2\n\nstreamed-tail"));

        var budgetEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadTurnCopy(
                conn, tx: null, sid, tid, rid, throughCommitPosition: 4, unflushedSegments: unflushed, maxBytes: 20));
        Assert.That(budgetEx!.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = SessionContentQueryStore.ReadTurnCopy(
            conn, tx: null, sid, tid, rid, throughCommitPosition: 3, unflushedSegments: unflushed, cts.Token);
        Assert.That(cancelled, Is.Null);
    }

    [Test]
    public async Task StaleCursor_Rejected_OnEpoch_Generation_And_Tombstone()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 4);

        var tail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 2, maxBodyBytes: 4096,
            selectionGeneration: 1, activeSelectionGeneration: 1, storeEpoch: 1);

        Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadEarlier(
                conn, tx: null, tail.EarlierCursor!, maxItems: 2, maxBodyBytes: 4096,
                activeSelectionGeneration: 2, storeEpoch: 1));

        Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadEarlier(
                conn, tx: null, tail.EarlierCursor!, maxItems: 2, maxBodyBytes: 4096,
                activeSelectionGeneration: 1, storeEpoch: 2));

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc) VALUES ($sid, 'pending', 1, 1);";
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.ExecuteNonQuery();
        }

        Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.SelectTail(
                conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 2, maxBodyBytes: 4096));
    }

    [Test]
    public async Task RowVersion_PostSnapshotSettlement_DisclosedAndStrictCursorRejected()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 3);

        var initialTail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 2, maxBodyBytes: 4096);
        var anchor = initialTail.Items[0];
        Assert.That(anchor.RowVersion, Is.EqualTo(1));

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            R2CTestWorkspace.InsertCommitBatch(conn, tx, sid, 5, "commit-settle-5", 1, now);
            R2CTestWorkspace.InsertEventSlot(conn, tx, sid, 5, 0, "ev-settle-5", "session_control_event");
            using (var ctrl = conn.CreateCommand())
            {
                ctrl.Transaction = tx;
                ctrl.CommandText = """
                    INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, payload_json)
                    VALUES ($sid, 5, 0, 'ev-settle-5', 'audit', '{}');
                    """;
                ctrl.Parameters.AddWithValue("$sid", sid);
                ctrl.ExecuteNonQuery();
            }

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE timeline_entry
                    SET last_settled_commit_position = 5, row_version = row_version + 1
                    WHERE session_id = $sid AND display_entry_id = $did;
                    UPDATE session SET last_commit_position = 5 WHERE session_id = $sid;
                    """;
                upd.Parameters.AddWithValue("$sid", sid);
                upd.Parameters.AddWithValue("$did", anchor.DisplayEntryId);
                upd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var oldCursor = new SessionContentTimelineCursor(
            initialTail.EarlierCursor!.StoreIdentity, sid, 1, 1, 4,
            SessionContentWindowScope.Main, anchor.FirstPosition, anchor.DisplayEntryId, anchor.RowVersion);

        Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadLater(
                conn, tx: null, oldCursor, maxItems: 2, maxBodyBytes: 4096, requireStrictRowVersion: true));

        var around = SessionContentQueryStore.ReadAroundKey(
            conn, tx: null, sid, SessionContentWindowScope.Main, anchor.DisplayEntryId,
            beforeCount: 0, afterCount: 1, maxBodyBytes: 4096, snapshotUpperCommitPosition: 4);
        Assert.That(around.ContainsPostSnapshotSettlements, Is.True);
        Assert.That(around.PostSnapshotSettledEntryIds, Does.Contain(anchor.DisplayEntryId));

        var nonStrictLater = SessionContentQueryStore.ReadLater(
            conn, tx: null, oldCursor, maxItems: 2, maxBodyBytes: 4096, requireStrictRowVersion: false);
        Assert.That(nonStrictLater.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-3" }));
    }

    [Test]
    public async Task WindowBudget_OversizedPlaceholders_TrueNullBodies_AndContiguousAroundKey()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var bodies = new Dictionary<int, string>
        {
            [1] = "11111",
            [2] = "中🚀中🚀", // 14 UTF-8 bytes
            [3] = "22222",
            [4] = new string('X', 200),
            [5] = "33333",
            [6] = "44444",
            [7] = "55555",
            [8] = new string('Y', 200)
        };
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(),
                                                       8, bodyFactory: i => bodies[i]);

        var tail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 5, maxBodyBytes: 25);
        Assert.That(tail.Items.Select(i => i.DisplayEntryId),
                    Is.EqualTo(new[] { "entry-4", "entry-5", "entry-6", "entry-7", "entry-8" }));
        Assert.That(tail.Items.Select(i => i.IsBodyOmittedDueToBudget),
                    Is.EqualTo(new[] { true, false, false, false, true }));
        Assert.That(tail.Items.All(i => i.IsBodyOmittedDueToBudget ? i.BodyText is null : i.BodyText is not null), Is.True);
        Assert.That(tail.OversizedItems.Select(o => (o.DisplayEntryId, o.ActualUtf8Bytes, o.BudgetBytes)),
                    Is.EqualTo(new[] { ("entry-4", 200, 25), ("entry-8", 200, 25) }));
        Assert.That(tail.HasEarlier, Is.True);

        var earlier = SessionContentQueryStore.ReadEarlier(
            conn, tx: null, tail.EarlierCursor!, maxItems: 5, maxBodyBytes: 20);
        Assert.That(earlier.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-2", "entry-3" }));
        Assert.That(earlier.Items[0].BodyText, Is.EqualTo("中🚀中🚀"));
        Assert.That(earlier.HasEarlier, Is.True);

        var later = SessionContentQueryStore.ReadLater(
            conn, tx: null, earlier.LaterCursor!, maxItems: 4, maxBodyBytes: 30);
        Assert.That(later.Items.Select(i => i.DisplayEntryId),
                    Is.EqualTo(new[] { "entry-4", "entry-5", "entry-6", "entry-7" }));
        Assert.That(later.Items[0].IsBodyOmittedDueToBudget, Is.True);

        var around = SessionContentQueryStore.ReadAroundKey(
            conn, tx: null, sid, SessionContentWindowScope.Main, "entry-4",
            beforeCount: 3, afterCount: 3, maxBodyBytes: 30);
        Assert.That(around.Items.Select(i => i.DisplayEntryId),
                    Is.EqualTo(new[] { "entry-2", "entry-3", "entry-4", "entry-5", "entry-6" }));
        Assert.That(around.Items.Sum(i => i.BodyText is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(i.BodyText)),
                    Is.LessThanOrEqualTo(30));
        Assert.That(around.Items[2].IsBodyOmittedDueToBudget, Is.True);
        Assert.That(around.OversizedItems.Select(o => o.DisplayEntryId), Is.EqualTo(new[] { "entry-4" }));

        // 相邻超限项作为占位被包含而不截断后续扩展，窗口内索引仍严格连续。
        var aroundNeighbor = SessionContentQueryStore.ReadAroundKey(
            conn, tx: null, sid, SessionContentWindowScope.Main, "entry-5",
            beforeCount: 2, afterCount: 3, maxBodyBytes: 30);
        Assert.That(aroundNeighbor.Items.Select(i => i.DisplayEntryId),
                    Is.EqualTo(new[] { "entry-3", "entry-4", "entry-5", "entry-6", "entry-7", "entry-8" }));
        Assert.That(aroundNeighbor.OversizedItems.Select(o => o.DisplayEntryId), Is.EqualTo(new[] { "entry-4", "entry-8" }));

        // 真实缺失正文（NULL 引用）与预算省略严格区分。
        using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE timeline_entry SET primary_content_id = NULL WHERE session_id = $sid AND display_entry_id = 'entry-6';";
            upd.Parameters.AddWithValue("$sid", sid);
            upd.ExecuteNonQuery();
        }
        var nullWin = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 3, maxBodyBytes: 4096);
        var nullItem = nullWin.Items.Single(i => i.DisplayEntryId == "entry-6");
        Assert.That(nullItem.BodyText, Is.Null);
        Assert.That(nullItem.IsBodyOmittedDueToBudget, Is.False);
        Assert.That(nullWin.OversizedItems.Select(o => o.DisplayEntryId), Does.Not.Contain("entry-6"));

        var batch = SessionContentQueryStore.ReadBodiesBatch(conn, tx: null, sid, ["entry-6", "missing-id"], 4096);
        Assert.That(batch.Bodies.ContainsKey("entry-6"), Is.True);
        Assert.That(batch.Bodies["entry-6"], Is.Null);
        Assert.That(batch.Bodies.ContainsKey("missing-id"), Is.False);
    }

    [Test]
    public async Task ReadBodiesBatch_RejectsTamperedBlobHash_WhileServingSiblingsAndSliceBounds()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(),
                                                       2, bodyPrefix: "ab😀cd-");

        var fullSlice = SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 0, maxChars: 100);
        Assert.That(fullSlice.Text, Is.EqualTo("ab😀cd-1"));
        Assert.That(fullSlice.HasMore, Is.False);
        var endSlice = SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 8, maxChars: 2);
        Assert.That(endSlice, Is.EqualTo(new SessionContentBodySliceResult(string.Empty, 8, false)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 9, maxChars: 2));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionContentQueryStore.ReadItemBodySlice(conn, tx: null, sid, "entry-1", charOffset: 2, maxChars: 1));

        var entry1Cid = ScalarString(conn, "SELECT primary_content_id FROM timeline_entry WHERE session_id = $sid AND display_entry_id = 'entry-1';", sid);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            ExecSql(conn, "UPDATE content_blob SET body_text = 'direct update blocked' WHERE content_id = $cid;", ("$cid", entry1Cid)));

        CorruptBlobOutOfBand(conn, entry1Cid);
        var ex = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadBodiesBatch(conn, tx: null, sid, ["entry-1", "entry-2"], 4096))!;
        Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    internal static void CorruptBlobOutOfBand(Microsoft.Data.Sqlite.SqliteConnection conn, string contentId)
    {
        string triggerSql;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'trg_content_blob_no_update';";
            triggerSql = (string)q.ExecuteScalar()!;
        }
        ExecSql(conn, "DROP TRIGGER trg_content_blob_no_update;");
        try
        {
            // 模拟绕过应用层防改写后的同字节长位翻转（长度不变，仅 SHA-256 改变）。
            ExecSql(conn, "UPDATE content_blob SET body_text = 'X' || substr(body_text, 2) WHERE content_id = $cid;", ("$cid", contentId));
        }
        finally
        {
            ExecSql(conn, triggerSql);
        }
    }

    [Test]
    public async Task SingleRunOver400Entries_AllReachableInBothDirectionsOnRealSqlite()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), rid, 450);

        var scope = SessionContentWindowScope.ForRun(rid);
        var backward = new List<string>();
        var tail = SessionContentQueryStore.SelectTail(conn, null, sid, scope, 100, 1024 * 1024);
        backward.AddRange(tail.Items.Select(i => i.DisplayEntryId));
        while (tail.HasEarlier)
        {
            tail = SessionContentQueryStore.ReadEarlier(conn, null, tail.EarlierCursor!, 100, 1024 * 1024);
            backward.InsertRange(0, tail.Items.Select(i => i.DisplayEntryId));
        }

        Assert.That(backward, Is.EqualTo(Enumerable.Range(1, 450).Select(i => $"entry-{i}")));

        var forward = new List<string>();
        var aroundFirst = SessionContentQueryStore.ReadAroundKey(conn, null, sid, scope, "entry-1", 0, 100, 1024 * 1024);
        forward.AddRange(aroundFirst.Items.Select(i => i.DisplayEntryId));
        while (aroundFirst.HasLater)
        {
            aroundFirst = SessionContentQueryStore.ReadLater(conn, null, aroundFirst.LaterCursor!, 100, 1024 * 1024);
            forward.AddRange(aroundFirst.Items.Select(i => i.DisplayEntryId));
        }
        Assert.That(forward, Is.EqualTo(backward));

        var segments = SessionContentQueryStore.DescribeRunSegments(conn, null, sid, rid, 128);
        Assert.That(segments.Select(s => s.Count), Is.EqualTo(new[] { 128, 128, 128, 66 }));
        Assert.That(segments[3].FirstPosition.CommitPosition, Is.EqualTo(386));
        Assert.That(segments[3].FirstPosition.EventIndex, Is.EqualTo(0));
    }

    [Test]
    public async Task SessionList_BoundedKeysetPages_StableUnderTiesMutationsAndTombstones()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid0 = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid0, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(), 1);

        var all = new List<(string Id, long Activity)> { (sid0, 0) };
        for (var i = 1; i < 25; i++)
        {
            var id = R2CTestWorkspace.NewHex32();
            var activity = 100_000L - (i % 4) * 100; // 每组同值并列，检验 session_id 稳定决胜键
            all.Add((id, activity));
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                     last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                     created_utc, updated_utc, last_activity_utc)
                VALUES ($sid, 'C:\\work', 'gpt-test', $t, 0, 0, 0, 0, 1, 1, $act);
                """;
            ins.Parameters.AddWithValue("$sid", id);
            ins.Parameters.AddWithValue("$t", $"S-{i}");
            ins.Parameters.AddWithValue("$act", activity);
            ins.ExecuteNonQuery();
        }
        using (var updAll = conn.CreateCommand())
        {
            updAll.CommandText = "UPDATE session SET last_activity_utc = $act WHERE session_id = $sid;";
            var pAct = updAll.Parameters.AddWithValue("$act", 0L);
            var pSid = updAll.Parameters.AddWithValue("$sid", "");
            foreach (var (id, act) in all)
            {
                pAct.Value = act;
                pSid.Value = id;
                updAll.ExecuteNonQuery();
            }
        }

        var tombstoned = all.Skip(3).Take(3).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var tid in tombstoned)
        {
            using var tcmd = conn.CreateCommand();
            tcmd.CommandText = "INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc) VALUES ($sid, 'pending', 1, 1);";
            tcmd.Parameters.AddWithValue("$sid", tid);
            tcmd.ExecuteNonQuery();
        }

        var expectedIds = all.Where(x => !tombstoned.Contains(x.Id))
                             .OrderByDescending(x => x.Activity)
                             .ThenBy(x => x.Id, StringComparer.Ordinal)
                             .Select(x => x.Id).ToList();

        var pagedIds = new List<string>();
        SessionContentSessionListCursor? cursor = null;
        var pageCount = 0;
        do
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 6, cursor: cursor);
            Assert.That(page.Items.Count, Is.LessThanOrEqualTo(6));
            Assert.That(page.Items.Any(i => tombstoned.Contains(i.SessionId)), Is.False);
            pagedIds.AddRange(page.Items.Select(i => i.SessionId));
            pageCount++;
            cursor = page.NextCursor;
            if (!page.HasMore)
            {
                Assert.That(cursor, Is.Null);
                break;
            }
            Assert.That(page.HasMore, Is.True);
            Assert.That(cursor, Is.Not.Null);
            Assert.That(pageCount, Is.LessThan(10));
        } while (true);

        Assert.That(pagedIds, Is.EqualTo(expectedIds));

        // 跨页稳定性：已访问行移到游标之前、未访问行移到快照上界之后、未访问行中途墓碑均不导致重复或错序。
        var first = SessionContentQueryStore.ListSessions(conn, limit: 6);
        Assert.That(first.HasMore, Is.True);
        var firstIds = first.Items.Select(i => i.SessionId).ToHashSet(StringComparer.Ordinal);
        var movedAboveCursor = first.Items[0].SessionId;
        var movedFuture = expectedIds[10];
        var midTombstoned = expectedIds[12];
        Assert.That(firstIds.Contains(movedFuture), Is.False);
        Assert.That(firstIds.Contains(midTombstoned), Is.False);

        ExecSql(conn, "UPDATE session SET last_activity_utc = $act WHERE session_id = $sid;", ("$act", first.NextCursor!.UpperLastActivityUtc), ("$sid", movedAboveCursor));
        ExecSql(conn, "UPDATE session SET last_activity_utc = $act WHERE session_id = $sid;", ("$act", first.NextCursor!.UpperLastActivityUtc + 10_000), ("$sid", movedFuture));
        ExecSql(conn, "INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc) VALUES ($sid, 'pending', 1, 1);", ("$sid", midTombstoned));

        var restIds = new List<string>();
        cursor = first.NextCursor;
        while (true)
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 5, cursor: cursor);
            restIds.AddRange(page.Items.Select(i => i.SessionId));
            if (!page.HasMore) break;
            cursor = page.NextCursor;
        }

        Assert.That(restIds, Does.Not.Contain(movedAboveCursor));
        Assert.That(restIds, Does.Not.Contain(movedFuture));
        Assert.That(restIds, Does.Not.Contain(midTombstoned));
        Assert.That(restIds.Intersect(firstIds), Is.Empty);
        Assert.That(restIds.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(restIds.Count));
        Assert.That(restIds, Is.EqualTo(expectedIds.Skip(6).Where(id => id != movedFuture && id != midTombstoned)));
    }

    [Test]
    public async Task WindowTotalBudget_StopsBeforeReadingBodiesAndAnchorCheckUsesMetadataOnly()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var body200k = new string('b', 200 * 1024);
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(),
                                                       12, bodyFactory: _ => body200k);

        // 预热 SQL/JIT。
        _ = SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, 8, 500 * 1024);

        GC.Collect();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var tail = SessionContentQueryStore.SelectTail(conn, null, sid, SessionContentWindowScope.Main, maxItems: 8, maxBodyBytes: 500 * 1024);
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        // 2 条 200 KiB = 400 KiB 通过，第 3 条将使总量达 600 KiB 超预算：必须在读取第 3 条正文前停止。
        Assert.That(tail.Items.Count, Is.EqualTo(2));
        Assert.That(tail.Items.Select(i => i.DisplayEntryId), Is.EqualTo(new[] { "entry-11", "entry-12" }));
        Assert.That(tail.OversizedItems, Is.Empty);
        Assert.That(tail.HasEarlier, Is.True);
        Assert.That(tail.Items.Sum(i => System.Text.Encoding.UTF8.GetByteCount(i.BodyText!)), Is.LessThanOrEqualTo(500 * 1024));
        Assert.That(allocDelta, Is.LessThan(1_500_000L), $"Window materialized more than the accepted budget; allocated {allocDelta} bytes.");

        // 锚点元数据 SQL 计划完全不碰 content_blob。
        var metaPlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.ReadEntryMetadataByIdSql, ("$sid", sid), ("$did", "entry-5"));
        Assert.That(string.Join(" | ", metaPlan), Does.Contain("PRIMARY KEY").And.Not.Contain("content_blob"));

        // 超大 maxItems 下锚点校验与 ReadEarlier 仍受总正文预算约束。
        var again = SessionContentQueryStore.ReadEarlier(conn, null, tail.EarlierCursor!, maxItems: 8, maxBodyBytes: 250 * 1024);
        Assert.That(again.Items.Count, Is.EqualTo(1)); // 仅首条 200 KiB 装入后剩余预算不足下一条
        Assert.That(again.Items[0].DisplayEntryId, Is.EqualTo("entry-10"));
        Assert.That(again.HasEarlier, Is.True);
    }

    [Test]
    public async Task ChunkedSlice_PreservesMultiByteAcrossChunks_AndAvoidsFullBodyMaterialization()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var chunk = SessionContentQueryStore.BodySliceChunkBytes;

        // 4 字节 emoji 的首字节落在第 1 个 64 KiB 字节块末尾，其余 3 字节落入下一块。
        var boundaryBody = new string('a', chunk - 1) + "🚀" + "中文🚀尾";
        var bigAscii = new string('x', 8 * 1024 * 1024);
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(),
                                                       2, bodyFactory: i => i == 1 ? boundaryBody : bigAscii);

        var emojiSlice = SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-1", chunk - 1, 2);
        Assert.That(emojiSlice.Text, Is.EqualTo("🚀"));
        Assert.That(emojiSlice.NextCharOffset, Is.EqualTo(chunk + 1));
        Assert.That(emojiSlice.HasMore, Is.True);
        var aroundSlice = SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-1", chunk - 2, 4);
        Assert.That(aroundSlice.Text, Is.EqualTo("a🚀中"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-1", chunk, 2));

        // 8 MiB 正文（完整物化 UTF-16 字符串至少 16 MiB 托管堆分配）只切 32 个字符：实测托管分配远低于整段字符串。
        _ = SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-2", 100, 32);
        GC.Collect();
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var smallSlice = SessionContentQueryStore.ReadItemBodySlice(conn, null, sid, "entry-2", 100, 32);
        var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
        Assert.That(smallSlice.Text, Is.EqualTo(new string('x', 32)));
        Assert.That(smallSlice.HasMore, Is.True);
        Assert.That(allocDelta, Is.LessThan(2 * 1024 * 1024L), $"Slice allocated {allocDelta} bytes; full-body materialization is forbidden.");

        // 深偏移切片跨多块读取正确性。
        var deep = SessionContentQueryStore.ReadItemBodySlice(
            conn, null, sid, "entry-2", bigAscii.Length - 50, 50);
        Assert.That(deep.Text, Is.EqualTo(new string('x', 50)));
        Assert.That(deep.HasMore, Is.False);
    }

    [Test]
    public async Task ReadTurnCopy_EarlyBudgetRejection_CannotBypass8MiBAndPreservesWhitespaceExclusion()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        var twoMiB = new string('w', 2 * 1024 * 1024);
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 20, bodyFactory: _ => twoMiB);

        _ = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue));

        GC.Collect();
        var beforeDefault = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue, maxBytes: int.MaxValue));
        var allocDefault = GC.GetAllocatedBytesForCurrentThread() - beforeDefault;
        // 8 MiB 硬上限（maxBytes=int.MaxValue 也不能绕过）提前拒绝，累计托管分配远低于 40 MiB UTF-8 / 80 MiB UTF-16 全轮物化。
        Assert.That(allocDefault, Is.LessThan(32 * 1024 * 1024L), $"ReadTurnCopy allocated {allocDefault} bytes before rejecting.");

        // 小预算下首条 process 正文在 GetString 前即被 byte_length 拦截并流式判非空白而拒绝。
        var beforeSmall = GC.GetAllocatedBytesForCurrentThread();
        var ex = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadTurnCopy(conn, null, sid, tid, rid, long.MaxValue, maxBytes: 64 * 1024))!;
        var allocSmall = GC.GetAllocatedBytesForCurrentThread() - beforeSmall;
        Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.BudgetExceeded));
        Assert.That(allocSmall, Is.LessThan(2 * 1024 * 1024L), $"Small-budget early rejection allocated {allocSmall} bytes.");

        // 超预算的纯空白 process 仍按语义排除而不触发预算失败。
        await using var ws2 = await R2CTestWorkspace.CreateAsync();
        await using var conn2 = await ws2.OpenAsync();
        var sid2 = R2CTestWorkspace.NewHex32();
        var tid2 = R2CTestWorkspace.NewHex32();
        var rid2 = R2CTestWorkspace.NewHex32();
        var bigSpace = new string(' ', 200 * 1024);
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn2, sid2, tid2, rid2, 3,
                                                       bodyFactory: i => i == 2 ? bigSpace : $"visible-{i}");
        var copy = SessionContentQueryStore.ReadTurnCopy(conn2, null, sid2, tid2, rid2, long.MaxValue, maxBytes: 64 * 1024);
        Assert.That(copy, Is.EqualTo("visible-1\n\nvisible-3"));
    }

    [Test]
    public async Task DeepRunSegments_BoundedPageAndPositionKeyDirectAccessWithoutFullWalk()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), rid, 4000);

        // 首屏分段页严格受 maxSegments 与 positionBudget 限制，不读取第 300 条之后的位置。
        var firstSegs = SessionContentQueryStore.DescribeRunSegments(conn, null, sid, rid, segmentSize: 100, maxSegments: 3);
        Assert.That(firstSegs.Select(s => s.Count), Is.EqualTo(new[] { 100, 100, 100 }));
        Assert.That(firstSegs[2].LastPosition.CommitPosition, Is.EqualTo(301));

        var nextSegs = SessionContentQueryStore.DescribeRunSegments(
            conn, null, sid, rid, segmentSize: 100,
            afterCommitPosition: firstSegs[2].LastPosition.CommitPosition,
            afterEventIndex: firstSegs[2].LastPosition.EventIndex,
            maxSegments: 2);
        Assert.That(nextSegs.Select(s => s.Count), Is.EqualTo(new[] { 100, 100 }));
        Assert.That(nextSegs[0].FirstPosition.CommitPosition, Is.EqualTo(302));
        Assert.That(nextSegs[1].LastPosition.CommitPosition, Is.EqualTo(501));

        // 深段直达（约 97% 深度），不从头翻页：entry-i 的 first_commit_position 为 i+1。
        var deepWin = SessionContentQueryStore.ReadSegmentAtPosition(
            conn, null, sid, rid, startCommitPosition: 3902, startEventIndex: 0,
            maxItems: 50, maxBodyBytes: 1024 * 1024);
        Assert.That(deepWin.Items.Count, Is.EqualTo(50));
        Assert.That(deepWin.Items[0].DisplayEntryId, Is.EqualTo("entry-3901"));
        Assert.That(deepWin.Items[^1].DisplayEntryId, Is.EqualTo("entry-3950"));
        Assert.That(deepWin.HasLater, Is.True);
        Assert.That(deepWin.LaterCursor, Is.Not.Null);

        var nextWin = SessionContentQueryStore.ReadLater(conn, null, deepWin.LaterCursor!, 50, 1024 * 1024);
        Assert.That(nextWin.Items.Count, Is.EqualTo(50));
        Assert.That(nextWin.Items[0].DisplayEntryId, Is.EqualTo("entry-3951"));
        Assert.That(nextWin.Items[^1].DisplayEntryId, Is.EqualTo("entry-4000"));
        Assert.That(nextWin.HasLater, Is.False);
    }

    private static void ExecSql(SqliteConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    private static string ScalarString(Microsoft.Data.Sqlite.SqliteConnection conn, string sql, string sid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sid);
        return (string)cmd.ExecuteScalar()!;
    }

    [Test]
    public async Task CursorRejects_IdentityAnchorUpperAndScopeMismatch()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), rid, 6);

        var tail = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 3, maxBodyBytes: 4096);
        var cur = tail.EarlierCursor!;

        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadEarlier(
            conn, null, cur with { StoreIdentity = new string('f', 32) }, 2, 4096));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadEarlier(
            conn, null, cur with { AnchorPosition = cur.AnchorPosition with { EventIndex = cur.AnchorPosition.EventIndex + 1 } }, 2, 4096));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadEarlier(
            conn, null, cur with { SnapshotUpperCommitPosition = 999 }, 2, 4096));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadEarlier(
            conn, null, cur with { Scope = SessionContentWindowScope.ForRun("other-run") }, 2, 4096));

        var runAround = SessionContentQueryStore.ReadAroundKey(
            conn, null, sid, SessionContentWindowScope.ForRun(rid), "entry-3", 2, 2, 4096);
        Assert.That(runAround.Items.All(i => i.RunId == rid), Is.True);
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadAroundKey(
            conn, null, sid, SessionContentWindowScope.ForRun("other-run"), "entry-3", 2, 2, 4096));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReadAroundKey(
            conn, null, sid, SessionContentWindowScope.Main, "missing-key", 2, 2, 4096));
    }

    [Test]
    public void ReconcileEntry_PreservesVersionsNeverBackfillsAndRejectsTerminalConflicts()
    {
        var v1Loaded = new SessionContentTimelineEntry(
            "tool-1", new SessionContentTimelinePosition(2, 0), 2, 1, "t1", "r1", "inv-1",
            "tool", "running", "old-body", ToolOutcome: SessionContentToolOutcome.Pending);
        var v2Omitted = v1Loaded with
        {
            RowVersion = 2, LastSettledCommitPosition = 5, Summary = "done",
            BodyText = null, IsBodyOmittedDueToBudget = true, ToolOutcome = SessionContentToolOutcome.ConfirmedResult
        };

        var mergedNewer = SessionContentQueryStore.ReconcileEntry(v1Loaded, v2Omitted);
        Assert.That(mergedNewer.RowVersion, Is.EqualTo(2));
        Assert.That(mergedNewer.BodyText, Is.Null, "Must never backfill a newer row from an older body.");

        var sameLoaded = v2Omitted with { IsBodyOmittedDueToBudget = false, BodyText = "loaded-body" };
        Assert.That(SessionContentQueryStore.ReconcileEntry(v2Omitted, sameLoaded).BodyText, Is.EqualTo("loaded-body"));
        Assert.That(SessionContentQueryStore.ReconcileEntry(sameLoaded, v2Omitted).BodyText, Is.EqualTo("loaded-body"));

        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReconcileEntry(
            sameLoaded, sameLoaded with { BodyText = "other-body" }));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReconcileEntry(
            v2Omitted, v2Omitted with { RowVersion = 3, LastSettledCommitPosition = 6, ToolOutcome = SessionContentToolOutcome.KnownNotStarted }));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReconcileEntry(
            v1Loaded, v2Omitted with { LastSettledCommitPosition = 2 }));
        Assert.Throws<SessionContentStoreException>(() => SessionContentQueryStore.ReconcileEntry(
            v1Loaded, v2Omitted with { InvocationId = "different-inv" }));
    }
}
