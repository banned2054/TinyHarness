using System.Text;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

/// <summary>
///     <para>直接输入确定的管道字节，不依赖测试宿主的区域设置或控制台代码页。</para>
///     <para>Feeds deterministic pipe bytes independently of the test host's locale and console code page.</para>
/// </summary>
public class ProcessOutputDecoderTests
{
    private static readonly Encoding Gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;

    /// <summary>
    ///     <para>GBK 常用词的开头可能恰好是合法 UTF-8，不能在首个双字节标量后立即锁定。</para>
    ///     <para>Common GBK words may start with valid UTF-8. Do not commit after the first two-byte scalar.</para>
    /// </summary>
    [TestCase("目标文件")]
    [TestCase("模块加载")]
    [TestCase("目录不存在")]
    [TestCase("漏报")]
    [TestCase("模式不匹配")]
    [TestCase("原始文字")]
    [TestCase("目录: 中文")]
    [TestCase("模式: 失败")]
    [TestCase("漏 - 错误")]
    [TestCase("目录为空")]
    public Task AmbiguousGbkPrefixNeedsMoreEvidence(string text) => AssertAllSplitsAsync(Gbk.GetBytes(text), text);

    /// <summary>
    ///     <para>路径或换行可能隔开能按两种编码解读的开头和真正能区分编码的字节。</para>
    ///     <para>A path or newline can separate an ambiguous prefix from the bytes that distinguish the encodings.</para>
    /// </summary>
    [TestCase(@"目录: C:\Temp\中文")]
    [TestCase("目录\n中文")]
    [TestCase(@"目录: C:\目录\目录\中文")]
    [TestCase("目录 1\n目录 2\n目录 3\n中文")]
    public async Task AmbiguousGbkPrefixBeforeAsciiGap(string text)
    {
        using var assertions = Assert.EnterMultipleScope();
        await AssertAllSplitsAsync(Gbk.GetBytes(text), text);
    }

    /// <summary>
    ///     <para>相同的歧义前缀在 UTF-8 流中仍应保留，流末没有更多证据时也优先使用 UTF-8。</para>
    ///     <para>The same ambiguous prefix in UTF-8 must survive, including when EOF brings no further evidence.</para>
    /// </summary>
    [TestCase("Ŀ¼\n")]
    [TestCase("Ŀ¼\r\n中文")]
    [TestCase(@"Ŀ¼: C:\Temp\中文")]
    [TestCase("Ŀ¼ 1\nĿ¼ 2\nĿ¼ 3\n中文")]
    public Task AmbiguousPrefixPreservesValidUtf8(string text) => AssertAllSplitsAsync(Encoding.UTF8.GetBytes(text), text);

    /// <summary>
    ///     <para>在每个位置切成两段。末尾两字节可组成 GBK 字符，若再收到一个字节则组成完整 UTF-8。</para>
    ///     <para>Splits at every boundary. The last pair completes a GBK character unless another byte completes UTF-8.</para>
    /// </summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    public async Task AmbiguousTailWaitsForEofOrUtf8Continuation(int split)
    {
        byte[] bytes = [0xC4, 0xBF, 0xC2, 0xBC, 0xE4, 0xB8];
        using var assertions = Assert.EnterMultipleScope();
        foreach (var continued in new[] { false, true })
        {
            var capture = new RecordingOutputCapture();
            var decoder = new ProcessOutputDecoder(capture, fallbackEncoding : Gbk);
            await decoder.AppendAsync(bytes.AsMemory(0, split), default);
            await decoder.AppendAsync(bytes.AsMemory(split), default);
            Assert.That(capture.Chunks, Is.Empty);
            if (continued) await decoder.AppendAsync(new byte[] { 0xAD }, default);
            await decoder.FlushAsync(default);
            Assert.That(capture.Content, Is.EqualTo(continued ? "Ŀ¼中" : "目录涓"));
        }
    }

    /// <summary>
    ///     <para>歧义不能无限延迟输出。硬上限恰好拆开 UTF-8 标量时须保留其未完成部分。</para>
    ///     <para>Ambiguity must not stall output indefinitely. Preserve a scalar split by the hard limit.</para>
    /// </summary>
    [Test]
    public async Task AmbiguousPrefixCommitsAtOneBlockWithoutSplittingUtf8()
    {
        var capture = new RecordingOutputCapture();
        var decoder = new ProcessOutputDecoder(capture, fallbackEncoding : Gbk);
        var text = "Ŀ¼\n" + new string('a', 4089);
        await decoder.AppendAsync(Encoding.UTF8.GetBytes(text), default);
        Assert.That(capture.Chunks, Is.Empty);
        await decoder.AppendAsync(new byte[] { 0xF0, 0x9F }, default);
        Assert.That(capture.Content, Is.EqualTo(text));
        await decoder.AppendAsync(new byte[] { 0x98, 0x80 }, default);
        await decoder.FlushAsync(default);
        Assert.That(capture.Content, Is.EqualTo(text + "😀"));
    }

    /// <summary>
    ///     <para>覆盖每个可能的切分点，包括共用前缀的 BOM 和多字节字符内部。</para>
    ///     <para>Exercises every split point, including those inside overlapping BOMs and multibyte characters.</para>
    /// </summary>
    [Test]
    public async Task SplitSignaturesAndCharactersAreIndependentOfBlockSize()
    {
        const string text = "中文测试😀\uFEFF";
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode,
                                Encoding.UTF32, new UTF32Encoding(true, true)];
        foreach (var encoding in encodings)
        {
            byte[] bytes = [.. encoding.Preamble, .. encoding.GetBytes(text)];
            await AssertAllSplitsAsync(bytes, text);
            await AssertAllSplitsAsync(encoding.GetPreamble(), "");
        }

        await AssertAllSplitsAsync(Encoding.UTF8.GetBytes(text), text);
        await AssertAllSplitsAsync("\0\0😀中文"u8.ToArray(), "\0\0😀中文");
        await AssertAllSplitsAsync([0xD6, 0xD0, 0xCE, 0xC4, 0xB2, 0xE2, 0xCA, 0xD4], "中文测试");
        await AssertAllSplitsAsync([0xFF, 0xFE, 0x00], "\uFFFD");
    }

    /// <summary>
    ///     <para>长 ASCII 前缀立即可读；随后两条流仍可分别选中 UTF-8 和 GBK。</para>
    ///     <para>Streams a long ASCII prefix immediately without preempting independent UTF-8 and GBK decisions.</para>
    /// </summary>
    [Test]
    public async Task LongAsciiPrefixDoesNotCommitEitherPipe()
    {
        var stdout = new RecordingOutputCapture();
        var stderr = new RecordingOutputCapture();
        var output = new ProcessOutputDecoder(stdout, fallbackEncoding : Gbk);
        var error  = new ProcessOutputDecoder(stderr, fallbackEncoding : Gbk);
        var prefix = new string('a', 100 * 1024);
        await output.AppendAsync(Encoding.ASCII.GetBytes(prefix), default);
        await error.AppendAsync(Encoding.ASCII.GetBytes(prefix), default);
        Assert.That(stdout.Content, Is.EqualTo(prefix));
        Assert.That(stderr.Content, Is.EqualTo(prefix));

        await output.AppendAsync(new byte[] { 0xE4, 0xB8 }, default);
        await error.AppendAsync(new byte[] { 0xB2 }, default);
        Assert.That(stdout.Content, Is.EqualTo(prefix));
        Assert.That(stderr.Content, Is.EqualTo(prefix));
        await error.AppendAsync(new byte[] { 0xE2, 0xCA }, default);
        await output.AppendAsync(new byte[] { 0xAD, 0x0A }, default);
        Assert.That(stdout.Content, Is.EqualTo(prefix + "中\n"));
        Assert.That(stderr.Content, Is.EqualTo(prefix + "测"));
        await error.AppendAsync(new byte[] { 0xD4 }, default);
        await output.FlushAsync(default);
        await error.FlushAsync(default);
        Assert.That(stderr.Content, Is.EqualTo(prefix + "测试"));
        Assert.That(stdout.Chunks.Max(chunk => chunk.Length), Is.LessThanOrEqualTo(4096));
    }

    /// <summary>
    ///     <para>显式 UTF-8 不受冲突 BOM 或旧代码页影响；已交付文本不因后续坏字节重新解释。</para>
    ///     <para>Explicit UTF-8 overrides conflicting signatures and legacy bytes. Later errors never rewrite sent text.</para>
    /// </summary>
    [Test]
    public async Task ExplicitEncodingAndCommittedUtf8DoNotSwitch()
    {
        byte[] conflict = [0xFF, 0xFE, 0x41, 0x00];
        await AssertAllSplitsAsync(conflict, Encoding.UTF8.GetString(conflict), Encoding.UTF8);
        await AssertAllSplitsAsync([.. Encoding.UTF8.Preamble, .. "中文"u8], "中文", Encoding.UTF8);
        await AssertAllSplitsAsync([.. Encoding.UTF8.Preamble, 0xB2, 0xE2], "\uFFFD\uFFFD");
        await AssertAllSplitsAsync([.. "😀😀😀"u8, 0xB2, 0xE2], "😀😀😀\uFFFD\uFFFD");
        await AssertAllSplitsAsync([.. "中文"u8, 0xE4], "中文\uFFFD");
        await AssertAllSplitsAsync([.. "Ŀ¼"u8, 0xE4], "Ŀ¼\uFFFD");
        await AssertAllSplitsAsync([.. "Ŀ¼"u8, 0xE4, 0xB8], "Ŀ¼\uFFFD", Encoding.UTF8);
        await AssertAllSplitsAsync([0xE4], "\uFFFD", Encoding.UTF8);
    }

    /// <summary>
    ///     <para>探测窗口内的标点与空格不决定编码；窗口末尾的半个字符由增量解码器继续处理。</para>
    ///     <para>Spaces and punctuation do not decide the encoding. A split scalar at the probe limit stays buffered.</para>
    /// </summary>
    [Test]
    public async Task Utf8ScalarAtProbeLimitIsNotMistakenForLegacyBytes()
    {
        const string text = "中文: 12😀";
        await AssertAllSplitsAsync(Encoding.UTF8.GetBytes(text), text);
        var capture = new RecordingOutputCapture();
        var decoder = new ProcessOutputDecoder(capture, fallbackEncoding : Gbk);
        await decoder.AppendAsync("中文: 12"u8.ToArray(), default);
        Assert.That(capture.Chunks, Is.Empty);
        await decoder.AppendAsync(new byte[] { 0xF0, 0x9F }, default);
        Assert.That(capture.Content, Is.EqualTo("中文: 12"));
        await decoder.AppendAsync(new byte[] { 0x98, 0x80 }, default);
        await decoder.FlushAsync(default);
        Assert.That(capture.Content, Is.EqualTo(text));
    }

    /// <summary>
    ///     <para>验证超大块解码、捕获器分段脱敏、代理对裁剪与完整文件使用同一文本。</para>
    ///     <para>Checks large blocks, cross-chunk redaction, surrogate-safe previews and the complete text artifact.</para>
    /// </summary>
    [Test]
    public async Task LargeBlockKeepsRedactionAndTruncationBoundaries()
    {
        using var dir = new TestTempDir();
        var path = Path.Combine(dir.Root, "capture.txt");
        var capture = new ProcessOutputCapture(path, 4, ["秘密"]);
        var decoder = new ProcessOutputDecoder(capture, fallbackEncoding : Gbk);
        var middle = new string('中', 32 * 1024);
        await decoder.AppendAsync("A😀秘"u8.ToArray(), default);
        await decoder.AppendAsync(Encoding.UTF8.GetBytes("密" + middle + "😀EF"), default);
        await decoder.FlushAsync(default);
        await capture.AppendAsync(ReadOnlyMemory<char>.Empty, default);
        var result = capture.Complete();
        Assert.That(result.Content, Does.StartWith("A\n...").And.EndWith("\nEF"));
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("A😀[REDACTED]" + middle + "😀EF"));
    }

    /// <summary>
    ///     <para>改变块大小并插入空块，确保解码器不提前向下游发送空字符块。</para>
    ///     <para>Varies block size and inserts empty blocks to catch premature end markers in the capture.</para>
    /// </summary>
    private static async Task AssertAllSplitsAsync(byte[] bytes, string expected, Encoding? explicitEncoding = null)
    {
        for (var size = 1; size <= bytes.Length; size++)
        {
            var capture = new RecordingOutputCapture();
            var decoder = new ProcessOutputDecoder(capture, explicitEncoding, Gbk);
            for (var i = 0; i < bytes.Length; i += size)
            {
                await decoder.AppendAsync(bytes.AsMemory(i, Math.Min(size, bytes.Length - i)), default);
                await decoder.AppendAsync(ReadOnlyMemory<byte>.Empty, default);
            }

            await decoder.FlushAsync(default);
            Assert.That(capture.Content, Is.EqualTo(expected), $"block size {size}, bytes {Convert.ToHexString(bytes)}");
            Assert.That(capture.Chunks.Any(string.IsNullOrEmpty), Is.False);
        }
    }
}
