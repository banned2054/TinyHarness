using System.Text.Json;
using TinyHarness.Cli.Models;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Cli.Commands;

/// <summary>
///     <para>提供会话日志的只读离线检查和显式项目归属初始化。</para>
///     <para>Provides read-only offline log inspection and explicit project ownership initialization.</para>
/// </summary>
/// <remarks>
///     <para>不解析 API key、不调用模型、不启动工具或写入工作区；list 报告损坏条目，show 拒绝损坏与未知格式。</para>
///     <para>
///         Resolves no API keys, calls no models, starts no tools, and writes no workspace files;
///         list reports damaged entries, while show rejects damage and unknown formats.
///     </para>
/// </remarks>
internal static class SessionCommand
{
    public static async Task<int> ExecuteAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken) => options.Subcommand switch
    {
        "list" => await ListAsync(context, cancellationToken).ConfigureAwait(false),
        "show" => await ShowAsync(context, options.Primary!, cancellationToken).ConfigureAwait(false),
        "initialize-projects" => await InitializeProjectsAsync(context, options.Primary, cancellationToken)
           .ConfigureAwait(false),
        _ => throw new InvalidOperationException($"Unknown session subcommand '{options.Subcommand}'.")
    };

    /// <summary>
    ///     <para>列出持久会话；索引可用时按摘要轻量列举，索引缺失或不可用时退回完整扫描，报告损坏条目后继续。</para>
    ///     <para>
    ///         Lists persisted sessions; summaries back the list while the index is available, and a full scan takes
    ///         over when it is missing or unusable, reporting damaged entries without stopping.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         本命令只读：索引不可用时按完整扫描降级并保持既有输出与错误契约，不在列表路径创建或重建索引文件。
    ///     </para>
    ///     <para>
    ///         The command stays read-only: an unusable index degrades to the full scan with the existing output and
    ///         error contract, and the list path never creates or rebuilds index files.
    ///     </para>
    /// </remarks>
    private static async Task<int> ListAsync(CommandContext context, CancellationToken cancellationToken)
    {
        var io       = context.Io;
        var storeDir = await ResolveStoreDirectoryAsync(context, cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"Session store: {storeDir}", cancellationToken).ConfigureAwait(false);
        if (!Directory.Exists(storeDir) || !Directory.EnumerateFileSystemEntries(storeDir).Any())
        {
            await io.WriteLineAsync("  (no stored sessions)", cancellationToken).ConfigureAwait(false);
            return 0;
        }

        SessionStoreRuntimeResult runtime;
        try
        {
            runtime = await SessionStoreRuntime.OpenExistingAsync(storeDir, cancellationToken)
                                               .ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex)
        {
            await io.WriteErrorLineAsync(ex.Message, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        if (runtime.Warning is { Length: > 0 } warning)
            await io.WriteErrorLineAsync($"warning: {warning} (read-only)", cancellationToken).ConfigureAwait(false);

        var projects = await ReadV3ProjectsAsync(io, runtime.Database, cancellationToken).ConfigureAwait(false);
        await using var conn = await runtime.Database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                            .ConfigureAwait(false);
        using var tx = conn.BeginTransaction(deferred : true);
        var wroteAny = false;
        SessionContentSessionListCursor? cursor = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = SessionContentQueryStore.ListSessions(conn, tx, 200, cursor);
            if (page.Items.Count > 0)
            {
                // 单页批量查询归属与轮次数，避免全量驻留内存与逐行 N+1 SQL。
                var detailsById = ReadSessionPageDetails(conn, tx, page.Items);
                foreach (var item in page.Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    wroteAny = true;
                    detailsById.TryGetValue(item.SessionId, out var detail);
                    var updated = DateTimeOffset.FromUnixTimeMilliseconds(item.UpdatedUtc).LocalDateTime;
                    var label = PlacementProjectLabel(detail.State, detail.ProjectId, projects);
                    await io
                         .WriteLineAsync($"  {item.SessionId}  updated {updated:yyyy-MM-dd HH:mm:ss}" +
                                         $"  turns {detail.TurnCount}  {item.WorkspaceRoot}"          +
                                         $"  project {TerminalDisplay.Format(label)}",
                                         cancellationToken).ConfigureAwait(false);
                }
            }

            cursor = page.NextCursor;
        } while (cursor is not null);

        if (!wroteAny)
            await io.WriteLineAsync("  (no stored sessions)", cancellationToken).ConfigureAwait(false);

        return 0;
    }

    private static Dictionary<string, (int TurnCount, string? ProjectId, SessionProjectAssignmentState State)>
        ReadSessionPageDetails(
            Microsoft.Data.Sqlite.SqliteConnection conn,
            Microsoft.Data.Sqlite.SqliteTransaction tx,
            IReadOnlyList<SessionContentSessionListItem> items)
    {
        var result = new Dictionary<string, (int, string?, SessionProjectAssignmentState)>(
            items.Count, StringComparer.Ordinal);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var placeholders = new string[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var param = $"$s{i}";
            placeholders[i] = param;
            cmd.Parameters.AddWithValue(param, items[i].SessionId);
        }

        cmd.CommandText = $"""
            SELECT s.session_id,
                   p.session_id,
                   p.project_id,
                   (SELECT COUNT(*) FROM session_turn t WHERE t.session_id = s.session_id AND t.created_commit_pos <= s.last_commit_position)
            FROM session s
            LEFT JOIN session_placement p ON p.session_id = s.session_id
            WHERE s.session_id IN ({string.Join(", ", placeholders)});
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var sessionId = reader.GetString(0);
            var hasPlacement = !reader.IsDBNull(1);
            var projectId = reader.IsDBNull(2) ? null : reader.GetString(2);
            var state = !hasPlacement ? SessionProjectAssignmentState.PendingInitialization :
                        projectId is null ? SessionProjectAssignmentState.NoProject :
                        SessionProjectAssignmentState.Project;
            var turns = reader.GetInt32(3);
            result[sessionId] = (turns, projectId, state);
        }

        return result;
    }

    /// <summary>
    ///     <para>显示会话日志的检查视图；不存在或读取被拒绝时返回 1。</para>
    ///     <para>Shows a session-log inspection view; returns 1 if absent or reading is rejected.</para>
    /// </summary>
    private static async Task<int> ShowAsync(
        CommandContext context, string sessionId, CancellationToken cancellationToken)
    {
        var io       = context.Io;
        var storeDir = await ResolveStoreDirectoryAsync(context, cancellationToken).ConfigureAwait(false);
        var redactor = new DisplaySecretRedactor(null);
        if (!SessionStorePaths.IsValidSessionId(sessionId))
        {
            await io.WriteErrorLineAsync($"Invalid session id '{sessionId}'.", cancellationToken).ConfigureAwait(false);
            return 1;
        }

        if (!Directory.Exists(storeDir) || !Directory.EnumerateFileSystemEntries(storeDir).Any())
        {
            await io.WriteErrorLineAsync($"No session '{sessionId}' found in '{storeDir}'.", cancellationToken)
                    .ConfigureAwait(false);
            return 1;
        }

        var normalizedId = sessionId.ToLowerInvariant();
        try
        {
            var runtime = await SessionStoreRuntime.OpenExistingAsync(storeDir, cancellationToken, normalizedId)
                                                   .ConfigureAwait(false);
            if (runtime.Warning is { Length: > 0 } warning)
                await io.WriteErrorLineAsync($"warning: {warning} (read-only)", cancellationToken)
                        .ConfigureAwait(false);

            var catalog = await SessionHistoryCatalog.OpenContentAsync(runtime.Database, normalizedId, cancellationToken)
                                                     .ConfigureAwait(false);
            var session = catalog.Metadata;
            var projects = await ReadV3ProjectsAsync(io, runtime.Database, cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"project         : {TerminalDisplay.Format(ProjectLabel(session, projects))}",
                                    cancellationToken).ConfigureAwait(false);
            await WriteStoredV3SessionAsync(io, runtime.Database, catalog, redactor, cancellationToken)
                 .ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is SessionContentStoreException or SessionStoreException or InvalidDataException)
        {
            await io.WriteErrorLineAsync(ex.Message, cancellationToken).ConfigureAwait(false);
            return 1;
        }
    }

    private static async Task<IReadOnlyList<Project>> ReadV3ProjectsAsync(
        ICliConsole io, SessionContentDatabase database, CancellationToken cancellationToken)
    {
        try
        {
            return (await SessionStoreRuntimeOrganization.LoadProjectsAsync(database, cancellationToken)
                                                         .ConfigureAwait(false)).Projects;
        }
        catch (Exception ex) when (ex is ProjectStoreException or SessionContentStoreException or IOException
                                      or UnauthorizedAccessException)
        {
            await io.WriteErrorLineAsync("Project catalog: " + TerminalDisplay.Format(ex.Message), cancellationToken)
                    .ConfigureAwait(false);
            return [];
        }
    }

    private static string PlacementProjectLabel(
        SessionProjectAssignmentState state, string? projectId, IReadOnlyList<Project> projects) =>
        state == SessionProjectAssignmentState.NoProject              ? "no project" :
        projectId is not { } id                                       ? "unbound (initialization pending)" :
        projects.FirstOrDefault(project => project.Id == id) is { } p ? $"{p.Name} <{id}>" :
            $"missing project information <{id}>";

    /// <summary>
    ///     <para>只读解析项目显示值；目录册故障不阻止检查原有历史。</para>
    ///     <para>Reads project labels without preventing history inspection when the catalog fails.</para>
    /// </summary>
    private static async Task<IReadOnlyList<Project>> ReadProjectsAsync(
        ICliConsole io, string directory, CancellationToken cancellationToken)
    {
        try
        {
            return (await ProjectStore.LoadAsync(ProjectStore.FilePath(directory), cancellationToken)
                                      .ConfigureAwait(false)).Projects;
        }
        catch (Exception ex) when (ex is ProjectStoreException or IOException or UnauthorizedAccessException)
        {
            await io.WriteErrorLineAsync("Project catalog: " + TerminalDisplay.Format(ex.Message), cancellationToken)
                    .ConfigureAwait(false);
            return [];
        }
    }

    private static string ProjectLabel(SessionCatalogMetadata session, IReadOnlyList<Project> projects) =>
        session.ProjectAssignmentState == SessionProjectAssignmentState.NoProject ? "no project" :
        session.ProjectId is not { } id                                           ? "unbound (initialization pending)" :
        projects.FirstOrDefault(project => project.Id == id) is { } project       ? $"{project.Name} <{id}>" :
            $"missing project information <{id}>";

    /// <summary>
    ///     <para>按摘要格式化项目显示值；判定顺序与完整会话版本一致，保持列表输出契约。</para>
    ///     <para>
    ///         Formats the project display value from a summary; the decision order matches the full-session version
    ///         to keep the list's output contract.
    ///     </para>
    /// </summary>
    private static string SummaryProjectLabel(SessionSummary summary, IReadOnlyList<Project> projects) =>
        summary.ProjectAssignmentState == SessionProjectAssignmentState.NoProject ? "no project" :
        summary.ProjectId is not { } id                                           ? "unbound (initialization pending)" :
        projects.FirstOrDefault(project => project.Id == id) is { } project       ? $"{project.Name} <{id}>" :
            $"missing project information <{id}>";

    /// <summary>
    ///     <para>通过 SQLite v3 权威库显式初始化一个有界批次的项目归属，禁止启动旧 JSONL 写者。</para>
    ///     <para>
    ///         Explicitly initializes one bounded batch of project placements through the authoritative SQLite v3
    ///         store without invoking the legacy JSONL writer.
    ///     </para>
    /// </summary>
    private static async Task<int> InitializeProjectsAsync(
        CommandContext context, string? cursor, CancellationToken cancellationToken)
    {
        var directory = await ResolveStoreDirectoryAsync(context, cancellationToken).ConfigureAwait(false);
        var user = await UserConfigStore.LoadAsync(context.ResolveUserConfigPath(), cancellationToken)
                                        .ConfigureAwait(false);
        if (user.Settings?.WindowsSandbox is { Enabled: true } sandbox)
            foreach (var root in sandbox.AdditionalWriteRoots)
                SessionStorePaths.EnsureOutsideWorkspace(directory, root, "settings.sessionStoreDirectory");

        if (!Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            await context.Io.WriteLineAsync("cancelled=False; more=False; cursor=", cancellationToken)
                         .ConfigureAwait(false);
            return 0;
        }

        SessionStoreRuntimeResult runtime;
        try
        {
            runtime = await SessionStoreRuntime.OpenExistingAsync(directory, cancellationToken)
                                               .ConfigureAwait(false);
        }
        catch (SessionContentStoreException ex)
        {
            await context.Io.WriteErrorLineAsync(ex.Message, cancellationToken).ConfigureAwait(false);
            return 1;
        }

        if (runtime.IsReadOnly)
        {
            await context.Io.WriteErrorLineAsync(
                $"warning: {runtime.Warning ?? SessionContentAccess.LegacyDriftWarning} (read-only); project initialization refused.",
                cancellationToken).ConfigureAwait(false);
            return 1;
        }

        var (items, hasMore, nextCursor) = await ReadUnboundV3SessionsAsync(
            runtime.Database, cursor, 100, cancellationToken).ConfigureAwait(false);
        var cancelled = false;
        var failed = false;
        foreach (var (sessionId, workspaceRoot) in items)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                nextCursor = sessionId;
                hasMore = true;
                break;
            }

            try
            {
                var project = await SessionStoreRuntimeOrganization
                                   .GetOrCreateProjectAsync(runtime.Database, workspaceRoot, null, cancellationToken)
                                   .ConfigureAwait(false);
                var bound = await SessionStoreRuntimeOrganization
                                 .TryInitializeProjectPlacementAsync(runtime.Database, sessionId, project.Id,
                                                                     cancellationToken)
                                 .ConfigureAwait(false);
                var status = bound ? SessionProjectBindingStatus.Bound : SessionProjectBindingStatus.Pending;
                await context.Io.WriteLineAsync(
                    TerminalDisplay.Format($"{sessionId} {status} {project.Id} "),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                nextCursor = sessionId;
                hasMore = true;
                break;
            }
            catch (Exception ex) when (ex is SessionContentStoreException or SessionStoreException
                                          or ProjectStoreException or IOException or UnauthorizedAccessException)
            {
                failed = true;
                await context.Io.WriteLineAsync(
                    TerminalDisplay.Format($"{sessionId} {SessionProjectBindingStatus.Failed}  {ex.Message}"),
                    CancellationToken.None).ConfigureAwait(false);
            }
        }

        await context.Io
                     .WriteLineAsync($"cancelled={cancelled}; more={hasMore}; cursor={nextCursor}",
                                     CancellationToken.None).ConfigureAwait(false);
        return cancelled ? 130 : failed ? 1 : 0;
    }

    private static async Task<(IReadOnlyList<(string SessionId, string WorkspaceRoot)> Items, bool HasMore, string? NextCursor)>
        ReadUnboundV3SessionsAsync(
            SessionContentDatabase database, string? cursor, int limit, CancellationToken cancellationToken)
    {
        await using var conn = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                             .ConfigureAwait(false);
        using var tx = conn.BeginTransaction(deferred : true);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = cursor is { Length: > 0 }
            ? """
              SELECT s.session_id, s.workspace_root
              FROM session s
              LEFT JOIN session_placement p ON p.session_id = s.session_id
              WHERE p.session_id IS NULL
                AND s.session_id >= $cursor
                AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
              ORDER BY s.session_id ASC
              LIMIT $limit;
              """
            : """
              SELECT s.session_id, s.workspace_root
              FROM session s
              LEFT JOIN session_placement p ON p.session_id = s.session_id
              WHERE p.session_id IS NULL
                AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
              ORDER BY s.session_id ASC
              LIMIT $limit;
              """;
        if (cursor is { Length: > 0 }) cmd.Parameters.AddWithValue("$cursor", cursor.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$limit", limit + 1);
        var list = new List<(string, string)>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add((reader.GetString(0), reader.GetString(1)));

        var hasMore = list.Count > limit;
        var nextCursor = hasMore ? list[^1].Item1 : null;
        if (hasMore) list.RemoveAt(list.Count - 1);
        return (list, hasMore, nextCursor);
    }

    /// <summary>
    ///     <para>解析用户配置或默认的受保护存储目录，并校验工作区边界。</para>
    ///     <para>Resolves the protected store from user settings or defaults and validates workspace boundaries.</para>
    /// </summary>
    private static async Task<string> ResolveStoreDirectoryAsync(
        CommandContext context, CancellationToken cancellationToken)
    {
        var resolution = await ConfigResolver.ResolveAsync(null, cancellationToken,
                                                           context.ResolveUserConfigPath()).ConfigureAwait(false);
        var userConfig = await UserConfigStore.LoadAsync(context.ResolveUserConfigPath(), cancellationToken)
                                              .ConfigureAwait(false);
        return SessionStorePaths.ResolveProtected(userConfig.Settings?.SessionStoreDirectory,
                                                  resolution.Config.WorkspaceRoot);
    }

    private static async Task WriteStoredSessionAsync(
        ICliConsole       io, string storeDirectory, PersistedSession session, DisplaySecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var historyReader = new SessionHistoryReader();
        var firstHistoryPage = await historyReader.ReadPageAsync(storeDirectory, session.Id,
                                                                 SessionHistoryReader.MaxPageItems, null,
                                                                 cancellationToken).ConfigureAwait(false);

        var hasHistory = firstHistoryPage is { Items.Count: > 0 };
        await io.WriteLineAsync($"session         : {session.Id}", cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"format          : {SessionLogFormat.FormatName}", cancellationToken)
                .ConfigureAwait(false);
        await io.WriteLineAsync($"workspace       : {session.WorkspaceRoot}", cancellationToken).ConfigureAwait(false);
        var chatApi = session.Model is null
            ? string.Empty
            : $" ({ChatApiKindParser.ToValueString(session.Model.ChatApi)})";
        await io.WriteLineAsync(session.Model is null
                                    ? "model           : (unknown)"
                                    : $"model           : {session.Model.ModelId}{chatApi} @ {session.Model.Endpoint}",
                                cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"created         : {session.CreatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                                cancellationToken)
                .ConfigureAwait(false);
        await io
             .WriteLineAsync($"updated         : {session.UpdatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss} (commit {session.CommitSequence})",
                             cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"turns           : {session.Turns.Count}", cancellationToken).ConfigureAwait(false);
        if (session.WorkItems.Count > 0)
        {
            await io.WriteLineAsync("work items (claims, not verified outcomes):", cancellationToken)
                    .ConfigureAwait(false);
            foreach (var item in session.WorkItems)
                await io.WriteLineAsync(TerminalDisplay.Format($"  {item.Id} [{item.Status}] {item.DisplayTitle} " +
                                                               $"(author {item.Source}; source turn {item.SourceTurnId})",
                                                               redactor),
                                        cancellationToken).ConfigureAwait(false);
        }

        foreach (var amendment in session.Amendments)
            await io.WriteLineAsync(TerminalDisplay.Format($"amendment {amendment.Id}: " +
                                                           $"{(amendment.CanonicalMessageIndex is null ? "accepted, not applied; resubmit to continue" : "applied")} — {amendment.DisplayText}",
                                                           redactor), cancellationToken).ConfigureAwait(false);
        await io
             .WriteLineAsync(session.Conversation is { } conversation
                                 ? $"conversation    : {conversation.Messages.Count} messages " +
                                   "(verbatim protocol stored; resume checks required)"
                                 : "conversation    : not stored",
                             cancellationToken)
             .ConfigureAwait(false);

        // 区分历史未知副作用与当前确认状态；待检查的会话续聊时仍阻断副作用。
        if (session.PendingInspectionReason is not null   ||
            session.InspectionAcknowledgedUtc is not null ||
            session.Turns.SelectMany(turn => turn.Runs).Any(run => run.NeedsInspection == true))
        {
            await io.WriteLineAsync(session.InspectionAcknowledgedUtc is { } acknowledged
                                        ? $"inspection      : acknowledged {acknowledged.LocalDateTime:yyyy-MM-dd HH:mm:ss}; " +
                                          "side effects are not blocked by this inspection"
                                        : "inspection      : needs inspection (pending; side effects blocked until " +
                                          "confirmed on resume)",
                                    cancellationToken)
                    .ConfigureAwait(false);
            if (session.InspectionAcknowledgedUtc is null && session.PendingInspectionReason is { } reason)
                await io.WriteLineAsync($"  reason        : {TerminalDisplay.Format(reason, redactor)}",
                                        cancellationToken).ConfigureAwait(false);
        }

        for (var i = 0; i < session.Turns.Count; i++)
        {
            var turn = session.Turns[i];
            await io.WriteLineAsync(string.Empty, cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"turn {i + 1} <{turn.Id}> {turn.CreatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                                    cancellationToken).ConfigureAwait(false);
            if (!hasHistory)
                await io.WriteLineAsync($"  input : {TerminalDisplay.Format(turn.UserInput, redactor)}",
                                        cancellationToken)
                        .ConfigureAwait(false);

            foreach (var run in turn.Runs)
                await WriteRunSummaryAsync(io, run, redactor, !hasHistory, cancellationToken).ConfigureAwait(false);
        }

        if (!hasHistory) return;
        await io.WriteLineAsync(string.Empty, cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync("history (append-only JSONL):", cancellationToken).ConfigureAwait(false);
        var page = firstHistoryPage;
        while (true)
        {
            foreach (var item in page.Items)
                await WriteHistoryItemAsync(io, item, redactor, cancellationToken).ConfigureAwait(false);
            if (page.Warning is { Length: > 0 } pageWarning)
                await io.WriteLineAsync($"  history warning: {TerminalDisplay.Format(pageWarning, redactor)}",
                                        cancellationToken).ConfigureAwait(false);
            if (page.NextCursor is null) break;
            page = await historyReader.ReadPageAsync(storeDirectory, session.Id,
                                                     SessionHistoryReader.MaxPageItems, page.NextCursor,
                                                     cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task WriteStoredV3SessionAsync(
        ICliConsole io, SessionContentDatabase database, SessionHistoryCatalog catalog, DisplaySecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        var session = catalog.Metadata;
        await using var db = await database.OpenVerifiedV3ConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var snapshot = db.BeginTransaction(deferred : true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = snapshot;
        cmd.Parameters.AddWithValue("$sid", session.SessionId);
        cmd.Parameters.AddWithValue("$upper", session.CommitSequence);
        cmd.CommandText = """
            SELECT updated_utc, complete_protocol_boundary,
                   (SELECT COUNT(*) FROM session_turn WHERE session_id=$sid),
                   (SELECT display_entry_id FROM timeline_entry WHERE session_id=$sid
                    ORDER BY first_commit_position, first_event_index LIMIT 1),
                   EXISTS(SELECT 1 FROM tool_call WHERE session_id=$sid AND side_effects=1
                          AND outcome='UnknownResult' AND last_outcome_commit_position > s.acknowledged_through_commit_position),
                   (SELECT acknowledged_utc FROM inspection_acknowledgement WHERE session_id=$sid
                    ORDER BY acknowledged_through_commit_position DESC, commit_position DESC LIMIT 1),
                   s.acknowledged_through_commit_position
            FROM session s WHERE session_id=$sid AND last_commit_position=$upper
            """;
        using var header = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await header.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new SessionStoreException("Session changed during inspection.");
        var updated = DateTimeOffset.FromUnixTimeMilliseconds(header.GetInt64(0));
        var messages = header.GetInt32(1);
        var turns = header.GetInt32(2);
        var first = header.IsDBNull(3) ? null : header.GetString(3);
        var pending = header.GetBoolean(4) || catalog.LastUnknownHostObservationPosition > header.GetInt64(6);
        DateTimeOffset? ack = pending || header.IsDBNull(5)
            ? null : DateTimeOffset.FromUnixTimeMilliseconds(header.GetInt64(5));
        header.Close();
        await io.WriteLineAsync($"session         : {session.SessionId}", cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync("format          : sqlite-v3", cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"workspace       : {session.WorkspaceRoot}", cancellationToken).ConfigureAwait(false);
        var chatApi = session.Model is null
            ? string.Empty
            : $" ({ChatApiKindParser.ToValueString(session.Model.ChatApi)})";
        await io.WriteLineAsync(session.Model is null
                                    ? "model           : (unknown)"
                                    : $"model           : {session.Model.ModelId}{chatApi} @ {session.Model.Endpoint}",
                                cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"created         : {session.CreatedUtc.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                                cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"updated         : {updated.LocalDateTime:yyyy-MM-dd HH:mm:ss} (commit {session.CommitSequence})",
                                cancellationToken).ConfigureAwait(false);
        await io.WriteLineAsync($"turns           : {turns}", cancellationToken).ConfigureAwait(false);
        if (session.WorkItems.Count > 0)
        {
            await io.WriteLineAsync("work items (claims, not verified outcomes):", cancellationToken)
                    .ConfigureAwait(false);
            foreach (var item in session.WorkItems)
                await io.WriteLineAsync(TerminalDisplay.Format($"  {item.Id} [{item.Status}] {item.DisplayTitle} " +
                                                               $"(author {item.Source}; source turn {item.SourceTurnId})",
                                                               redactor),
                                        cancellationToken).ConfigureAwait(false);
        }

        cmd.CommandText = """
            SELECT payload_json FROM (
                SELECT payload_json, commit_position, event_index,
                       ROW_NUMBER() OVER (PARTITION BY json_extract(payload_json,'$.id')
                                          ORDER BY commit_position DESC, event_index DESC) AS revision
                FROM session_control_event
                WHERE session_id=$sid AND event_kind='run-amendment' AND commit_position <= $upper
            ) WHERE revision=1 ORDER BY commit_position, event_index
            """;
        using var amendments = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await amendments.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var amendment = JsonSerializer.Deserialize(amendments.GetString(0), SessionLogJsonContext.Default.RunAmendment)
                         ?? throw new InvalidDataException("Invalid amendment.");
            await io.WriteLineAsync(TerminalDisplay.Format($"amendment {amendment.Id}: " +
                $"{(amendment.CanonicalMessageIndex is null ? "accepted, not applied; resubmit to continue" : "applied")} — {amendment.DisplayText}",
                redactor), cancellationToken).ConfigureAwait(false);
        }
        amendments.Close();
        await io.WriteLineAsync($"conversation    : {messages} messages (verbatim protocol stored; resume checks required)",
                                cancellationToken).ConfigureAwait(false);
        if (pending || ack is not null)
        {
            await io.WriteLineAsync(ack is { } acknowledged
                                        ? $"inspection      : acknowledged {acknowledged.LocalDateTime:yyyy-MM-dd HH:mm:ss}; " +
                                          "side effects are not blocked by this inspection"
                                        : "inspection      : needs inspection (pending; side effects blocked until " +
                                          "confirmed on resume)",
                                    cancellationToken).ConfigureAwait(false);
        }

        cmd.CommandText = """
            SELECT t.turn_id, t.created_utc, r.run_id, r.started_utc, r.finished_utc, r.status,
                   r.steps, r.tool_executions, r.error_redacted,
                   EXISTS(SELECT 1 FROM tool_call c WHERE c.session_id=$sid AND c.run_id=r.run_id
                          AND c.side_effects=1 AND c.outcome='UnknownResult'),
                   json_extract(a.payload_json,'$.inputTokens'), json_extract(a.payload_json,'$.outputTokens'),
                   json_extract(a.payload_json,'$.budgetJson')
            FROM session_turn t LEFT JOIN session_run r USING(session_id,turn_id)
            LEFT JOIN session_control_event a ON a.session_id=$sid AND a.commit_position=r.finished_commit_pos
                AND a.event_kind='audit' AND json_extract(a.payload_json,'$.event')='run.finished'
                AND json_extract(a.payload_json,'$.runId')=r.run_id
            WHERE t.session_id=$sid AND t.created_commit_pos <= $upper
            ORDER BY t.turn_order, r.run_order
            """;
        using var runs = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string? lastTurn = null;
        var index = 0;
        while (await runs.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (lastTurn != runs.GetString(0))
            {
                lastTurn = runs.GetString(0);
                var created = DateTimeOffset.FromUnixTimeMilliseconds(runs.GetInt64(1));
                await io.WriteLineAsync($"turn {++index} <{lastTurn}> {created.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                                        cancellationToken).ConfigureAwait(false);
            }
            if (runs.IsDBNull(2)) continue;
            var run = new PersistedRun
            {
                Id = runs.GetString(2),
                StartedUtc = DateTimeOffset.FromUnixTimeMilliseconds(runs.GetInt64(3)),
                FinishedUtc = runs.IsDBNull(4) ? null : DateTimeOffset.FromUnixTimeMilliseconds(runs.GetInt64(4)),
                Status = runs.IsDBNull(5) ? null : runs.GetString(5),
                Steps = runs.GetInt32(6), ToolExecutions = runs.GetInt32(7),
                Error = runs.IsDBNull(8) ? null : runs.GetString(8),
                NeedsInspection = runs.GetBoolean(9),
                InputTokens = runs.IsDBNull(10) ? null : runs.GetInt64(10),
                OutputTokens = runs.IsDBNull(11) ? null : runs.GetInt64(11),
                Budget = runs.IsDBNull(12) ? null :
                    JsonSerializer.Deserialize(runs.GetString(12), SessionLogJsonContext.Default.RunBudgetSnapshot)
            };
            await WriteRunSummaryAsync(io, run, redactor, false, cancellationToken).ConfigureAwait(false);
        }
        runs.Close();

        // 未启动的调用可能没有时间线条目，仍须显示执行事实。
        cmd.CommandText = """
            SELECT tool_name, approval_outcome, CASE WHEN outcome='Pending' AND has_durable_intent=0
                THEN 'KnownNotStarted' ELSE outcome END, side_effects
            FROM tool_call c WHERE session_id=$sid AND last_outcome_commit_position <= $upper
              AND NOT EXISTS (SELECT 1 FROM timeline_entry e
                              WHERE e.session_id=c.session_id AND e.display_entry_id=c.display_entry_id)
            ORDER BY last_outcome_commit_position, declaration_ordinal
            """;
        using var calls = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await calls.ReadAsync(cancellationToken).ConfigureAwait(false))
            await WriteToolCallAsync(io, calls.GetString(0), calls.IsDBNull(1) ? null : calls.GetString(1),
                                     calls.GetString(2), calls.GetBoolean(3), redactor, cancellationToken)
                 .ConfigureAwait(false);
        calls.Close();
        snapshot.Commit();
        if (first is null) return;
        await io.WriteLineAsync("history (SQLite v3):", cancellationToken).ConfigureAwait(false);
        (long, int)? after = null;
        while (true)
        {
            var window = await catalog.ReadSequentialWindowAsync(first, after, cancellationToken).ConfigureAwait(false);
            first = null;
            await WriteV3WindowAsync(io, database, catalog, window, redactor, cancellationToken)
                 .ConfigureAwait(false);
            if (!window.HasLater) break;
            var next = window.DisplayPositions[^1];
            if (after.HasValue && next.CompareTo(after.Value) <= 0)
                throw new SessionStoreException("History cursor did not advance.");
            after = next;
        }
    }

    private static async Task WriteV3WindowAsync(
        ICliConsole io, SessionContentDatabase database, SessionHistoryCatalog catalog, HistoryWindow window,
        DisplaySecretRedactor redactor, CancellationToken cancellationToken)
    {
        var (patchChangesByInvocation, callsByInvocation) = await ReadWindowToolExtrasAsync(
            database, catalog.Metadata.SessionId, window.Items, cancellationToken).ConfigureAwait(false);
        foreach (var item in window.Items)
        {
            var hydrated = item;
            var sideEffects = true;
            if (item.Kind == SessionHistoryKind.Tool && item.RunId is { Length: > 0 } runId &&
                item.InvocationId is { Length: > 0 } invocationId)
            {
                if (patchChangesByInvocation.TryGetValue((runId, invocationId), out var patches))
                    hydrated = hydrated with { PatchChanges = patches };
                if (callsByInvocation.TryGetValue((runId, invocationId), out var call))
                {
                    sideEffects = call.SideEffects;
                    if (call.NotStarted) hydrated = hydrated with { State = nameof(ToolCallExecutionState.KnownNotStarted) };
                }
            }

            await WriteHistoryItemAsync(io, hydrated, redactor, cancellationToken, sideEffects, catalog)
                 .ConfigureAwait(false);
        }
    }

    private static async Task<(Dictionary<(string RunId, string InvocationId), IReadOnlyList<PatchChange>> Patches,
        Dictionary<(string RunId, string InvocationId), (bool SideEffects, bool NotStarted)> Calls)> ReadWindowToolExtrasAsync(
            SessionContentDatabase database, string sessionId, IReadOnlyList<SessionHistoryItem> items,
            CancellationToken cancellationToken)
    {
        var patches = new Dictionary<(string, string), IReadOnlyList<PatchChange>>();
        var sideEffects = new Dictionary<(string, string), (bool SideEffects, bool NotStarted)>();
        var keys = items
                  .Where(i => i.Kind == SessionHistoryKind.Tool && i.RunId is { Length: > 0 } &&
                              i.InvocationId is { Length: > 0 })
                  .Select(i => (i.RunId!, i.InvocationId!))
                  .Distinct()
                  .ToArray();
        if (keys.Length == 0) return (patches, sideEffects);

        await using var conn = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                             .ConfigureAwait(false);
        using var tx = conn.BeginTransaction(deferred : true);
        var patchLists = new Dictionary<(string, string), List<PatchChange>>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            var filters = new string[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                filters[i] = $"(run_id = $r{i} AND invocation_id = $v{i})";
                cmd.Parameters.AddWithValue($"$r{i}", keys[i].Item1);
                cmd.Parameters.AddWithValue($"$v{i}", keys[i].Item2);
            }

            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.CommandText = $"""
                SELECT run_id, invocation_id, side_effects, outcome='Pending' AND has_durable_intent=0
                FROM tool_call
                WHERE session_id = $sid AND ({string.Join(" OR ", filters)});
                """;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                sideEffects[(reader.GetString(0), reader.GetString(1))] = (reader.GetBoolean(2), reader.GetBoolean(3));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            var filters = new string[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                filters[i] = $"(f.run_id = $r{i} AND f.invocation_id = $v{i})";
                cmd.Parameters.AddWithValue($"$r{i}", keys[i].Item1);
                cmd.Parameters.AddWithValue($"$v{i}", keys[i].Item2);
            }

            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.CommandText = $"""
                SELECT f.run_id, f.invocation_id, f.target_path, f.operation, f.patch_state, f.diff_content_id
                FROM tool_patch_file f
                WHERE f.session_id = $sid AND ({string.Join(" OR ", filters)})
                ORDER BY f.run_id, f.invocation_id, f.file_index ASC;
                """;
            using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = (reader.GetString(0), reader.GetString(1));
                string? diffText = null;
                if (!reader.IsDBNull(5))
                {
                    var blob = SessionContentBlobStore.Read(
                        conn, tx, sessionId, new SessionContentBlobRef(sessionId, reader.GetString(5)));
                    diffText = blob?.BodyText;
                }

                if (!patchLists.TryGetValue(key, out var list))
                    patchLists[key] = list = [];
                list.Add(new PatchChange(reader.GetString(2), reader.GetString(3), diffText ?? string.Empty,
                                         reader.GetString(4)));
            }
        }

        foreach (var pair in patchLists)
            patches[pair.Key] = pair.Value;
        return (patches, sideEffects);
    }

    private static Task WriteRunSummaryAsync(ICliConsole io, PersistedRun run, DisplaySecretRedactor redactor,
                                             bool includeDetails, CancellationToken cancellationToken) =>
        WriteRunSummaryAsync(io, run, redactor, includeFinal : includeDetails, includeToolCalls : includeDetails,
                             cancellationToken);

    private static async Task WriteRunSummaryAsync(ICliConsole io, PersistedRun run, DisplaySecretRedactor redactor,
                                                   bool includeFinal, bool includeToolCalls,
                                                   CancellationToken cancellationToken)
    {
        var status = run.Status ?? "running";
        var line = $"  run <{run.Id}>: {status.ToLowerInvariant()}" +
                   (run.FinishedUtc is { } finished
                       ? $" at {finished.LocalDateTime:yyyy-MM-dd HH:mm:ss}"
                       : string.Empty) +
                   $"  steps {run.Steps}  tools {run.ToolExecutions}";
        if (run.InputTokens is not null || run.OutputTokens is not null)
            line += $"  tokens {run.InputTokens ?? 0:N0} in / {run.OutputTokens ?? 0:N0} out";
        if (run.Budget is { } budget)
            line += $"  requests {budget.ModelRequests}  budget tokens {budget.AccountedTokens:N0}" +
                    $" ({(budget.HasEstimatedTokens ? "estimated/mixed" : "reported")})  elapsed {budget.ElapsedMilliseconds} ms" +
                    $"  limit {budget.LimitReason ?? "none"}";
        await io.WriteLineAsync(line, cancellationToken).ConfigureAwait(false);

        if (includeFinal && !string.IsNullOrEmpty(run.FinalMessage))
            await io.WriteLineAsync($"    final : {TerminalDisplay.Format(run.FinalMessage, redactor)}",
                                    cancellationToken)
                    .ConfigureAwait(false);
        if (!string.IsNullOrEmpty(run.Error))
            await io.WriteLineAsync($"    error : {TerminalDisplay.Format(run.Error, redactor)}", cancellationToken)
                    .ConfigureAwait(false);
        if (run.NeedsInspection == true)
            await io
                 .WriteLineAsync("    inspection : a side effect was possibly executed with an unknown result in this run " +
                                 "(historical fact; current inspection state is shown above)",
                                 cancellationToken).ConfigureAwait(false);

        // 从运行事实展示执行记录；未知结果不得补造成功、失败或退出码。
        if (!includeToolCalls || run.ToolCalls is not { Count: > 0 }) return;

        foreach (var call in run.ToolCalls)
            await WriteToolCallAsync(io, call.ToolName, call.Approval, call.State, call.SideEffects,
                                     redactor, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteHistoryItemAsync(
        ICliConsole io, SessionHistoryItem item, DisplaySecretRedactor redactor, CancellationToken cancellationToken,
        bool sideEffects = true, SessionHistoryCatalog? catalog = null)
    {
        async Task WriteStreamAsync(bool arguments)
        {
            await io.WriteAsync(arguments ? "    arguments  : " : "    text       : ", cancellationToken)
                    .ConfigureAwait(false);
            var carry = string.Empty;
            await foreach (var chunk in catalog!.StreamDisplayTextAsync(item, arguments, cancellationToken)
                                                .ConfigureAwait(false))
            {
                var value = carry + redactor.Push(chunk);
                var hold = value.EndsWith('\r') || value.Length > 0 && char.IsHighSurrogate(value[^1]);
                carry = hold ? value[^1..] : string.Empty;
                await io.WriteAsync(TerminalDisplay.Format(hold ? value[..^1] : value), cancellationToken)
                        .ConfigureAwait(false);
            }
            await io.WriteLineAsync(TerminalDisplay.Format(carry + redactor.Flush()), cancellationToken)
                    .ConfigureAwait(false);
        }

        var identity                                      = $"  {item.Kind} <{item.Id}> seq {item.Sequence}";
        if (item.RunId is { Length: > 0 } runId) identity += $" run <{runId}>";
        await io.WriteLineAsync(identity, cancellationToken).ConfigureAwait(false);
        if (catalog is not null && item.ContentRow is { IsBodyOmittedDueToBudget: true })
            await WriteStreamAsync(false).ConfigureAwait(false);
        else if (!string.IsNullOrEmpty(item.Text))
            await io.WriteLineAsync($"    text       : {TerminalDisplay.Format(item.Text, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Kind != SessionHistoryKind.Tool) return;

        if (item.ToolName is { Length: > 0 } toolName)
            await io.WriteLineAsync($"    tool       : {TerminalDisplay.Format(toolName, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.State is { Length: > 0 } state)
            await io.WriteLineAsync($"    state      : {ExecutionStateText(state, sideEffects, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Succeeded is { } succeeded)
            await io.WriteLineAsync($"    succeeded  : {succeeded}", cancellationToken).ConfigureAwait(false);
        if (item.ExitCode is { } exitCode)
            await io.WriteLineAsync($"    exit code  : {exitCode}", cancellationToken).ConfigureAwait(false);
        if (item.TimedOut)
            await io.WriteLineAsync("    timed out  : true", cancellationToken).ConfigureAwait(false);
        if (item.Approval is { Length: > 0 } approval)
            await io.WriteLineAsync($"    approval   : {TerminalDisplay.Format(approval, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Capability is { Length: > 0 } capability)
            await io.WriteLineAsync($"    capability : {TerminalDisplay.Format(capability, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.ExecutionPolicy is { Length: > 0 } policy)
            await io.WriteLineAsync($"    policy     : {TerminalDisplay.Format(policy, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Summary is { Length: > 0 } summary)
            await io.WriteLineAsync($"    summary    : {TerminalDisplay.Format(summary, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (catalog is not null && item.ContentRow is { HasArguments: true })
            await WriteStreamAsync(true).ConfigureAwait(false);
        else if (item.ArgumentsJson is { Length: > 0 } arguments)
            await io.WriteLineAsync($"    arguments  : {TerminalDisplay.Format(arguments, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.TargetPaths is { Count: > 0 } paths)
            foreach (var path in paths)
                await io.WriteLineAsync($"    target     : {TerminalDisplay.Format(path, redactor)}",
                                        cancellationToken).ConfigureAwait(false);
        if (item.NotStartedReason is { Length: > 0 } notStartedReason)
            await io.WriteLineAsync($"    not started: {TerminalDisplay.Format(notStartedReason, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Stdout is { Length: > 0 } stdout)
            await io.WriteLineAsync($"    stdout     : {TerminalDisplay.Format(stdout, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.Stderr is { Length: > 0 } stderr)
            await io.WriteLineAsync($"    stderr     : {TerminalDisplay.Format(stderr, redactor)}",
                                    cancellationToken).ConfigureAwait(false);
        if (item.OutputIncomplete)
            await io
                 .WriteLineAsync($"    output     : incomplete{(item.OutputWarning is { Length: > 0 } warning ? "; " + TerminalDisplay.Format(warning, redactor) : string.Empty)}",
                                 cancellationToken).ConfigureAwait(false);
        if (item.PatchChanges is { Count: > 0 } changes)
            foreach (var change in changes)
            {
                await io.WriteLineAsync($"    diff {TerminalDisplay.Format(change.Path, redactor)} " +
                                        $"({TerminalDisplay.Format(change.Operation, redactor)}; {TerminalDisplay.Format(change.State, redactor)}):",
                                        cancellationToken).ConfigureAwait(false);
                await io.WriteLineAsync(TerminalDisplay.Format(change.Diff, redactor), cancellationToken)
                        .ConfigureAwait(false);
            }
    }

    private static Task WriteToolCallAsync(ICliConsole io, string toolName, string? approval, string state,
                                           bool sideEffects, DisplaySecretRedactor redactor,
                                           CancellationToken cancellationToken) =>
        io.WriteLineAsync($"    tool {TerminalDisplay.Format(toolName, redactor)}: " +
                          (approval is null ? "(not authorized)" : TerminalDisplay.Format(approval, redactor)) +
                          " — " + ExecutionStateText(state, sideEffects, redactor), cancellationToken);

    /// <summary>
    ///     <para>格式化执行状态；不识别的值经脱敏和转义后展示，不猜测其含义。</para>
    ///     <para>
    ///         Formats an execution state; redacts and escapes unrecognized values
    ///         without guessing their meaning.
    ///     </para>
    /// </summary>
    private static string ExecutionStateText(string state, bool sideEffects, DisplaySecretRedactor redactor) =>
        state switch
        {
            nameof(ToolCallExecutionState.KnownNotStarted) => "known not started",
            nameof(ToolCallExecutionState.ConfirmedResult) => "confirmed result",
            nameof(ToolCallExecutionState.UnknownResult) => sideEffects
                ? "result unknown; side effect possible"
                : "result unknown",
            _ => $"unrecognized state '{TerminalDisplay.Format(state, redactor)}'"
        };
}
