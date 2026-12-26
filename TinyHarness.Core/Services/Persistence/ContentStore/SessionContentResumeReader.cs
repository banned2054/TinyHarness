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

    private static (PersistedSession Session, List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)> ReferencedAttachments)
        ReadPersistedSessionInTransaction(SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        if (SessionContentBatchCommitter.IsSessionTombstoned(connection, tx, sessionId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Session '{sessionId}' is tombstoned and cannot be resumed.");

        // 1. 会话根与账本一致性核对。
        string  workspaceRoot;
        string  initialModelId;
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
        LegacyPermissionSelection?    permV1  = null;
        SessionPermissionSelectionV2? permV2  = null;
        PermissionMigrationRecord?    permMig = null;
        var projectInstructions = new List<ProjectInstructionRecord>();
        var amendments          = new List<RunAmendment>();
        var workItems           = new List<SessionWorkItem>();
        var observationsById    = new Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)>(StringComparer.Ordinal);
        var observationOrder    = new List<string>();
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
                        projectInstructions.Add(JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.ProjectInstructionRecord)
                                             ?? throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption, "Null project-instructions payload."));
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

        var initialModel = modelSelections.FirstOrDefault()?.Model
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
        SELECT p.message_id, p.part_index, p.part_kind, b.body_text, p.protocol_item_id,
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
            SELECT t.turn_id, b.body_text, b.byte_length, b.sha256, t.user_input_content_id,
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

            var userText  = r.GetString(1);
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

            VerifyBlobIntegrity(sessionId, userScope, userOwner, userText, r.GetInt64(2), r.GetString(3), userCid);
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
            var bodyText      = reader.IsDBNull(3) ? null : reader.GetString(3);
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
                    if (bodyText is not null || !reader.IsDBNull(12) || !reader.IsDBNull(13) ||
                        sourceScope is not null || sourceOwnerId is not null)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' has inconsistent content columns for NULL arguments ref.");
                }
                else
                {
                    if (bodyText is null || reader.IsDBNull(12) || reader.IsDBNull(13) || sourceOwnerId is null)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' has invalid or missing tool_arguments blob.");
                    VerifyPartScope(role, partKind, sourceScope, mid);
                    var expectedOwner = SessionContentBlobStore.FormatToolInvocationOwner(partRunId, partInvId);
                    if (!string.Equals(sourceOwnerId, expectedOwner, StringComparison.Ordinal))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Tool declaration part '{mid}' arguments blob has invalid source_owner_id '{sourceOwnerId}'; expected '{expectedOwner}'.");
                    VerifyBlobIntegrity(sessionId, sourceScope!, sourceOwnerId, bodyText, reader.GetInt64(12), reader.GetString(13), factArgsCid);
                }

                outToolCallId = factCallId;
                outToolName   = factToolName;
            }
            else
            {
                if (bodyText is null || reader.IsDBNull(11) || reader.IsDBNull(12) || reader.IsDBNull(13) || sourceOwnerId is null)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.DataCorruption,
                        $"Protocol part '{mid}' ({partKind}) is missing content_blob metadata.");

                var contentId = reader.GetString(11);
                VerifyPartScope(role, partKind, sourceScope, mid);
                VerifyPartOwner(msgMeta, mid, partIndex, partKind, partRunId, partInvId, phase, contentId, sourceOwnerId, turnInputBindings);
                VerifyBlobIntegrity(sessionId, sourceScope!, sourceOwnerId, bodyText, reader.GetInt64(12), reader.GetString(13), contentId);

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

}

