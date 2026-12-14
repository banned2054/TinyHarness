using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         一次外部调用的派发跟踪：首个 tools/call 真正交给传输之前即标记为“已尝试发送”。
///         之后无论成败，宿主都不能再确认 server 未收到请求，结局一律不能归为“未执行”。
///     </para>
///     <para>
///         Dispatch tracking for one external call: it is marked "attempted" right before the first tools/call is handed
///         to the transport. From then on, success or failure, the host can no longer claim the server never received
///         the request, and the outcome must never be classed as "not executed".
///     </para>
/// </summary>
internal sealed class McpDispatchAttempt(int? maxRequestBytes = null)
{
    private int _attempted;

    internal int? MaxRequestBytes { get; } = maxRequestBytes;

    /// <summary>
    ///     <para>是否已尝试发送 tools/call。</para>
    ///     <para>Whether a tools/call send has been attempted.</para>
    /// </summary>
    internal bool Attempted => Volatile.Read(ref _attempted) != 0;

    internal void MarkAttempted() => Interlocked.Exchange(ref _attempted, 1);
}

/// <summary>
///     <para>
///         包裹 SDK 客户端传输的一次性派发装饰器。没有装填许可时，任何 tools/call
///         一律被拒绝；装填后只放行第一条 tools/call 并立即消耗许可。SDK 在 server 返回 input_required
///         等情况时会自动重发相同的 tools/call，这些重发因此全部被阻断，宿主绝不自动重发工具调用。
///     </para>
///     <para>
///         A single-dispatch decorator around an SDK client transport. Without an armed permit every
///         tools/call is refused; once armed, exactly the first tools/call is admitted and the permit is spent at once.
///         The SDK automatically re-sends an identical tools/call in cases such as a server's input_required answer, and
///         all of those re-sends are blocked, so the host never re-sends a tool call automatically.
///     </para>
/// </summary>
internal sealed class SingleDispatchClientTransport(IClientTransport inner) : IClientTransport
{
    private readonly Lock          _gate = new();
    private          McpDispatchAttempt? _armed;
    private          int                 _blocked;

    public string Name => inner.Name;

#if DEBUG
    internal McpHttpDiscoveryTrace? DiscoveryTrace { get; set; }
#endif

    /// <summary>
    ///     <para>被拒绝的 tools/call 条数，含自动重发与未装填许可的调用。</para>
    ///     <para>The number of refused tools/call messages, automatic re-sends and unpermitted calls alike.</para>
    /// </summary>
    internal int Blocked => Volatile.Read(ref _blocked);

    /// <summary>
    ///     <para>装填下一次 tools/call 的一次性许可。</para>
    ///     <para>Arms the one-shot permit for the next tools/call.</para>
    /// </summary>
    internal void Arm(McpDispatchAttempt attempt)
    {
        lock (_gate) _armed = attempt;
    }

    /// <summary>
    ///     <para>撤销尚未使用的许可；调用结束或取消后迟到的 tools/call 不得再借用。</para>
    ///     <para>
    ///         Revokes an unused permit so a late tools/call cannot borrow it after the call ended or was cancelled.
    ///     </para>
    /// </summary>
    internal void Disarm(McpDispatchAttempt attempt)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_armed, attempt)) _armed = null;
        }
    }

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
    {
        ITransport session = await inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
        return new GuardedSessionTransport(session, this);
    }

    /// <summary>
    ///     <para>释放内层传输；本装饰器自身不持有需要释放的资源。</para>
    ///     <para>Releases the inner transport; this decorator itself owns nothing that needs releasing.</para>
    /// </summary>
    internal ValueTask DisposeAsync() => (inner as IAsyncDisposable)?.DisposeAsync() ?? ValueTask.CompletedTask;

    private void Admit(JsonRpcMessage message, CancellationToken cancellationToken)
    {
        if (message is not JsonRpcRequest { Method: RequestMethods.ToolsCall }) return;

        McpDispatchAttempt? attempt;
        lock (_gate)
        {
            attempt = _armed;
            _armed  = null;
        }

        if (attempt is null)
        {
            Interlocked.Increment(ref _blocked);
            throw new McpException("TinyHarness refused to send a tools/call without a single-dispatch permit.");
        }

        if (attempt.MaxRequestBytes is { } maximum)
        {
            // 只有 stdio 需要额外计入行结束符。
            var framing = inner is McpStdioProcessTransport ? 1 : 0;
            if (maximum <= framing) throw new McpImageRequestTooLargeException();
            using var counter = new RequestSizeCounter(maximum - framing);
            JsonSerializer.Serialize(counter, message, McpJsonUtilities.ProtocolOptions.GetTypeInfo<JsonRpcMessage>());
            cancellationToken.ThrowIfCancellationRequested();
        }

        attempt.MarkAttempted();
    }

    private sealed class RequestSizeCounter(int maximumBytes) : Stream
    {
        private int _bytes;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _bytes;
        public override long Position { get => _bytes; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > maximumBytes - _bytes)
                throw new McpImageRequestTooLargeException();
            _bytes += buffer.Length;
        }
    }

    private sealed class GuardedSessionTransport(ITransport inner, SingleDispatchClientTransport owner) : ITransport
    {
        public string? SessionId => inner.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;

        public async Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
        {
            owner.Admit(message, cancellationToken);

#if DEBUG
            if (owner.DiscoveryTrace?.StartRpc(message) is { } step)
            {
                await step.SendAsync(inner, message, cancellationToken).ConfigureAwait(false);
                return;
            }
#endif
            await inner.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

internal sealed class McpImageRequestTooLargeException()
    : IOException("The encoded MCP image request exceeds the transport limit.");
