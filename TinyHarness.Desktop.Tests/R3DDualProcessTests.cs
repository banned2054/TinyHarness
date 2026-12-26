using System.Diagnostics;
using NUnit.Framework;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class R3DDualProcessTests
{
    private static string RepoRoot =>
        Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));

    private static string CurrentConfiguration =>
        new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent?.Name ?? "Debug";

    private static string CurrentTfm =>
        new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Name;

    private static string CliDllPath =>
        Path.Combine(RepoRoot, "TinyHarness.Cli", "bin", CurrentConfiguration, CurrentTfm, "TinyHarness.dll");

    private static string DesktopDllPath =>
        Path.Combine(RepoRoot, "TinyHarness.Desktop", "bin", CurrentConfiguration, CurrentTfm, "TinyHarness.Desktop.dll");

    private sealed record ProbeHandle(
        Process      Process,
        Task<string> StdOut,
        Task<string> StdErr);

    private static ProbeHandle StartProbe(
        string dllPath, string mode, string isolatedRoot, string tag, string sessionId, string tempDir)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--r3d-v3-probe");
        psi.ArgumentList.Add(mode);
        psi.ArgumentList.Add(isolatedRoot);
        psi.ArgumentList.Add(tag);
        psi.ArgumentList.Add(sessionId);
        psi.Environment["TEMP"]                        = tempDir;
        psi.Environment["TMP"]                         = tempDir;
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start probe: {dllPath}");
        return new ProbeHandle(proc, proc.StandardOutput.ReadToEndAsync(), proc.StandardError.ReadToEndAsync());
    }

    private static async Task WaitForFileAsync(string path, ProbeHandle handle, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!File.Exists(path))
        {
            if (handle.Process.HasExited)
            {
                var stderr = await handle.StdErr;
                throw new InvalidOperationException(
                    $"Probe exited early with code {handle.Process.ExitCode} before creating '{path}'. stderr={stderr}");
            }
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for '{path}'.");
            await Task.Delay(25);
        }
    }

    private static async Task CleanupProcessAsync(ProbeHandle? handle)
    {
        if (handle is null) return;
        try
        {
            if (!handle.Process.HasExited)
            {
                handle.Process.Kill(entireProcessTree : true);
                await handle.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            handle.Process.Dispose();
        }
    }

    private static string CreateIsolatedRoot(string prefix)
    {
        var tmpRoot = Path.GetFullPath(Path.Combine(RepoRoot, ".tmp"));
        var dir     = Path.GetFullPath(Path.Combine(tmpRoot, $"{prefix}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteIsolatedRoot(string dir)
    {
        var tmpRoot = Path.GetFullPath(Path.Combine(RepoRoot, ".tmp"));
        var full    = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        var parent  = Path.GetDirectoryName(full);
        var leaf    = Path.GetFileName(full);
        var dash    = leaf.LastIndexOf('-');
        if (!string.Equals(parent, tmpRoot, StringComparison.OrdinalIgnoreCase) ||
            !leaf.StartsWith("r3d-", StringComparison.OrdinalIgnoreCase) ||
            dash < 4 ||
            !Guid.TryParseExact(leaf[(dash + 1)..], "N", out _))
            throw new InvalidOperationException($"Refusing to delete non-run-scoped path: '{full}'.");
        if (Directory.Exists(full))
        {
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Refusing to delete reparse point: '{full}'.");
            Directory.Delete(full, recursive : true);
        }
    }

    [SetUp]
    public void RequireDebugProbe()
    {
#if !DEBUG
        Assert.Ignore("R3-D --r3d-v3-probe entrypoints are enabled only in Debug builds.");
#endif
    }

    [Test]
    public async Task Probe_PreexistingAfterAckMarker_RejectsWithoutTouchingFiles()
    {
        var root           = CreateIsolatedRoot("r3d-preexist-after-ack");
        var tempDir        = Path.Combine(root, "temp");
        var effectsDir     = Path.Combine(root, "effects");
        var afterAckMarker = Path.Combine(effectsDir, "after-ack-marker.txt");
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(effectsDir);
        await File.WriteAllTextAsync(afterAckMarker, "AFTER_ACK_SENTINEL");

        ProbeHandle? proc = null;
        try
        {
            proc = StartProbe(DesktopDllPath, "inspect-confirm-and-continue", root, "after-ack", Guid.NewGuid().ToString("N"), tempDir);
            await proc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(proc.Process.ExitCode, Is.EqualTo(2));
            Assert.That(await File.ReadAllTextAsync(afterAckMarker), Is.EqualTo("AFTER_ACK_SENTINEL"));
            Assert.That(Directory.Exists(Path.Combine(root, "isolated-store")), Is.False);
        }
        finally
        {
            await CleanupProcessAsync(proc);
            DeleteIsolatedRoot(root);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Probe_PreexistingReadyFile_RejectsWithoutTouchingFiles(bool useDesktop)
    {
        var root      = CreateIsolatedRoot("r3d-preexist-ready");
        var tempDir   = Path.Combine(root, "temp");
        var readyFile = Path.Combine(root, "sentinel.ready");
        Directory.CreateDirectory(tempDir);
        await File.WriteAllTextAsync(readyFile, "SENTINEL");

        ProbeHandle? proc = null;
        try
        {
            var dll = useDesktop ? DesktopDllPath : CliDllPath;
            proc = StartProbe(dll, "hold-and-write", root, "sentinel", "new", tempDir);
            await proc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(proc.Process.ExitCode, Is.EqualTo(2));
            Assert.That(await File.ReadAllTextAsync(readyFile), Is.EqualTo("SENTINEL"));
            Assert.That(Directory.Exists(Path.Combine(root, "isolated-store")), Is.False);
            Assert.That(Directory.Exists(Path.Combine(root, "workspace")), Is.False);
        }
        finally
        {
            await CleanupProcessAsync(proc);
            DeleteIsolatedRoot(root);
        }
    }

    [Test]
    public async Task Probe_InvalidGuidRoot_RejectsWithoutCreatingFiles()
    {
        var badRoot = Path.Combine(RepoRoot, ".tmp", "r3d-not-a-guid");
        var tempDir = Path.Combine(badRoot, "temp");
        Directory.CreateDirectory(tempDir);
        ProbeHandle? proc = null;
        try
        {
            proc = StartProbe(CliDllPath, "hold-and-write", badRoot, "bad-guid", "new", tempDir);
            await proc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(proc.Process.ExitCode, Is.EqualTo(2));
            Assert.That(Directory.Exists(Path.Combine(badRoot, "isolated-store")), Is.False);
        }
        finally
        {
            await CleanupProcessAsync(proc);
            if (Directory.Exists(badRoot))
                Directory.Delete(badRoot, recursive : true);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Probe_WrongRootWithValidMode_RejectsWithoutCreatingFiles(bool useDesktop)
    {
        var root      = CreateIsolatedRoot("r3d-wrong-root");
        var wrongRoot = CreateIsolatedRoot("r3d-other-root");
        var tempDir   = Path.Combine(root, "temp");
        Directory.CreateDirectory(tempDir);
        ProbeHandle? proc = null;
        try
        {
            var dll = useDesktop ? DesktopDllPath : CliDllPath;
            proc = StartProbe(dll, "hold-and-write", wrongRoot, "bad-root", "new", tempDir);
            await proc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(proc.Process.ExitCode, Is.EqualTo(2));
            Assert.That(Directory.Exists(Path.Combine(wrongRoot, "isolated-store")), Is.False);
            Assert.That(Directory.Exists(Path.Combine(wrongRoot, "workspace")), Is.False);
        }
        finally
        {
            await CleanupProcessAsync(proc);
            DeleteIsolatedRoot(wrongRoot);
            DeleteIsolatedRoot(root);
        }
    }

    [Test]
    public async Task Probe_InvalidArguments_RejectWithoutCreatingFiles()
    {
        var root    = CreateIsolatedRoot("r3d-invalid-args");
        var tempDir = Path.Combine(root, "temp");
        Directory.CreateDirectory(tempDir);
        ProbeHandle? proc = null;
        try
        {
            var badTarget = Path.Combine(root, "must-not-exist");
            proc = StartProbe(CliDllPath, "bogus-mode", badTarget, "bad", "new", tempDir);
            await proc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(proc.Process.ExitCode, Is.EqualTo(2));
            Assert.That(Directory.Exists(badTarget), Is.False);
            Assert.That(File.Exists(Path.Combine(badTarget, "isolated-store", "session-store.db")), Is.False);
        }
        finally
        {
            await CleanupProcessAsync(proc);
            DeleteIsolatedRoot(root);
        }
    }

    [Test]
    public async Task CliAndDesktop_DualProcess_SameSessionMutex_And_TrueActiveTurnConcurrency()
    {
        Assert.That(File.Exists(CliDllPath), Is.True, $"Missing CLI dll: {CliDllPath}");
        Assert.That(File.Exists(DesktopDllPath), Is.True, $"Missing Desktop dll: {DesktopDllPath}");

        var root    = CreateIsolatedRoot("r3d-dual-mutex");
        var tempDir = Path.Combine(root, "temp");
        Directory.CreateDirectory(tempDir);

        ProbeHandle? cliProc     = null;
        ProbeHandle? dskLockProc = null;
        ProbeHandle? dskConcProc = null;
        try
        {
            // 1. CLI 进入活动回合并在屏障内等待。
            cliProc = StartProbe(CliDllPath, "hold-and-write", root, "cli", "new", tempDir);
            await WaitForFileAsync(Path.Combine(root, "cli.ready"), cliProc, TimeSpan.FromSeconds(15));
            var sessionA = (await File.ReadAllTextAsync(Path.Combine(root, "cli.session"))).Trim();

            // 2. 同 Session：Desktop 必须被跨进程执行锁拒绝。
            dskLockProc = StartProbe(DesktopDllPath, "try-open-expect-locked", root, "dsk-lock", sessionA, tempDir);
            await dskLockProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var lockErr = await dskLockProc.StdErr;
            Assert.That(dskLockProc.Process.ExitCode, Is.EqualTo(0), $"Lock probe stderr: {lockErr}");
            Assert.That((await File.ReadAllTextAsync(Path.Combine(root, "dsk-lock.ready"))).Trim(), Is.EqualTo("LOCK_REJECTED"));

            // 3. 跨 Session：CLI 仍处于活动回合期间，Desktop 同时进入另一会话的活动回合（真并发）。
            dskConcProc = StartProbe(DesktopDllPath, "hold-and-write", root, "dsk-conc", "new", tempDir);
            await WaitForFileAsync(Path.Combine(root, "dsk-conc.ready"), dskConcProc, TimeSpan.FromSeconds(15));
            var sessionB = (await File.ReadAllTextAsync(Path.Combine(root, "dsk-conc.session"))).Trim();
            Assert.That(sessionB, Is.Not.EqualTo(sessionA));

            // 4. 同时放行两进程，等待两边都完成持久化。
            await File.WriteAllTextAsync(Path.Combine(root, "cli.release"), "go");
            await File.WriteAllTextAsync(Path.Combine(root, "dsk-conc.release"), "go");
            await Task.WhenAll(
                cliProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)),
                dskConcProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.That(cliProc.Process.ExitCode, Is.EqualTo(0), await cliProc.StdErr);
            Assert.That(dskConcProc.Process.ExitCode, Is.EqualTo(0), await dskConcProc.StdErr);

            var db   = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "isolated-store"), CancellationToken.None);
            var list = await SessionContentIsolatedRuntime.ListSessionsAsync(db, 10, CancellationToken.None);
            Assert.That(list.Select(e => e.SessionId), Is.EquivalentTo(new[] { sessionA, sessionB }));
            Assert.That(list.All(e => e.CompleteProtocolBoundary >= 2), Is.True);
        }
        finally
        {
            await CleanupProcessAsync(cliProc);
            await CleanupProcessAsync(dskLockProc);
            await CleanupProcessAsync(dskConcProc);
            DeleteIsolatedRoot(root);
        }
    }

    [Test]
    public async Task Cli_CrashHold_ReleasesOsLock_Then_Desktop_ResumesAndWrites()
    {
        var root    = CreateIsolatedRoot("r3d-dual-crash");
        var tempDir = Path.Combine(root, "temp");
        Directory.CreateDirectory(tempDir);

        ProbeHandle? cliProc = null;
        ProbeHandle? dskProc = null;
        try
        {
            cliProc = StartProbe(CliDllPath, "crash-hold", root, "cli-crash", "new", tempDir);
            await WaitForFileAsync(Path.Combine(root, "cli-crash.ready"), cliProc, TimeSpan.FromSeconds(15));
            var sessionId = (await File.ReadAllTextAsync(Path.Combine(root, "cli-crash.session"))).Trim();

            await File.WriteAllTextAsync(Path.Combine(root, "cli-crash.release"), "crash");
            await cliProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(cliProc.Process.ExitCode, Is.EqualTo(99));

            dskProc = StartProbe(DesktopDllPath, "resume-and-write", root, "dsk-res", sessionId, tempDir);
            await dskProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(dskProc.Process.ExitCode, Is.EqualTo(0), await dskProc.StdErr);
            Assert.That((await File.ReadAllTextAsync(Path.Combine(root, "dsk-res.ready"))).Trim(), Is.EqualTo(sessionId));
        }
        finally
        {
            await CleanupProcessAsync(cliProc);
            await CleanupProcessAsync(dskProc);
            DeleteIsolatedRoot(root);
        }
    }

    [Test]
    public async Task Cli_CrashAfterSideEffectTool_DesktopBlocksUntilConfirmed_ThenContinuesAndReopensWithoutReplay()
    {
        var root               = CreateIsolatedRoot("r3d-dual-unsettled");
        var tempDir            = Path.Combine(root, "temp");
        var markerFile         = Path.Combine(root, "effects", "side-effect-marker.txt");
        var afterAckMarkerFile = Path.Combine(root, "effects", "after-ack-marker.txt");
        Directory.CreateDirectory(tempDir);

        ProbeHandle? cliProc     = null;
        ProbeHandle? dskInspect  = null;
        ProbeHandle? dskReopen   = null;
        try
        {
            // 1. CLI 在事务 A 提交后、工具执行写 marker 后、事务 B 结算前异常退出（exit 99）。
            cliProc = StartProbe(CliDllPath, "crash-after-tool-side-effect", root, "cli-tool", "new", tempDir);
            await cliProc.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(cliProc.Process.ExitCode, Is.EqualTo(99), await cliProc.StdErr);
            Assert.That(File.Exists(Path.Combine(root, "cli-tool.approved")), Is.True, "ProbeApproveOnce must have been invoked before Tx A.");
            Assert.That((await File.ReadAllTextAsync(Path.Combine(root, "cli-tool.approved"))).Trim(), Is.EqualTo("approved:1"));
            var sessionId = (await File.ReadAllTextAsync(Path.Combine(root, "cli-tool.session"))).Trim();
            Assert.That(File.Exists(markerFile), Is.True);
            Assert.That((await File.ReadAllLinesAsync(markerFile)).Length, Is.EqualTo(1));

            // Desktop 打开前直接查库核对 CLI 已提交 ExplicitlyAllowed 且 Tx A 处于未结算状态。
            var preDb = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(Path.Combine(root, "isolated-store"), CancellationToken.None);
            await using (var preConn = await preDb.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            using (var preCmd = preConn.CreateCommand())
            {
                preCmd.CommandText = """
                    SELECT authorization_status, side_effects, lifecycle, outcome, has_durable_intent
                    FROM tool_call
                    WHERE session_id = $sid AND call_id = 'call_crash_1';
                    """;
                preCmd.Parameters.AddWithValue("$sid", sessionId);
                using var preReader = await preCmd.ExecuteReaderAsync(CancellationToken.None);
                Assert.That(await preReader.ReadAsync(CancellationToken.None), Is.True, "Missing call_crash_1 row after CLI crash.");
                Assert.That(preReader.GetString(0), Is.EqualTo("ExplicitlyAllowed"));
                Assert.That(preReader.GetInt64(1), Is.EqualTo(1));
                Assert.That(preReader.GetString(2), Is.EqualTo("IntentCommitted"));
                Assert.That(preReader.GetString(3), Is.EqualTo("UnknownResult"));
                Assert.That(preReader.GetInt64(4), Is.EqualTo(1));
                Assert.That(await preReader.ReadAsync(CancellationToken.None), Is.False, "Expected unique call_crash_1 row.");
            }

            // 2. Desktop 重开：验证 InspectionPending=true 阻断副作用，经用户确认后可续写，且原工具未重复派发。
            dskInspect = StartProbe(DesktopDllPath, "inspect-confirm-and-continue", root, "dsk-insp", sessionId, tempDir);
            await dskInspect.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(dskInspect.Process.ExitCode, Is.EqualTo(0), await dskInspect.StdErr);
            Assert.That((await File.ReadAllTextAsync(Path.Combine(root, "dsk-insp.ready"))).Trim(), Is.EqualTo("INSPECTED_AND_CONTINUED"));
            Assert.That((await File.ReadAllLinesAsync(markerFile)).Length, Is.EqualTo(1));
            Assert.That((await File.ReadAllLinesAsync(afterAckMarkerFile)).Length, Is.EqualTo(1));

            // 3. 再次重开：确认已持久化（InspectionPending=false），且两份 marker 均未变化。
            dskReopen = StartProbe(DesktopDllPath, "resume-and-write", root, "dsk-reopen", sessionId, tempDir);
            await dskReopen.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.That(dskReopen.Process.ExitCode, Is.EqualTo(0), await dskReopen.StdErr);
            Assert.That((await File.ReadAllLinesAsync(markerFile)).Length, Is.EqualTo(1));
            Assert.That((await File.ReadAllLinesAsync(afterAckMarkerFile)).Length, Is.EqualTo(1));
        }
        finally
        {
            await CleanupProcessAsync(cliProc);
            await CleanupProcessAsync(dskInspect);
            await CleanupProcessAsync(dskReopen);
            DeleteIsolatedRoot(root);
        }
    }
}
