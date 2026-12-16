using NUnit.Framework;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         侧栏回退标题在 Desktop 重开历史时的首行语义：跨换行形式只取首行、不拼接后续行、按 Unicode 标量截断、
///         保留末尾标点，并与 Core 摘要使用同一份首行规则。
///     </para>
///     <para>
///         The first-line rule for sidebar fallback titles when Desktop reloads history: keep only the first line
///         across line-break forms, never join later lines, truncate by Unicode scalars, keep terminal punctuation,
///         and share the same first-line rule as the Core summary.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopSessionTitlePreviewTests
{
    [TestCase("请直接在当前 TinyHarness.NET 项目中实施一次明确的 Bug 修复，\r", "请直接在当前 TinyHarness.NET 项目中实施一次明确的 Bug 修复，")]
    [TestCase("旧标题\u2028第二行", "旧标题")]
    [TestCase("\r", "新对话")]
    [TestCase("保留标点？", "保留标点？")]
    public async Task CachedTitleIsSingleLineBeforeHistoryLoads(string cached, string expected)
    {
        await using var manager = new DesktopSessionManager();
        var page = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath(),
                                        "session", null, cached, null, null, null);
        Assert.That(page.Title, Is.EqualTo(expected));
    }

    [TestCase("第一行\r\n第二行", "第一行")]
    [TestCase("第一行\n第二行", "第一行")]
    [TestCase("第一行\r第二行", "第一行")]
    [TestCase("第一行  \r\n第二行", "第一行")]
    [TestCase("第一行\u2028第二行", "第一行")]
    [TestCase("第一行\u2029第二行", "第一行")]
    [TestCase("第一行\v第二行", "第一行")]
    [TestCase("第一行\f第二行", "第一行")]
    [TestCase("如何修复？\n说明", "如何修复？")]
    public async Task HistoryFallbackTitleKeepsOnlyTheFirstLine(string input, string expected)
    {
        await using var manager = new DesktopSessionManager();
        var             page    = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyHistory(UserHistory("history-1", input));
        Assert.That(page.Title, Is.EqualTo(expected));
    }

    [Test]
    public async Task HistoryFallbackTitleNeverJoinsLaterLinesAndKeepsBlankTitle()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath());
        page.ApplyHistory(UserHistory("history-1", "\n只有后续行"));
        Assert.That(page.Title, Is.EqualTo("新对话"), "首行没有可见内容时不把后续行写进标题。");

        page.ApplyHistory(UserHistory("history-2", "第一行\n第二行"));
        Assert.That(page.Title, Is.EqualTo("第一行"));
        page.ApplyHistory(UserHistory("history-3", "第二条消息"));
        Assert.That(page.Title, Is.EqualTo("第一行"), "回退标题只在尚无标题的第一个回合确定一次。");
    }

    [Test]
    public async Task HistoryFallbackTitleTruncatesByRunesWithoutSplittingSurrogatePairs()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath());
        var             input   = new string('中', 47) + "😀更多";
        page.ApplyHistory(UserHistory("history-1", input));
        var title = page.Title;
        Assert.That(title, Is.EqualTo(new string('中', 47) + "😀"));
        Assert.That(title.EnumerateRunes().Count(), Is.EqualTo(SessionTitlePreview.MaxCharacters));
        Assert.That(char.IsHighSurrogate(title[^1]), Is.False);
    }

    [Test]
    public async Task HistoryFallbackTitleMatchesCoreSummaryRule()
    {
        await using var manager = new DesktopSessionManager();
        var             page    = new SessionViewModel(manager, new DesktopSessionFactory(), Path.GetTempPath());
        const string    input   = "修复  CRLF 标题\r\n后续说明";
        page.ApplyHistory(UserHistory("history-1", input));
        Assert.That(page.Title, Is.EqualTo(SessionTitlePreview.FirstLine(input)));
    }

    private static SessionHistoryItem UserHistory(string id, string text) => new()
    {
        Id = id, SessionId = "session", TurnId = "turn-1", Kind = SessionHistoryKind.User, Text = text
    };
}
