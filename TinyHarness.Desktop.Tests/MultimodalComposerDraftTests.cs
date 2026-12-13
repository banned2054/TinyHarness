using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.Collections.Immutable;
using System.Security.Cryptography;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

public sealed class MultimodalComposerDraftTests
{
    [Test]
    public async Task OutOfOrderPreparationAndMovedReferencePreserveDocumentOrder()
    {
        var draft = new ComposerImageDraft();
        draft.Reset("中文 A\n🙂[图3]\n中文 B");
        var pending = Enumerable.Range(1, 3).Select(_ => new TaskCompletionSource<DraftImageData>()).ToArray();
        var a = draft.InsertImages(4, 4, [_ => pending[0].Task]).Single();
        var b = draft.InsertImages(12, 12, [_ => pending[1].Task]).Single();
        var c = draft.InsertImages(draft.Text.Length, draft.Text.Length, [_ => pending[2].Task]).Single();
        var preparing = new[] { draft.PrepareAsync(a), draft.PrepareAsync(b), draft.PrepareAsync(c) };
        var lastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        draft.Changed += _ =>
        {
            if (c.Prepared is not null) lastReady.TrySetResult();
        };
        Assert.That(draft.CanSend, Is.False);

        var lastPosition = draft.Text.Length - 1;
        var cut = draft.Capture(lastPosition, lastPosition + 1);
        draft.Replace(lastPosition, lastPosition + 1, string.Empty);
        Assert.That(draft.TryPaste(0, 0, cut), Is.True);
        draft.InsertReference(draft.Text.Length, draft.Text.Length, c);
        pending[1].SetResult(Prepared(2));
        await preparing[1];
        pending[2].SetResult(Prepared(3));
        await preparing[2];
        await lastReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(draft.CanSend, Is.False);
        pending[0].SetResult(Prepared(1));
        await preparing[0];

        Assert.That(draft.CanSend, Is.True);
        var frozen = draft.Freeze()!.Input;
        Assert.That(draft.Freeze()!.Input.Id, Is.EqualTo(frozen.Id));
        Assert.That(frozen.Attachments.Select(item => item.Number), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(frozen.Parts.Where(part => part.AttachmentId != null).Select(part => part.AttachmentId),
                    Is.EqualTo(new[] { c.Id, a.Id, b.Id, c.Id }));
        Assert.That(frozen.Parts.Where(part => part.Text != null).Any(part => part.Text!.Contains("[图3]")), Is.True);
        draft.RemoveImage(c);
        Assert.That(draft.Images, Has.Count.EqualTo(2));
        draft.Undo();
        Assert.That(draft.Freeze()!.Input.Parts, Is.EqualTo(frozen.Parts));
        draft.Redo();
        Assert.That(draft.Images, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task DeletedPendingImageDoesNotReturnAfterItsTaskCompletes()
    {
        var draft = new ComposerImageDraft();
        var delayed = new TaskCompletionSource<DraftImageData>();
        var old = draft.InsertImages(0, 0, [_ => delayed.Task]).Single();
        var oldPreparation = draft.PrepareAsync(old);
        draft.RemoveImage(old);
        var newImage = draft.InsertImages(0, 0, [_ => Task.FromResult(Prepared(2))]).Single();
        await draft.PrepareAsync(newImage);
        delayed.SetResult(Prepared(1));
        await oldPreparation;

        Assert.That(draft.CanSend, Is.True);
        Assert.That(draft.Freeze()!.Input.Attachments.Single().Id, Is.EqualTo(newImage.Id));
        Assert.That(old.Prepared, Is.Null);
        Assert.That(newImage.Number, Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task RestoringLastPendingReferenceRestartsPreparationAndDiscardsOldResult(bool undo)
    {
        var draft = new ComposerImageDraft();
        var oldResult = new TaskCompletionSource<DraftImageData>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstToken = CancellationToken.None;
        var attempts = 0;
        var image = draft.InsertImages(0, 0, [token =>
        {
            if (++attempts != 1) return Task.FromResult(Prepared(2));
            firstToken = token;
            return oldResult.Task;
        }]).Single();
        var oldPreparation = draft.PrepareAsync(image);
        var cut = draft.Capture(0, 1);
        draft.Replace(0, 1, string.Empty);
        Assert.That(firstToken.IsCancellationRequested, Is.True);

        if (undo) draft.Undo();
        else Assert.That(draft.TryPaste(0, 0, cut), Is.True);

        Assert.That(attempts, Is.EqualTo(2));
        Assert.That(draft.CanSend, Is.True);
        oldResult.SetResult(Prepared(1));
        await oldPreparation;
        Assert.That(draft.Freeze()!.Originals[image.Id], Is.EqualTo(Prepared(2).Bytes));
    }

    [Test]
    public async Task PastingCutHistoryReferenceMergesOriginalIdentityAndCurrentNumber()
    {
        var draft = new ComposerImageDraft();
        var data = Prepared(3);
        var original = Original(data);
        var first = draft.ReinsertOriginal(original, _ => Task.FromResult(data));
        var cut = draft.Capture(0, 1);
        draft.Replace(0, 1, string.Empty);

        var current = draft.ReinsertOriginal(original with { Number = 7 }, _ => Task.FromResult(data));
        await draft.PrepareAsync(current);
        Assert.That(current, Is.Not.SameAs(first));
        Assert.That(draft.TryPaste(0, 0, cut), Is.True);

        var frozen = draft.Freeze()!;
        Assert.That(draft.Text, Is.EqualTo(new string(current.Glyph, 2)));
        Assert.That(frozen.Input.Attachments.Single().Number, Is.EqualTo(current.Number));
        Assert.That(frozen.Input.Parts.Select(part => part.AttachmentId), Is.EqualTo(new[] { original.Id, original.Id }));
        Assert.That(frozen.Originals, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ConflictingHistoryIdentityAndMismatchedSourceAreRejected()
    {
        var draft = new ComposerImageDraft();
        var data = Prepared(3);
        var original = Original(data);
        var conflict = original with { Sha256 = Prepared(4).Sha256 };
        draft.ReinsertOriginal(conflict, _ => Task.FromResult(Prepared(4)));
        var cut = draft.Capture(0, 1);
        draft.Replace(0, 1, string.Empty);
        var current = draft.ReinsertOriginal(original, _ => Task.FromResult(Prepared(4)));

        Assert.Throws<InvalidDataException>(() => draft.ReinsertOriginal(conflict, _ => Task.FromResult(data)));
        Assert.Throws<InvalidDataException>(() => draft.TryPaste(0, 1, cut));
        Assert.That(draft.Images.Single(), Is.SameAs(current));
        await draft.PrepareAsync(current);
        Assert.That(draft.CanSend, Is.False);
        Assert.That(current.StateLabel, Does.Contain("与历史记录不一致"));
    }

    [Test]
    public async Task PendingClipboardReadBlocksBothSendEntrancesAndAppliesInOrderToOriginalPage()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var session = HeadlessUnitTestSession.StartNew(typeof(ComposerTestApp));
        await session.Dispatch(async () =>
        {
            await using var manager = new DesktopSessionManager();
            var factory = new DesktopSessionFactory();
            var firstPage = new SessionViewModel(manager, factory, Path.GetTempPath()) { Draft = "old" };
            var secondPage = new SessionViewModel(manager, factory, Path.GetTempPath()) { Draft = "other" };
            var view = new ComposerView { DataContext = firstPage };
            var firstData = new TaskCompletionSource<IAsyncDataTransfer?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstPaste = view.PasteAsync(firstPage, 0, 3, () => firstData.Task);
            Assert.That(firstPage.SendCommand.CanExecute(null), Is.False);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(firstPage.SendAsync);
            Assert.That(error!.Message, Does.Contain("正在读取剪贴板"));
            Assert.That(firstPage.IsRunning, Is.False);

            IAsyncDataTransfer? clipboard = TextTransfer("B");
            var secondReadStarted = false;
            var secondPaste = view.PasteAsync(firstPage, 0, 3, () =>
            {
                secondReadStarted = true;
                return Task.FromResult<IAsyncDataTransfer?>(clipboard);
            });
            Assert.That(secondReadStarted, Is.True);
            Assert.That(firstPage.Draft, Is.EqualTo("old"));
            clipboard = null;
            view.DataContext = secondPage;
            Assert.That(secondPage.SendCommand.CanExecute(null), Is.True);

            firstData.SetResult(TextTransfer("A"));
            await Task.WhenAll(firstPaste, secondPaste).WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.That(firstPage.Draft, Is.EqualTo("AB"));
            Assert.That(firstPage.SendCommand.CanExecute(null), Is.True);
            Assert.That(secondPage.Draft, Is.EqualTo("other"));
        }, token);
    }

    [Test]
    public async Task InvalidatedAndFailedPastesReleaseTheDraftWithoutReplacingText()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var session = HeadlessUnitTestSession.StartNew(typeof(ComposerTestApp));
        await session.Dispatch(async () =>
        {
            await using var manager = new DesktopSessionManager();
            var model = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath()) { Draft = "old" };
            var view = new ComposerView { DataContext = model };
            var staleData = new TaskCompletionSource<IAsyncDataTransfer?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stalePaste = view.PasteAsync(model, 0, 3, () => staleData.Task);
            model.ImageDraft.Replace(0, 3, "new");
            Assert.That(model.SendCommand.CanExecute(null), Is.True);

            await view.PasteAsync(model, 0, 3,
                                  () => Task.FromException<IAsyncDataTransfer?>(new IOException("clipboard unavailable")));
            Assert.That(model.Notice, Does.Contain("clipboard unavailable"));
            Assert.That(model.SendCommand.CanExecute(null), Is.True);
            staleData.SetResult(TextTransfer("stale"));
            await stalePaste.WaitAsync(TimeSpan.FromSeconds(5), token);
            Assert.That(model.Draft, Is.EqualTo("new"));

            var contentChanges = 0;
            model.ImageDraft.Changed += changed =>
            {
                if (changed) contentChanges++;
            };
            foreach (var value in new[] { null, string.Empty, "new" })
                await view.PasteAsync(model, 0, 3,
                                      () => Task.FromResult<IAsyncDataTransfer?>(value is null ? null : TextTransfer(value)));
            Assert.That(contentChanges, Is.Zero);
            Assert.That(model.Draft, Is.EqualTo("new"));
            Assert.That(model.SendCommand.CanExecute(null), Is.True);
        }, token);
    }

    [Test]
    public void LiteralLabelAndIdenticalGlyphStayPlainText()
    {
        var draft = new ComposerImageDraft();
        draft.Replace(0, 0, "[图1]① D:\\input.png ![](file.png)");
        Assert.That(draft.Freeze(), Is.Null);
        Assert.That(draft.CopyText(0, draft.Text.Length), Is.EqualTo(draft.Text));
    }

    [Test]
    public async Task ComposerControl_AtomicallyDeletesAndRestoresAnImageNextToEmoji()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var session = HeadlessUnitTestSession.StartNew(typeof(ComposerTestApp));
        await session.Dispatch(async () =>
        {
            await using var manager = new DesktopSessionManager();
            var model = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath(), null,
                                             null, null, null, null, null);
            var view = new ComposerView { DataContext = model };
            var window = new Window { Width = 600, Height = 400, Content = view };
            window.Show();
            try
            {
                var input = view.FindControl<TextBox>("MessageInput")!;
                input.Focus();
                window.KeyTextInput("中文🙂");
                var draft = model.ImageDraft;
                var image = draft.InsertImages(draft.Text.Length, draft.Text.Length, [_ => Task.FromResult(Prepared(1))]).Single();
                Assert.That(input.Text, Is.EqualTo("中文🙂①"));
                input.SelectionStart = input.SelectionEnd = input.CaretIndex = input.Text!.Length;
                window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, "");
                Assert.That(draft.HasImages, Is.False);
                Assert.That(input.Text, Is.EqualTo("中文🙂"));

                window.KeyPress(Key.Z, RawInputModifiers.Control, PhysicalKey.Z, "z");
                Assert.That(draft.Images.Single(), Is.SameAs(image));
                Assert.That(input.Text, Is.EqualTo("中文🙂①"));
                var presenter = input.FindDescendantOfType<TextPresenter>()!;
                presenter.SetValue(TextPresenter.PreeditTextProperty, "候选");
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                Assert.That(model.IsRunning, Is.False);
            }
            finally { window.Close(); }
        }, token);
    }

    public sealed class ComposerTestApp
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }

    private static DraftImageData Prepared(byte value)
    {
        ImmutableArray<byte> bytes = [value];
        return new DraftImageData(bytes, "image/png", Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())), 1, 1, []);
    }

    private static UserImageAttachment Original(DraftImageData data) =>
        new(Guid.NewGuid(), 1, data.MimeType, data.Bytes.Length, data.Sha256, data.Width, data.Height);

    private static IAsyncDataTransfer TextTransfer(string text)
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.CreateText(text));
        return transfer;
    }
}
