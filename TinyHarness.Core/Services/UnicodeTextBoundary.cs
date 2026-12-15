using System.Text;

namespace TinyHarness.Core.Services;

/// <summary>
///     <para>为按 UTF-16 代码单元裁剪的文本计算不拆开代理对的边界。</para>
///     <para>Computes UTF-16 code-unit boundaries that never split a surrogate pair.</para>
/// </summary>
internal static class UnicodeTextBoundary
{
    /// <summary>
    ///     <para>返回不超过指定上限且不以孤立高代理结尾的前缀长度。</para>
    ///     <para>Returns a prefix length within the limit that does not end with an unpaired high surrogate.</para>
    /// </summary>
    public static int HeadLength(string text, int maximumLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        var length = Math.Clamp(maximumLength, 0, text.Length);
        while (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return length;
    }

    /// <summary>
    ///     <para>返回不超过指定上限且不以孤立高代理结尾的前缀长度。</para>
    ///     <para>Returns a prefix length within the limit that does not end with an unpaired high surrogate.</para>
    /// </summary>
    public static int HeadLength(StringBuilder text, int maximumLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        var length = Math.Clamp(maximumLength, 0, text.Length);
        while (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return length;
    }

    /// <summary>
    ///     <para>返回不早于指定下限且不以孤立低代理开头的后缀起始索引。</para>
    ///     <para>Returns a suffix start index not earlier than the minimum that does not begin with an unpaired low surrogate.</para>
    /// </summary>
    public static int TailStart(string text, int minimumStart)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = Math.Clamp(minimumStart, 0, text.Length);
        while (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return start;
    }

    /// <summary>
    ///     <para>返回不早于指定下限且不以孤立低代理开头的后缀起始索引。</para>
    ///     <para>Returns a suffix start index not earlier than the minimum that does not begin with an unpaired low surrogate.</para>
    /// </summary>
    public static int TailStart(StringBuilder text, int minimumStart)
    {
        ArgumentNullException.ThrowIfNull(text);
        var start = Math.Clamp(minimumStart, 0, text.Length);
        while (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return start;
    }
}
