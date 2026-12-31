using NUnit.Framework;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>通过 v3 增量写入和侧栏读取验证列表摘要边界。</para>
///     <para>Verifies list summary boundaries through v3 incremental writes and sidebar reads.</para>
/// </summary>
public class SessionStorageBoundaryTests
{
    private static readonly string SessionId = new('a', 32);
    private static readonly DateTimeOffset Created = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);

    [TestCase(false)]
    [TestCase(true)]
    public async Task TitleOnlyBatch_PreservesActivityTurnCountAndSavedName(bool appendPending)
    {
        await TestTempDir.RunStrictAsync(async root =>
        {
            var db = new SessionContentDatabase(root.Root);
            await db.CreateNewAsync(default);
            await using var store = new SessionContentIncrementalStore(db);
            await SeedAsync(store, "第一条输入");
            var activity = Created.AddMinutes(1);
            var titled = Created.AddMinutes(2);
            await store.CommitBatchAsync(new SessionContentBatchRequest(SessionId, "title", 1, titled.ToUnixTimeMilliseconds(),
                [new RecordControlEventFact("session-title", """{"name":"生成的名称","pending":false}""", "saved")]), default);
            if (appendPending)
            {
                titled = titled.AddMinutes(1);
                await store.CommitBatchAsync(new SessionContentBatchRequest(SessionId, "retry", 2, titled.ToUnixTimeMilliseconds(),
                    [new RecordControlEventFact("session-title", """{"name":null,"pending":true}""", "pending")]), default);
            }

            var summary = (await MainWindowViewModel.ReadContentRowsAsync(db, 10, default)).Single().Summary!;
            Assert.Multiple(() =>
            {
                Assert.That(summary.Title, Is.EqualTo("生成的名称"));
                Assert.That(summary.TurnCount, Is.EqualTo(1));
                Assert.That(summary.LastActivityUtc, Is.EqualTo(activity));
                Assert.That(summary.UpdatedUtc, Is.EqualTo(titled));
            });
        });
    }

    [TestCase(null, null)]
    [TestCase("\n只有后续行", null)]
    [TestCase("第一条输入\n其他内容", "第一条输入")]
    [TestCase("第一行\r\n第二行", "第一行")]
    [TestCase("第一行\r第二行", "第一行")]
    [TestCase("第一行\u2028第二行", "第一行")]
    [TestCase("第一行\v第二行", "第一行")]
    [TestCase("如何修复？\n说明", "如何修复？")]
    public async Task WithoutTitleEvent_FallsBackToFirstTurnLineThenToSessionIdPrefix(string? input, string? expected)
    {
        await TestTempDir.RunStrictAsync(async root =>
        {
            var db = new SessionContentDatabase(root.Root);
            await db.CreateNewAsync(default);
            await using var store = new SessionContentIncrementalStore(db);
            await SeedAsync(store, input);
            var summary = (await MainWindowViewModel.ReadContentRowsAsync(db, 10, default)).Single().Summary!;
            Assert.That(summary.Title, Is.EqualTo(expected ?? SessionId[..8]));
            Assert.That(summary.TurnCount, Is.EqualTo(input is null ? 0 : 1));
        });
    }

    [Test]
    public Task WithoutTitleEvent_FallbackTruncatesByRunes()
    {
        var prefix = new string('中', 47) + "😀";
        return WithoutTitleEvent_FallsBackToFirstTurnLineThenToSessionIdPrefix(prefix + "问题？", prefix);
    }

    private static async Task SeedAsync(SessionContentIncrementalStore store, string? input)
    {
        await store.CreateSessionAsync(SessionId, @"c:\work\alpha", "offline", Created.ToUnixTimeMilliseconds(), default);
        if (input is null) return;
        await store.CommitBatchAsync(new SessionContentBatchRequest(SessionId, "turn", 0, Created.AddMinutes(1).ToUnixTimeMilliseconds(),
            [new StartTurnWithUserMessageFact("turn-1", 0, input, "message", 0, "display", "event")]), default);
    }
}
