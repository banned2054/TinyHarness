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
