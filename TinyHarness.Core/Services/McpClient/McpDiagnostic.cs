namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>MCP 诊断的种类：配置条目、连接与发现、已批准调用的派发，以及一次调用的结局。</para>
///     <para>
///         The kinds of MCP diagnostics: configuration entries, connection and discovery, the dispatch of an approved
///         call, and the outcome of a call.
///     </para>
/// </summary>
public enum McpDiagnosticKind
{
    /// <summary>
    ///     <para>用户配置中的 MCP 条目无效并被跳过。</para>
    ///     <para>An MCP entry in the user config is invalid and was skipped.</para>
    /// </summary>
    Configuration,

    /// <summary>
    ///     <para>连接、握手或工具发现失败与超限。</para>
    ///     <para>A connection, handshake or tool discovery failed or exceeded a limit.</para>
    /// </summary>
    Discovery,

    /// <summary>
    ///     <para>一次已获单次人工确认的调用即将发出。</para>
    ///     <para>A call that holds a single human confirmation is about to be sent.</para>
    /// </summary>
    Dispatch,

    /// <summary>
    ///     <para>一次调用结束：成功、server 报错、未发送或结果未知。</para>
    ///     <para>A call ended: succeeded, server-reported error, not sent, or unknown result.</para>
    /// </summary>
    Outcome
}

/// <summary>
///     <para>
///         一条 MCP 可见诊断：种类、server ID、原始工具名与说明。说明只含调用标识、目的地与结局分类，
///         不含凭据、HTTP 头、请求或响应正文，也不含 SDK 与 server 的异常报文。
///     </para>
///     <para>
///         One visible MCP diagnostic: kind, server id, original tool name and a description. The description carries only
///         the call identity, the destination and the outcome class — never credentials, HTTP headers, request or response
///         bodies, or SDK and server exception text.
///     </para>
/// </summary>
public sealed record McpDiagnostic(
    DateTimeOffset    TimestampUtc,
    McpDiagnosticKind Kind,
    string            ServerId,
    string?           ToolName,
    string            Message);

/// <summary>
///     <para>
///         MCP 可见诊断的出口。宿主负责把诊断呈现给用户并写入自己的日志；实现必须同步返回且不得抛出异常，
///         诊断失败不能改变任何工具调用的结局。
///     </para>
///     <para>
///         The sink for visible MCP diagnostics. The host presents them to the user and writes its own logs; an
///         implementation must return synchronously and never throw, since a diagnostic failure must not change any tool
///         call outcome.
///     </para>
/// </summary>
public interface IMcpDiagnosticSink
{
    /// <summary>
    ///     <para>接收一条诊断。</para>
    ///     <para>Receives one diagnostic.</para>
    /// </summary>
    void Report(McpDiagnostic diagnostic);
}
