using System.Net;
using System.Net.Http;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         MCP 响应在解析前超过传输体积上限。消息只含上限字节数，限额异常须越过 SDK 的 SSE I/O 断流恢复边界。
///     </para>
///     <para>
///         An MCP response exceeded the transport size limit before parsing. The message carries only the byte limit,
///         and the exception must propagate through the SDK's SSE recovery boundary for I/O interruptions.
///     </para>
/// </summary>
internal sealed class McpResponseTooLargeException(long maximumBytes)
    : InvalidOperationException($"The MCP response exceeded the transport limit of {maximumBytes} bytes.");

/// <summary>
///     <para>出站请求违反宿主的传输策略（目标不是配置的 endpoint）；消息不含 URL 查询串或请求内容。</para>
///     <para>
///         An outbound request violated the host transport policy (its target is not the configured endpoint); the
///         message carries no URL query or request content.
///     </para>
/// </summary>
internal sealed class McpTransportPolicyException(string message) : HttpRequestException(message);

/// <summary>
///     <para>
///         MCP 出站 HTTP 的宿主策略层，位于 SDK 之下、套接字之上。它把请求目标锁定为配置的 endpoint，
///         移除 SDK 可能镜像进请求头的参数值，并在 SDK 解析之前限制响应正文体积。
///     </para>
///     <para>
///         The host policy layer for outbound MCP HTTP, below the SDK and above the sockets. It pins the request target
///         to the configured endpoint, strips argument values the SDK may mirror into request headers, and bounds the
///         response body before the SDK parses it.
///     </para>
/// </summary>
internal sealed class McpHttpPolicyHandler(Uri endpoint, long maximumResponseBytes) : DelegatingHandler
{
    private const string ParamHeaderPrefix = "Mcp-Param-";

#if DEBUG
    internal McpHttpDiscoveryTrace? DiscoveryTrace { get; set; }
#endif

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        EnsureConfiguredTarget(request);
        RemoveMirroredParameterHeaders(request);

        var response =
#if DEBUG
            DiscoveryTrace?.CurrentStep is { } step
                ? await step.SendHttpAsync(base.SendAsync, request, cancellationToken).ConfigureAwait(false) :
#endif
                await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is not { } content) return response;

        if (content.Headers.ContentLength is { } declared && declared > maximumResponseBytes)
        {
            // 声明长度已超限：不读取正文，直接中止这次响应。
            response.Dispose();
            throw new McpResponseTooLargeException(maximumResponseBytes);
        }

        response.Content = new SizeLimitedContent(content, maximumResponseBytes);
        return response;
    }

    /// <summary>
    ///     <para>请求的 scheme、主机、端口与路径必须与配置的 endpoint 完全一致，且不得携带查询串或片段。</para>
    ///     <para>
    ///         The request scheme, host, port and path must equal the configured endpoint exactly, with no query string
    ///         or fragment.
    ///     </para>
    /// </summary>
    private void EnsureConfiguredTarget(HttpRequestMessage request)
    {
        if (request.RequestUri is not { } target                                                                     ||
            !string.Equals(target.Scheme, endpoint.Scheme, StringComparison.OrdinalIgnoreCase)                     ||
            !string.Equals(target.Host, endpoint.Host, StringComparison.OrdinalIgnoreCase)                         ||
            target.Port != endpoint.Port                                                                             ||
            !string.Equals(target.AbsolutePath, endpoint.AbsolutePath, StringComparison.Ordinal)                   ||
            target.Query.Length > 0                                                                                  ||
            target.Fragment.Length > 0)
            throw new McpTransportPolicyException("The MCP request target does not match the configured server endpoint.");
    }

    private static void RemoveMirroredParameterHeaders(HttpRequestMessage request)
    {
        // SDK 会把带 x-mcp-header 的参数值镜像进 Mcp-Param-* 请求头。这类工具不予注册，
        // 这里再兜底移除，防止目录刷新后 schema 变化而把参数值带进请求头。
        List<string>? mirrored = null;
        foreach (var header in request.Headers)
            if (header.Key.StartsWith(ParamHeaderPrefix, StringComparison.OrdinalIgnoreCase))
                (mirrored ??= []).Add(header.Key);

        if (mirrored is null) return;

        foreach (var name in mirrored) request.Headers.Remove(name);
    }

    /// <summary>
    ///     <para>包住原始响应正文：无论 SDK 以流还是缓冲方式读取，超过上限的字节都不会到达解析器。</para>
    ///     <para>
    ///         Wraps the original response body: whether the SDK reads it as a stream or buffers it, bytes past the
    ///         limit never reach the parser.
    ///     </para>
    /// </summary>
    private sealed class SizeLimitedContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly long       _maximumBytes;

        internal SizeLimitedContent(HttpContent inner, long maximumBytes)
        {
            _inner        = inner;
            _maximumBytes = maximumBytes;
            foreach (var header in inner.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (inner.Headers.ContentLength is { } length && length <= maximumBytes) Headers.ContentLength = length;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            CreateContentReadStreamAsync(CancellationToken.None);

        protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            Stream stream = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return new SizeLimitedStream(stream, _maximumBytes);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Stream source = await _inner.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var limited = new SizeLimitedStream(source, _maximumBytes);
            await limited.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    ///     <para>只读的限长流：累计读取量超过上限时在下一次读取抛出 <see cref="McpResponseTooLargeException" />。</para>
    ///     <para>
    ///         A read-only length-limiting stream: once the bytes read exceed the limit, the next read throws
    ///         <see cref="McpResponseTooLargeException" />.
    ///     </para>
    /// </summary>
    private sealed class SizeLimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long   _maximumBytes;
        private          long   _readBytes;

        internal SizeLimitedStream(Stream inner, long maximumBytes)
        {
            _inner        = inner;
            _maximumBytes = maximumBytes;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(Span<byte> buffer) => Count(_inner.Read(buffer));

        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false));

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Count(await _inner.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() { }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }

        private int Count(int read)
        {
            if (read <= 0) return read;

            _readBytes += read;
            if (_readBytes > _maximumBytes) throw new McpResponseTooLargeException(_maximumBytes);
            return read;
        }
    }
}
