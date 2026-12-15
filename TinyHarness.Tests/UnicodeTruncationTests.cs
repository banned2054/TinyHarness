using System.Text;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class UnicodeTruncationTests
{
    [TestCase("A😀BC😀DEF", 4, "A", "EF")]
    [TestCase("A😀BC𠮷D", 4, "A", "D")]
    [TestCase("ab中文𠀀xy", 5, "ab", "xy")]
    [TestCase("中文测试", 3, "中", "测试")]
    [TestCase("abcdef", 4, "ab", "ef")]
    [TestCase("a😀", 1, "", "")]
    [TestCase("中😀", 3, "中😀", "")]
    public async Task CapturePreservesBoundariesAcrossChunkSizes(string text, int limit, string head, string tail)
    {
        using var directory = new TestTempDir();
        var path = Path.Combine(directory.Root, "output.txt");
        for (var size = 1; size <= text.Length; size++)
        {
            var capture = new ProcessOutputCapture(path, limit, []);
            try
            {
                for (var i = 0; i < text.Length; i += size)
                    await capture.AppendAsync(text.AsMemory(i, Math.Min(size, text.Length - i)), CancellationToken.None);
                await capture.AppendAsync(ReadOnlyMemory<char>.Empty, CancellationToken.None);
                var result = capture.Complete();
                Assert.That(result.OriginalCharacterCount, Is.EqualTo(text.Length));
                Assert.That(result.Truncated, Is.EqualTo(text.Length > limit));
                var omitted = text.Length - head.Length - tail.Length;
                var expected = omitted == 0 ? text : $"{head}\n... [truncated {omitted} chars; full output: {path}] ...\n{tail}";
                Assert.That(result.Content, Is.EqualTo(expected), $"chunk size: {size}");
                if (result.Truncated)
                    Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(Encoding.UTF8.GetBytes(text)));
                else
                    Assert.That(File.Exists(path), Is.False);
            }
            finally
            {
                capture.Discard();
            }
        }
    }

    [Test]
    public async Task ModelViewOmitsSplitPairsWithoutChangingHistory()
    {
        var head = new string('a', 47);
        var tail = new string('b', 45);
        var text = head + "😀中𠮷" + tail;
        var tool = new FakeTool("t") { ResultContent = text };
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("t", "{}", "call_1"));
        client.Enqueue(FakeChatClient.Text("done"));
        var options = new AgentOptions
        {
            Model = "test-model",
            MaxAgentSteps = 10,
            DefaultToolTimeoutSeconds = 30,
            Context = new ContextOptions { ContextWindowTokens = 1000, ReservedOutputTokens = 100, ToolResultViewCharacters = 96 }
        };
        var loop = new AgentLoop(client, new ToolRegistry([tool]), options);
        var result = await loop.RunAsync("sys", "go", CancellationToken.None);
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        var view = client.RequestLog[1].Messages.Single(m => m.Role == ChatRole.Tool);
        Assert.That(view.Content, Is.EqualTo(head + "\n... [model view truncated to 94 of 99 chars; " +
                                             "the full result stays in the local history] ...\n" + tail + "#1"));
        Assert.That(loop.History.Single(m => m.Role == ChatRole.Tool).Content, Is.EqualTo(text + "#1"));
    }
}
