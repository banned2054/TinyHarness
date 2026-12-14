using System.Text.Json;
using TinyHarness.Core.Services.McpClient;

namespace TinyHarness.Core.Services.Session;

internal static class ImageObservationText
{
    internal static string? RefusalReason(string text, Func<string, bool>? containsCredential = null)
    {
        if (containsCredential?.Invoke(text) == true) return "contains a registered credential";
        return ContainsImagePayload(text) ? "contains image data or an image URL" : null;
    }

    internal static void ValidateArguments(JsonElement arguments, Func<string, bool>? containsCredential,
                                           string refusalPrefix = "inspect_media refused")
    {
        if (containsCredential is not null && McpCredentialFilter.ContainsDecodedText(arguments, containsCredential))
            throw new InvalidDataException($"{refusalPrefix} because the arguments contain a registered credential.");
        if (McpCredentialFilter.ContainsDecodedText(arguments, ContainsImagePayload))
            throw new InvalidDataException($"{refusalPrefix} because the arguments contain image data or an image URL.");
        if (arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("question", out var question) &&
            question.ValueKind == JsonValueKind.String && arguments.TryGetProperty("context", out var context) &&
            context.ValueKind == JsonValueKind.String && MarkdownImageReference.Exists($"{question.GetString()}\n{context.GetString()}"))
            throw new InvalidDataException($"{refusalPrefix} because the arguments contain image data or an image URL.");
    }

    internal static bool IsUnsafeToolResult(string content, Func<string, bool> containsCredential)
    {
        var candidate = content.AsSpan().TrimStart();
        if (candidate.IsEmpty || candidate[0] is not ('{' or '[' or '"'))
            return RefusalReason(content, containsCredential) is not null;

        try
        {
            // JSON 转义会改变 Markdown 的换行与代码标记，工具结果按实际解码字段复核。
            using var document = JsonDocument.Parse(content);
            return McpCredentialFilter.ContainsDecodedText(document.RootElement,
                text => RefusalReason(text, containsCredential) is not null);
        }
        catch (JsonException)
        {
            return candidate[0] == '{' || RefusalReason(content, containsCredential) is not null;
        }
    }

    /// <summary>
    ///     <para>识别图片 URL、Markdown 图片引用及受支持原件的 Base64 签名，不访问目标或解码载荷。</para>
    ///     <para>Recognizes image URLs, Markdown image references and supported originals' Base64 signatures without fetching or decoding them.</para>
    /// </summary>
    internal static bool ContainsImagePayload(string text)
    {
        var candidate = text.AsSpan();
        for (var index = 0; index < candidate.Length; index++)
        {
            var tail = candidate[index..];
            if (tail.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) && HasImageMediaType(tail[11..]))
                return true;
            if ((tail.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                 tail.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) && IsImageLink(tail)) return true;

            // PNG/JPEG 是原件支持的两种格式。检查固定签名，避免把原件重新编码成大字符串。
            if (tail.StartsWith("iVBORw0KGg", StringComparison.Ordinal) ||
                ((tail.StartsWith("/9j/", StringComparison.Ordinal) || tail.StartsWith("_9j_", StringComparison.Ordinal)) &&
                 HasBase64Continuation(tail[4..])))
                return true;
        }
        return MarkdownImageReference.Exists(text);
    }

    private static bool IsImageLink(ReadOnlySpan<char> tail)
    {
        const int maxLinkLength = 4096;
        var end = 0;
        while (end < Math.Min(tail.Length, maxLinkLength) && !char.IsWhiteSpace(tail[end]) &&
               tail[end] is not ('"' or '\'' or '<' or '>' or ')' or ']'))
            end++;
        var url = tail[..end].TrimEnd(".,;".AsSpan());
        var query = url.IndexOfAny('?', '#');
        var path = query < 0 ? url : url[..query];
        var schemeLength = tail[4] == ':' ? 7 : 8;
        if (path.Length <= schemeLength) return false;
        var slash = path[schemeLength..].LastIndexOf('/');
        if (slash < 0) return false;
        var file = path[(slash + schemeLength + 1)..];
        var dot = Math.Max(file.LastIndexOf('.'), file.LastIndexOf("%2e", StringComparison.OrdinalIgnoreCase));
        if (dot < 0) return false;
        var extension = file[(dot + (file[dot] == '.' ? 1 : 3))..];
        return extension.Equals("png", StringComparison.OrdinalIgnoreCase) || extension.Equals("jpg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("jpeg", StringComparison.OrdinalIgnoreCase) || extension.Equals("gif", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("webp", StringComparison.OrdinalIgnoreCase) || extension.Equals("svg", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("bmp", StringComparison.OrdinalIgnoreCase) || extension.Equals("tif", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("tiff", StringComparison.OrdinalIgnoreCase) || extension.Equals("ico", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals("avif", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasImageMediaType(ReadOnlySpan<char> tail)
    {
        var length = 0;
        while (length < tail.Length && (char.IsAsciiLetterOrDigit(tail[length]) || tail[length] is '.' or '+' or '-' or '_'))
            length++;
        return length > 0 && length < tail.Length && tail[length] is ';' or ',';
    }

    private static bool HasBase64Continuation(ReadOnlySpan<char> tail)
    {
        var count = 0;
        foreach (var character in tail)
        {
            if (char.IsWhiteSpace(character)) continue;
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('+' or '/' or '-' or '_')) return false;
            if (++count == 8) return true;
        }
        return false;
    }
}
