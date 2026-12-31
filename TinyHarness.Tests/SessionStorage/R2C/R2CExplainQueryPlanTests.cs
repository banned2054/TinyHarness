using System.Text.RegularExpressions;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2C;

[TestFixture]
public sealed class R2CExplainQueryPlanTests
{
    [TestCase("SELECT * FROM t WHERE id=1 ORDER BY id", false)]
    [TestCase("SELECT * FROM t\nWhErE (id=1 oR id=2)\nORDER\tBY id", true)]
    [TestCase("SELECT (SELECT a FROM u WHERE a OR b ORDER BY a) FROM t WHERE id=1 ORDER BY id", false)]
    [TestCase("SELECT * FROM t WHERE EXISTS (SELECT 1 FROM u WHERE a OR b ORDER BY a) ORDER BY id", false)]
    [TestCase("SELECT * FROM t WHERE id=1 OR EXISTS (SELECT 1 FROM u\nWHERE a ORDER BY a) ORDER BY id", true)]
    [TestCase("SELECT * FROM t WHERE origin='it''s OR (' AND \"x\"\" OR \"=[OR] AND `OR`=1 -- OR\nORDER /* OR */ BY id", false)]
    [TestCase("SELECT * FROM t WHERE id=1/* ORDER BY */or(id=2) ORDER BY id", true)]
    public void WindowFilter_DetectsOnlyOuterQueryDisjunctions(string sql, bool expected) =>
        Assert.That(HasOuterFilterOr(sql), Is.EqualTo(expected));

    private static bool HasOuterFilterOr(string sql)
    {
        // 引号、注释和参数整体分词，避免其中的括号或关键字影响外层查询。
        const string tokens = """
            \s+|--[^\r\n]*|/\*[\s\S]*?\*/|'(?:''|[^'])*'|"(?:""|[^"])*"|`(?:``|[^`])*`|\[[^\]]*\]|[@:$]?[\w$]+|.
            """;
        var depth = 0;
        var subquery = 0;
        var inWhere = false;
        var order = false;
        var found = false;
        foreach (Match match in Regex.Matches(sql, tokens))
        {
            var token = match.Value;
            if (char.IsWhiteSpace(token[0]) || token.StartsWith("--", StringComparison.Ordinal) ||
                token.StartsWith("/*", StringComparison.Ordinal)) continue;

            if (order && token.Equals("BY", StringComparison.OrdinalIgnoreCase)) return found;
            order = false;
            if (token == "(") depth++;
            else if (token == ")")
            {
                if (depth == subquery) subquery = 0;
                depth--;
            }
            else if (depth == 0 && token.Equals("WHERE", StringComparison.OrdinalIgnoreCase)) inWhere = true;
            else if (depth == 0 && inWhere && token.Equals("ORDER", StringComparison.OrdinalIgnoreCase)) order = true;
            // 普通括号内的 OR 仍属于外层过滤条件，只有子查询独立计数。
            else if (depth > 0 && subquery == 0 && token.Equals("SELECT", StringComparison.OrdinalIgnoreCase))
                subquery = depth;
            else if (inWhere && subquery == 0 && token.Equals("OR", StringComparison.OrdinalIgnoreCase))
                found = true;
        }

        throw new AssertionException($"Missing top-level WHERE or ORDER BY in window SQL: {sql}");
    }

    [Test]
    public async Task CoreQueries_ReuseActualStoreSql_AndUseInitialIndexesWithoutFullTableScans()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 20);

        AssertUsesIndex(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, tx: null,
                SessionContentQueryStore.BuildTimelineWindowSql(
                    SessionContentWindowScope.Main, descending: true, includeBodyText: true),
                ("$sid", sid), ("$upper", 21L), ("$limit", 5L)),
            "ix_timeline_session_pos",
            "Main timeline tail query (actual SQL)");

        AssertUsesIndex(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, tx: null,
                SessionContentQueryStore.DescribeRunSegmentsSql,
                ("$sid", sid), ("$rid", rid), ("$limit", 100L)),
            "ix_timeline_session_run_pos",
            "Long run internal segments query (actual SQL)");

        AssertUsesIndex(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, tx: null,
                SessionContentQueryStore.StrictResumeMessagesSql,
                ("$sid", sid), ("$boundary", 21)),
            "ix_protocol_message_session_idx",
            "Strict resume protocol message query (actual SQL)");

        AssertUsesIndex(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, tx: null,
                SessionContentQueryStore.StrictResumeUnsettledUnknownSql,
                ("$sid", sid), ("$ackPos", 0L)),
            "ix_tool_call_unsettled_unknown",
            "Unsettled unknown tool calls query (actual SQL)");

        foreach (var (label, sql, parameters, seekToken) in new (string, string, (string, object)[], string)[]
        {
            ("ListSessions first page", SessionContentQueryStore.ListSessionsFirstPageSql,
             [("$upperActivity", long.MaxValue), ("$limit", 6L)], "last_activity_utc<"),
            ("ListSessions same-activity keyset", SessionContentQueryStore.ListSessionsSameActivityKeysetSql,
             [("$afterActivity", 12345L), ("$afterSessionId", "abc"), ("$limit", 6L)], "session_id>"),
            ("ListSessions older-activity range", SessionContentQueryStore.ListSessionsOlderActivitySql,
             [("$afterActivity", 12345L), ("$upperActivity", long.MaxValue), ("$limit", 6L)], "last_activity_utc<")
        })
        {
            Assert.That(sql, Does.Not.Contain(" OR "));
            var plan = SessionContentQueryStore.ExplainQueryPlan(conn, null, sql, parameters);
            AssertNoScanOrTempBTree(plan, label);
            var joined = string.Join(" | ", plan);
            Assert.That(joined, Does.Contain("ix_session_activity_keyset"));
            Assert.That(joined, Does.Contain(seekToken), $"{label} must seek on keyset column '{seekToken}'. Plan: {joined}");
            Assert.That(plan.Any(l => l.Contains("PRIMARY KEY", StringComparison.Ordinal)), Is.True,
                        $"{label} tombstone anti-join should probe session_tombstone by PRIMARY KEY. Plan: {joined}");
            TestContext.Out.WriteLine($"[EXPLAIN {label}] {joined}");
        }
    }

    [Test]
    public async Task ListSessions_PopulatedTwoThousandRows_MainTablePlanIsIndexRangeWithoutScanOrTempSort()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        using (var tx = conn.BeginTransaction(deferred: false))
        {
            for (var i = 0; i < 2_000; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                         last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                         created_utc, updated_utc, last_activity_utc)
                    VALUES ($sid, 'C:\work', 'gpt-test', $t, 0, 0, 0, 0, 1, 1, $act);
                    """;
                cmd.Parameters.AddWithValue("$sid", i.ToString("D32"));
                cmd.Parameters.AddWithValue("$t", $"S{i}");
                cmd.Parameters.AddWithValue("$act", 5_000_000L - (i / 3));
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var firstPlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.ListSessionsFirstPageSql,
            ("$upperActivity", long.MaxValue), ("$limit", 51L));
        AssertNoScanOrTempBTree(firstPlan, "2000-session first page");
        Assert.That(string.Join(" | ", firstPlan), Does.Contain("SEARCH s USING INDEX ix_session_activity_keyset"));

        var sameTiePlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.ListSessionsSameActivityKeysetSql,
            ("$afterActivity", 4_998_000L), ("$afterSessionId", new string('3', 32)), ("$limit", 51L));
        AssertNoScanOrTempBTree(sameTiePlan, "2000-session same-activity keyset page");
        Assert.That(string.Join(" | ", sameTiePlan), Does.Contain("last_activity_utc=?").And.Contain("session_id>"));

        var olderPlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.ListSessionsOlderActivitySql,
            ("$afterActivity", 4_998_000L), ("$upperActivity", long.MaxValue), ("$limit", 51L));
        AssertNoScanOrTempBTree(olderPlan, "2000-session older-activity page");
        Assert.That(string.Join(" | ", olderPlan), Does.Contain("ix_session_activity_keyset"));

        TestContext.Out.WriteLine($"[EXPLAIN 2000-session first page] {string.Join(" | ", firstPlan)}");
        TestContext.Out.WriteLine($"[EXPLAIN 2000-session same-activity keyset] {string.Join(" | ", sameTiePlan)}");
        TestContext.Out.WriteLine($"[EXPLAIN 2000-session older-activity] {string.Join(" | ", olderPlan)}");

        var seen = new List<string>();
        SessionContentSessionListCursor? cursor = null;
        do
        {
            var page = SessionContentQueryStore.ListSessions(conn, limit: 200, cursor: cursor);
            Assert.That(page.Items.Count, Is.LessThanOrEqualTo(200));
            seen.AddRange(page.Items.Select(i => i.SessionId));
            cursor = page.NextCursor;
            if (!page.HasMore) break;
        } while (true);

        Assert.That(seen.Count, Is.EqualTo(2_000));
        Assert.That(seen.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(2_000));
    }

    [Test]
    public async Task EveryCoreReadQuery_ActualSql_HasIndexOrPkPlanWithoutTableScansOrOffset()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 30);

        var windowCases = new (string Label, string Sql, (string Name, object Value)[] Params, string[] ExpectedIndex, string ExtraSeek)[]
        {
            ("Main tail", SessionContentQueryStore.BuildTimelineWindowSql(
                SessionContentWindowScope.Main, true, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$limit", 6L)], ["ix_timeline_session_pos"], "first_commit_position<"),
            ("Earlier same-commit keyset", SessionContentQueryStore.BuildTimelineEqualKeyWindowSql(
                SessionContentWindowScope.Main, "<", true, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$bidx", 5), ("$limit", 6L)], ["ix_timeline_session_pos"], "first_event_index<"),
            ("Earlier cross-commit keyset", SessionContentQueryStore.BuildTimelineCrossCommitWindowSql(
                SessionContentWindowScope.Main, "<", true, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$limit", 6L)], ["ix_timeline_session_pos"], "first_commit_position<"),
            ("Later same-commit keyset", SessionContentQueryStore.BuildTimelineEqualKeyWindowSql(
                SessionContentWindowScope.Main, ">", false, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$bidx", 5), ("$limit", 6L)], ["ix_timeline_session_pos"], "first_event_index>"),
            ("Later cross-commit keyset", SessionContentQueryStore.BuildTimelineCrossCommitWindowSql(
                SessionContentWindowScope.Main, ">", false, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$limit", 6L)], ["ix_timeline_session_pos"], "first_commit_position>"),
            ("Around metadata same-commit earlier", SessionContentQueryStore.BuildTimelineEqualKeyWindowSql(
                SessionContentWindowScope.Main, "<", true, includeBodyText: false),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$bidx", 5), ("$limit", 4L)], ["ix_timeline_session_pos"], "first_event_index<"),
            ("Around metadata cross-commit later", SessionContentQueryStore.BuildTimelineCrossCommitWindowSql(
                SessionContentWindowScope.Main, ">", false, includeBodyText: false),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$limit", 4L)], ["ix_timeline_session_pos"], "first_commit_position>"),
            ("Run tail", SessionContentQueryStore.BuildTimelineWindowSql(
                SessionContentWindowScope.ForRun(rid), true, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$limit", 6L), ("$rid", rid)], ["ix_timeline_session_run_pos"], "first_commit_position<"),
            ("Run same-commit earlier", SessionContentQueryStore.BuildTimelineEqualKeyWindowSql(
                SessionContentWindowScope.ForRun(rid), "<", true, includeBodyText: true),
             [("$sid", sid), ("$upper", 31L), ("$bpos", 15L), ("$bidx", 5), ("$limit", 6L), ("$rid", rid)],
             ["ix_timeline_session_run_pos", "ix_timeline_session_pos"], "first_event_index<")
        };

        foreach (var (label, sql, parameters, expectedIndex, extraSeek) in windowCases)
        {
            Assert.That(sql, Does.Not.Contain("OFFSET").IgnoreCase, $"{label} SQL must never use deep OFFSET paging.");
            Assert.That(HasOuterFilterOr(sql), Is.False,
                        $"{label} keyset SQL must not use OR residual key filters.");
            var plan = SessionContentQueryStore.ExplainQueryPlan(conn, null, sql, parameters);
            AssertNoFullScanAndUsesOneOf(plan, expectedIndex, label);
            Assert.That(string.Join(" | ", plan), Does.Contain(extraSeek), $"{label} plan must seek composite key '{extraSeek}'. Plan: {string.Join(" | ", plan)}");
            if (label.StartsWith("Main", StringComparison.Ordinal) || label.StartsWith("Earlier", StringComparison.Ordinal) ||
                label.StartsWith("Later", StringComparison.Ordinal) || label.StartsWith("Around", StringComparison.Ordinal))
                Assert.That(string.Join(" | ", plan), Does.Not.Contain("protocol_message"));
        }

        TestContext.Out.WriteLine($"[EXPLAIN Main tail window] {string.Join(" | ", SessionContentQueryStore.ExplainQueryPlan(conn, null, windowCases[0].Sql, windowCases[0].Params))}");
        TestContext.Out.WriteLine($"[EXPLAIN Earlier same-commit keyset] {string.Join(" | ", SessionContentQueryStore.ExplainQueryPlan(conn, null, windowCases[1].Sql, windowCases[1].Params))}");
        TestContext.Out.WriteLine($"[EXPLAIN Earlier cross-commit keyset] {string.Join(" | ", SessionContentQueryStore.ExplainQueryPlan(conn, null, windowCases[2].Sql, windowCases[2].Params))}");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadEntryByIdSql(true),
                ("$sid", sid), ("$did", "entry-5")),
            ["PRIMARY KEY"], "ReadAroundKey target PK lookup");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ReadEntryMetadataByIdSql,
                ("$sid", sid), ("$did", "entry-5")),
            ["PRIMARY KEY"], "Cursor anchor metadata-only lookup");

        var reasoningBatchSql = SessionContentQueryStore.BuildReadBodiesBatchSql(3, reasoning: true);
        Assert.That(reasoningBatchSql, Does.Contain("t.reasoning_content_id").And.Not.Contain("t.primary_content_id"));
        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, reasoningBatchSql,
                ("$sid", sid), ("$maxBytes", 4096), ("$id0", "entry-1"), ("$id1", "entry-2"), ("$id2", "entry-3")),
            ["PRIMARY KEY"], "Reasoning batch body read PK lookups");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadBodiesBatchSql(3),
                ("$sid", sid), ("$maxBytes", 4096), ("$id0", "entry-1"), ("$id1", "entry-2"), ("$id2", "entry-3")),
            ["PRIMARY KEY"], "Batch primary body read PK lookups");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadBodyChunkSql(reasoning: true),
                ("$sid", sid), ("$did", "entry-1"), ("$byteOffset", 1L), ("$chunkBytes", SessionContentQueryStore.BodySliceChunkBytes)),
            ["PRIMARY KEY"], "Chunked reasoning slice lookup by PK");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadBodyChunkSql(reasoning: false),
                ("$sid", sid), ("$did", "entry-1"), ("$byteOffset", 1L), ("$chunkBytes", SessionContentQueryStore.BodySliceChunkBytes)),
            ["PRIMARY KEY"], "Chunked body slice BLOB substr lookup by PK");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadBodyByteLengthSql(reasoning: true),
                ("$sid", sid), ("$did", "entry-1")),
            ["PRIMARY KEY"], "Reasoning slice byte_length/scope lookup by PK");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.BuildReadBodyByteLengthSql(reasoning: false),
                ("$sid", sid), ("$did", "entry-1")),
            ["PRIMARY KEY"], "Body slice byte_length lookup by PK");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.DescribeRunSegmentsSql,
                ("$sid", sid), ("$rid", rid), ("$limit", 500L)),
            ["ix_timeline_session_run_pos"], "DescribeRunSegments first bounded segment page");

        var deepAfterSameCommit = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.DescribeRunSegmentsSameCommitAfterSql,
            ("$sid", sid), ("$rid", rid), ("$afterPos", 3900L), ("$afterEventIndex", 10), ("$limit", 200L));
        AssertNoFullScanAndUsesOneOf(deepAfterSameCommit, ["ix_timeline_session_run_pos"], "DescribeRunSegments same-commit after key");
        Assert.That(string.Join(" | ", deepAfterSameCommit), Does.Contain("first_event_index>"));

        var deepLaterCommit = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, SessionContentQueryStore.DescribeRunSegmentsLaterCommitSql,
            ("$sid", sid), ("$rid", rid), ("$afterPos", 3900L), ("$limit", 200L));
        AssertNoFullScanAndUsesOneOf(deepLaterCommit, ["ix_timeline_session_run_pos"], "DescribeRunSegments later-commit after key");
        Assert.That(string.Join(" | ", deepLaterCommit), Does.Contain("first_commit_position>"));

        var segStartEqualSql = SessionContentQueryStore.BuildReadSegmentStartSql(true);
        var segStartLaterSql = SessionContentQueryStore.BuildReadSegmentStartSql(false);
        var segStartEqualPlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, segStartEqualSql,
            ("$sid", sid), ("$rid", rid), ("$upper", 4001L), ("$startPos", 3902L), ("$startEventIndex", 0), ("$limit", 51L));
        AssertNoFullScanAndUsesOneOf(segStartEqualPlan, ["ix_timeline_session_run_pos"], "ReadSegmentAtPosition equal-commit start");
        Assert.That(string.Join(" | ", segStartEqualPlan), Does.Contain("first_event_index>"));

        var segStartLaterPlan = SessionContentQueryStore.ExplainQueryPlan(
            conn, null, segStartLaterSql,
            ("$sid", sid), ("$rid", rid), ("$upper", 4001L), ("$startPos", 3902L), ("$limit", 51L));
        AssertNoFullScanAndUsesOneOf(segStartLaterPlan, ["ix_timeline_session_run_pos"], "ReadSegmentAtPosition later-commit start");
        Assert.That(string.Join(" | ", segStartLaterPlan), Does.Contain("first_commit_position>"));

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ReadSegmentEarlierCommitProbeSql,
                ("$sid", sid), ("$rid", rid), ("$upper", 4001L), ("$startPos", 3902L)),
            ["ix_timeline_session_run_pos"], "ReadSegmentAtPosition cross-commit predecessor probe");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ReadSegmentSameCommitEarlierProbeSql,
                ("$sid", sid), ("$rid", rid), ("$upper", 4001L), ("$startPos", 3902L), ("$startEventIndex", 5)),
            ["ix_timeline_session_run_pos"], "ReadSegmentAtPosition same-commit predecessor probe");

        TestContext.Out.WriteLine($"[EXPLAIN ReadSegmentStart equal-commit] {string.Join(" | ", segStartEqualPlan)}");
        TestContext.Out.WriteLine($"[EXPLAIN ReadSegmentStart later-commit] {string.Join(" | ", segStartLaterPlan)}");
        TestContext.Out.WriteLine($"[EXPLAIN ReadEntryMetadataById] {string.Join(" | ", SessionContentQueryStore.ExplainQueryPlan(conn, null, SessionContentQueryStore.ReadEntryMetadataByIdSql, ("$sid", sid), ("$did", "entry-5")))}");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ReadTurnCopyForRunSql,
                ("$sid", sid), ("$tid", tid), ("$rid", rid), ("$upper", 20L)),
            ["ix_timeline_session_run_pos", "ix_timeline_session_pos"], "ReadTurnCopy by Run");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.ReadTurnCopyForTurnSql,
                ("$sid", sid), ("$tid", tid), ("$upper", 20L)),
            ["ix_timeline_session_pos", "ix_timeline_session_run_pos"], "ReadTurnCopy by Turn");

        AssertNoFullScanAndUsesOneOf(
            SessionContentQueryStore.ExplainQueryPlan(
                conn, null, SessionContentQueryStore.StrictResumePartsSql,
                ("$sid", sid), ("$boundary", 20)),
            ["protocol_message"], "Strict resume parts join via protocol_message index and part PK");
    }

    private static void AssertUsesIndex(
        IReadOnlyList<string> planLines, string expectedToken, string label)
    {
        var joined = string.Join(" | ", planLines);
        Assert.That(joined, Does.Contain(expectedToken),
                    $"{label} did not reference expected '{expectedToken}'. Plan: {joined}");
        Assert.That(joined, Does.Not.Contain("SCAN "),
                    $"{label} unexpectedly performed a full table scan. Plan: {joined}");
    }

    private static void AssertNoScanOrTempBTree(IReadOnlyList<string> planLines, string label)
    {
        var joined = string.Join(" | ", planLines);
        Assert.That(planLines, Is.Not.Empty, $"{label} produced empty EXPLAIN QUERY PLAN.");
        Assert.That(joined, Does.Not.Contain("SCAN "), $"{label} performed a table/index SCAN. Plan: {joined}");
        Assert.That(joined, Does.Not.Contain("TEMP B-TREE"), $"{label} used TEMP B-TREE sort. Plan: {joined}");
        Assert.That(joined, Does.Not.Contain("OFFSET"), $"{label} plan contains OFFSET. Plan: {joined}");
    }

    private static void AssertNoFullScanAndUsesOneOf(
        IReadOnlyList<string> planLines, string[] expectedTokens, string label)
    {
        AssertNoScanOrTempBTree(planLines, label);
        var joined = string.Join(" | ", planLines);
        Assert.That(expectedTokens.Any(tok => joined.Contains(tok, StringComparison.Ordinal)), Is.True,
                    $"{label} did not reference any of [{string.Join(", ", expectedTokens)}]. Plan: {joined}");
    }
}
