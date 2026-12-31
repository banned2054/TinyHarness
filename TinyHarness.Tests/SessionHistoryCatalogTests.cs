using TinyHarness.Tests.SessionStorage.R6;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         M3 轻量目录验收：目录页与旧读取逐字段一致、扫描次数上界、追加合并、同长度替换、截断、
///         错误偏移、损坏尾行、墓碑、归属叠加与预算临界。
///     </para>
///     <para>
///         M3 catalog acceptance: field-for-field parity with the legacy reader, scan-count bounds, append
///         merging, same-length replacement, truncation, wrong offsets, damaged tails, tombstones, placement
///         overlay, and budget edges.
///     </para>
/// </summary>
[TestFixture]
public sealed class SessionHistoryCatalogTests
{
    /// <summary>
    ///     <para>纯文本日志：目录页逐项覆盖追加的历史条目，元数据与严格恢复一致。</para>
    ///     <para>
    ///         A text-only log: catalog pages cover the appended history items in order, and metadata matches
    ///         the strict recovery.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_TextOnlyPageAndMetadataMatchStrictReads()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.User, "question"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "note"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")]);
        var token = TestContext.CurrentContext.CancellationToken;

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var catalogPage = await catalog!.ReadPageAsync(SessionHistoryPagingLimits.MaxPageItems, null, token);

        Assert.That(catalogPage.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "note", "answer" }));
        Assert.That(catalogPage.UpperSequence, Is.EqualTo(2));
        Assert.That(catalogPage.NextCursor, Is.Null);
        Assert.That(catalogPage.Warning, Is.Null);

        var metadata = catalog.Metadata;
        var strict   = await SessionStoreReader.ReadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(strict);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.SessionId, Is.EqualTo(strict!.Id));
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
            Assert.That(metadata.HasHistoricalRuns, Is.EqualTo(strict.Turns.Any(turn => turn.Runs.Count > 0)));
            Assert.That(metadata.LastRunError, Is.EqualTo(strict.Turns.LastOrDefault()?.Runs.LastOrDefault()?.Error));
            Assert.That(metadata.RunRevisions.Select(run => (run.RunId, run.ModelSelectionRevision)),
                        Is.EqualTo(strict.Turns.SelectMany(turn => turn.Runs)
                                          .Select(run => (run.Id, run.ModelSelectionRevision))));
        });
    }

    /// <summary>
    ///     <para>删除墓碑优先于日志存在性：建立与重建都拒绝复活会话。</para>
    ///     <para>A deletion tombstone wins over log existence: building and rebuilding both refuse to resurrect the session.</para>
    /// </summary>
    [Test]
    public async Task Catalog_TombstoneBlocksLoadAndRebuild()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        string    path;
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.User, "question")]);
            path = writer.SnapshotPath;
        }

        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scans = catalog!.FullScanCount;

        // 模拟删除中断的旧库状态：日志已撤入待删目录但尚未收尾，读取端必须拒绝复活会话。
        // Simulates the interrupted legacy-deletion state: the log moved aside without cleanup, so readers must refuse.
        var pending = Path.Combine(dir.Root, ".pending-session-deletions");
        Directory.CreateDirectory(pending);
        File.Move(path, Path.Combine(pending, sessionId + SessionLogFormat.LogFileSuffix));
        Assert.That(async () => await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token),
                    Throws.TypeOf<SessionStoreException>(), "墓碑后的目录建立必须拒绝，不得复活会话。");
        Assert.That(async () => await catalog!.ReadPageAsync(10, null, token),
                    Throws.TypeOf<SessionStoreException>());
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans));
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

        var missing = SessionPlacementOverlay.Apply(metadata, new Dictionary<string, SessionStorePlacement>());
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
    ///         M4 窗口读取：尾部、更早与更晚窗口在条目数预算下首尾相接，连续读取覆盖全部记录且不重不漏，
    ///         顺序与正序分页一致，两端标记随覆盖范围变化。
    ///     </para>
    ///     <para>
    ///         M4 window reads: tail, earlier, and later windows join end to end under the item budget, consecutive reads
    ///         cover every record exactly once in the same order as forward paging, and the end flags follow the coverage.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_WindowReadsJoinEndToEndAndCoverEveryRecordOnce()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        // 三个批次各 10 条，使窗口边界跨越批次。
        // Three batches of ten records each so window boundaries cross batches.
        for (var batch = 0; batch < 3; batch++)
            await AppendHistoryAsync(writer, sessionId, Enumerable.Range(0, 10)
                                                                 .Select(index => HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process,
                                                                                              $"note {batch}-{index}"))
                                                                 .ToArray());
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var expected = Enumerable.Range(0, 3)
                                 .SelectMany(batch => Enumerable.Range(0, 10)
                                                               .Select(index => $"note {batch}-{index}"))
                                 .ToArray();
        Assert.That(expected, Has.Length.EqualTo(30));
        Assert.That(catalog!.EntryCount, Is.EqualTo(30));

        var seen = new List<SessionHistoryItem>();
        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10, 8 * 1024 * 1024), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(expected.TakeLast(10)),
                    "尾部窗口按正序返回最新十条。");
        Assert.That(tail.HasLater, Is.False);
        Assert.That(tail.HasEarlier, Is.True);
        seen.AddRange(tail.Items);

        var anchor = PositionOf(catalog, tail.Items[0].Id);
        for (var round = 0; round < 2; round++)
        {
            var earlier = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 10,
                                                                                 8 * 1024 * 1024), token);
            Assert.That(earlier.HasLater, Is.True);
            Assert.That(earlier.Items, Has.Count.EqualTo(10));
            // 更早窗口整体放在已见条目之前，保持最终序列为正序。
            // Each earlier window goes before everything seen so far, keeping the final sequence in forward order.
            seen.InsertRange(0, earlier.Items);
            anchor = PositionOf(catalog, earlier.Items[0].Id);
        }

        Assert.That(seen.Select(item => item.Text), Is.EqualTo(expected), "连续窗口不重不漏且保持正序。");
        var exhausted = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 10,
                                                                               8 * 1024 * 1024), token);
        Assert.That(exhausted.Items, Is.Empty);
        Assert.That(exhausted.HasEarlier, Is.False, "到达起点后不再报告更早历史。");
        Assert.That(exhausted.HasLater, Is.True);
        Assert.That(catalog.DescribeRange(anchor.Sequence, anchor.RecordIndex, anchor.Sequence, anchor.RecordIndex),
                    Is.EqualTo((false, true)));

        var later = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Later, anchor, 100,
                                                                           8 * 1024 * 1024), token);
        Assert.That(later.Items.Select(item => item.Text), Is.EqualTo(expected.Skip(1)),
                    "更晚窗口从起点之后读回其余全部记录，锚点本身不含。");
        Assert.That(later.HasLater, Is.False);
        Assert.That(later.HasEarlier, Is.True);
        Assert.That(catalog.FullScanCount, Is.EqualTo(1), "窗口读取不增加完整扫描次数。");
        return;

        static (long Sequence, int RecordIndex) PositionOf(SessionHistoryCatalog catalog, string id)
        {
            var entry = catalog.SnapshotEntries().Entries.Single(item => item.Id == id);
            return (entry.DisplaySequence, entry.DisplayRecordIndex);
        }
    }

    /// <summary>
    ///     <para>
    ///         窗口字节预算截止页面而不丢记录；单项超过预算时以 Overflow 报告位置与大小并继续读取其余条目，
    ///         正序分页对同一条记录仍明确报错。
    ///     </para>
    ///     <para>
    ///         The window byte budget seals a page without losing records; an item above the budget is reported by
    ///         position and size while the remaining entries still load, and forward paging still fails explicitly on it.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_WindowByteBudgetSealsAndReportsOversizedItems()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        // 一批四条：预算取最新两条投影尺寸之和加少量余量，恰好容纳最新两条并在更早条目处截止；第二条为超限条目。
        // Four records in one batch: the budget is the projected size of the latest two plus a small margin, holding exactly
        // the latest two and sealing before the earlier entry; the second record is oversized.
        var longer = "small-1" + new string('y', 300);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, longer),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, new string('x', 4000)),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "small-2"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "small-3")]);
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var items  = (await catalog.ReadPageAsync(200, null, token)).Items;
        var sizes  = items.Select(item => Serialize([item]).Length / 2).ToArray();
        var budget = sizes[2] + sizes[3] + 8;
        Assert.That(sizes[1], Is.GreaterThan(budget), "前置：超限条目确实超过窗口预算。");

        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, budget), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(new[] { "small-2", "small-3" }),
                    "字节预算在更早条目处截止，超限条目不进入窗口。");
        Assert.That(tail.HasEarlier, Is.True);
        Assert.That(tail.Overflow, Has.Count.EqualTo(1), "单项超过预算只报告，不中断其余条目。");
        Assert.That(tail.Overflow[0].Sequence, Is.EqualTo(tail.Items[0].Sequence));
        Assert.That(tail.Overflow[0].RecordIndex, Is.EqualTo(1));
        Assert.That(tail.Overflow[0].Size, Is.EqualTo(sizes[1]));

        var anchor = PositionOf(catalog!, tail.Items[0].Id);
        var earlier = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 200, budget), token);
        Assert.That(earlier.Items.Select(item => item.Text), Is.EqualTo(new[] { longer }));
        Assert.That(earlier.Overflow.Select(item => (item.Sequence, item.RecordIndex, item.Size)),
                    Is.EqualTo(new[] { (tail.Overflow[0].Sequence, 1, sizes[1]) }),
                    "超限条目位于锚点之前，更早窗口再次报告它的位置与大小。");
        Assert.That(earlier.HasEarlier, Is.False);

        catalog.TestPageByteLimit = budget;
        // 正序分页从超限条目开始一页时仍明确报错；它位于页首才会抛出，位于页中只按预算截页。
        // Forward paging still fails explicitly when the oversized entry starts the page; mid-page it only seals the page.
        var cursor = new SessionHistoryCursor(sessionId, catalog.ReliableUpperSequence, items[0].Sequence, 0, null);
        Assert.That(async () => await catalog.ReadPageAsync(200, cursor, token), Throws.TypeOf<SessionStoreException>(),
                    "正序分页对单项超限保持明确报错。");
        return;

        static (long Sequence, int RecordIndex) PositionOf(SessionHistoryCatalog catalog, string id)
        {
            var entry = catalog.SnapshotEntries().Entries.Single(item => item.Id == id);
            return (entry.DisplaySequence, entry.DisplayRecordIndex);
        }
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
                                      new SessionModelIdentity("test", "https://example.invalid/v1", ChatApiKind.ChatCompletions));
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
        await Assert.ThatAsync(async () => await catalog!.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, maxBytes), token),
                               Is.Not.Null);
    }

    /// <summary>
    ///     <para>
    ///         目录条目超过硬上限时丢弃最旧部分并保留最新：截断说明明示范围，未被引用的批次被裁剪，
    ///         追加合并后上限仍然成立，窗口读取与分页都从保留的起点开始。
    ///     </para>
    ///     <para>
    ///         Above the entry hard cap the catalog drops the oldest part and keeps the latest: the truncation notice states
    ///         the range, unreferenced batches are pruned, the cap still holds after append merges, and window reads and
    ///         paging both start from the retained head.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_EntryCapDropsOldestAndPrunesBatches()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        var appendedIds = new List<string>();
        for (var index = 0; index < 40; index++)
            appendedIds.AddRange((await AppendHistoryAsync(writer, sessionId,
                                  [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"note {index}")]))
                                 .Select(record => record.Id));
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        await catalog!.TestRebuildWithEntryCapAsync(8, token);
        Assert.That(catalog.EntryCount, Is.EqualTo(8), "每批一条时按四分之一裁剪，四十条后保留八条。");
        Assert.That(catalog.TruncationNotice, Is.Not.Null.And.Contain("32"), "说明中指出丢弃的更早记录数。");
        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries.Select(entry => entry.Id), Is.Unique);
        var retainedIds = new HashSet<string>(entries.Select(entry => entry.Id));
        Assert.That(retainedIds.SetEquals(appendedIds.TakeLast(8)), "保留的是最新八条。");

        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200,
                                                                          SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(tail.Items.Select(item => item.Text),
                    Is.EqualTo(Enumerable.Range(32, 8).Select(index => $"note {index}")));
        Assert.That(tail.HasEarlier, Is.False, "被丢弃的更早记录不在目录中，不再报告为可加载。");
        var page = await catalog.ReadPageAsync(200, null, token);
        Assert.That(page.Items, Has.Count.EqualTo(8));
        Assert.That(page.NextCursor, Is.Null);

        for (var index = 40; index < 44; index++)
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"note {index}")]);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(8), "追加合并后上限仍然成立。");
        Assert.That(catalog.TruncationNotice, Is.Not.Null.And.Contain($"{44 - catalog.EntryCount}"),
                    "说明累计重建与合并丢弃的记录数。");
        var merged = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200,
                                                                            SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(merged.Items.Select(item => item.Text),
                    Is.EqualTo(Enumerable.Range(44 - catalog.EntryCount, catalog.EntryCount).Select(index => $"note {index}")),
                    "合并后仍保留最新记录。");
    }

    /// <summary>
    ///     <para>
    ///         真实合成 JSONL 50,001 条：目录驻留仍受 50,000 上限约束（37,501），逻辑总计数为 50,001；
    ///         通过可重定位分段读取从尾部反遍历到第 1 条再正遍历回第 50,001 条，跨 12,500／12,501 边界无遗漏、无重复、严格有序。
    ///     </para>
    ///     <para>
    ///         On a real synthetic 50,001-entry JSONL log, residency stays capped below 50,000 (37,501) while total
    ///         logical count is 50,001; relocatable segmented reads traverse tail-to-head and back head-to-tail across
    ///         the 12,500/12,501 seam with zero gaps, duplicates, or reordering.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_Segmented50001_ReachesEarliestMiddleAndTailForwardAndReverse()
    {
        const int totalEntries = 50_001;
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       expectedIds = new List<string>(totalEntries);
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            const int batchSize = 500;
            for (var start = 1; start <= totalEntries; start += batchSize)
            {
                var count = Math.Min(batchSize, totalEntries - start + 1);
                var items = new SessionHistoryItem[count];
                for (var i = 0; i < count; i++)
                    items[i] = HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"seg-{start + i}");
                var records = items.Select(item => new SessionLogRecord(
                    string.Empty, "history",
                    JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem))).ToArray();
                var appended = await writer.AppendRecordsAsync(records, TestContext.CurrentContext.CancellationToken);
                foreach (var rec in appended) expectedIds.Add(rec.Id);
            }
        }

        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.EntryCount, Is.EqualTo(37_501), "驻留条目数保持 <= 50,000 上限。");
        Assert.That(catalog.TotalLogicalEntryCount, Is.EqualTo(totalEntries), "逻辑总计数必须为 50,001。");
        Assert.That(catalog.HasRelocatableEarlier, Is.True);
        Assert.That(catalog.RelocatableSegmentCount, Is.EqualTo(1));

        // 反向遍历（尾部 -> 12,501/12,500 分段缝 -> 第 1 条）。
        var reverseSeen = new HashSet<string>(StringComparer.Ordinal);
        var window = await catalog.ReadSegmentedWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(window.HasLater, Is.False);
        Assert.That(window.HasEarlier, Is.True);
        Assert.That(window.Items[^1].Id, Is.EqualTo(expectedIds[^1]));
        foreach (var item in window.Items) Assert.That(reverseSeen.Add(item.Id), Is.True);

        var prevFirst = window.DisplayPositions[0];
        var steps = 0;
        while (window.HasEarlier && steps++ < 400)
        {
            window = await catalog.ReadSegmentedWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, prevFirst, 200, SessionHistoryPagingLimits.MaxPageBytes),
                token);
            Assert.That(window.Items, Is.Not.Empty);
            for (var i = 1; i < window.DisplayPositions.Count; i++)
                Assert.That(ComparePos(window.DisplayPositions[i - 1], window.DisplayPositions[i]), Is.LessThan(0));
            Assert.That(ComparePos(window.DisplayPositions[^1], prevFirst), Is.LessThan(0));
            foreach (var item in window.Items) Assert.That(reverseSeen.Add(item.Id), Is.True);
            prevFirst = window.DisplayPositions[0];
        }

        Assert.That(window.HasEarlier, Is.False);
        Assert.That(window.HasLater, Is.True);
        Assert.That(window.Items[0].Id, Is.EqualTo(expectedIds[0]), "反向遍历必须抵达第 1 条。");
        Assert.That(reverseSeen.Count, Is.EqualTo(totalEntries), "反向遍历必须覆盖全部 50,001 条。");
        Assert.That(reverseSeen.Contains(expectedIds[12_499]), Is.True, "分段缝前第 12,500 条可达。");
        Assert.That(reverseSeen.Contains(expectedIds[12_500]), Is.True, "分段缝后第 12,501 条可达。");
        Assert.That(catalog.EntryCount, Is.EqualTo(37_501), "分段读取不得突破驻留上限。");

        // 正向遍历（从第 1 条 -> 12,500/12,501 分段缝 -> 第 50,001 条）。
        var forwardSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in window.Items) Assert.That(forwardSeen.Add(item.Id), Is.True);
        var prevLast = window.DisplayPositions[^1];
        steps = 0;
        while (window.HasLater && steps++ < 400)
        {
            window = await catalog.ReadSegmentedWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Later, prevLast, 200, SessionHistoryPagingLimits.MaxPageBytes),
                token);
            Assert.That(window.Items, Is.Not.Empty);
            for (var i = 1; i < window.DisplayPositions.Count; i++)
                Assert.That(ComparePos(window.DisplayPositions[i - 1], window.DisplayPositions[i]), Is.LessThan(0));
            Assert.That(ComparePos(prevLast, window.DisplayPositions[0]), Is.LessThan(0));
            foreach (var item in window.Items) Assert.That(forwardSeen.Add(item.Id), Is.True);
            prevLast = window.DisplayPositions[^1];
        }

        Assert.That(window.HasLater, Is.False);
        Assert.That(window.HasEarlier, Is.True);
        Assert.That(window.Items[^1].Id, Is.EqualTo(expectedIds[^1]), "正向遍历必须回到第 50,001 条。");
        Assert.That(forwardSeen.Count, Is.EqualTo(totalEntries), "正向遍历必须覆盖全部 50,001 条。");
        Assert.That(catalog.EntryCount, Is.EqualTo(37_501), "正向分段读取不得突破驻留上限。");

        // 核对单 Run 跨 12,500/12,501 分段的组内接口：计数、DescribeRange、FindRunEntryPositionAsync、ReadRunWindowAroundAsync、ReadRunWindowAsync。
        var runSummary = await catalog.DescribeRunRangeAsync("r-1", null, null, token);
        Assert.That(runSummary.LogicalCount, Is.EqualTo(totalEntries), "单 Run 跨段逻辑计数必须为 50,001。");
        Assert.That(catalog.DescribeRange(runSummary.First!.Value.Sequence, runSummary.First.Value.RecordIndex,
                                          runSummary.Last!.Value.Sequence, runSummary.Last.Value.RecordIndex),
                    Is.EqualTo((false, false)), "完整逻辑起止应精确报出无更早、无更晚。");

        var earliestPos = await catalog.FindRunEntryPositionAsync("r-1", expectedIds[0], token);
        Assert.That(earliestPos, Is.Not.Null, "必须能跨分段异步定位第 1 条。");
        Assert.That(catalog.DescribeRange(earliestPos!.Value.Sequence, earliestPos.Value.RecordIndex,
                                          earliestPos.Value.Sequence, earliestPos.Value.RecordIndex),
                    Is.EqualTo((false, true)), "第 1 条位置不得误报仍有更早记录。");

        var aroundEarliest = await catalog.ReadRunWindowAroundAsync("r-1", expectedIds[0], 10,
                                                                    SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(aroundEarliest, Is.Not.Null);
        Assert.That(aroundEarliest!.Items.Any(i => i.Id == expectedIds[0]), Is.True);
        Assert.That(aroundEarliest.HasEarlier, Is.False);
        Assert.That(aroundEarliest.HasLater, Is.True);

        var aroundSeam = await catalog.ReadRunWindowAroundAsync("r-1", expectedIds[12_499], 10,
                                                                SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(aroundSeam, Is.Not.Null);
        Assert.That(aroundSeam!.Items.Any(i => i.Id == expectedIds[12_499]), Is.True);
        Assert.That(aroundSeam.Items.Any(i => i.Id == expectedIds[12_500]), Is.True, "跨分段缝按键定位应同时包含 12,500 与 12,501。");
        Assert.That(aroundSeam.HasEarlier, Is.True);
        Assert.That(aroundSeam.HasLater, Is.True);

        var runTail = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200, SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(runTail.Items[^1].Id, Is.EqualTo(expectedIds[^1]));
        Assert.That(runTail.HasLater, Is.False);
        Assert.That(runTail.HasEarlier, Is.True);
        var runEarlier = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Earlier, earliestPos, 10, SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(runEarlier.Items, Is.Empty, "最早行之前不应再读出更早记录。");
        Assert.That(runEarlier.HasEarlier, Is.False);

        static int ComparePos((long Sequence, int RecordIndex) left, (long Sequence, int RecordIndex) right)
        {
            var seq = left.Sequence.CompareTo(right.Sequence);
            return seq != 0 ? seq : left.RecordIndex.CompareTo(right.RecordIndex);
        }
    }

    /// <summary>
    ///     <para>
    ///         缩小目录驻留上限使分段数超过 64 并触发最老段合并后，物化缓存仍严格不超过单块上限，
    ///         且单 Run 的计数、定位、环绕读取与正反遍历保持完整可达并精确识别首尾边界。
    ///     </para>
    ///     <para>
    ///         Under a shrunk catalog cap that forces more than 64 segments to merge into the oldest slot, segment
    ///         materialization stays strictly bounded to the cap while single-run counts, lookup, around-key reads, and
    ///         bidirectional traversal remain complete and exact at both ends.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ShrunkCap_MergedSegmentsStayBounded_AndSingleRunStaysExact()
    {
        const int cap = 40;
        const int totalEntries = 900;
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var expectedIds = new List<string>(totalEntries);
        var expectedLogicalKeys = new HashSet<string>(StringComparer.Ordinal);
        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            var session = new ChatSession(sessionId, dir.Root,
                                          new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                                   ChatApiKind.ChatCompletions));
            var turn = new SessionTurn("t-1", "Shrunk cap run", DateTimeOffset.UtcNow);
            var run  = new SessionRun("r-1", sessionId, turn.Id, DateTimeOffset.UtcNow);
            session.AddTurn(turn);
            turn.AddRun(run);
            var intentRecords = new List<ToolCallRecord>();
            for (var toolNum = 1; toolNum <= totalEntries / 20; toolNum++)
            {
                intentRecords.Add(new ToolCallRecord
                {
                    CallId       = $"call-{toolNum}",
                    InvocationId = $"inv-{toolNum}",
                    ToolName     = "read_file",
                    Capability   = "fs.read",
                    SideEffects  = true,
                    Summary      = $"tool {toolNum}",
                    State        = ToolCallExecutionState.UnknownResult
                });
            }
            run.RecordExecutionIntent(intentRecords.ToArray());
            await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);

            // 每批 10 条（小于 cap/4=10 附近的合并粒度）以产生远超 64 次的淘汰与合并。
            for (var start = 1; start <= totalEntries; start += 10)
            {
                var records = new SessionLogRecord[10];
                for (var i = 0; i < 10; i++)
                {
                    var idx = start + i;
                    SessionHistoryItem item;
                    if (idx % 20 == 0)
                    {
                        var toolNum = idx / 20;
                        var callId  = $"call-{toolNum}";
                        var invId   = $"inv-{toolNum}";
                        item = new SessionHistoryItem
                        {
                            Id = string.Empty, SessionId = sessionId, TurnId = "t-1", RunId = "r-1",
                            Kind = SessionHistoryKind.Tool, CallId = callId, InvocationId = invId,
                            ToolName = "read_file", Capability = "fs.read", Summary = $"tool {toolNum}",
                            State = "ConfirmedResult", Succeeded = true
                        };
                        expectedLogicalKeys.Add($"r-1:{invId}");
                    }
                    else
                    {
                        item = HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"proc-{idx}");
                    }

                    records[i] = new SessionLogRecord(
                        string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
                }

                var appended = await writer.AppendRecordsAsync(records, TestContext.CurrentContext.CancellationToken);
                for (var i = 0; i < appended.Count; i++)
                {
                    expectedIds.Add(appended[i].Id);
                    var idx = start + i;
                    if (idx % 20 != 0) expectedLogicalKeys.Add(appended[i].Id);
                }
            }
        }

        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        await catalog!.TestRebuildWithEntryCapAsync(cap, token);

        Assert.That(catalog.EntryCount, Is.LessThanOrEqualTo(cap));
        Assert.That(catalog.RelocatableSegmentCount, Is.LessThanOrEqualTo(64));
        Assert.That(catalog.TotalLogicalEntryCount, Is.EqualTo(totalEntries));

        var summary = await catalog.DescribeRunRangeAsync("r-1", null, null, token);
        Assert.That(summary.LogicalCount, Is.EqualTo(expectedLogicalKeys.Count), "跨合并段工具去重后的逻辑计数必须精确。");
        Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(cap), "合并最老段后物化缓存不得突破 cap。");

        // 从尾部反遍历到最早，再正遍历回尾部。
        var reverseIds = new HashSet<string>(StringComparer.Ordinal);
        var window = await catalog.ReadRunWindowAsync(
            "r-1", new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 25, SessionHistoryPagingLimits.MaxPageBytes), token);
        Assert.That(window.HasLater, Is.False);
        foreach (var item in window.Items) reverseIds.Add(item.Id);
        Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(cap));

        var steps = 0;
        while (window.HasEarlier && steps++ < 100)
        {
            window = await catalog.ReadRunWindowAsync(
                "r-1",
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, window.DisplayPositions[0], 25,
                                         SessionHistoryPagingLimits.MaxPageBytes),
                token);
            Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(cap), "反向穿过合并段时单块缓存不得突破 cap。");
            foreach (var item in window.Items) Assert.That(reverseIds.Add(item.Id), Is.True);
        }

        Assert.That(window.HasEarlier, Is.False, "抵达第 1 条后必须精确停止。");
        Assert.That(window.HasLater, Is.True);
        Assert.That(window.Items[0].Id, Is.EqualTo(expectedIds[0]));
        Assert.That(reverseIds.Count, Is.EqualTo(totalEntries));

        var forwardIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in window.Items) forwardIds.Add(item.Id);
        steps = 0;
        while (window.HasLater && steps++ < 100)
        {
            window = await catalog.ReadRunWindowAsync(
                "r-1",
                new HistoryWindowRequest(HistoryWindowDirection.Later, window.DisplayPositions[^1], 25,
                                         SessionHistoryPagingLimits.MaxPageBytes),
                token);
            Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(cap), "正向穿过合并段时单块缓存不得突破 cap。");
            foreach (var item in window.Items) Assert.That(forwardIds.Add(item.Id), Is.True);
        }

        Assert.That(window.HasLater, Is.False);
        Assert.That(window.HasEarlier, Is.True);
        Assert.That(window.Items[^1].Id, Is.EqualTo(expectedIds[^1]));
        Assert.That(forwardIds.Count, Is.EqualTo(totalEntries));

        // 验证合并最老段内最早条目与跨段工具键可精确重定位。
        var earliestTool = await catalog.ReadRunWindowAroundAsync("r-1", "r-1:inv-1", 10,
                                                                  SessionHistoryPagingLimits.MaxPageBytes, token);
        Assert.That(earliestTool, Is.Not.Null);
        Assert.That(earliestTool!.Items.Any(i => i.InvocationId == "inv-1"), Is.True);
        Assert.That(catalog.CachedSegmentEntryCount, Is.LessThanOrEqualTo(cap));
        Assert.That(await catalog.FindRunEntryPositionAsync("r-1", expectedIds[0], token), Is.Not.Null);
    }

    /// <summary>
    ///     <para>
    ///         混合多段且单页包含超过 64 个 Run 时，批量摘要接口单次遍历所有相关分段即可完成全部 Run 计算，
    ///         不按 Run 数放大读盘，且本批全部 70 个 Run 均保留于不可变快照中不退化。
    ///     </para>
    ///     <para>
    ///         With multiple mixed segments and more than 64 distinct runs on one page, batch summary loading scans
    ///         each relevant segment in a single pass without per-run amplification and retains all 70 runs in the
    ///         immutable snapshot without eviction degradation.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_BatchRunSummaries_SinglePassAcrossMixedSegments_AndRetainsAllAbove64Runs()
    {
        const int cap = 40;
        const int runCount = 70;
        const int itemsPerRun = 4; // 70 * 4 = 280 条，缩 cap=40 后产生多个混合段。
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        var allRunIds = Enumerable.Range(1, runCount).Select(i => $"run-{i:D2}").ToArray();
        using (var writer = new LegacyJsonlFixture(dir.Root, sessionId))
        {
            var session = new ChatSession(sessionId, dir.Root,
                                          new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                                   ChatApiKind.ChatCompletions));
            for (var r = 1; r <= runCount; r++)
            {
                var turn = new SessionTurn($"turn-{r:D2}", $"Turn {r}", DateTimeOffset.UtcNow);
                var run  = new SessionRun($"run-{r:D2}", sessionId, turn.Id, DateTimeOffset.UtcNow);
                session.AddTurn(turn);
                turn.AddRun(run);
            }
            await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);

            // 交错写入，确保每个分段都是混合多个 Run 的分段。
            for (var round = 1; round <= itemsPerRun; round++)
            {
                var records = new SessionLogRecord[runCount];
                for (var r = 1; r <= runCount; r++)
                {
                    var item = HistoryItem(sessionId, $"turn-{r:D2}", $"run-{r:D2}",
                                           SessionHistoryKind.Process, $"r{r:D2}-step{round}");
                    records[r - 1] = new SessionLogRecord(
                        string.Empty, "history",
                        JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));
                }

                await writer.AppendRecordsAsync(records, TestContext.CurrentContext.CancellationToken);
            }
        }

        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        await catalog!.TestRebuildWithEntryCapAsync(cap, token);
        Assert.That(catalog.RelocatableSegmentCount, Is.GreaterThanOrEqualTo(2), "必须产生至少两个混合分段。");

        var expectedLoads = catalog.RelocatableSegmentCount;
        var beforeLoads   = catalog.SegmentChunkLoadCount;
        await catalog.EnsureRunRangeSummariesAsync(allRunIds, token);
        var loadsAfterFirst = catalog.SegmentChunkLoadCount - beforeLoads;
        Assert.That(loadsAfterFirst, Is.LessThanOrEqualTo(expectedLoads * 2),
                    "批量摘要必须单次遍历混合分段，不得按 70 个 Run 重复读盘放大。");

        // 再次请求全部 70 个 Run：本批 70 个均已保留于不可变快照，不得发生淘汰退化或再次读盘。
        var beforeSecond = catalog.SegmentChunkLoadCount;
        await catalog.EnsureRunRangeSummariesAsync(allRunIds, token);
        Assert.That(catalog.SegmentChunkLoadCount - beforeSecond, Is.EqualTo(0),
                    "全部 70 个 Run 摘要必须留在不可变快照中，二次请求不得再次读盘。");

        foreach (var runId in allRunIds)
        {
            var range = catalog.DescribeRunRange(runId, null, null);
            Assert.That(range.LogicalCount, Is.EqualTo(itemsPerRun), $"Run {runId} 的跨段逻辑计数必须精确为 {itemsPerRun}。");
        }
    }

    private static async Task<LegacyJsonlFixture> CreateWriterAsync(string directory, string sessionId)
    {
        var session = new ChatSession(sessionId, directory,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var writer = new LegacyJsonlFixture(directory, sessionId);
        await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
        return writer;
    }

    /// <summary>
    ///     <para>构造一条已绑定会话身份的历史条目。</para>
    ///     <para>Builds one history item bound to the session identity.</para>
    /// </summary>
    private static SessionHistoryItem HistoryItem(
        string sessionId, string turnId, string runId, string kind, string text) => new()
    {
        Id = string.Empty, SessionId = sessionId, TurnId = turnId, RunId = runId, Kind = kind, Text = text
    };

    /// <summary>
    ///     <para>通过测试造数夹具追加指定历史条目。</para>
    ///     <para>Appends the supplied history items through the test fixture.</para>
    /// </summary>
    private static async Task<IReadOnlyList<SessionLogRecord>> AppendHistoryAsync(
        LegacyJsonlFixture writer, string sessionId, IReadOnlyList<SessionHistoryItem> items)
    {
        var records = items.Select(HistoryRecord).ToArray();
        return await writer.AppendRecordsAsync(records, CancellationToken.None);
    }

    private static SessionLogRecord HistoryRecord(SessionHistoryItem item) =>
        new(string.Empty, "history",
            JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));

    private static string Serialize(IReadOnlyList<SessionHistoryItem> items) => string.Join('\n', items.Select(item =>
        Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(item,
                                                                 SessionHistoryJsonContext.Default
                                                                    .SessionHistoryItem))));
}
