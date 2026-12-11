using System.Text;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         MCP 可见诊断的宿主展示单一来源：判断一条诊断是否需要让用户看到，并写成不含控制字符的单行文本。
///         配置条目与发现问题始终可见；调用结局只有不是单纯成功时可见；派发本身不上屏。
///         CLI 与 Desktop 共用这份规则。诊断文本本身已不含凭据、HTTP 头与异常报文，这里只补上转义与排版。
///     </para>
///     <para>
///         The single source for presenting visible MCP diagnostics in a host: whether one diagnostic needs to reach
///         the user, and its single-line text without control characters. Configuration and discovery problems are
///         always shown; a call outcome is shown unless it is a plain success; the dispatch itself is not shown.
///         CLI and Desktop share this rule. The diagnostic text already carries no credentials, HTTP headers or
///         exception text; this only adds escaping and layout.
///     </para>
/// </summary>
public static class McpDiagnosticDisplay
{
    private const string NoServer           = "(none)";
    private const string PlainSuccessSuffix = ": succeeded";

    /// <summary>
    ///     <para>
    ///         返回需要让用户看到的诊断文本，不需要上屏时返回 <see langword="null" />。
    ///         未发送、server 报错与结果未知都属于必须可见的结局；派发与单纯成功已由审批、工具行和模型结果表达。
    ///     </para>
    ///     <para>
    ///         Returns the text of a diagnostic the user needs to see, or <see langword="null" /> when it stays off
    ///         screen. Not sent, a server-reported error and an unknown result are outcomes that must be visible; the
    ///         dispatch and a plain success are already expressed by the approval, the tool line and the model result.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>不含控制字符的单行文本；不上屏时为 <see langword="null" />。</para>
    ///     <para>A single line without control characters, or <see langword="null" /> when it stays off screen.</para>
    /// </returns>
    public static string? Describe(McpDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        var message = SingleLine(diagnostic.Message);
        if (diagnostic.Kind == McpDiagnosticKind.Dispatch) return null;

        // 成功结局按工具写出的固定措辞识别；措辞一旦改变，这里只会多显示一行成功结局，不会隐藏失败。
        if (diagnostic.Kind == McpDiagnosticKind.Outcome && message.EndsWith(PlainSuccessSuffix, StringComparison.Ordinal))
            return null;

        var server = SingleLine(diagnostic.ServerId);
        if (server == NoServer) return "mcp: " + message;

        var scope = " server '" + server + "'";
        if (diagnostic.ToolName is { } tool) scope += " tool '" + SingleLine(tool) + "'";
        return "mcp:" + scope + ": " + message;
    }

    /// <summary>
    ///     <para>
    ///         把控制字符与行、段分隔符替换为问号：配置键等原文可能携带换行，一行诊断不得被拆成多行。
    ///     </para>
    ///     <para>
    ///         Replaces control characters and line or paragraph separators with question marks: raw text such as a
    ///         config key may carry a line break, and one diagnostic must not be split into several lines.
    ///     </para>
    /// </summary>
    private static string SingleLine(string value)
    {
        var readable = value.ToCharArray();
        for (var index = 0; index < readable.Length; index++)
            if (char.IsControl(readable[index]) || readable[index] is '\u2028' or '\u2029') readable[index] = '?';
        return new string(readable);
    }
}
