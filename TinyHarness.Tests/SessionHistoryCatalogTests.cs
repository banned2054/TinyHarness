using System.Text;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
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
    ///     <para>纯文本日志：目录页与旧 <see cref="SessionHistoryReader" /> 逐字段一致，元数据与严格恢复一致。</para>
    ///     <para>
    ///         A text-only log: catalog pages match the legacy <see cref="SessionHistoryReader" /> field for field,
    ///         and metadata matches the strict recovery.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_TextOnlyPageAndMetadataMatchLegacyReadsFieldForField()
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
        var catalogPage = await catalog!.ReadPageAsync(SessionHistoryReader.MaxPageItems, null, token);
        var legacyPage  = await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId,
            SessionHistoryReader.MaxPageItems, null, token);

        Assert.That(Serialize(catalogPage.Items), Is.EqualTo(Serialize(legacyPage.Items)));
        Assert.That(catalogPage.UpperSequence, Is.EqualTo(legacyPage.UpperSequence));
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
    ///     <para>纯文本日志一次扫描建立目录；滚动、按需读取与追加核对不触发新的完整扫描。</para>
    ///     <para>
    ///         A text-only log builds the catalog with one scan; scrolling, on-demand reads, and append
    ///         reconciliation never trigger another full scan.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_TextOnlyScansOnce_AndOnDemandReadsAndAppendsNeverRescan()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.User, "question")]);
        var token = TestContext.CurrentContext.CancellationToken;

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(1), "纯文本日志必须一次扫描建立目录。");

        await catalog.ReadPageAsync(10, null, token);
        var entries = catalog.SnapshotEntries().Entries;
        foreach (var entry in entries) await catalog.ReadEntryItemAsync(entry, catalog.CatalogVersion, token);
        await catalog.ReadPageAsync(10, null, token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(1), "多次滚动与按需读取不得增加完整扫描次数。");

        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")]);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(1), "正常追加只扫描后缀，不得全前缀重扫。");
        var page = await catalog.ReadPageAsync(10, null, token);
        Assert.That(page.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "answer" }));
    }

    /// <summary>
    ///     <para>图片会话恢复逐字段对照旧读取，全前缀扫描不超过三次，且重复按需读取不再增加扫描。</para>
    ///     <para>
    ///         Image-session recovery matches the legacy read field for field within at most three full-prefix
    ///         scans, and repeated on-demand reads never add scans.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ImageRecoveryMatchesLegacyRead_WithinThreeScans()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turnId    = Guid.NewGuid().ToString("N");
        var       runId     = Guid.NewGuid().ToString("N");
        var       prepared  = MultimodalWireTests.SingleImageInput();
        var image = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, prepared.Input);
        var imageText = image.ValidateAndGetText();
        var session   = new ChatSession(sessionId, dir.Root,
                                        new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                                 ChatApiKind.ChatCompletions));
        var turn = new SessionTurn(turnId, imageText) { ImageInput = image };
        turn.AddRun(new SessionRun(runId, sessionId, turnId));
        session.AddTurn(turn);
        var context = new ConversationContext();
        var token   = TestContext.CurrentContext.CancellationToken;
        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await writer.SaveImagesAsync(prepared, token);
            await writer.CommitAsync(session, context, token);
        }

        using (var writer = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, token))
        {
            await writer.AppendRecordsAsync(
                [HistoryRecord(HistoryItem(sessionId, turnId, runId, SessionHistoryKind.Process, "picture noted"))],
                token);
        }

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.GreaterThanOrEqualTo(2).And.LessThanOrEqualTo(3),
                    "图片对账与兼容恢复在同一前缀内至多追加两次扫描。");

        var catalogPage = await catalog.ReadPageAsync(SessionHistoryReader.MaxPageItems, null, token);
        var legacyPage  = await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId,
            SessionHistoryReader.MaxPageItems, null, token);
        Assert.That(Serialize(catalogPage.Items), Is.EqualTo(Serialize(legacyPage.Items)));
        Assert.That(catalogPage.Items.Select(item => item.ImageInput?.Id),
                    Is.EqualTo(legacyPage.Items.Select(item => item.ImageInput?.Id)));

        var withImage = catalogPage.Items.Single(item => item.ImageInput is not null);
        var entry = catalog.SnapshotEntries().Entries
                           .Single(item => item.IsProjectedInput);
        var before = catalog.FullScanCount;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var reread = await catalog.ReadEntryItemAsync(entry, catalog.CatalogVersion, token);
            TestAssert.NotNull(reread);
            Assert.That(reread!.ImageInput?.Id, Is.EqualTo(withImage.ImageInput?.Id),
                        "延迟挂载的消息按需读取仍须恢复图片提示。");
        }

        Assert.That(catalog.FullScanCount, Is.EqualTo(before), "重复按需读取不得增加完整扫描次数。");
    }

    /// <summary>
    ///     <para>同长度替换触发摘要失配：按需读取明确报错并重建，页面读取反映替换后的内容。</para>
    ///     <para>
    ///         A same-length replacement breaks digests: on-demand reads fail explicitly and rebuild, and the page
    ///         read reflects the replaced content.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_SameLengthReplacement_RebuildsAndSurfacesNewContent()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        string    path;
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "before")]);
            path = writer.SnapshotPath;
        }

        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scansAfterLoad = catalog!.FullScanCount;

        var bytes = await File.ReadAllBytesAsync(path, token);
        var marker = Encoding.UTF8.GetBytes("\"before\"");
        var index  = bytes.AsSpan().IndexOf(marker);
        Assert.That(index, Is.GreaterThanOrEqualTo(0), "前置：可定位到被替换的正文。");
        bytes[index + 1] = (byte)'a'; // 同长度替换正文首字符，不改变文件长度。
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(1));
        await File.WriteAllBytesAsync(path, bytes, token);

        var replaced = await catalog.ReadPageAsync(10, null, token);
        Assert.That(replaced.Items.Single().Text, Is.EqualTo("aefore"), "替换后重建必须呈现新内容。");
        Assert.That(catalog.FullScanCount, Is.GreaterThan(scansAfterLoad), "同长度替换必须废弃目录并重建。");

        using (var writer = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, token))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")]);
        }

        await catalog.EnsureFreshAsync(token);
        var page = await catalog.ReadPageAsync(10, null, token);
        Assert.That(page.Items.Select(item => item.Text), Is.EqualTo(new[] { "aefore", "answer" }));
    }

    /// <summary>
    ///     <para>截断日志在追加核对时整体废弃重建，可靠前缀以半行警告收尾且不截断文件。</para>
    ///     <para>
    ///         A truncated log discards and rebuilds during append reconciliation; the reliable prefix ends with a
    ///         partial-line warning and the file stays untouched.
    /// </para>
    /// </summary>
    [Test]
    public async Task Catalog_TruncatedTail_RebuildsWithWarningAndKeepsFile()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        string    path;
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.User, "question"),
                                      HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "note")]);
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")]);
            path = writer.SnapshotPath;
        }

        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scansAfterLoad = catalog!.FullScanCount;

        var original = await File.ReadAllBytesAsync(path, token);
        await File.WriteAllBytesAsync(path, original[..^1], token);

        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.Warning, Is.Not.Null.And.Contains("incomplete line"));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scansAfterLoad + 1), "截断必须整体废弃重建一次。");
        var page = await catalog.ReadPageAsync(10, null, token);
        Assert.That(page.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "note" }),
                    "可靠前缀内的完整批次必须保留。");
        Assert.That(page.Warning, Is.EqualTo(catalog.Warning));
        Assert.That(new FileInfo(path).Length, Is.EqualTo(original.Length - 1));
    }

    /// <summary>
    ///     <para>损坏尾行追加只登记警告并保留旧上界；后续完整批次在修复后合并。</para>
    ///     <para>
    ///         A damaged partial tail only registers a warning and keeps the old bound; later complete batches merge
    ///         after the file is repaired.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_DamagedTailAppend_KeepsBoundThenMergesAfterRepair()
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

        // 追加写入完整批次再加半行，模拟崩溃中的尾部。
        using (var writer = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, token))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "answer")]);
        }

        await File.AppendAllTextAsync(path, "{\"format\":\"tinyharness.session-log/1\"}", token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.Warning, Is.Not.Null.And.Contains("incomplete line"),
                    $"suffix state: reliable={catalog.ReliableUpperSequence} scans={catalog.FullScanCount} version={catalog.CatalogVersion}");
        var damagedPage = await catalog.ReadPageAsync(10, null, token);
        Assert.That(damagedPage.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "answer" }),
                    "半行之前的完整批次必须并入目录。");

        // 修复：去掉半行后追加核对成功收敛，警告消失且不再重扫。
        var bytes = await File.ReadAllBytesAsync(path, token);
        var tail  = Encoding.UTF8.GetBytes("{\"format\":\"tinyharness.session-log/1\"}");
        await File.WriteAllBytesAsync(path, bytes[..^tail.Length], token);
        using (var writer = await SessionStoreWriter.OpenExistingAsync(dir.Root, sessionId, null, token))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-2", "r-2", SessionHistoryKind.User, "next")]);
        }
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.Warning, Is.Null, "修复后的日志不应继续报告半行警告。");
        var repairedPage = await catalog.ReadPageAsync(10, null, token);
        Assert.That(repairedPage.Items.Select(item => item.Text), Is.EqualTo(new[] { "question", "answer", "next" }));
    }

    /// <summary>
    ///     <para>错误偏移与身份不匹配使按需读取明确报错并废弃重建，不返回不可信内容。</para>
    ///     <para>
    ///         Wrong offsets and identity mismatches fail on-demand reads explicitly and force a discard-rebuild
    ///         instead of returning untrusted content.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_WrongOffsetOrIdentity_FailsReadAndRebuilds()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "one"),
                                  HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Final, "two")]);
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var (version, entries) = catalog!.SnapshotEntries();
        var target = entries.Last();
        var scans  = catalog.FullScanCount;

        // 负偏移：明确的偏移校验错误。
        catalog.TestOverrideBatchSpan(target.Sequence, -1, target.Sequence.ToString().Length + 8);
        Assert.That(async () => await catalog.ReadEntryItemAsync(entries[0], version, token),
                    Throws.TypeOf<SessionStoreException>(), "负偏移必须明确报错。");
        Assert.That(catalog.FullScanCount, Is.GreaterThan(scans), "错误偏移必须废弃目录并重建。");

        // 越界偏移：指向超出可靠范围的长度。
        (version, entries) = catalog.SnapshotEntries();
        scans = catalog.FullScanCount;
        catalog.TestOverrideBatchSpan(entries[0].Sequence, long.MaxValue / 2, 16);
        Assert.That(async () => await catalog.ReadEntryItemAsync(entries[0], version, token),
                    Throws.TypeOf<SessionStoreException>(), "越界偏移必须明确报错。");
        Assert.That(catalog.FullScanCount, Is.GreaterThan(scans));

        // 重建后目录恢复可用，页面读取与旧读取一致。
        var catalogPage = await catalog.ReadPageAsync(10, null, token);
        var legacyPage  = await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId, 10, null, token);
        Assert.That(Serialize(catalogPage.Items), Is.EqualTo(Serialize(legacyPage.Items)));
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
        File.Move(path, Path.Combine(pending, sessionId + SessionStoreWriter.LogFileSuffix));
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
    ///     <para>页条数与 UTF-8 预算临界维持既有语义：封页返回游标并给出预算警告，后续页不越过未返回的大条目。</para>
    ///     <para>
    ///         Page count and UTF-8 budget edges keep the established semantics: sealed pages return cursors with a
    ///         budget warning, and later pages never skip an unreturned large item.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_BudgetEdges_SealPagesAndRejectOversizedItems()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        // 30 条约 300 KB 的条目合计约 9 MiB（分 6 个批次追加）：200 项上限内先触达 8 MiB 投影预算并封页。
        // Thirty ~300 KB items across 6 batches total ~9 MiB: the 8 MiB budget seals before the 200-item cap.
        for (var batch = 0; batch < 6; batch++)
            await AppendHistoryAsync(writer, sessionId,
                                     Enumerable.Range(batch * 5, 5)
                                               .Select(index => HistoryItem(sessionId, $"t-{index}", "r-1",
                                                                            SessionHistoryKind.Process,
                                                                            new string((char)('a' + index % 26),
                                                                                       300_000)))
                                               .ToArray());
        var large   = new string('z', 5 * 1024 * 1024);
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);

        SessionHistoryCursor? cursor = null;
        var texts   = new List<string>();
        var budgetWarnings = 0;
        var guard   = 0;
        while (guard++ < 10)
        {
            var page = await catalog!.ReadPageAsync(SessionHistoryReader.MaxPageItems, cursor, token);
            texts.AddRange(page.Items.Select(item => item.Text!));
            if (page.Warning is not null && page.Warning.Contains("budget", StringComparison.Ordinal))
                budgetWarnings++;
            cursor = page.NextCursor;
            if (cursor is null) break;
            Assert.That(guard, Is.LessThan(10), "分页必须在有限页内收敛。");
        }

        Assert.That(budgetWarnings, Is.EqualTo(1), "预算封页必须恰好出现一次警告与游标。");
        Assert.That(texts.Count, Is.EqualTo(30), "预算封页不得丢弃或重复条目。");
        Assert.That(texts.Select(text => text.Length), Is.EqualTo(Enumerable.Repeat(300_000, 30)));

        // 追加一条 5 MiB 大项：位于预算尾部时仍按原规则计量并返回，不静默跳过。
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t-large", "r-2", SessionHistoryKind.Final, large)]);
        await catalog!.EnsureFreshAsync(token);
        cursor = null;
        var sawLarge = false;
        guard = 0;
        while (guard++ < 10)
        {
            var page = await catalog.ReadPageAsync(SessionHistoryReader.MaxPageItems, cursor, token);
            if (page.Items.Any(item => item.Text == large)) sawLarge = true;
            cursor = page.NextCursor;
            if (cursor is null) break;
        }

        Assert.That(sawLarge, Is.True, "追加的大条目必须在预算内返回，不得静默跳过。");
    }

    /// <summary>
    ///     <para>单项超出页面预算和无效游标不会触发目录重建。</para>
    ///     <para>Oversized items and invalid cursors do not rebuild the catalog.</para>
    /// </summary>
    [Test]
    public async Task Catalog_DeterministicPageErrorsDoNotRescan()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, new string('x', 5000))]);
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scans = catalog!.FullScanCount;
        catalog.TestPageByteLimit = 1024;
        Assert.That(async () => await catalog.ReadPageAsync(10, null, token),
                    Throws.TypeOf<SessionStoreException>().With.Message.Contains("single history item exceeds"));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans));

        catalog.TestPageByteLimit = null;
        var invalidCursor = new SessionHistoryCursor(sessionId, catalog.ReliableUpperSequence + 1, 1, 0, null);
        Assert.That(async () => await catalog.ReadPageAsync(10, invalidCursor, token),
                    Throws.TypeOf<SessionStoreException>().With.Message.Contains("exceeds the reliable log prefix"));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans));

        var missingPosition = new SessionHistoryCursor(sessionId, catalog.ReliableUpperSequence,
                                                       catalog.ReliableUpperSequence, int.MaxValue, null);
        Assert.That(async () => await catalog.ReadPageAsync(10, missingPosition, token),
                    Throws.TypeOf<SessionStoreException>().With.Message.Contains("cursor position"));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans));
    }

    /// <summary>
    ///     <para>目录批次失效时，分页重建一次并从新目录重新读取。</para>
    ///     <para>An invalid catalog batch causes one rebuild and a fresh page read.</para>
    /// </summary>
    [Test]
    public async Task Catalog_InvalidPageBatchRebuildsOnce()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, "one")]);
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scans = catalog!.FullScanCount;
        catalog.TestOverrideBatchSpan(catalog.SnapshotEntries().Entries.Single().SourceSequence, -1, 10);
        var page = await catalog.ReadPageAsync(10, null, token);
        Assert.That(page.Items.Select(item => item.Text), Is.EqualTo(new[] { "one" }));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans + 1));
    }

    /// <summary>
    ///     <para>创建仅用于确定性日志测试的真实追加 writer 并提交身份批次。</para>
    ///     <para>Creates a real append writer for deterministic log tests and commits its identity batch.</para>
    /// </summary>
    /// <summary>
    ///     <para>追加后旧游标保持原上界，新分页可以读取追加内容。</para>
    ///     <para>After an append, old cursors retain their bound and new pages see appended content.</para>
    /// </summary>
    [Test]
    public async Task Catalog_AppendPreservesCursorBoundAndNewPagesSeeAppend()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, "one"),
                                  HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, "two")]);
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var first = await catalog!.ReadPageAsync(1, null, token);
        TestAssert.NotNull(first.NextCursor);
        await AppendHistoryAsync(writer, sessionId,
                                 [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Final, "three")]);
        await catalog.EnsureFreshAsync(token);

        var second = await catalog.ReadPageAsync(1, first.NextCursor, token);
        Assert.That(second.Items.Select(item => item.Text), Is.EqualTo(new[] { "two" }));
        var end = await catalog.ReadPageAsync(1, second.NextCursor, token);
        Assert.That(end.Items, Is.Empty);
        Assert.That(end.NextCursor, Is.Null);
        var fresh = await catalog.ReadPageAsync(10, null, token);
        Assert.That(fresh.Items.Select(item => item.Text), Is.EqualTo(new[] { "one", "two", "three" }));
    }

    /// <summary>
    ///     <para>同页同批的多条历史只读取解析一次批次。</para>
    ///     <para>Multiple entries from one batch are read and parsed once per page.</para>
    /// </summary>
    [Test]
    public async Task Catalog_PageReadsEachBatchOnce()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        using var writer = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId,
                                 Enumerable.Range(0, 20).Select(i =>
                                     HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, i.ToString())).ToArray());
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var before = catalog!.BatchReadCount;
        var page = await catalog.ReadPageAsync(100, null, token);
        Assert.That(page.Items, Has.Count.EqualTo(20));
        Assert.That(catalog.BatchReadCount - before, Is.EqualTo(1));
        Assert.That(page.BytesRead, Is.GreaterThan(0));
    }

    /// <summary>
    ///     <para>页读取中途替换日志时重建并重试，不能混合新旧批次。</para>
    ///     <para>Replacing the log during a page read rebuilds and retries without mixing batches.</para>
    /// </summary>
    [Test]
    public async Task Catalog_PageReplacementRestartsWholePage()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        string path;
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, "old-one")]);
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Final, "old-two")]);
            path = writer.SnapshotPath;
        }
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var scans = catalog!.FullScanCount;
        catalog.TestAfterPageItem = async cancellationToken =>
        {
            catalog.TestAfterPageItem = null;
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            text = text.Replace("old-one", "new-one", StringComparison.Ordinal)
                       .Replace("old-two", "new-two", StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, text, cancellationToken);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
        };
        var page = await catalog.ReadPageAsync(10, null, token);
        Assert.That(page.Items.Select(item => item.Text), Is.EqualTo(new[] { "new-one", "new-two" }));
        Assert.That(catalog.FullScanCount, Is.EqualTo(scans + 1));
    }

    /// <summary>
    ///     <para>页读取期间出现墓碑时拒绝返回已读取的数据。</para>
    ///     <para>A tombstone appearing during a page read prevents returning already read data.</para>
    /// </summary>
    [Test]
    public async Task Catalog_TombstoneDuringPageBlocksReturn()
    {
        using var dir = new TestTempDir();
        var sessionId = Guid.NewGuid().ToString("N");
        string path;
        using (var writer = await CreateWriterAsync(dir.Root, sessionId))
        {
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t", "r", SessionHistoryKind.Process, "one")]);
            path = writer.SnapshotPath;
        }
        var token = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        catalog!.TestAfterPageItem = _ =>
        {
            catalog.TestAfterPageItem = null;
            var pending = Path.Combine(dir.Root, ".pending-session-deletions");
            Directory.CreateDirectory(pending);
            File.Move(path, Path.Combine(pending, Path.GetFileName(path)));
            return Task.CompletedTask;
        };
        Assert.That(async () => await catalog.ReadPageAsync(10, null, token),
                    Throws.TypeOf<SessionStoreException>());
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
        var legacy = (await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId, 100, null, token)).Items;
        Assert.That(legacy, Has.Count.EqualTo(30));
        Assert.That(catalog!.EntryCount, Is.EqualTo(30));

        var seen = new List<SessionHistoryItem>();
        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 10, 8 * 1024 * 1024), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(legacy.TakeLast(10).Select(item => item.Text)),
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

        Assert.That(seen.Select(item => item.Text), Is.EqualTo(legacy.Select(item => item.Text)), "连续窗口不重不漏且保持正序。");
        var exhausted = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Earlier, anchor, 10,
                                                                               8 * 1024 * 1024), token);
        Assert.That(exhausted.Items, Is.Empty);
        Assert.That(exhausted.HasEarlier, Is.False, "到达起点后不再报告更早历史。");
        Assert.That(exhausted.HasLater, Is.True);
        Assert.That(catalog.DescribeRange(anchor.Sequence, anchor.RecordIndex, anchor.Sequence, anchor.RecordIndex),
                    Is.EqualTo((false, true)));

        var later = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Later, anchor, 100,
                                                                           8 * 1024 * 1024), token);
        Assert.That(later.Items.Select(item => item.Text), Is.EqualTo(legacy.Skip(1).Select(item => item.Text)),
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
        var legacy = (await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId, 200, null, token)).Items;
        var sizes  = legacy.Select(item => Serialize([item]).Length / 2).ToArray();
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
        var cursor = new SessionHistoryCursor(sessionId, catalog.ReliableUpperSequence, legacy[0].Sequence, 0, null);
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
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        using var writer    = await CreateWriterAsync(dir.Root, sessionId);
        await AppendHistoryAsync(writer, sessionId, [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, "note")]);
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var maxBytes = SessionHistoryReader.MaxPageBytes;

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
        for (var index = 0; index < 40; index++)
            await AppendHistoryAsync(writer, sessionId,
                                     [HistoryItem(sessionId, "t-1", "r-1", SessionHistoryKind.Process, $"note {index}")]);
        var token   = TestContext.CurrentContext.CancellationToken;
        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        await catalog!.TestRebuildWithEntryCapAsync(8, token);
        Assert.That(catalog.EntryCount, Is.EqualTo(8), "每批一条时按四分之一裁剪，四十条后保留八条。");
        Assert.That(catalog.TruncationNotice, Is.Not.Null.And.Contain("32"), "说明中指出丢弃的更早记录数。");
        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries.Select(entry => entry.Id), Is.Unique);
        var retainedIds = new HashSet<string>(entries.Select(entry => entry.Id));
        var legacy = (await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId, 200, null, token)).Items;
        Assert.That(retainedIds.SetEquals(legacy.TakeLast(8).Select(item => item.Id)), "保留的是最新八条。");

        var tail = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 200,
                                                                          SessionHistoryReader.MaxPageBytes), token);
        Assert.That(tail.Items.Select(item => item.Text), Is.EqualTo(legacy.TakeLast(8).Select(item => item.Text)));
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
                                                                            SessionHistoryReader.MaxPageBytes), token);
        Assert.That(merged.Items.Select(item => item.Text),
                    Is.EqualTo(Enumerable.Range(44 - catalog.EntryCount, catalog.EntryCount).Select(index => $"note {index}")),
                    "合并后仍保留最新记录。");
    }

    private static async Task<SessionStoreWriter> CreateWriterAsync(string directory, string sessionId)
    {
        var session = new ChatSession(sessionId, directory,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var writer = new SessionStoreWriter(directory, sessionId);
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
    ///     <para>通过生产 writer 追加指定历史条目。</para>
    ///     <para>Appends the supplied history items through the production writer.</para>
    /// </summary>
    private static async Task AppendHistoryAsync(SessionStoreWriter writer, string sessionId,
                                                 IReadOnlyList<SessionHistoryItem> items)
    {
        var records = items.Select(HistoryRecord).ToArray();
        await writer.AppendRecordsAsync(records, CancellationToken.None);
    }

    private static SessionLogRecord HistoryRecord(SessionHistoryItem item) =>
        new(string.Empty, "history",
            JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem));

    private static string Serialize(IReadOnlyList<SessionHistoryItem> items) => string.Join('\n', items.Select(item =>
        Convert.ToHexString(JsonSerializer.SerializeToUtf8Bytes(item,
                                                                 SessionHistoryJsonContext.Default
                                                                    .SessionHistoryItem))));
}
