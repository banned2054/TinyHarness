using Avalonia.LogicalTree;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Runtime;
using System.Text.Json;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Desktop.Presentation.Views;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[Platform("Win")]
[NonParallelizable]
internal class StoreMaintenanceTests
{
    private static async Task<(string Root, string Config)> CreateStoreAsync(TestTempDir temp, bool organized)
    {
        var root = Directory.CreateDirectory(Path.Combine(temp.Root, "store")).FullName;
        await File.WriteAllTextAsync(Path.Combine(root, SessionStoreMigration.LeaseFileName), "");
        if (organized) await SessionStoreMigration.MigrateAsync(new(root), default);
        var config = Path.Combine(temp.Root, "user-config.json");
        await File.WriteAllTextAsync(config, $$"""
            {"defaultProfile":"chat","profiles":[{"name":"chat","defaultModel":"test",
              "endpoint":"https://offline.invalid/v1","chatApi":"chat-completions",
              "apiKeyCredentialTarget":"offline","models":[{"id":"test","contextWindowTokens":64000}]}],
              "settings":{"sessionStoreDirectory":{{JsonSerializer.Serialize(root)}},
                          "permissions":{"pendingMigration":false,"defaultApprovalMode":"HumanApproval"} } }
            """);
        return (root, config);
    }

    [TestCase(false)]
    [TestCase(true)]
    public Task LegacyStartupWithoutGlobalLock(bool residue) =>
        DesktopCollapsedVisualTreeTests.RunAsync(async _ =>
        {
            using var temp = new TestTempDir();
            var (root, config) = await CreateStoreAsync(temp, false);
            var global = Path.Combine(root, SessionStoreMigration.LeaseFileName);
            File.Delete(global);
            var id = Guid.NewGuid().ToString("N");
            var model = new SessionModelIdentity("test", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);
            var session = new ChatSession(id, temp.Root, model, DateTimeOffset.UtcNow);
            var context = new ConversationContext(new ContextOptions { ContextWindowTokens = 64000 });
            context.Append(ChatMessage.System("system"));
            await new LegacyJsonlFixture(root, id).CommitAsync(session, context, default);
            await File.WriteAllTextAsync(Path.Combine(root, id + ".lock"), "");
            var pending = Directory.CreateDirectory(Path.Combine(root, ".pending-session-deletions"));
            if (residue) pending.CreateSubdirectory("unknown");
            var factory = new DesktopSessionFactory((_, _) => throw new AssertionException("Unexpected model"),
                                                    new Credentials(), userConfigPath: config);
            await using var vm = new MainWindowViewModel(factory, config);
            await vm.InitializeAsync();
            var panel = vm.Maintenance;
            Assert.That(vm.IsMigrationOpen && vm.StoreBlocked, Is.True);
            Assert.That(File.Exists(global), Is.False);
            Assert.That(panel.Upgrade.CanExecute(null), Is.EqualTo(!residue), panel.Message);
            if (residue)
            {
                Assert.That(panel.Guidance, Does.Contain("缺少").And.Contain("待删除"));
                return;
            }
            Assert.That(panel.PrimaryLabel, Is.EqualTo("备份并迁移"));
            await panel.Upgrade.ExecuteAsync();
            Assert.That(vm.RuntimeForStore(root)?.IsReadOnly, Is.False, panel.Message);
            Assert.That(vm.IsMigrationOpen || vm.StoreBlocked, Is.False);
            Assert.That(Directory.Exists(Path.Combine(panel.Backup, "trial")), Is.True);
        });

    [TestCase(false)]
    [TestCase(true)]
    public Task RecheckReopensExternallyMigratedStoreOnlyAfterWritableOpen(bool invalidConfig) =>
        DesktopCollapsedVisualTreeTests.RunAsync(async _ =>
    {
        using var temp = new TestTempDir();
        var (root, config) = await CreateStoreAsync(temp, false);
        var factory = new DesktopSessionFactory((_, _) => throw new AssertionException("Unexpected model"),
                                                new Credentials(), userConfigPath: config);
        var opens = 0;
        await using var vm = new MainWindowViewModel(factory, config)
        {
            BeforeRuntimeOpenForTests = () =>
            {
                if (++opens == 2 && !invalidConfig) throw new IOException("retry denied");
            }
        };
        await vm.InitializeAsync();
        var panel = vm.Maintenance;
        Assert.That(vm.IsMigrationOpen && vm.StoreBlocked, Is.True);
        var service = new SessionContentMaintenance(root);
        var backup = Path.Combine(temp.Root, "external");
        Assert.That((await service.PrepareAsync(backup, default)).ExitCode, Is.Zero);
        Assert.That((await service.MigrateAsync(backup, default)).State, Is.EqualTo(MigrationState.S7));

        var validConfig = await File.ReadAllTextAsync(config);
        if (invalidConfig) await File.WriteAllTextAsync(config, """{"settings":{"permissions":false}}""");
        await panel.Inspect.ExecuteAsync();
        Assert.That(vm.IsMigrationOpen && vm.StoreBlocked, Is.True);
        if (invalidConfig)
        {
            Assert.That(opens, Is.EqualTo(1));
            Assert.That(vm.Notice, Does.Contain("settings.permissions must be an object"));
            Assert.That(panel.Message, Does.Contain(vm.Notice));
            await File.WriteAllTextAsync(config, validConfig);
        }
        else Assert.That(panel.Message, Does.Contain("retry denied"));
        Assert.That(panel.Backup, Is.EqualTo(backup));
        await panel.Inspect.ExecuteAsync();
        Assert.That(vm.RuntimeForStore(root)?.IsReadOnly, Is.False, panel.Message);
        Assert.That(vm.StoreBlocked, Is.False);
        Assert.That(vm.IsMigrationOpen, Is.False);
        Assert.That(panel.Message, Does.Not.Contain("启动时").And.Not.Contain("retry denied"));
        await panel.Inspect.ExecuteAsync();
        Assert.That(opens, Is.EqualTo(invalidConfig ? 2 : 3));
    });

    [Test]
    public Task FailedPreparationLeavesLegacyStoreBlocked() =>
        DesktopCollapsedVisualTreeTests.RunAsync(async _ =>
    {
        using var temp = new TestTempDir();
        var (root, config) = await CreateStoreAsync(temp, false);
        var factory = new DesktopSessionFactory((_, _) => throw new AssertionException("Unexpected model"),
                                                new Credentials(), userConfigPath: config);
        await using var vm = new MainWindowViewModel(factory, config);
        await vm.InitializeAsync();
        var panel = vm.Maintenance;
        panel.Backup = Path.Combine(root, "nested");
        Assert.That(panel.Upgrade.CanExecute(null), Is.True);
        await panel.Upgrade.ExecuteAsync();
        Assert.That(panel.Heading, Is.EqualTo("操作未完成"), panel.Message);
        Assert.That(panel.Upgrade.CanExecute(null), Is.False);
        Assert.That(vm.IsMigrationOpen && vm.StoreBlocked, Is.True);
        var status = await new SessionContentMaintenance(root).InspectAsync(default);
        Assert.That(status.State, Is.EqualTo(MigrationState.S1));
        Assert.That(status.Evidence, Is.Null);
    });

    [Test]
    public async Task UpgradeResumesExistingBackup()
    {
        using var temp = new TestTempDir();
        var backup = Path.Combine(temp.Root, "existing");
        var actions = new List<string>();
        var panel = new StoreMaintenanceViewModel((action, path, _) =>
        {
            actions.Add(action);
            if (action == "resume") Assert.That(path, Is.EqualTo(backup));
            return Task.FromResult(new MaintenanceResult(MigrationState.S4, "", ["status", "resume"], null, null, null,
                new MaintenanceEvidence(temp.Root, backup, "S1", "", "", null, null, null, null, null, "")));
        });
        await panel.StartAsync(temp.Root);
        await panel.Upgrade.ExecuteAsync();
        Assert.That(actions, Is.EqualTo(new[] { "status", "resume" }));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public Task BlockedStoreCanMigrateAndPreviewWithoutModel(bool organized, bool guided) =>
        DesktopCollapsedVisualTreeTests.RunAsync(async window =>
    {
        using var temp = new TestTempDir();
        var (root, config) = await CreateStoreAsync(temp, organized);
        var calls = 0;
        var factory = new DesktopSessionFactory((_, _) => { calls++; return new OfflineClient(); }, new Credentials(),
                                                userConfigPath: config);
        await using var vm = new MainWindowViewModel(factory, config);
        await vm.InitializeAsync();
        Assert.That(vm.StoreBlocked, Is.True, vm.Notice);
        var panel = vm.Maintenance;
        Assert.That(vm.Settings.Maintenance, Is.SameAs(panel));
        var shell = new MainWindow(vm);
        var entries = shell.GetLogicalDescendants().OfType<StoreMaintenanceView>().ToArray();
        Assert.That(entries.Length, Is.EqualTo(1));
        Assert.That(vm.IsMigrationOpen, Is.True);
        Assert.That(vm.Notice, Does.Not.Contain("MigrationDiagnostic"));
        Assert.That(panel.HasPlan, Is.True, panel.Message);
        Assert.That(panel.Summary, Does.Contain("0 个会话"));
        Assert.That(Path.GetDirectoryName(panel.Backup), Is.EqualTo(temp.Root));
        Assert.That(Directory.Exists(panel.Backup), Is.False);
        Assert.That(entries.All(view => ReferenceEquals(view.DataContext, panel)), Is.True);
        window.Content = new StoreMaintenanceView { DataContext = panel };
        window.UpdateLayout();
        var workspace = Directory.CreateDirectory(Path.Combine(temp.Root, "work")).FullName;
        var request = new DesktopSessionRequest(workspace, ProfileName: "chat", ModelId: "test");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeOpenForMaintenanceTests = () => release.Task;
        using var cancel = new CancellationTokenSource();
        var opening = factory.OpenAsync(request, _ => ValueTask.CompletedTask, null, cancel.Token);
        var inspecting = panel.Inspect.ExecuteAsync();
        Assert.That(inspecting.IsCompleted, Is.False);
        Assert.That(factory.MaintenanceActive, Is.True);
        cancel.Cancel();
        release.SetResult();
        await Assert.CatchAsync<OperationCanceledException>(async () => await opening);
        await inspecting;
        factory.BeforeOpenForMaintenanceTests = null;
        if (!guided)
        {
            var custom = Path.Combine(temp.Root, "backup");
            panel.Backup = custom;
            await panel.Inspect.ExecuteAsync();
            await panel.Inspect.ExecuteAsync();
            Assert.That(panel.Backup, Is.EqualTo(custom));
        }
        panel.Restore = Path.Combine(temp.Root, "restored");
        Assert.That(panel.Prepare.CanExecute(null), Is.True, panel.Message);
        Assert.That(panel.Resume.CanExecute(null), Is.False);
        Assert.That(panel.Confirm.CanExecute(null), Is.False);
        vm.SelectedSession!.Draft = "offline";
        var preparing = (guided ? panel.Upgrade : panel.Prepare).ExecuteAsync();
        Assert.That(vm.SelectedSession.SendCommand.CanExecute(null), Is.False);
        Assert.That(panel.Upgrade.CanExecute(null), Is.False);
        vm.CloseOverlay();
        Assert.That(vm.IsMigrationOpen, Is.True);
        await preparing;
        Assert.That(panel.Message, Does.Contain(organized ? "origin=S2" : "origin=S1"));
        if (!guided)
        {
            Assert.That(panel.PrimaryLabel, Is.EqualTo("继续迁移"));
            await panel.Migrate.ExecuteAsync();
        }
        Assert.That(Directory.Exists(panel.Backup), Is.True);
        Assert.That(vm.RuntimeForStore(root), Is.Not.Null, panel.Message);
        Assert.That(vm.StoreBlocked, Is.False);
        Assert.That(vm.IsMigrationOpen, Is.False);
        Assert.That(panel.Confirm.CanExecute(null), Is.False);
        await panel.Preview.ExecuteAsync();
        Assert.That(panel.Message, Does.Contain("post_cutover_write_count"));
        Assert.That(Directory.Exists(panel.Restore), Is.False);
        Assert.That(panel.Confirm.CanExecute(null), Is.True, panel.Message);
        await panel.Confirm.ExecuteAsync();
        Assert.That(Directory.Exists(panel.Restore), Is.True, panel.Message);
        Assert.That(panel.Confirm.CanExecute(null), Is.False);
        Assert.That(calls, Is.Zero);
        Assert.That(factory.AdmissionsClosed, Is.False);
        await using var session = await factory.OpenAsync(request, _ => ValueTask.CompletedTask, null, default);
        var turn = await session.Host.SubmitTurnAsync("offline", default);
        Assert.That(turn.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        shell.DataContext = null;
    });

    private sealed class Credentials : ICredentialStore
    {
        public bool IsSupported => true;
        public void Save(string targetName, string secret) => throw new InvalidOperationException();
        public string Read(string targetName) => "offline";
        public bool Delete(string targetName) => throw new InvalidOperationException();
    }

    private sealed class OfflineClient : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
        {
            await Task.CompletedTask;
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "done" };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    [Test]
    public async Task BlockedProbeNeverOffersUpgrade()
    {
        using var temp = new TestTempDir();
        var actions = new List<string>();
        var panel = new StoreMaintenanceViewModel((action, _, _) =>
        {
            actions.Add(action);
            return Task.FromResult(new MaintenanceResult(MigrationState.S9, "Rejected", ["status"],
                "DatabaseSidecar", "InconsistentMigrationState", null));
        });
        await panel.StartAsync(temp.Root);
        await panel.Upgrade.ExecuteAsync();
        Assert.That(actions, Is.EqualTo(new[] { "status" }));
        Assert.That(panel.HasPlan, Is.False);
        Assert.That(panel.Guidance, Does.Contain("退出其他"));
        Assert.That(panel.Backup, Is.Empty);
    }

    [Test]
    public async Task CommandsFollowAuthority([Values] MigrationState current)
    {
        var panel = new StoreMaintenanceViewModel((_, _, _) => Task.FromResult(
            new MaintenanceResult(current, "", SessionContentMaintenance.Actions(current, true), null, null, null)))
            { Backup = Path.GetTempPath(), Restore = Path.GetTempPath() };
        await panel.Inspect.ExecuteAsync();
        Assert.That(panel.Prepare.CanExecute(null), Is.EqualTo(current is MigrationState.S1 or MigrationState.S2));
        Assert.That(panel.Migrate.CanExecute(null), Is.EqualTo(current is MigrationState.S1 or MigrationState.S2));
        Assert.That(panel.Abort.CanExecute(null), Is.EqualTo(current is MigrationState.S3 or MigrationState.S4));
        Assert.That(panel.Resume.CanExecute(null), Is.EqualTo(current is MigrationState.S3 or MigrationState.S4 or MigrationState.S5));
        Assert.That(panel.Preview.CanExecute(null), Is.EqualTo(current == MigrationState.S7));
        Assert.That(panel.Confirm.CanExecute(null), Is.False);
    }
}
