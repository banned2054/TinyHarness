using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>用真实 runner 检查请求拒绝，另行授权后验证完整沙箱执行。</para>
///     <para>Checks real runner rejection and separately gated sandbox execution.</para>
/// </summary>
[NonParallelizable]
public class WindowsSandboxUtf8ProcessTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task RunnerRejectsRequestBeforeSandboxPreparation(bool legacy)
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("Windows only.");
        var key = legacy ? "TINYHARNESS_LEGACY_RUNNER" : "TINYHARNESS_UTF8_RUNNER";
        if (Environment.GetEnvironmentVariable(key) is null) Assert.Ignore($"Requires {key} and {key}_SHA256.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        await using var image = await OpenVerifiedRunnerAsync(key, token);
        using var directory = new TestTempDir();
        var plan = Prepare(directory, null, "exit 37");
        var name = $"codex-runner-{Guid.NewGuid():N}";
        const PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        await using var input = new NamedPipeServerStream(name + "-in", PipeDirection.Out, 1,
                                                         PipeTransmissionMode.Byte, options);
        await using var output = new NamedPipeServerStream(name + "-out", PipeDirection.In, 1,
                                                          PipeTransmissionMode.Byte, options);
        var start = new ProcessStartInfo(image.Name)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { $@"--pipe-in=\\.\pipe\{name}-in", $@"--pipe-out=\\.\pipe\{name}-out" }
        };
        using var runner = Process.Start(start)!;
        try
        {
            var connected = Task.WhenAll(input.WaitForConnectionAsync(token), output.WaitForConnectionAsync(token));
            var exited = runner.WaitForExitAsync(token);
            if (await Task.WhenAny(connected, exited) == exited)
            {
                await exited;
                await timeout.CancelAsync();
                Assert.Fail($"Runner exited before connecting both pipes (exit {runner.ExitCode}).");
            }

            await connected;
            Assert.That(runner.MainModule!.FileName, Is.EqualTo(image.Name).IgnoreCase);
            // 只验证解析阶段，空 capability 列表阻止意外进入授权和目标创建。
            var request = new RunnerSpawnRequest
            {
                Command = [plan.Executable, .. plan.Arguments],
                WorkingDirectory = plan.WorkingDirectory,
                Environment = [],
                PermissionProfile = new() { FileSystem = new() { Entries = [] }, Network = "restricted" },
                WorkspaceRoots = [],
                SandboxDirectory = directory.Root,
                RealSandboxHome = directory.Root,
                CapabilitySids = [],
                Tty = !legacy
            };
            // 新版故意发送生产选择器排除的 TTY 组合，验证 runner 自身的拒绝行为。
            Assert.That(WindowsSandboxBackend.ShouldUseUtf8Console(plan, request), Is.EqualTo(legacy));
            await RunnerFrameCodec.WriteFrameAsync(input, "spawn_request_utf8", request, token);
            var frame = await RunnerFrameCodec.ReadFrameAsync(output, token);
            Assert.That(frame?.Type, Is.EqualTo("error"));
            var error = RunnerFrameCodec.ParsePayload<RunnerErrorPayload>(frame!);
            TestContext.Out.WriteLine($"{error.Stage} {error.Message}");
            Assert.That(error.Stage, Is.EqualTo("read_spawn_request"));
            Assert.That(error.Message, Does.Contain(legacy ? "spawn_request_utf8" : "requires tty=false"));
            if (legacy) Assert.That(error.Message, Does.Contain("unknown variant"));
            await exited;
            Assert.That(runner.ExitCode, Is.Not.Zero);
        }
        finally
        {
            if (!runner.HasExited) runner.Kill(entireProcessTree : true);
            await runner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public Task RealSandboxPreservesConcurrentPowerShellStreamsAndExitCodes() =>
        RunProbeAsync(CreateProbe(), CheckConcurrentStreamsAsync);

    private static async Task CheckConcurrentStreamsAsync(TestTempDir directory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await using var image = await OpenVerifiedRunnerAsync("TINYHARNESS_UTF8_RUNNER", timeout.Token);
        var sandbox = Compose(directory, image);
        static string Rendezvous(string self, string peer) => $$"""
            [IO.File]::WriteAllText((Join-Path $PWD '{{self}}.ready'), "$PID")
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $peer = Join-Path $PWD '{{peer}}.ready'
            while (-not [IO.File]::Exists($peer)) {
                if ($clock.Elapsed.TotalSeconds -ge 15) { throw 'Concurrent command did not start' }
                Start-Sleep -Milliseconds 50
            }
            [Console]::Write("$([Console]::InputEncoding.CodePage)/$([Console]::OutputEncoding.CodePage)|")
            """ + "\n";

        var script = Rendezvous("first", "second") + """
                              $value = '中文 "日本語" 😀'
                              [Console]::Write($value * 20000)
                              [Console]::Error.Write("错误|$value")
                              [IO.File]::AppendAllText((Join-Path $PWD 'count.txt'), 'x')
                              exit 37
                              """;
        var nativeScript = Rendezvous("second", "first") + """
            [Console]::Write('第二条命令😀')
            [Console]::Error.Write('第二条错误日本語')
            cmd.exe /d /c exit 23
            exit $LASTEXITCODE
            """;
        var first = new RecordingOutputCapture();
        var errors = new RecordingOutputCapture();
        var second = new RecordingOutputCapture();
        var secondErrors = new RecordingOutputCapture();
        var results = await Task.WhenAll(
            sandbox.Backend.ExecuteAsync(Prepare(directory, sandbox, script), first, errors, timeout.Token),
            sandbox.Backend.ExecuteAsync(Prepare(directory, sandbox, nativeScript),
                                         second, secondErrors, timeout.Token));

        const string value = "中文 \"日本語\" 😀";
        Assert.That(results[0], Is.EqualTo(new ProcessExecutionResult(37, false, null)));
        Assert.That(results[1], Is.EqualTo(new ProcessExecutionResult(23, false, null)));
        Assert.That(first.Content, Is.EqualTo("65001/65001|" + string.Concat(Enumerable.Repeat(value, 20000))));
        Assert.That(errors.Content, Is.EqualTo("错误|" + value));
        Assert.That(second.Content, Is.EqualTo("65001/65001|第二条命令😀"));
        Assert.That(secondErrors.Content, Is.EqualTo("第二条错误日本語"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(directory.Root, "count.txt"), timeout.Token),
                    Is.EqualTo("x"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public Task RealSandboxStopsRunningProcessTree(bool cancel) =>
        RunProbeAsync(CreateProbe(), directory => CheckProcessTreeAsync(directory, cancel));

    private static async Task CheckProcessTreeAsync(TestTempDir directory, bool cancel)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var image = await OpenVerifiedRunnerAsync("TINYHARNESS_UTF8_RUNNER", deadline.Token);
        var sandbox = Compose(directory, image);
        const string script = """
                              $child = Start-Process "$PSHOME\powershell.exe" -NoNewWindow -PassThru -ArgumentList '-NoProfile -Command Start-Sleep 90'
                              [Console]::Write('开始😀')
                              [Console]::Error.Write('诊断')
                              [IO.File]::WriteAllText((Join-Path $PWD 'pid.tmp'), "$PID,$($child.Id)")
                              Rename-Item pid.tmp pid.txt
                              Start-Sleep -Seconds 90
                              """;
        var plan = Prepare(directory, sandbox, script, cancel ? 60 : 10);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var stdout = new RecordingOutputCapture();
        var stderr = new RecordingOutputCapture();
        var run = sandbox.Backend.ExecuteAsync(plan, stdout, stderr, stop.Token);
        try
        {
            var path = Path.Combine(directory.Root, "pid.txt");
            while (!File.Exists(path) && !run.IsCompleted) await Task.Delay(50, deadline.Token);
            if (run.IsCompleted) Assert.Fail($"Command ended before observation: {await run}");
            var ids = (await File.ReadAllTextAsync(path, deadline.Token)).Split(',');
            using var parent = Process.GetProcessById(int.Parse(ids[0]));
            using var child = Process.GetProcessById(int.Parse(ids[1]));
            Assert.That(parent.HasExited || child.HasExited, Is.False);
            if (cancel)
            {
                await stop.CancelAsync();
                await Assert.CatchAsync<OperationCanceledException>(async () => await run);
                Assert.That(stdout.Discarded, Is.True);
                Assert.That(stderr.Discarded, Is.True);
            }
            else
            {
                Assert.That((await run).TimedOut, Is.True);
                Assert.That(stdout.Content, Is.EqualTo("开始😀"));
                Assert.That(stderr.Content, Is.EqualTo("诊断"));
            }

            await Task.WhenAll(parent.WaitForExitAsync(deadline.Token), child.WaitForExitAsync(deadline.Token))
                      .WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!run.IsCompleted)
            {
                await stop.CancelAsync();
                try
                {
                    await run;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    // 清理主动取消的命令，保留原始断言失败。
                }
            }
        }
    }

    private static async Task RunProbeAsync(TestTempDir directory, Func<TestTempDir, Task> probe)
    {
        Exception? failure = null;
        try
        {
            await probe(directory);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            // 真实验收必须报告删除失败，不能使用共享目录的尽力清理策略。
            try
            {
                Directory.Delete(directory.Root, true);
            }
            catch (Exception ex)
            {
                var cleanup = new IOException($"Failed to remove sandbox probe directory '{directory.Root}'.", ex);
                if (failure is not null) throw new AggregateException(failure, cleanup);
                throw cleanup;
            }
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    [Platform("Win")]
    public async Task ProbeCleanupReportsLockedDirectory(bool failProbe)
    {
        using var directory = new TestTempDir();
        using var locked = File.Create(Path.Combine(directory.Root, "locked"));
        var original = new InvalidOperationException("probe failed");
        Task RunAsync() => RunProbeAsync(directory, _ => failProbe ? Task.FromException(original) : Task.CompletedTask);
        if (failProbe)
        {
            var error = await TestAssert.ThrowsAsync<AggregateException>(RunAsync);
            Assert.That(error.InnerExceptions[0], Is.SameAs(original));
            Assert.That(error.InnerExceptions[1].Message, Does.Contain(directory.Root));
        }
        else
        {
            var error = await TestAssert.ThrowsAsync<IOException>(RunAsync);
            Assert.That(error.Message, Does.Contain(directory.Root));
        }
    }

    private static TestTempDir CreateProbe()
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("TINYHARNESS_REAL_SANDBOX_TESTS") is not ("1" or "true") ||
            Environment.GetEnvironmentVariable("TINYHARNESS_UTF8_SANDBOX_TESTS") != "1")
            Assert.Ignore("Requires dedicated provisioned sandbox and explicit authorization for sandbox ACL refresh.");

        return new TestTempDir(RequiredPath("TINYHARNESS_REAL_SANDBOX_PROBE"));
    }

    private static string RequiredPath(string key)
    {
        var path = Environment.GetEnvironmentVariable(key);
        Assert.That(path, Is.Not.Null.And.Not.Empty, key);
        Assert.That(Path.IsPathFullyQualified(path!), Is.True, key);
        return path!;
    }

    private static WindowsSandboxExecution Compose(TestTempDir directory, FileStream image)
    {
        var settings = new WindowsSandboxSettings
        {
            Enabled = true,
            RunnerExecutablePath = image.Name,
            SetupExecutablePath = RequiredPath("TINYHARNESS_REAL_SANDBOX_SETUP"),
            SandboxHome = RequiredPath("TINYHARNESS_REAL_SANDBOX_HOME")
        };
        var sandbox = WindowsSandboxComposer.Compose(settings, directory.Root);
        Assert.That(sandbox.Components.RunnerExecutablePath, Is.EqualTo(image.Name).IgnoreCase);
        return sandbox;
    }

    private static PreparedProcessExecution Prepare(
        TestTempDir directory, WindowsSandboxExecution? sandbox, string command, int seconds = 30)
    {
        var tool = new ShellTool(directory.Workspace, seconds, processBackend : sandbox?.Backend,
                                 executionPolicy : sandbox?.ExecutionPolicy);
        var args = new JsonObject { ["mode"] = "shell", ["shell"] = "powershell", ["command"] = command };
        var prepared = tool.Prepare(new ChatToolCall("utf8", "shell", args.ToJsonString()));
        var plan = TestAssert.TypeOf<PreparedProcessExecution>(prepared.ExecutionPlan);
        Assert.That(plan.Arguments.Last(), Is.EqualTo(command));
        Assert.That(plan.UsesUtf8Output, Is.True);
        return plan;
    }

    private static async Task<FileStream> OpenVerifiedRunnerAsync(string key, CancellationToken token)
    {
        var image = File.OpenRead(RequiredPath(key));
        try
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(image, token));
            TestContext.Out.WriteLine($"{image.Name} SHA256={hash}");
            Assert.That(hash, Is.EqualTo(Environment.GetEnvironmentVariable(key + "_SHA256")).IgnoreCase);
            return image;
        }
        catch
        {
            await image.DisposeAsync();
            throw;
        }
    }
}
