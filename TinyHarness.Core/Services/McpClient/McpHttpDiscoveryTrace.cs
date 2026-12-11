#if DEBUG
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Sockets;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>记录单个 Run 的一个 HTTP MCP server 的发现过程，仅写入固定阶段和白名单元数据。</para>
///     <para>Records discovery of one HTTP MCP server in one run using fixed stages and allowlisted metadata.</para>
/// </summary>
internal sealed class McpHttpDiscoveryTrace
{
    private const int MaximumExceptionCount = 32;

    private readonly string            _identity;
    private readonly CancellationToken _callerToken;
    private readonly CancellationToken _deadlineToken;
    private readonly AsyncLocal<RpcStep?> _current = new();
    private readonly long              _started = Stopwatch.GetTimestamp();
    private long _handshakeStarted;
    private long _catalogStarted;
    private int  _discoveryFinished;
    private int  _discoverObserved;
    private int  _fallbackObserved;
    private int  _stepSequence;
    private int? _catalogCount;

    private McpHttpDiscoveryTrace(string identity, CancellationToken callerToken, CancellationToken deadlineToken)
    {
        _identity      = identity;
        _callerToken   = callerToken;
        _deadlineToken = deadlineToken;
    }

    internal RpcStep? CurrentStep => Volatile.Read(ref _discoveryFinished) == 0 ? _current.Value : null;

    internal static McpHttpDiscoveryTrace? TryCreate(
        SessionMcpToolRequest request, McpServerDefinition definition, CancellationToken callerToken,
        CancellationToken deadlineToken)
    {
        if (!ModelRequestDiagnosticLog.IsEnabled) return null;

        try
        {
            var run = IsSafeIdentifier(request.RunId) && !ContainsCredential(request.RunId) ? request.RunId : "[redacted]";
            var server = McpServerSettingsValidator.IsValidServerId(definition.Id) && !ContainsCredential(definition.Id)
                ? definition.Id : "[redacted]";
            return new McpHttpDiscoveryTrace($"run={run} server={server}", callerToken, deadlineToken);

            bool ContainsCredential(string text) =>
                (!string.IsNullOrEmpty(definition.BearerToken) && text.Contains(definition.BearerToken, StringComparison.Ordinal)) ||
                request.ContainsKnownCredential?.Invoke(text) == true;
        }
        catch (Exception)
        {
            // 诊断初始化失败不能阻止连接。
            return null;
        }
    }

    internal void StartHandshake(TimeSpan probeTimeout, McpClientLimits limits)
    {
        _handshakeStarted = Stopwatch.GetTimestamp();
        Write($"phase=handshake event=start probeTimeoutMs={Milliseconds(probeTimeout)} " +
              $"connectTimeoutMs={Milliseconds(limits.ConnectTimeout)} discoveryTimeoutMs={Milliseconds(limits.DiscoveryTimeout)}");
    }

    internal void EndHandshake(Exception? failure = null)
    {
        var outcome = failure is null ? "completed" : "failed";
        var fallback = Volatile.Read(ref _fallbackObserved) != 0 ? "observed" : "not-observed";
        if (_handshakeStarted == 0)
        {
            Write($"phase=handshake event=setup-failed fallback={fallback}", failure);
            return;
        }

        Write($"phase=handshake event={outcome} elapsedMs={Elapsed(_handshakeStarted)} fallback={fallback}", failure);
    }

    internal void StartCatalog() => _catalogStarted = Stopwatch.GetTimestamp();

    internal void SetCatalogCount(int count) => _catalogCount = count;

    internal void CatalogPageFinished(int page, long started, Exception? failure = null)
    {
        var outcome = failure is null ? "page-received" : "page-failed";
        Write($"phase=catalog event={outcome} page={page} elapsedMs={Elapsed(started)}", failure);
    }

    internal void FinishDiscovery()
    {
        if (Interlocked.Exchange(ref _discoveryFinished, 1) != 0) return;

        if (_catalogStarted != 0)
        {
            var count = _catalogCount?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            Write($"phase=catalog event=end elapsedMs={Elapsed(_catalogStarted)} acceptedTools={count}");
        }

        Write($"phase=discovery event=end elapsedMs={Elapsed(_started)}");
    }

    internal RpcStep? StartRpc(JsonRpcMessage message)
    {
        if (Volatile.Read(ref _discoveryFinished) != 0) return null;

        var method = message switch
        {
            JsonRpcRequest { Method: RequestMethods.ServerDiscover } => RequestMethods.ServerDiscover,
            JsonRpcRequest { Method: RequestMethods.Initialize } => RequestMethods.Initialize,
            JsonRpcRequest { Method: RequestMethods.ToolsList } => RequestMethods.ToolsList,
            JsonRpcNotification { Method: NotificationMethods.InitializedNotification } =>
                NotificationMethods.InitializedNotification,
            _ => null
        };
        if (method is null) return null;

        if (method == RequestMethods.ServerDiscover) Interlocked.Exchange(ref _discoverObserved, 1);
        if (method == RequestMethods.Initialize && Volatile.Read(ref _discoverObserved) != 0)
        {
            Interlocked.Exchange(ref _fallbackObserved, 1);
            Write("phase=handshake event=fallback rpc=initialize");
        }

        return new RpcStep(this, method, Interlocked.Increment(ref _stepSequence));
    }

    private void Write(string detail, Exception? failure = null, CancellationToken stepToken = default)
    {
        try
        {
            var cancellation = _callerToken.IsCancellationRequested ? "caller" :
                _deadlineToken.IsCancellationRequested ? "discovery-deadline" :
                stepToken.IsCancellationRequested ? "step" : "none";
            var chain = failure is null ? string.Empty : " exceptions=" + Describe(failure);
            ModelRequestDiagnosticLog.Event("mcp-discovery", $"{_identity} {detail} cancellation={cancellation}{chain}");
        }
        catch (Exception)
        {
            // 日志失败不改变 SDK 的控制流、异常或取消语义。
        }
    }

    private static string Describe(Exception failure)
    {
        var remaining = MaximumExceptionCount;
        return Format(failure);

        string Format(Exception exception)
        {
            if (remaining == 0) return "[truncated]";
            remaining--;

            var details = exception switch
            {
                HttpRequestException http when http.StatusCode is { } status =>
                    $"(httpRequestError={http.HttpRequestError},status={(int)status})",
                HttpRequestException http => $"(httpRequestError={http.HttpRequestError})",
                HttpIOException http => $"(httpRequestError={http.HttpRequestError})",
                SocketException socket => $"(socketError={socket.SocketErrorCode})",
                _ => string.Empty
            };
            var name = exception.GetType().Name;
            var type = (IsSafeIdentifier(name) ? name : "[redacted]") + details;
            if (exception is not AggregateException aggregate)
                return exception.InnerException is { } inner ? type + ">" + Format(inner) : type;

            var branches = new List<string>();
            foreach (var inner in aggregate.InnerExceptions)
            {
                branches.Add(Format(inner));
                if (remaining == 0) break;
            }
            var truncated = branches.Count < aggregate.InnerExceptions.Count ? ";[truncated]" : string.Empty;
            return type + "[" + string.Join(';', branches) + truncated + "]";
        }
    }

    private static bool IsSafeIdentifier(string text) =>
        text.Length is > 0 and <= 80 &&
        text.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string Elapsed(long started) => Milliseconds(Stopwatch.GetElapsedTime(started));

    private static string Milliseconds(TimeSpan elapsed) => elapsed.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    ///     <para>将 SDK 的一次消息发送与该异步调用内经过 HTTP handler 的尝试关联。</para>
    ///     <para>Correlates one SDK message send with HTTP handler attempts in the same async call.</para>
    /// </summary>
    internal sealed class RpcStep(McpHttpDiscoveryTrace trace, string method, int sequence)
    {
        private readonly string _identity = $"rpc={method} step={sequence}";
        private int _httpSequence;

        internal async Task SendAsync(ITransport transport, JsonRpcMessage message, CancellationToken cancellationToken)
        {
            var previous = trace._current.Value;
            trace._current.Value = this;
            var started = Stopwatch.GetTimestamp();
            trace.Write($"phase=rpc-send {_identity} event=start");
            try
            {
                await transport.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
                trace.Write($"phase=rpc-send {_identity} event=returned elapsedMs={Elapsed(started)}");
            }
            catch (Exception ex)
            {
                trace.Write($"phase=rpc-send {_identity} event=failed elapsedMs={Elapsed(started)}", ex, cancellationToken);
                throw;
            }
            finally
            {
                trace._current.Value = previous;
            }
        }

        internal async Task<HttpResponseMessage> SendHttpAsync(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _httpSequence);
            var method = request.Method == HttpMethod.Post ? "POST" : request.Method == HttpMethod.Get ? "GET" : "OTHER";
            var identity = $"phase=http {_identity} attempt={attempt} method={method}";
            var started = Stopwatch.GetTimestamp();
            trace.Write($"{identity} event=start");
            try
            {
                var response = await send(request, cancellationToken).ConfigureAwait(false);
                trace.Write($"{identity} event=headers elapsedMs={Elapsed(started)} status={(int)response.StatusCode}");
                return response;
            }
            catch (Exception ex)
            {
                trace.Write($"{identity} event=failed elapsedMs={Elapsed(started)}", ex, cancellationToken);
                throw;
            }
        }
    }
}
#endif
