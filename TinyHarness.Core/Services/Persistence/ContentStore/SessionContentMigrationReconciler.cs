using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Session;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentSchema;
using InternalChatMessage = TinyHarness.Core.Models.ChatCompletions.ChatMessage;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>在一致读事务中以独立旧源投影核对目标事实、展示行、检查点、资格、双协议下一请求与附件。</para>
///     <para>Independently reconciles target facts, display entries, checkpoints, eligibility, dual-protocol next requests, and attachments in a consistent read transaction.</para>
/// </summary>
internal static class SessionContentMigrationReconciler
{
    internal static string Organization(SqliteConnection db, SqliteTransaction tx, string[] deleted)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT session_id,state FROM session_tombstone ORDER BY session_id";
        using (var rows = command.ExecuteReader())
        {
            foreach (var id in deleted)
                Require(rows.Read() && rows.GetString(0) == id && rows.GetString(1) == "deleted");
            Require(!rows.Read());
        }
        return Digest(db, tx, RequiredV2Tables.Where(t => t != "store_meta"), null);
    }

    private static string Digest(SqliteConnection db, SqliteTransaction tx, IEnumerable<string> tables, string? id)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var table in tables)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT * FROM {table} LIMIT 0";
            int count;
            using (var schema = cmd.ExecuteReader()) count = schema.FieldCount;
            var filter = id == null ? "" : " WHERE session_id=$id";
            if (id != null) cmd.Parameters.AddWithValue("$id", id);
            cmd.CommandText = $"SELECT * FROM {table}{filter} ORDER BY {string.Join(",", Enumerable.Range(1, count))}";
            using var rows = cmd.ExecuteReader();
            hash.AppendData(Encoding.UTF8.GetBytes(table));
            while (rows.Read())
                for (var i = 0; i < count; i++)
                {
                    var bytes = Encoding.UTF8.GetBytes(rows.GetValue(i) switch
                    {
                        DBNull => "N",
                        long n => "I" + n.ToString(CultureInfo.InvariantCulture),
                        string s => "S" + s,
                        _ => throw new InvalidDataException("Unsupported storage class.")
                    });
                    hash.AppendData(BitConverter.GetBytes(bytes.Length));
                    hash.AppendData(bytes);
                }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static async Task ReconcileAsync(
        string root, SqliteConnection db, MigrationSource source, string[] ids, CancellationToken token)
    {
        using var tx = db.BeginTransaction(deferred: true);
        Require(Organization(db, tx, source.Deleted) == source.OrganizationDigest);
        var live = ids.Except(source.Deleted).ToHashSet(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT session_id FROM session";
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read()) Require(live.Remove(rows.GetString(0)));
            Require(live.Count == 0);
        }
        cmd.CommandText = "PRAGMA foreign_key_check";
        Require(cmd.ExecuteScalar() == null);
        cmd.CommandText = "SELECT count(*) FROM store_meta WHERE key GLOB 'content_migration_v1.*'";
        Require((long)cmd.ExecuteScalar()! == ids.Length * 2L + 1);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            var journal = new SessionContentMigrationJournal(id, source);
            var maps = journal.Load(db, tx);
            if (source.Deleted.Contains(id))
            {
                Require(maps.Length == 0);
                continue;
            }
            var legacy = await SessionStoreReader.ReadLogProjectionAsync(root, id, token).ConfigureAwait(false)
                      ?? throw new InvalidDataException("Missing legacy session.");
            var (target, attachments) = SessionContentResumeReader.ReadPersistedSessionInTransaction(db, tx, id);
            var snapshot = SessionContentIncrementalStore.ReadSessionSnapshotInTransaction(db, tx, id);
            var (leftRestored, rightRestored) = Compare(legacy, target);
            var lines = await SessionLegacyBatchConverter.ScanAsync(root, id, token).ConfigureAwait(false);
            Require(lines.Count == maps.Length);
            VerifyBatchLedger(db, tx, id, lines, maps);
            VerifyUsage(db, tx, id, lines);
            var correlation = new SessionLegacyCorrelation(lines);
            VerifyToolsAndPatches(db, tx, legacy, snapshot, lines, maps, correlation);
            VerifyTimelineEntries(db, tx, id, lines, correlation);
            VerifyCheckpoints(db, tx, id, lines, correlation);
            VerifyEligibility(legacy, snapshot, leftRestored, rightRestored);
            await VerifyAttachmentsAsync(root, id, attachments, token).ConfigureAwait(false);
        }
        await SessionContentMigrationImporter.CheckSourceAsync(root, source.Fingerprint, token).ConfigureAwait(false);
    }

    private static void VerifyBatchLedger(
        SqliteConnection db, SqliteTransaction tx, string id,
        List<(SessionLogBatch Batch, string Digest)> lines, MigrationMap[] maps)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var (batch, digest) = lines[i];
            var map = maps[i];
            Require(map.Sequence == batch.Sequence && map.BatchId == batch.BatchId && map.Digest == digest &&
                    map.Records.Length == batch.Records.Count);
            foreach (var part in map.Parts)
            {
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    SELECT 1 FROM commit_batch
                    WHERE session_id=$id AND commit_position=$p AND legacy_batch_id=$legacy
                      AND payload_sha256=$sha AND event_count=$count
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$p", part.Position);
                cmd.Parameters.AddWithValue("$legacy", part.LegacyId);
                cmd.Parameters.AddWithValue("$sha", part.Digest);
                cmd.Parameters.AddWithValue("$count", part.Count);
                Require(cmd.ExecuteScalar() != null);
                SessionContentBatchCommitter.VerifyBatchSlotsAndFacts(db, tx, id, part.Position, part.Count);
            }
        }
    }

    private static void VerifyToolsAndPatches(
        SqliteConnection db, SqliteTransaction tx, PersistedSession legacy, SessionContentSessionSnapshot snapshot,
        List<(SessionLogBatch Batch, string Digest)> lines, MigrationMap[] maps, SessionLegacyCorrelation correlation)
    {
        var reservedRealIds = SessionLegacyRunReducer.CollectRealInvocationIds(lines);
        var reducer = new SessionLegacyRunReducer(reservedRealIds, correlation);
        var expected = new Dictionary<(string Run, int Ordinal), (LegacyCall Call, long Sequence)>();
        var acknowledgements = new List<(long Position, long Through, long Utc)>();
        DateTimeOffset? last = null;
        long tail = 0;
        foreach (var (batch, _) in lines)
        {
            var pending = reducer.Stage(batch);
            foreach (var change in pending.Changes) expected[(change.Run, change.Ordinal)] = (change, batch.Sequence);
            reducer.Accept(pending);
            var map = maps[(int)batch.Sequence - 1];
            foreach (var (index, record) in batch.Records.Index())
            {
                if (record.Kind != "session-state") continue;
                var state = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogSessionState)!;
                if (state.InspectionAcknowledgedUtc is not { } ack)
                {
                    if (state.PendingInspectionReason != null || state.ExecutionIntent) last = null;
                    continue;
                }
                if (ack == last) continue;
                var position = map.Records[index].Single().Position;
                Require(tail > 0 && tail < position);
                acknowledgements.Add((position, tail, ack.ToUnixTimeMilliseconds()));
                last = ack;
            }
            tail = map.Parts.LastOrDefault()?.Position ?? tail;
        }
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", legacy.Id);
        cmd.CommandText = """
            SELECT commit_position, acknowledged_through_commit_position, acknowledged_utc
            FROM inspection_acknowledgement WHERE session_id=$id ORDER BY commit_position
            """;
        using (var rows = cmd.ExecuteReader())
        {
            foreach (var entry in acknowledgements)
                Require(rows.Read() && (rows.GetInt64(0), rows.GetInt64(1), rows.GetInt64(2)) == entry);
            Require(!rows.Read());
        }
        var actualToolDetails = new Dictionary<(string Run, int Ordinal), (string? UiText, string? Stdout, string? Stderr, int? ExitCode, bool TimedOut, bool OutputTruncated, bool OutputIncomplete, string? OutputWarning)>();
        cmd.CommandText = """
            SELECT tc.run_id, tc.declaration_ordinal,
                   ui.body_text, so.body_text, se.body_text,
                   tc.exit_code, tc.timed_out, tc.output_truncated, tc.output_incomplete, tc.output_warning
            FROM tool_call tc
            LEFT JOIN content_blob ui ON ui.session_id = tc.session_id AND ui.content_id = tc.ui_result_content_id
            LEFT JOIN content_blob so ON so.session_id = tc.session_id AND so.content_id = tc.stdout_content_id
            LEFT JOIN content_blob se ON se.session_id = tc.session_id AND se.content_id = tc.stderr_content_id
            WHERE tc.session_id = $id
            """;
        using (var detailRows = cmd.ExecuteReader())
        {
            while (detailRows.Read())
            {
                actualToolDetails.Add((detailRows.GetString(0), detailRows.GetInt32(1)), (
                    detailRows.IsDBNull(2) ? null : detailRows.GetString(2),
                    detailRows.IsDBNull(3) ? null : detailRows.GetString(3),
                    detailRows.IsDBNull(4) ? null : detailRows.GetString(4),
                    detailRows.IsDBNull(5) ? null : detailRows.GetInt32(5),
                    detailRows.GetInt64(6) != 0,
                    detailRows.GetInt64(7) != 0,
                    detailRows.GetInt64(8) != 0,
                    detailRows.IsDBNull(9) ? null : detailRows.GetString(9)));
            }
        }
        var actualTools = snapshot.ToolCalls.ToDictionary(t => (t.RunId, t.DeclarationOrdinal));
        var through = acknowledgements.LastOrDefault().Through;
        Require(actualTools.Count == expected.Count);
        foreach (var ((runId, ordinal), (row, seq)) in expected)
        {
            Require(actualTools.TryGetValue((runId, ordinal), out var actual));
            Require(actualToolDetails.TryGetValue((runId, ordinal), out var detail));
            var call = row.Call;
            var unknown = call.State == "UnknownResult";
            var settled = call.State == "KnownNotStarted" || row.History != null;
            var expectedLifecycle = settled
                ? SessionContentToolLifecycle.Settled
                : row.Intent != LegacyIntent.None
                    ? SessionContentToolLifecycle.IntentCommitted
                    : SessionContentToolLifecycle.Prepared;
            var expectedOutcome = settled
                ? Enum.Parse<SessionContentToolOutcome>(call.State)
                : row.Intent != LegacyIntent.None
                    ? SessionContentToolOutcome.UnknownResult
                    : SessionContentToolOutcome.Pending;
            var needsInspection = call.SideEffects && unknown && maps[(int)seq - 1].Parts.Last().Position > through;
            Require(actual!.TurnId == row.Turn &&
                    actual.InvocationId == row.Key &&
                    actual.CallId == call.CallId &&
                    actual.ToolName == call.ToolName &&
                    actual.Capability == call.Capability &&
                    actual.SideEffects == call.SideEffects &&
                    actual.Lifecycle == expectedLifecycle &&
                    actual.Outcome == expectedOutcome &&
                    actual.BusinessSucceeded == row.History?.Succeeded &&
                    actual.RequiresInspection == needsInspection &&
                    actual.HasDurableIntent == (row.Intent != LegacyIntent.None) &&
                    (call.State != "KnownNotStarted" || actual.UiResultContentId == null));

            // 独立核对逐文件补丁证据（路径、操作、状态、diff 正文）与工具实际结果正文/stdout/stderr/退出码。
            var expectedPatches = SessionLegacyBatchConverter.ToPatchFiles(row.History?.PatchChanges) ?? [];
            Require(actual.PatchFiles.Count == expectedPatches.Length);
            for (var p = 0; p < expectedPatches.Length; p++)
            {
                var exp = expectedPatches[p];
                var act = actual.PatchFiles[p];
                Require(act.TargetPath == exp.TargetPath && act.Operation == exp.Operation &&
                        act.State == exp.State && act.DiffText == exp.DiffText);
            }
            if (call.State == "KnownNotStarted")
            {
                Require(detail.UiText == null && detail.Stdout == null && detail.Stderr == null &&
                        detail.ExitCode == null && !detail.TimedOut && !detail.OutputTruncated &&
                        !detail.OutputIncomplete && detail.OutputWarning == null);
            }
            else if (row.History is { } h)
            {
                var hasUnknownPatch = expectedPatches.Any(pf => pf.State != SessionContentPatchFileState.Confirmed);
                Require(detail.UiText == h.Text &&
                        detail.Stdout == h.Stdout &&
                        detail.Stderr == h.Stderr);
                if (call.State == "ConfirmedResult" && !hasUnknownPatch)
                {
                    Require(detail.ExitCode == h.ExitCode &&
                            detail.TimedOut == h.TimedOut &&
                            detail.OutputTruncated == h.OutputTruncated &&
                            !detail.OutputIncomplete &&
                            detail.OutputWarning == null);
                }
                else if (call.State == "UnknownResult")
                {
                    Require(detail.ExitCode == null &&
                            !detail.TimedOut &&
                            !detail.OutputTruncated &&
                            detail.OutputIncomplete == (h.OutputIncomplete || hasUnknownPatch) &&
                            detail.OutputWarning == h.OutputWarning);
                }
            }
            else
            {
                Require(detail.UiText == null && detail.Stdout == null && detail.Stderr == null &&
                        detail.ExitCode == null && !detail.TimedOut && !detail.OutputTruncated &&
                        !detail.OutputIncomplete && detail.OutputWarning == null);
            }
        }
    }

    private static void VerifyTimelineEntries(
        SqliteConnection db, SqliteTransaction tx, string id, List<(SessionLogBatch Batch, string Digest)> lines,
        SessionLegacyCorrelation correlation)
    {
        var actual = new List<(string DisplayId, string Kind, string TurnId, string? RunId, string? Text, string? Reasoning, string? ImageInputId)>();
        using (var cmd = db.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.CommandText = """
                SELECT t.display_entry_id, t.entry_kind, t.turn_id, t.run_id,
                       pb.body_text, rb.body_text, t.image_input_id
                FROM timeline_entry t
                LEFT JOIN content_blob pb ON pb.session_id = t.session_id AND pb.content_id = t.primary_content_id
                LEFT JOIN content_blob rb ON rb.session_id = t.session_id AND rb.content_id = t.reasoning_content_id
                WHERE t.session_id = $id
                ORDER BY t.first_commit_position, t.first_event_index
                """;
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                actual.Add((
                    rows.GetString(0),
                    rows.GetString(1),
                    rows.GetString(2),
                    rows.IsDBNull(3) ? null : rows.GetString(3),
                    rows.IsDBNull(4) ? null : rows.GetString(4),
                    rows.IsDBNull(5) ? null : rows.GetString(5),
                    rows.IsDBNull(6) ? null : rows.GetString(6)));
            }
        }

        // 从旧日志独立推导全部有序展示行（含 turn/message/tool/非工具 history），逐行双向核对总数、顺序与完整字段。
        var json = SessionLogJsonContext.Default;
        var expected = new List<(string DisplayId, string Kind, string TurnId, string? RunId, string? Text, string? Reasoning, string? ImageInputId, bool CheckBody)>();
        var seenDisplayIds = new HashSet<string>(StringComparer.Ordinal);
        var declaredTools = new HashSet<(string Run, int Ordinal)>();
        var startedRuns = new Dictionary<string, SessionLogRun>(StringComparer.Ordinal);
        string? currentTurn = null;
        string? activeRun = null;
        var messageCount = 0;

        foreach (var (batch, _) in lines)
        {
            var records = correlation.Project(batch).Records;
            var instructions = records.Where(r => r.Kind == "project-instructions")
                                      .Select(r => r.Payload.Deserialize(json.ProjectInstructionRecord)!.CanonicalMessageIndex)
                                      .ToHashSet();
            var finishingRunIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in records)
            {
                if (r.Kind != "run") continue;
                var snap = r.Payload.Deserialize(json.SessionLogRun)!;
                if (snap.Run.Status != null && (!startedRuns.TryGetValue(snap.Run.Id, out var prev) || prev.Run.Status == null))
                {
                    finishingRunIds.Add(snap.Run.Id);
                }
            }

            var consumed = -1;
            var early = new HashSet<int>();
            foreach (var (i, record) in records.Index())
            {
                switch (record.Kind)
                {
                    case "turn":
                        var probeCount = messageCount;
                        var user = records.Select((r, idx) => (r, idx)).Skip(i + 1).Where(x => x.r.Kind == "message")
                                          .FirstOrDefault(x => !instructions.Contains(probeCount++) &&
                                              x.r.Payload.Deserialize(json.SessionLogMessage)!.Message.Role == "User");
                        for (var j = i + 1; j < user.idx; j++)
                        {
                            if (records[j].Kind != "message") continue;
                            TrackMessage(records[j].Payload.Deserialize(json.SessionLogMessage)!.Message, records[j].Id);
                            early.Add(j);
                        }
                        var turn = record.Payload.Deserialize(json.SessionLogTurn)!;
                        currentTurn = turn.Id;
                        consumed = user.idx;
                        AddExpected(record.Id, "user", turn.Id, null, turn.UserInput, null, turn.ImageInputId?.ToString("N"), true);
                        messageCount++;
                        break;
                    case "run":
                        var snap = record.Payload.Deserialize(json.SessionLogRun)!;
                        if (!startedRuns.ContainsKey(snap.Run.Id)) activeRun = snap.Run.Id;
                        startedRuns[snap.Run.Id] = snap;
                        var calls = snap.Run.ToolCalls ?? [];
                        for (var ord = 0; ord < calls.Count; ord++)
                            if (declaredTools.Add((snap.Run.Id, ord)))
                                AddExpected(record.Id + ":" + ord, "tool", snap.TurnId, snap.Run.Id, null, null, null, false);
                        break;
                    case "message":
                        if (i != consumed && !early.Contains(i))
                            TrackMessage(record.Payload.Deserialize(json.SessionLogMessage)!.Message, record.Id);
                        break;
                    case "history":
                        var history = record.Payload.Deserialize(SessionHistoryJsonContext.Default.SessionHistoryItem)!;
                        if (history.Kind == SessionHistoryKind.Tool) break;
                        var displayId = string.IsNullOrWhiteSpace(history.Id) ? record.Id : history.Id;
                        if (history.Kind == SessionHistoryKind.User && history.RunId != null)
                            Require(startedRuns.TryGetValue(history.RunId, out var owner) && owner.TurnId == history.TurnId);
                        if (correlation.IsTurnHistory(displayId)) break;
                        AddExpected(displayId, history.Kind, history.TurnId, history.Kind == SessionHistoryKind.User ? null : history.RunId,
                                    history.Text, history.Reasoning, history.ImageInput?.Id.ToString("N"), true);
                        break;
                }
            }
            if (finishingRunIds.Count > 0) activeRun = null;

            void TrackMessage(PersistedMessage m, string key)
            {
                foreach (var tool in m.ToolCalls ?? [])
                {
                    var calls = startedRuns[activeRun!].Run.ToolCalls ?? [];
                    if (calls.Any(c => c.CallId == tool.Id && c.ToolName == tool.Name)) continue;
                    var (ordinal, _) = correlation.Resolve(activeRun!, tool.Id, tool.Name);
                    Require(declaredTools.Add((activeRun!, ordinal)));
                    AddExpected(key + ":" + ordinal, "tool", currentTurn!, activeRun, null, null, null, false);
                }
                // 与转换器一致：同 Run 有序 history 已覆盖的协议消息不再产生展示行，但 protocol_message 仍全保真。
                if (correlation.IsCovered(key))
                {
                    messageCount++;
                    return;
                }
                if (m.Role == "Assistant" && !string.IsNullOrEmpty(m.Content))
                {
                    var kind = correlation.IsFinal(key) ? "final" : "process";
                    var reasoning = m.Reasoning is { Count: > 0 }
                        ? string.Concat(m.Reasoning.Where(r => !string.IsNullOrEmpty(r.Text)).Select(r => r.Text))
                        : null;
                    // 与协议写入路径一致：纯空白协议 reasoning parts 保留在 protocol_message_part，但不构成可见思考入口。
                    if (string.IsNullOrWhiteSpace(reasoning)) reasoning = null;
                    AddExpected(key, kind, currentTurn!, activeRun, m.Content, reasoning, null, true);
                }
                else if (m.Role == "User" && currentTurn != null)
                {
                    var kind = instructions.Contains(messageCount) ? "project-instructions" : "user";
                    var runId = kind == "project-instructions" ? activeRun : null;
                    AddExpected(key, kind, currentTurn, runId, m.Content, null, m.ImageInputId?.ToString("N"), true);
                }
                messageCount++;
            }
        }

        // 严格双向核对：总数、顺序、每条展示 ID、种类、归属、正文/推理与图片关联完全一致。
        Require(actual.Count == expected.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var exp = expected[i];
            var act = actual[i];
            Require(act.DisplayId == exp.DisplayId &&
                    act.Kind == exp.Kind &&
                    act.TurnId == exp.TurnId &&
                    act.RunId == exp.RunId &&
                    act.ImageInputId == exp.ImageInputId);
            if (exp.CheckBody)
                Require(act.Text == exp.Text && act.Reasoning == exp.Reasoning);
        }

        void AddExpected(string displayId, string kind, string turnId, string? runId,
                         string? text, string? reasoning, string? imageInputId, bool checkBody)
        {
            if (seenDisplayIds.Add(displayId))
                expected.Add((displayId, kind, turnId, runId, text, reasoning, imageInputId, checkBody));
        }
    }

    private static void VerifyCheckpoints(
        SqliteConnection db, SqliteTransaction tx, string id, List<(SessionLogBatch Batch, string Digest)> lines,
        SessionLegacyCorrelation correlation)
    {
        var json = SessionLogJsonContext.Default;
        var messages = new List<(string Id, PersistedMessage Message)>();
        var expected = new List<(string Id, int Start, int End, long? Rev, string Summary, (string MessageId, int Index, int StartOffset, int EndOffset, string Sha)[] Spans)>();
        foreach (var (batch, _) in lines)
        {
            var records = correlation.Project(batch).Records;
            var instructions = records.Where(r => r.Kind == "project-instructions")
                                      .Select(r => r.Payload.Deserialize(json.ProjectInstructionRecord)!.CanonicalMessageIndex)
                                      .ToHashSet();
            var consumed = -1;
            var early = new HashSet<int>();
            foreach (var (i, record) in records.Index())
            {
                if (record.Kind == "turn")
                {
                    var probeCount = messages.Count;
                    var user = records.Select((r, idx) => (r, idx)).Skip(i + 1).Where(x => x.r.Kind == "message")
                                      .FirstOrDefault(x => !instructions.Contains(probeCount++) &&
                                          x.r.Payload.Deserialize(json.SessionLogMessage)!.Message.Role == "User");
                    for (var j = i + 1; j < user.idx; j++)
                    {
                        if (records[j].Kind != "message") continue;
                        messages.Add((records[j].Id, records[j].Payload.Deserialize(json.SessionLogMessage)!.Message));
                        early.Add(j);
                    }
                    consumed = user.idx;
                    messages.Add((user.r.Id, user.r.Payload.Deserialize(json.SessionLogMessage)!.Message));
                }
                else if (record.Kind == "message" && i != consumed && !early.Contains(i))
                {
                    messages.Add((record.Id, record.Payload.Deserialize(json.SessionLogMessage)!.Message));
                }
                else if (record.Kind == "compaction-checkpoint")
                {
                    var cp = record.Payload.Deserialize(json.SessionLogCheckpoint)!;
                    Require(cp is { HasState: true, State: not null });
                    var spans = cp.State!.RetainedUserMessages
                                  .Select(r =>
                                  {
                                      var (mid, orig) = messages[r.MessageIndex];
                                      var origContent = orig.Content!;
                                      return (mid, r.MessageIndex, origContent.Length - r.Content.Length,
                                              origContent.Length, SessionContentBatchCommitter.ComputeSha256Hex(r.Content));
                                  })
                                  .ToArray();
                    expected.Add((record.Id, cp.FoldStartMessageIndex, cp.FoldEndMessageIndex,
                                  cp.ModelSelectionRevision, cp.State.Summary, spans));
                }
            }
        }

        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = """
            SELECT c.checkpoint_id, c.fold_start_message_index, c.fold_end_message_index,
                   c.model_selection_revision, c.status, b.body_text
            FROM context_checkpoint c
            JOIN content_blob b ON b.session_id = c.session_id AND b.content_id = c.summary_content_id
            WHERE c.session_id = $id
            ORDER BY c.created_commit_pos, c.created_event_index
            """;
        var actual = new List<(string Id, int Start, int End, long? Rev, string Status, string Summary)>();
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
                actual.Add((rows.GetString(0), rows.GetInt32(1), rows.GetInt32(2),
                            rows.IsDBNull(3) ? null : rows.GetInt64(3), rows.GetString(4), rows.GetString(5)));
        }

        Require(actual.Count == expected.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            var exp = expected[i];
            var act = actual[i];
            var expectedStatus = i == expected.Count - 1 ? "active" : "superseded";
            Require(act.Id == exp.Id && act.Start == exp.Start && act.End == exp.End &&
                    act.Rev == exp.Rev && act.Status == expectedStatus && act.Summary == exp.Summary);

            using var spanCmd = db.CreateCommand();
            spanCmd.Transaction = tx;
            spanCmd.Parameters.AddWithValue("$id", id);
            spanCmd.Parameters.AddWithValue("$cid", exp.Id);
            spanCmd.CommandText = """
                SELECT message_id, protocol_index, offset_unit, start_offset, end_offset, excerpt_sha256
                FROM context_checkpoint_retained_span
                WHERE session_id = $id AND checkpoint_id = $cid
                ORDER BY span_index
                """;
            using var spanRows = spanCmd.ExecuteReader();
            foreach (var (mid, msgIdx, startOff, endOff, sha) in exp.Spans)
            {
                Require(spanRows.Read() &&
                        spanRows.GetString(0) == mid &&
                        spanRows.GetInt32(1) == msgIdx &&
                        spanRows.GetString(2) == "utf16_code_unit" &&
                        spanRows.GetInt32(3) == startOff &&
                        spanRows.GetInt32(4) == endOff &&
                        spanRows.GetString(5) == sha);
            }
            Require(!spanRows.Read());
        }
    }

    private static void VerifyUsage(
        SqliteConnection db, SqliteTransaction tx, string id, List<(SessionLogBatch Batch, string Digest)> lines)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.CommandText = """
            SELECT request_id, run_id, model_id, protocol,
                   raw_input_tokens, raw_cached_input_tokens, raw_output_tokens, raw_reasoning_tokens
            FROM model_request WHERE session_id=$id
            """;
        var actual = new Dictionary<string, (string Run, string Model, string Protocol, int? Input, int? Cache, int? Output, int? Reasoning)>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                int? Token(int i) => rows.IsDBNull(i) ? null : rows.GetInt32(i);
                actual.Add(rows.GetString(0), (
                    rows.GetString(1), rows.GetString(2), rows.GetString(3),
                    Token(4), Token(5), Token(6), Token(7)));
            }

        SessionModelIdentity? currentModel = null;
        foreach (var (batch, _) in lines)
        {
            var audits = batch.Records.Where(r => r.Kind == "audit")
                              .Select(r => (r.Id, Audit: r.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)!))
                              .ToArray();
            var reqCounts = audits.Where(x => x.Audit.Kind == "model.request" && x.Audit.ModelRequest != null)
                                  .CountBy(x => (x.Audit.RunId, x.Audit.ModelRequest!.InputTokens, x.Audit.ModelRequest.OutputTokens))
                                  .ToDictionary();
            var usageCounts = audits.Where(x => x.Audit.Kind == "model_usage")
                                    .CountBy(x => (x.Audit.RunId, x.Audit.InputTokens, x.Audit.OutputTokens))
                                    .ToDictionary();

            foreach (var record in batch.Records)
            {
                if (record.Kind == "identity")
                    currentModel = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionLogIdentity)!.Model;
                else if (record.Kind == "model-selection")
                    currentModel = record.Payload.Deserialize(SessionLogJsonContext.Default.SessionModelSelection)!.Model;
                else if (record.Kind == "audit")
                {
                    var audit = record.Payload.Deserialize(PersistenceJsonContext.Default.AuditRecord)!;
                    var expectedProtocol = currentModel!.ChatApi == ChatApiKind.Responses ? "responses" : "chat-completions";
                    if (audit.Kind == "model.request" && audit.ModelRequest is { } request)
                    {
                        Require(actual.Remove(record.Id, out var row) &&
                                row == (audit.RunId, currentModel.ModelId, expectedProtocol,
                                        request.InputTokens, request.CachedInputTokens, request.OutputTokens, request.ReasoningTokens));
                    }
                    else if (audit.Kind == "model_usage")
                    {
                        var group = (audit.RunId, audit.InputTokens, audit.OutputTokens);
                        var uniquelyMerged = (audit.InputTokens != null || audit.OutputTokens != null) &&
                                             reqCounts.GetValueOrDefault(group) == 1 &&
                                             usageCounts.GetValueOrDefault(group) == 1;
                        if (uniquelyMerged)
                        {
                            Require(!actual.ContainsKey(record.Id));
                        }
                        else
                        {
                            Require(actual.Remove(record.Id, out var row) &&
                                    row == (audit.RunId, currentModel.ModelId, expectedProtocol,
                                            audit.InputTokens, null, audit.OutputTokens, null));
                        }
                    }
                }
            }
        }
        Require(actual.Count == 0);
    }

    private static void VerifyEligibility(
        PersistedSession legacy, SessionContentSessionSnapshot snapshot,
        SessionRestoration? leftRestored, SessionRestoration? rightRestored)
    {
        Require(snapshot.CanStrictResume);
        Require(snapshot.CanDispatchSideEffects == !snapshot.RequiresInspection);
        var legacyActiveRun = legacy.Turns.SelectMany(t => t.Runs).LastOrDefault(r => r.Status == null)?.Id;
        Require(snapshot.ActiveRunId == legacyActiveRun);
        if (leftRestored != null && rightRestored != null)
        {
            var legacyNeedsInspection = leftRestored.NeedsInspection != null;
            var targetNeedsInspection = rightRestored.NeedsInspection != null;
            Require(legacyNeedsInspection == targetNeedsInspection);
            Require(snapshot.RequiresInspection == legacyNeedsInspection);
            // 核对 CanContinueRound：无尾部回退、无悬空活动 Run、严格可恢复且无未确认风险。
            var legacyCanContinueRound = !leftRestored.RewoundTail && legacyActiveRun == null && !legacyNeedsInspection;
            var targetCanContinueRound = !rightRestored.RewoundTail && snapshot.ActiveRunId == null &&
                                         snapshot.CanStrictResume && !snapshot.RequiresInspection;
            Require(legacyCanContinueRound == targetCanContinueRound);
        }
    }

    private static async Task VerifyAttachmentsAsync(
        string root, string sessionId,
        List<(string AttachmentId, string RelativePath, string MimeType, int ByteLength, string Sha256)> attachments,
        CancellationToken token)
    {
        foreach (var att in attachments)
        {
            var original = SessionContentBackupFiles.Resolve(root, $"{sessionId}.images/{att.AttachmentId}.original");
            var target = SessionContentBackupFiles.Resolve(root, att.RelativePath.Replace('\\', '/'));
            SessionLegacyRootSnapshot.CheckPath(original);
            SessionLegacyRootSnapshot.CheckPath(target);
            try
            {
                var left = await SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(
                    original, att.MimeType, att.ByteLength, att.Sha256, token).ConfigureAwait(false);
                var right = await SessionContentAttachmentStore.ReadBoundedVerifiedFileAsync(
                    target, att.MimeType, att.ByteLength, att.Sha256, token).ConfigureAwait(false);
                Require(left.SequenceEqual(right));
            }
            catch (Exceptions.SessionStoreDatabaseException ex)
            {
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.AttachmentMissingOrDamaged,
                    $"Attachment '{att.RelativePath}' failed verification during reconciliation.", ex);
            }
        }
    }

    private static (SessionRestoration? Left, SessionRestoration? Right) Compare(PersistedSession old, PersistedSession target)
    {
        var json = SessionContentMigrationJsonContext.Default;
        Require(old.PermissionSelection == target.PermissionSelection &&
                old.PermissionSelectionV2 == target.PermissionSelectionV2 &&
                old.PermissionMigration == target.PermissionMigration);
        Require(old.Turns.Select(t => (t.Id, t.UserInput)).SequenceEqual(target.Turns.Select(t => (t.Id, t.UserInput))));
        Require(old.Turns.SelectMany(t => t.Runs).Select(r => (r.Id, r.Status, r.Steps, r.ToolExecutions, r.ModelSelectionRevision))
                   .SequenceEqual(target.Turns.SelectMany(t => t.Runs)
                       .Select(r => (r.Id, r.Status, r.Steps, r.ToolExecutions, r.ModelSelectionRevision))));
        Require(old.Id == target.Id && old.WorkspaceRoot == target.WorkspaceRoot && old.Title == target.Title &&
                old.Model == target.Model &&
                (old.ModelSelection?.Model ?? old.Model) == (target.ModelSelection?.Model ?? target.Model) &&
                old.InspectionAcknowledgedUtc?.ToUnixTimeMilliseconds() == target.InspectionAcknowledgedUtc?.ToUnixTimeMilliseconds() &&
                (old.PendingInspectionReason == null) == (target.PendingInspectionReason == null));
        Require(JsonSerializer.Serialize(old.ImageObservations.ToArray(), json.SessionImageObservationArray) ==
                JsonSerializer.Serialize(target.ImageObservations.ToArray(), json.SessionImageObservationArray));
        if (old.Conversation == null || old.Conversation.Messages.Count == 0)
        {
            Require(target.Conversation == null || target.Conversation.Messages.Count == 0);
            return (null, null);
        }
        static PersistedConversation Normalize(PersistedConversation value) => value with
        {
            Messages = value.Messages.Select(m => m.ToolCalls is { Count: 0 } ? m with { ToolCalls = null } : m).ToArray()
        };
        CompareElements(JsonSerializer.SerializeToElement(Normalize(old.Conversation), json.PersistedConversation),
                        JsonSerializer.SerializeToElement(Normalize(target.Conversation!), json.PersistedConversation),
                        "conversation");
        var prompt = old.Conversation.Messages[0].Content;
        var left = SessionResume.Restore(old, old.WorkspaceRoot, prompt);
        var right = SessionResume.Restore(target, target.WorkspaceRoot, prompt);
        Require(left.PermissionMigrationPending == right.PermissionMigrationPending &&
                left.RewoundTail == right.RewoundTail && (left.NeedsInspection == null) == (right.NeedsInspection == null));

        // 离线调用真实双协议适配器构造 Chat Completions 与 Responses 下一请求消息并逐项深度比对。
        var reqLeft = BuildNextRequest(left, old);
        var reqRight = BuildNextRequest(right, target);
        Require(reqLeft.Model == reqRight.Model &&
                JsonSerializer.Serialize(reqLeft.Messages.ToArray(), json.ChatMessageArray) ==
                JsonSerializer.Serialize(reqRight.Messages.ToArray(), json.ChatMessageArray));

        foreach (var api in new[] { ChatApiKind.ChatCompletions, ChatApiKind.Responses })
        {
            var projectedLeft = MicrosoftAiChatClient.ProjectMessagesForProtocol(reqLeft, api);
            var projectedRight = MicrosoftAiChatClient.ProjectMessagesForProtocol(reqRight, api);
            Require(DescribeProjectedMessages(projectedLeft) == DescribeProjectedMessages(projectedRight));
        }

        return (left, right);

        static ChatCompletionRequest BuildNextRequest(SessionRestoration restored, PersistedSession session) => new()
        {
            Model = (session.ModelSelection?.Model ?? session.Model!).ModelId,
            Messages = restored.Context.BuildRequestView(null)
                               .Select(m => m with { ToolCalls = m.ToolCalls is { Count: 0 } ? null : m.ToolCalls })
                               .ToArray()
        };
    }

    private static string DescribeProjectedMessages(IList<Microsoft.Extensions.AI.ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var msg in messages)
        {
            sb.Append("MSG:").Append(msg.Role.Value).Append('|');
            foreach (var content in msg.Contents)
            {
                switch (content)
                {
                    case TextContent text:
                        sb.Append("T:").Append(text.Text);
#pragma warning disable OPENAI001, SCME0001
                        if (text.RawRepresentation is MessageResponseItem item)
                        {
                            sb.Append("#id=").Append(item.Id ?? "");
                            if (item.Patch.TryGetValue("$.phase"u8, out string? phase))
                                sb.Append("#phase=").Append(phase);
                        }
#pragma warning restore OPENAI001, SCME0001
                        sb.Append(';');
                        break;
                    case TextReasoningContent reasoning:
                        var itemId = reasoning.AdditionalProperties?.TryGetValue("reasoningItemId", out var val) == true
                            ? val?.ToString() : "";
                        sb.Append("R:").Append(reasoning.Text ?? "")
                          .Append("#p=").Append(reasoning.ProtectedData ?? "")
                          .Append("#id=").Append(itemId).Append(';');
                        break;
                    case FunctionCallContent call:
                        sb.Append("FC:").Append(call.CallId).Append(':').Append(call.Name).Append(':');
                        if (call.Arguments != null)
                            foreach (var kv in call.Arguments.OrderBy(k => k.Key, StringComparer.Ordinal))
                                sb.Append(kv.Key).Append('=').Append(kv.Value).Append(',');
                        sb.Append(';');
                        break;
                    case FunctionResultContent res:
                        sb.Append("FR:").Append(res.CallId).Append(':').Append(res.Result).Append(';');
                        break;
                    case DataContent data:
                        sb.Append("DATA:").Append(data.MediaType).Append(':')
                          .Append(Convert.ToHexStringLower(SHA256.HashData(data.Data.Span))).Append(';');
                        break;
                    default:
                        throw new InvalidDataException($"Unsupported projected content type '{content.GetType().Name}'.");
                }
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static void CompareElements(JsonElement left, JsonElement right, string path)
    {
        if (JsonElement.DeepEquals(left, right)) return;
        if (left.ValueKind == right.ValueKind)
        {
            if (left.ValueKind == JsonValueKind.Array)
                foreach (var (index, pair) in left.EnumerateArray().Zip(right.EnumerateArray()).Index())
                    CompareElements(pair.First, pair.Second, $"{path}[{index}]");
            if (left.ValueKind == JsonValueKind.Object)
                foreach (var field in left.EnumerateObject())
                    if (right.TryGetProperty(field.Name, out var value))
                        CompareElements(field.Value, value, $"{path}.{field.Name}");
        }
        throw new InvalidDataException($"Migration mismatch at {path}: {left.ValueKind}/{right.ValueKind}.");
    }
}
