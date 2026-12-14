using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Globalization;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

/// <summary>
///     <para>保留原有输入区的发送快捷键与整卡焦点反馈。</para>
///     <para>Preserves composer send shortcuts and focus feedback on the whole input card.</para>
/// </summary>
public partial class ComposerView : UserControl
{
    private static readonly DataFormat<string> DraftClipboardFormat =
        DataFormat.CreateStringApplicationFormat("tinyharness-composer-references");
    private readonly List<Bitmap> _thumbnails = [];
    private (DraftImage Image, DraftImageData? Data, string State)[] _renderedImages = [];
    private SessionViewModel? _session;
    private (string Token, ComposerImageDraft Owner, ComposerImageDraft.ClipboardSlice Slice)? _clipboardSlice;
    private bool _refreshingText;
    private bool _refreshingImages;

    public ComposerView()
    {
        InitializeComponent();
        MessageInput.AddHandler(KeyDownEvent, OnMessageInputKeyDown, RoutingStrategies.Tunnel);
        MessageInput.AddHandler(TextInputEvent, OnMessageTextInput, RoutingStrategies.Tunnel);
        MessageInput.TextChanging += OnTextChanging;
        MessageInput.PastingFromClipboard += OnPaste;
        MessageInput.CopyingToClipboard += OnCopy;
        MessageInput.CuttingToClipboard += OnCut;
        MessageInput.GotFocus += (_, _) => ComposerSurface.Classes.Set("focused", true);
        MessageInput.LostFocus += (_, _) => ComposerSurface.Classes.Set("focused", false);
        DataContextChanged += (_, _) => BindDraft();
        AttachedToVisualTree += (_, _) => BindDraft();
        DetachedFromVisualTree += (_, _) =>
        {
            if (_session is not null) _session.ImageDraft.Changed -= Refresh;
            _session = null;
            _clipboardSlice = null;
            ClearThumbnails();
        };
    }

    private void OnMessageInputKeyDown(object? sender, KeyEventArgs args)
    {
        if (_session is not { } session) return;
        if (MessageInput.FindDescendantOfType<TextPresenter>() is { } presenter &&
            !string.IsNullOrEmpty(presenter.GetValue(TextPresenter.PreeditTextProperty))) return;
        if (args.Key is Key.Z or Key.Y && args.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift))
        {
            args.Handled = true;
            if (args.Key == Key.Y || args.KeyModifiers.HasFlag(KeyModifiers.Shift)) session.ImageDraft.Redo();
            else session.ImageDraft.Undo();
            return;
        }
        if (args.Key is Key.Back or Key.Delete && args.KeyModifiers == KeyModifiers.None && session.ImageDraft.HasImages)
        {
            args.Handled = true;
            var (start, end) = Selection();
            if (start == end)
            {
                var boundaries = StringInfo.ParseCombiningCharacters(session.ImageDraft.Text);
                if (args.Key == Key.Back) start = boundaries.LastOrDefault(boundary => boundary < start);
                else end = boundaries.FirstOrDefault(boundary => boundary > end, session.ImageDraft.Text.Length);
            }
            session.ImageDraft.Replace(start, end, string.Empty);
            MoveCaret(start);
            return;
        }
        if (args.Key != Key.Enter || args.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Control)) return;
        args.Handled = true;
        if (session.SendCommand.CanExecute(null)) session.SendCommand.Execute(null);
        else if (session.ImageDraft.HasPendingPaste)
            session.ShowError(new InvalidOperationException("正在读取剪贴板，请稍后发送。"));
        else if (session.ImageDraft.Images.FirstOrDefault(image => image.Prepared is null) is { } pending)
            session.ShowError(new InvalidOperationException($"{pending.Label} {pending.StateLabel}。"));
    }

    private void OnMessageTextInput(object? sender, TextInputEventArgs args)
    {
        if (_session?.ImageDraft is not { HasImages: true } draft || string.IsNullOrEmpty(args.Text)) return;
        args.Handled = true;
        var (start, end) = Selection();
        draft.Replace(start, end, args.Text);
        MoveCaret(start + args.Text.Length);
    }

    private void OnTextChanging(object? sender, TextChangingEventArgs args)
    {
        if (_refreshingText || _session?.ImageDraft is not { } draft) return;
        var before = draft.Text;
        var after = MessageInput.Text ?? string.Empty;
        var prefix = 0;
        while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix]) prefix++;
        if (prefix == before.Length && prefix == after.Length) return;
        var suffix = 0;
        while (suffix < before.Length - prefix && suffix < after.Length - prefix &&
               before[^(suffix + 1)] == after[^(suffix + 1)]) suffix++;
        draft.Replace(prefix, before.Length - suffix, after[prefix..(after.Length - suffix)]);
    }

    private async void OnChooseImages(object? sender, RoutedEventArgs args)
    {
        if (_session is not { } session ||
            TopLevel.GetTopLevel(this)?.StorageProvider is not { CanOpen: true } storage) return;
        var (start, end) = Selection();
        var selection = session.ImageDraft.TrackSelection(start, end);
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "添加图片", AllowMultiple = true,
                FileTypeFilter = [new FilePickerFileType("PNG 和 JPEG") { Patterns = ["*.png", "*.jpg", "*.jpeg"] }]
            });
            if (files.Count == 0 || !selection.Valid) return;
            var sources = files.Select<IStorageFile, Func<CancellationToken, Task<DraftImageData>>>(file => async token =>
            {
                await using var stream = await file.OpenReadAsync();
                return await ComposerImageCodec.PrepareAsync(stream, token);
            }).ToArray();
            await InsertImagesAsync(session, selection, sources);
        }
        catch (Exception ex) { session.ShowError(ex); }
        finally { session.ImageDraft.ReleaseSelection(selection); }
    }

    private async void OnPaste(object? sender, RoutedEventArgs args)
    {
        if (_session is not { } session || args is not PastingFromClipboardEventArgs { Clipboard: { } clipboard }) return;
        args.Handled = true;
        var (start, end) = Selection();
        await PasteAsync(session, start, end, clipboard.TryGetDataAsync);
    }

    /// <summary>
    ///     <para>立即捕获剪贴板内容，并按请求顺序应用到发起粘贴的草稿。</para>
    ///     <para>Captures the clipboard immediately and applies pastes to their originating draft in request order.</para>
    /// </summary>
    internal async Task PasteAsync(SessionViewModel session, int start, int end, Func<Task<IAsyncDataTransfer?>> getData)
    {
        var draft = session.ImageDraft;
        var clipboardSlice = _clipboardSlice;
        var selection = draft.TrackPaste(start, end);
        Task? preparation = null;
        try
        {
            // 立即读取当次剪贴板，只按页串行应用已读取的内容。
            var content = await ReadPasteAsync();
            if (content is null) return;
            await selection.PasteTurn!.Task;
            if (!selection.Valid) return;

            var position = selection.Start;
            var moveCaret = ReferenceEquals(_session, session) && Selection() == (position, selection.End);
            if (content.Slice is { } slice && draft.TryPaste(position, selection.End, slice, selection))
            {
                if (moveCaret) MoveCaret(position + slice.Text.Length);
            }
            else if (content.Image is { } bytes)
            {
                var image = draft.InsertImages(position, selection.End, [async cancellationToken =>
                {
                    using var stream = new MemoryStream(bytes, writable: false);
                    return await ComposerImageCodec.PrepareAsync(stream, cancellationToken);
                }], selection).Single();
                if (moveCaret) MoveCaret(position + 1);
                preparation = draft.PrepareAsync(image);
            }
            else if (content.Text is { Length: > 0 } value)
            {
                draft.PasteText(selection, value);
                if (moveCaret) MoveCaret(position + value.Length);
            }
        }
        catch (Exception ex) { session.ShowError(ex); }
        finally { draft.ReleaseSelection(selection); }
        if (preparation is not null)
            try { await preparation; }
            catch (Exception ex) { session.ShowError(ex); }

        async Task<ClipboardContent?> ReadPasteAsync()
        {
            using var transfer = await getData();
            if (!selection.Valid || transfer is null) return null;
            var token = await transfer.TryGetValueAsync(DraftClipboardFormat);
            if (!selection.Valid) return null;
            if (clipboardSlice is { } entry && entry.Owner == draft &&
                entry.Token == token && draft.OwnsClipboardSlice(entry.Slice))
                return new ClipboardContent(entry.Slice, null, null);

            using var bitmap = await transfer.TryGetBitmapAsync();
            if (!selection.Valid) return null;
            if (bitmap is null) return new ClipboardContent(null, null, await transfer.TryGetTextAsync());
            if ((long)bitmap.PixelSize.Width * bitmap.PixelSize.Height > UserImageInput.MaxImagePixels)
                throw new InvalidDataException("剪贴板图片超过 2,500 万像素。");
            using var png = new MemoryStream();
            bitmap.Save(png, PngBitmapEncoderOptions.Default);
            if (png.Length > UserImageInput.MaxImageBytes)
                throw new InvalidDataException("剪贴板图片编码为 PNG 后超过 10 MiB。");
            return new ClipboardContent(null, png.ToArray(), null);
        }
    }

    private sealed record ClipboardContent(ComposerImageDraft.ClipboardSlice? Slice, byte[]? Image, string? Text);

    private async Task InsertImagesAsync(SessionViewModel session, ComposerImageDraft.Selection selection,
                                         IReadOnlyList<Func<CancellationToken, Task<DraftImageData>>> sources)
    {
        var start = selection.Start;
        session.ImageDraft.ReleaseSelection(selection);
        var images = session.ImageDraft.InsertImages(start, selection.End, sources);
        if (ReferenceEquals(_session, session)) MoveCaret(start + images.Count);
        await Task.WhenAll(images.Select(session.ImageDraft.PrepareAsync));
    }

    private void OnCopy(object? sender, RoutedEventArgs args) => CopySelection(args, false);
    private void OnCut(object? sender, RoutedEventArgs args) => CopySelection(args, true);

    private async void CopySelection(RoutedEventArgs args, bool cut)
    {
        if (_session is not { } session || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var (start, end) = Selection();
        if (start == end) return;
        args.Handled = true;
        var draft = session.ImageDraft;
        var selection = draft.TrackSelection(start, end);
        try
        {
            var slice = draft.Capture(start, end);
            var item = DataTransferItem.CreateText(draft.CopyText(start, end));
            _clipboardSlice = null;
            if (slice.References.Count > 0)
            {
                var token = Guid.NewGuid().ToString("N");
                _clipboardSlice = (token, draft, slice);
                item.Set(DraftClipboardFormat, token);
            }
            var transfer = new DataTransfer();
            transfer.Add(item);
            await clipboard.SetDataAsync(transfer);
            if (cut && selection.Valid)
            {
                start = selection.Start;
                draft.ReleaseSelection(selection);
                draft.Replace(start, selection.End, string.Empty);
                if (ReferenceEquals(_session, session)) MoveCaret(start);
            }
        }
        catch (Exception ex) { session.ShowError(ex); }
        finally { draft.ReleaseSelection(selection); }
    }

    private void BindDraft()
    {
        if (!this.IsAttachedToVisualTree()) return;
        if (_session is not null) _session.ImageDraft.Changed -= Refresh;
        _session = DataContext as SessionViewModel;
        _clipboardSlice = null;
        if (_session is not null) _session.ImageDraft.Changed += Refresh;
        Refresh(true);
    }

    private void Refresh(bool contentChanged)
    {
        var draft = _session?.ImageDraft;
        if (contentChanged && MessageInput.Text != draft?.Text)
        {
            _refreshingText = true;
            try { MessageInput.Text = draft?.Text ?? string.Empty; }
            finally { _refreshingText = false; }
        }
        var images = draft?.Images.Select(image => (image, image.Prepared, image.StateLabel)).ToArray() ?? [];
        if (_refreshingImages || images.SequenceEqual(_renderedImages)) return;
        _refreshingImages = true;
        try
        {
            ClearThumbnails();
            _renderedImages = images;
            ImageStrip.IsVisible = draft?.HasImages == true;
            if (_session is not { } session || draft is null) return;
            foreach (var image in draft.Images) AddImageCard(session, draft, image);
        }
        finally { _refreshingImages = false; }
    }

    private void AddImageCard(SessionViewModel session, ComposerImageDraft draft, DraftImage image)
    {
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 2, Margin = new Thickness(0, 0, 6, 4) };
        var preview = new Button { Content = $"{image.Label} {image.StateLabel}", IsEnabled = image.Prepared is not null };
        AutomationProperties.SetName(preview, $"{image.Label} {image.StateLabel}");
        if (image.Prepared is { } data)
        {
            using var stream = new MemoryStream(data.Thumbnail.ToArray(), writable: false);
            var thumbnail = new Bitmap(stream);
            _thumbnails.Add(thumbnail);
            preview.Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 4,
                Children = { new Image { Source = thumbnail, Width = 32, Height = 32 }, new TextBlock { Text = image.Label } }
            };
            preview.Click += async (_, _) =>
            {
                try { await ShowPreviewAsync(this, image.Label, data.Bytes.ToArray()); }
                catch (Exception ex) { session.ShowError(ex); }
            };
        }
        row.Children.Add(preview);
        var again = new Button { Content = "插入" };
        AutomationProperties.SetName(again, $"再次插入{image.Label}");
        again.Click += (_, _) =>
        {
            try
            {
                var (start, end) = Selection();
                draft.InsertReference(start, end, image);
                MoveCaret(start + 1);
                MessageInput.Focus();
            }
            catch (Exception ex) { session.ShowError(ex); }
        };
        row.Children.Add(again);
        var remove = new Button { Content = "×" };
        AutomationProperties.SetName(remove, $"移除{image.Label}的全部引用");
        remove.Click += (_, _) => draft.RemoveImage(image);
        row.Children.Add(remove);
        if (image.Prepared is null && !image.Preparing)
        {
            var retry = new Button { Content = "准备" };
            retry.Click += async (_, _) => await draft.PrepareAsync(image);
            row.Children.Add(retry);
        }
        ImageStrip.Children.Add(row);
    }

    /// <summary>
    ///     <para>解码并显示预览。原入口失效时丢弃解码结果，取消时关闭已打开的预览。</para>
    ///     <para>Decodes and displays a preview. Discards an invalidated result and closes an open preview on cancellation.</para>
    /// </summary>
    internal static async Task ShowPreviewAsync(Control anchor, string title, byte[] bytes,
                                               CancellationToken cancellationToken = default, Func<bool>? isCurrent = null)
    {
        if (TopLevel.GetTopLevel(anchor) is not Window parent || isCurrent?.Invoke() == false) return;
        var preview = await ComposerImageCodec.PreviewAsync(bytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (TopLevel.GetTopLevel(anchor) != parent || isCurrent?.Invoke() == false) return;
        using var stream = new MemoryStream(preview, writable: false);
        using var bitmap = new Bitmap(stream);
        var window = new Window
        {
            Title = title, Width = 760, Height = 620, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Image { Source = bitmap, Stretch = Stretch.Uniform }
        };
        using var cancellation = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (window.IsVisible) window.Close();
        }));
        cancellationToken.ThrowIfCancellationRequested();
        if (isCurrent?.Invoke() == false) return;
        await window.ShowDialog(parent);
    }

    private void ClearThumbnails()
    {
        ImageStrip.Children.Clear();
        foreach (var thumbnail in _thumbnails) thumbnail.Dispose();
        _thumbnails.Clear();
        _renderedImages = [];
    }

    private (int Start, int End) Selection() =>
        (Math.Min(MessageInput.SelectionStart, MessageInput.SelectionEnd), Math.Max(MessageInput.SelectionStart, MessageInput.SelectionEnd));

    private void MoveCaret(int offset)
    {
        MessageInput.CaretIndex = offset;
        MessageInput.SelectionStart = offset;
        MessageInput.SelectionEnd = offset;
    }
}
