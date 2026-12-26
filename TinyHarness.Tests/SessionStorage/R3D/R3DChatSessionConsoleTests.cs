using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3D;

[TestFixture]
public sealed class R3DChatSessionConsoleTests
{
    private static readonly SessionModelIdentity ModelId =
        new("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
    private const string SystemPrompt = "You are a concise R3-D console test assistant.";

    private static AgentOptions CreateOptions() => new()
    {
        Model                     = ModelId.ModelId,
        MaxAgentSteps             = 8,
        DefaultToolTimeoutSeconds = 30,
        Context                   = new ContextOptions { ContextWindowTokens = 64_000 }
    };

    [Test]
    public async Task ChatSessionConsole_IsolatedV3_InteractiveMultiTurn_Reopen_And_StrictResume()
    {
        using var ws       = new R2BTestWorkspace("r3d-console-v3");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        // 第一段交互：两轮对话后 EOF 退出。
        var model1 = new FakeChatClient();
        model1.Enqueue(FakeChatClient.Text("Console reply 1."));
        model1.Enqueue(FakeChatClient.Text("Console reply 2."));

        string sessionId;
        var output1 = new StringWriter();
        using (var host1 = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                   cancellationToken : CancellationToken.None))
        using (var cancellation1 = new ChatCancellation())
        using (var console1 = new ChatSessionConsole(
                   host1, new StringReader("hello one\nhello two\n"), output1, cancellation1))
        {
            sessionId = host1.Session.Id;
            await console1.RunAsync();
            Assert.That(host1.Session.Turns.Count, Is.EqualTo(2));
            Assert.That(host1.Session.Turns[0].Runs[^1].Result?.FinalMessage, Is.EqualTo("Console reply 1."));
            Assert.That(host1.Session.Turns[1].Runs[^1].Result?.FinalMessage, Is.EqualTo("Console reply 2."));
        }

        var text1 = output1.ToString();
        Assert.That(text1, Does.Contain("turn 1 finished: completed"));
        Assert.That(text1, Does.Contain("turn 2 finished: completed"));
        Assert.That(text1, Does.Contain("Session ended."));

        // 验证首屏详情元数据（不触发完整协议恢复）。
        var detail = await SessionContentIsolatedRuntime.ReadSessionDetailAsync(db, sessionId, CancellationToken.None);
        Assert.That(detail, Is.Not.Null);
        Assert.That(detail!.CompleteProtocolBoundary, Is.GreaterThanOrEqualTo(4));

        // 第二段交互：退出重开，严格恢复并续聊第三轮。
        var model2 = new FakeChatClient();
        model2.Enqueue(FakeChatClient.Text("Console reply 3."));
        var output2 = new StringWriter();
        using (var host2 = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                   sessionId : sessionId, cancellationToken : CancellationToken.None))
        using (var cancellation2 = new ChatCancellation())
        using (var console2 = new ChatSessionConsole(
                   host2, new StringReader("hello three\n"), output2, cancellation2))
        {
            Assert.That(host2.Session.Turns.Count, Is.EqualTo(2));
            await console2.RunAsync();
            Assert.That(host2.Session.Turns.Count, Is.EqualTo(3));
            Assert.That(host2.Session.Turns[2].Runs[^1].Result?.FinalMessage, Is.EqualTo("Console reply 3."));
        }

        Assert.That(output2.ToString(), Does.Contain("turn 3 finished: completed"));

        // 释放后应可再次获取独占执行锁。
        using var relock = SessionContentIsolatedRuntime.AcquireSessionLock(storeDir, sessionId);
        Assert.That(relock.CanRead, Is.True);
    }

    [Test]
    public async Task ChatSessionConsole_IsolatedV3_ToolApproval_And_Reopen_StrictResume()
    {
        using var ws         = new R2BTestWorkspace("r3d-console-tool-approval");
        var       storeDir   = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir    = Path.Combine(ws.RootPath, "workspace");
        var       effectsDir = Path.Combine(ws.RootPath, "effects");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(effectsDir);
        var markerFile = Path.Combine(effectsDir, "console-tool-marker.txt");

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var tool        = new SingleWriteTool(markerFile);
        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new CountingAllowOnceApprover();

        var model1 = new FakeChatClient();
        model1.Enqueue(FakeChatClient.ToolCall(tool.Definition.Name, "{}", "call_console_1"));
        model1.Enqueue(FakeChatClient.Text("Tool done."));

        string sessionId;
        var output1 = new StringWriter();
        using (var host1 = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([tool]), SystemPrompt,
                   approvalMode : SessionApprovalMode.HumanApproval, permissions : permissions, approver : approver,
                   cancellationToken : CancellationToken.None))
        using (var cancellation1 = new ChatCancellation())
        using (var console1 = new ChatSessionConsole(
                   host1, new StringReader("run tool\n"), output1, cancellation1))
        {
            sessionId = host1.Session.Id;
            await console1.RunAsync();
        }

        Assert.That(approver.CallCount, Is.EqualTo(1));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That((await File.ReadAllLinesAsync(markerFile)).Length, Is.EqualTo(1));
        Assert.That(output1.ToString(), Does.Contain("turn 1 finished: completed"));

        // 核对 SQLite 持久化事实。
        await using (var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT authorization_status, outcome
                FROM tool_call
                WHERE session_id = $sid AND call_id = 'call_console_1';
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = await cmd.ExecuteReaderAsync(CancellationToken.None);
            Assert.That(await reader.ReadAsync(CancellationToken.None), Is.True);
            Assert.That(reader.GetString(0), Is.EqualTo("ExplicitlyAllowed"));
            Assert.That(reader.GetString(1), Is.EqualTo("ConfirmedResult"));
        }

        // 重开严格续聊：释放并重建 store，使用全新权限引擎与审批器。
        await store.DisposeAsync();
        var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store2 = new SessionContentIncrementalStore(db2);
        var permissions2 = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions2.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver2 = new CountingAllowOnceApprover();

        var model2 = new FakeChatClient();
        model2.Enqueue(FakeChatClient.Text("Resumed after tool."));
        var output2 = new StringWriter();
        using (var host2 = await IsolatedV3CliRunner.OpenHostAsync(
                   store2, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([tool]), SystemPrompt,
                   sessionId : sessionId, permissions : permissions2, approver : approver2,
                   cancellationToken : CancellationToken.None))
        using (var cancellation2 = new ChatCancellation())
        using (var console2 = new ChatSessionConsole(
                   host2, new StringReader("continue\n"), output2, cancellation2))
        {
            await console2.RunAsync();
        }

        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(approver2.CallCount, Is.EqualTo(0));
        Assert.That(output2.ToString(), Does.Contain("turn 2 finished: completed"));
        // 验证下一请求保留完整工具调用/结果配对。
        var resumedMessages = model2.RequestLog[0].Messages;
        Assert.That(resumedMessages.Any(m => m.ToolCalls?.Any(tc => tc.Id == "call_console_1") == true), Is.True);
        Assert.That(resumedMessages.Any(m => m.ToolCallId == "call_console_1"), Is.True);
    }

    [Test]
    public async Task ChatSessionConsole_IsolatedV3_ControlledCancellation_Reopen_And_StrictResume()
    {
        using var ws       = new R2BTestWorkspace("r3d-console-cancel");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        using var cancellation1 = new ChatCancellation();
        ChatSessionHost? hostRef = null;
        var cancelTriggered = false;
        var model1 = new FakeChatClient();
        model1.Enqueue(FakeChatClient.Text("CLI_ANCHOR_REPLY_1"));
        model1.Enqueue(FakeChatClient.Text("uncommitted-chunk-1", "uncommitted-chunk-2"));
        var requestCount = 0;
        model1.CancelMidStream = () =>
        {
            if (++requestCount < 2) return;
            cancelTriggered = true;
            hostRef?.CancelRun();
        };

        string sessionId;
        var output1 = new StringWriter();
        using (var host1 = await IsolatedV3CliRunner.OpenHostAsync(
                   store, workDir, ModelId, CreateOptions(), model1, new ToolRegistry([]), SystemPrompt,
                   cancellationToken : CancellationToken.None))
        using (var console1 = new ChatSessionConsole(
                   host1, new StringReader("anchor turn\ncancel me\n"), output1, cancellation1))
        {
            hostRef   = host1;
            sessionId = host1.Session.Id;
            await console1.RunAsync();
            Assert.That(cancelTriggered, Is.True, "CancelMidStream must have fired on turn 2.");
            Assert.That(host1.Session.Turns.Count, Is.EqualTo(2));
            Assert.That(host1.Session.Turns[0].Runs[^1].Result?.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(host1.Session.Turns[1].Runs[^1].Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
        }

        Assert.That(output1.ToString(), Does.Contain("cancelled"));
        Assert.That(output1.ToString(), Does.Contain("Session ended."));

        // 取消退出后释放并重建 store，重开严格续聊。
        await store.DisposeAsync();
        var db2 = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None);
        await using var store2 = new SessionContentIncrementalStore(db2);

        var model2 = new FakeChatClient();
        model2.Enqueue(FakeChatClient.Text("After cancel."));
        var output2 = new StringWriter();
        using (var host2 = await IsolatedV3CliRunner.OpenHostAsync(
                   store2, workDir, ModelId, CreateOptions(), model2, new ToolRegistry([]), SystemPrompt,
                   sessionId : sessionId, cancellationToken : CancellationToken.None))
        using (var cancellation2 = new ChatCancellation())
        using (var console2 = new ChatSessionConsole(
                   host2, new StringReader("after cancel\n"), output2, cancellation2))
        {
            Assert.That(host2.Session.Turns.Count, Is.EqualTo(2));
            Assert.That(host2.Session.Turns[1].Runs[^1].Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
            await console2.RunAsync();
        }

        Assert.That(output2.ToString(), Does.Contain("completed"));
        // 下一请求保留首轮锚点和新问题，排除未提交的 assistant 流式分片。
        var nextMessages = model2.RequestLog[0].Messages;
        Assert.That(nextMessages.Any(m => m.Content?.Contains("CLI_ANCHOR_REPLY_1", StringComparison.Ordinal) == true), Is.True);
        Assert.That(nextMessages.Any(m => m.Content?.Contains("after cancel", StringComparison.Ordinal) == true), Is.True);
        Assert.That(nextMessages.Any(m => m.Content?.Contains("uncommitted-chunk-", StringComparison.Ordinal) == true), Is.False);
    }

    private sealed class CountingAllowOnceApprover : IApprovalProvider
    {
        public int CallCount { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
        }
    }

    private sealed class SingleWriteTool(string markerFile) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = "console_write_marker",
            Description = "Writes one line to isolated marker file.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.write",
            Summary     = "write console marker",
            TargetPaths = [markerFile]
        };

        public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            await File.AppendAllTextAsync(markerFile, $"exec:{ExecuteCount}\n", cancellationToken);
            return new ToolResult { Succeeded = true, Content = "marker written" };
        }
    }
}
