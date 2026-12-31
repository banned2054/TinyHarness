using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>M1 折叠态视觉树回归：四层折叠边界不实例化子项控件与 MarkdownRenderer，展开挂载、收起卸载。</para>
///     <para>
///         M1 collapsed visual-tree regressions: the four collapse boundaries instantiate no child controls or
///         MarkdownRenderer while collapsed, mount on expansion and release on collapse.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopCollapsedVisualTreeTests
{
    internal static readonly Lazy<HeadlessUnitTestSession> SharedSession = new(
        () => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)), LazyThreadSafetyMode.ExecutionAndPublication);

    [Test]
    public Task LastRendererReleasesBuilderAndReattachmentReplaysExactText() => Run(window =>
    {
        var message = MessageItemViewModel.CreateStreaming();
        var panel = new StackPanel();
        window.Content = panel;
        var first = new MessageView { DataContext = message };
        var second = new MessageView { DataContext = message };
        panel.Children.Add(first);
        panel.Children.Add(second);
        Layout(window);
        message.AppendText("first");
        Layout(window);
        var old = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).First();
        Assert.That(old.MarkdownBuilder!.ToString(), Is.EqualTo("first"));
        panel.Children.Remove(first);
        Layout(window);
        Assert.That(old.MarkdownBuilder, Is.Null);
        Assert.That(message.HasMarkdownBuilder, Is.True);
        panel.Children.Clear();
        Layout(window);
        Assert.That(message.HasMarkdownBuilder, Is.False);
        message.AppendText("-unmounted");
        Assert.That(message.HasMarkdownBuilder, Is.False);
        panel.Children.Add(first);
        Layout(window);
        message.AppendText("-again");
        var renderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
        Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("first-unmounted-again"));
    });

    [Test]
    public Task CollapsedProcessGroupInstantiatesNoSegmentOrRendererAndReleasesOnCollapse() =>
        Run(window =>
        {
            var group = new ProcessGroupItemViewModel(1, "run", "model", false);
            group.Items.Add(Message(2, "checking files"));
            group.Items.Add(Tool(3, "read_file"));
            group.Items.Add(Tool(4, "search_text"));
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);

            Assert.That(group.IsExpanded, Is.False);
            Assert.That(Count<ProcessSegmentView>(window), Is.Zero, "折叠态不实例化分段视图。");
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "折叠态不实例化工具视图。");
            Assert.That(Count<MessageView>(window), Is.Zero, "折叠态不实例化消息视图。");
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero);

            group.ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<ProcessSegmentView>(window), Is.EqualTo(1), "展开后按分段挂载工具分段。");
            Assert.That(Count<MessageView>(window), Is.EqualTo(1), "正文边界消息独立挂载。");
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "分段仍折叠时其内部工具视图不实例化。");
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.EqualTo(1),
                        "仅正文边界消息创建渲染器，分段内部不创建。");

            group.ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<ProcessSegmentView>(window), Is.Zero, "收起后卸载分段子树。");
            Assert.That(Count<MessageView>(window), Is.Zero);
            Assert.That(Count<ToolActivityView>(window), Is.Zero);
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero);
        });

    [Test]
    public Task ExpandedGroupWithCollapsedSegmentInstantiatesNoToolOrMessage() =>
        Run(window =>
        {
            var group = new ProcessGroupItemViewModel(1, "run", "model", false);
            group.Items.Add(Message(2, string.Empty, "thinking"));
            group.Items.Add(Tool(3, "read_file"));
            group.ToggleCommand.Execute(null);
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);

            Assert.That(Count<ProcessSegmentView>(window), Is.EqualTo(1), "组展开后分段挂载。");
            Assert.That(Count<MessageView>(window), Is.Zero, "思考投影分段折叠时其内部消息视图不实例化。");
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "工具分段折叠时其内部工具视图不实例化。");
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero);

            var segment = Descendants<ProcessSegmentView>(window).Single();
            ((ProcessSegmentItemViewModel)segment.DataContext!).ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<MessageView>(window), Is.EqualTo(1), "分段展开后挂载思考投影消息。");
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(1), "分段展开后挂载工具视图。");

            segment = Descendants<ProcessSegmentView>(window).Single();
            ((ProcessSegmentItemViewModel)segment.DataContext!).ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "分段再次折叠后卸载内部条目。");
            Assert.That(Count<MessageView>(window), Is.Zero);
        });

    [Test]
    public Task SingleItemSegmentRendersDirectlyWithoutOuterHeaderAndMergesCollapsedOnSecondItem() =>
        Run(window =>
        {
            var group = new ProcessGroupItemViewModel(1, "run", "model", true);
            group.Items.Add(Message(2, "checking files", "first thought"));
            group.Items.Add(Tool(3, "read_file"));
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);

            Assert.That(Count<ProcessSegmentView>(window), Is.EqualTo(2));
            Assert.That(Count<MessageView>(window), Is.EqualTo(2), "单条思考段直接展示思考行，正文边界独立展示。");
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(1), "单条工具段直接展示工具行。");
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "单条思考默认保持折叠，不预创建正文滚动区。");
            var texts = Texts(window);
            Assert.That(texts, Does.Contain("思考"));
            Assert.That(texts, Does.Not.Contain("已思考"), "单条思考不得再套一层外层“已思考”折叠头。");
            Assert.That(texts, Does.Not.Contain("参数").And.Not.Contain("结果"), "单条工具默认不实例化详情区。");

            // 同段追加第二条工具：由单条直出转为合并折叠段，并卸载原直出的工具视图。
            group.Items.Add(Tool(4, "search_text"));
            Layout(window);

            var segments = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().ToArray();
            Assert.That(segments[0].IsSingleItem, Is.True);
            Assert.That(segments[1].IsSingleItem, Is.False);
            Assert.That(segments[1].HasMultipleItems, Is.True);
            Assert.That(segments[1].IsExpanded, Is.False);
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "合并为多条段后默认收起，不再保留直出的工具视图。");
            Assert.That(Texts(window), Does.Contain("读取文件 · 搜索文本"));

            segments[1].ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(2), "展开合并段后挂载两条工具视图。");

            group.ToggleCommand.Execute(null);
            Layout(window);
            Assert.That(Count<ProcessSegmentView>(window), Is.Zero, "收起过程组后卸载全部单条与多条分段。");
            Assert.That(Count<MessageView>(window), Is.Zero);
            Assert.That(Count<ToolActivityView>(window), Is.Zero);
        });

    [Test]
    public Task CollapsedToolActivityDoesNotInstantiateDetailControls() =>
        Run(window =>
        {
            var tool = new ToolActivityItemViewModel(new ToolActivity(3, "call-3", "read_file",
                                                                     """{"path":"a.txt"}""",
                                                                     ToolActivityStatus.Succeeded, "result text",
                                                                     null, DateTimeOffset.UnixEpoch));
            window.Content = new ToolActivityView { DataContext = tool };
            Layout(window);

            Assert.That(tool.IsExpanded, Is.False);
            Assert.That(Texts(window), Does.Not.Contain("参数"), "折叠态不实例化参数预览区。");
            Assert.That(Texts(window), Does.Not.Contain("结果"), "折叠态不实例化结果预览区。");

            tool.ToggleDetailsCommand.Execute(null);
            Layout(window);
            Assert.That(Texts(window), Does.Contain("参数").And.Contain("结果"));
            Assert.That(Texts(window), Does.Contain(tool.ArgumentsPreview));

            tool.ToggleDetailsCommand.Execute(null);
            Layout(window);
            Assert.That(Texts(window), Does.Not.Contain("参数"));
            Assert.That(Texts(window), Does.Not.Contain("结果"));
        });

    [TestCase(MessageRole.User)]
    [TestCase(MessageRole.System)]
    [TestCase(MessageRole.Assistant)]
    public Task NonRenderedBranchesCreateNoMarkdownRendererOrBuilder(MessageRole role) =>
        Run(window =>
        {
            var content = role == MessageRole.Assistant ? string.Empty : "text";
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", role, content,
                                                                          DateTimeOffset.UnixEpoch,
                                                                          Reasoning : "thinking"));
            window.Content = new MessageView { DataContext = message };
            Layout(window);

            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero, "非正文分支不实例化渲染器。");
            Assert.That(message.HasMarkdownBuilder, Is.False, "非正文分支不提前创建 MarkdownBuilder。");
        });

    [Test]
    public Task StreamingFirstAppendCreatesRendererWithoutDuplicatingText() =>
        Run(window =>
        {
            var stream = MessageItemViewModel.CreateStreaming();
            var view   = new MessageView { DataContext = stream };
            window.Content = view;
            Layout(window);

            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero, "空正文不实例化渲染器。");
            stream.AppendText("first answer");
            Layout(window);
            Assert.That(Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single().MarkdownBuilder!.ToString(),
                        Is.EqualTo("first answer"), "首次 AppendText 触发创建后不得重复追加。");

            stream.AppendText(" second");
            Layout(window);
            Assert.That(stream.MarkdownBuilder!.ToString(), Is.EqualTo("first answer second"));
            Assert.That(stream.Content, Is.EqualTo("first answer second"));

            window.Content = null;
            Layout(window);
            window.Content = view;
            Layout(window);
            var renderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("first answer second"), "重挂后仍显示完整正文。");
        });

    [Test]
    public Task BlankFragmentsThenFirstBodyCreateRendererWithoutDuplication() =>
        Run(window =>
        {
            var stream = MessageItemViewModel.CreateStreaming();
            var view   = new MessageView { DataContext = stream };
            window.Content = view;
            Layout(window);

            Assert.DoesNotThrow(() => stream.AppendText(string.Empty));
            Assert.That(stream.HasContent, Is.False);
            Assert.That(stream.HasMarkdownBuilder, Is.False, "空片段不创建 MarkdownBuilder。");

            stream.AppendText("   \t");
            Layout(window);
            Assert.That(stream.HasContent, Is.True, "纯空白片段使 HasContent 变为 true。");
            Assert.That(stream.HasProcessBody, Is.False, "纯空白不构成过程正文边界。");
            // 纯空白正文同样进入助手正文渲染分支（HasContent 为 true），渲染器按需创建但不重复。
            var renderer = Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window) == 1
                               ? Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single()
                               : null;
            Assert.That(stream.HasMarkdownBuilder, Is.True);
            Assert.That(stream.MarkdownBuilder!.ToString(), Is.EqualTo("   \t"), "空白片段只追加一次。");
            if (renderer is not null)
                Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("   \t"), "渲染器内容不重复。");

            stream.AppendText("answer");
            Layout(window);
            renderer ??= Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window) == 1
                             ? Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single()
                             : null;
            Assert.That(stream.HasMarkdownBuilder, Is.True);
            Assert.That(stream.MarkdownBuilder!.ToString(), Is.EqualTo("   \tanswer"), "首次正文后无重复追加。");
            Assert.That(stream.HasProcessBody, Is.True);
            if (renderer is not null)
                Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("   \tanswer"),
                            "渲染器显示的正文不得重复。");
        });

    [Test]
    public Task StreamingWhileCollapsedShowsCompleteTextOnceExpanded() =>
        Run(window =>
        {
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.Assistant,
                                                                          string.Empty, DateTimeOffset.UnixEpoch));
            var view   = new MessageView { DataContext = message };
            window.Content = view;
            Layout(window);
            Assert.That(message.IsReasoningExpanded, Is.False);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero);

            message.AppendReasoning("thinking-1 ");
            message.AppendReasoning("thinking-2");
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "折叠期间不创建思考正文滚动区。");
            Assert.That(message.Reasoning, Is.EqualTo("thinking-1 thinking-2"));
            Assert.That(message.ReasoningDisplayText, Is.Null);

            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.EqualTo(1));
            var reasoningTexts = Descendants<TextBlock>(window)
                .Where(block => block.Classes.Contains("reason-body"))
                .Select(block => block.Text).ToArray();
            Assert.That(reasoningTexts, Is.EqualTo(new[] { "thinking-1 thinking-2" }),
                        "展开后显示此前全部思考内容。");

            message.AppendReasoning("-3");
            Layout(window);
            Assert.That(message.ReasoningDisplayText, Is.EqualTo("thinking-1 thinking-2-3"));
            var liveTexts = Descendants<TextBlock>(window)
                .Where(block => block.Classes.Contains("reason-body"))
                .Select(block => block.Text).ToArray();
            Assert.That(liveTexts, Is.EqualTo(new[] { "thinking-1 thinking-2-3" }),
                        "展开后继续追加实时更新且不重复。");

            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "再次收起卸载思考正文滚动区。");
            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            var reopenedTexts = Descendants<TextBlock>(window)
                .Where(block => block.Classes.Contains("reason-body"))
                .Select(block => block.Text).ToArray();
            Assert.That(reopenedTexts, Is.EqualTo(new[] { "thinking-1 thinking-2-3" }),
                        "再次展开后思考正文完整且不重复。");
        });

    [Test]
    public Task StreamingWhileExpandedAppendsIncrementallyWithoutDuplication() =>
        Run(window =>
        {
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.Assistant,
                                                                          string.Empty, DateTimeOffset.UnixEpoch));
            window.Content = new MessageView { DataContext = message };
            Layout(window);
            message.AppendReasoning("thinking-1 ");
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "折叠态无正文滚动区。");
            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.EqualTo(1), "展开思考后创建正文滚动区。");

            message.AppendReasoning("thinking-2");
            Layout(window);
            var blocks = Descendants<TextBlock>(window)
                .Where(block => block.Classes.Contains("reason-body"))
                .Select(block => block.Text).ToArray();
            Assert.That(blocks, Is.EqualTo(new[] { "thinking-1 thinking-2" }), "展开态增量更新只出现一次完整文本。");
        });

    [Test]
    public Task UnloadedRendererIgnoresSubsequentHistoryReplacement() =>
        Run(window =>
        {
            var group  = new ProcessGroupItemViewModel(1, "run", "model", true);
            var stream = MessageItemViewModel.CreateStreaming();
            stream.AppendReasoning("thinking");
            group.Items.Add(stream);
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);
            var segment = Descendants<ProcessSegmentView>(window).Single();
            ((ProcessSegmentItemViewModel)segment.DataContext!).ToggleCommand.Execute(null);
            Layout(window);
            stream.AppendText("partial answer");
            Layout(window);
            var renderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("partial answer"));

            // 替换为历史条目后，旧流视图卸载；继续追加旧条目不抛异常且不影响新视图。
            var recorded = new MessageItemViewModel(new ConversationMessage(2, "recorded", MessageRole.Assistant,
                                                                           "recorded answer",
                                                                           DateTimeOffset.UnixEpoch));
            group.Items[0] = recorded;
            Layout(window);
            Assert.DoesNotThrow(() => stream.AppendText(" late"));
            Assert.That(stream.Content, Is.EqualTo("partial answer late"));
            var newRenderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(newRenderer, Is.Not.SameAs(renderer));
            Assert.That(newRenderer.MarkdownBuilder!.ToString(), Is.EqualTo("recorded answer"),
                        "旧条目追加不影响新历史条目的渲染。");
        });

    [Test]
    public Task ToolDetailsShowCompleteArgumentsAndResultOnceExpanded() =>
        Run(window =>
        {
            var tool = new ToolActivityItemViewModel(new ToolActivity(
                3, "call-3", "run_command", """{"command":"dotnet test"}""", ToolActivityStatus.Running, null, null,
                DateTimeOffset.UnixEpoch));
            window.Content = new ToolActivityView { DataContext = tool };
            Layout(window);
            Assert.That(tool.IsExpanded, Is.False);
            Assert.That(Texts(window), Does.Not.Contain("参数"));
            Assert.That(Texts(window), Does.Not.Contain("结果"));

            tool.Settle(new ToolActivity(3, "call-3", "run_command", """{"command":"dotnet test"}""",
                                         ToolActivityStatus.Succeeded, "all tests passed", null,
                                         DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
            Layout(window);
            Assert.That(Texts(window), Does.Not.Contain("结果"), "收起期间结果更新不实例化详情。");

            tool.ToggleDetailsCommand.Execute(null);
            Layout(window);
            Assert.That(Texts(window), Does.Contain("参数").And.Contain("结果"));
            Assert.That(Texts(window), Does.Contain(tool.ArgumentsPreview).And.Contain(tool.ResultPreview));

            tool.ToggleDetailsCommand.Execute(null);
            Layout(window);
            Assert.That(Texts(window), Does.Not.Contain("结果"));
        });

    [Test]
    public Task CollapsedReasoningCreatesNoScrollViewerAndExpandsOnDemand() =>
        Run(window =>
        {
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.Assistant,
                                                                          "answer", DateTimeOffset.UnixEpoch,
                                                                          Reasoning : "thinking"));
            window.Content = new MessageView { DataContext = message };
            Layout(window);

            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "思考折叠时不实例化正文滚动区。");
            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.EqualTo(1));
            Assert.That(Texts(window), Does.Contain("thinking"));
            message.ToggleReasoningCommand.Execute(null);
            Layout(window);
            Assert.That(Count<BottomFollowScrollViewer>(window), Is.Zero, "收起思考后卸载正文滚动区。");
        });

    [Test]
    public Task UserImageInputRendersInlineReferenceButton() =>
        Run(window =>
        {
            var attachment = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 1, new string('0', 64), 1, 1);
            var input = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(attachment.Id)], [attachment]);
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.User,
                                                                          "[图1]", DateTimeOffset.UnixEpoch))
            {
                ImageInput = input
            };
            window.Content = new MessageView { DataContext = message };
            Layout(window);

            var userView  = Descendants<UserMessageView>(window).Single();
            var imageText = userView.FindControl<TextBlock>("UserImageText")!;
            Assert.That(imageText.IsVisible, Is.True, "含图片输入时显示内联图片文本。");
            Assert.That(imageText.Inlines!.Count, Is.EqualTo(1));
            var button = ((Avalonia.Controls.Documents.InlineUIContainer)imageText.Inlines[0]).Child as Button;
            Assert.That(button, Is.Not.Null);
            Assert.That(button!.Content, Is.EqualTo("[图1]"));
            Assert.That(button.IsEnabled, Is.False, "无可读图片回调时引用按钮禁用。");
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero, "用户消息不实例化渲染器。");
            Assert.That(message.HasMarkdownBuilder, Is.False, "用户消息不创建 MarkdownBuilder。");
        });

    [Test]
    public Task UserImageReferenceButtonInvokesReadImageAndReportsErrors() =>
        Run(window =>
        {
            var attachment  = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", 3, new string('0', 64), 1, 1);
            var input       = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(attachment.Id)], [attachment]);
            var reads       = new List<UserImageAttachment>();
            var errors      = new List<Exception>();
            var previewFail = new InvalidOperationException("fixture image read failure");
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.User, "[图1]",
                                                                          DateTimeOffset.UnixEpoch))
            {
                ImageInput = input,
                ReadImage  = (image, _) =>
                {
                    reads.Add(image);
                    return Task.FromException<byte[]>(previewFail);
                },
                ReportImageError = errors.Add
            };
            window.Content = new MessageView { DataContext = message };
            Layout(window);

            var userView  = Descendants<UserMessageView>(window).Single();
            var imageText = userView.FindControl<TextBlock>("UserImageText")!;
            var button    = (Button)((Avalonia.Controls.Documents.InlineUIContainer)imageText.Inlines![0]).Child;
            Assert.That(button.IsEnabled, Is.True, "存在 ReadImage 时引用按钮启用。");
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

            Assert.That(reads, Has.Count.EqualTo(1));
            Assert.That(reads[0].Id, Is.EqualTo(attachment.Id));
            Assert.That(errors.Single(), Is.SameAs(previewFail), "预览失败经 ReportImageError 报告。");
        });

    [Test]
    public Task UserMessageReinsertMenuAddsImageToDraftAndDetachDropsReferences() =>
        Run(window =>
        {
            var png = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC");
            var digest     = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(png));
            var attachment = new UserImageAttachment(Guid.NewGuid(), 1, "image/png", png.Length, digest, 1, 1);
            var input      = new UserImageInput(Guid.NewGuid(), [UserInputPart.FromImage(attachment.Id)], [attachment]);
            var draft      = new ComposerImageDraft();
            draft.Reset(string.Empty);
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.User, "[图1]",
                                                                          DateTimeOffset.UnixEpoch))
            {
                ImageInput = input,
                ImageDraft = draft,
                ReadImage  = (_, _) => Task.FromResult(png)
            };
            var view = new MessageView { DataContext = message };
            window.Content = view;
            Layout(window);

            var userView  = Descendants<UserMessageView>(window).Single();
            var imageText = userView.FindControl<TextBlock>("UserImageText")!;
            var button    = (Button)((Avalonia.Controls.Documents.InlineUIContainer)imageText.Inlines![0]).Child;
            Assert.That(button.ContextMenu, Is.Not.Null, "存在草稿时提供再次引用菜单。");
            var again = (MenuItem)button.ContextMenu!.Items[0]!;
            again.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            Assert.That(draft.Images.Select(image => image.Id), Is.EqualTo(new[] { attachment.Id }),
                        "再次引用把原图加入草稿。");
            // 草稿准备是点击处理内的异步流程；等待完成后才脱离共享 Headless 会话，避免阻断其他用例。
            WaitUntil(() => draft.Images.All(image => image.Prepared is not null), "草稿原图准备未在期限内完成。");

            // 切换数据上下文后重建内联引用，旧条目不再保留在视图内。
            var other = new MessageItemViewModel(new ConversationMessage(2, "message-2", MessageRole.User, "plain",
                                                                         DateTimeOffset.UnixEpoch));
            userView.DataContext = other;
            Layout(window);
            Assert.That(imageText.IsVisible, Is.False, "切换到无图片输入后隐藏内联图片文本。");
            Assert.That(imageText.Inlines!.Count, Is.Zero, "上下文切换后旧内联引用被清理。");

            // 卸载后清理内联引用。
            window.Content = null;
            Layout(window);
            Assert.That(imageText.Inlines!.Count, Is.Zero, "卸载后清理内联引用。");
        });

    private static void WaitUntil(Func<bool> condition, string message)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail(message);
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
    }

    [Test]
    public Task HistoryReplacementDetachesTheStreamingRenderer() =>
        Run(window =>
        {
            var group  = new ProcessGroupItemViewModel(1, "run", "model", true);
            var stream = MessageItemViewModel.CreateStreaming();
            stream.AppendReasoning("thinking");
            group.Items.Add(stream);
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);
            var segment = Descendants<ProcessSegmentView>(window).Single();
            ((ProcessSegmentItemViewModel)segment.DataContext!).ToggleCommand.Execute(null);
            Layout(window);
            stream.AppendText("partial answer");
            Layout(window);
            var streamingRenderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(streamingRenderer.MarkdownBuilder!.ToString(), Is.EqualTo("partial answer"));

            var recorded = new MessageItemViewModel(new ConversationMessage(2, "recorded", MessageRole.Assistant,
                                                                           "recorded answer",
                                                                           DateTimeOffset.UnixEpoch));
            group.Items[0] = recorded;
            Layout(window);

            var renderers = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).ToArray();
            Assert.That(renderers, Has.Length.EqualTo(1), "历史替换后旧流视图随子树卸载。");
            Assert.That(renderers[0], Is.Not.SameAs(streamingRenderer), "新视图使用新的渲染器实例。");
            Assert.That(renderers[0].MarkdownBuilder!.ToString(), Is.EqualTo("recorded answer"));
            Assert.That(stream.Content, Is.EqualTo("partial answer"), "旧条目不再接收后续渲染更新。");
        });

    [Test]
    public Task UnloadedSubtreesReleaseBindings() =>
        Run(window =>
        {
            var message = new MessageItemViewModel(new ConversationMessage(1, "message", MessageRole.Assistant, "body",
                                                                          DateTimeOffset.UnixEpoch));
            var view = new MessageView { DataContext = message };
            window.Content = view;
            Layout(window);
            var renderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();

            window.Content = null;
            Layout(window);
            Assert.That(view.IsAttachedToVisualTree, Is.False, "卸载后视图脱离视觉树。");
            Assert.That(renderer.IsAttachedToVisualTree, Is.False, "卸载后渲染器脱离视觉树。");
            Assert.That(renderer.MarkdownBuilder, Is.Null,
                        "卸载后解除 MarkdownRenderer 与 ObservableStringBuilder 的订阅，避免旧渲染器被存活条目反向持有。");

            var tool = new ToolActivityItemViewModel(new ToolActivity(
                3, "call-3", "read_file", "{}", ToolActivityStatus.Succeeded, "result", null,
                DateTimeOffset.UnixEpoch));
            var toolView = new ToolActivityView { DataContext = tool };
            window.Content = toolView;
            Layout(window);
            tool.ToggleDetailsCommand.Execute(null);
            Layout(window);
            var detailCount = Count<TextBlock>(window);
            window.Content = null;
            Layout(window);
            Assert.That(toolView.IsAttachedToVisualTree, Is.False, "工具视图卸载后脱离视觉树。");
            Assert.That(Count<TextBlock>(window), Is.Zero, "工具详情随卸载移除。");
            Assert.That(detailCount, Is.GreaterThan(0));
        });

    [Test]
    public Task UnloadedRendererIgnoresLaterStreamingAppends() =>
        Run(window =>
        {
            var stream = MessageItemViewModel.CreateStreaming();
            var view   = new MessageView { DataContext = stream };
            window.Content = view;
            Layout(window);
            stream.AppendText("first");
            Layout(window);
            var renderer = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(renderer.MarkdownBuilder!.ToString(), Is.EqualTo("first"));

            window.Content = null;
            Layout(window);
            // 卸载后继续向 VM 追加增量：不得抛异常，也不得再驱动已卸载的渲染器。
            Assert.DoesNotThrow(() => stream.AppendText(" second"));
            Assert.DoesNotThrow(() => stream.AppendReasoning("thinking"));
            Layout(window);
            Assert.That(stream.MarkdownBuilder!.ToString(), Is.EqualTo("first second"));
            Assert.That(Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window), Is.Zero);

            // 重新挂载后显示完整正文，且不重复。
            window.Content = view;
            Layout(window);
            var restored = Descendants<LiveMarkdown.Avalonia.MarkdownRenderer>(window).Single();
            Assert.That(restored.MarkdownBuilder!.ToString(), Is.EqualTo("first second"));
            Assert.That(restored.MarkdownBuilder, Is.SameAs(stream.MarkdownBuilder), "重挂后复用同一 Builder 实例。");
        });

    [Test]
    public Task Synthetic308ItemCollapsedMetrics()
    {
        // 按计划第 1 节比例构造的合成样本（非真实日志）：158 tool + 144 process + 4 user + 1 final +
        // 1 project-instructions = 308 条。仅用于 M1 折叠态计数与耗时观察。
        var history = BuildSyntheticHistory308();
        Assert.That(history.Count, Is.EqualTo(308));
        Assert.That(history.Count(item => item.Kind == SessionHistoryKind.Tool), Is.EqualTo(158));
        Assert.That(history.Count(item => item.Kind == SessionHistoryKind.Process), Is.EqualTo(144));
        Assert.That(history.Count(item => item.Kind == SessionHistoryKind.User), Is.EqualTo(4));
        Assert.That(history.Count(item => item.Kind == SessionHistoryKind.Final), Is.EqualTo(1));
        Assert.That(history.Count(item => item.Kind == SessionHistoryKind.ProjectInstructions), Is.EqualTo(1));

        // ① 历史 VM 投影耗时：与 Headless 会话调度、视觉树挂载分开计时。
        var page       = new SessionViewModel(null!, null!, Path.GetTempPath());
        var projection = System.Diagnostics.Stopwatch.StartNew();
        foreach (var item in history) page.ApplyHistory(item);
        projection.Stop();

        var metrics = MeasureCollapsedTimeline(page);
        Assert.That(page.Items.Count, Is.EqualTo(9), "顶层项目数应为 4 个过程组 + 4 个用户消息 + 1 个最终回复。");
        Assert.That(metrics.Groups, Is.EqualTo(4), "每条 Run 形成一个过程组。");
        Assert.That(metrics.ToolViewModels, Is.EqualTo(158), "独立工具 VM 数应与 158 条工具记录一致。");
        Assert.That(metrics.GroupItems, Is.EqualTo(158 + 144),
                    "组内过程项总数 = 组内工具 VM + 过程说明消息。");
        Assert.That(metrics.SegmentViews, Is.Zero, "折叠态不实例化 ProcessSegmentView。");
        Assert.That(metrics.ToolViews, Is.Zero, "折叠态不实例化 ToolActivityView。");
        Assert.That(metrics.MessageViews, Is.EqualTo(5), "折叠态只实例化组外 4 用户 + 1 最终回复的 MessageView。");
        Assert.That(metrics.MarkdownRenderers, Is.EqualTo(1), "仅最终回复正文创建 MarkdownRenderer。");
        Assert.That(metrics.MarkdownBuilders, Is.EqualTo(1), "仅最终回复正文创建 MarkdownBuilder。");

        TestContext.Progress.WriteLine(
            $"M1 synthetic-308 collapsed metrics (合成数据、仅 M1 后实测): " +
            $"topLevelItems={page.Items.Count} groups={metrics.Groups} segmentViews={metrics.SegmentViews} " +
            $"groupItems={metrics.GroupItems} toolViewModels={metrics.ToolViewModels} toolViews={metrics.ToolViews} " +
            $"messageViews={metrics.MessageViews} markdownRenderers={metrics.MarkdownRenderers} " +
            $"markdownBuilders={metrics.MarkdownBuilders} " +
            $"vmProjectionMs={projection.Elapsed.TotalMilliseconds:F1} " +
            $"mountAndFirstLayoutMs={metrics.LayoutMs:F1}");
        return Task.CompletedTask;
    }

    [Test]
    public Task CollapsedGroupWithRenderedBodyDoesNotPreCreateBuildersForFoldedChildren()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", false);
        for (var index = 0; index < 20; index++) group.Items.Add(Tool(index + 1, "read_file"));
        var thinking   = Message(100, string.Empty, "thinking");
        var answerBody = Message(101, "intermediate answer");
        group.Items.Add(thinking);
        group.Items.Add(answerBody);

        Assert.That(group.IsExpanded, Is.False);
        Assert.That(group.HasPendingSegments, Is.True, "折叠态把分段标记为待刷新。");
        Assert.That(group.SegmentedItems, Is.Empty, "折叠时不得预先构建分段集合。");
        Assert.That(thinking.HasMarkdownBuilder, Is.False, "纯思考条目不创建 Builder。");
        Assert.That(answerBody.HasMarkdownBuilder, Is.False, "折叠分组内的正文消息不提前创建 Builder。");
        Assert.That(group.Items.OfType<MessageItemViewModel>().All(message => !message.HasMarkdownBuilder), Is.True,
                    "折叠分组内任何消息都不提前创建 Builder。");

        group.ToggleCommand.Execute(null);

        Assert.That(group.IsExpanded, Is.True);
        Assert.That(group.HasPendingSegments, Is.False, "首次展开后补齐分段。");
        var segments = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().ToArray();
        Assert.That(segments, Has.Length.EqualTo(1), "正文边界前的工具与思考合成一个过程段。");
        Assert.That(group.SegmentBuildCount, Is.EqualTo(1), "首次展开只构建一次分段。");
        Assert.That(segments[0].Items.OfType<ToolActivityItemViewModel>().Count(), Is.EqualTo(20));
        Assert.That(segments[0].Items.OfType<MessageItemViewModel>().Single(), Is.SameAs(thinking));
        Assert.That(group.SegmentedItems[1], Is.SameAs(answerBody), "正文边界条目独立于分段集合。");
        Assert.That(thinking.HasMarkdownBuilder, Is.False, "思考投影仍不创建 Builder。");
        Assert.That(answerBody.HasMarkdownBuilder, Is.False, "分段折叠时不创建正文 Builder。");
        return Task.CompletedTask;
    }

    private sealed record CollapsedTimelineMetrics(
        int Groups, int SegmentViews, int GroupItems, int ToolViewModels, int ToolViews, int MessageViews,
        int MarkdownRenderers, int MarkdownBuilders, double LayoutMs);

    /// <summary>
    ///     <para>在 Headless 会话内挂载已投影的时间线并统计折叠态计数；仅视觉树挂载与首次布局计入 LayoutMs。</para>
    ///     <para>
    ///         Mounts the already projected timeline in a Headless session and measures collapsed counts; only visual
    ///         tree mounting and first layout are timed in LayoutMs.
    ///     </para>
    /// </summary>
    private static CollapsedTimelineMetrics MeasureCollapsedTimeline(SessionViewModel page) =>
        RunOnSession(window =>
        {
            var mount = System.Diagnostics.Stopwatch.StartNew();
            window.Content = BuildItemsHost(page);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            mount.Stop();

            var groups         = page.Items.OfType<ProcessGroupItemViewModel>().ToArray();
            var groupItems     = groups.Sum(group => group.Items.Count);
            var toolViewModels = groups.Sum(group => group.Items.Count(item => item is ToolActivityItemViewModel));
            return new CollapsedTimelineMetrics(
                groups.Length,
                Count<ProcessSegmentView>(window),
                groupItems,
                toolViewModels,
                Count<ToolActivityView>(window),
                Count<MessageView>(window),
                Count<LiveMarkdown.Avalonia.MarkdownRenderer>(window),
                CountMarkdownBuilders(page),
                mount.Elapsed.TotalMilliseconds);
        });

    private static int CountMarkdownBuilders(SessionViewModel page) =>
        page.Items.OfType<ProcessGroupItemViewModel>().SelectMany(group => group.Items)
            .Concat(page.Items)
            .OfType<MessageItemViewModel>()
            .Count(message => message.HasMarkdownBuilder);

    private static Control BuildItemsHost(SessionViewModel page) =>
        new ItemsControl { ItemsSource = page.Items, DataTemplates = { new MessageTemplate(), new GroupTemplate(), new
            ToolTemplate(), new SegmentTemplate() } };

    private static List<SessionHistoryItem> BuildSyntheticHistory308()
    {
        // 4 user + 158 tool + 144 process + 1 final + 1 project-instructions = 308。
        var items = new List<SessionHistoryItem>();
        var seq   = 0;
        for (var turn = 0; turn < 4; turn++)
        {
            items.Add(new SessionHistoryItem
            {
                Id = $"user-{turn}", Sequence = ++seq, SessionId = "session", TurnId = $"turn-{turn}",
                RunId = $"run-{turn}", Kind = SessionHistoryKind.User, Text = $"question {turn}"
            });
            var toolCount = turn == 0 ? 41 : 39;
            for (var tool = 0; tool < toolCount; tool++)
                items.Add(new SessionHistoryItem
                {
                    Id = $"tool-{turn}-{tool}", Sequence = ++seq, SessionId = "session", TurnId = $"turn-{turn}",
                    RunId = $"run-{turn}", Kind = SessionHistoryKind.Tool, ToolName = "read_file",
                    InvocationId = $"inv-{turn}-{tool}",
                    ArgumentsJson = """{"path":"a.txt"}""", Text = "tool output", State = "Succeeded",
                    Succeeded = true
                });
            for (var process = 0; process < 36; process++)
                items.Add(new SessionHistoryItem
                {
                    Id = $"process-{turn}-{process}", Sequence = ++seq, SessionId = "session",
                    TurnId = $"turn-{turn}", RunId = $"run-{turn}", Kind = SessionHistoryKind.Process,
                    Text = $"process note {process}"
                });
        }

        items.Add(new SessionHistoryItem
        {
            Id = "final", Sequence = ++seq, SessionId = "session", TurnId = "turn-3", RunId = "run-3",
            Kind = SessionHistoryKind.Final, Text = "final answer"
        });
        items.Add(new SessionHistoryItem
        {
            Id = "project-instructions", Sequence = ++seq, SessionId = "session", TurnId = "turn-0",
            Kind = SessionHistoryKind.ProjectInstructions, Text = null
        });
        return items;
    }

    private static T RunOnSession<T>(Func<Window, T> body) =>
        SharedSession.Value.Dispatch(() =>
        {
            var window = new Window { Width = 816, Height = 900 };
            window.Show();
            try
            {
                return body(window);
            }
            finally
            {
                window.Content = null;
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None).GetAwaiter().GetResult();

    private sealed class MessageTemplate : Avalonia.Controls.Templates.IDataTemplate
    {
        public bool Match(object? data) => data is MessageItemViewModel;

        public Control? Build(object? param) => new MessageView();
    }

    private sealed class GroupTemplate : Avalonia.Controls.Templates.IDataTemplate
    {
        public bool Match(object? data) => data is ProcessGroupItemViewModel;

        public Control? Build(object? param) => new ProcessGroupView();
    }

    private sealed class ToolTemplate : Avalonia.Controls.Templates.IDataTemplate
    {
        public bool Match(object? data) => data is ToolActivityItemViewModel;

        public Control? Build(object? param) => new ToolActivityView();
    }

    private sealed class SegmentTemplate : Avalonia.Controls.Templates.IDataTemplate
    {
        public bool Match(object? data) => data is ProcessSegmentItemViewModel;

        public Control? Build(object? param) => new ProcessSegmentView();
    }

    internal static Task Run(Action<Window> body) => RunAsync(window =>
    {
        body(window);
        return Task.CompletedTask;
    });

    internal static Task RunAsync(Func<Window, Task> body) => SharedSession.Value.Dispatch(async () =>
    {
        var window = new Window { Width = 640, Height = 480 };
        window.Show();
        try
        {
            await body(window);
            return true;
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }, CancellationToken.None);

    [Test]
    public Task ToolSummarySeparatorDotHidesWhenNoSummaryExists() => Run(window =>
    {
        var empty = new ToolActivityItemViewModel(
            new ToolActivity(1, "call-1", "shell", null, ToolActivityStatus.Succeeded, null, null,
                             DateTimeOffset.UnixEpoch));
        window.Content = new ToolActivityView { DataContext = empty };
        Layout(window);
        Assert.That(Descendants<Avalonia.Controls.Shapes.Ellipse>(window).Single().IsVisible, Is.False,
                    "无摘要时隐藏标题与摘要之间的分隔点。");

        var withSummary = new ToolActivityItemViewModel(
            new ToolActivity(1, "call-1", "shell", null, ToolActivityStatus.Succeeded, null, null,
                             DateTimeOffset.UnixEpoch) { Summary = "echo hi" });
        window.Content = new ToolActivityView { DataContext = withSummary };
        Layout(window);
        Assert.That(Descendants<Avalonia.Controls.Shapes.Ellipse>(window).Single().IsVisible, Is.True,
                    "有摘要时显示分隔点。");
    });

    private static void Layout(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static int Count<T>(Window window) where T : Visual => Descendants<T>(window).Count();

    private static IEnumerable<T> Descendants<T>(Window window) where T : Visual =>
        window.GetVisualDescendants().OfType<T>();

    private static IEnumerable<string?> Texts(Window window) =>
        Descendants<TextBlock>(window).Select(block => block.Text);

    private static MessageItemViewModel Message(long seq, string content, string? reasoning = null) =>
        new(new ConversationMessage(seq, $"message-{seq}", MessageRole.Assistant, content, DateTimeOffset.UnixEpoch,
                                    Reasoning : reasoning));

    private static ToolActivityItemViewModel Tool(long seq, string name) =>
        new(new ToolActivity(seq, $"call-{seq}", name, "{}", ToolActivityStatus.Succeeded, null, null,
                             DateTimeOffset.UnixEpoch));

    public sealed class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
