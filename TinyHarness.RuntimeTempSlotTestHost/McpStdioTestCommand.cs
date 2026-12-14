using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TinyHarness.RuntimeTempSlotTestHost;

internal static class McpStdioTestCommand
{
    internal const string Name = "mcp-stdio-fixture";
    internal const string AllowedEnvironment = "TINYHARNESS_TEST_MCP_APPROVED";
    internal const string DeniedEnvironment = "TINYHARNESS_TEST_MCP_HOST_ONLY";
    internal const string StderrMarker = "synthetic-stderr-secret";

    internal static async Task<int> RunAsync(string[] args)
    {
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var token = lifetime.Token;
        var mode = args[0];
        var directory = args[1];
        if (mode is "first" or "branch" or "grandchild" or "canary")
        {
            using var grandchild = mode == "branch" ? StartChild("grandchild", directory) : null;
            await WriteMarkerAsync(directory, mode, token).ConfigureAwait(false);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return 0;
        }

        if (mode is "exit-root" or "hold" or "bad-handshake")
        {
            using var first  = StartChild("first", directory);
            using var branch = StartChild("branch", directory);
            while (!File.Exists(Path.Combine(directory, "grandchild")))
                await Task.Delay(10, token).ConfigureAwait(false);
            if (mode == "exit-root") return 0;
            if (mode == "bad-handshake")
            {
                var invalid = "[invalid private output]\n"u8.ToArray();
                await Console.OpenStandardOutput().WriteAsync(invalid, token).ConfigureAwait(false);
            }
            if (mode == "hold")
            {
                using var pending = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
                if (await pending.ReadLineAsync(token).ConfigureAwait(false) is null) return 1;
                await WriteMarkerAsync(directory, "received", token).ConfigureAwait(false);
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return 0;
        }

        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true));
        await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false, true))
        {
            AutoFlush = true
        };
        if (mode == "burst")
        {
            for (var index = 0; index < 32; index++)
                await output.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"offline"}}"""
                                           .AsMemory(), token).ConfigureAwait(false);

            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            return 0;
        }

        if (mode is "protocol-image" or "protocol-image-disconnect")
            return await RunImageReceiverAsync(input, output, directory, mode == "protocol-image-disconnect", token)
               .ConfigureAwait(false);

        await using var stderr = Console.OpenStandardError();
        var stderrChunk = Encoding.UTF8.GetBytes(StderrMarker + new string('x', 4096));
        for (var index = 0; index < 32; index++)
            await stderr.WriteAsync(stderrChunk, token).ConfigureAwait(false);

        await File.WriteAllLinesAsync(Path.Combine(directory, "approved.txt"),
                                     [Environment.GetEnvironmentVariable(AllowedEnvironment) ?? "<missing>",
                                      Environment.GetEnvironmentVariable(DeniedEnvironment) ?? "<missing>",
                                      Environment.CurrentDirectory, args[2]], token).ConfigureAwait(false);
        var initialized = false;
        var requiresInput = mode == "protocol-input-required";
        while (await input.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            using var message = JsonDocument.Parse(line);
            var request = message.RootElement;
            var method  = request.GetProperty("method").GetString();
            if (method == "notifications/initialized") initialized = true;
            if (!request.TryGetProperty("id", out var id)) continue;
            if (method == "tools/list")
                for (var index = 0; index < 16; index++)
                    await output.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/message","params":{"level":"info","data":"offline"}}"""
                                               .AsMemory(), token).ConfigureAwait(false);

            if (requiresInput && method == "tools/call")
            {
                var name = request.GetProperty("params").GetProperty("name").GetString() ?? string.Empty;
                await File.AppendAllLinesAsync(Path.Combine(directory, "tool-requests.txt"), [name], token)
                          .ConfigureAwait(false);
            }

            var reply = method switch
            {
                "server/discover" when requiresInput =>
                    """ "result":{"supportedVersions":["2026-07-28"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}""",
                "server/discover" => """ "error":{"code":-32601,"message":"not supported"}""",
                "initialize" when !requiresInput => """ "result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"offline-fixture","version":"1"}}""",
                "tools/list" when requiresInput =>
                    """ "result":{"tools":[{"name":"echo","inputSchema":{"type":"object"}}],"ttlMs":60000,"cacheScope":"private"}""",
                "tools/list" when initialized => """ "result":{"tools":[{"name":"echo","inputSchema":{"type":"object"}}]}""",
                "tools/call" when requiresInput => """ "result":{"resultType":"input_required","requestState":"offline-stdio-round"}""",
                "tools/call" => """ "result":{"content":[{"type":"text","text":"offline response"}]}""",
                _ => """ "error":{"code":-32601,"message":"not supported"}"""
            };
            await output.WriteLineAsync(("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + "," + reply + "}").AsMemory(), token)
                        .ConfigureAwait(false);
        }

        return 0;
    }

    private static async Task<int> RunImageReceiverAsync(StreamReader input, StreamWriter output, string directory,
                                                        bool disconnect, CancellationToken token)
    {
        var source = await File.ReadAllTextAsync(Path.Combine(directory, "image-schema.json"), token).ConfigureAwait(false);
        var schema = JsonNode.Parse(source)!.ToJsonString();
        var trace = Path.Combine(directory, "image-methods.txt");
        await File.AppendAllLinesAsync(trace, ["start"], token).ConfigureAwait(false);
        while (await input.ReadLineAsync(token).ConfigureAwait(false) is { } line)
        {
            using var request = JsonDocument.Parse(line);
            var message = request.RootElement;
            var method = message.GetProperty("method").GetString()!;
            await File.AppendAllLinesAsync(trace, [method], token).ConfigureAwait(false);
            if (!message.TryGetProperty("id", out var id)) continue;
            if (method == "tools/call")
            {
                var receipt = McpImageReceipt.Decode(message);
                receipt["wireBytes"] = Encoding.UTF8.GetByteCount(line) + 1;
                await File.AppendAllLinesAsync(Path.Combine(directory, "image-receipts.jsonl"), [receipt.ToJsonString()], token)
                          .ConfigureAwait(false);
                if (disconnect) return 0;
            }

            var reply = method switch
            {
                "server/discover" => """ "error":{"code":-32601,"message":"not supported"}""",
                "initialize" => """ "result":{"protocolVersion":"2025-11-25","capabilities":{"tools":{}},"serverInfo":{"name":"offline-image","version":"1"}}""",
                "tools/list" => """ "result":{"tools":[{"name":"observe","inputSchema":""" + schema + "}]}",
                "tools/call" => """ "result":{"content":[{"type":"text","text":"offline image observation"}]}""",
                _ => """ "error":{"code":-32601,"message":"not supported"}"""
            };
            await output.WriteLineAsync(("{\"jsonrpc\":\"2.0\",\"id\":" + id.GetRawText() + "," + reply + "}").AsMemory(), token)
                        .ConfigureAwait(false);
        }

        return 0;
    }

    private static Process StartChild(string mode, string directory)
    {
        var startInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        startInfo.ArgumentList.Add(Name);
        startInfo.ArgumentList.Add(mode);
        startInfo.ArgumentList.Add(directory);
        return Process.Start(startInfo) ?? throw new InvalidOperationException("The test child could not be started.");
    }

    private static async Task WriteMarkerAsync(string directory, string mode, CancellationToken token)
    {
        var path = Path.Combine(directory, mode);
        await File.WriteAllTextAsync(path + ".tmp", Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), token)
                  .ConfigureAwait(false);
        File.Move(path + ".tmp", path);
    }
}
