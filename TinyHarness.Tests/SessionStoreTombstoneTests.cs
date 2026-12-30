using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         S5 删除墓碑测试：迁移后的会话删除先落墓碑再删日志与投影、日志被占用时保持待收尾并由恢复入口续作、
///         读取与列表拒绝已删除会话、对账不复活残留日志，以及项目删除在单个事务内解绑并清理组织引用。
///     </para>
///     <para>
///         S5 tombstone tests: a post-migration session deletion records the tombstone before removing the log and
///         projections, a held log stays pending for the recovery entry, reads and listing refuse deleted sessions,
///         reconciliation never resurrects a leftover log, and project deletion unassigns plus clears organization
///         references inside one transaction.
///     </para>
/// </summary>
public class SessionStoreTombstoneTests
{
    private static readonly SessionModelIdentity Model =
        new("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions);

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    ///     <para>构造一个已完成迁移的 store：业务库建库、写入库身份与迁移标识，并写下三批已切换的迁移标记。</para>
    ///     <para>Builds a fully migrated store: creates the business database, records its identity and migration id, and writes the marker with all three batches switched.</para>
    /// </summary>
    private static async Task CreateMigratedStoreAsync(string storeDirectory)
    {
        var database = new SessionStoreDatabase(storeDirectory);
        await database.InitializeAsync(CancellationToken.None);
        var     migrationId = NewId();
        string? identity;
        await using (var connection = await database.OpenExistingForInternalUseAsync(CancellationToken.None))
        {
            identity = await SessionStoreDatabase.ReadStoreIdentityAsync(connection, CancellationToken.None);
            await SessionStoreDatabase.WriteMetaValueAsync(connection, null, "migration_id", migrationId,
                                                           CancellationToken.None);
        }

        var now    = DateTimeOffset.UtcNow;
        var marker = SessionStoreMigrationMarker.Start(migrationId, now)
                                                .WithStoreIdentity(
                                                                   identity ?? throw new InvalidOperationException(
                                                                       "The test database has no identity."), now)
                                                .WithBatchSwitched(SessionStoreMigrationBatch.OrganizationState,
                                                                   "org-fingerprint", now)
                                                .WithBatchSwitched(SessionStoreMigrationBatch.ProjectCatalog,
                                                                   "projects-fingerprint", now)
                                                .WithBatchSwitched(SessionStoreMigrationBatch.SessionPlacement,
                                                                   "placement-fingerprint", now);
        await SessionStoreMigration.WriteMarkerAsync(storeDirectory, marker, CancellationToken.None);
    }

    private static async Task<string> CommitSessionAsync(string storeDirectory, string workspaceRoot,
                                                         string? projectId = null)
    {
        var state = projectId is null
            ? SessionProjectAssignmentState.PendingInitialization
            : SessionProjectAssignmentState.Project;
        var       session = new ChatSession(NewId(), workspaceRoot, Model, null, projectId, state);
        var       context = new ConversationContext();
        context.Append(ChatMessage.System("system"));
        context.Append(ChatMessage.User("hello"));
        using var writer = new SessionStoreWriter(storeDirectory, session.Id);
        await writer.CommitAsync(session, context, CancellationToken.None);
        return session.Id;
    }

    private static async Task BuildIndexAsync(string storeDirectory)
    {
        var index = new SessionIndexStore(storeDirectory);
        await index.InitializeAsync(CancellationToken.None);
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
    }

    [Test]
    public async Task Delete_MigratedStore_RecordsTombstoneAndClearsLogAndProjections()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);

        var project = await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                             CancellationToken.None);
        var sessionId = await CommitSessionAsync(store, workspace, project.Id);
        var operations = new SessionStoreOperations();
        await operations.SetSessionPinnedAsync(store, sessionId, true, CancellationToken.None);
        await SessionStoreArchiveStore.SetArchivedAsync(store, sessionId, true, CancellationToken.None);

        var issues = await operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId,
                                                                    CancellationToken.None);

        Assert.That(issues, Is.Empty);
        Assert.That(File.Exists(Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix)), Is.False,
                    "删除必须移除日志。");
        Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, sessionId, CancellationToken.None),
                    Is.True, "删除完成后墓碑必须保留。");
        Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None), Is.Empty,
                    "删除完成后不应留下待收尾墓碑。");
        Assert.That((await SessionStorePlacementStore.GetAsync(store, sessionId, CancellationToken.None)).State,
                    Is.EqualTo(SessionProjectAssignmentState.PendingInitialization),
                    "归属行必须随删除移除。");

        // 重复删除按幂等完成返回：墓碑已置为 deleted，不再触碰日志与投影。
        var repeated = await operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId,
                                                                      CancellationToken.None);
        Assert.That(repeated, Is.Empty);
    }

    [Test]
    public async Task Delete_WhenWriterHeld_LeavesPendingTombstoneAndRecoveryCompletesIt()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var sessionId = await CommitSessionAsync(store, workspace);
        var logPath   = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        var operations = new SessionStoreOperations();

        using (await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, CancellationToken.None))
        {
            await TestAssert.ThrowsAsync<SessionStoreException>(
                () => operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId, CancellationToken.None));
            Assert.That(File.Exists(logPath), Is.True, "writer 占用时不得删除日志。");
            Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None),
                        Has.Count.EqualTo(1), "被占用的删除必须留下待收尾墓碑。");
        }

        var issues = await operations.RecoverPendingSessionDeletionsAsync(store, CancellationToken.None);

        Assert.That(issues, Is.Empty);
        Assert.That(File.Exists(logPath), Is.False, "恢复入口必须续作删除。");
        Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None), Is.Empty);
        Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, sessionId, CancellationToken.None),
                    Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Delete_ImageCleanupFailureCanRetryWithoutTouchingAdjacentSession(bool migrated)
    {
        using var temp = new TestTempDir();
        var workspace = temp.CreateDirectory("workspace");
        var store = temp.CreateDirectory("sessions");
        var token = TestContext.CurrentContext.CancellationToken;
        if (migrated) await CreateMigratedStoreAsync(store);

        var sessionId = await CommitSessionAsync(store, workspace);
        var adjacentId = await CommitSessionAsync(store, workspace);
        var image = MultimodalWireTests.SingleImageInput();
        foreach (var id in new[] { sessionId, adjacentId })
        {
            using var writer = await SessionStoreWriter.OpenExistingAsync(store, id, null, token);
            await writer.SaveImagesAsync(image, token);
        }

        var imageDirectory = Path.Combine(store, sessionId + ".images");
        var adjacentOriginal = Path.Combine(store, adjacentId + ".images", $"{image.Input.Attachments[0].Id:N}.original");
        var log = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        var adjacentLog = Path.Combine(store, adjacentId + SessionStoreWriter.LogFileSuffix);
        var adjacentLogBytes = await File.ReadAllBytesAsync(adjacentLog, token);
        var unexpectedEntry = Path.Combine(imageDirectory, "unexpected.txt");
        await File.WriteAllTextAsync(unexpectedEntry, "simulated cleanup failure", token);
        var operations = new SessionStoreOperations();

        var error = await TestAssert.ThrowsAsync<SessionStoreException>(
            () => operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId, token));
        Assert.That(error.Message, Does.Contain("Unexpected entry"));
        Assert.That(File.Exists(log), Is.False);
        Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.EqualTo(!migrated));
        Assert.That(File.Exists(unexpectedEntry), Is.True);
        Assert.That(File.Exists(adjacentOriginal), Is.True);
        if (migrated)
        {
            var pending = await SessionStoreTombstoneStore.ListPendingAsync(store, token);
            Assert.That(pending.Select(item => item.SessionId), Is.EqualTo(new[] { sessionId }));
        }

        File.Delete(unexpectedEntry);
        var issues = await operations.RecoverPendingSessionDeletionsAsync(store, token);

        Assert.That(issues, Is.Empty);
        Assert.That(File.Exists(log), Is.False);
        Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.False);
        Assert.That(Directory.Exists(imageDirectory), Is.False);
        Assert.That(await File.ReadAllBytesAsync(adjacentLog, token), Is.EqualTo(adjacentLogBytes));
        Assert.That(await File.ReadAllBytesAsync(adjacentOriginal, token),
                    Is.EqualTo(image.Originals[image.Input.Attachments[0].Id].ToArray()));
        if (migrated)
        {
            Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, token), Is.Empty);
            Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, sessionId, token), Is.True);
            Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, adjacentId, token), Is.False);
        }
    }

    [Test]
    [Platform("Win")]
    public async Task LegacyDelete_ReaderBlocksStagingThenPartialImageCleanupStaysPending()
    {
        using var temp = new TestTempDir();
        var workspace = temp.CreateDirectory("workspace");
        var store = temp.CreateDirectory("sessions");
        var token = TestContext.CurrentContext.CancellationToken;
        var sessionId = await CommitSessionAsync(store, workspace);
        var adjacentId = await CommitSessionAsync(store, workspace);
        var images = Enumerable.Range(0, 3).Select(_ => MultimodalWireTests.SingleImageInput()).ToArray();
        foreach (var id in new[] { sessionId, adjacentId })
        {
            using var writer = await SessionStoreWriter.OpenExistingAsync(store, id, null, token);
            foreach (var image in images) await writer.SaveImagesAsync(image, token);
        }
        await BuildIndexAsync(store);

        var log = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        var originals = OriginalPaths(sessionId);
        var adjacentOriginals = OriginalPaths(adjacentId);
        var operations = new SessionStoreOperations();
        // 与历史扫描器相同的读共享模式，允许 writer 持锁，但阻止移动或删除该日志。
        using (File.Open(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await TestAssert.ThrowsAsync<SessionStoreException>(
                () => operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId, token));
            Assert.That(File.Exists(log), Is.True);
            Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.False);
            Assert.That(originals.All(File.Exists), Is.True);
            Assert.That(await SessionStoreReader.ReadAsync(store, sessionId, token), Is.Not.Null);
        }

        using (File.Open(originals[0], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (File.Open(originals[1], FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var failure = await TestAssert.ThrowsAsync<SessionStoreException>(
                () => operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId, token));
            Assert.That(failure.Message, Does.Contain("2 image file(s)"));
            Assert.That(File.Exists(log), Is.False);
            Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.True);
            Assert.That(File.Exists(originals[0]) && File.Exists(originals[1]), Is.True);
            Assert.That(File.Exists(originals[2]), Is.False);
            await TestAssert.ThrowsAsync<SessionStoreException>(() => SessionStoreReader.ReadAsync(store, sessionId, token));
            await TestAssert.ThrowsAsync<SessionStoreException>(
                () => new SessionHistoryReader().ReadPageAsync(store, sessionId, 10, null, token));
            Assert.Throws<SessionStoreException>(() =>
            {
                using var reused = new SessionStoreWriter(store, sessionId);
            });
            var summaries = await new SessionListProjection(store).ListSummariesAsync(new SessionSummaryQuery(), token);
            Assert.That(summaries.Select(item => item.Id), Is.EqualTo(new[] { adjacentId }));
            Assert.That(await operations.RecoverPendingSessionDeletionsAsync(store, token), Has.Count.EqualTo(1));
            Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.True);
        }

        Assert.That(await operations.RecoverPendingSessionDeletionsAsync(store, token), Is.Empty);
        Assert.That(SessionStoreDeletion.HasPendingLegacyLog(store, sessionId), Is.False);
        Assert.That(Directory.Exists(Path.GetDirectoryName(originals[0])), Is.False);
        for (var index = 0; index < images.Length; index++)
        {
            var attachment = images[index].Input.Attachments[0];
            Assert.That(await File.ReadAllBytesAsync(adjacentOriginals[index], token),
                        Is.EqualTo(images[index].Originals[attachment.Id].ToArray()));
        }
        Assert.That(await SessionStoreReader.ReadAsync(store, adjacentId, token), Is.Not.Null);

        string[] OriginalPaths(string id) =>
            images.Select(image => Path.Combine(store, id + ".images", $"{image.Input.Attachments[0].Id:N}.original"))
                  .ToArray();
    }

    [Test]
    public async Task Reads_ExcludeSessionWhoseDeletionIsStillPending()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var sessionId = await CommitSessionAsync(store, workspace);
        await BuildIndexAsync(store);

        // 模拟"墓碑已提交、日志尚未删除"的崩溃窗口：日志仍在，但会话必须视为已删除。
        await SessionStoreTombstoneStore.MarkPendingAsync(store, sessionId, CancellationToken.None);

        var readError = await TestAssert.ThrowsAsync<SessionStoreException>(
            () => SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None));
        Assert.That(readError.Message, Does.Contain("deleted"));
        Assert.That(await SessionStoreReader.ListAsync(store, CancellationToken.None), Is.Empty,
                    "日志仍在也不能出现在列表里。");
        Assert.That(await new SessionListProjection(store).ScanSummariesAsync(CancellationToken.None), Is.Empty);
        Assert.That(await new SessionListProjection(store).ListSummariesAsync(new SessionSummaryQuery(),
                                                                              CancellationToken.None), Is.Empty,
                    "索引分页路径同样必须过滤墓碑会话。");
    }

    [Test]
    public async Task Reconciliation_RemovesTombstonedRowWhoseLogIsAlreadyGone()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var sessionId = await CommitSessionAsync(store, workspace);
        await BuildIndexAsync(store);
        var index = new SessionIndexStore(store);
        Assert.That(await index.GetRowAsync(sessionId, CancellationToken.None), Is.Not.Null);

        // "日志已删除、索引清理尚未成功"的中断窗口：日志不在了，索引行与墓碑都还在。
        // 残留行不属于来源集合，只有孤儿清理能处理它；按墓碑整体排除会让它永久留在索引里。
        // The interrupted window after the log is deleted but before the index cleanup succeeded: the log is gone
        // while both the index row and the tombstone remain. The leftover row is not a source, so only the orphan
        // pass can remove it; excluding the whole tombstone set would keep it in the index forever.
        await SessionStoreTombstoneStore.MarkPendingAsync(store, sessionId, CancellationToken.None);
        File.Delete(Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix));

        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);

        Assert.That(await index.GetRowAsync(sessionId, CancellationToken.None), Is.Null,
                    "日志已消失的墓碑索引行必须由对账清理。");
    }

    [Test]
    public async Task Delete_WhenWriterHeld_LeavesTombstonePendingAndRetryPreventsResurrection()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var projectId = (await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                               CancellationToken.None)).Id;
        var sessionId = await CommitSessionAsync(store, workspace, projectId);
        var logPath   = Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix);
        var operations = new SessionStoreOperations();

        using (await SessionStoreWriter.OpenExistingAsync(store, sessionId, null, CancellationToken.None))
        {
            await TestAssert.ThrowsAsync<SessionStoreException>(() =>
                operations.DeleteSessionPermanentlyAsync(store, workspace, sessionId, CancellationToken.None));
            Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None),
                        Has.Count.EqualTo(1), "清理受阻时墓碑必须保持待收尾，否则残留投影再也无法补做。");

            var blocked = await operations.RecoverPendingSessionDeletionsAsync(store, CancellationToken.None);
            Assert.That(blocked.Select(issue => issue.Area), Does.Contain(SessionStoreCleanupArea.SessionDeletion));
            Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None),
                        Has.Count.EqualTo(1), "恢复入口清理失败时同样不得把墓碑置为已删除。");
        }

        var recovered = await operations.RecoverPendingSessionDeletionsAsync(store, CancellationToken.None);

        Assert.That(recovered, Is.Empty);
        Assert.That(File.Exists(logPath), Is.False);
        Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None), Is.Empty,
                    "续作成功后墓碑必须转为已删除。");
        Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, sessionId, CancellationToken.None),
                    Is.True, "已删除墓碑必须保留以防会话复活。");
        Assert.That((await SessionStorePlacementStore.GetAsync(store, sessionId, CancellationToken.None)).State,
                    Is.EqualTo(SessionProjectAssignmentState.PendingInitialization),
                    "续作必须补齐归属清理，避免已删除会话复活。");
    }

    [Test]
    public async Task Recovery_WhenWriterStillHeld_KeepsTombstonePendingUntilRetry()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var sessionId = await CommitSessionAsync(store, workspace);
        var operations = new SessionStoreOperations();
        // 直接构造中断现场：墓碑已提交、日志锁仍被占用。墓碑提交后 OpenExistingAsync 会被拒绝，故直接持有 writer 排他锁文件。
        await SessionStoreTombstoneStore.MarkPendingAsync(store, sessionId, CancellationToken.None);

        List<SessionStoreCleanupIssue> failed;
        var lockPath = Path.Combine(store, sessionId + ".lock");
        using (new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            failed = (await operations.RecoverPendingSessionDeletionsAsync(store, CancellationToken.None)).ToList();
            Assert.That(File.Exists(Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix)), Is.True,
                        "日志锁仍被占用时不得删除日志。");
        }

        Assert.That(failed.Select(issue => issue.Area), Does.Contain(SessionStoreCleanupArea.SessionDeletion));
        Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None),
                    Has.Count.EqualTo(1), "恢复入口清理失败时同样不得把墓碑置为已删除。");

        var retry = await operations.RecoverPendingSessionDeletionsAsync(store, CancellationToken.None);

        Assert.That(retry, Is.Empty);
        Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(store, CancellationToken.None), Is.Empty);
        Assert.That(File.Exists(Path.Combine(store, sessionId + SessionStoreWriter.LogFileSuffix)), Is.False);
        Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(store, sessionId, CancellationToken.None),
                    Is.True, "重试完成后保留已删除墓碑以防会话复活。");
        Assert.That(await SessionStoreReader.ListAsync(store, CancellationToken.None), Is.Empty,
                    "已完成删除的会话不得重新出现在列表中。");
    }

    [Test]
    public async Task ProjectDeletion_MigratedStore_ReportsUnassignedSessionIdsToHost()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);

        var project = await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                             CancellationToken.None);
        var first  = await CommitSessionAsync(store, workspace, project.Id);
        var second = await CommitSessionAsync(store, workspace, project.Id);
        var catalog = await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None);
        var deleting = catalog.Projects.Single(item => item.Id == project.Id);

        var gateway = new RecordingDeletionGateway();
        await new SessionStoreOperations().DeleteProjectAsync(store, project.Id, deleting.Revision, gateway,
                                                              CancellationToken.None);

        Assert.That(gateway.UnassignedSessionIds, Is.EquivalentTo(new[] { first, second }),
                    "宿主必须收到实际解绑的会话 ID，才能更新没有打开 runtime 的现存行。");
        Assert.That(gateway.UnassignmentAppliedComplete, Is.True,
                    "解绑已在事务内完成，交给宿主的解绑结果必须按完整报告。");
    }

    [Test]
    public async Task Reconciliation_RemovesAndNeverRewritesTombstonedRow()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var sessionId = await CommitSessionAsync(store, workspace);
        await BuildIndexAsync(store);
        var index = new SessionIndexStore(store);
        Assert.That(await index.GetRowAsync(sessionId, CancellationToken.None), Is.Not.Null);

        await SessionStoreTombstoneStore.MarkPendingAsync(store, sessionId, CancellationToken.None);

        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
        Assert.That(await index.GetRowAsync(sessionId, CancellationToken.None), Is.Null,
                    "对账必须移除墓碑会话的残留索引行。");

        // 再跑一轮也不能把仍在磁盘上的日志重新投影回索引。
        await new SessionIndexReconciler(index).ReconcileAsync(CancellationToken.None);
        Assert.That(await index.GetRowAsync(sessionId, CancellationToken.None), Is.Null);
    }

    [Test]
    public async Task ProjectDeletion_MigratedStore_UnassignsAndClearsOrganizationInOnePass()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);

        var project = await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                             CancellationToken.None);
        var first  = await CommitSessionAsync(store, workspace, project.Id);
        var second = await CommitSessionAsync(store, workspace, project.Id);
        await SessionStorePinStore.SetProjectPinnedAsync(store, project.Id, true, CancellationToken.None);
        await SessionStoreOrganizationStore.SetManualProjectOrderAsync(store, [project.Id], CancellationToken.None);
        var catalog = await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None);
        var deleting = catalog.Projects.Single(item => item.Id == project.Id);

        var gateway = new RecordingDeletionGateway();
        var operations = new SessionStoreOperations();
        await operations.DeleteProjectAsync(store, project.Id, deleting.Revision, gateway, CancellationToken.None);

        Assert.That(gateway.Calls, Is.EqualTo(["marked", "draft", "runtime", "applied", "prepare", "completed"]));
        Assert.That((await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None)).Projects,
                    Is.Empty, "项目必须从业务库移除。");
        foreach (var sessionId in new[] { first, second })
            Assert.That((await SessionStorePlacementStore.GetAsync(store, sessionId, CancellationToken.None)).State,
                        Is.EqualTo(SessionProjectAssignmentState.NoProject),
                        "事务必须把归属改为明确无项目，而不是删除归属行。");
        var organization = await SessionStoreOrganizationStore.LoadAsync(store, CancellationToken.None);
        Assert.That(organization.PinnedProjectIds, Is.Empty);
        Assert.That(organization.ManualProjectOrder, Is.Empty);
        Assert.That(File.Exists(ProjectStore.FilePath(store)), Is.False, "迁移后不得再写旧 projects.json。");
    }

    /// <summary>
    ///     <para>
    ///         事务已提交但宿主应用行投影前失败时，重试仍必须把解绑名单交给宿主：此时归属行已全部为"明确无
    ///         项目"，名单只能来自与解绑同事务落库的记录，否则现存行永远无法校正。
    ///     </para>
    ///     <para>
    ///         When the transaction committed but the host failed before applying row projections, a retry must still
    ///         hand the unassignment roster to the host: the placements are now all explicitly no-project, so the
    ///         roster can only come from the record written in the same transaction as the unassignment, without
    ///         which the surviving rows could never be corrected.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ProjectDeletion_RetryAfterSelectionApplyFailure_StillReportsUnassignedSessionIds()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);

        var project = await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                             CancellationToken.None);
        var first  = await CommitSessionAsync(store, workspace, project.Id);
        var second = await CommitSessionAsync(store, workspace, project.Id);
        var catalog = await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None);
        var deleting = catalog.Projects.Single(item => item.Id == project.Id);

        var operations = new SessionStoreOperations();
        var failing    = new RecordingDeletionGateway { FailOnApply = true };
        var failure = await TestAssert.ThrowsAsync<InvalidOperationException>(
            () => operations.DeleteProjectAsync(store, project.Id, deleting.Revision, failing,
                                                CancellationToken.None));
        Assert.That(failure.Message, Does.Contain("host projection failed"),
                    "夹具必须让失败发生在事务提交之后、行投影应用期间。");
        Assert.That(failing.UnassignedSessionIds, Is.EquivalentTo(new[] { first, second }),
                    "首次运行本身也必须把名单交给宿主。");
        Assert.That(await SessionStorePlacementStore.ListProjectSessionIdsAsync(store, project.Id,
                                                                               CancellationToken.None), Is.Empty,
                    "事务已提交：重试时业务库中该项目已无归属行。");

        var retry = new RecordingDeletionGateway();
        await operations.DeleteProjectAsync(store, project.Id, deleting.Revision, retry, CancellationToken.None);

        Assert.That(retry.UnassignedSessionIds, Is.EquivalentTo(new[] { first, second }),
                    "重试必须重放已提交的解绑名单，否则现存行会一直显示已删除的项目。");
        Assert.That(retry.UnassignmentAppliedComplete, Is.True);
        Assert.That((await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None)).Projects,
                    Is.Empty, "重试必须完成项目移除。");
    }

    /// <summary>
    ///     <para>
    ///         项目删除完成后不得留下解绑名单：该记录只服务于中断后的重试，残留会让后续同 ID 项目携带
    ///         无关的会话校正事实。
    ///     </para>
    ///     <para>
    ///         A completed project deletion must leave no unassignment roster behind: the record exists only for
    ///         retries after an interruption, and a leftover would make a later project with the same id carry
    ///         unrelated row-correction facts.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ProjectDeletion_CompletedRemovesUnassignmentRosterRecord()
    {
        using var temp      = new TestTempDir();
        var       workspace = temp.CreateDirectory("workspace");
        var       store     = temp.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);

        var project = await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, workspace, null,
                                                                             CancellationToken.None);
        var sessionId = await CommitSessionAsync(store, workspace, project.Id);
        var catalog   = await SessionStoreProjectCatalogStore.LoadAsync(store, CancellationToken.None);
        var deleting  = catalog.Projects.Single(item => item.Id == project.Id);

        await new SessionStoreOperations().DeleteProjectAsync(store, project.Id, deleting.Revision,
                                                             new RecordingDeletionGateway(),
                                                             CancellationToken.None);

        var keys = await ReadUnassignmentRosterKeysAsync(store);
        Assert.That(keys, Does.Not.Contain(project.Id), "完成的删除不得把解绑名单留在业务库元数据里。");
        Assert.That(keys, Is.Empty, "除该项目外也不应出现其他名单记录。");
        Assert.That(sessionId, Is.Not.Empty);
    }

    /// <summary>
    ///     <para>读取业务库元数据中所有解绑名单记录的项目 ID，用于断言记录的生命周期。</para>
    ///     <para>Reads the project ids of every unassignment roster record in the business metadata to assert the record's lifetime.</para>
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadUnassignmentRosterKeysAsync(string storeDirectory)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = SessionStoreDatabase.PathFor(storeDirectory),
            Mode       = SqliteOpenMode.ReadWrite,
            Pooling    = false
        };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = $"SELECT key FROM {SessionStoreDatabase.MetaTableName} WHERE key LIKE 'project_unassigned:%';";
        await using var reader = await command.ExecuteReaderAsync();
        var keys = new List<string>();
        while (await reader.ReadAsync()) keys.Add(reader.GetString(0)["project_unassigned:".Length..]);
        return keys;
    }

    /// <summary>
    ///     <para>记录项目删除各阶段回调顺序的宿主接缝；不执行界面动作。</para>
    ///     <para>The host seam recording project-deletion callback order without performing UI work.</para>
    /// </summary>
    private sealed class RecordingDeletionGateway : ISessionProjectDeletionGateway
    {
        /// <summary>
        ///     <para>true 表示在应用行投影的阶段抛错，模拟事务提交后宿主失败。</para>
        ///     <para>True makes the row-projection stage throw, simulating a host failure after the transaction committed.</para>
        /// </summary>
        public bool FailOnApply { get; init; }

        public List<string> Calls { get; } = [];

        /// <summary>
        ///     <para>宿主收到的实际解绑会话 ID；用于证明事务内解绑事实被带给宿主。</para>
        ///     <para>The ids the host was told were actually unassigned, proving the transactional facts reach the host.</para>
        /// </summary>
        public IReadOnlyList<string> UnassignedSessionIds { get; private set; } = [];

        /// <summary>
        ///     <para>宿主收到的解绑结果是否被报告为完整。</para>
        ///     <para>Whether the unassignment result handed to the host reported itself complete.</para>
        /// </summary>
        public bool UnassignmentAppliedComplete { get; private set; }

        public Task DeletionMarkedAsync(Project deleting, CancellationToken cancellationToken)
        {
            Calls.Add("marked");
            return Task.CompletedTask;
        }

        public Task UnbindDraftPagesAsync(string storeDirectory, string projectId, CancellationToken cancellationToken)
        {
            Calls.Add("draft");
            return Task.CompletedTask;
        }

        public Task UnbindOpenRuntimeSessionsAsync(string storeDirectory, string projectId,
                                                   CancellationToken cancellationToken)
        {
            Calls.Add("runtime");
            return Task.CompletedTask;
        }

        public Task UnassignmentAppliedAsync(SessionProjectUnassignmentResult result,
                                             CancellationToken cancellationToken)
        {
            Calls.Add("applied");
            UnassignedSessionIds = result.Outcomes
                                        .Where(outcome => outcome.Status == SessionProjectUnassignmentStatus.Unassigned)
                                        .Select(outcome => outcome.SessionId)
                                        .ToArray();
            UnassignmentAppliedComplete = result.IsComplete;
            if (FailOnApply) throw new InvalidOperationException("host projection failed");
            return Task.CompletedTask;
        }

        public Task PrepareCompletionAsync(string storeDirectory, string projectId, CancellationToken cancellationToken)
        {
            Calls.Add("prepare");
            return Task.CompletedTask;
        }

        public Task CompletedAsync(Project deleted, CancellationToken cancellationToken)
        {
            Calls.Add("completed");
            return Task.CompletedTask;
        }
    }
}
