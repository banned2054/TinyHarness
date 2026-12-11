using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.RuntimeTempSlotTestHost;

namespace TinyHarness.Tests;

public sealed class McpStdioProcessTransportTests
{
    private const string AllowedEnvironment = "TINYHARNESS_TEST_MCP_APPROVED";
    private const string DeniedEnvironment = "TINYHARNESS_TEST_MCP_HOST_ONLY";

    [Test]
    public async Task Frames_AreBoundedIndependentlyAndPreserveCrLf()
    {
        const string frame = "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\",\"params\":{\"data\":\"中文\\r\\n\\uD83D\\uDE00\"}}\r\n";
        var bytes = Encoding.UTF8.GetBytes(frame);
        using var source = new MemoryStream([..bytes, ..bytes]);
        using var frames = new FrameCreditProbe(source, bytes.Length - 1);
        using var reader = new StreamReader(frames);

        Assert.That(await reader.ReadLineAsync(), Is.EqualTo(frame.TrimEnd()));
        Assert.That(await reader.ReadLineAsync(), Is.EqualTo(frame.TrimEnd()));
        Assert.That(await reader.ReadLineAsync(), Is.Null);
        Assert.That(frames.Credits, Is.EqualTo(2));
    }

    [TestCase("{\"abcdefghijk\":0}\n", 12, "exceeded")]
    [TestCase("{\"secret\":", 64, "mid-frame")]
    [TestCase("{\"secret\":1,\"secret\":2}\n", 64, "valid JSON")]
    [TestCase("{\"secret\":\"\\uD800\"}\n", 64, "valid JSON")]
    [TestCase("[\"secret\"]\n", 64, "JSON object")]
    [TestCase("{\"secret\":1}\n", 64, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"secret\",\"result\":null}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"secret\",\"params\":false}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":null,\"error\":null}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{\"code\":-32600}}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32600,\"message\":\"secret\"}}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"secret\",\"id\":null}\n", 128, "valid JSON-RPC")]
    [TestCase("{\"jsonrpc\":\"2.0\",\r\"method\":\"notifications/message\"}\n", 128, "bare CR")]
    [TestCase("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/message\"}\r\r\n", 128, "bare CR")]
    public async Task Frames_RejectInvalidInputBeforeReleasingAnyBytes(string frame, int limit, string reason)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(frame));
        using var frames = new FrameCreditProbe(source, limit);
        var error = await TestAssert.ThrowsAsync<InvalidDataException>(() => frames.ReadAsync(new byte[1].AsMemory()).AsTask());
        Assert.That(error.Message, Does.Contain(reason).And.Not.Contain("secret"));
        await TestAssert.ThrowsAsync<InvalidDataException>(() => frames.ReadAsync(new byte[1].AsMemory()).AsTask());
        Assert.That(frames.Credits, Is.Zero);
    }

    [Test]
    public async Task Frames_RejectInvalidUtf8WithoutEchoingTheLine()
    {
        using var source = new MemoryStream([.."\"not a response"u8, 0xff, (byte)'\n']);
        using var frames = new BoundedMcpStdioOutput(source, 64);
        var error = await TestAssert.ThrowsAsync<InvalidDataException>(() => frames.ReadAsync(new byte[1].AsMemory()).AsTask());
        Assert.That(error.Message, Does.Contain("UTF-8").And.Not.Contain("not a response"));
    }

    [Test]
    [Platform("Win")]
    [NonParallelizable]
    public async Task Sdk_HandshakesAndCalls_WithLiteralArgumentsAndAnIsolatedEnvironment()
    {
        using var root = new TestTempDir();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var diagnostics = new RecordedDiagnostics();
        const string literal = "literal \"quoted\" & | ^ > < \\";
        var previous = Environment.GetEnvironmentVariable(DeniedEnvironment);
        try
        {
            Environment.SetEnvironmentVariable(DeniedEnvironment, "host-secret");
            var plan = CreateLaunch(root.Root, "protocol", literal);
            await using var transport = await McpStdioProcessTransport.StartAsync(plan, "local", 4096, diagnostics, token);
            await using var client = await McpClient.CreateAsync(transport, cancellationToken : token);
            Assert.That((await client.ListToolsAsync(cancellationToken : token)).Select(tool => tool.Name),
                        Is.EqualTo(new[] { "echo" }));
            var result = await client.CallToolAsync(new CallToolRequestParams { Name = "echo" }, token);
            Assert.That(result.Content.OfType<TextContentBlock>().Single().Text, Is.EqualTo("offline response"));
            var observed = await File.ReadAllLinesAsync(Path.Combine(root.Root, "approved.txt"), token);
            Assert.That(observed, Is.EqualTo(new[] { "explicit", "<missing>", plan.WorkingDirectory.FinalPath, literal }));
            Assert.That(diagnostics.Messages, Is.EqualTo(new[] { "The local MCP server wrote to stderr (content withheld)." }));
            await client.DisposeAsync();
            Assert.That(IsRunning(transport.ProcessId), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable(DeniedEnvironment, previous);
        }
    }

    [TestCase("exit-root")]
    [TestCase("hold")]
    [TestCase("bad-handshake")]
    [Platform("Win")]
    public async Task ProcessOwnership_ReclaimsSiblingAndGrandchild_OnExitCancellationOrFailedInitialization(string mode)
    {
        using var root = new TestTempDir();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var diagnostics = new RecordedDiagnostics();
        await using var transport = await McpStdioProcessTransport.StartAsync(CreateLaunch(root.Root, mode), "local",
                                                                              4096, diagnostics, token);
        var pids = new List<int>();
        foreach (var role in new[] { "first", "branch", "grandchild" })
        {
            var marker = Path.Combine(root.Root, role);
            while (!File.Exists(marker)) await Task.Delay(15, token);
            // 标记通过重命名发布；允许读取时发布方仍持有重命名所用的句柄。
            using var reader = new StreamReader(new FileStream(marker, new FileStreamOptions
            {
                Access = FileAccess.Read, Mode = FileMode.Open, Share = FileShare.Read | FileShare.Delete,
                Options = FileOptions.Asynchronous
            }));
            pids.Add(int.Parse(await reader.ReadToEndAsync(token), System.Globalization.CultureInfo.InvariantCulture));
        }

        if (mode == "exit-root")
        {
            while (IsRunning(transport.ProcessId)) await Task.Delay(15, token);
            Assert.That(pids.All(IsRunning), Is.True, "All descendants must still be live when the root has exited.");
        }
        else if (mode == "hold")
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var abort = cancellation.Token.Register(transport.Abort);
            var connect = McpClient.CreateAsync(transport, cancellationToken : cancellation.Token);
            var received = Path.Combine(root.Root, "received");
            while (!File.Exists(received)) await Task.Delay(15, token);
            await cancellation.CancelAsync();
            Assert.That(await CaptureInitializationFailureAsync(connect, token), Is.Not.Null);
        }
        else
        {
            var connect = McpClient.CreateAsync(transport, cancellationToken : token);
            Assert.That(await CaptureInitializationFailureAsync(connect, token), Is.Not.Null);
            Assert.That(diagnostics.Messages, Has.Some.Contains("not valid JSON"));
            Assert.That(diagnostics.Messages, Has.None.Contains("invalid private output"));
        }

        using var canary = mode == "exit-root" ? StartCanary(root.Root) : null;
        try
        {
            if (canary is not null)
            {
                var marker = Path.Combine(root.Root, "canary");
                while (!File.Exists(marker) && !canary.HasExited) await Task.Delay(15, token);
                Assert.That(canary.HasExited, Is.False);
            }

            await transport.DisposeAsync();
            Assert.That(pids.Append(transport.ProcessId).Where(IsRunning), Is.Empty);
            if (canary is not null) Assert.That(canary.HasExited, Is.False);
        }
        finally
        {
            if (canary is not null)
            {
                if (!canary.HasExited) canary.Kill();
                await canary.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Test]
    [Platform("Win")]
    public async Task IdleSdkReader_StopsTheProcessAtThePendingFrameLimit()
    {
        using var root = new TestTempDir();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var diagnostics = new RecordedDiagnostics();
        await using var transport = await McpStdioProcessTransport.StartAsync(CreateLaunch(root.Root, "burst"), "local",
                                                                              4096, diagnostics, token);
        await using var session = await transport.ConnectAsync(token);
        while (IsRunning(transport.ProcessId)) await Task.Delay(15, token);

        var received = 0;
        while (session.MessageReader.TryRead(out _)) received++;
        Assert.That(received, Is.EqualTo(8));
        Assert.That(diagnostics.Messages, Has.Some.Contains("pending message limit"));
    }

    [Test]
    [Platform("Win")]
    public async Task CancellationWhileSuspended_ReclaimsTheProcessBeforeCompletingLaunch()
    {
        using var root = new TestTempDir();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var plan = CreateLaunch(root.Root, "hold");
        var processId = 0;
        var exitedWhileSuspended = false;
        var error = await TestAssert.ThrowsAsync<OperationCanceledException>(async () =>
        {
            await using var process = await WindowsJobProcess.StartStdioAsync(plan.Executable, plan.Arguments,
                                                                             plan.WorkingDirectory, plan.Environment,
                                                                             cancellation.Token, onSuspended : pid =>
                                                                             {
                                                                                 processId = pid;
                                                                                 using var suspended = Process.GetProcessById(pid);
                                                                                 cancellation.CancelAsync().WaitAsync(TimeSpan.FromSeconds(5))
                                                                                             .GetAwaiter().GetResult();
                                                                                 exitedWhileSuspended = suspended.WaitForExit(3000);
                                                                             });
        });

        Assert.That(error.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(processId, Is.Positive);
        Assert.That(exitedWhileSuspended, Is.True);
        Assert.That(IsRunning(processId), Is.False);
        Assert.That(Directory.EnumerateFiles(root.Root), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task Dispose_ClosesTheBackpressuredSdkReaderBeforeReturning(bool sessionFirst)
    {
        using var root = new TestTempDir();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var diagnostics = new RecordedDiagnostics();
        await using var transport = await McpStdioProcessTransport.StartAsync(CreateLaunch(root.Root, "burst"), "local",
                                                                              4096, diagnostics, token);
        await using var session = await transport.ConnectAsync(token);
        var reader = session.MessageReader;
        while (!transport.IsAtPendingFrameLimit) await Task.Delay(5, token);

        var first = sessionFirst ? (IAsyncDisposable)session : transport;
        var second = sessionFirst ? (IAsyncDisposable)transport : session;
        var shutdown = first.DisposeAsync().AsTask();
        Assert.That(second.DisposeAsync().AsTask(), Is.SameAs(shutdown));
        await shutdown.WaitAsync(token);
        while (reader.TryRead(out _)) { }

        Assert.That(reader.Completion.IsCompletedSuccessfully, Is.True);
        Assert.That(IsRunning(transport.ProcessId), Is.False);
        Assert.That(diagnostics.Messages, Has.None.Contains("pending message limit"));
    }

    [Test]
    [Platform("Win")]
    public async Task ProcessDispose_PreservesJobConfirmationFailureAlongsidePipeCloseFailure()
    {
        using var job = SandboxProcessTreeJob.Create();
        job.Dispose();
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        var process = new WindowsJobProcess.StdioProcess(0, new FailingCloseStream(), stdout, stderr, job);
        var shutdown = process.DisposeAsync().AsTask();
        var error = await TestAssert.ThrowsAsync<AggregateException>(() => shutdown);

        Assert.That(process.DisposeAsync().AsTask(), Is.SameAs(shutdown));
        Assert.That(error.InnerExceptions, Has.Some.TypeOf<IOException>());
        Assert.That(error.InnerExceptions, Has.Some.TypeOf<ToolExecutionUncertainException>());
        Assert.That(stdout.CanRead, Is.False);
        Assert.That(stderr.CanRead, Is.False);
    }

    private static async Task<Exception?> CaptureInitializationFailureAsync(Task<McpClient> connect, CancellationToken token)
    {
        try
        {
            await using var connected = await connect.WaitAsync(token);
            return null;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            return ex;
        }
    }

    private static PreparedMcpStdioLaunch CreateLaunch(string directory, string mode, string literal = "")
    {
        Assert.That(PersistentCommandExecutableResolver.TryResolveAbsolute(TestHost, out var executable, out var error),
                    Is.True, error);
        var workDirectory = TestAssert.NotNull(SandboxFinalPathResolver.TryResolveDirectoryIdentity(directory));
        var environment = new Dictionary<string, string>();
        if (mode == "protocol") environment.Add(AllowedEnvironment, "explicit");
        return new PreparedMcpStdioLaunch(TestAssert.NotNull(executable), ["mcp-stdio-fixture", mode, directory, literal],
                                          workDirectory, environment);
    }

    private static string TestHost => Path.ChangeExtension(typeof(PersistentCommandRuleTestCommand).Assembly.Location, ".exe");

    private static Process StartCanary(string directory)
    {
        var startInfo = new ProcessStartInfo(TestHost)
        {
            UseShellExecute = false, CreateNoWindow = true, InheritedHandles = []
        };
        startInfo.ArgumentList.Add("mcp-stdio-fixture");
        startInfo.ArgumentList.Add("canary");
        startInfo.ArgumentList.Add(directory);
        return TestAssert.NotNull(Process.Start(startInfo));
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private sealed class RecordedDiagnostics : IMcpDiagnosticSink
    {
        private readonly ConcurrentQueue<string> _messages = new();
        internal IReadOnlyList<string> Messages => _messages.ToArray();
        public void Report(McpDiagnostic diagnostic) => _messages.Enqueue(diagnostic.Message);
    }

    private sealed class FrameCreditProbe(Stream source, int maxFrameBytes) : BoundedMcpStdioOutput(source, maxFrameBytes)
    {
        internal int Credits { get; private set; }

        protected override ValueTask OnFrameReadyAsync(CancellationToken cancellationToken)
        {
            Credits++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingCloseStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("Simulated stdin close failure.");
        }
    }
}
