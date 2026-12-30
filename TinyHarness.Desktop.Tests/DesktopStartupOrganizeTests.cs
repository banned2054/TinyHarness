using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopStartupOrganizeTests
{
    [Test]
    public async Task ExplicitV3OrganizationAcrossBatchesAndRestartsStaysIdempotent()
    {
        var fixture = await Fixture.CreateAsync();
        var db = await DesktopSessionHistory.DatabaseAsync(fixture.Store);
        await using (var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        using (var tx = connection.BeginTransaction())
        {
            for (var index = 0; index < 101; index++)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO session (
                        session_id, workspace_root, initial_model_id, created_utc, updated_utc, last_activity_utc
                    ) VALUES ($sid, $root, 'offline', 1000, 1000, 1000);
                    """;
                cmd.Parameters.AddWithValue("$sid", Guid.NewGuid().ToString("N"));
                cmd.Parameters.AddWithValue("$root", fixture.First);
                await cmd.ExecuteNonQueryAsync();
            }
            tx.Commit();
        }

        var first = await SessionProjectInitializer.InitializeAsync(fixture.Store, null, 100);
        Assert.That(first.HasMore, Is.True);
        Assert.That(first.Outcomes.Count, Is.EqualTo(100));
        var second = await SessionProjectInitializer.InitializeAsync(fixture.Store, first.NextCursor, 100);
        Assert.That(second.HasMore, Is.False);
        Assert.That(second.Outcomes, Has.Count.EqualTo(1));

        await using (var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*), COUNT(DISTINCT project_id) FROM session_placement WHERE project_id IS NOT NULL;";
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.That(await reader.ReadAsync(), Is.True);
            Assert.That(reader.GetInt32(0), Is.EqualTo(101));
            Assert.That(reader.GetInt32(1), Is.EqualTo(1), "同目录 v3 会话必须复用同一个项目。");
        }

        Assert.That((await SessionStoreRuntimeOrganization.LoadProjectsAsync(db, CancellationToken.None)).Projects,
                    Has.Count.EqualTo(1));
        var third = await SessionProjectInitializer.InitializeAsync(fixture.Store);
        Assert.That(third.Outcomes, Is.Empty);
        Assert.That(third.Projects, Is.Empty);
        Assert.That(Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix), Is.Empty);
        Assert.That(File.Exists(ProjectStore.FilePath(fixture.Store)), Is.False);
        Assert.That(fixture.Models, Is.Zero);
        Assert.That(fixture.Credentials.Reads, Is.Zero);
    }

    [Test]
    public async Task StartupOnMissingStoreCreatesNoCatalogOrLogsAndKeepsBlankPageOutOfSidebar()
    {
        var             fixture = await Fixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.StartAsync();
        Assert.That(File.Exists(ProjectStore.FilePath(fixture.Store)), Is.False, "空 store 不得生成项目目录册。");
        if (Directory.Exists(fixture.Store))
            Assert.That(Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix), Is.Empty);
        Assert.That(model.Projects, Is.Empty);
        Assert.That(model.SidebarRows, Is.Empty, "空白新对话页不出现在侧栏投影中。");
        Assert.That(model.SelectedSession, Is.Not.Null.And.Property(nameof(SessionViewModel.Id)).Null);
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    [Test]
    public async Task DraftTypingAndBlankPageSelectionSurviveTheRoundAndRefresh()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await SeedProjectAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             startup = model.StartAsync();
        model.SelectedSession!.Draft = "typed during scan";
        var blank = model.SelectedSession;
        await startup;
        Assert.That(model.SelectedSession, Is.SameAs(blank), "整理与统一加载不得抢空白页选中。");
        Assert.That(model.SelectedSession.Draft, Is.EqualTo("typed during scan"));
        Assert.That(model.SelectedSession.Id, Is.Null);
        var entries = await MainWindowViewModel.ReadContentRowsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), 100, default);
        Assert.That(entries.All(entry => entry.Summary!.ProjectId is not null), Is.True);

        await model.RefreshAsync();
        Assert.That(model.SelectedSession, Is.SameAs(blank), "刷新不得抢空白页选中。");
        Assert.That(model.SelectedSession.Draft, Is.EqualTo("typed during scan"));
        Assert.That(model.SelectedSession.Id, Is.Null);
    }

    [Test]
    public async Task SendingDuringTheRoundPreservesNoProjectWhileLegacySessionsAreBound()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
            await SeedProjectAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        var             startup = model.StartAsync();
        model.SelectedSession!.Draft = "send during scan";
        await model.SelectedSession.SendAsync();
        await model.SelectedSession.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(model.SelectedSession.Id, Is.Not.Null);
        await startup;
        var page = model.SelectedSession;
        Assert.That(page.ProjectId, Is.Null);
        Assert.That(page.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        var entries = await MainWindowViewModel.ReadContentRowsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), 100, default);
        Assert.That(entries.Single(entry => entry.Summary!.Id == page.Id).Summary!.ProjectAssignmentState,
                    Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(entries.Where(entry => entry.Summary!.Id != page.Id)
                           .All(entry => entry.Summary!.ProjectId is not null), Is.True);
        Assert.That(entries, Has.Count.EqualTo(102));
        Assert.That(fixture.Models, Is.GreaterThan(0));
    }

    [Test]
    public async Task UnboundLegacyRowsKeepDirectoryGroupsAndBlankPageStaysOutOfSidebar()
    {
        var             fixture = await Fixture.CreateAsync();
        var id = await SeedUnboundAsync(fixture.Store, fixture.First);
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        var blank = model.SelectedSession!;
        Assert.That(blank.Id, Is.Null, "启动后选中空白新对话页。");
        var legacy = model.Sessions.Single(session => session.Id == id);
        var group  = model.Projects.Single(item => item.Key      == PendingKey(fixture.Store, fixture.First));
        Assert.That(model.Projects.Count, Is.EqualTo(1), "只有旧日志目录分组，空白页不产生草稿分组。");
        var category = model.SidebarRows.OfType<SidebarCategoryViewModel>().Single();
        Assert.That(category.Key, Is.EqualTo("projects"));
        Assert.That(model.SidebarRows, Is.EqualTo(new object[] { category, group, legacy }),
                    "项目分类只含旧日志目录分组及其正式行，空白新对话页不出现。");
        Assert.That(group.Sessions, Does.Contain(legacy));
        Assert.That(group.Name, Is.EqualTo(legacy.WorkspaceLabel), "旧日志未整理前只按目录展示，不叫待初始化。");
        Assert.That(group.CanEdit, Is.False);
        Assert.That(model.Projects.Any(item => item.Name is not null && item.Name.Contains("待初始化")), Is.False);

        model.SelectedSession = legacy;
        await legacy.EnsureHistoryLoadedAsync();
        Assert.That((await DesktopSessionHistory.ReadAsync(fixture.Store, id, default)).ProjectId, Is.Null);
        Assert.That(legacy.ProjectId, Is.Null);
        Assert.That(model.OrganizeNotice, Is.Empty);
    }

    private static async Task<string> SeedUnboundAsync(string store, string root)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), root, Fixture.Identity);
        await DesktopSessionHistory.CommitAsync(store, session);
        return session.Id;
    }

    private static async Task<string> SeedProjectAsync(string store, string root)
    {
        var db = await DesktopSessionHistory.DatabaseAsync(store);
        var project = await TinyHarness.Core.Services.Persistence.ContentStore.SessionStoreRuntimeOrganization
            .GetOrCreateProjectAsync(db, root, null, default);
        return await SidebarProjectFixture.WriteSessionAsync(store, root, project.Id, "startup", "input", default);
    }

    [Test]
    public async Task SameProjectKeepsAllMembersAndSidebarRowsAfterOrganize()
    {
        var fixture = await Fixture.CreateAsync();
        // 交错提交制造可区分的活动时间：A1(t1) < B1(t2) < B2(t3) < A2(t4)，正确的组序为 First 在 Second 前；
        // 丢失成员的错误实现只剩各组最旧成员（t1、t2），组序会翻转为 Second 在前。
        var a1      = await SeedProjectAsync(fixture.Store, fixture.First);
        await Task.Delay(20);
        var b1 = await SeedProjectAsync(fixture.Store, fixture.Second);
        await Task.Delay(20);
        var b2 = await SeedProjectAsync(fixture.Store, fixture.Second);
        await Task.Delay(20);
        var             a2    = await SeedProjectAsync(fixture.Store, fixture.First);
        await using var model = fixture.Window();
        await model.StartAsync();

        SessionViewModel ById(string id) => model.Sessions.Single(session => session.Id == id);
        model.SelectRecentProjectOrderCommand.Execute(null);
        Assert.That(model.IsManualProjectOrder, Is.False);
        var first  = model.Projects.Single(group => ProjectRoots.AreEqual(group.Root, fixture.First));
        var second = model.Projects.Single(group => ProjectRoots.AreEqual(group.Root, fixture.Second));
        Assert.That(first.Sessions.Select(session => session.Id), Is.EqualTo(new[] { a2, a1 }),
                    "同项目多个会话必须全部保留并按活动时间降序。");
        Assert.That(second.Sessions.Select(session => session.Id), Is.EqualTo(new[] { b2, b1 }));
        // First 的最近活动 t4 晚于 Second 的 t3；空白新对话页没有分组，也不参与排序。
        Assert.That(model.Projects, Is.EqualTo(new object[] { first, second }),
                    "项目组必须按成员最近对话活动排序。");
        var category = model.SidebarRows.OfType<SidebarCategoryViewModel>().Single();
        Assert.That(category.Key, Is.EqualTo("projects"));
        Assert.That(model.SidebarRows,
                    Is.EqualTo(new object[] { category, first, ById(a2), ById(a1), second, ById(b2), ById(b1) }),
                    "铺平侧栏行必须与分组投影一致：组头在前、成员随后且顺序稳定。");

        // 项目「+」把空白页切到该项目并保留输入，但不产生草稿侧栏行。
        model.SelectedSession!.Draft = "typed before retarget";
        await model.NewProjectSessionAsync(first);
        var blank = model.SelectedSession!;
        Assert.That(model.Sessions, Does.Not.Contain(blank), "空白页不属于正式会话集合。");
        Assert.That(blank.ProjectId, Is.EqualTo(first.Project!.Id));
        Assert.That(blank.Draft, Is.EqualTo("typed before retarget"));
        Assert.That(first.Sessions.Select(session => session.Id), Is.EqualTo(new[] { a2, a1 }),
                    "空白页切换项目不得在分组中新增草稿成员。");
        Assert.That(model.SidebarRows,
                    Is.EqualTo(new object[] { category, first, ById(a2), ById(a1), second, ById(b2), ById(b1) }),
                    "侧栏行不因空白页切换目标而改变。");
    }

    [Test]
    public async Task ProjectGroupsKeepInstanceAndExpansionAcrossReload()
    {
        var fixture = await Fixture.CreateAsync();
        var id1     = await SeedProjectAsync(fixture.Store, fixture.First);
        await Task.Delay(20);
        var             id2   = await SeedProjectAsync(fixture.Store, fixture.First);
        await using var model = fixture.Window();
        await model.StartAsync();

        var group = model.Projects.Single(item => item.CanEdit);
        model.ToggleProjectCommand.Execute(group);
        Assert.That(group.IsExpanded, Is.False);

        await model.InitializeAsync();

        Assert.That(model.Projects.Single(item => item.Key == group.Key), Is.SameAs(group),
                    "重建必须复用原分组对象。");
        Assert.That(group.IsExpanded, Is.False, "重建不得重置展开状态。");
        Assert.That(group.Sessions.Select(session => session.Id).OrderBy(id => id, StringComparer.Ordinal),
                    Is.EqualTo(new[] { id1, id2 }.OrderBy(id => id, StringComparer.Ordinal)),
                    "重建后同项目成员必须完整。");
    }

    [Test]
    public async Task StartupRoundRefusesToWriteWhenStoreSitsInsideSandboxAdditionalWriteRoot()
    {
        var fixture = await Fixture.CreateAsync();
        // 沙箱启用且整个 fixture 根（含 store）是额外写根：store 不在任何日志的 WorkspaceRoot 内，
        // Core 的逐日志校验发现不了，必须由 Desktop 在写入前拒绝。
        var root    = Path.GetDirectoryName(fixture.Store)!;
        var user    = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with
        {
            Settings = (user.Settings ?? new UserConfigSettings()) with
            {
                WindowsSandbox = new WindowsSandboxSettings { Enabled = true, AdditionalWriteRoots = [root] }
            }
        }, CancellationToken.None);
        var id     = await CommitLegacySessionAsync(fixture.Store, fixture.First);
        var before = SnapshotStore(fixture.Store);

        await using var model = fixture.Window();
        var error = await Assert.ThrowsAsync<SessionStoreException>(() => model.InitializeProjectsAsync());

        Assert.That(SnapshotStore(fixture.Store), Is.EqualTo(before),
                    "保护拒绝前后目录内文件集与字节必须完全不变：不得创建目录册、锁或追加日志。");
        Assert.That(error!.Message, Does.Contain("lies inside"));
        var entries = await SessionStoreReader.ListAsync(fixture.Store, CancellationToken.None);
        Assert.That(entries.Single().Session!.ProjectId, Is.Null, "整理不得追加归属。");
    }

    /// <summary>
    ///     <para>未归属旧日志的侧栏分组键：长度前缀分隔 store 与执行目录，与 MainWindowViewModel 的构造一致。</para>
    ///     <para>Group key for unbound legacy rows: a length prefix separates store and root, matching MainWindowViewModel.</para>
    /// </summary>
    private static string PendingKey(string store, string root)
    {
        var normalizedStore = ProjectRoots.Normalize(store);
        return "pending:" + normalizedStore.Length + ":" + normalizedStore + ProjectRoots.Normalize(root);
    }

    /// <summary>
    ///     <para>记录目录内全部文件的相对文件名与字节，用于断言拒绝整理前后完全无写入。</para>
    ///     <para>Records every file's name and bytes under the store to assert zero writes across a refused round.</para>
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, byte[]>> SnapshotStore(string store) =>
        Directory.GetFiles(store, "*", SearchOption.AllDirectories)
                 .OrderBy(path => path, StringComparer.Ordinal)
                 .Select(path => new KeyValuePair<string, byte[]>(Path.GetFileName(path), File.ReadAllBytes(path)))
                 .ToArray();

    private static async Task<string> CommitLegacySessionAsync(string store, string root)
    {
        var       session = new ChatSession(Guid.NewGuid().ToString("N"), root, Fixture.Identity);
        using var writer  = new SessionStoreWriter(store, session.Id);
        await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None);
        return session.Id;
    }

    private sealed class Fixture(TestTempDir? temp = null)
        : OfflineWorkspacePair(temp is null ? "tinyharness-startup-organize-" : Path.Combine(temp.Root, "round-"),
                               "work-a", "work-b")
    {
        public static readonly SessionModelIdentity Identity =
            new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

        public          Credentials Credentials { get; } = new();
        public          int         Models      { get; private set; }

        public DesktopSessionFactory Factory => new((_, _) =>
        {
            Models++;
            return new Model();
        }, Credentials, Config);

        public MainWindowViewModel Window() => new(Factory, Config, action =>
        {
            action();
            return ValueTask.CompletedTask;
        });

        public static async Task<Fixture> CreateAsync(TestTempDir? temp = null)
        {
            var fixture = new Fixture(temp);
            await fixture.PrepareAsync(Identity.Endpoint);
            return fixture;
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public int  Reads       { get; private set; }
        public bool IsSupported => true;

        public string? Read(string targetName)
        {
            Reads++;
            return "offline-fixture-key";
        }

        public void Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }

    private sealed class Model : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation]
                                                                     CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
