using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.Contracts;

namespace TinyHarness.Tests.SessionStorage.R2C;

[TestFixture]
public sealed class R2CContractAndLegacyParityTests
{
    [Test]
    public async Task StrictResumeSnapshot_ReturnsCompleteBoundaryMessagesAndUnsettledUnknownCalls()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 3);

        var resume = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid);
        Assert.That(resume.SessionId, Is.EqualTo(sid));
        Assert.That(resume.CompleteProtocolBoundary, Is.EqualTo(4));
        Assert.That(resume.EffectiveMessages, Has.Count.EqualTo(4));
        Assert.That(resume.EffectiveMessages.Select(m => m.ProtocolIndex), Is.EqualTo(new[] { 0, 1, 2, 3 }));
        Assert.That(resume.UnsettledUnknownInvocationIds, Is.Empty);
    }

    [Test]
    public async Task Legacy22Kinds_RealImportMapsKindsToRelationalFactsAndControlTables()
    {
        Assert.That(TargetContractMappingParticipant.Frozen22KindDispositions.Count, Is.EqualTo(22));
        Assert.That(TargetContractMappingParticipant.Frozen22KindDispositions["checkpoint"],
                    Is.EqualTo(TargetKindDisposition.Rejected));

        var model = new SessionModelIdentity("gpt-test", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        using var dir = new TestTempDir();
        using var work = new TestTempDir();
        var sid = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sid, work.Root, model);
        var options = new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 };
        var context = new ConversationContext(options);
        context.Append(ChatMessage.System("sys"));
        var turn = new SessionTurn("turn-real-1", "hello user");
        var run = new SessionRun("run-real-1", sid, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.User("hello user"));
        context.Append(ChatMessage.Assistant("real answer"));
        run.Finish(new AgentResult { Status = AgentStatus.Completed, FinalMessage = "real answer" });
        session.Title = new SessionTitle { Name = SessionTitle.Normalize("Real 22-kind mapping"), Pending = false };

        using (var writer = new SessionStoreWriter(dir.Root, sid))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.CommitControlAsync(session, context, [
                new SessionLogRecord(string.Empty, "session-title",
                                     JsonSerializer.SerializeToElement(session.Title, SessionLogJsonContext.Default.SessionTitle))
            ], CancellationToken.None);
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(new AuditRecord { RunId = run.Id, Kind = "run.started" },
                                                                      PersistenceJsonContext.Default.AuditRecord)),
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(new SessionHistoryItem
                                     {
                                         Id = string.Empty, SessionId = sid, TurnId = turn.Id, RunId = run.Id,
                                         Kind = SessionHistoryKind.Final, Text = "real answer"
                                     }, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        var participant = new SqliteContractStorageParticipant();
        var legacySnap = await new LegacyJsonlReferenceParticipant().ObserveAsync(
            dir.Root, sid, work.Root, model, "sys", options);
        var sqliteSnap = await participant.ObserveAsync(dir.Root, sid, work.Root, model, "sys", options);
        DualBackendEquivalenceComparator.Compare(legacySnap, sqliteSnap).AssertAllMustBeEquivalentPassed();

        await using var ws = await participant.ImportAsync(dir.Root, sid, options);
        await using var conn = await ws.OpenAsync();

        var controlKinds = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT event_kind FROM session_control_event WHERE session_id = $sid ORDER BY event_kind;";
            cmd.Parameters.AddWithValue("$sid", sid);
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) controlKinds.Add(reader.GetString(0));
        }
        Assert.That(controlKinds, Is.EquivalentTo(new[] { "audit", "session-title" }));

        long Scalar(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.AddWithValue("$sid", sid);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        Assert.That(Scalar("SELECT COUNT(*) FROM session_turn WHERE session_id = $sid;"), Is.EqualTo(1));
        Assert.That(Scalar("SELECT COUNT(*) FROM session_run WHERE session_id = $sid;"), Is.EqualTo(1));
        Assert.That(Scalar("SELECT COUNT(*) FROM protocol_message WHERE session_id = $sid;"), Is.EqualTo(3));
        Assert.That(Scalar("SELECT COUNT(*) FROM timeline_entry WHERE session_id = $sid AND entry_kind = 'final';"), Is.EqualTo(1));
        Assert.That(Scalar("SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND payload_json LIKE '%sourceKind%';"), Is.EqualTo(0));
        Assert.That(sqliteSnap.Title.Name, Is.EqualTo("Real 22-kind mapping"));
    }

    [TestCase("chat-completions", false)]
    [TestCase("chat-completions", true)]
    [TestCase("responses", false)]
    [TestCase("responses", true)]
    public async Task DualProtocol_FourCombinations_PersistAndQueryModelRequestsInSqlite(
        string protocol, bool compacted)
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 2);

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO model_request (
                    session_id, request_id, run_id, request_kind, model_id, protocol, outcome,
                    started_utc, ended_utc, raw_input_tokens, raw_cached_input_tokens,
                    raw_output_tokens, raw_reasoning_tokens, usage_trust_level
                ) VALUES ($sid, $reqId, $rid, $kind, 'gpt-test', $proto, 'completed', $now, $now, 100, 20, 308, 309, 'inconsistent');
                """;
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$reqId", $"req-{protocol}-{(compacted ? "c" : "u")}");
            cmd.Parameters.AddWithValue("$rid", rid);
            cmd.Parameters.AddWithValue("$kind", compacted ? "compaction" : "primary");
            cmd.Parameters.AddWithValue("$proto", protocol);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        using var verify = conn.CreateCommand();
        verify.CommandText = """
            SELECT protocol, request_kind, raw_output_tokens, raw_reasoning_tokens, usage_trust_level
            FROM model_request
            WHERE session_id = $sid;
            """;
        verify.Parameters.AddWithValue("$sid", sid);
        using var reader = verify.ExecuteReader();
        Assert.That(reader.Read(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo(protocol));
        Assert.That(reader.GetString(1), Is.EqualTo(compacted ? "compaction" : "primary"));
        Assert.That(reader.GetInt64(2), Is.EqualTo(308));
        Assert.That(reader.GetInt64(3), Is.EqualTo(309));
        Assert.That(reader.GetString(4), Is.EqualTo("inconsistent"));
    }

    [Test]
    public async Task NegativeTest_TamperedOrDeletedProtocolMessage_IsDetectedOnStrictResume()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 3);

        var before = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid);
        Assert.That(before.EffectiveMessages, Has.Count.EqualTo(4));

        // 模拟篡改：删除中间一条协议消息，严格续聊必须拒绝而非静默返回截断消息列表。
        using (var pragmaOff = conn.CreateCommand())
        {
            pragmaOff.CommandText = "PRAGMA foreign_keys = OFF;";
            pragmaOff.ExecuteNonQuery();
        }
        using (var del = conn.CreateCommand())
        {
            del.CommandText = "DELETE FROM protocol_message WHERE session_id = $sid AND protocol_index = 2;";
            del.Parameters.AddWithValue("$sid", sid);
            del.ExecuteNonQuery();
        }
        using (var pragmaOn = conn.CreateCommand())
        {
            pragmaOn.CommandText = "PRAGMA foreign_keys = ON;";
            pragmaOn.ExecuteNonQuery();
        }

        var missingEx = Assert.Throws<SessionContentStoreException>(() =>
            SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid))!;
        Assert.That(missingEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
    }

    [Test]
    public async Task StrictResume_RejectsBlobTamper_BoundaryTamper_AndLedgerDrift()
    {
        await using (var wsBlob = await R2CTestWorkspace.CreateAsync())
        {
            await using var conn = await wsBlob.OpenAsync();
            var sid = R2CTestWorkspace.NewHex32();
            var tid = R2CTestWorkspace.NewHex32();
            var rid = R2CTestWorkspace.NewHex32();
            R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 3);

            var partCid = ScalarString(conn, """
                SELECT p.content_id FROM protocol_message_part p
                JOIN protocol_message m ON m.session_id = p.session_id AND m.message_id = p.message_id
                WHERE p.session_id = $sid AND m.protocol_index = 1 LIMIT 1;
                """, sid);
            R2CQueryWindowAndCursorTests.CorruptBlobOutOfBand(conn, partCid);

            var ex = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid))!;
            Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        }

        await using (var wsBound = await R2CTestWorkspace.CreateAsync())
        {
            await using var conn = await wsBound.OpenAsync();
            var sid = R2CTestWorkspace.NewHex32();
            R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(), 3);

            using (var upd = conn.CreateCommand())
            {
                upd.CommandText = "UPDATE session SET complete_protocol_boundary = 99 WHERE session_id = $sid;";
                upd.Parameters.AddWithValue("$sid", sid);
                upd.ExecuteNonQuery();
            }
            var boundEx = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid))!;
            Assert.That(boundEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));

            using (var upd = conn.CreateCommand())
            {
                upd.CommandText = "UPDATE session SET complete_protocol_boundary = 3, last_commit_position = 99 WHERE session_id = $sid;";
                upd.Parameters.AddWithValue("$sid", sid);
                upd.ExecuteNonQuery();
            }
            var ledgerEx = Assert.Throws<SessionContentStoreException>(() =>
                SessionContentQueryStore.ReadStrictResumeSnapshot(conn, tx: null, sid))!;
            Assert.That(ledgerEx.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        }
    }

    [Test]
    public async Task PlainSummaryText_IsNeverParsedAsJson_AndCorruptedJsonBlobIsDataCorruption()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, R2CTestWorkspace.NewHex32(), R2CTestWorkspace.NewHex32(), 2);
        var model = new SessionModelIdentity("gpt-test", "http://localhost", ChatApiKind.ChatCompletions);

        const string plainSummary = "普通摘要 {not-json} 中文🚀 \"quotes\"";
        using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE timeline_entry SET summary_text = $sum WHERE session_id = $sid AND display_entry_id = 'entry-1';";
            upd.Parameters.AddWithValue("$sum", plainSummary);
            upd.Parameters.AddWithValue("$sid", sid);
            upd.ExecuteNonQuery();
        }

        var clean = SqliteContractStorageParticipant.ReadObservation(
            conn, sid, "C:\\work", model, "sys", null);
        Assert.That(clean.Title.Name, Is.EqualTo("R2-C Session"));
        var win = SessionContentQueryStore.SelectTail(
            conn, tx: null, sid, SessionContentWindowScope.Main, maxItems: 3, maxBodyBytes: 4096);
        Assert.That(win.Items.Single(i => i.DisplayEntryId == "entry-1").Summary, Is.EqualTo(plainSummary));

        // 篡改持久化 JSON 事实（identity blob）为坏 JSON：必须分类为 DataCorruption，而非泄露原始 JsonReaderException。
        using (var ins = conn.CreateCommand())
        {
            ins.CommandText = """
                INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc)
                VALUES ($sid, 'meta-identity', 'protocol_opaque', 'meta:identity', '{broken-json', 12,
                        '0000000000000000000000000000000000000000000000000000000000000000', 1);
                """;
            ins.Parameters.AddWithValue("$sid", sid);
            ins.ExecuteNonQuery();
        }
        var corruptEx = Assert.Throws<StorageContractException>(() =>
            SqliteContractStorageParticipant.ReadObservation(conn, sid, "C:\\work", model, "sys", null))!;
        Assert.That(corruptEx.Category, Is.EqualTo(StorageErrorCategory.DataCorruption));
    }

    [Test]
    public async Task NegativeTest_TamperedTitleInSqlite_FailsDualBackendComparator()
    {
        await using var ws = await R2CTestWorkspace.CreateAsync();
        await using var conn = await ws.OpenAsync();
        var sid = R2CTestWorkspace.NewHex32();
        var tid = R2CTestWorkspace.NewHex32();
        var rid = R2CTestWorkspace.NewHex32();
        R2CTestWorkspace.SeedSessionWithTurnAndEntries(conn, sid, tid, rid, 2);

        var expectedModel = new TinyHarness.Core.Models.Session.SessionModelIdentity(
            "gpt-test", "http://localhost", TinyHarness.Core.Models.Configuration.ChatApiKind.ChatCompletions);
        var clean = SqliteContractStorageParticipant.ReadObservation(
            conn, sid, "C:\\work", expectedModel, "sys", null);
        Assert.That(clean.Title.Name, Is.EqualTo("R2-C Session"));
        DualBackendEquivalenceComparator.Compare(clean, clean).AssertAllMustBeEquivalentPassed();

        // 篡改 SQLite 中的标题（与 session_control_event 无关，直接改 session 表）。
        using (var upd = conn.CreateCommand())
        {
            upd.CommandText = "UPDATE session SET title = 'TAMPERED-TITLE' WHERE session_id = $sid;";
            upd.Parameters.AddWithValue("$sid", sid);
            upd.ExecuteNonQuery();
        }

        var tampered = SqliteContractStorageParticipant.ReadObservation(
            conn, sid, "C:\\work", expectedModel, "sys", null);

        Assert.That(tampered.Title.Name, Is.EqualTo("TAMPERED-TITLE"));
        var report = DualBackendEquivalenceComparator.Compare(clean, tampered);
        Assert.That(report.UnexpectedMismatches.Select(m => m.FieldPath), Is.EqualTo(new[] { "session.title.name" }));
        Assert.Throws<NUnit.Framework.AssertionException>(() => report.AssertAllMustBeEquivalentPassed());
    }

    [Test]
    public async Task RealImportedUnpairedTail_StrictResumeSqlReadsOnlyVerifiedBoundary()
    {
        var model = new SessionModelIdentity("gpt-test", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        using var dir = new TestTempDir();
        using var work = new TestTempDir();
        var sid = Guid.NewGuid().ToString("N");
        var options = new ContextOptions { ContextWindowTokens = 100_000, ReservedOutputTokens = 1_000 };
        var session = new ChatSession(sid, work.Root, model);
        var context = new ConversationContext(options);
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("start"));
        var turn = new SessionTurn("t1", "start");
        var run = new SessionRun("r1", sid, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        context.Append(ChatMessage.Assistant("calling", [new ChatToolCall("c1", "read_file", "{}"), new ChatToolCall("c2", "read_file", "{}")]));
        context.Append(ChatMessage.Tool("read_file", "c1", "ok"));

        using (var writer = new SessionStoreWriter(dir.Root, sid))
            await writer.CommitAsync(session, context, CancellationToken.None);

        var participant = new SqliteContractStorageParticipant();
        var legacy = await new LegacyJsonlReferenceParticipant().ObserveAsync(dir.Root, sid, work.Root, model, "sys", options);
        await using var ws = await participant.ImportAsync(dir.Root, sid, options);
        await using var conn = await ws.OpenAsync();

        var sqlResume = SessionContentQueryStore.ReadStrictResumeSnapshot(conn, null, sid);
        Assert.That(sqlResume.CompleteProtocolBoundary, Is.EqualTo(2));
        Assert.That(sqlResume.EffectiveMessages.Select(m => m.Role), Is.EqualTo(new[] { "System", "User" }));
        Assert.That(sqlResume.EffectiveMessages.Select(m => m.ProtocolIndex), Is.EqualTo(new[] { 0, 1 }));
        Assert.That(legacy.EffectiveCanonicalMessages.Count, Is.EqualTo(sqlResume.EffectiveMessages.Count));

        await using var incremental = new SessionContentIncrementalStore(ws.Database);
        var state = await incremental.ReadSessionSnapshotAsync(sid, CancellationToken.None);
        Assert.That(state.CompleteProtocolBoundary, Is.EqualTo(sqlResume.CompleteProtocolBoundary));
        Assert.That(state.ProtocolMessageCount, Is.EqualTo(4));
        Assert.That(state.CanStrictResume, Is.True);
    }

    private static string ScalarString(Microsoft.Data.Sqlite.SqliteConnection conn, string sql, string sid)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sid);
        return (string)cmd.ExecuteScalar()!;
    }
}
