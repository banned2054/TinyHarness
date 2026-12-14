using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Session;
using static TinyHarness.Tests.MultimodalVisionModelTests;

namespace TinyHarness.Tests;

public sealed class MultimodalMcpImageTests
{
    [TestCase("unavailable")]
    [TestCase("read-only")]
    [TestCase("disabled")]
    [TestCase("stale-binding")]
    public async Task InvalidOrVoidedImageCallLeavesTheReceiverEmpty(string scenario)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var fixture = new McpProviderFixture();
        await using var receiver = new McpImageReceiver();
        var server = await receiver.AddAsync(fixture, "images-v1", false, false, deadline.Token);
        await using var discovered = await fixture.DiscoverAsync(cancellationToken: deadline.Token);
        if (scenario == "read-only") fixture.Access.SetReadOnly(true);
        var current = true;
        var input = CreateImages();
        var references = References(input);
        var images = new[] { 2, 0, 1 }.Select(index => new McpImageSelection(
            input.Input.Id, references[index], input.Input.Attachments[index])).ToArray();
        var tool = ((McpRunToolSet)discovered).BindImageTool("reference", "observe", "images-v1", mapping =>
            new McpImageToolBinding(new ToolDefinition
            {
                Name = "inspect_media", Description = "Read attached images.",
                Parameters = JsonNode.Parse("""{"type":"object","properties":{"question":{"type":"string"}}}""")!.AsObject()
            }, _ => { }, args => mapping.Freeze(args["question"]!.GetValue<string>(), images,
                (image, _) => Task.FromResult(input.Originals[image.Attachment.Id].ToArray())),
                _ => Task.FromResult(current)));
        var approver = new McpApprover(_ => scenario == "unavailable"
            ? ApprovalResolution.Unavailable("incomplete preview")
            : ApprovalResolution.Granted(GrantScope.SingleOperation))
        {
            OnPrompt = (_, _) =>
            {
                if (scenario == "disabled") fixture.Source.Set(server with { Enabled = false });
                if (scenario == "stale-binding") current = false;
                return Task.CompletedTask;
            }
        };
        var result = await McpDispatch.CallAsync(tool, fixture.Engine, approver, """{"question":"Compare images."}""", deadline.Token);

        var methods = await receiver.MethodsAsync(deadline.Token);
        Assert.That(methods, Does.Contain("tools/list"));
        Assert.That(methods, Does.Not.Contain("tools/call"));
        Assert.That(result.Run.ToolExecutions, Is.Zero);
        Assert.That(approver.Requests, Has.Count.EqualTo(scenario == "read-only" ? 0 : 1));
        Assert.That(result.Run.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
    }

    [TestCase("image-v1", ImageAssistanceTiming.OnDemand)]
    [TestCase("images-v1", ImageAssistanceTiming.PreRead)]
    public async Task ExplicitTargetRoundTripsAndInvalidMappingStaysUnavailable(string mapping, ImageAssistanceTiming timing)
    {
        using var fixture = new McpProviderFixture();
        var token = TestContext.CurrentContext.CancellationToken;
        fixture.AddServer("http://127.0.0.1:12345/mcp", "reference", "observe");
        var target = new ImageAssistanceMcp("reference", "observe", mapping);
        var image = new ImageAssistanceSettings { Backend = ImageAssistanceBackend.Mcp, Timing = timing, Mcp = target };
        var config = new UserConfig
        {
            Settings = new UserConfigSettings { Media = new MediaSettings { Image = image }, McpServers = fixture.Source.Current.Settings }
        };
        var path = Path.Combine(fixture.Workspace.Root, "config.json");
        await UserConfigStore.SaveAsync(path, config, token);
        var loaded = await UserConfigStore.LoadAsync(path, token);
        Assert.That(loaded.Settings!.Media!.Image, Is.EqualTo(image));
        var available = ChatSessionHost.DescribeImageAssistance(loaded);
        Assert.That(available.McpTarget, Is.EqualTo(target));
        Assert.That(available.Route, Is.EqualTo(timing == ImageAssistanceTiming.PreRead ? ImageInputRoute.PreRead : ImageInputRoute.OnDemand));

        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, token))!;
        json["settings"]!["media"]!["image"]!["mcp"]!["mapping"] = "images-v2";
        await File.WriteAllTextAsync(path, json.ToJsonString(), token);
        var rejected = await UserConfigStore.LoadAsync(path, token);
        Assert.That(rejected.Settings!.Media!.Image!.ConfigurationError, Is.Not.Empty);
        Assert.That(ChatSessionHost.DescribeImageAssistance(rejected).Route, Is.EqualTo(ImageInputRoute.Unavailable));
        await UserConfigStore.SaveAsync(path, rejected with { Settings = rejected.Settings with { MaxAgentSteps = 17 } }, token);
        Assert.That(await File.ReadAllTextAsync(path, token), Does.Contain("images-v2"));
    }

    [TestCase("missing-field")]
    [TestCase("extra-required")]
    [TestCase("wrong-type")]
    [TestCase("wrong-mime")]
    public void IncompatibleSchemaDoesNotBind(string fault)
    {
        var schema = JsonNode.Parse(McpImageReceiver.SingleSchema)!.AsObject();
        var fields = schema["properties"]!["image"]!["properties"]!.AsObject();
        switch (fault)
        {
            case "missing-field": fields.Remove("data"); break;
            case "extra-required": schema["required"]!.AsArray().Add("path"); break;
            case "wrong-type": fields["data"]!["type"] = "integer"; break;
            case "wrong-mime": fields["mimeType"]!["enum"]![0] = "image/gif"; break;
        }
        Assert.Throws<InvalidDataException>(() => McpImageMapping.Bind("image-v1", schema));
    }
}
