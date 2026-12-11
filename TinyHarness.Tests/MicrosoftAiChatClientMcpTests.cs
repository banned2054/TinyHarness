using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;
using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>经真实模型和 MCP SDK 核对 HTTP 报文、工具参数与审批。</para>
///     <para>Checks HTTP wire messages, tool arguments, and approvals through the real model and MCP SDKs.</para>
/// </summary>
public class MicrosoftAiChatClientMcpTests
{
    private const string Model = "test-model";
    private const string ModelEndpoint = "https://model.invalid/v1/";
    private const string McpEndpoint = "https://mcp.invalid/mcp";
    private const string ToolName = "mcp_reference_search";
    private const string ClosedToolName = "mcp_reference_closed";
    private const string LocalToolName = "mcp_local_tool";
    private const string CallId = "call_mcp_wire";
    private const string LocalCallId = "call_local_wire";
    private const string RewrittenItemId = "fc_other";
    private const int ReportedInput = 17;
    private const int ReportedOutput = 5;
    private const string LocalArguments = """{"value":true}""";
    private const string ValidArguments = """{"query":"docs","options":{"enabled":true},"extra":[3,1e2,null]}""";

    private const string SearchSchema = """
        {"type":"object","properties":{"options":{"type":"object","additionalProperties":{"type":"boolean"}},"query":{"type":"string","minLength":1}},"required":["query"]}
        """;
    private const string ClosedSchema = """
        {"type":"object","properties":{"query":{"type":"string"}},"additionalProperties":false}
        """;

    [TestCase(ChatApiKind.ChatCompletions, """{"query":"one","query":"two"}""", true)]
    [TestCase(ChatApiKind.Responses, """{"query":"one","query":"two"}""", true)]
    [TestCase(ChatApiKind.ChatCompletions, """{"options":{"x":true,"x":false}}""", true)]
    [TestCase(ChatApiKind.Responses, """{"options":{"x":true,"x":false}}""", true)]
    [TestCase(ChatApiKind.ChatCompletions, "[1,2]", true)]
    [TestCase(ChatApiKind.Responses, "[1,2]", true)]
    [TestCase(ChatApiKind.ChatCompletions, """{"query": """, true)]
    [TestCase(ChatApiKind.Responses, """{"query": """, true)]
    [TestCase(ChatApiKind.ChatCompletions, "null", false)]
    [TestCase(ChatApiKind.Responses, "null", false)]
    [TestCase(ChatApiKind.ChatCompletions, null, true)]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, true, "changed-id")]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, true, "changed-name")]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, true, "missing-id")]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, true, "missing-name")]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, true, "incomplete-index")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "missing-done")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-missing-done")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-unmapped-done")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-call-id")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-empty-call-id")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-tool-name")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-slot")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-reused-id")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-duplicate-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-missing-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-incomplete-status")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-missing-done-id")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-changed-done-id")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-failed-response")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-item-incomplete-response")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-name")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "unfinished-terminal-call")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "omitted-terminal-call")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "different-terminal-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "duplicate-terminal-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "duplicate-terminal-item")]
    [TestCase(ChatApiKind.Responses, ValidArguments, true, "changed-done-and-terminal-name")]
    public async Task InvalidModelCallsRecordReportedUsageAndStopTheWholeRound(
        ChatApiKind api, string? arguments, bool reportsUsage, string? streamFault = null)
    {
        using var mcp = new McpHttpScript();
        using var model = new ModelHttpScript(ToolRound(api, ToolName, arguments, reportsUsage, streamFault));
        using var http = new HttpClient(model);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(McpEndpoint, "reference", "search", "closed");
        using var client = CreateModel(http, api);
        var approver = new McpApprover();
        var local = new FakeTool(LocalToolName);
        var context = new ConversationContext();
        var events = new TestHostEventSink();
        using var host = CreateHost(api, mcp, fixture, client, approver, local, context, events);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var run = await host.SubmitTurnAsync("search", deadline.Token);

        var usage = (ModelUsage)events.Events.Single(entry => entry.Kind == HostEventKind.ModelUsage).Payload!;
        Assert.Multiple(() =>
        {
            Assert.That(model.Requests, Has.Count.EqualTo(1));
            Assert.That(mcp.Methods, Does.Contain("tools/list"));
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            var expected = streamFault switch
            {
                "changed-id" or "changed-name" or "changed-done-and-terminal-name" or
                    "different-terminal-item-changed-done-id" => "changed the tool call identity",
                "missing-id" => "a tool call without an ID",
                "missing-name" or "incomplete-index" => "a tool call without a function name",
                "missing-done" or "different-terminal-name" or "unfinished-terminal-call" or
                    "different-terminal-item-missing-done" or "different-terminal-item-unmapped-done" or
                    "different-terminal-item-call-id" or
                    "different-terminal-item-empty-call-id" or "different-terminal-item-tool-name" or
                    "different-terminal-item-reused-id" or "different-terminal-item-incomplete-status" or
                    "different-terminal-item-missing-done-id" or "different-terminal-item-failed-response" or
                    "different-terminal-item-incomplete-response" =>
                    "without a matching, validated output_item.done",
                "omitted-terminal-call" => "omitted an observed MCP call",
                "different-terminal-arguments" or "different-terminal-item-arguments" => "arguments differ from the validated output_item.done",
                "duplicate-terminal-arguments" or "different-terminal-item-duplicate-arguments" => "duplicate JSON key",
                "different-terminal-item-missing-arguments" => "missing the original model arguments",
                "duplicate-terminal-item" or "different-terminal-item-slot" => "reused an observed MCP call identity",
                _ => arguments is null ? "missing the original model arguments" : $"MCP tool '{ToolName}'"
            };
            Assert.That(run.Result.Error, Does.Contain(expected));
            Assert.That(run.Result.InputTokens, Is.EqualTo(reportsUsage ? (long?)ReportedInput : null));
            Assert.That(run.Result.OutputTokens, Is.EqualTo(reportsUsage ? (long?)ReportedOutput : null));
            Assert.That(usage.InputTokens, Is.EqualTo(reportsUsage ? (int?)ReportedInput : null));
            Assert.That(usage.OutputTokens, Is.EqualTo(reportsUsage ? (int?)ReportedOutput : null));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
            Assert.That(local.ExecuteCount, Is.Zero);
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(mcp.ToolsCalls, Is.Empty);
            Assert.That(context.Messages.Any(message => message.ToolCalls is { Count: > 0 } || message.ToolCallId is not null), Is.False);
        });
    }

    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, true)]
    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true, true)]
    [TestCase(ChatApiKind.Responses, false, true)]
    [TestCase(ChatApiKind.Responses, true, true, true)]
    [TestCase(ChatApiKind.Responses, false, true, true)]
    public async Task InstanceLimitsRejectArgumentsBeforeWritingHistory(
        ChatApiKind api, bool overBytes, bool terminalOnly = false, bool rewrittenItemId = false)
    {
        const string marker = "mcp-wire-overlimit-argument";
        var limits = overBytes ? new McpClientLimits { MaxArgumentBytes = 80 } : new McpClientLimits { MaxJsonDepth = 6 };
        var arguments = overBytes
            ? $$"""{"query":"{{marker}}{{new string('界', 24)}}"}"""
            : """{"query":"fixture-marker","one":{"two":{"three":{"four":{"five":{"six":true}}}}}}"""
                .Replace("fixture-marker", marker, StringComparison.Ordinal);
        using var mcp = new McpHttpScript();
        using var model = new ModelHttpScript(ToolRound(api, ToolName, terminalOnly ? ValidArguments : arguments, true,
                                                       rewrittenItemId ? "different-terminal-item" : null,
                                                       terminalArguments: terminalOnly ? arguments : null));
        using var http = new HttpClient(model);
        using var fixture = new McpProviderFixture { Limits = limits };
        fixture.AddServer(McpEndpoint, "reference", "search");
        using var store = new TestTempDir();
        using var client = CreateModel(http, api);
        var approver = new McpApprover();
        var local = new FakeTool(LocalToolName);
        var context = new ConversationContext();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        SessionRun run;
        string journalPath;
        string? persistenceWarning;
        using (var host = CreateHost(api, mcp, fixture, client, approver, local, context, storeRoot: store.Root))
        {
            run = await host.SubmitTurnAsync("search", deadline.Token);
            journalPath = Path.Combine(store.Root, host.Session.Id + SessionStoreWriter.LogFileSuffix);
            persistenceWarning = host.PersistenceWarning;
        }

        var journal = await File.ReadAllTextAsync(journalPath, deadline.Token);
        Assert.Multiple(() =>
        {
            Assert.That(mcp.Methods, Does.Contain("tools/list"));
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.Error, Does.Contain(overBytes ? "80-byte limit" : "JSON depth limit of 6"));
            Assert.That(run.Result.InputTokens, Is.EqualTo(ReportedInput));
            Assert.That(run.Result.OutputTokens, Is.EqualTo(ReportedOutput));
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(local.ExecuteCount, Is.Zero);
            Assert.That(mcp.ToolsCalls, Is.Empty);
            Assert.That(journal, Does.Contain("model_usage"));
            Assert.That(journal, Does.Not.Contain(marker).And.Not.Contain(LocalCallId));
            Assert.That(persistenceWarning, Is.Null);
        });
    }

    [TestCase(ChatApiKind.ChatCompletions, ValidArguments)]
    [TestCase(ChatApiKind.Responses, ValidArguments)]
    [TestCase(ChatApiKind.ChatCompletions, "")]
    [TestCase(ChatApiKind.Responses, "")]
    [TestCase(ChatApiKind.ChatCompletions, ValidArguments, "late-identity")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "equivalent-terminal-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "sparse-metadata")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "different-terminal-item")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "different-terminal-item-equivalent-arguments")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "different-terminal-item-missing-status")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "different-terminal-item-missing-response-status")]
    [TestCase(ChatApiKind.Responses, ValidArguments, "different-terminal-item-missing-both-statuses")]
    public async Task InterleavedCallsKeepTheirArgumentsIdentitiesAndSchemas(
        ChatApiKind api, string arguments, string? wireVariant = null)
    {
        var mcpName = arguments.Length == 0 ? ClosedToolName : ToolName;
        var rewrittenItemId = wireVariant is "different-terminal-item" or "different-terminal-item-equivalent-arguments" or
            "different-terminal-item-missing-status" or "different-terminal-item-missing-response-status" or
            "different-terminal-item-missing-both-statuses";
        using var mcp = new McpHttpScript();
        using var model = new ModelHttpScript(ToolRound(api, mcpName, arguments, rewrittenItemId, wireVariant), Answer(api));
        using var http = new HttpClient(model);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(McpEndpoint, "reference", "search", "closed");
        using var client = CreateModel(http, api);
        var approver = new McpApprover
        {
            OnPrompt = (approval, _) =>
            {
                if (approval.IsExternalCall) Assert.That(mcp.ToolsCalls, Is.Empty);
                return Task.CompletedTask;
            }
        };
        var local = new FakeTool(LocalToolName);
        var context = new ConversationContext();
        using var store = rewrittenItemId ? new TestTempDir() : null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        SessionRun run;
        string? journalPath;
        using (var host = CreateHost(api, mcp, fixture, client, approver, local, context, storeRoot: store?.Root))
        {
            run = await host.SubmitTurnAsync("search", deadline.Token);
            journalPath = store is null ? null : Path.Combine(store.Root, host.Session.Id + SessionStoreWriter.LogFileSuffix);
        }

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), run.Result.Error);
        Assert.That(model.Requests, Has.Count.EqualTo(2));
        var request = JsonNode.Parse(model.Requests[0])!;
        var declarations = request["tools"]!.AsArray()
                                  .Select(tool => api == ChatApiKind.ChatCompletions ? tool!["function"]! : tool!)
                                  .ToDictionary(tool => tool["name"]!.GetValue<string>(), StringComparer.Ordinal);
        var followUp = JsonNode.Parse(model.Requests[1])!;
        var outputs = api == ChatApiKind.ChatCompletions
            ? followUp["messages"]!.AsArray().Where(item => item!["role"]!.GetValue<string>() == "tool")
            : followUp["input"]!.AsArray().Where(item => item!["type"]?.GetValue<string>() == "function_call_output");
        var byCallId = outputs.ToDictionary(item => item![api == ChatApiKind.ChatCompletions ? "tool_call_id" : "call_id"]!
                                                        .GetValue<string>(), StringComparer.Ordinal);
        var call = TestAssert.Single(mcp.ToolsCalls);
        var prompt = approver.Requests.Single(request => request.IsExternalCall);
        var ordinaryPrompt = approver.Requests.Single(request => !request.IsExternalCall);
        var expectedArguments = JsonNode.Parse(arguments.Length == 0 ? "{}" : arguments);
        Assert.Multiple(() =>
        {
            Assert.That(declarations.Keys, Is.EquivalentTo(new[] { ToolName, ClosedToolName, LocalToolName }));
            Assert.That(JsonNode.DeepEquals(declarations[ToolName]["parameters"], JsonNode.Parse(SearchSchema)), Is.True);
            Assert.That(JsonNode.DeepEquals(declarations[ClosedToolName]["parameters"], JsonNode.Parse(ClosedSchema)), Is.True);
            Assert.That(declarations[LocalToolName]["parameters"]!["additionalProperties"]!.GetValue<bool>(), Is.False);
            Assert.That(prompt.RequireHumanApproval, Is.True);
            Assert.That(prompt.Preparation.CallId, Is.EqualTo(CallId));
            Assert.That(call.ToolName, Is.EqualTo(arguments.Length == 0 ? "closed" : "search"));
            Assert.That(JsonNode.DeepEquals(call.Arguments, expectedArguments), Is.True);
            Assert.That(ordinaryPrompt.Preparation.CallId, Is.EqualTo(LocalCallId));
            Assert.That(JsonNode.DeepEquals(ordinaryPrompt.Preparation.Arguments, JsonNode.Parse(LocalArguments)), Is.True);
            Assert.That(local.ExecuteCount, Is.EqualTo(1));
            Assert.That(run.Result.ToolCalls!.Select(item => item.CallId), Is.EquivalentTo(new[] { CallId, LocalCallId }));
            Assert.That(byCallId[CallId]!.ToJsonString(), Does.Contain("echo:"));
            Assert.That(byCallId[LocalCallId]!.ToJsonString(), Does.Contain($"{LocalToolName} ok"));
        });

        if (journalPath is not null)
        {
            var streamedCall = context.Messages.SelectMany(message => message.ToolCalls ?? [])
                                      .Single(toolCall => toolCall.Id == CallId);
            var journal = await File.ReadAllTextAsync(journalPath, deadline.Token);
            Assert.That(streamedCall.ArgumentsJson, Is.EqualTo(arguments));
            Assert.That(run.Result.InputTokens, Is.EqualTo(ReportedInput));
            Assert.That(run.Result.OutputTokens, Is.EqualTo(ReportedOutput));
            Assert.That(journal, Does.Contain(CallId).And.Contain("model_usage").And.Not.Contain(RewrittenItemId));
        }
    }

    private static MicrosoftAiChatClient CreateModel(HttpClient http, ChatApiKind api)
    {
        var transport = new HttpClientPipelineTransport(http);
        var endpoint = new Uri(ModelEndpoint);
        var key = new ApiKeyCredential("test-key");
        if (api == ChatApiKind.ChatCompletions)
            return new MicrosoftAiChatClient(new ChatClient(Model, key, new OpenAIClientOptions
            {
                Endpoint = endpoint, Transport = transport
            }).AsIChatClient(), api);

#pragma warning disable OPENAI001
        return new MicrosoftAiChatClient(new ResponsesClient(key, new ResponsesClientOptions
        {
            Endpoint = endpoint, Transport = transport
        }).AsIChatClient(Model), api);
#pragma warning restore OPENAI001
    }

    private static ChatSessionHost CreateHost(
        ChatApiKind api, McpHttpScript mcp, McpProviderFixture fixture, MicrosoftAiChatClient client, McpApprover approver,
        FakeTool local, ConversationContext context, IHostEventSink? events = null, string? storeRoot = null)
    {
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source, fixture.Limits, diagnostics: fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => mcp
        };
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.Workspace.Root,
                                      new SessionModelIdentity(Model, ModelEndpoint, api));
        return new ChatSessionHost(session, context,
                                   new AgentOptions { Model = Model, MaxAgentSteps = 3, DefaultToolTimeoutSeconds = 10 }, client,
                                   new ToolRegistry([local]), "system prompt", fixture.Engine, approver, events,
                                   sessionWriter: storeRoot is null ? null : new SessionStoreWriter(storeRoot, session.Id),
                                   mcpTools: provider);
    }

    private sealed class ModelHttpScript(params string[] replies) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(replies[Requests.Count - 1], Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class McpHttpScript : DelegatingHandler
    {
        public List<string> Methods { get; } = [];
        public List<(string ToolName, JsonNode Arguments)> ToolsCalls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var method = message["method"]!.GetValue<string>();
            Methods.Add(method);
            if (method == "tools/call")
            {
                var parameters = message["params"]!;
                ToolsCalls.Add((parameters["name"]!.GetValue<string>(), parameters["arguments"]!.DeepClone()));
            }

            var result = method switch
            {
                "server/discover" => """
                    {"supportedVersions":["2026-07-28","2025-11-25"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}
                    """,
                "tools/list" => $$"""{"tools":[{"name":"search","inputSchema":{{SearchSchema}} },{"name":"closed","inputSchema":{{ClosedSchema}} }],"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" => """{"content":[{"type":"text","text":"echo: docs"}]}""",
                _ => throw new InvalidDataException($"Unexpected MCP method in the script: {method}.")
            };
            var rpc = $$"""{"jsonrpc":"2.0","id":{{message["id"]!.ToJsonString()}},"result":{{result}}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(rpc, Encoding.UTF8, "application/json")
            };
        }
    }

    private static string ToolRound(
        ChatApiKind api, string mcpName, string? arguments, bool reportsUsage, string? wireVariant = null,
        string? terminalArguments = null)
    {
        if (api == ChatApiKind.ChatCompletions)
        {
            var split = (arguments?.Length ?? 0) / 2;
            var usage = reportsUsage
                ? "data: " + new JsonObject
                {
                    ["id"] = "chatcmpl-mock", ["object"] = "chat.completion.chunk", ["created"] = 1700000000,
                    ["model"] = "mock", ["choices"] = new JsonArray(), ["usage"] = new JsonObject
                    {
                        ["prompt_tokens"] = ReportedInput, ["completion_tokens"] = ReportedOutput,
                        ["total_tokens"] = ReportedInput + ReportedOutput
                    }
                }.ToJsonString() + "\n\n"
                : string.Empty;
            var firstId = wireVariant is "missing-id" or "late-identity" ? null : CallId;
            var firstName = wireVariant is "missing-name" or "late-identity" ? null : mcpName;
            var lastId = wireVariant == "changed-id" ? "other_call_id" : wireVariant == "late-identity" ? CallId : null;
            var lastName = wireVariant == "changed-name" ? ClosedToolName : wireVariant == "late-identity" ? mcpName : null;
            var extra = wireVariant == "incomplete-index" ? ChatToolChunk(2, "{}") : string.Empty;
            return Chunk("""{"role":"assistant"}""") +
                   ChatToolChunk(0, LocalArguments[..8], LocalCallId, LocalToolName) +
                   ChatToolChunk(1, arguments?[..split], firstId, firstName) +
                   ChatToolChunk(1, arguments?[split..], lastId, lastName) + ChatToolChunk(0, LocalArguments[8..]) + extra +
                   Chunk("{}", "tool_calls") + usage + "data: [DONE]\n\n";
        }

        var addedMcpItem = ResponseWireItem(1, CallId, mcpName, string.Empty, false);
        var doneMcpItem = ResponseWireItem(1, CallId, mcpName, arguments, true);
        var terminalMcpItem = ResponseWireItem(1, CallId, mcpName, terminalArguments ?? arguments, true);
        if (wireVariant?.StartsWith("different-terminal-item", StringComparison.Ordinal) == true)
            terminalMcpItem["id"] = RewrittenItemId;
        switch (wireVariant)
        {
            case "different-terminal-item-call-id": terminalMcpItem["call_id"] = "other_call_id"; break;
            case "different-terminal-item-empty-call-id": terminalMcpItem["call_id"] = ""; break;
            case "different-terminal-item-tool-name": terminalMcpItem["name"] = ClosedToolName; break;
            case "different-terminal-item-reused-id": terminalMcpItem["id"] = "fc_0"; break;
            case "different-terminal-item-missing-arguments": terminalMcpItem.Remove("arguments"); break;
            case "different-terminal-item-missing-status" or "different-terminal-item-missing-both-statuses":
                terminalMcpItem.Remove("status");
                break;
            case "different-terminal-item-missing-done-id": doneMcpItem.Remove("id"); break;
            case "different-terminal-item-changed-done-id": doneMcpItem["id"] = "fc_wrong_done"; break;
            case "different-terminal-name": terminalMcpItem["name"] = LocalToolName; break;
            case "unfinished-terminal-call" or "different-terminal-item-incomplete-status":
                terminalMcpItem["status"] = "incomplete";
                break;
            case "different-terminal-arguments" or "different-terminal-item-arguments":
                terminalMcpItem["arguments"] = """{"query":"different"}""";
                break;
            case "duplicate-terminal-arguments" or "different-terminal-item-duplicate-arguments":
                terminalMcpItem["arguments"] = """{"query":"docs","query":"docs"}""";
                break;
            case "equivalent-terminal-arguments":
            case "different-terminal-item-equivalent-arguments":
                terminalMcpItem["arguments"] = """{ "extra": [3,100,null], "query": "docs", "options": {"enabled": true} }""";
                break;
            case "changed-done-and-terminal-name":
                doneMcpItem["name"] = LocalToolName;
                terminalMcpItem["name"] = LocalToolName;
                break;
            case "sparse-metadata":
                addedMcpItem.Remove("arguments");
                doneMcpItem.Remove("id");
                doneMcpItem.Remove("status");
                terminalMcpItem.Remove("id");
                terminalMcpItem.Remove("status");
                break;
        }

        var terminalOutput = new JsonArray(ResponseWireItem(0, LocalCallId, LocalToolName, LocalArguments, true));
        if (wireVariant == "different-terminal-item-slot") terminalOutput.Insert(0, terminalMcpItem);
        else if (wireVariant != "omitted-terminal-call") terminalOutput.Add((JsonNode)terminalMcpItem);
        if (wireVariant == "duplicate-terminal-item") terminalOutput.Add(terminalMcpItem.DeepClone());

        var mcpDone = wireVariant is "missing-done" or "different-terminal-item-missing-done"
            ? string.Empty
            : ResponseToolItem(6, 1, doneMcpItem, done: true);
        if (wireVariant == "different-terminal-item-unmapped-done")
            mcpDone = mcpDone.Replace("\"type\":\"response.output_item.done\"", "\"type\":\"response.unmapped\"", StringComparison.Ordinal);
        var terminalStatus = wireVariant switch
        {
            "different-terminal-item-failed-response" => "failed",
            "different-terminal-item-incomplete-response" => "incomplete",
            "different-terminal-item-missing-response-status" or "different-terminal-item-missing-both-statuses" => null,
            _ => "completed"
        };
        return ResponseEvent("response.created", 0, "resp_first", "in_progress") +
               ResponseToolItem(1, 0, ResponseWireItem(0, LocalCallId, LocalToolName, string.Empty, false), done: false) +
               ResponseToolItem(2, 1, addedMcpItem, done: false) +
               ResponseToolDelta(3, 1, arguments) + ResponseToolDelta(4, 0, LocalArguments) +
               ResponseToolItem(5, 0, ResponseWireItem(0, LocalCallId, LocalToolName, LocalArguments, true), done: true) +
               mcpDone + ResponseEvent("response.completed", 7, "resp_first", terminalStatus, reportsUsage, terminalOutput);
    }

    private static string ChatToolChunk(int index, string? arguments, string? id = null, string? name = null)
    {
        var function = new JsonObject();
        if (arguments is not null) function["arguments"] = arguments;
        var tool = new JsonObject { ["index"] = index, ["function"] = function };
        if (id is not null) tool["id"] = id;
        if (id is not null || name is not null) tool["type"] = "function";
        if (name is not null) function["name"] = name;
        return Chunk(new JsonObject { ["tool_calls"] = new JsonArray(tool) }.ToJsonString());
    }

    private static string ResponseToolItem(int sequence, int index, JsonObject item, bool done) =>
        Event(done ? "response.output_item.done" : "response.output_item.added", new JsonObject
        {
            ["sequence_number"] = sequence, ["output_index"] = index, ["item"] = item
        });

    private static JsonObject ResponseWireItem(int index, string id, string name, string? arguments, bool done) => new()
    {
        ["type"] = "function_call", ["id"] = $"fc_{index}", ["call_id"] = id, ["name"] = name,
        ["arguments"] = arguments, ["status"] = done ? "completed" : "in_progress"
    };

    private static string ResponseToolDelta(int sequence, int index, string? arguments) =>
        Event("response.function_call_arguments.delta", new JsonObject
        {
            ["sequence_number"] = sequence, ["item_id"] = $"fc_{index}", ["output_index"] = index, ["delta"] = arguments
        });

    private static string Answer(ChatApiKind api) => api == ChatApiKind.ChatCompletions
        ? Chunk("""{"role":"assistant","content":"done"}""") + Chunk("{}", "stop") + "data: [DONE]\n\n"
        : ResponseEvent("response.created", 0, "resp_final", "in_progress") +
          Event("response.output_text.delta", new JsonObject
          {
              ["sequence_number"] = 1, ["item_id"] = "msg_1", ["output_index"] = 0,
              ["content_index"] = 0, ["delta"] = "done"
          }) + ResponseEvent("response.completed", 2, "resp_final", "completed");

    private static string Chunk(string delta, string? finishReason = null) =>
        "data: {\"id\":\"chatcmpl-mock\",\"object\":\"chat.completion.chunk\",\"created\":1700000000," +
        $"\"model\":\"mock\",\"choices\":[{{\"index\":0,\"delta\":{delta},\"finish_reason\":{JsonSerializer.Serialize(finishReason)}}}]}}\n\n";

    private static string ResponseEvent(
        string type, int sequence, string id, string? status, bool reportsUsage = false, JsonArray? output = null)
    {
        var response = new JsonObject
        {
            ["id"] = id, ["object"] = "response", ["created_at"] = 1, ["model"] = "mock",
            ["status"] = status, ["output"] = output ?? new JsonArray(), ["store"] = false
        };
        if (status is null) response.Remove("status");
        if (reportsUsage)
            response["usage"] = new JsonObject
            {
                ["input_tokens"] = ReportedInput, ["output_tokens"] = ReportedOutput,
                ["total_tokens"] = ReportedInput + ReportedOutput
            };
        return Event(type, new JsonObject { ["sequence_number"] = sequence, ["response"] = response });
    }

    private static string Event(string type, JsonObject body)
    {
        body["type"] = type;
        return $"event: {type}\ndata: {body.ToJsonString()}\n\n";
    }
}
