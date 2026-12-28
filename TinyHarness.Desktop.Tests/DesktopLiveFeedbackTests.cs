using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NUnit.Framework;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Presentation.Views.Conversation;
using TinyHarness.Desktop.Presentation.Views.Tooling;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         实时反馈契约：发送后立即出现待确认气泡与等待态，并在正式用户历史到达后原地替换；工具开始执行即显示
///         “运行中…”条目，结果落盘后按 InvocationId 原地落定；失败、取消与异常收尾不留下占位或运行中状态，
///         历史窗口排序与淘汰与两者兼容。
///     </para>
///     <para>
///         Live feedback contract: sending shows an unconfirmed bubble and waiting state at once, replaced in place by
///         the recorded user history; a started tool shows a running row at once and settles in place by invocation id
///         once its result is recorded; failures, cancellation and abnormal run ends leave no placeholder or running
///         state, and history-window ordering and eviction stay compatible with both.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed partial class DesktopLiveFeedbackTests
{
    private static readonly Lazy<HeadlessUnitTestSession> SharedSession = new(
        () => HeadlessUnitTestSession.StartNew(typeof(HeadlessApp)), LazyThreadSafetyMode.ExecutionAndPublication);

    // ---------- 运行中可见性 ----------

    [Test]
    public void RunningToolExpandsItsTailSegmentAndCollapsesAgainAfterSettle()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        group.Items.Add(Message(2, string.Empty, "thinking"));
        var running = Running("run", "call-1", "read_file");
        group.Items.Add(running);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(segment.IsExpanded, Is.True, "运行中工具所在尾段自动展开，无需手动点击。");
        Assert.That(segment.HasRunningTool, Is.True);
        Assert.That(segment.SummaryText, Does.Contain("运行中"), "段头体现运行态。");

        running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                        DateTimeOffset.UnixEpoch));
        Assert.That(segment.HasRunningTool, Is.False);
        Assert.That(segment.SummaryText, Does.Not.Contain("运行中"));
        Assert.That(segment.IsExpanded, Is.False, "工具结束且用户未手动切换时按既有规则收起。");
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    public void UserSegmentChoiceWinsOverRunningAutoExpansion(int toggles, bool expectedExpanded)
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        group.Items.Add(Message(2, string.Empty, "thinking"));
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        for (var index = 0; index < toggles; index++) segment.ToggleCommand.Execute(null);
        Assert.That(segment.IsExpanded, Is.EqualTo(expectedExpanded));

        var running = Running("run", "call-1", "read_file");
        group.Items.Add(running);
        Assert.That(group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single(), Is.SameAs(segment));
        Assert.That(segment.IsExpanded, Is.EqualTo(expectedExpanded), "用户手动切换过的段不被运行态改写。");
        Assert.That(segment.SummaryText, Does.Contain("运行中"), "折叠态段头同样体现运行态。");

        running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                        DateTimeOffset.UnixEpoch));
        Assert.That(segment.IsExpanded, Is.EqualTo(expectedExpanded), "工具结束后仍尊重用户选择。");
        Assert.That(segment.SummaryText, Does.Not.Contain("运行中"));
    }

    [Test]
    public void RebuiltSegmentsKeepRunningToolsExpandedAndDropFinishedAutoExpansion()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        var first = Running("run", "call-1", "read_file");
        group.Items.Add(first);
        group.Items.Add(Message(2, "body"));
        var second = Running("run", "call-2", "search_text");
        group.Items.Add(second);
        var segments = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().ToArray();
        Assert.That(segments, Has.Length.EqualTo(2));
        Assert.That(segments.All(segment => segment.IsExpanded), Is.True, "两个含运行中工具的段都自动展开。");

        first.Settle(new ToolActivity(-1, first.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                      DateTimeOffset.UnixEpoch));
        Assert.That(segments[0].IsExpanded, Is.False, "落定后自动展开的段收起。");
        Assert.That(segments[1].IsExpanded, Is.True);

        // 更早位置插入正文边界触发分段重建：已结束的自动展开不再恢复，仍含运行中工具的段保持可见。
        // Inserting an earlier body boundary rebuilds segments: the finished auto-expansion does not come back,
        // while the segment still holding a running tool stays visible.
        group.Items.Insert(0, Message(0, "earlier body"));
        var rebuilt = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().ToArray();
        Assert.That(rebuilt[0].Items, Does.Contain(first));
        Assert.That(rebuilt[0].IsExpanded, Is.False);
        Assert.That(rebuilt[1].Items, Does.Contain(second));
        Assert.That(rebuilt[1].IsExpanded, Is.True, "重建后的段仍按运行态展开。");
    }

    [Test]
    public Task RunningToolRowRendersWithoutManualExpansionAndUnloadsAfterSettle() =>
        Run(window =>
        {
            var group   = new ProcessGroupItemViewModel(1, "run", "model", true);
            var running = Running("run", "call-1", "read_file");
            group.Items.Add(Message(2, string.Empty, "thinking"));
            group.Items.Add(running);
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);

            Assert.That(Count<ProcessSegmentView>(window), Is.EqualTo(1));
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(1), "运行中工具条目无需点击即可见。");
            Assert.That(Texts(window), Does.Contain("运行中…"));

            running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                            DateTimeOffset.UnixEpoch));
            Layout(window);
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "落定后自动展开的多条段收起并卸载子树。");
            Assert.That(Texts(window), Does.Contain("已思考 · 读取文件").And.Not.Contain("运行中…"));
        });

    [Test]
    public Task SingleRunningToolRendersDirectlyAfterSettleAndMergesCollapsedWhenSecondItemArrives() =>
        Run(window =>
        {
            var group   = new ProcessGroupItemViewModel(1, "run", "model", true);
            var running = Running("run", "call-1", "read_file");
            group.Items.Add(running);
            window.Content = new ProcessGroupView { DataContext = group };
            Layout(window);

            var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
            Assert.That(segment.IsSingleItem, Is.True);
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(1));
            Assert.That(Texts(window), Does.Contain("运行中…"));

            running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                            DateTimeOffset.UnixEpoch));
            Layout(window);
            Assert.That(segment.IsSingleItem, Is.True);
            Assert.That(Count<ToolActivityView>(window), Is.EqualTo(1), "仅一条工具落定后保持单行直出，不再套外层折叠。");
            Assert.That(Texts(window), Does.Contain("读取文件").And.Not.Contain("运行中…"));

            group.Items.Add(new ToolActivityItemViewModel(new ToolActivity(3, "call-2", "search_text", "{}",
                                                                           ToolActivityStatus.Succeeded, "ok", null,
                                                                           DateTimeOffset.UnixEpoch)));
            Layout(window);
            Assert.That(segment.HasMultipleItems, Is.True);
            Assert.That(segment.IsExpanded, Is.False);
            Assert.That(Count<ToolActivityView>(window), Is.Zero, "追加第二条已落定工具后合并并收起。");
            Assert.That(Texts(window), Does.Contain("读取文件 · 搜索文本"));
        });

    [Test]
    public void CollapsedGroupMarksToolStateChangesStaleAndRefreshesOnReexpand()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        group.Items.Add(Message(2, string.Empty, "thinking"));
        var running = Running("run", "call-1", "read_file");
        group.Items.Add(running);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(segment.IsExpanded && segment.HasRunningTool, Is.True, "运行中工具使分段自动展开。");

        // 运行中用户手动收起过程组：此后工具落定不得消费过期的分段缓存。
        // The user collapses the group while the tool runs: the later settlement must not rely on stale segments.
        group.ToggleCommand.Execute(null);
        Assert.That(group.IsExpanded, Is.False);

        running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                        DateTimeOffset.UnixEpoch));
        Assert.That(group.HasPendingSegments, Is.True, "折叠期间的运行态变化必须把分段标记为待重建。");
        Assert.That(group.IsExpanded, Is.False);

        group.ToggleCommand.Execute(null);
        Assert.That(group.IsExpanded, Is.True);
        var refreshed = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(refreshed.SummaryText, Does.Not.Contain("运行中"), "重新展开后段头不再残留“运行中”。");
        Assert.That(refreshed.HasRunningTool, Is.False);
        Assert.That(refreshed.IsExpanded, Is.False, "工具结束后自动展开的分段按规则收起。");
    }

    [Test]
    public void CollapsedGroupRefreshesRunningHeaderAfterRunEndConvergesToUnknown()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        group.Items.Add(Message(2, string.Empty, "thinking"));
        var running = Running("run", "call-1", "read_file");
        group.Items.Add(running);
        group.ToggleCommand.Execute(null);
        Assert.That(group.IsExpanded, Is.False);

        // 运行结束把未落定的占位收敛为“结果未知”，同样属于折叠期间的运行态变化。
        // At run end the unsettled placeholder converges to "unknown", which is also a running-state change while collapsed.
        running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Unknown, null,
                                        "运行已结束，未收到此调用的结果记录。", DateTimeOffset.UnixEpoch));
        Assert.That(running.IsRunning, Is.False);

        group.ToggleCommand.Execute(null);
        var refreshed = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(refreshed.SummaryText, Does.Not.Contain("运行中"));
        Assert.That(refreshed.IsExpanded, Is.False, "自动展开的分段在工具结束后按规则收起。");
    }

    [Test]
    public void UserToggleWinsOverAutoExpansionWhenSegmentsRebuild()
    {
        var group = new ProcessGroupItemViewModel(1, "run", "model", true);
        var running = Running("run", "call-1", "read_file");
        group.Items.Add(running);
        var segment = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(segment.IsExpanded, Is.True, "运行中工具使分段自动展开。");

        // 用户收起再展开显式要求保持展开；分段重建后不得被自动收起规则覆盖。
        // The user collapses then re-expands to keep it open; a segment rebuild must not override that choice.
        segment.ToggleCommand.Execute(null);
        segment.ToggleCommand.Execute(null);
        Assert.That(segment.IsExpanded, Is.True);
        Assert.That(segment.UserToggled, Is.True);
        Assert.That(segment.AutoExpandedForRunning, Is.False);

        running.Settle(new ToolActivity(-1, running.CallId, "read_file", "{}", ToolActivityStatus.Succeeded, "ok", null,
                                        DateTimeOffset.UnixEpoch));
        Assert.That(segment.IsExpanded, Is.True);

        // 更早位置插入正文边界触发分段重建。
        // Inserting an earlier body boundary triggers a segment rebuild.
        group.Items.Insert(0, Message(0, "earlier body"));
        var rebuilt = group.SegmentedItems.OfType<ProcessSegmentItemViewModel>().Single();
        Assert.That(rebuilt.Items, Does.Contain(running));
        Assert.That(rebuilt.IsExpanded, Is.True, "分段重建后仍保持用户显式展开。");
    }

    private static ToolActivityItemViewModel Running(string runId, string callId, string name) =>
        new(new ToolActivity(-1, $"{runId}:{callId}", name, """{"path":"a.txt"}""", ToolActivityStatus.Running, null, null,
                             DateTimeOffset.UnixEpoch));

    private static SessionViewModel Page(DesktopSessionManager manager, DesktopSessionFactory factory, string root) =>
        new(manager, factory, root, dispatch : action =>
        {
            action();
            return ValueTask.CompletedTask;
        }) { UseLegacyCatalogForTests = factory.UseLegacyStoreForTests };

    private static SessionHistoryItem History(string id, string run, string kind, string? text = null) => new()
    {
        Id = id, SessionId = "session", TurnId = "turn", RunId = run, Kind = kind, Text = text
    };

    private static SessionHistoryItem ToolFact(string id, long sequence, string run, string invocationId, string callId,
                                               string name, string result) =>
        History(id, run, SessionHistoryKind.Tool, result) with
        {
            Sequence = sequence, InvocationId = invocationId, CallId = callId, ToolName = name,
            ArgumentsJson = """{"path":"a.txt"}""", State = "ConfirmedResult", Succeeded = true
        };

    private static MessageItemViewModel Message(long seq, string content, string? reasoning = null) =>
        new(new ConversationMessage(seq, $"message-{seq}", MessageRole.Assistant, content, DateTimeOffset.UnixEpoch,
                                    Reasoning : reasoning));

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task<DraftImage> PrepareImageDraftAsync(SessionViewModel page, string text = "")
    {
        var bytes = ImmutableArray.CreateRange(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR42mP4z8AAAAMBAQD3A0FDAAAAAElFTkSuQmCC"));
        var data  = new DraftImageData(bytes, "image/png", Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan())),
                                      1, 1, []);
        page.Draft = text;
        var position = page.ImageDraft.Text.Length;
        var image = page.ImageDraft.InsertImages(position, position, [_ => Task.FromResult(data)]).Single();
        await page.ImageDraft.PrepareAsync(image);
        return image;
    }

    private static Task Run(Action<Window> body) => SharedSession.Value.Dispatch(() =>
    {
        var window = new Window { Width = 640, Height = 480 };
        window.Show();
        try
        {
            body(window);
            return true;
        }
        finally
        {
            window.Content = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }, CancellationToken.None);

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

    private sealed record Fixture(string First, string Store, string Config)
    {
        public static readonly SessionModelIdentity Identity =
            new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

        public Func<TinyHarnessConfig, string, IChatCompletionClient>? ClientFactory { get; set; }

        public DesktopSessionFactory Factory => new(ClientFactory ?? DefaultClient, new Credentials(), Config);
        public DesktopSessionFactory LegacyFactory => new(ClientFactory ?? DefaultClient, new Credentials(), Config)
        {
            UseLegacyStoreForTests = true
        };

        private IChatCompletionClient DefaultClient(TinyHarnessConfig config, string key) => new Model(null, null);

        public static async Task<Fixture> CreateAsync(string root, bool supportsImageInput = false)
        {
            var first  = Path.Combine(root, "work");
            var store  = Path.Combine(root, "sessions");
            var config = Path.Combine(root, "user.json");
            Directory.CreateDirectory(first);
            await UserConfigStore.SaveAsync(config, new UserConfig
            {
                DefaultProfile = "offline",
                Profiles =
                [
                    new UserProfile
                    {
                        Name                   = "offline",
                        Endpoint               = Identity.Endpoint,
                        ApiKeyCredentialTarget = "fixture",
                        DefaultModel           = "offline",
                        Models                 = [new UserProfileModel
                                                  {
                                                      Id = "offline", ContextWindowTokens = 128_000,
                                                      SupportsImageInput = supportsImageInput
                                                  }]
                    }
                ],
                Settings = new UserConfigSettings { SessionStoreDirectory = store }
            }, CancellationToken.None);
            return new Fixture(first, store, config);
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool    IsSupported => true;
        public string? Read(string   targetName) => "fixture-secret-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName) => throw new NotSupportedException();
    }

    private sealed class Model(
        TaskCompletionSource? entered, TaskCompletionSource? release, bool failAfterRelease = false)
        : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation]
                                                                     CancellationToken cancellationToken)
        {
            if (entered is not null)
            {
                entered.TrySetResult();
                if (release is not null) await release.Task.WaitAsync(cancellationToken);
            }

            if (failAfterRelease) throw new InvalidOperationException("offline model failure");
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    public sealed class HeadlessApp
    {
        public static AppBuilder BuildAvaloniaApp() =>
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
    }
}
