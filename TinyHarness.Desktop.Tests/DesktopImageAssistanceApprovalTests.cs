using Avalonia.Controls;
using Avalonia.Headless;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopImageAssistanceApprovalTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task CardShowsFrozenTargetImagesAndActualTextAndOnlyAllowsSingleApproval(bool approve)
    {
        var updates = new List<DesktopApproval?>();
        var provider = CreateProvider(updates);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var request = CreateRequest("  Chinese 原文\ncontext\tend  ");

        var waiting = provider.PromptImageObservationAsync(request, timeout.Token);
        var card = updates.Single()!;
        Assert.Multiple(() =>
        {
            Assert.That(card.IsImageObservation, Is.True);
            Assert.That(card.ToolName, Is.EqualTo("预读"));
            Assert.That(card.Summary, Does.Contain("vision / model").And.Contain("https://vision.invalid/v1"));
            Assert.That(card.Arguments, Is.EqualTo(request.Text));
            Assert.That(card.ImagePreviews.Select(image => image.Label[..4]), Is.EqualTo(new[] { "[图3]", "[图1]" }));
            Assert.That(card.ImagePreviews[0].Bytes.ToArray(), Is.EqualTo(request.Images[0].Bytes.ToArray()));
            Assert.That(card.AllowedScopes, Is.EqualTo(new[] { GrantScope.SingleOperation }));
            Assert.That(card.CanSavePersistentRule, Is.False);
        });

        Assert.That(card.ImagePreviews[0].IsPending, Is.True);
        Assert.That(provider.Respond("stale", ApprovalResolution.Granted(GrantScope.SingleOperation)), Is.False);
        Assert.That(provider.Respond(card.Id, approve
            ? ApprovalResolution.Granted(GrantScope.SingleOperation)
            : ApprovalResolution.Denied("denied by test")), Is.True);
        Assert.That(card.ImagePreviews[0].IsPending, Is.False);
        Assert.That(await waiting, Is.EqualTo(approve));
        Assert.That(updates, Is.EqualTo(new DesktopApproval?[] { card, null }));
    }

    [Test]
    public async Task CancelWithdrawsTheCardAndARejectOrWideGrantNeverApprovesTheNextRequest()
    {
        var updates = new List<DesktopApproval?>();
        var provider = CreateProvider(updates);
        using var cancel = new CancellationTokenSource();
        var request = CreateRequest("text");
        var waiting = provider.PromptImageObservationAsync(request, cancel.Token);
        var old = updates.Single()!;
        await cancel.CancelAsync();
        Assert.That(async () => await waiting, Throws.InstanceOf<OperationCanceledException>());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var next = provider.PromptImageObservationAsync(request, timeout.Token);
        Assert.That(updates[1], Is.Null);
        Assert.That(provider.Respond(old.Id, ApprovalResolution.Denied("stale")), Is.False);
        Assert.That(provider.Respond(updates[2]!.Id, ApprovalResolution.Granted(GrantScope.Turn)), Is.True);
        Assert.That(async () => await next, Throws.TypeOf<ImageObservationApprovalUnavailableException>());
    }

    [TestCase("prefix <secret> suffix")]
    [TestCase("prefix\u202Esuffix")]
    [TestCase("prefix\rsuffix")]
    [TestCase("prefix\u200Fsuffix")]
    [TestCase("prefix\U000E0061suffix")]
    public void RedactedOrUnsafeTextMakesApprovalUnavailable(string text)
    {
        var updates = new List<DesktopApproval?>();
        Assert.That(async () => await CreateProvider(updates).PromptImageObservationAsync(CreateRequest(text), default),
                    Throws.TypeOf<ImageObservationApprovalUnavailableException>());
        Assert.That(updates, Is.Empty);
    }

    [Test]
    public void MissingChannelOrImagesMakesApprovalUnavailable()
    {
        var request = CreateRequest("text");
        var unavailable = new DesktopApprovalProvider(null, static text => text);
        Assert.That(async () => await unavailable.PromptImageObservationAsync(request, default),
                    Throws.TypeOf<ImageObservationApprovalUnavailableException>());
        var updates = new List<DesktopApproval?>();
        Assert.That(async () => await CreateProvider(updates).PromptImageObservationAsync(request with { Images = [] }, default),
                    Throws.TypeOf<ImageObservationApprovalUnavailableException>());
        Assert.That(updates, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PreviewQueuedForDecodeDoesNotOpenAfterItsApprovalHasChanged(bool cancel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var headless = HeadlessUnitTestSession.StartNew(typeof(MultimodalComposerDraftTests.ComposerTestApp));
        // 明确等待异步回调完成，避免测试结束时预览仍占用共享解码器。
        await headless.Dispatch<bool>(async () =>
        {
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            using var bytes = new GatedImageStream(png);
            using var previewLifetime = new CancellationTokenSource();
            var anchor = new Button();
            var owner = new Window { Width = 300, Height = 200, Content = anchor };
            owner.Show();
            var preparation = ComposerImageCodec.PrepareAsync(bytes, timeout.Token);
            try
            {
                await bytes.Started.Task.WaitAsync(timeout.Token);
                var current = true;
                var preview = ComposerView.ShowPreviewAsync(anchor, "Approval image", png, previewLifetime.Token, () => current);
                Assert.That(preview.IsCompleted, Is.False);
                current = false;
                if (cancel)
                {
                    previewLifetime.Cancel();
                    await Assert.CatchAsync<OperationCanceledException>(async () => await preview.WaitAsync(timeout.Token));
                }
                else
                {
                    bytes.Release.TrySetResult();
                    await preview.WaitAsync(timeout.Token);
                }
            }
            finally
            {
                bytes.Release.TrySetResult();
                owner.Close();
                await preparation.WaitAsync(timeout.Token);
            }
            return true;
        }, timeout.Token);
    }

    private sealed class GatedImageStream(byte[] png) : MemoryStream(png, writable: false)
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static DesktopApprovalProvider CreateProvider(List<DesktopApproval?> updates) => new(approval =>
    {
        updates.Add(approval);
        return ValueTask.CompletedTask;
    }, static text => text.Replace("<secret>", "[redacted]", StringComparison.Ordinal));

    private static ImageObservationApproval CreateRequest(string text)
    {
        var first = new UserImageAttachment(Guid.NewGuid(), 3, "image/png", 1, new string('0', 64), 1, 1);
        var second = first with { Id = Guid.NewGuid(), Number = 1 };
        return new ImageObservationApproval(new ImageAssistanceModel("vision", "model"), "https://vision.invalid/v1",
                                            ChatApiKind.ChatCompletions, true, text,
                                            [new(Guid.NewGuid(), first, new byte[] { 3 }),
                                             new(Guid.NewGuid(), second, new byte[] { 1 })]);
    }
}
