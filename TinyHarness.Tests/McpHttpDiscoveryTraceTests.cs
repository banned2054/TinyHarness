#if DEBUG
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Tests;

/// <summary>
///     <para>经真实 MCP SDK 和宿主 HTTP handler 验证 Debug 发现日志及其脱敏。</para>
///     <para>Verifies Debug discovery logging and redaction through the real MCP SDK and host HTTP handler.</para>
/// </summary>
[NonParallelizable]
public sealed class McpHttpDiscoveryTraceTests
{
    private const string Token = "secret-bearer-value";
    private const string Endpoint = "https://example.invalid/" + PrivatePath;
    private const string PrivatePath = "private-endpoint";
    private const string PrivateHeader = "private-header-value";
    private const string PrivateBody = "private-body-value";
    private const string FailureText = "private-exception-message";

    [TearDown]
    public void TearDown()
    {
        ModelRequestDiagnosticLog.ResetForTests();
        ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = null;
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Discovery_LogsActualHttpStagesAndObservedFallback(bool requireInitialize)
    {
        using var directory = new TestTempDir();
        InitializeLog(directory.Root);
        using var fixture = new McpProviderFixture();
        fixture.AddServer(Endpoint, "reference", "search", "fetch");
        using var handler = new CatalogHttpHandler(requireInitialize);

        await using var set = await DiscoverAsync(fixture, handler, "trace-run");
        var log = await ReadLogAsync(directory.Root);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(set.Tools, Has.Count.EqualTo(2));
        Assert.That(handler.Requests, Is.EqualTo(requireInitialize
            ? new[] { "server/discover", "initialize", "notifications/initialized", "tools/list", "tools/list" }
            : ["server/discover", "tools/list", "tools/list"]));
        Assert.That(log, Does.Contain("run=trace-run server=reference phase=handshake event=start"));
        Assert.That(log, Does.Match(@"phase=http rpc=server/discover step=1 attempt=1 method=POST event=headers elapsedMs=[\d.]+ status=200"));
        Assert.That(log, Does.Match(@"phase=handshake event=completed elapsedMs=[\d.]+ fallback=" +
                                    (requireInitialize ? "observed" : "not-observed")));
        Assert.That(log, requireInitialize
            ? Does.Match(@"phase=http rpc=initialize step=2 attempt=1 method=POST event=headers elapsedMs=[\d.]+ status=200")
            : Does.Not.Contain("rpc=initialize"));
        Assert.That(log.Split('\n').Count(line => line.Contains("phase=http rpc=tools/list", StringComparison.Ordinal) &&
                                                   line.Contains("event=headers", StringComparison.Ordinal)), Is.EqualTo(2));
        Assert.That(log, Does.Match(@"phase=catalog event=page-received page=2 elapsedMs=[\d.]+"));
        Assert.That(log, Does.Match(@"phase=catalog event=end elapsedMs=[\d.]+ acceptedTools=2"));
        Assert.That(log, Does.Match(@"phase=discovery event=end elapsedMs=[\d.]+"));
        Assert.That(log, Does.Not.Contain(Endpoint).And.Not.Contain(PrivateBody).And.Not.Contain(PrivateHeader));
    }

    [Test]
    public async Task Discovery_ContinuesWhenTheDebugLogCannotBeAppended()
    {
        using var directory = new TestTempDir();
        InitializeLog(directory.Root);
        await ModelRequestDiagnosticLog.FlushForTestsAsync();
        var path = Directory.GetFiles(directory.Root, "model-request-diagnostic-*.log").Single();
        File.Delete(path);
        Directory.CreateDirectory(path);

        using var fixture = new McpProviderFixture();
        fixture.AddServer(Endpoint, "reference", "search");
        using var handler = new CatalogHttpHandler(requireInitialize : false);

        Assert.That(ModelRequestDiagnosticLog.IsEnabled, Is.True);
        await using var set = await DiscoverAsync(fixture, handler, "unwritable-log-run");
        await ModelRequestDiagnosticLog.FlushForTestsAsync();

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(ModelRequestDiagnosticLog.IsEnabled, Is.False);
        Assert.That(set.Tools, Has.Count.EqualTo(1));
        Assert.That(handler.Requests, Is.EqualTo(new[] { "server/discover", "tools/list", "tools/list" }));
    }

    [Test]
    public async Task Discovery_LogsExceptionTypesAndCodesWithoutSensitiveTransportData()
    {
        using var directory = new TestTempDir();
        InitializeLog(directory.Root);
        using var fixture = new McpProviderFixture();
        const string variable = "TEST_MCP_BEARER";
        fixture.Environment[variable] = Token;
        fixture.AddServer(new McpServerSettings
        {
            Id = "reference.docs", Enabled = true, Url = Endpoint,
            BearerTokenEnvironmentVariable = variable, AllowedTools = ["search"]
        });
        using var handler = new BrokenHttpsHandler();

        await using var set = await DiscoverAsync(fixture, handler, "failed-run");
        var log = await ReadLogAsync(directory.Root);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(handler.SawAuthorizedPost, Is.True);
        Assert.That(set.Tools, Is.Empty);
        Assert.That(log, Does.Contain("run=failed-run server=reference.docs phase=http rpc=server/discover"));
        Assert.That(log, Does.Contain("IOException>HttpRequestException(httpRequestError=ConnectionError,status=503)>" +
                                      "SocketException(socketError=ConnectionReset)"));
        Assert.That(log, Does.Contain("phase=handshake event=failed"));
        Assert.That(log, Does.Not.Contain("example.invalid").And.Not.Contain(PrivatePath).And.Not.Contain(Token)
                             .And.Not.Contain(PrivateHeader).And.Not.Contain(PrivateBody).And.Not.Contain(FailureText));
    }

    private static Task<ISessionMcpToolSet> DiscoverAsync(McpProviderFixture fixture, DelegatingHandler handler, string runId)
    {
        var provider = new McpToolProvider(fixture.Engine, fixture.Access, fixture.Source, fixture.Limits,
                                           fixture.Environment.GetValueOrDefault, fixture.Sink)
        {
            AdditionalHttpHandlerFactory = () => handler
        };

        return provider.CreateAsync(new SessionMcpToolRequest
        {
            SessionId = "session-1", RunId = runId, WorkspaceRoot = fixture.Workspace.Root,
            ReservedToolNames = [], ToolTimeout = TimeSpan.FromSeconds(30)
        }, CancellationToken.None);
    }

    private sealed class CatalogHttpHandler(bool requireInitialize) : DelegatingHandler
    {
        internal List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post) return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);

            var message = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var method = message["method"]!.GetValue<string>();
            Requests.Add(method);
            if (method == "notifications/initialized") return new HttpResponseMessage(HttpStatusCode.Accepted);

            var payload = method switch
            {
                "server/discover" when requireInitialize => """
                    "error":{"code":-32601,"message":"Method not found"}
                    """,
                "server/discover" => """
                    "result":{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}
                    """,
                "initialize" => """
                    "result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"test","version":"1"}}
                    """,
                "tools/list" when message["params"]?["cursor"] is null => $$$"""
                    "result":{"tools":[{"name":"search","description":"{{{PrivateBody}}}","inputSchema":{"type":"object"}}],"nextCursor":"more","ttlMs":60000,"cacheScope":"private"}
                    """,
                "tools/list" => """
                    "result":{"tools":[{"name":"fetch","inputSchema":{"type":"object"}}],"ttlMs":60000,"cacheScope":"private"}
                    """,
                _ => throw new InvalidDataException("Unexpected MCP request in the discovery test.")
            };
            var body = $$"""{"jsonrpc":"2.0","id":{{message["id"]!.ToJsonString()}},{{payload}}}""";
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            response.Headers.TryAddWithoutValidation("X-Private-Test", PrivateHeader);
            return response;
        }
    }

    private static void InitializeLog(string directory)
    {
        ModelRequestDiagnosticLog.ResetForTests();
        ModelRequestDiagnosticLog.LogDirectoryOverrideForTests = directory;
        ModelRequestDiagnosticLog.Initialize();
    }

    private static async Task<string> ReadLogAsync(string directory)
    {
        await ModelRequestDiagnosticLog.FlushForTestsAsync();
        var path = Directory.GetFiles(directory, "model-request-diagnostic-*.log").Single();
        return await File.ReadAllTextAsync(path);
    }

    private sealed class BrokenHttpsHandler : DelegatingHandler
    {
        internal bool SawAuthorizedPost { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SawAuthorizedPost |= request.Method == HttpMethod.Post && request.Headers.Authorization?.Parameter == Token;
            var failure = new HttpRequestException(HttpRequestError.ConnectionError,
                                                   $"{FailureText} {request.RequestUri} {PrivateHeader} {Token} {PrivateBody}",
                                                   new SocketException((int)SocketError.ConnectionReset),
                                                   HttpStatusCode.ServiceUnavailable);
            return Task.FromException<HttpResponseMessage>(new IOException(FailureText, failure));
        }
    }
}
#endif
