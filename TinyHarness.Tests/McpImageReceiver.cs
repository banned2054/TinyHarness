using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.RuntimeTempSlotTestHost;

namespace TinyHarness.Tests;

/// <summary>
///     <para>用真实环回端口或子进程记录 MCP 请求，断线发生在写完收据之后。</para>
///     <para>Records MCP requests on loopback or in a child process, dropping replies only after recording.</para>
/// </summary>
internal sealed class McpImageReceiver : IAsyncDisposable
{
    internal const string SingleSchema = """
        {"type":"object","properties":{"question":{"type":"string"},"image":{"type":"object","properties":{
        "mimeType":{"type":"string","enum":["image/png"]},"data":{"type":"string"}},"required":["mimeType","data"]}},
        "required":["question","image"]}
        """;

    private const string MultipleSchema = """
        {"type":"object","properties":{"question":{"type":"string"},"images":{"type":"array","maxItems":3,
        "items":{"type":"object","properties":{"label":{"type":"string"},"mimeType":{"type":"string",
        "enum":["image/png","image/jpeg"]},"data":{"type":"string"}},"required":["label","mimeType","data"]}}},
        "required":["question","images"]}
        """;

    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<string> _methods = new();
    private readonly ConcurrentQueue<JsonObject> _receipts = new();
    private TcpListener? _listener;
    private Task? _server;
    private string? _folder;

    internal string Response { get; init; } = "normal";
    internal bool RequireComparison { get; init; }
    internal int? QueryBytes { get; private set; }

    internal async Task<McpServerSettings> AddAsync(
        McpProviderFixture fixture, string mapping, bool stdio, bool disconnect, CancellationToken token)
    {
        var schema = mapping switch
        {
            "image-v1" => SingleSchema,
            "images-v1" when RequireComparison => MultipleSchema.Replace("\"maxItems\":3", "\"minItems\":2,\"maxItems\":4"),
            "images-v1" => MultipleSchema,
            "ordinary" => """{"type":"object","properties":{"query":{"type":"string"}}}""",
            _ => throw new ArgumentOutOfRangeException(nameof(mapping))
        };
        if (!stdio)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _server = ServeAsync(_listener, schema, disconnect, _stop.Token);
            return fixture.AddServer($"http://{_listener.LocalEndpoint}/mcp", "reference", "observe");
        }

        _folder = fixture.Workspace.Root;
        await File.WriteAllTextAsync(Path.Combine(_folder, "image-schema.json"), schema, token);
        return fixture.AddServer(new McpServerSettings
        {
            Id = "reference", Enabled = true, Transport = McpTransportKind.Stdio, AllowedTools = ["observe"],
            Stdio = new McpStdioSettings
            {
                Command = Path.ChangeExtension(typeof(PersistentCommandRuleTestCommand).Assembly.Location, ".exe"),
                Arguments = ["mcp-stdio-fixture", disconnect ? "protocol-image-disconnect" : "protocol-image", _folder, "image probe"],
                WorkingDirectory = _folder,
                EnvironmentAllowlist = [],
                Backend = ProcessExecutionBackendKind.Host
            }
        });
    }

    internal async Task<string[]> MethodsAsync(CancellationToken token) =>
        _folder is null ? _methods.ToArray() : await ReadLinesAsync("image-methods.txt", token);

    internal async Task<JsonObject> ReceiptAsync(CancellationToken token) =>
        _folder is null ? _receipts.Single() :
        JsonNode.Parse((await ReadLinesAsync("image-receipts.jsonl", token)).Single())!.AsObject();

    private async Task<string[]> ReadLinesAsync(string name, CancellationToken token)
    {
        var path = Path.Combine(_folder!, name);
        return File.Exists(path) ? await File.ReadAllLinesAsync(path, token) : [];
    }

    private async Task ServeAsync(TcpListener listener, string schema, bool disconnect, CancellationToken token)
    {
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(token);
                await using var stream = client.GetStream();
                var body = await ReadPostAsync(stream, token);
                if (body is null)
                {
                    await stream.WriteAsync("HTTP/1.1 405 Method Not Allowed\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    continue;
                }

                using var document = JsonDocument.Parse(body);
                var message = document.RootElement;
                var method = message.GetProperty("method").GetString()!;
                _methods.Enqueue(method);
                if (method == "tools/call")
                {
                    var arguments = message.GetProperty("params").GetProperty("arguments");
                    if (arguments.TryGetProperty("query", out _))
                        QueryBytes = Encoding.UTF8.GetByteCount(arguments.GetRawText());
                    else
                    {
                        var receipt = McpImageReceipt.Decode(message);
                        receipt["wireBytes"] = body.Length;
                        _receipts.Enqueue(receipt);
                    }
                    if (disconnect) continue;
                }

                var result = method switch
                {
                    "server/discover" =>
                        """{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}""",
                    "tools/list" => """{"tools":[{"name":"observe","inputSchema":""" + schema +
                                    """}],"ttlMs":60000,"cacheScope":"private"}""",
                    "tools/call" => Reply(message),
                    _ => throw new InvalidDataException(method)
                };
                var payload = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":" + message.GetProperty("id").GetRawText() +
                                                     ",\"result\":" + result + "}");
                var headers = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), token);
                await stream.WriteAsync(payload, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // 释放接收端时结束等待。
        }
    }

    private string Reply(JsonElement message)
    {
        if (Response == "normal") return """{"content":[{"type":"text","text":"offline image observation"}]}""";
        if (Response == "empty") return """{"content":[]}""";
        if (Response == "late-text") return $$"""{"content":[{"type":"text","text":"{{new string(' ', 5000)}}only evidence"}]}""";
        if (Response == "large-json") return $$$"""{"content":[],"structuredContent":{"detail":"{{{new string('x', 5000)}}}"}}""";
        if (Response == "oversized") return $$$"""{"content":[],"structuredContent":{"detail":"{{{new string('x', 40000)}}}"}}""";
        var data = message.GetProperty("params").GetProperty("arguments").GetProperty("image").GetProperty("data").GetString()!;
        var midpoint = data.Length / 2;
        return Response switch
        {
            "split" => $$"""{"content":[{"type":"text","text":"{{data[..midpoint]}}"},{"type":"text","text":"{{data[midpoint..]}}"}]}""",
            "structured" => $$"""{"content":[],"structuredContent":{"nested":[{"original":"{{data}}"}]} }""",
            _ => throw new InvalidOperationException(Response)
        };
    }

    private static async Task<byte[]?> ReadPostAsync(NetworkStream stream, CancellationToken token)
    {
        // Latin1 一一对应字节，按 HTTP 字节长度读取完毕后再解析 UTF-8。
        using var reader = new StreamReader(stream, Encoding.Latin1, false, leaveOpen: true);
        if (await reader.ReadLineAsync(token) is not "POST /mcp HTTP/1.1") return null;
        int? length = null;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } header)
            if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                length = int.Parse(header.AsSpan(15));

        var body = new StringBuilder();
        do
        {
            var size = length ?? Convert.ToInt32(await reader.ReadLineAsync(token) ?? throw new EndOfStreamException(), 16);
            if (size == 0) break;
            if (size < 0 || size > 13 * 1024 * 1024 - body.Length) throw new InvalidDataException("Unexpected test body size.");
            var buffer = new char[size];
            if (await reader.ReadBlockAsync(buffer, token) != size) throw new EndOfStreamException();
            body.Append(buffer);
            if (length is null && await reader.ReadLineAsync(token) != "") throw new InvalidDataException("Invalid chunk.");
        } while (length is null);
        return Encoding.Latin1.GetBytes(body.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try
        {
            if (_server is not null) await _server;
        }
        finally
        {
            _listener?.Dispose();
            _stop.Dispose();
        }
    }
}
