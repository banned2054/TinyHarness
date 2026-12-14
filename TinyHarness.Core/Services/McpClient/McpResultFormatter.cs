using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         把 MCP 的 <see cref="CallToolResult" /> 转成有界的 <see cref="ToolResult.Content" />：文本块与
///         structuredContent 先处理凭据回显；结构化结果保留完整 JSON 或明确省略。图片、音频、资源链接等
///         不支持的内容块只报告数量与类型，不读取、不跟随链接。
///     </para>
///     <para>
///         Turns an MCP <see cref="CallToolResult" /> into a bounded <see cref="ToolResult.Content" />: text blocks and
///         structuredContent are checked for credential echoes, and structured JSON is kept whole or explicitly omitted.
///         Unsupported blocks such as images, audio and resource links are only counted by type and never read or followed.
///     </para>
/// </summary>
internal static class McpResultFormatter
{
    private const string StructuredPrefix    = "\n[structuredContent]\n";
    private const int    ReservedForNotices  = 384;
    private const int    TruncationAllowance = 80;
    private const int    MaximumTypeCount    = 4;
    private const int    MaximumTypeLength   = 32;

    /// <summary>
    ///     <para>生成回传模型的结果；<paramref name="maximumCharacters" /> 约束整段文本，状态行与各类说明始终保留。</para>
    ///     <para>
    ///         Builds the result returned to the model; <paramref name="maximumCharacters" /> bounds the whole text
    ///         while the status line and notices are always kept.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     <para>结果缺少内容列表或含有无效的空块。</para>
    ///     <para>The result has no content list or contains an invalid null block.</para>
    /// </exception>
    internal static ToolResult Format(
        ExternalCallTarget target, CallToolResult result, McpCredentialFilter credentials, int maximumCharacters,
        McpImageArguments? imageArguments = null)
    {
        if (result.Content is null || result.Content.Any(block => block is null or TextContentBlock { Text: null }))
            throw new InvalidDataException("The MCP tool result contains invalid content.");

        var isError = result.IsError == true;
        var textBlocks = result.Content.OfType<TextContentBlock>().Select(block => block.Text).ToArray();
        var joined = string.Join("\n", textBlocks);
        var compact = imageArguments is not null && textBlocks.Length > 1 ? string.Concat(textBlocks) : null;
        // 块间换行可能拆散凭据。逐块脱敏与整体脱敏不一致时，不能安全地保留片段。
        if (compact is not null && credentials.Contains(compact) &&
            credentials.Redact(compact) != string.Concat(textBlocks.Select(credentials.Redact)))
            return new ToolResult
            {
                Succeeded = false,
                Content = "The MCP image tool returned no readable observation: protected text spans content blocks.",
                OutputTruncated = true
            };

        var hasTextEcho = imageArguments is not null &&
                          (imageArguments.ContainsImageEcho(joined) ||
                           compact is not null && imageArguments.ContainsImageEcho(compact));
        var hasStructuredEcho = imageArguments is not null &&
                                result.StructuredContent is { } content &&
                                (imageArguments.ContainsImageEcho(content.GetRawText()) ||
                                 McpCredentialFilter.ContainsDecodedText(content, imageArguments.ContainsImageEcho));
        var hasImageEcho = hasTextEcho || hasStructuredEcho;
        var header  = $"MCP tool {Quote(target.OriginalToolName)} on server {Quote(target.ServerId)} " +
                      $"at {target.Endpoint}: " +
                      (isError ? "the server reported an error (isError). The text below comes from the server." :
                       hasImageEcho ? "the response echoed submitted image data." : "succeeded.");

        var builder   = new StringBuilder(header);
        var remaining = Math.Max(0, maximumCharacters - header.Length - ReservedForNotices);
        var truncated = false;

        var text = hasTextEcho ? string.Empty : credentials.Redact(joined);
        if (hasTextEcho)
        {
            builder.Append("\n[text content omitted: it echoes submitted image data.]");
            truncated = true;
        }
        var shown = text.Length > 0 ? AppendTextSection(builder, text, ref remaining, ref truncated) : 0;
        var hasStructuredContent = false;
        if (result.StructuredContent is { } structured)
        {
            if (hasStructuredEcho)
            {
                builder.Append("\n[structuredContent omitted: it echoes submitted image data.]");
                truncated = true;
            }
            else
            {
                var included = TryAppendStructuredContent(builder, structured, credentials, remaining);
                truncated |= !included;
                hasStructuredContent = included && structured.ValueKind != JsonValueKind.Null;
            }
        }

        if (imageArguments is not null && !isError && !hasImageEcho &&
            !hasStructuredContent && !McpCredentialFilter.HasVisibleEvidence(joined, text, shown))
            return new ToolResult
            {
                Succeeded = false,
                Content = "The MCP image tool returned no readable observation.",
                OutputTruncated = truncated
            };

        if (text.Length == 0 && result.StructuredContent is null && !isError && !hasTextEcho)
            builder.Append(" The server returned no content.");

        var unsupported = result.Content.Where(block => block is not TextContentBlock)
                               .GroupBy(block => ReadableType(block.Type))
                               .OrderBy(group => group.Key, StringComparer.Ordinal)
                               .ToArray();
        if (unsupported.Length > 0)
        {
            // 不支持的块只报数量与类型：不读取其中数据，也不跟随资源链接。
            var types = unsupported.Take(MaximumTypeCount)
                                  .Select(group => $"{group.Key} x{group.Count()}");
            builder.Append("\n[not read] ").Append(unsupported.Sum(group => group.Count()))
                   .Append(" content block(s) of unsupported type(s) were not fetched or included: ")
                   .Append(string.Join(", ", types));
            if (unsupported.Length > MaximumTypeCount) builder.Append(", ...");
            builder.Append('.');
        }

        return new ToolResult
        {
            Succeeded       = !isError && !hasImageEcho,
            Content         = builder.ToString(),
            OutputTruncated = truncated
        };
    }

    /// <summary>
    ///     <para>把值转成单行 JSON 字符串字面量：引号、反斜杠、控制字符与非 ASCII 字符都被转义。</para>
    ///     <para>
    ///         Renders a value as a single-line JSON string literal with quotes, backslashes, control characters and
    ///         non-ASCII characters escaped.
    ///     </para>
    /// </summary>
    internal static string Quote(string value) => JsonValue.Create(value)!.ToJsonString();

    private static int AppendTextSection(StringBuilder builder, string text, ref int remaining, ref bool truncated)
    {
        var cost = 1 + text.Length;
        if (cost <= remaining)
        {
            builder.Append('\n').Append(text);
            remaining -= cost;
            return text.Length;
        }

        truncated = true;
        var shown = remaining - 1 - TruncationAllowance;
        if (shown <= 0)
        {
            builder.Append($"\n[text content omitted: {text.Length} characters do not fit the result budget of this call.]");
            return 0;
        }

        builder.Append('\n').Append(text, 0, shown)
               .Append($"\n[truncated: showing {shown} of {text.Length} characters]");
        remaining = 0;
        return shown;
    }

    private static bool TryAppendStructuredContent(
        StringBuilder builder, JsonElement content, McpCredentialFilter credentials, int remaining)
    {
        if (credentials.Contains(content))
        {
            builder.Append("\n[structuredContent omitted: it contains an MCP credential.]");
            return false;
        }

        var json = content.GetRawText();
        if (StructuredPrefix.Length + json.Length > remaining)
        {
            builder.Append($"\n[structuredContent omitted: {json.Length} characters do not fit the result budget of this call.]");
            return false;
        }

        builder.Append(StructuredPrefix).Append(json);
        return true;
    }

    private static string ReadableType(string? type)
    {
        var text     = type ?? "unknown";
        var readable = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (readable.Length >= MaximumTypeLength) break;
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '-') readable.Append(character);
        }

        return readable.Length > 0 ? readable.ToString() : "unknown";
    }
}
