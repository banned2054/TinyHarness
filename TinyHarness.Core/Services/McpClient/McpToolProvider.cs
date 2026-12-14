using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         普通 Run 的外部 MCP 工具提供者，是 <see cref="ISessionMcpToolProvider" /> 的 Core 实现。
///         每次 <see cref="CreateAsync" /> 读取当前用户配置，为每个已启用且凭据可用的 server 建立连接、
///         分页读取工具目录、按白名单过滤并生成模型可见名称，再把通过冲突检查的工具交给宿主合并。
///         连接与目录随返回的工具集合在同一 Run 内复用，集合释放时全部关闭。
///     </para>
///     <para>
///         The Core implementation of <see cref="ISessionMcpToolProvider" /> for ordinary runs. Each
///         <see cref="CreateAsync" /> reads the current user config, connects every enabled server whose credential is
///         available, pages through its tool catalog, filters by the allowlist and generates model-facing names, then
///         hands the tools that pass the conflict checks to the host for merging. Connections and catalogs are reused
///         through the returned tool set within the same run and all closed when the set is released.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         MCP SDK 的类型止于本层。任何单个 server 的配置、凭据、连接或发现问题都只产生可见诊断并跳过该
///         server，不影响其余 server 与内置工具；只有调用方取消会中断发现。全部 server 都在同一 Run 内使用
///         同一快照，下个 Run 重新发现。
///     </para>
///     <para>
///         MCP SDK types stop at this layer. Any configuration, credential, connection or discovery problem of a single
///         server only produces a visible diagnostic and skips that server without affecting other servers or built-in
///         tools; only caller cancellation interrupts discovery. All servers use one snapshot within the same run, and
///         the next run rediscovers.
///     </para>
/// </remarks>
public sealed partial class McpToolProvider : ISessionMcpToolProvider
{
    private const string HeaderExtension = "x-mcp-header";
    private const string NoServer        = "(none)";
    private const int    MaximumCursorLength        = 4096;
    private const int    MaximumDiagnosticIdLength  = 64;
    private const string DescriptionTruncationMarker = " [...truncated]";
    private const string CredentialMetadataRejection =
        "The tool was not registered because its metadata could expose a protected credential or launch detail.";

    private static readonly TimeSpan DefaultToolTimeout = TimeSpan.FromSeconds(120);

    private readonly IMcpSettingsSource    _settings;
    private readonly Func<string, string?> _readEnvironmentVariable;
    private readonly IMcpDiagnosticSink    _diagnostics;
    private readonly PermissionEngine      _permissions;

    internal PermissionEngine Permissions => _permissions;

    internal WorkspaceAccessState WorkspaceAccess { get; }

    internal McpClientLimits Limits { get; }

    internal IMcpSettingsSource Settings => _settings;

    private string DiscoveryTimeoutText => Limits.DiscoveryTimeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + "s";

    internal Func<DelegatingHandler>? AdditionalHttpHandlerFactory { get; init; }

    /// <summary>
    ///     <para>
    ///         建立提供者。权限引擎与工作区守卫决定外部调用能否派发；设置来源在发现与每次派发前重新读取；
    ///         环境变量读取器与诊断出口仅供宿主和测试替换，缺省读取进程环境变量并写入 Trace。
    ///     </para>
    ///     <para>
    ///         Creates the provider. The permission engine and workspace guard decide whether an external call may
    ///         dispatch; the settings source is read again for discovery and before every dispatch; the environment
    ///         reader and diagnostic sink exist for host and test substitution, defaulting to process environment
    ///         variables and Trace.
    ///     </para>
    /// </summary>
    public McpToolProvider(
        PermissionEngine permissions, WorkspaceAccessState workspaceAccess, IMcpSettingsSource settings,
        McpClientLimits? limits = null, Func<string, string?>? environmentVariableReader = null,
        IMcpDiagnosticSink? diagnostics = null)
    {
        _permissions          = permissions      ?? throw new ArgumentNullException(nameof(permissions));
        WorkspaceAccess       = workspaceAccess  ?? throw new ArgumentNullException(nameof(workspaceAccess));
        _settings             = settings         ?? throw new ArgumentNullException(nameof(settings));
        Limits                = limits           ?? new McpClientLimits();
        _readEnvironmentVariable = environmentVariableReader ?? Environment.GetEnvironmentVariable;
        _diagnostics          = diagnostics      ?? TraceMcpDiagnosticSink.Instance;
    }

    /// <inheritdoc />
    public async Task<ISessionMcpToolSet> CreateAsync(SessionMcpToolRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var run = new McpRunToolSet(this, request.RunId, ResolveToolTimeout(request.ToolTimeout),
                                    request.ContainsKnownCredential);
        try
        {
            var snapshot = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in snapshot.Settings.Diagnostics)
                Report(McpDiagnosticKind.Configuration, diagnostic.ServerId, null, diagnostic.Message);

            if (snapshot.LoadError is { } loadError)
            {
                // 配置读不出来就无法判断哪些连接是用户允许的：不加载任何外部工具。
                Report(McpDiagnosticKind.Configuration, NoServer, null, "External MCP tools were not loaded: " + loadError + ".");
                return run;
            }

            // 工作区只读或未信任时外部调用一律不可派发：不连接、不注册。
            if (!WorkspaceAccess.IsReadOnly)
                await DiscoverAsync(run, snapshot.Settings, request, cancellationToken).ConfigureAwait(false);

            return run;
        }
        catch
        {
            // 发现中途失败或取消：已建立的连接与部分初始化的资源随本 Run 的工具集合一起释放。
            await run.DisposeAsync(cancellationToken).ConfigureAwait(false);
            throw;
        }
    }

    private async Task DiscoverAsync(
        McpRunToolSet run, McpServersSettings settings, SessionMcpToolRequest request, CancellationToken cancellationToken)
    {
        var enabled = settings.EnabledServers.OrderBy(server => server.Id, StringComparer.Ordinal).ToArray();
        if (enabled.Length == 0) return;

        if (enabled.Length > Limits.MaxServers)
        {
            Report(McpDiagnosticKind.Discovery, NoServer, null,
                   $"{enabled.Length} MCP servers are enabled; only the first {Limits.MaxServers} by id were contacted.");
            enabled = enabled[..Limits.MaxServers];
        }

        var candidates = new List<McpToolCandidate>();
        ApprovedStdioLaunch? interrupted = null;
        for (var index = 0; index < enabled.Length; index++)
        {
            var server = enabled[index];
            var previous = interrupted;
            interrupted = null;
            cancellationToken.ThrowIfCancellationRequested();
            if (server.AllowedTools.Count == 0)
            {
                Report(McpDiagnosticKind.Discovery, server.Id, null,
                       "The server is enabled but its allowedTools list is empty; it was not contacted.");
                continue;
            }

            var definition = server.Transport == McpTransportKind.StreamableHttp
                ? await ResolveCurrentHttpDefinitionAsync(server, cancellationToken).ConfigureAwait(false)
                : null;
            var stdio = server.Transport == McpTransportKind.Stdio
                ? await ApproveStdioAsync(server, settings, request, previous, cancellationToken).ConfigureAwait(false)
                : null;
            if (definition is null && stdio is null) continue;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, stdio is null ? CancellationToken.None : request.StdioStartInvalidationToken);
            deadline.CancelAfter(Limits.DiscoveryTimeout);
            var diagnostics = new RunDiagnostics(this, run.RunId, stdio?.Protection ?? new McpCredentialFilter(definition?.BearerToken));
            McpServerConnection? connection = null;
#if DEBUG
            var trace = definition is null ? null :
                McpHttpDiscoveryTrace.TryCreate(request, definition, cancellationToken, deadline.Token);
#endif
            try
            {
                // 凭据保护跟随本 Run 的 HTTPS 连接尝试，即使该 server 最终没有可用目录。
                if (definition is not null)
                {
                    if (definition.Endpoint.Scheme == Uri.UriSchemeHttps && definition.BearerToken is { } bearer)
                        run.RegisterBearer(bearer);
                    connection = await McpServerConnection.ConnectAsync(definition, Limits, diagnostics, deadline.Token,
                                                                        AdditionalHttpHandlerFactory
#if DEBUG
                                                                        , trace
#endif
                                                                       ).ConfigureAwait(false);
                }
                else if (stdio is not null)
                {
                    run.RegisterStdioProtection(stdio.Protection);
                    connection = await McpServerConnection.ConnectStdioAsync(server.Id, stdio.Launch, stdio.Protection,
                                                                             Limits, diagnostics, deadline.Token,
                                                                             resume => CommitStdioResume(stdio, request, resume, deadline.Token),
                                                                             StdioProcessSuspended)
                                                          .ConfigureAwait(false);
                }
                deadline.Token.ThrowIfCancellationRequested();
                if (connection is null) continue;

#if DEBUG
                trace?.StartCatalog();
#endif
                var catalog = await ReadCatalogAsync(server, connection, deadline.Token, cancellationToken).ConfigureAwait(false);
#if DEBUG
                trace?.SetCatalogCount(catalog.Count);
#endif
                cancellationToken.ThrowIfCancellationRequested();
                if (catalog.Count == 0 || !connection.IsOpen) continue;

                candidates.AddRange(catalog);
                run.Add(connection);
                connection = null;
            }
            catch (StdioStartPausedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, server.Id, null,
                                                     "The suspended MCP process was reclaimed. Resume the run to prepare and approve a new launch."));
                interrupted = stdio;
                index--;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var reason = stdio is not null && request.StdioStartInvalidationToken.IsCancellationRequested
                    ? "The Run changed during stdio discovery; the server's tools were not loaded."
                    : $"MCP discovery timed out after {DiscoveryTimeoutText}; the server's tools were not loaded.";
                diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, server.Id, null, reason));
            }
            finally
            {
#if DEBUG
                trace?.FinishDiscovery();
#endif
                if (connection is not null) await connection.DisposeAsync(deadline.Token).ConfigureAwait(false);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        run.Complete(Register(run, candidates, request.ReservedToolNames));
    }

    private async Task<McpServerDefinition?> ResolveCurrentHttpDefinitionAsync(
        McpServerSettings server, CancellationToken cancellationToken)
    {
        var latest = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (latest.LoadError is not null ||
            !latest.Settings.Servers.TryGetValue(server.Id, out var current) || !current.Enabled ||
            McpFingerprint.Of(ConfigIdentity(server)) != McpFingerprint.Of(ConfigIdentity(current)) ||
            WorkspaceAccess.IsReadOnly || _permissions.DeniesNonReadOnlyCapabilities ||
            _permissions.NonReadOnlyBlockReason is not null)
        {
            Report(McpDiagnosticKind.Discovery, server.Id, null,
                   "The HTTP configuration or workspace authorization changed before discovery; the server was not contacted.");
            return null;
        }

        return ResolveDefinition(current);
    }

    /// <summary>
    ///     <para>
    ///         读取该 server 声明的 bearer 令牌。令牌缺失或读取失败只给出含变量名的诊断并跳过该 server，
    ///         令牌值不进入诊断；返回的定义只在内存中持有令牌。
    ///     </para>
    ///     <para>
    ///         Reads the bearer token the server declares. A missing token or a failed read only produces a diagnostic
    ///         naming the variable and skips the server, and the token value never enters diagnostics; the returned
    ///         definition holds the token in memory only.
    ///     </para>
    /// </summary>
    private McpServerDefinition? ResolveDefinition(McpServerSettings server)
    {
        string? token = null;
        if (!string.IsNullOrEmpty(server.BearerTokenEnvironmentVariable))
        {
            try
            {
                token = _readEnvironmentVariable(server.BearerTokenEnvironmentVariable);
            }
            catch (Exception ex)
            {
                Report(McpDiagnosticKind.Discovery, server.Id, null,
                       $"The credential environment variable '{server.BearerTokenEnvironmentVariable}' could not be read " +
                       $"({ex.GetType().Name}); the server was skipped.");
                return null;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                Report(McpDiagnosticKind.Discovery, server.Id, null,
                       $"The credential environment variable '{server.BearerTokenEnvironmentVariable}' is not set; " +
                       "the server was skipped.");
                return null;
            }
        }

        return new McpServerDefinition(server.Id, new Uri(server.Url, UriKind.Absolute), token);
    }

    /// <summary>
    ///     <para>
    ///         用分页重载逐页读取工具目录：跨页按原始名字过滤白名单，限制页数与工具数，检测循环游标，
    ///         重复列出的同名工具标记为歧义。目录不完整时禁用该 server 的全部候选项；调用方取消则传播取消。
    ///     </para>
    ///     <para>
    ///         Reads the tool catalog page by page through the paginated overload: the allowlist filters by original name
    ///         across pages, page and tool counts are limited, looping cursors are detected, and a tool name listed twice
    ///         is marked ambiguous. An incomplete catalog disables all candidates from that server; caller cancellation
    ///         propagates.
    ///     </para>
    /// </summary>
    private async Task<IReadOnlyCollection<McpToolCandidate>> ReadCatalogAsync(
        McpServerSettings server, McpServerConnection connection, CancellationToken discoveryToken,
        CancellationToken cancellationToken)
    {
        var allowed    = new HashSet<string>(server.AllowedTools, StringComparer.Ordinal);
        var accepted   = new Dictionary<string, McpToolCandidate>(StringComparer.Ordinal);
        var seen       = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous  = new HashSet<string>(StringComparer.Ordinal);
        var cursors    = new HashSet<string>(StringComparer.Ordinal);
        var parameters = new ListToolsRequestParams();
        for (var page = 1; ; page++)
        {
#if DEBUG
            var trace = connection.HttpDiscoveryTrace;
            var pageStarted = trace is null ? 0 : Stopwatch.GetTimestamp();
#endif
            ListToolsResult? result;
            try
            {
                discoveryToken.ThrowIfCancellationRequested();
                result = await ReadCatalogPageAsync(connection, parameters, discoveryToken).ConfigureAwait(false);
                discoveryToken.ThrowIfCancellationRequested();
#if DEBUG
                trace?.CatalogPageFinished(page, pageStarted);
#endif
            }
            catch (Exception ex) when (ex is McpException or HttpRequestException or IOException or JsonException or
                                           ArgumentException or InvalidOperationException or OperationCanceledException)
            {
#if DEBUG
                trace?.CatalogPageFinished(page, pageStarted, ex);
#endif
                cancellationToken.ThrowIfCancellationRequested();
                string message = discoveryToken.IsCancellationRequested
                    ? $"MCP discovery timed out after {DiscoveryTimeoutText} while reading tools/list page {page}; " +
                      "none of this server's tools were registered."
                    : $"tools/list page {page} failed ({McpFailures.Describe(ex)}); none of this server's tools were registered.";
                ReportDiscovery(connection, null, message);
                return [];
            }

            if (result is not { Tools: { } tools })
            {
                ReportDiscovery(connection, null,
                                $"tools/list page {page} did not return a tool list; none of this server's tools were registered.");
                return [];
            }

            if (tools.Count > Limits.MaxToolsPerPage)
            {
                ReportDiscovery(connection, null,
                                $"tools/list page {page} lists {tools.Count} tools, above the limit of {Limits.MaxToolsPerPage}; " +
                                "none of this server's tools were registered.");
                return [];
            }

            var nullEntries = 0;
            foreach (var tool in tools)
            {
                if (tool is null)
                {
                    nullEntries++;
                    continue;
                }

                // 不在白名单中的工具是预期状态：不登记也不产生诊断。
                var originalName = tool.Name ?? string.Empty;
                if (!allowed.Contains(originalName) || ambiguous.Contains(originalName)) continue;

                if (connection.Credentials.Contains(originalName) || connection.Credentials.Contains(tool.InputSchema))
                {
                    accepted.Remove(originalName);
                    ambiguous.Add(originalName);
                    ReportDiscovery(connection, null, CredentialMetadataRejection);
                    continue;
                }

                if (!seen.Add(originalName))
                {
                    // 即使前一条 schema 无效，同名条目也无法确定实际派发目标。
                    accepted.Remove(originalName);
                    ambiguous.Add(originalName);
                    ReportDiscovery(connection, originalName,
                                    "The server lists this tool name more than once; the ambiguous tool was not registered.");
                    continue;
                }

                var problem = InspectTool(tool, connection.Credentials, out var description, out var schema);
                if (problem is not null)
                {
                    ReportDiscovery(connection, originalName, "The tool was not registered: " + problem + ".");
                    continue;
                }

                accepted[originalName] = new McpToolCandidate
                {
                    Server          = server,
                    Connection      = connection,
                    OriginalToolName = originalName,
                    Description     = description,
                    Schema          = schema
                };
            }

            if (nullEntries > 0)
                ReportDiscovery(connection, null, $"tools/list page {page} contained {nullEntries} null tool entries; they were skipped.");

            if (accepted.Count > Limits.MaxToolsPerServer)
            {
                ReportDiscovery(connection, null,
                                $"More than {Limits.MaxToolsPerServer} allowlisted tools were found; none of this server's tools were registered.");
                return [];
            }

            var next = result.NextCursor;
            if (string.IsNullOrEmpty(next)) break;
            if (page >= Limits.MaxPagesPerServer)
            {
                ReportDiscovery(connection, null,
                                $"tools/list did not finish within {Limits.MaxPagesPerServer} pages; " +
                                "none of this server's tools were registered.");
                return [];
            }

            if (next.Length > MaximumCursorLength || !cursors.Add(next))
            {
                ReportDiscovery(connection, null,
                                "tools/list returned a repeated or oversized cursor; none of this server's tools were registered.");
                return [];
            }

            parameters.Cursor = next;
        }

        // 目录修订覆盖本 server 全部已登记工具的原始名与 schema，写入每份准备计划的执行策略身份。
        var ordered = accepted.Values.OrderBy(candidate => candidate.OriginalToolName, StringComparer.Ordinal);
        var catalog = string.Join("\n", ordered.Select(candidate => candidate.OriginalToolName + "\n" +
                                                                     candidate.Schema.ToJsonString()));
        var catalogFingerprint = McpFingerprint.Of(catalog);
        foreach (var candidate in accepted.Values) candidate.CatalogFingerprint = catalogFingerprint;
        return accepted.Values;
    }

    /// <summary>
    ///     <para>经 SDK 读取一页并先校验原始 tools 字段，防止缺失字段被 DTO 默认值解释为空目录。</para>
    ///     <para>Reads one page through the SDK and checks the raw tools field before DTO defaults can hide a missing field.</para>
    /// </summary>
    private static async Task<ListToolsResult?> ReadCatalogPageAsync(
        McpServerConnection connection, ListToolsRequestParams parameters, CancellationToken cancellationToken)
    {
        var options = McpJsonUtilities.ProtocolOptions;
        var request = new JsonRpcRequest
        {
            Method = RequestMethods.ToolsList,
            Params = JsonSerializer.SerializeToNode(parameters, options.GetTypeInfo<ListToolsRequestParams>())
        };
        var response = await connection.Client.SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return response.Result is JsonObject result && result["tools"] is JsonArray
            ? result.Deserialize(options.GetTypeInfo<ListToolsResult>())
            : null;
    }

    /// <summary>
    ///     <para>
    ///         检查单个工具的名称、说明与 inputSchema：只接受带 <c>"type": "object"</c> 的对象 schema，
    ///         限制说明长度与 schema 的体积和深度，并拒绝任何使用 x-mcp-header 扩展的 schema。
    ///     </para>
    ///     <para>
    ///         Checks one tool's name, description and inputSchema: only an object schema carrying
    ///         <c>"type": "object"</c> is accepted, description length and schema size and depth are limited, and any
    ///         schema using the x-mcp-header extension is refused.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>不注册的原因；通过检查时为 <see langword="null" />。</para>
    ///     <para>The reason the tool is not registered, or <see langword="null" /> when it passes.</para>
    /// </returns>
    private string? InspectTool(Tool tool, McpCredentialFilter credentials, out string description, out JsonObject schema)
    {
        description = string.Empty;
        schema      = new JsonObject();
        var originalName = tool.Name ?? string.Empty;
        if (originalName.Length > Limits.MaxToolNameLength)
            return $"its name exceeds the limit of {Limits.MaxToolNameLength} characters";
        if (originalName.Any(char.IsControl)) return "its name contains control characters";

        string raw;
        try
        {
            raw = tool.InputSchema.GetRawText();
        }
        catch (InvalidOperationException)
        {
            return "it has no usable inputSchema";
        }

        if (Encoding.UTF8.GetByteCount(raw) > Limits.MaxSchemaBytes)
            return $"its inputSchema exceeds the size limit of {Limits.MaxSchemaBytes} bytes";

        JsonObject schemaNode;
        try
        {
            schemaNode = JsonNode.Parse(raw) as JsonObject
                      ?? throw new InvalidDataException();

            if (schemaNode["type"] is not JsonValue typeValue ||
                !typeValue.TryGetValue<string>(out var typeName) ||
                typeName != "object")
                return "its inputSchema is not an object schema (\"type\": \"object\"), the only form the client can declare";

            // JsonNode 遍历时才构建嵌套属性字典，重复键也必须在单工具边界内捕获。
            if (InspectSchema(schemaNode, 1) is { } problem) return problem;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or JsonException)
        {
            return "its inputSchema is not a JSON object with unique keys";
        }
        catch (InvalidOperationException)
        {
            return "its inputSchema contains invalid Unicode text";
        }

        schema      = schemaNode;
        description = BoundDescription(credentials.Redact(tool.Description ?? string.Empty));
        return null;
    }

    /// <summary>
    ///     <para>递归检查 schema 的嵌套深度、字符串解码和 x-mcp-header 扩展。</para>
    ///     <para>
    ///         Recursively checks schema depth, string decoding and the x-mcp-header extension.
    ///     </para>
    /// </summary>
    private string? InspectSchema(JsonNode? node, int depth)
    {
        if (depth > Limits.MaxJsonDepth) return $"its inputSchema exceeds the JSON depth limit of {Limits.MaxJsonDepth}";

        switch (node)
        {
            case JsonObject objectNode :
                foreach (var (key, child) in objectNode)
                {
                    // SDK 会把带 x-mcp-header 的参数值镜像进 HTTP 请求头，改变出站承载方式：这类工具不注册。
                    if (string.Equals(key, HeaderExtension, StringComparison.Ordinal))
                        return "its inputSchema uses the x-mcp-header extension, which would copy argument values " +
                               "into HTTP request headers";

                    if (InspectSchema(child, depth + 1) is { } problem) return problem;
                }

                break;
            case JsonArray arrayNode :
                foreach (var child in arrayNode)
                    if (InspectSchema(child, depth + 1) is { } problem) return problem;
                break;
            case JsonValue value when value.GetValueKind() == JsonValueKind.String :
                // 序列化会解码字符串；在单工具检查内提前拒绝无效的 Unicode 转义。
                _ = value.GetValue<string>();
                break;
        }

        return null;
    }

    /// <summary>
    ///     <para>
    ///         为候选工具生成模型可见名称并做冲突检查：生成名相异的歧义项与内置名一律不注册，
    ///         通过检查的工具经工作区守卫包装后按名称排序返回。
    ///     </para>
    ///     <para>
    ///         Generates model-facing names for the candidates and checks conflicts: ambiguous entries sharing a
    ///         generated name and built-in names are never registered; tools that pass are wrapped by the workspace
    ///         guard and returned sorted by name.
    ///     </para>
    /// </summary>
    private IReadOnlyList<ITool> Register(McpRunToolSet run, List<McpToolCandidate> candidates, IReadOnlyList<string> reservedToolNames)
    {
        var byName = new Dictionary<string, List<McpToolCandidate>>(StringComparer.Ordinal);
        foreach (var entry in candidates)
        {
            entry.ToolName = McpToolName.Create(entry.Server.Id, entry.OriginalToolName);
            if (entry.Connection.Credentials.Contains(entry.Server.Id) ||
                entry.Connection.Credentials.Contains(entry.ToolName[McpToolName.Prefix.Length..]) ||
                entry.Connection.Credentials.ContainsCredential(entry.ToolName))
            {
                ReportDiscovery(entry.Connection, null, CredentialMetadataRejection);
                continue;
            }

            if (!byName.TryGetValue(entry.ToolName, out var group)) byName[entry.ToolName] = group = [];
            group.Add(entry);
        }

        var tools = new List<ITool>();
        foreach (var (name, group) in byName)
        {
            if (group.Count > 1)
            {
                // 不同的 server 或原始工具名折叠成了同一个模型可见名称：无法保证派发身份，全部不注册。
                foreach (var ambiguous in group)
                    ReportDiscovery(ambiguous.Connection, ambiguous.OriginalToolName,
                                    $"Its model-facing name '{name}' collides with another MCP tool; the ambiguous tool was not registered.");
                continue;
            }

            // 内置名优先：外部工具撞名即丢弃，绝不替换或挤掉内置工具。
            if (reservedToolNames.Any(reserved => string.Equals(reserved, name, StringComparison.OrdinalIgnoreCase)))
            {
                ReportDiscovery(group[0].Connection, group[0].OriginalToolName,
                                $"Its model-facing name '{name}' collides with a built-in tool; the external tool was not registered.");
                continue;
            }

            var candidate = group[0];
            var registration = new McpToolRegistration
            {
                ServerId           = candidate.Server.Id,
                Endpoint           = candidate.Connection.Endpoint,
                Connection         = candidate.Connection,
                OriginalToolName   = candidate.OriginalToolName,
                ToolName           = candidate.ToolName,
                Description        = candidate.Description,
                Schema             = candidate.Schema,
                ConfigFingerprint  = McpFingerprint.Of(ConfigIdentity(candidate.Server)),
                CatalogFingerprint = candidate.CatalogFingerprint
            };
            var external = new McpExternalTool(this, run, registration);
            if (candidate.Connection.Credentials.ContainsCredential(external.Definition.Description))
            {
                ReportDiscovery(candidate.Connection, null, CredentialMetadataRejection);
                continue;
            }

            run.AddRegistration(registration);
            tools.Add(WorkspaceAccess.Guard(() => external));
        }

        return tools.OrderBy(tool => tool.Definition.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    ///     <para>
    ///         连接设置的规范身份，包含传输参数与工具白名单。身份只用于计算指纹，不进入诊断或模型。
    ///     </para>
    ///     <para>
    ///         Canonical connection settings, including transport inputs and the allowlist. The identity only feeds the
    ///         fingerprint and never enters diagnostics or model requests.
    ///     </para>
    /// </summary>
    internal static string ConfigIdentity(McpServerSettings server)
    {
        if (server.Stdio is { } stdio)
            return string.Join('\n',
                               [server.Id, "stdio", server.Enabled ? "enabled" : "disabled",
                                stdio.Command, stdio.WorkingDirectory, stdio.Backend.ToString(),
                                stdio.Arguments.Count.ToString(CultureInfo.InvariantCulture), .. stdio.Arguments,
                                stdio.EnvironmentAllowlist.Count.ToString(CultureInfo.InvariantCulture), .. stdio.EnvironmentAllowlist,
                                .. server.AllowedTools]);

        return string.Join('\n', [server.Id, ((int)server.Transport).ToString(CultureInfo.InvariantCulture), server.Url,
                                  server.BearerTokenEnvironmentVariable ?? string.Empty, server.Enabled ? "enabled" : "disabled",
                                  .. server.AllowedTools]);
    }

    /// <summary>
    ///     <para>
    ///         截短 server 自报的工具说明并显式标记；宿主加在说明前的来源与审批提示不计入这个上限。
    ///     </para>
    ///     <para>
    ///         Truncates the server-reported tool description with an explicit marker; the provenance and approval
    ///         notice the host prepends does not count towards this limit.
    ///     </para>
    /// </summary>
    private string BoundDescription(string description)
    {
        if (description.Length <= Limits.MaxDescriptionCharacters) return description;
        return description[..Limits.MaxDescriptionCharacters] + DescriptionTruncationMarker;
    }

    private TimeSpan ResolveToolTimeout(TimeSpan requested) =>
        requested <= TimeSpan.Zero ? DefaultToolTimeout
        : requested > Limits.MaximumToolTimeout ? Limits.MaximumToolTimeout
        : requested;

    private static void ReportDiscovery(McpServerConnection connection, string? toolName, string message) =>
        connection.Diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery,
                                                        connection.ServerId, toolName, message));

    internal void Report(McpDiagnosticKind kind, string serverId, string? toolName, string message)
    {
        try
        {
            _diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, kind, Readable(serverId), toolName, message));
        }
        catch (Exception)
        {
            // 诊断出口自身的故障不得改变任何工具调用的结局；该诊断随之丢弃。
        }
    }

    /// <summary>
    ///     <para>把可能来自未校验配置键的 server ID 截短并去掉控制字符，防止诊断文本被注入换行。</para>
    ///     <para>
    ///         Truncates a server id that may come from an unvalidated config key and removes control characters so
    ///         diagnostic text cannot be injected with line breaks.
    ///     </para>
    /// </summary>
    private static string Readable(string serverId)
    {
        var text     = serverId.Length > MaximumDiagnosticIdLength ? serverId[..MaximumDiagnosticIdLength] : serverId;
        var readable = new StringBuilder(text.Length);
        foreach (var character in text)
            readable.Append(char.IsControl(character) ? '?' : character);
        return readable.ToString();
    }

    /// <summary>
    ///     <para>转发带 Run 标识的连接与发现诊断，并遮盖当前连接的凭据。</para>
    ///     <para>
    ///         Forwards connection and discovery diagnostics with the run identity and redacts the connection credential.
    ///     </para>
    /// </summary>
    private sealed class RunDiagnostics(McpToolProvider owner, string runId, McpCredentialFilter credentials) : IMcpDiagnosticSink
    {
        public void Report(McpDiagnostic diagnostic) =>
            owner.Report(diagnostic.Kind, credentials.Redact(diagnostic.ServerId),
                         diagnostic.ToolName is { } toolName ? credentials.Redact(toolName) : null,
                         credentials.Redact($"run {runId}: {diagnostic.Message}"));
    }

    private sealed class McpToolCandidate
    {
        public required McpServerSettings Server { get; init; }

        public required McpServerConnection Connection { get; init; }

        public required string OriginalToolName { get; init; }

        public required string Description { get; init; }

        public required JsonObject Schema { get; init; }

        public string ToolName { get; set; } = string.Empty;

        public string CatalogFingerprint { get; set; } = string.Empty;
    }
}

/// <summary>
///     <para>稳定指纹：SHA-256 的前 16 位十六进制（小写），用于配置、目录与参数摘要的身份比较。</para>
///     <para>
///         A stable fingerprint: the first 16 lowercase hex digits of SHA-256, used to compare configuration, catalog
///         and argument identities.
///     </para>
/// </summary>
internal static class McpFingerprint
{
    internal static string Of(string canonical) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..16].ToLowerInvariant();
}

/// <summary>
///     <para>
///         一次 Run 的外部工具集合：本 Run 发现的工具、它持有的全部连接，以及派发日志使用的 Run 标识。
///         释放时按建立的逆序关闭连接；重复释放无操作，释放失败只报告诊断。
///     </para>
///     <para>
///         One run's external tool set: the tools discovered for this run, every connection it owns, and the run identity
///         used in dispatch logs. Disposal closes connections in reverse creation order; repeated disposal does nothing,
///         and a failed disposal only produces a diagnostic.
///     </para>
/// </summary>
internal sealed class McpRunToolSet : ISessionMcpToolSet
{
    private readonly List<McpServerConnection> _connections = [];
    private readonly Dictionary<(string Server, string Tool), McpToolRegistration> _registrations = [];
    private readonly HashSet<string> _bearers = new(StringComparer.Ordinal);
    private readonly List<McpCredentialFilter> _stdioProtection = [];
    private readonly Func<string, bool>? _containsHostCredential;

    internal string RunId { get; }

    internal TimeSpan ToolTimeout { get; }

    public IReadOnlyList<ITool> Tools { get; private set; } = [];

    internal McpRunToolSet(
        McpToolProvider owner, string runId, TimeSpan toolTimeout, Func<string, bool>? containsHostCredential)
    {
        Owner       = owner;
        RunId       = runId;
        ToolTimeout = toolTimeout;
        _containsHostCredential = containsHostCredential;
    }

    private McpToolProvider Owner { get; }

    internal void Add(McpServerConnection connection) => _connections.Add(connection);

    internal void AddRegistration(McpToolRegistration registration) =>
        _registrations.Add((registration.ServerId, registration.OriginalToolName), registration);

    /// <summary>
    ///     <para>用已发现的工具与连接绑定固定的宿主图片映射。</para>
    ///     <para>Binds a fixed host image mapping to an already discovered tool and connection.</para>
    /// </summary>
    internal ITool BindImageTool(string serverId, string originalToolName, string mapping,
                                 Func<McpImageMapping, McpImageToolBinding> bind)
    {
        if (!_registrations.TryGetValue((serverId, originalToolName), out var registration))
            throw new InvalidDataException("The selected MCP image tool is unavailable in this run's catalog.");

        var imageMapping = McpImageMapping.Bind(mapping, registration.Schema);
        var tool = new McpExternalTool(Owner, this, registration, bind(imageMapping), imageMapping);
        return Owner.WorkspaceAccess.Guard(() => tool);
    }

    internal void RegisterBearer(string bearer) => _bearers.Add(bearer);

    internal void RegisterStdioProtection(McpCredentialFilter protection) => _stdioProtection.Add(protection);

    internal void Complete(IReadOnlyList<ITool> tools) => Tools = tools;

    /// <summary>
    ///     <para>检查参数是否含宿主已知凭据，或本 Run 尝试建立连接时使用的 bearer。</para>
    ///     <para>Checks arguments against known host credentials and bearers used for connection attempts in this run.</para>
    /// </summary>
    internal bool ContainsArgumentCredential(JsonElement arguments) =>
        McpCredentialFilter.ContainsDecodedText(arguments, ContainsCredential);

    internal bool ContainsCredential(string text) =>
        _containsHostCredential?.Invoke(text) == true ||
        _bearers.Any(bearer => text.Contains(bearer, StringComparison.Ordinal)) ||
        _stdioProtection.Any(protection => protection.Contains(text));

    /// <summary>
    ///     <para>记录一次调用的日志行：只含 Run、调用标识、目的地与说明。</para>
    ///     <para>Writes the log line of one call: only the run, call identity, destination and description.</para>
    /// </summary>
    internal void Report(McpDiagnosticKind kind, McpToolRegistration registration, string? callId, string message)
    {
        var credentials = registration.Connection.Credentials;
        Owner.Report(kind, credentials.Redact(registration.ServerId), credentials.Redact(registration.OriginalToolName),
                     credentials.Redact($"run {RunId}; call {callId ?? "-"}; {registration.Endpoint}: {message}"));
    }

    /// <summary>
    ///     <para>关闭本 Run 的全部连接；已释放时不再操作。</para>
    ///     <para>Closes every connection of this run; a no-op once released.</para>
    /// </summary>
    public ValueTask DisposeAsync() => DisposeAsync(CancellationToken.None);

    internal async ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        try
        {
            for (var index = _connections.Count - 1; index >= 0; index--)
            {
                var connection = _connections[index];
                _connections.RemoveAt(index);
                await connection.DisposeAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _registrations.Clear();
            _bearers.Clear();
            _stdioProtection.Clear();
        }
    }
}

/// <summary>
///     <para>缺省诊断出口：把诊断写入 Trace。诊断文本本身不含凭据与异常报文。</para>
///     <para>
///         The default diagnostic sink: diagnostics go to Trace. The diagnostic text itself carries no credentials or
///         exception text.
///     </para>
/// </summary>
internal sealed class TraceMcpDiagnosticSink : IMcpDiagnosticSink
{
    internal static readonly TraceMcpDiagnosticSink Instance = new();

    public void Report(McpDiagnostic diagnostic) =>
        Trace.TraceWarning("MCP {0} server '{1}'{2}: {3}", diagnostic.Kind, diagnostic.ServerId,
                           diagnostic.ToolName is { } tool ? " tool '" + tool + "'" : string.Empty, diagnostic.Message);
}
