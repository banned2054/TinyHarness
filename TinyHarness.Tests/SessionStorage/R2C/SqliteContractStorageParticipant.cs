using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Tests.SessionStorage.Contracts;

namespace TinyHarness.Tests.SessionStorage.R2C;

/// <summary>
///     <para>
///         真实隔离 SQLite v3 契约参与者：逐批校验并导入原始 JSONL 到隔离 SQLite v3 业务表，
///         再经独立只读路径 <see cref="ReadObservation" /> 从 SQLite 重读构造 <see cref="ParticipantObservationSnapshot" />。
///     </para>
///     <para>
///         Real isolated SQLite v3 contract participant: validates and imports raw JSONL into isolated SQLite v3 tables,
///         then reconstructs <see cref="ParticipantObservationSnapshot" /> via pure SQL readback in <see cref="ReadObservation" />.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         协议消息中的工具声明写入 <c>protocol_message_part</c>，真实工具执行事实写入 <c>tool_call</c>，
///         两者严格分离；观察快照绝不回填源 JSONL 或使用 <c>mapped with</c>。
///     </para>
///     <para>
///         Tool declarations on protocol messages are stored in <c>protocol_message_part</c> while real tool execution
///         facts live in <c>tool_call</c>; observations are never backfilled from source JSONL or reference snapshots.
///     </para>
/// </remarks>
internal sealed class SqliteContractStorageParticipant : IContractStorageParticipant
{
    public string ParticipantName => "IsolatedSqliteV3";

    private const string MetaIdentityContentId = "meta-identity";
    private const string MetaStateContentId = "meta-session-state";
    private const string MetaMsgPresenceContentId = "meta-msg-presence";

    public async Task<ParticipantObservationSnapshot> ObserveAsync(
        string               storeDirectory,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions,
        CancellationToken    cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journalPath = Path.Combine(storeDirectory, $"{sessionId}{SessionStoreWriter.LogFileSuffix}");
        RawJournalSource rawSource;
        try
        {
            rawSource = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        }
        catch (StorageContractException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption, $"Failed to load journal: {ex.Message}", ex);
        }

        if (rawSource.HasTrailingPartialLine)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Strict target mapping rejects trailing incomplete JSONL line.");
        if (rawSource.Batches.Count == 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Journal contains no committed batches.");
        if (!IsHex32(rawSource.ExpectedSessionId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Invalid expected session ID '{rawSource.ExpectedSessionId}'.");

        var ws = await ImportAsync(storeDirectory, sessionId, contextOptions, cancellationToken).ConfigureAwait(false);
        await using (ws)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                await using var readConn = await ws.OpenAsync().ConfigureAwait(false);
                var snapshot = ReadObservation(readConn, rawSource.ExpectedSessionId, workspaceRoot, expectedModel, systemPrompt,
                                               contextOptions);

                if (!string.Equals(Path.GetFullPath(snapshot.WorkspaceRoot).TrimEnd('\\', '/'),
                                   Path.GetFullPath(workspaceRoot).TrimEnd('\\', '/'),
                                   OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "Workspace root mismatch.");

                if (!snapshot.EffectiveModel.Equals(expectedModel))
                    throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "Expected model identity mismatch.");

                if (snapshot.EffectiveCanonicalMessages.Count == 0 ||
                    snapshot.CanonicalMessages.Count == 0 ||
                    snapshot.CanonicalMessages[0].Role != nameof(ChatRole.System) ||
                    !string.Equals(snapshot.CanonicalMessages[0].Content, systemPrompt, StringComparison.Ordinal))
                    throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict, "System prompt mismatch.");

                if (string.IsNullOrWhiteSpace(snapshot.InitialModel.ModelId))
                    throw new StorageContractException(StorageErrorCategory.DataCorruption, "Initial model ID is empty.");

                return snapshot;
            }
            catch (StorageContractException)
            {
                throw;
            }
            catch (ContractViolationException)
            {
                throw;
            }
            catch (SessionContentStoreException ex)
            {
                throw new StorageContractException(StorageErrorCategory.DataCorruption, ex.Message, ex);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                throw new StorageContractException(StorageErrorCategory.DataCorruption, ex.Message, ex);
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         将磁盘 JSONL 日志导入隔离 SQLite v3 工作区并提交；返回可释放工作区供窗口查询、游标与 EXPLAIN 直接复用。
    ///     </para>
    ///     <para>
    ///         Imports the on-disk JSONL journal into an isolated SQLite v3 workspace and commits it; returns the disposable
    ///         workspace for direct window, cursor, and EXPLAIN verification.
    ///     </para>
    /// </summary>
    internal async Task<R2CTestWorkspace> ImportAsync(
        string storeDirectory, string sessionId, ContextOptions? contextOptions, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var journalPath = Path.Combine(storeDirectory, $"{sessionId}{SessionStoreWriter.LogFileSuffix}");
        RawJournalSource rawSource;
        try
        {
            rawSource = RawJournalSourceLoader.LoadFromFile(journalPath, sessionId);
        }
        catch (StorageContractException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption, $"Failed to load journal: {ex.Message}", ex);
        }

        if (rawSource.HasTrailingPartialLine)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Strict target mapping rejects trailing incomplete JSONL line.");
        if (rawSource.Batches.Count == 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Journal contains no committed batches.");
        if (!IsHex32(rawSource.ExpectedSessionId))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Invalid expected session ID '{rawSource.ExpectedSessionId}'.");

        var ws = await R2CTestWorkspace.CreateAsync().ConfigureAwait(false);
        try
        {
            await using (var writeConn = await ws.OpenAsync().ConfigureAwait(false))
            {
                using var tx = ws.Database.BeginVerifiedV3WriteTransaction(writeConn);
                try
                {
                    ImportBatches(writeConn, tx, ws.Database, rawSource, contextOptions, cancellationToken);
                    tx.Commit();
                }
                catch (StorageContractException)
                {
                    tx.Rollback();
                    throw;
                }
                catch (SessionContentStoreException ex)
                {
                    tx.Rollback();
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"SQLite content store rejected import: {ex.Message}", ex);
                }
                catch (SessionStoreDatabaseException ex)
                {
                    tx.Rollback();
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"SQLite store rejected import: {ex.Message}", ex);
                }
                catch (SqliteException ex)
                {
                    tx.Rollback();
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"SQLite constraint failed during import: {ex.Message}", ex);
                }
                catch
                {
                    tx.Rollback();
                    throw;
                }
            }
            return ws;
        }
        catch (Exception importError)
        {
            try
            {
                await ws.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("SQLite import failed and workspace cleanup failed.", importError, cleanupError);
            }
            throw;
        }
    }

    /// <summary>
    ///     <para>独立只读观察入口：仅通过 SQL 从重开后的 SQLite 业务表读取并构造观察快照。</para>
    ///     <para>Independent read-only observer reconstructing the snapshot purely from SQL queries on reopened SQLite tables.</para>
    /// </summary>
    internal static ParticipantObservationSnapshot ReadObservation(
        SqliteConnection     connection,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions = null)
    {
        try
        {
            return ReadObservationCore(connection, sessionId, workspaceRoot, expectedModel, systemPrompt, contextOptions);
        }
        catch (StorageContractException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Corrupted JSON payload in SQLite session '{sessionId}': {ex.Message}", ex);
        }
    }

    private static ParticipantObservationSnapshot ReadObservationCore(
        SqliteConnection     connection,
        string               sessionId,
        string               workspaceRoot,
        SessionModelIdentity expectedModel,
        string               systemPrompt,
        ContextOptions?      contextOptions = null)
    {
        string? titleName = null;
        var     titlePending = true;
        string  dbWorkspaceRoot = workspaceRoot;
        string  dbInitialModelId = expectedModel.ModelId;
        long    dbAckThrough = 0;
        using (var sCmd = connection.CreateCommand())
        {
            sCmd.CommandText = """
                SELECT title, title_pending_generation, workspace_root, initial_model_id, acknowledged_through_commit_position
                FROM session WHERE session_id = $sid;
                """;
            sCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = sCmd.ExecuteReader();
            if (!r.Read())
                throw new StorageContractException(StorageErrorCategory.DataCorruption, $"Session '{sessionId}' not found in SQLite.");
            titleName    = r.IsDBNull(0) ? null : r.GetString(0);
            titlePending = r.GetInt32(1) == 1;
            dbWorkspaceRoot = r.GetString(2);
            dbInitialModelId = r.GetString(3);
            dbAckThrough     = r.GetInt64(4);
        }

        var title = new SessionTitle { Name = titleName, Pending = titlePending };

        SessionLogIdentity? identity = null;
        var identityJson = GetFixedBlob(connection, sessionId, MetaIdentityContentId);
        if (identityJson is not null)
            identity = JsonSerializer.Deserialize(identityJson, SessionLogJsonContext.Default.SessionLogIdentity);
        var initialModel = identity?.Model ?? new SessionModelIdentity(dbInitialModelId, expectedModel.Endpoint, expectedModel.ChatApi);
        var effectiveWorkspace = identity?.WorkspaceRoot ?? dbWorkspaceRoot;

        // 会话派生控制状态（仅来自导入写入的 SQLite blob 与表，不读取源 JSONL）。
        string? lastRunId = null;
        string? pendingInspectionReason = null;
        DateTimeOffset? inspectionAcknowledgedUtc = null;
        var lastStateWasExecutionIntent = false;
        long turnCount = 0;
        long runCount = 0;
        string? projectId = null;
        var projectAssignment = SessionProjectAssignmentState.PendingInitialization;
        var stateJson = GetFixedBlob(connection, sessionId, MetaStateContentId);
        if (stateJson is not null)
        {
            using var doc = JsonDocument.Parse(stateJson);
            var root = doc.RootElement;
            lastRunId = GetStringOrNull(root, "lastRunId");
            pendingInspectionReason = GetStringOrNull(root, "pendingInspectionReason");
            if (GetStringOrNull(root, "inspectionAckUtc") is { } ackText)
                inspectionAcknowledgedUtc = DateTimeOffset.Parse(ackText, System.Globalization.CultureInfo.InvariantCulture);
            lastStateWasExecutionIntent = root.TryGetProperty("lastExecIntent", out var li) && li.GetBoolean();
            turnCount = root.GetProperty("turnCount").GetInt64();
            runCount = root.GetProperty("runCount").GetInt64();
            projectId = GetStringOrNull(root, "projectId");
            projectAssignment = (SessionProjectAssignmentState)root.GetProperty("projectAssignment").GetInt32();
            var ackProp = root.GetProperty("ackThrough").GetInt64();
            dbAckThrough = Math.Max(dbAckThrough, ackProp);
        }
        else
        {
            turnCount = ScalarLong(connection, "SELECT COUNT(*) FROM session_turn WHERE session_id = $sid;", sessionId);
            runCount  = ScalarLong(connection, "SELECT COUNT(*) FROM session_run WHERE session_id = $sid;", sessionId);
            using var pCmd = connection.CreateCommand();
            pCmd.CommandText = "SELECT project_id FROM session_placement WHERE session_id = $sid;";
            pCmd.Parameters.AddWithValue("$sid", sessionId);
            if (pCmd.ExecuteScalar() is string pid)
            {
                projectId = pid;
                projectAssignment = SessionProjectAssignmentState.Project;
            }
        }

        var modelSelections = new List<SessionModelSelection>();
        LegacyPermissionSelection? legacyPerm = null;
        SessionPermissionSelectionV2? permV2 = null;
        PermissionMigrationRecord? permMig = null;
        var amendments = new List<RunAmendment>();
        var workItems = new Dictionary<string, SessionWorkItem>(StringComparer.Ordinal);
        var projectInstructions = new List<ProjectInstructionRecord>();
        var imageObservations = new Dictionary<Guid, SessionImageObservation>();

        using (var cCmd = connection.CreateCommand())
        {
            cCmd.CommandText = """
                SELECT event_kind, payload_json FROM session_control_event
                WHERE session_id = $sid
                ORDER BY commit_position ASC, event_index ASC;
                """;
            cCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = cCmd.ExecuteReader();
            while (r.Read())
            {
                var kind = r.GetString(0);
                var json = r.GetString(1);
                switch (kind)
                {
                    case "model-selection":
                        modelSelections.Add(JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionModelSelection)!);
                        break;
                    case "permission-selection":
                        if (json.Contains(SessionPermissionSelectionV2.CurrentSchema, StringComparison.Ordinal))
                            permV2 = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2);
                        else
                            legacyPerm = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection);
                        break;
                    case "permission-migration":
                        permMig = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord);
                        break;
                    case "run-amendment":
                    {
                        var am = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.RunAmendment)!;
                        if (am.ImageInputId is { } amImgId)
                            am = am with { ImageInput = LoadImageInputFact(connection, sessionId, amImgId) };
                        var idx = amendments.FindIndex(a => a.Id == am.Id);
                        if (idx >= 0) amendments[idx] = am;
                        else amendments.Add(am);
                        break;
                    }
                    case "work-item":
                    {
                        var wi = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionWorkItem)!;
                        workItems[wi.Id] = wi;
                        break;
                    }
                    case "project-instructions":
                        projectInstructions.Add(JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.ProjectInstructionRecord)!);
                        break;
                    case "image-observation":
                    {
                        var obs = JsonSerializer.Deserialize(json, ImageObservationJsonContext.Default.SessionImageObservation)!;
                        imageObservations[obs.Id] = obs;
                        break;
                    }
                }
            }
        }

        var workItemList = workItems.Values.ToArray();
        var effectiveModel = modelSelections.LastOrDefault()?.Model ?? initialModel;

        // 协议消息与分片全部经 SQL 读取。
        var messageRows = new List<(string MessageId, int Index, string Role, string? ToolCallId, string? ToolName, string? ImageHex)>();
        using (var mCmd = connection.CreateCommand())
        {
            mCmd.CommandText = """
                SELECT message_id, protocol_index, role, tool_call_id, tool_name, image_input_id
                FROM protocol_message WHERE session_id = $sid
                ORDER BY protocol_index ASC;
                """;
            mCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = mCmd.ExecuteReader();
            while (r.Read())
                messageRows.Add((r.GetString(0), r.GetInt32(1), r.GetString(2),
                                 r.IsDBNull(3) ? null : r.GetString(3),
                                 r.IsDBNull(4) ? null : r.GetString(4),
                                 r.IsDBNull(5) ? null : r.GetString(5)));
        }

        var partsByMessage = new Dictionary<string, List<(int Index, string Kind, string? ProtocolItemId, string? BodyText)>>(StringComparer.Ordinal);
        using (var pCmd = connection.CreateCommand())
        {
            pCmd.CommandText = """
                SELECT p.message_id, p.part_index, p.part_kind, p.protocol_item_id, b.body_text
                FROM protocol_message_part p
                LEFT JOIN content_blob b ON b.session_id = p.session_id AND b.content_id = p.content_id
                WHERE p.session_id = $sid
                ORDER BY p.message_id ASC, p.part_index ASC;
                """;
            pCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = pCmd.ExecuteReader();
            while (r.Read())
            {
                var mid = r.GetString(0);
                if (!partsByMessage.TryGetValue(mid, out var list))
                {
                    list = new List<(int, string, string?, string?)>();
                    partsByMessage[mid] = list;
                }
                list.Add((r.GetInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            }
        }

        var presenceMasks = new List<int>();
        var presenceJson = GetFixedBlob(connection, sessionId, MetaMsgPresenceContentId);
        if (presenceJson is not null)
        {
            using var doc = JsonDocument.Parse(presenceJson);
            foreach (var el in doc.RootElement.EnumerateArray()) presenceMasks.Add(el.GetInt32());
        }

        var reloadedMessages = new List<PersistedMessage>(messageRows.Count);
        for (var i = 0; i < messageRows.Count; i++)
        {
            var row = messageRows[i];
            if (row.Index != i)
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Protocol message index gap at position {i}: found {row.Index}.");

            var mask = i < presenceMasks.Count ? presenceMasks[i] : 0;
            partsByMessage.TryGetValue(row.MessageId, out var parts);
            parts ??= new List<(int, string, string?, string?)>();

            var textPart = parts.FirstOrDefault(p => p.Kind == "text" && p.ProtocolItemId is null);
            var textItems = (mask & 2) != 0
                ? parts.Where(p => p.Kind == "assistant_text_item")
                       .OrderBy(p => p.Index)
                       .Select(p => JsonSerializer.Deserialize(p.BodyText!, SessionLogJsonContext.Default.AssistantTextItem)!)
                       .ToArray()
                : null;
            var toolCalls = (mask & 1) != 0
                ? parts.Where(p => p.ProtocolItemId == "tc-decl")
                       .OrderBy(p => p.Index)
                       .Select(p => JsonSerializer.Deserialize(p.BodyText!, SessionLogJsonContext.Default.PersistedToolCall)!)
                       .ToArray()
                : null;
            var reasoning = (mask & 4) != 0
                ? parts.Where(p => p.Kind == "reasoning")
                       .OrderBy(p => p.Index)
                       .Select(p => JsonSerializer.Deserialize(p.BodyText!, SessionLogJsonContext.Default.PersistedReasoning)!)
                       .ToArray()
                : null;

            Guid? imageInputId = row.ImageHex is null ? null : Guid.ParseExact(row.ImageHex, "N");
            var imageFact = imageInputId is { } imgId ? LoadImageInputFact(connection, sessionId, imgId) : null;

            reloadedMessages.Add(new PersistedMessage
            {
                Role        = row.Role,
                Content     = textPart.BodyText ?? string.Empty,
                ToolCallId  = row.ToolCallId,
                Name        = row.ToolName,
                TextItems   = textItems,
                ToolCalls   = toolCalls,
                Reasoning   = reasoning,
                ImageInputId = imageInputId,
                ImageInput  = imageFact
            });
        }

        var chatMessages = reloadedMessages.Select(TargetContractMappingParticipant.ToChatMessage).ToList();
        var boundary = ChatHistoryInvariants.LastCompleteBoundary(chatMessages);
        if (boundary < 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Incomplete tool group inside mid-history.");
        var rewoundTail = boundary < chatMessages.Count;
        var effectiveChatMessages = rewoundTail ? chatMessages.Take(boundary).ToArray() : chatMessages.ToArray();

        // 工具执行摘要仅来自 tool_call 表（协议声明不在其中）。
        var toolSummaries = new Dictionary<LegacyToolKey, ObservedToolSummary>();
        using (var tCmd = connection.CreateCommand())
        {
            tCmd.CommandText = """
                SELECT run_id, invocation_id, invocation_id_is_synthetic, call_id, tool_name,
                       capability, side_effects, outcome, not_started_reason, preparation_error, approval_outcome
                FROM tool_call
                WHERE session_id = $sid AND pending_inspection_reason IS NULL
                ORDER BY run_id ASC, declaration_ordinal ASC;
                """;
            tCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = tCmd.ExecuteReader();
            while (r.Read())
            {
                var runId = r.GetString(0);
                var invId = r.GetInt32(2) == 1 ? null : r.GetString(1);
                var callId = r.GetString(3);
                var key = LegacyToolKey.From(runId, invId, callId);
                toolSummaries[key] = new ObservedToolSummary(
                    runId, invId, callId, r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetInt32(6) == 1,
                    r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetString(9),
                    r.IsDBNull(10) ? null : r.GetString(10));
            }
        }

        var patchesByTool = new Dictionary<(string RunId, string InvId), List<PatchChange>>();
        using (var patchCmd = connection.CreateCommand())
        {
            patchCmd.CommandText = """
                SELECT p.run_id, p.invocation_id, p.file_index, p.target_path, p.operation, p.patch_state, db.body_text
                FROM tool_patch_file p
                LEFT JOIN content_blob db ON db.session_id = p.session_id AND db.content_id = p.diff_content_id
                WHERE p.session_id = $sid
                ORDER BY p.run_id ASC, p.invocation_id ASC, p.file_index ASC;
                """;
            patchCmd.Parameters.AddWithValue("$sid", sessionId);
            using var pr = patchCmd.ExecuteReader();
            while (pr.Read())
            {
                var state = pr.GetString(5);
                if (state is not (PatchChange.ConfirmedState or PatchChange.UnknownState) || pr.IsDBNull(6))
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"Invalid tool_patch_file state '{state}' or missing diff content.");
                var key = (pr.GetString(0), pr.GetString(1));
                if (!patchesByTool.TryGetValue(key, out var list))
                    patchesByTool[key] = list = [];
                list.Add(new PatchChange(pr.GetString(3), pr.GetString(4), pr.GetString(6), state));
            }
        }

        var runsForUserLookup = new List<(string RunId, string TurnId, long RunOrder, long StartedCommitPos)>();
        using (var runCmd = connection.CreateCommand())
        {
            runCmd.CommandText = "SELECT run_id, turn_id, run_order, started_commit_pos FROM session_run WHERE session_id = $sid;";
            runCmd.Parameters.AddWithValue("$sid", sessionId);
            using var rr = runCmd.ExecuteReader();
            while (rr.Read())
                runsForUserLookup.Add((rr.GetString(0), rr.GetString(1), rr.GetInt64(2), rr.GetInt64(3)));
        }

        // summary_text 是普通摘要文本，绝不按 JSON 解析；历史身份与状态由 timeline_entry / tool_call / tool_patch_file 列读回。
        var historyRows = new List<ObservedHistoryRow>();
        using (var hCmd = connection.CreateCommand())
        {
            hCmd.CommandText = """
                SELECT t.display_entry_id, t.first_commit_position, t.turn_id, t.run_id, t.invocation_id,
                       t.entry_kind, t.summary_text, pb.body_text, rb.body_text,
                       tc.invocation_id_is_synthetic, tc.call_id, tc.tool_name, tc.capability,
                       tc.outcome, tc.business_succeeded, tc.not_started_reason
                FROM timeline_entry t
                LEFT JOIN content_blob pb ON pb.session_id = t.session_id AND pb.content_id = t.primary_content_id
                LEFT JOIN content_blob rb ON rb.session_id = t.session_id AND rb.content_id = t.reasoning_content_id
                LEFT JOIN tool_call tc ON tc.session_id = t.session_id AND tc.run_id = t.run_id AND tc.invocation_id = t.invocation_id
                WHERE t.session_id = $sid
                ORDER BY t.first_commit_position ASC, t.first_event_index ASC;
                """;
            hCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = hCmd.ExecuteReader();
            while (r.Read())
            {
                var kind = r.GetString(5);
                var turnId = r.GetString(2);
                var firstPos = r.GetInt64(1);
                string? runId;
                if (kind == "user")
                    runId = runsForUserLookup
                        .Where(x => string.Equals(x.TurnId, turnId, StringComparison.Ordinal))
                        .OrderByDescending(x => x.StartedCommitPos == firstPos)
                        .ThenBy(x => x.StartedCommitPos)
                        .ThenBy(x => x.RunOrder)
                        .Select(x => x.RunId)
                        .FirstOrDefault();
                else
                    runId = r.IsDBNull(3) ? null : r.GetString(3);

                string? invocationId = null;
                string? callId = null, toolName = null, capability = null, toolState = null, notStarted = null;
                bool? succeeded = null;
                PatchChange[]? patches = null;
                if (kind == "tool")
                {
                    if (r.IsDBNull(9))
                        throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                           $"Tool timeline entry '{r.GetString(0)}' lacks its tool_call projection row.");
                    invocationId = r.GetInt32(9) == 1 ? null : r.GetString(4);
                    if (invocationId is not null && invocationId.EndsWith("#tl", StringComparison.Ordinal))
                        invocationId = invocationId[..^3];
                    callId = r.IsDBNull(10) ? null : r.GetString(10);
                    toolName = r.IsDBNull(11) ? null : r.GetString(11);
                    capability = r.IsDBNull(12) ? null : r.GetString(12);
                    toolState = r.IsDBNull(13) ? null : r.GetString(13);
                    succeeded = r.IsDBNull(14) ? null : r.GetInt32(14) == 1;
                    notStarted = r.IsDBNull(15) ? null : r.GetString(15);
                    var dbInvKey = r.GetString(4);
                    if (runId is not null && patchesByTool.TryGetValue((runId, dbInvKey), out var pl))
                        patches = pl.ToArray();
                }

                historyRows.Add(new ObservedHistoryRow(
                    r.GetString(0), firstPos, turnId, runId, invocationId, callId,
                    toolName, capability, kind,
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8),
                    toolState, succeeded, notStarted, patches));
            }
        }
        // 检查点（最新 active）从 context_checkpoint 与 content_blob 读回。
        SessionLogCheckpoint? latestCheckpoint = null;
        using (var cpCmd = connection.CreateCommand())
        {
            cpCmd.CommandText = """
                SELECT b.body_text
                FROM context_checkpoint c
                JOIN content_blob b ON b.session_id = c.session_id AND b.content_id = c.summary_content_id
                WHERE c.session_id = $sid AND c.status = 'active'
                ORDER BY c.checkpoint_ordinal DESC
                LIMIT 1;
                """;
            cpCmd.Parameters.AddWithValue("$sid", sessionId);
            var cpJson = cpCmd.ExecuteScalar() as string;
            if (cpJson is not null)
                latestCheckpoint = JsonSerializer.Deserialize(cpJson, SessionLogJsonContext.Default.SessionLogCheckpoint);
        }

        var hasCompaction = latestCheckpoint?.HasState ?? false;
        var foldStart = latestCheckpoint?.FoldStartMessageIndex ?? -1;
        var foldEnd = latestCheckpoint?.FoldEndMessageIndex ?? 0;
        long? checkpointModelRev = latestCheckpoint?.ModelSelectionRevision;
        var compactionSummary = hasCompaction ? latestCheckpoint?.State?.Summary : null;
        var retainedUsers = hasCompaction && latestCheckpoint?.State is not null
            ? latestCheckpoint.State.RetainedUserMessages
            : [];

        // NeedsInspection 各分量经 SQLite 查询与已读回状态推导。
        var hasUnacknowledgedUnknown = ScalarLong(
            connection,
            """
            SELECT COUNT(*) FROM tool_call
            WHERE session_id = $sid AND side_effects = 1 AND outcome = 'UnknownResult'
              AND pending_inspection_reason IS NULL AND last_outcome_commit_position > $ackPos;
            """,
            sessionId, ("$ackPos", dbAckThrough)) > 0;

        var unresolvedPreReadRunIds = imageObservations.Values
            .Where(obs => obs.ToolCallId is null && obs.Status == ImageObservationStatus.Unknown)
            .Select(obs => obs.RunId)
            .ToHashSet(StringComparer.Ordinal);
        var hasUnresolvedPreRead = false;
        if (unresolvedPreReadRunIds.Count > 0)
        {
            var runStarted = new List<(string RunId, DateTimeOffset StartedUtc)>();
            using var rCmd = connection.CreateCommand();
            rCmd.CommandText = "SELECT run_id, started_utc FROM session_run WHERE session_id = $sid;";
            rCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = rCmd.ExecuteReader();
            while (r.Read())
                runStarted.Add((r.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(1))));
            hasUnresolvedPreRead = inspectionAcknowledgedUtc is not { } ackUtc ||
                                   runStarted.Any(x => unresolvedPreReadRunIds.Contains(x.RunId) && x.StartedUtc > ackUtc);
        }

        var lastRunHasToolCalls = false;
        if (lastRunId is not null)
        {
            lastRunHasToolCalls = ScalarLong(
                connection,
                "SELECT COUNT(*) FROM tool_call WHERE session_id = $sid AND run_id = $rid AND pending_inspection_reason IS NULL;",
                sessionId, ("$rid", lastRunId)) > 0;
        }

        var needsInspection = hasUnacknowledgedUnknown ||
                              hasUnresolvedPreRead ||
                              (!lastStateWasExecutionIntent && inspectionAcknowledgedUtc is null &&
                               !string.IsNullOrWhiteSpace(pendingInspectionReason)) ||
                              (rewoundTail && !lastRunHasToolCalls);

        var permMigrationPending = PermissionSelectionMigration.Evaluate(
            hasLegacySelection: legacyPerm is not null && permMig is null,
            hasSelection: permV2 is not null,
            hasHistoryRuns: turnCount > 0) == PermissionSelectionMigrationStatus.MigrationPending;

        return new ParticipantObservationSnapshot(
            ParticipantName: "IsolatedSqliteV3",
            SessionId: sessionId,
            WorkspaceRoot: effectiveWorkspace,
            InitialModel: initialModel,
            EffectiveModel: effectiveModel,
            Title: title,
            ProjectId: projectId,
            ProjectAssignmentState: projectAssignment,
            ModelSelections: modelSelections,
            LegacyPermissionSelection: legacyPerm,
            PermissionSelectionV2: permV2,
            PermissionMigration: permMig,
            TurnCount: (int)turnCount,
            RunCount: (int)runCount,
            CanonicalMessages: reloadedMessages,
            EffectiveCanonicalMessages: effectiveChatMessages,
            HasCompactionState: hasCompaction,
            FoldStartMessageIndex: foldStart,
            FoldEndMessageIndex: foldEnd,
            CheckpointModelSelectionRevision: checkpointModelRev,
            CompactionSummary: compactionSummary,
            RetainedUserMessages: retainedUsers,
            Amendments: amendments,
            WorkItems: workItemList,
            ProjectInstructions: projectInstructions,
            ImageObservations: imageObservations.Values.ToArray(),
            NeedsInspection: needsInspection,
            RewoundTail: rewoundTail,
            PermissionMigrationPending: permMigrationPending,
            ToolSummaries: toolSummaries,
            HistoryRows: historyRows);
    }

    private static void ImportBatches(
        SqliteConnection          connection,
        SqliteTransaction         tx,
        SessionContentDatabase    database,
        RawJournalSource          raw,
        ContextOptions?           legacyContextOptions,
        CancellationToken         cancellationToken)
    {
        _ = database;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var sid = raw.ExpectedSessionId;

        string seedWorkspace = "import-seed";
        string seedModelId = "import-seed-model";
        foreach (var b0 in raw.Batches)
        {
            var idRec = b0.Records.FirstOrDefault(r => r.Kind == "identity");
            if (idRec is not null)
            {
                var seedId = idRec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogIdentity);
                if (seedId is not null)
                {
                    seedWorkspace = seedId.WorkspaceRoot;
                    seedModelId = seedId.Model?.ModelId ?? seedModelId;
                }
                break;
            }
        }
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session (session_id, workspace_root, initial_model_id, title, title_pending_generation,
                                     last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                                     created_utc, updated_utc, last_activity_utc)
                VALUES ($sid, $ws, $m, NULL, 1, 0, 0, 0, $now, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$ws", seedWorkspace);
            cmd.Parameters.AddWithValue("$m", seedModelId);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        }

        var converter = new LegacyRunSnapshotConverter();
        var migratedToolFacts = new Dictionary<LegacyToolKey, MigratedToolFactProjection>();
        var seenBatchIds = new HashSet<string>(StringComparer.Ordinal);
        SessionLogIdentity? identity = null;
        var title = new SessionTitle();
        string? projectId = null;
        var projectAssignment = SessionProjectAssignmentState.PendingInitialization;
        var modelSelections = new List<SessionModelSelection>();
        LegacyPermissionSelection? legacyPermission = null;
        SessionPermissionSelectionV2? permissionV2 = null;
        PermissionMigrationRecord? permissionMigration = null;
        var imageInputs = new Dictionary<Guid, SessionImageInputFact>();
        var canonicalImageInputs = new HashSet<Guid>();
        var imageObservations = new Dictionary<Guid, SessionImageObservation>();
        var turns = new List<SessionLogTurn>();
        var imageTurnPositions = new Dictionary<Guid, (long Sequence, int RecordIndex, SessionLogTurn Turn)>();
        var boundImageHistoryIds = new HashSet<Guid>();
        var runsById = new Dictionary<string, (string TurnId, PersistedRun Run)>(StringComparer.Ordinal);
        var runInsertionOrder = new List<string>();
        var messages = new List<PersistedMessage>();
        var msgPresenceMasks = new List<int>();
        var amendments = new Dictionary<string, RunAmendment>(StringComparer.Ordinal);
        var workItems = new Dictionary<string, SessionWorkItem>(StringComparer.Ordinal);
        var projectInstructions = new List<ProjectInstructionRecord>();
        var checkpoints = new List<SessionLogCheckpoint>();
        var audits = new List<(long Sequence, int RecordIndex, AuditRecord Record)>();


        var activeIntentRunIds = new HashSet<string>(StringComparer.Ordinal);
        long acknowledgedThroughCommitPosition = 0;
        string? pendingInspectionReason = null;
        var lastStateWasExecutionIntent = false;
        DateTimeOffset? inspectionAcknowledgedUtc = null;

        for (var batchIdx = 0; batchIdx < raw.Batches.Count; batchIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = raw.Batches[batchIdx];
            RawJournalSourceLoader.ValidateBatchEnvelope(
                new SessionLogBatch
                {
                    Format     = SessionLogFormat.FormatName,
                    SessionId  = batch.SessionId,
                    Sequence   = batch.Sequence,
                    BatchId    = batch.BatchId,
                    WrittenUtc = batch.WrittenUtc,
                    Records    = batch.Records
                },
                raw.ExpectedSessionId, batchIdx + 1L, seenBatchIds, batchIdx + 1);

            InsertCommitBatch(connection, tx, sid, batch);

            var batchHasExecutionIntent = false;
            var batchUnfinishedRunIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rec in batch.Records)
            {
                if (rec.Kind == "session-state")
                {
                    var st = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState);
                    if (st is { ExecutionIntent: true }) batchHasExecutionIntent = true;
                }
                else if (rec.Kind == "run")
                {
                    var lr = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun);
                    if (lr?.Run is { Status: null, Id: { } unfinishedRunId }) batchUnfinishedRunIds.Add(unfinishedRunId);
                }
            }
            if (batchHasExecutionIntent && batchUnfinishedRunIds.Count > 1)
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Batch {batch.Sequence} carries executionIntent=true across multiple unfinished runs ({string.Join(", ", batchUnfinishedRunIds)}); cross-run intent broadcast is forbidden.");

            var slot = 0;
            for (var recIdx = 0; recIdx < batch.Records.Count; recIdx++)
            {
                var rec = batch.Records[recIdx];
                if (!TargetContractMappingParticipant.Frozen22KindDispositions.TryGetValue(rec.Kind, out _))
                    throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                                       $"Unknown required record kind '{rec.Kind}' at sequence {batch.Sequence}.");

                switch (rec.Kind)
                {
                    case "checkpoint":
                        throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                                           "Legacy seven-field 'checkpoint' record is explicitly rejected and never migrated.");

                    case "identity":
                    {
                        if (identity is not null || batch.Sequence != 1)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or misplaced identity record.");
                        identity = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogIdentity)
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null identity.");
                        if (identity.Id != sid || identity.Model is null)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Identity session ID or model mismatch.");
                        UpsertFixedBlob(connection, tx, sid, MetaIdentityContentId, "protocol_opaque", "meta:identity",
                                        JsonSerializer.Serialize(identity, SessionLogJsonContext.Default.SessionLogIdentity), now);
                        break;
                    }

                    case "model-selection":
                    {
                        var sel = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionModelSelection)
                                  ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null model-selection.");
                        sel.Validate();
                        var prevSel = modelSelections.LastOrDefault();
                        if (!sel.IsLegacySchema && sel.PreviousRevision != (prevSel?.Revision ?? 0))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid model selection predecessor revision.");
                        if (sel.Revision != (prevSel?.Revision ?? 0) + 1)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Model selection revisions must be contiguous.");
                        modelSelections.Add(sel);
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "model-selection", sel.Revision,
                                           JsonSerializer.Serialize(sel, SessionLogJsonContext.Default.SessionModelSelection));
                        break;
                    }

                    case "permission-selection":
                    {
                        var schemaName = rec.Payload.TryGetProperty("schema", out var sp) ? sp.GetString() : null;
                        var expectedPermRev = Math.Max(legacyPermission?.Revision ?? 0, permissionV2?.Revision ?? 0) + 1;
                        string json;
                        long rev;
                        if (schemaName == SessionPermissionSelectionV2.CurrentSchema)
                        {
                            var pv2 = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)
                                      ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-selection/2.");
                            pv2.Validate();
                            if (pv2.Revision != expectedPermRev)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Permission selection revisions must be contiguous.");
                            permissionV2 = pv2;
                            json = JsonSerializer.Serialize(pv2, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2);
                            rev = pv2.Revision;
                        }
                        else
                        {
                            var pv1 = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)
                                      ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-selection/1.");
                            pv1.Validate();
                            if (pv1.Revision != expectedPermRev)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Permission selection revisions must be contiguous.");
                            legacyPermission = pv1;
                            json = JsonSerializer.Serialize(pv1, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection);
                            rev = pv1.Revision;
                        }
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "permission-selection", rev, json);
                        break;
                    }

                    case "permission-migration":
                    {
                        if (permissionMigration is not null)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Duplicate permission-migration.");
                        var mig = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)
                                  ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-migration.");
                        mig.Validate();
                        var latestRev = Math.Max(legacyPermission?.Revision ?? 0, permissionV2?.Revision ?? 0);
                        if (mig.Revision != latestRev && mig.Revision != latestRev + 1)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Permission migration revision mismatch.");
                        permissionMigration = mig;
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "permission-migration", mig.Revision,
                                           JsonSerializer.Serialize(mig, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord));
                        break;
                    }

                    case "permission-grant-event":
                    {
                        var ge = rec.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null permission-grant-event.");
                        ge.Validate();
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "permission-grant-event", null,
                                           JsonSerializer.Serialize(ge, PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord));
                        break;
                    }

                    case "user-input":
                    {
                        var imgFact = rec.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)
                                      ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null user-input.");
                        var imgText = imgFact.ValidateAndGetText();
                        if (recIdx + 1 >= batch.Records.Count)
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "user-input must be immediately followed by turn or run-amendment.");
                        var nextRec = batch.Records[recIdx + 1];
                        var adjacentValid = false;
                        if (imgFact.AmendmentId is null && nextRec.Kind == "turn")
                        {
                            var nextTurn = nextRec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogTurn);
                            adjacentValid = nextTurn is not null && nextTurn.Id == imgFact.TurnId &&
                                            nextTurn.ImageInputId == imgFact.Input.Id && nextTurn.UserInput == imgText;
                        }
                        else if (imgFact.AmendmentId is not null && nextRec.Kind == "run-amendment")
                        {
                            var nextAmend = nextRec.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment);
                            adjacentValid = nextAmend is not null && nextAmend.Id == imgFact.AmendmentId &&
                                            nextAmend.TurnId == imgFact.TurnId && nextAmend.ImageInputId == imgFact.Input.Id &&
                                            nextAmend.Text == imgText && nextAmend.DisplayText == imgText;
                        }
                        if (!adjacentValid)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "user-input does not match its adjacent turn or run-amendment.");
                        if (!imageInputs.TryAdd(imgFact.Input.Id, imgFact))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Duplicate image input ID '{imgFact.Input.Id}'.");
                        InsertImageInput(connection, tx, sid, imgFact, batch.Sequence, now);
                        UpsertFixedBlob(connection, tx, sid, $"imgfact-{imgFact.Input.Id:N}", "project_instructions", $"imgf:{imgFact.Input.Id:N}",
                                        JsonSerializer.Serialize(imgFact, SessionImageJsonContext.Default.SessionImageInputFact), now);
                        break;
                    }

                    case SessionImageObservation.Kind:
                    {
                        var obs = SessionImageObservation.Read(rec.Payload);
                        if (!runsById.ContainsKey(obs.RunId) ||
                            obs.Images.Any(img => !canonicalImageInputs.Contains(img.InputId) ||
                                                  !imageInputs[img.InputId].Input.Attachments.Any(att =>
                                                      att.Id == img.ImageId && att.Sha256 == img.Sha256 && att.Number == img.Number)))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Image observation references unknown run or image source.");
                        if (imageObservations.TryGetValue(obs.Id, out var prevObs) &&
                            (prevObs.Status != ImageObservationStatus.Unknown ||
                             prevObs.Key != obs.Key || prevObs.RunId != obs.RunId ||
                             prevObs.ToolCallId != obs.ToolCallId || prevObs.McpInvocationId != obs.McpInvocationId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Image observation mutated immutable identity or settled status.");
                        imageObservations[obs.Id] = obs;
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "image-observation", null,
                                           JsonSerializer.Serialize(obs, ImageObservationJsonContext.Default.SessionImageObservation));
                        break;
                    }

                    case "turn":
                    {
                        var turn = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogTurn)
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null turn.");
                        if (turns.Any(t => t.Id == turn.Id))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Duplicate turn '{turn.Id}'.");
                        if (turn.ImageInputId is not null && (recIdx == 0 || batch.Records[recIdx - 1].Kind != "user-input"))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Image turn must immediately follow user-input.");
                        turns.Add(turn);
                        if (turn.ImageInputId is { } turnImgId)
                            imageTurnPositions[turnImgId] = (batch.Sequence, recIdx, turn);

                        var cid = PutBlob(connection, tx, sid, SessionContentSourceScope.UserInput, $"turn:{turn.Id}", turn.UserInput, now);
                        Exec(connection, tx, """
                            INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, image_input_id, created_commit_pos, created_utc)
                            VALUES ($sid, $tid, $ord, $cid, $img, $pos, $now);
                            """,
                            ("$sid", sid), ("$tid", turn.Id), ("$ord", turns.Count - 1),
                            ("$cid", cid), ("$img", turn.ImageInputId is { } img ? img.ToString("N") : DBNull.Value),
                            ("$pos", batch.Sequence), ("$now", batch.WrittenUtc.ToUnixTimeMilliseconds()));
                        break;
                    }

                    case "run":
                    {
                        var logRun = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogRun)
                                     ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null run.");
                        if (turns.All(t => t.Id != logRun.TurnId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Run '{logRun.Run.Id}' references unknown turn '{logRun.TurnId}'.");
                        if (runsById.TryGetValue(logRun.Run.Id, out var existingRunEntry))
                        {
                            if (existingRunEntry.TurnId != logRun.TurnId)
                                throw new StorageContractException(
                                    StorageErrorCategory.IdentityOrOwnershipConflict,
                                    $"Run '{logRun.Run.Id}' belongs to turn '{existingRunEntry.TurnId}', cannot be reused in turn '{logRun.TurnId}'.");
                        }

                        var intentSignal = batchHasExecutionIntent && logRun.Run.Status is null
                            ? LegacyIntentSignal.ExplicitBatchIntent
                            : logRun.Run.Status is null && activeIntentRunIds.Contains(logRun.Run.Id)
                                ? LegacyIntentSignal.SameRunDeduplicatedIntent
                                : LegacyIntentSignal.None;
                        if (intentSignal == LegacyIntentSignal.ExplicitBatchIntent)
                            activeIntentRunIds.Add(logRun.Run.Id);
                        else if (intentSignal == LegacyIntentSignal.None)
                            activeIntentRunIds.Remove(logRun.Run.Id);

                        var runFacts = converter.ConvertRunSnapshot(logRun.TurnId, logRun.Run, batch.Sequence, intentSignal);
                        if (!runsById.ContainsKey(logRun.Run.Id))
                            runInsertionOrder.Add(logRun.Run.Id);
                        runsById[logRun.Run.Id] = (logRun.TurnId, logRun.Run);

                        UpsertRunRow(connection, tx, sid, logRun.TurnId, logRun.Run, batch.Sequence);

                        var callsByKey = new Dictionary<LegacyToolKey, PersistedToolCallRecord>();
                        foreach (var tc in logRun.Run.ToolCalls ?? [])
                        {
                            var tKey = LegacyToolKey.From(logRun.Run.Id, tc.InvocationId, tc.CallId);
                            if (!callsByKey.TryAdd(tKey, tc))
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   $"Duplicate tool call key '{tKey}' in run snapshot '{logRun.Run.Id}'.");
                        }

                        var factKeysInSnapshot = new HashSet<LegacyToolKey>();
                        foreach (var fact in runFacts)
                        {
                            if (fact.FactKind is not ("tool.intent" or "tool.snapshot-initial" or "tool.state-changed"))
                                continue;
                            var tKey = LegacyToolKey.From(logRun.Run.Id, fact.InvocationId, fact.CallId!);
                            if (!callsByKey.TryGetValue(tKey, out var tc))
                                throw new StorageContractException(
                                    StorageErrorCategory.DataCorruption,
                                    $"Incremental fact '{fact.FactKind}' for '{tKey}' has no matching call in run snapshot '{logRun.Run.Id}'.");
                            factKeysInSnapshot.Add(tKey);

                            var outcome = TargetContractMappingParticipant.ParseOutcomeState(tc.State);
                            var hasIntent = fact.FactKind == "tool.intent" ||
                                            (migratedToolFacts.TryGetValue(tKey, out var existingFact) && existingFact.HasDurableIntent);
                            long? lastUnknownPos = migratedToolFacts.TryGetValue(tKey, out var prevFact)
                                ? prevFact.LastUnknownCommitPosition
                                : null;
                            if (tc.SideEffects && outcome == ToolOutcomeState.UnknownResult)
                                lastUnknownPos = batch.Sequence;

                            var mf = new MigratedToolFactProjection(
                                Key: tKey,
                                TurnId: logRun.TurnId,
                                InvocationId: tc.InvocationId,
                                CallId: tc.CallId,
                                ToolName: tc.ToolName,
                                Capability: tc.Capability,
                                SideEffects: tc.SideEffects,
                                OutcomeState: outcome,
                                BusinessSucceeded: prevFact?.BusinessSucceeded,
                                ResultContent: prevFact?.ResultContent,
                                Stdout: prevFact?.Stdout,
                                Stderr: prevFact?.Stderr,
                                PatchChanges: prevFact?.PatchChanges,
                                Approval: tc.Approval,
                                NotStartedReason: tc.NotStartedReason,
                                PreparationError: tc.PreparationError,
                                HasDurableIntent: hasIntent,
                                LastUnknownCommitPosition: lastUnknownPos,
                                RequiresInspection: false);
                            migratedToolFacts[tKey] = mf;
                        }

                        SyncRunSummaryToolCalls(connection, tx, sid, logRun.Run.Id, logRun.TurnId,
                            logRun.Run.ToolCalls ?? [], migratedToolFacts, batch.Sequence, now);
                        break;
                    }
                    case "message":
                    {
                        var logMsg = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogMessage)
                                     ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null message.");
                        var pMsg = logMsg.Message
                                   ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null message body.");
                        pMsg.ValidateTextItems();
                        if (pMsg.Reasoning is not null)
                        {
                            foreach (var r in pMsg.Reasoning)
                                if (!string.Equals(PersistedReasoning.ComputeOpaqueHash(r.ProtectedData, r.ItemId),
                                                   r.OpaqueHash, StringComparison.Ordinal))
                                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                       "Opaque reasoning hash mismatch (payload redacted).");
                        }
                        if (pMsg.ImageInputId is { } msgImgId)
                        {
                            if (pMsg.Role != nameof(ChatRole.User) ||
                                !imageInputs.TryGetValue(msgImgId, out var matchedFact) ||
                                pMsg.Content != matchedFact.ValidateAndGetText() ||
                                !canonicalImageInputs.Add(msgImgId))
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   "Invalid canonical image input binding.");
                            pMsg = pMsg with { ImageInput = matchedFact };
                        }
                        var msgIndex = messages.Count;
                        messages.Add(pMsg);
                        InsertProtocolMessage(connection, tx, sid, msgIndex, pMsg, batch.Sequence, ref slot, now);
                        var mask = (pMsg.ToolCalls is not null ? 1 : 0) |
                                   (pMsg.TextItems is not null ? 2 : 0) |
                                   (pMsg.Reasoning is not null ? 4 : 0);
                        msgPresenceMasks.Add(mask);
                        break;
                    }

                    case "run-amendment":
                    {
                        var amend = rec.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)
                                    ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null run-amendment.");
                        amend.Validate();
                        if (!runsById.ContainsKey(amend.RunId))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Amendment references unknown run.");
                        if (amendments.TryGetValue(amend.Id, out var priorAmend))
                        {
                            if (priorAmend.CanonicalMessageIndex is not null ||
                                amend.CanonicalMessageIndex is null ||
                                priorAmend with { CanonicalMessageIndex = amend.CanonicalMessageIndex } != amend)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Amendment rewritten or applied more than once.");
                        }
                        else if (amend.CanonicalMessageIndex is not null)
                        {
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Applied amendment lacks prior acceptance record.");
                        }
                        if (amend.ImageInputId is { } amendImgId)
                        {
                            if (!imageInputs.TryGetValue(amendImgId, out var aFact) ||
                                aFact.AmendmentId != amend.Id || aFact.TurnId != amend.TurnId)
                                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                                   "Amendment image input mismatch.");
                            amend = amend with { ImageInput = aFact };
                        }
                        if (amend.CanonicalMessageIndex is { } aIdx &&
                            (aIdx >= messages.Count || messages[aIdx].Role != nameof(ChatRole.User) ||
                             messages[aIdx].Content != amend.Text))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Amendment canonical message binding mismatch.");
                        amendments[amend.Id] = amend;
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "run-amendment", null,
                                           JsonSerializer.Serialize(amend, SessionLogJsonContext.Default.RunAmendment));
                        break;
                    }

                    case "work-item":
                    {
                        var wi = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionWorkItem)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null work-item.");
                        wi.Validate();
                        if (turns.All(t => t.Id != wi.SourceTurnId) || !runsById.ContainsKey(wi.UpdatedRunId) ||
                            wi.EvidenceMessageIndexes.Any(idx => idx >= messages.Count || messages[idx].Role != nameof(ChatRole.Tool)))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Work item references unknown source or non-tool evidence.");
                        if (workItems.TryGetValue(wi.Id, out var priorWi))
                        {
                            if (priorWi.SourceTurnId != wi.SourceTurnId || wi.Revision != priorWi.Revision + 1)
                                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                   "Work item revision chain mismatch.");
                        }
                        else if (wi.Revision != 1 || workItems.Count >= 128)
                        {
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid initial work-item revision or limit exceeded.");
                        }
                        workItems[wi.Id] = wi;
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "work-item", wi.Revision,
                                           JsonSerializer.Serialize(wi, SessionLogJsonContext.Default.SessionWorkItem));
                        break;
                    }

                    case "project-instructions":
                    {
                        var pi = rec.Payload.Deserialize(SessionLogJsonContext.Default.ProjectInstructionRecord)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null project-instructions.");
                        if (pi.Schema != "tinyharness.project-instructions/1" ||
                            pi.Action is not ("rules-applied" or "scopes-tracked"))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                               "Invalid project-instructions schema or action.");
                        if (pi.Action == "scopes-tracked")
                        {
                            var prevPi = projectInstructions.LastOrDefault()
                                         ?? throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                               "scopes-tracked lacks prior rules-applied snapshot.");
                            pi = pi with
                            {
                                Snapshot = pi.Snapshot with
                                {
                                    Documents = prevPi.Snapshot.Documents,
                                    Omissions = prevPi.Snapshot.Omissions
                                }
                            };
                        }
                        projectInstructions.Add(pi);
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "project-instructions", null,
                                           JsonSerializer.Serialize(pi, SessionLogJsonContext.Default.ProjectInstructionRecord));
                        break;
                    }

                    case "compaction-checkpoint":
                    {
                        var cp = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogCheckpoint)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null compaction-checkpoint.");
                        if (cp.HasState && (cp.State is null || cp.State.Schema != CompactionState.CurrentSchema ||
                                            string.IsNullOrWhiteSpace(cp.State.Summary)))
                            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                                               "Invalid compaction-checkpoint schema or summary.");
                        if (cp.ModelSelectionRevision is { } cpRev && modelSelections.All(s => s.Revision != cpRev))
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Compaction checkpoint references unknown model selection.");
                        if (cp.HasState)
                        {
                            var cpOptions = modelSelections.FirstOrDefault(s => s.Revision == cp.ModelSelectionRevision)?.Context
                                         ?? modelSelections.FirstOrDefault()?.Context
                                         ?? legacyContextOptions;
                            TargetContractMappingParticipant.ValidateCheckpointAgainstMessages(cp, messages, projectInstructions, cpOptions);
                        }
                        checkpoints.Add(cp);

                        var ordinal = checkpoints.Count;
                        Exec(connection, tx, "UPDATE context_checkpoint SET status = 'superseded' WHERE session_id = $sid AND status = 'active';",
                            ("$sid", sid));
                        var summaryCid = PutBlob(connection, tx, sid, SessionContentSourceScope.CompactionSummary,
                                                 $"cp:{batch.Sequence}:{recIdx}",
                                                 JsonSerializer.Serialize(cp, SessionLogJsonContext.Default.SessionLogCheckpoint), now);
                        var cpEventId = ReserveSlot(connection, tx, sid, batch.Sequence, ref slot, "context_checkpoint");
                        var foldStartDb = Math.Max(0, cp.FoldStartMessageIndex);
                        var foldEndDb = Math.Max(foldStartDb + 1, cp.FoldEndMessageIndex);
                        Exec(connection, tx, """
                            INSERT INTO context_checkpoint (session_id, checkpoint_id, checkpoint_ordinal,
                                fold_start_message_index, fold_end_message_index, model_selection_revision,
                                summary_content_id, status, created_commit_pos, created_event_index, event_id)
                            VALUES ($sid, $cid, $ord, $fs, $fe, $mrev, $sum, 'active', $pos, $eidx, $eid);
                            """,
                            ("$sid", sid), ("$cid", $"cp-{ordinal}"), ("$ord", ordinal), ("$fs", foldStartDb), ("$fe", foldEndDb),
                            ("$mrev", cp.ModelSelectionRevision is { } rev ? rev : DBNull.Value),
                            ("$sum", summaryCid), ("$pos", batch.Sequence), ("$eidx", SlotIndexFromId(cpEventId)), ("$eid", cpEventId));
                        break;
                    }

                    case "session-state":
                    {
                        var st = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState)
                                 ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null session-state.");
                        lastStateWasExecutionIntent = st.ExecutionIntent;
                        pendingInspectionReason = st.PendingInspectionReason;
                        inspectionAcknowledgedUtc = st.InspectionAcknowledgedUtc;
                        if (st.InspectionAcknowledgedUtc is not null)
                            acknowledgedThroughCommitPosition = batch.Sequence;
                        break;
                    }

                    case "project-binding":
                    {
                        var boundPid = SessionLogProjectBinding.Parse(rec.Payload);
                        if (projectId is not null || projectAssignment != SessionProjectAssignmentState.PendingInitialization)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or conflicting project-binding.");
                        projectId = boundPid;
                        projectAssignment = SessionProjectAssignmentState.Project;
                        break;
                    }

                    case "project-assignment":
                        SessionLogProjectAssignment.ValidateNoProject(rec.Payload);
                        if (projectId is not null || projectAssignment != SessionProjectAssignmentState.PendingInitialization)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Duplicate or conflicting project-assignment.");
                        projectAssignment = SessionProjectAssignmentState.NoProject;
                        break;

                    case "project-unassignment":
                    {
                        var unPid = SessionLogProjectUnassignment.Parse(rec.Payload);
                        if (projectAssignment != SessionProjectAssignmentState.Project || projectId != unPid)
                            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                               "Mismatched project-unassignment.");
                        projectId = null;
                        projectAssignment = SessionProjectAssignmentState.NoProject;
                        break;
                    }

                    case "session-title":
                    {
                        var t = rec.Payload.Deserialize(SessionLogJsonContext.Default.SessionTitle)
                                ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null session-title.");
                        t.Validate();
                        if (t.Name is not null || title.Name is null)
                        {
                            title = t;
                            Exec(connection, tx, "UPDATE session SET title = $name, title_pending_generation = $pend WHERE session_id = $sid;",
                                ("$name", title.Name is null ? DBNull.Value : title.Name), ("$pend", title.Pending ? 1 : 0), ("$sid", sid));
                            InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "session-title", null,
                                               JsonSerializer.Serialize(title, SessionLogJsonContext.Default.SessionTitle));
                        }
                        break;
                    }

                    case "audit":
                    {
                        var audit = rec.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)
                                    ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null audit.");
                        if (string.IsNullOrWhiteSpace(audit.RunId) || string.IsNullOrWhiteSpace(audit.Kind))
                            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Invalid audit record.");
                        audits.Add((batch.Sequence, recIdx, audit));
                        InsertControlEvent(connection, tx, sid, batch.Sequence, ref slot, "audit", null, rec.Payload.GetRawText());
                        break;
                    }

                    case "history":
                    {
                        var hItem = rec.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)
                                    ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null history.");
                        hItem = hItem.WithImageInputDisplayId();
                        if (hItem.ImageInput is { } boundImg) boundImageHistoryIds.Add(boundImg.Id);

                        if (hItem.Kind == SessionHistoryKind.Tool)
                        {
                            var corr = converter.ConvertToolHistoryItem(hItem, batch.Sequence);
                            if (hItem.RunId is not null && runsById.TryGetValue(hItem.RunId, out var trackedRun))
                            {
                                var updatedCalls = (trackedRun.Run.ToolCalls ?? []).ToList();
                                var matchIdx = updatedCalls.FindIndex(c =>
                                    hItem.InvocationId is not null
                                        ? c.InvocationId == hItem.InvocationId
                                        : c.InvocationId is null && c.CallId == hItem.CallId);
                                var isSideEffect = hItem.Capability is not null && !ToolCapabilities.IsReadOnly(hItem.Capability);
                                var reconciledCall = new PersistedToolCallRecord
                                {
                                    CallId = hItem.CallId ?? string.Empty,
                                    InvocationId = corr.ResolvedInvocationId,
                                    ToolName = hItem.ToolName ?? string.Empty,
                                    Capability = hItem.Capability,
                                    SideEffects = isSideEffect,
                                    Summary = hItem.Summary ?? string.Empty,
                                    PreparationError = hItem.PreparationError,
                                    NotStartedReason = hItem.NotStartedReason,
                                    Approval = hItem.Approval,
                                    State = hItem.State ?? string.Empty
                                };
                                if (matchIdx >= 0) updatedCalls[matchIdx] = reconciledCall;
                                else updatedCalls.Add(reconciledCall);
                                runsById[hItem.RunId] = (trackedRun.TurnId, trackedRun.Run with { ToolCalls = updatedCalls });

                                var resolvedKey = LegacyToolKey.From(hItem.RunId, corr.ResolvedInvocationId, hItem.CallId!);
                                var legacyFallbackKey = LegacyToolKey.From(hItem.RunId, null, hItem.CallId!);
                                MigratedToolFactProjection? prevFact = null;
                                if (migratedToolFacts.TryGetValue(resolvedKey, out var exactPrev))
                                    prevFact = exactPrev;
                                else if (corr.UsedOneSidedFallback && migratedToolFacts.TryGetValue(legacyFallbackKey, out var fallbackPrev))
                                {
                                    prevFact = fallbackPrev;
                                    migratedToolFacts.Remove(legacyFallbackKey);
                                }

                                var outcome = TargetContractMappingParticipant.ParseOutcomeState(hItem.State!);
                                long? lastUnknownPos = prevFact?.LastUnknownCommitPosition;
                                if (isSideEffect && outcome == ToolOutcomeState.UnknownResult)
                                    lastUnknownPos = batch.Sequence;

                                var mf = new MigratedToolFactProjection(
                                    Key: resolvedKey,
                                    TurnId: hItem.TurnId,
                                    InvocationId: corr.ResolvedInvocationId,
                                    CallId: hItem.CallId!,
                                    ToolName: hItem.ToolName ?? prevFact?.ToolName ?? string.Empty,
                                    Capability: hItem.Capability ?? prevFact?.Capability,
                                    SideEffects: isSideEffect,
                                    OutcomeState: outcome,
                                    BusinessSucceeded: hItem.Succeeded,
                                    ResultContent: hItem.Text,
                                    Stdout: hItem.Stdout,
                                    Stderr: hItem.Stderr,
                                    PatchChanges: hItem.PatchChanges?.ToArray(),
                                    Approval: hItem.Approval ?? prevFact?.Approval,
                                    NotStartedReason: hItem.NotStartedReason ?? prevFact?.NotStartedReason,
                                    PreparationError: hItem.PreparationError ?? prevFact?.PreparationError,
                                    HasDurableIntent: prevFact?.HasDurableIntent ?? false,
                                    LastUnknownCommitPosition: lastUnknownPos,
                                    RequiresInspection: false);
                                migratedToolFacts[resolvedKey] = mf;

                                SyncRunSummaryToolCalls(connection, tx, sid, hItem.RunId, trackedRun.TurnId,
                                    updatedCalls, migratedToolFacts, batch.Sequence, now);
                            }
                        }

                        WriteTimelineRow(connection, tx, sid, batch.Sequence, recIdx, hItem.Id, hItem.Kind, hItem.TurnId,
                                         hItem.RunId, hItem.InvocationId, hItem.CallId, hItem.ToolName, hItem.Capability,
                                         hItem.Summary, hItem.Text, hItem.Reasoning, hItem.State, hItem.Succeeded, hItem.NotStartedReason,
                                         hItem.PatchChanges?.ToArray(), now);
                        break;
                    }
                }
            }
        }

        if (identity?.Model is null)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Missing identity record.");

        // 未绑定含图回合投影为 user 历史行。
        foreach (var (imgId, info) in imageTurnPositions)
        {
            if (boundImageHistoryIds.Contains(imgId)) continue;
            var projectedId = SessionHistoryItem.ImageInputDisplayId(identity.Id, imgId);
            var turnFirstRunId = runsById.Values.FirstOrDefault(r => r.TurnId == info.Turn.Id).Run?.Id;
            WriteTimelineRow(connection, tx, sid, info.Sequence, info.RecordIndex, projectedId, SessionHistoryKind.User,
                             info.Turn.Id, turnFirstRunId, null, null, null, null, null, info.Turn.UserInput, null,
                             null, null, null, null, now);
        }
        var chatMessages = messages.Select(TargetContractMappingParticipant.ToChatMessage).ToList();
        var boundary = ChatHistoryInvariants.LastCompleteBoundary(chatMessages);
        if (boundary < 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, "Incomplete tool group inside mid-history.");

        // 最新检查点针对有效边界再做一次完整校验。
        var latestCheckpoint = checkpoints.LastOrDefault();
        if (latestCheckpoint is { HasState: true })
        {
            var effectiveMsgs = chatMessages.Take(boundary).ToArray();
            var cpOptions = modelSelections.FirstOrDefault(s => s.Revision == latestCheckpoint.ModelSelectionRevision)?.Context
                         ?? modelSelections.FirstOrDefault()?.Context
                         ?? legacyContextOptions;
            var ctx = new ConversationContext(cpOptions);
            try
            {
                ctx.Restore(effectiveMsgs, latestCheckpoint.State!, true,
                            latestCheckpoint.FoldStartMessageIndex, latestCheckpoint.FoldEndMessageIndex,
                            latestCheckpoint.ModelSelectionRevision);
                if (projectInstructions.Count > 0)
                    ctx.RestoreProjectInstructions(projectInstructions);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
            {
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Compaction checkpoint validation failed: {ex.Message}", ex);
            }
        }

        _ = ReconcileAuditsSqlite(audits);

        Exec(connection, tx, """
            UPDATE session SET last_commit_position = $lastPos, complete_protocol_boundary = $boundary,
                acknowledged_through_commit_position = $ack, last_activity_utc = $now
            WHERE session_id = $sid;
            """,
            ("$lastPos", raw.Batches[^1].Sequence), ("$boundary", boundary), ("$ack", acknowledgedThroughCommitPosition),
            ("$now", now), ("$sid", sid));

        UpsertFixedBlob(connection, tx, sid, MetaMsgPresenceContentId, "protocol_opaque", "meta:msgpresence",
                        SerializeIntArray(msgPresenceMasks), now);

        // 持久化派生会话状态供纯 SQL 观察读取。
        using (var ms = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("lastRunId", runInsertionOrder.Count > 0 ? runInsertionOrder[^1] : null);
                writer.WriteNumber("ackThrough", acknowledgedThroughCommitPosition);
                writer.WriteString("pendingInspectionReason", pendingInspectionReason);
                writer.WriteString("inspectionAckUtc", inspectionAcknowledgedUtc is { } ack ? ack.ToString("O") : null);
                writer.WriteBoolean("lastExecIntent", lastStateWasExecutionIntent);
                writer.WriteNumber("turnCount", turns.Count);
                writer.WriteNumber("runCount", runsById.Count);
                writer.WriteString("projectId", projectId);
                writer.WriteNumber("projectAssignment", (int)projectAssignment);
                writer.WriteEndObject();
            }
            UpsertFixedBlob(connection, tx, sid, MetaStateContentId, "protocol_opaque", "meta:session-state",
                            Encoding.UTF8.GetString(ms.ToArray()), now);
        }
    }

    private static UsageReconciliationResult ReconcileAuditsSqlite(List<(long Sequence, int RecordIndex, AuditRecord Record)> audits)
    {
        if (audits.Count == 0) return new UsageReconciliationResult([], 0, 0, 0, 0, 0);
        return TargetContractMappingParticipant.ReconcileUsageAudits(audits);
    }

    /// <summary>
    ///     <para>仅从 SQLite <c>session_control_event</c> 已落库的 audit 载荷重读并执行用量关联去重。</para>
    ///     <para>Reads persisted audit payloads from SQLite <c>session_control_event</c> and reconciles usage correlation and deduplication.</para>
    /// </summary>
    internal static UsageReconciliationResult ReadUsageReconciliationFromSqlite(SqliteConnection connection, string sessionId)
    {
        var audits = new List<(long Sequence, int RecordIndex, AuditRecord Record)>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT commit_position, event_index, payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'audit'
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var record = JsonSerializer.Deserialize(reader.GetString(2), PersistenceJsonContext.Default.AuditRecord)
                         ?? throw new StorageContractException(StorageErrorCategory.DataCorruption, "Null persisted audit row.");
            audits.Add((reader.GetInt64(0), reader.GetInt32(1), record));
        }
        return TargetContractMappingParticipant.ReconcileUsageAudits(audits);
    }

    // ─────────────────────────── SQLite 写入辅助 ───────────────────────────

    private static void InsertCommitBatch(SqliteConnection connection, SqliteTransaction tx, string sid, RawOrderedJournalBatch batch)
    {
        var rawPayload = string.Concat(batch.Records.Select(r => r.Payload.GetRawText()));
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawPayload)));
        var commitId = string.IsNullOrWhiteSpace(batch.BatchId) || batch.BatchId.Length > 128
            ? $"batch-{batch.Sequence}"
            : batch.BatchId;
        Exec(connection, tx, """
            INSERT INTO commit_batch (session_id, commit_position, commit_id, event_count, payload_sha256, written_utc, legacy_batch_id)
            VALUES ($sid, $pos, $cid, $cnt, $sha, $now, $lbn);
            """,
            ("$sid", sid), ("$pos", batch.Sequence), ("$cid", commitId),
            ("$cnt", Math.Max(1, batch.Records.Count)), ("$sha", sha),
            ("$now", batch.WrittenUtc.ToUnixTimeMilliseconds()), ("$lbn", batch.BatchId));
    }

    private static string ReserveSlot(SqliteConnection connection, SqliteTransaction tx, string sid, long pos, ref int slot, string eventTable)
    {
        var eventIndex = slot++;
        var eventId = $"ev-{pos}-{eventIndex}";
        Exec(connection, tx, """
            INSERT INTO batch_event_slot (session_id, commit_position, event_index, event_id, event_table)
            VALUES ($sid, $pos, $eidx, $eid, $tbl);
            """,
            ("$sid", sid), ("$pos", pos), ("$eidx", eventIndex), ("$eid", eventId), ("$tbl", eventTable));
        return eventId;
    }

    private static int SlotIndexFromId(string eventId)
    {
        var idx = eventId.LastIndexOf('-');
        return int.Parse(eventId[(idx + 1)..], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void InsertControlEvent(SqliteConnection connection, SqliteTransaction tx, string sid, long pos,
                                           ref int slot, string kind, long? revision, string payloadJson)
    {
        var eventId = ReserveSlot(connection, tx, sid, pos, ref slot, "session_control_event");
        Exec(connection, tx, """
            INSERT INTO session_control_event (session_id, commit_position, event_index, event_id, event_kind, revision, payload_json)
            VALUES ($sid, $pos, $eidx, $eid, $kind, $rev, $json);
            """,
            ("$sid", sid), ("$pos", pos), ("$eidx", SlotIndexFromId(eventId)), ("$eid", eventId),
            ("$kind", kind), ("$rev", revision is { } r ? r : DBNull.Value), ("$json", payloadJson));
    }

    private static void InsertImageInput(SqliteConnection connection, SqliteTransaction tx, string sid,
                                         SessionImageInputFact imgFact, long pos, long nowMs)
    {
        Exec(connection, tx, """
            INSERT INTO session_image_input (session_id, input_id, model_epoch, created_commit_pos, created_utc)
            VALUES ($sid, $iid, 0, $pos, $now) ON CONFLICT(session_id, input_id) DO NOTHING;
            """,
            ("$sid", sid), ("$iid", imgFact.Input.Id.ToString("N")), ("$pos", pos), ("$now", nowMs));
    }

    private static void InsertProtocolMessage(SqliteConnection connection, SqliteTransaction tx, string sid, int msgIndex,
                                              PersistedMessage pMsg, long pos, ref int slot, long nowMs)
    {
        var messageId = $"pm-{msgIndex:D10}";
        string? imageHex = pMsg.ImageInputId?.ToString("N");
        if (imageHex is not null)
            Exec(connection, tx, """
                INSERT INTO session_image_input (session_id, input_id, model_epoch, created_commit_pos, created_utc)
                VALUES ($sid, $iid, 0, $pos, $now) ON CONFLICT(session_id, input_id) DO NOTHING;
                """, ("$sid", sid), ("$iid", imageHex), ("$pos", pos), ("$now", nowMs));

        var eventId = ReserveSlot(connection, tx, sid, pos, ref slot, "protocol_message");
        var textCid = PutBlob(connection, tx, sid,
                              pMsg.Role == nameof(ChatRole.User) ? SessionContentSourceScope.UserInput
                              : pMsg.Role == nameof(ChatRole.Tool) ? SessionContentSourceScope.ToolProtocolResult
                              : SessionContentSourceScope.AssistantText,
                              $"msg:{msgIndex:D10}", pMsg.Content ?? string.Empty, nowMs);

        Exec(connection, tx, """
            INSERT INTO protocol_message (session_id, message_id, protocol_index, run_id, role, tool_call_id, tool_name,
                image_input_id, created_commit_pos, created_event_index, event_id)
            VALUES ($sid, $mid, $idx, NULL, $role, $tcid, $tname, $img, $pos, $eidx, $eid);
            """,
            ("$sid", sid), ("$mid", messageId), ("$idx", msgIndex), ("$role", pMsg.Role),
            ("$tcid", pMsg.ToolCallId is null ? DBNull.Value : pMsg.ToolCallId),
            ("$tname", pMsg.Name is null ? DBNull.Value : pMsg.Name),
            ("$img", imageHex is null ? DBNull.Value : imageHex),
            ("$pos", pos), ("$eidx", SlotIndexFromId(eventId)), ("$eid", eventId));

        var partIdx = 0;
        InsertPart(connection, tx, sid, messageId, partIdx++, "text", textCid, null, null, null, null, null, null);

        if (pMsg.TextItems is not null)
        {
            for (var i = 0; i < pMsg.TextItems.Count; i++)
            {
                var item = pMsg.TextItems[i];
                var itemCid = PutBlob(connection, tx, sid, SessionContentSourceScope.AssistantText,
                                      $"msg:{msgIndex:D10}:item:{i}",
                                      JsonSerializer.Serialize(item, SessionLogJsonContext.Default.AssistantTextItem), nowMs);
                InsertPart(connection, tx, sid, messageId, partIdx++, "assistant_text_item", itemCid, null, item.Phase, null, null, null, null);
            }
        }

        if (pMsg.ToolCalls is not null)
        {
            for (var i = 0; i < pMsg.ToolCalls.Count; i++)
            {
                var tc = pMsg.ToolCalls[i];
                var tcCid = PutBlob(connection, tx, sid, SessionContentSourceScope.ToolArguments,
                                    $"msg:{msgIndex:D10}:tcdecl:{i}",
                                    JsonSerializer.Serialize(tc, SessionLogJsonContext.Default.PersistedToolCall), nowMs);
                // 协议工具声明仅存 protocol_message_part，不写入 tool_call 执行事实表。
                InsertPart(connection, tx, sid, messageId, partIdx++, "text", tcCid, "tc-decl", null, null, null, tc.Id, tc.Name);
            }
        }

        if (pMsg.Reasoning is not null)
        {
            for (var i = 0; i < pMsg.Reasoning.Count; i++)
            {
                var r = pMsg.Reasoning[i];
                var rCid = PutBlob(connection, tx, sid, SessionContentSourceScope.AssistantReasoning,
                                   $"msg:{msgIndex:D10}:r:{i}",
                                   JsonSerializer.Serialize(r, SessionLogJsonContext.Default.PersistedReasoning), nowMs);
                var sha = r.OpaqueHash is { Length: 64 } ? r.OpaqueHash.ToLowerInvariant() : null;
                InsertPart(connection, tx, sid, messageId, partIdx++, "reasoning", rCid, null, null, sha, null, null, null);
            }
        }
    }

    private static void InsertPart(SqliteConnection connection, SqliteTransaction tx, string sid, string messageId,
                                   int partIndex, string kind, string? contentId, string? protocolItemId, string? phase,
                                   string? opaqueSha, string? runId, string? toolCallId, string? toolName)
    {
        Exec(connection, tx, """
            INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id, protocol_item_id,
                phase, opaque_sha256, run_id, invocation_id, tool_call_id, tool_name)
            VALUES ($sid, $mid, $pi, $pk, $cid, $pid, $ph, $sha, $rid, $inv, $tcid, $tn);
            """,
            ("$sid", sid), ("$mid", messageId), ("$pi", partIndex), ("$pk", kind),
            ("$cid", contentId is null ? DBNull.Value : contentId),
            ("$pid", protocolItemId is null ? DBNull.Value : protocolItemId),
            ("$ph", phase is null ? DBNull.Value : phase),
            ("$sha", opaqueSha is null ? DBNull.Value : opaqueSha),
            ("$rid", runId is null ? DBNull.Value : runId),
            ("$inv", DBNull.Value),
            ("$tcid", toolCallId is null ? DBNull.Value : toolCallId),
            ("$tn", toolName is null ? DBNull.Value : toolName));
    }

    private static void UpsertRunRow(SqliteConnection connection, SqliteTransaction tx, string sid, string turnId,
                                     PersistedRun run, long pos)
    {
        using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.Transaction = tx;
            existsCmd.CommandText = "SELECT COUNT(*) FROM session_run WHERE session_id = $sid AND run_id = $rid;";
            existsCmd.Parameters.AddWithValue("$sid", sid);
            existsCmd.Parameters.AddWithValue("$rid", run.Id);
            if ((long)(existsCmd.ExecuteScalar() ?? 0L) > 0)
            {
                Exec(connection, tx, """
                    UPDATE session_run SET model_selection_revision = $mrev, status = $st,
                        steps = $steps, tool_executions = $tex, finished_commit_pos = $fpos
                    WHERE session_id = $sid AND run_id = $rid;
                    """,
                    ("$mrev", run.ModelSelectionRevision is { } mRevVal ? mRevVal : DBNull.Value),
                    ("$st", run.Status is null ? DBNull.Value : run.Status),
                    ("$steps", run.Steps), ("$tex", run.ToolExecutions),
                    ("$fpos", run.Status is not null ? pos : DBNull.Value),
                    ("$sid", sid), ("$rid", run.Id));
                return;
            }
        }
        var order = ScalarLong(connection, "SELECT COALESCE(MAX(run_order), -1) + 1 FROM session_run WHERE session_id = $sid AND turn_id = $tid;",
            sid, ("$tid", turnId));
        Exec(connection, tx, """
            INSERT INTO session_run (session_id, turn_id, run_id, run_order, model_selection_revision, status,
                steps, tool_executions, started_commit_pos, started_utc, finished_commit_pos)
            VALUES ($sid, $tid, $rid, $ord, $mrev, $st, $steps, $tex, $pos, $started, $fpos);
            """,
            ("$sid", sid), ("$tid", turnId), ("$rid", run.Id), ("$ord", order),
            ("$mrev", run.ModelSelectionRevision is { } mRevIns ? mRevIns : DBNull.Value),
            ("$st", run.Status is null ? DBNull.Value : run.Status),
            ("$steps", run.Steps), ("$tex", run.ToolExecutions),
            ("$pos", pos), ("$started", run.StartedUtc.ToUnixTimeMilliseconds()),
            ("$fpos", run.Status is not null ? pos : DBNull.Value));
    }

    private static void SyncRunSummaryToolCalls(
        SqliteConnection connection, SqliteTransaction tx, string sid, string runId, string turnId,
        IReadOnlyList<PersistedToolCallRecord> calls, Dictionary<LegacyToolKey, MigratedToolFactProjection> migratedToolFacts,
        long pos, long nowMs)
    {
        var keepInvKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tc in calls)
        {
            var invId = tc.InvocationId;
            var invKey = invId ?? "legacy-call:" + tc.CallId;
            keepInvKeys.Add(invKey);
            var tKey = LegacyToolKey.From(runId, invId, tc.CallId);
            migratedToolFacts.TryGetValue(tKey, out var mf);
            var outcome = ToOutcomeDb(tc.State);
            var toolName = NonEmptyToolName(tc.ToolName);

            // 不改 tool_call 不可变身份列（含 turn_id/call_id/tool_name/invocation_id_is_synthetic），避免触发器拒绝。
            Exec(connection, tx, """
                UPDATE tool_call SET
                    capability = $cap, side_effects = $se, lifecycle = $lc, outcome = $out,
                    not_started_reason = $nsr, preparation_error = $pe, approval_outcome = $ap,
                    has_durable_intent = COALESCE($hi, has_durable_intent),
                    last_outcome_commit_position = $lpos, pending_inspection_reason = NULL
                WHERE session_id = $sid AND run_id = $rid AND invocation_id = $inv;
                """,
                ("$cap", tc.Capability is null ? DBNull.Value : tc.Capability),
                ("$se", tc.SideEffects ? 1 : 0), ("$lc", LifecycleFor(outcome)), ("$out", outcome),
                ("$nsr", tc.NotStartedReason is null ? DBNull.Value : tc.NotStartedReason),
                ("$pe", tc.PreparationError is null ? DBNull.Value : tc.PreparationError),
                ("$ap", tc.Approval is null ? DBNull.Value : tc.Approval),
                ("$hi", mf is not null ? (mf.HasDurableIntent ? 1 : 0) : DBNull.Value),
                ("$lpos", mf?.LastUnknownCommitPosition ?? pos),
                ("$sid", sid), ("$rid", runId), ("$inv", invKey));

            if (ScalarLong(connection, "SELECT COUNT(*) FROM tool_call WHERE session_id = $sid AND run_id = $rid AND invocation_id = $inv;",
                    sid, ("$rid", runId), ("$inv", invKey)) == 0)
            {
                var ord = NextOrdinal(connection, tx, sid, runId);
                Exec(connection, tx, """
                    INSERT INTO tool_call (session_id, turn_id, run_id, invocation_id, invocation_id_is_synthetic, call_id,
                        declaration_ordinal, round_index, tool_name, capability, side_effects, display_entry_id,
                        lifecycle, outcome, authorization_status, has_durable_intent, not_started_reason,
                        preparation_error, approval_outcome, pending_inspection_reason, last_outcome_commit_position)
                    VALUES ($sid, $tid, $rid, $inv, $sf, $cid, $ord, 0, $tn, $cap, $se, $deid,
                        $lc, $out, 'None', $hi, $nsr, $pe, $ap, NULL, $lpos);
                    """,
                    ("$sid", sid), ("$tid", turnId), ("$rid", runId), ("$inv", invKey), ("$sf", invId is null ? 1 : 0),
                    ("$cid", tc.CallId), ("$ord", ord), ("$tn", toolName),
                    ("$cap", tc.Capability is null ? DBNull.Value : tc.Capability), ("$se", tc.SideEffects ? 1 : 0),
                    ("$deid", $"tcfact:{runId}:{invKey}"), ("$lc", LifecycleFor(outcome)), ("$out", outcome),
                    ("$hi", mf is not null ? (mf.HasDurableIntent ? 1 : 0) : DBNull.Value),
                    ("$nsr", tc.NotStartedReason is null ? DBNull.Value : tc.NotStartedReason),
                    ("$pe", tc.PreparationError is null ? DBNull.Value : tc.PreparationError),
                    ("$ap", tc.Approval is null ? DBNull.Value : tc.Approval),
                    ("$lpos", mf?.LastUnknownCommitPosition ?? pos));
            }
        }

        var stale = new List<string>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT invocation_id FROM tool_call WHERE session_id = $sid AND run_id = $rid AND pending_inspection_reason IS NULL;";
            cmd.Parameters.AddWithValue("$sid", sid);
            cmd.Parameters.AddWithValue("$rid", runId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var iv = r.GetString(0);
                if (!keepInvKeys.Contains(iv)) stale.Add(iv);
            }
        }
        foreach (var iv in stale)
            Exec(connection, tx, "UPDATE tool_call SET pending_inspection_reason = 'superseded' WHERE session_id = $sid AND run_id = $rid AND invocation_id = $inv;",
                ("$sid", sid), ("$rid", runId), ("$inv", iv));
    }

    private static long NextOrdinal(SqliteConnection connection, SqliteTransaction tx, string sid, string runId)
        => ScalarLong(connection, "SELECT COALESCE(MAX(declaration_ordinal), -1) + 1 FROM tool_call WHERE session_id = $sid AND run_id = $rid;",
                      sid, ("$rid", runId));

    private static void EnsureTurnStub(SqliteConnection connection, SqliteTransaction tx, string sid, string turnId,
                                       long pos, long nowMs, out string effectiveTurnId)
    {
        var safeTurnId = string.IsNullOrEmpty(turnId) ? "stub-empty-turn" : turnId;
        using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT turn_id FROM session_turn WHERE session_id = $sid AND turn_id = $tid;";
            check.Parameters.AddWithValue("$sid", sid);
            check.Parameters.AddWithValue("$tid", safeTurnId);
            if (check.ExecuteScalar() is string found)
            {
                effectiveTurnId = found;
                return;
            }
        }
        var cid = PutBlob(connection, tx, sid, SessionContentSourceScope.UserInput, $"hist-stub:{safeTurnId}:{pos}", string.Empty, nowMs);
        var order = ScalarLong(connection, "SELECT COALESCE(MAX(turn_order), -1) + 1 FROM session_turn WHERE session_id = $sid;", sid);
        Exec(connection, tx, """
            INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, created_commit_pos, created_utc)
            VALUES ($sid, $tid, $ord, $cid, $pos, $now) ON CONFLICT(session_id, turn_id) DO NOTHING;
            """,
            ("$sid", sid), ("$tid", safeTurnId), ("$ord", order), ("$cid", cid), ("$pos", pos), ("$now", nowMs));
        effectiveTurnId = safeTurnId;
    }

    private static void EnsureRunStub(SqliteConnection connection, SqliteTransaction tx, string sid, string turnId, string runId,
                                      long pos, long nowMs, out string effectiveTurnId, out string effectiveRunId)
    {
        EnsureTurnStub(connection, tx, sid, turnId, pos, nowMs, out effectiveTurnId);
        using (var check = connection.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT turn_id FROM session_run WHERE session_id = $sid AND run_id = $rid;";
            check.Parameters.AddWithValue("$sid", sid);
            check.Parameters.AddWithValue("$rid", runId);
            if (check.ExecuteScalar() is string existingTurn)
            {
                effectiveTurnId = existingTurn;
                effectiveRunId = runId;
                return;
            }
        }
        effectiveRunId = runId;
        var order = ScalarLong(connection, "SELECT COALESCE(MAX(run_order), -1) + 1 FROM session_run WHERE session_id = $sid AND turn_id = $tid;",
            sid, ("$tid", effectiveTurnId));
        Exec(connection, tx, """
            INSERT INTO session_run (session_id, turn_id, run_id, run_order, started_commit_pos, started_utc)
            VALUES ($sid, $tid, $rid, $ord, $pos, $now);
            """,
            ("$sid", sid), ("$tid", effectiveTurnId), ("$rid", effectiveRunId), ("$ord", order), ("$pos", pos), ("$now", nowMs));
    }

    private static void WriteTimelineRow(
        SqliteConnection connection, SqliteTransaction tx, string sid, long pos, int recIdx,
        string displayId, string kind, string turnId, string? rowRunId, string? rowInvId, string? callId,
        string? toolName, string? cap, string? summary, string? text, string? reasoning, string? state, bool? succeeded,
        string? notStarted, PatchChange[]? patches, long nowMs)
    {
        EnsureTurnStub(connection, tx, sid, turnId, pos, nowMs, out var effTurnId);
        if (ScalarLong(connection, "SELECT COUNT(*) FROM timeline_entry WHERE session_id = $sid AND display_entry_id = $deid;",
                       sid, ("$deid", displayId)) > 0)
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Duplicate display_entry_id '{displayId}' in session timeline.");

        var storageDeid = displayId;
        string? dbRunId = null;
        string? dbInvId = null;
        string entryKind;
        if (kind == "user")
        {
            entryKind = "user";
        }
        else if (kind is "process" or "final")
        {
            entryKind = kind;
            EnsureRunStub(connection, tx, sid, effTurnId, rowRunId ?? $"legacy-run-{pos}-{recIdx}", pos, nowMs,
                          out var rt, out var rr);
            effTurnId = rt;
            dbRunId = rr;
        }
        else if (kind == "tool")
        {
            entryKind = "tool";
            EnsureRunStub(connection, tx, sid, effTurnId, rowRunId ?? $"legacy-run-{pos}-{recIdx}", pos, nowMs,
                          out var rt, out var rr);
            effTurnId = rt;
            dbRunId = rr;
            dbInvId = (rowInvId ?? "legacy-inv:" + callId) + "#tl";
            if (ScalarLong(connection, "SELECT COUNT(*) FROM tool_call WHERE session_id = $sid AND run_id = $rid AND invocation_id = $inv;",
                           sid, ("$rid", dbRunId), ("$inv", dbInvId)) > 0)
                throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Duplicate tool timeline invocation '{dbInvId}' in run '{dbRunId}'.");

            var outcome = ToOutcomeDb(state);
            Exec(connection, tx, """
                INSERT INTO tool_call (session_id, turn_id, run_id, invocation_id, invocation_id_is_synthetic, call_id,
                    declaration_ordinal, round_index, tool_name, capability, side_effects, display_entry_id,
                    lifecycle, outcome, business_succeeded, authorization_status, pending_inspection_reason,
                    not_started_reason, last_outcome_commit_position)
                VALUES ($sid, $tid, $rid, $inv, $synth, $cid, $ord, 0, $tn, $cap, $se, $deid,
                    $lc, $out, $bs, 'None', 'timeline', $nsr, $pos);
                """,
                ("$sid", sid), ("$tid", effTurnId), ("$rid", dbRunId), ("$inv", dbInvId),
                ("$synth", rowInvId is null ? 1 : 0),
                ("$cid", string.IsNullOrEmpty(callId) ? "call" : callId),
                ("$ord", NextOrdinal(connection, tx, sid, dbRunId)),
                ("$tn", NonEmptyToolName(toolName)), ("$cap", cap is null ? DBNull.Value : cap),
                ("$se", cap is not null && !ToolCapabilities.IsReadOnly(cap) ? 1 : 0), ("$deid", storageDeid),
                ("$lc", LifecycleFor(outcome)), ("$out", outcome),
                ("$bs", succeeded is { } b ? b ? 1 : 0 : DBNull.Value),
                ("$nsr", notStarted is null ? DBNull.Value : notStarted), ("$pos", pos));

            if (patches is not null)
            {
                for (var pi = 0; pi < patches.Length; pi++)
                {
                    var p = patches[pi];
                    if (p.Operation is not (PatchChange.CreateOperation or PatchChange.ModifyOperation or "delete" or "rename"))
                        throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                           $"Unsupported patch operation '{p.Operation}'.");
                    var patchState = p.State switch
                    {
                        PatchChange.ConfirmedState => "confirmed",
                        PatchChange.UnknownState => "unknown",
                        _ => throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                                 $"Unsupported patch state '{p.State}'.")
                    };
                    var diffCid = PutBlob(connection, tx, sid, SessionContentSourceScope.ToolPatchDiff,
                                          $"patch:{dbRunId}:{dbInvId}:{pi}", p.Diff, nowMs);
                    Exec(connection, tx, """
                        INSERT INTO tool_patch_file (session_id, run_id, invocation_id, file_index, target_path, operation, patch_state, diff_content_id)
                        VALUES ($sid, $rid, $inv, $idx, $path, $op, $st, $diff);
                        """,
                        ("$sid", sid), ("$rid", dbRunId), ("$inv", dbInvId), ("$idx", pi),
                        ("$path", string.IsNullOrEmpty(p.Path) ? "file" : p.Path), ("$op", p.Operation),
                        ("$st", patchState), ("$diff", diffCid));
                }
            }
        }
        else
        {
            entryKind = "project-instructions";
            if (rowRunId is not null)
            {
                EnsureRunStub(connection, tx, sid, effTurnId, rowRunId, pos, nowMs, out var pt, out var prId);
                effTurnId = pt;
                dbRunId = prId;
            }
        }

        string? primaryCid = text is not null
            ? PutBlob(connection, tx, sid, SessionContentSourceScope.ToolProtocolResult, $"hist:{displayId}:{pos}:{recIdx}", text, nowMs)
            : null;
        string? reasoningCid = reasoning is not null
            ? PutBlob(connection, tx, sid, SessionContentSourceScope.AssistantReasoning, $"histr:{displayId}:{pos}:{recIdx}", reasoning, nowMs)
            : null;

        Exec(connection, tx, """
            INSERT INTO timeline_entry (session_id, display_entry_id, first_commit_position, first_event_index,
                last_settled_commit_position, turn_id, run_id, invocation_id, entry_kind,
                summary_text, primary_content_id, reasoning_content_id)
            VALUES ($sid, $deid, $pos, $eidx, $pos, $tid, $rid, $inv, $kind, $summary, $pcid, $rcid);
            """,
            ("$sid", sid), ("$deid", storageDeid), ("$pos", pos), ("$eidx", recIdx),
            ("$tid", effTurnId), ("$rid", dbRunId is null ? DBNull.Value : dbRunId),
            ("$inv", dbInvId is null ? DBNull.Value : dbInvId), ("$kind", entryKind),
            ("$summary", summary is null ? DBNull.Value : summary),
            ("$pcid", primaryCid is null ? DBNull.Value : primaryCid),
            ("$rcid", reasoningCid is null ? DBNull.Value : reasoningCid));
    }
    private static string SyntheticInvId(string callId) => "synth:" + callId;

    private static string NonEmptyToolName(string? name) => string.IsNullOrEmpty(name) ? "unknown" : name;

    private static string ToolRowDisplayId(string runId, string? invId, string callId) => $"tc:{runId}:{invId ?? callId}";

    private static string LifecycleFor(string outcome) => outcome switch
    {
        "ConfirmedResult" or "KnownNotStarted" => "Settled",
        "UnknownResult" => "IntentCommitted",
        _ => "Declared"
    };

    private static string ToOutcomeDb(string? state) => state switch
    {
        "ConfirmedResult" or "KnownNotStarted" or "UnknownResult" or "Pending" or "Corrupted" => state,
        _ => "Pending"
    };

    private static string OutcomeEnumToDb(ToolOutcomeState outcome) => outcome switch
    {
        ToolOutcomeState.ConfirmedResult => "ConfirmedResult",
        ToolOutcomeState.KnownNotStarted => "KnownNotStarted",
        ToolOutcomeState.UnknownResult => "UnknownResult",
        _ => "Pending"
    };

    private static string PutBlob(SqliteConnection connection, SqliteTransaction tx, string sid,
                                  SessionContentSourceScope scope, string ownerId, string? text, long nowMs)
    {
        var result = SessionContentBlobStore.PutOrShare(connection, tx, sid, scope, ownerId, text ?? string.Empty, nowMs);
        return result!.Value.ContentId;
    }

    private static void UpsertFixedBlob(SqliteConnection connection, SqliteTransaction tx, string sid, string contentId,
                                        string scope, string ownerId, string text, long nowMs)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        Exec(connection, tx, """
            INSERT INTO content_blob (session_id, content_id, source_scope, source_owner_id, body_text, byte_length, sha256, created_utc)
            VALUES ($sid, $cid, $scope, $owner, $body, $len, $sha, $now);
            """,
            ("$sid", sid), ("$cid", contentId), ("$scope", scope), ("$owner", ownerId), ("$body", text), ("$len", bytes.Length),
            ("$sha", sha), ("$now", nowMs));
    }

    private static string? GetFixedBlob(SqliteConnection connection, string sid, string contentId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT body_text FROM content_blob WHERE session_id = $sid AND content_id = $cid;";
        cmd.Parameters.AddWithValue("$sid", sid);
        cmd.Parameters.AddWithValue("$cid", contentId);
        return cmd.ExecuteScalar() as string;
    }

    private static SessionImageInputFact? LoadImageInputFact(SqliteConnection connection, string sid, Guid imgId)
    {
        var json = GetFixedBlob(connection, sid, $"imgfact-{imgId:N}");
        return json is null ? null : JsonSerializer.Deserialize(json, SessionImageJsonContext.Default.SessionImageInputFact);
    }

    private static string SerializeIntArray(List<int> values)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartArray();
            foreach (var v in values) w.WriteNumberValue(v);
            w.WriteEndArray();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string? GetStringOrNull(JsonElement root, string name)
        => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static void Exec(SqliteConnection connection, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static long ScalarLong(SqliteConnection connection, string sql, string sid, params (string Name, object? Value)[] extra)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$sid", sid);
        foreach (var (name, value) in extra)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? 0 : Convert.ToInt64(val);
    }

    private static string? ScalarString(SqliteConnection connection, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd.ExecuteScalar() as string;
    }

    private static bool IsHex32(string value)
    {
        if (value.Length != 32) return false;
        foreach (var c in value)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
}
