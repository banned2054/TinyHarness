using System.Buffers;
using System.Text;

namespace TinyHarness.Core.Services.Runtime;

/// <summary>
///     <para>将一条进程管道的原始字节增量解码给字符捕获器。每条流独立、按序调用。</para>
///     <para>Incrementally decodes one process pipe into a character capture. Feed each stream separately, in order.</para>
/// </summary>
/// <remarks>
///     <para>显式编码优先于 BOM。无标记时立即交付前导 ASCII，严格探测首段非 ASCII 文本。
///     合法但有歧义时选择 UTF-8，选定后不回退或重写已交付文本。</para>
///     <para>An explicit encoding overrides BOM detection. Otherwise stream leading ASCII immediately and strictly
///     probe the first non-ASCII run. Ambiguous valid sequences favor UTF-8. Never reinterpret committed text.</para>
/// </remarks>
internal sealed class ProcessOutputDecoder(IProcessOutputCapture capture, Encoding? explicitEncoding = null,
                                          Encoding? fallbackEncoding = null)
{
    // UTF-32LE 与 UTF-16LE 的前两个字节相同，先匹配长签名。
    private static readonly Encoding[] BomEncodings =
        [Encoding.UTF32, new UTF32Encoding(true, true), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF8];

    private const int ProbeBytes = 12;
    private const int BlockSize  = 4096;
    private readonly char[] _chars = new char[BlockSize];
    private byte[]    _prefix = new byte[ProbeBytes];
    private int       _pending;
    private int       _validated;
    private bool      _hasWideScalar;
    private bool      _atStart = true;
    private Encoding? _fallback = fallbackEncoding;
    private Decoder?  _decoder;

    private Encoding Fallback => _fallback ??= PlatformFallback();
    private bool MayBeDoubleByte => !_hasWideScalar && !Fallback.IsSingleByte && Fallback.CodePage != Encoding.UTF8.CodePage;

    /// <summary>
    ///     <para>消费一个字节块；空块和未完成的字符都不表示流结束。</para>
    ///     <para>Consumes a byte block. Neither an empty block nor an incomplete character signals end of stream.</para>
    /// </summary>
    internal async ValueTask AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        while (_decoder is null && !bytes.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pending == 0 && (!_atStart || bytes.Span[0] != 0) && explicitEncoding is null)
            {
                var block = bytes[..Math.Min(_chars.Length, bytes.Length)];
                var count = block.Span.IndexOfAnyInRange((byte)0x80, byte.MaxValue);
                if (count != 0)
                {
                    _atStart = false;
                    var length = count < 0 ? block.Length : count;
                    Encoding.ASCII.GetChars(bytes.Span[..length], _chars);
                    await capture.AppendAsync(_chars.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                    bytes = bytes[length..];
                    continue;
                }
            }

            _prefix[_pending++] = bytes.Span[0];
            bytes = bytes[1..];
            await ResolvePrefixAsync(false, cancellationToken).ConfigureAwait(false);
        }

        if (!bytes.IsEmpty) await DecodeAsync(bytes, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>排空未决前缀和解码尾部；调用方在此之后发送捕获器的结束标记。</para>
    ///     <para>Drains the pending prefix and decoder tail before the caller signals the end of the capture.</para>
    /// </summary>
    internal async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        if (_pending > 0) await ResolvePrefixAsync(true, cancellationToken).ConfigureAwait(false);
        if (_decoder is not null)
            await DecodeAsync(ReadOnlyMemory<byte>.Empty, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>只在管道开头处理 BOM，判定后将保留的正文交给同一个有状态解码器。</para>
    ///     <para>Checks for a BOM only at the pipe start, then feeds buffered content to the selected stateful decoder.</para>
    /// </summary>
    private async ValueTask ResolvePrefixAsync(bool final, CancellationToken cancellationToken)
    {
        var prefix = _prefix.AsMemory(0, _pending);
        if (_atStart)
        {
            foreach (var encoding in BomEncodings)
            {
                if (explicitEncoding is not null && explicitEncoding.CodePage != encoding.CodePage) continue;
                if (!final && encoding.Preamble.StartsWith(prefix.Span) && prefix.Length < encoding.Preamble.Length)
                    return;
                if (!prefix.Span.StartsWith(encoding.Preamble)) continue;
                _decoder = (explicitEncoding ?? encoding).GetDecoder();
                prefix = prefix[encoding.Preamble.Length..];
                break;
            }

            _atStart = false;
            _decoder ??= explicitEncoding?.GetDecoder();
        }

        // 可能以 00 开头却不构成 UTF-32BE 签名。释放这些 ASCII 字节，继续等首个非 ASCII 标量。
        if (_decoder is null && Ascii.IsValid(prefix.Span[0]))
        {
            var count = prefix.Span.IndexOfAnyInRange((byte)0x80, byte.MaxValue);
            if (count < 0) count = prefix.Length;
            Encoding.ASCII.GetChars(prefix.Span[..count], _chars);
            await capture.AppendAsync(_chars.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            _pending -= count;
            if (_pending == 0) return;
            prefix.Span[count..].CopyTo(_prefix);
            prefix = _prefix.AsMemory(0, _pending);
        }

        if (_decoder is null)
        {
            _decoder = Probe(prefix.Span, final)?.GetDecoder();
            if (_decoder is null) return;
        }

        _pending = 0;
        if (!prefix.IsEmpty) await DecodeAsync(prefix, false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>通常在行末或 12 字节时决定。若非 ASCII 标量均为双字节，且本地编码也支持双字节，
    ///     ASCII 间隔不提供区分依据，最多延迟一个输出块。仅在流末残片仍有歧义时严格校验回退编码。</para>
    ///     <para>Normally decides at a line break or 12 bytes. If all non-ASCII scalars still align with legacy
    ///     double-byte characters, ASCII gaps add no evidence. Hold at most one block and check the fallback
    ///     strictly only for an ambiguous incomplete sequence at EOF.</para>
    /// </summary>
    private Encoding? Probe(ReadOnlySpan<byte> bytes, bool final)
    {
        var decide = bytes.Length >= ProbeBytes;
        while (_validated < bytes.Length)
        {
            var status = Rune.DecodeFromUtf8(bytes[_validated..], out var rune, out var consumed);
            if (status == OperationStatus.NeedMoreData)
            {
                if (final && (_validated == 0 || (MayBeDoubleByte && CanDecodeFallback(bytes)))) return Fallback;
                break;
            }

            if (status != OperationStatus.Done) return Fallback;
            _validated += consumed;
            if (consumed > 2) _hasWideScalar = true;
            if (rune.Value is '\r' or '\n') decide = true;
        }

        if (final || bytes.Length == BlockSize) return Encoding.UTF8;
        if (!decide) return null;
        if (!MayBeDoubleByte) return Encoding.UTF8;

        // 例如 CP936 的“目录”与 UTF-8 的“Ŀ¼”字节完全相同，路径、空格和换行都无法消歧。
        if (bytes.Length == _prefix.Length) Array.Resize(ref _prefix, BlockSize);
        return null;
    }

    /// <summary>
    ///     <para>确认整段待定字节可由本地编码无替换地解码，不改变共享编码或流式解码器。</para>
    ///     <para>Checks the entire pending prefix without replacements or changes to the shared encoding or stream decoder.</para>
    /// </summary>
    private bool CanDecodeFallback(ReadOnlySpan<byte> bytes)
    {
        var strict = (Encoding)Fallback.Clone();
        strict.DecoderFallback = DecoderFallback.ExceptionFallback;
        try
        {
            _ = strict.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>
    ///     <para>Windows 优先沿用传统控制台代码页，无控制台或 UTF-8 控制台时查询系统 ANSI 页。
    ///     直接向 provider 请求支持跨块的解码器，不更改进程全局注册。</para>
    ///     <para>Uses the legacy Windows console page, or the system ANSI page for a detached or UTF-8 console.
    ///     Queries the provider directly for stateful decoding without global registration.</para>
    /// </summary>
    private static Encoding PlatformFallback()
    {
        if (!OperatingSystem.IsWindows()) return Encoding.UTF8;
        var codePage = Console.OutputEncoding.CodePage;
        var provider = CodePagesEncodingProvider.Instance;
        return provider.GetEncoding(codePage == Encoding.UTF8.CodePage ? 0 : codePage) ?? Encoding.UTF8;
    }

    /// <summary>
    ///     <para>按固定字符缓冲区分段转换，等待捕获器消费后再复用；不发送空字符块。</para>
    ///     <para>Converts into bounded chunks, awaiting consumption before reuse and suppressing empty writes.</para>
    /// </summary>
    private async ValueTask DecodeAsync(ReadOnlyMemory<byte> bytes, bool flush, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _decoder!.Convert(bytes.Span, _chars, flush, out var consumed, out var produced, out var completed);
            if (produced > 0)
                await capture.AppendAsync(_chars.AsMemory(0, produced), cancellationToken).ConfigureAwait(false);
            if (completed) return;
            bytes = bytes[consumed..];
        }
    }
}
