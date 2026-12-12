using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace TinyHarness.Tests;

/// <summary>
///     <para>按请求 ID 编码内存传输的 JSON-RPC 成功应答。</para>
///     <para>Encodes successful JSON-RPC replies with the request ID for in-memory transports.</para>
/// </summary>
internal static class McpRpcReply
{
    internal const string Discovery = """
        {"supportedVersions":["2026-07-28","2025-11-25"],"capabilities":{"tools":{}},"ttlMs":60000,"cacheScope":"private"}
        """;

    internal static string Encode(JsonNode request, string result) =>
        $$"""{"jsonrpc":"2.0","id":{{request["id"]!.ToJsonString()}},"result":{{result}}}""";

    internal static HttpResponseMessage Success(JsonNode request, string result)
    {
        var rpc = Encode(request, result);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(rpc, Encoding.UTF8, "application/json") };
    }
}
