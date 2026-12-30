using NUnit.Framework;
using System.Runtime.CompilerServices;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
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

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopProjectEntryTests
{
    /// <summary>
    ///     <para>确认旧侧栏置顶迁入 Core，且 Desktop 偏好中的旧字段随后清空。</para>
    ///     <para>Verifies legacy sidebar pins migrate to Core and the old Desktop preference fields are cleared.</para>
    /// </summary>
    [Test]
    public async Task LegacySidebarPins_MigrateToCoreAndClearFromDesktopPreferences()
    {
        var fixture = await Fixture.CreateAsync();
        var project = await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(fixture.Store), fixture.First,
                                                          DateTimeOffset.UtcNow, CancellationToken.None);
        var session = new ChatSession(new string('a', 32), fixture.First, Fixture.Identity);
        using (var writer = new SessionStoreWriter(fixture.Store, session.Id))
        {
            await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None);
        }

        var sidebarPath = Path.Combine(Path.GetDirectoryName(fixture.Config)!, "desktop-sidebar.json");
        var legacy = new
        {
            schema                 = "tinyharness.desktop-sidebar/1",
            isProjectMode          = true,
            sortProjectsByActivity = false,
            stores = new[]
            {
                new
                {
                    storeDirectory     = fixture.Store,
                    manualProjectOrder = Array.Empty<string>(),
                    pinnedProjectOrder = new[] { project.Id },
                    pinnedSessionIds   = new[] { session.Id }
                }
            }
        };
        await File.WriteAllTextAsync(sidebarPath, JsonSerializer.Serialize(legacy), CancellationToken.None);
        await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(fixture.Store)
        {
            SidebarPreferencesPath = sidebarPath
        }, default);
        Assert.That((await SessionStorePinStore.LoadAsync(fixture.Store, default)).LegacySidebarPinsImported, Is.True);
        await DesktopSessionHistory.MigrateAsync(fixture.Store);
        await using (var model = fixture.Window())
        {
            await model.InitializeAsync();

            Assert.That(model.Projects.Single(group => group.Project?.Id == project.Id).IsPinned, Is.True);
            Assert.That(model.Sessions.Single(row => row.Id              == session.Id).IsPinned, Is.True);
            var pins = await SessionStoreRuntimeOrganization.LoadPinsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), default);
            Assert.That(pins.PinnedProjectIds, Is.EqualTo(new[] { project.Id }));
            Assert.That(pins.PinnedSessionIds, Is.EqualTo(new[] { session.Id }));
        }

        using var document   = JsonDocument.Parse(await File.ReadAllTextAsync(sidebarPath, CancellationToken.None));
        var       storeState = document.RootElement.GetProperty("stores").EnumerateArray().Single();
        Assert.That(storeState.GetProperty("pinnedProjectOrder").GetArrayLength(), Is.Zero);
        Assert.That(storeState.GetProperty("pinnedSessionIds").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task InitializationBeforeRefreshContinuesPastTheFirstBatch()
    {
        var fixture = await Fixture.CreateAsync();
        for (var index = 0; index < 101; index++)
        {
            var       session = new ChatSession(index.ToString("x32"), fixture.First, Fixture.Identity);
            using var writer  = await DesktopSessionHistory.WriterAsync(fixture.Store, session.Id);
            await writer.CommitAsync(session, new ConversationContext(new ContextOptions()), CancellationToken.None);
        }

        await using var model = fixture.Window();
        await model.InitializeProjectsAsync();
        var first = await MainWindowViewModel.ReadContentRowsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), 100, default);
        Assert.That(first.Count(entry => entry.Summary!.ProjectId is not null), Is.EqualTo(100));
        Assert.That(model.Notice, Does.Contain("仍有会话"));
        await model.InitializeProjectsAsync();
        var second = await MainWindowViewModel.ReadContentRowsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), 100, default);
        Assert.That(second.All(entry => entry.Summary!.ProjectId is not null), Is.True);
        Assert.That(model.Notice, Does.Contain("1 已绑定"));
        Assert.That(fixture.Models, Is.Zero);
    }

    [Test]
    public async Task SwitchingAndRenamingProjectsLeaveTheOriginalRunAndDraftOnItsPage()
    {
        var fixture = await Fixture.CreateAsync();
        fixture.Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = fixture.Window();
        await model.OpenProjectAsync(fixture.First);
        var original = model.SelectedSession!;
        var group    = model.Projects.Single(item => item.Key == original.ProjectId);
        original.Draft = "running request";
        await original.SendAsync();
        await fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        original.Draft   = "next input";
        group.EditedName = "renamed during run";
        await model.RenameProjectAsync(group);
        group.IsExpanded = false;
        await model.OpenProjectAsync(fixture.Second);
        var second = model.SelectedSession!;
        second.Draft = "second project input";
        Assert.That(original.IsRunning, Is.True);
        Assert.That(original.WorkspaceRoot, Is.EqualTo(fixture.First));
        Assert.That(second, Is.Not.SameAs(original));
        fixture.Release.SetResult();
        await original.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(original.Draft, Is.EqualTo("next input"));
        Assert.That(second.Draft, Is.EqualTo("second project input"));
        Assert.That(second.Id, Is.Null);
    }

    [Test]
    public async Task OpeningProjectsPreservesDraftAndCreatesNoHostsOrLogs()
    {
        var             fixture = await Fixture.CreateAsync();
        await using var model   = fixture.Window();
        model.SelectedSession!.Draft = "keep this input";
        await model.OpenProjectAsync(fixture.First);
        var firstId = model.SelectedSession.ProjectId;
        await model.OpenProjectAsync(fixture.Second);
        Assert.That(model.SelectedSession.Draft, Is.EqualTo("keep this input"));
        Assert.That(model.SelectedSession.ProjectId, Is.Not.EqualTo(firstId));
        Assert.That(model.Projects.Count(group => group.CanEdit), Is.EqualTo(2));
        Assert.That(fixture.Credentials.Reads, Is.Zero);
        Assert.That(fixture.Models, Is.Zero);
        Assert.That(Directory.GetFiles(fixture.Store, "*.session.jsonl"), Is.Empty);
        await model.OpenProjectAsync(fixture.First);
        Assert.That(model.SelectedSession.ProjectId, Is.EqualTo(firstId));
    }

    [Test]
    public async Task FirstSendBindsTheSavedProjectAndRestartKeepsIdentityAndRoot()
    {
        var     fixture = await Fixture.CreateAsync();
        string  id;
        string? projectId;
        await using (var model = fixture.Window())
        {
            await model.OpenProjectAsync(fixture.First);
            var page = model.SelectedSession!;
            projectId  = page.ProjectId;
            page.Draft = "first request";
            await page.SendAsync();
            await page.Completion;
            id = page.Id!;
            var stored = await DesktopSessionHistory.ReadAsync(fixture.Store, id, CancellationToken.None);
            Assert.That(stored!.ProjectId, Is.EqualTo(projectId));
            Assert.That(stored.WorkspaceRoot, Is.EqualTo(fixture.First));
        }

        await using var restarted = fixture.Window();
        await restarted.InitializeAsync();
        var history = restarted.Sessions.Single(page => page.Id == id);
        Assert.That(history.ProjectId, Is.EqualTo(projectId));
        Assert.That(history.WorkspaceRoot, Is.EqualTo(fixture.First));
        Assert.That(restarted.Projects.Single(group => group.Key == projectId).Sessions, Does.Contain(history));
        Assert.Throws<InvalidOperationException>(() => history.WorkspaceRoot = fixture.Second);
    }

    [Test]
    public async Task ProjectPlusRetargetsTheBlankPageAndRenameLeavesItUntouched()
    {
        var             fixture = await Fixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.OpenProjectAsync(fixture.First);
        var blank = model.SelectedSession!;
        blank.Draft = "original input";
        var firstGroup = model.Projects.Single(item => item.Key == blank.ProjectId);
        await model.OpenProjectAsync(fixture.Second);
        var secondGroup = model.Projects.Single(item => item.Project!.Id != firstGroup.Project!.Id);
        await model.NewProjectSessionAsync(secondGroup);
        Assert.That(model.SelectedSession, Is.SameAs(blank), "项目「+」切换同一份空白页，不新建草稿页。");
        Assert.That(blank.Draft, Is.EqualTo("original input"));
        Assert.That(blank.ProjectId, Is.EqualTo(secondGroup.Project!.Id));
        var activity = blank.LastActivityUtc;
        secondGroup.EditedName = "renamed";
        await model.RenameProjectAsync(secondGroup);
        Assert.That(secondGroup.Name, Is.EqualTo("renamed"));
        Assert.That(blank.WorkspaceRoot, Is.EqualTo(fixture.Second));
        Assert.That(blank.LastActivityUtc, Is.EqualTo(activity));
        Assert.That(fixture.Credentials.Reads, Is.Zero);
        var saved = await SessionStoreRuntimeOrganization.LoadProjectsAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), CancellationToken.None);
        Assert.That(saved.Projects.Single(project => project.Id == secondGroup.Project.Id).Name,
                    Is.EqualTo("renamed"));
        await SessionStoreRuntimeOrganization.RenameProjectAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), secondGroup.Project!.Id, "external",
                                       secondGroup.Project.Revision, null, CancellationToken.None);
        secondGroup.EditedName = "stale";
        await Assert.ThrowsAsync<ProjectStoreException>(() => model.RenameProjectAsync(secondGroup));
    }

    [Test]
    public async Task BrowseIsReadOnlyAndExplicitInitializationRefreshesTheExistingPage()
    {
        var fixture = await Fixture.CreateAsync();
        var session = new ChatSession(Guid.NewGuid().ToString("N"), fixture.First, Fixture.Identity);
        var context = new ConversationContext(new ContextOptions());
        context.Append(ChatMessage.System("history"));
        using (var writer = await DesktopSessionHistory.WriterAsync(fixture.Store, session.Id))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
        }

        var db = await DesktopSessionHistory.DatabaseAsync(fixture.Store);
        var original = await DesktopSessionHistory.ReadAsync(fixture.Store, session.Id, default);
        await using var model    = fixture.Window();
        await model.InitializeAsync();
        var page = model.Sessions.Single(item => item.Id == session.Id);
        model.SelectedSession = page;
        await page.EnsureHistoryLoadedAsync();
        Assert.That((await SessionStoreRuntimeOrganization.LoadProjectsAsync(db, default)).Projects, Is.Empty);
        Assert.That(File.Exists(ProjectStore.FilePath(fixture.Store)), Is.False);
        Assert.That(page.ProjectId, Is.Null);
        await model.InitializeProjectsAsync();
        Assert.That(page.ProjectId, Is.Not.Null);
        Assert.That(model.Sessions.Single(item => item.Id == session.Id), Is.SameAs(page));
        var after = await DesktopSessionHistory.ReadAsync(fixture.Store, session.Id, default);
        Assert.That(after.Conversation!.Messages.Select(item => item.Content), Is.EqualTo(original.Conversation!.Messages.Select(item => item.Content)));
        Assert.That(fixture.Credentials.Reads, Is.Zero);
        Assert.That(fixture.Models, Is.Zero);
        var bound = await SessionStoreRuntimeOrganization.GetPlacementAsync(db, session.Id, default);
        await model.InitializeProjectsAsync();
        Assert.That(await SessionStoreRuntimeOrganization.GetPlacementAsync(db, session.Id, default), Is.EqualTo(bound));
    }

    [Test]
    public async Task DamagedCatalogPreservesDraftAndMissingProjectHistoryRemainsReadable()
    {
        var fixture = await Fixture.CreateAsync();
        await using (var model = fixture.Window())
        {
            await model.OpenProjectAsync(fixture.First);
            var page = model.SelectedSession!;
            page.Draft = "saved history";
            await page.SendAsync();
            await page.Completion;
        }

        await using var connection = await (await DesktopSessionHistory.DatabaseAsync(fixture.Store)).OpenVerifiedV3ConnectionAsync(default);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE project SET name = $name";
        command.Parameters.AddWithValue("$name", " damaged ");
        Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(1));
        await using var restarted = fixture.Window();
        await restarted.InitializeAsync();
        var historical = restarted.Sessions.Single(page => page.Id is not null);
        await historical.EnsureHistoryLoadedAsync();
        Assert.That(historical.Items, Is.Not.Empty);
        Assert.That(restarted.Projects.Any(group => group.Name == "项目信息缺失"), Is.True);
        restarted.SelectedSession!.Draft = "keep";
        await Assert.ThrowsAsync<ProjectStoreException>(() => restarted.OpenProjectAsync(fixture.Second));
        Assert.That(restarted.SelectedSession.Draft, Is.EqualTo("keep"));
        command.CommandText = "SELECT name FROM project";
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(" damaged "));
    }

    [Test]
    public async Task FactoryRejectsChangedStoreAndProjectWithoutSendingModelRequests()
    {
        var fixture = await Fixture.CreateAsync();
        var project = await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), fixture.First, null, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Factory.OpenAsync(
                                                             new DesktopSessionRequest(fixture.Second)
                                                                 { ProjectId = project.Id },
                                                             _ => ValueTask.CompletedTask,
                                                             _ => ValueTask.CompletedTask, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Factory.OpenAsync(
                                                             new DesktopSessionRequest(fixture.First)
                                                                 { StoreDirectory = fixture.Second },
                                                             _ => ValueTask.CompletedTask,
                                                             _ => ValueTask.CompletedTask, CancellationToken.None));
        Assert.That(Directory.GetFiles(fixture.Store, "*.session.jsonl"), Is.Empty);
    }

    [Test]
    public async Task ProjectMenuSelectionUpdatesWhileMenuRemainsOpen()
    {
        var             fixture = await Fixture.CreateAsync();
        await using var model   = fixture.Window();
        await model.OpenProjectAsync(fixture.First);
        var page = model.SelectedSession!;
        await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(await DesktopSessionHistory.DatabaseAsync(fixture.Store), fixture.Second, null, CancellationToken.None);
        await model.InitializeAsync();
        var target = model.Projects.Single(group => group.Project?.PrimaryRoot == fixture.Second);

        page.IsWorkspaceMenuOpen = true;
        var projectGroups     = page.ProjectOptions!.Where(group => group.Project is not null).ToArray();
        var targetIndex       = Array.FindIndex(projectGroups, group => group.Project!.Id == target.Project!.Id);
        var targetOption      = page.ProjectMenuOptions[targetIndex];
        var selectionNotified = false;
        targetOption.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ComposerMenuOption.IsSelected)) selectionNotified = true;
        };
        Assert.That(targetOption.IsSelected, Is.False);

        await model.SelectConversationProjectAsync(page, target);

        Assert.That(page.IsWorkspaceMenuOpen, Is.True);
        Assert.That(targetOption.IsSelected, Is.True);
        Assert.That(selectionNotified, Is.True);
        Assert.That(page.ProjectMenuOptions.Count(option => option.IsSelected), Is.EqualTo(1));
    }

    [Test]
    public async Task RefreshAfterExternalBindingUpdatesTheExistingRowInPlace()
    {
        var             fixture   = await Fixture.CreateAsync();
        var             sessionId = await CommitLegacySessionWithHistoryAsync(fixture.Store, fixture.First);
        await using var model     = fixture.Window();
        await model.InitializeAsync();
        var page     = model.Sessions.Single(item => item.Id == sessionId);
        var activity = page.LastActivityUtc;
        model.SelectedSession = page;
        await page.EnsureHistoryLoadedAsync();
        var history = page.Items.Count;
        page.Draft = "draft survives refresh";
        Assert.That(history, Is.GreaterThan(0));
        Assert.That(page.ProjectId, Is.Null);
        Assert.That(model.Projects.Any(group => group.Key == PendingKey(fixture.Store, fixture.First)),
                    Is.True);

        var db = await DesktopSessionHistory.DatabaseAsync(fixture.Store);
        var project = await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(db, fixture.First, null, default);
        Assert.That(await SessionStoreRuntimeOrganization.TryInitializeProjectPlacementAsync(db, sessionId, project.Id, default), Is.True);
        await model.InitializeAsync();

        Assert.That(model.Sessions.Single(item => item.Id == sessionId), Is.SameAs(page));
        Assert.That(page.ProjectId, Is.EqualTo(project.Id));
        Assert.That(page.Draft, Is.EqualTo("draft survives refresh"));
        Assert.That(page.Items.Count, Is.EqualTo(history));
        Assert.That(page.LastActivityUtc, Is.EqualTo(activity));
        Assert.That(model.Projects.Single(group => group.Key == page.ProjectId).Sessions, Does.Contain(page));
        Assert.That(model.Projects.All(group => group.Key != PendingKey(fixture.Store, fixture.First)),
                    Is.True);
        Assert.That(model.Notice, Is.Empty);
        Assert.That(fixture.Credentials.Reads, Is.Zero);
        Assert.That(fixture.Models, Is.Zero);
    }

    [Test]
    public async Task StoreSwitchClearsTheOldProjectAndFirstSendPersistsNoProjectInTheCurrentStore()
    {
        var             fixture     = await Fixture.CreateAsync();
        var             secondStore = Path.Combine(Path.GetDirectoryName(fixture.Store)!, "sessions-2");
        await using var model       = fixture.Window();
        await model.OpenProjectAsync(fixture.First);
        var blank = model.SelectedSession!;
        Assert.That(blank.ProjectId, Is.Not.Null);
        blank.Draft = "draft survives store switch";

        var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with
        {
            Settings = (user.Settings ?? new UserConfigSettings()) with { SessionStoreDirectory = secondStore }
        }, CancellationToken.None);
        await model.InitializeAsync();

        Assert.That(blank.StoreDirectory, Is.EqualTo(secondStore), "空白页必须绑定到当前 store。");
        Assert.That(blank.ProjectId, Is.Null, "不得沿用旧 store 的项目 ID，新 store 目录册暂无匹配项目。");
        Assert.That(blank.Draft, Is.EqualTo("draft survives store switch"));
        Assert.That(blank.WorkspaceRoot, Is.EqualTo(fixture.First));

        await blank.SendAsync();
        await blank.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(blank.Id, Is.Not.Null);
        Assert.That((await DesktopSessionHistory.SessionIdsAsync(secondStore)).Length, Is.EqualTo(1));
        Assert.That(Directory.GetFiles(fixture.Store, "*" + SessionStoreWriter.LogFileSuffix), Is.Empty,
                    "旧 store 不得落新会话日志。");
        var stored = await DesktopSessionHistory.ReadAsync(secondStore, blank.Id!, CancellationToken.None);
        Assert.That(stored!.ProjectId, Is.Null, "首发不得重新建立旧 store 的项目归属。");
        Assert.That(stored.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(File.Exists(ProjectStore.FilePath(secondStore)), Is.False);
        Assert.That(stored.WorkspaceRoot, Is.EqualTo(fixture.First));
        Assert.That(fixture.Models, Is.GreaterThan(0));
    }

    [Test]
    public async Task StoreSwitchPreservesExplicitNoProjectSelectionEvenWhenNewStoreHasMatchingProject()
    {
        var             fixture     = await Fixture.CreateAsync();
        var             secondStore = Path.Combine(Path.GetDirectoryName(fixture.Store)!, "sessions-2");
        await using var model       = fixture.Window();
        await model.OpenProjectAsync(fixture.First);
        var blank = model.SelectedSession!;
        blank.Draft = "keep this no-project draft";
        await model.SelectConversationProjectAsync(blank, null);

        Directory.CreateDirectory(secondStore);
        await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(await DesktopSessionHistory.DatabaseAsync(secondStore), fixture.First, null, CancellationToken.None);
        var user = await UserConfigStore.LoadAsync(fixture.Config, CancellationToken.None);
        await UserConfigStore.SaveAsync(fixture.Config, user with
        {
            Settings = (user.Settings ?? new UserConfigSettings()) with { SessionStoreDirectory = secondStore }
        }, CancellationToken.None);
        await model.InitializeAsync();

        Assert.That(blank.StoreDirectory, Is.EqualTo(secondStore));
        Assert.That(blank.ProjectId, Is.Null);
        Assert.That(blank.ProjectAssignmentState, Is.EqualTo(SessionProjectAssignmentState.NoProject));
        Assert.That(blank.Draft, Is.EqualTo("keep this no-project draft"));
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
    ///     <para>写入一份未绑定旧日志并追加可读历史，用于外部初始化与刷新的回归验证。</para>
    ///     <para>Commits one unbound legacy log with readable history for external-initialization refresh regressions.</para>
    /// </summary>
    private static async Task<string> CommitLegacySessionWithHistoryAsync(string store, string root)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), root, Fixture.Identity);
        var context = new ConversationContext(new ContextOptions());
        context.Append(ChatMessage.System("system"));
        context.Append(ChatMessage.User("question"));
        context.Append(ChatMessage.Assistant("answer"));
        using (var writer = await DesktopSessionHistory.TimelineWriterAsync(store, session.Id))
        {
            await writer.CommitAsync(session, context, CancellationToken.None);
            await writer.AppendTimelineAsync(
            [
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(new SessionHistoryItem
                                     {
                                         Id        = string.Empty,
                                         Sequence  = 0,
                                         SessionId = session.Id,
                                         TurnId    = session.Id,
                                         Kind      = SessionHistoryKind.User,
                                         Text      = "question"
                                     }, SessionHistoryJsonContext.Default.SessionHistoryItem)),
                new SessionLogRecord(string.Empty, "history",
                                     JsonSerializer.SerializeToElement(new SessionHistoryItem
                                     {
                                         Id        = string.Empty,
                                         Sequence  = 0,
                                         SessionId = session.Id,
                                         TurnId    = session.Id,
                                         RunId     = session.Id,
                                         Kind      = SessionHistoryKind.Final,
                                         Text      = "answer"
                                     }, SessionHistoryJsonContext.Default.SessionHistoryItem))
            ], CancellationToken.None);
        }

        return session.Id;
    }

    private sealed class Fixture()
        : OfflineWorkspacePair("tinyharness-project-entry-", Path.Combine("a", "same"), Path.Combine("b", "same"))
    {
        public static readonly SessionModelIdentity Identity =
            new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

        public          Credentials           Credentials { get; } = new();
        public          int                   Models      { get; private set; }
        public          TaskCompletionSource? Entered     { get; set; }
        public          TaskCompletionSource? Release     { get; set; }

        public DesktopSessionFactory Factory => new((_, _) =>
        {
            Models++;
            return new Model(Entered, Release);
        }, Credentials, Config);

        public MainWindowViewModel Window() => new(Factory, Config, action =>
        {
            action();
            return ValueTask.CompletedTask;
        });

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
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

    private sealed class Model(TaskCompletionSource? entered, TaskCompletionSource? release) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(ChatCompletionRequest request,
                                                                     [EnumeratorCancellation]
                                                                     CancellationToken cancellationToken)
        {
            entered?.TrySetResult();
            if (release is not null) await release.Task.WaitAsync(cancellationToken);
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
