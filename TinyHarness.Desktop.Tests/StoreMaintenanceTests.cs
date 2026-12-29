using Avalonia.LogicalTree;
using NUnit.Framework;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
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
    [TestCase(false)]
    [TestCase(true)]
    public Task BlockedStoreCanMigrateAndPreviewWithoutModel(bool organized) => DesktopCollapsedVisualTreeTests.RunAsync(async window =>
    {
        using var temp = new TestTempDir();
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
        Assert.That(entries.Length, Is.EqualTo(2));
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
        panel.Backup = Path.Combine(temp.Root, "backup");
        panel.Restore = Path.Combine(temp.Root, "restored");
        Assert.That(panel.Prepare.CanExecute(null), Is.True, panel.Message);
        Assert.That(panel.Resume.CanExecute(null), Is.False);
        Assert.That(panel.Confirm.CanExecute(null), Is.False);
        vm.SelectedSession!.Draft = "offline";
        var preparing = panel.Prepare.ExecuteAsync();
        Assert.That(vm.SelectedSession.SendCommand.CanExecute(null), Is.False);
        await preparing;
        Assert.That(panel.Message, Does.Contain(organized ? "origin=S2" : "origin=S1"));
        await panel.Migrate.ExecuteAsync();
        Assert.That(vm.RuntimeForStore(root), Is.Not.Null, panel.Message);
        Assert.That(vm.StoreBlocked, Is.False);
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
