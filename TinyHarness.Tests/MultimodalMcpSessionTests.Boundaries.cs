using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using static TinyHarness.Tests.MultimodalVisionModelTests;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalMcpSessionTests
{
    [Test]
    public async Task DeclaredImageRangeMatchesDispatch([Values(1, 2)] int count)
    {
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver { RequireComparison = true };
        var token = TestContext.CurrentContext.CancellationToken;
        await receiver.AddAsync(fixture, "images-v1", false, false, token);
        var input = CreateImages();
        var model = new FakeChatClient();
        EnqueueTool(model, References(input)[..count], "Compare these images.", "compare");
        model.Enqueue(FakeChatClient.Text("Done."));
        var approver = new McpApprover();
        using var host = Host(fixture, store, model, approver, "images-v1", false);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = (await host.SubmitTurnAsync(input, token)).Result!;
        var tool = model.RequestLog[0].Tools!.Single(item => item.Name == "inspect_media");
        var attachments = tool.Parameters["properties"]!["attachments"]!;
        Assert.That(attachments["minItems"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That(attachments["maxItems"]!.GetValue<int>(), Is.EqualTo(4));
        Assert.That(run.Status, Is.EqualTo(count == 1 ? AgentStatus.Failed : AgentStatus.Completed), run.Error);
        Assert.That(approver.Requests, Has.Count.EqualTo(count == 1 ? 0 : 1));
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(count == 1 ? 0 : 1));
        if (count == 2) Assert.That((await receiver.ReceiptAsync(token))["images"]!.AsArray(), Has.Count.EqualTo(2));
    }

    [Test]
    public Task PreReadCancelledAtFinalDispatchIsNotStarted() => CheckFinalDispatchAsync(true, "cancel");

    [Test]
    public Task ChangedTargetAtFinalDispatchIsNotStarted([Values] bool preRead, [Values("server", "mapping")] string change) =>
        CheckFinalDispatchAsync(preRead, change);

    private static async Task CheckFinalDispatchAsync(bool preRead, string change)
    {
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver();
        var token = TestContext.CurrentContext.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var server = await receiver.AddAsync(fixture, "image-v1", false, false, token);
        var input = Input("image-v1");
        var model = Model(input, preRead);
        var approver = new McpApprover();
        var reading = false;
        var checks = 0;
        Action? mutate = null;
        var guard = new PermissionCompositionGuard("stable", () =>
        {
            // 编码后先复核图片目标，再进入外部派发守卫。
            if (reading && ++checks == 2) mutate!();
            return "stable";
        });
        using var host = new ChatSessionHost(fixture.Workspace.Root, Identity, Options(), model, new ToolRegistry([]),
                                             "system", fixture.Engine, approver, compositionGuard: guard,
                                             sessionWriterFactory: id => store.CreateWriter(id),
                                             mcpTools: fixture.CreateProvider());
        host.ConfigureImageAssistance(Config(fixture, "image-v1", preRead), null);
        mutate = change switch
        {
            "cancel" => stop.Cancel,
            "server" => () => fixture.Source.Set(server with { Enabled = false }),
            _ => () => host.ConfigureImageAssistance(Config(fixture, "images-v1", preRead), null)
        };
        host.BeforeImageReadForTests = (_, _) =>
        {
            reading = true;
            return Task.CompletedTask;
        };
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = (await host.SubmitTurnAsync(input, stop.Token)).Result!;
        Assert.That(checks, Is.GreaterThanOrEqualTo(2));
        if (change == "cancel") Assert.That(run.Status, Is.EqualTo(AgentStatus.Cancelled), run.Error);
        else if (preRead) Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed), run.Error);
        Assert.That(approver.Requests, Has.Count.EqualTo(1));
        if (preRead) Assert.That(model.Requests, Is.Zero);
        Assert.That(run.ToolExecutions, Is.Zero);
        Assert.That(await receiver.MethodsAsync(token), Does.Not.Contain("tools/call"));
        var saved = await store.ReadAsync(host.Session.Id, token);
        Assert.That(saved.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.NotDispatched));
        Assert.That(SessionResume.Restore(saved, fixture.Workspace.Root, "system").NeedsInspection, Is.Null);
    }
}
