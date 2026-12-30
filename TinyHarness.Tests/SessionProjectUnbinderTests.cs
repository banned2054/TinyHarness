using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

public class SessionProjectUnbinderTests
{
    private static string NewId() => Guid.NewGuid().ToString("N");

    private static async Task CreateMigratedStoreAsync(string storeDirectory)
    {
        var database = new SessionStoreDatabase(storeDirectory);
        await database.InitializeAsync(CancellationToken.None);
        var migrationId = NewId();
        string? identity;
        await using (var connection = await database.OpenExistingForInternalUseAsync(CancellationToken.None))
        {
            identity = await SessionStoreDatabase.ReadStoreIdentityAsync(connection, CancellationToken.None);
            await SessionStoreDatabase.WriteMetaValueAsync(connection, null, "migration_id", migrationId,
                                                           CancellationToken.None);
        }

        var now    = DateTimeOffset.UtcNow;
        var marker = SessionStoreMigrationMarker.Start(migrationId, now)
                                                 .WithStoreIdentity(identity ?? throw new InvalidOperationException(
                                                                                     "The test database has no identity."),
                                                                    now)
                                                 .WithBatchSwitched(SessionStoreMigrationBatch.OrganizationState,
                                                                    "org-fingerprint", now)
                                                 .WithBatchSwitched(SessionStoreMigrationBatch.ProjectCatalog,
                                                                    "projects-fingerprint", now)
                                                 .WithBatchSwitched(SessionStoreMigrationBatch.SessionPlacement,
                                                                    "placement-fingerprint", now);
        await SessionStoreMigration.WriteMarkerAsync(storeDirectory, marker, CancellationToken.None);
    }

    /// <summary>
    ///     <para>业务库解绑只改目标项目归属，其他项目与重试幂等性保持不变。</para>
    ///     <para>Business-database unassignment changes only the target project's placements and stays idempotent on retry.</para>
    /// </summary>
    [Test]
    public async Task MigratedStore_UnassignsOnlyTargetProjectAndRetryIsIdempotent()
    {
        using var dir = new TestTempDir();
        var store = dir.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var targetProject = (await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, dir.Root, null,
                                                                                   CancellationToken.None)).Id;
        var otherProject = (await SessionStoreProjectCatalogStore.GetOrCreateAsync(
                               store, Path.Combine(dir.Root, "other"), null, CancellationToken.None)).Id;
        var target = NewId();
        var other  = NewId();
        await SessionStorePlacementStore.SetProjectAsync(store, target, targetProject, CancellationToken.None);
        await SessionStorePlacementStore.SetProjectAsync(store, other, otherProject, CancellationToken.None);

        var result = await SessionProjectUnbinder.UnassignAsync(store, targetProject);

        Assert.That(result.IsComplete, Is.True);
        Assert.That(result.Outcomes.Select(outcome => outcome.SessionId), Is.EquivalentTo(new[] { target }));
        Assert.That((await SessionStorePlacementStore.GetAsync(store, target, CancellationToken.None)).State,
                    Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That((await SessionStorePlacementStore.GetAsync(store, other, CancellationToken.None)).ProjectId,
                    Is.EqualTo(otherProject));

        var retry = await SessionProjectUnbinder.UnassignAsync(store, targetProject);
        Assert.That(retry.IsComplete, Is.True);
        Assert.That(retry.Outcomes, Is.Empty);
        Assert.That((await SessionStorePlacementStore.GetAsync(store, other, CancellationToken.None)).ProjectId,
                    Is.EqualTo(otherProject));
    }

    /// <summary>
    ///     <para>未迁移目录在产生任何文件之前被拒绝。</para>
    ///     <para>An unmigrated directory is refused before any file is created.</para>
    /// </summary>
    [Test]
    public async Task UnmigratedStore_IsRejectedWithoutSideEffects()
    {
        using var dir = new TestTempDir();
        var before = Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories);

        await TestAssert.ThrowsAsync<SessionStoreMigrationException>(() =>
            SessionProjectUnbinder.UnassignAsync(dir.Root, NewId()));

        Assert.That(Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories), Is.EqualTo(before));
    }

    /// <summary>
    ///     <para>目标会话的旧日志锁被持有时不阻塞业务库解绑，也不会覆盖解绑结果。</para>
    ///     <para>A held legacy session lock on the target session does not block or overwrite business-database unassignment.</para>
    /// </summary>
    [Test]
    public async Task HeldTargetWriter_DoesNotBlockBusinessUnassignment()
    {
        using var dir = new TestTempDir();
        var store = dir.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var projectId = (await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, dir.Root, null,
                                                                               CancellationToken.None)).Id;
        var session   = new ChatSession(NewId(), dir.Root,
                                        new SessionModelIdentity("offline", "https://offline.invalid/v1",
                                                                 ChatApiKind.ChatCompletions),
                                        null, projectId, SessionProjectAssignmentState.Project);
        using var writer = new LegacyJsonlFixture(store, session.Id);
        await writer.CommitAsync(session, new ConversationContext(), CancellationToken.None);
        using var heldLock = new FileStream(Path.Combine(store, session.Id + ".lock"), FileMode.OpenOrCreate,
                                            FileAccess.ReadWrite, FileShare.None);
        await SessionStorePlacementStore.SetProjectAsync(store, session.Id, projectId, CancellationToken.None);

        var result = await SessionProjectUnbinder.UnassignAsync(store, projectId);

        Assert.That(result.IsComplete, Is.True);
        Assert.That(result.Outcomes.Single().SessionId, Is.EqualTo(session.Id));
        Assert.That((await SessionStorePlacementStore.GetAsync(store, session.Id, CancellationToken.None)).State,
                    Is.EqualTo(SessionProjectAssignmentState.NoProject));
    }

    /// <summary>
    ///     <para>预先取消时按取消原样传播且不改动归属。</para>
    ///     <para>A pre-cancelled request propagates cancellation without modifying placements.</para>
    /// </summary>
    [Test]
    public async Task CancelledRequest_DoesNotModifyPlacement()
    {
        using var dir = new TestTempDir();
        var store = dir.CreateDirectory("sessions");
        await CreateMigratedStoreAsync(store);
        var projectId = (await SessionStoreProjectCatalogStore.GetOrCreateAsync(store, dir.Root, null,
                                                                               CancellationToken.None)).Id;
        var sessionId = NewId();
        await SessionStorePlacementStore.SetProjectAsync(store, sessionId, projectId, CancellationToken.None);
        using var source = new CancellationTokenSource();
        source.Cancel();

        try
        {
            await SessionProjectUnbinder.UnassignAsync(store, projectId, source.Token);
            Assert.Fail("预先取消必须中止解绑。");
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }

        Assert.That((await SessionStorePlacementStore.GetAsync(store, sessionId, CancellationToken.None)).ProjectId,
                    Is.EqualTo(projectId));
    }
}
