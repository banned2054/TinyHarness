using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

/// <summary>
///     <para>
///         用户消息气泡：普通文本或内联图片引用与时间、复制行同处一个独立 NameScope；
///         内联图片在挂载及数据上下文变化时重建，卸载时释放旧引用。
///     </para>
///     <para>
///         User message bubble: plain text or inline image references share one name scope with the time and copy row;
///         inline images rebuild on attach and data-context changes, and detach releases the old references.
///     </para>
/// </summary>
public partial class UserMessageView : UserControl
{
    public UserMessageView()
    {
        InitializeComponent();
        DataContextChanged                 += (_, _) => RenderImageInput();
        AttachedToVisualTree               += (_, _) => RenderImageInput();
        DetachedFromVisualTree             += (_, _) => ReleaseImageInput();
    }

    /// <summary>
    ///     <para>按当前条目重建内联文本或图片引用；非用户消息或无图片输入时回落到纯文本。</para>
    ///     <para>
    ///         Rebuilds inline text or image references for the current item; falls back to plain text when there is no
    ///         image input.
    ///     </para>
    /// </summary>
    private void RenderImageInput()
    {
        UserImageText.Inlines!.Clear();
        if (DataContext is not MessageItemViewModel { ImageInput: { } input } message)
        {
            UserImageText.IsVisible = false;
            UserText.IsVisible      = true;
            return;
        }

        UserText.IsVisible      = false;
        UserImageText.IsVisible = true;
        var images = input.Attachments.ToDictionary(image => image.Id);
        foreach (var part in input.Parts)
        {
            if (part.AttachmentId is not { } id)
            {
                UserImageText.Inlines.Add(new Run(part.Text!));
                continue;
            }

            var image     = images[id];
            var reference = new Button { Content = image.Label, IsEnabled = message.ReadImage is not null };
            ToolTip.SetTip(reference, $"{image.Label} · {image.Width} × {image.Height}");
            reference.Click += async (_, _) =>
            {
                try
                {
                    if (message.ReadImage is not { } read) return;
                    var bytes = await read(image, CancellationToken.None);
                    if (!ReferenceEquals(DataContext, message)) return;
                    await ComposerView.ShowPreviewAsync(this, image.Label, bytes);
                }
                catch (Exception ex) { message.ReportImageError?.Invoke(ex); }
            };
            if (message.ReadImage is { } load && message.ImageDraft is { } draft)
            {
                var again = new MenuItem { Header = "再次引用到草稿末尾" };
                again.Click += async (_, _) =>
                {
                    try
                    {
                        var item = draft.ReinsertOriginal(image, async token =>
                        {
                            using var stream = new MemoryStream(await load(image, token), writable: false);
                            return await ComposerImageCodec.PrepareAsync(stream, token);
                        });
                        await draft.PrepareAsync(item);
                    }
                    catch (Exception ex) { message.ReportImageError?.Invoke(ex); }
                };
                reference.ContextMenu = new ContextMenu { Items = { again } };
            }
            UserImageText.Inlines.Add(new InlineUIContainer { Child = reference });
        }
    }

    /// <summary>
    ///     <para>卸载时清空内联引用，解除旧条目图片按钮与菜单项订阅。</para>
    ///     <para>Clears inline references on detach so old image buttons and menu items stop being subscribed.</para>
    /// </summary>
    private void ReleaseImageInput()
    {
        UserImageText.Inlines!.Clear();
        UserImageText.IsVisible = false;
        UserText.IsVisible      = true;
    }

    /// <summary>
    ///     <para>复制按钮把用户消息原文写入剪贴板；非用户消息时跳过。</para>
    ///     <para>Copies the raw user message to the clipboard; skips when the item is not a user message.</para>
    /// </summary>
    private void OnCopyMessageClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsUserMessage: true } message) CopyTextToClipboard(message.Content);
    }

    /// <summary>
    ///     <para>把文本写入系统剪贴板；无剪贴板时跳过，失败转诊断输出。</para>
    ///     <para>
    ///         Writes text to the system clipboard; skips when none is available and reports failures to diagnostic
    ///         output.
    ///     </para>
    /// </summary>
    private async void CopyTextToClipboard(string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        try
        {
            var transfer = new DataTransfer();
            transfer.Add(DataTransferItem.CreateText(text));
            await clipboard.SetDataAsync(transfer);
        }
        catch (Exception exception)
        {
            // 视图无通知通道：剪贴板占用等失败转诊断输出，不静默吞栈。
            Trace.WriteLine($"Copy message to clipboard failed: {exception}");
        }
    }
}
