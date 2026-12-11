using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>每次只把一条通过字节和 JSON 校验的 stdio 消息交给 SDK，底层管道由进程持有。</para>
///     <para>Passes one byte- and JSON-validated stdio message at a time to the SDK; the process owns the pipe.</para>
/// </summary>
internal class BoundedMcpStdioOutput(Stream source, int maxFrameBytes) : Stream
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private static readonly JsonTypeInfo<JsonRpcMessage> MessageType = McpJsonUtilities.ProtocolOptions.GetTypeInfo<JsonRpcMessage>();

    private readonly byte[] _input = new byte[4096];
    private byte[] _frame = [];
    private int _inputLength;
    private int _inputOffset;
    private int _frameLength;
    private int _frameOffset;
    private bool _frameReadFailed;

    public override bool CanRead => true;
    public override bool CanWrite => false;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        if (_frameReadFailed) throw new InvalidDataException("Local MCP stdout closed after a failed frame read.");
        if (_frameOffset == _frameLength)
        {
            try
            {
                if (!await ReadFrameAsync(cancellationToken).ConfigureAwait(false)) return 0;
            }
            catch
            {
                // 输入可能已消费一部分；后续读取不得返回未校验或未取得额度的字节。
                _frameReadFailed = true;
                throw;
            }
        }

        var length = Math.Min(buffer.Length, _frameLength - _frameOffset);
        _frame.AsMemory(_frameOffset, length).CopyTo(buffer);
        _frameOffset += length;
        return length;
    }

    private async ValueTask<bool> ReadFrameAsync(CancellationToken cancellationToken)
    {
        _frameLength = 0;
        _frameOffset = 0;
        while (true)
        {
            if (_inputOffset == _inputLength)
            {
                _inputLength = await source.ReadAsync(_input.AsMemory(), cancellationToken).ConfigureAwait(false);
                _inputOffset = 0;
                if (_inputLength == 0)
                {
                    if (_frameLength != 0) throw new InvalidDataException("Local MCP stdout ended mid-frame.");
                    return false;
                }
            }

            var newline = Array.IndexOf(_input, (byte)'\n', _inputOffset, _inputLength - _inputOffset);
            var end = newline < 0 ? _inputLength : newline;
            AppendInput(end - _inputOffset);
            _inputOffset = end;
            if (newline < 0) continue;

            ValidateFrame(_frame.AsMemory(0, _frameLength));
            await OnFrameReadyAsync(cancellationToken).ConfigureAwait(false);
            _frame[_frameLength++] = (byte)'\n';
            _inputOffset++;
            return true;
        }
    }

    protected virtual ValueTask OnFrameReadyAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

    private void AppendInput(int length)
    {
        if (length > maxFrameBytes - _frameLength)
            throw new InvalidDataException($"Local MCP stdout frame exceeded {maxFrameBytes} bytes.");

        // 另留一个换行字节；最多只缓存一条协议帧和固定大小的读块。
        var required = _frameLength + length + 1;
        if (_frame.Length < required)
        {
            var capacity = (int)Math.Min(Math.Max(required, Math.Max(256, (long)_frame.Length * 2)), (long)maxFrameBytes + 1);
            Array.Resize(ref _frame, capacity);
        }

        _input.AsSpan(_inputOffset, length).CopyTo(_frame.AsSpan(_frameLength));
        _frameLength += length;
    }

    private static void ValidateFrame(ReadOnlyMemory<byte> frame)
    {
        // SDK 的 ReadLineAsync 也会在裸 CR 处分行；只接受 LF 或一个 CR 加 LF 的行尾。
        if (!frame.IsEmpty && frame.Span[^1] == (byte)'\r') frame = frame[..^1];
        if (frame.Span.Contains((byte)'\r')) throw new InvalidDataException("Local MCP stdout frame contains a bare CR.");

        using var json = ParseJson(frame);
        if (json.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Local MCP stdout frame must be a JSON object.");

        try
        {
            // SDK 转换器会接受互相冲突的字段；先校验信封，再用相同的契约检查 SDK 能否读入。
            if (!HasValidEnvelope(json.RootElement) || JsonSerializer.Deserialize(frame.Span, MessageType) is null)
                throw new InvalidDataException("Local MCP stdout frame is not a valid JSON-RPC message.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Local MCP stdout frame is not a valid JSON-RPC message.");
        }
    }

    private static JsonDocument ParseJson(ReadOnlyMemory<byte> frame)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(frame.Span);
            if (frame.Span.Contains((byte)'\\')) ValidateEscapedStrings(frame.Span);
            return JsonDocument.Parse(frame, JsonOptions);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Local MCP stdout frame is not valid UTF-8.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Local MCP stdout frame is not valid JSON.");
        }
    }

    private static bool HasValidEnvelope(JsonElement message)
    {
        var hasResult = message.TryGetProperty("result", out _);
        var hasError = message.TryGetProperty("error", out var error);
        var hasParams = message.TryGetProperty("params", out var parameters);
        if (message.TryGetProperty("method", out var method))
            return method.ValueKind == JsonValueKind.String && !hasResult && !hasError &&
                   (!hasParams || parameters.ValueKind is JsonValueKind.Object or JsonValueKind.Array);

        if (hasParams || hasResult == hasError || !message.TryGetProperty("id", out _)) return false;
        return !hasError ||
               (error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out _) &&
                error.TryGetProperty("message", out var description) && description.ValueKind == JsonValueKind.String);
    }

    private static void ValidateEscapedStrings(ReadOnlySpan<byte> frame)
    {
        var reader = new Utf8JsonReader(frame);
        while (reader.Read())
            if (reader.ValueIsEscaped && reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                _ = reader.GetString();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
