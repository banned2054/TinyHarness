using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed partial class MultimodalVisionModelTests
{
    [TestCase(ImageAssistanceTiming.OnDemand, ChatApiKind.ChatCompletions, false)]
    [TestCase(ImageAssistanceTiming.OnDemand, ChatApiKind.Responses, true)]
    [TestCase(ImageAssistanceTiming.PreRead, ChatApiKind.ChatCompletions, true)]
    [TestCase(ImageAssistanceTiming.PreRead, ChatApiKind.Responses, false)]
    public async Task ImagePayloadEchoIsWithheldBeforeForwardingAndJournal(
        ImageAssistanceTiming timing, ChatApiKind api, bool dataUrl)
    {
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var references = References(image);
        var encoded = Convert.ToBase64String(image.Originals[image.Input.Attachments[0].Id].AsSpan());
        var payload = dataUrl ? "DATA:image/gif;charset=utf-8;base64,R0lGODlhAQABAIAAAAAAAP" : encoded;
        var output = string.Join('\n', references.Select(reference => $"{reference} observed: a button. {payload}"));
        vision.EnqueueRaw(api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse(output)
            : MicrosoftAiChatClientTests.CompleteTextSse(output));
        var main = new FakeChatClient();
        if (timing == ImageAssistanceTiming.OnDemand) EnqueueTool(main, [references[0]], "What is shown?", "image-echo");
        main.Enqueue(FakeChatClient.Text("Done."));
        string id;
        using (var host = CreateHost(store, workspace, main))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl, api, timing), Yes, new TestCredentials());
            await host.SubmitTurnAsync(image, Token);
        }

        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(TestAssert.Single(vision.Requests), Does.Contain(encoded));
        Assert.That(main.Requests, Is.EqualTo(timing == ImageAssistanceTiming.OnDemand ? 2 : 0));
        if (timing == ImageAssistanceTiming.OnDemand)
            Assert.That(MainToolResult(main, "image-echo"), Does.Contain("withheld").And.Not.Contain(payload));
        Assert.That(await ReadObservationJournalAsync(store.Root, id), Does.Not.Contain(payload).And.Not.Contain(encoded));
        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        var restored = SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText);
        Assert.That(restored.Context.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Failed));
        Assert.That(restored.Context.Messages.Select(message => message.Content), Has.None.Contains(payload));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CredentialInModelArgumentsRejectsTheWholeBatchBeforeHistory(bool realSdk)
    {
        const string key = "registered-batch-test-credential";
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        using var mainReceiver = new VisionReceiver();
        var image = CreateImages();
        var raw = $$"""{"attachments":["{{References(image)[0]}}"],"question":"read \u0072egistered-batch-test-credential"}""";
        var fake = new FakeChatClient();
        fake.Enqueue(InspectionAndProbe(raw, "credential-batch"));
        mainReceiver.EnqueueRaw(WireCall(raw, includeProbe: true));
        using var sdk = (MicrosoftAiChatClient)mainReceiver.CreateClient(new UserProfile { Endpoint = mainReceiver.BaseUrl },
                                                                         new UserProfileModel { Id = MainModel });
        var probe = new ObservationProbeTool();
        var approvals = 0;
        string id;
        using (var host = new ChatSessionHost(workspace.Root, MainIdentity, Options(), realSdk ? sdk : fake,
                   new ToolRegistry([probe]), SystemText, permissions: new PermissionEngine(workspace.Root),
                   sessionWriterFactory: sessionId => new SessionStoreWriter(store.Root, sessionId),
                   knownSecrets: new Dictionary<string, string> { ["test"] = key }))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl), (_, _) => Task.FromResult(++approvals > 0), new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed), run.Result?.Error);
            Assert.That(run.Result?.Error, Does.Contain("registered credential").And.Not.Contain(key));
        }

        Assert.That(realSdk ? mainReceiver.Requests.Count : fake.Requests, Is.EqualTo(1));
        Assert.That(approvals, Is.Zero);
        Assert.That(vision.Requests, Is.Empty);
        Assert.That(probe.Executions, Is.Zero);
        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        Assert.That(saved.Conversation!.Messages.All(message => message.ToolCalls is null), Is.True);
        Assert.That(await ReadObservationJournalAsync(store.Root, id), Does.Not.Contain("egistered-batch-test-credential"));
    }

    [Test]
    public async Task ReopenedInspectionCallIsCheckedBySavedCapabilityWithAssistanceDisabled()
    {
        const string key = "newly-registered-replay-credential";
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var reference = References(image)[0];
        var main = new FakeChatClient();
        EnqueueTool(main, [reference], $"Read marker {key}", "legacy-inspection");
        main.Enqueue(FakeChatClient.Text("Prior observation done."));
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, reference);
        string id;
        using (var host = CreateHost(store, workspace, main))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl), Yes, new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        Assert.That(saved.Turns.Single().Runs.Single().ToolCalls!.Single().Capability, Is.EqualTo(InspectMediaTool.Capability));
        var restored = SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText);
        var resumedModel = new FakeChatClient();
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), resumedModel,
            new ToolRegistry([]), SystemText, new PermissionEngine(workspace.Root),
            sessionWriter: await SessionStoreWriter.OpenExistingAsync(store.Root, id, null, Token),
            knownSecrets: new Dictionary<string, string> { ["now-protected"] = key });
        var result = (await resumed.SubmitTurnAsync("continue", Token)).Result!;
        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Error, Does.Contain("Image tool replay refused").And.Not.Contain(key));
        Assert.That(resumedModel.Requests, Is.Zero);
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }

    [TestCase(ImageAssistanceTiming.OnDemand)]
    [TestCase(ImageAssistanceTiming.PreRead)]
    public async Task BrokenAuxiliaryStreamStopsDispatchAndRequiresInspectionAfterReopen(ImageAssistanceTiming timing)
    {
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var reference = References(image)[0];
        var main = new FakeChatClient();
        var probe = new ObservationProbeTool();
        if (timing == ImageAssistanceTiming.OnDemand)
            main.Enqueue(InspectionAndProbe($$"""{"attachments":["{{reference}}"],"question":"what is shown?"}""", "broken"));
        var brokenStream = new BrokenVisionStream();
        vision.EnqueueStream(brokenStream);
        string id;
        using (var host = CreateHost(store, workspace, main, localTools: new ToolRegistry([probe])))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), Yes, new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed), run.Result?.Error);
            Assert.That(host.InspectionPending, Is.True);
        }

        Assert.That(main.Requests, Is.EqualTo(timing == ImageAssistanceTiming.OnDemand ? 1 : 0));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(brokenStream.FailedReads, Is.GreaterThan(0));
        Assert.That(probe.Executions, Is.Zero);
        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        Assert.That(saved.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Unknown));
        if (timing == ImageAssistanceTiming.OnDemand)
            Assert.That(saved.Turns.Single().Runs.Single().ToolCalls!.Single(call => call.CallId == "broken").State,
                        Is.EqualTo("UnknownResult"));
        else
        {
            var started = saved.Turns.Single().Runs.Single().StartedUtc;
            var checkpoint = saved with { PendingInspectionReason = null, InspectionAcknowledgedUtc = started.AddSeconds(-1) };
            Assert.That(SessionResume.Restore(checkpoint, workspace.Root, MainIdentity, SystemText).NeedsInspection, Is.Not.Null);
            var acknowledged = checkpoint with { InspectionAcknowledgedUtc = started.AddSeconds(1) };
            Assert.That(SessionResume.Restore(acknowledged, workspace.Root, MainIdentity, SystemText).NeedsInspection, Is.Null);
        }
        var restored = SessionResume.Restore(saved, workspace.Root, MainIdentity, SystemText);
        Assert.That(await ReadObservationJournalAsync(store.Root, id), Does.Not.Contain(BrokenVisionStream.PrivateDiagnostic));
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), new FakeChatClient(),
            new ToolRegistry([]), SystemText, new PermissionEngine(workspace.Root),
            sessionWriter: await SessionStoreWriter.OpenExistingAsync(store.Root, id, null, Token));
        resumed.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), Yes, new TestCredentials());
        Assert.That(resumed.GetImageInputAvailability().Route, Is.EqualTo(ImageInputRoute.Unavailable));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task SelectingOneCurrentImageKeepsTheQuestionBesideTheUnselectedImageOnce()
    {
        const string neighbor = "this first control";
        const string question = "How does the first control affect the selected region?";
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var seed = CreateImages();
        var a = seed.Input.Attachments[0];
        var b = seed.Input.Attachments[1];
        var input = seed.Input with
        {
            Attachments = [a, b],
            Parts = [UserInputPart.FromText(neighbor), UserInputPart.FromImage(a.Id),
                     UserInputPart.FromImage(b.Id), UserInputPart.FromText(question)]
        };
        var images = new PreparedUserImageInput(input, seed.Originals.Remove(seed.Input.Attachments[2].Id));
        var reference = References(images)[0];
        var main = new FakeChatClient();
        EnqueueTool(main, [reference], "Describe the first control.", "only-a");
        main.Enqueue(FakeChatClient.Text("Done."));
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, reference);
        var approvals = new List<ImageObservationApproval>();
        using var host = CreateHost(store, workspace, main);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl), (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(true);
        }, new TestCredentials());

        var run = await host.SubmitTurnAsync(images, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        var approval = TestAssert.Single(approvals);
        Assert.That(approval.Text.Split(neighbor), Has.Length.EqualTo(2));
        Assert.That(approval.Text.Split(question), Has.Length.EqualTo(2));
        Assert.That(approval.Text, Does.Contain($"[unselected image]{question}"));
        Assert.That(TestAssert.Single(approval.Images).Attachment.Id, Is.EqualTo(a.Id));
        using var wire = JsonDocument.Parse(TestAssert.Single(vision.Requests));
        var parts = wire.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToArray();
        Assert.That(parts[0].GetProperty("text").GetString(), Does.Contain(question).And.Not.Contain(References(images)[1]));
        var url = parts.Single(part => part.GetProperty("type").GetString() == "image_url")
                       .GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.That(Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(url[(url.IndexOf(',') + 1)..]))),
                    Is.EqualTo(a.Sha256));
    }

    private static IReadOnlyList<ChatStreamEvent> InspectionAndProbe(string arguments, string id)
    {
        var inspect = FakeChatClient.ToolCall("inspect_media", arguments, id);
        var probe = FakeChatClient.ToolCall("probe", "{}", "sidecar");
        return [..inspect.SkipLast(1), ..probe.SkipLast(1).Select(part => part with { ToolCallIndex = 1 }), probe.Last()];
    }

    private static Task<string> ReadObservationJournalAsync(string root, string id) =>
        File.ReadAllTextAsync(Path.Combine(root, id + SessionStoreWriter.LogFileSuffix), Token);

    private sealed class BrokenVisionStream() : MemoryStream(Encoding.UTF8.GetBytes("data: "))
    {
        internal const string PrivateDiagnostic = "stream fault includes data:image/png;base64,private-source-payload";
        internal int FailedReads { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => throw Fail();
        public override int Read(Span<byte> buffer) => throw Fail();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(Fail());

        private IOException Fail()
        {
            FailedReads++;
            return new IOException(PrivateDiagnostic);
        }
    }
}
