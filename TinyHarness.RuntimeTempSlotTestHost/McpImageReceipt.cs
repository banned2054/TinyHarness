using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TinyHarness.RuntimeTempSlotTestHost;

/// <summary>
///     <para>在测试接收端解码图片，仅保留核对请求所需的摘要。</para>
///     <para>Decodes images at the test receiver and retains only a manifest for verification.</para>
/// </summary>
public static class McpImageReceipt
{
    public static JsonObject Decode(JsonElement message)
    {
        var call = message.GetProperty("params");
        var arguments = call.GetProperty("arguments");
        var images = arguments.TryGetProperty("image", out var single) ? new[] { single } :
                     arguments.GetProperty("images").EnumerateArray().ToArray();
        var manifest = new JsonArray();
        foreach (var image in images)
        {
            var bytes = Convert.FromBase64String(image.GetProperty("data").GetString()!);
            manifest.Add((JsonNode)new JsonObject
            {
                ["label"] = image.TryGetProperty("label", out var label) ? label.GetString() : null,
                ["mimeType"] = image.GetProperty("mimeType").GetString(),
                ["length"] = bytes.Length,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes))
            });
        }

        var receipt = new JsonObject
        {
            ["mapping"] = arguments.TryGetProperty("image", out _) ? "image-v1" : "images-v1",
            ["tool"] = call.GetProperty("name").GetString(),
            ["question"] = arguments.GetProperty("question").GetString(),
            ["images"] = manifest
        };
        return receipt;
    }
}
