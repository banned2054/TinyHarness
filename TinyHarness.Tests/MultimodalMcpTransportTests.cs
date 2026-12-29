using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed class MultimodalMcpTransportTests
{
    [TestCase(8192, 1)]
    [TestCase(8193, 0)]
    public async Task OrdinaryMcpStillUsesTheEightKiBLogicalArgumentLimit(int size, int calls)
    {
        using var fixture = new McpProviderFixture();
        await using var receiver = new McpImageReceiver();
        var token = TestContext.CurrentContext.CancellationToken;
        await receiver.AddAsync(fixture, "ordinary", false, false, token);
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        var model = new FakeChatClient();
        var approver = new McpApprover();
        const string prefix = "{\"query\":\"";
        const string suffix = "\"}";
        var arguments = prefix + new string('a', size - prefix.Length - suffix.Length) + suffix;
        model.Enqueue(FakeChatClient.ToolCall("mcp_reference_observe", arguments, "ordinary-limit"));
        model.Enqueue(FakeChatClient.Text("Done."));
        var identity = new SessionModelIdentity("test-model", "http://127.0.0.1/v1", ChatApiKind.ChatCompletions);
        using var host = new ChatSessionHost(fixture.Workspace.Root, identity, McpDispatch.Options(), model,
                                             new ToolRegistry([]), "system", fixture.Engine, approver,
                                             sessionWriterFactory: id => store.CreateWriter(id),
                                             mcpTools: fixture.CreateProvider());
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = await host.SubmitTurnAsync("ordinary request", token);
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods, Does.Contain("tools/list"));
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(calls), run.Result?.Error);
        Assert.That(receiver.QueryBytes, Is.EqualTo(calls == 1 ? size : (int?)null));
        Assert.That(approver.Requests, Has.Count.EqualTo(calls));
        Assert.That(run.Result!.ToolExecutions, Is.EqualTo(calls));
        Assert.That(model.Requests, Is.EqualTo(2));
        var log = await MultimodalMcpSessionTests.ReadLogAsync(store, host, token);
        if (calls == 1)
        {
            Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain("offline image observation"));
            Assert.That(log, Does.Contain("offline image observation"));
        }
        else
        {
            Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain("8192"));
            Assert.That(log, Does.Contain("8192").And.Not.Contain("offline image observation"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DiscoveryAloneDoesNotDispatch(bool stdio)
    {
        using var fixture = new McpProviderFixture();
        await using var receiver = new McpImageReceiver();
        var token = TestContext.CurrentContext.CancellationToken;
        await receiver.AddAsync(fixture, "images-v1", stdio, false, token);
        await using var discovered = await fixture.CreateProvider().CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(5),
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true),
            ApproveStdioStartAsync = (_, _) => Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation))
        }, token);
        Assert.That(discovered.Tools, Has.Count.EqualTo(1), fixture.Sink.Text);
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "tools/list"), Is.EqualTo(1));
        Assert.That(methods.Count(method => method == "start"), Is.EqualTo(stdio ? 1 : 0));
        Assert.That(methods, Does.Not.Contain("tools/call"));
    }
}
