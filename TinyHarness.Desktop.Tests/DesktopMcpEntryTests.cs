using NUnit.Framework;
using System.Runtime.CompilerServices;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Utils;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>经 Desktop Runtime 验证配置、人工审批、MCP 派发和历史工具卡来源。</para>
///     <para>Exercises configuration, human approval, MCP dispatch, and history-card identity through Desktop Runtime.</para>
/// </summary>
public sealed class DesktopMcpEntryTests
{
    [TestCase("approve")]
    [TestCase("deny")]
    [TestCase("cancel")]
    [TestCase("readiness-changed")]
    [Platform("Win")]
    public async Task RuntimeApprovesStdioLaunchAndTheToolSeparately_OrWithdrawsTheStartCard(string decision)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpStdioHostFixture();
        Assert.That(File.Exists(fixture.ProbePath), Is.True, "The isolated stdio probe executable must be built with the tests.");
        await fixture.SaveAsync(token);
        var model = new McpStdioHostFixture.Model();
        var sandboxReady = true;
        var factory = new DesktopSessionFactory((_, _) => model, new StdioCredentials(), fixture.ConfigPath)
        {
            StdioSandboxReadinessOverride = _ => ValueTask.FromResult(Volatile.Read(ref sandboxReady))
        };
        var launch = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tool = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = 0;
        await using var runtime = await factory.OpenAsync(new DesktopSessionRequest(fixture.Workspace), _ => ValueTask.CompletedTask,
                                                         Notify, token);
        Assert.That(File.Exists(fixture.StartupMarker), Is.False);
        var run = runtime.SubmitAsync("exercise stdio", token);
        Assert.That(await Task.WhenAny(run, launch.Task).WaitAsync(token), Is.SameAs(launch.Task));
        var launchCard = await launch.Task;
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            Assert.That(model.Requests, Is.Empty);
            Assert.That(launchCard.IsExternalCall, Is.False);
            Assert.That(launchCard.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            Assert.That(launchCard.CanSavePersistentRule, Is.False);
            Assert.That(launchCard.TargetPaths.Single(), Does.Contain("TinyHarness.RuntimeTempSlotTestHost.exe"));
            var notes = string.Join('\n', launchCard.DisplayNotes!);
            Assert.That(notes, Does.Contain("HostProcess").And.Contain("OS isolation").And.Contain("Program identity")
                                   .And.Contain("Working directory").And.Contain("host fixture").And.Contain("environment names"));
        });

        if (decision == "approve")
        {
            Assert.That(runtime.Approvals.Respond(launchCard.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
            Assert.That(await Task.WhenAny(run, tool.Task).WaitAsync(token), Is.SameAs(tool.Task));
            var callCard = await tool.Task;
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(fixture.StartupMarker), Is.True);
                Assert.That(model.Requests, Has.Count.EqualTo(1));
                Assert.That(callCard.Id, Is.Not.EqualTo(launchCard.Id));
                Assert.That(callCard.IsExternalCall, Is.True);
                Assert.That(callCard.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            });
            Assert.That(runtime.Approvals.Respond(launchCard.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.False);
            Assert.That(runtime.Approvals.Respond(callCard.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
            Assert.That((await run.WaitAsync(token)).Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(model.Requests[1].Messages.Single(message => message.Role == ChatRole.Tool).Content,
                        Does.Contain("offline response"));
            Assert.That(withdrawn, Is.EqualTo(2));
            return;
        }

        if (decision == "cancel")
            Assert.That(runtime.Host.CancelRun(), Is.True);
        else if (decision == "readiness-changed")
        {
            Volatile.Write(ref sandboxReady, false);
            Assert.That(runtime.Approvals.Respond(launchCard.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
        }
        else
            Assert.That(runtime.Approvals.Respond(launchCard.Id, ApprovalResolution.Denied("test declined")), Is.True);

        var result = (await run.WaitAsync(token)).Result!;
        Assert.That(result.Status, Is.EqualTo(decision == "cancel" ? AgentStatus.Cancelled : AgentStatus.Completed));
        Assert.That(File.Exists(fixture.StartupMarker), Is.False);
        Assert.That(tool.Task.IsCompleted, Is.False);
        Assert.That(withdrawn, Is.EqualTo(1));
        Assert.That(runtime.Approvals.Respond(launchCard.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.False);

        ValueTask Notify(DesktopApproval? approval)
        {
            if (approval is null) Interlocked.Increment(ref withdrawn);
            else if (approval.ToolName == McpStdioLaunchApprovalRequest.Capability) launch.TrySetResult(approval);
            else if (approval.IsExternalCall) tool.TrySetResult(approval);
            return ValueTask.CompletedTask;
        }
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    [Platform("Win")]
    public async Task RuntimeSkipsStdioWithoutSandboxReadinessOrApprovalChannel(bool sandboxReady, bool hasApprovalChannel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        using var fixture = new McpStdioHostFixture();
        await fixture.SaveAsync(token);
        var model = new McpStdioHostFixture.Model();
        var factory = new DesktopSessionFactory((_, _) => model, new StdioCredentials(), fixture.ConfigPath)
        {
            StdioSandboxReadinessOverride = _ => ValueTask.FromResult(sandboxReady)
        };
        var prompts = 0;
        Func<DesktopApproval?, ValueTask>? notify = hasApprovalChannel ? CheckUnexpectedPrompt : null;
        await using var runtime = await factory.OpenAsync(new DesktopSessionRequest(fixture.Workspace), _ => ValueTask.CompletedTask,
                                                         notify, token);

        Assert.That((await runtime.SubmitAsync("stdio fixture without approval", token)).Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(prompts, Is.Zero);
        Assert.That(File.Exists(fixture.StartupMarker), Is.False);
        Assert.That(model.Requests.Single().Tools?.Any(tool => tool.Name == McpStdioHostFixture.ToolName), Is.Not.True);

        ValueTask CheckUnexpectedPrompt(DesktopApproval? approval)
        {
            if (approval is null) return ValueTask.CompletedTask;
            Interlocked.Increment(ref prompts);
            return ValueTask.FromException(new InvalidOperationException("The unready sandbox asked for approval."));
        }
    }

    private sealed class StdioCredentials : ICredentialStore
    {
        public bool IsSupported => true;
        public string? Read(string targetName) => targetName == "fixture" ? McpStdioHostFixture.FakeKey : null;
        public void Save(string targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }

    [Test]
    public async Task RuntimeApprovesTheExternalCall_AndReopenUsesCurrentConfigAndKeepsCardSources()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        using var fixture = new McpHostEntryFixture();
        using var model = new MockSseServer();
        await using var initial = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.InitialTool);
        await using var current = McpHostEntryFixture.CreateMcpServer(McpHostEntryFixture.CurrentTool, McpToolBehavior.IsError);
        model.Start();
        initial.Start();
        current.Start();
        await fixture.SaveConfigAsync(model, initial, McpHostEntryFixture.InitialTool, token, "fixture");
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.InitialTool, "call_initial", "desktop first response");
        var factory = new DesktopSessionFactory((config, key) =>
                                                    ModelClientFactory.Create(config.Model, config.Endpoint, key,
                                                                              config.ChatApi),
                                                new Credentials(), fixture.UserConfigPath);

        var sessionId = await RunTurnAsync(factory, new DesktopSessionRequest(fixture.Workspace), initial,
                                           McpHostEntryFixture.InitialTool, "first request", "desktop first response", token);
        var initialRequestCount = initial.Exchanges.Count;
        Assert.That(model.Requests[1].Body, Does.Contain("echo:"));

        await fixture.SaveConfigAsync(model, current, McpHostEntryFixture.CurrentTool, token, "fixture");
        McpHostEntryFixture.ScriptTurn(model, McpHostEntryFixture.CurrentTool, "call_current", "desktop resumed response");
        var resumedId = await RunTurnAsync(factory, new DesktopSessionRequest(fixture.Workspace, SessionId : sessionId),
                                           current, McpHostEntryFixture.CurrentTool, "continue request",
                                           "desktop resumed response", token);

        Assert.That(resumedId, Is.EqualTo(sessionId));
        Assert.That(initial.Exchanges, Has.Count.EqualTo(initialRequestCount));
        Assert.That(model.Requests, Has.Count.EqualTo(4));
        Assert.That(model.Requests[2].Body, Does.Contain("desktop first response"));
        Assert.That(model.Requests[3].Body, Does.Contain("tool failed on purpose"));
        AssertModelSchema(model.Requests[0], McpHostEntryFixture.InitialTool);
        AssertModelSchema(model.Requests[2], McpHostEntryFixture.CurrentTool);

        // 读回 Runtime 写入的历史，由正常工具卡投影处理，包含失败和恢复后的来源。
        var history = await new SessionHistoryReader().ReadPageAsync(fixture.SessionStore, sessionId, 50, null, token);
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, factory, fixture.Workspace, sessionId);
        foreach (var item in history.Items) page.ApplyHistory(item);
        var cards = page.Items.OfType<ProcessGroupItemViewModel>()
                        .SelectMany(group => group.Items.OfType<ToolActivityItemViewModel>()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(cards.Select(card => card.Title),
                        Is.EqualTo(new[] { "MCP · \"reference\" / \"old-tool\"", "MCP · \"reference\" / \"current-tool\"" }));
            Assert.That(cards.Select(card => card.Status),
                        Is.EqualTo(new[] { ToolActivityStatus.Succeeded, ToolActivityStatus.Failed }));
            Assert.That(cards[1].ShowStatusText, Is.True);
            Assert.That(cards[1].ResultText, Does.Contain("tool failed on purpose"));
        });
    }

    [Test]
    public async Task PreparationRefusalKeepsRedactedSourceInLiveAndReopenedCards()
    {
        const string preparationError = "arguments were not a JSON object";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpHostEntryFixture();
        using var model = new MockSseServer();
        var originalName = "lookup-" + McpHostEntryFixture.FakeKey;
        await using var mcp = McpHostEntryFixture.CreateMcpServer(originalName);
        model.Start();
        mcp.Start();
        await fixture.SaveConfigAsync(model, mcp, originalName, token, "fixture");
        var toolName = McpHostEntryFixture.ModelToolName(originalName);
        var scripted = new PreparationFailureModel(toolName);
        var factory = new DesktopSessionFactory((_, _) => scripted, new Credentials(), fixture.UserConfigPath);
        var liveHistory = new List<SessionHistoryItem>();
        var approvals = 0;
        string sessionId;
        await using (var session = await factory.OpenAsync(new DesktopSessionRequest(fixture.Workspace), update =>
        {
            if (update.History is { Kind: SessionHistoryKind.Tool } item) liveHistory.Add(item);
            return ValueTask.CompletedTask;
        }, approval =>
        {
            if (approval is not null) approvals++;
            return ValueTask.CompletedTask;
        }, token))
        {
            sessionId = session.Id;
            var result = (await session.SubmitAsync("look up a test value", token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        }

        Assert.That(approvals, Is.Zero);
        Assert.That(mcp.ToolsCalls, Is.Empty);
        Assert.That(mcp.Exchanges.Count(item => item.RpcMethod == "tools/list"), Is.EqualTo(1));
        Assert.That(model.Requests, Is.Empty);
        Assert.That(scripted.Requests, Has.Count.EqualTo(2));
        var definition = scripted.Requests[0].Tools!.Single(tool => tool.Name == toolName);
        Assert.That(definition.Parameters["properties"]?["query"]?["type"]?.GetValue<string>(), Is.EqualTo("string"));
        var resultMessage = scripted.Requests[1].Messages.Single(message => message.Role == ChatRole.Tool);
        Assert.That(resultMessage.Content, Does.Contain(preparationError));
        var page = await new SessionHistoryReader().ReadPageAsync(fixture.SessionStore, sessionId, 50, null, token);
        var restoredItem = page.Items.Single(item => item.Kind == SessionHistoryKind.Tool);

        await using var manager = new DesktopSessionManager();
        var live = new SessionViewModel(manager, factory, fixture.Workspace, sessionId);
        var reopened = new SessionViewModel(manager, new DesktopSessionFactory(), fixture.Workspace, sessionId);
        foreach (var (surface, item) in new[] { (live, liveHistory.Single()), (reopened, restoredItem) })
        {
            surface.ApplyHistory(item);
            var card = surface.Items.OfType<ProcessGroupItemViewModel>().Single()
                              .Items.OfType<ToolActivityItemViewModel>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(item.McpServerId, Is.EqualTo("reference"));
                Assert.That(item.McpOriginalToolName, Is.EqualTo("lookup-[REDACTED]"));
                Assert.That(item.PreparationError, Does.Contain(preparationError));
                Assert.That(card.Title, Is.EqualTo("MCP · \"reference\" / \"lookup-[REDACTED]\""));
                Assert.That(card.Status, Is.EqualTo(ToolActivityStatus.NotStarted));
                Assert.That(card.ErrorReason, Does.Contain(preparationError));
            });
        }
    }

    [Test]
    public void CardSourceUsesOnlyTheQuotedIdentitiesAndRedactsBeforeRendering()
    {
        var originalTool = "fake-secret\" -> other\nline";
        var summary = $"mcp call: server \"reference\" tool {McpResultFormatter.Quote(originalTool)} -> " +
                      "https://example.invalid/internal arguments: {\"query\":\"private argument\"}";
        var source = ToolCallText.GetMcpSourceTitle(summary, text => text.Replace("fake-secret", "[redacted]", StringComparison.Ordinal));
        Assert.That(source, Is.EqualTo($"MCP · \"reference\" / {McpResultFormatter.Quote(originalTool.Replace("fake-secret", "[redacted]"))}"));
        Assert.That(ToolCallText.GetMcpSourceTitle("legacy summary", text => text), Is.Null);
    }

    private static async Task<string> RunTurnAsync(DesktopSessionFactory factory, DesktopSessionRequest request,
                                                   McpLoopbackTestServer mcp, string originalName, string userInput,
                                                   string expectedAnswer, CancellationToken cancellationToken)
    {
        var waiting = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var session = await factory.OpenAsync(request, _ => ValueTask.CompletedTask, approval =>
        {
            if (approval is not null) waiting.TrySetResult(approval);
            return ValueTask.CompletedTask;
        }, cancellationToken);
        Assert.That(mcp.Exchanges, Is.Empty, "Opening a session must not discover tools.");
        var run = session.SubmitAsync(userInput, cancellationToken);
        var completed = await Task.WhenAny(waiting.Task, run).WaitAsync(cancellationToken);
        Assert.That(completed, Is.SameAs(waiting.Task), "The MCP call must wait for human approval.");
        var approvalRequest = await waiting.Task;
        Assert.Multiple(() =>
        {
            Assert.That(approvalRequest.IsExternalCall, Is.True);
            Assert.That(approvalRequest.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            Assert.That(approvalRequest.Summary, Does.Contain(originalName).And.Contain("offline query"));
            Assert.That(approvalRequest.TargetPaths, Is.EqualTo(new[] { mcp.Endpoint }));
            Assert.That(mcp.Exchanges.Count(item => item.RpcMethod is "server/discover" or "initialize"), Is.EqualTo(1));
            Assert.That(mcp.ToolsCalls, Is.Empty);
        });
        Assert.That(session.Approvals.Respond(approvalRequest.Id, ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.True);
        var result = (await run.WaitAsync(cancellationToken)).Result!;
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(result.FinalMessage, Is.EqualTo(expectedAnswer));
            Assert.That(mcp.ToolsCalls.Select(call => call.ToolName), Is.EqualTo(new[] { originalName }));
        });
        return session.Id;
    }

    private static void AssertModelSchema(MockSseServer.ReceivedRequest request, string originalName)
    {
        var schema = McpHostEntryFixture.GetModelToolSchema(request, originalName);
        Assert.That(schema["properties"]?["query"]?["type"]?.GetValue<string>(), Is.EqualTo("string"));
        Assert.That(schema["required"]?[0]?.GetValue<string>(), Is.EqualTo("query"));
    }

    private sealed class PreparationFailureModel(string toolName) : IChatCompletionClient
    {
        public List<ChatCompletionRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add(request);
            if (Requests.Count == 1)
            {
                // 参数是无凭据的合法 JSON，由已登记的 MCP 工具在 Prepare 中拒绝非对象形态。
                yield return new ChatStreamEvent
                {
                    Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "call_blocked",
                    ToolCallFunctionName = toolName, ToolCallArgumentsDelta = "[]"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }

            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "nothing was sent" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool IsSupported => true;
        public string? Read(string targetName) => targetName == "fixture" ? McpHostEntryFixture.FakeKey : null;
        public void Save(string targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
