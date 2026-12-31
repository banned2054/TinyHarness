using System.Runtime.ExceptionServices;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

/// <summary>
///     <para>为测试创建独立的临时工作区，释放时递归清理。</para>
///     <para>Creates a unique temporary test workspace and removes it recursively on disposal.</para>
/// </summary>
internal sealed class TestTempDir : IDisposable
{
    public TestTempDir(string? parentDirectory = null)
    {
        Root = Path.Combine(parentDirectory ?? Path.GetTempPath(), "tinyharness-m3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public Workspace Workspace => new(Root);

    /// <summary>
    ///     <para>运行测试并严格清理目录。两者均失败时，聚合异常按测试、清理的顺序保留原错误。</para>
    ///     <para>Runs the test with strict cleanup. If both fail, aggregates the test error before the cleanup error.</para>
    /// </summary>
    internal static async Task RunStrictAsync(Func<TestTempDir, Task> action)
    {
        var dir = new TestTempDir();
        Exception? primary = null;
        try
        {
            await action(dir);
        }
        catch (Exception ex)
        {
            primary = ex;
        }

        try
        {
            dir.Cleanup(strict: true);
        }
        catch (Exception cleanupEx) when (primary is not null)
        {
            throw new AggregateException("Test body failed and strict temp directory cleanup also failed.", primary, cleanupEx);
        }

        if (primary is not null) ExceptionDispatchInfo.Capture(primary).Throw();
    }

    public void Dispose() => Cleanup(strict: false);

    private void Cleanup(bool strict)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(Root, true);
                return;
            }
            catch (IOException ex) when (strict && (ex.HResult & 0xffff) == 32 && attempt < 4)
            {
                // 给刚关闭的文件句柄留出短暂的释放时间。
                Thread.Sleep(25);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!strict) return;
                throw new IOException($"Failed to remove temporary directory '{Root}': {ex.Message}", ex);
            }
        }
    }

    public string WriteFile(string relativePath, string content)
    {
        var full = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    public string WriteBytes(string relativePath, byte[] content)
    {
        var full = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        return full;
    }

    public string CreateDirectory(string relativePath)
    {
        var full = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(full);
        return full;
    }
}
