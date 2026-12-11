using System.Diagnostics;
using System.Threading.Channels;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed class McpStdioStartupCommitTests
{
    [TestCase("pause")]
    [TestCase("pause-resume-before-commit")]
    [TestCase("pause-config")]
    [TestCase("amendment")]
    [TestCase("budget")]
    [TestCase("cancel")]
    [TestCase("permission")]
    [TestCase("permission-revision")]
    [Platform("Win")]
    public async Task SuspendedMcpProcessRunsOnlyAfterTheCommitWins(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        using var fixture = new McpStdioHostFixture();
        await fixture.SaveAsync(token);
        var access = new WorkspaceAccessState(WorkspaceDirectoryIdentity.Capture(fixture.Workspace));
        access.SetReadOnly(false);
        var permissions = new PermissionEngine(fixture.Workspace, resourcePolicy : new TestResourcePolicy(fixture.Workspace));
        var windows = Channel.CreateUnbounded<(int Pid, TaskCompletionSource Continue)>();
        using var releaseWindows = CancellationTokenSource.CreateLinkedTokenSource(token);
        var provider = new McpToolProvider(permissions, access, new UserConfigMcpSettingsSource(fixture.ConfigPath))
        {
            StdioProcessSuspended = pid =>
            {
                var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                windows.Writer.TryWrite((pid, proceed));
                proceed.Task.WaitAsync(releaseWindows.Token).GetAwaiter().GetResult();
            }
        };
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("offline"));
        var approval = new StartupApprover();
        var events = new PauseSink();
        var options = new AgentOptions
        {
            Model                     = "offline-model",
            MaxAgentSteps             = 4,
            DefaultToolTimeoutSeconds = 10,
            Budget                    = new RunBudgetLimits { MaxWallClockSeconds = scenario == "budget" ? 3 : 0 }
        };
        using var host = new ChatSessionHost(fixture.Workspace,
                                              new SessionModelIdentity(options.Model, McpStdioHostFixture.Endpoint,
                                                                       ChatApiKind.ChatCompletions),
                                              options, model, new ToolRegistry([]), "system", permissions, approval, events,
                                              mcpTools : provider)
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        };

        var run = host.SubmitTurnAsync("initial request", token);
        try
        {
            var first = await windows.Reader.ReadAsync(token);
            using var suspended = Process.GetProcessById(first.Pid);
            Assert.That(suspended.HasExited, Is.False);
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            Assert.That(model.Requests, Is.Zero);
            switch (scenario)
            {
                case "pause" :
                case "pause-resume-before-commit" :
                case "pause-config" :
                    Assert.That(host.RequestPause(), Is.True);
                    if (scenario == "pause-resume-before-commit") Assert.That(host.ResumeRun(), Is.True);
                    break;
                case "amendment" :
                    await host.QueueAmendmentAsync("only discuss", token);
                    await suspended.WaitForExitAsync(token);
                    break;
                case "budget" :
                    await suspended.WaitForExitAsync(token);
                    break;
                case "cancel" :
                    Assert.That(host.CancelRun(), Is.True);
                    await suspended.WaitForExitAsync(token);
                    break;
                case "permission" :
                    permissions.SetNonReadOnlyBlock("test invalidation");
                    break;
                case "permission-revision" :
                    permissions.RevokeGrants();
                    break;
            }

            first.Continue.TrySetResult();
            await suspended.WaitForExitAsync(token);
            var retries = scenario is "pause" or "pause-resume-before-commit";
            if (scenario is "pause" or "pause-config")
            {
                await events.Paused.Task.WaitAsync(token);
                Assert.That(approval.Prompts, Is.EqualTo(1));
                Assert.That(model.Requests, Is.Zero);
                if (scenario == "pause-config")
                    await UserConfigStore.SaveAsync(fixture.ConfigPath, new UserConfig(), token);
                Assert.That(host.ResumeRun(), Is.True);
            }

            if (retries)
            {
                var second = await windows.Reader.ReadAsync(token);
                using var fresh = Process.GetProcessById(second.Pid);
                Assert.That(first.Pid, Is.Not.EqualTo(second.Pid));
                Assert.That(File.Exists(fixture.StartupMarker), Is.False);
                Assert.That(approval.Prompts, Is.EqualTo(2));
                second.Continue.TrySetResult();
                await run.WaitAsync(token);
                Assert.That(fresh.HasExited, Is.True);
            }

            var result = (await run.WaitAsync(token)).Result!;
            var status = scenario switch
            {
                "budget" => AgentStatus.BudgetLimitReached,
                "cancel" => AgentStatus.Cancelled,
                _ => AgentStatus.Completed
            };
            Assert.That(result.Status, Is.EqualTo(status));
            Assert.That(result.Budget!.LimitReason, Is.EqualTo(scenario == "budget" ? "wall-clock" : null));
            Assert.That(File.Exists(fixture.StartupMarker), Is.EqualTo(retries));
            Assert.That(model.Requests, Is.EqualTo(scenario is "budget" or "cancel" ? 0 : 1));
            Assert.That(approval.Prompts, Is.EqualTo(retries ? 2 : 1));
            Assert.That(windows.Reader.TryRead(out _), Is.False);
        }
        finally
        {
            if (!run.IsCompleted)
            {
                host.CancelRun();
                await releaseWindows.CancelAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class StartupApprover : IApprovalProvider
    {
        internal int Prompts { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Prompts++;
            return Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
        }
    }

    private sealed class PauseSink : IHostEventSink
    {
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken)
        {
            if (value is { Kind: HostEventKind.RunControlChanged, Payload: "paused" }) Paused.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
