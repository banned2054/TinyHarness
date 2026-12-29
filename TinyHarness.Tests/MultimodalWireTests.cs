using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed class MultimodalWireTests
{
    private const string FirstPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC";
    internal const string SecondJpeg =
        "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/" +
        "2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/" +
        "wAARCAACAAIDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAb/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFAEBAAAAAAAAAAAAAAAAAAAABv/" +
        "EABQRAQAAAAAAAAAAAAAAAAAAAAD/2gAMAwEAAhEDEQA/AIoAaD3/2Q==";
    private const string ThirdPng = "iVBORw0KGgoAAAANSUhEUgAAAAMAAAADCAIAAADZSiLoAAAAF0lEQVR42mNkYPjPwMDAwMDAxAADCBYAG10BBWEMjmgAAAAASUVORK5CYII=";

    [TestCase(ChatApiKind.ChatCompletions, false)]
    [TestCase(ChatApiKind.ChatCompletions, true)]
    [TestCase(ChatApiKind.Responses, false)]
    [TestCase(ChatApiKind.Responses, true)]
    public async Task NativeImageRequest_PreservesImageBytesAndContentOrder(ChatApiKind api, bool imageOnly)
    {
        var responses = api == ChatApiKind.Responses;
        using var replay = new ModelHttpReplay(responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("done")
            : "data: [DONE]\n\n");
        using var http = new HttpClient(replay, disposeHandler: false);
        const string model = "offline-vision";
        using var client = ModelHttpReplay.CreateClient(http, api, model, "http://127.0.0.1/v1/", "test-key");

        var a = new ProjectedUserContent.Image(Convert.FromBase64String(FirstPng), "image/png");
        var b = new ProjectedUserContent.Image(Convert.FromBase64String(SecondJpeg), "image/jpeg");
        var c = new ProjectedUserContent.Image(Convert.FromBase64String(ThirdPng), "image/png");
        IReadOnlyList<ProjectedUserContent> parts = imageOnly
            ? [c]
            : [new ProjectedUserContent.Text("期望效果 "), c, new ProjectedUserContent.Text("\n初次打开 "), a,
               new ProjectedUserContent.Text("，点击保存后 "), b, new ProjectedUserContent.Text("。比较 "), c,
               new ProjectedUserContent.Text("。")];
        var request = new ChatCompletionRequest
        {
            Model = model,
            Messages = [ChatMessage.User(imageOnly ? "[图3]" : "期望效果 [图3]\n初次打开 [图1]，点击保存后 [图2]。比较 [图3]。")],
            UserContent = new Dictionary<int, IReadOnlyList<ProjectedUserContent>> { [0] = parts }
        };
        await foreach (var _ in client.CompleteAsync(request, TestContext.CurrentContext.CancellationToken)) { }

        using var body = JsonDocument.Parse(TestAssert.Single(replay.Requests));
        var message = TestAssert.Single(body.RootElement.GetProperty(responses ? "input" : "messages").EnumerateArray());
        Assert.That(message.GetProperty("role").GetString(), Is.EqualTo("user"));
        var content = message.GetProperty("content");
        Assert.That(content.GetArrayLength(), Is.EqualTo(parts.Count));

        for (var index = 0; index < parts.Count; index++)
        {
            var actual = content[index];
            var type = actual.GetProperty("type").GetString();
            if (parts[index] is ProjectedUserContent.Text text)
            {
                Assert.That(type, Is.EqualTo(responses ? "input_text" : "text"));
                Assert.That(actual.GetProperty("text").GetString(), Is.EqualTo(text.Value));
                continue;
            }

            var image = (ProjectedUserContent.Image)parts[index];
            Assert.That(type, Is.EqualTo(responses ? "input_image" : "image_url"));
            var url = actual.GetProperty("image_url");
            var data = (responses ? url : url.GetProperty("url")).GetString()!;
            var prefix = $"data:{image.MimeType};base64,";
            Assert.That(data.StartsWith(prefix, StringComparison.Ordinal), Is.True, $"Image MIME at part {index}");
            var decoded = Convert.FromBase64String(data[prefix.Length..]);
            Assert.That(SHA256.HashData(decoded), Is.EqualTo(SHA256.HashData(image.Bytes.Span)), $"Image at part {index}");
        }
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task EncodedImageRequestOverLimit_IsRejectedBeforeTransport(ChatApiKind api)
    {
        using var replay = new ModelHttpReplay(api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("done")
            : MicrosoftAiChatClientTests.CompleteTextSse("done"));
        using var http = new HttpClient(new ModelImageBodyLimitHandler(replay, maxBytes: 64));
        using var client = ModelHttpReplay.CreateClient(http, api, "offline-vision", "http://127.0.0.1/v1/", "test-key");
        var image = new ProjectedUserContent.Image(Convert.FromBase64String(FirstPng), "image/png");
        var request = new ChatCompletionRequest
        {
            Model = "offline-vision",
            Messages = [ChatMessage.User("[图1]")],
            UserContent = new Dictionary<int, IReadOnlyList<ProjectedUserContent>> { [0] = [image] }
        };
        var token = TestContext.CurrentContext.CancellationToken;
        var error = await Assert.CatchAsync(async () =>
        {
            await foreach (var _ in client.CompleteAsync(request, token)) { }
        });
        Assert.That(error!.ToString(), Does.Contain("encoded image request exceeds"));
        Assert.That(replay.Requests, Is.Empty);
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task NativeImageRequest_ReachesLocalHttpReceiver(ChatApiKind api)
    {
        using var server = new MockSseServer();
        server.Start();
        var response = api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("done")
            : MicrosoftAiChatClientTests.CompleteTextSse("done");
        server.EnqueueRaw(response);
        const string model = "offline-vision";
        var client = ModelClientFactory.Create(model, server.BaseUrl, "test-key", api);
        using var lifetime = (IDisposable)client;
        var image = new ProjectedUserContent.Image(Convert.FromBase64String(FirstPng), "image/png");
        var request = new ChatCompletionRequest
        {
            Model = model,
            Messages = [ChatMessage.User("[图1]")],
            UserContent = new Dictionary<int, IReadOnlyList<ProjectedUserContent>> { [0] = [image] }
        };
        await foreach (var _ in client.CompleteAsync(request, TestContext.CurrentContext.CancellationToken)) { }
        var sent = TestAssert.Single(server.Requests);
        Assert.That(sent.Path, Is.EqualTo(api == ChatApiKind.Responses ? "/v1/responses" : "/v1/chat/completions"));
        Assert.That(sent.Body, Does.Contain($"data:image/png;base64,{FirstPng}"));
    }

    [TestCase(ChatApiKind.ChatCompletions)]
    [TestCase(ChatApiKind.Responses)]
    public async Task NativeImageTurn_RestoresOriginalsAndResendsInRecordedOrder(ChatApiKind api)
    {
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        using var workspace = new TestTempDir();
        var cancellation = TestContext.CurrentContext.CancellationToken;
        const string modelName = "offline-vision";
        const string endpoint = "http://127.0.0.1/v1/";
        var identity = new SessionModelIdentity(modelName, endpoint, api);
        var options = new AgentOptions { Model = modelName, MaxAgentSteps = 8, DefaultToolTimeoutSeconds = 30 };
        var a = Attachment(FirstPng, "image/png", 1);
        var b = Attachment(SecondJpeg, "image/jpeg", 2);
        var c = Attachment(ThirdPng, "image/png", 3);
        var content = new UserImageInput(Guid.NewGuid(),
                                        [UserInputPart.FromText("期望 "), UserInputPart.FromImage(c.Image.Id),
                                         UserInputPart.FromText("\n对照 "), UserInputPart.FromImage(a.Image.Id),
                                         UserInputPart.FromText("、"), UserInputPart.FromImage(b.Image.Id),
                                         UserInputPart.FromImage(c.Image.Id)],
                                        [a.Image, b.Image, c.Image]);
        var input = new PreparedUserImageInput(content, new[] { a, b, c }
            .ToImmutableDictionary(pair => pair.Image.Id, pair => pair.Bytes));
        var response = api == ChatApiKind.Responses
            ? MicrosoftAiChatClientResponsesTests.TextSse("done")
            : MicrosoftAiChatClientTests.CompleteTextSse("done");
        using var replay = new ModelHttpReplay(response, response);
        using var http = new HttpClient(replay, disposeHandler: false);
        string sessionId;

        using (var client = ModelHttpReplay.CreateClient(http, api, modelName, endpoint, "test-key"))
        using (var host = new ChatSessionHost(workspace.Root, identity, options, client, new ToolRegistry([]), "sys",
                                             sessionWriterFactory: id => store.CreateWriter(id)))
        {
            sessionId = host.Session.Id;
            await host.ChangeModelAsync(new SessionModelBinding(identity, client, null, null, ownsClient: false)
            {
                SupportsImageInput = true
            }, cancellation);
            var run = await host.SubmitTurnAsync(input, cancellation);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
            Assert.That(host.PersistenceWarning, Is.Null);
        }

        var snapshot = await store.ReadAsync(sessionId, cancellation);
        var restored = SessionResume.Restore(snapshot, workspace.Root, identity, "sys");
        Assert.That(restored.Session.Turns.Single().ImageInput!.Input.Matches(content), Is.True);
        var history = await store.ReadHistoryItemsAsync(sessionId, cancellation);
        Assert.That(history.Single(item => item.Kind == "user").ImageInput!.Matches(content), Is.True);
        var rows = await store.ReadRowsAsync(sessionId, cancellation);
        Assert.That(rows, Has.Some.StartsWith("session_image_input|"));
        var journal = string.Join(Environment.NewLine, rows);
        Assert.That(journal, Does.Not.Contain("data:image/"));
        Assert.That(journal, Does.Not.Contain(FirstPng).And.Not.Contain(SecondJpeg).And.Not.Contain(ThirdPng));

        using (var client = ModelHttpReplay.CreateClient(http, api, modelName, endpoint, "test-key"))
        using (var host = new ChatSessionHost(restored.Session, restored.Context, options, client, new ToolRegistry([]),
                                             "sys", sessionWriter:
                                             await store.ResumeAsync(sessionId, null, cancellation)))
        {
            await host.ChangeModelAsync(new SessionModelBinding(identity, client, null, null, ownsClient: false)
            {
                SupportsImageInput = true
            }, cancellation);
            var run = await host.SubmitTurnAsync("follow up", cancellation);
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        }

        Assert.That(replay.Requests, Has.Count.EqualTo(2));
        foreach (var request in replay.Requests)
        {
            using var json = JsonDocument.Parse(request);
            var messages = json.RootElement.GetProperty(api == ChatApiKind.Responses ? "input" : "messages");
            var images = messages.EnumerateArray().Where(message => message.TryGetProperty("role", out var role) &&
                                                                    role.GetString() == "user")
                                 .SelectMany(message => message.GetProperty("content").ValueKind == JsonValueKind.Array
                                     ? message.GetProperty("content").EnumerateArray().ToArray() : [])
                                 .Where(part => part.TryGetProperty("image_url", out _))
                                 .Select(part => part.GetProperty("image_url"))
                                 .Select(value => (value.ValueKind == JsonValueKind.String ? value : value.GetProperty("url"))
                                                  .GetString()!.Split(',')[1]).ToArray();
            Assert.That(images, Is.EqualTo(new[] { ThirdPng, FirstPng, SecondJpeg, ThirdPng }));
        }

        var originals = Path.Combine(new SessionContentAttachmentStore(store.Database).ContentV2ImagesRoot, sessionId);
        Assert.That(Directory.EnumerateFiles(originals).Count(), Is.EqualTo(3));
        await SessionContentDeletion.DeleteProductionAsync(store.Database, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cancellation);
        Assert.That(Directory.Exists(originals), Is.False);
    }

    [TestCase(false, TestName = "ImageTokenBudget_FoldsOldGroupWithTextOnlySummary")]
    [TestCase(true, TestName = "EncodedImageBudget_FoldsOldGroupWithTextOnlySummary")]
    public async Task ImageBudget_FoldsOldGroupWithTextOnlySummary(bool encodedByteLimit)
    {
        var options = ImageBudgetOptions(encodedByteLimit);
        var context = new ConversationContext(options.Context);
        var oldImage = BudgetImageMessage(encodedByteLimit ? 1 : 3400, encodedByteLimit ? 3 : 1);
        var oldCall = new ChatToolCall("old_call", "lookup", "{}");
        context.Append(ChatMessage.System("sys"));
        context.Append(oldImage);
        context.Append(ChatMessage.Assistant(string.Empty, [oldCall]));
        context.Append(ChatMessage.Tool("lookup", oldCall.Id, "old tool result"));
        if (encodedByteLimit) context.Append(BudgetImageMessage(1, 1));
        context.Append(ChatMessage.Assistant("inspection answer"));
        context.Append(ChatMessage.User("recent question"));
        context.Append(ChatMessage.Assistant("recent answer"));

        var recent = SingleImageInput();
        var readImages = new List<Guid>();
        var client = new FakeChatClient();
        // 字节超限时即使交接使 token 估算增长，删除旧原图也能让请求容纳。
        client.Enqueue(FakeChatClient.Text(encodedByteLimit ? new string('s', 6800) : "Previous inspection recorded."));
        client.Enqueue(FakeChatClient.Text("done"));
        var events = new TestHostEventSink();
        var loop = new AgentLoop(client, new ToolRegistry([]), options, null, null, events: events, context: context)
        {
            ImageProjection = new UserImageRequestProjection(1, (image, _) =>
            {
                readImages.Add(image.Id);
                return Task.FromResult(recent.Originals[image.Id].ToArray());
            })
        };

        var result = await loop.RunTurnAsync("sys", ImageMessage(recent.Input, 1),
                                             TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(result.Compactions, Is.EqualTo(1));
        var change = TestAssert.Single(events.Compactions());
        if (encodedByteLimit)
        {
            var budget = options.Context!;
            Assert.That(change.BeforeTokens + budget.ReservedOutputTokens, Is.LessThan(budget.ContextWindowTokens * 0.9));
            Assert.That(change.AfterTokens, Is.GreaterThan(change.BeforeTokens));
        }
        Assert.That(client.RequestLog, Has.Count.EqualTo(2));
        var summary = client.RequestLog[0];
        Assert.That(summary.UserContent, Is.Null);
        Assert.That(summary.Messages.All(message => message.ImageInput is null), Is.True);
        Assert.That(summary.Messages[1].Content, Is.EqualTo(oldImage.Content));
        Assert.That(summary.Messages[2].ToolCalls!.Single().Id, Is.EqualTo(oldCall.Id));
        Assert.That(summary.Messages[3].ToolCallId, Is.EqualTo(oldCall.Id));
        Assert.That(summary.Messages[^1].Content, Does.Contain("CONTEXT CHECKPOINT COMPACTION"));

        var request = client.RequestLog[1];
        Assert.That(request.Messages.Any(message => message.ToolCallId == oldCall.Id || message.ToolCalls is not null),
                    Is.False);
        Assert.That(request.Messages.TakeLast(4).Select(message => message.Content),
                    Is.EqualTo(new[] { "inspection answer", "recent question", "recent answer", "[图1]" }));
        var projected = TestAssert.Single(request.UserContent!);
        Assert.That(projected.Key, Is.EqualTo(request.Messages.Count - 1));
        Assert.That(TestAssert.Single(projected.Value), Is.TypeOf<ProjectedUserContent.Image>());
        Assert.That(readImages, Is.EqualTo(new[] { recent.Input.Attachments[0].Id }));
        Assert.That(context.Messages[1], Is.SameAs(oldImage));
    }

    [Test]
    public async Task OversizedActiveImageTokens_AreRejectedBeforeReadingOrSending()
    {
        var client = new FakeChatClient();
        var loop = new AgentLoop(client, new ToolRegistry([]), ImageBudgetOptions(encodedByteLimit: false))
        {
            ImageProjection = new UserImageRequestProjection(1, (_, _) =>
                throw new AssertionException("Oversized images should be rejected before reading originals."))
        };

        var result = await loop.RunTurnAsync("sys", BudgetImageMessage(3400, 1),
                                             TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Error, Does.Contain("exceeds the model window"));
        Assert.That(client.RequestLog, Is.Empty);
    }

    [Test]
    public async Task EncodedImageBudget_StillOversizedAfterFoldRejectsOrdinaryRequest()
    {
        var options = ImageBudgetOptions(encodedByteLimit: true);
        var context = new ConversationContext(options.Context);
        context.Append(ChatMessage.System("sys"));
        context.Append(BudgetImageMessage(1, 1));
        context.Append(ChatMessage.Assistant("older answer"));
        context.Append(ChatMessage.User("middle question"));
        context.Append(ChatMessage.Assistant("middle answer"));
        context.Append(BudgetImageMessage(1, 2));
        context.Append(ChatMessage.Assistant("recent answer"));
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("Older inspection summarized."));
        var loop = new AgentLoop(client, new ToolRegistry([]), options, null, null, context: context)
        {
            ImageProjection = new UserImageRequestProjection(1, (_, _) =>
                throw new AssertionException("Oversized images should be rejected before reading originals."))
        };

        var result = await loop.RunTurnAsync("sys", BudgetImageMessage(1, 2),
                                             TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Compactions, Is.EqualTo(1));
        Assert.That(result.Error, Does.Contain("encoded image limit"));
        var summary = TestAssert.Single(client.RequestLog);
        Assert.That(summary.Messages[^1].Content, Does.Contain("CONTEXT CHECKPOINT COMPACTION"));
        Assert.That(summary.UserContent, Is.Null);
    }

    [Test]
    public async Task ImageProjection_OldTargetImagesStayTextOnNewVisualTarget()
    {
        var options = ImageBudgetOptions(encodedByteLimit: false);
        var context = new ConversationContext(options.Context);
        var oldImage = BudgetImageMessage(3400, 1);
        context.Append(ChatMessage.System("sys"));
        context.Append(oldImage);
        context.Append(ChatMessage.Assistant("previous visual answer"));

        var recent = SingleImageInput();
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.Text("done"));
        var loop = new AgentLoop(client, new ToolRegistry([]), options, null, null, context: context)
        {
            ImageProjection = new UserImageRequestProjection(2, (image, _) =>
                Task.FromResult(recent.Originals[image.Id].ToArray()))
        };

        var result = await loop.RunTurnAsync("sys", ImageMessage(recent.Input, 2),
                                             TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(result.Compactions, Is.Zero);
        var request = TestAssert.Single(client.RequestLog);
        Assert.That(request.Messages[1].Content, Does.StartWith(oldImage.Content).And.Contain("were not sent"));
        Assert.That(request.Messages[1].ImageInput, Is.Null);
        Assert.That(TestAssert.Single(request.UserContent!).Key, Is.EqualTo(3));
        Assert.That(context.Messages[1], Is.SameAs(oldImage));
    }

    [Test]
    public async Task UnavailableImageNotice_CanTriggerFoldBeforeTextRequest()
    {
        var history = new[]
        {
            ChatMessage.System("sys"),
            BudgetImageMessage(1, 1),
            ChatMessage.Assistant(new string('a', 800)),
            ChatMessage.User("middle question"),
            ChatMessage.Assistant(new string('b', 1200)),
            ChatMessage.User("recent question"),
            ChatMessage.Assistant("recent answer")
        };
        const int reserved = 32;
        const string followUp = "continue via text";
        var window = TokenEstimator.EstimateMessages(history.Append(ChatMessage.User(followUp))) + reserved + 4;
        var options = ImageBudgetOptions(encodedByteLimit: false) with
        {
            Context = new ContextOptions
            {
                ContextWindowTokens = window,
                CompactionThresholdTokens = window,
                ReservedOutputTokens = reserved,
                SummaryTokens = 80,
                RetainedUserMessageTokens = 0
            }
        };
        var context = new ConversationContext(options.Context);
        foreach (var message in history) context.Append(message);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("Previous answer summarized."));
        model.Enqueue(FakeChatClient.Text("done"));
        var loop = new AgentLoop(model, new ToolRegistry([]), options, null, null, context: context);

        var result = await loop.RunTurnAsync("sys", followUp, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed), result.Error);
        Assert.That(result.Compactions, Is.EqualTo(1));
        Assert.That(model.RequestLog, Has.Count.EqualTo(2));
        Assert.That(model.RequestLog[0].Messages[1].Content, Does.Contain("were not sent"));
        Assert.That(model.RequestLog[0].UserContent, Is.Null);
        Assert.That(model.RequestLog[1].Messages[^1].Content, Is.EqualTo(followUp));
        Assert.That(TokenEstimator.EstimateMessages(model.RequestLog[1].Messages) + reserved, Is.LessThanOrEqualTo(window));
        Assert.That(context.Messages[1], Is.SameAs(history[1]));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task HostImageBudget_SeparatesRejectedOrFailedInputAcrossReopen(bool summaryFails)
    {
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        using var workspace = new TestTempDir();
        var token = TestContext.CurrentContext.CancellationToken;
        var identity = new SessionModelIdentity("offline-vision", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var options = ImageBudgetOptions(encodedByteLimit: true);
        var originals = LargeImageBytes();
        var first = TwoLargeImages(originals);
        var overBudget = TwoLargeImages(originals);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.Text("first answer"));
        if (summaryFails)
        {
            model.Enqueue(FakeChatClient.Text("second answer"));
            model.Enqueue(FakeChatClient.Text("third answer"));
            model.Enqueue(FakeChatClient.Text(string.Empty));
        }
        model.Enqueue(FakeChatClient.Text("continued in the same host"));

        string id;
        using (var host = new ChatSessionHost(workspace.Root, identity, options, model, new ToolRegistry([]), "sys",
                                             sessionWriterFactory: sessionId => store.CreateWriter(sessionId)))
        {
            id = host.Session.Id;
            await host.ChangeModelAsync(new SessionModelBinding(identity, model, options.Context, null, ownsClient: false)
            {
                SupportsImageInput = true
            }, token);
            Assert.That((await host.SubmitTurnAsync(first, token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
            if (summaryFails)
            {
                Assert.That((await host.SubmitTurnAsync("second question", token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
                Assert.That((await host.SubmitTurnAsync("third question", token)).Result?.Status, Is.EqualTo(AgentStatus.Completed));
                var failed = await host.SubmitTurnAsync(overBudget, token);
                Assert.That(failed.Result?.Status, Is.EqualTo(AgentStatus.Failed));
                Assert.That(failed.Result?.Error, Does.Contain("encoded image limit"));
                Assert.That(model.RequestLog[3].Messages[^1].Content, Does.Contain("CONTEXT CHECKPOINT COMPACTION"));
                Assert.That(model.RequestLog[3].UserContent, Is.Null);
            }
            else
            {
                var error = await TestAssert.ThrowsAsync<InvalidDataException>(() => host.SubmitTurnAsync(overBudget, token));
                Assert.That(error.Message, Does.Contain("encoded image limit"));
                Assert.That(host.Session.Turns, Has.Count.EqualTo(1));
                Assert.That(model.Requests, Is.EqualTo(1));
            }

            var continued = await host.SubmitTurnAsync("keep going with text", token);
            Assert.That(continued.Result?.Status, Is.EqualTo(AgentStatus.Completed), continued.Result?.Error);
            Assert.That(model.Requests, Is.EqualTo(summaryFails ? 5 : 2));
        }

        using var reopened = await store.ResumeAsync(id, null, token);
        var snapshot = await store.ReadAsync(id, token);
        Guid[] expectedIds = summaryFails ? [first.Input.Id, overBudget.Input.Id] : [first.Input.Id];
        var canonicalIds = snapshot.Conversation!.Messages.Where(message => message.ImageInputId.HasValue)
                                   .Select(message => message.ImageInputId!.Value);
        Assert.That(canonicalIds, Is.EqualTo(expectedIds));
        var history = await store.ReadHistoryItemsAsync(id, token);
        Assert.That(history.Where(item => item.ImageInput is not null).Select(item => item.ImageInput!.Id),
                    Is.EqualTo(expectedIds));
        var imageDirectory = Path.Combine(new SessionContentAttachmentStore(store.Database).ContentV2ImagesRoot, id);
        Assert.That(Directory.EnumerateFiles(imageDirectory).Count(), Is.EqualTo(summaryFails ? 4 : 2));

        var restored = SessionResume.Restore(snapshot, workspace.Root, identity, "sys");
        var resumedModel = new FakeChatClient();
        resumedModel.Enqueue(FakeChatClient.Text("continued after reopen"));
        using var resumed = new ChatSessionHost(restored.Session, restored.Context, options, resumedModel,
                                                new ToolRegistry([]), "sys", sessionWriter: reopened);
        await resumed.ChangeModelAsync(new SessionModelBinding(identity, resumedModel, options.Context, null, ownsClient: false)
        {
            SupportsImageInput = true
        }, token);
        var result = await resumed.SubmitTurnAsync("keep going after reopen", token);
        Assert.That(result.Result?.Status, Is.EqualTo(AgentStatus.Completed), result.Result?.Error);
        var request = TestAssert.Single(resumedModel.RequestLog);
        Assert.That(request.Messages.Where(message => message.ImageInput is not null)
                           .Select(message => message.ImageInput!.Input.Id), Is.EqualTo(new[] { first.Input.Id }));
        Assert.That(TestAssert.Single(request.UserContent!).Value.OfType<ProjectedUserContent.Image>().Count(), Is.EqualTo(2));
        var imageLabels = first.Input.ValidateAndGetText();
        Assert.That(request.Messages.Count(message => message.Role == ChatRole.User && message.Content == imageLabels), Is.EqualTo(1));
        Assert.That(request.Messages.Any(message => message.Content.Contains("were not sent", StringComparison.Ordinal)), Is.False);
    }

    internal static ImmutableArray<byte> LargeImageBytes()
    {
        var bytes = new byte[UserImageInput.MaxImageBytes];
        Convert.FromBase64String(FirstPng).CopyTo(bytes, 0);
        return ImmutableArray.CreateRange(bytes);
    }

    internal static PreparedUserImageInput TwoLargeImages(ImmutableArray<byte> bytes)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan()));
        var first = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", bytes.Length, digest, 1, 1);
        var second = first with { Id = Guid.NewGuid(), Number = 2 };
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(first.Id), UserInputPart.FromImage(second.Id)],
                                       [first, second]);
        return new PreparedUserImageInput(input, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty
            .Add(first.Id, bytes).Add(second.Id, bytes));
    }

    private static AgentOptions ImageBudgetOptions(bool encodedByteLimit) => new()
    {
        Model = "offline-vision",
        MaxAgentSteps = 8,
        DefaultToolTimeoutSeconds = 30,
        Context = new ContextOptions
        {
            ContextWindowTokens = encodedByteLimit ? 16_000 : 1600,
            ReservedOutputTokens = 64,
            SummaryTokens = encodedByteLimit ? 1800 : 160,
            RetainedUserMessageTokens = 0
        }
    };

    private static ChatMessage BudgetImageMessage(int edge, int references)
    {
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", UserImageInput.MaxImageBytes,
                                            new string('0', 64), edge, edge);
        var parts = Enumerable.Repeat(UserInputPart.FromImage(image.Id), references).ToImmutableArray();
        return ImageMessage(new UserImageInput(Guid.NewGuid(), parts, [image]), 1);
    }

    private static ChatMessage ImageMessage(UserImageInput input, long modelEpoch) =>
        ChatMessage.User(input.ValidateAndGetText()) with
        {
            ImageInput = new SessionImageInputFact(SessionImageInputFact.SchemaName, "test-turn", null, modelEpoch, input)
        };

    internal static PreparedUserImageInput SingleImageInput()
    {
        var (image, bytes) = Attachment(FirstPng, "image/png", 1);
        return new PreparedUserImageInput(new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(image.Id)], [image]),
                                          ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(image.Id, bytes));
    }

    private static (UserImageAttachment Image, ImmutableArray<byte> Bytes) Attachment(string base64, string mime, int number)
    {
        var bytes = Convert.FromBase64String(base64);
        return (new UserImageAttachment(Guid.NewGuid(), number, mime, bytes.Length,
                                        Convert.ToHexStringLower(SHA256.HashData(bytes)), number, number),
                ImmutableArray.CreateRange(bytes));
    }
}
