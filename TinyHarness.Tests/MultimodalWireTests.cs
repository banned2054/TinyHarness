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
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public sealed class MultimodalWireTests
{
    private const string FirstPng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC";
    private const string SecondJpeg =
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
