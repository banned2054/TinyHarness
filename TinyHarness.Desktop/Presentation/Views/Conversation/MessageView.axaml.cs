using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using LiveMarkdown.Avalonia;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Presentation.Views.Conversation;

public partial class MessageView : UserControl
{
    private CancellationTokenSource? _copyCancellation;

    private void TraceMessage(TraceKind kind)
    {
        if (DataContext is MessageItemViewModel message)
            HistoryTrace.Item(kind, message, message.IsReasoningExpanded, Bounds.Height, this);
    }

    private void OnMarkdownSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (HistoryTrace.Enabled && sender is MarkdownRenderer { DataContext: MessageItemViewModel message })
            HistoryTrace.Item(TraceKind.MarkdownSize, message, message.IsReasoningExpanded, e.NewSize.Height, this);
    }

    public MessageView()
    {
        InitializeComponent();
        if (HistoryTrace.Enabled)
            AttachedToVisualTree += (_, _) => TraceMessage(TraceKind.Attach);
        DetachedFromVisualTree += (_, _) =>
        {
            if (HistoryTrace.Enabled) TraceMessage(TraceKind.Detach);
            _copyCancellation?.Cancel();
        };
        DataContextChanged += (_, _) => _copyCancellation?.Cancel();
    }

    /// <summary>
    ///     <para>
    ///         卸载时解除正文渲染器与 Builder 的绑定，避免流式子条目存活期间旧的渲染器被 builder 订阅反向持有；
    ///         重新挂载时模板或绑定会按当前 Builder 重新接上。
    ///     </para>
    ///     <para>
    ///         Releases the body renderer's builder binding on detach so a live streaming item's builder cannot keep
    ///         an unloaded renderer subscribed; a later attach rebinds the current builder.
    ///     </para>
    /// </summary>
    private void OnRendererAttached(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => OnRendererChanged(sender, e);

    private void OnRendererUnloaded(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => OnRendererDetached(sender, e);

    private void OnRendererChanged(object? sender, EventArgs e)
    {
        if (sender is not MarkdownRenderer renderer || !renderer.IsAttachedToVisualTree()) return;
        if (ReferenceEquals(renderer.Tag, renderer.DataContext)) return;
        OnRendererDetached(renderer, e);
        if (renderer.DataContext is not MessageItemViewModel message) return;
        renderer.Tag = message;
        renderer.MarkdownBuilder = message.AcquireMarkdown();
    }

    private void OnRendererDetached(object? sender, EventArgs e)
    {
        if (sender is not MarkdownRenderer { Tag: MessageItemViewModel message } renderer) return;
        renderer.MarkdownBuilder = null;
        renderer.Tag = null;
        message.ReleaseMarkdown();
    }

    /// <summary>
    ///     <para>复制按钮把本轮回复正文写入剪贴板；过程组内的中间条目没有该按钮，不参与此复制。</para>
    ///     <para>
    ///         Copies the turn's reply body to the clipboard; intermediate items inside process groups carry no such
    ///         button and never participate.
    ///     </para>
    /// </summary>
    private void OnCopyAssistantClick(object? sender, RoutedEventArgs args)
    {
        if (DataContext is MessageItemViewModel { IsAssistantMessage: true, IsInProcessGroup: false } message)
            _ = CopyTurnTextToClipboardAsync(message);
    }

    /// <summary>
    ///     <para>
    ///         异步计算并写入整轮正文：仅在完整成功时更新剪贴板；取消保留原剪贴板，计算失败交给会话提示。
    ///     </para>
    ///     <para>
    ///         Computes and writes the turn body asynchronously: the clipboard updates only on full success;
    ///         cancellation keeps the original clipboard and computation failures go to the session's notice channel.
    ///     </para>
    /// </summary>
    private async Task CopyTurnTextToClipboardAsync(MessageItemViewModel message)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        _copyCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _copyCancellation = cancellation;
        try
        {
            string? text;
            try
            {
                text = message.TurnCopyTextProvider is { } provider
                    ? await provider(message, cancellation.Token)
                    : message.TurnCopyText;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                if (!cancellation.IsCancellationRequested) message.ReportCopyFailure?.Invoke(exception);
                return;
            }

            if (text is null || cancellation.IsCancellationRequested) return;

            try
            {
                var transfer = new DataTransfer();
                transfer.Add(DataTransferItem.CreateText(text));
                await clipboard.SetDataAsync(transfer);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"Copy message to clipboard failed: {exception}");
            }
        }
        finally
        {
            if (ReferenceEquals(_copyCancellation, cancellation)) _copyCancellation = null;
        }
    }
}
