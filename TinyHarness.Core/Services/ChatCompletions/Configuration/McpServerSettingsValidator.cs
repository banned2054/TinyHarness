using TinyHarness.Core.Models.Configuration;

namespace TinyHarness.Core.Services.ChatCompletions.Configuration;

/// <summary>
///     <para>
///         MCP server 连接设置的共享校验：server ID、传输名、endpoint URL、凭据引用与工具白名单。
///         配置加载与保存共用同一份规则；只校验结构与取值，不读取环境变量、不探测服务、不读写磁盘。
///     </para>
///     <para>
///         Shared validation for MCP server connection settings: server id, transport name, endpoint URL, credential
///         reference and tool allowlist. Config loading and saving share these rules; only structure and values are
///         checked, with no environment access, no service probing and no disk access.
///     </para>
/// </summary>
/// <remarks>
///     <para>诊断只描述哪个字段不合法，不复述字段取值，配置里误填的凭据因此不会进入诊断文本。</para>
///     <para>
///         Diagnostics name the invalid field without repeating its value, so a credential pasted into the wrong field never
///         reaches diagnostic text.
///     </para>
/// </remarks>
public static class McpServerSettingsValidator
{
    private const int MaximumEnvironmentVariableLength = 256;
    private const int MaximumStdioArguments = 128;
    private const int MaximumStdioArgumentCharacters = 8192;
    private const int MaximumStdioEnvironmentNames = 32;

    private static readonly string[] ProtectedEnvironmentNameParts =
        ["TOKEN", "SECRET", "PASSWORD", "CREDENTIAL", "AUTH", "APIKEY", "PRIVATEKEY", "PROXY"];

    /// <summary>
    ///     <para>校验全部有效 server；任一无效即抛出带字段路径的异常，保证已保存的配置始终可以再次保存。</para>
    ///     <para>
    ///         Validates every valid server; any invalid one throws with its field path so a saved config can always be
    ///         saved again.
    ///     </para>
    /// </summary>
    public static void Validate(McpServersSettings? settings)
    {
        if (settings is null) return;

        foreach (var server in settings.Servers.Values)
            if (GetError(server) is { } error)
                throw new InvalidDataException($"User config field 'settings.mcpServers.{server.Id}' {error}.");
    }

    /// <summary>
    ///     <para>返回首个校验错误的片段（以 must 或 has 开头），设置有效时为 <see langword="null" />。</para>
    ///     <para>
    ///         The first validation error fragment (starting with must or has), or <see langword="null" /> when the
    ///         settings are valid.
    ///     </para>
    /// </summary>
    public static string? GetError(McpServerSettings server)
    {
        ArgumentNullException.ThrowIfNull(server);

        if (!IsValidServerId(server.Id))
            return "must be a server id of 1-64 characters: a letter or digit first, then letters, digits, '.', '_' or '-'";

        if (!Enum.IsDefined(server.Transport))
            return $"has an unsupported transport; expected {McpTransportParser.AcceptedValuesText}";

        var transportError = server.Transport == McpTransportKind.Stdio ? GetStdioError(server) : GetHttpError(server);
        if (transportError is not null) return transportError;

        if (server.AllowedTools.Count > McpServerSettings.MaximumAllowedTools)
            return $"lists more than {McpServerSettings.MaximumAllowedTools} allowedTools";

        if (server.Enabled && server.AllowedTools.Count == 0)
            return "has an empty allowedTools list; an enabled server must allow at least one original tool name";

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in server.AllowedTools)
            if (string.IsNullOrWhiteSpace(tool)                       ||
                tool.Length > McpServerSettings.MaximumToolNameLength ||
                tool.Any(char.IsControl)                              ||
                !seen.Add(tool))
                return "has an invalid allowedTools entry; expected distinct non-empty tool names of at most " +
                       $"{McpServerSettings.MaximumToolNameLength} characters without control characters";

        return null;
    }

    private static string? GetHttpError(McpServerSettings server)
    {
        if (server.Stdio is not null) return "has stdio launch settings for an HTTP transport";

        // 缺省禁用的半配置 HTTP 条目允许暂时没有 URL。
        var variable = server.BearerTokenEnvironmentVariable;
        if ((server.Enabled || server.Url.Length > 0) && GetUrlError(server.Url, !string.IsNullOrEmpty(variable)) is { } urlError)
            return urlError;

        if (variable is { Length: > 0 } &&
            (variable.Length > MaximumEnvironmentVariableLength ||
             variable.Any(character => char.IsControl(character) || char.IsWhiteSpace(character))              ||
             variable.Contains('=')))
            return "has an invalid bearerTokenEnvironmentVariable; expected an environment variable name without " +
                   "whitespace, control characters or '='";

        return null;
    }

    private static string? GetStdioError(McpServerSettings server)
    {
        if (server.Url.Length != 0 || server.BearerTokenEnvironmentVariable is not null)
            return "has HTTP endpoint or bearer settings for stdio";
        if (server.Stdio is not { } stdio || !Enum.IsDefined(stdio.Backend))
            return "must explicitly select a stdio execution backend";
        if (!IsLocalAbsolutePath(stdio.Command) ||
            !Path.GetExtension(stdio.Command).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return "must provide command as an absolute local .exe path";
        if (!IsLocalAbsolutePath(stdio.WorkingDirectory))
            return "must provide workingDirectory as an absolute local path";

        if (stdio.Arguments.Count > MaximumStdioArguments ||
            stdio.Arguments.Any(argument => argument is null || argument.Any(char.IsControl)) ||
            stdio.Arguments.Sum(argument => (long)argument.Length) > MaximumStdioArgumentCharacters)
            return "has invalid arguments; expected a bounded string array without control characters";

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (stdio.EnvironmentAllowlist.Count > MaximumStdioEnvironmentNames ||
            stdio.EnvironmentAllowlist.Any(name => !IsAllowedEnvironmentName(name) || !seen.Add(name)))
            return "has an invalid environmentAllowlist; expected distinct environment names without credential or proxy entries";

        return null;
    }

    private static bool IsLocalAbsolutePath(string path) =>
        path.Length is > 0 and <= McpServerSettings.MaximumUrlLength &&
        path == path.Trim() && !path.Any(char.IsControl) &&
        Path.IsPathFullyQualified(path) &&
        !path.StartsWith("//", StringComparison.Ordinal) &&
        (!OperatingSystem.IsWindows() ||
         (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && !path.AsSpan(2).Contains(':')));

    private static bool IsAllowedEnvironmentName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaximumEnvironmentVariableLength ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_')) return false;

        var normalized = name.Replace("_", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        return !ProtectedEnvironmentNameParts.Any(part => normalized.Contains(part, StringComparison.Ordinal));
    }

    /// <summary>
    ///     <para>
    ///         校验 endpoint URL：绝对、https（仅 loopback 主机允许 http）、不含 userinfo、查询串、片段、空白或控制字符。
    ///         首版只接受 bearer 环境变量引用一种凭据形式，URL 任何位置都不得承载凭据。
    ///     </para>
    ///     <para>
    ///         Validates the endpoint URL: absolute, https (http only for a loopback host), and free of userinfo, query,
    ///         fragment, whitespace and control characters. The first release accepts credentials only as bearer environment
    ///         variable references, so no part of the URL may carry one.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>错误片段；URL 为空时返回“必须是非空 URL”。</para>
    ///     <para>The error fragment; an empty URL yields the non-empty requirement.</para>
    /// </returns>
    public static string? GetUrlError(string? url) => GetUrlError(url, hasBearerReference : false);

    private static string? GetUrlError(string? url, bool hasBearerReference)
    {
        if (string.IsNullOrWhiteSpace(url)) return "must be a non-empty absolute URL";
        if (url.Length > McpServerSettings.MaximumUrlLength)
            return $"must be at most {McpServerSettings.MaximumUrlLength} characters";
        if (url.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            return "must not contain whitespace or control characters";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "must be an absolute URL";
        if (uri.UserInfo.Length > 0) return "must not embed credentials";
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            return "must use https; plain http is accepted only for a loopback host";
        if (uri.Scheme == Uri.UriSchemeHttp && hasBearerReference)
            return "must use https when bearerTokenEnvironmentVariable is configured";
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return "must not contain a query string or a fragment; pass credentials through " +
                   "bearerTokenEnvironmentVariable instead";

        return null;
    }

    internal static bool IsValidServerId(string id)
    {
        if (id.Length is 0 or > McpServerSettings.MaximumIdLength || !char.IsAsciiLetterOrDigit(id[0])) return false;

        foreach (var character in id)
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-'))
                return false;

        return true;
    }
}
