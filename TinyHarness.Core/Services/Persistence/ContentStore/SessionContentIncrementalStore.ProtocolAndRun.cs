using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed partial class SessionContentIncrementalStore
{
    private const int MaxMcpObservationOutputLength = 4096;

    private static void ApplyStartTurnWithUserMessage(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        ref int nextTimelineEventIndex,
        long writtenUtcMs, StartTurnWithUserMessageFact f, ref SessionRowState sessionState, SessionGateCache gateCache,
        InTransactionWriteState txState)
    {
        var expectedTurnOrder = ReadNextTurnOrder(connection, tx, sessionId);
        if (f.TurnOrder != expectedTurnOrder)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous turn_order: expected {expectedTurnOrder}, got {f.TurnOrder}.");

        var expectedProtoIdx = ReadNextProtocolIndex(connection, tx, sessionId, txState);
        if (f.ProtocolIndex != expectedProtoIdx)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous protocol_index: expected {expectedProtoIdx}, got {f.ProtocolIndex}.");

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState);
        if (openTail.RemainingOpenCallIds.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Cannot start a new user turn while previous declared tool calls remain unpaired.");

        var userBlob = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.UserInput, $"turn:{f.TurnId}", f.UserText, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;

        string? imageInputId = null;
        if (f.ImageInput is { } imgInput)
        {
            ApplyRecordImageInput(connection, tx, sessionId, pos, writtenUtcMs, imgInput);
            imageInputId = imgInput.InputId;
        }

        {
            var turnCmd = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO session_turn (session_id, turn_id, turn_order, user_input_content_id, image_input_id, created_commit_pos, created_utc)
                    VALUES ($sid, $tid, $ord, $cid, $iid, $pos, $utc);
                    """, "$sid", "$tid", "$ord", "$cid", "$iid", "$pos", "$utc");
            turnCmd[0] = sessionId;
            turnCmd[1] = f.TurnId;
            turnCmd[2] = f.TurnOrder;
            turnCmd[3] = userBlob.ContentId;
            turnCmd[4] = (object?)imageInputId ?? DBNull.Value;
            turnCmd[5] = pos;
            turnCmd[6] = writtenUtcMs;
            turnCmd.ExecuteNonQuery();
        }

        var displayIndex = nextEventIndex;
        if (f.DeferProtocol)
        {
            if (f.InitialRunId is null)
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "Deferred input requires an initial run.");
            var payload = imageInputId is null ? """{"event":"text.accepted"}""" : """{"event":"image.accepted"}""";
            ApplyControlEvent(connection, tx, sessionId, pos, ref nextEventIndex,
                              new RecordControlEventFact("audit", payload, f.EventId));
        }
        else
        {
            var evIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "protocol_message");

            {
                var msgCmd = SessionContentCommandCache.Rent(connection, tx, """
                        INSERT INTO protocol_message (
                            session_id, message_id, protocol_index, run_id, role, image_input_id, created_commit_pos, created_event_index, event_id
                        ) VALUES ($sid, $mid, $pidx, NULL, 'User', $iid, $pos, $eidx, $eid);
                        """, "$sid", "$mid", "$pidx", "$iid", "$pos", "$eidx", "$eid");
                msgCmd[0] = sessionId;
                msgCmd[1] = f.MessageId;
                msgCmd[2] = f.ProtocolIndex;
                msgCmd[3] = (object?)imageInputId ?? DBNull.Value;
                msgCmd[4] = pos;
                msgCmd[5] = evIdx;
                msgCmd[6] = f.EventId;
                msgCmd.ExecuteNonQuery();
            }

            {
                var partCmd = SessionContentCommandCache.Rent(connection, tx, """
                        INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                        VALUES ($sid, $mid, 0, 'text', $cid);
                        """, "$sid", "$mid", "$cid");
                partCmd[0] = sessionId;
                partCmd[1] = f.MessageId;
                partCmd[2] = userBlob.ContentId;
                partCmd.ExecuteNonQuery();
            }
        }

        {
            var tlEvIdx = Math.Max(nextTimelineEventIndex, displayIndex);
            nextTimelineEventIndex = tlEvIdx + 1;

            var tlCmd = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO timeline_entry (
                        session_id, display_entry_id, first_commit_position, first_event_index,
                        last_settled_commit_position, row_version, turn_id, run_id, invocation_id, entry_kind, primary_content_id, image_input_id
                    ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, NULL, NULL, 'user', $cid, $iid);
                    """, "$sid", "$did", "$pos", "$eidx", "$tid", "$cid", "$iid");
            tlCmd[0] = sessionId;
            tlCmd[1] = f.DisplayEntryId;
            tlCmd[2] = pos;
            tlCmd[3] = tlEvIdx;
            tlCmd[4] = f.TurnId;
            tlCmd[5] = userBlob.ContentId;
            tlCmd[6] = (object?)imageInputId ?? DBNull.Value;
            tlCmd.ExecuteNonQuery();
        }

        if (!f.DeferProtocol)
        {
            txState.NextProtocolIndex = f.ProtocolIndex + 1;

            UpdateCompleteProtocolBoundary(connection, tx, sessionId, f.ProtocolIndex + 1, ref sessionState, txState);
        }

        if (f.InitialRunId is not null)
        {
            ApplyStartRun(connection, tx, sessionId, pos, writtenUtcMs,
                          new StartRunFact(f.TurnId, f.InitialRunId, f.InitialRunOrder ?? 0, f.InitialModelSelectionRevision),
                          ref sessionState, gateCache, txState);
        }
    }

    private static void ApplyStartRun(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos,
        long writtenUtcMs, StartRunFact f, ref SessionRowState sessionState, SessionGateCache gateCache,
        InTransactionWriteState txState)
    {
        if (sessionState.ActiveRunId is not null)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}' while run '{sessionState.ActiveRunId}' is still active (single active run invariant).");

        // 若前一 Run 留有未闭合协议工具组，必须先显式执行 RecoverSession，严禁跨 Run 直接启动新 Run。
        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState);
        if (openTail.RemainingOpenCallIds.Count > 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}' while {openTail.RemainingOpenCallIds.Count} declared tool call(s) remain unpaired; explicit RecoverSession is required first.");

        if (!TurnExists(connection, tx, sessionId, f.TurnId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot start run '{f.RunId}': turn '{f.TurnId}' does not exist in session '{sessionId}'.");

        var expectedRunOrder = ReadNextRunOrder(connection, tx, sessionId, f.TurnId);
        if (f.RunOrder != expectedRunOrder)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Non-contiguous run_order for turn '{f.TurnId}': expected {expectedRunOrder}, got {f.RunOrder}.");

        {
            var cmd = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO session_run (
                        session_id, turn_id, run_id, run_order, model_selection_revision,
                        started_commit_pos, started_utc
                    ) VALUES ($sid, $tid, $rid, $ord, $mrev, $pos, $utc);
                    """, "$sid", "$tid", "$rid", "$ord", "$mrev", "$pos", "$utc");
            cmd[0] = sessionId;
            cmd[1] = f.TurnId;
            cmd[2] = f.RunId;
            cmd[3] = f.RunOrder;
            cmd[4] = (object?)f.ModelSelectionRevision ?? DBNull.Value;
            cmd[5] = pos;
            cmd[6] = writtenUtcMs;
            cmd.ExecuteNonQuery();
        }

        SetActiveRunId(connection, tx, sessionId, f.RunId, ref sessionState);
        txState.VerifiedActiveRun = (f.TurnId, f.RunId);
    }

    private static void ApplyAppendProtocolMessage(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        ref int nextTimelineEventIndex,
        long writtenUtcMs, AppendProtocolMessageFact f, ref SessionRowState sessionState, int? activeRunUnsettledCount,
        SessionGateCache gateCache, InTransactionWriteState txState, bool reserveAssistant)
    {
        if (f.Role is "Assistant" or "Tool")
        {
            if (string.IsNullOrWhiteSpace(f.RunId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Protocol message with role '{f.Role}' requires a non-null active RunId.");

            if (!string.Equals(sessionState.ActiveRunId, f.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Cannot append '{f.Role}' protocol message for non-active run '{f.RunId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");
        }

        else if (f.RunId is not null && !string.Equals(sessionState.ActiveRunId, f.RunId, StringComparison.Ordinal))
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot append protocol message for non-active run '{f.RunId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");
        }

        var expectedIdx = ReadNextProtocolIndex(connection, tx, sessionId, txState);
        if (f.ProtocolIndex != expectedIdx)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"Non-contiguous protocol_index: expected {expectedIdx}, got {f.ProtocolIndex}.");

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState);
        if (f.Role == "Tool")
        {
            if (string.IsNullOrWhiteSpace(f.ToolCallId))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       "Tool protocol message requires non-empty ToolCallId.");

            if (openTail.OpenGroupRunId is null ||
                !string.Equals(openTail.OpenGroupRunId, f.RunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message in run '{f.RunId}' cannot pair across runs (open group run='{openTail.OpenGroupRunId ?? "(none)"}').");

            if (!openTail.OpenDeclaredCallIds.Contains(f.ToolCallId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message references undeclared or already closed call_id '{f.ToolCallId}'.");

            if (openTail.AnsweredCallIds.Contains(f.ToolCallId))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Duplicate Tool protocol message for call_id '{f.ToolCallId}' in the open tool group.");

            if (f.ToolInvocationId is not null &&
                openTail.CallIdToInvocationId.TryGetValue(f.ToolCallId, out var declaredInvId) &&
                !string.Equals(declaredInvId, f.ToolInvocationId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Tool protocol message invocation '{f.ToolInvocationId}' does not match open group invocation '{declaredInvId}' for call_id '{f.ToolCallId}'.");
        }

        else if (openTail.RemainingOpenCallIds.Count > 0)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Cannot append '{f.Role}' protocol message while {openTail.RemainingOpenCallIds.Count} declared tool call(s) remain unpaired.");
        }

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "protocol_message");

        {
            var msgCmd = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO protocol_message (
                        session_id, message_id, protocol_index, run_id, role, tool_call_id, tool_name, image_input_id,
                        created_commit_pos, created_event_index, event_id
                    ) VALUES ($sid, $mid, $pidx, $rid, $role, $tcid, $tname, $iid, $pos, $eidx, $eid);
                    """, "$sid", "$mid", "$pidx", "$rid", "$role", "$tcid", "$tname", "$iid", "$pos", "$eidx", "$eid");
            msgCmd[0] = sessionId;
            msgCmd[1] = f.MessageId;
            msgCmd[2] = f.ProtocolIndex;
            msgCmd[3] = (object?)f.RunId ?? DBNull.Value;
            msgCmd[4] = f.Role;
            msgCmd[5] = (object?)f.ToolCallId ?? DBNull.Value;
            msgCmd[6] = (object?)f.ToolName ?? DBNull.Value;
            msgCmd[7] = (object?)f.ImageInputId ?? DBNull.Value;
            msgCmd[8] = pos;
            msgCmd[9] = evIdx;
            msgCmd[10] = f.EventId;
            msgCmd.ExecuteNonQuery();
        }

        var nextPartIndex = 0;
        SessionContentBlobRef? textBlob = null;
        SessionContentBlobRef? visibleReasoningBlob = null;
        List<SessionContentBlobRef>? textItemBlobs = null;

        if (f.Role == "Assistant" && f.TextItems is { Count: > 0 } textItems)
        {
            textItemBlobs = new List<SessionContentBlobRef>(textItems.Count);
            var concat = string.Concat(textItems.Select(item => item.Text));
            if (f.TextContent is not null && !string.Equals(concat, f.TextContent, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Assistant message '{f.MessageId}' TextItems concatenation does not match aggregate TextContent.");

            for (var i = 0; i < textItems.Count; i++)
            {
                var item = textItems[i];
                if (item.ProtocolMessageId is not null && string.IsNullOrWhiteSpace(item.ProtocolMessageId))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"Assistant text item {i} in message '{f.MessageId}' has whitespace ProtocolMessageId.");

                var owner = $"msg:{f.MessageId}:part:{nextPartIndex}";
                var itemBlob = SessionContentBlobStore.PutOrShare(
                    connection, tx, sessionId, SessionContentSourceScope.AssistantText, owner,
                    item.Text, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;
                textItemBlobs.Add(itemBlob);
                if (i == 0) textBlob = itemBlob;

                var partCmd = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO protocol_message_part (
                        session_id, message_id, part_index, part_kind, content_id, protocol_item_id, phase
                    ) VALUES ($sid, $mid, $pidx, 'assistant_text_item', $cid, $piid, $phase);
                    """, "$sid", "$mid", "$pidx", "$cid", "$piid", "$phase");
                partCmd[0] = sessionId;
                partCmd[1] = f.MessageId;
                partCmd[2] = nextPartIndex++;
                partCmd[3] = itemBlob.ContentId;
                partCmd[4] = (object?)item.ProtocolMessageId ?? DBNull.Value;
                partCmd[5] = (object?)item.Phase ?? DBNull.Value;
                partCmd.ExecuteNonQuery();
            }
        }
        else if (f.TextContent is not null)
        {
            var scope = f.Role switch
            {
                "User"      => SessionContentSourceScope.UserInput,
                "Assistant" => SessionContentSourceScope.AssistantText,
                "Tool"      => SessionContentSourceScope.ToolProtocolResult,
                _           => SessionContentSourceScope.ProjectInstructions
            };
            var owner = $"msg:{f.MessageId}:part:0";
            textBlob = SessionContentBlobStore.PutOrShare(connection, tx, sessionId, scope, owner, f.TextContent, writtenUtcMs, tombstoneVerifiedInTransaction : true);

            var partCmd = SessionContentCommandCache.Rent(connection, tx, """
                INSERT INTO protocol_message_part (session_id, message_id, part_index, part_kind, content_id)
                VALUES ($sid, $mid, $pidx, 'text', $cid);
                """, "$sid", "$mid", "$pidx", "$cid");
            partCmd[0] = sessionId;
            partCmd[1] = f.MessageId;
            partCmd[2] = nextPartIndex++;
            partCmd[3] = textBlob!.Value.ContentId;
            partCmd.ExecuteNonQuery();
        }

        if (f.Role == "Assistant" && f.ReasoningParts is { Count: > 0 } reasoningParts)
        {
            for (var r = 0; r < reasoningParts.Count; r++)
            {
                var entry = reasoningParts[r];
                var groupTag = $"r:{r}";
                if (entry.Text is not null)
                {
                    var rOwner = $"msg:{f.MessageId}:r:{r}";
                    var rBlob = SessionContentBlobStore.PutOrShare(
                        connection, tx, sessionId, SessionContentSourceScope.AssistantReasoning, rOwner,
                        entry.Text, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;
                    // 原始协议 reasoning parts 原样保留，仅以非空白文本作为可见思考入口。
                    if (!string.IsNullOrWhiteSpace(entry.Text)) visibleReasoningBlob ??= rBlob;

                    var rCmd = SessionContentCommandCache.Rent(connection, tx, """
                        INSERT INTO protocol_message_part (
                            session_id, message_id, part_index, part_kind, content_id, protocol_item_id, phase
                        ) VALUES ($sid, $mid, $pidx, 'reasoning', $cid, $piid, $phase);
                        """, "$sid", "$mid", "$pidx", "$cid", "$piid", "$phase");
                    rCmd[0] = sessionId;
                    rCmd[1] = f.MessageId;
                    rCmd[2] = nextPartIndex++;
                    rCmd[3] = rBlob.ContentId;
                    rCmd[4] = (object?)entry.ItemId ?? DBNull.Value;
                    rCmd[5] = groupTag;
                    rCmd.ExecuteNonQuery();
                }

                if (entry.ProtectedData is not null || entry.ItemId is not null)
                {
                    var expectedOpaqueSha = PersistedReasoning.ComputeOpaqueHash(entry.ProtectedData, entry.ItemId).ToLowerInvariant();
                    if (!string.IsNullOrEmpty(entry.OpaqueSha256) &&
                        !string.Equals(entry.OpaqueSha256, expectedOpaqueSha, StringComparison.OrdinalIgnoreCase))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.DataCorruption,
                            $"Opaque reasoning SHA-256 mismatch on message '{f.MessageId}' reasoning index {r}.");

                    var oOwner = $"msg:{f.MessageId}:o:{r}";
                    var oBlob = SessionContentBlobStore.PutOrShare(
                        connection, tx, sessionId, SessionContentSourceScope.ProtocolOpaque, oOwner,
                        entry.ProtectedData ?? string.Empty, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;

                    // protocol_opaque 严禁进入 timeline_entry，仅写入 protocol_message_part 供严格协议恢复。
                    var oCmd = SessionContentCommandCache.Rent(connection, tx, """
                        INSERT INTO protocol_message_part (
                            session_id, message_id, part_index, part_kind, content_id, protocol_item_id, phase, opaque_sha256
                        ) VALUES ($sid, $mid, $pidx, 'opaque_reasoning', $cid, $piid, $phase, $osha);
                        """, "$sid", "$mid", "$pidx", "$cid", "$piid", "$phase", "$osha");
                    oCmd[0] = sessionId;
                    oCmd[1] = f.MessageId;
                    oCmd[2] = nextPartIndex++;
                    oCmd[3] = oBlob.ContentId;
                    oCmd[4] = (object?)entry.ItemId ?? DBNull.Value;
                    oCmd[5] = entry.ProtectedData is null ? $"{groupTag}:null" : groupTag;
                    oCmd[6] = expectedOpaqueSha;
                    oCmd.ExecuteNonQuery();
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(f.VisibleReasoningText))
        {
            var owner = $"msg:{f.MessageId}:r:visible";
            visibleReasoningBlob = SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, SessionContentSourceScope.AssistantReasoning, owner,
                f.VisibleReasoningText, writtenUtcMs, tombstoneVerifiedInTransaction : true);
        }

        txState.NextProtocolIndex = f.ProtocolIndex + 1;
        openTail.ActiveTailMessageCount++;
        if (f.Role == "Tool" && f.ToolCallId is not null)
        {
            openTail.AnsweredCallIds.Add(f.ToolCallId);
            openTail.RemainingOpenCallIds.Remove(f.ToolCallId);
        }

        var hasDeclaredTools = f.Role == "Assistant" &&
                               ((f.DeclaredTools is { Count: > 0 }) || (f.DeclaredToolCallIds is { Count: > 0 }));
        if (hasDeclaredTools)
        {
            openTail.OpenGroupRunId = f.RunId;
            var seenDecl = new HashSet<string>(StringComparer.Ordinal);
            if (f.DeclaredTools is { Count: > 0 })
            {
                foreach (var decl in f.DeclaredTools)
                {
                    if (string.IsNullOrWhiteSpace(decl.InvocationId) ||
                        string.IsNullOrWhiteSpace(decl.CallId) ||
                        !seenDecl.Add(decl.CallId))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Duplicate or invalid declared tool ({decl.InvocationId}, {decl.CallId}) in Assistant message '{f.MessageId}'.");

                    // 优先命中事务内工具缓存，未命中时走 (session_id, run_id, invocation_id) 主键 O(log N) 点查并核验 call_id 一致。
                    var toolName = LookupToolCallByPrimaryKey(connection, tx, sessionId, f.RunId!, decl.InvocationId, decl.CallId, txState);
                    InsertToolDeclarationPart(connection, tx, sessionId, f.MessageId, nextPartIndex++,
                                              f.RunId!, decl.InvocationId, decl.CallId, toolName);
                    openTail.OpenDeclaredCallIds.Add(decl.CallId);
                    openTail.CallIdToInvocationId[decl.CallId] = decl.InvocationId;
                    if (!openTail.AnsweredCallIds.Contains(decl.CallId))
                        openTail.RemainingOpenCallIds.Add(decl.CallId);
                }
            }
            else
            {
                foreach (var callId in f.DeclaredToolCallIds!)
                {
                    if (string.IsNullOrWhiteSpace(callId) || !seenDecl.Add(callId))
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Duplicate or empty declared tool call_id '{callId}' in Assistant message '{f.MessageId}'.");

                    var (invId, toolName) = LookupUniqueToolCallByCallId(connection, tx, sessionId, f.RunId!, callId);
                    InsertToolDeclarationPart(connection, tx, sessionId, f.MessageId, nextPartIndex++,
                                              f.RunId!, invId, callId, toolName);
                    openTail.OpenDeclaredCallIds.Add(callId);
                    openTail.CallIdToInvocationId[callId] = invId;
                    if (!openTail.AnsweredCallIds.Contains(callId))
                        openTail.RemainingOpenCallIds.Add(callId);
                }
            }
        }

        if (f.DisplayEntryId is not null && f.TurnIdForTimeline is not null && f.TimelineEntryKind is not null)
        {
            // timeline_entry 的 first_event_index 使用独立单调游标，严禁递增 batch_event_slot 的 nextEventIndex。
            var primaryTlEvIdx = reserveAssistant ? 0 : Math.Max(nextTimelineEventIndex, evIdx);
            nextTimelineEventIndex = primaryTlEvIdx + 1;

            using var tlCmd = connection.CreateCommand();
            tlCmd.Transaction = tx;
            tlCmd.CommandText = """
                INSERT INTO timeline_entry (
                    session_id, display_entry_id, first_commit_position, first_event_index,
                    last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                    entry_kind, primary_content_id, reasoning_content_id, image_input_id
                ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, NULL, $kind, $cid, $rcid, $iid);
                """;
            tlCmd.Parameters.AddWithValue("$sid", sessionId);
            tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
            tlCmd.Parameters.AddWithValue("$pos", pos);
            tlCmd.Parameters.AddWithValue("$eidx", primaryTlEvIdx);
            tlCmd.Parameters.AddWithValue("$tid", f.TurnIdForTimeline);
            tlCmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
            tlCmd.Parameters.AddWithValue("$kind", f.TimelineEntryKind);
            tlCmd.Parameters.AddWithValue("$cid", (object?)textBlob?.ContentId ?? DBNull.Value);
            tlCmd.Parameters.AddWithValue("$rcid", (object?)visibleReasoningBlob?.ContentId ?? DBNull.Value);
            tlCmd.Parameters.AddWithValue("$iid", (object?)f.ImageInputId ?? DBNull.Value);
            tlCmd.ExecuteNonQuery();

            if (f.AdditionalDisplayEntries is { Count: > 0 } additionalEntries)
            {
                foreach (var entry in additionalEntries)
                {
                    if (textItemBlobs is null || entry.TextItemIndex < 0 || entry.TextItemIndex >= textItemBlobs.Count)
                        throw new SessionContentStoreException(
                            SessionContentErrorCategory.IdentityOrOwnershipConflict,
                            $"Additional display entry '{entry.DisplayEntryId}' references invalid TextItemIndex {entry.TextItemIndex} on message '{f.MessageId}'.");

                    var extraEvIdx = nextTimelineEventIndex++;
                    using var extraCmd = connection.CreateCommand();
                    extraCmd.Transaction = tx;
                    extraCmd.CommandText = """
                        INSERT INTO timeline_entry (
                            session_id, display_entry_id, first_commit_position, first_event_index,
                            last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                            entry_kind, primary_content_id, reasoning_content_id, image_input_id
                        ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, NULL, $kind, $cid, NULL, NULL);
                        """;
                    extraCmd.Parameters.AddWithValue("$sid", sessionId);
                    extraCmd.Parameters.AddWithValue("$did", entry.DisplayEntryId);
                    extraCmd.Parameters.AddWithValue("$pos", pos);
                    extraCmd.Parameters.AddWithValue("$eidx", extraEvIdx);
                    extraCmd.Parameters.AddWithValue("$tid", f.TurnIdForTimeline);
                    extraCmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
                    extraCmd.Parameters.AddWithValue("$kind", entry.TimelineEntryKind);
                    extraCmd.Parameters.AddWithValue("$cid", textItemBlobs[entry.TextItemIndex].ContentId);
                    extraCmd.ExecuteNonQuery();
                }
            }
        }

        if (f.AdvanceCompleteBoundary)
        {
            if (hasDeclaredTools)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    "Cannot advance CompleteProtocolBoundary on an Assistant message with unpaired tool calls.");

            VerifyAndOptionallyAdvanceCompleteBoundary(connection, tx, sessionId, f.ProtocolIndex + 1,
                                                       requireAllRunToolsSettled : true, activeRunUnsettledCount, ref sessionState, gateCache, txState);
        }
    }

    private static void ApplyFinishRun(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, FinishRunFact f, ref SessionRowState sessionState, InTransactionWriteState txState)
    {
        RequireActiveRunBelongsToTurn(connection, tx, sessionId, f.TurnId, f.RunId, sessionState, txState);
        if (string.IsNullOrWhiteSpace(f.Status))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Run finish Status cannot be empty.");

        using (var upd = connection.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE session_run
                SET status = $status, error_redacted = $err, final_message_id = $fmid,
                    steps = $steps, tool_executions = $tools,
                    finished_commit_pos = $pos, finished_utc = $utc
                WHERE session_id = $sid AND run_id = $rid AND status IS NULL AND is_detached_by_recovery = 0;
                """;
            upd.Parameters.AddWithValue("$status", f.Status);
            upd.Parameters.AddWithValue("$err", (object?)f.ErrorRedacted ?? DBNull.Value);
            upd.Parameters.AddWithValue("$fmid", (object?)f.FinalMessageId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$steps", f.Steps);
            upd.Parameters.AddWithValue("$tools", f.ToolExecutions);
            upd.Parameters.AddWithValue("$pos", pos);
            upd.Parameters.AddWithValue("$utc", writtenUtcMs);
            upd.Parameters.AddWithValue("$sid", sessionId);
            upd.Parameters.AddWithValue("$rid", f.RunId);
            if (upd.ExecuteNonQuery() != 1)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Run '{f.RunId}' is already finished or detached and cannot be finished again.");
        }

        SetActiveRunId(connection, tx, sessionId, activeRunId : null, ref sessionState);
        txState.VerifiedActiveRun = null;

        if (f.CompletionAuditEventId is not null)
        {
            var evIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx,
                                                          f.CompletionAuditEventId, "session_control_event");
            InsertControlEvent(connection, tx, sessionId, pos, evIdx, f.CompletionAuditEventId, "audit",
                               BuildRunFinishedAuditJson(f));
        }
    }

    private static void ApplyRecoverSession(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecoverSessionFact f, ref SessionRowState sessionState, SessionGateCache gateCache,
        InTransactionWriteState txState)
    {
        if (string.IsNullOrWhiteSpace(f.Reason))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "Recovery reason cannot be empty.");

        if (string.IsNullOrWhiteSpace(f.PreviousRunId) || !RunExists(connection, tx, sessionId, f.PreviousRunId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery PreviousRunId '{f.PreviousRunId}' does not exist in session '{sessionId}'.");

        if (f.RewoundToProtocolBoundary != sessionState.CompleteProtocolBoundary)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery boundary mismatch: expected verified CompleteProtocolBoundary {sessionState.CompleteProtocolBoundary}, got {f.RewoundToProtocolBoundary}.");

        // 同批在恢复之前新写的协议消息（created_commit_pos == pos 且 protocol_index >= RewoundToProtocolBoundary）
        // 不会被 created_commit_pos < pos 的恢复窗口回退，拒绝这种歧义组合。
        using (var sameBatchTailCmd = connection.CreateCommand())
        {
            sameBatchTailCmd.Transaction = tx;
            sameBatchTailCmd.CommandText = """
                SELECT 1 FROM protocol_message
                WHERE session_id = $sid
                  AND created_commit_pos = $pos
                  AND protocol_index >= $bound
                LIMIT 1;
                """;
            sameBatchTailCmd.Parameters.AddWithValue("$sid", sessionId);
            sameBatchTailCmd.Parameters.AddWithValue("$pos", pos);
            sameBatchTailCmd.Parameters.AddWithValue("$bound", f.RewoundToProtocolBoundary);
            if (sameBatchTailCmd.ExecuteScalar() is not null)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Cannot combine RecoverSession with protocol message(s) written at or after boundary {f.RewoundToProtocolBoundary} in the same batch (commit position {pos}).");
        }

        var openTail = InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState);
        if (sessionState.ActiveRunId is not null)
        {
            if (!string.Equals(sessionState.ActiveRunId, f.PreviousRunId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Recovery PreviousRunId '{f.PreviousRunId}' does not match active run '{sessionState.ActiveRunId}'.");

            // 脱离悬空活动 Run 但绝不补造 status 终态。
            using var detachCmd = connection.CreateCommand();
            detachCmd.Transaction = tx;
            detachCmd.CommandText = """
                UPDATE session_run
                SET is_detached_by_recovery = 1
                WHERE session_id = $sid AND run_id = $rid AND status IS NULL;
                """;
            detachCmd.Parameters.AddWithValue("$sid", sessionId);
            detachCmd.Parameters.AddWithValue("$rid", f.PreviousRunId);
            detachCmd.ExecuteNonQuery();

            SetActiveRunId(connection, tx, sessionId, activeRunId : null, ref sessionState);
            txState.VerifiedActiveRun = null;
        }

        else if (openTail.ActiveTailMessageCount == 0)
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Session '{sessionId}' has no dangling active run and no unpaired protocol tail to recover.");
        }

        else if (openTail.OpenGroupRunId is not null &&
                 !string.Equals(openTail.OpenGroupRunId, f.PreviousRunId, StringComparison.Ordinal))
        {
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Recovery PreviousRunId '{f.PreviousRunId}' does not match unpaired tail run '{openTail.OpenGroupRunId}'.");
        }

        // 不物理删除 protocol_message，以完整保留 batch_event_slot 1:1 不可变事实与历史 CommitId 幂等重放；
        // 通过 session.recovered 控制事件将 created_commit_pos < pos 且 protocol_index >= rewoundBoundary 的尾部逻辑回退。
        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "session_control_event");
        InsertControlEvent(connection, tx, sessionId, pos, evIdx, f.EventId, "audit",
                           BuildSimpleJson("event", "session.recovered", "previousRunId", f.PreviousRunId,
                                           "rewoundBoundary", f.RewoundToProtocolBoundary.ToString(CultureInfo.InvariantCulture),
                                           "reason", f.Reason));
        gateCache.RecoveryWindows?.Add((pos, f.RewoundToProtocolBoundary));
        txState.OpenTail = null;
    }

    private static void ApplyAcknowledgeInspection(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        AcknowledgeInspectionFact f, ref SessionRowState sessionState)
    {
        if (string.IsNullOrWhiteSpace(f.AcknowledgementId))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "AcknowledgementId cannot be empty.");

        if (f.AcknowledgedThroughCommitPosition < 1 || f.AcknowledgedThroughCommitPosition >= pos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid AcknowledgedThroughCommitPosition {f.AcknowledgedThroughCommitPosition} for commit position {pos}.");

        if (f.AcknowledgedThroughCommitPosition < sessionState.AcknowledgedThroughCommitPosition)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Inspection acknowledgement position cannot move backward ({f.AcknowledgedThroughCommitPosition} < {sessionState.AcknowledgedThroughCommitPosition}).");

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "inspection_acknowledgement");

        {
            var ins = SessionContentCommandCache.Rent(connection, tx, """
                    INSERT INTO inspection_acknowledgement (
                        session_id, acknowledgement_id, commit_position, event_index, event_id,
                        acknowledged_through_commit_position, acknowledged_utc
                    ) VALUES ($sid, $aid, $pos, $eidx, $eid, $through, $utc);
                    """, "$sid", "$aid", "$pos", "$eidx", "$eid", "$through", "$utc");
            ins[0] = sessionId;
            ins[1] = f.AcknowledgementId;
            ins[2] = pos;
            ins[3] = evIdx;
            ins[4] = f.EventId;
            ins[5] = f.AcknowledgedThroughCommitPosition;
            ins[6] = f.AcknowledgedUtcMs;
            ins.ExecuteNonQuery();
        }

        {
            var upd = SessionContentCommandCache.Rent(connection, tx, """
                    UPDATE session
                    SET acknowledged_through_commit_position = $through
                    WHERE session_id = $sid;
                    """, "$through", "$sid");
            upd[0] = f.AcknowledgedThroughCommitPosition;
            upd[1] = sessionId;
            upd.ExecuteNonQuery();
        }

        sessionState = sessionState with { AcknowledgedThroughCommitPosition = f.AcknowledgedThroughCommitPosition };
    }

    private static void ApplyHostMcpObservation(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecordHostMcpImageObservationFact f, SessionGateCache gateCache)
    {
        var evIdx = nextEventIndex++;
        InsertMcpObservationControlEvent(connection, tx, sessionId, pos, evIdx, f.EventId,
                                         f.RunId, invocationId : null, f.Observation, gateCache);
    }

    private static void ApplyControlEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecordControlEventFact f)
    {
        if (string.IsNullOrWhiteSpace(f.EventKind) || string.IsNullOrWhiteSpace(f.PayloadJson) ||
            string.IsNullOrWhiteSpace(f.EventId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Control event requires non-empty EventKind, PayloadJson, and EventId.");

        if (string.Equals(f.EventKind, "image-observation", StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Image observations must be persisted via dedicated MCP observation facts to enforce state-machine invariants.");

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "session_control_event");
        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            INSERT INTO session_control_event (
                session_id, commit_position, event_index, event_id, event_kind, revision, payload_json
            ) VALUES ($sid, $pos, $eidx, $eid, $kind, $rev, $payload);
            """, "$sid", "$pos", "$eidx", "$eid", "$kind", "$rev", "$payload");
        cmd[0] = sessionId;
        cmd[1] = pos;
        cmd[2] = evIdx;
        cmd[3] = f.EventId;
        cmd[4] = f.EventKind;
        cmd[5] = (object?)f.Revision ?? DBNull.Value;
        cmd[6] = f.PayloadJson;
        cmd.ExecuteNonQuery();

        if (string.Equals(f.EventKind, "session-title", StringComparison.Ordinal))
            UpdateSessionTitleProjection(connection, tx, sessionId, f.PayloadJson);
    }

    private static void UpdateSessionTitleProjection(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string payloadJson)
    {
        using var doc = JsonDocument.Parse(payloadJson);
        var root = doc.RootElement;
        var incomingName = root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString()
            : null;
        var incomingPending = !root.TryGetProperty("pending", out var pendEl) ||
                              (pendEl.ValueKind is JsonValueKind.True or JsonValueKind.False && pendEl.GetBoolean());

        // 契约 §6.1 #20：最后一条非空名称胜出；pending 标记不清除已保存非空名称。
        string? existingName = null;
        using (var sel = connection.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT title FROM session WHERE session_id = $sid;";
            sel.Parameters.AddWithValue("$sid", sessionId);
            existingName = sel.ExecuteScalar() as string;
        }

        var effectiveName = !string.IsNullOrWhiteSpace(incomingName) ? incomingName : existingName;
        var effectivePending = string.IsNullOrWhiteSpace(effectiveName) && incomingPending;

        using var upd = connection.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = "UPDATE session SET title = $title, title_pending_generation = $pend WHERE session_id = $sid;";
        upd.Parameters.AddWithValue("$title", (object?)effectiveName ?? DBNull.Value);
        upd.Parameters.AddWithValue("$pend", effectivePending ? 1 : 0);
        upd.Parameters.AddWithValue("$sid", sessionId);
        upd.ExecuteNonQuery();
    }

    private static void ApplyRecordImageInput(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, long writtenUtcMs,
        SessionContentImageInputFact img)
    {
        if (img.Attachments is null || img.Attachments.Count == 0)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Image input '{img.InputId}' must contain at least one attachment.");

        using (var inputCmd = connection.CreateCommand())
        {
            inputCmd.Transaction = tx;
            inputCmd.CommandText = """
                INSERT INTO session_image_input (session_id, input_id, model_epoch, created_commit_pos, created_utc)
                VALUES ($sid, $iid, $epoch, $pos, $utc);
                """;
            inputCmd.Parameters.AddWithValue("$sid", sessionId);
            inputCmd.Parameters.AddWithValue("$iid", img.InputId);
            inputCmd.Parameters.AddWithValue("$epoch", img.ModelEpoch);
            inputCmd.Parameters.AddWithValue("$pos", pos);
            inputCmd.Parameters.AddWithValue("$utc", writtenUtcMs);
            inputCmd.ExecuteNonQuery();
        }

        foreach (var att in img.Attachments)
        {
            // 一份原件可被同一会话的多个输入引用，物理行仍归首次登记的输入。
            using var existing = connection.CreateCommand();
            existing.Transaction = tx;
            existing.CommandText = """
                SELECT input_id, relative_path, mime_type, byte_length, sha256, state
                FROM session_attachment WHERE session_id = $sid AND attachment_id = $aid
                """;
            existing.Parameters.AddWithValue("$sid", sessionId);
            existing.Parameters.AddWithValue("$aid", att.AttachmentId);
            using (var row = existing.ExecuteReader())
            {
                if (row.Read())
                {
                    if (row.GetString(0) == img.InputId || row.GetString(1) != att.RelativePath ||
                        row.GetString(2) != att.MimeType || row.GetInt32(3) != att.ByteLength ||
                        row.GetString(4) != att.Sha256.ToLowerInvariant() || row.GetString(5) != "active")
                        throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                               $"Conflicting attachment '{att.AttachmentId}'.");
                    continue;
                }
            }

            using var attCmd = connection.CreateCommand();
            attCmd.Transaction = tx;
            attCmd.CommandText = """
                INSERT INTO session_attachment (
                    session_id, input_id, attachment_id, relative_path, mime_type, byte_length, sha256, state, created_utc
                ) VALUES ($sid, $iid, $aid, $rel, $mime, $len, $sha, 'active', $utc);
                """;
            attCmd.Parameters.AddWithValue("$sid", sessionId);
            attCmd.Parameters.AddWithValue("$iid", img.InputId);
            attCmd.Parameters.AddWithValue("$aid", att.AttachmentId);
            attCmd.Parameters.AddWithValue("$rel", att.RelativePath);
            attCmd.Parameters.AddWithValue("$mime", att.MimeType);
            attCmd.Parameters.AddWithValue("$len", att.ByteLength);
            attCmd.Parameters.AddWithValue("$sha", att.Sha256.ToLowerInvariant());
            attCmd.Parameters.AddWithValue("$utc", writtenUtcMs);
            attCmd.ExecuteNonQuery();
        }

        // 在 content_blob 独立保存 SessionImageInputFact 结构化元数据（Parts/Labels/尺寸），不改变冻结 DDL。
        SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.UserInput, $"imgmeta:{img.InputId}",
            img.MetadataJson, writtenUtcMs, tombstoneVerifiedInTransaction : true);
    }

    private static void ApplyRecordCompactionCheckpoint(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        long writtenUtcMs, RecordCompactionCheckpointFact f, SessionRowState sessionState, SessionGateCache gateCache)
    {
        if (string.IsNullOrWhiteSpace(f.CheckpointId) || string.IsNullOrWhiteSpace(f.EventId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Compaction checkpoint requires non-empty CheckpointId and EventId.");

        if (string.IsNullOrWhiteSpace(f.SummaryText))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Compaction checkpoint SummaryText cannot be empty or whitespace.");

        if (f.FoldStartMessageIndex < 1 || f.FoldEndMessageIndex <= f.FoldStartMessageIndex)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid compaction fold range [{f.FoldStartMessageIndex}, {f.FoldEndMessageIndex}).");

        if (f.ModelSelectionRevision is { } rev)
        {
            using var selCmd = connection.CreateCommand();
            selCmd.Transaction = tx;
            selCmd.CommandText = """
                SELECT 1 FROM session_control_event
                WHERE session_id = $sid AND event_kind = 'model-selection' AND revision = $rev
                LIMIT 1;
                """;
            selCmd.Parameters.AddWithValue("$sid", sessionId);
            selCmd.Parameters.AddWithValue("$rev", rev);
            if (selCmd.ExecuteScalar() is null)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Compaction checkpoint references unknown model_selection_revision {rev}.");
        }

        // 读取完整协议边界内的有效（非回退）协议消息并校验折叠区间不拆分任何工具调用组。
        var recoveryWindows = gateCache.RecoveryWindows ??= ReadRecoveryWindows(connection, tx, sessionId);
        var activeMessages = new List<(string MessageId, int PhysicalIndex, string Role, string? ToolCallId)>();
        using (var msgCmd = connection.CreateCommand())
        {
            msgCmd.Transaction = tx;
            msgCmd.CommandText = """
                SELECT message_id, protocol_index, role, tool_call_id, created_commit_pos
                FROM protocol_message
                WHERE session_id = $sid AND protocol_index < $bound
                ORDER BY protocol_index ASC;
                """;
            msgCmd.Parameters.AddWithValue("$sid", sessionId);
            msgCmd.Parameters.AddWithValue("$bound", sessionState.CompleteProtocolBoundary);
            using var reader = msgCmd.ExecuteReader();
            while (reader.Read())
            {
                var pIdx = reader.GetInt32(1);
                var cPos = reader.GetInt64(4);
                if (IsRewoundByRecovery(cPos, pIdx, recoveryWindows)) continue;
                activeMessages.Add((reader.GetString(0), pIdx, reader.GetString(2),
                                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }
        }

        if (f.FoldEndMessageIndex > activeMessages.Count)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Compaction fold_end {f.FoldEndMessageIndex} exceeds active complete protocol message count {activeMessages.Count}.");

        var declaredByMsg = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var declCmd = connection.CreateCommand())
        {
            declCmd.Transaction = tx;
            declCmd.CommandText = """
                SELECT message_id, tool_call_id
                FROM protocol_message_part
                WHERE session_id = $sid AND part_kind = 'tool_call_declaration' AND tool_call_id IS NOT NULL;
                """;
            declCmd.Parameters.AddWithValue("$sid", sessionId);
            using var reader = declCmd.ExecuteReader();
            while (reader.Read())
            {
                var mid = reader.GetString(0);
                if (!declaredByMsg.TryGetValue(mid, out var list)) declaredByMsg[mid] = list = [];
                list.Add(reader.GetString(1));
            }
        }

        var completeBoundaries = new HashSet<int> { 0 };
        var openCalls = new HashSet<string>(StringComparer.Ordinal);
        var activeByMessageId = new Dictionary<string, (int LogicalIndex, int PhysicalIndex, string Role)>(StringComparer.Ordinal);
        for (var i = 0; i < activeMessages.Count; i++)
        {
            var m = activeMessages[i];
            activeByMessageId[m.MessageId] = (i, m.PhysicalIndex, m.Role);
            if (m.Role == "Assistant" && declaredByMsg.TryGetValue(m.MessageId, out var callIds) && callIds.Count > 0)
            {
                if (openCalls.Count > 0)
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                           "Previous tool group was not closed before next Assistant tool group.");
                foreach (var cid in callIds) openCalls.Add(cid);
            }
            else if (m.Role == "Tool" && m.ToolCallId is not null)
            {
                openCalls.Remove(m.ToolCallId);
            }
            else if (openCalls.Count > 0)
            {
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       "Non-tool message appeared inside an open tool group.");
            }

            if (openCalls.Count == 0) completeBoundaries.Add(i + 1);
        }

        if (!completeBoundaries.Contains(f.FoldStartMessageIndex) || !completeBoundaries.Contains(f.FoldEndMessageIndex))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Compaction fold range [{f.FoldStartMessageIndex}, {f.FoldEndMessageIndex}) splits a tool call group.");

        // 校验每条 retained_span 的来源消息角色、区间边界、偏移范围与截取子串 SHA-256。
        foreach (var span in f.RetainedSpans)
        {
            if (span.OffsetUnit is not ("utf16_code_unit" or "utf8_byte"))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Unsupported retained_span offset_unit '{span.OffsetUnit}'.");
            if (!activeByMessageId.TryGetValue(span.MessageId, out var msgInfo))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Retained span references unknown or rewound message '{span.MessageId}'.");
            if (msgInfo.PhysicalIndex != span.ProtocolIndex)
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Retained span protocol_index {span.ProtocolIndex} does not match message '{span.MessageId}' ({msgInfo.PhysicalIndex}).");
            if (msgInfo.Role != "User")
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Retained span message '{span.MessageId}' has role '{msgInfo.Role}', expected 'User'.");
            if (msgInfo.LogicalIndex < f.FoldStartMessageIndex || msgInfo.LogicalIndex >= f.FoldEndMessageIndex)
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Retained span message '{span.MessageId}' logical index {msgInfo.LogicalIndex} lies outside [{f.FoldStartMessageIndex}, {f.FoldEndMessageIndex}).");

            var sourceText = ReadProtocolMessagePrimaryText(connection, tx, sessionId, span.MessageId);
            var excerpt = ExtractRetainedExcerpt(sourceText, span.OffsetUnit, span.StartOffset, span.EndOffset);
            var actualSha = Convert.ToHexStringLower(SHA256.HashData(StrictUtf8.GetBytes(excerpt)));
            if (!string.Equals(actualSha, span.ExcerptSha256, StringComparison.Ordinal))
                throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                       $"Retained span excerpt SHA-256 mismatch for message '{span.MessageId}'.");
        }

        int nextOrdinal;
        using (var ordCmd = connection.CreateCommand())
        {
            ordCmd.Transaction = tx;
            ordCmd.CommandText = "SELECT COALESCE(MAX(checkpoint_ordinal), 0) + 1 FROM context_checkpoint WHERE session_id = $sid;";
            ordCmd.Parameters.AddWithValue("$sid", sessionId);
            nextOrdinal = Convert.ToInt32(ordCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        // 将先前的 active 检查点推进为 superseded（不修改不可变身份列，也不删除原始消息）。
        using (var supCmd = connection.CreateCommand())
        {
            supCmd.Transaction = tx;
            supCmd.CommandText = """
                UPDATE context_checkpoint
                SET status = 'superseded'
                WHERE session_id = $sid AND status = 'active';
                """;
            supCmd.Parameters.AddWithValue("$sid", sessionId);
            supCmd.ExecuteNonQuery();
        }

        var summaryBlob = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.CompactionSummary,
            $"cp:{f.CheckpointId}", f.SummaryText, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, f.EventId, "context_checkpoint");

        using (var cpCmd = connection.CreateCommand())
        {
            cpCmd.Transaction = tx;
            cpCmd.CommandText = """
                INSERT INTO context_checkpoint (
                    session_id, checkpoint_id, checkpoint_ordinal, fold_start_message_index, fold_end_message_index,
                    model_selection_revision, summary_content_id, status, created_commit_pos, created_event_index, event_id
                ) VALUES ($sid, $cpid, $ord, $fs, $fe, $mrev, $scid, 'active', $pos, $eidx, $eid);
                """;
            cpCmd.Parameters.AddWithValue("$sid", sessionId);
            cpCmd.Parameters.AddWithValue("$cpid", f.CheckpointId);
            cpCmd.Parameters.AddWithValue("$ord", nextOrdinal);
            cpCmd.Parameters.AddWithValue("$fs", f.FoldStartMessageIndex);
            cpCmd.Parameters.AddWithValue("$fe", f.FoldEndMessageIndex);
            cpCmd.Parameters.AddWithValue("$mrev", (object?)f.ModelSelectionRevision ?? DBNull.Value);
            cpCmd.Parameters.AddWithValue("$scid", summaryBlob.ContentId);
            cpCmd.Parameters.AddWithValue("$pos", pos);
            cpCmd.Parameters.AddWithValue("$eidx", evIdx);
            cpCmd.Parameters.AddWithValue("$eid", f.EventId);
            cpCmd.ExecuteNonQuery();
        }

        for (var i = 0; i < f.RetainedSpans.Count; i++)
        {
            var span = f.RetainedSpans[i];
            using var spanCmd = connection.CreateCommand();
            spanCmd.Transaction = tx;
            spanCmd.CommandText = """
                INSERT INTO context_checkpoint_retained_span (
                    session_id, checkpoint_id, span_index, message_id, protocol_index,
                    offset_unit, start_offset, end_offset, excerpt_sha256
                ) VALUES ($sid, $cpid, $sidx, $mid, $pidx, $unit, $so, $eo, $sha);
                """;
            spanCmd.Parameters.AddWithValue("$sid", sessionId);
            spanCmd.Parameters.AddWithValue("$cpid", f.CheckpointId);
            spanCmd.Parameters.AddWithValue("$sidx", i);
            spanCmd.Parameters.AddWithValue("$mid", span.MessageId);
            spanCmd.Parameters.AddWithValue("$pidx", span.ProtocolIndex);
            spanCmd.Parameters.AddWithValue("$unit", span.OffsetUnit);
            spanCmd.Parameters.AddWithValue("$so", span.StartOffset);
            spanCmd.Parameters.AddWithValue("$eo", span.EndOffset);
            spanCmd.Parameters.AddWithValue("$sha", span.ExcerptSha256);
            spanCmd.ExecuteNonQuery();
        }

        if (f.AuditEventId is not null)
        {
            var auditIdx = nextEventIndex++;
            SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, auditIdx,
                                                          f.AuditEventId, "session_control_event");
            InsertControlEvent(connection, tx, sessionId, pos, auditIdx, f.AuditEventId, "audit",
                               BuildSimpleJson("event", "context.compacted",
                                               "checkpointId", f.CheckpointId,
                                               "beforeTokens", (f.BeforeTokens ?? 0).ToString(CultureInfo.InvariantCulture),
                                               "afterTokens", (f.AfterTokens ?? 0).ToString(CultureInfo.InvariantCulture)));
        }
    }

    internal static string ExtractRetainedExcerpt(string sourceText, string offsetUnit, int startOffset, int endOffset)
    {
        if (startOffset < 0 || endOffset < startOffset)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Invalid retained span offsets [{startOffset}, {endOffset}).");
        if (offsetUnit == "utf16_code_unit")
        {
            if (endOffset > sourceText.Length)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Retained span UTF-16 end_offset {endOffset} exceeds source length {sourceText.Length}.");
            return sourceText[startOffset..endOffset];
        }

        if (offsetUnit == "utf8_byte")
        {
            var bytes = StrictUtf8.GetBytes(sourceText);
            if (endOffset > bytes.Length)
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                       $"Retained span UTF-8 end_offset {endOffset} exceeds source byte length {bytes.Length}.");
            return StrictUtf8.GetString(bytes.AsSpan(startOffset, endOffset - startOffset));
        }

        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                               $"Unsupported retained span offset_unit '{offsetUnit}'.");
    }

    private static string ReadProtocolMessagePrimaryText(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string messageId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT b.body_text, b.byte_length, b.sha256
            FROM protocol_message_part p
            JOIN content_blob b ON b.session_id = p.session_id AND b.content_id = p.content_id
            WHERE p.session_id = $sid AND p.message_id = $mid AND p.part_kind = 'text' AND p.part_index = 0;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$mid", messageId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Missing primary text blob for protocol message '{messageId}'.");
        var body = reader.GetString(0);
        var len  = reader.GetInt64(1);
        var sha  = reader.GetString(2);
        var utf8 = StrictUtf8.GetBytes(body);
        if (utf8.Length != len || !string.Equals(Convert.ToHexStringLower(SHA256.HashData(utf8)), sha, StringComparison.Ordinal))
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                                                   $"Content blob integrity check failed for protocol message '{messageId}'.");
        return body;
    }

    private static void ApplyRecordModelRequest(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, ref int nextEventIndex,
        RecordModelRequestFact f)
    {
        if (string.IsNullOrWhiteSpace(f.RequestId) || string.IsNullOrWhiteSpace(f.ModelId) ||
            string.IsNullOrWhiteSpace(f.AuditEventId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                "Model request requires non-empty RequestId, ModelId, and AuditEventId.");

        using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO model_request (
                    session_id, request_id, run_id, request_kind, model_id, protocol, outcome,
                    started_utc, ended_utc, raw_input_tokens, raw_cached_input_tokens,
                    raw_output_tokens, raw_reasoning_tokens, usage_trust_level, estimated_budget_tokens
                ) VALUES (
                    $sid, $reqid, $rid, $kind, $model, $proto, $outcome,
                    $sutc, $eutc, $rin, $rcached, $rout, $rreas, $trust, $est
                );
                """;
            cmd.Parameters.AddWithValue("$sid", sessionId);
            cmd.Parameters.AddWithValue("$reqid", f.RequestId);
            cmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$kind", f.RequestKind);
            cmd.Parameters.AddWithValue("$model", f.ModelId);
            cmd.Parameters.AddWithValue("$proto", f.Protocol);
            cmd.Parameters.AddWithValue("$outcome", f.Outcome);
            cmd.Parameters.AddWithValue("$sutc", f.StartedUtcMs);
            cmd.Parameters.AddWithValue("$eutc", f.EndedUtcMs);
            cmd.Parameters.AddWithValue("$rin", (object?)f.RawInputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rcached", (object?)f.RawCachedInputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rout", (object?)f.RawOutputTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rreas", (object?)f.RawReasoningTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$trust", f.UsageTrustLevel);
            cmd.Parameters.AddWithValue("$est", (object?)f.EstimatedBudgetTokens ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        var evIdx = nextEventIndex++;
        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx,
                                                      f.AuditEventId, "session_control_event");
        var audit = new System.Text.Json.Nodes.JsonObject
        {
            ["event"]           = "model.request",
            ["requestId"]       = f.RequestId,
            ["requestKind"]     = f.RequestKind,
            ["outcome"]         = f.Outcome,
            ["usageTrustLevel"] = f.UsageTrustLevel
        };
        if (f.Progress is not null)
            audit["modelRequest"] = JsonSerializer.SerializeToNode(f.Progress, PersistenceJsonContext.Default.ModelRequestProgress);
        InsertControlEvent(connection, tx, sessionId, pos, evIdx, f.AuditEventId, "audit", audit.ToJsonString());
    }

    private static void InsertMcpObservationControlEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, int evIdx, string eventId,
        string? runId, string? invocationId, SessionContentMcpImageObservationFact obs, SessionGateCache gateCache)
    {
        if (string.IsNullOrWhiteSpace(obs.ObservationId) || string.IsNullOrWhiteSpace(obs.Key) || string.IsNullOrWhiteSpace(obs.State))
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   "MCP image observation requires non-empty ObservationId, Key, and State.");

        if (obs.State is not ("Unread" or "Unknown" or "Completed" or "Partial" or "Failed" or "NotDispatched" or "Rejected"))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid MCP image observation state '{obs.State}'; expected 'Unread', 'Unknown', 'Completed', 'Partial', 'Failed', 'NotDispatched', or 'Rejected'.");

        if (obs.OutputText is not null && obs.OutputText.Length > MaxMcpObservationOutputLength)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.BudgetExceeded,
                $"MCP image observation OutputText length ({obs.OutputText.Length}) exceeds maximum {MaxMcpObservationOutputLength}.");

        // 校验多图引用的结构合法性与首图字段一致性（兼容合法的 Images == null 单图/旧载荷）。
        if (obs.Images is not null)
        {
            if (obs.Images.Count == 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' cannot specify an empty Images list.");

            for (var i = 0; i < obs.Images.Count; i++)
            {
                var img = obs.Images[i];
                if (img is null ||
                    string.IsNullOrWhiteSpace(img.InputId) ||
                    string.IsNullOrWhiteSpace(img.AttachmentId) ||
                    img.Number < 1 ||
                    string.IsNullOrWhiteSpace(img.Sha256))
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"MCP image observation '{obs.ObservationId}' contains an invalid image reference at index {i}.");
            }

            var first = obs.Images[0];
            if ((obs.InputId is not null && !string.Equals(obs.InputId, first.InputId, StringComparison.Ordinal)) ||
                (obs.AttachmentId is not null && !string.Equals(obs.AttachmentId, first.AttachmentId, StringComparison.Ordinal)) ||
                (obs.Sha256 is not null && !string.Equals(obs.Sha256, first.Sha256, StringComparison.OrdinalIgnoreCase)))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' top-level image fields contradict Images[0].");
        }

        if (runId is not null && !RunExists(connection, tx, sessionId, runId))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"MCP image observation references non-existent run '{runId}'.");

        // 核验同 ObservationId 的身份与多图集合不可变性，以及 Unread/Unknown -> Completed | Partial | Failed | NotDispatched 单向状态机。
        var existing = ReadLatestMcpObservationById(connection, tx, sessionId, obs.ObservationId);
        if (existing is not null)
        {
            if (!string.Equals(existing.Key, obs.Key, StringComparison.Ordinal) ||
                !string.Equals(existing.RunId, runId, StringComparison.Ordinal) ||
                !string.Equals(existing.InvocationId, invocationId, StringComparison.Ordinal) ||
                !string.Equals(existing.InputId, obs.InputId, StringComparison.Ordinal) ||
                !string.Equals(existing.AttachmentId, obs.AttachmentId, StringComparison.Ordinal) ||
                !string.Equals(existing.Sha256, obs.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(existing.ToolCallId, obs.ToolCallId, StringComparison.Ordinal) ||
                !string.Equals(existing.McpInvocationId, obs.McpInvocationId, StringComparison.Ordinal) ||
                !string.Equals(existing.McpMapping, obs.McpMapping, StringComparison.Ordinal) ||
                !string.Equals(existing.Profile, obs.Profile, StringComparison.Ordinal) ||
                !string.Equals(existing.Model, obs.Model, StringComparison.Ordinal) ||
                !string.Equals(existing.Endpoint, obs.Endpoint, StringComparison.Ordinal) ||
                !string.Equals(existing.Protocol, obs.Protocol, StringComparison.Ordinal) ||
                !McpImageReferencesEqual(existing.Images, obs.Images))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' immutable identity or image references cannot be changed across states.");

            if (existing.State is "Completed" or "Partial" or "Failed" or "NotDispatched" or "Rejected")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' is already terminal ('{existing.State}') and cannot transition to '{obs.State}'.");

            if (existing.State == "Unread" && obs.State == "Unread")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' is already 'Unread' and cannot repeat non-terminal transition.");

            if (existing.State == "Unknown" && obs.State is "Unknown" or "Unread")
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"MCP image observation '{obs.ObservationId}' is already 'Unknown' and cannot transition to '{obs.State}'.");
        }

        SessionContentBatchCommitter.ReserveEventSlot(connection, tx, sessionId, pos, evIdx, eventId, "session_control_event");
        var payload = BuildMcpObservationJson(obs, runId, invocationId);
        InsertControlEvent(connection, tx, sessionId, pos, evIdx, eventId, "image-observation", payload);
        if (gateCache.OpenUnknownMcpObservations is not null)
        {
            if (string.Equals(obs.State, "Unknown", StringComparison.Ordinal))
                gateCache.OpenUnknownMcpObservations[obs.ObservationId] = pos;
            else
                gateCache.OpenUnknownMcpObservations.Remove(obs.ObservationId);
        }
    }

    private static bool McpImageReferencesEqual(
        IReadOnlyList<SessionContentMcpImageReferenceFact>? a,
        IReadOnlyList<SessionContentMcpImageReferenceFact>? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].InputId, b[i].InputId, StringComparison.Ordinal) ||
                !string.Equals(a[i].AttachmentId, b[i].AttachmentId, StringComparison.Ordinal) ||
                a[i].Number != b[i].Number ||
                !string.Equals(a[i].Sha256, b[i].Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static void VerifyMcpTerminalMatchesInvocationIntent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId,
        string runId, string invocationId, string observationId)
    {
        var intentObsId = FindMcpIntentObservationIdForInvocation(connection, tx, sessionId, runId, invocationId);
        if (intentObsId is null || !string.Equals(intentObsId, observationId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Terminal MCP observationId '{observationId}' does not match TxA intent observationId '{intentObsId ?? "(none)"}' for ({runId}, {invocationId}).");
    }

    private static void VerifySideEffectDispatchGateInTransaction(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, SessionRowState sessionState,
        SessionGateCache gateCache)
    {
        var authAckPos = ReadAuthoritativeAckPosition(connection, tx, sessionId);
        if (sessionState.AcknowledgedThroughCommitPosition != authAckPos)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption,
                $"Session '{sessionId}' acknowledged_through_commit_position ({sessionState.AcknowledgedThroughCommitPosition}) " +
                $"diverged from authoritative inspection_acknowledgement ({authAckPos}).");

        // 1. 首次进入或外部连接修改数据库（PRAGMA data_version 变化）时，交叉核验权威 tool_call_event 与可变 tool_call 投影。
        if (!gateCache.ToolProjectionVerified)
        {
            VerifyToolCallProjectionsMatchEvents(connection, tx, sessionId);
            gateCache.ToolProjectionVerified = true;
        }

        // 2. 利用部分索引 ix_tool_call_unsettled_unknown 检查是否存在未确认的 UnknownResult 副作用工具。
        using (var unknownCmd = connection.CreateCommand())
        {
            unknownCmd.Transaction = tx;
            unknownCmd.CommandText = """
                SELECT invocation_id FROM tool_call
                WHERE session_id = $sid
                  AND side_effects = 1
                  AND outcome = 'UnknownResult'
                  AND last_outcome_commit_position > $ackPos
                LIMIT 1;
                """;
            unknownCmd.Parameters.AddWithValue("$sid", sessionId);
            unknownCmd.Parameters.AddWithValue("$ackPos", authAckPos);
            if (unknownCmd.ExecuteScalar() is string blockingInv)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Side-effect dispatch blocked: unacknowledged UnknownResult invocation '{blockingInv}' requires inspection.");
        }

        // 3. 检查是否存在未确认的 Unknown 态 MCP 图片观察（仅维护活跃 Unknown 集合，不遍历历史已完成观察）。
        gateCache.OpenUnknownMcpObservations ??= LoadOpenUnknownMcpObservationsMap(connection, tx, sessionId);

        foreach (var (obsId, commitPos) in gateCache.OpenUnknownMcpObservations)
        {
            if (commitPos > authAckPos)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Side-effect dispatch blocked: unacknowledged Unknown MCP image-observation '{obsId}' requires inspection.");
        }
    }

    private static void VerifyToolCallProjectionsMatchEvents(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var authToolEvents = ReadAuthoritativeToolEventSummaries(connection, tx, sessionId);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT run_id, invocation_id, side_effects, outcome, last_outcome_commit_position
            FROM tool_call
            WHERE session_id = $sid;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var runId   = reader.GetString(0);
            var invId   = reader.GetString(1);
            var se      = reader.GetInt32(2) == 1;
            var outcome = reader.GetString(3);
            var lastPos = reader.GetInt64(4);

            if (string.Equals(outcome, "Corrupted", StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Side-effect dispatch blocked: session '{sessionId}' contains a Corrupted tool call '{invId}'.");

            if (!authToolEvents.TryGetValue((runId, invId), out var auth) ||
                !string.Equals(auth.LatestOutcomeAfter, outcome, StringComparison.Ordinal) ||
                lastPos != auth.LatestCommitPosition ||
                (auth.SawPrepared && se != auth.PreparedSideEffects) ||
                (!auth.SawPrepared && se) ||
                (se && string.Equals(outcome, "ConfirmedResult", StringComparison.Ordinal) && !auth.SawIntentCommitted))
            {
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.DataCorruption,
                    $"Side-effect dispatch blocked: tool_call projection for ({runId}, {invId}) diverged from authoritative tool_call_event history.");
            }
        }
    }

    private static Dictionary<string, long> LoadOpenUnknownMcpObservationsMap(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var openUnknown = new Dictionary<string, long>(StringComparer.Ordinal);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT commit_position, payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'image-observation'
            ORDER BY commit_position ASC, event_index ASC;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cPos = reader.GetInt64(0);
            using var doc = JsonDocument.Parse(reader.GetString(1));
            var root = doc.RootElement;
            var obsId = root.GetProperty("observationId").GetString() ?? string.Empty;
            var state = root.GetProperty("state").GetString() ?? string.Empty;
            if (string.Equals(state, "Unknown", StringComparison.Ordinal))
                openUnknown[obsId] = cPos;
            else
                openUnknown.Remove(obsId);
        }

        return openUnknown;
    }

    private static void VerifyAndOptionallyAdvanceCompleteBoundary(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int proposedBoundary,
        bool requireAllRunToolsSettled, int? activeRunUnsettledCount, ref SessionRowState sessionState,
        SessionGateCache gateCache, InTransactionWriteState txState)
    {
        var nextProtoIdx = ReadNextProtocolIndex(connection, tx, sessionId, txState);
        if (proposedBoundary < sessionState.CompleteProtocolBoundary || proposedBoundary > nextProtoIdx)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invalid CompleteProtocolBoundary {proposedBoundary}: must lie within [{sessionState.CompleteProtocolBoundary}, {nextProtoIdx}].");

        if (proposedBoundary > sessionState.CompleteProtocolBoundary)
        {
            var tailAtProposed = proposedBoundary == nextProtoIdx
                ? InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState)
                : InspectOpenProtocolTail(connection, tx, sessionId, sessionState.CompleteProtocolBoundary, gateCache, txState : null,
                                          exclusiveUpperProtocolIndex : proposedBoundary);
            if (tailAtProposed.RemainingOpenCallIds.Count > 0)
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"CompleteProtocolBoundary {proposedBoundary} falls inside an unpaired tool call group ({tailAtProposed.RemainingOpenCallIds.Count} call(s) still open).");

            if (requireAllRunToolsSettled && sessionState.ActiveRunId is not null)
            {
                var unsettled = activeRunUnsettledCount ?? 0;
                if (unsettled > 0)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.IdentityOrOwnershipConflict,
                        $"Cannot advance CompleteProtocolBoundary to {proposedBoundary} while {unsettled} tool invocation(s) in run '{sessionState.ActiveRunId}' are not Settled.");
            }

            UpdateCompleteProtocolBoundary(connection, tx, sessionId, proposedBoundary, ref sessionState, txState);
        }
    }

    private static void InsertControlEvent(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos, int evIdx,
        string eventId, string eventKind, string payloadJson)
    {
        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            INSERT INTO session_control_event (
                session_id, commit_position, event_index, event_id, event_kind, revision, payload_json
            ) VALUES ($sid, $pos, $eidx, $eid, $kind, NULL, $payload);
            """, "$sid", "$pos", "$eidx", "$eid", "$kind", "$payload");
        cmd[0] = sessionId;
        cmd[1] = pos;
        cmd[2] = evIdx;
        cmd[3] = eventId;
        cmd[4] = eventKind;
        cmd[5] = payloadJson;
        cmd.ExecuteNonQuery();
    }

    private static void InsertToolDeclarationPart(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string messageId,
        int partIndex, string runId, string invocationId, string callId, string toolName)
    {
        var declCmd = SessionContentCommandCache.Rent(connection, tx, """
            INSERT INTO protocol_message_part (
                session_id, message_id, part_index, part_kind, run_id, invocation_id, tool_call_id, tool_name
            ) VALUES ($sid, $mid, $pidx, 'tool_call_declaration', $rid, $iid, $cid, $tname);
            """, "$sid", "$mid", "$pidx", "$rid", "$iid", "$cid", "$tname");
        declCmd[0] = sessionId;
        declCmd[1] = messageId;
        declCmd[2] = partIndex;
        declCmd[3] = runId;
        declCmd[4] = invocationId;
        declCmd[5] = callId;
        declCmd[6] = toolName;
        declCmd.ExecuteNonQuery();
    }

    private static void UpdateCompleteProtocolBoundary(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int newBoundary, ref SessionRowState sessionState,
        InTransactionWriteState txState)
    {
        if (newBoundary < sessionState.CompleteProtocolBoundary)
            throw new SessionContentStoreException(SessionContentErrorCategory.IdentityOrOwnershipConflict,
                                                   $"CompleteProtocolBoundary cannot move backward ({newBoundary} < {sessionState.CompleteProtocolBoundary}).");

        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "UPDATE session SET complete_protocol_boundary = $bound WHERE session_id = $sid;", "$bound", "$sid");
        cmd[0] = newBoundary;
        cmd[1] = sessionId;
        cmd.ExecuteNonQuery();
        sessionState     = sessionState with { CompleteProtocolBoundary = newBoundary };
        txState.OpenTail = null;
    }

    private static void SetActiveRunId(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string? activeRunId, ref SessionRowState sessionState)
    {
        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "UPDATE session SET active_run_id = $rid WHERE session_id = $sid;", "$rid", "$sid");
        cmd[0] = activeRunId;
        cmd[1] = sessionId;
        cmd.ExecuteNonQuery();
        sessionState = sessionState with { ActiveRunId = activeRunId };
    }

    private static void RequireActiveRunBelongsToTurn(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId, string runId,
        SessionRowState sessionState, InTransactionWriteState txState)
    {
        if (!string.Equals(sessionState.ActiveRunId, runId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Run '{runId}' is not the active run of session '{sessionId}' (active='{sessionState.ActiveRunId ?? "(none)"}').");

        if (txState.VerifiedActiveRun is { } verified &&
            string.Equals(verified.TurnId, turnId, StringComparison.Ordinal) &&
            string.Equals(verified.RunId, runId, StringComparison.Ordinal))
            return;

        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT 1 FROM session_run
            WHERE session_id = $sid AND turn_id = $tid AND run_id = $rid
              AND status IS NULL AND is_detached_by_recovery = 0
            LIMIT 1;
            """, "$sid", "$tid", "$rid");
        cmd[0] = sessionId;
        cmd[1] = turnId;
        cmd[2] = runId;
        if (cmd.ExecuteScalar() is null)
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Run '{runId}' does not belong to turn '{turnId}' or is no longer open.");

        txState.VerifiedActiveRun = (turnId, runId);
    }

    private static void VerifyToolOwnership(ToolCallRow tc, string turnId, string callId, string toolName)
    {
        VerifyToolTurn(tc, turnId);
        if (!string.Equals(tc.CallId, callId, StringComparison.Ordinal) ||
            !string.Equals(tc.ToolName, toolName, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Conflicting tool identity for invocation '{tc.InvocationId}': expected ({tc.CallId}, {tc.ToolName}), got ({callId}, {toolName}).");
    }

    private static void VerifyToolTurn(ToolCallRow tc, string turnId)
    {
        if (!string.Equals(tc.TurnId, turnId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invocation '{tc.InvocationId}' belongs to turn '{tc.TurnId}', not '{turnId}'.");
    }

    private static string LookupToolCallByPrimaryKey(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId,
        string invocationId, string expectedCallId, InTransactionWriteState txState)
    {
        if (txState.TryGetToolCall(runId, invocationId, out var cached))
        {
            if (!string.Equals(cached.CallId, expectedCallId, StringComparison.Ordinal))
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.IdentityOrOwnershipConflict,
                    $"Invocation '{invocationId}' has call_id '{cached.CallId}', not '{expectedCallId}'.");
            return cached.ToolName;
        }

        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT call_id, tool_name
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND invocation_id = $iid;
            """, "$sid", "$rid", "$iid");
        cmd[0] = sessionId;
        cmd[1] = runId;
        cmd[2] = invocationId;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Protocol message declares invocation '{invocationId}' which does not exist in tool_call for run '{runId}'.");

        var actualCallId = reader.GetString(0);
        if (!string.Equals(actualCallId, expectedCallId, StringComparison.Ordinal))
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Invocation '{invocationId}' has call_id '{actualCallId}', not '{expectedCallId}'.");

        return reader.GetString(1);
    }

    private static (string InvocationId, string ToolName) LookupUniqueToolCallByCallId(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId, string callId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT invocation_id, tool_name
            FROM tool_call
            WHERE session_id = $sid AND run_id = $rid AND call_id = $cid
            LIMIT 2;
            """;
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$rid", runId);
        cmd.Parameters.AddWithValue("$cid", callId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Protocol message declares tool call_id '{callId}' which has not been declared in tool_call for run '{runId}'.");

        var invId    = reader.GetString(0);
        var toolName = reader.GetString(1);
        if (reader.Read())
            throw new SessionContentStoreException(
                SessionContentErrorCategory.IdentityOrOwnershipConflict,
                $"Ambiguous call_id '{callId}' appears multiple times in run '{runId}'; pass explicit DeclaredTools with InvocationId.");

        return (invId, toolName);
    }

    private static bool TurnExists(SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId)
    {
        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "SELECT 1 FROM session_turn WHERE session_id = $sid AND turn_id = $tid LIMIT 1;", "$sid", "$tid");
        cmd[0] = sessionId;
        cmd[1] = turnId;
        return cmd.ExecuteScalar() is not null;
    }

    private static bool RunExists(SqliteConnection connection, SqliteTransaction tx, string sessionId, string runId)
    {
        var cmd = SessionContentCommandCache.Rent(
            connection, tx, "SELECT 1 FROM session_run WHERE session_id = $sid AND run_id = $rid LIMIT 1;", "$sid", "$rid");
        cmd[0] = sessionId;
        cmd[1] = runId;
        return cmd.ExecuteScalar() is not null;
    }

    private static int ReadNextRunOrder(SqliteConnection connection, SqliteTransaction tx, string sessionId, string turnId)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(run_order) + 1, 0) FROM session_run WHERE session_id = $sid AND turn_id = $tid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$tid", turnId);
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static OpenProtocolTail InspectOpenProtocolTail(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, int completeBoundary,
        SessionGateCache? gateCache = null, InTransactionWriteState? txState = null,
        int? exclusiveUpperProtocolIndex = null)
    {
        if (exclusiveUpperProtocolIndex is null && txState is not null)
        {
            if (txState.OpenTail is not null)
                return txState.OpenTail;

            var nextIdx = ReadNextProtocolIndex(connection, tx, sessionId, txState);
            if (completeBoundary >= nextIdx)
            {
                var empty = OpenProtocolTail.CreateEmpty();
                txState.OpenTail = empty;
                return empty;
            }
        }

        List<(long RecoveryCommitPos, int RewoundBoundary)> recoveryWindows;
        if (gateCache is not null)
        {
            gateCache.RecoveryWindows ??= ReadRecoveryWindows(connection, tx, sessionId);
            recoveryWindows = gateCache.RecoveryWindows;
        }

        else
        {
            recoveryWindows = ReadRecoveryWindows(connection, tx, sessionId);
        }

        var openDeclared    = new HashSet<string>(StringComparer.Ordinal);
        var answered        = new HashSet<string>(StringComparer.Ordinal);
        var callToInv       = new Dictionary<string, string>(StringComparer.Ordinal);
        string? openRunId   = null;
        var activeMsgCount  = 0;

        var msgCmd = exclusiveUpperProtocolIndex is null
            ? SessionContentCommandCache.Rent(connection, tx, """
                  SELECT message_id, protocol_index, run_id, role, tool_call_id, created_commit_pos
                  FROM protocol_message
                  WHERE session_id = $sid AND protocol_index >= $bound
                  ORDER BY protocol_index ASC;
                  """, "$sid", "$bound")
            : SessionContentCommandCache.Rent(connection, tx, """
                  SELECT message_id, protocol_index, run_id, role, tool_call_id, created_commit_pos
                  FROM protocol_message
                  WHERE session_id = $sid AND protocol_index >= $bound AND protocol_index < $upper
                  ORDER BY protocol_index ASC;
                  """, "$sid", "$bound", "$upper");
        {
            msgCmd[0] = sessionId;
            msgCmd[1] = completeBoundary;
            if (exclusiveUpperProtocolIndex is { } upperIdx)
                msgCmd[2] = upperIdx;

            var activeAssistants = new List<string>();
            using (var reader = msgCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var mid       = reader.GetString(0);
                    var pIdx      = reader.GetInt32(1);
                    var rId       = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var role      = reader.GetString(3);
                    var tcid      = reader.IsDBNull(4) ? null : reader.GetString(4);
                    var commitPos = reader.GetInt64(5);

                    if (IsRewoundByRecovery(commitPos, pIdx, recoveryWindows)) continue;
                    activeMsgCount++;

                    if (role == "Assistant")
                    {
                        activeAssistants.Add(mid);
                        openRunId = rId;
                    }

                    else if (role == "Tool" && tcid is not null)
                    {
                        answered.Add(tcid);
                    }
                }
            }

            foreach (var mid in activeAssistants)
            {
                var partCmd = SessionContentCommandCache.Rent(connection, tx, """
                    SELECT tool_call_id, invocation_id
                    FROM protocol_message_part
                    WHERE session_id = $sid AND message_id = $mid
                      AND part_kind = 'tool_call_declaration'
                      AND tool_call_id IS NOT NULL;
                    """, "$sid", "$mid");
                partCmd[0] = sessionId;
                partCmd[1] = mid;
                using var partReader = partCmd.ExecuteReader();
                while (partReader.Read())
                {
                    var cid = partReader.GetString(0);
                    openDeclared.Add(cid);
                    if (!partReader.IsDBNull(1))
                        callToInv[cid] = partReader.GetString(1);
                }
            }
        }

        var remaining = new HashSet<string>(openDeclared, StringComparer.Ordinal);
        remaining.ExceptWith(answered);
        var result = new OpenProtocolTail(openDeclared, answered, remaining, callToInv, openRunId, activeMsgCount);
        if (exclusiveUpperProtocolIndex is null && txState is not null)
            txState.OpenTail = result;
        return result;
    }

    /// <summary>
    ///     <para>依据权威恢复窗口精确计算物理游标、已隐藏消息数、逻辑完整边界与当前未恢复尾部长度（避免重叠窗口重复统计）。</para>
    ///     <para>Computes physical cursor, hidden count, logical complete boundary, and unrecovered tail count from authoritative recovery windows without overlap double-counting.</para>
    /// </summary>
    private static void ApplyRecordAmendmentTimelineEntry(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos,
        ref int nextTimelineEventIndex, long writtenUtcMs, RecordAmendmentTimelineEntryFact f)
    {
        var userBlob = SessionContentBlobStore.PutOrShare(
            connection, tx, sessionId, SessionContentSourceScope.UserInput,
            $"amend:{f.DisplayEntryId}", f.UserText, writtenUtcMs, tombstoneVerifiedInTransaction : true)!.Value;

        var tlEvIdx = nextTimelineEventIndex++;
        using var tlCmd = connection.CreateCommand();
        tlCmd.Transaction = tx;
        tlCmd.CommandText = """
            INSERT INTO timeline_entry (
                session_id, display_entry_id, first_commit_position, first_event_index,
                last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                entry_kind, primary_content_id, reasoning_content_id, image_input_id
            ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, NULL, NULL, 'user', $cid, NULL, $iid);
            """;
        tlCmd.Parameters.AddWithValue("$sid", sessionId);
        tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
        tlCmd.Parameters.AddWithValue("$pos", pos);
        tlCmd.Parameters.AddWithValue("$eidx", tlEvIdx);
        tlCmd.Parameters.AddWithValue("$tid", f.TurnId);
        tlCmd.Parameters.AddWithValue("$cid", userBlob.ContentId);
        tlCmd.Parameters.AddWithValue("$iid", (object?)f.ImageInputId ?? DBNull.Value);
        tlCmd.ExecuteNonQuery();
    }

    private static void ApplyRecordImportedTimelineEntry(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long pos,
        ref int nextTimelineEventIndex, long writtenUtcMs, RecordImportedTimelineEntryFact f)
    {
        var scope = f.EntryKind switch
        {
            "user"                 => SessionContentSourceScope.UserInput,
            "process" or "final"   => SessionContentSourceScope.AssistantText,
            "project-instructions" => SessionContentSourceScope.ProjectInstructions,
            _                      => throw new SessionContentStoreException(
                SessionContentErrorCategory.DataCorruption, $"Unsupported imported timeline entry kind '{f.EntryKind}'.")
        };
        var owner = $"history:{f.DisplayEntryId}";
        var bodyBlob = f.Text is null
            ? null
            : SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, scope, owner, f.Text, writtenUtcMs, tombstoneVerifiedInTransaction : true);
        var reasoningBlob = f.Reasoning is null
            ? null
            : SessionContentBlobStore.PutOrShare(
                connection, tx, sessionId, SessionContentSourceScope.AssistantReasoning,
                owner, f.Reasoning, writtenUtcMs, tombstoneVerifiedInTransaction : true);

        var tlEvIdx = nextTimelineEventIndex++;
        using var tlCmd = connection.CreateCommand();
        tlCmd.Transaction = tx;
        tlCmd.CommandText = """
            INSERT INTO timeline_entry (
                session_id, display_entry_id, first_commit_position, first_event_index,
                last_settled_commit_position, row_version, turn_id, run_id, invocation_id,
                entry_kind, primary_content_id, reasoning_content_id, image_input_id
            ) VALUES ($sid, $did, $pos, $eidx, $pos, 1, $tid, $rid, NULL, $kind, $cid, $rcid, $iid);
            """;
        tlCmd.Parameters.AddWithValue("$sid", sessionId);
        tlCmd.Parameters.AddWithValue("$did", f.DisplayEntryId);
        tlCmd.Parameters.AddWithValue("$pos", pos);
        tlCmd.Parameters.AddWithValue("$eidx", tlEvIdx);
        tlCmd.Parameters.AddWithValue("$tid", f.TurnId);
        tlCmd.Parameters.AddWithValue("$rid", (object?)f.RunId ?? DBNull.Value);
        tlCmd.Parameters.AddWithValue("$kind", f.EntryKind);
        tlCmd.Parameters.AddWithValue("$cid", (object?)bodyBlob?.ContentId ?? DBNull.Value);
        tlCmd.Parameters.AddWithValue("$rcid", (object?)reasoningBlob?.ContentId ?? DBNull.Value);
        tlCmd.Parameters.AddWithValue("$iid", (object?)f.ImageInputId ?? DBNull.Value);
        tlCmd.ExecuteNonQuery();
    }

    internal static void InsertStandaloneImportedTimelineEntries(
        SqliteConnection connection, SqliteTransaction tx, string sessionId, long anchorPosition,
        long writtenUtcMs, IReadOnlyList<RecordImportedTimelineEntryFact> entries)
    {
        if (entries.Count == 0) return;
        SessionContentMigrationMarkers.Require(anchorPosition > 0);
        using var maxCmd = connection.CreateCommand();
        maxCmd.Transaction = tx;
        maxCmd.CommandText = """
            SELECT COALESCE(MAX(first_event_index), -1) + 1
            FROM timeline_entry
            WHERE session_id = $sid AND first_commit_position = $pos;
            """;
        maxCmd.Parameters.AddWithValue("$sid", sessionId);
        maxCmd.Parameters.AddWithValue("$pos", anchorPosition);
        var nextIdx = Convert.ToInt32(maxCmd.ExecuteScalar()!);
        foreach (var entry in entries)
            ApplyRecordImportedTimelineEntry(connection, tx, sessionId, anchorPosition, ref nextIdx, writtenUtcMs, entry);
    }

    internal static (int NextProtocolIndex, int HiddenCount, int LogicalCompleteBoundary, int UnrecoveredTailCount)
        ReadProtocolCursorState(SqliteConnection connection, string sessionId, int completeProtocolBoundary)
    {
        using var tx = connection.BeginTransaction(deferred : true);
        var windows = ReadRecoveryWindows(connection, tx, sessionId);
        var maxIdx  = -1;
        var hidden  = 0;
        var logicalComplete = 0;
        var unrecoveredTail = 0;

        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT protocol_index, created_commit_pos FROM protocol_message WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var idx = reader.GetInt32(0);
            var pos = reader.GetInt64(1);
            if (idx > maxIdx) maxIdx = idx;
            if (IsRewoundByRecovery(pos, idx, windows))
            {
                hidden++;
            }
            else if (idx < completeProtocolBoundary)
            {
                logicalComplete++;
            }
            else
            {
                unrecoveredTail++;
            }
        }

        return (maxIdx + 1, hidden, logicalComplete, unrecoveredTail);
    }

    private static List<(long RecoveryCommitPos, int RewoundBoundary)> ReadRecoveryWindows(
        SqliteConnection connection, SqliteTransaction tx, string sessionId)
    {
        var list = new List<(long, int)>();
        var cmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT commit_position, payload_json
            FROM session_control_event
            WHERE session_id = $sid AND event_kind = 'audit'
            ORDER BY commit_position ASC, event_index ASC;
            """, "$sid");
        cmd[0] = sessionId;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var cPos = reader.GetInt64(0);
            var json = reader.GetString(1);
            if (!json.Contains("session.recovered", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("event", out var ev) && ev.GetString() == "session.recovered" &&
                root.TryGetProperty("rewoundBoundary", out var rb) &&
                int.TryParse(rb.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bound))
            {
                list.Add((cPos, bound));
            }
        }

        return list;
    }

    private static bool IsRewoundByRecovery(
        long createdCommitPos, int protocolIndex, List<(long RecoveryCommitPos, int RewoundBoundary)> windows)
    {
        foreach (var (recPos, bound) in windows)
            if (recPos > createdCommitPos && protocolIndex >= bound)
                return true;
        return false;
    }

    private sealed class OpenProtocolTail(
        HashSet<string>            openDeclaredCallIds,
        HashSet<string>            answeredCallIds,
        HashSet<string>            remainingOpenCallIds,
        Dictionary<string, string> callIdToInvocationId,
        string?                    openGroupRunId,
        int                        activeTailMessageCount)
    {
        public HashSet<string>            OpenDeclaredCallIds    { get; } = openDeclaredCallIds;
        public HashSet<string>            AnsweredCallIds        { get; } = answeredCallIds;
        public HashSet<string>            RemainingOpenCallIds   { get; } = remainingOpenCallIds;
        public Dictionary<string, string> CallIdToInvocationId   { get; } = callIdToInvocationId;
        public string?                    OpenGroupRunId         { get; set; } = openGroupRunId;
        public int                        ActiveTailMessageCount { get; set; } = activeTailMessageCount;

        public static OpenProtocolTail CreateEmpty() =>
            new(new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, string>(StringComparer.Ordinal),
                null,
                0);
    }
}
