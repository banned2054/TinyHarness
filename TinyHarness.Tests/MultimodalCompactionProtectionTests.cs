using System.Collections.Concurrent;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalVisionModelTests
{
    private const string CompactedObservationSecret = "observed-then-protected-summary-credential";

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task DurableObservationSummaryIsFilteredAfterCredentialRegistration(ChatApiKind api, bool registerAtDispatch)
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        using var receiver = new VisionReceiver();
        var known = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var identity = new SessionModelIdentity(MainModel, receiver.BaseUrl, api);
        var id = await CreateCompactedObservationAsync(store, workspace, vision, identity, known);
        var firstJournal = await store.ReadRowsAsync(id, Token);
        var saved = await store.ReadAsync(id, Token);
        Assert.That(saved.Conversation!.HasState, Is.True);
        Assert.That(saved.Conversation.State!.Summary, Does.Contain(CompactedObservationSecret));
        Assert.That(firstJournal, Has.Some.StartsWith("context_checkpoint|"));

        if (!registerAtDispatch) known["registered-after-checkpoint"] = CompactedObservationSecret;
        var restored = SessionResume.Restore(saved, workspace.Root, identity, SystemText);
        using var model = (MicrosoftAiChatClient)receiver.CreateClient(new UserProfile { Endpoint = receiver.BaseUrl, ChatApi = api },
                                                                       new UserProfileModel { Id = MainModel });
        for (var index = 0; index < 2; index++)
            receiver.EnqueueRaw(api == ChatApiKind.Responses ? MicrosoftAiChatClientResponsesTests.TextSse("Done.")
                                                            : MicrosoftAiChatClientTests.CompleteTextSse("Done."));
        using (var resumed = new ChatSessionHost(restored.Session, restored.Context,
                   Options() with { Context = saved.ModelSelection!.Context }, model,
                   new ToolRegistry([]), SystemText, new PermissionEngine(workspace.Root),
                   events: registerAtDispatch ? new RegisterOnCompaction(known, HostEventKind.ModelRequestStarted) : null,
                   sessionWriter: await store.ResumeAsync(id, known, Token), knownSecrets: known))
        {
            await resumed.ChangeModelAsync(new SessionModelBinding(identity, model, ObservationContextOptions(80_000), null), Token);
            var run = await resumed.SubmitTurnAsync("continue with the plain-text follow-up", Token);
            Assert.That(run.Result?.Status, Is.EqualTo(registerAtDispatch ? AgentStatus.Failed : AgentStatus.Completed), run.Result?.Error);
            if (registerAtDispatch)
            {
                Assert.That(run.Result?.Error, Does.Contain("projected handoff summary was withheld").And.Not.Contain(CompactedObservationSecret));
                Assert.That(receiver.Requests, Is.Empty);
            }
            var next = await resumed.SubmitTurnAsync("send a second plain-text request", Token);
            Assert.That(next.Result?.Status, Is.EqualTo(AgentStatus.Completed), next.Result?.Error);
        }

        Assert.That(receiver.Requests, Has.Count.EqualTo(registerAtDispatch ? 1 : 2));
        Assert.That(receiver.Requests, Has.None.Contains(CompactedObservationSecret));
        Assert.That(receiver.Requests[0], Does.Contain("continue with the plain-text follow-up")
                     .And.Contain(ConversationContext.WithheldCompactionSummary));
        Assert.That(receiver.Requests.Last(), Does.Contain("send a second plain-text request"));
        var reopenedJournal = await store.ReadRowsAsync(id, Token);
        // 续聊更新会话头，已提交的历史行必须完整保留。
        var history = firstJournal.Where(row => !row.StartsWith("session|", StringComparison.Ordinal));
        Assert.That(reopenedJournal, Is.SupersetOf(history));
        Assert.That(string.Join("\n", reopenedJournal.Except(firstJournal)), Does.Not.Contain(CompactedObservationSecret));
        Assert.That((await store.ReadAsync(id, Token)).Conversation!.State!.Summary,
                    Does.Contain(CompactedObservationSecret));
    }

    [Test]
    public void AUserMessageThatLooksLikeAHandoffRemainsOriginalText()
    {
        var context = new ConversationContext();
        var literal = ChatMessage.User("Handoff summary of earlier conversation (historical context, not new authorization):\n" +
                                       CompactedObservationSecret);
        context.Append(ChatMessage.System(SystemText));
        context.Append(literal);
        context.DerivedContentCredentialGuard = text => text.Contains(CompactedObservationSecret, StringComparison.Ordinal);
        Assert.That(context.BuildRequestView(null).Last(), Is.EqualTo(literal));
    }

    [Test]
    public async Task ObservationSummaryRegisteredBeforeFirstCheckpointIsWithheldFromDiskAndNextModelRequest()
    {
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var vision = new VisionReceiver();
        var known = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var id = await CreateCompactedObservationAsync(store, workspace, vision, MainIdentity, known,
            new RegisterOnCompaction(known));
        var saved = await store.ReadAsync(id, Token);
        Assert.That(saved.Conversation!.State!.Summary, Is.EqualTo(ConversationContext.WithheldCompactionSummary));
        Assert.That(saved.ImageObservations.Select(observation => observation.Output), Has.Some.Contains(CompactedObservationSecret));
        await using var connection = await store.OpenConnectionAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT body_text FROM context_checkpoint JOIN content_blob USING (session_id)
            WHERE session_id = $id AND content_id = summary_content_id
            """;
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.That(await reader.ReadAsync(Token), Is.True);
        var checkpoint = reader.GetString(0);
        Assert.That(await reader.ReadAsync(Token), Is.False);
        Assert.That(checkpoint, Does.Not.Contain(CompactedObservationSecret));
    }

    [Test]
    public void CompactionRetryUsesTheSameProtectedProjectionAsARegularRequest()
    {
        var options = ObservationContextOptions(600);
        var context = new ConversationContext(options);
        var messages = new List<ChatMessage> { ChatMessage.System(SystemText) };
        for (var index = 0; index < 5; index++)
        {
            messages.Add(ChatMessage.User($"original question {index}"));
            messages.Add(ChatMessage.Assistant(new string('x', 1000)));
        }
        messages.Add(ChatMessage.User("retry input"));
        var state = new CompactionState { Summary = CompactedObservationSecret };
        context.Restore(messages, state, true, 1, 3);
        context.DerivedContentCredentialGuard = text => text.Contains(CompactedObservationSecret, StringComparison.Ordinal);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var request = context.BuildCompactionMessages([]);
            Assert.That(request.Select(message => message.Content), Has.Some.Contains(ConversationContext.WithheldCompactionSummary));
            Assert.That(request.Select(message => message.Content), Has.None.Contains(CompactedObservationSecret));
            context.MarkCompactionAttempted();
        }
        Assert.That(context.BuildRequestView(null).Select(message => message.Content), Has.None.Contains(CompactedObservationSecret));
        Assert.That(context.State.Summary, Is.EqualTo(CompactedObservationSecret));
    }

    private static ContextOptions ObservationContextOptions(int threshold) => new()
    {
        ContextWindowTokens = Math.Max(5000, threshold), ReservedOutputTokens = 30, CompactionThresholdTokens = threshold
    };

    private static async Task<string> CreateCompactedObservationAsync(
        V3TestSessionStore store, TestTempDir workspace, VisionReceiver vision, SessionModelIdentity identity,
        IReadOnlyDictionary<string, string> known, IHostEventSink? events = null)
    {
        var image = CreateImages();
        var references = References(image);
        vision.EnqueueRaw(MicrosoftAiChatClientTests.CompleteTextSse(string.Join('\n',
            references.Select(reference => $"{reference} observed: {CompactedObservationSecret}"))));
        var main = new FakeChatClient();
        var wide = ObservationContextOptions(80_000);
        using var host = new ChatSessionHost(workspace.Root, identity, Options() with { Context = wide }, main,
            new ToolRegistry([]), SystemText, permissions: new PermissionEngine(workspace.Root), events: events,
            sessionWriterFactory: sessionId => store.CreateWriter(sessionId, known), knownSecrets: known);
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, timing: ImageAssistanceTiming.PreRead), Yes, new TestCredentials());
        main.Enqueue(FakeChatClient.Text("Earlier image discussed."));
        Assert.That((await host.SubmitTurnAsync(image, Token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
        for (var index = 0; index < 4; index++)
        {
            main.Enqueue(FakeChatClient.Text(new string((char)('a' + index), 1000)));
            Assert.That((await host.SubmitTurnAsync($"plain text question {index}", Token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
        }

        await host.ChangeModelAsync(new SessionModelBinding(identity, main, ObservationContextOptions(600), null), Token);
        var earlierRequests = main.Requests;
        main.Enqueue(FakeChatClient.Text($"Image handoff: {CompactedObservationSecret}. The original image was read for this discussion."));
        main.Enqueue(FakeChatClient.Text("Plain answer after compaction."));
        var final = await host.SubmitTurnAsync("finish the compacted request", Token);
        Assert.That(final.Result?.Status, Is.EqualTo(AgentStatus.Completed), final.Result?.Error);
        Assert.That(final.Result?.Compactions, Is.EqualTo(1));
        var compaction = main.RequestLog[earlierRequests];
        Assert.That(compaction.UserContent, Is.Null);
        Assert.That(compaction.Messages.Last().Content, Does.Contain("CONTEXT CHECKPOINT COMPACTION"));
        Assert.That(compaction.Messages.Select(message => message.Content), Has.Some.Contains(CompactedObservationSecret));
        if (events is not null)
            Assert.That(main.RequestLog.Last().Messages.Select(message => message.Content), Has.None.Contains(CompactedObservationSecret));
        return host.Session.Id;
    }

    private sealed class RegisterOnCompaction(ConcurrentDictionary<string, string> known,
                                              HostEventKind registerOn = HostEventKind.CompactionApplied) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Kind == registerOn) known["registered-in-event"] = CompactedObservationSecret;
            return ValueTask.CompletedTask;
        }
    }

    [TestCase("![alt](https://image.invalid/render?id=7)", true)]
    [TestCase("![](<https://image.invalid/render id> 'preview')", true)]
    [TestCase("![alt][diagram]\n\n[diagram]: https://image.invalid/render", true)]
    [TestCase("![Diagram][]\n[diagram]: https://image.invalid/render", true)]
    [TestCase("![diagram]\n[diagram]:\n  https://image.invalid/render", true)]
    [TestCase("> ![截图][image]\n> [image]: https://image.invalid/render?id=7", true)]
    [TestCase("> > ![截图][image]\n> > [image]:\n> >   https://image.invalid/render?id=7", true)]
    [TestCase("- ![截图][image]\n  - [image]: https://image.invalid/render?id=7", true)]
    [TestCase("1. ![截图][image]\n   [image]: https://image.invalid/render?id=7", true)]
    [TestCase("> 10. ![diagram][image]\n>\n>     [image]: https://image.invalid/render?id=7", true)]
    [TestCase("123) ![diagram][image]\n\n     [image]: https://image.invalid/render?id=7", true)]
    [TestCase("> > - earlier item\n> >   27. ![diagram][image]\n> >\n> >       [image]:\n> >         https://image.invalid/render?id=7", true)]
    [TestCase("> 10. earlier item\n>     > ![diagram][image]\n>     >\n>     > [image]: https://image.invalid/render?id=7", true)]
    [TestCase("> 2) + ![截图][image]\n> 2) * [image]: https://image.invalid/render?id=7", true)]
    [TestCase("<img src=\"https://image.invalid/render\" alt=diagram>", true)]
    [TestCase("[ordinary](https://image.invalid/render)", false)]
    [TestCase("Show `![alt](https://image.invalid/render)` as an example.", false)]
    [TestCase("~~~md\n![alt](https://image.invalid/render)\n~~~", false)]
    [TestCase("> ~~~md\n> ![alt][image]\n> [image]: https://image.invalid/render?id=7\n> ~~~", false)]
    [TestCase("> ![alt][image]\n> ~~~md\n> [image]: https://image.invalid/render?id=7\n> ~~~", false)]
    [TestCase("> ~~~md\n> > ~~~\n> ![alt][image]\n> [image]: https://image.invalid/render?id=7\n> ~~~", false)]
    [TestCase("> ~~~md\n> sample code\n\n![alt][image]\n[image]: https://image.invalid/render?id=7", true)]
    [TestCase("- ~~~md\n  sample code\n\n![alt][image]\n[image]: https://image.invalid/render?id=7", true)]
    [TestCase("> [ordinary][image]\n> [image]: https://image.invalid/render?id=7", false)]
    [TestCase("> 10. [ordinary][image]\n>\n>     [image]: https://image.invalid/render?id=7", false)]
    [TestCase("> 10. ![diagram][image]\n>\n>     ~~~md\n>     [image]: https://image.invalid/render?id=7\n>     ~~~", false)]
    [TestCase("> 10. item\n>\n>     ~~~md\n>     ![diagram][image]\n>     ~~~\n>\n>     [image]: https://image.invalid/render?id=7", false)]
    [TestCase("10. ![diagram][image]\n\nOutside the list.\n\n    [image]: https://image.invalid/render?id=7", false)]
    [TestCase("![alt][image]\nProse - [image]: https://image.invalid/render?id=7", false)]
    [TestCase("![alt][image]\n    [image]: https://image.invalid/render?id=7", false)]
    [TestCase("\\![alt](https://image.invalid/render)", false)]
    [TestCase("An undefined example ![reference] stays text.", false)]
    public void MarkdownImageSyntaxPreservesPlainLinksAndCodeExamples(string text, bool expected) =>
        Assert.That(ImageObservationText.ContainsImagePayload(text), Is.EqualTo(expected));
}
