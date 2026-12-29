using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.RuntimeTempSlotTestHost;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed class McpExternalToolSettlementTests
{
    private const string ServerPayload = "private-malformed-result-payload";

    [TestCase(true)]
    [TestCase(false)]
    public async Task InvalidSdkResult_StopsTheBatchOnlyWhenTheCallWasSent(bool approve)
    {
        using var fixture = new McpProviderFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var config = fixture.AddServer("https://mcp.example.invalid/mcp", "reference", "search");
        var provider = fixture.CreateProvider();
        await using var tools = new McpRunToolSet(provider, "settlement", TimeSpan.FromSeconds(10), null);
        var server = new MalformedResultServer();
        var guard = new SingleDispatchClientTransport(server);
        var connection = new McpServerConnection
        {
            ServerId = config.Id, Endpoint = new Uri(config.Url!), Guard = guard, Diagnostics = fixture.Sink,
            Client = await McpClient.CreateAsync(guard, cancellationToken : token),
            Credentials = new McpCredentialFilter(ServerPayload)
        };
        tools.Add(connection);
        var tool = new McpExternalTool(provider, tools, new McpToolRegistration
        {
            ServerId = config.Id, Endpoint = connection.Endpoint, Connection = connection,
            OriginalToolName = "search", ToolName = "mcp_reference_search", Description = "search",
            Schema = JsonNode.Parse("""{"type":"object"}""")!.AsObject(),
            ConfigFingerprint = McpFingerprint.Of(McpToolProvider.ConfigIdentity(config)), CatalogFingerprint = "fixture"
        });
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCalls(tool.Definition.Name, approve ? 2 : 1, "settlement"));
        model.Enqueue(FakeChatClient.Text("completed"));
        var approver = new McpApprover(_ => approve ? ApprovalResolution.Granted(GrantScope.SingleOperation)
                                                   : ApprovalResolution.Denied("denied by test"));
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity, McpDispatch.Options(), model,
                                             new ToolRegistry([tool]), "system", fixture.Engine, approver);

        var result = TestAssert.NotNull((await host.SubmitTurnAsync("run", token)).Result);

        Assert.That(server.Calls, Is.EqualTo(approve ? 1 : 0));
        Assert.That(host.InspectionPending, Is.EqualTo(approve));
        Assert.That(result.ToolCalls!.Select(call => call.State),
                    Is.EqualTo(approve
                                   ? new[] { ToolCallExecutionState.UnknownResult, ToolCallExecutionState.KnownNotStarted }
                                   : new[] { ToolCallExecutionState.KnownNotStarted }));
        Assert.That(model.Requests, Is.EqualTo(approve ? 1 : 2));
        Assert.That(fixture.Sink.Text, Does.Not.Contain(ServerPayload));
        if (approve) Assert.That(fixture.Sink.Text, Does.Contain("unknown result (InvalidDataException)"));
    }

    [Test]
    [Platform("Win")]
    public async Task Audit_KeepsTheEarlierHttpPolicyAndRecordsTheRegisteredStdioPolicy()
    {
        using var fixture = new McpProviderFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var http = new McpLoopbackTestServer(new McpServerScript
        {
            Tools = { new McpToolScript { Name = "search", Behavior = McpToolBehavior.IsError } }
        });
        http.Start();
        fixture.AddServer(http.Endpoint, "reference", "search");
        using var store = await V3TestSessionStore.CreateAsync(token);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("mcp_reference_search", "{}", "http_call"));
        model.Enqueue(FakeChatClient.Text("the server returned a tool error"));
        model.Enqueue(FakeChatClient.ToolCall("mcp_local_echo", "{}", "local_call"));
        model.Enqueue(FakeChatClient.Text("the local call finished"));
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity, McpDispatch.Options(), model,
                                             new ToolRegistry([]), "system", fixture.Engine, new McpApprover(),
                                             sessionWriterFactory : id => store.CreateWriter(id),
                                             mcpTools : fixture.CreateProvider())
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        };

        var first = TestAssert.NotNull((await host.SubmitTurnAsync("use HTTP", token)).Result);
        Assert.That(first.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(http.ToolsCalls, Has.Count.EqualTo(1));
        Assert.That(McpDispatch.ToolMessage(model.RequestLog[1].Messages), Does.Contain("the server reported an error (isError)"));
        Assert.That(host.InspectionPending, Is.False);

        fixture.Source.Set(new McpServerSettings
        {
            Id = "local", Enabled = true, Transport = McpTransportKind.Stdio, AllowedTools = ["echo"],
            Stdio = new McpStdioSettings
            {
                Command = Path.ChangeExtension(typeof(PersistentCommandRuleTestCommand).Assembly.Location, ".exe"),
                Arguments = ["mcp-stdio-fixture", "protocol", fixture.Workspace.Root, "audit"],
                WorkingDirectory = fixture.Workspace.Root, Backend = ProcessExecutionBackendKind.Host, EnvironmentAllowlist = []
            }
        });
        var second = TestAssert.NotNull((await host.SubmitTurnAsync("use stdio", token)).Result);
        Assert.That(second.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult), fixture.Sink.Text);
        Assert.That(model.RequestLog[3].Messages.Last(message => message.Role == ChatRole.Tool).Content,
                    Does.Contain("offline response"));
        var sessionId = host.Session.Id;
        host.Dispose();

        store.AssertNoLegacyArtifacts();
        await using var connection = await store.OpenConnectionAsync(token);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.call_id, e.event_kind, json_extract(e.payload_json, '$.executionPolicy'),
                   json_extract(e.payload_json, '$.succeeded')
            FROM tool_call_event e JOIN tool_call c USING (session_id, run_id, invocation_id)
            WHERE e.session_id = $sid AND e.event_kind IN ('Prepared', 'Authorized', 'ConfirmedResult')
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var records = new List<(string CallId, string Kind, string ExecutionPolicy, string? Succeeded)>();
        while (await reader.ReadAsync(token))
            records.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2),
                         reader.IsDBNull(3) ? null : reader.GetString(3)));

        foreach (var (callId, transport, succeeded) in new[] { ("http_call", "streamable-http", false), ("local_call", "stdio", true) })
        {
            var callRecords = records.Where(record => record.CallId == callId).ToArray();
            Assert.That(callRecords.Select(record => record.Kind), Is.EquivalentTo(new[] { "Prepared", "Authorized", "ConfirmedResult" }));
            Assert.That(callRecords.Select(record => record.ExecutionPolicy), Has.All.StartsWith($"transport={transport};"));
            Assert.That(callRecords.Single(record => record.Kind == "ConfirmedResult").Succeeded, Is.EqualTo(succeeded ? "true" : "false"));
        }
    }

    private static SessionModelIdentity Identity => new("test-model", "https://model.example.invalid/v1", ChatApiKind.ChatCompletions);

    private sealed class MalformedResultServer : IClientTransport, ITransport
    {
        private readonly Channel<JsonRpcMessage> _responses = Channel.CreateUnbounded<JsonRpcMessage>();

        public string Name => "malformed-result";
        public string? SessionId => null;
        public ChannelReader<JsonRpcMessage> MessageReader => _responses.Reader;
        internal int Calls { get; private set; }

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<ITransport>(this);
        }

        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (message is not JsonRpcRequest request) return Task.CompletedTask;

            var response = request.Method switch
            {
                "server/discover" =>
                    """{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" =>
                    $$"""{"isError":true,"content":[{"type":"text","text":"{{ServerPayload}}"},null]}""",
                _ => throw new InvalidOperationException($"Unexpected local test request: {request.Method}")
            };
            if (request.Method == "tools/call") Calls++;
            return _responses.Writer.WriteAsync(new JsonRpcResponse { Id = request.Id, Result = JsonNode.Parse(response) },
                                                cancellationToken).AsTask();
        }

        public ValueTask DisposeAsync()
        {
            _responses.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
