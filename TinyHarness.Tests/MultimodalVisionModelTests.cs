using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalVisionModelTests
{
    private const string SystemText = "main-system-trace";
    private const string MainModel = "text-only";
    private const string VisionKey = "local-vision-test-credential";
    private static readonly SessionModelIdentity MainIdentity =
        new(MainModel, "http://127.0.0.1/v1", ChatApiKind.ChatCompletions);
    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task V01_OnDemand_PublishesWithoutWorkItemsAndPairsResult(ChatApiKind api)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var references = References(image);
        EnqueueObservation(vision, api, references[2]);
        var main = new FakeChatClient();
        EnqueueTool(main, [references[2]], "Where is the button?", "inspect-live");
        main.Enqueue(FakeChatClient.Text("Bottom right."));
        using var host = CreateHost(store, workspace, main);
        host.CreateImageClientForTests = vision.CreateClient;
        var confirmations = new List<ImageObservationApproval>();
        host.ConfigureImageAssistance(Config(vision.BaseUrl, api), (request, _) =>
        {
            confirmations.Add(request);
            return Task.FromResult(true);
        }, new TestCredentials());
        var run = await host.SubmitTurnAsync(image, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        Assert.That(main.Requests, Is.EqualTo(2));
        Assert.That(main.RequestLog[0].Tools!.Select(tool => tool.Name), Is.EqualTo(new[] { "inspect_media" }));
        Assert.That(main.RequestLog.All(request => request.UserContent is null), Is.True);
        Assert.That(main.RequestLog[0].Messages.Last().Content, Does.Contain(references[2]));
        var result = main.RequestLog[1].Messages.Single(message => message.Role == ChatRole.Tool);
        Assert.That(result.ToolCallId, Is.EqualTo("inspect-live"));
        Assert.That(result.Content, Does.Contain("Completed"));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(vision.Requests[0], Does.Not.Contain(SystemText).And.Not.Contain(references[0]));
        Assert.That(TestAssert.Single(confirmations).Images[0].Attachment.Id, Is.EqualTo(image.Input.Attachments[2].Id));
        Assert.That(run.Result!.Budget!.ModelRequests, Is.EqualTo(3));
        Assert.That(run.Result.Budget.ToolExecutions, Is.EqualTo(1));
        var saved = await store.ReadAsync(host.Session.Id, Token);
        Assert.That(saved.ImageObservations.Select(observation => observation.Status),
                    Is.EqualTo(new[] { ImageObservationStatus.Unread, ImageObservationStatus.Completed }));
    }

    [TestCase(null)]
    [TestCase("owner")]
    [TestCase("body")]
    public async Task V02_PreRead_IsSavedBeforeMainRequestAndRestoresWithoutDispatch(string? tamper)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var references = References(image);
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, references);
        var main = new FakeChatClient();
        main.Enqueue(FakeChatClient.Text("Read confirmed."));
        string id;
        using (var host = CreateHost(store, workspace, main))
        {
            host.CreateImageClientForTests = vision.CreateClient;
            id = host.Session.Id;
            host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: ImageAssistanceTiming.PreRead), Yes,
                                          new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            Assert.That(run.Result!.Budget!.ModelRequests, Is.EqualTo(2));
        }

        var sent = TestAssert.Single(main.RequestLog);
        Assert.That(sent.Messages.Last().Content, Does.Contain("Auxiliary image observation").And.Contain("observed"));
        Assert.That(sent.Messages.All(message => message.ToolCalls is null && message.Role != ChatRole.Tool), Is.True);
        var stored = await store.ReadAsync(id, Token);
        var restored = SessionResume.Restore(stored, workspace.Root, MainIdentity, SystemText);
        Assert.That(stored.ImageObservations.All(observation => observation.ToolCallId is null), Is.True);
        Assert.That(restored.Context.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Completed));
        Assert.That(restored.Context.Messages.Last(message => message.Role == ChatRole.User).Content,
                    Is.EqualTo(image.Input.ValidateAndGetText()));
        if (tamper is not null)
        {
            await using var connection = await store.OpenConnectionAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT sql FROM sqlite_schema WHERE name='trg_content_blob_no_update'";
            var trigger = (string)(await command.ExecuteScalarAsync(Token))!;
            command.CommandText = """
                DROP TRIGGER trg_content_blob_no_update;
                UPDATE content_blob
                SET source_owner_id = CASE WHEN $mode='owner' THEN 'turn:other' ELSE source_owner_id END,
                    body_text = CASE WHEN $mode='body' THEN replace(body_text, 'e', 'X') ELSE body_text END
                WHERE session_id=$id AND content_id=(SELECT user_input_content_id FROM session_turn WHERE session_id=$id)
                """;
            command.Parameters.AddWithValue("$mode", tamper);
            command.Parameters.AddWithValue("$id", id);
            Assert.That(await command.ExecuteNonQueryAsync(Token), Is.EqualTo(1));
            command.CommandText = trigger;
            await command.ExecuteNonQueryAsync(Token);
            var error = await Assert.ThrowsAsync<SessionContentStoreException>(() => store.ReadHistoryItemsAsync(id, Token));
            Assert.That(error!.Category, Is.EqualTo(SessionContentErrorCategory.DataCorruption));
            return;
        }
        var items = await store.ReadHistoryItemsAsync(id, Token);
        Assert.That(items.Count(item => item.ImageInput?.Id == image.Input.Id), Is.EqualTo(1));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(main.Requests, Is.EqualTo(1));
    }

    [Test]
    public async Task V02_PreReadOfAmendmentWaitsForCanonicalApplication()
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, References(image));
        var scripted = new FakeChatClient();
        scripted.Enqueue(FakeChatClient.Text("First response."));
        scripted.Enqueue(FakeChatClient.Text("Observed."));
        var main = new GatedMain(scripted);
        using var host = new ChatSessionHost(workspace.Root, MainIdentity, Options(), main,
                                             new ToolRegistry([]), SystemText,
                                             sessionWriterFactory: id => store.CreateWriter(id),
                                             permissions: new PermissionEngine(workspace.Root));
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: ImageAssistanceTiming.PreRead), (_, _) =>
        {
            Assert.That(host.Session.Amendments.Single().CanonicalMessageIndex, Is.Not.Null);
            return Task.FromResult(true);
        }, new TestCredentials());
        var run = host.SubmitTurnAsync("Start", Token);
        try
        {
            Assert.That(await Task.WhenAny(main.Entered.Task, run).WaitAsync(Token), Is.SameAs(main.Entered.Task));
            var queued = await host.QueueAmendmentAsync(image, Token);
            Assert.That(queued.CanonicalMessageIndex, Is.Null);
            Assert.That(vision.Requests, Is.Empty);
        }
        finally
        {
            main.Release.TrySetResult();
        }
        var result = (await run).Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(scripted.RequestLog, Has.Count.EqualTo(2));
        Assert.That(scripted.RequestLog[1].Messages.Last().Content, Does.Contain("Auxiliary image observation"));
    }

    [Test]
    public async Task V01_WireDuplicateArgumentsDoNotReachAssistantHistoryOrVision()
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        using var receiver = new VisionReceiver();
        var image = CreateImages();
        var raw = $$"""{"attachments":["{{References(image)[0]}}"],"question":"one","question":"two"}""";
        receiver.EnqueueRaw(WireCall(raw));
        using var model = (MicrosoftAiChatClient)receiver.CreateClient(
            new UserProfile { Endpoint = receiver.BaseUrl }, new UserProfileModel { Id = MainModel });
        using var host = new ChatSessionHost(workspace.Root, MainIdentity, Options(), model,
                                             new ToolRegistry([]), SystemText,
                                             sessionWriterFactory: id => store.CreateWriter(id),
                                             permissions: new PermissionEngine(workspace.Root));
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl), Yes, new TestCredentials());
        var run = await host.SubmitTurnAsync(image, Token);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed), run.Result?.Error);
        Assert.That(run.Result?.Error, Does.Contain("Duplicate inspect_media argument."));
        Assert.That(vision.Requests, Is.Empty);
        var saved = await store.ReadAsync(host.Session.Id, Token);
        Assert.That(saved.Conversation!.Messages.All(message => message.ToolCalls is null), Is.True);
    }

    [Test]
    public async Task V03_UsesOnlySelectedImagesAndReusesAcrossRestoreUntilQuestionChanges()
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var references = References(image);
        var selected = new[] { references[2], references[0] };
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, selected);
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, selected);
        var main = new FakeChatClient();
        main.Enqueue(FakeChatClient.Text("unrelated prior assistant text"));
        main.Enqueue(FakeChatClient.Text("Images remain available."));
        workspace.WriteFile("layout.cs", "layout-source-sentinel");
        main.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"layout.cs"}""", "source-read"));
        EnqueueTool(main, selected, "Compare the layout.", "first");
        main.Enqueue(FakeChatClient.Text("Compared."));
        string id;
        var resources = new ResourceAccessPolicy(workspace.Root);
        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace, resourcePolicy: resources)]);
        using (var host = CreateHost(store, workspace, main, localTools: tools, resources: resources))
        {
            host.CreateImageClientForTests = vision.CreateClient;
            await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, Token);
            host.ConfigureImageAssistance(Config(vision.BaseUrl), Yes, new TestCredentials());
            await host.SubmitTurnAsync("unrelated historical user text", Token);
            await host.SubmitTurnAsync(image, Token);
            var run = await host.SubmitTurnAsync("follow up", Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            id = host.Session.Id;
        }

        var persisted = await store.ReadAsync(id, Token);
        var restored = SessionResume.Restore(persisted, workspace.Root, MainIdentity, SystemText);
        var followUp = new FakeChatClient();
        EnqueueTool(followUp, selected, "Compare the layout.", "reused");
        EnqueueTool(followUp, selected, "Read the version number.", "new-question");
        followUp.Enqueue(FakeChatClient.Text("Done."));
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), followUp,
                                               new ToolRegistry([]), SystemText, new PermissionEngine(workspace.Root),
                                               sessionWriter: await store.ResumeAsync(id, null, Token));
        resumed.CreateImageClientForTests = vision.CreateClient;
        resumed.ConfigureImageAssistance(Config(vision.BaseUrl), Yes, new TestCredentials());
        var followUpRun = await resumed.SubmitTurnAsync("follow up", Token);
        Assert.That(followUpRun.Result?.Status, Is.EqualTo(AgentStatus.Completed), followUpRun.Result?.Error);
        Assert.That(vision.Requests, Has.Count.EqualTo(2));
        Assert.That(MainToolResult(followUp, "reused"), Does.Contain("\"reused\":true"));
        Assert.That(MainToolResult(followUp, "new-question"), Does.Contain("\"reused\":false"));
        using var wire = JsonDocument.Parse(vision.Requests[0]);
        var attachments = wire.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray()
                              .Where(part => part.GetProperty("type").GetString() == "image_url")
                              .Select(part => part.GetProperty("image_url").GetProperty("url").GetString()!)
                              .Select(data => SHA256.HashData(Convert.FromBase64String(data[(data.IndexOf(',') + 1)..])))
                              .Select(Convert.ToHexStringLower).ToArray();
        Assert.That(attachments, Is.EqualTo(new[] { image.Input.Attachments[2].Sha256, image.Input.Attachments[0].Sha256 }));
        Assert.That(MainToolResult(main, "source-read"), Does.Contain("layout-source-sentinel"));
        Assert.That(vision.Requests[0], Does.Not.Contain(references[1]).And.Not.Contain("unrelated").And.Not.Contain(SystemText)
                                           .And.Not.Contain("layout-source-sentinel"));
        Assert.That(vision.Requests[1], Does.Contain("Read the version number."));
    }

    [TestCase("rejected", 2, 0, "Rejected")]
    [TestCase("unavailable", 2, 0, "NotDispatched")]
    [TestCase("cancelled", 1, 0, "NotDispatched")]
    [TestCase("timed-out", 1, 1, "Unknown")]
    [TestCase("forgot", 1, 0, "Unread")]
    [TestCase("budget", 1, 0, "NotDispatched")]
    public async Task V04_ObservationFailuresHaveExplicitStatusAndBoundedCalls(
        string scenario, int mainCalls, int visionCalls, string status)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var image = CreateImages();
        var main = new FakeChatClient();
        if (scenario != "forgot")
            EnqueueTool(main, [References(image)[0]], "What is shown?", "status-call");
        main.Enqueue(FakeChatClient.Text("Done."));
        vision.EnqueueTimeout();
        var events = new RecordingEvents();
        using var host = CreateHost(store, workspace, main, scenario == "budget" ? 1 : 16, events);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl), (_, _) =>
        {
            if (scenario == "cancelled") cancel.Cancel();
            if (scenario == "unavailable")
                throw new ImageObservationApprovalUnavailableException("The complete image approval is unavailable in this host.");
            return Task.FromResult(scenario != "rejected");
        }, new TestCredentials());
        var run = await host.SubmitTurnAsync(image, cancel.Token);

        Assert.That(main.Requests, Is.EqualTo(mainCalls), run.Result?.Error);
        Assert.That(vision.Requests, Has.Count.EqualTo(visionCalls));
        var saved = await store.ReadAsync(host.Session.Id, Token);
        Assert.That(saved.ImageObservations.Last().Status.ToString(),
                    Is.EqualTo(status));
        Assert.That(events.Updates[0].InputId, Is.EqualTo(image.Input.Id));
        Assert.That(events.Updates[0].Status, Is.EqualTo(ImageObservationStatus.Unread));
        Assert.That(events.Updates.Last().Status.ToString(), Is.EqualTo(status));
        if (scenario == "budget") Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.BudgetLimitReached));
        if (scenario is "cancelled" or "budget")
        {
            if (scenario == "cancelled") Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result!.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(saved.Turns.Single().Runs.Single().ToolCalls!.Single().State, Is.EqualTo("KnownNotStarted"));
            Assert.That(SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText).Session.PendingInspectionReason, Is.Null);
        }
        if (scenario == "unavailable")
            Assert.That(saved.ImageObservations.Last().Output, Does.Contain("complete image approval is unavailable"));
        if (scenario == "timed-out")
        {
            Assert.That(saved.Turns.Single().Runs.Single().ToolCalls!.Single().State, Is.EqualTo("UnknownResult"));
            Assert.That(SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText).Session.PendingInspectionReason,
                        Is.Not.Null);
        }
        if (scenario == "forgot")
        {
            var restored = SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText);
            Assert.That(TestAssert.Single(restored.Context.ImageObservations).Status, Is.EqualTo(ImageObservationStatus.Unread));
            main.Enqueue(FakeChatClient.Text("Pure-text follow-up."));
            var next = await host.SubmitTurnAsync("just text", Token);
            Assert.That(next.Result?.Status, Is.EqualTo(AgentStatus.Completed), next.Result?.Error);
            Assert.That(vision.Requests, Is.Empty);
            Assert.That(events.Updates, Has.Count.EqualTo(1));
        }
    }

    [TestCase(ImageAssistanceTiming.OnDemand, VisionKey)]
    [TestCase(ImageAssistanceTiming.PreRead, VisionKey)]
    [TestCase(ImageAssistanceTiming.OnDemand, "other-registered-synthetic-key")]
    [TestCase(ImageAssistanceTiming.PreRead, "other-registered-synthetic-key")]
    public async Task AuxiliaryCredentialEchoIsWithheldBeforeForwardingAndJournal(ImageAssistanceTiming timing, string secret)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var references = References(image);
        var output = string.Join('\n', references.Select(reference => $"{reference} observed: {secret}"));
        vision.EnqueueRaw(MicrosoftAiChatClientTests.CompleteTextSse(output));
        var main = new FakeChatClient();
        if (timing == ImageAssistanceTiming.OnDemand) EnqueueTool(main, [references[0]], "What is shown?", "echo");
        main.Enqueue(FakeChatClient.Text("Done."));
        var known = new Dictionary<string, string> { ["other"] = "other-registered-synthetic-key" };
        string id;
        SessionRun run;
        using (var host = CreateHost(store, workspace, main, knownSecrets: known))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), Yes, new TestCredentials());
            run = await host.SubmitTurnAsync(image, Token);
        }

        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(main.Requests, Is.EqualTo(timing == ImageAssistanceTiming.OnDemand ? 2 : 0), run.Result?.Error);
        if (timing == ImageAssistanceTiming.OnDemand)
            Assert.That(MainToolResult(main, "echo"), Does.Contain("withheld").And.Not.Contain(secret));
        Assert.That(string.Join("\n", await store.ReadRowsAsync(id, Token)), Does.Not.Contain(secret));
        var saved = await store.ReadAsync(id, Token);
        var restored = SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText);
        Assert.That(restored.Context.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Failed));
        Assert.That(restored.Context.Messages.Select(message => message.Content), Has.None.Contains(secret));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }

    [TestCase(ImageAssistanceTiming.OnDemand)]
    [TestCase(ImageAssistanceTiming.PreRead)]
    public async Task ApprovedImagesWaitUntilTheRunResumes(ImageAssistanceTiming timing)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var main = new FakeChatClient();
        var image = CreateImages();
        var references = References(image);
        if (timing == ImageAssistanceTiming.OnDemand) EnqueueTool(main, [references[0]], "What is shown?", "paused");
        main.Enqueue(FakeChatClient.Text("Done."));
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, references);
        var approvalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approve = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new RecordingEvents();
        using var host = CreateHost(store, workspace, main, events: events);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), async (_, token) =>
        {
            approvalEntered.TrySetResult();
            await approve.Task.WaitAsync(token);
            return true;
        }, new TestCredentials());

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var running = host.SubmitTurnAsync(image, deadline.Token);
        try
        {
            await approvalEntered.Task.WaitAsync(deadline.Token);
            Assert.That(host.RequestPause(), Is.True);
            approve.TrySetResult();
            await events.Paused.Task.WaitAsync(deadline.Token);
            Assert.That(vision.Requests, Is.Empty);
            Assert.That(host.ResumeRun(), Is.True);
        }
        finally
        {
            approve.TrySetResult();
            host.ResumeRun();
            await running;
        }
        Assert.That((await running).Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task VisionEstimateOverBudgetStopsRemainingCallsInTheSameBatch()
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var main = new FakeChatClient();
        var images = CreateImages();
        var inspect = FakeChatClient.ToolCall("inspect_media",
            $$"""{"attachments":["{{References(images)[0]}}"],"question":"What is shown?"}""", "over-budget");
        var next = FakeChatClient.ToolCall("probe", "{}", "must-not-start");
        main.Enqueue([..inspect.SkipLast(1), ..next.SkipLast(1).Select(item => item with { ToolCallIndex = 1 }),
                       next.Last() with { InputTokens = 900, OutputTokens = 80 }]);
        var probe = new ObservationProbeTool();
        using var host = CreateHost(store, workspace, main, localTools: new ToolRegistry([probe]), tokens: 1000);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl), Yes, new TestCredentials());

        var run = await host.SubmitTurnAsync(images, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.BudgetLimitReached), run.Result?.Error);
        Assert.That(run.Result!.Budget!.AccountedTokens, Is.EqualTo(980));
        Assert.That(run.Result.Budget.ToolExecutions, Is.Zero);
        Assert.That(main.Requests, Is.EqualTo(1));
        Assert.That(vision.Requests, Is.Empty);
        Assert.That(probe.Executions, Is.Zero);
        var saved = await store.ReadAsync(host.Session.Id, Token);
        var calls = saved.Turns.Single().Runs.Single().ToolCalls!;
        Assert.That(calls.Select(call => call.State), Is.EqualTo(new[] { "KnownNotStarted", "KnownNotStarted" }));
        Assert.That(calls.Select(call => call.NotStartedReason), Has.All.Contains("budget"));
        Assert.That(SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText).Session.PendingInspectionReason, Is.Null);
    }

    [Test]
    public async Task SelectingAnOlderImageKeepsCurrentQuestionWithoutDisclosingNewImages()
    {
        const string question = "Current raw question: which older control starts acquisition?";
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var old = CreateImages();
        var current = CreateImages(question);
        var selected = References(old)[1];
        var main = new FakeChatClient();
        main.Enqueue(FakeChatClient.Text("Saved old images."));
        EnqueueTool(main, [selected], "Identify the control.", "old-only");
        main.Enqueue(FakeChatClient.Text("Done."));
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, selected);
        var confirmation = new List<ImageObservationApproval>();
        using var host = CreateHost(store, workspace, main);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl), (request, _) =>
        {
            confirmation.Add(request);
            return Task.FromResult(true);
        }, new TestCredentials());

        await host.SubmitTurnAsync(old, Token);
        var run = await host.SubmitTurnAsync(current, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        var approval = TestAssert.Single(confirmation);
        Assert.That(approval.Text, Does.Contain(question));
        Assert.That(TestAssert.Single(approval.Images).Attachment.Id, Is.EqualTo(old.Input.Attachments[1].Id));
        var requestBody = TestAssert.Single(vision.Requests);
        Assert.That(requestBody, Does.Contain(question));
        Assert.That(References(current).Any(reference => requestBody.Contains(reference, StringComparison.Ordinal)), Is.False);
        using var wire = JsonDocument.Parse(requestBody);
        var parts = wire.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray();
        Assert.That(parts.Count(part => part.GetProperty("type").GetString() == "image_url"), Is.EqualTo(1));
    }

    [TestCase(ImageAssistanceTiming.OnDemand)]
    [TestCase(ImageAssistanceTiming.PreRead)]
    public async Task V04_CredentialRegistrationIsScopedToImageWork(ImageAssistanceTiming timing)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var events = new RecordingEvents();
        var main = new FakeChatClient();
        main.Enqueue(FakeChatClient.Text("Pure text."));
        var known = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        known["main"] = VisionKey;
        var registrations = 0;
        using var host = CreateHost(store, workspace, main, events: events, knownSecrets: known);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), (_, _) =>
        {
            Assert.That(known.Values, Has.Count.EqualTo(2));
            Assert.That(known.Values, Has.All.EqualTo(VisionKey));
            return Task.FromResult(true);
        }, new TestCredentials(), registerScopedSecret: key =>
        {
            registrations++;
            return new ScopedKnownCredential(known, key);
        });
        var run = await host.SubmitTurnAsync("just text", Token);
        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        Assert.That(TestAssert.Single(main.RequestLog).Tools, Is.Null.Or.Empty);
        Assert.That(vision.Requests, Is.Empty);
        Assert.That(events.Updates, Is.Empty);
        Assert.That(registrations, Is.Zero);
        Assert.That(known.Keys, Is.EqualTo(new[] { "main" }));

        for (var index = 0; index < 2; index++)
        {
            var images = CreateImages();
            var references = References(images);
            if (timing == ImageAssistanceTiming.OnDemand) EnqueueTool(main, [references[0]], "What is shown?", $"scoped-{index}");
            main.Enqueue(FakeChatClient.Text("Done."));
            EnqueueObservation(vision, ChatApiKind.ChatCompletions, references);
            var imageRun = await host.SubmitTurnAsync(images, Token);
            Assert.That(imageRun.Result?.Status, Is.EqualTo(AgentStatus.Completed), imageRun.Result?.Error);
            Assert.That(known.Keys, Is.EqualTo(new[] { "main" }));
        }
        Assert.That(registrations, Is.EqualTo(2));
    }

    [Test]
    public async Task V05_ConfigRoundTripsAndInvalidTargetsDoNotChangeTheMainModel()
    {
        using var folder = new TestTempDir();
        var path = Path.Combine(folder.Root, "config.json");
        await UserConfigStore.SaveAsync(path, Config("http://127.0.0.1/v1"), Token);
        var user = await UserConfigStore.LoadAsync(path, Token);
        var edited = user with { Settings = user.Settings! with { MaxAgentSteps = 17 } };
        await UserConfigStore.SaveAsync(path, edited, Token);
        var reloaded = await UserConfigStore.LoadAsync(path, Token);
        Assert.That(reloaded.Settings!.Media, Is.EqualTo(user.Settings!.Media));
        Assert.That(ChatSessionHost.DescribeImageAssistance(reloaded).Route, Is.EqualTo(ImageInputRoute.OnDemand));
        var withoutEndpoint = reloaded with { Profiles = [reloaded.Profiles[0] with { Endpoint = "" }] };
        var unavailable = ChatSessionHost.DescribeImageAssistance(withoutEndpoint);
        Assert.That(unavailable.Route, Is.EqualTo(ImageInputRoute.Unavailable));
        Assert.That(unavailable.Message, Does.Contain("no Endpoint configured"));
        var renamed = reloaded with { Profiles = [reloaded.Profiles[0] with { Name = "renamed" }] };
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        var main = new FakeChatClient();
        main.Enqueue(FakeChatClient.Text("Text still works."));
        using var host = CreateHost(store, workspace, main);
        host.ConfigureImageAssistance(renamed, Yes, new TestCredentials());
        Assert.That(host.GetImageInputAvailability().Route, Is.EqualTo(ImageInputRoute.Unavailable));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await host.SubmitTurnAsync(CreateImages(), Token));
        Assert.That((await host.SubmitTurnAsync("still text", Token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(main.LastRequestModel, Is.EqualTo(MainModel));
        Assert.That(ChatSessionHost.DescribeImageAssistance(new UserConfig()).Route, Is.EqualTo(ImageInputRoute.Unavailable));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, Token))!;
        json["settings"]!["media"]!["image"]!["backend"] = "unavailable-future-backend";
        await File.WriteAllTextAsync(path, json.ToJsonString(), Token);
        var malformed = await UserConfigStore.LoadAsync(path, Token);
        Assert.That(malformed.Settings!.Media!.Image!.ConfigurationError, Does.Contain("Unknown"));
        await UserConfigStore.SaveAsync(path, malformed with { Settings = malformed.Settings with { MaxAgentSteps = 18 } }, Token);
        Assert.That(await File.ReadAllTextAsync(path, Token), Does.Contain("unavailable-future-backend"));
    }

    private static string MainToolResult(FakeChatClient client, string callId) =>
        client.RequestLog.Last().Messages.Single(message => message.ToolCallId == callId).Content;

    private static ChatSessionHost CreateHost(
        V3TestSessionStore store, TestTempDir workspace, FakeChatClient main, int requests = 16,
        RecordingEvents? events = null, ToolRegistry? localTools = null, ResourceAccessPolicy? resources = null,
        long tokens = 0, IReadOnlyDictionary<string, string>? knownSecrets = null) =>
        new(workspace.Root, MainIdentity, Options(requests, tokens), main, localTools ?? new ToolRegistry([]), SystemText,
            permissions: new PermissionEngine(workspace.Root, resourcePolicy: resources), events: events,
            sessionWriterFactory: id => store.CreateWriter(id), knownSecrets: knownSecrets);

    private static AgentOptions Options(int requests = 16, long tokens = 0) => new()
    {
        Model = MainModel, MaxAgentSteps = 8, EnableWorkItems = false, DefaultToolTimeoutSeconds = 15,
        Budget = new RunBudgetLimits { MaxModelRequests = requests, MaxTotalTokens = tokens }
    };

    private static UserConfig Config(string endpoint, ChatApiKind api = ChatApiKind.ChatCompletions,
                                     ImageAssistanceTiming timing = ImageAssistanceTiming.Auto) => new()
    {
        Profiles = [new UserProfile
        {
            Name = "auxiliary", Endpoint = endpoint, ChatApi = api, ApiKeyCredentialTarget = "offline-test",
            DefaultModel = "vision",
            Models = [new UserProfileModel { Id = "vision", SupportsImageInput = true, ContextWindowTokens = 16_384 }]
        }],
        Settings = new UserConfigSettings
        {
            Media = new MediaSettings { Image = new ImageAssistanceSettings
            {
                Backend = ImageAssistanceBackend.Model, Model = new ImageAssistanceModel("auxiliary", "vision"), Timing = timing
            } }
        }
    };

    private static Task<bool> Yes(ImageObservationApproval _, CancellationToken token) => Task.FromResult(true);

    internal static string[] References(PreparedUserImageInput images) => images.Input.Attachments
        .Select(image => ImageObservationSource.ReferenceFor(images.Input.Id, image.Id)).ToArray();

    internal static void EnqueueTool(FakeChatClient main, string[] attachments, string question, string id)
    {
        var parameters = new JsonObject
        {
            ["attachments"] = new JsonArray(attachments.Select(reference => (JsonNode?)JsonValue.Create(reference)).ToArray()),
            ["question"] = question
        };
        main.Enqueue(FakeChatClient.ToolCall("inspect_media", parameters.ToJsonString(), id));
    }

    private static void EnqueueObservation(VisionReceiver server, ChatApiKind api, params string[] references)
    {
        var output = string.Join('\n', references.Select(reference => $"{reference} observed: a visible colored area."));
        server.EnqueueRaw(api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse(output)
            : MicrosoftAiChatClientTests.CompleteTextSse(output));
    }

    private static string WireCall(string arguments, bool includeProbe = false, string? content = null)
    {
        var raw = JsonSerializer.Serialize(arguments);
        var probe = includeProbe
            ? """,{"index":1,"id":"sidecar","type":"function","function":{"name":"probe","arguments":"{}"}}"""
            : "";
        var text = content is null ? "" : $",\"content\":{JsonSerializer.Serialize(content)}";
        var delta = $$$"""
            {"tool_calls":[{"index":0,"id":"duplicate-call","type":"function",
            "function":{"name":"inspect_media","arguments":{{{raw}}} }}{{{probe}}}]{{{text}}}}
            """.ReplaceLineEndings("");
        return Chunk(delta, "null") + Chunk("{}", "\"tool_calls\"") + "data: [DONE]\n\n";

        static string Chunk(string delta, string finish) =>
            "data: {\"id\":\"chatcmpl-mock\",\"object\":\"chat.completion.chunk\",\"created\":1700000000," +
            $"\"model\":\"mock\",\"choices\":[{{\"index\":0,\"delta\":{delta},\"finish_reason\":{finish}}}]}}\n\n";
    }

    internal static PreparedUserImageInput CreateImages(string leadingText = "Compare ")
    {
        var content = new[]
        {
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC",
            "iVBORw0KGgoAAAANSUhEUgAAAAMAAAADCAIAAADZSiLoAAAAF0lEQVR42mNkYPjPwMDAwMDAxAADCBYAG10BBWEMjmgAAAAASUVORK5CYII=",
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a+X8AAAAASUVORK5CYII="
        };
        var attachments = content.Select((encoded, index) =>
        {
            var bytes = Convert.FromBase64String(encoded);
            return (Image: new UserImageAttachment(Guid.NewGuid(), index + 1, "image/png", bytes.Length,
                                                   Convert.ToHexStringLower(SHA256.HashData(bytes)), index == 1 ? 3 : 1,
                                                   index == 1 ? 3 : 1), Bytes: ImmutableArray.CreateRange(bytes));
        }).ToArray();
        var input = new UserImageInput(Guid.NewGuid(),
                                       [UserInputPart.FromText(leadingText), UserInputPart.FromImage(attachments[2].Image.Id),
                                        UserInputPart.FromText(" with "), UserInputPart.FromImage(attachments[0].Image.Id),
                                        UserInputPart.FromImage(attachments[1].Image.Id)],
                                       attachments.Select(pair => pair.Image).ToImmutableArray());
        return new PreparedUserImageInput(input, attachments.ToImmutableDictionary(pair => pair.Image.Id, pair => pair.Bytes));
    }

    private sealed class TestCredentials : ICredentialStore
    {
        public bool IsSupported => true;
        public string Read(string targetName) => VisionKey;
        public void Save(string targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }

    private sealed class RecordingEvents : IHostEventSink
    {
        internal List<ImageObservationUpdate> Updates { get; } = [];
        internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            if (@event is { Kind: HostEventKind.ImageObservationChanged, Payload: ImageObservationUpdate update })
                Updates.Add(update);
            if (@event is { Kind: HostEventKind.RunControlChanged, Payload: "paused" }) Paused.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ObservationProbeTool(string name = "probe") : ITool
    {
        internal int Executions { get; private set; }
        public ToolDefinition Definition { get; } = new()
        {
            Name = name, Description = "Counts test dispatches.", Parameters = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName = Definition.Name, CallId = call.Id, Capability = "filesystem.read", Arguments = new JsonObject(),
            Summary = "Count dispatch."
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult(new ToolResult { Succeeded = true, Content = "Probe executed." });
        }
    }

    private sealed class GatedMain(FakeChatClient inner) : IChatCompletionClient
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await foreach (var item in inner.CompleteAsync(request, cancellationToken)) yield return item;
        }
    }

    private sealed class VisionReceiver : HttpMessageHandler
    {
        private readonly Queue<HttpContent?> _replies = new();
        private readonly HttpClient _http;
        internal List<string> Requests { get; } = [];
        internal string BaseUrl => "http://127.0.0.1/v1/";

        internal VisionReceiver() => _http = new HttpClient(this, disposeHandler: false);
        internal void EnqueueRaw(string text) => _replies.Enqueue(new StringContent(text, Encoding.UTF8, "text/event-stream"));
        internal void EnqueueTimeout() => _replies.Enqueue(null);
        internal void EnqueueStream(Stream stream) => _replies.Enqueue(new StreamContent(stream)
        {
            Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") }
        });

        internal IChatCompletionClient CreateClient(UserProfile provider, UserProfileModel model) =>
            ModelHttpReplay.CreateClient(_http, provider.ChatApi, model.Id, provider.Endpoint, VisionKey,
                                         disableRetries: true);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests.Add(await request.Content!.ReadAsStringAsync(token));
            if (_replies.Dequeue() is not { } response)
                return new HttpResponseMessage(HttpStatusCode.RequestTimeout)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"mock timeout\"}}", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = response };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _http.Dispose();
                while (_replies.TryDequeue(out var reply)) reply?.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
