using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2A;

/// <summary>
///     <para>
///         验证真实 SQLite <c>content_blob</c> 正文共享与隔离：确定性带长度前缀严格 UTF-8 主键点查、
///         同源同 owner 同字节共享、无歧义工具归属防碰撞、读取重算身份防篡改 <c>source_scope</c>/<c>source_owner_id</c>、
///         NULL/空/空白/换行/Unicode 保真及协议与 UI 出口隔离。
///     </para>
///     <para>
///         Verifies real SQLite <c>content_blob</c> sharing and isolation: deterministic length-prefixed strict UTF-8
///         PK lookup, same-source/owner sharing, collision-free tool owner keys, deterministic-identity verification on
///         reads to block scope/owner tampering, verbatim NULL/empty/whitespace/newline/Unicode fidelity, and outlet isolation.
///     </para>
/// </summary>
public sealed class R2AContentBlobTests
{
    private const string SessionA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SessionB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private static string CreateIsolatedRoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"th-r2a-blob-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive : true);
    }

    private static void InsertSession(SqliteConnection conn, string sessionId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session (
                session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
            ) VALUES ($sid, 'C:\ws', 'model-a', 1000, 1000, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    private static long CountBlobs(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM content_blob;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Test]
    public async Task DeterministicPkLookup_SharesWithinSameOwner_AndPreventsToolOwnerDelimiterCollision()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            const string identical = "{\"path\":\"src/Program.cs\"}\r\n";
            SessionContentBlobRef ref1, ref2, otherInv, otherSession, auditRef, opaqueRef;

            await using (var conn = await db.OpenExistingV3Async(CancellationToken.None))
            {
                InsertSession(conn, SessionA);
                InsertSession(conn, SessionB);

                using var tx = SessionContentDatabase.BeginImmediateTransaction(conn);
                var owner1 = SessionContentBlobStore.FormatToolInvocationOwner("r1", "inv-1");
                var owner2 = SessionContentBlobStore.FormatToolInvocationOwner("r1", "inv-2");

                ref1 = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolArguments, owner1, identical, 1000)!.Value;
                ref2 = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolArguments, owner1, identical, 1001)!.Value;
                Assert.That(ref2, Is.EqualTo(ref1));
                Assert.That(ref1.ContentId.Length, Is.InRange(1, 128));

                otherInv = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolArguments, owner2, identical, 1002)!.Value;
                otherSession = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionB, SessionContentSourceScope.ToolArguments, owner1, identical, 1003)!.Value;
                auditRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.AuditSummary, owner1, identical, 1004)!.Value;
                opaqueRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ProtocolOpaque, "run:r1:msg:m1:part:0", "opaque-secret", 1005)!.Value;

                Assert.That(otherInv, Is.Not.EqualTo(ref1));
                Assert.That(otherSession, Is.Not.EqualTo(ref1));
                Assert.That(auditRef, Is.Not.EqualTo(ref1));

                // 同文异身份防拼接碰撞：runId="r1:inv:a", inv="b" vs runId="r1", inv="a:inv:b"。
                var (collA, _) = SessionContentBlobStore.PutToolResults(
                    conn, tx, SessionA, "r1:inv:a", "b", identical, identical, 1006);
                var (collB, _) = SessionContentBlobStore.PutToolResults(
                    conn, tx, SessionA, "r1", "a:inv:b", identical, identical, 1007);
                Assert.That(collA, Is.Not.EqualTo(collB));
                Assert.That(CountBlobs(conn), Is.EqualTo(7L));

                tx.Commit();
            }

            await using (var reopened = await new SessionContentDatabase(root).OpenExistingV3Async(CancellationToken.None))
            {
                var read1 = SessionContentBlobStore.Read(reopened, null, SessionA, ref1)!;
                Assert.That(read1.BodyText, Is.EqualTo(identical));

                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBlobStore.Read(reopened, null, SessionB, ref1));
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBlobStore.ReadForProtocolRecovery(reopened, null, SessionA, auditRef));
                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBlobStore.ReadForUiDisplay(reopened, null, SessionA, opaqueRef));
                Assert.That(SessionContentBlobStore.ReadForProtocolRecovery(reopened, null, SessionA, opaqueRef),
                            Is.EqualTo("opaque-secret"));
            }
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task PreservesNullEmptyWhitespaceNewlinesUnicode_RejectsLoneSurrogates_AndSharesToolDualResultsExplicitly()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            const string unicodeSample = "中文🎉e\u0301\r\nline2\n";
            SessionContentBlobRef emptyRef, wsRef, crlfRef, lfRef, unicodeRef;
            SessionContentBlobRef? sharedProto, sharedUi, diffProto, diffUi;

            await using (var conn = await db.OpenExistingV3Async(CancellationToken.None))
            {
                InsertSession(conn, SessionA);
                using var tx = SessionContentDatabase.BeginImmediateTransaction(conn);

                var nullRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolStderr, "run:r1:inv:i1", null, 1000);
                Assert.That(nullRef, Is.Null);

                emptyRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolStderr, "run:r1:inv:i1", string.Empty, 1000)!.Value;
                wsRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolStderr, "run:r1:inv:i1", "   ", 1000)!.Value;
                crlfRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolStdout, "run:r1:inv:i1", "a\r\nb\r\n", 1000)!.Value;
                lfRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ToolStdout, "run:r1:inv:i1", "a\nb\n", 1000)!.Value;
                unicodeRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.AssistantText, "run:r1:msg:m1:part:0", unicodeSample, 1000)!.Value;

                Assert.That(emptyRef, Is.Not.EqualTo(wsRef));
                Assert.That(crlfRef, Is.Not.EqualTo(lfRef));

                (sharedProto, sharedUi) = SessionContentBlobStore.PutToolResults(
                    conn, tx, SessionA, "r1", "inv-same", "ok\r\n", "ok\r\n", 1000);
                Assert.That(sharedProto, Is.EqualTo(sharedUi));

                (diffProto, diffUi) = SessionContentBlobStore.PutToolResults(
                    conn, tx, SessionA, "r1", "inv-diff", "protocol-msg", "ui-msg", 1000);
                Assert.That(diffProto, Is.Not.EqualTo(diffUi));

                var (nsProto, nsUi) = SessionContentBlobStore.PutToolResults(
                    conn, tx, SessionA, "r1", "inv-not-started", "Not started.", null, 1000);
                Assert.That(nsProto, Is.Not.Null);
                Assert.That(nsUi, Is.Null);

                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBlobStore.PutOrShare(
                        conn, tx, SessionA, SessionContentSourceScope.UserInput, "turn:bad", "\uD800", 1000));

                tx.Commit();
            }

            await using (var reopened = await new SessionContentDatabase(root).OpenExistingV3Async(CancellationToken.None))
            {
                var emptyRec = SessionContentBlobStore.Read(reopened, null, SessionA, emptyRef)!;
                Assert.That(emptyRec.BodyText, Is.EqualTo(string.Empty));
                Assert.That(emptyRec.ByteLength, Is.Zero);

                Assert.That(SessionContentBlobStore.Read(reopened, null, SessionA, wsRef)!.BodyText, Is.EqualTo("   "));
                Assert.That(SessionContentBlobStore.Read(reopened, null, SessionA, crlfRef)!.BodyText, Is.EqualTo("a\r\nb\r\n"));
                Assert.That(SessionContentBlobStore.Read(reopened, null, SessionA, lfRef)!.BodyText, Is.EqualTo("a\nb\n"));
                Assert.That(SessionContentBlobStore.Read(reopened, null, SessionA, unicodeRef)!.BodyText, Is.EqualTo(unicodeSample));

                Assert.Throws<SessionStoreDatabaseException>(() =>
                    SessionContentBlobStore.ReadForProtocolRecovery(reopened, null, SessionA, diffUi!.Value));
                Assert.That(SessionContentBlobStore.ReadForProtocolRecovery(reopened, null, SessionA, diffProto!.Value),
                            Is.EqualTo("protocol-msg"));
            }
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }

    [Test]
    public async Task ReadAndWrite_RejectTamperedScopeOrOwner_PreventingOpaqueLeakToUi()
    {
        var root = CreateIsolatedRoot();
        try
        {
            var db = new SessionContentDatabase(root);
            await db.CreateNewAsync(CancellationToken.None);

            await using var conn = await db.OpenExistingV3Async(CancellationToken.None);
            InsertSession(conn, SessionA);

            SessionContentBlobRef opaqueRef;
            using (var tx = SessionContentDatabase.BeginImmediateTransaction(conn))
            {
                opaqueRef = SessionContentBlobStore.PutOrShare(
                    conn, tx, SessionA, SessionContentSourceScope.ProtocolOpaque, "msg:m1:part:0", "protected-reasoning", 1000)!.Value;
                tx.Commit();
            }

            // 绕过只追加触发器将 protocol_opaque 行的 source_scope 篡改为 assistant_text，
            // 试图通过 ReadForUiDisplay 暴露 opaque；读取时重算确定性 content_id 必须拒绝。
            using (var tamper = conn.CreateCommand())
            {
                tamper.CommandText = $"""
                    DROP TRIGGER trg_content_blob_no_update;
                    UPDATE content_blob
                    SET source_scope = 'assistant_text'
                    WHERE session_id = '{SessionA}' AND content_id = '{opaqueRef.ContentId}';
                    """;
                tamper.ExecuteNonQuery();
            }

            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBlobStore.ReadForUiDisplay(conn, null, SessionA, opaqueRef));
            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBlobStore.Read(conn, null, SessionA, opaqueRef));

            // 恢复 scope 但篡改 source_owner_id -> 读取同样必须拒绝。
            using (var tamperOwner = conn.CreateCommand())
            {
                tamperOwner.CommandText = $"""
                    UPDATE content_blob
                    SET source_scope = 'protocol_opaque', source_owner_id = 'msg:other:part:0'
                    WHERE session_id = '{SessionA}' AND content_id = '{opaqueRef.ContentId}';
                    """;
                tamperOwner.ExecuteNonQuery();
            }

            Assert.Throws<SessionStoreDatabaseException>(() =>
                SessionContentBlobStore.Read(conn, null, SessionA, opaqueRef));
        }
        finally
        {
            DeleteDirectoryIfExists(root);
        }
    }
}
