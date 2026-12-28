using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>在 SQLite v3 权威库中创建三个已注册项目与一个未注册工作区，供侧栏刷新测试重开。</para>
///     <para>Creates three registered projects and an unregistered workspace in SQLite v3 for sidebar refresh tests.</para>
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

    private bool Legacy { get; init; }

    private DesktopSessionFactory Factory => new((_, _) => new QueuedChatClient(), new Credentials(), Config);

    public MainWindowViewModel Window() => new(Factory, Config, action =>
    {
        action();
        return ValueTask.CompletedTask;
    }) { UseLegacyStoreForTests = Legacy };

    public static async Task<SidebarProjectFixture> CreateAsync(string prefix, bool legacy = false)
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
        var database = legacy ? null : await DesktopSessionHistory.DatabaseAsync(store);
        async Task<string> CreateProjectAsync(string rootPath)
        {
            var project = database is null
                ? await ProjectStore.GetOrCreateAsync(ProjectStore.FilePath(store), rootPath, null, CancellationToken.None)
                : await SessionStoreRuntimeOrganization.GetOrCreateProjectAsync(database, rootPath, null, CancellationToken.None);
            return project.Id;
        }

        var fixture = new SidebarProjectFixture
        {
            Legacy          = legacy,
            First           = first,
            Second          = second,
            Third           = third,
            Scratch         = scratch,
            Store           = store,
            Config          = Path.Combine(root, "user.json"),
            FirstProjectId  = await CreateProjectAsync(first),
            SecondProjectId = await CreateProjectAsync(second),
            ThirdProjectId  = await CreateProjectAsync(third)
        };
        await DesktopOfflineConfig.SaveAsync(fixture.Config, store, Identity.Endpoint);
        return fixture;
    }

    internal async Task<string> SeedAsync(string root, string project, int index, CancellationToken token) =>
        await WriteSessionAsync(Store, root, project, "sidebar invariants harness", "input " + index, token, Legacy);

    internal static async Task<string> WriteSessionAsync(
        string store, string workspaceRoot, string? projectId, string prompt, string input, CancellationToken cancellationToken, bool legacy = false)
    {
        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspaceRoot, Identity, null, projectId,
                                      projectId is null
                                          ? SessionProjectAssignmentState.NoProject
                                          : SessionProjectAssignmentState.Project);
        var client = new QueuedChatClient();
        client.EnqueueText("offline answer");
        if (legacy)
            await DesktopSessionHistory.SubmitAsync(store, session, client, prompt, input, cancellationToken);
        else
            await DesktopSessionHistory.SubmitV3Async(store, session, client, prompt, input, cancellationToken);
        return session.Id;
    }

    internal static async Task ShiftActivityAsync(string store, string sessionId, int hours)
    {
        var db = await DesktopSessionHistory.DatabaseAsync(store);
        var rows = await MainWindowViewModel.ReadContentRowsAsync(db, 100, CancellationToken.None);
        Assert.That(rows.Single(row => row.Summary?.Id == sessionId).Summary, Is.Not.Null);
        await using var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE session SET last_activity_utc = last_activity_utc + $delta WHERE session_id = $id";
        command.Parameters.AddWithValue("$delta", hours * 3_600_000);
        command.Parameters.AddWithValue("$id", sessionId);
        Assert.That(await command.ExecuteNonQueryAsync(), Is.EqualTo(1));
    }

    internal sealed class Credentials : ICredentialStore
    {
        public bool IsSupported => true;

        public string? Read(string targetName) => "offline-fixture-key";

        public void Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool Delete(string targetName) => throw new NotSupportedException();
    }
}
