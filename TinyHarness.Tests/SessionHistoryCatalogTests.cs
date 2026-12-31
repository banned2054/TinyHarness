using Microsoft.Data.Sqlite;
using NUnit.Framework;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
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
///     <para>
///         SQLite v3 会话历史目录回归：窗口首尾相接、字节预算与超限报告、请求参数校验、删除墓碑与读取中途删除阻断、
///         归属覆盖一致性、小驻留上限下的部分加载与单 Run 组内范围/环绕定位，以及超过 64 个 Run 的批量摘要保留。
///     </para>
///     <para>
///         SQLite v3 session-history catalog regression suite: end-to-end window joins, byte budgets and overflow
///         reporting, request validation, tombstone and mid-read deletion blocking, placement-overlay parity, partial
///         resident-cap traversal and run-scoped range/around-key queries, and batch run-summary retention above 64 runs.
///     </para>
/// </summary>
[TestFixture]
public sealed class SessionHistoryCatalogTests
{
    private static readonly SessionModelIdentity TestModel =
        new("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    /// <summary>
    ///     <para>纯文本 v3 会话：目录尾窗逐项覆盖已追加历史，元数据与严格恢复一致。</para>
    ///     <para>
    ///         A text-only v3 session: the catalog tail window covers appended history items in order, and metadata
    ///         matches strict recovery.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_TextOnlyWindowAndMetadataMatchStrictReads()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "question");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("question"));

        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        await AppendHistoryAsync(store.Database, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "note"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")],
                                 token);

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        store.AssertNoLegacyArtifacts();
        var window = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                     SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
            token);

        Assert.That(window.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "note", "answer" }));
        Assert.That(window.HasEarlier, Is.False);
        Assert.That(window.HasLater, Is.False);
        Assert.That(window.Warning, Is.Null);

        var metadata = catalog.Metadata;
        var strict = await SessionContentResumeReader.ReadPersistedSessionAsync(store.Database, sessionId, token);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.SessionId, Is.EqualTo(strict.Id));
            Assert.That(metadata.Title.Name, Is.EqualTo(strict.Title.Name));
            Assert.That(metadata.Title.Pending, Is.EqualTo(strict.Title.Pending));
            Assert.That(metadata.WorkspaceRoot, Is.EqualTo(strict.WorkspaceRoot));
            Assert.That(metadata.ProjectId, Is.EqualTo(strict.ProjectId));
            Assert.That(metadata.ProjectAssignmentState, Is.EqualTo(strict.ProjectAssignmentState));
            Assert.That(metadata.Model, Is.EqualTo(strict.Model));
            Assert.That(metadata.ModelSelections, Is.EqualTo(strict.ModelSelections));
            Assert.That(metadata.PermissionSelection, Is.EqualTo(strict.PermissionSelection));
            Assert.That(metadata.PermissionSelectionV2, Is.EqualTo(strict.PermissionSelectionV2));
            Assert.That(metadata.PermissionMigration, Is.EqualTo(strict.PermissionMigration));
            Assert.That(metadata.CreatedUtc, Is.EqualTo(strict.CreatedUtc));
            Assert.That(metadata.HasHistoricalRuns, Is.EqualTo(strict.Turns.Any(t => t.Runs.Count > 0)));
            Assert.That(metadata.LastRunError, Is.EqualTo(strict.Turns.LastOrDefault()?.Runs.LastOrDefault()?.Error));
            Assert.That(metadata.RunRevisions.Select(r => (r.RunId, r.ModelSelectionRevision)),
                        Is.EqualTo(strict.Turns.SelectMany(t => t.Runs)
                                         .Select(r => (r.Id, r.ModelSelectionRevision))));
        });
    }

    /// <summary>
    ///     <para>删除墓碑优先于打开与读取：窗口读取交付前若会话被删除，同样必须拒绝返回已读内容。</para>
    ///     <para>
    ///         A deletion tombstone blocks both opening and active reads: if the session is deleted before a window
    ///         read delivers, the read must refuse to return already-read data.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_TombstoneBlocksOpenAndMidReadDelivery()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var workspace = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        using (var writer = store.CreateWriter(sessionId))
        {
            var session = new ChatSession(sessionId, workspace.Root, TestModel);
            session.AddTurn(new SessionTurn("t-1", "question"));
            var context = new ConversationContext();
            context.Append(ChatMessage.System("sys"));
            context.Append(ChatMessage.User("question"));
            await writer.CommitAsync(session, context, token);
        }

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        catalog.TestPageGate = async ct =>
        {
            catalog.TestPageGate = null;
            await SessionContentDeletion.DeleteProductionAsync(
                store.Database, sessionId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ct);
        };

        Assert.That(async () => await catalog.ReadWindowAsync(
                        new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10,
                                                 SessionHistoryPagingLimits.MaxPageBytes), token),
                    Throws.TypeOf<SessionContentStoreException>(), "读取交付前出现删除墓碑必须阻断返回。");
        Assert.That(async () => await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token),
                    Throws.TypeOf<SessionContentStoreException>(), "删除后的会话不得重新打开。");
    }

    /// <summary>
    ///     <para>迁移后业务库归属覆盖目录元数据，与完整恢复的叠加语义逐字段一致。</para>
    ///     <para>
    ///         Post-migration business placement overrides catalog metadata field for field, matching the full
    ///         recovery overlay.
    ///     </para>
    /// </summary>
    [Test]
    public void Catalog_PlacementOverlayMatchesStrictRecoveryOverlay()
    {
        const string sessionId = "0123456789abcdef0123456789abcdef";
        var metadata = new SessionCatalogMetadata
        {
            SessionId              = sessionId,
            ProjectId              = "11111111111111111111111111111111",
            ProjectAssignmentState = SessionProjectAssignmentState.Project
        };
        var strict = new PersistedSession
        {
            Id                     = sessionId,
            ProjectId              = "11111111111111111111111111111111",
            ProjectAssignmentState = SessionProjectAssignmentState.Project
        };
        var placements = new Dictionary<string, SessionStorePlacement>(StringComparer.Ordinal)
        {
            [sessionId] = new SessionStorePlacement(SessionProjectAssignmentState.NoProject, null)
        };

        var overlaidMetadata = SessionPlacementOverlay.Apply(metadata, placements);
        var overlaidStrict   = SessionPlacementOverlay.Apply(strict, placements);
        TestAssert.NotNull(overlaidStrict);
        Assert.Multiple(() =>
        {
            Assert.That(overlaidMetadata.ProjectId, Is.EqualTo(overlaidStrict!.ProjectId));
            Assert.That(overlaidMetadata.ProjectAssignmentState, Is.EqualTo(overlaidStrict.ProjectAssignmentState));
        });

        var missing       = SessionPlacementOverlay.Apply(metadata, new Dictionary<string, SessionStorePlacement>());
        var strictMissing = SessionPlacementOverlay.Apply(strict, new Dictionary<string, SessionStorePlacement>());
        TestAssert.NotNull(strictMissing);
        Assert.Multiple(() =>
        {
            Assert.That(missing.ProjectId, Is.EqualTo(strictMissing!.ProjectId));
            Assert.That(missing.ProjectAssignmentState, Is.EqualTo(strictMissing.ProjectAssignmentState));
        });
    }

    /// <summary>
    ///     <para>
    ///         窗口读取：尾部、更早与更晚窗口在条目数预算下首尾相接，连续读取覆盖全部记录且不重不漏，
    ///         顺序为正序，两端标记与 <see cref="SessionHistoryCatalog.DescribeRange" /> 随覆盖范围变化，
    ///         且 <see cref="SessionHistoryCatalog.EnsureFreshAsync" /> 能看见后续追加记录。
    ///     </para>
    ///     <para>
    ///         Window reads: tail, earlier, and later windows join end to end under the item budget, consecutive reads
    ///         cover every record exactly once in forward order, end flags and <see cref="SessionHistoryCatalog.DescribeRange" />
    ///         follow coverage, and <see cref="SessionHistoryCatalog.EnsureFreshAsync" /> observes later appends.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_WindowReadsJoinEndToEndAndCoverEveryRecordOnce()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "init");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("init"));

        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        for (var batch = 0; batch < 3; batch++)
            await AppendHistoryAsync(store.Database, sessionId,
                                     Enumerable.Range(0, 10)
                                               .Select(index => HistoryItem(sessionId, "t-1", "r-1",
                                                                            SessionHistoryKind.Process,
                                                                            $"note {batch}-{index}"))
                                               .ToArray(),
                                     token);

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        var expected = new[] { "init" }
                       .Concat(Enumerable.Range(0, 3)
                                         .SelectMany(batch => Enumerable.Range(0, 10)
                                                                        .Select(index => $"note {batch}-{index}")))
                       .ToArray();
        Assert.That(expected, Has.Length.EqualTo(31));
        Assert.That(catalog.EntryCount, Is.EqualTo(31));

        var seen = new List<SessionHistoryItem>();
        var tail = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10, SessionHistoryPagingLimits.MaxPageBytes),
            token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(expected.TakeLast(10)));
        Assert.That(tail.HasLater, Is.False);
        Assert.That(tail.HasEarlier, Is.True);
        seen.AddRange(tail.Items);

        var anchor = tail.DisplayPositions[0];
        var guard  = 0;
        while (guard++ < 10)
        {
            var earlier = await catalog.ReadWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 10,
                                         SessionHistoryPagingLimits.MaxPageBytes), token);
            if (earlier.Items.Count == 0)
            {
                Assert.That(earlier.HasEarlier, Is.False);
                break;
            }

            Assert.That(earlier.HasLater, Is.True);
            seen.InsertRange(0, earlier.Items);
            anchor = earlier.DisplayPositions[0];
            if (!earlier.HasEarlier) break;
        }

        Assert.That(seen.Select(item => item.Text), Is.EqualTo(expected), "连续窗口必须不重不漏且保持正序。");
        var exhausted = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 10,
                                     SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(exhausted.Items, Is.Empty);
        Assert.That(exhausted.HasEarlier, Is.False);
        Assert.That(catalog.DescribeRange(anchor.Sequence, anchor.RecordIndex, anchor.Sequence, anchor.RecordIndex),
                    Is.EqualTo((false, true)));

        var later = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Later, anchor, 100,
                                     SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(later.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(1)));
        Assert.That(later.HasLater, Is.False);
        Assert.That(later.HasEarlier, Is.True);

        // 追加新条目并刷新目录后，尾窗能看见最新记录。
        await AppendHistoryAsync(store.Database, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "done")], token);
        await catalog.EnsureFreshAsync(token);
        var refreshedTail = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 2, SessionHistoryPagingLimits.MaxPageBytes),
            token);
        Assert.That(refreshedTail.Items.Select(item => item.Text), Is.EqualTo(new[] { "note 2-9", "done" }));
    }

    /// <summary>
    ///     <para>
    ///         迁移或恢复后 <c>store_epoch</c> 推进到 2 时，尾窗及过程组双向翻页必须沿用持久化代次而非硬编码 1；
    ///         外部再次推进代次仍须拒绝。
    ///     </para>
    ///     <para>
    ///         After migration or restore advances <c>store_epoch</c> to 2, tail and bidirectional run-group paging must
    ///         reuse the persisted epoch instead of hardcoded 1; a further external epoch advance must still be rejected.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_AdvancedStoreEpochPagingSucceedsAndEpochDriftStillRejects()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "init");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("init"));

        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        for (var batch = 0; batch < 3; batch++)
            await AppendHistoryAsync(store.Database, sessionId,
                                     Enumerable.Range(0, 10)
                                               .Select(index => HistoryItem(sessionId, "t-1", "r-1",
                                                                            SessionHistoryKind.Process,
                                                                            $"note {batch}-{index}"))
                                               .ToArray(),
                                     token);

        await using (var connection = await store.OpenConnectionAsync(token))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE store_meta SET value='2' WHERE key='store_epoch';";
            await command.ExecuteNonQueryAsync(token);
        }

        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, token, sessionId);
        Assert.That(runtime.StoreEpoch, Is.EqualTo(2));
        Assert.That(runtime.Database.ExpectedStoreEpoch, Is.EqualTo(2));
        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, token);
        var expected = new[] { "init" }
                       .Concat(Enumerable.Range(0, 3)
                                         .SelectMany(batch => Enumerable.Range(0, 10)
                                                                        .Select(index => $"note {batch}-{index}")))
                       .ToArray();

        var tail = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10,
                                            SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(21).Take(10)));
        Assert.That(tail.HasEarlier, Is.True);
        Assert.That(tail.HasLater, Is.False);

        var earlier = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Earlier, tail.DisplayPositions[0], 10,
                                            SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(earlier.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(11).Take(10)));
        Assert.That(earlier.HasEarlier, Is.True);
        Assert.That(earlier.HasLater, Is.True);

        var later = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Later, earlier.DisplayPositions[^1], 10,
                                            SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(later.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(21).Take(10)));
        Assert.That(later.HasEarlier, Is.True);
        Assert.That(later.HasLater, Is.False);

        // 主时间线同样使用持久化代次，避免仅过程组路径通过。
        var mainEarlier = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Earlier, tail.DisplayPositions[0], 10,
                                     SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(mainEarlier.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(11).Take(10)));

        await using (var connection = await runtime.Database.OpenVerifiedV3ConnectionAsync(token))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE store_meta SET value='3' WHERE key='store_epoch';";
            await command.ExecuteNonQueryAsync(token);
        }

        var driftEx = await Assert.ThrowsAsync<SessionContentStoreException>(
            () => catalog.ReadWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, mainEarlier.DisplayPositions[0], 10,
                                         SessionHistoryPagingLimits.MaxPageBytes), token));
        Assert.That(driftEx!.Category, Is.EqualTo(SessionContentErrorCategory.IdentityOrOwnershipConflict));
    }

    /// <summary>
    ///     <para>窗口字节预算截止页面而不丢记录；单项超过预算时以 Overflow 报告位置与大小并继续读取其余条目。</para>
    ///     <para>
    ///         The window byte budget seals a page without losing records; an item above the budget is reported by
    ///         position and size in Overflow while the remaining entries still load.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_WindowByteBudgetSealsAndReportsOversizedItems()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "start");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("start"));

        var longer   = "small-1" + new string('y', 110);
        var hugeText = new string('x', 4_000);
        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        await AppendHistoryAsync(store.Database, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, longer),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, hugeText),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "small-2"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "small-3")],
                                 token);

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        const int budget = 128;

        var tail = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, budget), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(new[] { "small-2", "small-3" }),
                    "字节预算在更早条目处截止，超限条目不进入窗口正文。");
        Assert.That(tail.HasEarlier, Is.True);
        Assert.That(tail.Overflow, Has.Count.EqualTo(1), "单项超过预算只报告，不中断其余条目。");
        Assert.That(tail.Overflow[0].Size, Is.EqualTo(hugeText.Length));

        var anchor = tail.DisplayPositions[0];
        var earlier = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 200, 1024), token);
        Assert.That(earlier.Items.Select(item => item.Text), Is.EqualTo(new[] { "start", longer }));
        Assert.That(earlier.Overflow, Has.Count.EqualTo(1));
        Assert.That(earlier.Overflow[0].Size, Is.EqualTo(hugeText.Length));
        Assert.That(earlier.HasEarlier, Is.False);
    }

    /// <summary>
    ///     <para>窗口请求校验预算范围与锚点：尾部不得带锚点，更早／更晚必须带有效锚点。</para>
    ///     <para>Window requests validate budgets and anchors: the tail takes no anchor, earlier/later require a valid one.</para>
    /// </summary>
    [Test]
    public async Task Catalog_WindowRequestValidatesBudgetsAndAnchors()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = store.CreateWriter(sessionId);
        var session = new ChatSession(sessionId, store.Root,
                                      new SessionModelIdentity("test", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        session.AddTurn(new SessionTurn("turn", "note"));
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("note"));
        await writer.CommitAsync(session, context, token);
        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        store.AssertNoLegacyArtifacts();
        TestAssert.NotNull(catalog);
        var maxBytes = SessionHistoryPagingLimits.MaxPageBytes;

        Assert.That(() => catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 0, maxBytes), token),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, 0), token),
                    Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, (1, 0), 200, maxBytes), token),
                    Throws.ArgumentException);
        Assert.That(() => catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Later, null, 200, maxBytes), token),
                    Throws.ArgumentException);
        Assert.That(() => catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, (0, 0), 200, maxBytes), token),
                    Throws.ArgumentException);
        await Assert.ThatAsync(async () => await catalog!.ReadWindowAsync(
                                   new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, maxBytes), token),
                               Is.Not.Null);
    }

    /// <summary>
    ///     <para>
    ///         缩小目录驻留上限触发部分加载后，主时间线与单 Run 窗口的正反遍历、范围摘要、环绕键定位与
    ///         <see cref="SessionHistoryCatalog.DescribeRange" /> 仍完整覆盖最早、中段与尾部条目。
    ///     </para>
    ///     <para>
    ///         Under a shrunk resident cap triggering partial loading, forward and reverse traversal, run-range
    ///         summaries, around-key reads, and <see cref="SessionHistoryCatalog.DescribeRange" /> still reach
    ///         earliest, middle, and tail entries exactly.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_PartialResidentCap_ReachesEarliestMiddleAndTailForwardAndReverse()
    {
        const int cap = 20;
        const int processEntries = 120;
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "long run");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("long run"));

        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        for (var start = 1; start <= processEntries; start += 20)
        {
            var batch = Enumerable.Range(start, Math.Min(20, processEntries - start + 1))
                                  .Select(i => HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"step-{i}"))
                                  .ToArray();
            await AppendHistoryAsync(store.Database, sessionId, batch, token);
        }

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        await catalog.TestRebuildWithEntryCapAsync(cap, token);
        Assert.That(catalog.EntryCount, Is.EqualTo(cap));
        Assert.That(catalog.HasRelocatableEarlier, Is.True);
        Assert.That(catalog.TruncationNotice, Is.Null);

        var runSummary = await catalog.DescribeRunRangeAsync("r-1", null, null, token);
        Assert.That(runSummary.LogicalCount, Is.EqualTo(processEntries));
        Assert.That(catalog.TryGetExactRunRange("r-1", null, null, out var exact), Is.True);
        Assert.That(exact.LogicalCount, Is.EqualTo(processEntries));

        // 反向遍历单 Run 全部 120 条，再正向遍历回尾部。
        var reverseTexts = new List<string>();
        var window = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 25,
                                            SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(window.HasLater, Is.False);
        Assert.That(window.HasEarlier, Is.True);
        reverseTexts.AddRange(window.Items.Select(i => i.Text!));

        var steps = 0;
        while (window.HasEarlier && steps++ < 20)
        {
            window = await catalog.ReadRunWindowAsync(
                "r-1",
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, window.DisplayPositions[0], 25,
                                         SessionHistoryPagingLimits.MaxPageBytes), token);
            reverseTexts.InsertRange(0, window.Items.Select(i => i.Text!));
        }

        var expectedRunTexts = Enumerable.Range(1, processEntries).Select(i => $"step-{i}").ToArray();
        Assert.That(window.HasEarlier, Is.False);
        Assert.That(reverseTexts, Is.EqualTo(expectedRunTexts));
        var earliestId = window.Items[0].Id;

        var forwardTexts = new List<string>(window.Items.Select(i => i.Text!));
        steps = 0;
        while (window.HasLater && steps++ < 20)
        {
            window = await catalog.ReadRunWindowAsync(
                "r-1",
                new HistoryWindowRequest(HistoryWindowDirection.Later, window.DisplayPositions[^1], 25,
                                         SessionHistoryPagingLimits.MaxPageBytes), token);
            forwardTexts.AddRange(window.Items.Select(i => i.Text!));
        }

        Assert.That(window.HasLater, Is.False);
        Assert.That(forwardTexts, Is.EqualTo(expectedRunTexts));

        // 围绕最早条目定位：即便它不在 20 条驻留尾部内，仍可精确读回。
        var aroundEarliest = await catalog.ReadRunWindowAroundAsync(
            "r-1", earliestId, 10, SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(aroundEarliest, Is.Not.Null);
        Assert.That(aroundEarliest!.Items.Any(i => i.Id == earliestId), Is.True);
        Assert.That(aroundEarliest.HasEarlier, Is.False);
        Assert.That(aroundEarliest.HasLater, Is.True);

        // 驻留尾部内的最后条目可通过 FindRunEntryPosition 定位，且遍历后驻留目录条目仍不超过 cap。
        var tailEntry = catalog.SnapshotEntries().Entries[^1];
        Assert.That(catalog.FindRunEntryPosition("r-1", tailEntry.DisplayId),
                    Is.EqualTo((tailEntry.DisplaySequence, tailEntry.DisplayRecordIndex)));
        Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(cap));
    }

    /// <summary>
    ///     <para>单会话包含超过 64 个 Run 时，批量摘要接口返回并保留全部 70 个 Run 的精确范围，不因缓存上限淘汰本批结果。</para>
    ///     <para>
    ///         When a session contains more than 64 runs, batch summary loading computes and retains exact ranges for
    ///         all 70 requested runs without evicting entries from the current batch.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_BatchRunSummaries_RetainsAllAbove64Runs()
    {
        const int runCount = 70;
        const int itemsPerRun = 3;
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var allRunIds = Enumerable.Range(1, runCount).Select(i => $"run-{i:D2}").ToArray();
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        using (var writer = store.CreateWriter(sessionId))
        {
            await writer.CommitAsync(session, context, token);
        }

        await using (var incremental = new SessionContentIncrementalStore(store.Database))
        {
            var protocolIndex = 1;
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var r = 1; r <= runCount; r++)
            {
                var turnId = $"turn-{r:D2}";
                var runId  = $"run-{r:D2}";
                var facts  = new List<SessionContentFact>
                {
                    new StartTurnWithUserMessageFact(turnId, r - 1, $"Turn {r}", $"msg-u-{r:D2}", protocolIndex++,
                                                     $"disp-u-{r:D2}", $"ev-u-{r:D2}",
                                                     InitialRunId : runId, InitialRunOrder : 0)
                };
                for (var round = 1; round <= itemsPerRun; round++)
                {
                    var id = $"msg-{r:D2}-{round}";
                    facts.Add(new AppendProtocolMessageFact(
                        runId, id, protocolIndex++, "Assistant", $"r{r:D2}-step{round}",
                        TurnIdForTimeline : turnId, DisplayEntryId : id,
                        TimelineEntryKind : SessionHistoryKind.Process,
                        AdvanceCompleteBoundary : true, EventId : $"ev-{id}"));
                }

                facts.Add(new FinishRunFact(turnId, runId, "Completed", null, null, 1, 0,
                                            CompletionAuditEventId : $"ev-fin-{r:D2}"));
                await incremental.CommitBatchAsync(
                    new SessionContentBatchRequest(sessionId, Guid.NewGuid().ToString("N"), null, nowMs + r, facts),
                    token);
            }
        }

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        await catalog.TestRebuildWithEntryCapAsync(40, token);
        Assert.That(catalog.HasRelocatableEarlier, Is.True);

        await catalog.EnsureRunRangeSummariesAsync(allRunIds, token);

        foreach (var runId in allRunIds)
        {
            Assert.That(catalog.TryGetExactRunRange(runId, null, null, out var range), Is.True,
                        $"本批全部 70 个 Run 均须保留在缓存中，缺失 {runId}。");
            Assert.That(range.LogicalCount, Is.EqualTo(itemsPerRun),
                        $"Run {runId} 的逻辑计数必须精确为 {itemsPerRun}。");
        }
    }

    private static readonly (string Label, string? Body, bool Expected)[] ReasoningCases =
    [
        ("null", null, false),
        ("empty", "", false),
        ("space", " ", false),
        ("newline", "\n", false),
        ("tab", "\t", false),
        ("nbsp", "\u00A0", false),
        ("ideographic", "\u3000", false),
        ("nel", "\u0085", false),
        ("single-char", "想", true),
        ("punctuation", ".", true),
        ("multi-paragraph", "第一段\n第二段", true),
        ("embedded-nul", "\0", true),
        ("space-around-nul", " \0 ", true),
        ("large-200kb", new string('x', 200 * 1024), true)
    ];

    /// <summary>
    ///     <para>
    ///         已迁移 S7 库中直接存在的空白 reasoning_content_id 经窗口元数据过滤；单字符与多段有效思考保留，
    ///         且窗口不提前物化任何思考正文。
    ///     </para>
    ///     <para>
    ///         Blank reasoning_content_id values already present in migrated S7 stores are filtered by window metadata;
    ///         single-character and multi-paragraph reasoning stays visible without eager body materialization.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_HasReasoningFiltersBlankUnicodeBodiesWithoutMaterializingReasoning()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "init");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("init"));
        using (var writer = store.CreateWriter(sessionId))
            await writer.CommitAsync(session, context, token);

        for (var i = 0; i < ReasoningCases.Length; i++)
            await AppendHistoryAsync(store.Database, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"case-{i}")],
                                     token);

        await using (var connection = await store.OpenConnectionAsync(token))
        {
            using var tx = connection.BeginTransaction(deferred: true);
            using var query = connection.CreateCommand();
            query.Transaction = tx;
            query.CommandText = """
                SELECT display_entry_id FROM timeline_entry
                WHERE session_id=$sid AND entry_kind='process'
                ORDER BY first_commit_position, first_event_index
                """;
            query.Parameters.AddWithValue("$sid", sessionId);
            var ids = new List<string>();
            using (var reader = query.ExecuteReader())
                while (reader.Read()) ids.Add(reader.GetString(0));
            Assert.That(ids, Has.Count.EqualTo(ReasoningCases.Length));
            for (var i = 0; i < ids.Count; i++)
                if (ReasoningCases[i].Body is { } body)
                    AttachReasoningBlob(connection, tx, sessionId, ids[i], body);
            tx.Commit();
        }

        // 模拟真实迁移库重开，不依赖任何进程内缓存。
        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, token, sessionId);
        var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, sessionId, token);
        var window = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, SessionHistoryPagingLimits.MaxPageItems,
                                     SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(catalog.ContentBodiesMaterialized, Is.EqualTo(window.Items.Count),
                    "窗口只物化主正文，不提前物化任何思考正文。");
        for (var i = 0; i < ReasoningCases.Length; i++)
        {
            var (label, _, expected) = ReasoningCases[i];
            var item = window.Items.Single(x => x.Text == $"case-{i}");
            Assert.That(item.ContentRow!.HasReasoning, Is.EqualTo(expected), $"用例 {label} 的 HasReasoning 不符。");
            Assert.That(item.ContentRow.ReasoningText, Is.Null, $"用例 {label} 不得提前物化思考正文。");
            Assert.That(item.Reasoning, Is.Null);
        }

        var valid = window.Items.Single(x => x.Text == "case-8");
        Assert.That(await catalog.ReadContentReasoningAsync(valid.Id, SessionHistoryPagingLimits.MaxPageBytes, token),
                    Is.EqualTo("想"), "按需读取仍返回原始非空白思考正文。");
        var blank = window.Items.Single(x => x.Text == "case-2");
        Assert.That(await catalog.ReadContentReasoningAsync(blank.Id, SessionHistoryPagingLimits.MaxPageBytes, token),
                    Is.EqualTo(" "), "存储中的原始空白正文保持不变，仅展示语义过滤。");
    }

    /// <summary>
    ///     <para>新协议写入路径以非空白判定可见思考入口，同时保留原始协议 reasoning parts。</para>
    ///     <para>The new protocol write path gates visible reasoning on non-blank text while preserving original reasoning parts.</para>
    /// </summary>
    [Test]
    public async Task NewProtocolPath_IgnoresBlankVisibleReasoning_ButPreservesReasoningParts()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        using var store = await V3TestSessionStore.CreateAsync(token);
        var sessionId = Guid.NewGuid().ToString("N");
        var session = new ChatSession(sessionId, store.Root, TestModel);
        var turn = new SessionTurn("t-1", "init");
        var run = new SessionRun("r-1", sessionId, turn.Id);
        session.AddTurn(turn);
        turn.AddRun(run);
        var context = new ConversationContext();
        context.Append(ChatMessage.System("sys"));
        context.Append(ChatMessage.User("init"));
        using (var writer = store.CreateWriter(sessionId))
            await writer.CommitAsync(session, context, token);

        var blankId = Guid.NewGuid().ToString("N");
        var validId = Guid.NewGuid().ToString("N");
        await using (var incremental = new SessionContentIncrementalStore(store.Database))
        {
            await incremental.CommitBatchAsync(
                new SessionContentBatchRequest(sessionId, Guid.NewGuid().ToString("N"), null,
                                               DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                               [
                                                   new AppendProtocolMessageFact(
                                                       "r-1", Guid.NewGuid().ToString("N"), 2, "Assistant",
                                                       "blank body", TurnIdForTimeline : "t-1",
                                                       DisplayEntryId : blankId, TimelineEntryKind : SessionHistoryKind.Process,
                                                       AdvanceCompleteBoundary : true, EventId : "ev-blank",
                                                       ReasoningParts : [new SessionContentReasoningPart("\u3000", null, null)],
                                                       VisibleReasoningText : "\u3000"),
                                                   new AppendProtocolMessageFact(
                                                       "r-1", Guid.NewGuid().ToString("N"), 3, "Assistant",
                                                       "valid body", TurnIdForTimeline : "t-1",
                                                       DisplayEntryId : validId, TimelineEntryKind : SessionHistoryKind.Process,
                                                       AdvanceCompleteBoundary : true, EventId : "ev-valid",
                                                       ReasoningParts : [new SessionContentReasoningPart("想", null, null)],
                                                       VisibleReasoningText : "想")
                                               ]),
                token);
        }

        await using (var connection = await store.OpenConnectionAsync(token))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT display_entry_id, reasoning_content_id FROM timeline_entry
                WHERE session_id=$sid AND display_entry_id IN ($blank, $valid)
                """;
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$blank", blankId);
            command.Parameters.AddWithValue("$valid", validId);
            var reasoningIds = new Dictionary<string, string?>(StringComparer.Ordinal);
            using (var reader = command.ExecuteReader())
                while (reader.Read()) reasoningIds[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            Assert.That(reasoningIds[blankId], Is.Null, "空白思考不得写入 reasoning_content_id。");
            Assert.That(reasoningIds[validId], Is.Not.Null, "有效思考仍写入 reasoning_content_id。");

            command.CommandText = """
                SELECT count(*) FROM protocol_message_part p JOIN protocol_message m
                  ON m.session_id=p.session_id AND m.message_id=p.message_id
                WHERE p.session_id=$sid AND p.part_kind='reasoning'
                """;
            Assert.That(Convert.ToInt32(command.ExecuteScalar()), Is.EqualTo(2),
                        "协议原始 reasoning parts 原样保留，不因可见性收口而丢失。");
        }

        var catalog = await SessionHistoryCatalog.OpenContentAsync(store.Database, sessionId, token);
        var window = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, SessionHistoryPagingLimits.MaxPageItems,
                                     SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(window.Items.Single(i => i.Id == blankId).ContentRow!.HasReasoning, Is.False);
        Assert.That(window.Items.Single(i => i.Id == validId).ContentRow!.HasReasoning, Is.True);
    }

    private static void AttachReasoningBlob(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string displayEntryId, string body)
    {
        var contentId = "reasoning-" + displayEntryId;
        var bytes = Encoding.UTF8.GetBytes(body);
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id,
                                      body_text, byte_length, sha256, created_utc)
            VALUES ($sid, $cid, 'assistant_reasoning', $owner, $body, $len, $sha, 1);
            UPDATE timeline_entry SET reasoning_content_id = $cid
            WHERE session_id = $sid AND display_entry_id = $did;
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        command.Parameters.AddWithValue("$cid", contentId);
        command.Parameters.AddWithValue("$owner", $"msg:{displayEntryId}:r:visible");
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$len", bytes.Length);
        command.Parameters.AddWithValue("$sha", Convert.ToHexStringLower(SHA256.HashData(bytes)));
        command.Parameters.AddWithValue("$did", displayEntryId);
        command.ExecuteNonQuery();
    }

    private static SessionHistoryItem HistoryItem(
        string sessionId, string turnId, string runId, string kind, string text) => new()
    {
        Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId, Kind = kind, Text = text
    };

    private static async Task AppendHistoryAsync(
        SessionContentDatabase database, string sessionId, IReadOnlyList<SessionHistoryItem> items,
        CancellationToken token)
    {
        int nextProtocolIndex;
        await using (var conn = await database.OpenVerifiedV3ConnectionAsync(token))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COALESCE(MAX(protocol_index), -1) + 1 FROM protocol_message WHERE session_id = $sid;";
            cmd.Parameters.AddWithValue("$sid", sessionId);
            nextProtocolIndex = Convert.ToInt32(await cmd.ExecuteScalarAsync(token));
        }

        var facts = new SessionContentFact[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var id   = Guid.NewGuid().ToString("N");
            facts[i] = new AppendProtocolMessageFact(
                item.RunId,
                id,
                nextProtocolIndex + i,
                "Assistant",
                item.Text,
                TurnIdForTimeline : item.TurnId,
                DisplayEntryId : id,
                TimelineEntryKind : item.Kind,
                AdvanceCompleteBoundary : true,
                EventId : $"ev-{id}");
        }

        await using var incremental = new SessionContentIncrementalStore(database);
        await incremental.CommitBatchAsync(
            new SessionContentBatchRequest(sessionId, Guid.NewGuid().ToString("N"), null,
                                           DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), facts),
            token);
    }
}
