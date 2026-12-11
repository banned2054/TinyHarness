using System.Text.Json.Nodes;
using TinyHarness.Cli;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

public sealed class CliMcpStdioTrustTests
{
    [TestCase("revoke")]
    [TestCase("replace")]
    [Platform("Win")]
    [NonParallelizable]
    public async Task WorkspaceChangeWhileWaitingForLaunchApprovalPreventsStart(string change)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpStdioHostFixture();
        await fixture.SaveAsync(token);
        var user = await UserConfigStore.LoadAsync(fixture.ConfigPath, token);
        var current = user.Settings!.McpServers!;
        var server = current.Servers["local"];
        var stdio = new McpStdioSettings
        {
            Command = fixture.ProbePath,
            WorkingDirectory = fixture.ConfigDirectory,
            Arguments = ["mcp-stdio-fixture", "protocol", fixture.ConfigDirectory, "host fixture"],
            EnvironmentAllowlist = [],
            Backend = server.Stdio!.Backend
        };
        var servers = current.Servers.ToDictionary();
        servers["local"] = server with { Stdio = stdio };
        var updated = user.Settings with { McpServers = current with { Servers = servers } };
        await UserConfigStore.SaveAsync(fixture.ConfigPath, user with { Settings = updated }, token);

        var directory = WorkspaceDirectoryIdentity.Capture(fixture.Workspace);
        var trust = new WorkspaceTrustStore(Path.Combine(fixture.ConfigDirectory, "workspace-trust.json"), [fixture.Workspace]);
        await trust.SaveAsync(directory, true, token);
        var runConfig = Path.Combine(fixture.ConfigDirectory, "run.json");
        await File.WriteAllTextAsync(runConfig, new JsonObject
        {
            ["workspaceRoot"] = fixture.Workspace, ["endpoint"] = McpStdioHostFixture.Endpoint, ["model"] = "offline-model",
            ["apiKeyEnvironmentVariable"] = McpStdioHostFixture.CredentialVariable, ["contextWindowTokens"] = 64_000
        }.ToJsonString(), token);

        var savedDirectory = Environment.GetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable);
        var savedKey = Environment.GetEnvironmentVariable(McpStdioHostFixture.CredentialVariable);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = false;
        var keysRead = 0;
        using var approval = new ConsoleExternalApprovalInput(TextWriter.Null, () =>
        {
            waiting.TrySetResult();
            return Volatile.Read(ref answer);
        }, () => keysRead++ % 2 == 0
            ? new ConsoleKeyInfo('y', ConsoleKey.Y, false, false, false)
            : new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        Task<int>? run = null;
        try
        {
            Environment.SetEnvironmentVariable(UserConfigStore.DirectoryOverrideVariable, fixture.ConfigDirectory);
            Environment.SetEnvironmentVariable(McpStdioHostFixture.CredentialVariable, McpStdioHostFixture.FakeKey);
            var model = new McpStdioHostFixture.Model();
            run = Program.DispatchAsync(["run", "--config", runConfig, "verify workspace trust after approval"],
                                        (TextReader.Null, true, approval), token,
                                        (model, _ => ValueTask.FromResult(true)));
            Assert.That(await Task.WhenAny(waiting.Task, run).WaitAsync(token), Is.SameAs(waiting.Task));
            var marker = Path.Combine(fixture.ConfigDirectory, "approved.txt");
            Assert.That(File.Exists(marker), Is.False);
            if (change == "revoke")
                await trust.SaveAsync(directory, false, token);
            else
            {
                Directory.Move(fixture.Workspace, fixture.Workspace + "-original");
                Directory.CreateDirectory(fixture.Workspace);
            }

            Volatile.Write(ref answer, true);
            Assert.That(await run.WaitAsync(token), Is.Zero);
            Assert.That(keysRead, Is.EqualTo(2));
            Assert.That(File.Exists(marker), Is.False);
            Assert.That(model.Requests.Single().Tools?.Any(tool => tool.Name == McpStdioHostFixture.ToolName), Is.Not.True);
        }
        finally
        {
            try
            {
                if (run is { IsCompleted: false })
                {
                    await deadline.CancelAsync();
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
}
