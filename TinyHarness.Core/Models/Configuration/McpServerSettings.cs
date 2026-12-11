using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Runtime;

namespace TinyHarness.Core.Models.Configuration;

/// <summary>
///     <para>外部 MCP server 的 Streamable HTTP 或本地 stdio 传输。</para>
///     <para>An external MCP server's Streamable HTTP or local stdio transport.</para>
/// </summary>
public enum McpTransportKind
{
    /// <summary>
    ///     <para>MCP Streamable HTTP 传输：向单一 endpoint 发送 POST 请求，响应为 JSON 或 SSE 流。</para>
    ///     <para>
    ///         The MCP Streamable HTTP transport: POST requests to a single endpoint, answered with JSON or an SSE
    ///         stream.
    ///     </para>
    /// </summary>
    StreamableHttp,

    /// <summary>
    ///     <para>由宿主审批并持有本地进程的 stdio 传输。</para>
    ///     <para>Local stdio transport through a process approved and owned by the host.</para>
    /// </summary>
    Stdio
}

/// <summary>
///     <see cref="McpTransportKind" /> 字符串值的解析与规范写出；配置加载与用户配置写出共用同一份映射。
///     Parses and canonically writes <see cref="McpTransportKind" /> string values; config loading and user-config writing share one mapping.
/// </summary>
public static class McpTransportParser
{
    /// <summary>
    ///     <para>Streamable HTTP 的规范 JSON 值。</para>
    ///     <para>The canonical JSON value for Streamable HTTP.</para>
    /// </summary>
    public const string StreamableHttpValue = "streamableHttp";

    /// <summary>
    ///     <para>全部可接受的取值说明，供诊断文本使用。</para>
    ///     <para>The accepted values, for diagnostic text.</para>
    /// </summary>
    public const string AcceptedValuesText = "'streamableHttp' or 'stdio'";

    private const string StdioValue = "stdio";

    /// <summary>
    ///     <para>大小写不敏感地解析传输名；未实现或拼错的取值一律返回 false，不回落到其他传输。</para>
    ///     <para>
    ///         Parses a transport name case-insensitively; unimplemented or misspelled values return false and never
    ///         fall back to another transport.
    ///     </para>
    /// </summary>
    public static bool TryParse(string? text, out McpTransportKind value)
    {
        if (string.Equals(text?.Trim(), StreamableHttpValue, StringComparison.OrdinalIgnoreCase))
        {
            value = McpTransportKind.StreamableHttp;
            return true;
        }
        if (string.Equals(text?.Trim(), StdioValue, StringComparison.OrdinalIgnoreCase))
        {
            value = McpTransportKind.Stdio;
            return true;
        }

        value = McpTransportKind.StreamableHttp;
        return false;
    }

    /// <summary>
    ///     <para>写出规范值，与读取端互逆。</para>
    ///     <para>Writes the canonical value, the inverse of the reading side.</para>
    /// </summary>
    public static string ToValueString(McpTransportKind value) => value switch
    {
        McpTransportKind.StreamableHttp => StreamableHttpValue,
        McpTransportKind.Stdio          => StdioValue,
        _                               => throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown MCP transport.")
    };
}

/// <summary>
///     <para>
///         用户配置中一个外部 MCP server 的连接设置。HTTP 仅保存凭据引用，stdio 保存受控启动配置。
///         每个 server 缺省禁用，启用后必须列出允许发布给模型的原始工具名。
///     </para>
///     <para>
///         Connection settings for an external MCP server in user config. HTTP stores only credential references and
///         stdio stores controlled launch settings. Servers default to disabled and enabled servers require a tool allowlist.
///     </para>
/// </summary>
public sealed record McpServerSettings
{
    /// <summary>
    ///     <para>server ID 的最大长度。</para>
    ///     <para>The maximum length of a server id.</para>
    /// </summary>
    public const int MaximumIdLength = 64;

    /// <summary>
    ///     <para>endpoint URL 的最大长度。</para>
    ///     <para>The maximum length of the endpoint URL.</para>
    /// </summary>
    public const int MaximumUrlLength = 2048;

    /// <summary>
    ///     <para>每个 server 允许列出的原始工具名上限。</para>
    ///     <para>The maximum number of original tool names one server may allow.</para>
    /// </summary>
    public const int MaximumAllowedTools = 256;

    /// <summary>
    ///     <para>单个原始工具名的最大长度。</para>
    ///     <para>The maximum length of one original tool name.</para>
    /// </summary>
    public const int MaximumToolNameLength = 256;

    /// <summary>
    ///     <para>server ID，即 <c>settings.mcpServers</c> 下的键；字母或数字开头，其余为字母、数字、点、下划线或连字符。</para>
    ///     <para>
    ///         The server id, i.e. the key under <c>settings.mcpServers</c>; it starts with a letter or digit and
    ///         otherwise uses letters, digits, dots, underscores or hyphens.
    ///     </para>
    /// </summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>
    ///     <para>是否启用；缺省 false。启用后 <see cref="AllowedTools" /> 还必须非空才会连接。</para>
    ///     <para>
    ///         Whether the server is enabled; defaults to false. An enabled server is contacted only when
    ///         <see cref="AllowedTools" /> is non-empty.
    ///     </para>
    /// </summary>
    public bool Enabled { get; init; }

    public McpTransportKind Transport { get; init; } = McpTransportKind.StreamableHttp;

    /// <summary>
    ///     <para>
    ///         endpoint 的绝对 URL：必须为 https（仅 loopback 主机允许 http），不得内嵌 userinfo、查询串或片段。
    ///         令牌等凭据只能经 <see cref="BearerTokenEnvironmentVariable" /> 引用。
    ///     </para>
    ///     <para>
    ///         The absolute endpoint URL: it must use https (http is allowed for a loopback host only) and must not embed
    ///         userinfo, a query string or a fragment. Credentials such as tokens are referenced only through
    ///         <see cref="BearerTokenEnvironmentVariable" />.
    ///     </para>
    /// </summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>
    ///     <para>保存 bearer 令牌的环境变量名；为空表示该 endpoint 不使用凭据。令牌值不进入配置。</para>
    ///     <para>
    ///         The name of the environment variable holding the bearer token; empty means the endpoint uses no
    ///         credential. The token value never enters the config.
    ///     </para>
    /// </summary>
    public string? BearerTokenEnvironmentVariable { get; init; }

    internal McpStdioSettings? Stdio { get; init; }

    /// <summary>
    ///     <para>允许发布给模型的 MCP 原始工具名（序数精确匹配）；不在列表中的工具不注册、不可调用。</para>
    ///     <para>
    ///         The original MCP tool names that may be published to the model (exact ordinal matches); tools outside
    ///         the list are neither registered nor callable.
    ///     </para>
    /// </summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];
}

/// <summary>
///     <para>仅来自可信用户配置的 stdio 启动选项；环境只记录允许读取的名称。</para>
///     <para>Stdio launch options from trusted user config, with only approved environment names retained.</para>
/// </summary>
internal sealed class McpStdioSettings
{
    internal required string Command { get; init; }
    internal required IReadOnlyList<string> Arguments { get; init; }
    internal required string WorkingDirectory { get; init; }
    internal required ProcessExecutionBackendKind Backend { get; init; }
    internal required IReadOnlyList<string> EnvironmentAllowlist { get; init; }

    internal const string HostBackend = "host";
    internal const string SandboxBackend = "windowsSandbox";
}

/// <summary>
///     <para>一条被跳过的 MCP server 配置诊断：只含 server ID 与原因，不含配置中的任何取值。</para>
///     <para>
///         A diagnostic for one skipped MCP server entry: the server id and the reason only, never any configured
///         value.
///     </para>
/// </summary>
public sealed record McpConfigDiagnostic(string ServerId, string Message);

/// <summary>
///     <para>未通过校验而被跳过的 server 条目的原始 JSON；保存时原样写回，不丢弃用户尚未修正的配置。值为 JSON null 时 <see cref="Source" /> 为 null。</para>
///     <para>
///         The raw JSON of a server entry that failed validation and was skipped; it is written back verbatim on save
///         so the user's not-yet-corrected config is never dropped. <see cref="Source" /> is null when the value was
///         JSON null.
///     </para>
/// </summary>
public sealed record McpRejectedServerEntry(string Id, JsonNode? Source)
{
    /// <summary>
    ///     <para>读取时的 JSON 原文，包含可能无法解码的字符串。</para>
    ///     <para>The original JSON text, including strings that may fail to decode.</para>
    /// </summary>
    internal string? RawJson { get; init; }
}

/// <summary>
///     <para>
///         用户配置 <c>settings.mcpServers</c> 的绑定结果：通过校验的 server、被跳过条目的诊断及其原始 JSON。
///         诊断只对当前进程可见，不写入配置文件。
///     </para>
///     <para>
///         The bound result of the user-config <c>settings.mcpServers</c>: validated servers, diagnostics for skipped
///         entries, and their raw JSON. Diagnostics live for the current process only and are never written to the file.
///     </para>
/// </summary>
public sealed record McpServersSettings
{
    private static readonly IReadOnlyDictionary<string, McpServerSettings> EmptyServers =
        new Dictionary<string, McpServerSettings>(StringComparer.Ordinal);

    /// <summary>
    ///     <para>通过校验的 server，按 ID 索引；枚举顺序不确定，需要稳定顺序时由调用方按 ID 排序。</para>
    ///     <para>
    ///         Validated servers indexed by id; enumeration order is unspecified, so callers sort by id when order
    ///         matters.
    ///     </para>
    /// </summary>
    public IReadOnlyDictionary<string, McpServerSettings> Servers { get; init; } = EmptyServers;

    public IReadOnlyList<McpConfigDiagnostic> Diagnostics { get; init; } = [];

    public IReadOnlyList<McpRejectedServerEntry> RejectedEntries { get; init; } = [];

    /// <summary>
    ///     <para>用户供应商配置引用的环境变量名，供 stdio 防止继承其他模型的凭据。</para>
    ///     <para>User model-profile environment references that stdio must exclude from its child environment.</para>
    /// </summary>
    internal IReadOnlyList<string> ModelCredentialEnvironmentNames { get; init; } = [];

    /// <summary>
    ///     <para>server ID 无法解码的原始 JSON 属性，供保存时保留该键值对。</para>
    ///     <para>Raw JSON properties with undecodable server IDs, retained as key-value pairs when saving.</para>
    /// </summary>
    internal IReadOnlyList<string> RejectedPropertiesWithUnreadableIds { get; init; } = [];

    /// <summary>
    ///     <para>已启用的 server；白名单为空的启用项仍在其中，由调用方给出诊断后跳过。</para>
    ///     <para>
    ///         The enabled servers; an enabled server with an empty allowlist stays included and is skipped by the
    ///         caller with a diagnostic.
    ///     </para>
    /// </summary>
    public IEnumerable<McpServerSettings> EnabledServers => Servers.Values.Where(server => server.Enabled);
}
