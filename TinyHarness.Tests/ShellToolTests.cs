using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class ShellToolTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void FileEncoding_ShellGuidanceIsWindowsOnly(bool restricted)
    {
        var description = ShellTool.CreateDefinition(restricted).Description;
        foreach (var hint in new[] { "Windows PowerShell 5.1", "read_file/search_text", "Get-Content -Encoding UTF8",
                                     "Select-String -Encoding UTF8" })
            Assert.That(description.Contains(hint, StringComparison.Ordinal), Is.EqualTo(OperatingSystem.IsWindows()));
    }

    [TestCase("Get-Content -Encoding UTF8 -LiteralPath cities.txt", true)]
    [TestCase("(Select-String -Encoding UTF8 -LiteralPath cities.txt -Pattern '凤凰城').Line", true)]
    [TestCase("Get-Content cities.txt -TotalCount 40", false)]
    [Platform("Win")]
    public async Task FileEncoding_PowerShellPreservesRequestedCommand(string command, bool explicitUtf8)
    {
        using var dir = new TestTempDir();
        const string text = "美国 凤凰城 01、日本語 🚀";
        var path = Path.Combine(dir.Root, "cities.txt");
        var bytes = Encoding.UTF8.GetBytes(text);
        await File.WriteAllBytesAsync(path, bytes);
        var tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var preparation = tool.Prepare(ShellCall("powershell", command));

        Assert.That(preparation.Arguments["command"]!.GetValue<string>(), Is.EqualTo(command));
        var result = await tool.ExecuteAsync(preparation, CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        if (explicitUtf8) Assert.That(result.Stdout, Does.Contain(text));
        else Assert.That(result.Stdout, Does.Contain("01"));
        Assert.That(await File.ReadAllBytesAsync(path), Is.EqualTo(bytes));
    }

    [Test]
    public void Prepare_NormalizesStructuredCommandAndBindsSessionConstraint()
    {
        using var dir = new TestTempDir();
        dir.CreateDirectory("src");
        var tool = new ShellTool(dir.Workspace, 45);

        var preparation = tool.Prepare(Call("dotnet", ["test", "--no-restore"], "src"));

        Assert.That(preparation.Capability, Is.EqualTo("process.execute"));
        Assert.That(preparation.Arguments["mode"]!.GetValue<string>(), Is.EqualTo("direct"));
        Assert.That(preparation.TargetPaths, Is.EqualTo([Path.Combine(dir.Root, "src")]));
        Assert.That(preparation.Arguments["executable"]!.GetValue<string>(), Is.EqualTo("dotnet"));
        Assert.That(preparation.Arguments["timeoutSeconds"]!.GetValue<int>(), Is.EqualTo(45));
        Assert.That(preparation.SessionConstraint, Does.Contain("dotnet"));
        Assert.That(preparation.SessionConstraint, Does.Contain("--no-restore"));
    }

    [Test]
    public void Prepare_RejectsWorkingDirectoryEscapeAndInvalidArguments()
    {
        using var dir  = new TestTempDir();
        var       tool = new ShellTool(dir.Workspace);

        TestAssert.Throws<InvalidDataException>(() => tool.Prepare(Call("dotnet", ["test"], "..")));
        TestAssert.Throws<InvalidDataException>(() => tool.Prepare(new ChatToolCall("shell", "shell",
                                                                            """{"executable":"dotnet","arguments":[1]}""")));
        TestAssert.Throws<ArgumentOutOfRangeException>(() => tool.Prepare(new ChatToolCall("shell", "shell",
                                                                                   """{"executable":"dotnet","timeoutSeconds":0}""")));
        TestAssert.Throws<InvalidDataException>(() => tool.Prepare(new ChatToolCall("shell", "shell",
                                                                            """{"mode":"shell","shell":"powershell","command":"Get-Date","executable":"dotnet"}""")));
    }

    [Test]
    public void Prepare_ShellModeFreezesInterpreterAndMarksElevatedRisk()
    {
        using var dir = new TestTempDir();
        var tool = new ShellTool(dir.Workspace);
        var shell = OperatingSystem.IsWindows() ? "powershell" : "sh";
        var command = OperatingSystem.IsWindows() ? "Write-Output one; Write-Output two" : "printf one; printf two";

        var preparation = tool.Prepare(ShellCall(shell, command));

        Assert.That(preparation.Arguments["mode"]!.GetValue<string>(), Is.EqualTo("shell"));
        Assert.That(preparation.Arguments["shell"]!.GetValue<string>(), Is.EqualTo(shell));
        Assert.That(preparation.Arguments["command"]!.GetValue<string>(), Is.EqualTo(command));
        Assert.That(preparation.RiskLevel, Is.EqualTo(ToolRiskLevel.Elevated));
        Assert.That(preparation.SessionConstraint, Does.Contain(command));
        TestAssert.DoesNotContain("Start-Process", preparation.SessionConstraint, StringComparison.Ordinal);
    }

    [Test]
    public async Task Execute_ShellModeSupportsPipelinesAndRedirection()
    {
        using var dir   = new TestTempDir();
        var       tool  = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       shell = OperatingSystem.IsWindows() ? "powershell" : "sh";
        var command = OperatingSystem.IsWindows()
            ? "'alpha' | ForEach-Object { $_.ToUpperInvariant() }; 'written' | Set-Content -NoNewline -LiteralPath shell-result.txt"
            : "printf alpha | tr '[:lower:]' '[:upper:]'; printf written > shell-result.txt";

        var result = await tool.ExecuteAsync(tool.Prepare(ShellCall(shell, command)), CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Stdout, Does.Contain("ALPHA"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "shell-result.txt")), Is.EqualTo("written"));
    }

    [Test]
    public async Task Execute_CmdShellPreservesQuotedCommandAndCombinationSyntax()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir       = new TestTempDir();
        var       tool      = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       nestedCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var       command   = $"\"{nestedCmd}\" /d /c echo nested-ok & echo \"a b\" & (echo combined-ok)";

        var result = await tool.ExecuteAsync(tool.Prepare(ShellCall("cmd", command)), CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Stdout, Does.Contain("nested-ok"));
        Assert.That(result.Stdout, Does.Contain("\"a b\""));
        Assert.That(result.Stdout, Does.Contain("combined-ok"));
        TestAssert.DoesNotContain("\\\"a b\\\"", result.Stdout, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>让 cmd 原样转发无 BOM 字节，分别验证直接启动与解释器路径的双流输出。</para>
    ///     <para>Passes BOM-less bytes through cmd to check both pipes for direct and shell launches.</para>
    /// </summary>
    [Platform("Win")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task Execute_BomlessUtf8OnBothHostPipes(bool direct)
    {
        using var dir = new TestTempDir();
        const string output = "[TH-CHECK] 中文测试 | 你好，世界！ | ABC 123";
        const string error  = "错误信息😀";
        dir.WriteBytes("output.txt", Encoding.UTF8.GetBytes(output));
        dir.WriteBytes("error.txt", Encoding.UTF8.GetBytes(error));
        const string command = "type output.txt & type error.txt 1>&2";
        var tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var call = direct ? Call("cmd.exe", ["/d", "/c", command]) : ShellCall("cmd", command);

        var result = await tool.ExecuteAsync(tool.Prepare(call), CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Stdout, Is.EqualTo(output));
        Assert.That(result.Stderr, Is.EqualTo(error));
    }

    [Test]
    public async Task Execute_WindowsPowerShellPreservesChineseStdoutAndStderr()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        const string command =
            "Write-Output '中文标准输出日本語🙂'; [Console]::Error.WriteLine('中文标准错误')";

        var result = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", command)), CancellationToken.None);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Stdout, Does.Contain("中文标准输出日本語🙂"));
        Assert.That(result.Stderr, Does.Contain("中文标准错误"));
    }

    [Test]
    public async Task Execute_WindowsPowerShellSupportsScriptHeaderStatements()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));

        const string usingCommand = "using namespace System.Text\n[StringBuilder]::new().Length";
        var usingResult =
            await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", usingCommand)), CancellationToken.None);
        Assert.That(usingResult.Succeeded, Is.True, usingResult.Content);
        Assert.That(usingResult.Stdout.Trim(), Is.EqualTo("0"));

        const string paramCommand = "[CmdletBinding()]\nparam($x = 42)\nWrite-Output \"值=$x\"";
        var paramResult =
            await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", paramCommand)), CancellationToken.None);
        Assert.That(paramResult.Succeeded, Is.True, paramResult.Content);
        Assert.That(paramResult.Stdout, Does.Contain("值=42"));
    }

    [Test]
    public async Task Execute_WindowsPowerShellPropagatesExitCodesAndErrors()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));

        foreach (var (command, expected) in new[]
                 {
                     ("param(); try { throw 1 } catch { Write-Output ok }", 0),
                     ("param(); cmd /c exit 7; Write-Output ok", 0),
                     ("param(); Get-Item Z:\\missing-no-file -ErrorAction Ignore", 1)
                 })
        {
            var result = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", command)), CancellationToken.None);
            Assert.That(result.ExitCode, Is.EqualTo(expected), result.Content);
        }

        var nativeFail = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", "cmd /c exit 7")),
                                                 CancellationToken.None);
        Assert.That(nativeFail.Succeeded, Is.False);
        Assert.That(nativeFail.ExitCode, Is.Not.EqualTo(0));

        var writeError = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", "Write-Error bad")),
                                                 CancellationToken.None);
        Assert.That(writeError.Succeeded, Is.False);
        Assert.That(writeError.ExitCode, Is.Not.EqualTo(0));

        var missingItem = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", "Get-Item Z:\\missing-no-file")),
                                                  CancellationToken.None);
        Assert.That(missingItem.Succeeded, Is.False);
        Assert.That(missingItem.ExitCode, Is.Not.EqualTo(0));

        var explicitExit = await tool.ExecuteAsync(tool.Prepare(ShellCall("powershell", "exit 7")),
                                                   CancellationToken.None);
        Assert.That(explicitExit.Succeeded, Is.False);
        Assert.That(explicitExit.ExitCode, Is.EqualTo(7));

        var usingError = await tool.ExecuteAsync(
            tool.Prepare(ShellCall("powershell", "using namespace System.Text\nWrite-Error bad")),
            CancellationToken.None);
        Assert.That(usingError.Succeeded, Is.False);
        Assert.That(usingError.ExitCode, Is.Not.EqualTo(0));
    }

    [Test]
    public async Task Execute_WindowsPowerShellSupportsLongChineseCommandAndRejectsOverflow()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       text = new string('中', 9000);

        var result = await tool.ExecuteAsync(
            tool.Prepare(ShellCall("powershell", $"$s = '{text}'; Write-Output $s.Length")),
            CancellationToken.None);
        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(result.Stdout.Trim(), Is.EqualTo("9000"));

        tool.Prepare(ShellCall("powershell", "# " + new string('\\', 30000) + "end"));
        var oversizedUsing = "using namespace System.Text\n" + $"# {new string('a', 32700)}";
        TestAssert.Throws<InvalidDataException>(() => tool.Prepare(ShellCall("powershell", oversizedUsing)));
    }

    [Test]
    public async Task Execute_DirectModePreservesSpacesQuotesAndTrailingBackslash()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir = new TestTempDir();
        var scriptPath = dir.WriteFile("show-arguments.js", """
                                       for (var index = 0; index < WScript.Arguments.length; index++) {
                                           WScript.StdOut.WriteLine("<" + WScript.Arguments(index) + ">");
                                       }
                                       """);
        var tool = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var arguments = new[]
        {
            "//nologo", scriptPath,
            "space value", "quote\"value", "C:\\path with space\\"
        };

        var result = await tool.ExecuteAsync(tool.Prepare(Call("cscript.exe", arguments)),
                                             CancellationToken.None);
        var baseline = await RunWithArgumentListAsync("cscript.exe", arguments, dir.Root);

        Assert.That(result.Succeeded, Is.True, result.Content);
        Assert.That(baseline.ExitCode, Is.EqualTo(0));
        Assert.That(result.Stdout, Is.EqualTo(baseline.Stdout));
        Assert.That(result.Stderr, Is.EqualTo(baseline.Stderr));
    }

    [Test]
    public async Task Execute_SeparatesStdoutStderrAndReturnsExitCode()
    {
        using var dir          = new TestTempDir();
        var       artifactRoot = dir.CreateDirectory("artifacts");
        var       tool         = new ShellTool(dir.Workspace, artifactRoot : artifactRoot);
        var       command      = PlatformCommand("echo stdout-message", "echo stderr-message 1>&2", "exit 7");

        var result = await tool.ExecuteAsync(tool.Prepare(Call(command.Executable, command.Arguments)),
                                             CancellationToken.None);

        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.ExitCode, Is.EqualTo(7));
        Assert.That(result.TimedOut, Is.False);
        Assert.That(result.Stdout, Does.Contain("stdout-message"));
        Assert.That(result.Stderr, Does.Contain("stderr-message"));
        Assert.That(result.Content, Does.Contain("Exit code: 7"));
    }

    [Test]
    public async Task Execute_TruncatesPreviewAndKeepsOriginalLocalArtifact()
    {
        using var    dir          = new TestTempDir();
        const string secret       = "secret-value-12345";
        var          artifactRoot = dir.CreateDirectory("artifacts");
        var tool = new ShellTool(dir.Workspace,
                                 knownSecrets : new Dictionary<string, string> { ["TEST_SECRET"] = secret },
                                 artifactRoot : artifactRoot, outputCharacterLimit : 40);
        // 把密钥放在读取块边界两侧，验证本地 artifact 不因捕获分块改变原文。
        var command = PlatformCommand($"echo {new string('x', 4094)}{secret}abcdefghijklmnopqrstuv");

        var result = await tool.ExecuteAsync(tool.Prepare(Call(command.Executable, command.Arguments)),
                                             CancellationToken.None);

        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.OutputTruncated, Is.True);
        TestAssert.NotNull(result.StdoutArtifactPath);
        Assert.That(result.Stdout, Does.Contain("[truncated"));
        Assert.That(result.Content, Does.Not.Contain("[REDACTED]"));
        var artifact = await File.ReadAllTextAsync(result.StdoutArtifactPath!);
        Assert.That(artifact, Does.Contain(secret));
        Assert.That(artifact, Does.Not.Contain("[REDACTED]"));
    }

    [Test]
    public async Task Execute_TimeoutTerminatesProcessTreeAndReturnsTimeoutResult()
    {
        using var dir         = new TestTempDir();
        var       tool        = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       command     = SlowCommand();
        var       preparation = tool.Prepare(Call(command.Executable, command.Arguments, timeoutSeconds : 1));
        var       watch       = Stopwatch.StartNew();

        var result = await tool.ExecuteAsync(preparation, CancellationToken.None);

        // cmd/sh 把 ping/sleep 作为子进程启动。子进程继承重定向句柄，因此提示流完成
        // 也证明整棵进程树被终止，而不只是父 shell。
        Assert.That(watch.Elapsed < TimeSpan.FromSeconds(5), Is.True);
        Assert.That(result.TimedOut, Is.True);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Content, Does.Contain("Timed out: true (1s)"));
    }

    [Test]
    public async Task Execute_UserCancellationTerminatesProcessAndPropagatesCancellation()
    {
        using var dir          = new TestTempDir();
        var       tool         = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       command      = SlowCommand();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var       watch        = Stopwatch.StartNew();

        await Assert.CatchAsync<OperationCanceledException>(() =>
                                                                tool.ExecuteAsync(tool.Prepare(Call(command
                                                                                              .Executable,
                                                                                           command.Arguments,
                                                                                           timeoutSeconds : 10)),
                                                                         cancellation.Token));

        Assert.That(watch.Elapsed < TimeSpan.FromSeconds(5), Is.True);
    }

    [Test]
    public async Task Execute_CancellationAfterRootExitTerminatesBackgroundChild()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir          = new TestTempDir();
        var       tool         = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       pidPath      = Path.Combine(dir.Root, "background.pid");
        var       command      = BackgroundPowerShellCommand("background.pid");
        using var cancellation = new CancellationTokenSource();
        var       watch        = Stopwatch.StartNew();

        var execution = tool.ExecuteAsync(tool.Prepare(ShellCall("cmd", command)), cancellation.Token);
        await WaitForFileAsync(pidPath, TimeSpan.FromSeconds(5));
        watch.Restart();
        cancellation.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () =>
                                                                await execution.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.That(watch.Elapsed < TimeSpan.FromSeconds(4), Is.True, $"Cancellation took {watch.Elapsed}.");
        Assert.That(File.Exists(pidPath), Is.True, "The background child did not write its PID before cancellation.");
        var childId = int.Parse(await File.ReadAllTextAsync(pidPath));
        Assert.That(WaitUntilProcessExited(childId, TimeSpan.FromSeconds(2)), Is.True,
                    $"Background child process {childId} survived cancellation.");
    }

    [Test]
    public async Task Execute_TimeoutAfterRootExitTerminatesBackgroundChild()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir     = new TestTempDir();
        var       tool    = new ShellTool(dir.Workspace, artifactRoot : dir.CreateDirectory("artifacts"));
        var       pidPath = Path.Combine(dir.Root, "timeout-child.pid");
        var       watch   = Stopwatch.StartNew();

        var result = await tool
                          .ExecuteAsync(tool.Prepare(ShellCall("cmd", BackgroundPowerShellCommand("timeout-child.pid"),
                                                               2)), CancellationToken.None)
                          .WaitAsync(TimeSpan.FromSeconds(7));

        Assert.That(result.TimedOut, Is.True, result.Content);
        Assert.That(watch.Elapsed < TimeSpan.FromSeconds(6), Is.True, $"Timeout took {watch.Elapsed}.");
        Assert.That(File.Exists(pidPath), Is.True, "The background child did not write its PID before timeout.");
        var childId = int.Parse(await File.ReadAllTextAsync(pidPath));
        Assert.That(WaitUntilProcessExited(childId, TimeSpan.FromSeconds(2)), Is.True,
                    $"Background child process {childId} survived timeout.");
    }

    [Test]
    public async Task Execute_CaptureFailureImmediatelyTerminatesProcessTree()
    {
        using var dir           = new TestTempDir();
        var       captureNumber = 0;

        IProcessOutputCapture CreateCapture(string path, int limit, IReadOnlyList<string> secrets) =>
            Interlocked.Increment(ref captureNumber) == 1
                ? new FailingOutputCapture()
                : new ProcessOutputCapture(path, limit, secrets);

        var tool = new ShellTool(dir.Workspace, CreateCapture, 30,
                                 dir.CreateDirectory("artifacts"));
        // 分块推送式捕获只在输出数据到达时暴露注入故障，探针必须持续输出 stdout，
        // 不能在整个超时窗口内静默运行。
        var command = OutputtingSlowCommand();
        var watch   = Stopwatch.StartNew();

        var error =
            await TestAssert.ThrowsAsync<IOException>(() => tool
                                                           .ExecuteAsync(tool.Prepare(Call(command.Executable,
                                                                                           command.Arguments)),
                                                                         CancellationToken.None)
                                                           .WaitAsync(TimeSpan.FromSeconds(5)));

        TestAssert.Contains("capturing output", error.Message, StringComparison.OrdinalIgnoreCase);
        TestAssert.Contains("injected capture failure", error.InnerException?.Message ?? string.Empty,
                            StringComparison.OrdinalIgnoreCase);
        Assert.That(watch.Elapsed < TimeSpan.FromSeconds(4), Is.True, $"Capture failure cleanup took {watch.Elapsed}.");
    }

    [Test]
    public void Definition_IncludesSchannelGuidanceOnlyForWindowsRestrictedTokenSandbox()
    {
        using var dir      = new TestTempDir();
        var       hostTool = new ShellTool(dir.Workspace);
        var sandboxTool = new ShellTool(dir.Workspace, executionPolicy : new ProcessExecutionPolicy
        {
            Backend        = ProcessExecutionBackendKind.WindowsSandbox,
            DisplayName    = "windows-sandbox: workspace-write",
            PolicyIdentity = "backend=windows-sandbox"
        });

        Assert.That(hostTool.Definition.Description, Does.Not.Contain("SEC_E_NO_CREDENTIALS"));
        Assert.That(sandboxTool.Definition.Description, Does.Contain("SEC_E_NO_CREDENTIALS"));
        Assert.That(sandboxTool.Definition.Description, Does.Contain("node"));
        Assert.That(ShellTool.CreateDefinition(true).Description, Does.Contain("SEC_E_NO_CREDENTIALS"));
        Assert.That(ShellTool.CreateDefinition().Description, Does.Not.Contain("SEC_E_NO_CREDENTIALS"));
    }

    private static ChatToolCall Call(string executable, IReadOnlyList<string> arguments, string workingDirectory = ".",
                                     int?   timeoutSeconds = null)
    {
        var array = new JsonArray();
        foreach (var argument in arguments) array.Add((JsonNode?)JsonValue.Create(argument));

        var args = new JsonObject
        {
            ["executable"]       = executable,
            ["arguments"]        = array,
            ["workingDirectory"] = workingDirectory
        };
        if (timeoutSeconds is not null) args["timeoutSeconds"] = timeoutSeconds.Value;

        return new ChatToolCall("shell-call", "shell", args.ToJsonString());
    }

    private static ChatToolCall ShellCall(string shell, string command, int? timeoutSeconds = null)
    {
        var args = new JsonObject
        {
            ["mode"]    = "shell",
            ["shell"]   = shell,
            ["command"] = command
        };
        if (timeoutSeconds is not null) args["timeoutSeconds"] = timeoutSeconds.Value;

        return new ChatToolCall("shell-call", "shell", args.ToJsonString());
    }

    private static PlatformProcess PlatformCommand(params string[] commands)
    {
        if (OperatingSystem.IsWindows())
            return new PlatformProcess(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                                       ["/d", "/c", string.Join(" & ", commands)]);

        return new PlatformProcess("/bin/sh", ["-c", string.Join("; ", commands)]);
    }

    private static PlatformProcess SlowCommand() =>
        OperatingSystem.IsWindows()
            ? PlatformCommand("ping -n 8 127.0.0.1 >nul")
            : PlatformCommand("sleep 8");

    private static PlatformProcess OutputtingSlowCommand() =>
        OperatingSystem.IsWindows()
            ? PlatformCommand("ping -n 8 127.0.0.1")
            : PlatformCommand("ping -c 8 127.0.0.1");

    private static string BackgroundPowerShellCommand(string pidFile) =>
        "start \"\" /b powershell.exe -NoLogo -NoProfile -NonInteractive -Command " +
        $"\"$PID | Set-Content -NoNewline -LiteralPath {pidFile}; Start-Sleep -Seconds 10\"";

    private static async Task WaitForFileAsync(string path, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (File.Exists(path)) return;

            await Task.Delay(20);
        }

        throw new TimeoutException($"Timed out waiting for background child marker '{path}'.");
    }

    private static bool WaitUntilProcessExited(int processId, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited) return true;
            }
            catch (ArgumentException)
            {
                return true;
            }

            Thread.Sleep(20);
        }

        return false;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunWithArgumentListAsync(
        string executable, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName               = executable,
            WorkingDirectory       = workingDirectory,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo) ??
                            throw new InvalidOperationException("Failed to start baseline process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private sealed record PlatformProcess(string Executable, IReadOnlyList<string> Arguments);

    private sealed class FailingOutputCapture : IProcessOutputCapture
    {
        public ValueTask AppendAsync(ReadOnlyMemory<char> chunk, CancellationToken cancellationToken) =>
            ValueTask.FromException(new IOException("Injected capture failure."));

        public CapturedProcessOutput Complete() =>
            throw new InvalidOperationException("A failed capture cannot be completed.");

        public void Discard()
        {
        }
    }
}
