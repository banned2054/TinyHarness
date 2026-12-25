using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

/// <summary>
///     <para>R2-D 首轮审查修复的定向回归：声明分段身份/参数引用一致性、参数名顺序与引用释放、StateChange 订阅不累积。</para>
///     <para>Targeted regressions for R2-D first-review fixes: declaration identity/reference consistency, parameter-name order and release, and non-accumulating StateChange subscriptions.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class R2DReviewFixTests
{
    [Test]
    public async Task StrictResumeDeclaration_NormalTwoCallsAndContractAllowedNulls_RestoreExactArguments()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "normal-decl");
        var ids = await BuildTwoCallStoreAsync(storeDir, includeNullArgumentCall: true);

        var db = new SessionContentDatabase(storeDir);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var resume = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, ids.SessionId);

        var decls = resume.EffectiveMessages
                          .SelectMany(m => m.Parts.Where(p => p.PartKind == "tool_call_declaration").Select(p => (MessageId: m.MessageId, Part: p)))
                          .ToArray();
        Assert.That(decls, Has.Length.EqualTo(3));

        var dA = decls.Single(d => d.MessageId == "m-a-1").Part;
        var dB = decls.Single(d => d.MessageId == "m-a-2").Part;
        Assert.That(dA.BodyText, Is.EqualTo(ids.ArgsA));
        Assert.That(dA.ToolCallId, Is.EqualTo(ids.CallA));
        Assert.That(dA.ToolName, Is.EqualTo("read_file"));
        Assert.That(dA.SourceScope, Is.EqualTo("tool_arguments"));

        Assert.That(dB.BodyText, Is.EqualTo(ids.ArgsB));
        Assert.That(dB.ToolCallId, Is.EqualTo(ids.CallB));
        Assert.That(dB.ToolName, Is.EqualTo("search_text"));

        // 契约允许 tc.arguments_content_id 为 NULL（声明未携带参数 JSON）时原样恢复 null，不伪造 "{}" 或空串。
        var dNull = decls.Single(d => d.MessageId == "m-a-3").Part;
        Assert.That(dNull.BodyText, Is.Null);
        Assert.That(dNull.ToolCallId, Is.Not.Null.And.Not.Empty);
        Assert.That(dNull.ToolName, Is.Not.Null.And.Not.Empty);

        // DDL 允许分段省略 p.tool_call_id / p.tool_name / p.content_id：省略后按所属 tool_call 事实恢复且校验通过。
        await ExecAsync(conn, """
            UPDATE protocol_message_part SET tool_call_id = NULL, tool_name = NULL, content_id = NULL
            WHERE session_id = $sid AND message_id = 'm-a-1' AND part_kind = 'tool_call_declaration';
            """, ("$sid", ids.SessionId));
        var omitted = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, ids.SessionId);
        var dAOmitted = omitted.EffectiveMessages
                               .Single(m => m.MessageId == "m-a-1").Parts
                               .Single(p => p.PartKind == "tool_call_declaration");
        Assert.That(dAOmitted.BodyText, Is.EqualTo(ids.ArgsA));
        Assert.That(dAOmitted.ToolCallId, Is.EqualTo(ids.CallA));
        Assert.That(dAOmitted.ToolName, Is.EqualTo("read_file"));
    }

    [Test]
    public async Task StrictResumeDeclaration_SwapContentRefBetweenTwoCalls_IsRejectedDataCorruption()
    {
        using var ws = new R2DIsolatedRoot();
        var storeDir = Path.Combine(ws.Root, "swap-content");
        var ids = await BuildTwoCallStoreAsync(storeDir, includeNullArgumentCall: false);

        var db = new SessionContentDatabase(storeDir);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);

        // 先证明正常状态可读回各自参数（排除其他无关损坏）。
        var before = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, ids.SessionId);
        Assert.That(before.EffectiveMessages.Single(m => m.MessageId == "m-a-1").Parts
                            .Single(p => p.PartKind == "tool_call_declaration").BodyText, Is.EqualTo(ids.ArgsA));

        // 把 A 声明的 p.content_id 改指 B 调用的合法 tool_arguments blob：FK、SHA-256、source_scope 全部合法，
        // 旧 COALESCE 会读 B 参数并通过校验；修复后必须在读取返回前判 DataCorruption。
        var blobB = await ScalarStringAsync(conn,
            "SELECT arguments_content_id FROM tool_call WHERE session_id = $sid AND invocation_id = $iid;",
            ("$sid", ids.SessionId), ("$iid", "inv-2"));
        await ExecAsync(conn, """
            UPDATE protocol_message_part SET content_id = $cidB
            WHERE session_id = $sid AND message_id = 'm-a-1' AND part_kind = 'tool_call_declaration';
            """, ("$sid", ids.SessionId), ("$cidB", blobB));

        var ex = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, ids.SessionId));
        Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(ex.Message, Does.Not.Contain(ids.ArgsB), "错误消息不得泄露被串换参数原文。");
    }

    [Test]
    public async Task StrictResumeDeclaration_WrongCallIdToolNameOrMissingToolCall_AreRejectedDataCorruption()
    {
        // 逐例在独立库制造一种篡改，避免前一次篡改干扰后一例。
        foreach (var kind in new[] { "tool_call_id", "tool_name", "missing_tc" })
        {
            using var ws = new R2DIsolatedRoot();
            var storeDir = Path.Combine(ws.Root, "wrong-id");
            var ids = await BuildTwoCallStoreAsync(storeDir, includeNullArgumentCall: false);
            var db = new SessionContentDatabase(storeDir);

            if (kind == "missing_tc")
            {
                // 关外键制造孤儿引用，验证 LEFT JOIN 未匹配 tc 时抛 DataCorruption 而非丢段或返回 NULL。
                await using (var setupConn = new SqliteConnection(SessionSqlite.ConnectionString(db.DatabasePath, SqliteOpenMode.ReadWrite)))
                {
                    await setupConn.OpenAsync();
                    await ExecAsync(setupConn, "PRAGMA foreign_keys = OFF;");
                    await ExecAsync(setupConn,
                        "UPDATE protocol_message_part SET invocation_id = 'inv-does-not-exist' WHERE session_id = $sid AND message_id = 'm-a-1';",
                        ("$sid", ids.SessionId));
                }
            }
            else
            {
                await using var setupConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
                if (kind == "tool_call_id")
                    await ExecAsync(setupConn,
                        "UPDATE protocol_message_part SET tool_call_id = $other WHERE session_id = $sid AND message_id = 'm-a-1' AND part_kind = 'tool_call_declaration';",
                        ("$sid", ids.SessionId), ("$other", ids.CallB));
                else
                    await ExecAsync(setupConn,
                        "UPDATE protocol_message_part SET tool_name = 'write_file' WHERE session_id = $sid AND message_id = 'm-a-1' AND part_kind = 'tool_call_declaration';",
                        ("$sid", ids.SessionId));
            }

            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            var ex = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, ids.SessionId));
            Assert.That(ex!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption), $"case={kind}");
        }
    }

    [Test]
    public async Task CommandCache_ReleasesLargeParameterValues_AfterExecuteNonQueryReaderAndFailure()
    {
        using var ws = new R2DIsolatedRoot();
        var db = new SessionContentDatabase(Path.Combine(ws.Root, "cache-gc"));
        await db.CreateNewAsync(CancellationToken.None);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        await ExecAsync(conn, "CREATE TEMP TABLE cache_gc_probe (id INTEGER PRIMARY KEY, v TEXT);");

        var nonQueryWeak = RunNonQueryLargeParam(conn);
        var readerWeak = RunReaderLargeParam(conn);
        var failWeak = RunFailingLargeParam(conn);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(nonQueryWeak.IsAlive, Is.False, "ExecuteNonQuery 后缓存不得继续引用上次大字符串参数。");
        Assert.That(readerWeak.IsAlive, Is.False, "ExecuteReader 返回后缓存不得继续引用上次大字符串参数。");
        Assert.That(failWeak.IsAlive, Is.False, "执行异常驱逐后不得继续引用大字符串参数。");

        // 缓存项经历值清理/异常驱逐后再次使用仍正常执行且参数绑定正确。
        await using (var check = conn.CreateCommand())
        {
            check.CommandText = "SELECT COUNT(*), MAX(LENGTH(v)), MIN(LENGTH(v)) FROM cache_gc_probe;";
            using var r = check.ExecuteReader();
            Assert.That(r.Read(), Is.True);
            Assert.That(r.GetInt64(0), Is.EqualTo(3), "同一SQL两次插入 + 冲突前一次插入成功（第二次冲突回滚）应恰好 3 行。");
            Assert.That(r.GetInt64(1), Is.EqualTo(2_000_000));
            Assert.That(r.GetInt64(2), Is.EqualTo(6)); // 第二次复用同一 SQL 插入 "second"
        }
    }

    [Test]
    public void CommandCache_SameSqlDifferentParameterNamesOrOrder_ThrowsBeforeRebindAndKeepsOriginalCache()
    {
        using var ws = new R2DIsolatedRoot();
        var dir = Path.Combine(ws.Root, "cache-param-check");
        Directory.CreateDirectory(dir);
        var db = new SessionContentDatabase(dir);
        db.CreateNewAsync(CancellationToken.None).GetAwaiter().GetResult();
        using var conn = db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).GetAwaiter().GetResult();
        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = "CREATE TEMP TABLE cache_order_probe (a TEXT, b TEXT);";
            setup.ExecuteNonQuery();
        }

        const string sql = "INSERT INTO cache_order_probe (a, b) VALUES ($a, $b);";
        var c1 = SessionContentCommandCache.Rent(conn, null, sql, "$a", "$b");
        c1[0] = "A1"; c1[1] = "B1";
        c1.ExecuteNonQuery();

        Assert.Throws<ArgumentException>(() => SessionContentCommandCache.Rent(conn, null, sql, "$b", "$a"));
        Assert.Throws<ArgumentException>(() => SessionContentCommandCache.Rent(conn, null, sql, "$a"));
        Assert.Throws<ArgumentException>(() => SessionContentCommandCache.Rent(conn, null, sql, "$a", "$x"));

        var c2 = SessionContentCommandCache.Rent(conn, null, sql, "$a", "$b");
        Assert.That(ReferenceEquals(c1, c2), Is.True, "参数名/顺序不匹配不得破坏原缓存项。");
        c2[0] = "A2"; c2[1] = "B2";
        c2.ExecuteNonQuery();

        using var read = conn.CreateCommand();
        read.CommandText = "SELECT a, b FROM cache_order_probe ORDER BY rowid;";
        using var reader = read.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That((reader.GetString(0), reader.GetString(1)), Is.EqualTo(("A1", "B1")));
        Assert.That(reader.Read(), Is.True);
        Assert.That((reader.GetString(0), reader.GetString(1)), Is.EqualTo(("A2", "B2")));
        Assert.That(reader.Read(), Is.False);
    }

    [Test]
    public void CommandCache_ReopenSameConnectionRepeatedly_DoesNotAccumulateStateChangeHandlers()
    {
        using var ws = new R2DIsolatedRoot();
        var dir = Path.Combine(ws.Root, "cache-subscriptions");
        Directory.CreateDirectory(dir);
        var db = new SessionContentDatabase(dir);
        db.CreateNewAsync(CancellationToken.None).GetAwaiter().GetResult();

        using var conn = new SqliteConnection(SessionSqlite.ConnectionString(db.DatabasePath, SqliteOpenMode.ReadWrite));
        var field = typeof(DbConnection).GetField("StateChange", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.That(field, Is.Not.Null);

        static int HandlerCount(DbConnection connection, FieldInfo stateChangeField)
        {
            if (stateChangeField.GetValue(connection) is StateChangeEventHandler h)
                return h.GetInvocationList().Length;
            return 0;
        }

        var baseline = HandlerCount(conn, field!);
        for (var cycle = 0; cycle < 8; cycle++)
        {
            conn.Open();
            for (var r = 0; r < 3; r++)
            {
                var cmd = SessionContentCommandCache.Rent(conn, null, "SELECT $v + 1;", "$v");
                cmd[0] = r;
                Assert.That(Convert.ToInt64(cmd.ExecuteScalar()), Is.EqualTo(r + 1));
            }
            Assert.That(HandlerCount(conn, field!), Is.EqualTo(baseline + 1),
                        $"Open cycle {cycle} must register exactly one StateChange handler for cache.");
            conn.Close();
            Assert.That(HandlerCount(conn, field!), Is.EqualTo(baseline),
                        $"Close cycle {cycle} must unsubscribe StateChange handler so handlers never accumulate.");
        }

        Assert.That(HandlerCount(conn, field!), Is.EqualTo(baseline));
    }

    private static WeakReference RunNonQueryLargeParam(SqliteConnection conn)
    {
        using var tx = conn.BeginTransaction(deferred : false);
        var payload = new string('z', 2_000_000);
        var weak = new WeakReference(payload);
        const string sql = "INSERT INTO cache_gc_probe (id, v) VALUES ($id, $v);";
        var cmd = SessionContentCommandCache.Rent(conn, tx, sql, "$id", "$v");
        cmd[0] = 1;
        cmd[1] = payload;
        cmd.ExecuteNonQuery();
        // 同一 SQL 立即换小参数再执行一次，验证清理参数引用后再次绑定正常。
        cmd[0] = 2;
        cmd[1] = "second";
        cmd.ExecuteNonQuery();
        tx.Commit();
        payload = null!;
        return weak;
    }

    private static WeakReference RunReaderLargeParam(SqliteConnection conn)
    {
        var payload = new string('r', 2_000_000);
        var weak = new WeakReference(payload);
        var cmd = SessionContentCommandCache.Rent(conn, null, "SELECT $v;", "$v");
        cmd[0] = payload;
        using (var reader = cmd.ExecuteReader())
        {
            Assert.That(reader.Read(), Is.True);
            Assert.That(reader.GetString(0).Length, Is.EqualTo(2_000_000));
        }
        payload = null!;
        return weak;
    }

    private static WeakReference RunFailingLargeParam(SqliteConnection conn)
    {
        var payload = new string('f', 2_000_000);
        var weak = new WeakReference(payload);
        var cmd = SessionContentCommandCache.Rent(conn, null, "INSERT INTO cache_gc_probe (id, v) VALUES (99, $v);", "$v");
        cmd[0] = payload;
        cmd.ExecuteNonQuery();
        // 制造主键冲突失败，触发缓存驱逐分支。
        cmd[0] = payload;
        Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
        payload = null!;
        return weak;
    }

    private sealed record TwoCallIds(
        string SessionId, string TurnId, string RunId,
        string ArgsA, string ArgsB, string CallA, string CallB);

    private static async Task<TwoCallIds> BuildTwoCallStoreAsync(string storeDir, bool includeNullArgumentCall)
    {
        var sid = R2DDatasets.NewHex32();
        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        const string argsA = "{\"path\":\"alpha-src.cs\",\"mode\":\"read\"}";
        const string argsB = "{\"pattern\":\"needleBeta\",\"scope\":\"src\"}";

        await using var store = new SessionContentIncrementalStore(db);
        await store.CreateSessionAsync(sid, @"C:\work\decl", "model", 1_700_000_000_000, CancellationToken.None);
        var init = await store.CommitBatchAsync(
            new SessionContentBatchRequest(
                sid, "init-1", 0, 1_700_000_000_001,
                [new StartTurnWithUserMessageFact("t1", 0, "user go", "m-u-1", 0, "d-u-1", "ev-u-1", "r1", 0)]),
            CancellationToken.None);
        var parent = init.CommitPosition;
        var nextProto = 1;

        async Task AddToolAsync(int idx, string tool, string cap, string? args, string resultBody)
        {
            var inv = $"inv-{idx}";
            var call = $"call-{idx}";
            var r = await store.CommitBatchAsync(
                new SessionContentBatchRequest(
                    sid, $"call-batch-{idx}", parent, 1_700_000_000_100 + idx,
                    [
                        new DeclareToolCallFact("t1", "r1", inv, call, idx - 1, 0, tool, $"d-tool-{idx}", args, $"ed-{idx}"),
                        new PrepareToolCallFact("t1", "r1", inv, call, tool, cap, "summary", false, $"ep-{idx}"),
                        new AppendProtocolMessageFact("r1", $"m-a-{idx}", nextProto++, "Assistant", null,
                            AdvanceCompleteBoundary : false, EventId : $"ea-{idx}",
                            DeclaredTools : [new SessionContentDeclaredToolPart(inv, call)]),
                        new SettleToolConfirmedResultFact("t1", "r1", inv, true, resultBody, resultBody,
                            null, null, 0, false, false, null, $"es-{idx}"),
                        new AppendProtocolMessageFact("r1", $"m-t-{idx}", nextProto++, "Tool", resultBody,
                            ToolCallId : call, ToolName : tool, AdvanceCompleteBoundary : true,
                            EventId : $"et-{idx}", ToolInvocationId : inv)
                    ]),
                CancellationToken.None);
            parent = r.CommitPosition;
        }

        await AddToolAsync(1, "read_file", "filesystem.read", argsA, "result-body-alpha");
        await AddToolAsync(2, "search_text", "filesystem.search", argsB, "result-body-beta");
        if (includeNullArgumentCall)
            await AddToolAsync(3, "read_file", "filesystem.read", null, "result-body-null-args");

        await store.CheckpointTruncateAsync(CancellationToken.None);
        return new TwoCallIds(sid, "t1", "r1", argsA, argsB, "call-1", "call-2");
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }
}
