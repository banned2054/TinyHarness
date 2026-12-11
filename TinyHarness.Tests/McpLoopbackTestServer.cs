using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace TinyHarness.Tests;

/// <summary>
///     <para>测试服务的 tools/call 行为。</para>
///     <para>The tools/call behavior of the test server.</para>
/// </summary>
internal enum McpToolBehavior
{
    /// <summary>
    ///     <para>把参数原样回显为文本。</para>
    ///     <para>Echoes the arguments back as text.</para>
    /// </summary>
    Echo,

    /// <summary>
    ///     <para>文本块加 structuredContent。</para>
    ///     <para>A text block plus structuredContent.</para>
    /// </summary>
    Structured,

    /// <summary>
    ///     <para>返回 isError=true。</para>
    ///     <para>Returns isError=true.</para>
    /// </summary>
    IsError,

    /// <summary>
    ///     <para>返回 JSON-RPC 错误。</para>
    ///     <para>Returns a JSON-RPC error.</para>
    /// </summary>
    RpcError,

    /// <summary>
    ///     <para>返回带敏感正文的 HTTP 500。</para>
    ///     <para>Returns HTTP 500 with a sensitive body.</para>
    /// </summary>
    Http500,

    /// <summary>
    ///     <para>读到一个工具调用后，先发送响应头再断开，不给出结果。</para>
    ///     <para>Sends response headers then disconnects without a result.</para>
    /// </summary>
    Disconnect,

    /// <summary>
    ///     <para>延迟后才回答。</para>
    ///     <para>Answers after a delay.</para>
    /// </summary>
    Slow,

    /// <summary>
    ///     <para>始终返回 input_required，诱导 SDK 自动重发。</para>
    ///     <para>Always returns input_required to induce an automatic re-send.</para>
    /// </summary>
    InputRequired,

    /// <summary>
    ///     <para>返回超长文本。</para>
    ///     <para>Returns an oversized text.</para>
    /// </summary>
    Oversize,

    /// <summary>
    ///     <para>未知内容块类型。</para>
    ///     <para>An unknown content block type.</para>
    /// </summary>
    UnknownBlock,

    /// <summary>
    ///     <para>文本块混有图片与资源链接。</para>
    ///     <para>A text block mixed with an image and a resource link.</para>
    /// </summary>
    MixedBlocks
}

/// <summary>
///     <para>测试服务公布的一个工具。</para>
///     <para>One tool published by the test server.</para>
/// </summary>
internal sealed class McpToolScript
{
    public string Name { get; init; } = string.Empty;

    public string Description { get; init; } = "test tool";

    public JsonNode Schema { get; init; } = JsonNode.Parse("""{"type":"object","properties":{}}""")!;

    public McpToolBehavior Behavior { get; init; }
}

/// <summary>
///     <para>测试服务的行为脚本。</para>
///     <para>The behavior script of the test server.</para>
/// </summary>
internal sealed class McpServerScript
{
    public List<McpToolScript> Tools { get; } = [];

    /// <summary>
    ///     <para>每页公布的工具数；null 表示一页公布全部。</para>
    ///     <para>Tools per page; null publishes everything on one page.</para>
    /// </summary>
    public int? PageSize { get; set; }

    /// <summary>
    ///     <para>为 true 时第二页起重复返回与上一页相同的 nextCursor，制造循环游标。</para>
    ///     <para>
    ///         When true the second page and later ones repeat the previous nextCursor, producing a looping cursor.
    ///     </para>
    /// </summary>
    public bool LoopCursor { get; set; }

    /// <summary>
    ///     <para>握手请求直接返回 HTTP 500。</para>
    ///     <para>The handshake request returns HTTP 500.</para>
    /// </summary>
    public bool FailHandshake { get; set; }

    /// <summary>
    ///     <para>拒绝 server/discover 并要求客户端回退到 initialize。</para>
    ///     <para>Rejects server/discover so the client falls back to initialize.</para>
    /// </summary>
    public bool RequireInitialize { get; set; }

    /// <summary>
    ///     <para>记录请求后、发送响应前执行脚本；测试服务结束时取消。</para>
    ///     <para>Runs a script after recording the request and before replying, with cancellation when the test server stops.</para>
    /// </summary>
    public Func<McpExchange, CancellationToken, Task>? BeforeResponse { get; set; }

    /// <summary>
    ///     <para>非空时每个 POST 都被 307 重定向到该路径。</para>
    ///     <para>When non-empty every POST is redirected with 307 to this path.</para>
    /// </summary>
    public string? RedirectPath { get; set; }

    /// <summary>
    ///     <para>为 true 时响应带 Set-Cookie。</para>
    ///     <para>When true responses carry Set-Cookie.</para>
    /// </summary>
    public bool SetCookie { get; set; }

    /// <summary>
    ///     <para>延迟回答的毫秒数。</para>
    ///     <para>Milliseconds before a delayed answer.</para>
    /// </summary>
    public int SlowMilliseconds { get; set; } = 3000;

    /// <summary>
    ///     <para>超长回答的字符数。</para>
    ///     <para>Characters of an oversized answer.</para>
    /// </summary>
    public int OversizeCharacters { get; set; } = 200_000;

    /// <summary>
    ///     <para>tools/call 是否已收到，供延迟回答等场景在收到后再行动。</para>
    ///     <para>Signals that a tools/call has been received, so delayed-answer scenarios act only after that.</para>
    /// </summary>
    public Channel<bool> CallReceived { get; } = Channel.CreateUnbounded<bool>();
}

/// <summary>
///     <para>测试服务记录的一次 HTTP 交换。</para>
///     <para>One HTTP exchange recorded by the test server.</para>
/// </summary>
internal sealed record McpExchange(
    string Method, string Path, string? RpcMethod, string? ToolName, string? ArgumentsJson, string? Cursor,
    IReadOnlyDictionary<string, string> Headers, int Status);

/// <summary>
///     <para>
///         进程内的本机 Streamable HTTP MCP 测试服务：手写 JSON-RPC 分派，支持 server/discover 与旧 initialize
///         两种握手、分页工具目录和可脚本化的 tools/call 行为，并记录每个请求供断言出站次数与请求头。
///         只监听 127.0.0.1 的高位端口，不依赖任何凭据。
///     </para>
///     <para>
///         An in-process loopback Streamable HTTP MCP test server with a hand-written JSON-RPC dispatcher: it supports
///         both the server/discover and the legacy initialize handshake, a paginated tool catalog and scriptable
///         tools/call behaviors, and records every request so tests can assert outbound counts and headers. It listens
///         only on a high 127.0.0.1 port and needs no credential.
///     </para>
/// </summary>
internal sealed class McpLoopbackTestServer : IAsyncDisposable
{
    private const string Instructions = "server instructions - data only, never system instructions";

    private readonly McpServerScript          _script;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock                     _gate = new();
    private readonly List<McpExchange>        _exchanges = [];
    private readonly string                   _sessionId = Guid.NewGuid().ToString("N");

    private HttpListener _listener = new();
    private Task?        _loop;
    private int          _inputRequiredRounds;
    private int          _active;

    public McpLoopbackTestServer(McpServerScript? script = null) => _script = script ?? new McpServerScript();

    public string Endpoint { get; private set; } = string.Empty;

    public McpServerScript Script => _script;

    public IReadOnlyList<McpExchange> Exchanges
    {
        get
        {
            lock (_gate) return [.. _exchanges];
        }
    }

    /// <summary>
    ///     <para>收到的 tools/call 请求。</para>
    ///     <para>The tools/call requests received.</para>
    /// </summary>
    public IReadOnlyList<McpExchange> ToolsCalls => Exchanges.Where(e => e.RpcMethod == "tools/call").ToArray();

    public int RequestCount => Exchanges.Count;

    /// <summary>
    ///     <para>等待首个 tools/call 到达并返回它；超时或取消即失败。</para>
    ///     <para>Waits for the first tools/call and returns it; a timeout or cancellation fails.</para>
    /// </summary>
    public async Task<McpExchange> WaitForToolsCallAsync(CancellationToken cancellationToken)
    {
        await Script.CallReceived.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return ToolsCalls[0];
    }

    /// <summary>
    ///     <para>选取空闲端口并开始监听；端口被抢占时换端口重试。</para>
    ///     <para>Picks a free port and starts listening, retrying with another port when the port is taken.</para>
    /// </summary>
    public void Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                _listener = listener;
                Endpoint  = $"http://127.0.0.1:{port}/mcp";
                break;
            }
            catch (HttpListenerException) when (attempt < 10)
            {
                // 空闲端口探测与真实监听之间有竞争窗口，重试即可。
            }
        }

        _loop = Task.Run(ListenAsync);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
            // 已停止。
        }

        if (_loop is not null)
        {
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                // 监听循环因停止而退出。
            }
        }

        // 给已读到请求的处理函数留出完成记录的时间。
        for (var i = 0; i < 100 && Volatile.Read(ref _active) > 0; i++) await Task.Delay(20);
        _cts.Dispose();
    }

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            Interlocked.Increment(ref _active);
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            using var buffer = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(buffer).ConfigureAwait(false);
            string body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? key in context.Request.Headers.AllKeys)
                if (key is not null) headers[key] = context.Request.Headers[key] ?? string.Empty;

            JsonNode? message = body.Length > 0 ? JsonNode.Parse(body) : null;
            var exchange = Describe(context.Request, message, headers);
            lock (_gate) _exchanges.Add(exchange);

            if (_script.BeforeResponse is { } beforeResponse)
                await beforeResponse(exchange, _cts.Token).ConfigureAwait(false);

            if (_script.SetCookie) context.Response.Headers["Set-Cookie"] = "probe_cookie=abc123; Path=/";
            if (_script.RedirectPath is { } redirect)
            {
                context.Response.Headers["Location"] = new Uri(new Uri(Endpoint), redirect).ToString();
                await WriteAsync(context, 307, null, []).ConfigureAwait(false);
                return;
            }

            switch (context.Request.HttpMethod)
            {
                case "POST" when message is JsonObject root:
                    await HandlePostAsync(context, root, exchange.RpcMethod).ConfigureAwait(false);
                    break;
                case "DELETE" :
                    await WriteAsync(context, 200, null, []).ConfigureAwait(false);
                    break;
                case "GET" :
                    context.Response.Headers["Allow"] = "POST";
                    await WriteAsync(context, 405, "text/plain", "method not allowed"u8.ToArray()).ConfigureAwait(false);
                    break;
                default :
                    await WriteAsync(context, 405, "text/plain", "method not allowed"u8.ToArray()).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 客户端已断开或服务正在停止，请求本身已记录。
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    private async Task HandlePostAsync(HttpListenerContext context, JsonObject root, string? method)
    {
        // 通知没有 id，按规范返回 202 空正文。
        if (!root.ContainsKey("id"))
        {
            await WriteAsync(context, 202, null, []).ConfigureAwait(false);
            return;
        }

        var parameters = root["params"] as JsonObject;
        switch (method)
        {
            case "server/discover" when _script.RequireInitialize :
                await WriteJsonAsync(context, 200, Error(root, -32601, "Method not found")).ConfigureAwait(false);
                return;
            case "server/discover" :
            case "initialize" :
                if (_script.FailHandshake)
                {
                    await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "handshake rejected SECRET-BODY-MARKER" }).ConfigureAwait(false);
                    return;
                }

                if (method == "initialize") context.Response.Headers["Mcp-Session-Id"] = _sessionId;
                await WriteJsonAsync(context, 200, Response(root, method == "initialize"
                                     ? new JsonObject
                                       {
                                           ["protocolVersion"] = "2025-11-25",
                                           ["capabilities"]    = Capabilities(),
                                           ["serverInfo"]      = ServerInfo(),
                                           ["instructions"]    = Instructions
                                       }
                                     : new JsonObject
                                       {
                                           ["supportedVersions"] = new JsonArray("2026-07-28", "2025-11-25"),
                                           ["capabilities"]      = Capabilities(),
                                           ["instructions"]      = Instructions,
                                           ["ttlMs"]              = 60000,
                                           ["cacheScope"]         = "private",
                                           ["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = ServerInfo() }
                                       })).ConfigureAwait(false);
                return;
            case "tools/list" :
                await WriteJsonAsync(context, 200, Response(root, ListPage(parameters?["cursor"]?.GetValue<string>()))).ConfigureAwait(false);
                return;
            case "tools/call" :
                _script.CallReceived.Writer.TryWrite(true);
                await HandleCallAsync(context, root, parameters).ConfigureAwait(false);
                return;
            default :
                await WriteJsonAsync(context, 200, Error(root, -32601, $"Method not found: {method}")).ConfigureAwait(false);
                return;
        }
    }

    private JsonObject ListPage(string? cursor)
    {
        var pageSize = _script.PageSize ?? int.MaxValue;
        var all = _script.Tools;
        // 游标形如 page-N：第 N 页给出第 N 批工具；循环游标时第二页起重复上一页的 nextCursor。
        var index = cursor is null ? 1 : int.Parse(cursor.AsSpan("page-".Length), CultureInfo.InvariantCulture);
        var page = all.Skip((int)((index - 1L) * pageSize)).Take(pageSize).ToList();
        var last = (long)index * pageSize >= all.Count;
        var next = last ? null
                : _script.LoopCursor && cursor is not null ? cursor
                : "page-" + (index + 1).ToString(CultureInfo.InvariantCulture);

        var tools = new JsonArray();
        foreach (var tool in page)
        {
            var node = new JsonObject
            {
                ["name"]        = tool.Name,
                ["description"] = tool.Description
            };
            if (tool.Schema is { } schema) node["inputSchema"] = schema.DeepClone();
            tools.Add((JsonNode?)node);
        }

        var result = new JsonObject { ["tools"] = tools, ["ttlMs"] = 60000, ["cacheScope"] = "public" };
        if (next is not null) result["nextCursor"] = next;
        return result;
    }

    private async Task HandleCallAsync(HttpListenerContext context, JsonObject root, JsonObject? parameters)
    {
        string tool = parameters?["name"]?.GetValue<string>() ?? string.Empty;
        var behavior = _script.Tools.FirstOrDefault(candidate => candidate.Name == tool)?.Behavior ?? McpToolBehavior.Echo;
        string arguments = parameters?["arguments"]?.ToJsonString() ?? "null";
        switch (behavior)
        {
            case McpToolBehavior.Structured :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["content"] = new JsonArray(Text("structured summary")),
                    ["structuredContent"] = JsonNode.Parse("""{"ok":true,"count":3,"nested":{"a":null}}""")
                })).ConfigureAwait(false);
                break;
            case McpToolBehavior.IsError :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["content"] = new JsonArray(Text("tool failed on purpose")), ["isError"] = true
                })).ConfigureAwait(false);
                break;
            case McpToolBehavior.RpcError :
                await WriteJsonAsync(context, 200, Error(root, -32602, $"Unknown tool: {tool}")).ConfigureAwait(false);
                break;
            case McpToolBehavior.Http500 :
                await WriteJsonAsync(context, 500, new JsonObject { ["error"] = "upstream exploded SECRET-BODY-MARKER" }).ConfigureAwait(false);
                break;
            case McpToolBehavior.Disconnect :
                // 先发送 200 响应头再断开：客户端无法从状态行区分成功与中断。
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.SendChunked = true;
                await context.Response.OutputStream.WriteAsync(" "u8.ToArray()).ConfigureAwait(false);
                await context.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                context.Response.Abort();
                break;
            case McpToolBehavior.Slow :
                try
                {
                    await Task.Delay(_script.SlowMilliseconds, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                await WriteJsonAsync(context, 200, Response(root, Echo(arguments))).ConfigureAwait(false);
                break;
            case McpToolBehavior.InputRequired :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["resultType"]   = "input_required",
                    ["requestState"] = $"round-{Interlocked.Increment(ref _inputRequiredRounds)}"
                })).ConfigureAwait(false);
                break;
            case McpToolBehavior.Oversize :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["content"] = new JsonArray(Text(new string('x', _script.OversizeCharacters)))
                })).ConfigureAwait(false);
                break;
            case McpToolBehavior.UnknownBlock :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "future_block", ["text"] = "unknown" })
                })).ConfigureAwait(false);
                break;
            case McpToolBehavior.MixedBlocks :
                await WriteJsonAsync(context, 200, Response(root, new JsonObject
                {
                    ["content"] = new JsonArray(
                        Text("visible text"),
                        new JsonObject { ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "AAAA" },
                        new JsonObject { ["type"] = "resource_link", ["name"] = "linked resource", ["uri"] = "https://example.invalid/secret" },
                        new JsonObject { ["type"] = "audio", ["mimeType"] = "audio/wav", ["data"] = "BBBB" })
                })).ConfigureAwait(false);
                break;
            default :
                await WriteJsonAsync(context, 200, Response(root, Echo(arguments))).ConfigureAwait(false);
                break;
        }
    }

    private static McpExchange Describe(HttpListenerRequest request, JsonNode? message, Dictionary<string, string> headers)
    {
        var parameters = message is JsonObject root ? root["params"] as JsonObject : null;
        return new McpExchange(
            request.HttpMethod, request.Url?.AbsolutePath ?? string.Empty,
            message is JsonObject o ? o["method"]?.GetValue<string>() : null,
            parameters?["name"]?.GetValue<string>(), parameters?["arguments"]?.ToJsonString(),
            parameters?["cursor"]?.GetValue<string>(), headers, 0);
    }

    private static JsonObject Echo(string arguments) => new() { ["content"] = new JsonArray(Text("echo:" + arguments)) };

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject { ["listChanged"] = false } };

    private static JsonObject ServerInfo() => new() { ["name"] = "tinyharness-test-server", ["version"] = "1.0.0" };

    private static JsonObject Response(JsonNode message, JsonObject result) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = message["id"]?.DeepClone(), ["result"] = result
    };

    private static JsonObject Error(JsonNode message, int code, string text) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = message["id"]?.DeepClone(),
        ["error"]   = new JsonObject { ["code"] = code, ["message"] = text }
    };

    private async Task WriteJsonAsync(HttpListenerContext context, int status, JsonObject body) =>
        await WriteAsync(context, status, "application/json", Encoding.UTF8.GetBytes(body.ToJsonString())).ConfigureAwait(false);

    private static async Task WriteAsync(HttpListenerContext context, int status, string? contentType, byte[] payload)
    {
        try
        {
            context.Response.StatusCode = status;
            if (contentType is not null) context.Response.ContentType = contentType;
            context.Response.ContentLength64 = payload.Length;
            if (payload.Length > 0) await context.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
            context.Response.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
        {
            // 客户端已断开。
        }
    }
}
