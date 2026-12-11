using System.Text.Json;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>检查当前 MCP 连接已知的 bearer 令牌是否出现在出站数据中。无凭据时保持原文。</para>
///     <para>Checks outgoing data for the current MCP connection's known bearer token. Without a credential, text is unchanged.</para>
/// </summary>
internal sealed class McpCredentialFilter(string? bearerToken)
{
    internal static McpCredentialFilter None { get; } = new(null);

    private readonly string? _bearerToken = string.IsNullOrEmpty(bearerToken) ? null : bearerToken;

    /// <summary>
    ///     <para>替换文本中的令牌原值。遮盖后仍匹配令牌时省略整段文本。</para>
    ///     <para>Replaces occurrences of the token in text. Omits the whole text if the result still matches the token.</para>
    /// </summary>
    internal string Redact(string text)
    {
        if (_bearerToken is not { } token) return text;

        var redacted = text.Replace(token, "[redacted]", StringComparison.Ordinal);
        return Contains(redacted) ? string.Empty : redacted;
    }

    /// <summary>
    ///     <para>按序数比较检查文本中是否包含完整令牌。</para>
    ///     <para>Checks text for the full token using an ordinal comparison.</para>
    /// </summary>
    internal bool Contains(string text) => _bearerToken is { } token && text.Contains(token, StringComparison.Ordinal);

    /// <summary>
    ///     <para>同时检查原始 JSON 与解码后的键和字符串。不能解码时按可能泄露处理。</para>
    ///     <para>Checks both raw JSON and decoded keys and strings. Treats undecodable content as a possible disclosure.</para>
    /// </summary>
    internal bool Contains(JsonElement element)
    {
        if (_bearerToken is null || element.ValueKind == JsonValueKind.Undefined) return false;

        try
        {
            return Contains(element.GetRawText()) || ContainsDecodedText(element, Contains);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    /// <summary>
    ///     <para>检查解码后的 JSON 属性名和标量文本，避免在序列化分隔符之间产生误判。</para>
    ///     <para>Checks decoded JSON property names and scalar text without matching across serialization delimiters.</para>
    /// </summary>
    internal static bool ContainsDecodedText(JsonElement element, Func<string, bool> matches)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object :
                foreach (var property in element.EnumerateObject())
                    if (matches(property.Name) || ContainsDecodedText(property.Value, matches)) return true;
                break;
            case JsonValueKind.Array :
                foreach (var item in element.EnumerateArray())
                    if (ContainsDecodedText(item, matches)) return true;
                break;
            case JsonValueKind.String :
                return matches(element.GetString()!);
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null :
                return matches(element.GetRawText());
        }

        return false;
    }
}
