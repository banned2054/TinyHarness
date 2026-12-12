using NUnit.Framework;
using System.Diagnostics;

namespace TinyHarness.Tests;

/// <summary>
///     <para>在测试目录部署并启动跨进程索引探针。</para>
///     <para>Deploys and starts the cross-process index probe in the test directory.</para>
/// </summary>
internal static class IndexProbeProcess
{
    private const string ProbeExeName = "TinyHarness.IndexProbe.exe";

    /// <summary>
    ///     <para>启动探针并等待退出，返回退出码及合并的标准输出和错误输出。</para>
    ///     <para>Starts the probe and waits for exit, returning the exit code and combined standard output and error.</para>
    /// </summary>
    internal static async Task<(int ExitCode, string Output)> RunAsync(string root, params string[] arguments)
    {
        using var process    = Start(root, arguments);
        var       outputTask = process.StandardOutput.ReadToEndAsync();
        var       errorTask  = process.StandardError.ReadToEndAsync();
        using var timeout    = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CurrentContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopIfRunningAsync(process).ConfigureAwait(false);
            await Task.WhenAll(outputTask, errorTask).ConfigureAwait(false);
            throw;
        }

        return (process.ExitCode, await outputTask.ConfigureAwait(false) +
                                  await errorTask.ConfigureAwait(false));
    }

    /// <summary>
    ///     <para>终止仍在运行的探针并等待退出，确保测试目录释放前不再有子进程使用它。</para>
    ///     <para>Stops a live probe and waits for exit before the test directory is disposed.</para>
    /// </summary>
    internal static async Task StopIfRunningAsync(Process process)
    {
        if (process.HasExited) return;
        try
        {
            process.Kill(true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // 探针在检查与终止之间自行退出。
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
    }

    internal static Process Start(string root, IReadOnlyList<string> arguments, bool redirectInput = false)
    {
        var start = new ProcessStartInfo
        {
            FileName               = CopyProbeExecutable(root),
            UseShellExecute        = false,
            RedirectStandardInput  = redirectInput,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            WorkingDirectory       = root
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Probe process failed to start.");
    }

    /// <summary>
    ///     <para>把探针产物整体复制到隔离目录并返回可执行文件路径；缺失时以断言失败报告。</para>
    ///     <para>
    ///         Copies the whole probe output into the isolated directory and returns the executable path; a
    ///         missing build fails the assertion.
    ///     </para>
    /// </summary>
    private static string CopyProbeExecutable(string root)
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "TinyHarness.slnx")))
            current = current.Parent;
        Assert.That(current, Is.Not.Null, "未找到仓库根 TinyHarness.slnx。");
        var probeBin = Path.Combine(current!.FullName, "TinyHarness.IndexProbe", "bin");
        Assert.That(Directory.Exists(probeBin), Is.True, "TinyHarness.IndexProbe 尚未构建（缺少 bin 输出）。");
        var probeDirectory = ResolveProbeOutputDirectory(probeBin);

        var target = Path.Combine(root, "probe");
        Directory.CreateDirectory(target);
        // 整树复制：原生 e_sqlite3 位于 runtimes/ 子树，平铺复制会丢掉原生加载路径。
        foreach (var file in Directory.GetFiles(probeDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(probeDirectory, file);
            if (file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) || relative.Contains("browser-wasm"))
                continue;
            var targetPath = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            File.Copy(file, targetPath, true);
        }

        return Path.Combine(target, ProbeExeName);
    }

    /// <summary>
    ///     <para>优先选取与测试进程相同配置的探针输出目录；未命中时回退为最新修改时间的产物目录。</para>
    ///     <para>
    ///         Prefers the probe output directory matching the test process's own configuration, falling back to
    ///         the most recently modified one when that misses.
    ///     </para>
    /// </summary>
    private static string ResolveProbeOutputDirectory(string probeBin)
    {
        // 测试自身输出形如 ...\bin\{配置}\{目标框架}\；同配置探针产物优先，Debug/Release 并存时不选错。
        var segments = AppContext.BaseDirectory.Split(Path.DirectorySeparatorChar,
                                                      Path.AltDirectorySeparatorChar);
        var binIndex = Array.LastIndexOf(segments, "bin");
        if (binIndex >= 0 && binIndex + 2 < segments.Length)
        {
            var sameConfiguration = Path.Combine(probeBin, segments[binIndex + 1], segments[binIndex + 2],
                                                 ProbeExeName);
            if (File.Exists(sameConfiguration))
                return Path.GetDirectoryName(sameConfiguration)!;
        }

        var newest = Directory.EnumerateFiles(probeBin, ProbeExeName, SearchOption.AllDirectories)
                              .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}"))
                              .OrderByDescending(File.GetLastWriteTimeUtc)
                              .FirstOrDefault();
        Assert.That(newest, Is.Not.Null, "TinyHarness.IndexProbe bin 中没有探针可执行文件。");
        return Path.GetDirectoryName(newest)!;
    }
}
