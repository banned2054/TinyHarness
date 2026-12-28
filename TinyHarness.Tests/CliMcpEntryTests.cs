using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Cli;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

/// <summary>
///     <para>经真实 CLI 进程验证 MCP 发现、非交互受理和续聊配置更新。</para>
///     <para>Exercises MCP discovery, redirected-input handling and current resume configuration through the real CLI process.</para>
/// </summary>
public sealed class CliMcpEntryTests
{
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [Platform("Win")]
    [NonParallelizable]
    public async Task RunStdioStartsOnlyAfterHumanConfirmationAndPromptsSeparatelyForToolCall(
        bool sandboxReady, bool interactive, bool cancelWhileWaiting)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpStdioHostFixture();
        Assert.That(File.Exists(fixture.ProbePath), Is.True, "The isolated stdio probe executable must be built with the tests.");
        await fixture.SaveAsync(token);
        await new WorkspaceTrustStore(Path.Combine(fixture.ConfigDirectory, "workspace-trust.json"), [fixture.Workspace])
              .SaveAsync(WorkspaceDirectoryIdentity.Capture(fixture.Workspace), true, token);
        var runConfig = Path.Combine(fixture.ConfigDirectory, "run.json");
        await File.WriteAllTextAsync(runConfig, new JsonObject
        {
            ["workspaceRoot"] = fixture.Workspace, ["endpoint"] = McpStdioHostFixture.Endpoint, ["model"] = "offline-model",
            ["apiKeyEnvironmentVariable"] = McpStdioHostFixture.CredentialVariable, ["contextWindowTokens"] = 64_000
        }.ToJsonString(), token);

        var savedDirectory = Environment.GetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable);
        var savedKey = Environment.GetEnvironmentVariable(McpStdioHostFixture.CredentialVariable);
        using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<int>? run = null;
        try
        {
            Environment.SetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable, fixture.ConfigDirectory);
            Environment.SetEnvironmentVariable(McpStdioHostFixture.CredentialVariable, McpStdioHostFixture.FakeKey);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var model = new McpStdioHostFixture.Model();
            var keysRead = 0;
            using var approval = new ConsoleExternalApprovalInput(TextWriter.Null, () =>
            {
                waiting.TrySetResult();
                return !cancelWhileWaiting;
            }, () =>
            {
                if (keysRead < 2)
                {
                    Assert.That(File.Exists(fixture.StartupMarker), Is.False);
                    Assert.That(model.Requests, Is.Empty);
                }
                else
                {
                    Assert.That(File.Exists(fixture.StartupMarker), Is.True);
                    Assert.That(model.Requests, Has.Count.EqualTo(1));
                }

                return keysRead++ % 2 == 0
                    ? new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false)
                    : new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false);
            });
            run = Program.DispatchAsync(["run", "--config", runConfig, "stdio fixture"],
                                        (TextReader.Null, interactive, approval), runCancellation.Token,
                                        (model, _ => ValueTask.FromResult(sandboxReady)));
            if (cancelWhileWaiting)
            {
                Assert.That(await Task.WhenAny(waiting.Task, run).WaitAsync(token), Is.SameAs(waiting.Task));
                Assert.That(File.Exists(fixture.StartupMarker), Is.False);
                await runCancellation.CancelAsync();
                Assert.That(await run.WaitAsync(token), Is.EqualTo(130));
                Assert.That(File.Exists(fixture.StartupMarker), Is.False);
                Assert.That(model.Requests, Is.Empty);
                return;
            }

            Assert.That(await run.WaitAsync(token), Is.Zero);
            if (!sandboxReady || !interactive)
            {
                Assert.That(waiting.Task.IsCompleted, Is.False);
                Assert.That(File.Exists(fixture.StartupMarker), Is.False);
                Assert.That(model.Requests.Single().Tools?.Any(tool => tool.Name == McpStdioHostFixture.ToolName), Is.Not.True);
                return;
            }

            Assert.That(keysRead, Is.EqualTo(4));
            Assert.That(model.Requests, Has.Count.EqualTo(2));
            Assert.That(model.Requests[0].Tools!.Single(tool => tool.Name == McpStdioHostFixture.ToolName).Parameters["type"]!
                             .GetValue<string>(), Is.EqualTo("object"));
            Assert.That(model.Requests[1].Messages.Single(message => message.Role == ChatRole.Tool).Content,
                        Does.Contain("offline response"));
        }
        finally
        {
            try
            {
                if (run is { IsCompleted: false })
                {
                    await runCancellation.CancelAsync();
                    await run.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable, savedDirectory);
                Environment.SetEnvironmentVariable(McpStdioHostFixture.CredentialVariable, savedKey);
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public async Task Run_ConsoleApprovalSendsOnceAfterConfirmation_AndNeverWhileCancelling(bool cancelWhileWaiting)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpHostEntryFixture();
        using var model = new MockSseServer();
        await using var mcp = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.InitialTool);
        model.Start();
        mcp.Start();
        await TrustTestWorkspaceAsync(fixture, token);
        await fixture.SaveConfigAsync(model, mcp, McpHostEntryFixture.InitialTool, token);
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.InitialTool, "call_approved", "approved result offline");
        var runConfig = Path.Combine(fixture.UserConfigDirectory, "run.json");
        await File.WriteAllTextAsync(runConfig, new JsonObject
        {
            ["workspaceRoot"] = fixture.Workspace, ["endpoint"] = model.BaseUrl, ["model"] = "mock-model",
            ["apiKeyEnvironmentVariable"] = McpHostEntryFixture.CredentialVariable,
            ["contextWindowTokens"] = 64_000
        }.ToJsonString(), token);

        var previousDirectory = Environment.GetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable);
        var previousKey = Environment.GetEnvironmentVariable(McpHostEntryFixture.CredentialVariable);
        try
        {
            Environment.SetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable, fixture.UserConfigDirectory);
            Environment.SetEnvironmentVariable(McpHostEntryFixture.CredentialVariable, McpHostEntryFixture.FakeKey);
            using var runCancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var keys = new Queue<ConsoleKeyInfo>(
            [
                new ConsoleKeyInfo('n', ConsoleKey.N, false, false, false),
                new ConsoleKeyInfo('\b', ConsoleKey.Backspace, false, false, false),
                new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false),
                new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)
            ]);
            using var approval = new ConsoleExternalApprovalInput(TextWriter.Null, () =>
            {
                waiting.TrySetResult();
                return !cancelWhileWaiting;
            }, () =>
            {
                Assert.That(mcp.ToolsCalls, Is.Empty, "The CLI must wait for Enter before dispatch.");
                return keys.Dequeue();
            });
            var run = Program.DispatchAsync(["run", "--config", runConfig, "search using MCP"],
                                            (TextReader.Null, true, approval), runCancellation.Token);
            if (cancelWhileWaiting)
            {
                await waiting.Task.WaitAsync(token);
                var requestsWhileWaiting = model.Requests.Count;
                var callsWhileWaiting = mcp.ToolsCalls.Count;
                await runCancellation.CancelAsync();
                Assert.That(await run.WaitAsync(token), Is.EqualTo(130));
                Assert.Multiple(() =>
                {
                    Assert.That(requestsWhileWaiting, Is.EqualTo(1));
                    Assert.That(callsWhileWaiting, Is.Zero);
                    Assert.That(keys, Has.Count.EqualTo(4));
                    Assert.That(mcp.ToolsCalls, Is.Empty);
                    Assert.That(model.Requests, Has.Count.EqualTo(1));
                });
                return;
            }

            var exitCode = await run.WaitAsync(token);
            Assert.That(exitCode, Is.Zero);
            Assert.That(keys, Is.Empty);
            Assert.That(mcp.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(model.Requests, Has.Count.EqualTo(2));
            var request = mcp.ToolsCalls.Single();
            var schema = McpHostEntryFixture.GetModelToolSchema(model.Requests[0], McpHostEntryFixture.InitialTool);
            Assert.Multiple(() =>
            {
                Assert.That(schema["required"]?[0]?.GetValue<string>(), Is.EqualTo("query"));
                Assert.That(mcp.Exchanges.Count(item => item.RpcMethod is "server/discover" or "initialize"), Is.EqualTo(1));
                Assert.That(request.ToolName, Is.EqualTo(McpHostEntryFixture.InitialTool));
                Assert.That(JsonNode.Parse(request.ArgumentsJson!)?["query"]?.GetValue<string>(), Is.EqualTo("offline query"));
                Assert.That(model.Requests[1].Body, Does.Contain("succeeded.").And.Contain("echo:"));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(McpHostEntryFixture.CredentialVariable, previousKey);
            Environment.SetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable, previousDirectory);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Run_DiscoversMcpFromUserConfig_AndRedirectedInputCannotDispatch(bool holdStderr)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpHostEntryFixture();
        using var model = new MockSseServer();
        await using var mcp = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.InitialTool);
        model.Start();
        mcp.Start();
        await TrustTestWorkspaceAsync(fixture, token);
        await fixture.SaveConfigAsync(model, mcp, McpHostEntryFixture.InitialTool, token);
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.InitialTool, "call_run", "run handled offline");

        const string firstDiagnostic = "mcp: server 'broken-000':";
        if (holdStderr)
        {
            var config = JsonNode.Parse(await File.ReadAllTextAsync(fixture.UserConfigPath, token))!;
            var servers = config["settings"]!["mcpServers"]!.AsObject();
            // 产生超过一般管道缓冲容量的诊断；父进程在 CLI 退出之前不读取 stderr。
            for (var index = 0; index < 400; index++) servers[$"broken-{index:D3}"] = false;
            await File.WriteAllTextAsync(fixture.UserConfigPath, config.ToJsonString(), token);
        }

        var (output, error) = await RunCliAsync(fixture, ["run", "search with run"], null, token, holdStderr);

        AssertRedirectedTurn(model, mcp, McpHostEntryFixture.InitialTool, 0, output, "run handled offline");
        if (holdStderr)
        {
            Assert.That(output, Does.Contain(firstDiagnostic).And.Contain("mcp: server 'broken-399':"));
            Assert.That(error, Does.Not.Contain(firstDiagnostic));
        }
    }

    [Test]
    public async Task Chat_ResumesSavedSessionAndDiscoversCurrentEndpointAndAllowlist()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        using var fixture = new McpHostEntryFixture();
        using var model = new MockSseServer();
        await using var initial = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.InitialTool);
        await using var current = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.CurrentTool);
        model.Start();
        initial.Start();
        current.Start();
        await TrustTestWorkspaceAsync(fixture, token);
        await fixture.SaveConfigAsync(model, initial, McpHostEntryFixture.InitialTool, token);
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.InitialTool, "call_first", "first answer offline");

        var (firstOutput, _) = await RunCliAsync(fixture, ["chat"], "first request", token);
        AssertRedirectedTurn(model, initial, McpHostEntryFixture.InitialTool, 0, firstOutput, "first answer offline");
        var sessionId = (await SessionContentIsolatedRuntime.ListSessionsAsync(
            (await SessionStoreRuntime.OpenExistingAsync(fixture.SessionStore, token)).Database, 10, token))
            .Single().SessionId;
        var oldRequestCount = initial.Exchanges.Count;

        await fixture.SaveConfigAsync(model, current, McpHostEntryFixture.CurrentTool, token);
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.CurrentTool, "call_resume", "resumed answer offline");
        var (resumedOutput, _) = await RunCliAsync(fixture, ["chat", "--session", sessionId], "continue request", token);

        AssertRedirectedTurn(model, current, McpHostEntryFixture.CurrentTool, 2, resumedOutput, "resumed answer offline");
        Assert.Multiple(() =>
        {
            Assert.That(initial.Exchanges, Has.Count.EqualTo(oldRequestCount));
            Assert.That(model.Requests[2].Body, Does.Contain("first answer offline"));
        });
        Assert.That((await SessionContentIsolatedRuntime.ListSessionsAsync(
            (await SessionStoreRuntime.OpenExistingAsync(fixture.SessionStore, token)).Database, 10, token))
            .Single().SessionId, Is.EqualTo(sessionId));
    }

    private static Task TrustTestWorkspaceAsync(McpHostEntryFixture fixture, CancellationToken cancellationToken) =>
        new WorkspaceTrustStore(Path.Combine(fixture.UserConfigDirectory, "workspace-trust.json"), [fixture.Workspace])
           .SaveAsync(WorkspaceDirectoryIdentity.Capture(fixture.Workspace), true, cancellationToken);

    private static void AssertRedirectedTurn(MockSseServer model, McpLoopbackTestServer mcp, string originalName,
                                             int firstRequestIndex, string output, string answer)
    {
        Assert.That(model.Requests, Has.Count.EqualTo(firstRequestIndex + 2), output);
        var schema = McpHostEntryFixture.GetModelToolSchema(model.Requests[firstRequestIndex], originalName);
        Assert.Multiple(() =>
        {
            Assert.That(schema["properties"]?["query"]?["type"]?.GetValue<string>(), Is.EqualTo("string"));
            Assert.That(schema["required"]?[0]?.GetValue<string>(), Is.EqualTo("query"));
            Assert.That(mcp.Exchanges.Count(item => item.RpcMethod is "server/discover" or "initialize"), Is.EqualTo(1));
            Assert.That(mcp.Exchanges.Count(item => item.RpcMethod == "tools/list"), Is.EqualTo(1));
            Assert.That(mcp.ToolsCalls, Is.Empty);
            Assert.That(output, Does.Contain("approval: unavailable").And.Contain(answer));
            Assert.That(model.Requests[firstRequestIndex + 1].Body, Does.Contain("was not executed"));
        });
    }

    /// <summary>
    ///     <para>通过实际 CLI 主程序集启动命令；为 chat 保持输入打开直到回合完成。</para>
    ///     <para>Starts the production CLI assembly and keeps chat input open until the turn completes.</para>
    /// </summary>
    private static async Task<(string Output, string Error)> RunCliAsync(
        McpHostEntryFixture fixture, string[] arguments, string? chatInput, CancellationToken cancellationToken,
        bool holdStderr = false)
    {
        var start = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            WorkingDirectory = fixture.Workspace,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[UserConfigStore.DirectoryOverrideVariable] = fixture.UserConfigDirectory;
        start.Environment[McpHostEntryFixture.CredentialVariable] = McpHostEntryFixture.FakeKey;
        start.Environment["NO_PROXY"] = "127.0.0.1";

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the CLI under test.");
        var stdout = new StringBuilder();
        var stderr = holdStderr ? null : process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            if (chatInput is not null)
            {
                var previousPrompt = await WaitForPromptAsync(process.StandardOutput, stdout, 0, cancellationToken);
                await process.StandardInput.WriteLineAsync(chatInput.AsMemory(), cancellationToken);
                await process.StandardInput.FlushAsync(cancellationToken);
                await WaitForPromptAsync(process.StandardOutput, stdout, previousPrompt, cancellationToken);
            }

            process.StandardInput.Close();
            stdout.Append(await process.StandardOutput.ReadToEndAsync(cancellationToken));
            await process.WaitForExitAsync(cancellationToken);
            var output = stdout.ToString();
            var error  = await (stderr ?? process.StandardError.ReadToEndAsync(cancellationToken));
            Assert.That(process.ExitCode, Is.Zero, output + error);
            return (output, error);
        }
        finally
        {
            // 只终止本测试创建的进程，避免超时后占用日志、配置和测试目录。
            if (!process.HasExited) process.Kill(entireProcessTree : true);
            await process.WaitForExitAsync();
        }
    }

    private static async Task<int> WaitForPromptAsync(StreamReader reader, StringBuilder stdout, int start,
                                                      CancellationToken cancellationToken)
    {
        const string prompt = "you> ";
        var buffer = new char[2048];
        while (true)
        {
            var position = stdout.ToString().IndexOf(prompt, start, StringComparison.Ordinal);
            if (position >= 0) return position + prompt.Length;
            start = Math.Max(start, stdout.Length - prompt.Length + 1);
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) throw new InvalidOperationException($"CLI exited before the next prompt. Output: {stdout}");
            stdout.Append(buffer, 0, count);
        }
    }

}
