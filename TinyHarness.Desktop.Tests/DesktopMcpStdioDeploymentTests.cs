using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed class DesktopMcpStdioDeploymentTests
{
    [Test]
    [Platform("Win")]
    public async Task RemovingLiveMarkerDuringLaunchApprovalSkipsStdioAndPreservesHttpDiscovery()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpStdioHostFixture();
        await fixture.SaveAsync(token);
        await using var http = McpHostEntryFixture.CreateMcpServer("lookup");
        http.Start();

        using var deployment = new TestTempDir();
        var setup = deployment.WriteBytes("setup.exe", [0x4d, 0x5a]);
        var runner = deployment.WriteBytes("runner.exe", [0x4d, 0x5a]);
        var marker = deployment.WriteFile(Path.Combine(".sandbox", "setup_marker.json"),
                                          """{"version":5,"offline_username":"TinyHarnessOffline","online_username":"TinyHarnessOnline"}""");
        deployment.WriteFile("cap_sid", """{"workspace":"S-1-5-21-11-11-11-11","readonly":"S-1-5-21-22-22-22-22"}""");
        deployment.WriteFile(".sandbox-secrets/sandbox_users.json",
                             """{"version":5,"offline":{"username":"TinyHarnessOffline","password":"QUJDRA=="},"online":{"username":"TinyHarnessOnline","password":"QUJDRA=="}}""");
        var expectedEntries = Directory.GetFileSystemEntries(deployment.Root, "*", SearchOption.AllDirectories)
                                       .Where(path => path != marker).ToArray();
        var user = await UserConfigStore.LoadAsync(fixture.ConfigPath, token);
        var servers = user.Settings!.McpServers!.Servers.ToDictionary();
        servers["reference"] = new McpServerSettings
        {
            Id = "reference", Enabled = true, Url = http.Endpoint, AllowedTools = ["lookup"]
        };
        var settings = user.Settings with
        {
            WindowsSandbox = new WindowsSandboxSettings
            {
                Enabled = true, SandboxHome = deployment.Root, SetupExecutablePath = setup, RunnerExecutablePath = runner
            },
            McpServers = user.Settings.McpServers with { Servers = servers }
        };
        await UserConfigStore.SaveAsync(fixture.ConfigPath, user with { Settings = settings }, token);

        var model = new McpStdioHostFixture.Model();
        var factory = new DesktopSessionFactory((_, _) => model, new FixtureCredentials(), fixture.ConfigPath);
        var launch = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        var diagnostics = new List<string?>();
        await using var runtime = await factory.OpenAsync(new DesktopSessionRequest(fixture.Workspace), RecordDiagnostic,
                                                         Notify, token);
        try
        {
            var run = runtime.SubmitAsync("verify stdio readiness after approval", token);
            if (await Task.WhenAny(run, launch.Task).WaitAsync(token) == run)
            {
                var result = await run;
                Assert.Fail($"The launch approval card did not appear. Run status: {result.Result?.Status}. " +
                            string.Join(" ", diagnostics));
            }

            File.Delete(marker);
            Assert.That(runtime.Approvals.Respond((await launch.Task).Id, ApprovalResolution.Granted(GrantScope.SingleOperation)),
                        Is.True);
            Assert.That((await run.WaitAsync(token)).Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            var tools = model.Requests.Single().Tools!.Select(tool => tool.Name);
            Assert.That(tools, Does.Contain(McpHostEntryFixture.ModelToolName("lookup")));
            Assert.That(tools, Does.Not.Contain(McpStdioHostFixture.ToolName));
            Assert.That(Directory.GetFileSystemEntries(deployment.Root, "*", SearchOption.AllDirectories), Is.EquivalentTo(expectedEntries));
        }
        finally
        {
            runtime.Host.CancelRun();
        }

        ValueTask Notify(DesktopApproval? approval)
        {
            if (approval is not null) launch.TrySetResult(approval);
            return ValueTask.CompletedTask;
        }

        ValueTask RecordDiagnostic(DesktopEvent desktopEvent)
        {
            if (desktopEvent.Kind == "mcp-diagnostic") diagnostics.Add(desktopEvent.Text);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FixtureCredentials : ICredentialStore
    {
        public bool IsSupported => true;
        public string? Read(string targetName) => targetName == "fixture" ? McpStdioHostFixture.FakeKey : null;
        public void Save(string targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
