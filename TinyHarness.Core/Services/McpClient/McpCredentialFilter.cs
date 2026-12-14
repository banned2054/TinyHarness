using System.Text.Json;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>检查 MCP 连接的出站数据是否包含已知凭据或受保护的本地启动信息。</para>
///     <para>Checks outgoing MCP connection data for known credentials or protected local launch details.</para>
/// </summary>
internal sealed class McpCredentialFilter
{
    private const string Redaction = "[redacted]";

    internal static McpCredentialFilter None { get; } = new(null);

    private readonly string[] _protectedValues;
    private readonly string[] _credentialValues;
    private readonly Func<string, bool>? _containsHostCredential;

    internal McpCredentialFilter(string? bearerToken)
        : this(string.IsNullOrEmpty(bearerToken) ? [] : [bearerToken], [], null)
    {
    }

    private McpCredentialFilter(string[] credentialValues, string[] launchValues, Func<string, bool>? containsHostCredential)
    {
        _credentialValues = credentialValues;
        _protectedValues = [.. credentialValues.Concat(launchValues).Distinct(StringComparer.Ordinal)
                                                .OrderByDescending(value => value.Length)];
        _containsHostCredential = containsHostCredential;
    }

    /// <summary>
    ///     <para>同时保护本地启动信息的原值、JSON 转义和宿主当前登记的凭据。</para>
    ///     <para>Protects literal and JSON-escaped local launch details, along with credentials currently known to the host.</para>
    /// </summary>
    internal static McpCredentialFilter ForStdio(
        IEnumerable<string> values, IEnumerable<string> credentials, Func<string, bool>? containsHostCredential) =>
        new(EncodeProtectedValues(credentials), EncodeProtectedValues(values), containsHostCredential);

    private static string[] EncodeProtectedValues(IEnumerable<string> values) =>
        values.Where(value => value.Length > 0)
              .SelectMany(value => new[] { value, JsonEncodedText.Encode(value).ToString() }).ToArray();

    /// <summary>
    ///     <para>检查包含宿主固定文案的文本；字面启动数据只在来源字段上单独检查。</para>
    ///     <para>Checks text containing fixed host wording; literal launch data is checked separately on source fields.</para>
    /// </summary>
    internal bool ContainsCredential(string text) =>
        _credentialValues.Any(value => text.Contains(value, StringComparison.Ordinal)) || _containsHostCredential?.Invoke(text) == true;

    /// <summary>
    ///     <para>替换文本中的令牌原值。遮盖后仍匹配令牌时省略整段文本。</para>
    ///     <para>Replaces occurrences of the token in text. Omits the whole text if the result still matches the token.</para>
    /// </summary>
    internal string Redact(string text)
    {
        foreach (var value in _protectedValues)
            text = text.Replace(value, Redaction, StringComparison.Ordinal);
        return Contains(text) ? string.Empty : text;
    }

    /// <summary>
    ///     <para>仅统计预算内的可读正文，跨越截断点的脱敏标记也不算观察内容。</para>
    ///     <para>Counts only visible evidence within budget, excluding even partially displayed redaction markers.</para>
    /// </summary>
    internal static bool HasVisibleEvidence(string original, string filtered, int shown)
    {
        if (original == filtered) return !filtered.AsSpan(0, shown).IsWhiteSpace();

        var remaining = filtered.AsSpan().TrimStart();
        while (filtered.Length - remaining.Length < shown)
        {
            if (!remaining.StartsWith(Redaction, StringComparison.Ordinal)) return true;
            remaining = remaining[Redaction.Length..].TrimStart();
        }
        return false;
    }

    /// <summary>
    ///     <para>按序数比较检查文本中是否包含完整令牌。</para>
    ///     <para>Checks text for the full token using an ordinal comparison.</para>
    /// </summary>
    internal bool Contains(string text) =>
        _protectedValues.Any(value => text.Contains(value, StringComparison.Ordinal)) || _containsHostCredential?.Invoke(text) == true;

    /// <summary>
    ///     <para>同时检查原始 JSON 与解码后的键和字符串。不能解码时按可能泄露处理。</para>
    ///     <para>Checks both raw JSON and decoded keys and strings. Treats undecodable content as a possible disclosure.</para>
    /// </summary>
    internal bool Contains(JsonElement element)
    {
        if ((_protectedValues.Length == 0 && _containsHostCredential is null) || element.ValueKind == JsonValueKind.Undefined) return false;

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
