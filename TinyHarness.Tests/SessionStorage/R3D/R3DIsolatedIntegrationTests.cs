using TinyHarness.Cli.Services;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3D;

[TestFixture]
public sealed class R3DIsolatedIntegrationTests
{
    private static readonly SessionModelIdentity ModelId =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D test assistant.";

    private static AgentOptions CreateOptions() => new()
    {
        Model                     = ModelId.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000 }
    };

    [Test]
    public async Task Cli_IsolatedV3_MultiTurn_Reopen_StrictResume_And_ListDetailWithoutFullRecovery()
    {
        using var ws       = new R2BTestWorkspace("r3d-cli-lifecycle");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model1 = new FakeChatClient();
        model1.Enqueue(FakeChatClient.Text("CLI reply 1."));
        model1.Enqueue(FakeChatClient.Text("CLI reply 2."));

        string sessionId;
        using (var host = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                   approvalMode : SessionApprovalMode.HumanApproval, cancellationToken : CancellationToken.None))
        {
            sessionId = host.Session.Id;
            var run1 = await host.SubmitTurnAsync("First turn", CancellationToken.None);
            Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Completed), run1.Result?.Error);

            await host.ChangeApprovalModeAsync(SessionApprovalMode.AIAutoReview, CancellationToken.None);
            var run2 = await host.SubmitTurnAsync("Second turn", CancellationToken.None);
            Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed), run2.Result?.Error);
        }

        // 首屏列表与轻量详情读取仅访问 session 索引，不触发完整协议恢复。
        var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 20, CancellationToken.None);
        Assert.That(list.Count, Is.EqualTo(1));
        Assert.That(list[0].SessionId, Is.EqualTo(sessionId));

        var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(db, sessionId, CancellationToken.None);
        Assert.That(detail, Is.Not.Null);
        Assert.That(detail!.CompleteProtocolBoundary, Is.GreaterThanOrEqualTo(4));

        // 退出重开：严格恢复并继续第三轮。
        var model2 = new FakeChatClient();
        model2.Enqueue(FakeChatClient.Text("CLI reply 3."));
        using (var resumed = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                   sessionId : sessionId, cancellationToken : CancellationToken.None))
        {
            Assert.That(resumed.Session.Turns.Count, Is.EqualTo(2));
            var run3 = await resumed.SubmitTurnAsync("Third turn", CancellationToken.None);
            Assert.That(run3.Result?.Status, Is.EqualTo(AgentStatus.Completed), run3.Result?.Error);
            Assert.That(run3.Result?.FinalMessage, Is.EqualTo("CLI reply 3."));
        }

        // 退出重开并释放后，应可再次获取同 Session 独占执行锁。
        using (var relock = SessionContentIsolatedRuntime.AcquireSessionLock(storeDir, sessionId))
        {
            Assert.That(relock.CanRead, Is.True);
        }
    }

    [Test]
    public async Task Cli_SameSession_ExecutionLock_IsMutuallyExclusive_And_ReleasesOnDispose()
    {
        using var ws       = new R2BTestWorkspace("r3d-cli-same-session-lock");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("Lock owner reply."));

        string sessionId;
        using (var host1 = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model, new ToolRegistry([]), SystemPrompt,
                   cancellationToken : CancellationToken.None))
        {
            sessionId = host1.Session.Id;
            var run = await host1.SubmitTurnAsync("Hold lock", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));

            var ex = await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                IsolatedV3CliRunner.OpenHostAsync(
                    store, workDir, ModelId, CreateOptions(), new FakeChatClient(), new ToolRegistry([]),
                    SystemPrompt, sessionId : sessionId, cancellationToken : CancellationToken.None));
            Assert.That(ex.Message, Does.Contain("already open"));
        }

        // 释放锁后可正常严格恢复。
        var resumeModel = new FakeChatClient();
        resumeModel.Enqueue(FakeChatClient.Text("After unlock."));
        using var host2 = await IsolatedV3CliRunner.OpenHostAsync(
            store, workDir, ModelId, CreateOptions(), resumeModel, new ToolRegistry([]), SystemPrompt,
            sessionId : sessionId, cancellationToken : CancellationToken.None);
        var resumedRun = await host2.SubmitTurnAsync("After unlock", CancellationToken.None);
        Assert.That(resumedRun.Result?.Status, Is.EqualTo(AgentStatus.Completed));
    }

    [Test]
    public async Task Cli_CrossSession_RunConcurrently_OnSameIsolatedDb()
    {
        using var ws       = new R2BTestWorkspace("r3d-cli-cross-session");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var modelA = new FakeChatClient();
        var modelB = new FakeChatClient();
        modelA.Enqueue(FakeChatClient.Text("Session A done."));
        modelB.Enqueue(FakeChatClient.Text("Session B done."));

        using var hostA = await IsolatedV3CliRunner.OpenHostAsync(
            store, workDir, ModelId, CreateOptions(), modelA, new ToolRegistry([]), SystemPrompt,
            cancellationToken : CancellationToken.None);
        using var hostB = await IsolatedV3CliRunner.OpenHostAsync(
            store, workDir, ModelId, CreateOptions(), modelB, new ToolRegistry([]), SystemPrompt,
            cancellationToken : CancellationToken.None);

        Assert.That(hostA.Session.Id, Is.Not.EqualTo(hostB.Session.Id));

        var taskA = hostA.SubmitTurnAsync("Task A", CancellationToken.None);
        var taskB = hostB.SubmitTurnAsync("Task B", CancellationToken.None);
        await Task.WhenAll(taskA, taskB);

        Assert.That(taskA.Result.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(taskB.Result.Result?.Status, Is.EqualTo(AgentStatus.Completed));

        var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 10, CancellationToken.None);
        Assert.That(list.Select(e => e.SessionId), Is.EquivalentTo(new[] { hostA.Session.Id, hostB.Session.Id }));
    }

    [Test]
    public async Task FirstScreen_ListAndDetail_SucceedEvenWhenProtocolBodyIsCorrupted()
    {
        using var ws       = new R2BTestWorkspace("r3d-first-screen-no-full-recovery");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("Reply before corruption."));
        string sessionId;
        using (var host = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model, new ToolRegistry([]), SystemPrompt,
                   cancellationToken : CancellationToken.None))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("Hello", CancellationToken.None);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        }

        // 将一条 Assistant protocol_message_part 的 content_id 指向同会话 user_input blob，不改动不可变 content_blob。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE protocol_message_part
                SET content_id = (
                    SELECT content_id FROM content_blob
                    WHERE session_id = $sid AND source_scope = 'user_input'
                    LIMIT 1
                )
                WHERE session_id = $sid
                  AND message_id = (
                      SELECT message_id FROM protocol_message
                      WHERE session_id = $sid AND role = 'Assistant'
                      LIMIT 1
                  )
                  AND part_index = 0;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            Assert.That(await cmd.ExecuteNonQueryAsync(CancellationToken.None), Is.EqualTo(1));
        }

        var ex = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionContentIsolatedRuntime.ReadPersistedSessionAsync(db, sessionId, CancellationToken.None));
        Assert.That(ex.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
        Assert.That(ex.Message, Does.Contain("forbidden source_scope"));

        // 首屏列表与轻量详情不依赖完整协议恢复，仍正常返回。
        var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 10, CancellationToken.None);
        Assert.That(list.Count, Is.EqualTo(1));
        Assert.That(list[0].SessionId, Is.EqualTo(sessionId));

        var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(db, sessionId, CancellationToken.None);
        Assert.That(detail, Is.Not.Null);
        Assert.That(detail!.SessionId, Is.EqualTo(sessionId));
    }
}
