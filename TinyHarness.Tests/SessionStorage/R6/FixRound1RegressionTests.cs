using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R5;

namespace TinyHarness.Tests.SessionStorage.R6;

/// <summary>
///     <para>验证 R6-A Fix Round 1：生产单会话删除锁范围、跳过 session-index.db 与身份/代次门控、组织墓碑竞态防御及快照收敛。</para>
///     <para>Verifies R6-A Fix Round 1: narrow production delete locks, disabled session-index.db, identity/epoch gates, organization tombstone race guards, and snapshot narrowing.</para>
/// </summary>
[Platform("Win")]
public sealed class FixRound1RegressionTests
{
    [TestCase("before-pending", null)]
    [TestCase("after-pending", "pending")]
    [TestCase("before-attachments", "pending")]
    [TestCase("before-final-commit", "pending")]
    public async Task DeleteProduction_StopsOnDrift(string point, string? expected)
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var id = await CreateSessionAsync(runtime.Database, dir.Root, "drift");
        var images = Directory.CreateDirectory(Path.Combine(dir.Root, "content-v2", "images", id));
        var marker = Path.Combine(images.FullName, Guid.NewGuid().ToString("N") + ".original");
        await File.WriteAllTextAsync(marker, "keep");
        var drift = await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentDeletion.DeleteProductionAsync(
            runtime.Database, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None, stage =>
            {
                if (stage == point) File.WriteAllText(Path.Combine(dir.Root, "sidebar-preferences.json"), "{}");
            }));
        Assert.That(drift!.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
        await using var db = await runtime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", id);
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(expected));
        cmd.CommandText = "SELECT COUNT(*) FROM session WHERE session_id = $sid;";
        Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(1L));
        Assert.That(File.Exists(marker), Is.EqualTo(point != "before-final-commit"));
    }

    [Test]
    public async Task DeleteProduction_PinFailureReleasesBothLocksImmediately()
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var id = await CreateSessionAsync(runtime.Database, dir.Root, "pin");
        await Assert.ThrowsAsync<IOException>(() => SessionContentDeletion.DeleteProductionAsync(
            runtime.Database, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None, stage =>
            {
                if (stage == "before-db-pin") throw new IOException("pin failed");
            }));
        await SessionContentDeletion.DeleteProductionAsync(
            runtime.Database, id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);
    }

    [Test]
    public async Task DeleteProduction_SucceedsWhileAnotherSessionLockIsHeldCrossProcess()
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var sessionA = await CreateSessionAsync(runtime.Database, dir.Root, "session A");
        var sessionB = await CreateSessionAsync(runtime.Database, dir.Root, "session B");
        var lockAPath = Path.Combine(dir.Root, sessionA + ".lock");

        // 启动独立子进程独占持有会话 A 的锁文件，模拟跨进程活跃会话 A。
        using var holder = StartLockHolderProcess(lockAPath);
        try
        {
            await WaitForLockReadyAsync(holder);
            await SessionContentDeletion.DeleteProductionAsync(
                runtime.Database, sessionB, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);

            await using var conn = await runtime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sessionB);
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo("deleted"));

            cmd.CommandText = "SELECT COUNT(*) FROM session WHERE session_id = $sid;";
            cmd.Parameters["$sid"].Value = sessionA;
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(1L));
        }
        finally
        {
            if (!holder.HasExited)
            {
                await holder.StandardInput.WriteLineAsync("release");
                await holder.StandardInput.FlushAsync();
                holder.WaitForExit(5000);
                if (!holder.HasExited) holder.Kill(entireProcessTree : true);
            }
        }
    }

    [Test]
    public async Task DeleteProduction_SkipsSessionIndexAndEnforcesIdentityAndEpoch()
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var sessionId = await CreateSessionAsync(runtime.Database, dir.Root, "target");

        // 放置损坏的 session-index.db 占位：生产删除严禁打开或修改它。
        var indexPath = Path.Combine(dir.Root, SessionStorePaths.LegacyIndexDatabaseFileName);
        var sentinel = "not-a-sqlite-index-file"u8.ToArray();
        await File.WriteAllBytesAsync(indexPath, sentinel);
        var hashBefore = Convert.ToHexStringLower(SHA256.HashData(sentinel));

        var wrongIdentity = SessionContentDatabase.ForProductionCompleted(
            dir.Root, "0123456789abcdef0123456789abcdef", runtime.StoreEpoch);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentDeletion.DeleteProductionAsync(
            wrongIdentity, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None));

        var wrongEpoch = SessionContentDatabase.ForProductionCompleted(
            dir.Root, runtime.StoreIdentity, runtime.StoreEpoch + 99);
        await Assert.ThrowsAsync<SessionContentStoreException>(() => SessionContentDeletion.DeleteProductionAsync(
            wrongEpoch, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None));

        // 被拒写入后目标会话仍完好且无墓碑。
        await using (var verify = await runtime.Database.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        {
            using var cmd = verify.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM session_tombstone WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(0L));
        }

        // 合法身份/代次删除成功且 session-index.db 字节完全不变。
        await SessionContentDeletion.DeleteProductionAsync(
            runtime.Database, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), CancellationToken.None);
        var hashAfter = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(indexPath)));
        Assert.That(hashAfter, Is.EqualTo(hashBefore));
    }

    [Test]
    public async Task OrganizationMutations_RejectTombstoneRaceAndFilterManualOrder()
    {
        using var dir = new TestTempDir();
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(dir.Root, CancellationToken.None);
        var sessionId = await CreateSessionAsync(runtime.Database, dir.Root, "race-target");
        var liveId = await CreateSessionAsync(runtime.Database, dir.Root, "live");
        var project = await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(
            runtime.Database, dir.Root, null, CancellationToken.None);

        // 模拟预检通过后、进入写事务前并发写入 pending 墓碑。
        var injected = false;
        void InjectTombstoneOnce()
        {
            if (injected) return;
            injected = true;
            using var conn = new SqliteConnection(
                SessionSqlite.ConnectionString(runtime.Database.DatabasePath, SqliteOpenMode.ReadWrite, 5));
            conn.Open();
            using var tx = conn.BeginTransaction();
            SessionContentAttachmentStore.MarkSessionTombstonePendingInTransaction(
                conn, tx, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            tx.Commit();
        }

        SessionStoreRuntimeOrganization.BeforeWriteTransactionHook.Value = InjectTombstoneOnce;
        try
        {
            var pinEx = await Assert.ThrowsAsync<SessionContentStoreException>(() =>
                SessionStoreRuntimeOrganization.SetSessionPinnedAsync(
                    runtime.Database, sessionId, true, CancellationToken.None));
            Assert.That(pinEx!.Category, Is.EqualTo(SessionContentErrorCategory.StaleOrInvalidCursor));
        }
        finally
        {
            SessionStoreRuntimeOrganization.BeforeWriteTransactionHook.Value = null;
        }

        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionStoreRuntimeOrganization.SetSessionArchivedAsync(
                runtime.Database, sessionId, true, CancellationToken.None));
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionStoreRuntimeOrganization.TryInitializeProjectPlacementAsync(
                runtime.Database, sessionId, project.Id, CancellationToken.None));
        await Assert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionStoreRuntimeOrganization.SetPlacementAsync(
                runtime.Database, sessionId, project.Id, CancellationToken.None));

        // 手动排序写入必须过滤掉墓碑会话，只保留活跃会话。
        var org = await SessionStoreRuntimeOrganization.MutateOrganizationStateAsync(
            runtime.Database,
            state => state with { ManualSessionOrder = [sessionId, liveId] },
            CancellationToken.None);
        Assert.That(org.ManualSessionOrder, Is.EqualTo(new[] { liveId }));
    }

    [Test]
    public async Task LegacySnapshot_DoesNotIgnoreDisappearingImagesDirectory()
    {
        using var dir = new TestTempDir();
        var imagesDir = Path.Combine(dir.Root, "abc.images");
        Directory.CreateDirectory(imagesDir);
        var removed = false;
        Action<string> beforeOpen = path =>
        {
            if (!removed && string.Equals(path, imagesDir, StringComparison.OrdinalIgnoreCase))
            {
                removed = true;
                Directory.Delete(imagesDir, recursive : true);
            }
        };

        await Assert.ThrowsAsync<IOException>(() =>
            SessionLegacyRootSnapshot.CaptureAsync(dir.Root, CancellationToken.None, beforeOpen));
    }

    private static async Task<string> CreateSessionAsync(
        SessionContentDatabase database, string workspaceRoot, string prompt)
    {
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("ok"));
        await using var store = new SessionContentIncrementalStore(database);
        using var host = new ChatSessionHost(
            workspaceRoot,
            new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 4, DefaultToolTimeoutSeconds = 30 },
            model,
            new ToolRegistry([]),
            "sys",
            sessionWriterFactory : id => SessionContentIsolatedRuntime.CreateLockedWriter(store, id));
        var run = await host.SubmitTurnAsync(prompt, CancellationToken.None);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        return host.Session.Id;
    }

    private static Process StartLockHolderProcess(string lockPath)
    {
        var escaped = lockPath.Replace("'", "''", StringComparison.Ordinal);
        var script =
            $"$fs = [System.IO.File]::Open('{escaped}', [System.IO.FileMode]::OpenOrCreate, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None); " +
            "[Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); " +
            "$null = [Console]::In.ReadLine(); $fs.Dispose()";
        var startInfo = new ProcessStartInfo("powershell.exe")
        {
            Arguments              = $"-NoProfile -NonInteractive -Command \"{script}\"",
            RedirectStandardInput  = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true
        };
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start lock holder process.");
    }

    private static async Task WaitForLockReadyAsync(Process holder)
    {
        var line = await holder.StandardOutput.ReadLineAsync();
        if (!string.Equals(line, "LOCKED", StringComparison.Ordinal))
            Assert.Fail($"Lock holder failed (got '{line}'): {await holder.StandardError.ReadToEndAsync()}");
    }
}
