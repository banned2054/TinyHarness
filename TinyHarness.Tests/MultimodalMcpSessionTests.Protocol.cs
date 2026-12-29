using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using static TinyHarness.Tests.MultimodalVisionModelTests;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalMcpSessionTests
{
    [TestCase(ChatApiKind.Responses, "duplicate")]
    [TestCase(ChatApiKind.ChatCompletions, "unknown-field")]
    [TestCase(ChatApiKind.ChatCompletions, "duplicate")]
    [TestCase(ChatApiKind.ChatCompletions, "changed-id")]
    [TestCase(ChatApiKind.Responses, "unknown-field")]
    [TestCase(ChatApiKind.Responses, "different-terminal-name")]
    public Task InvalidSdkImageCallRejectsTheWholeRound(ChatApiKind api, string invalid) => CheckRoundAsync(api, invalid);

    [Test]
    public Task ImageCallIdBoundary([Values(ChatApiKind.ChatCompletions, ChatApiKind.Responses)] ChatApiKind api,
                                    [Values(1024, 1025)] int length) =>
        CheckRoundAsync(api, length == 1024 ? null : "long-id", new string('i', length));

    private static async Task CheckRoundAsync(ChatApiKind api, string? invalid, string callId = "call_mcp_wire")
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new McpProviderFixture();
        await using var receiver = new McpImageReceiver();
        await receiver.AddAsync(fixture, "images-v1", false, false, deadline.Token);
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        var input = CreateImages();
        var reference = References(input)[0];
        var arguments = invalid switch
        {
            "duplicate" => $$"""{"attachments":["{{reference}}"],"question":"x","question":"y"}""",
            "unknown-field" => $$"""{"attachments":["{{reference}}"],"question":"x","extra":"forged"}""",
            _ => $$"""{"attachments":["{{reference}}"],"question":"x"}"""
        };
        var streamFault = invalid is "duplicate" or "unknown-field" or "long-id" ? null : invalid;
        var response = MicrosoftAiChatClientMcpTests.ToolRound(api, "inspect_media", arguments, true, streamFault);
        using var wire = new ModelHttpReplay(response.Replace("call_mcp_wire", callId), MicrosoftAiChatClientMcpTests.Answer(api));
        using var http = new HttpClient(wire);
        var model = MicrosoftAiChatClientMcpTests.CreateModel(http, api);
        var sibling = new FakeTool(MicrosoftAiChatClientMcpTests.LocalToolName);
        var approver = new McpApprover();
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity with { ChatApi = api }, Options(), model,
                                             new ToolRegistry([sibling]), "system", fixture.Engine, approver,
                                             sessionWriterFactory: id => store.CreateWriter(id),
                                             mcpTools: fixture.CreateProvider());
        host.ConfigureImageAssistance(Config(fixture, "images-v1", false), null);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, deadline.Token);
        var run = (await host.SubmitTurnAsync(input, deadline.Token)).Result!;
        var snapshot = await store.ReadAsync(host.Session.Id, deadline.Token);
        var restored = SessionResume.Restore(snapshot, fixture.Workspace.Root, "system");
        var log = await ReadLogAsync(store, host, deadline.Token);
        var methods = await receiver.MethodsAsync(deadline.Token);
        Assert.That(restored.NeedsInspection, Is.Null);
        if (invalid is null)
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed), run.Error);
            Assert.That(sibling.ExecuteCount, Is.EqualTo(1));
            Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(1));
            Assert.That(snapshot.ImageObservations.Last().ToolCallId, Is.EqualTo(callId));
            return;
        }
        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Error, Does.Contain(invalid switch
            {
                "duplicate" => "duplicate JSON key",
                "long-id" => "observation storage limit",
                "unknown-field" => "Unknown or invalid inspect_media argument",
                "changed-id" => "changed the tool call identity",
                _ => "without a matching, validated output_item.done"
            }));
            Assert.That(sibling.ExecuteCount, Is.Zero);
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(methods, Does.Not.Contain("tools/call"));
            Assert.That(wire.Requests, Has.Count.EqualTo(1));
            Assert.That(methods, Does.Contain("tools/list"));
            Assert.That(run.ToolExecutions, Is.Zero);
            Assert.That(log, Does.Not.Contain(callId).And.Not.Contain("call_local_wire"));
            Assert.That(restored.Context.Messages.Any(message => message.ToolCalls?.Count > 0 || message.Role == ChatRole.Tool), Is.False);
        });
    }
}
