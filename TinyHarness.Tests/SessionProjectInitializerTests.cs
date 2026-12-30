using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public class SessionProjectInitializerTests
{
    private static string OrderedId(char suffix) => "0000000000000000000000000000000" + suffix;

    private static async Task<string> SeedSessionAsync(
        V3TestSessionStore store, string workspaceRoot, string? sessionId = null)
    {
        var id = (sessionId ?? Guid.NewGuid().ToString("N")).ToLowerInvariant();
        await using var connection = await store.OpenConnectionAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session (
                session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
            ) VALUES ($sid, $root, 'test-model', 1000, 1000, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", id);
        cmd.Parameters.AddWithValue("$root", workspaceRoot);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task SeedTombstoneAsync(V3TestSessionStore store, string sessionId)
    {
        await using var connection = await store.OpenConnectionAsync();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO session_tombstone (session_id, state, requested_utc, updated_utc)
            VALUES ($sid, 'pending', 1000, 1000);
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId.ToLowerInvariant());
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<SessionStorePlacement> PlacementAsync(V3TestSessionStore store, string sessionId)
    {
        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, CancellationToken.None);
        return await SessionStoreRuntimeOrganization.GetPlacementAsync(runtime.Database, sessionId,
                                                                       CancellationToken.None);
    }

    [Test]
    public async Task SameRootSessions_BindToOneProject()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var ids = new List<string>();
        for (var i = 0; i < 3; i++) ids.Add(await SeedSessionAsync(store, workspace.Root));

        var result = await SessionProjectInitializer.InitializeAsync(store.Root);

        Assert.That(result.Cancelled, Is.False);
        Assert.That(result.HasMore, Is.False);
        Assert.That(result.Outcomes.Count, Is.EqualTo(3));
        Assert.That(result.Outcomes.All(outcome => outcome.Status == SessionProjectBindingStatus.Bound), Is.True);
        var projectIds = result.Outcomes.Select(outcome => outcome.ProjectId).ToHashSet();
        Assert.That(projectIds.Count, Is.EqualTo(1));
        Assert.That(result.Projects.Count, Is.EqualTo(1));
        Assert.That(ProjectRoots.AreEqual(result.Projects.Single().PrimaryRoot, workspace.Root), Is.True);

        foreach (var id in ids)
        {
            var placement = await PlacementAsync(store, id);
            Assert.That(placement.State, Is.EqualTo(SessionProjectAssignmentState.Project));
            Assert.That(placement.ProjectId, Is.EqualTo(projectIds.Single()));
        }
    }

    [Test]
    [Platform("Win")]
    public async Task EquivalentRootCasing_UsesOneProjectGroup()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        await SeedSessionAsync(store, workspace.Root.ToLowerInvariant());
        await SeedSessionAsync(store, workspace.Root.ToUpperInvariant());

        var result = await SessionProjectInitializer.InitializeAsync(store.Root);

        Assert.That(result.Outcomes.All(outcome => outcome.Status == SessionProjectBindingStatus.Bound), Is.True);
        Assert.That(result.Projects.Count, Is.EqualTo(1));
        Assert.That(result.Outcomes.Select(outcome => outcome.ProjectId).Distinct().Count(), Is.EqualTo(1));
    }

    [Test]
    public async Task Rerun_IsIdempotent_AndReportsNoUnplacedSessions()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        for (var i = 0; i < 2; i++) await SeedSessionAsync(store, workspace.Root);

        var first = await SessionProjectInitializer.InitializeAsync(store.Root);
        Assert.That(first.Outcomes.All(outcome => outcome.Status == SessionProjectBindingStatus.Bound), Is.True);

        var second = await SessionProjectInitializer.InitializeAsync(store.Root);
        Assert.That(second.Outcomes, Is.Empty);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.Projects, Is.Empty);
    }

    [Test]
    public async Task DifferentRoots_DoNotMerge_AndMissingDirectoryStillBinds()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var missingRoot     = Path.Combine(workspace.Root, "not-created");
        var first           = await SeedSessionAsync(store, workspace.Root);
        var second          = await SeedSessionAsync(store, missingRoot);

        var result = await SessionProjectInitializer.InitializeAsync(store.Root);

        Assert.That(result.Outcomes, Has.Count.EqualTo(2));
        Assert.That(result.Projects, Has.Count.EqualTo(2));
        var firstPlacement  = await PlacementAsync(store, first);
        var secondPlacement = await PlacementAsync(store, second);
        Assert.That(firstPlacement.ProjectId, Is.Not.EqualTo(secondPlacement.ProjectId));
    }

    [Test]
    public async Task RelativeAndBlankSavedRoots_FailTheirItems_OthersContinue()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var relative = await SeedSessionAsync(store, "relative/root", OrderedId('1'));
        var blank    = await SeedSessionAsync(store, "   ", OrderedId('2'));
        var valid    = await SeedSessionAsync(store, workspace.Root, OrderedId('3'));

        var result = await SessionProjectInitializer.InitializeAsync(store.Root);

        Assert.That(result.Outcomes.Single(o => o.SessionId == relative).Status,
                    Is.EqualTo(SessionProjectBindingStatus.Failed));
        Assert.That(result.Outcomes.Single(o => o.SessionId == blank).Status,
                    Is.EqualTo(SessionProjectBindingStatus.Failed));
        Assert.That(result.Outcomes.Single(o => o.SessionId == valid).Status,
                    Is.EqualTo(SessionProjectBindingStatus.Bound));
        Assert.That((await PlacementAsync(store, relative)).State,
                    Is.EqualTo(SessionProjectAssignmentState.PendingInitialization));
    }

    [Test]
    public async Task TombstonedAndExplicitNoProjectSessions_AreNotRebound()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var tombstoned = await SeedSessionAsync(store, workspace.Root, OrderedId('1'));
        var noProject  = await SeedSessionAsync(store, workspace.Root, OrderedId('2'));
        await SeedTombstoneAsync(store, tombstoned);
        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, CancellationToken.None);
        await SessionStoreRuntimeOrganization.SetPlacementAsync(runtime.Database, noProject, null,
                                                                CancellationToken.None);

        var result = await SessionProjectInitializer.InitializeAsync(store.Root);

        Assert.That(result.Outcomes, Is.Empty);
        Assert.That((await PlacementAsync(store, tombstoned)).State,
                    Is.EqualTo(SessionProjectAssignmentState.PendingInitialization));
        Assert.That((await PlacementAsync(store, noProject)).State,
                    Is.EqualTo(SessionProjectAssignmentState.NoProject));
    }

    [Test]
    public async Task BoundedBatch_CursorWalksAllSessions_ThenHeadRerunIsIdempotent()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        foreach (var suffix in new[] { '1', '2', '3' })
            await SeedSessionAsync(store, workspace.Root, OrderedId(suffix));

        var first = await SessionProjectInitializer.InitializeAsync(store.Root, maxSessions : 1);
        Assert.That(first.Outcomes, Has.Count.EqualTo(1));
        Assert.That(first.HasMore, Is.True);
        Assert.That(first.NextCursor, Is.EqualTo(OrderedId('1')));

        var second = await SessionProjectInitializer.InitializeAsync(store.Root, first.NextCursor, 1);
        Assert.That(second.Outcomes.Single().SessionId, Is.EqualTo(OrderedId('2')));
        Assert.That(second.HasMore, Is.True);

        var third = await SessionProjectInitializer.InitializeAsync(store.Root, second.NextCursor, 1);
        Assert.That(third.Outcomes.Single().SessionId, Is.EqualTo(OrderedId('3')));
        Assert.That(third.HasMore, Is.False);

        var headRerun = await SessionProjectInitializer.InitializeAsync(store.Root);
        Assert.That(headRerun.Outcomes, Is.Empty);
    }

    [Test]
    public async Task CancelledRun_ReturnsCancelledWithCursor_AndRerunCompletes()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        await SeedSessionAsync(store, workspace.Root, OrderedId('1'));
        await SeedSessionAsync(store, workspace.Root, OrderedId('2'));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var cancelled = await SessionProjectInitializer.InitializeAsync(store.Root,
                                                                        cancellationToken : cts.Token);
        Assert.That(cancelled.Cancelled, Is.True);
        Assert.That(cancelled.Outcomes, Is.Empty);
        Assert.That(cancelled.HasMore, Is.True);

        var rerun = await SessionProjectInitializer.InitializeAsync(store.Root);
        Assert.That(rerun.Outcomes, Has.Count.EqualTo(2));
        Assert.That(rerun.Outcomes.All(outcome => outcome.Status == SessionProjectBindingStatus.Bound), Is.True);
    }

    [Test]
    public async Task UnmigratedStore_IsRefusedWithoutCreatingAnyArtifact()
    {
        using var dir = new TestTempDir();
        var before = Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories);

        await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionProjectInitializer.InitializeAsync(dir.Root));

        Assert.That(Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories), Is.EqualTo(before));
    }

    [Test]
    public async Task S8ReadOnlyStore_IsRefusedBeforeAnyProjectOrPlacementWrite()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        await SeedSessionAsync(store, workspace.Root);
        // 引入旧根文件触发 S8 漂移，使运行时按真只读打开。
        File.WriteAllText(Path.Combine(store.Root, "sidebar-preferences.json"), "{}");

        var error = await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionProjectInitializer.InitializeAsync(store.Root));

        Assert.That(error.Category, Is.EqualTo(SessionContentErrorCategory.ReadOnly));
        await using var connection = await store.OpenConnectionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT (SELECT COUNT(*) FROM project), (SELECT COUNT(*) FROM session_placement);";
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt32(0), Is.Zero, "S8 拒绝前不得创建项目。");
        Assert.That(reader.GetInt32(1), Is.Zero, "S8 拒绝前不得写入归属。");
    }

    [Test]
    public async Task S9Store_IsRefusedWithoutCreatingProjectOrPlacement()
    {
        using var dir = new TestTempDir();
        File.WriteAllText(Path.Combine(dir.Root, "unrecognized.bin"), "blocked");
        var before = Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories);

        await TestAssert.ThrowsAsync<SessionContentStoreException>(() =>
            SessionProjectInitializer.InitializeAsync(dir.Root));

        Assert.That(Directory.GetFiles(dir.Root, "*", SearchOption.AllDirectories), Is.EqualTo(before));
    }

    [Test]
    public async Task InitializeSessions_BindsOnlyListedUnplacedSessions()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var listed   = await SeedSessionAsync(store, workspace.Root, OrderedId('1'));
        var unlisted = await SeedSessionAsync(store, workspace.Root, OrderedId('2'));

        var result = await SessionProjectInitializer.InitializeSessionsAsync(store.Root, [listed]);

        Assert.That(result.Outcomes.Single().SessionId, Is.EqualTo(listed));
        Assert.That(result.Outcomes.Single().Status, Is.EqualTo(SessionProjectBindingStatus.Bound));
        Assert.That((await PlacementAsync(store, unlisted)).State,
                    Is.EqualTo(SessionProjectAssignmentState.PendingInitialization));
    }

    [Test]
    public async Task InitializeSessions_KeepsExistingBindingsAndNoProject()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        var bound     = await SeedSessionAsync(store, workspace.Root, OrderedId('1'));
        var noProject = await SeedSessionAsync(store, workspace.Root, OrderedId('2'));
        var pending   = await SeedSessionAsync(store, workspace.Root, OrderedId('3'));
        var runtime = await SessionStoreRuntime.OpenExistingAsync(store.Root, CancellationToken.None);
        var project = await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(runtime.Database,
                                                                                   workspace.Root, null,
                                                                                   CancellationToken.None);
        await SessionStoreRuntimeOrganization.TryInitializeProjectPlacementAsync(runtime.Database, bound,
                                                                                 project.Id, CancellationToken.None);
        await SessionStoreRuntimeOrganization.SetPlacementAsync(runtime.Database, noProject, null,
                                                                CancellationToken.None);

        var result = await SessionProjectInitializer.InitializeSessionsAsync(store.Root, [bound, noProject, pending]);

        Assert.That(result.Outcomes.Single(o => o.SessionId == bound).Status,
                    Is.EqualTo(SessionProjectBindingStatus.AlreadyBound));
        Assert.That(result.Outcomes.Single(o => o.SessionId == noProject).Status,
                    Is.EqualTo(SessionProjectBindingStatus.NoProject));
        Assert.That(result.Outcomes.Single(o => o.SessionId == pending).Status,
                    Is.EqualTo(SessionProjectBindingStatus.Bound));
        Assert.That(result.Projects, Has.Count.EqualTo(1), "只对确有未归属候选的执行根创建或复用项目。");
        Assert.That(result.Projects.Single().ProjectId,
                    Is.EqualTo(result.Outcomes.Single(o => o.SessionId == pending).ProjectId));
    }

    [Test]
    public async Task InitializeSessions_EmptySetIsNoOpAndInvalidIdThrows()
    {
        using var store = await V3TestSessionStore.CreateAsync();
        var empty = await SessionProjectInitializer.InitializeSessionsAsync(store.Root, []);
        Assert.That(empty.Outcomes, Is.Empty);
        Assert.That(empty.Projects, Is.Empty);

        await TestAssert.ThrowsAsync<ArgumentException>(() =>
            SessionProjectInitializer.InitializeSessionsAsync(store.Root, ["bad"]));
    }

    [Test]
    public async Task ConcurrentInitializations_KeepStoreStateConsistent()
    {
        using var store     = await V3TestSessionStore.CreateAsync();
        using var workspace = new TestTempDir();
        await SeedSessionAsync(store, workspace.Root, OrderedId('1'));
        await SeedSessionAsync(store, workspace.Root, OrderedId('2'));

        var first  = SessionProjectInitializer.InitializeAsync(store.Root);
        var second = SessionProjectInitializer.InitializeAsync(store.Root);
        await Task.WhenAll(first, second);

        var placement1 = await PlacementAsync(store, OrderedId('1'));
        var placement2 = await PlacementAsync(store, OrderedId('2'));
        Assert.That(placement1.State, Is.EqualTo(SessionProjectAssignmentState.Project));
        Assert.That(placement2.State, Is.EqualTo(SessionProjectAssignmentState.Project));
        Assert.That(placement1.ProjectId, Is.EqualTo(placement2.ProjectId));
    }
}
