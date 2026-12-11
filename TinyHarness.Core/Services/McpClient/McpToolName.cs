using System.Security.Cryptography;
using System.Text;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         为外部 MCP 工具生成模型可见名称：<c>mcp_&lt;serverId&gt;_&lt;原始工具名&gt;</c>，统一为小写 ASCII
///         字母、数字和下划线，最多 64 字符。出现字符替换、大小写折叠或截短时，以 server ID 与原始工具名
///         的稳定哈希收尾，使不同原始身份不会折叠成同一个名称；派发始终使用登记的原始工具名。
///     </para>
///     <para>
///         Produces the model-facing name of an external MCP tool: <c>mcp_&lt;serverId&gt;_&lt;originalToolName&gt;</c>,
///         normalized to lowercase ASCII letters, digits and underscores, at most 64 characters. When characters were
///         replaced, case was folded, or the name was shortened, a stable hash of the server id and original tool name
///         is appended so distinct original identities never collapse into one name; dispatch always uses the registered
///         original tool name.
///     </para>
/// </summary>
internal static class McpToolName
{
    /// <summary>
    ///     <para>模型可见名称的长度上限。</para>
    ///     <para>The maximum length of a model-facing name.</para>
    /// </summary>
    internal const int MaximumLength = 64;

    internal const string Prefix     = "mcp_";
    private const int     HashLength = 10;

    /// <summary>
    ///     <para>生成稳定名称；同一 server ID 与原始工具名始终得到同一结果。</para>
    ///     <para>Creates a stable name; one server id and original tool name always yield the same result.</para>
    /// </summary>
    internal static string Create(string serverId, string originalToolName)
    {
        var (server, serverReplaced) = Normalize(serverId);
        var (tool, toolReplaced)     = Normalize(originalToolName);
        var candidate                = Prefix + server + "_" + tool;
        if (!serverReplaced && !toolReplaced && candidate.Length <= MaximumLength) return candidate;

        var hash      = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(serverId + "\n" + originalToolName)));
        var suffix    = "_" + hash[..HashLength].ToLowerInvariant();
        var kept      = candidate.Length <= MaximumLength - suffix.Length
            ? candidate
            : candidate[..(MaximumLength - suffix.Length)];
        return kept.TrimEnd('_') + suffix;
    }

    /// <summary>
    ///     <para>
    ///         把文本规范化为小写 ASCII 字母、数字和下划线：字母折叠为小写，连续下划线折叠为一个，
    ///         首尾下划线裁掉，其余字符替换为下划线。返回值第二项表示是否发生过任何改动。
    ///     </para>
    ///     <para>
    ///         Normalizes text to lowercase ASCII letters, digits and underscores: letters are lowercased, runs of
    ///         underscores collapse to one, leading and trailing underscores are trimmed, and every other character
    ///         becomes an underscore. The second item reports whether anything changed.
    ///     </para>
    /// </summary>
    private static (string Text, bool Replaced) Normalize(string value)
    {
        var builder   = new StringBuilder(value.Length);
        var replaced  = false;
        var underscore = false;
        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character))
            {
                // 只有落在两个字符之间的下划线才保留；连续、首部或尾部的下划线都属于改动。
                if (underscore || character != '_') replaced = true;
                underscore = true;
                continue;
            }

            if (underscore)
            {
                if (builder.Length > 0) builder.Append('_');
                else replaced            = true;
                underscore = false;
            }

            if (char.IsAsciiDigit(character))
            {
                builder.Append(character);
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
            if (char.IsAsciiLetterUpper(character)) replaced = true;
        }

        if (underscore) replaced = true;
        return (builder.ToString(), replaced);
    }
}
