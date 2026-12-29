using System.Collections.Immutable;
using System.Security.Cryptography;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public sealed partial class MultimodalMcpSessionTests
{
    [TestCase("late-text")]
    [TestCase("large-json")]
    public async Task PreReadRequiresEvidenceWithinObservationBudget(string response)
    {
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver { Response = response };
        var token = TestContext.CurrentContext.CancellationToken;
        await receiver.AddAsync(fixture, "image-v1", false, false, token);
        var input = Input("image-v1");
        var model = Model(input, true);
        using var host = Host(fixture, store, model, new McpApprover(), "image-v1", true);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = (await host.SubmitTurnAsync(input, token)).Result!;
        var saved = await store.ReadAsync(host.Session.Id, token);
        var observation = saved.ImageObservations.Last();
        var restored = SessionResume.Restore(saved, fixture.Workspace.Root, "system");
        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(1));
        Assert.That(observation.Status, Is.EqualTo(ImageObservationStatus.Failed));
        Assert.That(observation.Output, Does.Contain("no readable observation").And.Not.Contain("detail"));
        Assert.That(run.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(model.Requests, Is.Zero);
        Assert.That(restored.Context.BuildRequestView(null).Any(message => message.ProjectedImageObservation is not null), Is.False);
    }

    [Test]
    public async Task UnsafeOrEmptyResultIsNotAnObservation(
        [Values("split", "structured", "empty", "oversized")] string response, [Values] bool preRead)
    {
        using var fixture = new McpProviderFixture();
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver { Response = response };
        var token = TestContext.CurrentContext.CancellationToken;
        await receiver.AddAsync(fixture, "image-v1", false, false, token);
        var input = Input("image-v1");
        var model = Model(input, preRead);
        var approver = new McpApprover();
        using var host = Host(fixture, store, model, approver, "image-v1", preRead);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = await host.SubmitTurnAsync(input, token);

        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(1), run.Result?.Error);
        var original = input.Input.Attachments.Single();
        var receipt = await receiver.ReceiptAsync(token);
        Assert.That(receipt["images"]![0]!["sha256"]!.GetValue<string>(), Is.EqualTo(original.Sha256));
        Assert.That(approver.Requests, Has.Count.EqualTo(1));
        Assert.That(model.Requests, Is.EqualTo(preRead ? 0 : 2), run.Result?.Error);
        var reason = response is "empty" or "oversized" ? "no readable observation" : "echoes submitted image data";
        if (preRead) Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        else Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain(reason));

        var snapshot = await store.ReadAsync(host.Session.Id, token);
        Assert.That(snapshot.ImageObservations.Last().Status, Is.EqualTo(ImageObservationStatus.Failed));
        Assert.That(snapshot.ImageObservations.Last().Output, Does.Contain(reason));
        var restored = SessionResume.Restore(snapshot, fixture.Workspace.Root, "system");
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.Context.BuildRequestView(null).Any(message => message.ProjectedImageObservation is not null), Is.False);
        var log = await ReadLogAsync(store, host, token);
        var encoded = Convert.ToBase64String(input.Originals[original.Id].AsSpan());
        foreach (var fragment in new[] { encoded[..24], encoded[^24..] })
        {
            Assert.That(log, Does.Not.Contain(fragment));
            Assert.That(fixture.Sink.Text, Does.Not.Contain(fragment));
            foreach (var message in model.RequestLog.SelectMany(request => request.Messages))
            {
                Assert.That(message.Content ?? "", Does.Not.Contain(fragment));
                foreach (var call in message.ToolCalls ?? [])
                    Assert.That(call.ArgumentsJson, Does.Not.Contain(fragment));
            }
        }
    }

    [Test]
    public async Task EncodedLimitIncludesRpcEnvelopeAndStdioNewline([Values] bool stdio)
    {
        var input = Jpeg(8192);
        var bytes = await SendAsync(input, stdio, McpImageMapping.MaximumEncodedRequestBytes, true);
        Assert.That(bytes, Is.GreaterThan(8192));
        Assert.That(await SendAsync(input, stdio, bytes, true), Is.EqualTo(bytes));
        await SendAsync(input, stdio, bytes - 1, false);
    }

    [TestCase(8 * 1024 * 1024, true)]
    [TestCase(8 * 1024 * 1024 + 1, false)]
    public async Task OriginalLimitIsCheckedBeforeApproval(int size, bool accepted)
    {
        Assert.That(McpImageMapping.MaximumEncodedRequestBytes, Is.EqualTo(12 * 1024 * 1024));
        await SendAsync(Jpeg(size), false, McpImageMapping.MaximumEncodedRequestBytes, accepted, accepted);
    }

    private static async Task<int> SendAsync(
        PreparedUserImageInput input, bool stdio, int limit, bool accepted, bool approved = true)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        using var fixture = new McpProviderFixture { Limits = new McpClientLimits { MaxImageRequestBytes = limit } };
        using var store = await V3TestSessionStore.CreateAsync(TestContext.CurrentContext.CancellationToken);
        await using var receiver = new McpImageReceiver();
        await receiver.AddAsync(fixture, "images-v1", stdio, false, token);
        var model = Model(input, false);
        var approver = new McpApprover();
        using var host = Host(fixture, store, model, approver, "images-v1", false);
        await host.ChangeApprovalModeAsync(SessionApprovalMode.HumanApproval, token);
        var run = await host.SubmitTurnAsync(input, token);

        var methods = await receiver.MethodsAsync(token);
        Assert.That(methods, Does.Contain("tools/list"), fixture.Sink.Text);
        Assert.That(approver.Requests.Count(request => request.IsExternalCall), Is.EqualTo(approved ? 1 : 0), run.Result?.Error);
        Assert.That(methods.Count(method => method == "tools/call"), Is.EqualTo(accepted ? 1 : 0), run.Result?.Error);
        Assert.That(run.Result!.ToolExecutions, Is.EqualTo(accepted ? 1 : 0));
        Assert.That(host.InspectionPending, Is.False);
        var log = await ReadLogAsync(store, host, token);
        var prefix = Convert.ToBase64String(input.Originals.Single().Value.AsSpan()[..48]);
        Assert.That(log, Does.Not.Contain(prefix));
        Assert.That(model.RequestLog.All(request => request.UserContent is null), Is.True);
        foreach (var message in model.RequestLog.SelectMany(request => request.Messages))
        {
            Assert.That(message.Content ?? "", Does.Not.Contain(prefix));
            foreach (var call in message.ToolCalls ?? []) Assert.That(call.ArgumentsJson, Does.Not.Contain(prefix));
        }

        if (!accepted)
        {
            Assert.That(log, Does.Not.Contain("offline image observation"));
            if (approved)
                Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain("transport limit"));
            else Assert.That(run.Result.Error, Does.Contain("image data limit"));
            return 0;
        }

        Assert.That(McpDispatch.ToolMessage(model.RequestLog.Last().Messages), Does.Contain("offline image observation"));
        Assert.That(log, Does.Contain("offline image observation"));
        var receipt = await receiver.ReceiptAsync(token);
        var image = receipt["images"]![0]!;
        Assert.That(image["length"]!.GetValue<int>(), Is.EqualTo(input.Input.Attachments.Single().ByteLength));
        Assert.That(image["sha256"]!.GetValue<string>(), Is.EqualTo(input.Input.Attachments.Single().Sha256));
        return receipt["wireBytes"]!.GetValue<int>();
    }

    private static PreparedUserImageInput Jpeg(int size)
    {
        // 在 SOI 后添加合法 COM 段，精确控制原件大小，保留原始像素和结束标记。
        var source = Convert.FromBase64String(MultimodalWireTests.SecondJpeg);
        var bytes = new byte[size];
        source.AsSpan(0, 2).CopyTo(bytes);
        var offset = 2;
        var remaining = size - source.Length;
        while (remaining > 0)
        {
            var count = Math.Min(remaining, 65535);
            if (remaining - count is > 0 and < 4) count -= 4;
            bytes[offset] = 0xff;
            bytes[offset + 1] = 0xfe;
            bytes[offset + 2] = (byte)((count - 2) >> 8);
            bytes[offset + 3] = (byte)(count - 2);
            offset += count;
            remaining -= count;
        }
        source.AsSpan(2).CopyTo(bytes.AsSpan(offset));
        var image = new UserImageAttachment(Guid.NewGuid(), 1, "image/jpeg", size,
                                             Convert.ToHexStringLower(SHA256.HashData(bytes)), 2, 2);
        var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromText("Compare "), UserInputPart.FromImage(image.Id)], [image]);
        return new PreparedUserImageInput(input, ImmutableDictionary<Guid, ImmutableArray<byte>>.Empty.Add(image.Id, [.. bytes]));
    }
}
