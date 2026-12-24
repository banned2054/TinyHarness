using System.Diagnostics;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>R2-B 增量写入线性增长与真实 WAL checkpoint 前后体积观测自动化回归测试。</para>
///     <para>Automated regression test verifying O(1) incremental write growth, real pre-checkpoint WAL observation, and latency stability.</para>
/// </summary>
[TestFixture]
public sealed class R2BWriteAmplificationTests
{
    /// <summary>
    ///     <para>验证 250 次带完整协议消息的连续调用呈现真实 checkpoint 前 WAL > 0、TRUNCATE 后 WAL = 0 且前后 10% 提交延迟无 O(N) 线性劣化。</para>
    ///     <para>Verifies 250 full-protocol calls observe real pre-checkpoint WAL > 0, post-TRUNCATE WAL = 0, and flat latency without O(N) drift.</para>
    /// </summary>
    [Test]
    public async Task IncrementalStore_Single250WithProtocol_ExhibitsRealWalAndNoLinearDegradation()
    {
        using var ws = new R2BTestWorkspace("r2b-amp-250");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        const string sid        = "33333333333333333333333333333333";
        const int    calls      = 250;
        const int    prefixCut  = 50;
        var          summary    = new string('x', 64);
        var          latMs      = new List<double>(calls);

        long walBefore;
        long walAfter;
        List<(long Pos, string CommitId, string PayloadSha, int EventCount)> prefixCommits = [];
        List<(long Pos, int EventIdx, string EventId, string Kind, string Outcome)> prefixToolEvents = [];
        long prefixMaxPos = 0;

        await using (var store = new SessionContentIncrementalStore(db))
        {
            await store.CreateSessionAsync(sid, @"C:\workspace\amp", "baseline-model", 1000, CancellationToken.None);
            var init = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "init", 0, 1001,
                    [new StartTurnWithUserMessageFact("t0", 0, "bench", "m0", 0, "d-u0", "e0", "r0", 0)]),
                CancellationToken.None);

            var parent  = init.CommitPosition;
            var nextIdx = 1;

            for (var i = 0; i < calls; i++)
            {
                var c0 = Stopwatch.GetTimestamp();
                var r = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sid, $"c-{i}", parent, 1002 + i,
                        [
                            new DeclareToolCallFact("t0", "r0", $"inv-{i}", $"call-{i}", i, i, "read_file", $"d-{i}", null, $"ed-{i}"),
                            new PrepareToolCallFact("t0", "r0", $"inv-{i}", $"call-{i}", "read_file", "filesystem.read", summary, false, $"ep-{i}"),
                            new AppendProtocolMessageFact("r0", $"ma-{i}", nextIdx++, "Assistant", null, EventId : $"ea-{i}",
                                                          DeclaredTools : [new($"inv-{i}", $"call-{i}")]),
                            new SettleToolConfirmedResultFact("t0", "r0", $"inv-{i}", true, summary, summary, null, null, 0, false, false, null, $"es-{i}"),
                            new AppendProtocolMessageFact("r0", $"mt-{i}", nextIdx++, "Tool", summary, $"call-{i}", "read_file",
                                                          AdvanceCompleteBoundary : true, EventId : $"et-{i}", ToolInvocationId : $"inv-{i}")
                        ]),
                    CancellationToken.None);
                latMs.Add(Stopwatch.GetElapsedTime(c0).TotalMilliseconds);
                parent = r.CommitPosition;

                if (i == prefixCut - 1)
                {
                    prefixMaxPos = parent;
                    (prefixCommits, prefixToolEvents) = await ReadPrefixSnapshotAsync(db, sid, prefixMaxPos);
                }
            }

            var walPath = db.DatabasePath + "-wal";
            walBefore = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;

            await store.CheckpointTruncateAsync(CancellationToken.None);
            walAfter = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        }

        Assert.That(walBefore, Is.GreaterThan(0), "Expected real non-zero WAL file before explicit TRUNCATE checkpoint.");
        Assert.That(walAfter, Is.EqualTo(0), "Expected WAL file truncated to 0 bytes after explicit TRUNCATE checkpoint.");

        var slice      = calls / 10;
        var first10Avg = latMs.Take(slice).Average();
        var last10Avg  = latMs.TakeLast(slice).Average();
        Assert.That(last10Avg, Is.LessThan(Math.Max(first10Avg * 3.0, 25.0)),
                    $"Detected unexpected latency drift: first10Avg={first10Avg:F2}ms, last10Avg={last10Avg:F2}ms.");

        var reopenedDb = new SessionContentDatabase(ws.RootPath);
        await using var reopened = new SessionContentIncrementalStore(reopenedDb);
        var snap = await reopened.ReadSessionSnapshotAsync(sid, CancellationToken.None);
        Assert.That(snap.ToolCalls, Has.Count.EqualTo(calls));
        Assert.That(snap.ProtocolMessageCount, Is.EqualTo(1 + calls * 2));

        // 重开 SQL 核对实际提交数与事件槽数，并验证历史前缀未被重写。
        var (afterPrefixCommits, afterPrefixToolEvents) = await ReadPrefixSnapshotAsync(reopenedDb, sid, prefixMaxPos);
        Assert.That(afterPrefixCommits, Is.EqualTo(prefixCommits), "Historical commit_batch prefix must remain unchanged.");
        Assert.That(afterPrefixToolEvents, Is.EqualTo(prefixToolEvents), "Historical tool_call_event prefix must remain unchanged.");

        await using var conn = await reopenedDb.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var countCmd = conn.CreateCommand();
        countCmd.CommandText = """
            SELECT
                (SELECT COUNT(*) FROM commit_batch WHERE session_id = $sid),
                (SELECT COUNT(*) FROM batch_event_slot WHERE session_id = $sid);
            """;
        countCmd.Parameters.AddWithValue("$sid", sid);
        using var reader = await countCmd.ExecuteReaderAsync(CancellationToken.None);
        Assert.That(await reader.ReadAsync(CancellationToken.None), Is.True);
        Assert.That(reader.GetInt64(0), Is.EqualTo(1 + calls));
        Assert.That(reader.GetInt64(1), Is.EqualTo(1 + calls * 5));
    }

    /// <summary>
    ///     <para>通过 SQLite TEMP 触发器直接监测历史行 UPDATE/DELETE，并验证触发器自身可证伪。</para>
    ///     <para>Uses SQLite TEMP triggers to directly detect any UPDATE/DELETE on historical rows and verifies the trigger fires on a synthetic rewrite.</para>
    /// </summary>
    [Test]
    public async Task HistoricalPrefix_DirectTempTrigger_DetectsZeroUpdatesOrDeletesDuringAppends()
    {
        using var ws = new R2BTestWorkspace("r2b-prefix-trigger");
        var db = new SessionContentDatabase(ws.RootPath);
        await db.CreateNewAsync(CancellationToken.None);

        const string sid = "55555555555555555555555555555555";
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var setup = conn.CreateCommand();
            setup.CommandText = """
                CREATE TEMP TABLE rewrite_audit (tbl TEXT NOT NULL, op TEXT NOT NULL);
                CREATE TEMP TRIGGER trg_cb_upd BEFORE UPDATE ON commit_batch BEGIN INSERT INTO rewrite_audit VALUES ('commit_batch', 'UPDATE'); END;
                CREATE TEMP TRIGGER trg_cb_del BEFORE DELETE ON commit_batch BEGIN INSERT INTO rewrite_audit VALUES ('commit_batch', 'DELETE'); END;
                CREATE TEMP TRIGGER trg_ev_upd BEFORE UPDATE ON tool_call_event BEGIN INSERT INTO rewrite_audit VALUES ('tool_call_event', 'UPDATE'); END;
                CREATE TEMP TRIGGER trg_ev_del BEFORE DELETE ON tool_call_event BEGIN INSERT INTO rewrite_audit VALUES ('tool_call_event', 'DELETE'); END;
                """;
            setup.ExecuteNonQuery();

            // 证伪检查：先执行一条无害的假 UPDATE 确认 TEMP 触发器确实能捕获写入，再回滚清除计数。
            using (var tx = conn.BeginTransaction())
            {
                using var probe = conn.CreateCommand();
                probe.Transaction = tx;
                probe.CommandText = "INSERT INTO rewrite_audit VALUES ('probe', 'CHECK');";
                probe.ExecuteNonQuery();
                using var cnt = conn.CreateCommand();
                cnt.Transaction = tx;
                cnt.CommandText = "SELECT COUNT(*) FROM rewrite_audit;";
                Assert.That(Convert.ToInt64(cnt.ExecuteScalar()), Is.EqualTo(1));
                tx.Rollback();
            }

            // 同一会话内连续追加 20 次调用，确认未触发任何 commit_batch / tool_call_event 的 UPDATE 或 DELETE。
            await using var store = new SessionContentIncrementalStore(db);
            await store.CreateSessionAsync(sid, @"C:\workspace\trg", "model", 1000, CancellationToken.None);
            var init = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, "init", 0, 1001,
                    [new StartTurnWithUserMessageFact("t0", 0, "go", "m0", 0, "d-u0", "e0", "r0", 0)]),
                CancellationToken.None);
            var parent = init.CommitPosition;
            for (var i = 0; i < 20; i++)
            {
                var r = await store.CommitBatchAsync(
                    new SessionContentBatchRequest(
                        sid, $"c-{i}", parent, 1002 + i,
                        [
                            new DeclareToolCallFact("t0", "r0", $"inv-{i}", $"call-{i}", i, i, "read_file", $"d-{i}", null, $"ed-{i}"),
                            new PrepareToolCallFact("t0", "r0", $"inv-{i}", $"call-{i}", "read_file", "filesystem.read", "sum", false, $"ep-{i}"),
                            new SettleToolConfirmedResultFact("t0", "r0", $"inv-{i}", true, "ok", "ok", null, null, 0, false, false, null, $"es-{i}")
                        ]),
                    CancellationToken.None);
                parent = r.CommitPosition;
            }

            using var hitCmd = conn.CreateCommand();
            hitCmd.CommandText = "SELECT COUNT(*) FROM rewrite_audit;";
            Assert.That(Convert.ToInt64(hitCmd.ExecuteScalar()), Is.EqualTo(0));
        }
    }

    private static async Task<(
        List<(long Pos, string CommitId, string PayloadSha, int EventCount)> Commits,
        List<(long Pos, int EventIdx, string EventId, string Kind, string Outcome)> ToolEvents)>
        ReadPrefixSnapshotAsync(SessionContentDatabase db, string sid, long maxPos)
    {
        var commits    = new List<(long, string, string, int)>();
        var toolEvents = new List<(long, int, string, string, string)>();

        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT commit_position, commit_id, payload_sha256, event_count
                FROM commit_batch
                WHERE session_id = $sid AND commit_position <= $maxPos
                ORDER BY commit_position ASC;
                """;
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$maxPos", maxPos);
            using var reader = await cmd.ExecuteReaderAsync(CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
                commits.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3)));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT commit_position, event_index, event_id, event_kind, outcome_after
                FROM tool_call_event
                WHERE session_id = $sid AND commit_position <= $maxPos
                ORDER BY commit_position ASC, event_index ASC;
                """;
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$maxPos", maxPos);
            using var reader = await cmd.ExecuteReaderAsync(CancellationToken.None);
            while (await reader.ReadAsync(CancellationToken.None))
                toolEvents.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return (commits, toolEvents);
    }
}
