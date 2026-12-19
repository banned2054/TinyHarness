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

    /// <summary>
    ///     <para>
    ///         含图恢复路径下，已绑定正式 <c>history</c> 记录的目录条目（无论直接复用正式历史还是补回图片事实）
    ///         读出后均不再带有未绑定投影标记；只有真正缺少正式历史、按输入来源合成的条目才标记
    ///         <see cref="SessionHistoryItem.IsProjectedInput" />，且分页输出与旧读取逐字段一致。
    ///     </para>
    ///     <para>
    ///         Under image-recovery, catalog entries already bound to a formal <c>history</c> record (whether used
    ///         directly or with a restored image fact) read out without the unbound projection flag; only entries
    ///         synthesized from an input source without formal history carry <see cref="SessionHistoryItem.IsProjectedInput" />,
    ///         and page output stays field-for-field identical to the legacy reader.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ImageRecovery_BoundFormalHistoryClearsProjectedInputFlagWhileUnboundKeepsIt()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turnId    = Guid.NewGuid().ToString("N");
        var       runId     = Guid.NewGuid().ToString("N");
        var       prepared  = MultimodalWireTests.SingleImageInput();
        var       imageFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null, 0, prepared.Input);
        var       imageText = imageFact.ValidateAndGetText();
        var       session   = new ChatSession(sessionId, dir.Root,
                                              new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                                       ChatApiKind.ChatCompletions));
        var turn = new SessionTurn(turnId, imageText) { ImageInput = imageFact };
        turn.AddRun(new SessionRun(runId, sessionId, turnId));
        session.AddTurn(turn);
        var token = TestContext.CurrentContext.CancellationToken;

        string formalAmend1Id;
        string formalAmend2Id;
        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            await writer.SaveImagesAsync(prepared, token);
            await writer.CommitAsync(session, new ConversationContext(), token);

            // 首条正式用户历史故意缺少 imageInput，触发当前轮次的 UseHistoryWithImage 恢复路径。
            await writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit",
                                     JsonSerializer.SerializeToElement(new AuditRecord { RunId = runId, Kind = "run.started" },
                                                                       PersistenceJsonContext.Default.AuditRecord)),
                HistoryRecord(HistoryItem(sessionId, turnId, runId, SessionHistoryKind.User, imageText))
            ], token);

            var amend1 = new RunAmendment
            {
                Id = Guid.NewGuid().ToString("N"), TurnId = turnId, RunId = runId, Text = "继续", DisplayText = "继续"
            };
            var batch1 = await writer.AppendRecordsAsync([
                AmendmentRecord(amend1),
                HistoryRecord(HistoryItem(sessionId, turnId, runId, SessionHistoryKind.User, "继续"))
            ], token);
            formalAmend1Id = batch1[1].Id;

            var amend2 = new RunAmendment
            {
                Id = Guid.NewGuid().ToString("N"), TurnId = turnId, RunId = runId, Text = "继续", DisplayText = "继续"
            };
            var batch2 = await writer.AppendRecordsAsync([
                AmendmentRecord(amend2),
                HistoryRecord(HistoryItem(sessionId, turnId, runId, SessionHistoryKind.User, "继续"))
            ], token);
            formalAmend2Id = batch2[1].Id;

            // 额外追加一条真正尚未落盘正式 history 的 run-amendment，验证未绑定输入仍保留 IsProjectedInput = true。
            var unboundAmend = new RunAmendment
            {
                Id = Guid.NewGuid().ToString("N"), TurnId = turnId, RunId = runId, Text = "待落盘补充", DisplayText = "待落盘补充"
            };
            await writer.AppendRecordsAsync([AmendmentRecord(unboundAmend)], token);
        }

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3), "必须真实进入 SessionUserHistoryProjection.RequiresRecovery 的第三次扫描。");

        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries, Has.Count.EqualTo(4));
        Assert.That(entries.All(entry => entry.IsProjectedInput), Is.True, "恢复路径下四个输入位置均由目录按输入位置建项。");
        Assert.That(entries[0].UseHistoryWithImage && entries[0].HistorySequence is not null, Is.True);
        Assert.That(entries[1].UseHistoryDirectly && entries[1].HistorySequence is not null && entries[1].Id == formalAmend1Id, Is.True);
        Assert.That(entries[2].UseHistoryDirectly && entries[2].HistorySequence is not null && entries[2].Id == formalAmend2Id, Is.True);
        Assert.That(entries[3].HistorySequence, Is.Null, "未写正式 history 的补充不得绑定历史位置。");

        var window = await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20,
                                                                            SessionHistoryReader.MaxPageBytes), token);
        Assert.That(window.Items, Has.Count.EqualTo(4));
        Assert.That(window.Items[0].IsProjectedInput, Is.False, "已绑定正式历史并补回图片的记录不是未绑定投影。");
        Assert.That(window.Items[0].Id, Is.EqualTo($"{sessionId}:image-input:{prepared.Input.Id:N}"));
        Assert.That(window.Items[1].IsProjectedInput, Is.False, "已绑定正式历史的首条同正文补充不是未绑定投影。");
        Assert.That(window.Items[1].Id, Is.EqualTo(formalAmend1Id));
        Assert.That(window.Items[2].IsProjectedInput, Is.False, "已绑定正式历史的第二条同正文补充不是未绑定投影。");
        Assert.That(window.Items[2].Id, Is.EqualTo(formalAmend2Id));
        Assert.That(window.Items[3].IsProjectedInput, Is.True, "真正缺少正式历史的输入投影必须保持 IsProjectedInput = true。");
        Assert.That(window.Items[3].Text, Is.EqualTo("待落盘补充"));

        var catalogPage = await catalog.ReadPageAsync(SessionHistoryReader.MaxPageItems, null, token);
        var legacyPage  = await new SessionHistoryReader().ReadPageAsync(dir.Root, sessionId,
            SessionHistoryReader.MaxPageItems, null, token);
        Assert.That(Serialize(catalogPage.Items), Is.EqualTo(Serialize(legacyPage.Items)),
                    "目录分页与旧读取的序列化输出必须保持逐字段一致。");
        Assert.That(catalogPage.Items.Select(item => item.IsProjectedInput),
                    Is.EqualTo(legacyPage.Items.Select(item => item.IsProjectedInput)),
                    "目录与旧读取对未绑定投影标记的语义必须一致。");
    }

    /// <summary>
    ///     <para>
    ///         Finding 2（Core）：含图 Run 中存在未绑定纯文本补充投影时，在同一 <see cref="SessionHistoryCatalog" /> 实例上
    ///         追加正式 <c>history</c> 并执行 <see cref="SessionHistoryCatalog.EnsureFreshAsync" /> 后，已落盘的同正文补充与
    ///         图片首发必须一对一收敛为正式条目、不再保留旧未绑定投影，真正缺少正式历史的补充继续保留，旧分页游标保持契约，
    ///         且后续正常追加不再触发完整重扫。
    ///     </para>
    ///     <para>
    ///         Finding 2 (Core): when an image run has unbound plain-text amendment projections, appending formal
    ///         <c>history</c> and calling <see cref="SessionHistoryCatalog.EnsureFreshAsync" /> on the same
    ///         <see cref="SessionHistoryCatalog" /> instance must reconcile each persisted input one-to-one without
    ///         retaining stale unbound duplicates, preserve genuinely missing inputs, honor old pagination cursors, and
    ///         keep later normal appends incremental without full rescans.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_EnsureFresh_ReconcilesUnboundPlainTextAmendmentsWithoutDuplicatesAndKeepsNormalAppendsIncremental()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turn1Id   = Guid.NewGuid().ToString("N");
        var       run1Id    = Guid.NewGuid().ToString("N");
        var       prepared  = MultimodalWireTests.SingleImageInput();
        var       imageFact = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, prepared.Input);
        var       imageText = imageFact.ValidateAndGetText();
        var       session   = new ChatSession(sessionId, dir.Root,
                                              new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                                       ChatApiKind.ChatCompletions));
        var turn1 = new SessionTurn(turn1Id, imageText) { ImageInput = imageFact };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);
        var token = TestContext.CurrentContext.CancellationToken;

        using var writer = new SessionStoreWriter(dir.Root, sessionId);
        await writer.SaveImagesAsync(prepared, token);
        await writer.CommitAsync(session, new ConversationContext(), token);

        // 在正式 history 写入前先追加两条同正文补充 "继续" 与一条始终缺正式历史的补充 "保留缺史"。
        await writer.AppendRecordsAsync([AmendmentRecord(new RunAmendment
        {
            Id = Guid.NewGuid().ToString("N"), TurnId = turn1Id, RunId = run1Id, Text = "继续", DisplayText = "继续"
        })], token);
        await writer.AppendRecordsAsync([AmendmentRecord(new RunAmendment
        {
            Id = Guid.NewGuid().ToString("N"), TurnId = turn1Id, RunId = run1Id, Text = "继续", DisplayText = "继续"
        })], token);
        await writer.AppendRecordsAsync([AmendmentRecord(new RunAmendment
        {
            Id = Guid.NewGuid().ToString("N"), TurnId = turn1Id, RunId = run1Id, Text = "保留缺史", DisplayText = "保留缺史"
        })], token);

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3));

        var beforeWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        Assert.That(beforeWindow.Items, Has.Count.EqualTo(4));
        Assert.That(beforeWindow.Items.All(item => item.IsProjectedInput), Is.True);

        // 捕获追加前的旧分页游标（上界固定在追加前）。
        var oldPage1 = await catalog.ReadPageAsync(2, null, token);
        TestAssert.NotNull(oldPage1.NextCursor);
        Assert.That(oldPage1.Items, Has.Count.EqualTo(2));

        // 批量补写首发图片与两条 "继续" 的正式 history（故意不为 "保留缺史" 写正式 history）。
        var formalBatch = await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, imageText) with
            {
                ImageInput = prepared.Input
            }),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, "继续")),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, "继续"))
        ], token);
        var formalAId = formalBatch[1].Id;
        var formalBId = formalBatch[2].Id;

        // 必须在同一个目录实例上执行 EnsureFreshAsync，不得通过重新 LoadAsync 掩盖增量问题。
        await catalog.EnsureFreshAsync(token);

        var afterWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        Assert.That(afterWindow.Items, Has.Count.EqualTo(4),
                    "增量刷新后必须收敛为 4 条（首发图片 + 两条正式同正文补充 + 1 条真实缺史补充），不得把旧未绑定投影与正式历史并存。");
        Assert.That(afterWindow.Items[0].Id, Is.EqualTo($"{sessionId}:image-input:{prepared.Input.Id:N}"));
        Assert.That(afterWindow.Items[0].IsProjectedInput, Is.False);
        Assert.That(afterWindow.Items[1].Id, Is.EqualTo(formalAId));
        Assert.That(afterWindow.Items[1].IsProjectedInput, Is.False);
        Assert.That(afterWindow.Items[2].Id, Is.EqualTo(formalBId));
        Assert.That(afterWindow.Items[2].IsProjectedInput, Is.False);
        Assert.That(afterWindow.Items[3].Text, Is.EqualTo("保留缺史"));
        Assert.That(afterWindow.Items[3].IsProjectedInput, Is.True, "真实缺少正式历史的补充必须继续保留恢复展示。");

        // 旧分页游标继续满足固定上界与不重不漏契约。
        var oldPage2 = await catalog.ReadPageAsync(10, oldPage1.NextCursor, token);
        Assert.That(oldPage2.Items, Has.Count.EqualTo(2));
        Assert.That(oldPage2.NextCursor, Is.Null);
        Assert.That(oldPage1.Items.Select(i => i.Text).Concat(oldPage2.Items.Select(i => i.Text)),
                    Is.EqualTo(new[] { imageText, "继续", "继续", "保留缺史" }));

        // 后续正常追加（当前 Run 的回复与新 Turn 的纯文本消息）不得触发完整重扫。
        var scansAfterReconcile = catalog.FullScanCount;
        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Final, "done-1")),
            HistoryRecord(HistoryItem(sessionId, "turn-2", "run-2", SessionHistoryKind.User, "next question")),
            HistoryRecord(HistoryItem(sessionId, "turn-2", "run-2", SessionHistoryKind.Final, "next answer"))
        ], token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(scansAfterReconcile),
                    "其他轮次与正常回复追加必须走增量后缀扫描，即使较早轮次仍有永久缺史项也不得反复全扫。");
        var finalWindow = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        Assert.That(finalWindow.Items, Has.Count.EqualTo(7));
    }

    /// <summary>
    ///     <para>
    ///         Finding 3（Core）：恢复目录中，图片补充 A（来源批内位置 1）与纯文本补充 B（来源批内位置 0）的正式历史
    ///         在同一批次补写时，窗口读取返回的展示坐标必须与目录来源坐标一致，小预算单条逐页向前与向后遍历不重、
    ///         不漏、不错序且不停滞。
    ///     </para>
    ///     <para>
    ///         Finding 3 (Core): in a recovery catalog where image amendment A (source index 1) and text amendment B
    ///         (source index 0) receive their formal history in one shared batch, window reads must return consistent
    ///         display coordinates matching the catalog positions so 1-item paging backward and forward neither reorders,
    ///         duplicates, drops, nor stalls.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ImageRecovery_SameBatchFormalAmendmentsPreserveConsistentWindowCoordinatesAndSmallBudgetPaging()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turn1Id   = Guid.NewGuid().ToString("N");
        var       run1Id    = Guid.NewGuid().ToString("N");
        var       turn2Id   = Guid.NewGuid().ToString("N");
        var       run2Id    = Guid.NewGuid().ToString("N");

        var imgTurn1 = MultimodalWireTests.SingleImageInput();
        var imgTurn2 = MultimodalWireTests.SingleImageInput();
        var imgAmend = MultimodalWireTests.SingleImageInput();
        var factT1   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, imgTurn1.Input);
        var factT2   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, null, 0, imgTurn2.Input);
        var amendAId = Guid.NewGuid().ToString("N");
        var factA    = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, amendAId, 0, imgAmend.Input);

        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn1 = new SessionTurn(turn1Id, factT1.ValidateAndGetText()) { ImageInput = factT1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);
        var token = TestContext.CurrentContext.CancellationToken;

        using (var writer = new SessionStoreWriter(dir.Root, sessionId))
        {
            // Turn 1 缺少正式 User history，触发全局恢复路径。
            await writer.SaveImagesAsync(imgTurn1, token);
            await writer.CommitAsync(session, new ConversationContext(), token);
            await writer.AppendRecordsAsync([
                HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Final, "t1-ans"))
            ], token);

            // Turn 2：先落盘首发 turn，再先后落盘图片补充 A（批内 1 号位）与文本补充 B（批内 0 号位），
            // 最后同一批次补写首发 + A + B 的正式 history（模拟 MCP discovery 后统一补写）。
            var turn2 = new SessionTurn(turn2Id, factT2.ValidateAndGetText()) { ImageInput = factT2 };
            turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
            session.AddTurn(turn2);
            await writer.SaveImagesAsync(imgTurn2, token);
            await writer.CommitAsync(session, new ConversationContext(), token);

            await writer.SaveImagesAsync(imgAmend, token);
            await writer.AppendRecordsAsync([
                factA.ToRecord(),
                AmendmentRecord(new RunAmendment
                {
                    Id           = amendAId,
                    TurnId       = turn2Id,
                    RunId        = run2Id,
                    Text         = factA.ValidateAndGetText(),
                    DisplayText  = factA.ValidateAndGetText(),
                    ImageInputId = imgAmend.Input.Id
                })
            ], token);
            await writer.AppendRecordsAsync([
                AmendmentRecord(new RunAmendment
                {
                    Id          = Guid.NewGuid().ToString("N"),
                    TurnId      = turn2Id,
                    RunId       = run2Id,
                    Text        = "text-amend-B",
                    DisplayText = "text-amend-B"
                })
            ], token);

            await writer.AppendRecordsAsync([
                HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, factT2.ValidateAndGetText()) with
                {
                    ImageInput = imgTurn2.Input
                }),
                HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, factA.ValidateAndGetText()) with
                {
                    ImageInput = imgAmend.Input
                }),
                HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, "text-amend-B"))
            ], token);
        }

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3));
        var entries = catalog.SnapshotEntries().Entries;
        Assert.That(entries, Has.Count.EqualTo(5));

        // 验证窗口返回一致的 DisplayPositions 坐标，同时保留正式 history.Sequence 不被篡改。
        var tail = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 1, SessionHistoryReader.MaxPageBytes), token);
        Assert.That(tail.Items, Has.Count.EqualTo(1));
        Assert.That(tail.DisplayPositions, Has.Count.EqualTo(1));
        var lastEntry = entries[^1];
        Assert.That(tail.DisplayPositions[0], Is.EqualTo((lastEntry.DisplaySequence, lastEntry.DisplayRecordIndex)));
        Assert.That(tail.Items[0].Sequence, Is.EqualTo(lastEntry.HistorySequence),
                    "正式 history.Sequence 必须保持真实日志批次序号，不得伪造或覆盖。");
        Assert.That(entries[^2].DisplaySequence, Is.LessThan(entries[^1].DisplaySequence),
                    "图片补充 A 的来源批次严格早于纯文本补充 B。");
        Assert.That(entries[^2].DisplayRecordIndex, Is.GreaterThan(entries[^1].DisplayRecordIndex),
                    "图片补充 A 因前置 user-input 占 1 号位，大于纯文本补充 B 的 0 号位。");

        // 1 条窗口预算下，使用 DisplayPositions 逐页向早端遍历到底，再逐页向晚端遍历回尾部，不重不漏不错序不停滞。
        var backwardsIds = new List<string> { tail.Items[0].Id };
        var cursor       = tail.DisplayPositions[0];
        var hasEarlier   = tail.HasEarlier;
        for (var step = 0; step < 10 && hasEarlier; step++)
        {
            var prev = await catalog.ReadWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Earlier, cursor, 1, SessionHistoryReader.MaxPageBytes), token);
            Assert.That(prev.Items, Has.Count.EqualTo(1));
            backwardsIds.Add(prev.Items[0].Id);
            cursor     = prev.DisplayPositions[0];
            hasEarlier = prev.HasEarlier;
        }

        Assert.That(hasEarlier, Is.False);
        backwardsIds.Reverse();
        var expectedDisplayIds = entries.Select(e => e.DisplayId).ToArray();
        Assert.That(backwardsIds, Is.EqualTo(expectedDisplayIds),
                    "逐页向早端遍历必须与目录 DisplayId 正序完全一致且不重不漏。");

        var forwardsIds = new List<string> { backwardsIds[0] };
        var hasLater    = true;
        for (var step = 0; step < 10 && hasLater; step++)
        {
            var next = await catalog.ReadWindowAsync(
                new HistoryWindowRequest(HistoryWindowDirection.Later, cursor, 1, SessionHistoryReader.MaxPageBytes), token);
            Assert.That(next.Items, Has.Count.EqualTo(1));
            forwardsIds.Add(next.Items[0].Id);
            cursor   = next.DisplayPositions[^1];
            hasLater = next.HasLater;
        }

        Assert.That(hasLater, Is.False);
        Assert.That(forwardsIds, Is.EqualTo(expectedDisplayIds),
                    "逐页向晚端遍历必须与目录 DisplayId 正序完全一致且不重不漏。");
    }

    /// <summary>
    ///     <para>
    ///         Review6 F2（Core）：较早轮次 T1 包含图片（分别覆盖正式历史完整与永久缺史触发恢复两种前提）后，
    ///         无关的纯文本轮次 T2 在 MCP discovery 期间先分批写入未附带正式 history 的 <c>run-amendment</c>，
    ///         随后补写正式用户 history 时，同一目录实例的 <c>EnsureFreshAsync()</c> 不得触发额外全量扫描；
    ///         同时验证“纯文本起始、同 Run 稍后追加图片补充”仍能正确恢复且不丢失、不重复。
    ///     </para>
    ///     <para>
    ///         Review6 F2 (Core): after an earlier image turn T1 (covering both complete formal history and permanently
    ///         missing history requiring recovery), an unrelated plain-text turn T2 whose deferred <c>run-amendment</c>
    ///         records arrive before formal user history must not trigger extra full log scans during
    ///         <c>EnsureFreshAsync()</c>; meanwhile a run starting as plain text and later receiving an image amendment
    ///         still recovers without loss or duplication.
    ///     </para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task Catalog_EnsureFresh_UnrelatedPlainTextTurnDeferredAmendmentsInImageSessionDoNotTriggerFullRescan(
        bool earlierTurnMissingHistory)
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turn1Id   = Guid.NewGuid().ToString("N");
        var       run1Id    = Guid.NewGuid().ToString("N");
        var       turn2Id   = Guid.NewGuid().ToString("N");
        var       run2Id    = Guid.NewGuid().ToString("N");
        var       token     = TestContext.CurrentContext.CancellationToken;

        var img1    = MultimodalWireTests.SingleImageInput();
        var fact1   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, img1.Input);
        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn1 = new SessionTurn(turn1Id, fact1.ValidateAndGetText()) { ImageInput = fact1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        using var writer = new SessionStoreWriter(dir.Root, sessionId);
        await writer.SaveImagesAsync(img1, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        if (!earlierTurnMissingHistory)
        {
            await writer.AppendRecordsAsync([
                HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, fact1.ValidateAndGetText()) with
                {
                    ImageInput = img1.Input
                })
            ], token);
        }

        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Final, "t1-ans"))
        ], token);

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        var baselineScans = catalog!.FullScanCount;
        Assert.That(baselineScans, Is.EqualTo(earlierTurnMissingHistory ? 3 : 2));

        // T2：完全无关的纯文本轮次，模拟 MCP discovery 阻塞期间先单独落盘多条 run-amendment，随后补写正式 history。
        var turn2 = new SessionTurn(turn2Id, "plain-init");
        turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
        session.AddTurn(turn2);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await writer.AppendRecordsAsync([
            AmendmentRecord(new RunAmendment
            {
                Id          = Guid.NewGuid().ToString("N"),
                TurnId      = turn2Id,
                RunId       = run2Id,
                Text        = "plain-amend-A",
                DisplayText = "plain-amend-A"
            })
        ], token);

        // 1. A 已落盘但正式 history 尚未写入时刷新一次：纯文本轮次不涉及图片恢复，不得全扫！
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans),
                    "与图片无关的纯文本轮次在推迟 run-amendment 尚未补写正式 history 时刷新目录，不得触发额外全量扫描。");

        // 2. 继续分批追加 B、C 两条推迟纯文本补充后再刷新。
        await writer.AppendRecordsAsync([
            AmendmentRecord(new RunAmendment
            {
                Id          = Guid.NewGuid().ToString("N"),
                TurnId      = turn2Id,
                RunId       = run2Id,
                Text        = "plain-amend-B",
                DisplayText = "plain-amend-B"
            })
        ], token);
        await writer.AppendRecordsAsync([
            AmendmentRecord(new RunAmendment
            {
                Id          = Guid.NewGuid().ToString("N"),
                TurnId      = turn2Id,
                RunId       = run2Id,
                Text        = "plain-amend-B",
                DisplayText = "plain-amend-B"
            })
        ], token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans),
                    "多条无关纯文本推迟补充分批持久化时，同样不得触发额外全量扫描。");

        // 3. 补写 T2 全部正式 history 后刷新：仍不得全扫，且内容、独立身份与顺序完全正确。
        var formalBatch = await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, "plain-init")),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, "plain-amend-A")),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, "plain-amend-B")),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, "plain-amend-B")),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.Final, "t2-ans"))
        ], token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans),
                    "纯文本轮次补写正式 history 后增量刷新不得触发额外全量扫描。");

        var afterT2 = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 20, SessionHistoryReader.MaxPageBytes), token);
        var t2Users = afterT2.Items.Where(i => i.TurnId == turn2Id && i.Kind == SessionHistoryKind.User).ToArray();
        Assert.That(t2Users.Select(i => i.Id),
                    Is.EqualTo(new[] { formalBatch[0].Id, formalBatch[1].Id, formalBatch[2].Id, formalBatch[3].Id }));
        Assert.That(t2Users.Select(i => i.Text),
                    Is.EqualTo(new[] { "plain-init", "plain-amend-A", "plain-amend-B", "plain-amend-B" }));

        // 4. T3：初始为纯文本、先收到推迟纯文本补充，稍后同 Run 才追加未绑定图片补充 -> 必须正确触发恢复并全部呈现。
        var turn3Id   = Guid.NewGuid().ToString("N");
        var run3Id    = Guid.NewGuid().ToString("N");
        var turn3     = new SessionTurn(turn3Id, "t3-plain-start");
        turn3.AddRun(new SessionRun(run3Id, sessionId, turn3Id));
        session.AddTurn(turn3);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await writer.AppendRecordsAsync([
            AmendmentRecord(new RunAmendment
            {
                Id          = Guid.NewGuid().ToString("N"),
                TurnId      = turn3Id,
                RunId       = run3Id,
                Text        = "t3-early-text-amend",
                DisplayText = "t3-early-text-amend"
            })
        ], token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.EqualTo(baselineScans), "T3 尚未出现图片时仍按纯文本增量处理。");

        var img3     = MultimodalWireTests.SingleImageInput();
        var amend3Id = Guid.NewGuid().ToString("N");
        var fact3    = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn3Id, amend3Id, 0, img3.Input);
        await writer.SaveImagesAsync(img3, token);
        await writer.AppendRecordsAsync([
            fact3.ToRecord(),
            AmendmentRecord(new RunAmendment
            {
                Id           = amend3Id,
                TurnId       = turn3Id,
                RunId        = run3Id,
                Text         = fact3.ValidateAndGetText(),
                DisplayText  = fact3.ValidateAndGetText(),
                ImageInputId = img3.Input.Id
            })
        ], token);
        await catalog.EnsureFreshAsync(token);
        Assert.That(catalog.FullScanCount, Is.GreaterThan(baselineScans), "同 Run 后续出现未绑定图片补充时必须进入恢复路径。");
        var afterT3 = await catalog.ReadWindowAsync(
            new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 30, SessionHistoryReader.MaxPageBytes), token);
        var t3Users = afterT3.Items.Where(i => i.TurnId == turn3Id && i.Kind == SessionHistoryKind.User).ToArray();
        Assert.That(t3Users.Select(i => i.Text),
                    Is.EqualTo(new[] { "t3-plain-start", "t3-early-text-amend", fact3.ValidateAndGetText() }));
        Assert.That(t3Users[2].ImageInput?.Id, Is.EqualTo(img3.Input.Id));
    }

    /// <summary>
    ///     <para>
    ///         Review6 F3（Core）：较早轮次 T1 缺失正式用户 history 使目录处于恢复状态，随后同一目录实例增量合并
    ///         完整含图轮次 T2 并产出落在 T2 图片消息上的分页游标；当后续 T3 追加未绑定图片输入触发恢复重建后，
    ///         原样使用该旧游标继续翻页不得抛“游标位置无效”异常，且返回结果与严格 <see cref="SessionHistoryReader" />
    ///         在相同固定前缀上逐项一致、不重不漏、不越界。
    ///     </para>
    ///     <para>
    ///         Review6 F3 (Core): when earlier turn T1 lacks formal user history (putting the catalog in recovery mode),
    ///         appending a complete image turn T2 through the same catalog instance and taking a pagination cursor that
    ///         lands on T2's image message must remain valid after a subsequent recovery rebuild triggered by T3,
    ///         matching strict <see cref="SessionHistoryReader" /> item-for-item over the fixed prefix without duplicates,
    ///         omissions, or leakage.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ReadPage_OldCursorOnIncrementallyMergedImageTurnSurvivesSubsequentRecoveryRebuild()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turn1Id   = Guid.NewGuid().ToString("N");
        var       run1Id    = Guid.NewGuid().ToString("N");
        var       turn2Id   = Guid.NewGuid().ToString("N");
        var       run2Id    = Guid.NewGuid().ToString("N");
        var       turn3Id   = Guid.NewGuid().ToString("N");
        var       run3Id    = Guid.NewGuid().ToString("N");
        var       token     = TestContext.CurrentContext.CancellationToken;

        var img1    = MultimodalWireTests.SingleImageInput();
        var img2    = MultimodalWireTests.SingleImageInput();
        var img3    = MultimodalWireTests.SingleImageInput();
        var fact1   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, img1.Input);
        var fact2   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, null, 0, img2.Input);
        var fact3   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn3Id, null, 0, img3.Input);
        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn1 = new SessionTurn(turn1Id, fact1.ValidateAndGetText()) { ImageInput = fact1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        using var writer = new SessionStoreWriter(dir.Root, sessionId);
        // 1. T1 含图且真实缺失正式 User history -> 建立目录进入 RequiresRecovery 恢复路径。
        await writer.SaveImagesAsync(img1, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Final, "t1-ans"))
        ], token);

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);
        Assert.That(catalog!.FullScanCount, Is.EqualTo(3));

        // 2. 保持同一目录实例，追加完整配对的含图轮次 T2（输入来源与正式 history 分属不同批次）。
        var turn2 = new SessionTurn(turn2Id, fact2.ValidateAndGetText()) { ImageInput = fact2 };
        turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
        session.AddTurn(turn2);
        await writer.SaveImagesAsync(img2, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, fact2.ValidateAndGetText()) with
            {
                ImageInput = img2.Input
            }),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.Final, "t2-ans"))
        ], token);

        await catalog.EnsureFreshAsync(token);

        // 3. 在 T2 图片用户记录上精确停下分页游标（limit = 3：t1-img, t1-ans, t2-img）。
        var page1 = await catalog.ReadPageAsync(3, null, token);
        Assert.That(page1.Items, Has.Count.EqualTo(3));
        Assert.That(page1.Items[2].ImageInput?.Id, Is.EqualTo(img2.Input.Id));
        Assert.That(page1.NextCursor, Is.Not.Null);
        var oldCursor = page1.NextCursor!;

        // 4. 追加 T3 未绑定图片输入并 EnsureFreshAsync 触发恢复重建。
        var turn3 = new SessionTurn(turn3Id, fact3.ValidateAndGetText()) { ImageInput = fact3 };
        turn3.AddRun(new SessionRun(run3Id, sessionId, turn3Id));
        session.AddTurn(turn3);
        await writer.SaveImagesAsync(img3, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await catalog.EnsureFreshAsync(token);

        // 5. 原样使用第 3 步旧游标继续翻页：必须不抛“游标位置无效”异常、准确返回 t2-ans 且绝不泄露 T3。
        var page2 = await catalog.ReadPageAsync(10, oldCursor, token);
        Assert.That(page2.Items.Select(i => i.Text), Is.EqualTo(new[] { "t2-ans" }));
        Assert.That(page2.NextCursor, Is.Null);
        Assert.That(page2.UpperSequence, Is.EqualTo(oldCursor.UpperSequence));

        // 6. 与严格 SessionHistoryReader 在相同旧前缀上的结果与游标位置逐项一致。
        var reader = new SessionHistoryReader();
        var strictPage1 = await reader.ReadPageAsync(dir.Root, sessionId, 3, null, token);
        Assert.That(page1.Items.Select(i => i.Id), Is.EqualTo(strictPage1.Items.Select(i => i.Id)));
        Assert.That(oldCursor.LastSequence, Is.EqualTo(strictPage1.NextCursor!.LastSequence));
        Assert.That(oldCursor.LastRecordIndex, Is.EqualTo(strictPage1.NextCursor.LastRecordIndex));
    }

    /// <summary>
    ///     <para>
    ///         Review6 F3（全位置游标矩阵、连续多次恢复重建与安全边界）：覆盖 <c>limit = 1</c> 下游标停在图片首条、
    ///         图片补充、同批多条同正文纯文本补充与普通 Final/Process 的全部位置；验证后续连续多次恢复重建、
    ///         旧游标翻页期间继续追加、非法游标拒绝以及会话删除拒绝均严格成立。
    ///     </para>
    ///     <para>
    ///         Review6 F3 (full-position cursor matrix, repeated recovery rebuilds &amp; safety checks): exercises
    ///         <c>limit = 1</c> cursors landing on initial image, image amendment, same-body plain-text amendments, and
    ///         Final/Process records across repeated recovery rebuilds, concurrent appends during paging, invalid-cursor
    ///         rejection, and deleted-session rejection.
    ///     </para>
    /// </summary>
    [Test]
    public async Task Catalog_ReadPage_AllCursorPositionsSurviveRepeatedRebuildsAndStillRejectInvalidOrDeleted()
    {
        using var dir       = new TestTempDir();
        var       sessionId = Guid.NewGuid().ToString("N");
        var       turn1Id   = Guid.NewGuid().ToString("N");
        var       run1Id    = Guid.NewGuid().ToString("N");
        var       turn2Id   = Guid.NewGuid().ToString("N");
        var       run2Id    = Guid.NewGuid().ToString("N");
        var       token     = TestContext.CurrentContext.CancellationToken;

        var img1    = MultimodalWireTests.SingleImageInput();
        var imgA    = MultimodalWireTests.SingleImageInput();
        var fact1   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, null, 0, img1.Input);
        var amendA  = Guid.NewGuid().ToString("N");
        var factA   = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn1Id, amendA, 0, imgA.Input);
        var session = new ChatSession(sessionId, dir.Root,
                                      new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                               ChatApiKind.ChatCompletions));
        var turn1 = new SessionTurn(turn1Id, fact1.ValidateAndGetText()) { ImageInput = fact1 };
        turn1.AddRun(new SessionRun(run1Id, sessionId, turn1Id));
        session.AddTurn(turn1);

        using var writer = new SessionStoreWriter(dir.Root, sessionId);
        // 1. T1 完整含图首条 + 图片补充 + 两条同批同正文纯文本补充 + Process + Final（初始 RequiresRecovery = false）。
        await writer.SaveImagesAsync(img1, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await writer.SaveImagesAsync(imgA, token);
        await writer.AppendRecordsAsync([
            factA.ToRecord(),
            AmendmentRecord(new RunAmendment
            {
                Id = amendA, TurnId = turn1Id, RunId = run1Id,
                Text = factA.ValidateAndGetText(), DisplayText = factA.ValidateAndGetText(),
                ImageInputId = imgA.Input.Id
            })
        ], token);
        await writer.AppendRecordsAsync([
            AmendmentRecord(new RunAmendment
            {
                Id = Guid.NewGuid().ToString("N"), TurnId = turn1Id, RunId = run1Id,
                Text = "继续", DisplayText = "继续"
            }),
            AmendmentRecord(new RunAmendment
            {
                Id = Guid.NewGuid().ToString("N"), TurnId = turn1Id, RunId = run1Id,
                Text = "继续", DisplayText = "继续"
            })
        ], token);
        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, fact1.ValidateAndGetText()) with
            {
                ImageInput = img1.Input
            }),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, factA.ValidateAndGetText()) with
            {
                ImageInput = imgA.Input
            }),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, "继续")),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.User, "继续")),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Process, "thinking-step")),
            HistoryRecord(HistoryItem(sessionId, turn1Id, run1Id, SessionHistoryKind.Final, "t1-done"))
        ], token);

        var catalog = await SessionHistoryCatalog.LoadAsync(dir.Root, sessionId, token);
        TestAssert.NotNull(catalog);

        // 2. 用 limit = 1 逐项采集 6 条记录之后每个位置产生的真实旧游标（覆盖图片首发/图片补充/同正文补充/Process）。
        var prefixItems   = new List<SessionHistoryItem>();
        var savedCursors  = new List<(int SeenCount, SessionHistoryCursor Cursor)>();
        SessionHistoryCursor? walk = null;
        while (true)
        {
            var page = await catalog!.ReadPageAsync(1, walk, token);
            prefixItems.AddRange(page.Items);
            if (page.NextCursor is null) break;
            savedCursors.Add((prefixItems.Count, page.NextCursor));
            walk = page.NextCursor;
        }

        Assert.That(prefixItems, Has.Count.EqualTo(6));
        Assert.That(savedCursors, Has.Count.EqualTo(6));

        // 3. 第一次恢复重建：T2 写入未绑定图片输入（RequiresRecovery 从 false 翻转为 true，移动 T1 全部坐标！）。
        var img2  = MultimodalWireTests.SingleImageInput();
        var fact2 = new SessionImageInputFact(SessionImageInputFact.SchemaName, turn2Id, null, 0, img2.Input);
        var turn2 = new SessionTurn(turn2Id, fact2.ValidateAndGetText()) { ImageInput = fact2 };
        turn2.AddRun(new SessionRun(run2Id, sessionId, turn2Id));
        session.AddTurn(turn2);
        await writer.SaveImagesAsync(img2, token);
        await writer.CommitAsync(session, new ConversationContext(), token);
        await catalog.EnsureFreshAsync(token);

        // 4. 第二次恢复重建：补写 T2 正式 history（RequiresRecovery 再翻回 false！）。
        await writer.AppendRecordsAsync([
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.User, fact2.ValidateAndGetText()) with
            {
                ImageInput = img2.Input
            }),
            HistoryRecord(HistoryItem(sessionId, turn2Id, run2Id, SessionHistoryKind.Final, "t2-done"))
        ], token);
        await catalog.EnsureFreshAsync(token);

        // 5. 所有 5 个旧游标在经历两次恢复翻转及翻页期间继续追加后，均必须精确读出旧前缀剩余条目，不重不漏不越界。
        foreach (var (seenCount, cursor) in savedCursors)
        {
            var remainder = new List<SessionHistoryItem>();
            var cur       = cursor;
            while (cur is not null)
            {
                var p = await catalog.ReadPageAsync(1, cur, token);
                remainder.AddRange(p.Items);
                Assert.That(p.UpperSequence, Is.EqualTo(cursor.UpperSequence));
                cur = p.NextCursor;
            }

            Assert.That(remainder.Select(i => i.Id),
                        Is.EqualTo(prefixItems.Skip(seenCount).Select(i => i.Id)),
                        $"旧游标（已读 {seenCount} 条）在多次恢复重建后必须精确返回剩余旧前缀条目。");
        }

        // 6. 无效游标（跨会话或不存在的位置）仍被严格拒绝。
        var wrongSession = new SessionHistoryCursor(Guid.NewGuid().ToString("N"), savedCursors[0].Cursor.UpperSequence,
                                                    savedCursors[0].Cursor.LastSequence,
                                                    savedCursors[0].Cursor.LastRecordIndex, null);
        Assert.That(async () => await catalog.ReadPageAsync(1, wrongSession, token),
                    Throws.TypeOf<SessionStoreException>());
        var bogusPosition = new SessionHistoryCursor(sessionId, savedCursors[0].Cursor.UpperSequence,
                                                     savedCursors[0].Cursor.UpperSequence, 999, null);
        Assert.That(async () => await catalog.ReadPageAsync(1, bogusPosition, token),
                    Throws.TypeOf<SessionStoreException>());

        // 7. 已删除会话（移入待删墓碑目录）拒绝通过旧游标读取。
        var logPath = writer.SnapshotPath;
        writer.Dispose();
        var pending = Path.Combine(dir.Root, ".pending-session-deletions");
        Directory.CreateDirectory(pending);
        File.Move(logPath, Path.Combine(pending, sessionId + SessionStoreWriter.LogFileSuffix));
        Assert.That(async () => await catalog.ReadPageAsync(1, savedCursors[0].Cursor, token),
                    Throws.TypeOf<SessionStoreException>());
    }

    private static SessionLogRecord AmendmentRecord(RunAmendment amendment) =>
        new(string.Empty, "run-amendment",
            JsonSerializer.SerializeToElement(amendment, SessionLogJsonContext.Default.RunAmendment));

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
