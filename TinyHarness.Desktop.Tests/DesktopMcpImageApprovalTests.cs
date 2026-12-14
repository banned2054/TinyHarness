using NUnit.Framework;
using System.Security.Cryptography;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopMcpImageApprovalTests
{
    [TestCase("allow")]
    [TestCase("deny")]
    [TestCase("cancel")]
    [TestCase("wide")]
    [TestCase("save")]
    public async Task FrozenImagesExpireAfterOneDecision(string action)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var shown = new TaskCompletionSource<DesktopApproval>(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = false;
        var provider = new DesktopApprovalProvider(card =>
        {
            if (card is null) withdrawn = true;
            else shown.SetResult(card);
            return ValueTask.CompletedTask;
        }, static text => text) { CanPreviewImageAsync = ComposerImageCodec.CanPreviewAsync };
        var request = Request();
        var wait = provider.PromptAsync(request, timeout.Token);
        await Task.WhenAny(wait, shown.Task);
        Assert.That(shown.Task.IsCompletedSuccessfully, Is.True);
        var card = await shown.Task;
        Assert.Multiple(() =>
        {
            Assert.That(card.IsExternalCall && card.IsImageObservation, Is.True);
            Assert.That(card.Summary, Does.Contain("vision").And.Contain("https://vision.invalid/mcp")
                                               .And.Contain("compare").And.Contain("images-v1"));
            Assert.That(card.Arguments, Is.EqualTo("  比较图三与图一\n完整问题  "));
            Assert.That(card.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            Assert.That(card.CanSavePersistentRule, Is.False);
            Assert.That(card.ImagePreviews.Count, Is.EqualTo(2));
            Assert.That(card.ImagePreviews[0].Label, Does.Contain("[图3]").And.Contain("image/png").And.Contain("字节"));
            Assert.That(card.ImagePreviews[1].Label, Does.Contain("[图1]"));
            Assert.That(card.ImagePreviews.All(item => item.IsPending), Is.True);
        });
        var grant = ApprovalResolution.Granted(GrantScope.SingleOperation);
        Assert.That(provider.Respond("expired", grant), Is.False);
        if (action == "cancel")
        {
            await timeout.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(async () => await wait);
        }
        else
        {
            var decision = action switch
            {
                "wide" => ApprovalResolution.Granted(GrantScope.Session),
                "save" => ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact),
                "deny" => ApprovalResolution.Denied("declined"),
                _ => grant
            };
            Assert.That(provider.Respond(card.Id, decision), Is.True);
            var expected = action is "wide" or "save" ? ApprovalResolutionKind.Unavailable : decision.Kind;
            Assert.That((await wait).Kind, Is.EqualTo(expected));
        }
        Assert.That(withdrawn, Is.True);
        Assert.That(provider.Respond(card.Id, grant), Is.False);
        Assert.That(card.ImagePreviews.Any(item => item.IsPending), Is.False);
    }

    [TestCase("redact")]
    [TestCase("control")]
    [TestCase("digest")]
    [TestCase("decode")]
    [TestCase("dimensions")]
    [TestCase("missing")]
    [TestCase("changed")]
    [TestCase("no-decoder")]
    [TestCase("no-plan")]
    public async Task IncompletePresentationNeverOffersApproval(string fault)
    {
        var count = 0;
        var provider = new DesktopApprovalProvider(_ =>
        {
            count++;
            throw new InvalidOperationException();
        }, text => fault == "redact" ? text.Replace("完整", "***", StringComparison.Ordinal) : text)
        {
            CanPreviewImageAsync = fault == "no-decoder" ? null : ComposerImageCodec.CanPreviewAsync
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await provider.PromptAsync(Request(fault), timeout.Token);
        Assert.That(result.Kind, Is.EqualTo(ApprovalResolutionKind.Unavailable));
        Assert.That(count, Is.Zero);
    }

    private static ApprovalRequest Request(string fault = "")
    {
        var bytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
        if (fault == "decode") bytes[0] = 0;
        var digest = fault == "digest" ? new string('0', 64) : Convert.ToHexStringLower(SHA256.HashData(bytes));
        var first = new UserImageAttachment(Guid.NewGuid(), 3, "image/png", bytes.Length, digest, 1, fault == "dimensions" ? 2 : 1);
        var second = first with { Id = Guid.NewGuid(), Number = 1 };
        var question = fault == "control" ? "question\u202e" : "  比较图三与图一\n完整问题  ";
        var payload = new McpImagePayload("images-v1", question,
            [new(Guid.NewGuid(), first.Label, first), new(Guid.NewGuid(), second.Label, second)],
            (image, _) => fault == "missing" && image.Attachment == second
                ? throw new FileNotFoundException() : Task.FromResult(bytes));
        const string endpoint = "https://vision.invalid/mcp";
        var preparation = new ToolPreparation
        {
            ToolName = "inspect_media", CallId = "test", Arguments = new(), Summary = "test",
            Capability = ToolCapabilities.McpCall, TargetPaths = [endpoint],
            ExternalCallTarget = new ExternalCallTarget("vision", "compare", new Uri(endpoint)),
            McpImageApproval = new McpImageApproval(payload.Mapping, fault == "changed" ? "other" : question, payload.Images),
            // 仅提供展示所需的冻结数据，不创建连接或可执行的工具。
            ExecutionPlan = fault == "no-plan" ? null : new McpDispatchPlan
            {
                Owner = null!, Registration = null!, Arguments = new(), WorkspaceRevision = 0, ImagePayload = payload
            }
        };
        return new ApprovalRequest(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], null, null,
                                   RequireHumanApproval: true);
    }
}
