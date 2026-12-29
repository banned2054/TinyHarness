using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalMcpSessionTests
{
    [TestCase("only", false)]
    [TestCase("mixed", true)]
    [TestCase("separate", true)]
    [TestCase("structured-secret", false)]
    [TestCase("structured-evidence", true)]
    [TestCase("truncated", false)]
    public Task PreReadCredentialEchoRequiresVisibleEvidence(string scenario, bool readable) =>
        CheckCredentialEchoAsync(scenario, readable, true);

    [Test]
    public Task SplitCredentialEchoNeverReachesHistoryOrModel([Values] bool preRead) =>
        CheckCredentialEchoAsync("split", false, preRead);

    private static async Task CheckCredentialEchoAsync(string scenario, bool readable, bool preRead)
    {
        const string variable = "MCP_IMAGE_SYNTHETIC_TOKEN";
        const string secret = "synthetic-echo-only-729";
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        var token = TestContext.CurrentContext.CancellationToken;
        fixture.Environment[variable] = secret;
        var server = fixture.AddServer("https://images.invalid/mcp", "reference", "observe");
        fixture.Source.Set(server with { BearerTokenEnvironmentVariable = variable });
        var wire = new ImageCredentialWire(scenario);
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source,
                                           environmentVariableReader: name => fixture.Environment.GetValueOrDefault(name),
                                           diagnostics: fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => wire
        };
        var input = Input("image-v1");
        var model = Model(input, preRead);
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity, Options(), model, new ToolRegistry([]),
                                             "system", fixture.Engine, new McpApprover(), mcpTools: provider,
                                             sessionWriterFactory: id => store.CreateWriter(id));
        host.ConfigureImageAssistance(Config(fixture, "image-v1", preRead), null);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = (await host.SubmitTurnAsync(input, token)).Result!;
        Assert.That(wire.Calls, Is.EqualTo(1), run.Error);
        var saved = await store.ReadAsync(host.Session.Id, token);
        var restored = SessionResume.Restore(saved, fixture.Workspace.Root, "system");
        var observation = saved.ImageObservations.Last();
        var log = await ReadLogAsync(store, host, token);
        var view = restored.Context.BuildRequestView(null);
        var sent = string.Join("", model.RequestLog.SelectMany(request => request.Messages).Select(message => message.Content));
        foreach (var fragment in new[] { secret[..(secret.Length / 2)], secret[(secret.Length / 2)..] })
        {
            Assert.That(log, Does.Not.Contain(fragment));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(fragment));
            Assert.That(sent, Does.Not.Contain(fragment));
            Assert.That(string.Join("", view.Select(message => message.Content)), Does.Not.Contain(fragment));
        }
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(observation.Status, Is.EqualTo(readable ? ImageObservationStatus.Completed : ImageObservationStatus.Failed));
        Assert.That(run.Status, Is.EqualTo(preRead && !readable ? AgentStatus.Failed : AgentStatus.Completed));
        Assert.That(model.Requests, Is.EqualTo(!preRead ? 2 : readable ? 1 : 0));
        var replay = view.Select(message => message.ProjectedImageObservation);
        if (!readable)
        {
            Assert.That(observation.Output, Does.Contain("no readable observation"));
            if (!preRead) Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain("no readable observation"));
            Assert.That(replay, Is.All.Null);
            return;
        }

        Assert.That(observation.Output, Does.Contain("[redacted]").And.Contain("blue button"));
        Assert.That(string.Join("", replay), Does.Contain("blue button").And.Not.Contain(secret));
        Assert.That(sent, Does.Contain("blue button").And.Not.Contain(secret));
    }

    private sealed class ImageCredentialWire(string scenario) : DelegatingHandler
    {
        internal int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!;
            var result = message["method"]!.GetValue<string>() switch
            {
                "server/discover" => McpRpcReply.Discovery,
                "tools/list" => """{"tools":[{"name":"observe","inputSchema":""" + McpImageReceiver.SingleSchema +
                                """}],"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" => Reply(request.Headers.Authorization!.Parameter!),
                _ => throw new InvalidDataException("Unexpected MCP method.")
            };
            return McpRpcReply.Success(message, result);
        }

        private string Reply(string secret)
        {
            Calls++;
            if (scenario == "separate")
                return $$"""{"content":[{"type":"text","text":"{{secret}}"},{"type":"text","text":"blue button"}]}""";
            if (scenario == "split")
            {
                var middle = secret.Length / 2;
                return $$"""{"content":[{"type":"text","text":"{{secret[..middle]}}"},{"type":"text","text":"{{secret[middle..]}}"}]}""";
            }
            var text = scenario switch
            {
                "mixed" => secret + " blue button",
                "truncated" => string.Concat(Enumerable.Repeat(secret + " ", 500)) + "blue button",
                _ => secret
            };
            var result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }) };
            if (scenario.StartsWith("structured-", StringComparison.Ordinal))
                result["structuredContent"] = new JsonObject { ["detail"] = scenario == "structured-secret" ? secret : "blue button" };
            return result.ToJsonString();
        }
    }
}
