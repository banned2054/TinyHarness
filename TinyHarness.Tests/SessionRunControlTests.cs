using TinyHarness.Tests.SessionStorage.R6;
using TinyHarness.Core.Services.Persistence.ContentStore;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class SessionRunControlTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    private static readonly SessionModelIdentity Identity =
        new("test", "https://example.invalid", ChatApiKind.ChatCompletions);

    private static AgentOptions Options => new() { Model = "test", MaxAgentSteps = 20, DefaultToolTimeoutSeconds = 30 };

    private static ChatSessionHost Host(IChatCompletionClient model, ITool? tool = null, IHostEventSink? sink = null,
                                        V3TestSessionStore? directory = null, IApprovalProvider? approver = null,
                                        IReadOnlyDictionary<string, string>? secrets = null) =>
        new(Path.GetTempPath(), Identity, Options, model, new ToolRegistry(tool is null ? [] : [tool]), "sys",
            directory is null && approver is null ? null : new PermissionEngine(Path.GetTempPath(), resourcePolicy : new TestResourcePolicy(Path.GetTempPath())), approver ?? (directory is null ? null : V3TestSessionStore.AllowAllApprover), sink,
            sessionWriterFactory : directory is null ? null : id => directory.CreateWriter(id, secrets),
            knownSecrets : secrets);

    [TestCase(false)]
    [TestCase(true)]
    public async Task Pause_BetweenToolsWaitsWithoutInterruptingThePreviousTool(bool cancel)
    {
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCalls("probe", 2, "batch"));
        model.Enqueue(FakeChatClient.Text("done"));
        var              tool   = new FakeTool("probe");
        var              paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ChatSessionHost? host   = null;
        var sink = new CallbackSink(async value =>
        {
            if (value.Kind == HostEventKind.ToolFinished && tool.ExecuteCount == 1) host!.RequestPause();
            if (value.Kind == HostEventKind.RunControlChanged && value.Payload as string == "paused")
                paused.TrySetResult();
            await Task.CompletedTask;
        });
        using (host = Host(model, tool, sink))
        {
            var running = host.SubmitTurnAsync("go", default);
            await paused.Task.WaitAsync(TestTimeout);
            Assert.That(tool.ExecuteCount, Is.EqualTo(1));
            Assert.That(running.IsCompleted, Is.False);
            if (cancel) host.CancelRun();
            else host.ResumeRun();
            var result = (await running.WaitAsync(TestTimeout)).Result!;
            Assert.That(result.Status, Is.EqualTo(cancel ? AgentStatus.Cancelled : AgentStatus.Completed));
            Assert.That(tool.ExecuteCount, Is.EqualTo(cancel ? 1 : 2));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(host.RequestPause(), Is.False);
        }
    }

    [Test]
    public async Task AmendmentDuringModel_DefersWholeOldRoundAndPersistsExactUserSource()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       script = new FakeChatClient();
        script.Enqueue(FakeChatClient.ToolCalls("probe", 3, "old"));
        script.Enqueue(FakeChatClient.Text("new answer"));
        var          model  = new GateModel(script);
        var          tool   = new FakeTool("probe");
        const string secret = "synthetic-secret-m15";
        using var host = Host(model, tool, directory : store,
                              secrets : new Dictionary<string, string> { ["KEY"] = secret });
        var running = host.SubmitTurnAsync("initial", default);
        await model.Entered.Task.WaitAsync(TestTimeout);
        var accepted = await host.QueueAmendmentAsync($"only discuss {secret}", default);
        Assert.That(accepted.CanonicalMessageIndex, Is.Null);
        Assert.That(accepted.DisplayText, Is.EqualTo($"only discuss {secret}"));
        model.Release.TrySetResult();
        var result = (await running.WaitAsync(TestTimeout)).Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(result.ToolCalls!.All(call => call.State == ToolCallExecutionState.KnownNotStarted), Is.True);
        Assert.That(script.RequestLog[1].Messages[^1].Content, Is.EqualTo(accepted.Text));
        Assert.DoesNotThrow(() => ChatHistoryInvariants.EnsureCompleteToolGroups(script.RequestLog[1].Messages));
        var snapshot = (await store.ReadAsync(host.Session.Id, default))!;
        Assert.That(snapshot.Amendments.Single().CanonicalMessageIndex, Is.Not.Null);
        var restored = SessionResume.Restore(snapshot, Path.GetTempPath(), Identity, "sys");
        Assert.That(restored.Session.Amendments.Single().Text, Is.EqualTo(accepted.Text));
        Assert.That(restored.Context.Messages.Select(message => message.Content), Does.Contain(accepted.Text));
        var history = await store.ReadHistoryItemsAsync(host.Session.Id, default);
        Assert.That(history.Where(item => item.Kind == "user").Select(item => item.Text),
                    Does.Contain(accepted.DisplayText));
        Assert.That(history.Any(item => item.Text == $"only discuss {secret}"), Is.True);
        Assert.That(script.Requests, Is.EqualTo(2));
        Assert.That(host.PersistenceWarning, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MultimodalAmendment_RestoresOnlyAppliedImagesInCanonicalOrder(bool apply)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var script = new FakeChatClient();
        script.Enqueue(FakeChatClient.Text("initial answer"));
        script.Enqueue(FakeChatClient.Text("follow-up answer"));
        var model = new GateModel(script);
        using var host = Host(model, directory: store);
        var token = TestContext.CurrentContext.CancellationToken;
        await host.ChangeModelAsync(new SessionModelBinding(Identity, model, null, null, ownsClient: false)
        {
            SupportsImageInput = true
        }, token);
        var running = host.SubmitTurnAsync("initial question", token);
        await model.Entered.Task.WaitAsync(TestTimeout, token);
        var input = MultimodalWireTests.SingleImageInput();
        var queued = await host.QueueAmendmentAsync(input, token);
        var before = (await store.ReadAsync(host.Session.Id, token))!;
        Assert.That(before.Amendments.Single().CanonicalMessageIndex, Is.Null);
        Assert.That(before.Conversation!.Messages.Any(message => message.ImageInputId == input.Input.Id), Is.False);
        if (apply) model.Release.TrySetResult();
        else host.CancelRun();
        var run = await running.WaitAsync(TestTimeout, token);
        Assert.That(run.Result?.Status, Is.EqualTo(apply ? AgentStatus.Completed : AgentStatus.Cancelled), run.Result?.Error);

        var stored = (await store.ReadAsync(host.Session.Id, token))!;
        var amendment = stored.Amendments.Single();
        Assert.That(amendment.Id, Is.EqualTo(queued.Id));
        Assert.That(amendment.CanonicalMessageIndex.HasValue, Is.EqualTo(apply));
        Assert.That(amendment.ImageInput?.Input.Id, Is.EqualTo(input.Input.Id));
        Assert.That(stored.Conversation!.Messages.Count(message => message.ImageInputId == input.Input.Id),
                    Is.EqualTo(apply ? 1 : 0));
        var history = await store.ReadHistoryItemsAsync(host.Session.Id, token);
        Assert.That(history.Where(item => item.Kind == "user").Select(item => item.Text),
                    Is.EqualTo(new[] { "initial question", "[图1]" }));
        Assert.That(script.RequestLog.Count(request => request.UserContent is { Count: > 0 }), Is.EqualTo(apply ? 1 : 0));
    }

    [TestCase("pause")]
    [TestCase("amendment")]
    [TestCase("cancel")]
    public async Task ImageRead_RechecksRunControlBeforeDispatch(string change)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("done"));
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var sink = new CallbackSink(value =>
        {
            if (value.Kind == HostEventKind.RunControlChanged && Equals(value.Payload, "paused")) paused.TrySetResult();
            return Task.CompletedTask;
        });
        using var host = new ChatSessionHost(workspace.Root, Identity, Options with { MaxAgentSteps = 1 }, model,
                                             new ToolRegistry([]), "sys", events: sink,
                                             sessionWriterFactory: id => store.CreateWriter(id))
        {
            BeforeImageReadForTests = async (_, cancellation) =>
            {
                if (Interlocked.Increment(ref reads) != 1) return;
                read.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
        };
        await EnableImagesAsync(host, model, token);
        var running = host.SubmitTurnAsync(MultimodalWireTests.SingleImageInput(), token);
        try
        {
            await read.Task.WaitAsync(TestTimeout, token);
            if (change == "pause") Assert.That(host.RequestPause(), Is.True);
            if (change == "amendment") await host.QueueAmendmentAsync("updated while loading the image", token);
            if (change == "cancel") Assert.That(host.CancelRun(), Is.True);
            release.TrySetResult();
            if (change == "pause")
            {
                await paused.Task.WaitAsync(TestTimeout, token);
                Assert.That(model.RequestLog, Is.Empty);
                Assert.That(host.ResumeRun(), Is.True);
            }

            var result = (await running.WaitAsync(TestTimeout, token)).Result!;
            if (change == "cancel")
            {
                Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
                Assert.That(model.RequestLog, Is.Empty);
                Assert.That(reads, Is.EqualTo(1));
                return;
            }

            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
            Assert.That(result.Steps, Is.EqualTo(1));
            Assert.That(reads, Is.EqualTo(2));
            var request = TestAssert.Single(model.RequestLog);
            Assert.That(request.UserContent, Has.Count.EqualTo(1));
            Assert.That(request.Messages[^1].Content,
                        Is.EqualTo(change == "amendment" ? "updated while loading the image" : "[图1]"));
        }
        finally
        {
            release.TrySetResult();
            if (!running.IsCompleted) host.CancelRun();
            await running.WaitAsync(TestTimeout);
        }
    }

    [Test]
    public async Task ImageRead_UnknownAmendmentCommitStopsWritesAndModelDispatch()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new FakeChatClient();
        SessionContentStoreWriter writer = null!;
        using var host = new ChatSessionHost(workspace.Root, Identity, Options, model, new ToolRegistry([]), "sys",
                                             sessionWriterFactory: id => writer = FaultWriter(store, id, "after-flush",
                "event_kind = 'run-amendment'",
                () => throw new IOException("indeterminate amendment append")))
        {
            BeforeImageReadForTests = async (_, cancellation) =>
            {
                read.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            }
        };
        await EnableImagesAsync(host, model, token);
        var input = MultimodalWireTests.SingleImageInput();
        var running = host.SubmitTurnAsync(input, token);
        try
        {
            await read.Task.WaitAsync(TestTimeout, token);
            var sequence = writer.CommitSequence;
            const string amendment = "possibly committed, never sent";
            await TestAssert.ThrowsAsync<SessionContentStoreException>(() => host.QueueAmendmentAsync(amendment, token));
            Assert.That(writer.IsHealthy, Is.False);
            var length = new FileInfo(writer.SnapshotPath).Length;
            release.TrySetResult();

            var result = (await running.WaitAsync(TestTimeout, token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Error, Does.Contain("journal is unhealthy"));
            Assert.That(host.PersistenceWarning, Does.Contain("indeterminate amendment append"));
            Assert.That(model.RequestLog, Is.Empty);
            Assert.That(writer.CommitSequence, Is.EqualTo(sequence));
            Assert.That(new FileInfo(writer.SnapshotPath).Length, Is.EqualTo(length));
            await TestAssert.ThrowsAsync<InvalidOperationException>(() => host.SubmitTurnAsync("continue", token));

            var snapshot = (await store.ReadAsync(host.Session.Id, token))!;
            var recovered = TestAssert.Single(snapshot.Amendments);
            Assert.That(recovered.Text, Is.EqualTo(amendment));
            Assert.That(recovered.CanonicalMessageIndex, Is.Null);
            Assert.That(snapshot.Conversation!.Messages.Any(message => message.Content == amendment), Is.False);
        }
        finally
        {
            release.TrySetResult();
            if (!running.IsCompleted) host.CancelRun();
            await running.WaitAsync(TestTimeout);
        }
    }

    [TestCase("after-line")]
    [TestCase("after-flush")]
    public async Task UnknownAmendmentDuringToolStart_NeverEntersOrdinaryTool(string faultPhase)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        var tool = new FakeTool("probe");
        var sink = new CallbackSink(async value =>
        {
            if (value.Kind != HostEventKind.ToolStarted) return;
            started.TrySetResult();
            await releaseStart.Task.WaitAsync(token);
        });
        SessionContentStoreWriter writer = null!;
        using var host = new ChatSessionHost(workspace.Root, Identity, Options, model, new ToolRegistry([tool]), "sys",
            new PermissionEngine(workspace.Root, resourcePolicy : new TestResourcePolicy(workspace.Root)),
            V3TestSessionStore.AllowAllApprover,
                                             events: sink, sessionWriterFactory: id => writer = FaultWriter(store, id, faultPhase,
                "event_kind = 'run-amendment'",
                () =>
            {
                writing.TrySetResult();
                releaseWrite.Task.WaitAsync(TestTimeout, token).GetAwaiter().GetResult();
                throw new IOException("indeterminate amendment during tool dispatch");
            }));
        var run = host.SubmitTurnAsync("initial", token);
        Task<RunAmendment>? enqueue = null;
        try
        {
            await started.Task.WaitAsync(TestTimeout, token);
            var queued = Task.Run(() => host.QueueAmendmentAsync("only discuss", token), token);
            enqueue = queued;
            await writing.Task.WaitAsync(TestTimeout, token);
            var sequence = writer.CommitSequence;
            releaseStart.TrySetResult();
            releaseWrite.TrySetResult();
            await TestAssert.ThrowsAsync<SessionContentStoreException>(() => queued);
            var result = (await run.WaitAsync(TestTimeout, token)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Error, Does.Contain("journal is unhealthy"));
            Assert.That(result.PersistenceWarning, Does.Contain("indeterminate amendment during tool dispatch"));
            Assert.That(TestAssert.Single(result.ToolCalls!).State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(tool.ExecuteCount, Is.Zero);
            Assert.That(model.Requests, Is.EqualTo(1));
            Assert.That(writer.IsHealthy, Is.False);
            Assert.That(writer.CommitSequence, Is.EqualTo(sequence));
        }
        finally
        {
            releaseStart.TrySetResult();
            releaseWrite.TrySetResult();
            if (!run.IsCompleted) host.CancelRun();
            await run.WaitAsync(TestTimeout);
            if (enqueue is not null)
                try { await enqueue.WaitAsync(TestTimeout); }
                catch (SessionContentStoreException) { }
        }
    }

    [Test]
    public async Task ImageAmendment_DiscoveryUsesInitialInputBudgetBeforePersisting()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("initial answer"));
        var originals = MultimodalWireTests.LargeImageBytes();
        var first = MultimodalWireTests.TwoLargeImages(originals);
        var extra = MultimodalWireTests.TwoLargeImages(originals);
        var discovery = new GatedDiscovery(fail: false);
        using var host = new ChatSessionHost(workspace.Root, Identity, Options, model, new ToolRegistry([]), "sys",
                    new PermissionEngine(workspace.Root, resourcePolicy: new TestResourcePolicy(workspace.Root)),
                    mcpTools: discovery, sessionWriterFactory: id => store.CreateWriter(id));
        await EnableImagesAsync(host, model, token);
        var running = host.SubmitTurnAsync(first, token);
        try
        {
            await discovery.Entered.Task.WaitAsync(TestTimeout, token);
            var error = await TestAssert.ThrowsAsync<InvalidDataException>(() => host.QueueAmendmentAsync(extra, token));
            Assert.That(error.Message, Does.Contain("encoded image limit"));
            Assert.That(extra.Input.Attachments.Any(image => File.Exists(OriginalPath(store.Root, host.Session.Id, image.Id))),
                        Is.False);
        }
        finally
        {
            discovery.Release.TrySetResult();
            await running.WaitAsync(TestTimeout);
        }

        Assert.That((await running).Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(host.Session.Amendments, Is.Empty);
        Assert.That(model.Requests, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ImageAdmission_CountsKnownToolOrPermissionCostBeforeSaving(bool permissionCost)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var context = new ContextOptions { ContextWindowTokens = 1000, ReservedOutputTokens = 32 };
        var options = Options with { Context = context };
        var permissions = new PermissionEngine(workspace.Root, resourcePolicy: new TestResourcePolicy(workspace.Root));
        if (permissionCost) permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var tools = new ToolRegistry(permissionCost ? [] : [new FakeTool("large-schema", new string('s', 1600))]);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("text answer"));
        using var host = new ChatSessionHost(workspace.Root, Identity, options, model, tools, "sys", permissions,
                                             sessionWriterFactory: id => store.CreateWriter(id));
        await EnableImagesAsync(host, model, token, context);
        var input = ImageWithLongText(1380);

        var rejection = await TestAssert.ThrowsAsync<InvalidDataException>(() => host.SubmitTurnAsync(input, token));

        Assert.That(rejection.Message, Does.Contain("exceed the model window"));
        Assert.That(host.Session.Turns, Is.Empty);
        Assert.That(model.RequestLog, Is.Empty);
        Assert.That(input.Input.Attachments.Any(image => File.Exists(OriginalPath(store.Root, host.Session.Id, image.Id))),
                    Is.False);
        var continued = await host.SubmitTurnAsync("short text", token);
        Assert.That(continued.Result?.Status, Is.EqualTo(AgentStatus.Completed), continued.Result?.Error);
    }

    [TestCase("initial-over-budget")]
    [TestCase("legacy-log")]
    [TestCase("initial-over-budget-with-amendment")]
    [TestCase("only-combined-over-budget")]
    public async Task ImageRejectedAfterDiscovery_OnlyOmitsAnIndependentlyOversizedInitialInput(string scenario)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var context = new ContextOptions { ContextWindowTokens = 2400, ReservedOutputTokens = 32 };
        var options = Options with { Context = context };
        var initialOverBudget = scenario != "only-combined-over-budget";
        var queueAmendment = scenario is "initial-over-budget-with-amendment" or "only-combined-over-budget";
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("first image delivered"));
        model.Enqueue(FakeChatClient.Text("continued in the same host"));
        var discovery = new GatedDiscovery(fail: false, tools: [new FakeTool("large-schema", new string('s', 5600))],
                                            gateRequest: 2);
        var accepted = MultimodalWireTests.SingleImageInput();
        var initial = ImageWithLongText(initialOverBudget ? 3600 : 160);
        var initialText = initial.Input.ValidateAndGetText();
        var amendment = MultimodalWireTests.SingleImageInput();
        var permissions = new PermissionEngine(workspace.Root, resourcePolicy: new TestResourcePolicy(workspace.Root));
        string id;
        using (var host = new ChatSessionHost(workspace.Root, Identity, options, model, new ToolRegistry([]), "sys", permissions,
                                             mcpTools: discovery, sessionWriterFactory: sessionId => store.CreateWriter(sessionId)))
        {
            id = host.Session.Id;
            await EnableImagesAsync(host, model, token, context);
            Assert.That((await host.SubmitTurnAsync(accepted, token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            var running = host.SubmitTurnAsync(initial, token);
            SessionRun failedRun;
            try
            {
                await discovery.Entered.Task.WaitAsync(TestTimeout, token);
                if (queueAmendment) await host.QueueAmendmentAsync(amendment, token);
            }
            finally
            {
                discovery.Release.TrySetResult();
                failedRun = await running.WaitAsync(TestTimeout, token);
            }

            var failed = failedRun.Result!;
            Assert.That(failed.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(failed.Error, Does.Contain("the model window"));
            AssertRejection(failed.Budget);
            Assert.That(model.Requests, Is.EqualTo(1));
            var continued = await host.SubmitTurnAsync("continue with text", token);
            Assert.That(continued.Result?.Status, Is.EqualTo(AgentStatus.Completed), continued.Result?.Error);
            AssertProjectedHistory(model.RequestLog[^1]);
        }

        using var writer = await store.ResumeAsync(id, null, token);
        var snapshot = await store.ReadAsync(id, token);
        AssertRejection(snapshot.Turns[1].Runs[0].Budget);
        Assert.That(snapshot.Conversation!.Messages.Any(message => message.ImageInputId == initial.Input.Id), Is.True);
        Assert.That(snapshot.Conversation.Messages.Any(message => message.ImageInputId == amendment.Input.Id), Is.False);
        var history = await store.ReadHistoryItemsAsync(id, token);
        Assert.That(history.Any(item => item.ImageInput?.Id == initial.Input.Id && item.Text == initialText), Is.True);
        if (queueAmendment)
        {
            var savedAmendment = TestAssert.Single(snapshot.Amendments);
            Assert.That(savedAmendment.ImageInput?.Input.Id, Is.EqualTo(amendment.Input.Id));
            Assert.That(savedAmendment.CanonicalMessageIndex, Is.Null);
            Assert.That(history.Any(item => item.ImageInput?.Id == amendment.Input.Id), Is.True);
        }
        if (scenario == "legacy-log")
        {
            var turns = snapshot.Turns.ToArray();
            var failed = turns[1].Runs[0];
            turns[1] = turns[1] with { Runs = [failed with { Budget = failed.Budget! with { UndispatchedImageInputIds = null } }] };
            snapshot = snapshot with { Turns = turns };
        }
        var restored = SessionResume.Restore(snapshot, workspace.Root, Identity, "sys");
        var resumedModel = new FakeChatClient();
        resumedModel.Enqueue(FakeChatClient.Text("resumed"));
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, options, resumedModel,
                                                new ToolRegistry([]), "sys", permissions, sessionWriter: writer, mcpTools: discovery);
        await EnableImagesAsync(resumed, resumedModel, token, context);
        var resumedRun = await resumed.SubmitTurnAsync("text after reopening", token);
        Assert.That(resumedRun.Result?.Status, Is.EqualTo(AgentStatus.Completed), resumedRun.Result?.Error);
        AssertProjectedHistory(TestAssert.Single(resumedModel.RequestLog));

        void AssertRejection(RunBudgetSnapshot? budget)
        {
            Assert.That(budget, Is.Not.Null);
            if (initialOverBudget)
                Assert.That(budget!.UndispatchedImageInputIds, Is.EqualTo(new[] { initial.Input.Id }));
            else
                Assert.That(budget!.UndispatchedImageInputIds, Is.Null);
        }

        void AssertProjectedHistory(ChatCompletionRequest request)
        {
            Assert.That(request.Messages.Any(message => message.Content.Contains(initialText, StringComparison.Ordinal)),
                        Is.EqualTo(!initialOverBudget));
            Assert.That(request.Messages.Where(message => message.ImageInput is not null)
                               .Select(message => message.ImageInput!.Input.Id), Is.EqualTo(new[] { accepted.Input.Id }));
        }
    }

    private static PreparedUserImageInput ImageWithLongText(int length)
    {
        var image = MultimodalWireTests.SingleImageInput();
        var text = UserInputPart.FromText(new string('u', length));
        return image with { Input = image.Input with { Parts = [text, .. image.Input.Parts] } };
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ImageAmendment_ImpossibleBudgetNeverAddsCanonicalInput(bool beforeDispatch)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("first answer"));
        model.Enqueue(FakeChatClient.Text("second answer"));
        model.Enqueue(FakeChatClient.Text("continued"));
        var gatedModel = new GateModel(model, gateRequest: 2);
        IChatCompletionClient client = beforeDispatch ? model : gatedModel;
        var originals = MultimodalWireTests.LargeImageBytes();
        var first = MultimodalWireTests.TwoLargeImages(originals);
        var amendment = MultimodalWireTests.TwoLargeImages(originals);
        using var host = new ChatSessionHost(workspace.Root, Identity, Options, client, new ToolRegistry([]), "sys",
                                             sessionWriterFactory: id => store.CreateWriter(id));
        await EnableImagesAsync(host, client, token);
        Assert.That((await host.SubmitTurnAsync(first, token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));

        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (beforeDispatch)
            host.BeforeImageReadForTests = async (_, cancellation) =>
            {
                read.TrySetResult();
                await release.Task.WaitAsync(cancellation);
            };
        var running = host.SubmitTurnAsync("next question", token);
        try
        {
            await (beforeDispatch ? read.Task : gatedModel.Entered.Task).WaitAsync(TestTimeout, token);
            RunAmendment? queued = null;
            if (beforeDispatch)
            {
                var rejection = await TestAssert.ThrowsAsync<InvalidDataException>(() => host.QueueAmendmentAsync(amendment, token));
                Assert.That(rejection.Message, Does.Contain("encoded image limit"));
            }
            else
            {
                queued = await host.QueueAmendmentAsync(amendment, token);
            }

            release.TrySetResult();
            gatedModel.Release.TrySetResult();
            var result = (await running.WaitAsync(TestTimeout, token)).Result!;
            Assert.That(result.Status, Is.EqualTo(beforeDispatch ? AgentStatus.Completed : AgentStatus.Failed), result.Error);
            if (!beforeDispatch) Assert.That(result.Error, Does.Contain("encoded image limit"));
            Assert.That(model.Requests, Is.EqualTo(2));
            Assert.That(host.PersistenceWarning, Is.Null);

            var snapshot = (await store.ReadAsync(host.Session.Id, token))!;
            if (queued is null) Assert.That(snapshot.Amendments, Is.Empty);
            else
            {
                var saved = TestAssert.Single(snapshot.Amendments);
                Assert.That(saved.Id, Is.EqualTo(queued.Id));
                Assert.That(saved.CanonicalMessageIndex, Is.Null);
            }
            Assert.That(snapshot.Conversation!.Messages.Any(message => message.ImageInputId == amendment.Input.Id), Is.False);
            var history = await store.ReadHistoryItemsAsync(host.Session.Id, token);
            Assert.That(history.Any(item => item.ImageInput?.Id == amendment.Input.Id), Is.EqualTo(!beforeDispatch));
            Assert.That(amendment.Input.Attachments.All(image =>
                File.Exists(OriginalPath(store.Root, host.Session.Id, image.Id)) == !beforeDispatch), Is.True);

            host.BeforeImageReadForTests = null;
            var continued = await host.SubmitTurnAsync("continue in text", token);
            Assert.That(continued.Result?.Status, Is.EqualTo(AgentStatus.Completed), continued.Result?.Error);
        }
        finally
        {
            release.TrySetResult();
            gatedModel.Release.TrySetResult();
            if (!running.IsCompleted) host.CancelRun();
            await running.WaitAsync(TestTimeout);
        }
    }

    [TestCase(false, null)]
    [TestCase(true, null)]
    [TestCase(true, "early-amendment")]
    [TestCase(true, "recorder")]
    public async Task ImageTurn_StartupFailureKeepsAcceptedInputsInLiveAndPagedHistory(bool queueEarly, string? fault)
    {
        using var temp = new TestTempDir();
        var workspace = temp.CreateDirectory("workspace");
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        var discovery = new GatedDiscovery(fail: fault != "recorder");
        var live = new List<SessionHistoryItem>();
        var sink = new CallbackSink(value =>
        {
            if (value.Payload is SessionHistoryItem { Kind: SessionHistoryKind.User } item) live.Add(item);
            return Task.CompletedTask;
        });
        var initial = MultimodalWireTests.SingleImageInput();
        var amendment = MultimodalWireTests.SingleImageInput();
        var secondAmendment = MultimodalWireTests.SingleImageInput();
        IReadOnlyList<SessionHistoryItem> provisional = [];
        string id;
        string runId;
        using (var host = new ChatSessionHost(workspace, Identity, Options, model, new ToolRegistry([]), "sys",
                   new PermissionEngine(workspace, resourcePolicy: new TestResourcePolicy(workspace)), events: sink,
                   mcpTools: discovery, sessionWriterFactory: sessionId => FaultWriter(store, sessionId, "after-flush",
                fault switch
                {
                    "early-amendment" => "event_kind = 'run-amendment'",
                    "recorder" => "EXISTS (SELECT 1 FROM protocol_message WHERE session_id = $id AND created_commit_pos = $pos AND image_input_id IS NOT NULL)",
                    _ => "0"
                },
                () => throw new IOException("injected startup error after flush"))))
        {
            id = host.Session.Id;
            await EnableImagesAsync(host, model, token);
            var running = host.SubmitTurnAsync(initial, token);
            SessionRun run;
            try
            {
                await discovery.Entered.Task.WaitAsync(TestTimeout, token);
                if (fault == "early-amendment")
                    await TestAssert.ThrowsAsync<SessionContentStoreException>(() => host.QueueAmendmentAsync(amendment, token));
                else if (queueEarly)
                    await host.QueueAmendmentAsync(amendment, token);
                if (fault == "recorder") await host.QueueAmendmentAsync(secondAmendment, token);
                if (fault is null)
                    provisional = await store.ReadHistoryItemsAsync(id, token);
            }
            finally
            {
                discovery.Release.TrySetResult();
                run = await running.WaitAsync(TestTimeout, token);
            }
            runId = run.Id;
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            if (fault != "recorder") Assert.That(run.Result?.Error, Does.Contain("discovery failed"));
        }

        var expected = new List<Guid> { initial.Input.Id };
        if (queueEarly) expected.Add(amendment.Input.Id);
        if (fault == "recorder") expected.Add(secondAmendment.Input.Id);
        var reader = await SessionHistoryCatalog.OpenContentAsync(store.Database, id, token);
        var first = await reader.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 1,
                                                                         SessionHistoryPagingLimits.MaxPageBytes), token);
        for (var index = 1; index < expected.Count; index++)
        {
            Assert.That(first.HasEarlier, Is.True);
            var previous = new HistoryWindowRequest(HistoryWindowDirection.Earlier, first.DisplayPositions.Single(),
                                                    1, SessionHistoryPagingLimits.MaxPageBytes);
            first = await reader.ReadWindowAsync(previous, token);
        }
        Assert.That(first.HasEarlier, Is.False);
        Assert.That(first.Items.Single().ImageInput?.Id, Is.EqualTo(initial.Input.Id));
        Assert.That(first.Items.Single().RunId, Is.EqualTo(runId));
        var paged = new List<SessionHistoryItem>(first.Items);
        (long, int)? cursor = first.HasLater ? first.DisplayPositions.Single() : null;
        for (var index = 1; index < expected.Count; index++)
        {
            Assert.That(cursor, Is.Not.Null);
            var page = await reader.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Later, cursor, 1,
                                                                              SessionHistoryPagingLimits.MaxPageBytes), token);
            paged.Add(page.Items.Single());
            cursor = page.HasLater ? page.DisplayPositions.Single() : null;
        }
        Assert.That(cursor, Is.Null);
        Assert.That(paged.Select(item => item.ImageInput?.Id), Is.EqualTo(expected));
        if (fault is null)
        {
            Assert.That(live.Select(item => item.Id), Is.EqualTo(paged.Select(item => item.Id)));
            Assert.That(provisional.Select(item => item.Id), Is.EqualTo(paged.Select(item => item.Id)));
        }

        var snapshot = (await store.ReadAsync(id, token))!;
        Assert.That(snapshot.Amendments, Has.Count.EqualTo(expected.Count - 1));
        Assert.That(snapshot.Amendments.All(item => item.CanonicalMessageIndex is null), Is.True);
        var canonicalImages = snapshot.Conversation!.Messages.Where(message => message.ImageInputId.HasValue)
                                      .Select(message => message.ImageInputId!.Value);
        Assert.That(canonicalImages, Is.EqualTo(fault == "recorder" ? new[] { initial.Input.Id } : Array.Empty<Guid>()));
        Assert.That(model.Requests, Is.Zero);
    }

    [Test]
    public async Task ImageTurn_ProjectInstructionsFailBeforeRecorderStillPublishesInitialInput()
    {
        using var workspace = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync();
        workspace.CreateDirectory("AGENTS.md");
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        var live = new List<SessionHistoryItem>();
        var sink = new CallbackSink(value =>
        {
            if (value.Payload is SessionHistoryItem { Kind: SessionHistoryKind.User } item) live.Add(item);
            return Task.CompletedTask;
        });
        using var host = new ChatSessionHost(workspace.Root, Identity, Options, model, new ToolRegistry([]), "sys",
                                             events: sink, instructionLoader: new ProjectInstructionLoader(workspace.Workspace),
                                             sessionWriterFactory: id => store.CreateWriter(id));
        await EnableImagesAsync(host, model, token);
        var input = MultimodalWireTests.SingleImageInput();
        var run = await host.SubmitTurnAsync(input, token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.Result?.Error, Does.Contain("AGENTS.md"));
        Assert.That(model.Requests, Is.Zero);
        var item = live.Single();
        Assert.That(item.ImageInput?.Id, Is.EqualTo(input.Input.Id));
        var history = await store.ReadHistoryItemsAsync(host.Session.Id, token);
        Assert.That(history.Single().Id, Is.EqualTo(item.Id));
    }

    [TestCase("after-line")]
    [TestCase("after-flush")]
    public async Task ImageTurn_UncertainFirstCommitReopensByInputIdWithoutDispatchOrRetry(string failurePhase)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        var model = new FakeChatClient();
        var input = MultimodalWireTests.SingleImageInput();
        SessionContentStoreWriter writer = null!;
        string id;
        using (var host = new ChatSessionHost(Path.GetTempPath(), Identity, Options, model, new ToolRegistry([]), "sys",
                   sessionWriterFactory: sessionId => writer = FaultWriter(store, sessionId, failurePhase,
                "EXISTS (SELECT 1 FROM session_image_input WHERE session_id = $id AND created_commit_pos = $pos)",
                () => throw new IOException("injected initial image write failure"))))
        {
            id = host.Session.Id;
            await EnableImagesAsync(host, model, token);
            var sequence = writer.CommitSequence;
            await TestAssert.ThrowsAsync<SessionContentStoreException>(() => host.SubmitTurnAsync(input, token));
            Assert.That(writer.IsHealthy, Is.EqualTo(failurePhase == "after-line"));
            Assert.That(writer.CommitSequence, Is.EqualTo(sequence));
            Assert.That(host.Session.Turns, Is.Empty);
            Assert.That(File.Exists(OriginalPath(store.Root, id, input.Input.Attachments[0].Id)), Is.EqualTo(failurePhase == "after-flush"));
        }

        using var reopened = await store.ResumeAsync(id, null, token);
        var snapshot = await store.ReadAsync(id, token);
        if (failurePhase == "after-line")
        {
            Assert.That(snapshot.Turns, Is.Empty);
            Assert.That(model.Requests, Is.Zero);
            return;
        }
        var persistedTurn = snapshot.Turns.Single();
        var history = await store.ReadHistoryItemsAsync(id, token);
        var item = history.Single();
        Assert.That(item.ImageInput?.Id, Is.EqualTo(input.Input.Id));
        Assert.That(item.TurnId, Is.EqualTo(persistedTurn.Id));
        Assert.That(item.RunId, Is.EqualTo(persistedTurn.Runs.Single().Id));
        Assert.That(snapshot.Conversation!.Messages.All(message => message.ImageInputId is null), Is.True);
        Assert.That(await reopened.ReadImageAsync(input.Input.Attachments[0], token),
                    Is.EqualTo(input.Originals[input.Input.Attachments[0].Id].ToArray()));

        var restored = SessionResume.Restore(snapshot, Path.GetTempPath(), Identity, "sys");
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options, model,
                                                new ToolRegistry([]), "sys", sessionWriter: reopened);
        await EnableImagesAsync(resumed, model, token);
        var duplicate = await TestAssert.ThrowsAsync<InvalidOperationException>(() => resumed.SubmitTurnAsync(input, token));
        Assert.That(duplicate.Message, Does.Contain("已经保存"));
        Assert.That(resumed.Session.Turns, Has.Count.EqualTo(1));
        Assert.That(model.Requests, Is.Zero);
    }

    [TestCase("before-write", false)]
    [TestCase("after-line", false)]
    [TestCase("after-flush", true)]
    public async Task ImageAmendment_WriteFaultOnlyRollsBackNewOriginalsWhenUncommitted(
        string failurePhase, bool mayHaveCommitted)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        var script = new FakeChatClient();
        var model = new GateModel(script);
        var initial = MultimodalWireTests.SingleImageInput();
        var fresh = MultimodalWireTests.SingleImageInput();
        var existing = initial.Input.Attachments[0];
        var added = fresh.Input.Attachments[0] with { Number = 2 };
        var amendment = fresh with
        {
            Input = fresh.Input with
            {
                Parts = [UserInputPart.FromImage(existing.Id), UserInputPart.FromImage(added.Id)],
                Attachments = [existing, added]
            },
            Originals = fresh.Originals.Add(existing.Id, initial.Originals[existing.Id])
        };
        SessionContentStoreWriter writer = null!;
        string id;
        using (var host = new ChatSessionHost(Path.GetTempPath(), Identity, Options, model, new ToolRegistry([]), "sys",
                   sessionWriterFactory: sessionId => writer = FaultWriter(store, sessionId, failurePhase,
                "event_kind = 'run-amendment'",
                () => throw new IOException("injected image amendment write failure"))))
        {
            id = host.Session.Id;
            await EnableImagesAsync(host, model, token);
            var running = host.SubmitTurnAsync(initial, token);
            try
            {
                await model.Entered.Task.WaitAsync(TestTimeout, token);
                var sequence = writer.CommitSequence;
                await TestAssert.ThrowsAsync<SessionContentStoreException>(() => host.QueueAmendmentAsync(amendment, token));
                Assert.That(writer.IsHealthy, Is.False);
                Assert.That(writer.CommitSequence, Is.EqualTo(sequence));
                Assert.That(host.Session.Amendments, Is.Empty);
                Assert.That(File.Exists(OriginalPath(store.Root, id, existing.Id)), Is.True);
                Assert.That(File.Exists(OriginalPath(store.Root, id, added.Id)), Is.EqualTo(mayHaveCommitted));
            }
            finally
            {
                host.CancelRun();
                await running.WaitAsync(TestTimeout, token);
            }
        }

        using var reopened = await store.ResumeAsync(id, null, token);
        var snapshot = await store.ReadAsync(id, token);
        Assert.That(snapshot.Amendments, Has.Count.EqualTo(mayHaveCommitted ? 1 : 0));
        Assert.That(snapshot.Amendments.All(item => item.CanonicalMessageIndex is null), Is.True);
        Assert.That(snapshot.Conversation!.Messages.Any(message => message.ImageInputId == amendment.Input.Id), Is.False);
        var history = await store.ReadHistoryItemsAsync(id, token);
        var acceptedIds = history.Where(item => item.Kind == SessionHistoryKind.User).Select(item => item.ImageInput?.Id);
        var expected = mayHaveCommitted ? new[] { initial.Input.Id, amendment.Input.Id } : new[] { initial.Input.Id };
        Assert.That(acceptedIds, Is.EqualTo(expected));
        Assert.That(script.Requests, Is.Zero);
    }

    private static Task EnableImagesAsync(ChatSessionHost host, IChatCompletionClient model, CancellationToken token,
                                          ContextOptions? context = null) =>
        host.ChangeModelAsync(new SessionModelBinding(Identity, model, context, null, ownsClient: false)
        {
            SupportsImageInput = true
        }, token);

    private static string OriginalPath(string store, string sessionId, Guid attachmentId) =>
        Path.Combine(store, SessionContentAttachmentStore.GetCanonicalRelativePath(sessionId, attachmentId.ToString("N")));

    /// <summary>
    ///     <para>按事务内事实注入故障。after-line 在提交前回滚，after-flush 在提交后丢失回执。</para>
    ///     <para>Injects faults by transaction facts. Roll back before commit or lose the receipt after commit.</para>
    /// </summary>
    private static SessionContentStoreWriter FaultWriter(
        V3TestSessionStore store, string id, string phase, string condition, Action fail)
    {
        var writer = store.CreateRawWriter(id);
        var matched = false;
        writer.BeforeCommitFaultHook = (connection, transaction) =>
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT EXISTS(SELECT 1 FROM commit_batch c LEFT JOIN session_control_event USING(session_id, commit_position)
                              WHERE c.session_id = $id AND c.commit_position = $pos AND ({condition}))
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$pos", writer.CommitSequence + 1);
            matched = (long)command.ExecuteScalar()! == 1;
            if (matched && phase is "before-write" or "after-line") fail();
        };
        writer.AfterCommitUncertainHook = () =>
        {
            if (matched && phase == "after-flush") fail();
        };
        return writer;
    }

    [Test]
    public async Task AmendmentAfterFirstTool_PreservesConfirmedFactAndDefersTheRest()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var       model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCalls("probe", 3, "batch"));
        model.Enqueue(FakeChatClient.Text("replanned"));
        var              tool = new FakeTool("probe");
        ChatSessionHost? host = null;
        var sink = new CallbackSink(async value =>
        {
            if (value.Kind == HostEventKind.ToolFinished && tool.ExecuteCount == 1)
                await host!.QueueAmendmentAsync("stop further changes", default);
        });
        using (host = Host(model, tool, sink, store))
        {
            var result = (await host.SubmitTurnAsync("go", default)).Result!;
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
            Assert.That(tool.ExecuteCount, Is.EqualTo(1));
            Assert.That(result.ToolCalls!.Select(call => call.State), Is.EqualTo(new[]
            {
                ToolCallExecutionState.ConfirmedResult, ToolCallExecutionState.KnownNotStarted,
                ToolCallExecutionState.KnownNotStarted
            }));
            Assert.That(host.InspectionPending, Is.False);
            var snapshot = (await store.ReadAsync(host.Session.Id, default))!;
            Assert.That(snapshot.Turns.Single().Runs.Single().ToolCalls!.Count, Is.EqualTo(3));
            Assert.That(snapshot.Amendments.Single().CanonicalMessageIndex, Is.Not.Null);
            Assert.That(host.PersistenceWarning, Is.Null);
        }
    }

    [Test]
    public async Task AmendmentDuringApproval_InterruptsWaitingApprovalWithoutAllowingTheTool()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var       model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        model.Enqueue(FakeChatClient.Text("discussion"));
        var       approver = new BlockingApprover();
        var       tool     = new FakeTool("probe");
        using var host     = Host(model, tool, directory : store, approver : approver);
        var       running  = host.SubmitTurnAsync("go", default);
        await approver.Entered.Task.WaitAsync(TestTimeout);
        await host.QueueAmendmentAsync("do not modify", default);
        var result = (await running.WaitAsync(TestTimeout)).Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(host.PersistenceWarning, Is.Null);
        Assert.That((await store.ReadAsync(host.Session.Id, default))!.Amendments.Count,
                    Is.EqualTo(1));
    }

    [Test]
    public async Task Amendment_ClearsRunScopedAllowsBeforeReplanning()
    {
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("probe", "{}", "old"));
        model.Enqueue(FakeChatClient.ToolCall("probe", "{}", "new"));
        model.Enqueue(FakeChatClient.Text("done"));
        var              approver = new CountingApprover();
        var              tool     = new FakeTool("probe");
        ChatSessionHost? host     = null;
        var              added    = false;
        var sink = new CallbackSink(async value =>
        {
            if (!added && value.Kind == HostEventKind.ApprovalResolved)
            {
                added = true;
                await host!.QueueAmendmentAsync("replan with the new requirement", default);
            }
        });
        using (host = Host(model, tool, sink, approver : approver))
        {
            Assert.That((await host.SubmitTurnAsync("go", default)).Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(approver.Calls, Is.EqualTo(2));
            Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Queue_IsBoundedAndUnappliedInputsRemainInspectableAfterCancellation()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       script = new FakeChatClient();
        var       model  = new GateModel(script);
        string    id;
        using (var host = Host(model, directory : store))
        {
            id = host.Session.Id;
            var running = host.SubmitTurnAsync("go", default);
            await model.Entered.Task.WaitAsync(TestTimeout);
            for (var index = 0; index < 32; index++) await host.QueueAmendmentAsync($"amendment {index}", default);
            await TestAssert.ThrowsAsync<InvalidOperationException>(() => host.QueueAmendmentAsync("one too many",
                                                                             default));
            host.CancelRun();
            Assert.That((await running.WaitAsync(TestTimeout)).Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
        }

        var snapshot = (await store.ReadAsync(id, default))!;
        Assert.That(snapshot.Amendments.Count, Is.EqualTo(32));
        Assert.That(snapshot.Amendments.All(item => item.CanonicalMessageIndex is null), Is.True);
        var restored = SessionResume.Restore(snapshot, Path.GetTempPath(), Identity, "sys");
        Assert.That(restored.Context.Messages.Count, Is.EqualTo(2));
        using var restoredHost = new ChatSessionHost(restored.Session, restored.Context, Options, new FakeChatClient(),
                                                     new ToolRegistry([]), "sys");
        Assert.That(restoredHost.PauseRequested, Is.False);
        Assert.That(restoredHost.CancelRun(), Is.False);
    }

    [Test]
    public async Task FailedAmendmentCommit_StopsBeforeFurtherModelRequestsOrTools()
    {
        using var store  = await V3TestSessionStore.CreateAsync();
        var       script = new FakeChatClient();
        script.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        var model = new GateModel(script);
        var tool  = new FakeTool("probe");
        using var host = new ChatSessionHost(Path.GetTempPath(), Identity, Options, model, new ToolRegistry([tool]),
                                             "sys",
                                             sessionWriterFactory : id => FaultWriter(store, id, "before-write",
                "event_kind = 'run-amendment' AND json_type(payload_json, '$.canonicalMessageIndex') = 'integer'",
                () => throw new IOException("injected amendment application failure")));
        var running = host.SubmitTurnAsync("go", default);
        await model.Entered.Task.WaitAsync(TestTimeout);
        await host.QueueAmendmentAsync("only discuss", default);
        model.Release.TrySetResult();
        var result = (await running.WaitAsync(TestTimeout)).Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(host.PersistenceWarning, Is.Not.Null);
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(script.Requests, Is.EqualTo(1));
        var snapshot = (await store.ReadAsync(host.Session.Id, default))!;
        Assert.That(snapshot.Amendments.Single().CanonicalMessageIndex, Is.Null);
        Assert.That(snapshot.Conversation!.Messages.Select(message => message.Content),
                    Does.Not.Contain("only discuss"));
    }

    private sealed class CallbackSink(Func<HostEvent, Task> action) : IHostEventSink
    {
        public async ValueTask PublishAsync(HostEvent value, CancellationToken cancellationToken) =>
            await action(value);
    }

    private sealed class GatedDiscovery(bool fail, IReadOnlyList<ITool>? tools = null, int gateRequest = 1)
        : ISessionMcpToolProvider, ISessionMcpToolSet
    {
        private int _requests;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IReadOnlyList<ITool> Tools => tools ?? [];

        public async Task<ISessionMcpToolSet> CreateAsync(
            SessionMcpToolRequest request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requests) == gateRequest)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            if (fail) throw new InvalidOperationException("injected discovery failed");
            return this;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Test]
    public Task SameBatchSharedAttachment_ReopensBothInputs() =>
        VerifySharedAttachmentAsync(sameBatch : true, changeOwner : false);

    [TestCase(true)]
    [TestCase(false)]
    public Task SharedAttachment_RejectsLaterOwner(bool sameBatch) =>
        VerifySharedAttachmentAsync(sameBatch, changeOwner : true);

    private static async Task VerifySharedAttachmentAsync(bool sameBatch, bool changeOwner)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("ok"));
        using var host = Host(model, directory : store);
        await host.SubmitTurnAsync("start", default);
        var turn = host.Session.Turns.Single();
        var images = MultimodalWireTests.SingleImageInput();
        var inputs = new[] { images.Input, images.Input with { Id = Guid.NewGuid() } };
        var records = new List<SessionLogRecord>();
        foreach (var input in inputs)
        {
            var id = Guid.NewGuid().ToString("N");
            var fact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn.Id, id, 0, input);
            var amendment = new RunAmendment
            {
                Id = id, TurnId = turn.Id, RunId = turn.Runs.Single().Id, ImageInputId = input.Id,
                Text = fact.ValidateAndGetText(), DisplayText = "image"
            };
            records.Add(fact.ToRecord());
            records.Add(new SessionLogRecord("", "run-amendment",
                JsonSerializer.SerializeToElement(amendment, SessionLogJsonContext.Default.RunAmendment)));
        }
        var sessionId = host.Session.Id;
        host.Dispose();
        using (var writer = await store.ResumeAsync(sessionId))
        {
            await writer.SaveImagesAsync(images, default);
            if (sameBatch)
                await writer.AppendRecordsAsync(records, default);
            else
                foreach (var pair in records.Chunk(2))
                    await writer.AppendRecordsAsync(pair, default);
        }
        var snapshot = await store.ReadAsync(sessionId);
        Assert.That(snapshot.Amendments.Select(a => a.ImageInput!.Input.Id), Is.EqualTo(inputs.Select(i => i.Id)));
        Assert.That(snapshot.Amendments.All(a => a.ImageInput!.Input.Attachments.Single() == images.Input.Attachments.Single()), Is.True);
        Assert.That((await store.ReadHistoryItemsAsync(sessionId)).Count(i => i.ImageInput is not null), Is.EqualTo(2));
        if (!changeOwner) return;

        using (var connection = await store.OpenConnectionAsync())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE session_attachment SET input_id=$later
                WHERE session_id=$sid AND attachment_id=$aid AND input_id=$first
                """;
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$aid", images.Input.Attachments.Single().Id.ToString("N"));
            command.Parameters.AddWithValue("$first", inputs[0].Id.ToString("N"));
            command.Parameters.AddWithValue("$later", inputs[1].Id.ToString("N"));
            Assert.That(command.ExecuteNonQuery(), Is.EqualTo(1));
        }
        var error = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => store.ReadAsync(sessionId));
        Assert.That(error.Category, Is.EqualTo(SessionContentErrorCategory.AttachmentMissingOrDamaged));
    }

    [TestCase("DiskFull", true)]
    [TestCase("IoFailure", true)]
    [TestCase("CancelledBeforeExecution", false)]
    [TestCase("Unclassified", false)]
    public async Task AmendmentFailure_StopsDispatchOnlyForStorageErrors(string category, bool stop)
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var script = new FakeChatClient();
        script.Enqueue(FakeChatClient.ToolCall("probe", "{}"));
        script.Enqueue(FakeChatClient.Text("done"));
        var model = new GateModel(script);
        var tool = new FakeTool("probe");
        SessionContentStoreWriter writer = null!;
        Exception fault = category switch
        {
            "DiskFull" => new Microsoft.Data.Sqlite.SqliteException("full", 13),
            "IoFailure" => new IOException("write failed"),
            "CancelledBeforeExecution" => new OperationCanceledException(),
            _ => new InvalidOperationException("invalid amendment")
        };
        var root = Path.GetTempPath();
        using var host = new ChatSessionHost(root, Identity, Options, model, new ToolRegistry([tool]), "sys",
            new PermissionEngine(root, resourcePolicy : new TestResourcePolicy(root)), V3TestSessionStore.AllowAllApprover,
            sessionWriterFactory : id => writer = FaultWriter(store, id, "after-line", "event_kind='run-amendment'", () => throw fault));
        var running = host.SubmitTurnAsync("start", default);
        await model.Entered.Task.WaitAsync(TestTimeout);
        try
        {
            if (category == "Unclassified")
            {
                var original = await TestAssert.ThrowsAsync<InvalidOperationException>(() => host.QueueAmendmentAsync("change", default));
                Assert.That(original, Is.SameAs(fault));
            }
            else
            {
                var error = await TestAssert.ThrowsAsync<SessionContentStoreException>(() => host.QueueAmendmentAsync("change", default));
                Assert.That(error.Category.ToString(), Is.EqualTo(category));
            }
            Assert.That(writer.IsHealthy, Is.EqualTo(!stop));
        }
        finally
        {
            model.Release.TrySetResult();
        }
        var run = await running.WaitAsync(TestTimeout);
        Assert.That(tool.ExecuteCount, Is.EqualTo(stop ? 0 : 1));
        Assert.That(run.Result!.Status, Is.EqualTo(stop ? AgentStatus.Failed : AgentStatus.Completed));
    }

    private sealed class GateModel(IChatCompletionClient inner, int gateRequest = 1) : IChatCompletionClient
    {
        private int _requests;
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _requests) == gateRequest)
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }

            await foreach (var item in inner.CompleteAsync(request, cancellationToken)) yield return item;
        }
    }

    private sealed class BlockingApprover : IApprovalProvider
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return ApprovalResolution.Denied("denied by test");
        }
    }

    private sealed class CountingApprover : IApprovalProvider
    {
        internal int Calls { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(ApprovalResolution.Granted(GrantScope.Turn));
        }
    }
}
