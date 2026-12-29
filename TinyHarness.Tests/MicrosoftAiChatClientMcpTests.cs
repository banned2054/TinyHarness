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
using TinyHarness.Tests.SessionStorage.R6;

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
    internal const string LocalToolName = "mcp_local_tool";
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
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        using var client = CreateModel(http, api);
        var approver = new McpApprover();
        var local = new FakeTool(LocalToolName);
        var context = new ConversationContext();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        SessionRun run;
        string sessionId;
        string? persistenceWarning;
        using (var host = CreateHost(api, mcp, fixture, client, approver, local, context, store: store))
        {
            run = await host.SubmitTurnAsync("search", deadline.Token);
            sessionId = host.Session.Id;
            persistenceWarning = host.PersistenceWarning;
        }

        var journal = string.Join("\n", await store!.ReadRowsAsync(sessionId, deadline.Token));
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
            Assert.That(journal, Does.Contain("model_request|"));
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
        using var store = rewrittenItemId ? await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken) : null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        SessionRun run;
        string? sessionId;
        using (var host = CreateHost(api, mcp, fixture, client, approver, local, context, store: store))
        {
            run = await host.SubmitTurnAsync("search", deadline.Token);
            sessionId = store is null ? null : host.Session.Id;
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

        if (sessionId is not null)
        {
            var streamedCall = context.Messages.SelectMany(message => message.ToolCalls ?? [])
                                      .Single(toolCall => toolCall.Id == CallId);
            var journal = string.Join("\n", await store!.ReadRowsAsync(sessionId, deadline.Token));
            Assert.That(streamedCall.ArgumentsJson, Is.EqualTo(arguments));
            Assert.That(run.Result.InputTokens, Is.EqualTo(ReportedInput));
            Assert.That(run.Result.OutputTokens, Is.EqualTo(ReportedOutput));
            Assert.That(journal, Does.Contain(CallId).And.Contain("model_request|").And.Not.Contain(RewrittenItemId));
        }
    }

#if DEBUG
    [TestCase("matching")]
    [TestCase("late-identity")]
    [NonParallelizable]
    public async Task ChatTraceComparesInterleavedArgumentBytesWithoutLoggingPayloads(string variant)
    {
        const string arguments = """{"query":"private-query-marker中文"}""";
        const ChatApiKind api = ChatApiKind.ChatCompletions;
        using var directory = new TestTempDir();
        using var mcp = new McpHttpScript();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(McpEndpoint, "reference", "search");
        using var model = new ModelHttpScript(ToolRound(api, ToolName, arguments, true, variant), Answer(api))
        {
            ChunkSize = 7
        };
        using var http = new HttpClient(model);
        using var client = CreateModel(http, api);
        using var host = CreateHost(api, mcp, fixture, client, new McpApprover(), new FakeTool(LocalToolName),
                                    new ConversationContext());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        ModelRequestDiagnosticLog.ResetForTests();
        ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = directory.Root;
        ModelRequestDiagnosticLog.Initialize();
        try
        {
            var run = await host.SubmitTurnAsync("private-prompt-marker", deadline.Token);
            await ModelRequestDiagnosticLog.FlushForTestsAsync();
            var path = Directory.GetFiles(directory.Root, "model-request-diagnostic-*.log").Single();
            var lines = (await File.ReadAllLinesAsync(path, deadline.Token))
                       .Where(line => line.Contains("|chat-stream|", StringComparison.Ordinal)).ToArray();
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(lines, Has.Some.Contains("event=read-progress"));
            Assert.That(lines, Has.Some.Contains("event=capture-through-terminal"));
            Assert.That(lines.Count(line => line.Contains("event=arguments-matched")), Is.EqualTo(2));
            var summary = lines.Single(line => line.Contains("event=arguments-matched slot=1"));
            var bytes = Encoding.UTF8.GetByteCount(arguments).ToString();
            Assert.That(TraceField(summary, "rawBytes"), Is.EqualTo(bytes));
            Assert.That(TraceField(summary, "sdkBytes"), Is.EqualTo(bytes));
            Assert.That(TraceField(summary, "rawFragments"), Is.EqualTo("2"));
            Assert.That(TraceField(summary, "rawNameMs"), Is.Not.Empty);
            Assert.That(lines, Has.Some.Contains("side=sdk event=tool-delta slot=1"));
            foreach (var secret in new[] { "private-query-marker", "private-prompt-marker", ToolName, CallId })
                Assert.That(lines, Has.None.Contains(secret));
        }
        finally
        {
            await ModelRequestDiagnosticLog.FlushForTestsAsync();
            ModelRequestDiagnosticLog.ResetForTests();
            ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = null;
        }
    }

    [TestCase("matching", "terminal-matched", "capture-through-terminal")]
    [TestCase("missing-done", "done-event-missing", "capture-through-terminal")]
    [TestCase("unmapped-done", "done-event-missing", "capture-through-terminal")]
    [TestCase("different-terminal-item", "terminal-item-id-rewritten", "capture-through-terminal")]
    [TestCase("different-terminal-item-call-id", "terminal-identity-mismatch", "capture-through-terminal")]
    [TestCase("unfinished-terminal-call", "terminal-status", "capture-through-terminal")]
    [TestCase("different-terminal-arguments", "terminal-arguments-different", "capture-through-terminal")]
    [TestCase("oversized-frame", "done-event-missing", "capture-incomplete-skipped-frame")]
    [TestCase("interrupted-frame", null, "capture-incomplete-read")]
    [TestCase("partial-frame", null, "capture-incomplete-partial-frame")]
    [NonParallelizable]
    public async Task ResponsesTraceCorrelatesTheHttpStreamAndSdkWithoutLoggingPayloads(
        string variant, string? check, string capture)
    {
        const string privateArgument = "private-query-marker";
        const string privateEvent = "private-event-marker";
        const string privateFailure = "private-disconnect-marker";
        using var directory = new TestTempDir();
        using var mcp = new McpHttpScript();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(McpEndpoint, "reference", "search");
        var wireVariant = variant is "oversized-frame" ? "missing-done" : variant;
        var input = ToolRound(ChatApiKind.Responses, ToolName, $$"""{"query":"{{privateArgument}}"}""", true, wireVariant);
        if (variant == "unmapped-done")
        {
            var mcpDone = input.LastIndexOf("\"type\":\"response.output_item.done\"", StringComparison.Ordinal);
            input = input.Remove(mcpDone, "\"type\":\"response.output_item.done\"".Length)
                         .Insert(mcpDone, $"\"type\":\"{privateEvent}\"");
        }
        if (variant == "oversized-frame")
            input = ": " + new string('x', 270_000) + "\n\n" + input;
        if (variant is "interrupted-frame" or "partial-frame")
            input = input[..^7];

        using var model = new ModelHttpScript(input.Replace("\n", "\r\n", StringComparison.Ordinal), Answer(ChatApiKind.Responses))
        {
            ChunkSize = variant == "oversized-frame" ? 911 : 7,
            ReadFailure = variant == "interrupted-frame" ? privateFailure : null
        };
        using var http = new HttpClient(model);
        using var client = CreateModel(http, ChatApiKind.Responses);
        var approver = new McpApprover();
        var local = new FakeTool(LocalToolName);
        using var host = CreateHost(ChatApiKind.Responses, mcp, fixture, client, approver, local, new ConversationContext());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        ModelRequestDiagnosticLog.ResetForTests();
        ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = directory.Root;
        ModelRequestDiagnosticLog.Initialize();
        try
        {
            var run = await host.SubmitTurnAsync("private-prompt-marker", deadline.Token);
            await ModelRequestDiagnosticLog.FlushForTestsAsync();
            var path = Directory.GetFiles(directory.Root, "model-request-diagnostic-*.log").Single();
            var lines = (await File.ReadAllLinesAsync(path, deadline.Token))
                       .Where(line => line.Contains("|responses-stream|", StringComparison.Ordinal)).ToArray();

            Assert.That(lines, Has.Some.Contains($"side=raw stream=1 event={capture}"));
            var accepted = variant is "matching" or "different-terminal-item";
            Assert.That(run.Result!.Status, Is.EqualTo(accepted ? AgentStatus.Completed : AgentStatus.Failed));
            Assert.That(mcp.ToolsCalls, Has.Count.EqualTo(accepted ? 1 : 0));
            if (check is not null)
                Assert.That(lines, Has.Some.Contains($"side=check event={check} slot=1"));
            if (!accepted)
                Assert.That(local.ExecuteCount, Is.Zero);
            if (variant == "unmapped-done")
                Assert.That(lines, Has.Some.Contains("event=unknown sse=response.output_item.done slot=1"));

            foreach (var secret in new[]
                     {
                         privateArgument, privateEvent, privateFailure, "private-prompt-marker", ToolName, CallId, LocalCallId,
                         "fc_1", "resp_first", "test-key", ModelEndpoint, run.Id, host.Session.Id
                     })
                Assert.That(lines, Has.None.Contains(secret));

            if (check is null) return;
            var rawTerminal = lines.Single(line => line.Contains("side=raw", StringComparison.Ordinal) &&
                                                   line.Contains("event=response.completed sse=response.completed part=terminal-item slot=1", StringComparison.Ordinal));
            var sdkTerminal = lines.Single(line => line.Contains("side=sdk", StringComparison.Ordinal) &&
                                                   line.Contains("event=response.completed part=terminal-item slot=1", StringComparison.Ordinal));
            foreach (var field in new[] { "trace", "item", "call", "tool" })
                Assert.That(TraceField(rawTerminal, field), Is.EqualTo(TraceField(sdkTerminal, field)).And.Match("^[0-9A-F]+$"));

            var sdkDone = lines.SingleOrDefault(line => line.Contains("event=response.output_item.done mapped=yes slot=1", StringComparison.Ordinal));
            if (wireVariant is "missing-done" or "unmapped-done")
            {
                Assert.That(sdkDone, Is.Null);
                return;
            }
            Assert.That(sdkDone, Is.Not.Null);
            var rawDone = lines.Single(line => line.Contains("event=response.output_item.done sse=response.output_item.done slot=1", StringComparison.Ordinal));
            var sdkCall = lines.Single(line => line.Contains("event=response.output_item.done part=function-call-content slot=1", StringComparison.Ordinal));
            Assert.That(TraceField(rawDone, "item"), Is.EqualTo(TraceField(sdkDone!, "item")));
            Assert.That(TraceField(rawDone, "call"), Is.EqualTo(TraceField(sdkCall, "call")));
            Assert.That(TraceField(rawDone, "tool"), Is.EqualTo(TraceField(sdkCall, "tool")));
            Assert.That(TraceField(rawDone, "item") != TraceField(rawTerminal, "item"),
                        Is.EqualTo(variant is "different-terminal-item" or "different-terminal-item-call-id"));
        }
        finally
        {
            await ModelRequestDiagnosticLog.FlushForTestsAsync();
            ModelRequestDiagnosticLog.ResetForTests();
            ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = null;
        }
    }

    private static string TraceField(string line, string name) =>
        line.Split(' ').Single(part => part.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];
#endif

    internal static MicrosoftAiChatClient CreateModel(HttpClient http, ChatApiKind api)
    {
#if DEBUG
        var policy = ResponsesSseDiagnosticPolicy.Instance;
        return ModelHttpReplay.CreateClient(http, api, Model, ModelEndpoint, "test-key", policy);
#else
        return ModelHttpReplay.CreateClient(http, api, Model, ModelEndpoint, "test-key");
#endif
    }

    private static ChatSessionHost CreateHost(
        ChatApiKind api, McpHttpScript mcp, McpProviderFixture fixture, MicrosoftAiChatClient client, McpApprover approver,
        FakeTool local, ConversationContext context, IHostEventSink? events = null, V3TestSessionStore? store = null)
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
                                   sessionWriter: store?.CreateWriter(session.Id),
                                   mcpTools: provider);
    }

    private sealed class ModelHttpScript(params string[] replies) : ModelHttpReplay(replies)
    {
#if DEBUG
        public int ChunkSize { private get; init; }
        public string? ReadFailure { private get; init; }
#endif

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Reply(await request.Content!.ReadAsStringAsync(cancellationToken));

#if DEBUG
        protected override HttpContent CreateContent(string reply)
        {
            if (ChunkSize > 0)
            {
                var content = new StreamContent(new FragmentedSseStream(Encoding.UTF8.GetBytes(reply), ChunkSize, ReadFailure));
                content.Headers.ContentType = new("text/event-stream");
                return content;
            }
            return base.CreateContent(reply);
        }
#endif
    }

#if DEBUG
    private sealed class FragmentedSseStream(byte[] content, int chunkSize, string? failure) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var read = Math.Min(Math.Min(chunkSize, buffer.Length), content.Length - _offset);
            if (read == 0 && !buffer.IsEmpty && failure is not null) throw new IOException(failure);
            content.AsSpan(_offset, read).CopyTo(buffer);
            _offset += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
#endif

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
                "server/discover" => McpRpcReply.Discovery,
                "tools/list" => $$"""{"tools":[{"name":"search","inputSchema":{{SearchSchema}} },{"name":"closed","inputSchema":{{ClosedSchema}} }],"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" => """{"content":[{"type":"text","text":"echo: docs"}]}""",
                _ => throw new InvalidDataException($"Unexpected MCP method in the script: {method}.")
            };
            return McpRpcReply.Success(message, result);
        }
    }

    internal static string ToolRound(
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

    internal static string Answer(ChatApiKind api) => api == ChatApiKind.ChatCompletions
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
