#if DEBUG
using System.Buffers;
using System.ClientModel.Primitives;
using System.Text;
using System.Text.Json;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>在 SDK 读取最终 HTTP 响应流时旁路观察 SSE 帧。</para>
///     <para>Observes SSE frames as the SDK reads the final HTTP response stream.</para>
/// </summary>
internal sealed class ResponsesSseDiagnosticPolicy : PipelinePolicy
{
    internal static readonly ResponsesSseDiagnosticPolicy Instance = new();

    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ProcessNext(message, pipeline, currentIndex);
        ObserveFinalResponse(message);
    }

    public override async ValueTask ProcessAsync(
        PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        ObserveFinalResponse(message);
    }

    private static void ObserveFinalResponse(PipelineMessage message)
    {
        if (ResponsesStreamTrace.Current is not { } trace || message.BufferResponse ||
            message.Response is not { Status: >= 200 and < 300 } response) return;

        var stream = trace.StartRawStream();
        try
        {
            if (response.ContentStream is { } content)
            {
                response.ContentStream = new ObservedStream(content, new SseCapture(trace, stream));
                trace.RawStatus(stream, "capture-start");
            }
            else trace.RawStatus(stream, "capture-incomplete-no-stream");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            trace.RawStatus(stream, "capture-incomplete-attach");
        }
    }

    private sealed class ObservedStream(Stream inner, SseCapture capture) : Stream
    {
        private int _disposed;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override bool CanTimeout => inner.CanTimeout;
        public override int ReadTimeout { get => inner.ReadTimeout; set => inner.ReadTimeout = value; }
        public override int WriteTimeout { get => inner.WriteTimeout; set => inner.WriteTimeout = value; }
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count;
            try
            {
                count = inner.Read(buffer);
            }
            catch
            {
                capture.Finish("capture-incomplete-read");
                throw;
            }
            if (!buffer.IsEmpty) capture.Read(buffer[..count]);
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int count;
            try
            {
                count = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                capture.Finish("capture-incomplete-read");
                throw;
            }
            if (!buffer.IsEmpty) capture.Read(buffer.Span[..count]);
            return count;
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                capture.Finish();
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync()
        {
            GC.SuppressFinalize(this);
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            capture.Finish();
            return inner.DisposeAsync();
        }
    }

    private sealed class SseCapture(ResponsesStreamTrace trace, int stream)
    {
        private const int MaximumFrameBytes = 256 * 1_024;
        private const int MaximumStreamBytes = 16 * 1_024 * 1_024;

        private readonly object _gate = new();
        private readonly ArrayBufferWriter<byte> _line = new();
        private readonly ArrayBufferWriter<byte> _data = new();
        private string _header = "missing";
        private int _totalBytes;
        private int _reads;
        private int _frameBytes;
        private int _frame;
        private bool _firstLine = true;
        private bool _skipLf;
        private bool _lineHasBytes;
        private bool _hasData;
        private bool _discardFrame;
        private bool _lostFrame;
        private bool _terminalSeen;
        private bool _finished;

        internal void Read(ReadOnlySpan<byte> bytes)
        {
            // 取消和释放可与刚完成的读取并行，只有诊断缓冲区需要同步。
            lock (_gate) ReadLocked(bytes);
        }

        private void ReadLocked(ReadOnlySpan<byte> bytes)
        {
            if (_finished) return;
            if (bytes.IsEmpty)
            {
                FinishLocked(null);
                return;
            }
            if (bytes.Length > MaximumStreamBytes - _totalBytes)
            {
                FinishLocked("capture-incomplete-byte-limit");
                return;
            }
            _totalBytes += bytes.Length;
            if (trace.IsChat && (++_reads == 1 || (_reads & (_reads - 1)) == 0))
                trace.RawStatus(stream, $"read-progress reads={_reads} bytes={_totalBytes} frames={_frame}");

            try
            {
                foreach (var value in bytes)
                {
                    if (_skipLf)
                    {
                        _skipLf = false;
                        if (value == '\n') continue;
                    }
                    if (value is (byte)'\r' or (byte)'\n')
                    {
                        _skipLf = value == '\r';
                        EndLine();
                        continue;
                    }

                    _lineHasBytes = true;
                    if (_discardFrame) continue;
                    if (++_frameBytes > MaximumFrameBytes)
                    {
                        _discardFrame = true;
                        _lostFrame = true;
                        trace.RawStatus(stream, "capture-incomplete-frame-limit");
                        _line.Clear();
                        _data.Clear();
                        continue;
                    }
                    _line.GetSpan(1)[0] = value;
                    _line.Advance(1);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                FinishLocked("capture-incomplete-observer");
            }
        }

        private void EndLine()
        {
            if (!_lineHasBytes)
            {
                if (!_discardFrame) EndFrame();
                else _frame++;
                _data.Clear();
                _header = "missing";
                _hasData = false;
                _discardFrame = false;
                _frameBytes = 0;
            }
            else if (!_discardFrame)
            {
                var line = _line.WrittenSpan;
                if (_firstLine && line.StartsWith("\uFEFF"u8)) line = line[3..];
                var separator = line.IndexOf((byte)':');
                var field = separator < 0 ? line : line[..separator];
                var value = separator < 0 ? [] : line[(separator + 1)..];
                if (!value.IsEmpty && value[0] == ' ') value = value[1..];
                if (field.SequenceEqual("event"u8))
                    _header = value.Length <= 64 ? ResponsesStreamTrace.EventType(Encoding.UTF8.GetString(value)) : "unknown";
                if (field.SequenceEqual("data"u8))
                {
                    if (_hasData) _data.Write("\n"u8);
                    _data.Write(value);
                    _hasData = true;
                }
            }
            _firstLine = false;
            _line.Clear();
            _lineHasBytes = false;
        }

        private void EndFrame()
        {
            if (!_hasData)
            {
                if (_header == "missing") return;
                trace.RawFrameMarker(stream, ++_frame, _header, "frame-without-data");
                _lostFrame = true;
                return;
            }
            _frame++;
            if (_data.WrittenSpan.SequenceEqual("[DONE]"u8))
            {
                _terminalSeen |= trace.IsChat;
                trace.RawFrameMarker(stream, _frame, _header, "stream-done");
                return;
            }
            try
            {
                using var document = JsonDocument.Parse(_data.WrittenMemory);
                _terminalSeen |= trace.ObserveRaw(stream, _frame, _header, document.RootElement);
            }
            catch (JsonException)
            {
                _lostFrame = true;
                trace.RawFrameMarker(stream, _frame, _header, "frame-invalid-json");
            }
        }

        internal void Finish(string? reason = null)
        {
            lock (_gate) FinishLocked(reason);
        }

        private void FinishLocked(string? reason)
        {
            if (_finished) return;
            _finished = true;
            reason ??= _lineHasBytes || _hasData || _discardFrame || _header != "missing"
                ? "capture-incomplete-partial-frame"
                : _lostFrame ? "capture-incomplete-skipped-frame"
                : _terminalSeen ? "capture-through-terminal" : "capture-incomplete-no-terminal";
            _line.Clear();
            _data.Clear();
            trace.RawStatus(stream, reason);
        }
    }
}
#endif
