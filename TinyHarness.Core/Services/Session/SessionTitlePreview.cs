using System.Text;

namespace TinyHarness.Core.Services.Session;

/// <summary>
///     <para>从首条用户输入推导侧栏回退标题：只取首行，不拼接后续行，并按 Unicode 标量截断长度。</para>
///     <para>
///         Derives the sidebar fallback title from the first user input: the first line only, never joined with later
///         lines, truncated by Unicode scalars.
///     </para>
/// </summary>
public static class SessionTitlePreview
{
    /// <summary>
    ///     <para>侧栏回退标题的最大 Unicode 标量数。</para>
    ///     <para>The maximum number of Unicode scalars in a sidebar fallback title.</para>
    /// </summary>
    public const int MaxCharacters = 48;

    /// <summary>
    ///     <para>
    ///         取输入在首个换行符之前的首行文本，去掉尾部空白后经 <see cref="Rune" /> 枚举截断到指定长度，
    ///         因此不会留下孤立代理项。空输入或首行无可见内容时返回空字符串，由调用方决定回退显示。
    ///     </para>
    ///     <para>
    ///         Takes the text before the first line break, trims trailing whitespace, and truncates it to the given
    ///         length by enumerating <see cref="Rune" /> values so no unpaired surrogate remains. Returns an empty
    ///         string for empty input or a first line without visible content; callers choose the fallback display.
    ///     </para>
    /// </summary>
    /// <param name="userInput">
    ///     <para>首条用户输入原文，可包含任意换行符。</para>
    ///     <para>The raw first user input, which may contain any line-break character.</para>
    /// </param>
    /// <param name="maxCharacters">
    ///     <para>允许的最大 Unicode 标量数。</para>
    ///     <para>The allowed maximum number of Unicode scalars.</para>
    /// </param>
    public static string FirstLine(string userInput, int maxCharacters = MaxCharacters)
    {
        ArgumentNullException.ThrowIfNull(userInput);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);
        var length = FirstLineLength(userInput);
        var result = new StringBuilder();
        var taken  = 0;
        foreach (var rune in userInput.AsSpan(0, length).EnumerateRunes())
        {
            if (taken == maxCharacters) break;
            result.Append(rune.ToString());
            taken++;
        }

        return result.ToString().TrimEnd();
    }

    /// <summary>
    ///     <para>
    ///         返回首个换行符之前可用区段长度；换行符包含 CR、LF、CRLF、VT、FF、NEL、LS 与 PS，
    ///         与文本渲染的断行集合一致。
    ///     </para>
    ///     <para>
    ///         Returns the usable prefix length before the first line break; line breaks cover CR, LF, CRLF, VT, FF,
    ///         NEL, LS, and PS, matching the breaks used in text rendering.
    ///     </para>
    /// </summary>
    private static int FirstLineLength(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            switch (text[index])
            {
                case '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029' :
                    return index;
            }
        }

        return text.Length;
    }
}
