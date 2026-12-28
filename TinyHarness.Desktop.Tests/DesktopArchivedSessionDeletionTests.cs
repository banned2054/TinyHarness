using System.Runtime.CompilerServices;
using NUnit.Framework;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.Services;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopArchivedSessionDeletionTests
{
    [Test]
    public async Task LegacyPreferences_KeepArchivedDeletionConfirmationEnabled()
    {
        using var fixture = Fixture.Create();
        var       id      = await fixture.CreateArchivedSessionAsync();
        await File.WriteAllTextAsync(SidebarPreferencesStore.FilePathForUserConfig(fixture.Config),
                                     """{"schema":"tinyharness.desktop-sidebar/1","showProjectDeletionPrompt":false}""");
        await using var model = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);

        model.OpenSessionDeletionCommand.Execute(row);

        Assert.That(model.Settings.General.ShowProjectDeletionPrompt, Is.False);
        Assert.That(model.Settings.General.ShowArchivedSessionDeletionPrompt, Is.True);
        Assert.That(model.IsSessionDeletionOpen, Is.True);
        Assert.That(File.Exists(Path.Combine(fixture.Store, id + SessionStoreWriter.LogFileSuffix)), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArchivedDeletionPreference_PersistsAcrossRestart(bool changeBeforeInitialization)
    {
        using var fixture = Fixture.Create();
        await fixture.CreateArchivedSessionAsync();
        await using (var model = fixture.Window())
        {
            if (changeBeforeInitialization) model.Settings.General.ShowArchivedSessionDeletionPrompt = false;
            await model.InitializeAsync();
            if (!changeBeforeInitialization) model.Settings.General.ShowArchivedSessionDeletionPrompt = false;
            Assert.That(model.Settings.General.ShowArchivedSessionDeletionPrompt, Is.False);
        }

        await using (var reopened = fixture.Window())
        {
            await reopened.InitializeAsync();
            Assert.That(reopened.Settings.General.ShowArchivedSessionDeletionPrompt, Is.False);
            Assert.That(reopened.Settings.General.ShowProjectDeletionPrompt, Is.True);
            reopened.Settings.General.ShowArchivedSessionDeletionPrompt = true;
        }

        await using var restored = fixture.Window();
        await restored.InitializeAsync();
        Assert.That(restored.Settings.General.ShowArchivedSessionDeletionPrompt, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DisabledConfirmation_DeletesArchivedSessionWithoutOpeningPanel(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        model.Settings.General.ShowArchivedSessionDeletionPrompt = false;

        model.OpenSessionDeletionCommand.Execute(row);
        Assert.That(model.IsSessionDeletionOpen, Is.False);
        await WaitUntilAsync(() => !model.IsSessionDeletionRunning && !model.Sessions.Contains(row));

        await fixture.AssertPresenceAsync(id, false);
        Assert.That((await fixture.ArchivesAsync()).ArchivedSessionIds, Does.Not.Contain(id));
        Assert.That((await fixture.PinsAsync()).PinnedSessionIds,
                    Does.Not.Contain(id));
        if (!v3) Assert.That(await new SessionIndexStore(fixture.Store).GetRowAsync(id, CancellationToken.None), Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DisabledConfirmation_WriterOccupancyReportsNoticeAndPreservesSession(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        model.Settings.General.ShowArchivedSessionDeletionPrompt = false;
        using var writer = await fixture.HoldWriterAsync(id, CancellationToken.None);
        model.Notice = string.Empty;

        model.OpenSessionDeletionCommand.Execute(row);
        await WaitUntilAsync(() => !model.IsSessionDeletionRunning && !string.IsNullOrEmpty(model.Notice));

        Assert.That(model.IsSessionDeletionOpen, Is.False);
        Assert.That(model.Sessions, Does.Contain(row));
        await fixture.AssertPresenceAsync(id, true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfirmDeletion_RemovesLogAndProjections_AndRefreshDoesNotRestoreRow(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        model.SelectSessionCommand.Execute(row);
        await row.EnsureHistoryLoadedAsync();
        row.Draft = "open runtime before deletion";
        await row.SendAsync();
        await row.Completion;
        Assert.That(row.HasOpenRuntime, Is.True, "前置：目标会话由本地 runtime 打开。 ");

        model.OpenSessionDeletionCommand.Execute(row);
        Assert.That(model.IsSessionDeletionOpen, Is.True, "删除前必须显示确认。 ");
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => !model.Sessions.Contains(row));

        await fixture.AssertPresenceAsync(id, false);
        Assert.That(row.HasOpenRuntime, Is.False, "删除前应释放本地 runtime 与 writer。 ");
        Assert.That(model.SelectedSession, Is.Not.SameAs(row), "删除仍在当前页时切换到新建会话。 ");
        Assert.That((await fixture.ArchivesAsync()).ArchivedSessionIds, Does.Not.Contain(id));
        Assert.That((await fixture.PinsAsync()).PinnedSessionIds,
                    Does.Not.Contain(id));
        if (!v3) Assert.That(await new SessionIndexStore(fixture.Store).GetRowAsync(id, CancellationToken.None), Is.Null);

        await model.InitializeAsync();
        Assert.That(model.Sessions.Any(session => session.Id == id), Is.False,
                    "刷新不得从旧索引投影恢复已删除会话。 ");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CancelDeletion_LeavesArchivedSessionAndLogIntact(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);

        model.OpenSessionDeletionCommand.Execute(row);
        model.CancelSessionDeletionCommand.Execute(null);

        Assert.That(model.IsSessionDeletionOpen, Is.False);
        Assert.That(model.Sessions, Does.Contain(row));
        await fixture.AssertPresenceAsync(id, true);
        Assert.That(row.IsArchived, Is.True, "取消删除应保留恢复归档入口。 ");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExternalWriterOccupancy_FailsWithoutRemovingSession(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        model.SelectSessionCommand.Execute(row);
        await row.EnsureHistoryLoadedAsync();
        using var writer = await fixture.HoldWriterAsync(id, CancellationToken.None);

        model.OpenSessionDeletionCommand.Execute(row);
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => !model.IsSessionDeletionRunning && model.SessionDeletionErrorText is not null);

        Assert.That(model.Sessions, Does.Contain(row));
        Assert.That(model.SelectedSession, Is.SameAs(row));
        await fixture.AssertPresenceAsync(id, true);
        if (!v3) Assert.That(SessionStoreDeletion.HasPendingLegacyLog(fixture.Store, id), Is.False);
        if (!v3) Assert.That(await SessionStoreReader.ReadAsync(fixture.Store, id, CancellationToken.None), Is.Not.Null);
        Assert.That(row.HasOpenRuntime, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InterruptedDeletionWithdrawsTheRowAndInitializationFinishesCleanup(bool migrated)
    {
        using var fixture = Fixture.Create();
        var token = TestContext.CurrentContext.CancellationToken;
        var id = await fixture.CreateArchivedSessionAsync();
        var adjacentId = await fixture.CreateUnpinnedSessionAsync();
        var log = Path.Combine(fixture.Store, id + SessionStoreWriter.LogFileSuffix);
        if (migrated)
            await SessionStoreMigration.MigrateAsync(new SessionStoreMigrationOptions(fixture.Store), token);
        var mode = await SessionStoreAuthority.ResolveAsync(fixture.Store, token);
        Assert.That(mode.Mode, Is.EqualTo(migrated ? SessionStoreMode.Migrated : SessionStoreMode.Legacy));

        var images = Path.Combine(fixture.Store, id + ".images");
        Directory.CreateDirectory(images);
        var unexpectedEntry = Path.Combine(images, "unexpected.txt");
        await File.WriteAllTextAsync(unexpectedEntry, "simulated cleanup failure", token);
        await using (var model = fixture.Window())
        {
            await model.InitializeAsync();
            model.ToggleArchiveViewCommand.Execute(null);
            var row = model.Sessions.Single(session => session.Id == id);
            model.SelectSessionCommand.Execute(row);
            await row.EnsureHistoryLoadedAsync();

            model.OpenSessionDeletionCommand.Execute(row);
            model.ConfirmSessionDeletionCommand.Execute(null);
            await WaitUntilAsync(() => !model.IsSessionDeletionRunning &&
                                       (model.Notice.Contains("Unexpected entry", StringComparison.Ordinal) ||
                                        model.SessionDeletionErrorText is not null));

            Assert.That(model.Notice, Does.Contain("Unexpected entry"));
            Assert.That(model.Sessions, Does.Not.Contain(row));
            Assert.That(model.Sessions.Any(session => session.Id == adjacentId), Is.True);
            Assert.That(model.IsNewConversationSelected, Is.True);
            Assert.That(model.IsSessionDeletionOpen, Is.False);
            Assert.That(File.Exists(log), Is.False);
            Assert.That(File.Exists(unexpectedEntry), Is.True);
            Assert.That(SessionStoreDeletion.HasPendingLegacyLog(fixture.Store, id), Is.EqualTo(!migrated));
            if (migrated)
                Assert.That((await SessionStoreTombstoneStore.ListPendingAsync(fixture.Store, token))
                            .Select(item => item.SessionId), Does.Contain(id));
        }

        File.Delete(unexpectedEntry);
        await using var reopened = fixture.Window();
        await reopened.InitializeAsync();

        Assert.That(Directory.Exists(images), Is.False);
        Assert.That(File.Exists(log), Is.False);
        Assert.That(SessionStoreDeletion.HasPendingLegacyLog(fixture.Store, id), Is.False);
        if (migrated)
        {
            Assert.That(await SessionStoreTombstoneStore.ListPendingAsync(fixture.Store, token), Is.Empty);
            Assert.That(await SessionStoreTombstoneStore.IsTombstonedAsync(fixture.Store, id, token), Is.True);
        }
        Assert.That((await SessionStoreArchiveStore.LoadAsync(fixture.Store, token)).ArchivedSessionIds, Does.Not.Contain(id));
        Assert.That((await SessionStorePinStore.LoadAsync(fixture.Store, token)).PinnedSessionIds, Does.Not.Contain(id));
        Assert.That(await new SessionIndexStore(fixture.Store).GetRowAsync(id, token), Is.Null);
        Assert.That(reopened.Sessions.Select(session => session.Id), Is.EqualTo(new[] { adjacentId }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeleteFailureAfterRuntimeRelease_LeavesSessionReopenable(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        model.SelectSessionCommand.Execute(row);
        await row.EnsureHistoryLoadedAsync();
        row.Draft = "open runtime before injected failure";
        await row.SendAsync();
        await row.Completion;
        Assert.That(row.HasOpenRuntime, Is.True);

        model.DeleteSessionLogOverride = async (store, _, sessionId, token) =>
        {
            using var reopened = await fixture.HoldWriterAsync(sessionId, token);
            throw new IOException("Injected deletion failure after runtime release.");
        };
        model.OpenSessionDeletionCommand.Execute(row);
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => model.SessionDeletionErrorText is not null);

        Assert.That(model.Sessions, Does.Contain(row));
        Assert.That(model.SelectedSession, Is.SameAs(row), "删除失败应保持原页面。 ");
        Assert.That(row.HasOpenRuntime, Is.False, "失败路径不得保留已释放 runtime 的引用。 ");
        await fixture.AssertPresenceAsync(id, true);

        model.DeleteSessionLogOverride = null;
        row.Draft                      = "reopen after deletion failure";
        await row.SendAsync();
        await row.Completion;
        Assert.That(row.HasOpenRuntime, Is.True, "失败后会话应重新打开 runtime 并可续聊。 ");
    }

    /// <summary>
    ///     <para>删除不依赖预读历史：从未打开、从未加载历史的行也能完整删除并清理投影。</para>
    ///     <para>
    ///         Deletion never depends on preloaded history: a row that was never opened or history-loaded is
    ///         still fully deleted with its projections.
    ///     </para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConfirmDeletion_SucceedsWithoutPreloadedHistory(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);
        Assert.That(row.HasOpenRuntime, Is.False, "前置：目标会话未打开 runtime。 ");

        model.OpenSessionDeletionCommand.Execute(row);
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => !model.Sessions.Contains(row));

        await fixture.AssertPresenceAsync(id, false);
        Assert.That((await fixture.ArchivesAsync()).ArchivedSessionIds, Does.Not.Contain(id));
        Assert.That((await fixture.PinsAsync()).PinnedSessionIds,
                    Does.Not.Contain(id));
    }

    /// <summary>
    ///     <para>损坏日志不阻止永久删除：严格校验属于恢复路径，用户明确删除仍然成功并清理投影。</para>
    ///     <para>
    ///         A damaged journal never blocks permanent deletion: strict validation belongs to restore paths,
    ///         and the user's explicit deletion still succeeds with projections cleared.
    ///     </para>
    /// </summary>
    [Test]
    public async Task ConfirmDeletion_DamagedLog_IsDeleted()
    {
        using var       fixture = Fixture.Create();
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        var logPath = Path.Combine(fixture.Store, id + SessionStoreWriter.LogFileSuffix);
        await File.WriteAllTextAsync(logPath, "{ damaged journal content", CancellationToken.None);
        Assert.That(async () => await SessionStoreReader.ReadAsync(fixture.Store, id, CancellationToken.None),
                    Throws.TypeOf<SessionStoreException>(), "前置：日志已损坏且严格读取会抛出。 ");
        model.ToggleArchiveViewCommand.Execute(null);
        var row = model.Sessions.Single(session => session.Id == id);

        model.OpenSessionDeletionCommand.Execute(row);
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => !model.Sessions.Contains(row));

        Assert.That(File.Exists(logPath), Is.False);
        Assert.That((await SessionStoreArchiveStore.LoadAsync(fixture.Store, CancellationToken.None))
                   .ArchivedSessionIds,
                    Does.Not.Contain(id));
        Assert.That(await new SessionIndexStore(fixture.Store).GetRowAsync(id, CancellationToken.None), Is.Null);
    }

    /// <summary>
    ///     <para>会话置顶经统一入口持久化并更新行投影；取消置顶移除持久状态。</para>
    ///     <para>
    ///         Session pinning persists through the unified entry and updates the row projection; unpinning
    ///         removes the persisted state.
    ///     </para>
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task ToggleSessionPin_PersistsThroughCoreEntryAndUpdatesRow(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateUnpinnedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        var row = model.Sessions.Single(session => session.Id == id);
        Assert.That(row.CanPin, Is.True, "前置：正式会话行可以置顶。 ");

        model.ToggleSessionPinCommand.Execute(row);
        await WaitUntilAsync(() => row.IsPinned);
        Assert.That((await fixture.PinsAsync()).PinnedSessionIds,
                    Does.Contain(id));

        model.ToggleSessionPinCommand.Execute(row);
        await WaitUntilAsync(() => !row.IsPinned);
        Assert.That((await fixture.PinsAsync()).PinnedSessionIds,
                    Does.Not.Contain(id));
        Assert.That(row.IsPinned, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeletionWaitsForRefreshSnapshotBeforeRemovingRow(bool v3)
    {
        using var       fixture = Fixture.Create(v3);
        var             id      = await fixture.CreateArchivedSessionAsync();
        await using var model   = fixture.Window();
        await model.InitializeAsync();
        model.ToggleArchiveViewCommand.Execute(null);
        var row            = model.Sessions.Single(session => session.Id == id);
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRefresh   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolveCount   = 0;
        model.ResolveDirectoryOverride = async (_, token) =>
        {
            if (Interlocked.Increment(ref resolveCount) == 1)
            {
                refreshEntered.TrySetResult();
                await allowRefresh.Task.WaitAsync(token);
            }

            return fixture.Store;
        };

        if (v3)
            fixture.BeforeOpen = () =>
            {
                refreshEntered.TrySetResult();
                allowRefresh.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            };
        var refresh = v3 ? Task.Run(model.InitializeAsync) : model.InitializeAsync();
        await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        model.OpenSessionDeletionCommand.Execute(row);
        model.ConfirmSessionDeletionCommand.Execute(null);
        await WaitUntilAsync(() => model.IsSessionDeletionRunning);
        Assert.That(model.Sessions, Does.Contain(row));
        allowRefresh.TrySetResult();
        await refresh;
        await WaitUntilAsync(() => !model.Sessions.Contains(row));

        await model.InitializeAsync();
        Assert.That(model.Sessions.Any(session => session.Id == id), Is.False);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.That(condition(), Is.True, "等待归档会话删除异步结果超时。");
    }

    private sealed class Fixture : IDisposable
    {
        public static readonly SessionModelIdentity Identity =
            new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

        private readonly string _root = Path.Combine(Path.GetTempPath(),
                                                     "tinyharness-session-delete-" + Guid.NewGuid().ToString("N"));

        private Fixture()
        {
            Workspace = Path.Combine(_root, "workspace");
            Store     = Path.Combine(_root, "sessions");
            Config    = Path.Combine(_root, "user.json");
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(Store);
        }

        public string Workspace { get; }
        public string Store     { get; }
        public string Config    { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // 临时测试数据清理失败不掩盖测试结果。
            }
        }

        public Action? BeforeOpen { get; set; }
        private bool V3 { get; init; }

        public static Fixture Create(bool v3 = false) => new() { V3 = v3 };

        public async Task<IDisposable> HoldWriterAsync(string id, CancellationToken token) =>
            V3 ? File.Open(Path.Combine(Store, id + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
               : await SessionStoreWriter.OpenExistingAsync(Store, id, null, token);

        public async Task<SessionStorePins> PinsAsync() => V3
            ? await SessionStoreRuntimeOrganization.LoadPinsAsync(await DesktopSessionHistory.DatabaseAsync(Store), CancellationToken.None)
            : await SessionStorePinStore.LoadAsync(Store, CancellationToken.None);

        public async Task<SessionStoreArchives> ArchivesAsync() => V3
            ? await SessionStoreRuntimeOrganization.LoadArchivesAsync(await DesktopSessionHistory.DatabaseAsync(Store), CancellationToken.None)
            : await SessionStoreArchiveStore.LoadAsync(Store, CancellationToken.None);

        public async Task AssertPresenceAsync(string id, bool present)
        {
            if (!V3)
            {
                Assert.That(File.Exists(Path.Combine(Store, id + SessionStoreWriter.LogFileSuffix)), Is.EqualTo(present));
                return;
            }

            var db = await DesktopSessionHistory.DatabaseAsync(Store);
            await using var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT state FROM session_tombstone WHERE session_id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            Assert.That(await cmd.ExecuteScalarAsync(), Is.EqualTo(present ? null : "deleted"));
            Assert.That((await DesktopSessionHistory.SessionIdsAsync(Store)).Contains(id), Is.EqualTo(present));
            if (present) Assert.That(await DesktopSessionHistory.ReadAsync(Store, id, CancellationToken.None), Is.Not.Null);
        }

        public MainWindowViewModel Window() => new(
                                                   new DesktopSessionFactory((_, _) => new OfflineClient(),
                                                                             new Credentials(), Config) { UseLegacyStoreForTests = !V3 }, Config,
                                                   action =>
                                                   {
                                                       action();
                                                       return ValueTask.CompletedTask;
                                                   })
        {
            UseLegacyStoreForTests = !V3, BeforeRuntimeOpenForTests = () => BeforeOpen?.Invoke()
        };

        public async Task<string> CreateArchivedSessionAsync()
        {
            var session = new ChatSession(Guid.NewGuid().ToString("N"), Workspace, Identity, null, null,
                                          SessionProjectAssignmentState.NoProject);
            if (V3)
            {
                var runtime = await DesktopSessionHistory.SubmitV3Async(Store, session, new OfflineClient(),
                    "session deletion tests", "seed session", CancellationToken.None);
                await SessionStoreRuntimeOrganization.SetSessionArchivedAsync(runtime.Database, session.Id, true, CancellationToken.None);
                await SessionStoreRuntimeOrganization.SetSessionPinnedAsync(runtime.Database, session.Id, true, CancellationToken.None);
                await DesktopOfflineConfig.SaveAsync(Config, Store, Identity.Endpoint);
                return session.Id;
            }
            await DesktopSessionHistory.SubmitAsync(Store, session, new OfflineClient(), "session deletion tests",
                                                   "seed archived session", CancellationToken.None);

            await new SessionIndexReconciler(new SessionIndexStore(Store)).ReconcileAsync(CancellationToken.None);
            await SessionStoreArchiveStore.SetArchivedAsync(Store, session.Id, true, CancellationToken.None);
            await SessionStorePinStore.SetSessionPinnedAsync(Store, session.Id, true, CancellationToken.None);
            await DesktopOfflineConfig.SaveAsync(Config, Store, Identity.Endpoint);
            return session.Id;
        }

        /// <summary>
        ///     <para>播种一份未归档、未置顶的正式会话，供置顶主路径测试使用。</para>
        ///     <para>Seeds one established, unarchived, unpinned session for the pin main-path test.</para>
        /// </summary>
        public async Task<string> CreateUnpinnedSessionAsync()
        {
            var session = new ChatSession(Guid.NewGuid().ToString("N"), Workspace, Identity, null, null,
                                          SessionProjectAssignmentState.NoProject);
            if (V3)
            {
                await DesktopSessionHistory.SubmitV3Async(Store, session, new OfflineClient(),
                    "session deletion tests", "seed session", CancellationToken.None);
                await DesktopOfflineConfig.SaveAsync(Config, Store, Identity.Endpoint);
                return session.Id;
            }
            await DesktopSessionHistory.SubmitAsync(Store, session, new OfflineClient(), "session deletion tests",
                                                   "seed unpinned session", CancellationToken.None);

            await new SessionIndexReconciler(new SessionIndexStore(Store)).ReconcileAsync(CancellationToken.None);
            await DesktopOfflineConfig.SaveAsync(Config, Store, Identity.Endpoint);
            return session.Id;
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool    IsSupported                              => true;
        public string? Read(string   targetName)                => "offline-test-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName) => throw new NotSupportedException();
    }

    private sealed class OfflineClient : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            await Task.Yield();
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }
}
