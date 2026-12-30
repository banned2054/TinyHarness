using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         从隔离 SQLite v3 业务库严格重建 <see cref="PersistedSession" /> 供生产
///         <see cref="SessionResume.Restore(PersistedSession, string, string, ContextOptions?)" /> 消费：
///         校验墓碑、提交账本、权威确认位点、反洗白工具事件轨迹、恢复回退窗口、正文与 opaque SHA-256、
///         压缩检查点边界与保留原话片段，以及被引用的外部图片附件完整性。
///     </para>
///     <para>
///         Strictly reconstructs a <see cref="PersistedSession" /> from the isolated SQLite v3 database for
///         production <see cref="SessionResume.Restore(PersistedSession, string, string, ContextOptions?)" />,
///         verifying tombstones, commit ledger, authoritative acknowledgement watermark, anti-laundering tool events,
///         recovery windows, content and opaque SHA-256 digests, compaction checkpoints/retained spans, and
///         referenced external image attachments.
///     </para>
/// </summary>
internal static class SessionContentResumeReader
{
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true);

    /// <summary>
    ///     <para>从隔离 SQLite v3 数据库严格读取并校验会话，返回可直接交给 <see cref="SessionResume.Restore" /> 的快照。</para>
    ///     <para>Strictly reads and validates a session from the isolated SQLite v3 database into a <see cref="PersistedSession" /> snapshot.</para>
    /// </summary>
    internal static async Task<PersistedSession> ReadPersistedSessionAsync(
        SessionContentDatabase database,
        string                 sessionId,
        CancellationToken      cancellationToken       = default,
        bool                   verifyAttachmentsOnDisk = true)
    {
        database.CountStrictResumeRead();
        ArgumentNullException.ThrowIfNull(database);
        SessionContentBatchCommitter.ValidateSessionId(sessionId);

        PersistedSession persisted;
        List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)> referencedAttachments;

        await using (var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                    .ConfigureAwait(false))
        {
            using var readTx = connection.BeginTransaction(deferred : true);
            (persisted, referencedAttachments) = ReadPersistedSessionInTransaction(connection, readTx, sessionId);
        }

        if (verifyAttachmentsOnDisk && referencedAttachments.Count > 0)
        {
            var storeRoot = database.StoreDirectory;
            foreach (var att in referencedAttachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var expectedRel = SessionContentAttachmentStore.GetCanonicalRelativePath(sessionId, att.AttachmentId);
                    if (!string.Equals(att.RelativePath, expectedRel, StringComparison.Ordinal))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.AttachmentMissingOrDamaged,
                            $"Attachment '{att.AttachmentId}' has non-canonical relative path '{att.RelativePath}'.");

                    var fullPath = SessionContentAttachmentStore.ResolveContainedRelativePath(storeRoot, expectedRel);
                    SessionContentAttachmentStore.EnsureHierarchyContainedAndNotReparse(
                        storeRoot, fullPath, createMissingDirectories : false);
                    await SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(
                        fullPath, att.MimeType, att.ByteLength, att.Sha256, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not SessionContentStoreException)
                {
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.AttachmentMissingOrDamaged,
                        $"Required external attachment '{att.AttachmentId}' is missing or damaged: {ex.Message}", ex);
                }
            }
        }

        return persisted;
    }

    internal static (PersistedSession Session, List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)> ReferencedAttachments)
        ReadPersistedSessionInTransaction(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        if (SessionContentBatchCommitter.IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Session '{sessionId}' is tombstoned and cannot be resumed.");

        // 1. 会话根与账本一致性核对。
        string  workspaceRoot;
        string  initialModelId;
        SessionModelIdentity? recordedInitialModel = null;
        string? titleName;
        bool    titlePending;
        long    lastCommitPos;
        int     completeBoundary;
        long    ackPos;
        long    createdUtcMs;
        long    updatedUtcMs;
        long    lastActivityUtcMs;

        using (var sCmd = connection.CreateCommand())
        {
            sCmd.Transaction = tx;
            sCmd.CommandText = """
                SELECT workspace_root, initial_model_id, title, title_pending_generation,
                       last_commit_position, complete_protocol_boundary, acknowledged_through_commit_position,
                       created_utc, updated_utc, last_activity_utc
                FROM session
                WHERE session_id = $sid;
                """;
            sCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = sCmd.ExecuteReader();
            if (!r.Read())
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Session '{sessionId}' does not exist.");

            workspaceRoot     = r.GetString(0);
            initialModelId    = r.GetString(1);
            titleName         = r.IsDBNull(2) ? null : r.GetString(2);
            titlePending      = r.GetInt32(3) == 1;
            lastCommitPos     = r.GetInt64(4);
            completeBoundary  = r.GetInt32(5);
            ackPos            = r.GetInt64(6);
            createdUtcMs      = r.GetInt64(7);
            updatedUtcMs      = r.GetInt64(8);
            lastActivityUtcMs = r.GetInt64(9);
        }

        using (var lCmd = connection.CreateCommand())
        {
            lCmd.Transaction = tx;
            lCmd.CommandText = "SELECT COALESCE(MAX(commit_position), 0), COUNT(*) FROM commit_batch WHERE session_id = $sid;";
            lCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = lCmd.ExecuteReader();
            r.Read();
            if (r.GetInt64(0) != lastCommitPos || r.GetInt64(1) != lastCommitPos)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session '{sessionId}' commit head ({lastCommitPos}) diverges from commit_batch ledger.");
        }

        long authAckPos = 0;
        long? authAckUtcMs = null;
        using (var aCmd = connection.CreateCommand())
        {
            aCmd.Transaction = tx;
            aCmd.CommandText = """
                SELECT acknowledged_through_commit_position, acknowledged_utc
                FROM inspection_acknowledgement
                WHERE session_id = $sid
                ORDER BY acknowledged_through_commit_position DESC, commit_position DESC
                LIMIT 1;
                """;
            aCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = aCmd.ExecuteReader();
            if (r.Read())
            {
                authAckPos   = r.GetInt64(0);
                authAckUtcMs = r.GetInt64(1);
            }
        }

        if (ackPos != authAckPos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' acknowledged_through_commit_position ({ackPos}) diverges from authoritative inspection_acknowledgement ({authAckPos}).");

        // 2. 控制事件与恢复窗口。
        var modelSelections     = new List<SessionModelSelection>();
        string? inheritedInspection = null;
        LegacyPermissionSelection?    permV1  = null;
        SessionPermissionSelectionV2? permV2  = null;
        PermissionMigrationRecord?    permMig = null;
        var projectInstructions = new List<ProjectInstructionRecord>();
        var amendments          = new List<RunAmendment>();
        var workItems           = new List<SessionWorkItem>();
        var observationsById    = new Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)>(StringComparer.Ordinal);
        var observationOrder    = new List<string>();
        var collections = new Dictionary<(long Commit, int Index), (bool NullTools, bool EmptyReasoning)>();
        var recoveryWindows     = new List<(long RecoveryCommitPos, int RewoundBoundary)>();
        var runFinishedMeta     = new Dictionary<string, (long? InputTokens, long? OutputTokens, RunBudgetSnapshot? Budget)>(StringComparer.Ordinal);

        using (var cCmd = connection.CreateCommand())
        {
            cCmd.Transaction = tx;
            cCmd.CommandText = """
                SELECT commit_position, event_kind, payload_json
                FROM session_control_event
                WHERE session_id = $sid
                ORDER BY commit_position ASC, event_index ASC;
                """;
            cCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = cCmd.ExecuteReader();
            while (r.Read())
            {
                var cPos = r.GetInt64(0);
                var kind = r.GetString(1);
                var json = r.GetString(2);

                switch (kind)
                {
                    case "model-selection" :
                        modelSelections.Add(JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionModelSelection)
                                         ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Null model-selection payload."));
                        break;
                    case "permission-selection" :
                        if (json.Contains(SessionPermissionSelectionV2.CurrentSchema, StringComparison.Ordinal))
                            permV2 = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2);
                        else
                            permV1 = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection);
                        break;
                    case "permission-migration" :
                        permMig = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord);
                        break;
                    case "project-instructions" :
                        var instruction = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.ProjectInstructionRecord)
                                          ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Null project-instructions payload.");
                        if (instruction.Action == "scopes-tracked" && instruction.Snapshot.Documents.Count == 0 &&
                            projectInstructions.Count > 0 && projectInstructions[^1].Revision == instruction.Revision)
                            instruction = instruction with
                            {
                                Snapshot = instruction.Snapshot with { Documents = projectInstructions[^1].Snapshot.Documents }
                            };
                        projectInstructions.Add(instruction);
                        break;
                    case "run-amendment" :
                    {
                        var am = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.RunAmendment)
                              ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Null run-amendment payload.");
                        var idx = amendments.FindIndex(a => string.Equals(a.Id, am.Id, StringComparison.Ordinal));
                        if (idx >= 0) amendments[idx] = am;
                        else amendments.Add(am);
                        break;
                    }
                    case "work-item" :
                    {
                        var wi = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionWorkItem)
                              ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Null work-item payload.");
                        var idx = workItems.FindIndex(w => string.Equals(w.Id, wi.Id, StringComparison.Ordinal));
                        if (idx >= 0) workItems[idx] = wi;
                        else workItems.Add(wi);
                        break;
                    }
                    case "image-observation" :
                    {
                        var (obsId, obs, invId) = ParseImageObservationControlPayload(json);
                        ApplyImageObservationEvent(observationsById, observationOrder, obsId, obs, cPos, invId);
                        break;
                    }
                    case "audit" :
                        if (cPos == 1) recordedInitialModel ??= ReadInitialModel(json, initialModelId);
                        if (cPos == 1 && cPos > authAckPos && json.Contains("inspection.pending", StringComparison.Ordinal))
                        {
                            using var marker = JsonDocument.Parse(json);
                            if (TryGetString(marker.RootElement, "event") == "inspection.pending")
                                inheritedInspection = marker.RootElement.GetProperty("reason").GetString()
                                    ?? throw new InvalidDataException("Missing inherited inspection reason.");
                        }
                        if (json.Contains("assistant.collections", StringComparison.Ordinal))
                        {
                            using var document = JsonDocument.Parse(json);
                            var root = document.RootElement;
                            if (TryGetString(root, "event") == "assistant.collections")
                            {
                                var index = root.GetProperty("protocolIndex").GetInt32();
                                collections.Add((cPos, index), (root.GetProperty("nullToolCalls").GetBoolean(),
                                                               root.GetProperty("emptyReasoning").GetBoolean()));
                            }
                        }
                        ParseAuditControlPayload(json, cPos, recoveryWindows, runFinishedMeta);
                        break;
                }
            }
        }

        // 3. 工具调用反洗白校验与重建。
        var (toolsByRun, unackedUnknownTools) = LoadAndVerifyToolCalls(connection, tx, sessionId, authAckPos);

        // 4. 图片输入元数据与附件行加载。
        var imageInputsByHex = new Dictionary<string, SessionImageInputFact>(StringComparer.Ordinal);
        var referencedAttachments = new List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)>();
        var seenAttachmentIds = new HashSet<string>(StringComparer.Ordinal);

        SessionImageInputFact ResolveImageInput(string inputIdHex)
        {
            if (imageInputsByHex.TryGetValue(inputIdHex, out var cached)) return cached;
            var (fact, atts) = LoadVerifiedImageInput(connection, tx, sessionId, inputIdHex);
            imageInputsByHex[inputIdHex] = fact;
            foreach (var att in atts)
                if (seenAttachmentIds.Add(att.AttachmentId))
                    referencedAttachments.Add(att);
            return fact;
        }

        for (var i = 0; i < amendments.Count; i++)
        {
            if (amendments[i].ImageInputId is { } amImgId)
                amendments[i] = amendments[i] with { ImageInput = ResolveImageInput(amImgId.ToString("N")) };
        }

        // 4.5. 先校验全部 session_turn 的 user_input 正文引用（防缺行、跨 scope、跨 owner 与伪造确定性 ID），
        // 再交给协议分片核对同批共享的 turn:{turnId} 归属。
        var (verifiedTurns, turnInputBindings) = LoadAndVerifyTurnInputs(connection, tx, sessionId, ResolveImageInput);

        // 5. 协议消息与分片严格读取（过滤 session.recovered 逻辑隐藏尾部，校验连续性、正文与 opaque SHA-256）。
        var allMessages = new List<(string MessageId, int PhysicalIndex, string? RunId, string Role, string? ToolCallId, string? ToolName, string? ImageInputId, long CreatedCommitPos)>();
        using (var mCmd = connection.CreateCommand())
        {
            mCmd.Transaction = tx;
            mCmd.CommandText = """
                SELECT message_id, protocol_index, run_id, role, tool_call_id, tool_name, image_input_id, created_commit_pos
                FROM protocol_message
                WHERE session_id = $sid
                ORDER BY protocol_index ASC;
                """;
            mCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = mCmd.ExecuteReader();
            while (r.Read())
            {
                var pIdx = r.GetInt32(1);
                if (pIdx != allMessages.Count)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Non-contiguous protocol_index in session '{sessionId}': expected {allMessages.Count}, got {pIdx}.");

                allMessages.Add((
                    r.GetString(0),
                    pIdx,
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.GetInt64(7)));
            }
        }

        if (completeBoundary < 0 || completeBoundary > allMessages.Count)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' complete_protocol_boundary ({completeBoundary}) is out of bounds (message count {allMessages.Count}).");

        var messageMetaById = new Dictionary<string, (string Role, string? RunId, long CreatedCommitPos)>(completeBoundary, StringComparer.Ordinal);
        for (var i = 0; i < completeBoundary; i++)
            messageMetaById[allMessages[i].MessageId] = (allMessages[i].Role, allMessages[i].RunId, allMessages[i].CreatedCommitPos);

        var partsByMessage = LoadAndVerifyAllProtocolParts(
            connection, tx, sessionId, completeBoundary, messageMetaById, turnInputBindings);
        var effectiveMessages = new List<PersistedMessage>();
        var effectiveByMessageId = new Dictionary<string, (int LogicalIndex, int PhysicalIndex, string Role, string Content)>(StringComparer.Ordinal);
        var canonicalImageInputs = new Dictionary<Guid, SessionImageInputFact>();
        var textByMessageId = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var msg in allMessages)
        {
            if (msg.PhysicalIndex >= completeBoundary) break;
            if (IsRewoundByRecovery(msg.CreatedCommitPos, msg.PhysicalIndex, recoveryWindows)) continue;

            if (!partsByMessage.TryGetValue(msg.MessageId, out var parts) || parts.Count == 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Effective protocol message '{msg.MessageId}' at index {msg.PhysicalIndex} has no parts.");

            var persistedMsg = BuildPersistedMessage(msg.MessageId, msg.Role, msg.ToolCallId, msg.ToolName,
                                                     msg.ImageInputId, parts, ResolveImageInput);
            if (msg.Role == "Assistant" && collections.TryGetValue((msg.CreatedCommitPos, msg.PhysicalIndex), out var shape))
                persistedMsg = persistedMsg with
                {
                    ToolCalls = shape.NullTools && persistedMsg.ToolCalls is { Count: 0 } ? null : persistedMsg.ToolCalls,
                    Reasoning = shape.EmptyReasoning ? persistedMsg.Reasoning ?? [] : persistedMsg.Reasoning
                };
            try
            {
                persistedMsg.ValidateTextItems();
            }
            catch (InvalidDataException ex)
            {
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, ex.Message, ex);
            }

            if (persistedMsg.ImageInput is { } canonicalImage &&
                !canonicalImageInputs.TryAdd(canonicalImage.Input.Id, canonicalImage))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session '{sessionId}' repeats canonical image input '{canonicalImage.Input.Id:N}'.");

            var logicalIndex = effectiveMessages.Count;
            effectiveMessages.Add(persistedMsg);
            effectiveByMessageId[msg.MessageId] = (logicalIndex, msg.PhysicalIndex, msg.Role, persistedMsg.Content);
            if (string.Equals(msg.Role, "Assistant", StringComparison.Ordinal))
            {
                var hasTools = persistedMsg.ToolCalls is { Count: > 0 };
                IReadOnlyList<AssistantTextItem> displayItems = persistedMsg.TextItems is { Count: > 0 } items
                    ? items
                    : string.IsNullOrEmpty(persistedMsg.Content)
                        ? []
                        : [new AssistantTextItem(persistedMsg.Content)];
                var answerText = string.Concat(displayItems.Where(t => t.IsAnswer(hasTools)).Select(t => t.Text));
                if (!string.IsNullOrEmpty(answerText))
                    textByMessageId[msg.MessageId] = answerText;
            }
            else
            {
                textByMessageId[msg.MessageId] = persistedMsg.Content;
            }
        }

        // 5.5. 按 ChatHistoryInvariants 契约无条件校验 complete_protocol_boundary 内的有效前缀恰好构成完整协议边界，
        // 拒绝被篡改落在工具组中段或含未配对调用的前缀（正常未推进尾部仍停留在 >= completeBoundary 之外）。
        var completeBoundaries = VerifyEffectiveProtocolCompleteness(effectiveMessages, completeBoundary);

        // 6. 压缩检查点与 retained_span 严格校验。
        var (compactionState, hasCompactionState, foldStart, foldEnd, checkpointModelRev) =
            LoadAndVerifyCompactionCheckpoints(connection, tx, sessionId, effectiveMessages,
                                               completeBoundaries, effectiveByMessageId, modelSelections);

        // 7. 回合、运行与项目归属重建，并交叉核验图片观察所属 Run 与规范图片引用。
        var turns = LoadTurnsAndRuns(connection, tx, sessionId, verifiedTurns, toolsByRun, runFinishedMeta, textByMessageId);
        VerifyImageObservationsAgainstSession(observationsById, observationOrder, turns, canonicalImageInputs);

        string? projectId = null;
        var assignmentState = SessionProjectAssignmentState.PendingInitialization;
        using (var pCmd = connection.CreateCommand())
        {
            pCmd.Transaction = tx;
            pCmd.CommandText = "SELECT project_id FROM session_placement WHERE session_id = $sid;";
            pCmd.Parameters.AddWithValue("$sid", sessionId);
            var val = pCmd.ExecuteScalar();
            if (val is string pid)
            {
                projectId       = pid;
                assignmentState = SessionProjectAssignmentState.Project;
            }
            else if (val is DBNull)
            {
                assignmentState = SessionProjectAssignmentState.NoProject;
            }
        }

        var initialModel = recordedInitialModel ?? modelSelections.FirstOrDefault()?.Model
                        ?? new SessionModelIdentity(initialModelId, "https://isolated.invalid/v1", ChatApiKind.ChatCompletions);

        // 8. 推导阻断原因与确认时间（以权威 commit_position 与观察状态为准）。
        var unackedHostObs = observationOrder
                            .Select(id => observationsById[id])
                            .Where(entry => entry.Obs.Status == ImageObservationStatus.Unknown &&
                                            entry.CommitPos > authAckPos &&
                                            (entry.InvocationId is null || entry.Obs.ToolCallId is null))
                            .ToArray();

        string? pendingInspectionReason = null;
        DateTimeOffset? ackUtc = null;
        if (unackedUnknownTools.Count > 0)
        {
            pendingInspectionReason = "an interrupted run left side-effect tools with unknown results — " +
                                      string.Join("; ", unackedUnknownTools) +
                                      ". The workspace may carry their effects; inspect it before allowing more side effects.";
        }
        else if (unackedHostObs.Length > 0)
        {
            pendingInspectionReason = RunImageObservation.UnknownPreReadReason;
        }
        else if (inheritedInspection is not null)
        {
            pendingInspectionReason = inheritedInspection;
        }
        else if (authAckPos > 0 && authAckUtcMs is { } ms)
        {
            ackUtc = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        }

        var restoredObservations = observationOrder.Select(id => observationsById[id].Obs).ToArray();

        var session = new PersistedSession
        {
            Id                        = sessionId,
            Title                     = new SessionTitle { Name = titleName, Pending = titlePending },
            WorkspaceRoot             = workspaceRoot,
            ProjectId                 = projectId,
            ProjectAssignmentState    = assignmentState,
            Model                     = initialModel,
            ModelSelections           = modelSelections,
            PermissionSelection       = permV1,
            PermissionSelectionV2     = permV2,
            PermissionMigration       = permMig,
            CreatedUtc                = DateTimeOffset.FromUnixTimeMilliseconds(createdUtcMs),
            UpdatedUtc                = DateTimeOffset.FromUnixTimeMilliseconds(updatedUtcMs),
            LastActivityUtc           = DateTimeOffset.FromUnixTimeMilliseconds(lastActivityUtcMs),
            CommitSequence            = lastCommitPos,
            InspectionAcknowledgedUtc = ackUtc,
            PendingInspectionReason   = pendingInspectionReason,
            Turns                     = turns,
            Amendments                = amendments,
            WorkItems                 = workItems,
            ImageObservations         = restoredObservations,
            Conversation = new PersistedConversation
            {
                CheckpointModelSelectionRevision = checkpointModelRev,
                Messages                         = effectiveMessages,
                ProjectInstructionRecords        = projectInstructions,
                State                            = hasCompactionState ? compactionState : null,
                HasState                         = hasCompactionState,
                FoldStartMessageIndex            = foldStart,
                FoldEndMessageIndex              = foldEnd
            }
        };

        return (session, referencedAttachments);
    }

    private sealed record PartRow(
        int     PartIndex,
        string  PartKind,
        string? BodyText,
        string? ProtocolItemId,
        string? Phase,
        string? OpaqueSha256,
        string? ToolCallId,
        string? ToolName,
        string? SourceScope);

    private const string StrictResumePartsWithOwnerSql = """
        SELECT p.message_id, p.part_index, p.part_kind, CAST(b.body_text AS BLOB), p.protocol_item_id,
               p.phase, p.opaque_sha256, p.run_id, p.invocation_id, p.tool_call_id, p.tool_name,
               CASE WHEN p.part_kind = 'tool_call_declaration' THEN tc.arguments_content_id ELSE p.content_id END,
               b.byte_length, b.sha256, b.source_scope,
               p.content_id, tc.session_id, tc.call_id, tc.tool_name, b.source_owner_id
        FROM protocol_message_part p
        JOIN protocol_message m ON m.session_id = p.session_id AND m.message_id = p.message_id
        LEFT JOIN tool_call tc ON p.part_kind = 'tool_call_declaration'
            AND tc.session_id = p.session_id AND tc.run_id = p.run_id AND tc.invocation_id = p.invocation_id
        LEFT JOIN content_blob b ON b.session_id = p.session_id
            AND b.content_id = CASE WHEN p.part_kind = 'tool_call_declaration' THEN tc.arguments_content_id ELSE p.content_id END
        WHERE p.session_id = $sid AND m.protocol_index < $boundary
        ORDER BY m.protocol_index ASC, p.part_index ASC;
        """;

    private sealed record VerifiedTurnRow(
        string                 TurnId,
        string                 UserInput,
        SessionImageInputFact? ImageInput,
        DateTimeOffset         CreatedUtc);

    private static (List<VerifiedTurnRow> Turns, Dictionary<string, (string UserInputContentId, long CreatedCommitPos)> Bindings)
        LoadAndVerifyTurnInputs(
            SqliteConnection                    connection,
            SqliteTransaction                   tx,
            string                              sessionId,
            Func<string, SessionImageInputFact> resolveImageInput)
    {
        var turns    = new List<VerifiedTurnRow>();
        var bindings = new Dictionary<string, (string UserInputContentId, long CreatedCommitPos)>(StringComparer.Ordinal);
        using var tCmd = connection.CreateCommand();
        tCmd.Transaction = tx;
        tCmd.CommandText = """
            SELECT t.turn_id, CAST(b.body_text AS BLOB), b.byte_length, b.sha256, t.user_input_content_id,
                   t.image_input_id, t.created_utc, b.source_scope, b.source_owner_id, t.created_commit_pos
            FROM session_turn t
            LEFT JOIN content_blob b ON b.session_id = t.session_id AND b.content_id = t.user_input_content_id
            WHERE t.session_id = $sid
            ORDER BY t.turn_order ASC;
            """;
        tCmd.Parameters.AddWithValue("$sid", sessionId);
        using var r = tCmd.ExecuteReader();
        while (r.Read())
        {
            var turnId  = r.GetString(0);
            var userCid = r.GetString(4);
            if (r.IsDBNull(1) || r.IsDBNull(2) || r.IsDBNull(3) || r.IsDBNull(7) || r.IsDBNull(8))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session turn '{turnId}' references missing user_input content_blob '{userCid}'.");

            var userBytes = r.GetFieldValue<byte[]>(1);
            var userScope = r.GetString(7);
            var userOwner = r.GetString(8);
            if (!string.Equals(userScope, "user_input", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session turn '{turnId}' user_input blob '{userCid}' has forbidden source_scope '{userScope}'; expected 'user_input'.");

            var expectedOwner = $"turn:{turnId}";
            if (!string.Equals(userOwner, expectedOwner, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Session turn '{turnId}' user_input blob '{userCid}' has invalid source_owner_id '{userOwner}'; expected '{expectedOwner}'.");

            VerifyBlobIntegrity(sessionId, userScope, userOwner, userBytes, r.GetInt64(2), r.GetString(3), userCid);
            var userText = StrictUtf8.GetString(userBytes);
            var imgFact = r.IsDBNull(5) ? null : resolveImageInput(r.GetString(5));
            turns.Add(new VerifiedTurnRow(
                turnId, userText, imgFact, DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(6))));
            bindings[turnId] = (userCid, r.GetInt64(9));
        }

        return (turns, bindings);
    }

    private static Dictionary<string, List<PartRow>> LoadAndVerifyAllProtocolParts(
        SqliteConnection                                                                   connection,
        SqliteTransaction                                                                  tx,
        string                                                                             sessionId,
        int                                                                                completeBoundary,
        Dictionary<string, (string Role, string? RunId, long CreatedCommitPos)>            messageMetaById,
        Dictionary<string, (string UserInputContentId, long CreatedCommitPos)>             turnInputBindings)
    {
        var map = new Dictionary<string, List<PartRow>>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = StrictResumePartsWithOwnerSql;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$boundary", completeBoundary);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var mid       = reader.GetString(0);
            var partIndex = reader.GetInt32(1);
            if (!messageMetaById.TryGetValue(mid, out var msgMeta))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{mid}' at {partIndex} references an unknown protocol_message.");
            var role = msgMeta.Role;
            if (!map.TryGetValue(mid, out var list)) map[mid] = list = [];
            if (partIndex != list.Count)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol message '{mid}' has non-contiguous part_index {partIndex}.");

            var partKind      = reader.GetString(2);
            var bodyBytes = reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3);
            string? bodyText = null;
            var itemId        = reader.IsDBNull(4) ? null : reader.GetString(4);
            var phase         = reader.IsDBNull(5) ? null : reader.GetString(5);
            var opaqueSha     = reader.IsDBNull(6) ? null : reader.GetString(6);
            var partRunId     = reader.IsDBNull(7) ? null : reader.GetString(7);
            var partInvId     = reader.IsDBNull(8) ? null : reader.GetString(8);
            var sourceScope   = reader.IsDBNull(14) ? null : reader.GetString(14);
            var sourceOwnerId = reader.IsDBNull(19) ? null : reader.GetString(19);
            string? outToolCallId;
            string? outToolName;

            if (partKind == "tool_call_declaration")
            {
                if (!string.Equals(role, "Assistant", StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Protocol part '{mid}' ({partKind}) is incompatible with message role '{role}'.");

                if (reader.IsDBNull(16) || partRunId is null || partInvId is null)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool declaration part '{mid}' at {partIndex} has no matching tool_call row.");

                if (!string.Equals(partRunId, msgMeta.RunId, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool declaration part '{mid}' run_id '{partRunId}' diverges from message run_id '{msgMeta.RunId ?? "(null)"}'.");

                var rawPartCid   = reader.IsDBNull(15) ? null : reader.GetString(15);
                var factArgsCid  = reader.IsDBNull(11) ? null : reader.GetString(11);
                var partCallId   = reader.IsDBNull(9) ? null : reader.GetString(9);
                var partToolName = reader.IsDBNull(10) ? null : reader.GetString(10);
                var factCallId   = reader.GetString(17);
                var factToolName = reader.GetString(18);

                if (rawPartCid is not null && !string.Equals(rawPartCid, factArgsCid, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool declaration part '{mid}' content ref diverges from tool_call arguments ref.");

                if (partCallId is not null && !string.Equals(partCallId, factCallId, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool declaration part '{mid}' tool_call_id '{partCallId}' diverges from tool_call call_id '{factCallId}'.");

                if (partToolName is not null && !string.Equals(partToolName, factToolName, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool declaration part '{mid}' tool_name '{partToolName}' diverges from tool_call tool_name '{factToolName}'.");

                if (factArgsCid is null)
                {
                    if (bodyBytes is not null || !reader.IsDBNull(12) || !reader.IsDBNull(13) ||
                        sourceScope is not null || sourceOwnerId is not null)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' has inconsistent content columns for NULL arguments ref.");
                }
                else
                {
                    if (bodyBytes is null || reader.IsDBNull(12) || reader.IsDBNull(13) || sourceOwnerId is null)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' has invalid or missing tool_arguments blob.");
                    VerifyPartScope(role, partKind, sourceScope, mid);
                    var expectedOwner = SessionContentBlobStore.FormatToolInvocationOwner(partRunId, partInvId);
                    if (!string.Equals(sourceOwnerId, expectedOwner, StringComparison.Ordinal))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' arguments blob has invalid source_owner_id '{sourceOwnerId}'; expected '{expectedOwner}'.");
                    VerifyBlobIntegrity(sessionId, sourceScope!, sourceOwnerId, bodyBytes, reader.GetInt64(12), reader.GetString(13), factArgsCid);
                    bodyText = StrictUtf8.GetString(bodyBytes);
                }

                outToolCallId = factCallId;
                outToolName   = factToolName;
            }
            else
            {
                if (bodyBytes is null || reader.IsDBNull(11) || reader.IsDBNull(12) || reader.IsDBNull(13) || sourceOwnerId is null)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Protocol part '{mid}' ({partKind}) is missing content_blob metadata.");

                var contentId = reader.GetString(11);
                VerifyPartScope(role, partKind, sourceScope, mid);
                VerifyPartOwner(msgMeta, mid, partIndex, partKind, partRunId, partInvId, phase, contentId, sourceOwnerId, turnInputBindings);
                VerifyBlobIntegrity(sessionId, sourceScope!, sourceOwnerId, bodyBytes, reader.GetInt64(12), reader.GetString(13), contentId);
                bodyText = StrictUtf8.GetString(bodyBytes);

                if (partKind == "opaque_reasoning")
                {
                    var protectedData = phase is not null && phase.EndsWith(":null", StringComparison.Ordinal)
                        ? null
                        : bodyText;
                    var expectedOpaque = PersistedReasoning.ComputeOpaqueHash(protectedData, itemId);
                    if (string.IsNullOrEmpty(opaqueSha) ||
                        !string.Equals(expectedOpaque, opaqueSha, StringComparison.OrdinalIgnoreCase))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Protocol message '{mid}' opaque_reasoning failed opaque_sha256 integrity verification.");
                }

                outToolCallId = reader.IsDBNull(9) ? null : reader.GetString(9);
                outToolName   = reader.IsDBNull(10) ? null : reader.GetString(10);
            }

            list.Add(new PartRow(partIndex, partKind, bodyText, itemId, phase, opaqueSha,
                                 outToolCallId, outToolName, sourceScope));
        }

        return map;
    }

    private static PersistedMessage BuildPersistedMessage(
        string                              messageId,
        string                              role,
        string?                             toolCallId,
        string?                             toolName,
        string?                             imageInputIdHex,
        List<PartRow>                       parts,
        Func<string, SessionImageInputFact> resolveImageInput)
    {
        var textItems = new List<AssistantTextItem>();
        var plainTextParts = new List<string>();
        var toolCalls = new List<PersistedToolCall>();
        var reasoningGroups = new List<(string? GroupKey, string? Text, string? ProtectedData, string? ItemId, string? OpaqueSha)>();

        foreach (var part in parts)
        {
            switch (part.PartKind)
            {
                case "text" or "tool_result" :
                    plainTextParts.Add(part.BodyText ?? string.Empty);
                    break;
                case "assistant_text_item" :
                    textItems.Add(new AssistantTextItem(part.BodyText ?? string.Empty, part.ProtocolItemId, part.Phase));
                    break;
                case "tool_call_declaration" :
                    toolCalls.Add(new PersistedToolCall(part.ToolCallId!, part.ToolName!, part.BodyText ?? string.Empty));
                    break;
                case "reasoning" :
                {
                    var gk = part.Phase;
                    var existingIdx = gk is not null
                        ? reasoningGroups.FindIndex(g => string.Equals(g.GroupKey, gk, StringComparison.Ordinal))
                        : -1;
                    if (existingIdx >= 0)
                    {
                        var g = reasoningGroups[existingIdx];
                        reasoningGroups[existingIdx] = g with { Text = part.BodyText, ItemId = g.ItemId ?? part.ProtocolItemId };
                    }
                    else
                    {
                        reasoningGroups.Add((gk, part.BodyText, null, part.ProtocolItemId, null));
                    }
                    break;
                }
                case "opaque_reasoning" :
                {
                    var isNullProtected = part.Phase is not null && part.Phase.EndsWith(":null", StringComparison.Ordinal);
                    var gk = isNullProtected ? part.Phase![..^5] : part.Phase;
                    var protectedData = isNullProtected ? null : part.BodyText;
                    var existingIdx = gk is not null
                        ? reasoningGroups.FindIndex(g => string.Equals(g.GroupKey, gk, StringComparison.Ordinal))
                        : -1;
                    if (existingIdx >= 0)
                    {
                        var g = reasoningGroups[existingIdx];
                        reasoningGroups[existingIdx] = g with
                        {
                            ProtectedData = protectedData,
                            ItemId        = part.ProtocolItemId ?? g.ItemId,
                            OpaqueSha     = part.OpaqueSha256
                        };
                    }
                    else
                    {
                        reasoningGroups.Add((gk, null, protectedData, part.ProtocolItemId, part.OpaqueSha256));
                    }
                    break;
                }
                default :
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Unknown protocol_message_part.part_kind '{part.PartKind}' on message '{messageId}'.");
            }
        }

        if (textItems.Count > 0 && plainTextParts.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Assistant protocol message '{messageId}' cannot mix 'text' and 'assistant_text_item' parts.");

        string content;
        IReadOnlyList<AssistantTextItem>? outTextItems = null;
        if (textItems.Count > 0)
        {
            outTextItems = textItems;
            content      = string.Concat(textItems.Select(t => t.Text));
        }
        else
        {
            content = string.Concat(plainTextParts);
        }

        IReadOnlyList<PersistedReasoning>? outReasoning = null;
        if (reasoningGroups.Count > 0)
        {
            outReasoning = reasoningGroups.Select(g => new PersistedReasoning
            {
                Text          = g.Text,
                ProtectedData = g.ProtectedData,
                ItemId        = g.ItemId,
                OpaqueHash    = g.OpaqueSha is not null
                    ? g.OpaqueSha.ToUpperInvariant()
                    : PersistedReasoning.ComputeOpaqueHash(g.ProtectedData, g.ItemId)
            }).ToArray();
        }

        Guid? imageGuid = null;
        SessionImageInputFact? imageFact = null;
        if (!string.IsNullOrEmpty(imageInputIdHex))
        {
            imageFact = resolveImageInput(imageInputIdHex);
            imageGuid = imageFact.Input.Id;
        }

        return new PersistedMessage
        {
            Role         = role,
            Content      = content,
            TextItems    = outTextItems,
            ToolCalls    = toolCalls.Count > 0 ? toolCalls : (role == nameof(ChatRole.Assistant) ? [] : null),
            ToolCallId   = toolCallId,
            Name         = toolName,
            Reasoning    = outReasoning,
            ImageInputId = imageGuid,
            ImageInput   = imageFact
        };
    }

    private static (CompactionState State, bool HasState, int FoldStart, int FoldEnd, long? ModelSelectionRevision)
        LoadAndVerifyCompactionCheckpoints(
            SqliteConnection                                                                 connection,
            SqliteTransaction                                                                tx,
            string                                                                           sessionId,
            List<PersistedMessage>                                                           effectiveMessages,
            HashSet<int>                                                                     completeBoundaries,
            Dictionary<string, (int LogicalIndex, int PhysicalIndex, string Role, string Content)> effectiveByMessageId,
            List<SessionModelSelection>                                                      modelSelections)
    {
        var checkpoints = new List<(string Id, int Ordinal, int FoldStart, int FoldEnd, long? ModelRev, string SummaryCid, string Status)>();
        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT checkpoint_id, checkpoint_ordinal, fold_start_message_index, fold_end_message_index,
                       model_selection_revision, summary_content_id, status
                FROM context_checkpoint
                WHERE session_id = $sid
                ORDER BY checkpoint_ordinal ASC;
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var ord = r.GetInt32(1);
                if (ord != checkpoints.Count + 1)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Non-contiguous checkpoint_ordinal: expected {checkpoints.Count + 1}, got {ord}.");

                checkpoints.Add((
                    r.GetString(0),
                    ord,
                    r.GetInt32(2),
                    r.GetInt32(3),
                    r.IsDBNull(4) ? null : r.GetInt64(4),
                    r.GetString(5),
                    r.GetString(6)));
            }
        }

        if (checkpoints.Count == 0)
            return (CompactionState.Empty, false, -1, 0, null);

        // 校验检查点状态序列：非末尾行只能是 superseded 或 invalidated（禁止旧 active）；
        // 末尾行只能是 active 或 invalidated（禁止仅有 superseded 且无后继）。
        for (var i = 0; i < checkpoints.Count; i++)
        {
            var cp     = checkpoints[i];
            var isLast = i == checkpoints.Count - 1;
            if (cp.Status is not ("active" or "superseded" or "invalidated"))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Compaction checkpoint '{cp.Id}' (ordinal {cp.Ordinal}) has unknown status '{cp.Status}'.");

            if (!isLast && cp.Status == "active")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Compaction checkpoint '{cp.Id}' (ordinal {cp.Ordinal}) is 'active' before later checkpoint ordinal {checkpoints[^1].Ordinal}.");

            if (isLast && cp.Status == "superseded")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Latest compaction checkpoint '{cp.Id}' (ordinal {cp.Ordinal}) has status 'superseded' with no successor.");
        }

        var latest = checkpoints[^1];
        if (latest.Status == "invalidated")
            return (CompactionState.Empty, false, -1, 0, null);

        var active = latest;
        if (active.FoldStart < 1 || active.FoldEnd <= active.FoldStart || active.FoldEnd > effectiveMessages.Count)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Active compaction checkpoint '{active.Id}' fold range [{active.FoldStart}, {active.FoldEnd}) is out of bounds for {effectiveMessages.Count} effective messages.");

        // 校验折叠区间不拆分工具调用组。
        if (!completeBoundaries.Contains(active.FoldStart) || !completeBoundaries.Contains(active.FoldEnd))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Active compaction checkpoint '{active.Id}' fold range [{active.FoldStart}, {active.FoldEnd}) splits a tool call group.");

        if (active.ModelRev is { } rev && !modelSelections.Any(s => s.Revision == rev))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Active compaction checkpoint '{active.Id}' references unknown model_selection_revision {rev}.");

        // 校验摘要正文 blob、归属与确定性身份。
        string summaryText;
        using (var bCmd = connection.CreateCommand())
        {
            bCmd.Transaction = tx;
            bCmd.CommandText = """
                SELECT CAST(body_text AS BLOB), byte_length, sha256, source_scope, source_owner_id
                FROM content_blob
                WHERE session_id = $sid AND content_id = $cid;
                """;
            bCmd.Parameters.AddWithValue("$sid", sessionId);
            bCmd.Parameters.AddWithValue("$cid", active.SummaryCid);
            using var r = bCmd.ExecuteReader();
            if (!r.Read())
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Missing compaction summary blob '{active.SummaryCid}'.");
            var bytes = r.GetFieldValue<byte[]>(0);
            var summaryScope = r.GetString(3);
            var summaryOwner = r.GetString(4);
            if (!string.Equals(summaryScope, "compaction_summary", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Compaction summary blob '{active.SummaryCid}' has invalid source_scope '{summaryScope}'.");
            var expectedSummaryOwner = $"cp:{active.Id}";
            if (!string.Equals(summaryOwner, expectedSummaryOwner, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Compaction summary blob '{active.SummaryCid}' has invalid source_owner_id '{summaryOwner}'; expected '{expectedSummaryOwner}'.");
            VerifyBlobIntegrity(sessionId, summaryScope, summaryOwner, bytes, r.GetInt64(1), r.GetString(2), active.SummaryCid);
            summaryText = StrictUtf8.GetString(bytes);
        }

        if (string.IsNullOrWhiteSpace(summaryText))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Active compaction checkpoint '{active.Id}' has an empty summary.");

        // 校验全部 retained_span（连续 span_index、User 角色、区间内、偏移与截取子串 SHA-256）。
        var retainedMessages = new List<RetainedUserMessage>();
        using (var spCmd = connection.CreateCommand())
        {
            spCmd.Transaction = tx;
            spCmd.CommandText = """
                SELECT span_index, message_id, protocol_index, offset_unit, start_offset, end_offset, excerpt_sha256
                FROM context_checkpoint_retained_span
                WHERE session_id = $sid AND checkpoint_id = $cpid
                ORDER BY span_index ASC;
                """;
            spCmd.Parameters.AddWithValue("$sid", sessionId);
            spCmd.Parameters.AddWithValue("$cpid", active.Id);
            using var r = spCmd.ExecuteReader();
            while (r.Read())
            {
                var spanIdx    = r.GetInt32(0);
                var msgId      = r.GetString(1);
                var physIdx    = r.GetInt32(2);
                var offsetUnit = r.GetString(3);
                var startOff   = r.GetInt32(4);
                var endOff     = r.GetInt32(5);
                var expectedSha = r.GetString(6);

                if (spanIdx != retainedMessages.Count)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Non-contiguous retained_span index {spanIdx} on checkpoint '{active.Id}'.");

                if (!effectiveByMessageId.TryGetValue(msgId, out var msgInfo))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Retained span references unknown or rewound message '{msgId}'.");

                if (msgInfo.PhysicalIndex != physIdx)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Retained span protocol_index {physIdx} mismatches message '{msgId}' ({msgInfo.PhysicalIndex}).");

                if (!string.Equals(msgInfo.Role, nameof(ChatRole.User), StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Retained span message '{msgId}' has role '{msgInfo.Role}', expected 'User'.");

                if (msgInfo.LogicalIndex < active.FoldStart || msgInfo.LogicalIndex >= active.FoldEnd)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Retained span message '{msgId}' logical index {msgInfo.LogicalIndex} lies outside [{active.FoldStart}, {active.FoldEnd}).");

                var excerpt = SessionContentIncrementalStore.ExtractRetainedExcerpt(
                    msgInfo.Content, offsetUnit, startOff, endOff);
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(excerpt)));
                if (!string.Equals(actualSha, expectedSha, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Retained span excerpt SHA-256 mismatch for message '{msgId}'.");

                retainedMessages.Add(new RetainedUserMessage(msgInfo.LogicalIndex, excerpt));
            }
        }

        var state = new CompactionState
        {
            Summary              = summaryText,
            RetainedUserMessages = retainedMessages
        };
        return (state, true, active.FoldStart, active.FoldEnd, active.ModelRev);
    }

    private static HashSet<int> VerifyEffectiveProtocolCompleteness(List<PersistedMessage> messages, int completeBoundary)
    {
        var boundaries = new HashSet<int> { 0 };
        var openCalls  = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            if (m.Role == nameof(ChatRole.Assistant) && m.ToolCalls is { Count: > 0 } calls)
            {
                if (openCalls.Count > 0)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           "Unpaired tool call group found inside effective protocol history.");
                foreach (var c in calls)
                {
                    if (string.IsNullOrWhiteSpace(c.Id) || !openCalls.Add(c.Id))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Invalid or duplicate tool call id '{c.Id}' in effective protocol history.");
                }
            }
            else if (m.Role == nameof(ChatRole.Tool))
            {
                if (string.IsNullOrWhiteSpace(m.ToolCallId) || !openCalls.Remove(m.ToolCallId))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Unmatched or duplicate Tool protocol message for call_id '{m.ToolCallId ?? "(null)"}' within complete_protocol_boundary ({completeBoundary}).");
            }
            else if (openCalls.Count > 0)
            {
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "Non-tool message found inside an open tool call group.");
            }

            if (openCalls.Count == 0) boundaries.Add(i + 1);
        }

        if (openCalls.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Effective protocol prefix within complete_protocol_boundary ({completeBoundary}) ends with unpaired tool call(s): {string.Join(", ", openCalls)}.");

        return boundaries;
    }

    private static (Dictionary<string, List<PersistedToolCallRecord>> ToolsByRun, List<string> UnackedUnknownDescriptions)
        LoadAndVerifyToolCalls(SqliteConnection connection, SqliteTransaction tx, string sessionId, long authAckPos)
    {
        // 读取不可变权威 tool_call_event 轨迹用于反洗白核验与 Summary 提取。
        var authEvents = new Dictionary<(string RunId, string InvId), (string LatestOutcome, bool SawIntent, bool SawPrepared, bool PreparedSe, long LatestPos, string Summary)>();
        using (var eCmd = connection.CreateCommand())
        {
            eCmd.Transaction = tx;
            eCmd.CommandText = """
                SELECT run_id, invocation_id, event_kind, outcome_after, commit_position, payload_json
                FROM tool_call_event
                WHERE session_id = $sid
                ORDER BY commit_position ASC, event_index ASC;
                """;
            eCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = eCmd.ExecuteReader();
            while (r.Read())
            {
                var key  = (r.GetString(0), r.GetString(1));
                var kind = r.GetString(2);
                var outc = r.GetString(3);
                var cPos = r.GetInt64(4);
                var hasPrev = authEvents.TryGetValue(key, out var prev);
                var sawIntent   = (hasPrev && prev.SawIntent) || kind == "IntentCommitted";
                var sawPrepared = hasPrev && prev.SawPrepared;
                var preparedSe  = hasPrev && prev.PreparedSe;
                var summary     = hasPrev ? prev.Summary : string.Empty;
                if (kind == "Prepared")
                {
                    sawPrepared = true;
                    using var doc = JsonDocument.Parse(r.GetString(5));
                    if (doc.RootElement.TryGetProperty("sideEffects", out var seEl))
                        preparedSe = string.Equals(seEl.GetString(), "true", StringComparison.Ordinal);
                    if (doc.RootElement.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String)
                        summary = sumEl.GetString() ?? string.Empty;
                }

                authEvents[key] = (outc, sawIntent, sawPrepared, preparedSe, cPos, summary);
            }
        }

        var toolsByRun = new Dictionary<string, List<PersistedToolCallRecord>>(StringComparer.Ordinal);
        var unackedUnknown = new List<string>();
        using (var tcCmd = connection.CreateCommand())
        {
            tcCmd.Transaction = tx;
            tcCmd.CommandText = """
                SELECT run_id, invocation_id, invocation_id_is_synthetic, call_id, tool_name, capability,
                       side_effects, outcome, preparation_error, not_started_reason, approval_outcome,
                       last_outcome_commit_position
                FROM tool_call
                WHERE session_id = $sid
                ORDER BY run_id ASC, declaration_ordinal ASC;
                """;
            tcCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = tcCmd.ExecuteReader();
            while (r.Read())
            {
                var runId     = r.GetString(0);
                var invId     = r.GetString(1);
                var synthetic = r.GetInt32(2) == 1;
                var callId    = r.GetString(3);
                var toolName  = r.GetString(4);
                var cap       = r.IsDBNull(5) ? null : r.GetString(5);
                var se        = r.GetInt32(6) == 1;
                var outcome   = r.GetString(7);
                var prepErr   = r.IsDBNull(8) ? null : r.GetString(8);
                var notStart  = r.IsDBNull(9) ? null : r.GetString(9);
                var approval  = r.IsDBNull(10) ? null : r.GetString(10);
                var lastPos   = r.GetInt64(11);

                if (outcome == "Corrupted")
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Session '{sessionId}' contains Corrupted tool call '{invId}' in run '{runId}'.");

                if (!authEvents.TryGetValue((runId, invId), out var auth) ||
                    !string.Equals(auth.LatestOutcome, outcome, StringComparison.Ordinal) ||
                    lastPos != auth.LatestPos ||
                    (auth.SawPrepared && se != auth.PreparedSe) ||
                    (!auth.SawPrepared && se) ||
                    (se && outcome == "ConfirmedResult" && !auth.SawIntent))
                {
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Tool call projection ({runId}, {invId}) diverged from authoritative tool_call_event history.");
                }

                var summary = string.IsNullOrEmpty(auth.Summary) ? $"{toolName}()" : auth.Summary;
                if (se && outcome == "UnknownResult" && lastPos > authAckPos)
                    unackedUnknown.Add($"{toolName} ({summary})");

                // 映射到生产 ToolCallExecutionState 枚举名（Pending 映射为 KnownNotStarted 仅用于未启动展示，但 UnknownResult 严格保留）。
                var persistedState = outcome == "Pending"
                    ? nameof(ToolCallExecutionState.KnownNotStarted)
                    : outcome;

                if (!toolsByRun.TryGetValue(runId, out var list)) toolsByRun[runId] = list = [];
                list.Add(new PersistedToolCallRecord
                {
                    CallId           = callId,
                    InvocationId     = synthetic ? null : invId,
                    ToolName         = toolName,
                    Capability       = cap,
                    SideEffects      = se,
                    Summary          = summary,
                    PreparationError = prepErr,
                    NotStartedReason = notStart,
                    Approval         = approval,
                    State            = persistedState
                });
            }
        }

        return (toolsByRun, unackedUnknown);
    }

    internal static (SessionImageInputFact Fact, List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)> Attachments)
        LoadVerifiedImageInput(SqliteConnection connection, SqliteTransaction tx, string sessionId, string inputIdHex,
                               (string ContentId, long Bytes, int AttachmentCount)? location = null)
    {
        long dbModelEpoch;
        using (var iCmd = connection.CreateCommand())
        {
            iCmd.Transaction = tx;
            iCmd.CommandText = "SELECT model_epoch FROM session_image_input WHERE session_id = $sid AND input_id = $iid;";
            iCmd.Parameters.AddWithValue("$sid", sessionId);
            iCmd.Parameters.AddWithValue("$iid", inputIdHex);
            using var r = iCmd.ExecuteReader();
            if (!r.Read())
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Referenced session_image_input '{inputIdHex}' does not exist in session '{sessionId}'.");
            dbModelEpoch = r.GetInt64(0);
        }

        string metaJson;
        using (var bCmd = connection.CreateCommand())
        {
            bCmd.Transaction = tx;
            bCmd.CommandText = """
                SELECT CAST(body_text AS BLOB), byte_length, sha256, content_id
                FROM content_blob
                WHERE session_id = $sid AND source_scope = 'user_input' AND source_owner_id = $owner
                """;
            if (location is { } blob)
            {
                bCmd.CommandText += " AND content_id=$cid AND byte_length=$bytes";
                bCmd.Parameters.AddWithValue("$cid", blob.ContentId);
                bCmd.Parameters.AddWithValue("$bytes", blob.Bytes);
            }
            var expectedMetaOwner = $"imgmeta:{inputIdHex}";
            bCmd.Parameters.AddWithValue("$sid", sessionId);
            bCmd.Parameters.AddWithValue("$owner", expectedMetaOwner);
            using var r = bCmd.ExecuteReader();
            if (!r.Read())
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Missing metadata blob for session_image_input '{inputIdHex}'.");
            var bytes = r.GetFieldValue<byte[]>(0);
            VerifyBlobIntegrity(sessionId, "user_input", expectedMetaOwner, bytes, r.GetInt64(1), r.GetString(2), r.GetString(3));
            metaJson = StrictUtf8.GetString(bytes);
        }

        var fact = JsonSerializer.Deserialize(metaJson, SessionImageJsonContext.Default.SessionImageInputFact)
                ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                          $"Invalid metadata JSON for image input '{inputIdHex}'.");
        try
        {
            fact.ValidateAndGetText();
        }
        catch (InvalidDataException ex)
        {
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, ex.Message, ex);
        }

        if (!string.Equals(fact.Input.Id.ToString("N"), inputIdHex, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Image input metadata Input.Id '{fact.Input.Id:N}' diverges from session_image_input row '{inputIdHex}'.");

        if (fact.ModelEpoch != dbModelEpoch)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Image input '{inputIdHex}' metadata ModelEpoch ({fact.ModelEpoch}) diverges from session_image_input row ({dbModelEpoch}).");

        var dbAtts = new Dictionary<string, (string RelativePath, string MimeType, int ByteLength, string Sha256, string State)>(StringComparer.Ordinal);
        using (var aCmd = connection.CreateCommand())
        {
            aCmd.Transaction = tx;
            aCmd.CommandText = """
                SELECT attachment_id, relative_path, mime_type, byte_length, sha256, state
                FROM session_attachment
                WHERE session_id = $sid AND input_id = $iid
                """;
            if (location is { } indexed)
            {
                if (indexed.AttachmentCount > fact.Input.Attachments.Length)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Attachment count diverges from image input '{inputIdHex}'.");
                var names = new List<string>();
                foreach (var image in fact.Input.Attachments)
                {
                    var name = $"$attachment{names.Count}";
                    names.Add(name);
                    aCmd.Parameters.AddWithValue(name, image.Id.ToString("N"));
                }
                aCmd.CommandText += $" AND attachment_id IN ({string.Join(",", names)})";
                // 只统计本输入首次登记的行，复用项另行核对首次提交的位置。
            }
            aCmd.Parameters.AddWithValue("$sid", sessionId);
            aCmd.Parameters.AddWithValue("$iid", inputIdHex);
            using var r = aCmd.ExecuteReader();
            while (r.Read())
                dbAtts[r.GetString(0)] = (r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetString(5));
        }

        if (location is { } expected && expected.AttachmentCount != dbAtts.Count)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Attachment ownership diverges from image input '{inputIdHex}'.");

        var matched = new List<(string, string, string, int, string)>(fact.Input.Attachments.Length);
        foreach (var att in fact.Input.Attachments)
        {
            var attHex = att.Id.ToString("N");
            if (!dbAtts.TryGetValue(attHex, out var row))
            {
                using var shared = connection.CreateCommand();
                shared.Transaction = tx;
                // 每个引用都要核验。非登记者只能复用更早的输入，同批按首次展示事件严格排序。
                shared.CommandText = """
                    SELECT a.relative_path, a.mime_type, a.byte_length, a.sha256, a.state
                    FROM session_attachment a
                    JOIN session_image_input original USING(session_id, input_id)
                    JOIN session_image_input current ON current.session_id=a.session_id AND current.input_id=$iid
                    WHERE a.session_id=$sid AND a.attachment_id=$aid
                      AND (original.created_commit_pos < current.created_commit_pos OR
                           (original.created_commit_pos = current.created_commit_pos AND
                            (SELECT MIN(first_event_index) FROM timeline_entry
                             WHERE session_id=$sid AND image_input_id=original.input_id
                               AND first_commit_position=original.created_commit_pos) <
                            (SELECT MIN(first_event_index) FROM timeline_entry
                             WHERE session_id=$sid AND image_input_id=current.input_id
                               AND first_commit_position=current.created_commit_pos)))
                    """;
                shared.Parameters.AddWithValue("$sid", sessionId);
                shared.Parameters.AddWithValue("$iid", inputIdHex);
                shared.Parameters.AddWithValue("$aid", attHex);
                using var existing = shared.ExecuteReader();
                if (!existing.Read())
                    throw new SessionContentStoreException(SessionContentErrorCategory.AttachmentMissingOrDamaged,
                                                          $"Missing session_attachment row for '{attHex}' of image input '{inputIdHex}'.");
                row = (existing.GetString(0), existing.GetString(1), existing.GetInt32(2), existing.GetString(3), existing.GetString(4));
                dbAtts.Add(attHex, row);
            }
            if (row.State != "active")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.AttachmentMissingOrDamaged,
                    $"Attachment '{attHex}' is in state '{row.State}', expected 'active'.");
            if (!string.Equals(row.MimeType, att.MimeType, StringComparison.Ordinal) ||
                row.ByteLength != att.ByteLength ||
                !string.Equals(row.Sha256, att.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.AttachmentMissingOrDamaged,
                    $"Attachment '{attHex}' DB metadata diverges from image input fact.");

            matched.Add((attHex, row.RelativePath, row.MimeType, row.ByteLength, row.Sha256));
        }

        if (dbAtts.Count != matched.Count)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"session_attachment row count ({dbAtts.Count}) diverges from image input '{inputIdHex}' metadata ({matched.Count}).");

        return (fact, matched);
    }

    /// <summary>
    ///     <para>只读取观察引用校验所需的图片输入身份和附件字段，不将用户原文返回到托管对象。</para>
    ///     <para>Reads only image-input identity and attachment fields needed to validate observation references, without returning user text to managed objects.</para>
    /// </summary>
    internal static (string TurnId, string? AmendmentId, List<UserImageAttachment> Attachments, long LogicalUtf8Bytes)
        ReadImageInputReferenceMetadata(SqliteConnection connection, SqliteTransaction tx, string sessionId,
                                        string inputIdHex, string blobId, CancellationToken token)
    {
        long dbModelEpoch;
        string schema;
        string turnId;
        string? amendmentId;
        long modelEpoch;
        string metadataInputId;
        long logicalUtf8Bytes;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT i.model_epoch, b.source_scope, b.source_owner_id, b.byte_length, b.sha256, b.content_id,
                       length(CAST(b.body_text AS BLOB)),
                       json_type(b.body_text, '$'), json_type(b.body_text, '$.schema'), json_extract(b.body_text, '$.schema'),
                       json_type(b.body_text, '$.turnId'), json_extract(b.body_text, '$.turnId'),
                       json_type(b.body_text, '$.amendmentId'), json_extract(b.body_text, '$.amendmentId'),
                       json_type(b.body_text, '$.modelEpoch'), json_extract(b.body_text, '$.modelEpoch'),
                       json_type(b.body_text, '$.input'), json_type(b.body_text, '$.input.id'), json_extract(b.body_text, '$.input.id'),
                       json_type(b.body_text, '$.input.attachments')
                FROM session_image_input i
                JOIN content_blob b ON b.session_id=i.session_id
                    AND b.source_scope='user_input' AND b.source_owner_id='imgmeta:' || i.input_id
                WHERE i.session_id=$sid AND i.input_id=$iid AND b.content_id=$blob
                """;
            command.Parameters.AddWithValue("$blob", blobId);
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$iid", inputIdHex);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Missing canonical image input metadata for '{inputIdHex}' in session '{sessionId}'.");

            dbModelEpoch = reader.GetInt64(0);
            var sha256 = reader.GetString(4);
            var contentId = reader.GetString(5);
            var expectedContentId = SessionContentBlobStore.ComputeDeterministicContentId(
                sessionId, SessionContentSourceScope.UserInput, $"imgmeta:{inputIdHex}", sha256);
            if (reader.GetString(1) != "user_input" || reader.GetString(2) != $"imgmeta:{inputIdHex}" ||
                reader.GetInt64(3) != reader.GetInt64(6) || sha256.Length != 64 ||
                sha256.Any(character => !char.IsAsciiHexDigitLower(character)) ||
                !string.Equals(expectedContentId, contentId, StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Image input metadata blob identity is invalid for '{inputIdHex}'.");

            if (reader.IsDBNull(7) || reader.IsDBNull(8) || reader.IsDBNull(10) ||
                reader.IsDBNull(14) || reader.IsDBNull(16) || reader.IsDBNull(17) || reader.IsDBNull(19) ||
                reader.GetString(7) != "object" || reader.GetString(8) != "text" ||
                reader.GetString(10) != "text" || reader.GetString(14) != "integer" ||
                reader.GetString(16) != "object" || reader.GetString(17) != "text" ||
                reader.GetString(19) != "array")
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Image input metadata has an invalid identity shape for '{inputIdHex}'.");

            schema = reader.GetString(9);
            turnId = reader.GetString(11);
            modelEpoch = reader.GetInt64(15);
            metadataInputId = reader.GetString(18);
            if (string.IsNullOrWhiteSpace(turnId))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Image input metadata has an invalid turn identity for '{inputIdHex}'.");

            var amendmentType = reader.IsDBNull(12) ? null : reader.GetString(12);
            amendmentId = amendmentType == "text" ? reader.GetString(13) : null;
            if (amendmentType is not (null or "null" or "text") ||
                amendmentType == "text" && string.IsNullOrWhiteSpace(amendmentId) ||
                schema != SessionImageInputFact.SchemaName || modelEpoch < 0 || modelEpoch != dbModelEpoch ||
                !Guid.TryParse(metadataInputId, out var parsedInputId) ||
                !string.Equals(parsedInputId.ToString("N"), inputIdHex, StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Image input identity or model epoch diverges from session_image_input row '{inputIdHex}'.");

            logicalUtf8Bytes = Encoding.UTF8.GetByteCount(schema) + Encoding.UTF8.GetByteCount(turnId) +
                               (amendmentId is null ? 0 : Encoding.UTF8.GetByteCount(amendmentId)) +
                               Utf8Number(modelEpoch) + Encoding.UTF8.GetByteCount(metadataInputId);
        }

        var attachments = new List<UserImageAttachment>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT json_type(attachment.value, '$.id'), json_extract(attachment.value, '$.id'),
                       json_type(attachment.value, '$.number'), json_extract(attachment.value, '$.number'),
                       json_type(attachment.value, '$.mimeType'), json_extract(attachment.value, '$.mimeType'),
                       json_type(attachment.value, '$.byteLength'), json_extract(attachment.value, '$.byteLength'),
                       json_type(attachment.value, '$.sha256'), json_extract(attachment.value, '$.sha256'),
                       json_type(attachment.value, '$.width'), json_extract(attachment.value, '$.width'),
                       json_type(attachment.value, '$.height'), json_extract(attachment.value, '$.height')
                FROM content_blob b, json_each(b.body_text, '$.input.attachments') attachment
                WHERE b.session_id=$sid AND b.content_id=$blob AND b.source_scope='user_input' AND b.source_owner_id=$owner
                ORDER BY CAST(attachment.key AS INTEGER)
                """;
            command.Parameters.AddWithValue("$blob", blobId);
            command.Parameters.AddWithValue("$sid", sessionId);
            command.Parameters.AddWithValue("$owner", $"imgmeta:{inputIdHex}");
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (!TryReadString(reader, 0, 1, out var idText) || !Guid.TryParse(idText, out var id) ||
                    !TryReadInt(reader, 2, 3, out var number) ||
                    !TryReadString(reader, 4, 5, out var mimeType) ||
                    !TryReadInt(reader, 6, 7, out var byteLength) ||
                    !TryReadString(reader, 8, 9, out var attachmentSha) ||
                    !TryReadInt(reader, 10, 11, out var width) || !TryReadInt(reader, 12, 13, out var height))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Image input attachment metadata is invalid for '{inputIdHex}'.");

                attachments.Add(new UserImageAttachment(id, number, mimeType, byteLength, attachmentSha, width, height));
                logicalUtf8Bytes += Encoding.UTF8.GetByteCount(idText) + Utf8Number(number) +
                                    Encoding.UTF8.GetByteCount(mimeType) + Utf8Number(byteLength) +
                                    Encoding.UTF8.GetByteCount(attachmentSha) + Utf8Number(width) + Utf8Number(height);
                if (attachments.Count > UserImageInput.MaxAttachments)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Image input '{inputIdHex}' has too many attachments.");
            }
        }

        var inputId = Guid.ParseExact(inputIdHex, "N");
        var input = new UserImageInput(inputId,
            System.Collections.Immutable.ImmutableArray.CreateRange(attachments.Select(item => UserInputPart.FromImage(item.Id))),
            System.Collections.Immutable.ImmutableArray.CreateRange(attachments));
        try
        {
            input.ValidateAndGetText();
        }
        catch (InvalidDataException ex)
        {
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                $"Image input attachment identity is invalid for '{inputIdHex}': {ex.Message}", ex);
        }



        return (turnId, amendmentId, attachments, logicalUtf8Bytes);

        static bool TryReadString(SqliteDataReader reader, int typeOrdinal, int valueOrdinal, out string value)
        {
            value = string.Empty;
            if (reader.IsDBNull(typeOrdinal) || reader.GetString(typeOrdinal) != "text" || reader.IsDBNull(valueOrdinal))
                return false;
            value = reader.GetString(valueOrdinal);
            return true;
        }

        static bool TryReadInt(SqliteDataReader reader, int typeOrdinal, int valueOrdinal, out int value)
        {
            value = 0;
            if (reader.IsDBNull(typeOrdinal) || reader.GetString(typeOrdinal) != "integer" || reader.IsDBNull(valueOrdinal))
                return false;
            var raw = reader.GetInt64(valueOrdinal);
            if (raw is < int.MinValue or > int.MaxValue) return false;
            value = (int)raw;
            return true;
        }

        static int Utf8Number(long value) => Encoding.UTF8.GetByteCount(value.ToString(CultureInfo.InvariantCulture));
    }

    private static List<PersistedTurn> LoadTurnsAndRuns(
        SqliteConnection                                                                    connection,
        SqliteTransaction                                                                   tx,
        string                                                                              sessionId,
        List<VerifiedTurnRow>                                                               verifiedTurns,
        Dictionary<string, List<PersistedToolCallRecord>>                                   toolsByRun,
        Dictionary<string, (long? InputTokens, long? OutputTokens, RunBudgetSnapshot? Budget)> runFinishedMeta,
        Dictionary<string, string>                                                          textByMessageId)
    {
        var runsByTurn = new Dictionary<string, List<PersistedRun>>(StringComparer.Ordinal);
        using (var rCmd = connection.CreateCommand())
        {
            rCmd.Transaction = tx;
            rCmd.CommandText = """
                SELECT turn_id, run_id, model_selection_revision, status, error_redacted, final_message_id,
                       steps, tool_executions, started_utc, finished_utc
                FROM session_run
                WHERE session_id = $sid
                ORDER BY turn_id ASC, run_order ASC;
                """;
            rCmd.Parameters.AddWithValue("$sid", sessionId);
            using var r = rCmd.ExecuteReader();
            while (r.Read())
            {
                var turnId   = r.GetString(0);
                var runId    = r.GetString(1);
                var finalMid = r.IsDBNull(5) ? null : r.GetString(5);
                var finalMsg = finalMid is not null && textByMessageId.TryGetValue(finalMid, out var ft) ? ft : null;
                var hasMeta  = runFinishedMeta.TryGetValue(runId, out var meta);
                var runTools = toolsByRun.TryGetValue(runId, out var tc) ? tc : null;

                if (!runsByTurn.TryGetValue(turnId, out var list)) runsByTurn[turnId] = list = [];
                list.Add(new PersistedRun
                {
                    Id                     = runId,
                    ModelSelectionRevision = r.IsDBNull(2) ? null : r.GetInt64(2),
                    Status                 = r.IsDBNull(3) ? null : r.GetString(3),
                    Error                  = r.IsDBNull(4) ? null : r.GetString(4),
                    FinalMessage           = finalMsg,
                    Steps                  = r.GetInt32(6),
                    ToolExecutions         = r.GetInt32(7),
                    StartedUtc             = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
                    FinishedUtc            = r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)),
                    InputTokens            = hasMeta ? meta.InputTokens : null,
                    OutputTokens           = hasMeta ? meta.OutputTokens : null,
                    Budget                 = hasMeta ? meta.Budget : null,
                    ToolCalls              = runTools,
                    NeedsInspection = runTools?.Any(call => call is
                    {
                        SideEffects: true, State: nameof(ToolCallExecutionState.UnknownResult)
                    }) == true
                });
            }
        }

        var turns = new List<PersistedTurn>(verifiedTurns.Count);
        foreach (var t in verifiedTurns)
        {
            turns.Add(new PersistedTurn
            {
                Id         = t.TurnId,
                UserInput  = t.UserInput,
                ImageInput = t.ImageInput,
                CreatedUtc = t.CreatedUtc,
                Runs       = runsByTurn.TryGetValue(t.TurnId, out var runs) ? runs : []
            });
        }

        return turns;
    }

    internal static (string ObsId, SessionImageObservation Obs, string? InvocationId)
        ParseImageObservationControlPayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "Image observation payload must be a JSON object.");

            var obsIdRaw = TryGetString(root, "observationId");
            if (string.IsNullOrWhiteSpace(obsIdRaw) ||
                !(Guid.TryParseExact(obsIdRaw, "N", out var obsGuid) || Guid.TryParse(obsIdRaw, out obsGuid)) ||
                obsGuid == Guid.Empty)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Invalid or empty image observationId '{obsIdRaw ?? "(null)"}'.");
            var obsIdHex = obsGuid.ToString("N");

            var key      = TryGetString(root, "key") ?? string.Empty;
            var stateStr = TryGetString(root, "state");
            if (string.IsNullOrWhiteSpace(stateStr) ||
                char.IsDigit(stateStr[0]) ||
                stateStr[0] == '-' ||
                !Enum.TryParse<ImageObservationStatus>(stateStr, ignoreCase : false, out var status) ||
                !Enum.IsDefined(status))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Unknown image observation status '{stateStr ?? "(null)"}'.");

            var runId      = TryGetString(root, "runId") ?? string.Empty;
            var invId      = TryGetString(root, "invocationId");
            var toolCallId = TryGetString(root, "toolCallId");
            var profile    = TryGetString(root, "profile") ?? string.Empty;
            var model      = TryGetString(root, "model") ?? string.Empty;
            var endpoint   = TryGetString(root, "endpoint") ?? string.Empty;
            var protocol   = TryGetString(root, "protocol") ?? string.Empty;
            var output     = TryGetString(root, "outputText") ?? string.Empty;
            var question   = TryGetString(root, "question") ?? string.Empty;
            var background = TryGetString(root, "background");
            var sourceText = TryGetString(root, "sourceText") ?? string.Empty;
            var mcpInvId   = TryGetString(root, "mcpInvocationId") ?? invId;
            var mcpMapping = TryGetString(root, "mcpMapping");

            var topIn  = TryGetString(root, "inputId");
            var topAtt = TryGetString(root, "attachmentId");
            var topSha = TryGetString(root, "sha256");

            var refs = new List<ImageObservationReference>();
            if (root.TryGetProperty("images", out var imgsEl))
            {
                if (imgsEl.ValueKind != JsonValueKind.Array)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           $"Image observation '{obsIdHex}' has non-array 'images' property.");

                foreach (var img in imgsEl.EnumerateArray())
                {
                    if (img.ValueKind != JsonValueKind.Object)
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Image observation '{obsIdHex}' contains a non-object image reference.");
                    var inStr  = TryGetString(img, "inputId");
                    var attStr = TryGetString(img, "attachmentId");
                    var sha    = TryGetString(img, "sha256");
                    if (string.IsNullOrWhiteSpace(inStr) ||
                        string.IsNullOrWhiteSpace(attStr) ||
                        string.IsNullOrWhiteSpace(sha) ||
                        !img.TryGetProperty("number", out var numEl) ||
                        !numEl.TryGetInt32(out var num))
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                               $"Image observation '{obsIdHex}' contains an incomplete image reference.");

                    refs.Add(new ImageObservationReference(Guid.Parse(inStr), Guid.Parse(attStr), num, sha));
                }

                if (refs.Count > 0)
                {
                    var first = refs[0];
                    if ((topIn is not null && !string.Equals(topIn, first.InputId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                         (!Guid.TryParse(topIn, out var parsedTopIn) || parsedTopIn != first.InputId)) ||
                        (topAtt is not null && !string.Equals(topAtt, first.ImageId.ToString("N"), StringComparison.OrdinalIgnoreCase) &&
                         (!Guid.TryParse(topAtt, out var parsedTopAtt) || parsedTopAtt != first.ImageId)) ||
                        (topSha is not null && !string.Equals(topSha, first.Sha256, StringComparison.Ordinal)))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Image observation '{obsIdHex}' top-level image fields contradict images[0].");
                }
            }
            else if (topIn is not null && topAtt is not null && topSha is not null)
            {
                refs.Add(new ImageObservationReference(Guid.Parse(topIn), Guid.Parse(topAtt), 1, topSha));
            }

            var obs = new SessionImageObservation(
                SessionImageObservation.SchemaName, obsGuid, runId, toolCallId, key,
                profile, model, endpoint, protocol, refs.ToArray(),
                question, background, sourceText, status, output)
            {
                McpInvocationId = mcpInvId,
                McpMapping      = mcpMapping
            };
            ValidateImageObservation(obs);
            return (obsIdHex, obs, invId);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Malformed image observation payload: {ex.Message}", ex);
        }
    }

    private static void ValidateImageObservation(SessionImageObservation observation)
    {
        if (observation.Schema != SessionImageObservation.SchemaName ||
            observation.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(observation.RunId) ||
            observation.ToolCallId is { Length: 0 or > SessionImageObservation.MaxToolCallIdLength } ||
            !IsLowerHexDigest(observation.Key) ||
            string.IsNullOrWhiteSpace(observation.Profile) ||
            string.IsNullOrWhiteSpace(observation.Model) ||
            !ValidObservationTarget(observation) ||
            observation.Images is not { Length: >= 1 and <= 8 } ||
            observation.Images.Any(image => image is null ||
                                            image.InputId == Guid.Empty || image.ImageId == Guid.Empty ||
                                            image.Number <= 0 || !IsLowerHexDigest(image.Sha256)) ||
            observation.Images.Select(image => (image.InputId, image.ImageId)).Distinct().Count() != observation.Images.Length ||
            observation.Question is not { Length: <= ImageObservationSelection.MaxQuestion } ||
            observation.Background is { Length: > ImageObservationSelection.MaxBackground } ||
            observation.SourceText is not { Length: <= ImageObservationSelection.MaxSourceText } ||
            !Enum.IsDefined(observation.Status) ||
            (observation.Status == ImageObservationStatus.Unread
                ? observation.Question.Length != 0 || observation.ToolCallId is not null
                : string.IsNullOrWhiteSpace(observation.Question)) ||
            observation.Output is not { Length: > 0 and <= SessionImageObservation.MaxOutput })
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Invalid image observation '{observation.Id:N}'.");

        static bool ValidObservationTarget(SessionImageObservation value) =>
            value.Protocol == "mcp"
                ? value.McpMapping is "image-v1" or "images-v1" &&
                  (value.Endpoint == string.Empty && value.Status is ImageObservationStatus.Unread or ImageObservationStatus.NotDispatched ||
                   Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var destination) &&
                   destination.Scheme is "http" or "https" or "stdio" &&
                   string.IsNullOrEmpty(destination.UserInfo + destination.Query + destination.Fragment))
                : value.McpMapping is null && value.McpInvocationId is null &&
                  value.Protocol is "chat-completions" or "responses" &&
                  Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) &&
                  endpoint.Scheme is "http" or "https";

        static bool IsLowerHexDigest(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);
    }

    internal static void ApplyImageObservationEvent(
        Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)> observationsById,
        List<string>                                                                             observationOrder,
        string                                                                                   obsId,
        SessionImageObservation                                                                  obs,
        long                                                                                     commitPos,
        string?                                                                                  invocationId)
    {
        if (!observationsById.TryGetValue(obsId, out var prev))
        {
            observationOrder.Add(obsId);
            observationsById[obsId] = (obs, commitPos, invocationId);
            return;
        }

        // 契约 §1.2 与写入端单向状态机：仅允许 Unread -> 非 Unread，或 Unknown -> 终态；终态不可覆盖，不可变身份与图片集合禁止变更。
        var prevStatus = prev.Obs.Status;
        var validTransition = prevStatus switch
        {
            ImageObservationStatus.Unread  => obs.Status != ImageObservationStatus.Unread,
            ImageObservationStatus.Unknown => obs.Status is not (ImageObservationStatus.Unknown or ImageObservationStatus.Unread),
            _                              => false
        };
        if (!validTransition)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Image observation '{obsId}' has illegal state transition '{prevStatus}' -> '{obs.Status}'.");

        if (!string.Equals(prev.Obs.Key, obs.Key, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.RunId, obs.RunId, StringComparison.Ordinal) ||
            !string.Equals(prev.InvocationId, invocationId, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.ToolCallId, obs.ToolCallId, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.McpInvocationId, obs.McpInvocationId, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.McpMapping, obs.McpMapping, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.Profile, obs.Profile, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.Model, obs.Model, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.Endpoint, obs.Endpoint, StringComparison.Ordinal) ||
            !string.Equals(prev.Obs.Protocol, obs.Protocol, StringComparison.Ordinal) ||
            !ImageReferencesEqual(prev.Obs.Images, obs.Images))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Image observation '{obsId}' changed immutable identity or image references across state transitions.");

        observationsById[obsId] = (obs, commitPos, invocationId);
    }

    private static bool ImageReferencesEqual(ImageObservationReference[] a, ImageObservationReference[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i].InputId != b[i].InputId ||
                a[i].ImageId != b[i].ImageId ||
                a[i].Number != b[i].Number ||
                !string.Equals(a[i].Sha256, b[i].Sha256, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static void VerifyImageObservationsAgainstSession(
        Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)> observationsById,
        List<string>                                                                             observationOrder,
        List<PersistedTurn>                                                                      turns,
        Dictionary<Guid, SessionImageInputFact>                                                  canonicalImageInputs)
    {
        if (observationOrder.Count == 0) return;

        var knownRunIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in turns)
            foreach (var run in turn.Runs)
                knownRunIds.Add(run.Id);

        foreach (var obsId in observationOrder)
        {
            var obs = observationsById[obsId].Obs;
            if (!knownRunIds.Contains(obs.RunId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Image observation '{obsId}' references unknown run '{obs.RunId}'.");

            foreach (var image in obs.Images)
            {
                if (!canonicalImageInputs.TryGetValue(image.InputId, out var inputFact))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Image observation '{obsId}' references non-canonical or unknown image input '{image.InputId:N}'.");

                var matchesAttachment = inputFact.Input.Attachments.Any(att =>
                    att.Id == image.ImageId &&
                    att.Number == image.Number &&
                    string.Equals(att.Sha256, image.Sha256, StringComparison.Ordinal));
                if (!matchesAttachment)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Image observation '{obsId}' image reference ({image.InputId:N}/{image.ImageId:N} #{image.Number}) does not match canonical image input metadata.");
            }
        }
    }

    private static void ParseAuditControlPayload(
        string                                                                              json,
        long                                                                                commitPos,
        List<(long RecoveryCommitPos, int RewoundBoundary)>                                 recoveryWindows,
        Dictionary<string, (long? InputTokens, long? OutputTokens, RunBudgetSnapshot? Budget)> runFinishedMeta)
    {
        if (!json.Contains("session.recovered", StringComparison.Ordinal) &&
            !json.Contains("run.finished", StringComparison.Ordinal))
            return;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var ev = TryGetString(root, "event");
        if (ev == "session.recovered" &&
            TryGetString(root, "rewoundBoundary") is { } rb &&
            int.TryParse(rb, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
        {
            recoveryWindows.Add((commitPos, bound));
        }
        else if (ev == "run.finished" && TryGetString(root, "runId") is { } runId)
        {
            long? inTok  = root.TryGetProperty("inputTokens", out var iEl) && iEl.TryGetInt64(out var iv) ? iv : null;
            long? outTok = root.TryGetProperty("outputTokens", out var oEl) && oEl.TryGetInt64(out var ov) ? ov : null;
            RunBudgetSnapshot? budget = null;
            if (TryGetString(root, "budgetJson") is { } bJson)
                budget = JsonSerializer.Deserialize(bJson, SessionLogJsonContext.Default.RunBudgetSnapshot);
            runFinishedMeta[runId] = (inTok, outTok, budget);
        }
    }

    private static bool IsRewoundByRecovery(
        long createdCommitPos, int protocolIndex, List<(long RecoveryCommitPos, int RewoundBoundary)> windows)
    {
        foreach (var (recPos, bound) in windows)
            if (recPos > createdCommitPos && protocolIndex >= bound)
                return true;
        return false;
    }

    private static void VerifyPartScope(string role, string partKind, string? sourceScope, string messageId)
    {
        var expectedScope = (role, partKind) switch
        {
            ("System", "text")                     => "project_instructions",
            ("User", "text")                       => "user_input",
            ("Assistant", "text")                  => "assistant_text",
            ("Assistant", "assistant_text_item")   => "assistant_text",
            ("Assistant", "reasoning")             => "assistant_reasoning",
            ("Assistant", "opaque_reasoning")      => "protocol_opaque",
            ("Assistant", "tool_call_declaration") => "tool_arguments",
            ("Tool", "text")                       => "tool_protocol_result",
            ("Tool", "tool_result")                => "tool_protocol_result",
            _ => throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Protocol part '{messageId}' ({partKind}) is incompatible with message role '{role}'.")
        };

        if (!string.Equals(sourceScope, expectedScope, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Protocol part '{messageId}' ({role}/{partKind}) has forbidden source_scope '{sourceScope ?? "(null)"}'; expected '{expectedScope}'.");
    }

    private static void VerifyPartOwner(
        (string Role, string? RunId, long CreatedCommitPos)                    msgMeta,
        string                                                                 messageId,
        int                                                                    partIndex,
        string                                                                 partKind,
        string?                                                                partRunId,
        string?                                                                partInvocationId,
        string?                                                                phase,
        string                                                                 contentId,
        string                                                                 sourceOwnerId,
        Dictionary<string, (string UserInputContentId, long CreatedCommitPos)> turnInputBindings)
    {
        var role          = msgMeta.Role;
        var expectedMsgPart = $"msg:{messageId}:part:{partIndex}";

        switch (role, partKind)
        {
            case ("System", "text") :
            case ("Assistant", "text") :
            case ("Assistant", "assistant_text_item") :
                if (!string.Equals(sourceOwnerId, expectedMsgPart, StringComparison.Ordinal))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Protocol part '{messageId}' ({role}/{partKind}) has invalid source_owner_id '{sourceOwnerId}'; expected '{expectedMsgPart}'.");
                return;

            case ("User", "text") :
                if (string.Equals(sourceOwnerId, expectedMsgPart, StringComparison.Ordinal))
                    return;
                if (sourceOwnerId.StartsWith("turn:", StringComparison.Ordinal) &&
                    turnInputBindings.TryGetValue(sourceOwnerId[5..], out var turnBinding) &&
                    turnBinding.CreatedCommitPos == msgMeta.CreatedCommitPos &&
                    string.Equals(turnBinding.UserInputContentId, contentId, StringComparison.Ordinal))
                    return;
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{messageId}' (User/text) has invalid source_owner_id '{sourceOwnerId}'; expected '{expectedMsgPart}' or same-batch turn owner.");

            case ("Assistant", "reasoning") :
                if (phase is not null &&
                    phase.StartsWith("r:", StringComparison.Ordinal) &&
                    phase.Length > 2 &&
                    string.Equals(sourceOwnerId, $"msg:{messageId}:{phase}", StringComparison.Ordinal))
                    return;
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{messageId}' (Assistant/reasoning) has invalid source_owner_id '{sourceOwnerId}' for phase '{phase ?? "(null)"}'.");

            case ("Assistant", "opaque_reasoning") :
                if (phase is not null)
                {
                    var groupTag = phase.EndsWith(":null", StringComparison.Ordinal) ? phase[..^5] : phase;
                    if (groupTag.StartsWith("r:", StringComparison.Ordinal) &&
                        groupTag.Length > 2 &&
                        string.Equals(sourceOwnerId, $"msg:{messageId}:o:{groupTag[2..]}", StringComparison.Ordinal))
                        return;
                }
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{messageId}' (Assistant/opaque_reasoning) has invalid source_owner_id '{sourceOwnerId}' for phase '{phase ?? "(null)"}'.");

            case ("Tool", "text") :
            case ("Tool", "tool_result") :
                if (string.Equals(sourceOwnerId, expectedMsgPart, StringComparison.Ordinal))
                    return;
                if (partRunId is not null &&
                    partInvocationId is not null &&
                    string.Equals(partRunId, msgMeta.RunId, StringComparison.Ordinal) &&
                    string.Equals(sourceOwnerId, SessionContentBlobStore.FormatToolInvocationOwner(partRunId, partInvocationId), StringComparison.Ordinal))
                    return;
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{messageId}' (Tool/{partKind}) has invalid source_owner_id '{sourceOwnerId}'.");

            default :
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Protocol part '{messageId}' ({partKind}) is incompatible with message role '{role}'.");
        }
    }

    private static void VerifyBlobIntegrity(
        string sessionId,
        string sourceScope,
        string sourceOwnerId,
        byte[] bytes,
        long   byteLength,
        string sha256,
        string contentId)
    {

        var actualSha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (bytes.Length != byteLength || !string.Equals(actualSha, sha256, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Content blob '{contentId}' failed byte_length or SHA-256 verification.");

        string expectedContentId;
        try
        {
            var scopeEnum = SessionContentBlobStore.ParseScopeName(sourceScope);
            expectedContentId = SessionContentBlobStore.ComputeDeterministicContentId(
                sessionId, scopeEnum, sourceOwnerId, actualSha);
        }
        catch (SessionStoreDatabaseException ex)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Content blob '{contentId}' has invalid scope or owner identity: {ex.Message}", ex);
        }

        if (!string.Equals(expectedContentId, contentId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Content blob '{contentId}' failed deterministic identity verification (scope or owner mismatch).");
    }

    private static string? TryGetString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;
    internal const string InitialModelAuditEventName = "session.initial-model";

    internal static string SerializeInitialModelAudit(SessionModelIdentity model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var identity = new System.Text.Json.Nodes.JsonObject
        {
            ["event"] = InitialModelAuditEventName,
            ["model"] = JsonSerializer.SerializeToNode(model, SessionLogJsonContext.Default.SessionModelIdentity)
        };
        return identity.ToJsonString();
    }

    internal static SessionModelIdentity? ReadInitialModel(string json, string expectedId)
    {
        if (!json.Contains(InitialModelAuditEventName, StringComparison.Ordinal)) return null;
        using var document = JsonDocument.Parse(json);
        if (TryGetString(document.RootElement, "event") != InitialModelAuditEventName) return null;
        var model = document.RootElement.GetProperty("model").Deserialize(SessionLogJsonContext.Default.SessionModelIdentity);
        if (model is null || model.ModelId != expectedId)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Initial model identity mismatch.");
        return model;
    }
}
