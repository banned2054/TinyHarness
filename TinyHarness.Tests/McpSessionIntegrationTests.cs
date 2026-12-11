using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.RuntimeTempSlotTestHost;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         ChatSessionHost 与外部 MCP 工具的集成测试：两种模型协议下的完整主循环闭环（真实 SDK 客户端
///         经本机 SSE 测试服务）、工具合并规则、发现门控、逐 Run 重发现与释放，以及未知结果触发待检查。
///     </para>
///     <para>
///         Integration tests for ChatSessionHost with external MCP tools: the full loop closure under both model
///         protocols (the real SDK client against a loopback SSE test server), tool merge rules, discovery gating,
///         per-run rediscovery and release, and an unknown result latching NeedsInspection.
///     </para>
/// </summary>
public class McpSessionIntegrationTests
{
    private const string Model    = "test-model";
    private const string ToolName = "mcp_reference_search";

    private const string SearchSchema =
        """{"type":"object","properties":{"query":{"type":"string","description":"The documentation query to search for."}},"required":["query"]}""";

    private static AgentOptions Options(bool workItems = false) => new()
    {
        Model                     = Model,
        MaxAgentSteps             = 5,
        DefaultToolTimeoutSeconds = 30,
        EnableWorkItems           = workItems
    };

    private static SessionModelIdentity Identity(ChatApiKind api) => new(Model, "https://model.example.invalid/v1", api);

    private static McpServerScript Script(McpToolBehavior behavior = McpToolBehavior.Echo) => new()
    {
        Tools =
        {
            new McpToolScript { Name = "search", Behavior = behavior, Schema = JsonNode.Parse(SearchSchema)! }
        }
    };

    private static int Handshakes(McpLoopbackTestServer server) =>
        server.Exchanges.Count(exchange => exchange.RpcMethod is "server/discover" or "initialize");

    // ---- 模型侧 SSE 夹具 -------------------------------------------------------

    private static string Chunk(string deltaJson, string? finishReason = null)
    {
        var finish = finishReason is null ? "null" : $"\"{finishReason}\"";
        return "data: {\"id\":\"chatcmpl-mock\",\"object\":\"chat.completion.chunk\",\"created\":1700000000," +
               $"\"model\":\"mock\",\"choices\":[{{\"index\":0,\"delta\":{deltaJson},\"finish_reason\":{finish}}}]}}\n\n";
    }

    private static string ChatCompletionsRound(string toolName, string arguments) => string.Concat(
        Chunk("""{"role":"assistant","content":""}"""),
        Chunk($"{{\"tool_calls\":[{{\"index\":0,\"id\":\"call_mcp_1\",\"type\":\"function\"," +
              $"\"function\":{{\"name\":{JsonSerializer.Serialize(toolName)},\"arguments\":\"\"}}}}]}}"),
        Chunk($"{{\"tool_calls\":[{{\"index\":0,\"function\":{{\"arguments\":{JsonSerializer.Serialize(arguments)}}}}}]}}"),
        Chunk("{}", "tool_calls"),
        "data: [DONE]\n\n");

    private static string ChatCompletionsText(string text) => string.Concat(
        Chunk("""{"role":"assistant","content":""}"""),
        Chunk($"{{\"content\":{JsonSerializer.Serialize(text)}}}"),
        Chunk("{}", "stop"),
        "data: [DONE]\n\n");

    private static string Event(string type, JsonObject body)
    {
        body["type"] = type;
        return $"event: {type}\ndata: {body.ToJsonString()}\n\n";
    }

    private static JsonObject Response(string id) =>
        JsonNode.Parse(
            $$"""{"id":"{{id}}","object":"response","created_at":1,"status":"in_progress","model":"mock","output":[],"store":false}""")!
           .AsObject();

    private static string ResponsesRound(string toolName, string arguments, bool includeTerminalItem = false)
    {
        var builder = new StringBuilder();
        builder.Append(Event("response.created",
                             new JsonObject { ["sequence_number"] = 0, ["response"] = Response("resp_1") }));
        var item = new JsonObject
        {
            ["type"] = "function_call", ["id"] = "fc_0", ["call_id"] = "call_mcp_1",
            ["name"] = toolName, ["arguments"] = "", ["status"] = "in_progress"
        };
        builder.Append(Event("response.output_item.added",
                             new JsonObject { ["sequence_number"] = 1, ["output_index"] = 0, ["item"] = item.DeepClone() }));
        builder.Append(Event("response.function_call_arguments.delta",
                             new JsonObject { ["sequence_number"] = 2, ["item_id"] = "fc_0", ["output_index"] = 0, ["delta"] = arguments }));
        item["arguments"] = arguments;
        item["status"]    = "completed";
        builder.Append(Event("response.output_item.done",
                             new JsonObject { ["sequence_number"] = 3, ["output_index"] = 0, ["item"] = item }));
        var response = Response("resp_1");
        response["status"] = "completed";
        response["usage"]  = JsonNode.Parse("""{"input_tokens":9,"output_tokens":5,"total_tokens":14}""");
        if (includeTerminalItem) response["output"] = new JsonArray(item.DeepClone());
        builder.Append(Event("response.completed", new JsonObject { ["sequence_number"] = 4, ["response"] = response }));
        return builder.ToString();
    }

    private static string ResponsesText(string text)
    {
        var builder = new StringBuilder();
        builder.Append(Event("response.created",
                             new JsonObject { ["sequence_number"] = 0, ["response"] = Response("resp_2") }));
        builder.Append(Event("response.output_text.delta",
                             new JsonObject
                             {
                                 ["sequence_number"] = 1, ["item_id"] = "msg_1", ["output_index"] = 0,
                                 ["content_index"] = 0, ["delta"] = text
                             }));
        var response = Response("resp_2");
        response["status"] = "completed";
        response["usage"]  = JsonNode.Parse("""{"input_tokens":9,"output_tokens":5,"total_tokens":14}""");
        builder.Append(Event("response.completed", new JsonObject { ["sequence_number"] = 2, ["response"] = response }));
        return builder.ToString();
    }

    private static string Round(ChatApiKind api, string toolName, string arguments) =>
        api == ChatApiKind.ChatCompletions
            ? ChatCompletionsRound(toolName, arguments)
            : ResponsesRound(toolName, arguments, includeTerminalItem: true);

    private static string Text(ChatApiKind api, string text) =>
        api == ChatApiKind.ChatCompletions ? ChatCompletionsText(text) : ResponsesText(text);

    [TestCase("unready", 0)]
    [TestCase("sandbox", 0)]
    [TestCase("host-credential", 0)]
    [TestCase("http-bearer-alias", 0)]
    [TestCase("model-profile-alias", 0)]
    [TestCase("denied", 1)]
    [TestCase("changed-config", 1)]
    [TestCase("changed-permissions", 1)]
    [TestCase("changed-workspace", 1)]
    [TestCase("lost-readiness", 1)]
    [TestCase("amended", 1)]
    [Platform("Win")]
    public async Task StdioLaunchGate_RefusesBeforeStartingAndKeepsHttpAvailable(string scenario, int expectedPrompts)
    {
        const string safeName = "TINYHARNESS_TEST_MCP_APPROVED";
        const string bearerName = "TINYHARNESS_TEST_HTTP_BEARER";
        const string modelProfileName = "TINYHARNESS_TEST_OTHER_PROFILE";
        const string protectedValue = "fixture-launch-protected-value";
        using var fixture = new McpProviderFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var amendment = new CancellationTokenSource();
        var local = StdioServer(fixture.Workspace.Root, scenario == "sandbox" ? ProcessExecutionBackendKind.WindowsSandbox : ProcessExecutionBackendKind.Host);
        fixture.AddServer(local);
        var http = fixture.AddServer(new McpServerSettings
        {
            Id = "reference", Enabled = true, Url = "https://reference.invalid/mcp", AllowedTools = ["search"],
            BearerTokenEnvironmentVariable = bearerName
        });
        fixture.Environment[bearerName] = scenario == "http-bearer-alias" ? protectedValue : "fixture-http-only-bearer";
        if (scenario is "http-bearer-alias" or "host-credential" or "model-profile-alias") fixture.Environment[safeName] = protectedValue;
        if (scenario == "model-profile-alias")
        {
            fixture.Environment[modelProfileName] = protectedValue;
            fixture.Source.Set(fixture.Source.Current with
            {
                Settings = fixture.Source.Current.Settings with { ModelCredentialEnvironmentNames = [modelProfileName] }
            });
        }

        var exchanges = new List<CredentialExchange>();
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source,
                                           environmentVariableReader : name => fixture.Environment.GetValueOrDefault(name),
                                           diagnostics : fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => new CredentialMcpWire(exchanges, "empty")
        };
        var prompts = 0;
        var ready = scenario != "unready";
        var marker = Path.Combine(fixture.Workspace.Root, "approved.txt");
        await using var run = await provider.CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            ContainsKnownCredential = scenario == "host-credential" ? text => text.Contains(protectedValue, StringComparison.Ordinal) : null,
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(ready),
            StdioStartInvalidationToken = amendment.Token,
            ApproveStdioStartAsync = (_, _) =>
            {
                prompts++;
                Assert.That(File.Exists(marker), Is.False);
                if (scenario == "changed-config") fixture.Source.Set(local with { Enabled = false }, http);
                if (scenario == "changed-permissions") fixture.Engine.SetApprovalMode(SessionApprovalMode.AIAutoReview);
                if (scenario == "changed-workspace")
                {
                    fixture.Access.SetReadOnly(true);
                    fixture.Access.SetReadOnly(false);
                }
                if (scenario == "lost-readiness") ready = false;
                if (scenario == "amended") amendment.Cancel();
                return Task.FromResult(scenario == "denied" ? ApprovalResolution.Denied("test declined")
                                       : ApprovalResolution.Granted(GrantScope.SingleOperation));
            }
        }, timeout.Token);

        Assert.Multiple(() =>
        {
            Assert.That(prompts, Is.EqualTo(expectedPrompts));
            Assert.That(File.Exists(marker), Is.False);
            Assert.That(run.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(new[] { ToolName }));
            Assert.That(exchanges.Select(exchange => exchange.Method), Does.Contain("tools/list").And.Not.Contain("tools/call"));
            Assert.That(fixture.Sink.Text, Does.Contain("stdio server was skipped").And.Not.Contain(protectedValue));
        });
    }

    [TestCase("disabled")]
    [TestCase("arguments")]
    [TestCase("environment")]
    [Platform("Win")]
    public async Task StdioLaunchRechecksSettingsAfterTheLastReadinessWait(string change)
    {
        using var fixture = new McpProviderFixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var server = fixture.AddServer(StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;
        fixture.Environment["TINYHARNESS_TEST_MCP_APPROVED"] = "approved-value";
        var pending = fixture.CreateProvider().CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            ApproveStdioStartAsync = (_, _) => Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation)),
            EnsureMcpStdioSandboxReadyAsync = async cancellationToken =>
            {
                if (++checks != 1)
                {
                    entered.TrySetResult();
                    await ready.Task.WaitAsync(cancellationToken);
                }

                return true;
            }
        }, token);
        try
        {
            await entered.Task.WaitAsync(token);
            switch (change)
            {
                case "disabled" :
                    fixture.Source.Set(server with { Enabled = false });
                    break;
                case "arguments" :
                    fixture.Source.Set(StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host, "changed"));
                    break;
                case "environment" :
                    fixture.Environment["TINYHARNESS_TEST_MCP_APPROVED"] = "changed-value";
                    break;
            }
        }
        finally
        {
            ready.TrySetResult();
        }

        await using var tools = await pending.WaitAsync(token);
        Assert.That(File.Exists(Path.Combine(fixture.Workspace.Root, "approved.txt")), Is.False);
        Assert.That(tools.Tools, Is.Empty);
        Assert.That(fixture.Sink.Text, Does.Contain("changed after launch approval"));
    }

    [TestCase("disabled")]
    [TestCase("changed")]
    [TestCase("unchanged")]
    [Platform("Win")]
    public async Task LaterHttpDiscoveryRereadsSettingsAfterStdioApproval(string change)
    {
        using var fixture = new McpProviderFixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        var stdio = fixture.AddServer(StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host));
        var http = fixture.AddServer("https://old.invalid/mcp", "reference", "search");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishApproval = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchanges = new List<CredentialExchange>();
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source, diagnostics : fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => new CredentialMcpWire(exchanges, "empty")
        };
        var pending = provider.CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true),
            ApproveStdioStartAsync = async (_, cancellationToken) =>
            {
                entered.TrySetResult();
                await finishApproval.Task.WaitAsync(cancellationToken);
                return ApprovalResolution.Denied("test declined");
            }
        }, token);
        try
        {
            await entered.Task.WaitAsync(token);
            Assert.That(exchanges, Is.Empty);
            if (change == "disabled") fixture.Source.Set(stdio, http with { Enabled = false });
            if (change == "changed") fixture.Source.Set(stdio, http with { Url = "https://new.invalid/mcp" });
        }
        finally
        {
            finishApproval.TrySetResult();
        }

        await using var tools = await pending.WaitAsync(token);
        if (change == "unchanged")
        {
            Assert.That(tools.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(new[] { ToolName }));
            Assert.That(exchanges.Select(exchange => exchange.Host), Is.All.EqualTo("old.invalid"));
        }
        else
        {
            Assert.That(tools.Tools, Is.Empty);
            Assert.That(exchanges, Is.Empty);
            Assert.That(fixture.Sink.Text, Does.Contain("the server was not contacted"));
        }
    }

    [TestCase(".", null, true)]
    [TestCase("mcp", null, true)]
    [TestCase("echo", null, false)]
    [TestCase("local_echo", null, false)]
    [TestCase("regular argument", "single call.", false)]
    [Platform("Win")]
    public async Task LaunchDataIsCheckedOnSourceFieldsAndCredentialsStillProtectComposedText(
        string literal, string? credential, bool registered)
    {
        using var fixture = new McpProviderFixture();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        fixture.AddServer(StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host, literal));
        await using var tools = await fixture.CreateProvider().CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            ContainsKnownCredential = credential is null ? null : text => text.Contains(credential, StringComparison.Ordinal),
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true),
            ApproveStdioStartAsync = (_, _) => Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation))
        }, limit.Token);

        Assert.That(File.Exists(Path.Combine(fixture.Workspace.Root, "approved.txt")), Is.True);
        Assert.That(tools.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(registered ? new[] { "mcp_local_echo" } : []));
        if (!registered) Assert.That(fixture.Sink.Text, Does.Contain("protected credential or launch detail"));
    }

    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [Platform("Win")]
    public async Task ApprovedLocalProcess_PublishesAllowedToolAndStillRequiresCallApproval(ChatApiKind api, bool waitBeforeApproval)
    {
        const string localTool = "mcp_local_echo";
        const string allowedName = "TINYHARNESS_TEST_MCP_APPROVED";
        const string allowedValue = "fixture-approved-environment-value";
        const string literal = "private launch argument & literal quotes";
        const string prompt = "call the approved local tool";
        using var fixture = new McpProviderFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(22));
        var token = timeout.Token;
        var local = StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host, literal);
        fixture.AddServer(local);
        fixture.Environment[allowedName] = allowedValue;
        fixture.Limits = new McpClientLimits { DiscoveryTimeout = TimeSpan.FromSeconds(4) };
        var provider = fixture.CreateProvider();
        var marker = Path.Combine(fixture.Workspace.Root, "approved.txt");
        var prompts = 0;
        var request = new SessionMcpToolRequest
        {
            SessionId = "session", RunId = "run", WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true),
            ApproveStdioStartAsync = async (plan, approvalToken) =>
            {
                prompts++;
                Assert.That(File.Exists(marker), Is.False);
                Assert.That(plan.IsolationDescription, Does.Contain("None"));
                Assert.That(plan.EnvironmentNames, Is.EqualTo(new[] { allowedName }));
                if (waitBeforeApproval) await Task.Delay(TimeSpan.FromMilliseconds(4200), approvalToken);
                return ApprovalResolution.Granted(GrantScope.SingleOperation);
            }
        };
        using var wire = new CredentialModelWire(Round(api, localTool, "{}"), Text(api, "local result received"));
        using var http = new HttpClient(wire);
        using var model = CredentialWireClient(http, api);
        var toolApproval = new McpApprover();
        await using (var run = await provider.CreateAsync(request, token))
        {
            Assert.That(run.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(new[] { localTool }), fixture.Sink.Text);
            var loop = new AgentLoop(model, new ToolRegistry(run.Tools), Options(), fixture.Engine, toolApproval);
            var result = await loop.RunTurnAsync("system prompt", prompt, token);
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
            Assert.That(result.ToolExecutions, Is.EqualTo(1));
        }

        var observed = await File.ReadAllLinesAsync(marker, token);
        var workingDirectory = TestAssert.NotNull(SandboxFinalPathResolver.TryResolveDirectoryIdentity(fixture.Workspace.Root));
        Assert.Multiple(() =>
        {
            Assert.That(prompts, Is.EqualTo(1));
            Assert.That(toolApproval.Requests.Single().RequireHumanApproval, Is.True);
            Assert.That(observed, Is.EqualTo(new[] { allowedValue, "<missing>", workingDirectory.FinalPath, literal }));
            Assert.That(wire.Requests, Has.Count.EqualTo(2));
            Assert.That(wire.Requests[1], Does.Contain("offline response").And.Not.Contain(literal).And.Not.Contain(allowedValue));
            Assert.That(fixture.Sink.Text, Does.Contain("stderr (content withheld)").And.Not.Contain("synthetic-stderr-secret")
                                                      .And.Not.Contain(literal).And.Not.Contain(allowedValue));
        });
    }

    [Test]
    [Platform("Win")]
    public async Task LocalCatalog_IsFilteredAndRediscoveredUnderEachRunApproval()
    {
        using var fixture = new McpProviderFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var local = StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host);
        fixture.AddServer(local with { AllowedTools = ["unlisted"] });
        var provider = fixture.CreateProvider();
        var approvals = 0;
        SessionMcpToolRequest Request(string id) => new()
        {
            SessionId = "session", RunId = id, WorkspaceRoot = fixture.Workspace.Root, ReservedToolNames = [],
            ToolTimeout = TimeSpan.FromSeconds(10),
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true),
            ApproveStdioStartAsync = (_, _) =>
            {
                approvals++;
                return Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
            }
        };

        await using (var first = await provider.CreateAsync(Request("first"), timeout.Token))
        {
            Assert.That(first.Tools, Is.Empty, fixture.Sink.Text);
            Assert.That(File.Exists(Path.Combine(fixture.Workspace.Root, "approved.txt")), Is.True, fixture.Sink.Text);
        }

        fixture.AddServer(local);
        await using var second = await provider.CreateAsync(Request("second"), timeout.Token);
        Assert.That(second.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(new[] { "mcp_local_echo" }), fixture.Sink.Text);
        Assert.That(approvals, Is.EqualTo(2));
    }

    [Test]
    [Platform("Win")]
    public async Task StdioInputRequired_BlocksSdkResendAndStopsTheRemainingBatch()
    {
        const string localTool = "mcp_local_echo";
        using var fixture = new McpProviderFixture();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        fixture.AddServer(StdioServer(fixture.Workspace.Root, ProcessExecutionBackendKind.Host, mode : "protocol-input-required"));
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls(localTool, 2, "stdio"));
        client.Enqueue(FakeChatClient.Text("external tools await inspection"));
        var approver = new McpApprover();
        var api = ChatApiKind.ChatCompletions;
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(api), Options(), client, new ToolRegistry([]),
                                              "system prompt", fixture.Engine, approver, mcpTools : fixture.CreateProvider())
        {
            EnsureMcpStdioSandboxReadyAsync = _ => ValueTask.FromResult(true)
        };

        var first  = await host.SubmitTurnAsync("go", token);
        var second = await host.SubmitTurnAsync("check the session", token);
        var requests = await File.ReadAllLinesAsync(Path.Combine(fixture.Workspace.Root, "tool-requests.txt"), token);

        Assert.Multiple(() =>
        {
            Assert.That(requests, Is.EqualTo(new[] { "echo" }));
            Assert.That(approver.Requests[0].Preparation.Capability, Is.EqualTo("mcp.start"));
            Assert.That(approver.Requests.Count(request => request.Preparation.Capability == "mcp.start"), Is.EqualTo(1));
            Assert.That(approver.Requests.Any(request => request.Preparation.CallId == "stdio_1" && request.RequireHumanApproval), Is.True);
            Assert.That(first.Result!.Status, Is.EqualTo(AgentStatus.Failed), first.Result.Error);
            Assert.That(first.Result.ToolCalls!.Select(record => record.State),
                        Is.EqualTo(new[] { ToolCallExecutionState.UnknownResult, ToolCallExecutionState.KnownNotStarted }));
            Assert.That(fixture.Sink.Text, Does.Contain("input_required; automatic re-send blocked"));
            Assert.That(host.InspectionPending, Is.True);
            Assert.That(second.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(client.RequestLog, Has.Count.EqualTo(2));
            Assert.That(client.RequestLog[1].Tools, Is.Null.Or.Empty);
        });
    }

    private static McpServerSettings StdioServer(
        string directory, ProcessExecutionBackendKind backend, string literal = "local test", string mode = "protocol") => new()
    {
        Id = "local", Enabled = true, Transport = McpTransportKind.Stdio, AllowedTools = ["echo"],
        Stdio = new McpStdioSettings
        {
            Command = Path.ChangeExtension(typeof(PersistentCommandRuleTestCommand).Assembly.Location, ".exe"),
            Arguments = ["mcp-stdio-fixture", mode, directory, literal],
            WorkingDirectory = directory, Backend = backend, EnvironmentAllowlist = ["TINYHARNESS_TEST_MCP_APPROVED"]
        }
    };

    private sealed class CredentialModelWire(params string[] replies) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(replies[Requests.Count - 1], Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed record CredentialExchange(string Host, string Method, string? Authorization);

    private sealed class CredentialMcpWire(List<CredentialExchange> exchanges, string catalogBehavior) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))!;
            var method = message["method"]!.GetValue<string>();
            var host = request.RequestUri!.Host;
            exchanges.Add(new CredentialExchange(host, method, request.Headers.Authorization?.ToString()));
            if (host == "catalog.invalid" && method == "tools/list" && catalogBehavior == "failed")
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            var tools = host != "catalog.invalid" ? $$"""[{"name":"search","inputSchema":{{SearchSchema}} }]"""
                : catalogBehavior == "filtered" ? $$"""[{"name":"unlisted","inputSchema":{{SearchSchema}} }]""" : "[]";
            var result = method switch
            {
                "server/discover" => """
                    {"supportedVersions":["2026-07-28","2025-11-25"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}
                    """,
                "tools/list" => $$"""{"tools":{{tools}},"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" => """{"content":[{"type":"text","text":"unexpected call"}]}""",
                _ => throw new InvalidDataException($"Unexpected MCP method in credential test: {method}.")
            };
            var rpc = $$"""{"jsonrpc":"2.0","id":{{message["id"]!.ToJsonString()}},"result":{{result}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(rpc, Encoding.UTF8, "application/json")
            };
        }
    }

    private static MicrosoftAiChatClient CredentialWireClient(HttpClient http, ChatApiKind api)
    {
        var transport = new HttpClientPipelineTransport(http);
        var endpoint = new Uri(Identity(api).Endpoint);
        var key = new ApiKeyCredential("synthetic-model-key");
        if (api == ChatApiKind.ChatCompletions)
        {
            var chat = new OpenAI.Chat.ChatClient(Model, key, new OpenAI.OpenAIClientOptions
            {
                Endpoint = endpoint, Transport = transport
            });
            return new MicrosoftAiChatClient(Microsoft.Extensions.AI.OpenAIClientExtensions.AsIChatClient(chat), api);
        }

#pragma warning disable OPENAI001
        var responses = new OpenAI.Responses.ResponsesClient(key, new OpenAI.Responses.ResponsesClientOptions
        {
            Endpoint = endpoint, Transport = transport
        });
        return new MicrosoftAiChatClient(Microsoft.Extensions.AI.OpenAIClientExtensions.AsIChatClient(responses, Model), api);
#pragma warning restore OPENAI001
    }

    private sealed class StubMcpToolProvider(params ITool[] tools) : ISessionMcpToolProvider
    {
        public int Calls { get; private set; }

        public IReadOnlyList<string>? ReservedToolNames { get; private set; }

        public StubMcpToolSet? LastSet { get; private set; }

        public Task<ISessionMcpToolSet> CreateAsync(SessionMcpToolRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            ReservedToolNames = request.ReservedToolNames;
            LastSet           = new StubMcpToolSet(tools);
            return Task.FromResult<ISessionMcpToolSet>(LastSet);
        }
    }

    private sealed class StubMcpToolSet(IReadOnlyList<ITool> tools) : ISessionMcpToolSet
    {
        public int Disposals { get; private set; }

        public IReadOnlyList<ITool> Tools { get; } = tools;

        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     <para>统计发现次数与释放次数的真实提供者包装。</para>
    ///     <para>A wrapper around the real provider that counts discoveries and releases.</para>
    /// </summary>
    private sealed class TrackingMcpToolProvider(ISessionMcpToolProvider inner) : ISessionMcpToolProvider
    {
        public int Created { get; private set; }

        public int Disposals { get; private set; }

        public async Task<ISessionMcpToolSet> CreateAsync(SessionMcpToolRequest request, CancellationToken cancellationToken)
        {
            Created++;
            return new TrackedToolSet(await inner.CreateAsync(request, cancellationToken).ConfigureAwait(false), this);
        }

        private sealed class TrackedToolSet(ISessionMcpToolSet inner, TrackingMcpToolProvider owner) : ISessionMcpToolSet
        {
            public IReadOnlyList<ITool> Tools => inner.Tools;

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync().ConfigureAwait(false);
                owner.Disposals++;
            }
        }
    }

    /// <summary>
    ///     <para>从审批显式标记后，暂停下一次配置读取，供测试改变派发状态。</para>
    ///     <para>When armed by approval, suspends the next settings read for dispatch-state changes.</para>
    /// </summary>
    private sealed class SuspendedDispatchRead(IMcpSettingsSource inner) : IMcpSettingsSource
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        internal Task Started => _started.Task;

        internal void Release() => _release.TrySetResult();

        internal Task ArmAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Exchange(ref _armed, 1);
            return Task.CompletedTask;
        }

        public async Task<McpSettingsSnapshot> GetAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _armed, 0) != 0 && _started.TrySetResult())
            {
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return await inner.GetAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task ModelSeesTheRealSchema_TheCallIsApprovedOnce_AndTheResultReachesTheModel(ChatApiKind api)
    {
        await using var mcp = new McpLoopbackTestServer(Script());
        mcp.Start();
        using var model = new MockSseServer();
        model.Start();
        model.EnqueueRaw(Round(api, ToolName, """{"query":"tiny harness"}"""));
        model.EnqueueRaw(Text(api, "The docs say hello."));
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        var approver = new McpApprover();
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(api), Options(),
                                             ModelClientFactory.Create(Model, model.BaseUrl, "test-key", api),
                                             new ToolRegistry([]), "system prompt", fixture.Engine, approver,
                                             mcpTools : fixture.CreateProvider());

        var run = await host.SubmitTurnAsync("search the docs", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.FinalMessage, Is.EqualTo("The docs say hello."));
            // 对端恰好一次 tools/call，参数由模型给出并经审批。
            var call = TestAssert.Single(mcp.ToolsCalls);
            Assert.That(call.ToolName, Is.EqualTo("search"));
            Assert.That(call.ArgumentsJson, Is.EqualTo("""{"query":"tiny harness"}"""));
            // 首个模型请求携带发现得到的真实 schema；后续请求携带工具结果。
            Assert.That(model.Requests, Has.Count.EqualTo(2));
            Assert.That(model.Requests[0].Body, Does.Contain(ToolName).And.Contain("\"query\"")
                                                .And.Contain("The documentation query to search for.")
                                                .And.Contain("\"required\""));
            Assert.That(model.Requests[1].Body, Does.Contain("succeeded.").And.Contain("echo:"));
            var request = TestAssert.Single(approver.Requests);
            Assert.That(request.RequireHumanApproval, Is.True);
            Assert.That(request.Preparation.Summary, Does.Contain("tool \"search\"").And.Contain(mcp.Endpoint));
            Assert.That(run.Result.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        });
    }

    [TestCase(ChatApiKind.ChatCompletions, "empty", false)]
    [TestCase(ChatApiKind.Responses, "empty", false)]
    [TestCase(ChatApiKind.ChatCompletions, "filtered", false)]
    [TestCase(ChatApiKind.Responses, "failed", false)]
    [TestCase(ChatApiKind.ChatCompletions, "empty", true)]
    [TestCase(ChatApiKind.Responses, "empty", true)]
    public async Task KnownCredentialNeverPersistsOrReplaysAfterMcpPreflight(
        ChatApiKind api, string catalogBehavior, bool useHostCredential)
    {
        const string bearer = "protected-other-server-bearer-test-value";
        const string hostCredential = "protected-host-key-test-value";
        const string variable = "TEST_MCP_CATALOG_BEARER";
        var protectedValue = useHostCredential ? hostCredential : bearer;
        var escapedValue = @"\u0070" + protectedValue[1..];
        var arguments = "{\"query\":{\"" + escapedValue + "\":true}}";
        const string usage = """
            data: {"id":"chatcmpl-mock","object":"chat.completion.chunk","created":1700000000,"model":"mock","choices":[],"usage":{"prompt_tokens":9,"completion_tokens":5,"total_tokens":14}}
            """;
        var rejectedReply = api == ChatApiKind.ChatCompletions
            ? ChatCompletionsRound(ToolName, arguments).Replace("data: [DONE]", usage + "\n\ndata: [DONE]", StringComparison.Ordinal)
            : ResponsesRound(ToolName, arguments, includeTerminalItem: true);
        using var wire = new CredentialModelWire(rejectedReply, Text(api, "clean continuation"));
        using var http = new HttpClient(wire);
        using var model = CredentialWireClient(http, api);
        using var fixture = new McpProviderFixture();
        using var store = new TestTempDir();
        fixture.AddServer("https://reference.invalid/mcp", "reference", "search");
        fixture.AddServer(new McpServerSettings
        {
            Id = "catalog", Enabled = true, Url = "https://catalog.invalid/mcp",
            AllowedTools = ["search"], BearerTokenEnvironmentVariable = variable
        });
        var exchanges = new List<CredentialExchange>();
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source,
                                           environmentVariableReader: name => name == variable ? bearer : null,
                                           diagnostics: fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => new CredentialMcpWire(exchanges, catalogBehavior)
        };
        var knownSecrets = useHostCredential ? new Dictionary<string, string> { ["model"] = hostCredential } : null;
        var approver = new McpApprover();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string id;
        using (var host = new ChatSessionHost(fixture.Workspace.Root, Identity(api), Options(), model, new ToolRegistry([]),
                                              "sys", fixture.Engine, approver, knownSecrets: knownSecrets, mcpTools: provider,
                                              sessionWriterFactory: sessionId => new SessionStoreWriter(store.Root, sessionId)))
        {
            id = host.Session.Id;
            var rejected = (await host.SubmitTurnAsync("look up a test value", deadline.Token)).Result!;
            Assert.That(rejected.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(rejected.Error, Does.Contain("credential protected by TinyHarness").And.Not.Contain(protectedValue));
            Assert.That(rejected.InputTokens, Is.EqualTo(9));
            Assert.That(rejected.OutputTokens, Is.EqualTo(5));
            Assert.That(wire.Requests, Has.Count.EqualTo(1));

            var next = (await host.SubmitTurnAsync("continue without the call", deadline.Token)).Result!;
            Assert.That(next.Status, Is.EqualTo(AgentStatus.Completed), next.Error);
            Assert.That(next.FinalMessage, Is.EqualTo("clean continuation"));
            Assert.That(host.PersistenceWarning, Is.Null);
        }

        var journal = await File.ReadAllTextAsync(Path.Combine(store.Root, id + SessionStoreWriter.LogFileSuffix), deadline.Token);
        var catalogRequests = exchanges.Where(exchange => exchange.Host == "catalog.invalid").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(wire.Requests, Has.Count.EqualTo(2));
            Assert.That(wire.Requests[0], Does.Contain(ToolName));
            Assert.That(wire.Requests[1], Does.Not.Contain(protectedValue).And.Not.Contain(escapedValue).And.Not.Contain("call_mcp_1"));
            Assert.That(journal, Does.Contain("model_usage").And.Not.Contain(protectedValue).And.Not.Contain(escapedValue)
                                     .And.Not.Contain("call_mcp_1"));
            Assert.That(catalogRequests.Select(exchange => exchange.Method), Does.Contain("tools/list"));
            Assert.That(catalogRequests.Select(exchange => exchange.Authorization), Is.All.EqualTo("Bearer " + bearer));
            Assert.That(exchanges.Select(exchange => exchange.Method), Does.Not.Contain("tools/call"));
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(fixture.Sink.Text, Does.Not.Contain(protectedValue));
        });
    }

    [Test]
    public async Task AmendmentDuringMcpSettingsReload_DefersTheApprovedRoundAndReachesTheModel()
    {
        const string amendment = "Continue without sending either search.";
        await using var mcp = new McpLoopbackTestServer(Script());
        mcp.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls(ToolName, 2, "stale", """{"query":"stale request"}"""));
        client.Enqueue(FakeChatClient.Text("Continuing without search."));
        var settings = new SuspendedDispatchRead(fixture.Source);
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, settings, diagnostics: fixture.Sink);
        var approver = new McpApprover { OnPrompt = settings.ArmAsync };
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(), client,
                                             new ToolRegistry([]), "system prompt", fixture.Engine, approver, mcpTools: provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var pending = host.SubmitTurnAsync("search the docs", timeout.Token);
        SessionRun run;
        try
        {
            await settings.Started.WaitAsync(timeout.Token).ConfigureAwait(false);
            Assert.That(approver.Requests, Has.Count.EqualTo(2));
            await host.QueueAmendmentAsync(amendment, timeout.Token).ConfigureAwait(false);
            Assert.That(pending.IsCompleted, Is.False);
        }
        finally
        {
            settings.Release();
            run = await pending.ConfigureAwait(false);
        }

        var result = run.Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(client.RequestLog, Has.Count.EqualTo(2));
        var continuation = client.RequestLog[1].Messages;
        var deferred     = continuation.Where(message => message.Role == ChatRole.Tool).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(mcp.ToolsCalls, Is.Empty);
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(result.ToolCalls!.Select(call => call.State),
                        Is.EqualTo(new[] { ToolCallExecutionState.KnownNotStarted, ToolCallExecutionState.KnownNotStarted }));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(deferred.Select(message => message.ToolCallId), Is.EqualTo(new[] { "stale_1", "stale_2" }));
            Assert.That(deferred.All(message => message.Content.Contains("a user amendment invalidated this plan",
                                                                        StringComparison.Ordinal)), Is.True);
            Assert.That(continuation[^1].Role, Is.EqualTo(ChatRole.User));
            Assert.That(continuation[^1].Content, Is.EqualTo(amendment));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RegisteredHostCredentialInArguments_StopsDispatchAndModelReplay(bool registeredDuringApproval)
    {
        const string credential = "protected-host-credential-test-value";
        const string arguments = """{"query":"prefix \u0070rotected-host-credential-test-value suffix"}""";
        using var fixture = new McpProviderFixture();
        fixture.AddServer("https://reference.invalid/mcp", "reference", "search");
        var exchanges = new List<CredentialExchange>();
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source, diagnostics: fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => new CredentialMcpWire(exchanges, "empty")
        };
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(ToolName, arguments));
        client.Enqueue(FakeChatClient.Text("The call was not executed."));

        var knownSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var approver = new McpApprover();
        if (registeredDuringApproval)
            approver.OnPrompt = (_, _) =>
            {
                knownSecrets["model"] = credential;
                return Task.CompletedTask;
            };
        else
            knownSecrets["model"] = credential;

        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(), client,
                                             new ToolRegistry([]), "system prompt", fixture.Engine, approver,
                                             knownSecrets : knownSecrets, mcpTools : provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = await host.SubmitTurnAsync("search the docs", timeout.Token).ConfigureAwait(false);

        Assert.That(client.RequestLog, Has.Count.EqualTo(1), run.Result?.Error);
        Assert.Multiple(() =>
        {
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(approver.Requests, Has.Count.EqualTo(registeredDuringApproval ? 1 : 0));
            Assert.That(exchanges.Select(exchange => exchange.Method), Is.EqualTo(new[] { "server/discover", "tools/list" }));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(run.Result?.Error, Does.Contain("the arguments contain a credential protected by TinyHarness")
                                              .And.Not.Contain(credential).And.Not.Contain(arguments));
            if (registeredDuringApproval) Assert.That(fixture.Sink.Text, Does.Contain("not sent"));
            Assert.That(fixture.Sink.Diagnostics.Select(item => item.Kind), Does.Not.Contain(McpDiagnosticKind.Dispatch));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(credential));
        });
    }

    [TestCase(ChatApiKind.ChatCompletions, "disabled", true)]
    [TestCase(ChatApiKind.Responses, "empty-catalog", true)]
    [TestCase(ChatApiKind.Responses, "disabled", false)]
    [TestCase(ChatApiKind.ChatCompletions, "ordinary", false)]
    [TestCase(ChatApiKind.ChatCompletions, "legacy", true)]
    [TestCase(ChatApiKind.ChatCompletions, "legacy", false)]
    public async Task ReopenedToolHistoryChecksNewCredentialsWithoutItsOriginalCatalog(
        ChatApiKind api, string scenario, bool blocked)
    {
        const string systemPrompt = "system prompt";
        const string protectedValue = "late-registered-key-test-value";
        const string arguments = """{"query":"prefix \u006cate-registered-key-test-value suffix"}""";
        using var fixture = new McpProviderFixture();
        using var store = new TestTempDir();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var server = fixture.AddServer("https://reference.invalid/mcp", "reference", "search");
        var exchanges = new List<CredentialExchange>();
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source,
                                           environmentVariableReader : name => fixture.Environment.GetValueOrDefault(name))
        {
            AdditionalHttpHandlerFactory = () => new CredentialMcpWire(exchanges, "empty")
        };
        var initialTools = new ToolRegistry(scenario == "ordinary" ? [new FakeTool(ToolName, summary : "local lookup")] : []);
        var approver = new McpApprover();

        string sessionId;
        using (var initialWire = new CredentialModelWire(Round(api, ToolName, arguments), Text(api, "first answer")))
        using (var initialHttp = new HttpClient(initialWire))
        using (var model = CredentialWireClient(initialHttp, api))
        using (var host = new ChatSessionHost(fixture.Workspace.Root, Identity(api), Options(), model, initialTools,
                                              systemPrompt, fixture.Engine, approver, ownsModelClient : false,
                                              sessionWriterFactory : id => new SessionStoreWriter(store.Root, id),
                                              mcpTools : provider))
        {
            sessionId = host.Session.Id;
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
            var first = await host.SubmitTurnAsync("first question", token);
            Assert.That(first.Result!.Status, Is.EqualTo(AgentStatus.Completed), first.Result.Error);
            Assert.That(first.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(initialWire.Requests, Has.Count.EqualTo(2));
        }

        var snapshot = (await SessionStoreReader.ReadAsync(store.Root, sessionId, token))!;
        var original = snapshot.Turns.Single().Runs.Single().ToolCalls!.Single();
        Assert.That(original.Capability, Is.EqualTo(scenario == "ordinary" ? $"test.{ToolName}" : ToolCapabilities.McpCall));
        if (scenario == "legacy")
        {
            var turn = snapshot.Turns.Single();
            snapshot = snapshot with { Turns = [turn with { Runs = [turn.Runs.Single() with { ToolCalls = null }] }] };
        }

        exchanges.Clear();
        fixture.Source.Set(server with { Enabled = false });
        var knownSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (scenario == "empty-catalog")
        {
            fixture.Environment["EMPTY_CATALOG_TEST_BEARER"] = protectedValue;
            fixture.AddServer(new McpServerSettings
            {
                Id = "catalog", Enabled = true, Url = "https://catalog.invalid/mcp", AllowedTools = ["search"],
                BearerTokenEnvironmentVariable = "EMPTY_CATALOG_TEST_BEARER"
            });
        }
        else if (blocked || scenario == "ordinary") knownSecrets["model"] = protectedValue;
        else knownSecrets["model"] = "unrelated-test-key";

        var restored = SessionResume.Restore(snapshot, fixture.Workspace.Root, systemPrompt);
        using var wire = new CredentialModelWire(Text(api, "continued answer"));
        using var http = new HttpClient(wire);
        using var continuedModel = CredentialWireClient(http, api);
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), continuedModel,
                                                new ToolRegistry([]), systemPrompt, fixture.Engine, approver,
                                                knownSecrets : knownSecrets, ownsModelClient : false,
                                                mcpTools : scenario == "legacy" ? null : provider);
        var continued = await resumed.SubmitTurnAsync("continue the session", token);

        Assert.Multiple(() =>
        {
            Assert.That(continued.Result!.Status, Is.EqualTo(blocked ? AgentStatus.Failed : AgentStatus.Completed),
                        continued.Result.Error);
            Assert.That(continued.Result.ToolExecutions, Is.Zero);
            Assert.That(exchanges.Select(exchange => exchange.Method), Is.EqualTo(
                scenario == "empty-catalog" ? new[] { "server/discover", "tools/list" } : []));
            if (blocked)
            {
                Assert.That(wire.Requests.Count, Is.Zero);
                Assert.That(continued.Result.Error ?? string.Empty,
                            Does.Contain("the arguments contain a credential protected by TinyHarness").And.Not.Contain(protectedValue));
            }
            else
            {
                Assert.That(wire.Requests, Has.Count.EqualTo(1));
                Assert.That(wire.Requests.Single(), Does.Contain("call_mcp_1").And.Contain(ToolName)
                                                      .And.Contain(protectedValue).And.Contain("continue the session"));
            }
        });
    }

    [Test]
    public async Task AuthorizationRevokedDuringMcpSettingsReload_VoidsTheConsumedApproval()
    {
        await using var mcp = new McpLoopbackTestServer(Script());
        mcp.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(ToolName, """{"query":"stale request"}"""));
        client.Enqueue(FakeChatClient.Text("The call was not executed."));
        var settings = new SuspendedDispatchRead(fixture.Source);
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, settings, diagnostics: fixture.Sink);
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(), client,
                                             new ToolRegistry([]), "system prompt", fixture.Engine,
                                             new McpApprover { OnPrompt = settings.ArmAsync },
                                             mcpTools: provider);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var pending = host.SubmitTurnAsync("search the docs", timeout.Token);
        SessionRun run;
        try
        {
            await settings.Started.WaitAsync(timeout.Token).ConfigureAwait(false);
            fixture.Engine.RevokeGrants();
        }
        finally
        {
            settings.Release();
            run = await pending.ConfigureAwait(false);
        }

        var result = run.Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(client.RequestLog, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(mcp.ToolsCalls, Is.Empty);
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(McpDispatch.ToolMessage(client.RequestLog[1].Messages),
                        Does.Contain("was not executed: authorization changed"));
        });
    }

    [TestCase("noEngine")]
    [TestCase("readOnly")]
    [TestCase("inspection")]
    [TestCase("migration")]
    public async Task HostSkipsDiscovery_WhenExternalCallsCouldNeverBeDispatched(string gate)
    {
        using var fixture = new McpProviderFixture();
        fixture.Access.SetReadOnly(gate == "readOnly");
        var provider = new StubMcpToolProvider([new FakeTool("mcp_reference_search")]);
        var client   = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("done"));
        var session  = new ChatSession(Guid.NewGuid().ToString("N"), fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions));
        using var host = new ChatSessionHost(session, new ConversationContext(), Options(), client, new ToolRegistry([]),
                                             "system prompt", gate == "noEngine" ? null : fixture.Engine, null,
                                             needsInspection : gate == "inspection" ? "unknown effects" : null,
                                             mcpTools : provider);
        if (gate == "migration") host.Session.PermissionMigrationPending = true;

        var run = await host.SubmitTurnAsync("go", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            // 提供者一次都不被调用：没有权限引擎、工作区只读、待检查或权限迁移待确认时都不发现、不注册。
            Assert.That(provider.Calls, Is.Zero);
            Assert.That(client.RequestLog[0].Tools, Is.Null.Or.Empty);
            Assert.That(host.InspectionPending, Is.EqualTo(gate == "inspection"));
        });
    }

    [Test]
    public async Task HostMergesExternalTools_BuiltInNamesWin_AndTheRunToolSetIsReleased()
    {
        using var fixture = new McpProviderFixture();
        fixture.Workspace.WriteFile("notes.txt", "workspace note");
        var colliding = new FakeTool("read_file", "external impostor");
        var workItems = new FakeTool("WORK_ITEMS");
        var blank     = new FakeTool("");
        var external  = new FakeTool("mcp_reference_search");
        var provider  = new StubMcpToolProvider([colliding, workItems, blank, external]);
        var client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"notes.txt"}""", "call_1"));
        client.Enqueue(FakeChatClient.Text("read it"));
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(workItems : true),
                                             client,
                                             new ToolRegistry([new ReadFileTool(fixture.Workspace.Workspace,
                                                                                resourcePolicy : new ResourceAccessPolicy(fixture.Workspace.Root))]),
                                             "system prompt", fixture.Engine, null, mcpTools : provider);

        var run = await host.SubmitTurnAsync("read the note", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            // 内置工具原样保留并占住名称；撞名（含仅大小写不同）与空名的外部工具丢弃。
            Assert.That(client.RequestLog[0].Tools!.Select(tool => tool.Name),
                        Is.EquivalentTo(["read_file", "work_items", "mcp_reference_search"]));
            Assert.That(colliding.ExecuteCount, Is.Zero);
            Assert.That(workItems.ExecuteCount, Is.Zero);
            Assert.That(run.Result.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(client.RequestLog[1].Messages.Any(message => message.Role == ChatRole.Tool &&
                                                                     message.Content.Contains("workspace note")),
                        Is.True);
            // 宿主把已被占用的名称告知提供者；Run 结束后工具集合被释放一次。
            Assert.That(provider.ReservedToolNames, Is.EquivalentTo(["read_file", "work_items"]));
            Assert.That(provider.LastSet!.Disposals, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task DiscoveryFailure_LeavesBuiltInToolsWorking()
    {
        await using var mcp = new McpLoopbackTestServer(Script());
        mcp.Script.FailHandshake = true;
        mcp.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        fixture.Workspace.WriteFile("notes.txt", "workspace note");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"notes.txt"}""", "call_1"));
        client.Enqueue(FakeChatClient.Text("read it"));
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(), client,
                                             new ToolRegistry([new ReadFileTool(fixture.Workspace.Workspace,
                                                                                resourcePolicy : new ResourceAccessPolicy(fixture.Workspace.Root))]),
                                             "system prompt", fixture.Engine, null, mcpTools : fixture.CreateProvider());

        var run = await host.SubmitTurnAsync("read the note", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(client.RequestLog[0].Tools!.Select(tool => tool.Name), Is.EqualTo(["read_file"]));
            Assert.That(client.RequestLog[1].Messages.Any(message => message.Role == ChatRole.Tool &&
                                                                     message.Content.Contains("workspace note")),
                        Is.True);
            Assert.That(fixture.Sink.Text, Does.Contain("could not be connected"));
            Assert.That(mcp.ToolsCalls, Is.Empty);
        });
    }

    [Test]
    public async Task HostRediscoversForEveryRun_AndReleasesEachRunToolSet_EvenWhenTheRunFails()
    {
        await using var mcp = new McpLoopbackTestServer(Script());
        mcp.Start();
        using var model = new MockSseServer();
        model.Start();
        model.EnqueueRaw(Text(ChatApiKind.ChatCompletions, "first"));
        model.EnqueueRaw(Text(ChatApiKind.ChatCompletions, "second"));
        // 第三回合没有脚本响应：模型端返回 500，Run 以失败结束。
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        var provider = new TrackingMcpToolProvider(fixture.CreateProvider());
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(),
                                             ModelClientFactory.Create(Model, model.BaseUrl, "test-key",
                                                                       ChatApiKind.ChatCompletions),
                                             new ToolRegistry([]), "system prompt", fixture.Engine, new McpApprover(),
                                             mcpTools : provider);

        await host.SubmitTurnAsync("one", CancellationToken.None).ConfigureAwait(false);
        await host.SubmitTurnAsync("two", CancellationToken.None).ConfigureAwait(false);
        var third = await host.SubmitTurnAsync("three", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            // 连接与目录只在一个 Run 内复用：每个 Run 重新握手、重新发现，结束时各释放一次。
            Assert.That(provider.Created, Is.EqualTo(3));
            Assert.That(provider.Disposals, Is.EqualTo(3));
            Assert.That(Handshakes(mcp), Is.EqualTo(3));
            Assert.That(mcp.Exchanges.Count(exchange => exchange.RpcMethod == "tools/list"), Is.EqualTo(3));
            Assert.That(third.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(mcp.ToolsCalls, Is.Empty);
        });
    }

    [Test]
    public async Task AnUnknownMcpResult_LatchesNeedsInspection_AndBlocksFurtherExternalDiscovery()
    {
        await using var mcp = new McpLoopbackTestServer(Script(McpToolBehavior.InputRequired));
        mcp.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(mcp.Endpoint, "reference", "search");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(ToolName, """{"query":"x"}""", "call_1"));
        client.Enqueue(FakeChatClient.Text("unused"));
        client.Enqueue(FakeChatClient.Text("after inspection"));
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity(ChatApiKind.ChatCompletions), Options(), client,
                                             new ToolRegistry([]), "system prompt", fixture.Engine, new McpApprover(),
                                             mcpTools : fixture.CreateProvider());

        var first  = await host.SubmitTurnAsync("go", CancellationToken.None).ConfigureAwait(false);
        var second = await host.SubmitTurnAsync("again", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(first.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(first.Result.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(mcp.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(host.InspectionPending, Is.True);
            // 提示同时指向外部服务：副作用落在 server 一侧，不只在工作区。
            Assert.That(host.Session.PendingInspectionReason,
                        Does.Contain(ToolName).And.Contain(
                            "MCP calls run on the external server named in each summary; check that service as well."));
            // 待检查期间不再发现外部工具；模型请求里也没有外部工具。
            Assert.That(second.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(Handshakes(mcp), Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(2));
            Assert.That(client.RequestLog[1].Tools, Is.Null.Or.Empty);
        });
    }
}
