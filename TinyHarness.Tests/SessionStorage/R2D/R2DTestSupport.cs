using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Tests.SessionStorage.R2D;

/// <summary>
///     <para>带严格归属校验与确定性子进程收尾的 R2-D 隔离工作区；清理失败显式抛出而不静默吞掉。</para>
///     <para>Isolated R2-D workspace with verified ownership, child-process teardown, and non-silent cleanup failure reporting.</para>
/// </summary>
internal sealed class R2DIsolatedRoot : IDisposable
{
    private readonly string _parentBase;
    private readonly List<Process> _children = new();
    private bool _disposed;

    public R2DIsolatedRoot(string? parentDirectory = null)
    {
        _parentBase = Path.GetFullPath(parentDirectory ?? Path.GetTempPath());
        Directory.CreateDirectory(_parentBase);
        Root = Path.Combine(_parentBase, "tinyharness-r2d-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string NewSubdir(string name)
    {
        var path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public void RegisterChild(Process process)
    {
        lock (_children) _children.Add(process);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        List<Process> snapshot;
        lock (_children) snapshot = _children.ToList();
        foreach (var p in snapshot)
        {
            try
            {
                IndexProbeProcess.StopIfRunningAsync(p).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Child teardown warning: {ex.GetType().Name}: {ex.Message}");
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root));
        var expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_parentBase));
        if (!string.Equals(Path.GetDirectoryName(full), expectedParent, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(full).StartsWith("tinyharness-r2d-", StringComparison.Ordinal))
            throw new InvalidOperationException($"Refusing to delete unverified directory '{full}'.");

        Exception? lastError = null;
        for (var attempt = 0; attempt < 15; attempt++)
        {
            try
            {
                if (Directory.Exists(full)) Directory.Delete(full, recursive : true);
                if (!Directory.Exists(full)) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
            }

            Thread.Sleep(200);
        }

        throw new IOException($"Failed to clean R2-D workspace '{full}' after retries.", lastError);
    }
}

internal sealed record ProbeRunResult(
    int ExitCode,
    int Pid,
    long ProcessStartUtcTicks,
    string Stdout,
    string Stderr)
{
    public Dictionary<string, string> ParseLastKeyValueLine()
    {
        var line = Stdout.Split('\n')
                         .Select(l => l.Trim())
                         .LastOrDefault(l => l.Contains('=')) ?? string.Empty;
        return R2DStats.ParseKeyValues(line);
    }

    public JsonElement ParseLastJsonLine()
    {
        var line = Stdout.Split('\n')
                         .Select(l => l.Trim())
                         .LastOrDefault(l => l.StartsWith('{')) ?? "{}";
        using var doc = JsonDocument.Parse(line);
        return doc.RootElement.Clone();
    }
}

internal static class R2DProbeRunner
{
    public static string FindRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "TinyHarness.slnx")))
            current = current.Parent;
        return current?.FullName ?? throw new InvalidOperationException("Repository root TinyHarness.slnx not found.");
    }

    public static string ResolveJitProbeExe()
    {
        var repoRoot = FindRepoRoot();
        var binDir = Path.Combine(repoRoot, "TinyHarness.IndexProbe", "bin");
        var segments = AppContext.BaseDirectory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var binIndex = Array.LastIndexOf(segments, "bin");
        if (binIndex >= 0 && binIndex + 2 < segments.Length)
        {
            var sameConfig = Path.Combine(binDir, segments[binIndex + 1], segments[binIndex + 2], "TinyHarness.IndexProbe.exe");
            if (File.Exists(sameConfig)) return sameConfig;
        }

        var newest = Directory.EnumerateFiles(binDir, "TinyHarness.IndexProbe.exe", SearchOption.AllDirectories)
                              .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}publish{Path.DirectorySeparatorChar}"))
                              .OrderByDescending(File.GetLastWriteTimeUtc)
                              .FirstOrDefault();
        return newest ?? throw new InvalidOperationException("TinyHarness.IndexProbe.exe not found; build IndexProbe first.");
    }

    public static Process Start(
        R2DIsolatedRoot workspace, IReadOnlyList<string> args, out string executablePath, string? probeExeOverride = null)
    {
        executablePath = probeExeOverride ?? ResolveJitProbeExe();
        Assert.That(File.Exists(executablePath), Is.True, $"Probe executable missing: {executablePath}");

        var childTemp = Path.Combine(workspace.Root, "child-tmp");
        Directory.CreateDirectory(childTemp);
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workspace.Root
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["TEMP"] = childTemp;
        psi.Environment["TMP"] = childTemp;
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start probe process.");
        workspace.RegisterChild(process);
        return process;
    }

    public static async Task<ProbeRunResult> WaitAndCollectAsync(Process process, TimeSpan timeout)
    {
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
            timeoutCts.Token, TestContext.CurrentContext.CancellationToken);
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await IndexProbeProcess.StopIfRunningAsync(process).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            throw new TimeoutException($"Probe pid {process.Id} exceeded timeout {timeout.TotalSeconds:F0}s.");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var pid = process.Id;
        long startTicks = 0;
        try { startTicks = process.StartTime.ToUniversalTime().Ticks; }
        catch (InvalidOperationException) { }

        return new ProbeRunResult(process.ExitCode, pid, startTicks, stdout, stderr);
    }

    public static async Task<ProbeRunResult> RunAsync(
        R2DIsolatedRoot workspace, IReadOnlyList<string> args, TimeSpan? timeout = null, string? probeExeOverride = null)
    {
        var process = Start(workspace, args, out _, probeExeOverride);
        var result = await WaitAndCollectAsync(process, timeout ?? TimeSpan.FromSeconds(180)).ConfigureAwait(false);
        return result;
    }

    public static async Task<ProbeRunResult> RunSuccessAsync(
        R2DIsolatedRoot workspace, IReadOnlyList<string> args, TimeSpan? timeout = null, string? probeExeOverride = null)
    {
        var result = await RunAsync(workspace, args, timeout, probeExeOverride).ConfigureAwait(false);
        Assert.That(result.ExitCode, Is.EqualTo(0),
                    $"Probe args [{string.Join(' ', args)}] failed ({result.ExitCode}):\nSTDOUT:\n{result.Stdout}\nSTDERR:\n{result.Stderr}");
        return result;
    }

    /// <summary>
    ///     <para>冷开测量专用：在 <c>Process.Start</c> 前一刻捕获父进程 QPC 时间戳替换占位参数。</para>
    /// </summary>
    public static async Task<ProbeRunResult> RunColdProbeAsync(
        R2DIsolatedRoot workspace, string storeDirectory, string sessionId, string operation, string modeName = "content-read-cold",
        string? probeExeOverride = null)
    {
        var childTemp = Path.Combine(workspace.Root, "child-tmp");
        Directory.CreateDirectory(childTemp);
        var psi = new ProcessStartInfo
        {
            FileName = probeExeOverride ?? ResolveJitProbeExe(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workspace.Root
        };
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["TEMP"] = childTemp;
        psi.Environment["TMP"] = childTemp;
        foreach (var a in new[] { modeName, storeDirectory, sessionId, operation, "__TS__" }) psi.ArgumentList.Add(a);

        var parentTimestamp = Stopwatch.GetTimestamp();
        for (var i = 0; i < psi.ArgumentList.Count; i++)
            if (psi.ArgumentList[i] == "__TS__")
                psi.ArgumentList[i] = parentTimestamp.ToString(CultureInfo.InvariantCulture);

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cold probe.");
        workspace.RegisterChild(process);
        var result = await WaitAndCollectAsync(process, TimeSpan.FromSeconds(180)).ConfigureAwait(false);
        Assert.That(result.ExitCode, Is.EqualTo(0), $"Cold probe failed: {result.Stderr}\n{result.Stdout}");
        return result;
    }
}

internal readonly record struct SampleStats(int N, double Median, double Min, double Max, double P95, double Mean)
{
    public static SampleStats From(IEnumerable<double> values)
    {
        var arr = values.OrderBy(v => v).ToArray();
        if (arr.Length == 0) return new SampleStats(0, 0, 0, 0, 0, 0);
        var median = arr.Length % 2 == 1
            ? arr[arr.Length / 2]
            : (arr[arr.Length / 2 - 1] + arr[arr.Length / 2]) / 2.0;
        var p95 = arr[Math.Min(arr.Length - 1, (int)Math.Ceiling(0.95 * arr.Length) - 1)];
        return new SampleStats(arr.Length, median, arr[0], arr[^1], p95, arr.Average());
    }

    public string FormatMs(string decimals = "0.00") =>
        string.Create(CultureInfo.InvariantCulture,
                      $"median={Median.ToString(decimals, CultureInfo.InvariantCulture)}, range={Min.ToString(decimals, CultureInfo.InvariantCulture)}..{Max.ToString(decimals, CultureInfo.InvariantCulture)}, p95={P95.ToString(decimals, CultureInfo.InvariantCulture)} (n={N})");
}

internal readonly record struct StoreSpaceUsage(
    long MainDbBytes,
    long WalBytes,
    long ShmBytes,
    long AttachmentBytes,
    long ListIndexDbBytes,
    long ListIndexWalBytes)
{
    public long BusinessTotalBytes => MainDbBytes + WalBytes + ShmBytes + AttachmentBytes;

    public static StoreSpaceUsage Measure(string storeDirectory)
    {
        var mainPath = SessionStoreDatabase.PathFor(storeDirectory);
        long FileLen(string p) => File.Exists(p) ? new FileInfo(p).Length : 0L;

        var main = FileLen(mainPath);
        var wal = FileLen(mainPath + "-wal");
        var shm = FileLen(mainPath + "-shm");
        long attachments = 0;
        var imagesDir = Path.Combine(storeDirectory, "content-v2", "images");
        if (Directory.Exists(imagesDir))
            foreach (var f in Directory.EnumerateFiles(imagesDir, "*", SearchOption.AllDirectories))
                attachments += new FileInfo(f).Length;

        var indexPath = Path.Combine(storeDirectory, "session-index.db");
        return new StoreSpaceUsage(main, wal, shm, attachments, FileLen(indexPath), FileLen(indexPath + "-wal"));
    }
}

internal static class R2DDbAssertions
{
    public static async Task AssertHealthyFullAsync(string storeDirectory)
    {
        var db = new SessionContentDatabase(storeDirectory);
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA synchronous;";
            Assert.That(Convert.ToInt64(pragma.ExecuteScalar(), CultureInfo.InvariantCulture), Is.EqualTo(2),
                        "Business database must keep synchronous=FULL.");
        }

        using (var ic = conn.CreateCommand())
        {
            ic.CommandText = "PRAGMA integrity_check;";
            Assert.That(Convert.ToString(ic.ExecuteScalar()), Is.EqualTo("ok"));
        }

        using (var fk = conn.CreateCommand())
        {
            fk.CommandText = "PRAGMA foreign_key_check;";
            using var reader = fk.ExecuteReader();
            Assert.That(reader.Read(), Is.False, "foreign_key_check must return zero rows.");
        }
    }
}

internal static class R2DStats
{
    public static Dictionary<string, string> ParseKeyValues(string line)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var token in line.Split('\t', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = token.IndexOf('=');
            if (idx > 0) map[token[..idx]] = token[(idx + 1)..];
        }
        return map;
    }

    public static double GetDouble(this Dictionary<string, string> map, string key) =>
        double.Parse(map[key], NumberStyles.Float, CultureInfo.InvariantCulture);

    public static long GetInt64(this Dictionary<string, string> map, string key) =>
        long.Parse(map[key], NumberStyles.Integer, CultureInfo.InvariantCulture);
}
