using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed partial class MultimodalVisionModelTests
{
    [TestCase("question", "data-url")]
    [TestCase("context", "original")]
    [TestCase("context", "remote-url")]
    [TestCase("question", "markdown")]
    [TestCase("context", "markdown")]
    [TestCase("assistant", "markdown")]
    [TestCase("assistant", "quoted-reference")]
    [TestCase("assistant", "quoted-list-continuation")]
    public async Task ImageTextInDecodedToolArgumentsRejectsTheWholeModelBatch(string field, string kind)
    {
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var main = new VisionReceiver();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var original = Convert.ToBase64String(image.Originals[image.Input.Attachments[0].Id].AsSpan());
        var payload = kind switch
        {
            "data-url" => "data:image/png;base64," + original,
            "remote-url" => "https://image.invalid/assets/photo%2ePNG?size=small",
            "markdown" => "![diagram](https://image.invalid/render?id=7)",
            "quoted-reference" => "> ![截图][image]\n> [image]: https://image.invalid/render?id=7",
            "quoted-list-continuation" => "> 10. ![diagram][image]\n>\n>     [image]: https://image.invalid/render?id=7",
            _ => original
        };
        var escaped = $"\\u{(int)payload[0]:x4}" + payload[1..];
        var question = field == "question" ? escaped : "Read the selected image.";
        var background = field == "context" ? escaped : "Room layout.";
        main.EnqueueRaw(WireCall($$"""{"attachments":["{{References(image)[0]}}"],"question":"{{question}}","context":"{{background}}"}""",
                                 includeProbe: true, content: field == "assistant" ? payload : null));
        using var model = (MicrosoftAiChatClient)main.CreateClient(new UserProfile { Endpoint = main.BaseUrl },
                                                                   new UserProfileModel { Id = MainModel });
        var probe = new ObservationProbeTool();
        var approvals = 0;
        string id;
        using (var host = new ChatSessionHost(workspace.Root, MainIdentity, Options(), model, new ToolRegistry([probe]),
                   SystemText, permissions: new PermissionEngine(workspace.Root),
                   sessionWriterFactory: sessionId => new SessionStoreWriter(store.Root, sessionId)))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl), (_, _) => Task.FromResult(++approvals > 0), new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result?.Error, Does.Contain("image data or an image URL").And.Not.Contain(payload[1..]));
        }

        Assert.That(main.Requests, Has.Count.EqualTo(1));
        Assert.That(vision.Requests, Is.Empty);
        Assert.That(approvals, Is.Zero);
        Assert.That(probe.Executions, Is.Zero);
        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        Assert.That(saved.Conversation!.Messages.All(message => message.ToolCalls is null), Is.True);
        Assert.That(await ReadObservationJournalAsync(store.Root, id), Does.Not.Contain(payload[1..]));
    }

    [Test]
    public async Task CachedObservationIsWithheldWithoutRepeatingAnApprovedDisclosure()
    {
        const string key = "auxiliary-cache-became-sensitive";
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var input = new SessionImageInputFact(SessionImageInputFact.SchemaName, "test-turn", null, 0, image.Input);
        var selection = ImageObservationSelection.PreRead(input);
        var context = new ConversationContext();
        var args = Options();
        using var budget = new RunBudget(args.Budget, Token);
        var profile = Config(vision.BaseUrl).Profiles[0];
        var registered = false;
        var approvals = 0;
        using var observation = new RunImageObservation("test-run", profile, profile.Models[0], ImageInputRoute.OnDemand, budget,
            context, () => vision.CreateClient(profile, profile.Models[0]), (_, _) => Task.FromResult(++approvals > 0),
            (attachment, _) => Task.FromResult(image.Originals[attachment.Id].ToArray()),
            (saved, _, _) => { context.SetImageObservation(saved); return Task.CompletedTask; },
            () => null, text => registered && text.Contains(key, StringComparison.Ordinal), () => null, "offline",
            (dispatch, _) => { dispatch(); return Task.FromResult(true); }, () => null);
        vision.EnqueueRaw(MicrosoftAiChatClientTests.CompleteTextSse(string.Join('\n',
            References(image).Select(reference => $"{reference} observed: {key}"))));

        var original = await observation.ObserveAsync(selection, "original", Token);
        Assert.That(original.Observation.Status, Is.EqualTo(ImageObservationStatus.Completed), original.Observation.Output);
        registered = true;
        var cached = await observation.ObserveAsync(selection, "cached", Token);
        Assert.That(cached.Reused, Is.False);
        Assert.That(cached.Observation.Status, Is.EqualTo(ImageObservationStatus.NotDispatched));
        Assert.That(cached.Observation.Output, Does.Contain("withheld").And.Not.Contain(key));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(approvals, Is.EqualTo(1));
    }

    [TestCase(ImageAssistanceTiming.OnDemand)]
    [TestCase(ImageAssistanceTiming.PreRead)]
    public async Task SourceExcerptCannotSendUnselectedPixelsAsText(ImageAssistanceTiming timing)
    {
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var other = CreateImages();
        var original = Convert.ToBase64String(other.Originals[other.Input.Attachments[1].Id].AsSpan());
        var image = CreateImages($"Source image data:image/png;base64,{original}{new string('A', 600)}");
        var main = new FakeChatClient();
        if (timing == ImageAssistanceTiming.OnDemand)
            EnqueueTool(main, [References(image)[2]], "Read the selected image.", "source-pixel");
        main.Enqueue(FakeChatClient.Text("Done."));
        var approvals = 0;
        using var host = CreateHost(store, workspace, main);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), (_, _) => Task.FromResult(++approvals > 0), new TestCredentials());
        var run = await host.SubmitTurnAsync(image, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(timing == ImageAssistanceTiming.OnDemand ? AgentStatus.Completed : AgentStatus.Failed));
        Assert.That(vision.Requests, Is.Empty);
        Assert.That(approvals, Is.Zero);
        var saved = (await SessionStoreReader.ReadAsync(store.Root, host.Session.Id, Token))!;
        var withheld = saved.ImageObservations.Last();
        Assert.That(withheld.Status, Is.EqualTo(ImageObservationStatus.NotDispatched));
        Assert.That(withheld.SourceText, Is.Empty);
        Assert.That(withheld.Output, Does.Not.Contain(original));
    }

    [TestCase(ImageAssistanceTiming.OnDemand, ChatApiKind.ChatCompletions)]
    [TestCase(ImageAssistanceTiming.OnDemand, ChatApiKind.Responses)]
    [TestCase(ImageAssistanceTiming.PreRead, ChatApiKind.ChatCompletions)]
    [TestCase(ImageAssistanceTiming.PreRead, ChatApiKind.Responses)]
    public async Task ReopenedObservationCannotSendNewlyRegisteredCredential(ImageAssistanceTiming timing, ChatApiKind api)
    {
        const string key = "newly-protected+synthetic-observation";
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        using var resumedReceiver = new VisionReceiver();
        var identity = new SessionModelIdentity(MainModel, resumedReceiver.BaseUrl, api);
        var image = CreateImages();
        var references = References(image);
        var primary = new FakeChatClient();
        if (timing == ImageAssistanceTiming.OnDemand) EnqueueTool(primary, [references[0]], "Read text.", "old-output");
        primary.Enqueue(FakeChatClient.Text("Prior observation done."));
        vision.EnqueueRaw(MicrosoftAiChatClientTests.CompleteTextSse(string.Join('\n',
            references.Select(reference => $"{reference} observed: looks like {key}"))));
        string id;
        using (var host = new ChatSessionHost(workspace.Root, identity, Options(), primary, new ToolRegistry([]), SystemText,
                   permissions: new PermissionEngine(workspace.Root),
                   sessionWriterFactory: sessionId => new SessionStoreWriter(store.Root, sessionId)))
        {
            id = host.Session.Id;
            host.CreateImageClientForTests = vision.CreateClient;
            host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: timing), Yes, new TestCredentials());
            var run = await host.SubmitTurnAsync(image, Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        var saved = (await SessionStoreReader.ReadAsync(store.Root, id, Token))!;
        var originalJournal = await ReadObservationJournalAsync(store.Root, id);
        Assert.That(saved.ImageObservations.Last().Output, Does.Contain(key));
        var restored = SessionResume.Restore(saved, workspace.Root, identity, SystemText);
        resumedReceiver.EnqueueRaw(api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("Plain text continued.")
            : MicrosoftAiChatClientTests.CompleteTextSse("Plain text continued."));
        using var model = (MicrosoftAiChatClient)resumedReceiver.CreateClient(new UserProfile { Endpoint = identity.Endpoint, ChatApi = api },
                                                                              new UserProfileModel { Id = MainModel });
        using (var resumed = new ChatSessionHost(restored.Session, restored.Context, Options(), model,
                   new ToolRegistry([]), SystemText, new PermissionEngine(workspace.Root),
                   sessionWriter: await SessionStoreWriter.OpenExistingAsync(store.Root, id, null, Token),
                   knownSecrets: new Dictionary<string, string> { ["now-protected"] = key }))
        {
            var run = await resumed.SubmitTurnAsync("continue with plain text", Token);
            if (timing == ImageAssistanceTiming.OnDemand)
            {
                Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
                Assert.That(run.Result?.Error, Does.Contain("saved result contains protected content").And.Not.Contain(key));
                Assert.That(resumedReceiver.Requests, Is.Empty);
            }
            else
            {
                Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
                Assert.That(TestAssert.Single(resumedReceiver.Requests), Does.Contain("continue with plain text")
                            .And.Not.Contain("newly-protected").And.Not.Contain("Auxiliary image observation"));
            }
        }
        var journal = await ReadObservationJournalAsync(store.Root, id);
        Assert.That(journal[originalJournal.Length..], Does.Not.Contain("newly-protected"));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ConflictingLocalToolRemainsAvailableAndImageAdmissionFailsBeforeSaving()
    {
        using var store = new TestTempDir();
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var main = new FakeChatClient();
        var ordinary = new ObservationProbeTool(InspectMediaTool.Name);
        using var host = CreateHost(store, workspace, main, localTools: new ToolRegistry([ordinary]));
        host.CreateImageClientForTests = vision.CreateClient;
        foreach (var id in new[] { "disabled", "enabled-conflict" })
        {
            if (id == "enabled-conflict")
            {
                host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: ImageAssistanceTiming.OnDemand), Yes, new TestCredentials());
                var preflight = host.GetImageInputAvailability();
                Assert.That(preflight.Route, Is.EqualTo(ImageInputRoute.Unavailable));
                Assert.That(preflight.Message, Does.Contain("already uses the name inspect_media"));
                Assert.That(async () => await host.SubmitTurnAsync(CreateImages(), Token), Throws.TypeOf<InvalidOperationException>());
                Assert.That(host.Session.Turns, Has.Count.EqualTo(1));
            }
            else
            {
                host.ConfigureImageAssistance(new UserConfig(), Yes, new TestCredentials());
            }
            main.Enqueue(FakeChatClient.ToolCall(InspectMediaTool.Name, "{}", id));
            main.Enqueue(FakeChatClient.Text("Ordinary tool done."));
            var run = await host.SubmitTurnAsync("use the ordinary tool", Token);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        Assert.That(ordinary.Executions, Is.EqualTo(2));
        Assert.That(vision.Requests, Is.Empty);
        var image = CreateImages();
        EnqueueObservation(vision, ChatApiKind.ChatCompletions, References(image));
        main.Enqueue(FakeChatClient.Text("Pre-read with the ordinary tool still registered."));
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: ImageAssistanceTiming.PreRead), Yes, new TestCredentials());
        Assert.That(host.GetImageInputAvailability().Route, Is.EqualTo(ImageInputRoute.PreRead));
        var preRead = await host.SubmitTurnAsync(image, Token);
        Assert.That(preRead.Result?.Status, Is.EqualTo(AgentStatus.Completed), preRead.Result?.Error);
        Assert.That(main.RequestLog.Last().Tools!.Single().IsImageObservation, Is.False);
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
    }
}
