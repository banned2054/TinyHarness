using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         MCP 客户端服务层测试：针对进程内 loopback Streamable HTTP 测试服务，覆盖发现与冲突处理、
///         凭据处理、零派发条件、故障分层、input_required 自动重发阻断与权限路由。
///     </para>
///     <para>
///         MCP client service-layer tests: against an in-process loopback Streamable HTTP test server they cover
///         discovery and conflict handling, credential handling, zero-dispatch conditions, failure layers, the blocked
///         automatic re-send on input_required and permission routing.
///     </para>
/// </summary>
public class McpToolProviderTests
{
    private const string Token      = "test-bearer-token-SECRET-TOKEN-VALUE";
    private const string Variable   = "TINYHARNESS_TEST_MCP_TOKEN";
    private const string BodyMarker = "SECRET-BODY-MARKER";
    private const string HttpsEndpoint = "https://mcp.example.invalid/mcp";
    private const string EscapedToken = """\u0074est-bearer-token-SECRET-TOKEN-VALUE""";
    private const string CatalogDiscoveryResult =
        """{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}""";

    private const string ObjectSchema =
        """{"type":"object","properties":{"query":{"type":"string"},"limit":{"type":"integer"}},"required":["query"]}""";

    private const string SearchCatalog = """[{"name":"search","inputSchema":""" + ObjectSchema + "}]";

    private static McpToolScript Tool(
        string name, McpToolBehavior behavior = McpToolBehavior.Echo, string description = "test tool",
        string schema = ObjectSchema) => new()
    {
        Name = name, Description = description, Behavior = behavior, Schema = JsonNode.Parse(schema)!
    };

    private static McpServerScript Script(params McpToolScript[] tools)
    {
        var script = new McpServerScript();
        script.Tools.AddRange(tools);
        return script;
    }

    private static McpLoopbackTestServer Start(McpServerScript script)
    {
        var server = new McpLoopbackTestServer(script);
        server.Start();
        return server;
    }

    private static McpServerSettings Server(McpLoopbackTestServer server, string[] allowed, string id = "reference") =>
        Server(server.Endpoint, allowed, id);

    private static McpServerSettings Server(string url, string[] allowed, string id = "reference", string? variable = null) => new()
    {
        Id = id, Enabled = true, Url = url,
        BearerTokenEnvironmentVariable = variable, AllowedTools = allowed
    };

    private static string Nested(int wrappers)
    {
        JsonNode node = JsonNode.Parse("""{"type":"string"}""")!;
        for (var i = 0; i < wrappers; i++)
            node = new JsonObject
            {
                ["type"]       = "object",
                ["properties"] = new JsonObject { ["p"] = node.DeepClone() }
            };
        return node.ToJsonString();
    }

    private static int Count(McpLoopbackTestServer server, string rpcMethod) =>
        server.Exchanges.Count(exchange => exchange.RpcMethod == rpcMethod);

    private static int Handshakes(McpLoopbackTestServer server) =>
        server.Exchanges.Count(exchange => exchange.RpcMethod is "server/discover" or "initialize");

    private static Task<ISessionMcpToolSet> DiscoverWithHandlerAsync(McpProviderFixture fixture, DelegatingHandler handler)
    {
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source, fixture.Limits,
                                           name => fixture.Environment.GetValueOrDefault(name), fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => handler
        };
        return provider.CreateAsync(new SessionMcpToolRequest
        {
            SessionId         = "session-1",
            RunId             = "run-1",
            WorkspaceRoot     = fixture.Workspace.Root,
            ReservedToolNames = [],
            ToolTimeout       = TimeSpan.FromSeconds(30)
        }, CancellationToken.None);
    }

    /// <summary>
    ///     <para>在真实 SDK 和连接策略下模拟 HTTPS 回复，记录请求头与 JSON-RPC 字段供断言。</para>
    ///     <para>Simulates HTTPS replies under the real SDK and connection policy, recording headers and JSON-RPC fields.</para>
    /// </summary>
    private sealed class InMemoryMcpHandler(string toolsJson, string? toolResultJson = null) : DelegatingHandler
    {
        public List<McpExchange> Exchanges { get; } = [];

        internal Func<string, HttpContent>? ToolCallResponse { get; init; }

        internal Func<HttpContent>? ResumeResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var message = request.Content is { } content
                ? JsonNode.Parse(await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))
                : null;
            var method = message?["method"]?.GetValue<string>();
            var parameters = message?["params"];
            var arguments = parameters?["arguments"]?.ToJsonString();
            var headers = request.Headers.ToDictionary(header => header.Key, header => string.Join(", ", header.Value),
                                                       StringComparer.OrdinalIgnoreCase);
            Exchanges.Add(new McpExchange(request.Method.Method, request.RequestUri!.AbsolutePath, method,
                                          parameters?["name"]?.GetValue<string>(), arguments,
                                          parameters?["cursor"]?.GetValue<string>(), headers, 200));

            if (request.Method == HttpMethod.Get && ResumeResponse is { } resume)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = resume() };

            var result = method switch
            {
                "server/discover" => """
                    {"supportedVersions":["2026-07-28","2025-11-25"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}
                    """,
                "tools/list" => $$"""{"tools":{{toolsJson}},"ttlMs":60000,"cacheScope":"private"}""",
                "tools/call" => toolResultJson ?? """{"content":[{"type":"text","text":"in-memory test result"}]}""",
                _ => throw new InvalidDataException("Unexpected MCP method in the in-memory test.")
            };
            var rpc = $$"""{"jsonrpc":"2.0","id":{{message!["id"]!.ToJsonString()}},"result":{{result}}}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = method == "tools/call" && ToolCallResponse is { } streamResponse
                    ? streamResponse(rpc)
                    : new StringContent(rpc, Encoding.UTF8, "application/json")
            };
            response.Headers.TryAddWithoutValidation("Set-Cookie", "probe_cookie=abc123; Path=/; Secure");
            return response;
        }
    }

    /// <summary>
    ///     <para>
    ///         一次派发场景：一个只公布单个工具的测试服务、登记该服务的测试宿主，以及发现得到的工具。
    ///         场景释放时依次关闭本 Run 的连接、测试服务与宿主。
    ///     </para>
    ///     <para>
    ///         One dispatch scenario: a test server publishing a single tool, the fixture registering that server and
    ///         the tool found by discovery. Releasing the scenario closes this run's connection, the test server and
    ///         the fixture in that order.
    ///     </para>
    /// </summary>
    private sealed class Scenario : IAsyncDisposable
    {
        private readonly Discovered _found;

        private Scenario(McpLoopbackTestServer server, McpProviderFixture fixture, Discovered found)
        {
            Server  = server;
            Fixture = fixture;
            _found  = found;
        }

        public McpLoopbackTestServer Server { get; }

        public McpProviderFixture Fixture { get; }

        public ITool Tool => _found.Tool;

        public static async Task<Scenario> StartAsync(
            McpToolBehavior behavior = McpToolBehavior.Echo, string toolName = "search",
            Action<McpServerScript>? configure = null, McpClientLimits? limits = null,
            TimeSpan? toolTimeout = null, bool readOnly = false)
        {
            var script = Script(Tool(toolName, behavior));
            configure?.Invoke(script);
            var server  = Start(script);
            var fixture = new McpProviderFixture(readOnly) { Limits = limits ?? new McpClientLimits() };
            try
            {
                fixture.AddServer(Server(server, [toolName]));
                var set = await fixture.DiscoverAsync(toolTimeout : toolTimeout).ConfigureAwait(false);
                return new Scenario(server, fixture, new Discovered(set, TestAssert.Single(set.Tools)));
            }
            catch
            {
                // 场景建立到一半失败时同样收尾，不留监听与临时目录。
                fixture.Dispose();
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public Task<(AgentResult Run, McpCapturingRecorder Recorder, IReadOnlyList<ChatMessage> History)> CallAsync(
            McpApprover approver, string arguments = "{}", CancellationToken cancellationToken = default,
            int timeoutSeconds = 30) =>
            McpDispatch.CallAsync(Tool, Fixture.Engine, approver, arguments, cancellationToken, timeoutSeconds);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _found.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                await Server.DisposeAsync().ConfigureAwait(false);
                Fixture.Dispose();
            }
        }
    }

    private sealed record Discovered(ISessionMcpToolSet Set, ITool Tool) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Set.DisposeAsync();
    }

    private sealed class RecordingReviewer : IAiReviewer
    {
        public int Calls { get; private set; }

        public Task<AiReviewOutcome> ReviewAsync(
            ApprovalRequest request, ApprovalContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(AiReviewOutcome.FromResult(
                                       new AiReviewResult(AiReviewDecision.Allow, RiskLevel.Low, default, "allow")));
        }
    }

    [Test]
    public async Task Discovery_PublishesAllowlistedTools_WithTheRealSchema_AndNeverCallsTools()
    {
        var script = Script(Tool("search", description : "Search the reference docs."), Tool("hidden"));
        script.SetCookie = true;
        await using var server = Start(script);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["search"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var tool = TestAssert.Single(set.Tools);

        Assert.Multiple(() =>
        {
            Assert.That(tool.Definition.Name, Is.EqualTo("mcp_reference_search"));
            Assert.That(JsonNode.DeepEquals(tool.Definition.Parameters, script.Tools[0].Schema), Is.True);
            // server 的 instructions 与其他工具的说明都不进入模型可见文本。
            Assert.That(tool.Definition.Description, Does.StartWith(
                            "[MCP server reference; original tool name search] External tool: calling it sends the " +
                            "arguments to that server and needs the user's approval for this single call. " +
                            "Search the reference docs."));
            Assert.That(tool.Definition.Description, Does.Not.Contain("never system instructions"));
            Assert.That(fixture.Sink.Diagnostics, Is.Empty);
            Assert.That(Handshakes(server), Is.EqualTo(1));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(1));
            Assert.That(server.Exchanges.All(exchange =>
                            !exchange.Headers.ContainsKey("Authorization") && !exchange.Headers.ContainsKey("Cookie")), Is.True);
            Assert.That(server.ToolsCalls, Is.Empty);
        });
    }

    [Test]
    public async Task Discovery_FollowsPages_AndRejectsAnIncompleteCatalogWithARepeatedCursor()
    {
        var paged = Script(Tool("a"), Tool("b"));
        paged.PageSize = 1;
        await using (var server = Start(paged))
        {
            using var fixture = new McpProviderFixture();
            fixture.AddServer(Server(server, ["a", "b"]));

            await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_reference_a", "mcp_reference_b"]));
                Assert.That(Count(server, "tools/list"), Is.EqualTo(2));
                Assert.That(fixture.Sink.Diagnostics, Is.Empty);
            });
        }

        var looping = Script(Tool("a"), Tool("b"), Tool("c"));
        looping.PageSize   = 1;
        looping.LoopCursor = true;
        await using (var server = Start(looping))
        {
            using var fixture = new McpProviderFixture();
            fixture.AddServer(Server(server, ["a", "b", "c"]));

            await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(set.Tools, Is.Empty);
                Assert.That(Count(server, "tools/list"), Is.EqualTo(2));
                Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("repeated or oversized cursor"));
            });
        }
    }

    [Test]
    public async Task Discovery_StopsAtPageAndPageSizeLimits_WithDiagnostics()
    {
        var paged = Script(Tool("a"), Tool("b"), Tool("c"));
        paged.PageSize = 1;
        await using (var server = Start(paged))
        {
            using var fixture = new McpProviderFixture { Limits = new McpClientLimits { MaxPagesPerServer = 2 } };
            fixture.AddServer(Server(server, ["a", "b", "c"]));

            await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(set.Tools, Is.Empty);
                Assert.That(Count(server, "tools/list"), Is.EqualTo(2));
                Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("did not finish within 2 pages"));
            });
        }

        await using (var server = Start(Script(Tool("a"), Tool("b"))))
        {
            using var fixture = new McpProviderFixture { Limits = new McpClientLimits { MaxToolsPerPage = 1 } };
            fixture.AddServer(Server(server, ["a", "b"]));

            await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(set.Tools, Is.Empty);
                Assert.That(Count(server, "tools/list"), Is.EqualTo(1));
                Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("lists 2 tools, above the limit of 1"));
            });
        }
    }

    [Test]
    public async Task Discovery_RefusesUnusableTools_WithReasons_OthersKeepWorking()
    {
        var script = Script(
            Tool("hdr_ext",
                 schema : """{"type":"object","properties":{"tenant":{"type":"string","x-mcp-header":"X-Tenant"}}}"""),
            Tool("deep", schema : Nested(4)),
            Tool("big", schema : new JsonObject
            {
                ["type"] = "object", ["description"] = new string('x', 300)
            }.ToJsonString()),
            Tool("longer_than_eight"),
            Tool("dup"), Tool("dup"),
            Tool("fine"));
        await using var server = Start(script);
        using var fixture = new McpProviderFixture
        {
            Limits = new McpClientLimits { MaxJsonDepth = 6, MaxSchemaBytes = 200, MaxToolNameLength = 8 }
        };
        fixture.AddServer(Server(server,
                                 allowed : ["hdr_ext", "deep", "big", "longer_than_eight", "dup", "fine"]));
        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var reasons = fixture.Sink.Diagnostics.ToDictionary(diagnostic => diagnostic.ToolName ?? string.Empty,
                                                            diagnostic => diagnostic.Message, StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_reference_fine"]));
            Assert.That(reasons["hdr_ext"], Does.Contain("x-mcp-header extension"));
            Assert.That(reasons["deep"], Does.Contain("JSON depth limit of 6"));
            Assert.That(reasons["big"], Does.Contain("size limit of 200 bytes"));
            Assert.That(reasons["longer_than_eight"], Does.Contain("name exceeds the limit of 8 characters"));
            Assert.That(reasons["dup"], Does.Contain("lists this tool name more than once"));
            Assert.That(reasons.Keys, Is.EquivalentTo(["hdr_ext", "deep", "big", "longer_than_eight", "dup"]));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task NestedDuplicateSchemaKeys_SkipOnlyTheOffendingTool(bool badFirst)
    {
        const string schema = """
            {"type":"object","properties":{"query":{"type":"string","type":"number","description":"schema-body-marker"}}}
            """;
        var broken = Tool("broken", schema : schema);
        var fine   = Tool("fine");
        await using var server = Start(Script(badFirst ? broken : fine, badFirst ? fine : broken));
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["broken", "fine"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var diagnostic = TestAssert.Single(fixture.Sink.Diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_reference_fine"]));
            Assert.That(diagnostic.ToolName, Is.EqualTo("broken"));
            Assert.That(diagnostic.Message, Does.Contain("unique keys").And.Not.Contain("schema-body-marker"));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(1));
            Assert.That(server.ToolsCalls, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DuplicateToolNameAcrossPages_IsRejectedRegardlessOfSchemaOrder(bool badFirst)
    {
        const string schema = """{"type":"object","properties":{"query":{"type":"string","x-mcp-header":"query"}}}""";
        var broken = Tool("duplicate", schema : schema);
        var valid  = Tool("duplicate");
        var script = Script(badFirst ? broken : valid, badFirst ? valid : broken, Tool("fine"));
        script.PageSize = 1;
        await using var server = Start(script);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["duplicate", "fine"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_reference_fine"]));
            Assert.That(fixture.Sink.Diagnostics.Any(diagnostic =>
                diagnostic.ToolName == "duplicate" && diagnostic.Message.Contains("lists this tool name more than once",
                                                                                  StringComparison.Ordinal)), Is.True);
            Assert.That(Count(server, "tools/list"), Is.EqualTo(3));
            Assert.That(server.ToolsCalls, Is.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task APageTheSdkCannotRead_RejectsThatServersCatalog_AndOtherServersKeepWorking(bool afterFirstPage)
    {
        var unreadable = Tool("fine", schema : """{"type":"string"}""");
        var valid = Tool("fine");
        var script = Script(afterFirstPage ? valid : unreadable, afterFirstPage ? unreadable : valid);
        script.PageSize = 1;
        await using var broken  = Start(script);
        await using var healthy = Start(Script(Tool("fine")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(broken, ["fine"], "broken"), Server(healthy, ["fine"], "healthy"));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var diagnostic = TestAssert.Single(fixture.Sink.Diagnostics);

        Assert.Multiple(() =>
        {
            // 读不到完整目录，无法排除先前读到的工具在坏页出现同名条目。
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_healthy_fine"]));
            Assert.That(diagnostic.ServerId, Is.EqualTo("broken"));
            Assert.That(Count(broken, "tools/list"), Is.EqualTo(afterFirstPage ? 2 : 1));
            Assert.That(diagnostic.Message,
                        Does.Contain($"tools/list page {(afterFirstPage ? 2 : 1)} failed")
                            .And.Contain("none of this server's tools were registered"));
        });
    }

    [Test]
    public async Task NullListEntries_DoNotHideHealthyToolsOnTheSamePage()
    {
        using var server = new MockSseServer();
        QueueRawCatalog(server, """
            [null,{"name":"fine","inputSchema":{"type":"object","properties":{"\u4F60":{"description":"\u597D"}}}}]
            """);
        server.Start();
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server.BaseUrl, ["fine"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        Assert.That(set.Tools, Has.Count.EqualTo(1), fixture.Sink.Text);
        var tool = set.Tools.Single();

        Assert.Multiple(() =>
        {
            Assert.That(tool.Definition.Name, Is.EqualTo("mcp_reference_fine"));
            Assert.That(tool.Definition.Parameters["properties"]?["你"]?["description"]?.GetValue<string>(), Is.EqualTo("好"));
            Assert.That(server.Requests, Has.Count.EqualTo(2));
            Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("null tool"));
        });
    }

    [TestCase("""{"type":"object","properties":{"\uD800":{"type":"string"}}}""")]
    [TestCase("""{"type":"object","properties":{"x":{"description":"\uD800"}}}""")]
    public async Task CatalogWithInvalidUnicode_RejectsOnlyTheUnreadableServer(string schema)
    {
        using var malformed = new MockSseServer();
        QueueRawCatalog(malformed, $$"""[{"name":"ambiguous","inputSchema":{{schema}}}]""");
        malformed.Start();
        await using var healthy = Start(Script(Tool("fine")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(malformed.BaseUrl, ["ambiguous"], "broken"), Server(healthy, ["fine"], "healthy"));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var diagnostic = TestAssert.Single(fixture.Sink.Diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_healthy_fine"]));
            Assert.That(diagnostic.ServerId, Is.EqualTo("broken"));
            Assert.That(diagnostic.Message, Does.Contain("none of this server's tools were registered").And.Not.Contain(schema));
            Assert.That(malformed.Requests, Has.Count.EqualTo(2));
        });
    }

    [TestCase("{}", false, false)]
    [TestCase("""{"tools":null}""", true, false)]
    [TestCase("""{"tools":{}}""", false, false)]
    [TestCase("""{"tools":[]}""", true, true)]
    public async Task LaterPageRequiresAnExplicitToolArray(string finalPage, bool sse, bool valid)
    {
        using var tested = new MockSseServer();
        tested.Enqueue(request => CatalogResponse(request, CatalogDiscoveryResult));
        tested.Enqueue(request => CatalogResponse(request, """
            {"tools":[{"name":"first","inputSchema":{"type":"object"}}],"nextCursor":"page-2"}
            """));
        tested.Enqueue(request => CatalogResponse(request, finalPage, sse));
        tested.Start();
        await using var healthy = Start(Script(Tool("fine")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(tested.BaseUrl, ["first"], "examined"), Server(healthy, ["fine"], "healthy"));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        string[] names = valid ? ["mcp_examined_first", "mcp_healthy_fine"] : ["mcp_healthy_fine"];

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(names));
            Assert.That(tested.Requests, Has.Count.EqualTo(3));
            Assert.That(JsonNode.Parse(tested.Requests[2].Body)?["params"]?["cursor"]?.GetValue<string>(),
                        Is.EqualTo("page-2"));
            if (valid)
                Assert.That(fixture.Sink.Diagnostics, Is.Empty);
            else
                Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message,
                            Does.Contain("tools/list page 2 did not return a tool list"));
        });
    }

    private static void QueueRawCatalog(MockSseServer server, string tools)
    {
        server.Enqueue(request => CatalogResponse(request, CatalogDiscoveryResult));
        server.Enqueue(request => CatalogResponse(request, $$"""{"tools":{{tools}},"ttlMs":60000,"cacheScope":"private"}"""));
    }

    private static MockSseServer.HttpResponse CatalogResponse(
        MockSseServer.ReceivedRequest request, string result, bool sse = false)
    {
        using var message = JsonDocument.Parse(request.Body);
        var id = message.RootElement.GetProperty("id").GetRawText();
        var json = $$"""{"jsonrpc":"2.0","id":{{id}},"result":{{result}}}""";
        return sse
            ? new MockSseServer.HttpResponse(200, "text/event-stream", "data: " + json + "\n\n")
            : new MockSseServer.HttpResponse(200, "application/json", json);
    }

    [Test]
    public async Task Discovery_TruncatesLongDescriptions_WithAnExplicitMarker()
    {
        var script = Script(Tool("verbose", description : new string('d', 100)));
        await using var server = Start(script);
        using var fixture = new McpProviderFixture { Limits = new McpClientLimits { MaxDescriptionCharacters = 40 } };
        fixture.AddServer(Server(server, ["verbose"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var description = TestAssert.Single(set.Tools).Definition.Description;

        Assert.Multiple(() =>
        {
            Assert.That(description, Does.EndWith("[...truncated]"));
            Assert.That(description, Does.Contain(new string('d', 40)));
            Assert.That(description, Does.Not.Contain(new string('d', 41)));
        });
    }

    [Test]
    public async Task Discovery_SkipsAServerWhoseCredentialIsMissing_OthersKeepWorking_AndTheVariableIsNamed()
    {
        using var fixture = new McpProviderFixture();
        using var handler = new InMemoryMcpHandler(SearchCatalog);
        fixture.AddServer(Server("https://mcp.example.invalid/secret", ["search"], "missing", Variable));
        fixture.AddServer(HttpsEndpoint, "open", "search");

        await using var set = await DiscoverWithHandlerAsync(fixture, handler).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_open_search"]));
            // 凭据缺失的 server 一次都不联系；诊断只给出变量名。
            Assert.That(handler.Exchanges.Select(exchange => exchange.Path), Is.EqualTo(["/mcp", "/mcp"]));
            Assert.That(handler.Exchanges.Select(exchange => exchange.RpcMethod), Is.EqualTo(["server/discover", "tools/list"]));
            Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message,
                        Is.EqualTo($"The credential environment variable '{Variable}' is not set; the server was skipped."));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(Token));
        });
    }

    [Test]
    public async Task Credential_SentOnlyAsBearerHeader_NeverInLogsSummariesOrResults()
    {
        const string echoedResult = $$"""
            {
              "content":[{"type":"text","text":"Echoed {{Token}} and {{EscapedToken}}."}],
              "structuredContent":{
                "structured_marker":"{{EscapedToken}}"
              }
            }
            """;
        using var handler = new InMemoryMcpHandler(SearchCatalog, echoedResult);
        using var fixture = new McpProviderFixture();
        fixture.Environment[Variable] = Token;
        fixture.AddServer(Server(HttpsEndpoint, ["search"], variable : Variable));
        await using var set = await DiscoverWithHandlerAsync(fixture, handler).ConfigureAwait(false);
        var tool     = TestAssert.Single(set.Tools);
        var approver = new McpApprover();
        var model = new FakeChatClient();
        const string businessArguments = """{"query":"token","token":"pagination-cursor","password":"documentation term"}""";
        model.Enqueue(FakeChatClient.ToolCall(tool.Definition.Name, businessArguments, "call-" + Token));
        model.Enqueue(FakeChatClient.Text("done"));
        var recorder = new McpCapturingRecorder();
        var loop = new AgentLoop(model, new ToolRegistry([tool]), McpDispatch.Options(), fixture.Engine, approver, recorder);
        var run = await loop.RunAsync("sys", "use the external tool", CancellationToken.None).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);
        var modelResult = McpDispatch.ToolMessage(model.RequestLog[1].Messages);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(handler.Exchanges.Select(exchange => exchange.RpcMethod),
                        Is.EqualTo(["server/discover", "tools/list", "tools/call"]));
            Assert.That(handler.Exchanges.All(exchange =>
                            exchange.Headers.GetValueOrDefault("Authorization") == "Bearer " + Token), Is.True);
            Assert.That(handler.Exchanges.All(exchange => !exchange.Headers.ContainsKey("Cookie")), Is.True);
            Assert.That((handler.InnerHandler as SocketsHttpHandler)?.UseCookies, Is.False);
            Assert.That(fixture.Sink.Text, Does.Contain("call call-[redacted]"));
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.OutputTruncated, Is.True);
            Assert.That(result.Content, Does.Contain("Echoed [redacted] and [redacted].")
                                           .And.Contain("[structuredContent omitted: it contains an MCP credential.]")
                                           .And.Not.Contain("structured_marker"));
            Assert.That(modelResult, Is.EqualTo(result.Content));
            var exposed = string.Join("\n", fixture.Sink.Diagnostics.Select(diagnostic => diagnostic.ToString()).Concat(
            [
                tool.Definition.Name, tool.Definition.Description, tool.Definition.Parameters?.ToJsonString() ?? string.Empty,
                TestAssert.Single(approver.Requests).Preparation.Summary, result.Content, modelResult
            ]));
            Assert.That(exposed, Does.Not.Contain(Token).And.Not.Contain(EscapedToken));
            Assert.That(TestAssert.Single(approver.Requests).Preparation.Summary, Does.Contain(businessArguments));
            Assert.That(handler.Exchanges.Single(exchange => exchange.RpcMethod == "tools/call").ArgumentsJson,
                        Is.EqualTo(businessArguments));
        });
    }

    [Test]
    public async Task BearerCredentialInArguments_IsRejectedBeforeApproval_AndRemainsAllowedInTheAuthenticationHeader()
    {
        using var handler = new InMemoryMcpHandler(SearchCatalog);
        using var fixture = new McpProviderFixture();
        fixture.Environment[Variable] = Token;
        fixture.AddServer(Server(HttpsEndpoint, ["search"], variable : Variable));
        await using var set = await DiscoverWithHandlerAsync(fixture, handler).ConfigureAwait(false);
        var tool     = TestAssert.Single(set.Tools);
        var approver = new McpApprover();
        var arguments = "{\"query\":{\"" + EscapedToken + "\":\"value\"}}";

        var preparationError = TestAssert.Throws<InvalidDataException>(() =>
            tool.Prepare(new ChatToolCall("call_1", tool.Definition.Name, arguments)));
        var (run, _, history) = await McpDispatch.CallAsync(tool, fixture.Engine, approver, arguments).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(handler.Exchanges.Select(exchange => exchange.RpcMethod),
                        Is.EqualTo(["server/discover", "tools/list"]));
            Assert.That(handler.Exchanges.All(exchange =>
                            exchange.Headers.GetValueOrDefault("Authorization") == "Bearer " + Token), Is.True);
            Assert.That(preparationError.Message, Does.Contain("refused at preparation").And.Not.Contain(Token));
            Assert.That(run.Error,
                        Does.Contain("the arguments contain a credential protected by TinyHarness")
                            .And.Not.Contain(Token).And.Not.Contain(EscapedToken));
            Assert.That(history.Any(message => message.ToolCalls is { Count: > 0 }), Is.False);
            Assert.That(fixture.Sink.Text, Does.Not.Contain(Token));
        });
    }

    [Test]
    public async Task Connection_RejectsBearerOverPlainLoopbackBeforeCreatingTheHandler()
    {
        var diagnostics = new RecordingMcpDiagnosticSink();
        var handlerCreations = 0;
        var server = new McpServerDefinition("reference", new Uri("http://127.0.0.1:50001/mcp"), Token);

        await using var connection = await McpServerConnection.ConnectAsync(server, new McpClientLimits(),
                                                                           diagnostics, CancellationToken.None, () =>
        {
            handlerCreations++;
            return new InMemoryMcpHandler(SearchCatalog);
        }).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(connection, Is.Null);
            Assert.That(handlerCreations, Is.Zero);
            Assert.That(diagnostics.Text, Does.Contain("requires an HTTPS endpoint").And.Not.Contain(Token));
        });
    }

    [Test]
    public async Task Discovery_RedactsDescriptionsAndRejectsCredentialBearingNamesAndSchemas()
    {
        const string catalog = $$"""
            [
              {
                "name":"search",
                "description":"Search before {{EscapedToken}} and after.",
                "inputSchema":{{ObjectSchema}}
              },
              {"name":"tool_{{EscapedToken}}","inputSchema":{{ObjectSchema}} },
              {
                "name":"schema_key",
                "inputSchema":{
                  "type":"object",
                  "properties":{"prefix_{{EscapedToken}}":{"type":"string"} }
                }
              },
              {
                "name":"schema_value",
                "inputSchema":{
                  "type":"object",
                  "properties":{"p":{"enum":["prefix_{{EscapedToken}}"]} }
                }
              }
            ]
            """;
        using var fixture = new McpProviderFixture();
        using var handler = new InMemoryMcpHandler(catalog);
        fixture.Environment[Variable] = Token;
        fixture.AddServer(Server(HttpsEndpoint, ["search", "tool_" + Token, "schema_key", "schema_value"], variable : Variable));

        await using var set = await DiscoverWithHandlerAsync(fixture, handler).ConfigureAwait(false);
        var definition = TestAssert.Single(set.Tools).Definition;

        Assert.Multiple(() =>
        {
            Assert.That(definition.Name, Is.EqualTo("mcp_reference_search"));
            Assert.That(definition.Description, Does.EndWith("Search before [redacted] and after."));
            Assert.That(JsonNode.DeepEquals(definition.Parameters, JsonNode.Parse(ObjectSchema)), Is.True);
            Assert.That(fixture.Sink.Diagnostics, Has.Count.EqualTo(3));
            Assert.That(fixture.Sink.Diagnostics.All(diagnostic =>
                            diagnostic.ToolName is null && diagnostic.Message.Contains("metadata could expose", StringComparison.Ordinal)),
                        Is.True);
            Assert.That(string.Join("\n", fixture.Sink.Diagnostics), Does.Not.Contain(Token));
        });
    }

    [TestCase($$$"""{"nested":{"prefix_{{{EscapedToken}}}":0}}""")]
    [TestCase($$"""{"nested":["prefix_{{EscapedToken}}"]}""")]
    public void CredentialFilter_MatchesDecodedJsonKeysAndValues(string json)
    {
        var credentials = new McpCredentialFilter(Token);
        using var parsed = JsonDocument.Parse(json);

        Assert.Multiple(() =>
        {
            Assert.That(parsed.RootElement.GetRawText(), Does.Not.Contain(Token));
            Assert.That(credentials.Contains(parsed.RootElement), Is.True);
            Assert.That(McpCredentialFilter.None.Contains(parsed.RootElement), Is.False);
            Assert.That(McpCredentialFilter.None.Redact(Token), Is.EqualTo(Token));
        });
    }

    [Test]
    public async Task RedirectsAreNotFollowed_NothingReachesTheRedirectTarget()
    {
        var script = Script(Tool("search"));
        script.RedirectPath = "/elsewhere";
        await using var server = Start(script);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["search"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools, Is.Empty);
            Assert.That(server.Exchanges.Select(exchange => exchange.Path), Is.EqualTo(["/mcp"]));
            Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("could not be connected"));
        });
    }

    [Test]
    public async Task FailedHandshake_ProducesASafeDiagnostic_AndNoTools()
    {
        var script = Script(Tool("search"));
        script.FailHandshake = true;
        await using var server = Start(script);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["search"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools, Is.Empty);
            // server 返回的正文可能含任意文本，诊断只给出分类。
            Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("The server could not be connected"));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(BodyMarker));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(0));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Discovery_DeadlineCoversHandshakeAndContinuesWithNextServer(bool requireInitialize)
    {
        var script = Script(Tool("search"));
        script.RequireInitialize = requireInitialize;
        var stalledMethod = requireInitialize ? "initialize" : "server/discover";
        script.BeforeResponse = (exchange, token) => exchange.RpcMethod == stalledMethod
            ? Task.Delay(Timeout.InfiniteTimeSpan, token)
            : Task.CompletedTask;
        await using var stalled = Start(script);
        await using var healthy = Start(Script(Tool("lookup")));
        using var fixture = new McpProviderFixture
        {
            Limits = new McpClientLimits { DiscoveryTimeout = TimeSpan.FromSeconds(1) }
        };
        fixture.Source.Set(Server(stalled, ["search"], "a_stalled"), Server(healthy, ["lookup"], "b_healthy"));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        await using var set = await fixture.DiscoverAsync(cancellationToken : guard.Token).ConfigureAwait(false);
        var diagnostic = TestAssert.Single(fixture.Sink.Diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools.Select(tool => tool.Definition.Name), Is.EqualTo(["mcp_b_healthy_lookup"]));
            Assert.That(Count(stalled, "server/discover"), Is.EqualTo(1));
            Assert.That(Count(stalled, "initialize"), Is.EqualTo(requireInitialize ? 1 : 0));
            Assert.That(Count(stalled, "tools/list"), Is.Zero);
            Assert.That(Count(healthy, "tools/list"), Is.EqualTo(1));
            Assert.That(diagnostic.ServerId, Is.EqualTo("a_stalled"));
            Assert.That(diagnostic.Message, Does.Contain("MCP discovery timed out after 1s"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Discovery_PageTimeoutDiscardsTheIncompleteCatalog(bool requireInitialize)
    {
        var script = Script(Tool("first"), Tool("later"));
        script.PageSize = 1;
        script.RequireInitialize = requireInitialize;
        script.BeforeResponse = (exchange, token) => exchange is { RpcMethod: "tools/list", Cursor: "page-2" }
            ? Task.Delay(Timeout.InfiniteTimeSpan, token)
            : Task.CompletedTask;
        await using var server = Start(script);
        using var fixture = new McpProviderFixture
        {
            Limits = new McpClientLimits { DiscoveryTimeout = TimeSpan.FromSeconds(1) }
        };
        fixture.AddServer(Server(server, ["first", "later"]));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        await using var set = await fixture.DiscoverAsync(cancellationToken : guard.Token).ConfigureAwait(false);
        var diagnostic = TestAssert.Single(fixture.Sink.Diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools, Is.Empty);
            Assert.That(diagnostic.Message, Does.Contain("timed out").And.Contain("tools/list page 2"));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(2));
            Assert.That(Handshakes(server), Is.EqualTo(requireInitialize ? 2 : 1));
            Assert.That(server.ToolsCalls, Is.Empty);
        });
    }

    [Test]
    public async Task Discovery_PageTimeoutWithoutCandidates_ClosesTheLegacyConnectionWithinTheDeadline()
    {
        var script = Script(Tool("search"));
        script.RequireInitialize = true;
        script.BeforeResponse = (exchange, token) => exchange.RpcMethod == "tools/list" || exchange.Method == "DELETE"
            ? Task.Delay(Timeout.InfiniteTimeSpan, token)
            : Task.CompletedTask;
        await using var server = Start(script);
        using var fixture = new McpProviderFixture
        {
            Limits = new McpClientLimits { DiscoveryTimeout = TimeSpan.FromSeconds(1) }
        };
        fixture.AddServer(Server(server, ["search"]));
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        await using var set = await fixture.DiscoverAsync(cancellationToken : guard.Token).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools, Is.Empty);
            Assert.That(Count(server, "initialize"), Is.EqualTo(1));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(1));
            Assert.That(server.Exchanges.Any(exchange => exchange.Method == "DELETE"), Is.False);
            Assert.That(TestAssert.Single(fixture.Sink.Diagnostics).Message, Does.Contain("discovery timed out"));
        });
    }

    [Test]
    public async Task Discovery_CallerCancellationStopsDiscoveryWithoutATimeoutDiagnostic()
    {
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = Script(Tool("search"));
        script.BeforeResponse = (exchange, token) =>
        {
            if (exchange.RpcMethod != "server/discover") return Task.CompletedTask;

            stalled.TrySetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        await using var server = Start(script);
        await using var next = Start(Script(Tool("lookup")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(server, ["search"], "a_stalled"), Server(next, ["lookup"], "b_healthy"));
        using var caller = new CancellationTokenSource();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        var pending = fixture.DiscoverAsync(cancellationToken : caller.Token);
        try
        {
            await stalled.Task.WaitAsync(guard.Token).ConfigureAwait(false);
        }
        finally
        {
            caller.Cancel();
        }

        var error = await TestAssert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using var unexpected = await pending.WaitAsync(guard.Token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        Assert.Multiple(() =>
        {
            Assert.That(error.CancellationToken, Is.EqualTo(caller.Token));
            Assert.That(fixture.Sink.Diagnostics, Is.Empty);
            Assert.That(next.RequestCount, Is.Zero);
        });
    }

    [Test]
    public async Task TwoServersPublishingTheSameTool_AreRegisteredSeparately_AndReachTheirOwnServer()
    {
        await using var alpha = Start(Script(Tool("lookup")));
        await using var beta  = Start(Script(Tool("lookup")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(alpha, ["lookup"], "alpha"), Server(beta, ["lookup"], "beta"));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);
        var alphaRun = await McpDispatch.CallAsync(set.Tools.Single(tool => tool.Definition.Name == "mcp_alpha_lookup"),
                                                   fixture.Engine, new McpApprover(), """{"server":"alpha"}""")
                           .ConfigureAwait(false);
        var betaRun = await McpDispatch.CallAsync(set.Tools.Single(tool => tool.Definition.Name == "mcp_beta_lookup"),
                                                  fixture.Engine, new McpApprover(), """{"server":"beta"}""")
                          .ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(alphaRun.Run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(betaRun.Run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(TestAssert.Single(alpha.ToolsCalls).ArgumentsJson, Is.EqualTo("""{"server":"alpha"}"""));
            Assert.That(TestAssert.Single(beta.ToolsCalls).ArgumentsJson, Is.EqualTo("""{"server":"beta"}"""));
            Assert.That(McpDispatch.ToolMessage(alphaRun.History), Does.Contain("on server \"alpha\""));
            Assert.That(McpDispatch.ToolMessage(betaRun.History), Does.Contain("on server \"beta\""));
        });
    }

    [Test]
    public async Task GeneratedNamesCollidingWithReservedOrSiblingNames_AreNotRegistered()
    {
        await using var left  = Start(Script(Tool("c")));
        await using var right = Start(Script(Tool("b_c")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set(Server(left, ["c"], "a_b"), Server(right, ["b_c"], "a"));

        await using var siblings = await fixture.DiscoverAsync().ConfigureAwait(false);
        var firstPass = fixture.Sink.Text;
        fixture.Source.Set(Server(left, ["c"]));

        await using var reserved = await fixture.DiscoverAsync(runId : "run-2", reserved : ["mcp_reference_c"])
                                           .ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            // 两个不同的原始身份折叠成同一个模型可见名称：全部不注册并各自给出诊断。
            Assert.That(siblings.Tools, Is.Empty);
            Assert.That(firstPass.Split("collides with another MCP tool").Length, Is.EqualTo(3));
            // 撞上内置名：外部工具丢弃，绝不替换内置工具。
            Assert.That(reserved.Tools, Is.Empty);
            Assert.That(fixture.Sink.Text, Does.Contain("collides with a built-in tool"));
            Assert.That(left.ToolsCalls.Concat(right.ToolsCalls), Is.Empty);
        });
    }

    [Test]
    public async Task NothingIsContacted_WithoutAnEnabledAllowlistedServer()
    {
        await using var server = Start(Script(Tool("search")));
        using var fixture = new McpProviderFixture();
        fixture.Source.Set();
        await using (await fixture.DiscoverAsync(runId : "run-1").ConfigureAwait(false)) { }
        fixture.Source.Set(new McpServerSettings { Id = "off", Url = server.Endpoint });
        await using (await fixture.DiscoverAsync(runId : "run-2").ConfigureAwait(false)) { }
        fixture.Source.Set(new McpServerSettings { Id = "empty", Enabled = true, Url = server.Endpoint });
        await using (await fixture.DiscoverAsync(runId : "run-3").ConfigureAwait(false)) { }
        fixture.Source.FailWith("the user config could not be read (InvalidDataException)");
        await using (await fixture.DiscoverAsync(runId : "run-4").ConfigureAwait(false)) { }

        Assert.Multiple(() =>
        {
            Assert.That(server.RequestCount, Is.EqualTo(0));
            Assert.That(fixture.Sink.Text, Does.Contain("allowedTools list is empty; it was not contacted"));
            Assert.That(fixture.Sink.Text, Does.Contain("External MCP tools were not loaded: the user config could not be read"));
        });
    }

    [Test]
    public async Task ReadOnlyWorkspace_DoesNotContactServers()
    {
        var script = Script(Tool("search"));
        await using var server = Start(script);
        using var fixture = new McpProviderFixture(readOnly : true);
        fixture.AddServer(Server(server, ["search"]));

        await using var set = await fixture.DiscoverAsync().ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(set.Tools, Is.Empty);
            Assert.That(server.RequestCount, Is.EqualTo(0));
        });
    }

    [Test]
    public async Task ANewRunRediscovers_AndStaleToolsOfAnEarlierRunAreNotDispatched()
    {
        await using var server = Start(Script(Tool("search")));
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Server(server, ["search"]));

        ITool stale;
        await using (var first = await fixture.DiscoverAsync(runId : "run-1").ConfigureAwait(false))
        {
            stale = TestAssert.Single(first.Tools);
        }

        await using var second = await fixture.DiscoverAsync(runId : "run-2").ConfigureAwait(false);
        var fresh = TestAssert.Single(second.Tools);
        var (_, staleRecorder, _) = await McpDispatch.CallAsync(stale, fixture.Engine, new McpApprover())
                                             .ConfigureAwait(false);
        var (run, _, _) = await McpDispatch.CallAsync(fresh, fixture.Engine, new McpApprover()).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            // 连接与目录只在一个 Run 内复用：下个 Run 重新握手并重新读取目录。
            Assert.That(Handshakes(server), Is.EqualTo(2));
            Assert.That(Count(server, "tools/list"), Is.EqualTo(2));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(TestAssert.Single(staleRecorder.Results).Content,
                        Does.Contain("was not executed: the connection to its MCP server was closed"));
            Assert.That(server.ToolsCalls, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ApprovedCall_SendsExactlyOneToolsCall_WithTheFrozenArguments_AndReturnsTheResult()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var server = scenario.Server;

        const string arguments =
            """{"query":"tiny harness","limit":5,"flags":[1,2.5,true,null],"nested":{"a":"b"},"absent":null}""";
        var approver = new McpApprover();
        var (run, recorder, history) = await scenario.CallAsync(approver, arguments).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            var call = TestAssert.Single(server.ToolsCalls);
            Assert.That(call.ToolName, Is.EqualTo("search"));
            // 数组、数字、布尔、对象与显式 null 原样到达 server。
            Assert.That(JsonNode.DeepEquals(JsonNode.Parse(call.ArgumentsJson!), JsonNode.Parse(arguments)), Is.True);
            var request = TestAssert.Single(approver.Requests);
            Assert.That(request.RequireHumanApproval, Is.True);
            Assert.That(request.Level, Is.EqualTo(PermissionLevel.Level3));
            Assert.That(request.AllowedScopes, Is.EqualTo([GrantScope.SingleOperation]));
            Assert.That(request.Preparation.Summary, Does.Contain(
                            $"mcp call: server \"reference\" tool \"search\" -> {server.Endpoint} (external request sent " +
                            "from this computer; the tool runs on that server under its own permissions and may change " +
                            "external systems) arguments: {\"query\":\"tiny harness\""));
            Assert.That(request.Preparation.TargetPaths, Is.EqualTo([server.Endpoint]));
            var result = TestAssert.Single(recorder.Results);
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(McpDispatch.ToolMessage(history), Does.Contain($"at {server.Endpoint}: succeeded.").And.Contain("echo:"));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.ToolCalls[0].SideEffects, Is.True);
        });
    }

    [Test]
    public async Task AiAutoReviewMode_StillRoutesMcpCallsToTheHuman()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        scenario.Fixture.Engine.SetApprovalMode(SessionApprovalMode.AIAutoReview);

        var human    = new McpApprover();
        var reviewer = new RecordingReviewer();
        var routed   = new AiRoutedApprovalProvider(human, reviewer, () => SessionApprovalMode.AIAutoReview,
                                                    () => ApprovalContextBuilder.Build([]));
        var client   = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(scenario.Tool.Definition.Name, """{"query":"risky"}""", "call_1"));
        client.Enqueue(FakeChatClient.Text("done"));
        var loop = new AgentLoop(client, new ToolRegistry([scenario.Tool]), McpDispatch.Options(), scenario.Fixture.Engine,
                                 routed);
        var run  = await loop.RunAsync("sys", "use it", CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(reviewer.Calls, Is.EqualTo(0));
            Assert.That(TestAssert.Single(human.Requests).RequireHumanApproval, Is.True);
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task ApprovalDenied_SendsNothing_AndRemembersTheDenialForThatOperationOnly()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var approver = new McpApprover(_ => ApprovalResolution.Denied("not this time"));

        var (run, _, history) = await scenario.CallAsync(approver, """{"query":"x"}""").ConfigureAwait(false);
        var repeated = scenario.Fixture.Engine.Evaluate(scenario.Tool.Prepare(
            new ChatToolCall("again", scenario.Tool.Definition.Name, """{"query":"x"}""")));
        var other = scenario.Fixture.Engine.Evaluate(scenario.Tool.Prepare(
            new ChatToolCall("other", scenario.Tool.Definition.Name, """{"query":"y"}""")));

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(approver.Requests, Has.Count.EqualTo(1));
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
            Assert.That(McpDispatch.ToolMessage(history), Does.Contain("Permission denied by the approver"));
            // 拒绝写入记忆：同一操作不再询问而直接拒绝，参数不同的调用不受影响。
            Assert.That(repeated.Decision, Is.EqualTo(PermissionDecision.Deny));
            Assert.That(other.Decision, Is.EqualTo(PermissionDecision.Ask));
        });
    }

    [TestCase(GrantScope.Turn)]
    [TestCase(GrantScope.Session)]
    public async Task ApprovalOutsideTheAllowedScope_IsRefused_NothingIsSent(GrantScope scope)
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var approver = new McpApprover(_ => ApprovalResolution.Granted(scope));

        var (run, _, history) = await scenario.CallAsync(approver).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(approver.Requests.Single().AllowedScopes, Is.EqualTo([GrantScope.SingleOperation]));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
            Assert.That(McpDispatch.ToolMessage(history), Does.Contain($"scope {scope} outside the allowed set"));
        });
    }

    [Test]
    public async Task WithoutAPermissionEngineDispatch_NothingIsSent()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);

        // 未经权限引擎的主循环直接执行：流内没有派发证据，外部调用一律不发送。
        var (run, recorder, history) = await McpDispatch.CallAsync(scenario.Tool, null, new McpApprover())
                                                .ConfigureAwait(false);
        var withoutEvidence = await scenario.Tool.ExecuteAsync(
            scenario.Tool.Prepare(new ChatToolCall("direct", scenario.Tool.Definition.Name, "{}")),
            CancellationToken.None).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(TestAssert.Single(recorder.Results).Content, Does.Contain("was not executed"));
            Assert.That(withoutEvidence.Succeeded, Is.False);
            Assert.That(withoutEvidence.Content, Does.Contain("not dispatched through an authorized permission-engine dispatch"));
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
            Assert.That(McpDispatch.ToolMessage(history), Does.Not.Contain("echo:"));
        });
    }

    [Test]
    public async Task InputRequired_AutoResendIsBlocked_LeavingAnUnknownResult()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.InputRequired).ConfigureAwait(false);

        var (run, recorder, history) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            // SDK 收到 input_required 会自动重发同一 tools/call；一次性派发装饰器把它挡在传输之前。
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.Content, Does.Contain("input_required").And.Contain("TinyHarness never re-sends a tool call automatically"));
            Assert.That(McpDispatch.ToolMessage(history), Is.EqualTo(result.Content));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(scenario.Fixture.Sink.Text, Does.Contain("automatic re-send blocked"));
        });
    }

    [TestCase("IsError", "the server reported an error (isError)", "tool failed on purpose")]
    [TestCase("RpcError", "JSON-RPC error (InvalidParams)", "does not re-send it automatically")]
    public async Task ServerReportedErrors_AreKnownFailuresWithoutIncomplete(string behavior, string expected, string detail)
    {
        await using var scenario = await Scenario.StartAsync(Enum.Parse<McpToolBehavior>(behavior)).ConfigureAwait(false);

        var (run, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            // 结局已由 server 确认：是失败，但不是“结果未知”。
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.False);
            Assert.That(result.Content, Does.Contain(expected).And.Contain(detail));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        });
    }

    [TestCase("Http500")]
    [TestCase("Disconnect")]
    public async Task LostAnswers_AfterDispatch_AreUnknown_AndNeverLeakServerText(string behavior)
    {
        await using var scenario = await Scenario.StartAsync(Enum.Parse<McpToolBehavior>(behavior)).ConfigureAwait(false);

        var (run, recorder, history) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.Content, Does.Contain("its result is unknown").And.Contain("TinyHarness never re-sends"));
            Assert.That(result.Content, Does.Not.Contain(BodyMarker));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(scenario.Fixture.Sink.Text, Does.Not.Contain(BodyMarker));
            Assert.That(McpDispatch.ToolMessage(history), Is.EqualTo(result.Content));
        });
    }

    [Test]
    public async Task CallTimeout_LeavesAnUnknownTimedOutResult()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.Slow,
                                                             configure : script => script.SlowMilliseconds = 10_000,
                                                             toolTimeout : TimeSpan.FromSeconds(1)).ConfigureAwait(false);

        var (run, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.TimedOut, Is.True);
            Assert.That(result.Content, Does.Contain("it timed out after 1s while waiting for the server's answer"));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
        });
    }

    [Test]
    public async Task CallerCancellation_DuringApproval_SendsNothing_AndLeavesNoUnknownResult()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        using var caller   = new CancellationTokenSource();
        var       approver = new McpApprover { OnPrompt = (_, _) => { caller.Cancel(); return Task.CompletedTask; } };

        var (run, recorder, _) = await scenario.CallAsync(approver, cancellationToken : caller.Token)
                                         .ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            // 审批期间取消：外部调用一次都不发送，也不留下“结果未知”的记录。
            Assert.That(approver.Requests, Has.Count.EqualTo(1));
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.ToolCalls![0].State, Is.Not.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(recorder.Results, Is.Empty);
        });
    }

    [Test]
    public async Task CallerCancellation_AfterDispatch_FollowsTheUnknownResultPath()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.Slow,
                                                             configure : script => script.SlowMilliseconds = 10_000)
                                                .ConfigureAwait(false);
        using var caller = new CancellationTokenSource();
        using var guard  = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var pending = scenario.CallAsync(new McpApprover(), cancellationToken : caller.Token);
        await scenario.Server.WaitForToolsCallAsync(guard.Token).ConfigureAwait(false);
        caller.Cancel();
        var (run, recorder, _) = await pending.ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.Content, Does.Contain("cancelled while waiting for the MCP server's answer"));
        });
    }

    [Test]
    public async Task OversizeTransportResponse_IsUnknown_WithTheTransportLimit()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.Oversize,
                                                             limits : new McpClientLimits { MaxTransportResponseBytes = 4096 })
                                                .ConfigureAwait(false);

        var (run, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.Content, Does.Contain("exceeded the transport limit of 4096 bytes"));
            Assert.That(result.Content.Length, Is.LessThan(2048));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SseResponseDistinguishesSizeLimitFromIoInterruption(bool exceedsLimit)
    {
        const int limit = 1024;
        const string eventId = "received-progress";
        const string firstEvent = "id: " + eventId + "\nretry: 1\n" +
                                  """data: {"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"started"}}""" +
                                  "\n\n";
        string? resumedEvent = null;
        using var handler = new InMemoryMcpHandler(SearchCatalog)
        {
            ToolCallResponse = rpc =>
            {
                resumedEvent = $"data: {rpc}\n\n";
                var response = new StreamContent(new SplitSseStream(firstEvent, limit, exceedsLimit));
                response.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                return response;
            },
            ResumeResponse = () => new StringContent(resumedEvent!, Encoding.UTF8, "text/event-stream")
        };
        using var fixture = new McpProviderFixture { Limits = new McpClientLimits { MaxTransportResponseBytes = limit } };
        fixture.AddServer(HttpsEndpoint, "reference", "search");
        await using var set = await DiscoverWithHandlerAsync(fixture, handler).ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var (run, recorder, _) = await McpDispatch.CallAsync(TestAssert.Single(set.Tools), fixture.Engine, new McpApprover(),
                                                            cancellationToken : deadline.Token).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);
        var call = TestAssert.Single(handler.Exchanges.Where(exchange => exchange.RpcMethod == "tools/call"));
        var resume = handler.Exchanges.Where(exchange => exchange.Method == "GET").ToArray();

        Assert.That(call.Method, Is.EqualTo("POST"));
        if (exceedsLimit)
        {
            Assert.Multiple(() =>
            {
                Assert.That(result.ExecutionIncomplete, Is.True);
                Assert.That(result.Content, Does.Contain($"exceeded the transport limit of {limit} bytes"));
                Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
                Assert.That(resume, Is.Empty);
            });
        }
        else
        {
            Assert.That(TestAssert.Single(resume).Headers.GetValueOrDefault("Last-Event-ID"), Is.EqualTo(eventId));
            Assert.That(result.Succeeded, Is.True, result.Content);
            Assert.That(result.Content, Does.Contain("in-memory test result"));
        }
    }

    /// <summary>
    ///     <para>首个完整 SSE 事件独立返回，后续读取模拟超限或普通 I/O 断流。</para>
    ///     <para>Returns the first full SSE event separately, then simulates oversize data or an I/O interruption.</para>
    /// </summary>
    private sealed class SplitSseStream(string firstEvent, int limit, bool exceedsLimit)
        : MemoryStream(Encoding.UTF8.GetBytes(firstEvent + new string('x', limit)))
    {
        private readonly int _firstEventBytes = Encoding.UTF8.GetByteCount(firstEvent);

        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Position < _firstEventBytes)
                return base.ReadAsync(buffer[..Math.Min(buffer.Length, _firstEventBytes - (int)Position)], cancellationToken);

            if (!exceedsLimit) throw new IOException("Simulated SSE connection interruption.");
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Test]
    public async Task LargeResults_AreTruncatedWithinTheModelBudget()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.Oversize,
                                                             configure : script => script.OversizeCharacters = 5000,
                                                             limits : new McpClientLimits { MaxResultCharacters = 600 })
                                                .ConfigureAwait(false);

        var (run, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.OutputTruncated, Is.True);
            Assert.That(result.Content, Does.Contain("[truncated: showing ").And.Contain("of 5000 characters]"));
            Assert.That(result.Content.Length, Is.LessThanOrEqualTo(600));
        });
    }

    [TestCase("Structured", "structured summary",
              """{"ok":true,"count":3,"nested":{"a":null}}""")]
    [TestCase("MixedBlocks", "visible text",
              "[not read] 3 content block(s) of unsupported type(s) were not fetched or included: audio x1, image x1, resource_link x1.")]
    public async Task StructuredAndUnsupportedContent_AreRendered_WithoutReadingUnsupportedBlocks(
        string behavior, string expected, string detail)
    {
        await using var scenario = await Scenario.StartAsync(Enum.Parse<McpToolBehavior>(behavior)).ConfigureAwait(false);

        var (_, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.Content, Does.Contain(expected).And.Contain(detail));
            // 不支持的块只报类型与数量：其中的数据与链接不进入结果。
            Assert.That(result.Content, Does.Not.Contain("AAAA").And.Not.Contain("BBBB").And.Not.Contain("example.invalid/secret"));
        });
    }

    [Test]
    public async Task AContentBlockTheSdkCannotRead_LeavesAnUnknownResult_WithoutResending()
    {
        await using var scenario = await Scenario.StartAsync(McpToolBehavior.UnknownBlock).ConfigureAwait(false);

        var (run, recorder, _) = await scenario.CallAsync(new McpApprover()).ConfigureAwait(false);
        var result = TestAssert.Single(recorder.Results);

        Assert.Multiple(() =>
        {
            // 回答无法理解时不能当作成功，也不能声称 server 没有执行：按结果未知处理，且绝不重发。
            Assert.That(scenario.Server.ToolsCalls, Has.Count.EqualTo(1));
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.ExecutionIncomplete, Is.True);
            Assert.That(result.Content, Does.Contain("could not be obtained or understood (JsonException)"));
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
        });
    }

    [TestCase("disabled")]
    [TestCase("url")]
    [TestCase("allowlist")]
    public async Task ConfigChangedAfterDiscovery_VoidsThePlan_NothingIsSent(string change)
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var server   = scenario.Server;
        var current  = scenario.Fixture.Source.Current.Settings.Servers["reference"];
        var changed  = change switch
        {
            "disabled" => current with { Enabled = false },
            "url"      => current with { Url = "https://other.example.invalid/mcp" },
            _          => current with { AllowedTools = ["other"] }
        };
        scenario.Fixture.AddServer(changed);
        var approver = new McpApprover();

        var (run, _, history) = await scenario.CallAsync(approver).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(server.ToolsCalls, Is.Empty);
            Assert.That(McpDispatch.ToolMessage(history), Does.Contain("was not executed"));
        });
    }

    [Test]
    public async Task WorkspaceBecameReadOnlyAfterDiscovery_NothingIsSent()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        scenario.Fixture.Access.SetReadOnly(true);
        var approver = new McpApprover();

        var (run, _, _) = await scenario.CallAsync(approver).ConfigureAwait(false);

        Assert.Multiple(() =>
        {
            Assert.That(run.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(approver.Requests, Is.Empty);
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
        });
    }

    [TestCase("""{"q":"a","q":"b"}""", "duplicate JSON key")]
    [TestCase("""[1,2]""", "were not a JSON object")]
    [TestCase("""{"broken":""", "not valid JSON")]
    [TestCase("""{"q":"0123456789012345678901234567890123456789"}""", "byte limit")]
    [TestCase("""{"a":{"b":{"c":{"d":{"e":1}}}}}""", "depth limit")]
    public async Task Prepare_RejectsArgumentsThatCannotBeShownOrBounded(string arguments, string expected)
    {
        // 参数必须在审批卡上完整展示，并在体积与深度上有界：prepare 阶段即拒绝，不会进入审批。
        await using var scenario = await Scenario.StartAsync(
            limits : new McpClientLimits { MaxArgumentBytes = 32, MaxJsonDepth = 4 }).ConfigureAwait(false);

        var error = TestAssert.Throws<InvalidDataException>(() =>
            scenario.Tool.Prepare(new ChatToolCall("call_1", scenario.Tool.Definition.Name, arguments)));

        Assert.Multiple(() =>
        {
            Assert.That(error.Message, Does.Contain(expected));
            Assert.That(scenario.Server.ToolsCalls, Is.Empty);
        });
    }

    [Test]
    public async Task Engine_TreatsMcpCallsAsLevel3Ask_WithOnlySingleOperationAllowed()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var preparation = scenario.Tool.Prepare(new ChatToolCall("call_1", scenario.Tool.Definition.Name, """{"query":"a"}"""));
        var evaluation  = scenario.Fixture.Engine.Evaluate(preparation);

        Assert.Multiple(() =>
        {
            Assert.That(preparation.Capability, Is.EqualTo(ToolCapabilities.McpCall));
            Assert.That(ToolCapabilities.IsReadOnly(preparation.Capability), Is.False);
            Assert.That(evaluation.Decision, Is.EqualTo(PermissionDecision.Ask));
            Assert.That(evaluation.Level, Is.EqualTo(PermissionLevel.Level3));
            Assert.That(evaluation.Reason, Does.Contain("external MCP server"));
            Assert.That(GrantScopeOptions.AllowedForPreparation(evaluation.Level, preparation),
                        Is.EqualTo([GrantScope.SingleOperation]));
        });
    }

    [Test]
    public async Task Engine_DeniesMcpCallsOnceTheWorkspaceIsReadOnly()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var preparation = scenario.Tool.Prepare(new ChatToolCall("call_1", scenario.Tool.Definition.Name, """{"query":"a"}"""));
        scenario.Fixture.Access.SetReadOnly(true);

        var evaluation = scenario.Fixture.Engine.Evaluate(preparation);

        Assert.That(evaluation.Decision, Is.EqualTo(PermissionDecision.Deny));
    }

    [Test]
    public async Task AnApprovalNeverCarriesOverToAnotherCall()
    {
        await using var scenario = await Scenario.StartAsync().ConfigureAwait(false);
        var approver = new McpApprover();
        await scenario.CallAsync(approver, """{"query":"same"}""").ConfigureAwait(false);
        var again = scenario.Fixture.Engine.Evaluate(scenario.Tool.Prepare(
            new ChatToolCall("call_2", scenario.Tool.Definition.Name, """{"query":"same"}""")));

        Assert.Multiple(() =>
        {
            // 单次批准不落为授权：参数完全相同的下一次调用仍需重新审批。
            Assert.That(approver.Requests, Has.Count.EqualTo(1));
            Assert.That(again.Decision, Is.EqualTo(PermissionDecision.Ask));
            Assert.That(scenario.Fixture.Engine.Grants.SnapshotGrants(), Is.Empty);
        });
    }
}
