namespace TinyHarness.Core.Services.Session;

internal static class MarkdownImageReference
{
    private const int MaxMarkupLength = 4096;

    /// <summary>
    ///     <para>识别直接图片、已定义的引用图片和内嵌 img 标签；跳过转义与代码示例。</para>
    ///     <para>Recognizes inline images, resolved reference images and inline img tags while skipping escapes and code examples.</para>
    /// </summary>
    internal static bool Exists(string value)
    {
        if (!value.Contains("![", StringComparison.Ordinal) && !value.Contains("<img", StringComparison.OrdinalIgnoreCase))
            return false;
        var text = value.AsSpan();
        var (definitions, fences) = ReadSurface(text);
        var start = 0;
        foreach (var fence in fences)
        {
            if (ContainsImage(text[start..fence.Start.Value], definitions)) return true;
            start = fence.End.Value;
        }
        return ContainsImage(text[start..], definitions);
    }

    private static bool ContainsImage(ReadOnlySpan<char> text, HashSet<string> definitions)
    {
        for (var index = 0; index < text.Length; index++)
        {
            var tail = text[index..];
            if (tail[0] == '\\' && tail.Length > 1 &&
                tail[1] is >= '!' and <= '/' or >= ':' and <= '@' or >= '[' and <= '`' or >= '{' and <= '~')
            {
                index++;
                continue;
            }
            if (tail[0] == '`')
            {
                index += SkipInlineCode(tail, RunLength(tail, '`')) - 1;
                continue;
            }
            if (tail.StartsWith("<img", StringComparison.OrdinalIgnoreCase) && tail.Length > 4 &&
                (char.IsWhiteSpace(tail[4]) || tail[4] is '>' or '/') && tail[4..].Contains('>')) return true;
            if (!tail.StartsWith("![", StringComparison.Ordinal)) continue;
            var end = ClosingDelimiter(tail, 1, '[', ']');
            if (end < 0) continue;
            var label = tail[2..end];
            var suffix = tail[(end + 1)..];
            if (suffix.StartsWith("(", StringComparison.Ordinal) && ClosingDelimiter(suffix, 0, '(', ')') >= 0)
                return true;
            if (suffix.StartsWith("[", StringComparison.Ordinal))
            {
                var referenceEnd = ClosingDelimiter(suffix, 0, '[', ']');
                if (referenceEnd < 0) continue;
                if (referenceEnd > 1) label = suffix[1..referenceEnd];
            }
            if (definitions.Count != 0 && !label.Trim().IsEmpty && definitions.Contains(NormalizeLabel(label))) return true;
        }
        return false;
    }

    private static int ClosingDelimiter(ReadOnlySpan<char> text, int start, char opening, char closing)
    {
        var depth = 1;
        var end = start + Math.Min(MaxMarkupLength, text.Length - start);
        for (var index = start + 1; index < end; index++)
        {
            var character = text[index];
            if (character == '\\') index++;
            else if (character == opening) depth++;
            else if (character == closing && --depth == 0) return index;
        }
        return -1;
    }

    /// <summary>
    ///     <para>只收集围栏代码之外的显式引用定义，不按列表编号宽度推断续行。</para>
    ///     <para>Collects explicit reference definitions outside fenced code without inferring continuation from marker width.</para>
    /// </summary>
    private static (HashSet<string> Definitions, List<Range> Fences) ReadSurface(ReadOnlySpan<char> text)
    {
        var definitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fences = new List<Range>();
        var fence = '\0';
        var fenceLength = 0;
        var fenceStart = 0;
        var listQuoteDepth = -1;
        var fenceContainer = default(Container);
        foreach (var range in text.Split('\n'))
        {
            var rawLine = text[range];
            var content = ContainerContent(rawLine, out var container, listQuoteDepth);
            if (fence != '\0' && LeavesFence(rawLine, content, container, fenceContainer))
            {
                fences.Add(fenceStart..range.Start.Value);
                fence = '\0';
            }

            var line = content.TrimEnd();
            if (fence == '\0')
            {
                if (container.Quotes < listQuoteDepth ||
                    (container.Quotes == listQuoteDepth && !container.Indented && !line.IsEmpty))
                    listQuoteDepth = -1;
                if (container.ListQuoteDepth >= 0)
                    listQuoteDepth = listQuoteDepth < 0 ? container.ListQuoteDepth : Math.Min(listQuoteDepth, container.ListQuoteDepth);
            }
            if (line.IsEmpty) continue;

            if (line[0] is '`' or '~' && RunLength(line, line[0]) is var run && run >= 3)
            {
                if (fence == '\0')
                {
                    (fence, fenceLength, fenceStart) = (line[0], run, range.Start.Value);
                    fenceContainer = container.ListIndent == 0 && container.Indented && listQuoteDepth >= 0
                        ? container with { ListIndent = rawLine.Length - content.Length }
                        : container;
                }
                else if (line[0] == fence && run >= fenceLength && line[run..].IsEmpty &&
                         CanCloseFence(container, fenceContainer))
                {
                    fences.Add(fenceStart..range.End.Value);
                    fence = '\0';
                }
                continue;
            }
            if (fence != '\0' || line[0] != '[') continue;
            var end = ClosingDelimiter(line, 0, '[', ']');
            if (end <= 0 || end + 1 >= line.Length || line[end + 1] != ':') continue;
            var destination = line[(end + 2)..].Trim();
            if (destination.IsEmpty && range.End.Value < text.Length)
            {
                var following = text[(range.End.Value + 1)..];
                var newline = following.IndexOf('\n');
                destination = ContainerContent(newline < 0 ? following : following[..newline], out var followingContainer,
                                               listQuoteDepth).TrimEnd();
                if (followingContainer.Quotes < container.Quotes || followingContainer.ListQuoteDepth >= 0 ||
                    destination.StartsWith("~~~", StringComparison.Ordinal) || destination.StartsWith("```", StringComparison.Ordinal))
                    continue;
            }
            if (!destination.IsEmpty) definitions.Add(NormalizeLabel(line[1..end]));
        }
        if (fence != '\0') fences.Add(fenceStart..text.Length);
        return (definitions, fences);
    }

    private static string NormalizeLabel(ReadOnlySpan<char> label) =>
        string.Join(' ', label.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static ReadOnlySpan<char> ContainerContent(ReadOnlySpan<char> line, out Container container, int listQuoteDepth)
    {
        var originalLength = line.Length;
        var quotes = 0;
        var listIndent = 0;
        var markerQuoteDepth = -1;
        var indented = false;
        while (!line.IsEmpty)
        {
            var content = listQuoteDepth >= 0 && quotes >= listQuoteDepth ? line.TrimStart(" \t".AsSpan())
                : line[Math.Min(3, RunLength(line, ' '))..];
            indented = content.Length != line.Length;
            line = content;
            if (line.IsEmpty) break;
            if (line[0] == '>')
            {
                quotes++;
                line = line[(line.Length > 1 && IsContainerSpace(line[1]) ? 2 : 1)..];
                continue;
            }

            var markerLength = ListMarkerLength(line);
            if (markerLength == 0) break;
            line = line[(markerLength + 1)..];
            listIndent = originalLength - line.Length;
            if (markerQuoteDepth < 0) markerQuoteDepth = quotes;
            listQuoteDepth = quotes;
        }
        container = new Container(quotes, listIndent, markerQuoteDepth, indented);
        return line;
    }

    private static int ListMarkerLength(ReadOnlySpan<char> line)
    {
        if (line.Length > 1 && line[0] is '-' or '+' or '*' && IsContainerSpace(line[1])) return 1;

        var digits = 0;
        while (digits < Math.Min(9, line.Length) && char.IsAsciiDigit(line[digits])) digits++;
        return digits > 0 && digits + 1 < line.Length && line[digits] is '.' or ')' && IsContainerSpace(line[digits + 1])
            ? digits + 1 : 0;
    }

    private static bool IsContainerSpace(char character) => character is ' ' or '\t';

    private static bool LeavesFence(ReadOnlySpan<char> rawLine, ReadOnlySpan<char> content, Container container,
                                   Container fenceContainer) =>
        container.Quotes < fenceContainer.Quotes ||
        (!rawLine.Trim().IsEmpty && rawLine.Length - content.Length + RunLength(content, ' ') < fenceContainer.ListIndent);

    private static bool CanCloseFence(Container container, Container fenceContainer) =>
        container.Quotes == fenceContainer.Quotes && container.ListIndent == 0;

    private readonly record struct Container(int Quotes, int ListIndent, int ListQuoteDepth, bool Indented);

    private static int SkipInlineCode(ReadOnlySpan<char> text, int length)
    {
        for (var index = length; index < text.Length; index++)
        {
            if (text[index] != '`') continue;
            var run = RunLength(text[index..], '`');
            if (run == length) return index + run;
            index += run - 1;
        }
        return length;
    }

    private static int RunLength(ReadOnlySpan<char> text, char character)
    {
        var length = 0;
        while (length < text.Length && text[length] == character) length++;
        return length;
    }
}
