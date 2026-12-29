using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalVisionModelTests
{
    [TestCase(ChatApiKind.ChatCompletions, "code")]
    [TestCase(ChatApiKind.ChatCompletions, "quote-code")]
    [TestCase(ChatApiKind.ChatCompletions, "list-code")]
    [TestCase(ChatApiKind.Responses, "code")]
    [TestCase(ChatApiKind.Responses, "quote-code")]
    [TestCase(ChatApiKind.Responses, "list-code")]
    public async Task MarkdownCodeInCompletedObservationReachesThePairedModelResult(ChatApiKind api, string kind)
    {
        const string url = "https://image.invalid/mm4-synthetic-render?asset=7";
        const string callId = "duplicate-call";
        using var store = await V3TestSessionStore.CreateAsync(Token);
        using var workspace = new TestTempDir();
        using var main = new VisionReceiver();
        using var vision = new VisionReceiver();
        var image = CreateImages();
        var refs = new[] { References(image)[2], References(image)[0] };
        var example = kind switch
        {
            "code" => $"Markdown example: `![diagram]({url})`",
            "quote-code" => $"> ~~~markdown\n> ![diagram]({url})\n> ~~~",
            "list-code" => $"- ~~~markdown\n  ![diagram]({url})\n  ~~~",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var observation = string.Join('\n', refs.Select(reference => $"{reference} observed: a colored area.")) + "\n" + example;
        var arguments = $$"""{"attachments":["{{refs[0]}}","{{refs[1]}}"],"question":"Compare the selected regions."}""";
        main.EnqueueRaw(api == ChatApiKind.Responses ? ResponsesImageToolCall(arguments, callId) : WireCall(arguments));
        main.EnqueueRaw(ObservationTextSse(api, "Observation delivered."));
        vision.EnqueueRaw(ObservationTextSse(api, observation));
        using var model = (MicrosoftAiChatClient)main.CreateClient(new UserProfile { Endpoint = main.BaseUrl, ChatApi = api },
                                                                   new UserProfileModel { Id = MainModel });
        var identity = new SessionModelIdentity(MainModel, main.BaseUrl, api);
        using var host = new ChatSessionHost(workspace.Root, identity, Options(), model, new ToolRegistry([]), SystemText,
                                             permissions: new PermissionEngine(workspace.Root),
                                             sessionWriterFactory: sessionId => store.CreateWriter(sessionId));
        var approvals = 0;
        host.CreateImageClientForTests = vision.CreateClient;
        host.ConfigureImageAssistance(Config(vision.BaseUrl, api), (_, _) => Task.FromResult(++approvals > 0),
                                      new TestCredentials());
        var run = await host.SubmitTurnAsync(image, Token);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed), run.Result?.Error);
        Assert.That(approvals, Is.EqualTo(1));
        Assert.That(vision.Requests, Has.Count.EqualTo(1));
        Assert.That(main.Requests, Has.Count.EqualTo(2));
        Assert.That(main.Requests.Last(), Does.Not.Contain("data:image/"));
        var saved = await store.ReadAsync(host.Session.Id, Token);
        var completed = saved.ImageObservations.Last();
        Assert.That(completed.Status, Is.EqualTo(ImageObservationStatus.Completed));
        Assert.That(completed.Output, Is.EqualTo(observation));

        using var wire = JsonDocument.Parse(main.Requests.Last());
        var responses = api == ChatApiKind.Responses;
        var result = wire.RootElement.GetProperty(responses ? "input" : "messages").EnumerateArray().Single(item =>
            item.TryGetProperty(responses ? "type" : "role", out var type) &&
            type.GetString() == (responses ? "function_call_output" : "tool"));
        Assert.That(result.GetProperty(responses ? "call_id" : "tool_call_id").GetString(), Is.EqualTo(callId));
        var resultText = result.GetProperty(responses ? "output" : "content").GetString()!;
        Assert.That(resultText, Does.Not.Contain("was withheld"));
        using var delivered = JsonDocument.Parse(resultText);
        Assert.That(delivered.RootElement.GetProperty("observation").GetString(), Is.EqualTo(completed.Output));
    }

    [TestCase("""{"observation":"\u006boffline-secret"}""", true)]
    [TestCase("""{"\u006boffline-secret":"field names are also checked"}""", true)]
    [TestCase("""{"observation":"\u0021[diagram](https://image.invalid/render)"}""", true)]
    [TestCase("""["data\u003aimage/png;base64,AAAA"]""", true)]
    [TestCase("""{"observation":"data\u003aimage/png;base64,AAAA"}""", true)]
    [TestCase("""{"observation":"\u0060![diagram](https://image.invalid/render)\u0060"}""", false)]
    [TestCase("""{"observation":""", true)]
    [TestCase("literal koffline-secret", true)]
    [TestCase("![diagram](https://image.invalid/render)", true)]
    [TestCase("[ordinary](https://image.invalid/render)", false)]
    [TestCase("ordinary diagnostic text", false)]
    public void ImageToolResultGuardChecksDecodedFieldsAndPlainText(string content, bool unsafeResult) =>
        Assert.That(ImageObservationText.IsUnsafeToolResult(content,
            text => text.Contains("koffline-secret", StringComparison.Ordinal)), Is.EqualTo(unsafeResult));

    private static string ObservationTextSse(ChatApiKind api, string text) => api == ChatApiKind.Responses
        ? MicrosoftAiChatClientResponsesTests.TextSse(text)
        : MicrosoftAiChatClientTests.CompleteTextSse(text);

    private static string ResponsesImageToolCall(string arguments, string callId)
    {
        var response = JsonNode.Parse(
            """{"id":"resp_image","object":"response","created_at":1,"status":"in_progress","model":"offline","output":[],"store":false}""")!.AsObject();
        var item = new JsonObject
        {
            ["type"] = "function_call", ["id"] = "fc_image", ["call_id"] = callId, ["name"] = "inspect_media",
            ["status"] = "in_progress", ["arguments"] = ""
        };
        var events = new List<string>
        {
            Event("response.created", 0, new JsonObject { ["response"] = response.DeepClone() }),
            Event("response.output_item.added", 1, new JsonObject { ["output_index"] = 0, ["item"] = item.DeepClone() }),
            Event("response.function_call_arguments.delta", 2, new JsonObject
            {
                ["output_index"] = 0, ["item_id"] = "fc_image", ["delta"] = arguments
            }),
            Event("response.function_call_arguments.done", 3, new JsonObject
            {
                ["output_index"] = 0, ["item_id"] = "fc_image", ["arguments"] = arguments, ["name"] = "inspect_media"
            })
        };
        item["arguments"] = arguments;
        item["status"] = "completed";
        events.Add(Event("response.output_item.done", 4, new JsonObject { ["output_index"] = 0, ["item"] = item.DeepClone() }));
        response["output"] = new JsonArray(item);
        response["status"] = "completed";
        events.Add(Event("response.completed", 5, new JsonObject { ["response"] = response }));
        return string.Concat(events);

        static string Event(string type, int sequence, JsonObject payload)
        {
            payload["type"] = type;
            payload["sequence_number"] = sequence;
            return $"event: {type}\ndata: {payload.ToJsonString()}\n\n";
        }
    }
}
