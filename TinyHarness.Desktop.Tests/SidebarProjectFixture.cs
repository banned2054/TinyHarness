using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>创建三个已注册项目与一个未注册工作区，供侧栏刷新测试重开。</para>
///     <para>Creates three registered projects and an unregistered workspace for sidebar refresh tests.</para>
/// </summary>
internal sealed class SidebarProjectFixture
{
    public static readonly SessionModelIdentity Identity =
        new("offline", "https://offline.invalid/v1", ChatApiKind.ChatCompletions);

    public required string First           { get; init; }
    public required string Second          { get; init; }
    public required string Third           { get; init; }
    public required string Scratch         { get; init; }
    public required string Store           { get; init; }
    public required string Config          { get; init; }
    public required string FirstProjectId  { get; init; }
    public required string SecondProjectId { get; init; }
    public required string ThirdProjectId  { get; init; }

    private DesktopSessionFactory Factory => new((_, _) => new QueuedChatClient(), new Credentials(), Config);

    public MainWindowViewModel Window() => new(Factory, Config, action =>
    {
        action();
        return ValueTask.CompletedTask;
    });

    public static async Task<SidebarProjectFixture> CreateAsync(string prefix)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var store = Path.Combine(root, "sessions");
        Directory.CreateDirectory(store);
        var first   = Path.Combine(root, "work-a");
        var second  = Path.Combine(root, "work-b");
        var third   = Path.Combine(root, "work-c");
        var scratch = Path.Combine(root, "scratch");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        Directory.CreateDirectory(third);
        Directory.CreateDirectory(scratch);
        var firstProject = await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(store), first, null,
                                                               CancellationToken.None);
        var secondProject = await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(store), second, null,
                                                                CancellationToken.None);
        var thirdProject = await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(store), third, null,
                                                               CancellationToken.None);
        var fixture = new SidebarProjectFixture
        {
            First           = first,
            Second          = second,
            Third           = third,
            Scratch         = scratch,
            Store           = store,
            Config          = Path.Combine(root, "user.json"),
            FirstProjectId  = firstProject.Id,
            SecondProjectId = secondProject.Id,
            ThirdProjectId  = thirdProject.Id
        };
        await DesktopOfflineConfig.SaveAsync(fixture.Config, store, Identity.Endpoint);
        return fixture;
    }

    internal static async Task<string> WriteSessionAsync(
        string store, string workspaceRoot, string? projectId, string prompt, string input, CancellationToken cancellationToken)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspaceRoot, Identity, null, projectId,
                                      projectId is null
                                          ? SessionProjectAssignmentState.NoProject
                                          : SessionProjectAssignmentState.Project);
        var client = new QueuedChatClient();
        client.EnqueueText("offline answer");
        await DesktopSessionHistory.SubmitAsync(store, session, client, prompt, input, cancellationToken);
        return session.Id;
    }

    public async Task ReconcileAsync()
    {
        await new SessionIndexReconciler(new SessionIndexStore(Store)).ReconcileAsync(CancellationToken.None);
    }

    internal sealed class Credentials : ICredentialStore
    {
        public bool IsSupported => true;

        public string? Read(string targetName) => "offline-fixture-key";

        public void Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
