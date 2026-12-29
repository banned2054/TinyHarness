using TinyHarness.Tests.SessionStorage.R6;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class ChatInputRouterTests
{
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ImageApprovalRequiresInteractiveInputAndOutput(bool inputRedirected, bool outputRedirected)
    {
        using var source = new StringReader("yes");
        using var router = new ChatInputRouter(source);
        using var output = new StringWriter();

        Assert.That(async () => await TinyHarness.Cli.Program.ConfirmImageObservationAsync(
                        ImageRequest("text"), router, output, inputRedirected, outputRedirected, default),
                    Throws.TypeOf<ImageObservationApprovalUnavailableException>());
        Assert.That(output.ToString(), Is.Empty);
        Assert.That(source.ReadLine(), Is.EqualTo("yes"));
    }

    [TestCase("", false)]
    [TestCase("ordinary text", false)]
    [TestCase("/modelsXYZ", false)]
    [TestCase("/trust", false)]
    [TestCase("n", false)]
    [TestCase(" yes ", true)]
    public async Task ImageApprovalConsumesOneReplyAndEscapesTheFullCard(string reply, bool approved)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        using var output = new StringWriter();
        var token = deadline.Token;
        var controls = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(line => controls.Writer.WriteAsync(line, token).AsTask());
        var approval = TinyHarness.Cli.Program.ConfirmImageObservationAsync(
            ImageRequest("先读\r覆盖\t\x1b\u061C\u202E\u034F\u3164\U000E0061\\u202E\r\n末尾"),
            router, output, false, false, token);

        var card = output.ToString();
        Assert.That(card, Does.Contain("先读\\u000D覆盖\\u0009\\u001B\\u061C\\u202E\\u034F\\u3164" +
                                       "\\uDB40\\uDC61\\\\u202E\\u000D\\u000A末尾"));
        Assert.That(card, Does.Contain("vision\\u001B").And.Contain("SHA-256 " + '"' + new string('0', 64) + '"'));
        await source.Lines.Writer.WriteAsync("/pause", token);
        Assert.That(await controls.Reader.ReadAsync(token), Is.EqualTo("/pause"));
        await source.Lines.Writer.WriteAsync(reply, token);
        Assert.That(await approval.WaitAsync(token), Is.EqualTo(approved));
        Assert.That(controls.Reader.TryRead(out _), Is.False);
        await source.Lines.Writer.WriteAsync("later amendment", token);
        Assert.That(await controls.Reader.ReadAsync(token), Is.EqualTo("later amendment"));
    }

    [Test]
    public async Task ImageApprovalRoutesAllSupportedRunCommandsWithoutConsumingTheReply()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        var token = deadline.Token;
        var commands = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(line => commands.Writer.WriteAsync(line, token).AsTask());
        var prompt = router.ReadImageApprovalLineAsync(() => Task.CompletedTask, token).AsTask();

        foreach (var command in new[] { "  /switch\tsession-id ", "/sessions", "/new", "/models current",
                                        "/APPROVAL manual", "/pause", "/resume", "/cancel", "/work" })
        {
            await source.Lines.Writer.WriteAsync(command, token);
            Assert.That(await commands.Reader.ReadAsync(token), Is.EqualTo(command));
            Assert.That(prompt.IsCompleted, Is.False);
        }

        await source.Lines.Writer.WriteAsync("yes", token);
        Assert.That(await prompt.WaitAsync(token), Is.EqualTo("yes"));
        Assert.That(commands.Reader.TryRead(out _), Is.False);
    }

    [Test]
    public async Task ImageApprovalCommandsReachTheConsoleWithoutSavingAmendments()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var workspace = new TestTempDir();
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        using var cancellation = new ChatCancellation(false);
        using var output = new StringWriter();
        using var writer = TextWriter.Synchronized(output);
        var model = new WaitingModel();
        using var host = new ChatSessionHost(workspace.Root,
                                             new SessionModelIdentity("test", "https://example.invalid", ChatApiKind.ChatCompletions),
                                             new AgentOptions { Model = "test", MaxAgentSteps = 2, DefaultToolTimeoutSeconds = 15 },
                                             model, new ToolRegistry([]), "sys",
                                             new PermissionEngine(workspace.Root, resourcePolicy : new TestResourcePolicy(workspace.Root)),
                                             new ConsoleApprovalProvider(router, writer, interactive : true));
        using var console = new ChatSessionConsole(host, router, writer, cancellation);
        var running = console.RunAsync(token);
        try
        {
            await source.Lines.Writer.WriteAsync("initial request", token);
            await model.Started.Task.WaitAsync(token);
            await source.Lines.Writer.WriteAsync("/work", token);
            await WaitForOutputAsync(writer, output, "Unapplied amendments: 0", token);

            var approval = TinyHarness.Cli.Program.ConfirmImageObservationAsync(ImageRequest("text"), router, writer,
                                                                               false, false, token);
            await source.Lines.Writer.WriteAsync("/switch " + host.Session.Id, token);
            await WaitForOutputAsync(writer, output, "Session navigation is unavailable", token);
            await source.Lines.Writer.WriteAsync("/models current", token);
            await WaitForOutputAsync(writer, output, "Model selection is unavailable", token);
            await source.Lines.Writer.WriteAsync("/approval manual", token);
            await WaitForOutputAsync(writer, output, "Approval mode can only change while the session is idle", token);
            Assert.That(approval.IsCompleted, Is.False);
            Assert.That(host.Session.Amendments, Is.Empty);

            await source.Lines.Writer.WriteAsync("", token);
            Assert.That(await approval.WaitAsync(token), Is.False);
            Assert.That(host.Session.Amendments, Is.Empty);
        }
        finally
        {
            host.CancelRun();
            source.Lines.Writer.TryComplete();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task ImageApprovalCannotUseAnAnswerEnteredWhileTheCardIsStillBeingWritten()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        var token = deadline.Token;
        var presenting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var controls = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(line => controls.Writer.WriteAsync(line, token).AsTask());
        var prompt = router.ReadImageApprovalLineAsync(() => presenting.Task.WaitAsync(token), token).AsTask();

        await source.Lines.Writer.WriteAsync("yes", token);
        await source.Lines.Writer.WriteAsync("/work", token);
        Assert.That(await controls.Reader.ReadAsync(token), Is.EqualTo("/work"));
        presenting.SetResult();
        Assert.That(await prompt.WaitAsync(token), Is.Null);
    }

    [Test]
    public void ImageApprovalWithoutAReplyIsUnavailable()
    {
        using var source = new StringReader(string.Empty);
        using var router = new ChatInputRouter(source);
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.That(async () => await TinyHarness.Cli.Program.ConfirmImageObservationAsync(
                        ImageRequest("text"), router, output, false, false, deadline.Token),
                    Throws.TypeOf<ImageObservationApprovalUnavailableException>());
        Assert.That(output.ToString(), Does.Contain("[y/N]"));
    }

    private static ImageObservationApproval ImageRequest(string text) =>
        new(new ImageAssistanceModel("vision\x1b", "model"), "https://vision.invalid", ChatApiKind.ChatCompletions, false,
            text, [new(Guid.NewGuid(), new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 1, new string('0', 64), 1, 1),
                       new byte[] { 1 })]);

    [Test]
    public async Task ChatRoutesControlInputSeparatelyWhileAwaitingStdioLaunchConfirmation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(new ExclusiveInputReader(source));
        using var output = new StringWriter();
        var controls = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(async line => await controls.Writer.WriteAsync(line, token));
        var path = Path.GetFullPath("test-mcp.exe");
        var request = new McpStdioLaunchApprovalRequest("stdio", path, [], Path.GetDirectoryName(path)!, [],
                                                      "fixture-identity", "HostProcess", "none").CreatePrompt(null)!;
        var prompt = new ConsoleApprovalProvider(router, output, interactive : true).PromptAsync(request, token);

        await source.Lines.Writer.WriteAsync("/pause", token);
        Assert.That(await controls.Reader.ReadAsync(token), Is.EqualTo("/pause"));
        await source.Lines.Writer.WriteAsync("a", token);
        Assert.That(await controls.Reader.ReadAsync(token), Is.EqualTo("a"));
        Assert.That(prompt.IsCompleted, Is.False);
        await source.Lines.Writer.WriteAsync("yes", token);
        Assert.That((await prompt.WaitAsync(token)).Scope, Is.EqualTo(GrantScope.SingleOperation));
    }

    [TestCase("amend-resume")]
    [TestCase("amend-cancel")]
    [TestCase("approve-resume")]
    [TestCase("approve-readiness-changed")]
    [Platform("Win")]
    public async Task ChatStdioLaunchHonorsAmendmentPauseAndResume(string scenario)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        using var fixture = new McpStdioHostFixture();
        using var store = await V3TestSessionStore.CreateAsync();
        await fixture.SaveAsync(token);
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(new ExclusiveInputReader(source));
        using var cancellation = new ChatCancellation(false);
        using var output = new StringWriter();
        using var writer = TextWriter.Synchronized(output);
        var model = new McpStdioHostFixture.Model();
        var events = new ApprovalSink();
        var ready = true;
        using var host = CreateStdioHost(fixture, store, model, new ConsoleApprovalProvider(router, writer, interactive : true),
                                         events, _ => ValueTask.FromResult(Volatile.Read(ref ready)));
        using var console = new ChatSessionConsole(host, router, writer, cancellation);
        var running = console.RunAsync(token);
        try
        {
            await source.Lines.Writer.WriteAsync("initial request", token);
            await WaitForOutputAsync(writer, output, "  choice: ", token);
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            Assert.That(model.Requests, Is.Empty);
            await source.Lines.Writer.WriteAsync("/pause", token);
            await WaitForOutputAsync(writer, output, "Pause requested", token);

            var amendment = scenario.StartsWith("amend", StringComparison.Ordinal);
            await source.Lines.Writer.WriteAsync(amendment ? "a" : "yes", token);
            if (amendment) await WaitForOutputAsync(writer, output, "saved and queued", token);
            await events.Paused.Task.WaitAsync(token);
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            Assert.That(model.Requests, Is.Empty);

            if (scenario == "approve-readiness-changed") Volatile.Write(ref ready, false);
            var cancel = scenario == "amend-cancel";
            await source.Lines.Writer.WriteAsync(cancel ? "/cancel" : "/resume", token);
            if (scenario == "approve-resume")
            {
                await WaitForOutputAsync(writer, output, "confirms this one external call", token);
                Assert.That(File.Exists(fixture.StartupMarker), Is.True);
                await source.Lines.Writer.WriteAsync("yes", token);
            }

            await WaitForOutputAsync(writer, output, cancel ? "turn 1 finished: cancelled" : "turn 1 finished: completed", token);
            var run = host.Session.Turns.Single().Runs.Single();
            Assert.That(run.Result!.Status, Is.EqualTo(cancel ? AgentStatus.Cancelled : AgentStatus.Completed));
            Assert.That(run.Result.Budget!.LimitReason, Is.Null);
            Assert.That(File.Exists(fixture.StartupMarker), Is.EqualTo(scenario == "approve-resume"));
            Assert.That(model.Requests, Has.Count.EqualTo(cancel ? 0 : scenario == "approve-resume" ? 2 : 1));
            if (amendment)
            {
                var accepted = host.Session.Amendments.Single();
                Assert.That(accepted.Text, Is.EqualTo("a"));
                Assert.That(accepted.CanonicalMessageIndex.HasValue, Is.EqualTo(!cancel));
                var saved = await store.ReadAsync(host.Session.Id, token);
                Assert.That(saved!.Amendments.Single().CanonicalMessageIndex, Is.EqualTo(accepted.CanonicalMessageIndex));
                var displayed = await store.ReadHistoryItemsAsync(host.Session.Id, token);
                Assert.That(displayed.Where(item => item.Kind == SessionHistoryKind.User).Select(item => item.Text),
                            Is.EqualTo(new[] { "initial request", "a" }));
                if (!cancel)
                    Assert.That(model.Requests[0].Messages.Where(message => message.Role == ChatRole.User)
                                     .Select(message => message.Content), Is.EqualTo(new[] { "initial request", "a" }));
            }

            Assert.That(source.MaximumReaders, Is.EqualTo(1));
            source.Lines.Writer.TryComplete();
            Assert.That(await running.WaitAsync(token), Is.Zero);
        }
        finally
        {
            source.Lines.Writer.TryComplete();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public async Task WallClockBudgetCoversStartupApprovalAndTheModelWithOneDeadline(bool approveLaunch)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = limit.Token;
        using var fixture = new McpStdioHostFixture();
        using var store = await V3TestSessionStore.CreateAsync();
        await fixture.SaveAsync(token);
        var model = new WaitingModel();
        var approval = new StartupApproval();
        using var host = CreateStdioHost(fixture, store, model, approval, null, _ => ValueTask.FromResult(true), 4);
        var elapsed = Stopwatch.StartNew();
        var run = host.SubmitTurnAsync("initial request", token);
        try
        {
            await approval.Started.Task.WaitAsync(token);
            Assert.That(File.Exists(fixture.StartupMarker), Is.False);
            if (approveLaunch)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                approval.Reply.TrySetResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
                await model.Started.Task.WaitAsync(token);
                Assert.That(File.Exists(fixture.StartupMarker), Is.True);
            }

            var result = (await run.WaitAsync(token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.BudgetLimitReached), result.Error);
            Assert.That(result.Budget!.LimitReason, Is.EqualTo("wall-clock"));
            Assert.That(result.Budget.ModelRequests, Is.EqualTo(approveLaunch ? 1 : 0));
            Assert.That(result.Budget.ElapsedMilliseconds, Is.InRange(3_900, 5_500));
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5.5)));
            Assert.That(File.Exists(fixture.StartupMarker), Is.EqualTo(approveLaunch));
            var saved = await store.ReadAsync(host.Session.Id, token);
            Assert.That(saved!.Turns.Single().Runs.Single().Budget, Is.EqualTo(result.Budget));
        }
        finally
        {
            if (!run.IsCompleted)
            {
                host.CancelRun();
                await run.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private static ChatSessionHost CreateStdioHost(
        McpStdioHostFixture fixture, V3TestSessionStore store, IChatCompletionClient model, IApprovalProvider approval, IHostEventSink? events,
        Func<CancellationToken, ValueTask<bool>> readiness, int budgetSeconds = 0)
    {
        Assert.That(File.Exists(fixture.ProbePath), Is.True);
        var access = new WorkspaceAccessState(WorkspaceDirectoryIdentity.Capture(fixture.Workspace));
        access.SetReadOnly(false);
        var permissions = new PermissionEngine(fixture.Workspace, resourcePolicy : new TestResourcePolicy(fixture.Workspace));
        var provider = new McpToolProvider(permissions, access, new UserConfigMcpSettingsSource(fixture.ConfigPath));
        var options = new AgentOptions
        {
            Model                     = "offline-model",
            MaxAgentSteps             = 5,
            DefaultToolTimeoutSeconds = 15,
            Budget                    = new RunBudgetLimits { MaxWallClockSeconds = budgetSeconds }
        };
        return new ChatSessionHost(fixture.Workspace,
                                   new SessionModelIdentity(options.Model, McpStdioHostFixture.Endpoint, ChatApiKind.ChatCompletions),
                                   options, model, new ToolRegistry([]), "sys", permissions, approval, events,
                                   sessionWriterFactory : id => store.CreateWriter(id), mcpTools : provider)
        {
            EnsureMcpStdioSandboxReadyAsync = readiness
        };
    }

    private static async Task WaitForOutputAsync(
        TextWriter writer, StringWriter output, string expected, CancellationToken cancellationToken)
    {
        while (true)
        {
            lock (writer)
            {
                if (output.ToString().Contains(expected, StringComparison.Ordinal)) return;
            }

            await Task.Delay(20, cancellationToken);
        }
    }

    private sealed class StartupApproval : IApprovalProvider
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<ApprovalResolution> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            return await Reply.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class WaitingModel : IChatCompletionClient
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }
    }

    [Test]
    public async Task RealConsoleHostRoute_AppliesAmendmentDuringInlineApproval()
    {
        using var source       = new QueuedReader();
        using var router       = new ChatInputRouter(source);
        using var cancellation = new ChatCancellation(false);
        var       output       = new StringWriter();
        var       writer       = TextWriter.Synchronized(output);
        var       model        = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        model.Enqueue(FakeChatClient.Text("discussion only"));
        var tool   = new FakeTool("probe");
        var events = new ApprovalSink();
        using var host = new ChatSessionHost(Path.GetTempPath(),
                                             new SessionModelIdentity("test", "https://example.invalid",
                                                                      ChatApiKind.ChatCompletions),
                                             new AgentOptions
                                                 { Model = "test", MaxAgentSteps = 5, DefaultToolTimeoutSeconds = 30 },
                                             model,
                                             new ToolRegistry([tool]), "sys",
                                             new PermissionEngine(Path.GetTempPath(),
                                                                  resourcePolicy :
                                                                  new TestResourcePolicy(Path.GetTempPath())),
                                             new ConsoleApprovalProvider(router, writer, interactive : true), events);
        using var console = new ChatSessionConsole(host, router, writer, cancellation);
        var       running = console.RunAsync();
        await source.Lines.Writer.WriteAsync("initial request");
        await events.Approval.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await source.Lines.Writer.WriteAsync("only discuss; do not change files");
        await events.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        source.Lines.Writer.TryComplete();
        Assert.That(await running.WaitAsync(TimeSpan.FromSeconds(5)), Is.Zero);
        Assert.That(host.Session.Turns.Count, Is.EqualTo(1));
        Assert.That(host.Session.Turns.Single().Runs.Single().Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(host.Session.Amendments.Single().CanonicalMessageIndex, Is.Not.Null);
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(source.MaximumReaders, Is.EqualTo(1));
        Assert.That(output.ToString(), Does.Contain("saved and queued").And.Contain("turn 1 finished: completed"));
    }

    [TestCase("a")]
    [TestCase("t")]
    [TestCase("turn")]
    public async Task RoutesControlsAndNaturalAmendmentsSeparatelyFromApprovalReplies(string reply)
    {
        using var source  = new QueuedReader();
        using var router  = new ChatInputRouter(source);
        var       initial = router.ReadLineAsync(default).AsTask();
        await source.Lines.Writer.WriteAsync("first request");
        Assert.That(await initial, Is.EqualTo("first request"));
        var routed = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(line =>
        {
            routed.Writer.TryWrite(line);
            return Task.CompletedTask;
        });
        var approval = router.ReadLineAsync(default).AsTask();
        await source.Lines.Writer.WriteAsync("/pause");
        await source.Lines.Writer.WriteAsync("preserve the public API");
        Assert.That(await routed.Reader.ReadAsync(), Is.EqualTo("/pause"));
        Assert.That(await routed.Reader.ReadAsync(), Is.EqualTo("preserve the public API"));
        Assert.That(approval.IsCompleted, Is.False);
        await source.Lines.Writer.WriteAsync(reply);
        Assert.That(await approval.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(reply));
        Assert.That(routed.Reader.TryRead(out _), Is.False);
        Assert.That(source.MaximumReaders, Is.EqualTo(1));
    }

    [Test]
    public async Task CancelledPrompt_DoesNotReuseItsReplyAsApprovalForTheNextRun()
    {
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        using var cancel = new CancellationTokenSource();
        var       routed = Channel.CreateUnbounded<string?>();
        router.SetActiveHandler(line =>
        {
            routed.Writer.TryWrite(line);
            return Task.CompletedTask;
        });
        var oldPrompt = router.ReadLineAsync(cancel.Token).AsTask();
        cancel.Cancel();
        await TestAssert.ThrowsAsync<TaskCanceledException>(() => oldPrompt);
        await source.Lines.Writer.WriteAsync("a");
        Assert.That(await routed.Reader.ReadAsync(), Is.EqualTo("a"));
        var nextPrompt = router.ReadLineAsync(default).AsTask();
        Assert.That(nextPrompt.IsCompleted, Is.False);
        await source.Lines.Writer.WriteAsync("d");
        Assert.That(await nextPrompt, Is.EqualTo("d"));
        Assert.That(source.MaximumReaders, Is.EqualTo(1));
    }

    [Test]
    public async Task Eof_DeliversCancellationControlAndEndsPrompt()
    {
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        var       eof    = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.SetActiveHandler(line =>
        {
            if (line is null) eof.TrySetResult();
            return Task.CompletedTask;
        });
        var prompt = router.ReadLineAsync(default).AsTask();
        source.Lines.Writer.TryComplete();
        Assert.That(await prompt, Is.Null);
        await eof.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task RejectsConcurrentPromptConsumers()
    {
        using var source = new QueuedReader();
        using var router = new ChatInputRouter(source);
        using var cancel = new CancellationTokenSource();
        var       first  = router.ReadLineAsync(cancel.Token).AsTask();
        await TestAssert.ThrowsAsync<InvalidOperationException>(() => router.ReadLineAsync(default).AsTask());
        cancel.Cancel();
        await TestAssert.ThrowsAsync<TaskCanceledException>(() => first);
    }

    private sealed class QueuedReader : TextReader
    {
        private  int             _readers;
        internal Channel<string> Lines          { get; } = Channel.CreateUnbounded<string>();
        internal int             MaximumReaders { get; private set; }

        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var readers = Interlocked.Increment(ref _readers);
            MaximumReaders = Math.Max(MaximumReaders, readers);
            try
            {
                return await Lines.Reader.WaitToReadAsync(cancellationToken)
                    ? await Lines.Reader.ReadAsync(cancellationToken)
                    : null;
            }
            finally
            {
                Interlocked.Decrement(ref _readers);
            }
        }
    }

    private sealed class ApprovalSink : IHostEventSink
    {
        internal TaskCompletionSource Approval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken)
        {
            if (value.Kind == HostEventKind.ApprovalRequested) Approval.TrySetResult();
            if (value.Kind == HostEventKind.RunFinished) Finished.TrySetResult();
            if (value is { Kind: HostEventKind.RunControlChanged, Payload: "paused" }) Paused.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
