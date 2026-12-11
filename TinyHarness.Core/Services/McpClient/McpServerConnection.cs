using System.Net.Http;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
// 本命名空间与 SDK 的 McpClient 类型同名，用别名区分，避免简单名称被解析成命名空间。
using McpSdkClient = ModelContextProtocol.Client.McpClient;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         一个 MCP server 在单次 Run 内的连接：独立的 HTTP 策略、经一次性派发装饰器包裹的传输，
///         以及完成握手后的 <c>McpClient</c>。连接、目录与工具对象在同一 Run 内复用，
///         Run 结束时整体释放；下个 Run 重新连接并重新发现。
///     </para>
///     <para>
///         One MCP server's connection within a single run: its own HTTP policy, the transport wrapped by the
///         single-dispatch decorator, and the <c>McpClient</c> after the handshake. The connection, catalog and
///         tool objects are reused within the run and released together when it ends; the next run reconnects and
///         rediscovers.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         HTTP 策略与模型供应商互不继承：不跟随重定向、不保存 Cookie、不使用模型侧的代理与认证设置，
///         只把配置的 bearer 令牌作为该 endpoint 的请求头。SDK 使用空日志器：它的警告含 endpoint URL 与
///         server 返回的报文，宿主日志不得输出这些内容。
///     </para>
///     <para>
///         The HTTP policy inherits nothing from the model provider: redirects are not followed, cookies are not stored,
///         and the model side's proxy and authentication settings are unused; only the configured bearer token is sent as
///         a request header for this endpoint. The SDK gets a null logger because its warnings contain the endpoint URL
///         and server-returned text, which must never reach host logs.
///     </para>
/// </remarks>
internal sealed class McpServerConnection : IAsyncDisposable
{
    /// <summary>
    ///     <para>握手时报告给 server 的客户端名称；只发送协议所需的身份信息。</para>
    ///     <para>
    ///         The client name reported to the server at the handshake; only the identity the protocol requires is
    ///         sent.
    ///     </para>
    /// </summary>
    internal const string ClientName = "TinyHarness";

    /// <summary>
    ///     <para>握手时报告给 server 的客户端版本。</para>
    ///     <para>The client version reported to the server at the handshake.</para>
    /// </summary>
    internal const string ClientVersion = "0.1.0";

    private const  string        AuthorizationHeader = "Authorization";
    private static readonly TimeSpan DisposeTimeout = TimeSpan.FromSeconds(5);

    private int _disposed;

    public required string ServerId { get; init; }

    public required Uri Endpoint { get; init; }

    public required SingleDispatchClientTransport Guard { get; init; }

    public required McpSdkClient Client { get; init; }

    internal HttpClient? Http { get; init; }

#if DEBUG
    internal McpHttpDiscoveryTrace? HttpDiscoveryTrace { get; init; }
#endif

    private McpStdioProcessTransport? StdioTransport { get; init; }

    internal required IMcpDiagnosticSink Diagnostics { get; init; }

    internal McpCredentialFilter Credentials { get; init; } = McpCredentialFilter.None;

    /// <summary>
    ///     <para>连接是否仍可派发请求；宿主释放或 SDK 会话结束后为 false。</para>
    ///     <para>Whether the connection can still dispatch, false after host disposal or SDK session completion.</para>
    /// </summary>
    internal bool IsOpen => Volatile.Read(ref _disposed) == 0 && !Client.Completion.IsCompleted;

    /// <summary>
    ///     <para>
    ///         连接一个 server：建立独立 HTTP 客户端、完成协议握手。失败时不抛出，清理已创建的资源并经诊断出口
    ///         报告原因；调用方取消仍然向上传播。
    ///     </para>
    ///     <para>
    ///         Connects one server: builds the independent HTTP client and completes the protocol handshake. A failure
    ///         does not throw; created resources are cleaned up and the reason goes to the diagnostic sink, while caller
    ///         cancellation still propagates.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>握手成功的连接；连接失败时为 <see langword="null" />。</para>
    ///     <para>The connected server, or <see langword="null" /> on connection failure.</para>
    /// </returns>
    internal static async Task<McpServerConnection?> ConnectAsync(
        McpServerDefinition server, McpClientLimits limits, IMcpDiagnosticSink diagnostics,
        CancellationToken cancellationToken, Func<DelegatingHandler>? additionalHandlerFactory = null
#if DEBUG
        , McpHttpDiscoveryTrace? trace = null
#endif
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var credentials = server.BearerToken is null ? McpCredentialFilter.None : new McpCredentialFilter(server.BearerToken);
        if (server.BearerToken is not null &&
            (!server.Endpoint.IsAbsoluteUri || server.Endpoint.Scheme != Uri.UriSchemeHttps))
        {
            diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery,
                                                credentials.Redact(server.Id), null,
                                                "MCP bearer authentication requires an HTTPS endpoint; the server was not contacted."));
            return null;
        }

        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies        = false,
            ConnectTimeout    = limits.ConnectTimeout
        };
        var policy = new McpHttpPolicyHandler(server.Endpoint, limits.MaxTransportResponseBytes) { InnerHandler = sockets };
#if DEBUG
        policy.DiscoveryTrace = trace;
#endif
        // 整次调用的时限由调用方令牌约束；HttpClient.Timeout 只覆盖到响应头，SSE 响应下不起作用。
        var http = new HttpClient(policy, disposeHandler : true) { Timeout = Timeout.InfiniteTimeSpan };
        SingleDispatchClientTransport? guard = null;
        try
        {
            if (additionalHandlerFactory?.Invoke() is { } additionalHandler)
            {
                additionalHandler.InnerHandler = sockets;
                policy.InnerHandler = additionalHandler;
            }

            var transportOptions = new HttpClientTransportOptions
            {
                Endpoint                 = server.Endpoint,
                TransportMode            = HttpTransportMode.StreamableHttp,
                // TinyHarness 不处理 server 主动发起的请求，不打开独立 GET 流。
                EnableStandaloneGetStream = false,
                // 名称只用于日志：给 SDK 一个不含 URL 的标识。
                Name                     = server.Id
            };
            if (server.BearerToken is not null)
                transportOptions.AdditionalHeaders = new Dictionary<string, string>
                {
                    [AuthorizationHeader] = "Bearer " + server.BearerToken
                };

            guard = new SingleDispatchClientTransport(
                new HttpClientTransport(transportOptions, http, NullLoggerFactory.Instance, ownsHttpClient : false));
            var clientOptions = new McpClientOptions
            {
                ClientInfo            = new Implementation { Name = ClientName, Version = ClientVersion },
                InitializationTimeout = Timeout.InfiniteTimeSpan
            };

#if DEBUG
            guard.DiscoveryTrace = trace;
            trace?.StartHandshake(clientOptions.DiscoverProbeTimeout, limits);
#endif
            // 握手取消可能触发 SDK 的会话清理。先关闭 HTTP，让清理请求也受发现时限约束。
            using var abort = cancellationToken.UnsafeRegister(static state => ((HttpClient)state!).Dispose(), http);
            var client = await McpSdkClient.CreateAsync(guard, clientOptions, NullLoggerFactory.Instance, cancellationToken)
                                       .ConfigureAwait(false);
#if DEBUG
            trace?.EndHandshake();
#endif
            return new McpServerConnection
            {
                ServerId    = server.Id,
                Endpoint    = server.Endpoint,
                Guard       = guard,
                Client      = client,
                Http        = http,
#if DEBUG
                HttpDiscoveryTrace = trace,
#endif
                Diagnostics = diagnostics,
                Credentials = credentials
            };
        }
        catch (Exception ex)
        {
#if DEBUG
            trace?.EndHandshake(ex);
#endif
            await ReleaseAsync(http, guard, diagnostics, server.Id).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, server.Id, null,
                                                "The server could not be connected (" + McpFailures.Describe(ex) +
                                                "); its tools were not loaded."));
            return null;
        }
    }

    /// <summary>
    ///     <para>接管已批准的进程，握手失败或取消也回收进程树。</para>
    ///     <para>Takes ownership of the approved process and reclaims its tree even if handshake fails or is cancelled.</para>
    /// </summary>
    internal static async Task<McpServerConnection?> ConnectStdioAsync(
        string serverId, PreparedMcpStdioLaunch launch, McpCredentialFilter protectedText, McpClientLimits limits,
        IMcpDiagnosticSink diagnostics, CancellationToken cancellationToken,
        Action<Action> commitResume, Action<int>? onSuspended)
    {
        McpStdioProcessTransport? transport = null;
        SingleDispatchClientTransport? guard = null;
        try
        {
            transport = await McpStdioProcessTransport.StartAsync(launch, serverId, limits.MaxTransportResponseBytes,
                                                                 diagnostics, cancellationToken, commitResume, onSuspended)
                                                     .ConfigureAwait(false);
            guard = new SingleDispatchClientTransport(transport);
            using var abort = cancellationToken.UnsafeRegister(static state => ((McpStdioProcessTransport)state!).Abort(), transport);
            cancellationToken.ThrowIfCancellationRequested();
            var options = new McpClientOptions
            {
                ClientInfo            = new Implementation { Name = ClientName, Version = ClientVersion },
                // 只实现工具调用，不向本地 server 提供宿主侧能力或处理器。
                Capabilities          = new ClientCapabilities(),
                InitializationTimeout = Timeout.InfiniteTimeSpan
            };
            var client = await McpSdkClient.CreateAsync(guard, options, NullLoggerFactory.Instance, cancellationToken)
                                           .ConfigureAwait(false);
            return new McpServerConnection
            {
                ServerId        = serverId,
                Endpoint        = new Uri("stdio://local/" + Uri.EscapeDataString(serverId)),
                Guard           = guard,
                Client          = client,
                StdioTransport  = transport,
                Diagnostics     = diagnostics,
                Credentials     = protectedText
            };
        }
        catch (StdioStartPausedException)
        {
            // 等整树确认退出后，启动层才会报告可重试的暂停。
            throw;
        }
        catch (WindowsJobProcess.StdioStartCleanupException)
        {
            diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, serverId, null,
                                                 "The local MCP server was not loaded. Whole-tree exit could not be confirmed."));
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception ex)
        {
            transport?.Abort();
            await ReleaseAsync(null, guard, diagnostics, serverId).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, serverId, null,
                                                 "The stdio server could not be connected (" + McpFailures.Describe(ex) + "); its tools were not loaded."));
            return null;
        }
    }

    /// <summary>
    ///     <para>
    ///         释放连接：先结束 MCP 会话，再释放传输与 HTTP 客户端。重复调用无操作，任何失败只报告诊断，
    ///         不向调用方抛出。
    ///     </para>
    ///     <para>
    ///         Releases the connection: ends the MCP session first, then the transport and the HTTP client. Repeated calls
    ///         do nothing, and any failure only produces a diagnostic instead of reaching the caller.
    ///     </para>
    /// </summary>
    public ValueTask DisposeAsync() => DisposeAsync(CancellationToken.None);

    /// <summary>
    ///     <para>释放连接。调用方取消时中止 HTTP，允许 SDK 在没有对端应答的情况下完成收尾。</para>
    ///     <para>Releases the connection. Cancellation aborts HTTP so the SDK can finish cleanup without a server response.</para>
    /// </summary>
    internal async ValueTask DisposeAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        using (cancellationToken.UnsafeRegister(static state => ((McpServerConnection)state!).AbortTransport(), this))
        {
            try
            {
                // 会话结束请求可能发往不可达的 server；释放有上限，不拖住 Run 收尾。
                await Client.DisposeAsync().AsTask().WaitAsync(DisposeTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, ServerId, null,
                                                    $"Ending the MCP session did not complete ({ex.GetType().Name})."));
            }
        }

        await ReleaseAsync(Http, Guard, Diagnostics, ServerId).ConfigureAwait(false);
    }

    private void AbortTransport()
    {
        Http?.Dispose();
        StdioTransport?.Abort();
    }

    private static async Task ReleaseAsync(
        HttpClient? http, SingleDispatchClientTransport? guard, IMcpDiagnosticSink diagnostics, string serverId)
    {
        try
        {
            if (guard is not null) await guard.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            diagnostics.Report(new McpDiagnostic(DateTimeOffset.UtcNow, McpDiagnosticKind.Discovery, serverId, null,
                                                $"Releasing the MCP transport failed ({ex.GetType().Name})."));
        }
        finally
        {
            http?.Dispose();
        }
    }

}

/// <summary>
///     <para>一个已解析完凭据、可直接连接的 server 定义；<see cref="BearerToken" /> 只在内存中短暂存在。</para>
///     <para>
///         A server definition with its credential resolved and ready to connect; <see cref="BearerToken" /> exists in
///         memory only briefly.
///     </para>
/// </summary>
internal sealed record McpServerDefinition(string Id, Uri Endpoint, string? BearerToken);

/// <summary>
///     <para>
///         把 SDK 与 HTTP 异常转成可安全披露的简短分类：只含异常类型、HTTP 状态码与 JSON-RPC 错误码。
///         异常报文可能带响应正文、endpoint 或 server 返回的任意文本，一律不进入诊断、结果与日志。
///     </para>
///     <para>
///         Turns SDK and HTTP exceptions into a short, safely disclosable class: only the exception type, HTTP status and
///         JSON-RPC error code. Exception text may carry response bodies, the endpoint or arbitrary server-returned text,
///         and never reaches diagnostics, results or logs.
///     </para>
/// </summary>
internal static class McpFailures
{
    internal static string Describe(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is McpProtocolException protocol) return current.GetType().Name + "(" + protocol.ErrorCode + ")";
            if (current is HttpRequestException { StatusCode: { } status })
                return current.GetType().Name + "(" + (int)status + ")";
        }

        return exception.GetBaseException().GetType().Name;
    }

    /// <summary>
    ///     <para>判断异常链中是否含有指定类型的异常，供结局分类使用。</para>
    ///     <para>
    ///         Whether the exception chain contains an exception of the given type, for outcome classification.
    ///     </para>
    /// </summary>
    internal static bool Contains<TException>(Exception exception) where TException : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is TException) return true;
            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(Contains<TException>)) return true;
        }

        return false;
    }
}
