using System.Text.Json;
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
    internal static async Task DeleteHistoryRootAsync(string root)
    {
        // 展开组触发的后台读取可能仍在释放 SQLite 文件句柄，只重试共享冲突。
        for (var attempt = 0; Directory.Exists(root); attempt++)
        {
            try
            {
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32 && attempt < 40)
            {
                await Task.Delay(50);
            }
        }
    }

    internal static async Task<SessionContentStoreWriter> TimelineWriterAsync(string store, string id, bool reopen = false)
    {
        var content = new SessionContentIncrementalStore(await DatabaseAsync(store));
        try
        {
            return reopen
                ? await SessionContentStoreWriter.OpenExistingAsync(content, id, null, true, default)
                : new SessionContentStoreWriter(content, id, ownsStore : true);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

    // 合成分页数据直接提交时间线事实，控制记录写入器不会持久化独立 history 记录。
    internal static async Task<IReadOnlyList<SessionLogRecord>> AppendTimelineAsync(
        this SessionContentStoreWriter writer, IReadOnlyList<SessionLogRecord> records, CancellationToken token)
    {
        var facts = new List<SessionContentFact>
        {
            new RecordControlEventFact("audit", JsonSerializer.Serialize(new { imported = records.Count }), Guid.NewGuid().ToString("N"))
        };
        var appended = new List<SessionLogRecord>();
        var items = records.Select(record => record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!).ToArray();
        if (items.Any(item => item.Kind == SessionHistoryKind.Tool) && items.Select(item => item.RunId).Distinct().Count() > 1)
        {
            foreach (var run in items.Zip(records).GroupBy(pair => pair.First.RunId))
                appended.AddRange(await writer.AppendTimelineAsync(run.Select(pair => pair.Second).ToArray(), token));
            return appended;
        }
        var ordinal = await SeedOwnersAsync(writer, items, token);
        foreach (var (record, item) in records.Zip(items))
        {
            var id = item.ImageInput is { } image ? $"{writer.SessionId}:image-input:{image.Id:N}"
                : string.IsNullOrEmpty(item.Id) ? Guid.NewGuid().ToString("N") : item.Id;
            if (item.Kind == SessionHistoryKind.Tool)
            {
                var run = item.RunId!;
                var invocation = item.InvocationId!;
                var name = item.ToolName!;
                var call = item.CallId!;
                facts.Add(new DeclareToolCallFact(item.TurnId, run, invocation, call, ordinal, ordinal++, name,
                                                  id, item.ArgumentsJson ?? "{}", id + "-declare"));
                facts.Add(new PrepareToolCallFact(item.TurnId, run, invocation, call, name, item.Capability!,
                                                  item.Summary ?? name, false, id + "-prepare"));
                if (item.NotStartedReason is { } reason)
                    facts.Add(new SettleToolKnownNotStartedFact(item.TurnId, run, invocation, reason, null, id + "-skip"));
                else
                    facts.Add(new SettleToolConfirmedResultFact(item.TurnId, run, invocation, item.Succeeded == true,
                        item.Text, item.Text, item.Stdout, item.Stderr, item.ExitCode, item.TimedOut, item.OutputTruncated, null, id + "-result"));
            }
            else
            {
                var run = item.Kind == SessionHistoryKind.User ? null : item.RunId;
                facts.Add(new RecordImportedTimelineEntryFact(item.TurnId, run, id, item.Kind, item.Text, item.Reasoning,
                                                               item.ImageInput?.Id.ToString("N")));
            }
            appended.Add(record with { Id = id });
        }
        var receipt = await writer.CommitRecorderBatchAsync(facts, 0, null, token);
        for (var i = 0; i < appended.Count; i++)
        {
            var item = items[i] with { Id = appended[i].Id, Sequence = receipt.CommitPosition };
            appended[i] = appended[i] with { Payload = JsonSerializer.SerializeToElement(item, SessionHistoryJsonContext.Default.SessionHistoryItem) };
        }
        return appended;
    }

    private static async Task<int> SeedOwnersAsync(SessionContentStoreWriter writer, SessionHistoryItem[] items, CancellationToken token)
    {
        await using var connection = await writer.Database.OpenVerifiedV3ConnectionAsync(token);
        using var tx = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.Parameters.AddWithValue("$id", writer.SessionId);
        command.CommandText = "SELECT COUNT(*) FROM tool_call WHERE session_id=$id";
        var count = Convert.ToInt32(await command.ExecuteScalarAsync(token));
        foreach (var turn in items.GroupBy(item => item.TurnId))
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", writer.SessionId);
            command.Parameters.AddWithValue("$turn", turn.Key);
            command.CommandText = "SELECT 1 FROM session_turn WHERE session_id=$id AND turn_id=$turn";
            if (await command.ExecuteScalarAsync(token) is null)
            {
                var input = turn.FirstOrDefault(item => item.Kind == SessionHistoryKind.User)?.Text ?? "question";
                var blob = SessionContentBlobStore.PutOrShare(connection, tx, writer.SessionId, SessionContentSourceScope.UserInput,
                    $"turn:{turn.Key}", input, 1)!.Value;
                command.Parameters.AddWithValue("$input", blob.ContentId);
                command.CommandText = """
                    INSERT INTO session_turn(session_id,turn_id,turn_order,user_input_content_id,created_commit_pos,created_utc)
                    SELECT $id,$turn,COALESCE(MAX(turn_order),-1)+1,$input,1,1 FROM session_turn WHERE session_id=$id
                    """;
                await command.ExecuteNonQueryAsync(token);
            }
            var runParameter = command.Parameters.Add("$run", Microsoft.Data.Sqlite.SqliteType.Text);
            foreach (var run in turn.Select(item => item.RunId).OfType<string>().Distinct())
            {
                runParameter.Value = run;
                command.CommandText = """
                    INSERT INTO session_run(session_id,turn_id,run_id,run_order,started_commit_pos,started_utc)
                    SELECT $id,$turn,$run,COALESCE(MAX(run_order),-1)+1,1,1 FROM session_run WHERE session_id=$id AND turn_id=$turn
                    ON CONFLICT(session_id,run_id) DO NOTHING
                    """;
                await command.ExecuteNonQueryAsync(token);
            }
        }
        if (items.FirstOrDefault(item => item.Kind == SessionHistoryKind.Tool) is { } tool)
        {
            command.CommandText = "UPDATE session SET active_run_id=$run WHERE session_id=$id";
            command.Parameters["$run"].Value = tool.RunId!;
            await command.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        return count;
    }

    internal static async Task MigrateAsync(string store)
    {
        using (File.Open(Path.Combine(store, SessionStoreMigration.LeaseFileName), FileMode.OpenOrCreate)) { }
        var backup = store + ".test-backup";
        Directory.CreateDirectory(backup);
        var service = new SessionContentMaintenance(store);
        var prepared = await service.PrepareAsync(backup, default);
        Assert.That(prepared.ExitCode, Is.Zero, prepared.ToString());
        var migrated = await service.MigrateAsync(backup, default);
        Assert.That(migrated.ExitCode, Is.Zero, migrated.ToString());
    }

    internal static async Task<SessionContentLockedWriter> WriterAsync(string store, string id)
    {
        var content = new SessionContentIncrementalStore(await DatabaseAsync(store));
        try
        {
            return SessionContentIsolatedRuntime.CreateLockedWriter(content, id, ownsStore : true);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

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
        return await catalog.ReadSegmentedWindowAsync(new HistoryWindowRequest(HistoryWindowDirection.Tail, null, 50,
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
        ChatSession session, ISessionStoreWriter writer, IChatCompletionClient client, string prompt) =>
        new(session, new ConversationContext(new ContextOptions()),
            new AgentOptions { Model = "offline", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry([]), prompt, sessionWriter: writer);
}
