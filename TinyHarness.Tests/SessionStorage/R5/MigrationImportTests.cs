using Microsoft.Data.Sqlite;
using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R2C;
using static TinyHarness.Tests.SessionStorage.R5.MarkerTests;

namespace TinyHarness.Tests.SessionStorage.R5;

[Platform("Win")]
public class MigrationImportTests
{
    internal static readonly SessionLogJsonContext Json = SessionLogJsonContext.Default;
    internal static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(123456789);

    internal static SessionLogBatch Batch(long seq, params (string Kind, JsonElement Payload)[] entries) => new()
    {
        Format = SessionLogFormat.FormatName, SessionId = Store, WrittenUtc = Now, Sequence = seq,
        BatchId = SessionStoreWriter.BatchId(Store, seq),
        Records = entries.Select((e, i) => new SessionLogRecord(SessionStoreWriter.RecordId(Store, seq, i),
            e.Kind, e.Payload)).ToArray()
    };

    internal static string Seed(string root, bool organization = true, string extra = "",
                                ChatApiKind protocol = ChatApiKind.ChatCompletions)
    {
        if (organization) PreflightTests.CreateDatabase(root, false, extra);
        else File.WriteAllText(Path.Combine(root, SessionStoreMigration.LeaseFileName), "");
        File.WriteAllText(Path.Combine(root, Store + ".lock"), "");
        var path = Path.Combine(root, Store + SessionStoreWriter.LogFileSuffix);
        var identity = new SessionLogIdentity(Store, root, new("test", "https://offline.invalid", protocol), Now);
        File.WriteAllText(path, Line(Batch(1, ("identity", JsonSerializer.SerializeToElement(identity, Json.SessionLogIdentity)))) +
            Line(Batch(2, ("turn", JsonSerializer.SerializeToElement(new SessionLogTurn("turn", "hello", Now), Json.SessionLogTurn)),
                ("run", JsonSerializer.SerializeToElement(new SessionLogRun("turn", new() { Id = "run", StartedUtc = Now }), Json.SessionLogRun)),
                Message("System", "system"), Message("User", "hello"))));
        return path;
    }

    internal static (string, JsonElement) Message(string role, string content) =>
        ("message", JsonSerializer.SerializeToElement(new SessionLogMessage(new() { Role = role, Content = content }),
                                                      Json.SessionLogMessage));

    internal static string Line(SessionLogBatch batch) => JsonSerializer.Serialize(batch, Json.SessionLogBatch) + "\n";

    internal static object? Sql(string root, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, SessionStoreDatabase.DatabaseFileName), Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [TestCase("external")]
    [TestCase("between")]
    [TestCase("before")]
    [TestCase("after")]
    public async Task Resume(string point)
    {
        using var dir = new TestTempDir();
        var root = dir.Root;
        Seed(root);
        var n = 0;
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(root, default, cut: p =>
        {
            if (point == p && ++n == (p is "before" or "after" ? 2 : 1)) throw new IOException(point);
        }));
        if (point != "external")
            Assert.That(Sql(root, "SELECT count(*) FROM commit_batch"), Is.EqualTo(point == "after" ? 3 : 1));
        await SessionContentMigrationImporter.ImportAsync(root, default);
        await SessionContentMigrationImporter.ImportAsync(root, default);
        var probe = await SessionContentMigrationProbe.InspectAsync(root, 0, default);
        Assert.That(probe.Authority.State, Is.EqualTo(MigrationState.S3));
        Assert.That(probe.Blocks, Is.Empty);
        Assert.That(Sql(root, "SELECT count(DISTINCT legacy_batch_id) FROM commit_batch"), Is.EqualTo(3));
        Assert.That(Sql(root, "SELECT count(*) FROM session_control_event WHERE event_kind='audit' AND instr(payload_json,'session.initial-model')>0"),
                    Is.EqualTo(1));
    }

    [Test]
    public async Task PreservedS1()
    {
        using var dir = new TestTempDir();
        using var backup = new TestTempDir();
        Seed(dir.Root, false);
        await SessionLegacyPreservation.CreateAsync(dir.Root, backup.Root, default);
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default, backup.Root);
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM session"), Is.EqualTo(1));
    }

    [TestCase("pending")]
    [TestCase("deleted")]
    public async Task Tombstone(string state)
    {
        using var dir = new TestTempDir();
        Seed(dir.Root, true, $"INSERT INTO session_tombstone VALUES ('{Store}','{state}',1,1);");
        if (state == "pending")
        {
            await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
            Assert.That(File.Exists(Path.Combine(dir.Root, SessionContentMigrationMarkers.ContentFile)), Is.False);
            return;
        }
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM session"), Is.EqualTo(0));
    }

    [Test]
    public async Task CrossSessionDrift()
    {
        using var dir = new TestTempDir();
        Seed(dir.Root);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: p =>
        {
            if (p == "before") File.WriteAllText(Path.Combine(dir.Root, Org + SessionStoreWriter.LogFileSuffix), "changed");
        }));
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM session"), Is.EqualTo(0));
    }

    [Test]
    public async Task ExternalCutPointDriftIsRejectedOnResume()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: p =>
        {
            if (p == "external") throw new IOException("external");
        }));
        // 外标已写但 DB 尚未建标时篡改源 JSONL，续作必须立即拒绝，不得以篡改后的源重建基准。
        File.AppendAllText(path, Line(Batch(3,
            ("session-title", JsonSerializer.SerializeToElement(new SessionTitle { Name = "tampered" }, Json.SessionTitle)))));
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
        Assert.That(Sql(dir.Root, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='commit_batch'"), Is.EqualTo(0));
    }

    [Test]
    public async Task LateHistoryDoesNotLeakBeforeItsBatchAndResumesCleanly()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var readCall = LegacyConversionTests.Read("inv-late-1") with { State = "ConfirmedResult" };
        var lateHistory = new SessionHistoryItem
        {
            Id = SessionStoreWriter.RecordId(Store, 4, 0), Sequence = 4, SessionId = Store, TurnId = "turn", RunId = "run",
            Kind = SessionHistoryKind.Tool, CallId = "call", InvocationId = "inv-late-1",
            ToolName = "read_file", Capability = "filesystem.read", Summary = "read",
            State = "ConfirmedResult", Succeeded = true, Text = "late body"
        };
        File.AppendAllText(path, Line(Batch(3, LegacyConversionTests.Run(readCall))));
        File.AppendAllText(path, Line(Batch(4,
            ("history", JsonSerializer.SerializeToElement(lateHistory, SessionHistoryJsonContext.Default.SessionHistoryItem)))));

        var seq = 0;
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: p =>
        {
            if (p == "after" && ++seq == 3) throw new IOException("stop-before-late-history");
        }));
        // 晚到 history 尚未到达前，工具不得提前结算为 ConfirmedResult。
        Assert.That(Sql(dir.Root, "SELECT outcome FROM tool_call WHERE invocation_id='inv-late-1'"), Is.EqualTo("Pending"));
        Assert.That(Sql(dir.Root, "SELECT business_succeeded FROM tool_call WHERE invocation_id='inv-late-1'"), Is.EqualTo(DBNull.Value));

        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(Sql(dir.Root, "SELECT outcome FROM tool_call WHERE invocation_id='inv-late-1'"), Is.EqualTo("ConfirmedResult"));
        Assert.That(Sql(dir.Root, "SELECT business_succeeded FROM tool_call WHERE invocation_id='inv-late-1'"), Is.EqualTo(1));
    }

    [Test]
    public async Task AttachmentWriteInterruptRecoversAndExistingConflictIsProtected()
    {
        using var dir = new TestTempDir();
        var path = Seed(dir.Root);
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(png));
        var attId = Guid.NewGuid();
        var image = new UserImageAttachment(attId, 1, "image/png", png.Length, sha, 1, 1);
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]);
        var turnText = input.ValidateAndGetText();
        var record = new SessionImageInputFact(SessionImageInputFact.SchemaName, "turn2", null, 0, input).ToRecord();
        var turn2 = new SessionLogTurn("turn2", turnText, Now.AddSeconds(5)) { ImageInputId = input.Id };
        var turnMsg = ("message", JsonSerializer.SerializeToElement(
            new SessionLogMessage(new() { Role = "User", Content = turnText, ImageInputId = input.Id }), Json.SessionLogMessage));
        Directory.CreateDirectory(Path.Combine(dir.Root, Store + ".images"));
        File.WriteAllBytes(Path.Combine(dir.Root, Store + ".images", attId.ToString("N") + ".original"), png);
        File.AppendAllText(path, Line(Batch(3, (record.Kind, record.Payload),
            ("turn", JsonSerializer.SerializeToElement(turn2, Json.SessionLogTurn)), turnMsg)));

        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: p =>
        {
            if (p == "attachment-write") throw new IOException("interrupted-copy");
        }));
        var targetPath = Path.Combine(dir.Root, SessionContentAttachmentStore.GetCanonicalRelativePath(Store, attId.ToString("N")));
        Assert.That(File.Exists(targetPath), Is.False);
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(targetPath)!, "*.tmp-*"), Is.Empty);

        // 写入中断后正常续作成功。
        await SessionContentMigrationImporter.ImportAsync(dir.Root, default);
        Assert.That(File.ReadAllBytes(targetPath), Is.EqualTo(png));

        // 既有目标文件被篡改产生冲突时，保护现场不被静默覆盖并明确报错。
        var corrupt = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9, 9, 9 };
        File.WriteAllBytes(targetPath, corrupt);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
        Assert.That(File.ReadAllBytes(targetPath), Is.EqualTo(corrupt));
    }

    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task JunctionOnContentV2BlocksEvidenceWriteAndReadWithoutTouchingOutside()
    {
        using var dir = new TestTempDir();
        using var outside = new TestTempDir();
        Seed(dir.Root);
        var contentV2 = Path.Combine(dir.Root, "content-v2");
        if (!SandboxRuntimeTempSlotTestSupport.TryCreateJunction(contentV2, outside.Root))
            Assert.Ignore("Junction creation requires host privileges outside restricted sandbox.");

        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
        Assert.That(Directory.GetFileSystemEntries(outside.Root), Is.Empty);

        // 清理联接点后执行至 external 切点，再将 content-v2 替换为指向外部哨兵目录的联接点，验证续作读取也拒绝。
        Directory.Delete(contentV2, false);
        await Assert.ThrowsAsync<IOException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default, cut: p =>
        {
            if (p == "external") throw new IOException("external");
        }));
        Directory.Delete(contentV2, true);
        var sentinel = Path.Combine(outside.Root, ".import-source.v1");
        File.WriteAllText(sentinel, "sentinel");
        Assert.That(SandboxRuntimeTempSlotTestSupport.TryCreateJunction(contentV2, outside.Root), Is.True);

        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentMigrationImporter.ImportAsync(dir.Root, default));
        Assert.That(File.ReadAllText(sentinel), Is.EqualTo("sentinel"));
    }
}
