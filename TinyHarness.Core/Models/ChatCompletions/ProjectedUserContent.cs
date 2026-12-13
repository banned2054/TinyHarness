namespace TinyHarness.Core.Models.ChatCompletions;

/// <summary>
///     <para>已为当前请求选择的用户内容块。</para>
///     <para>A user content block selected for the current request.</para>
/// </summary>
internal abstract record ProjectedUserContent
{
    private ProjectedUserContent() { }

    internal sealed record Text(string Value) : ProjectedUserContent;

    internal sealed record Image(ReadOnlyMemory<byte> Bytes, string MimeType) : ProjectedUserContent;
}
