using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>通过真实宿主与日志写入器准备可重开的测试历史（支持显式旧 JSONL 与生产 SQLite v3）。</para>
///     <para>Seeds reopenable test histories through the session host and either the legacy JSONL writer or production SQLite v3 store.</para>
/// </summary>
internal static class DesktopSessionHistory
{
    internal static async Task SubmitAsync(string store, ChatSession session, IChatCompletionClient client,
                                           string prompt, string input, CancellationToken cancellationToken)
    {
        using var writer = new SessionStoreWriter(store, session.Id);
        using var host = CreateHost(session, writer, client, prompt);
        await host.SubmitTurnAsync(input, cancellationToken);
    }

    internal static async Task<SessionContentDatabase> DatabaseAsync(string store, CancellationToken token = default) =>
        (await SessionStoreRuntime.OpenOrInitializeAsync(store, token)).Database;

    internal static async Task<PersistedSession> ReadAsync(string store, string id, CancellationToken token) =>
        await SessionContentIsolatedRuntime.ReadPersistedSessionAsync(await DatabaseAsync(store, token), id, token);

    internal static async Task<HistoryWindow> WindowAsync(string store, string id, CancellationToken token)
    {
        var catalog = await SessionHistoryCatalog.OpenContentAsync(await DatabaseAsync(store, token), id, token);
        return await catalog.ReadWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 50,
                                                                      SessionHistoryReader.MaxPageBytes), token);
    }

    internal static async Task<string[]> SessionIdsAsync(string store)
    {
        var db = await DatabaseAsync(store);
        await using var connection = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT session_id FROM session ORDER BY session_id";
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        return ids.ToArray();
    }

    internal static async Task CommitAsync(string store, ChatSession session)
    {
        await using var content = new SessionContentIncrementalStore(await DatabaseAsync(store));
        using var writer = SessionContentIsolatedRuntime.CreateLockedWriter(content, session.Id);
        var context = new ConversationContext(new ContextOptions());
        context.Append(TinyHarness.Core.Models.ChatCompletions.ChatMessage.System("offline"));
        await writer.CommitAsync(session, context, CancellationToken.None);
    }

    internal static async Task<SessionStoreRuntimeResult> SubmitV3Async(
        string store, ChatSession session, IChatCompletionClient client,
        string prompt, string input, CancellationToken cancellationToken)
    {
        var runtime = await SessionStoreRuntime.OpenOrInitializeAsync(store, cancellationToken);
        if (session.ProjectAssignmentState == SessionProjectAssignmentState.Project && session.ProjectId is { } pid)
            await SessionStoreRuntimeOrganization.TryInitializeProjectPlacementAsync(
                runtime.Database, session.Id, pid, cancellationToken);
        else if (session.ProjectAssignmentState == SessionProjectAssignmentState.NoProject)
            await SessionStoreRuntimeOrganization.SetPlacementAsync(
                runtime.Database, session.Id, null, cancellationToken);

        await using var contentStore = new SessionContentIncrementalStore(runtime.Database);
        using var writer = SessionContentIsolatedRuntime.CreateLockedWriter(contentStore, session.Id);
        using var host = new ChatSessionHost(
            session, new ConversationContext(new ContextOptions()),
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry([]), prompt, sessionWriter : writer);
        await host.SubmitTurnAsync(input, cancellationToken);
        return runtime;
    }

    internal static ChatSessionHost CreateHost(
        ChatSession session, SessionStoreWriter writer, IChatCompletionClient client, string prompt) =>
        new(session, new ConversationContext(new ContextOptions()),
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry([]), prompt, sessionWriter: writer);
}
