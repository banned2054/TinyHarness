using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

/// <summary>
///     <para>验证 v3 历史窗口、固定上界分页、旧日志严格扫描与损坏诊断。</para>
///     <para>Verifies v3 history windows, fixed-ceiling paging, strict legacy-log scanning, and corruption diagnostics.</para>
/// </summary>
public sealed class SessionHistoryPagingTests
{
    /// <summary>
    ///     <para>验证千条历史跨页不重不漏，读取期间追加不改变原分页上界。</para>
    ///     <para>
    ///         Verifies that a thousand history items page without gaps or duplicates and that appends do not change the
    ///         original ceiling.
    ///     </para>
    /// </summary>
    [Test]
    public async Task V3_PreservesFixedUpperBoundAcrossAppendAndSameBatchBoundaries()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = store.CreateRawWriter(sessionId);
        var session = new ChatSession(sessionId, store.Root,
                                      new SessionModelIdentity("test", "https://example.invalid/v1", ChatApiKind.ChatCompletions));
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        await writer.CommitAsync(session, context, token);
        var facts = new List<SessionContentFact>
        {
            new StartTurnWithUserMessageFact("turn", 0, "item-0000", "message", 1, "entry-0", "user", "run", 0)
        };
        for (var i = 1; i < 1000; i++)
            facts.Add(new RecordImportedTimelineEntryFact("turn", "run", $"entry-{i}", "process", $"item-{i:D4}"));
        await writer.CommitRecorderBatchAsync(facts, 1, null, token);

        await using var db = await store.OpenConnectionAsync(token);
        const int bytes = SessionHistoryPagingLimits.MaxPageBytes;
        var page = SessionContentQueryStore.SelectTail(db, null, sessionId, SessionContentWindowScope.Main, 100, bytes);
        Assert.That(page.Items, Has.Count.EqualTo(100));
        Assert.That(page.SnapshotUpperCommitPosition, Is.EqualTo(2));
        TestAssert.NotNull(page.EarlierCursor);
        await writer.CommitRecorderBatchAsync(
            [new AppendProtocolMessageFact("run", "late-message", 2, "Assistant", "appended-after-first-page",
                                           TurnIdForTimeline : "turn", DisplayEntryId : "late", TimelineEntryKind : "final",
                                           AdvanceCompleteBoundary : true, EventId : "late-event")],
            1, null, token);

        var allOriginal = page.Items.ToList();
        while (page.HasEarlier)
        {
            page = SessionContentQueryStore.ReadEarlier(db, null, page.EarlierCursor!, 100, bytes);
            Assert.That(page.SnapshotUpperCommitPosition, Is.EqualTo(2));
            Assert.That(page.Items, Has.Count.EqualTo(100));
            allOriginal.InsertRange(0, page.Items);
        }

        Assert.That(allOriginal, Has.Count.EqualTo(1000));
        Assert.That(allOriginal.Select(item => item.BodyText),
                    Is.EqualTo(Enumerable.Range(0, 1000).Select(i => $"item-{i:D4}")));
        Assert.That(allOriginal.Select(item => item.DisplayEntryId).Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(1000));
        Assert.That(allOriginal.Any(item => item.BodyText == "appended-after-first-page"), Is.False);
        var fresh = SessionContentQueryStore.SelectTail(db, null, sessionId, SessionContentWindowScope.Main, 1, bytes);
        Assert.That(fresh.Items.Single().BodyText, Is.EqualTo("appended-after-first-page"));
        store.AssertNoLegacyArtifacts();
    }

    /// <summary>
    ///     <para>验证尾部半行被严格扫描器明确拒绝，且原文件未被截断。</para>
    ///     <para>Verifies that a trailing partial line is explicitly rejected by the strict scanner without truncating the file.</para>
    /// </summary>
    [Test]
    public async Task StrictScanner_RejectsIncompleteTailWithoutTruncatingFile()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = new LegacyJsonlFixture(dir.Root, sessionId);
        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
        await writer.AppendRecordsAsync(
            [new SessionLogRecord(string.Empty, "history",
                                  JsonSerializer.SerializeToElement(new SessionHistoryItem
                                  {
                                      Id        = string.Empty,
                                      SessionId = sessionId,
                                      TurnId    = "test-turn",
                                      Kind      = SessionHistoryKind.User,
                                      Text      = "complete"
                                  }, SessionHistoryJsonContext.Default.SessionHistoryItem))],
            CancellationToken.None);
        var path     = writer.SnapshotPath;
        var original = await File.ReadAllBytesAsync(path);
        await File.WriteAllBytesAsync(path, original[..^1]);
        var truncatedLength = new FileInfo(path).Length;

        var strictError =
            await TestAssert.ThrowsAsync<SessionStoreException>(() => SessionLogScanner.ScanAsync(path, sessionId, null,
                                                                     null, false,
                                                                     static (_, _) => ValueTask.CompletedTask,
                                                                     CancellationToken.None));
        TestAssert.Contains("incomplete line", strictError.Message, StringComparison.Ordinal);
        Assert.That(new FileInfo(path).Length, Is.EqualTo(truncatedLength));
    }
}
