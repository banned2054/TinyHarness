using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Core.Services.Persistence;

internal sealed partial class SessionHistoryCatalog
{
    // 这些数值衡量逻辑读取与解析的 payload/字段量，不表示 SQLite 页或文件的物理读取量。
    // 图片字节累计实际投影到托管对象的身份字段；窗口载入完整图片输入时计入完整 metadata blob。
    internal long LastUnknownHostObservationPosition { get; private set; }
    internal int ContentControlEventsRead { get; private set; }
    internal int ContentControlPayloadsParsed { get; private set; }
    internal long ContentControlPayloadUtf8Bytes { get; private set; }
    internal static readonly AsyncLocal<Action?> ImageReferenceChecked = new();
    internal int ContentImageInputsValidated { get; private set; }
    internal int ContentImageAttachmentRowsValidated { get; private set; }
    internal long ContentImageMetadataUtf8Bytes { get; private set; }
    internal int ContentRunRevisionRowsRead { get; private set; }
    internal long ContentRunRevisionLogicalBytes { get; private set; }

    private SessionCatalogMetadata ReadContentMetadata(
        SqliteConnection connection, SqliteTransaction tx, long upper,
        IReadOnlyList<SessionCatalogEntry> entries, SessionContentQueryStore.ImageLocations locations,
        Dictionary<Guid, List<(string Id, ImageObservationReference Image)>> references, CancellationToken token)
    {
        string workspace;
        string initialModel;
        SessionModelIdentity? recordedInitialModel = null;
        SessionTitle title;
        DateTimeOffset created;
        string? projectId;
        SessionProjectAssignmentState assignment;
        bool hasRuns;
        string? lastError;
        int completeProtocolBoundary;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT s.workspace_root, s.initial_model_id, s.title, s.title_pending_generation, s.created_utc,
                       p.session_id, p.project_id,
                       EXISTS(SELECT 1 FROM session_run r WHERE r.session_id=s.session_id AND r.started_commit_pos <= $upper),
                       (SELECT CASE WHEN r.finished_commit_pos <= $upper THEN r.error_redacted END
                        FROM session_turn t LEFT JOIN session_run r ON r.session_id=t.session_id AND r.turn_id=t.turn_id
                             AND r.started_commit_pos <= $upper
                        WHERE t.session_id=s.session_id AND t.created_commit_pos <= $upper
                        ORDER BY t.turn_order DESC, r.run_order DESC LIMIT 1),
                       s.complete_protocol_boundary
                FROM session s LEFT JOIN session_placement p ON p.session_id=s.session_id
                WHERE s.session_id=$sid
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Session metadata is missing.");
            workspace = reader.GetString(0);
            initialModel = reader.GetString(1);
            title = new SessionTitle { Name = reader.IsDBNull(2) ? null : reader.GetString(2), Pending = reader.GetInt32(3) != 0 };
            created = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(4));
            projectId = reader.IsDBNull(6) ? null : reader.GetString(6);
            assignment = reader.IsDBNull(5) ? SessionProjectAssignmentState.PendingInitialization :
                         projectId is null ? SessionProjectAssignmentState.NoProject : SessionProjectAssignmentState.Project;
            hasRuns = reader.GetInt64(7) != 0;
            lastError = reader.IsDBNull(8) ? null : reader.GetString(8);
            completeProtocolBoundary = reader.GetInt32(9);
        }

        var models = new List<SessionModelSelection>();
        LegacyPermissionSelection? legacy = null;
        SessionPermissionSelectionV2? v2 = null;
        PermissionMigrationRecord? migration = null;
        var workItems = new List<SessionWorkItem>();
        var observations = new Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)>(StringComparer.Ordinal);
        var observationOrder = new List<string>();
        var recoveryWindows = new List<(long RecoveryCommitPos, int RewoundBoundary)>();
        var controlCount = 0;
        var controlBytes = 0L;
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT commit_position, event_kind, payload_json FROM session_control_event
                WHERE session_id=$sid AND commit_position <= $upper AND event_kind IN
                    ('model-selection','permission-selection','permission-migration','work-item','image-observation')
                    OR (session_id=$sid AND commit_position <= $upper AND event_kind='audit'
                        AND (instr(payload_json, 'session.recovered') > 0 OR (commit_position=1 AND instr(payload_json, 'session.initial-model') > 0)))
                ORDER BY commit_position, event_index
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                controlCount++;
                var json = reader.GetString(2);
                controlBytes += Encoding.UTF8.GetByteCount(json);
                switch (reader.GetString(1))
                {
                    case "model-selection":
                        var model = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionModelSelection)
                                    ?? throw new InvalidDataException("Null model selection.");
                        model.Validate();
                        models.Add(model);
                        break;
                    case "permission-selection":
                        using (var document = JsonDocument.Parse(json))
                        if (SessionStoreWriter.ReadSchemaName(document.RootElement) == SessionPermissionSelectionV2.CurrentSchema)
                        {
                            v2 = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.SessionPermissionSelectionV2)
                                 ?? throw new InvalidDataException("Null permission selection.");
                            v2.Validate();
                        }
                        else
                        {
                            legacy = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)
                                     ?? throw new InvalidDataException("Null permission selection.");
                            legacy.Validate();
                        }
                        break;
                    case "permission-migration":
                        migration = JsonSerializer.Deserialize(json, PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)
                                    ?? throw new InvalidDataException("Null permission migration.");
                        migration.Validate();
                        break;
                    case "work-item":
                        var item = JsonSerializer.Deserialize(json, SessionLogJsonContext.Default.SessionWorkItem)
                                   ?? throw new InvalidDataException("Null work item.");
                        item.Validate();
                        var index = workItems.FindIndex(existing => existing.Id == item.Id);
                        if (index < 0)
                        {
                            if (item.Revision != 1 || workItems.Count >= 128) throw new InvalidDataException("Invalid initial work-item revision.");
                            workItems.Add(item);
                        }
                        else
                        {
                            var previous = workItems[index];
                            if (item.SourceTurnId != previous.SourceTurnId || item.Revision != previous.Revision + 1)
                                throw new InvalidDataException("Invalid work-item revision chain.");
                            workItems[index] = item;
                        }
                        break;
                    case "image-observation":
                        var (id, observation, invocation) = SessionContentResumeReader.ParseImageObservationControlPayload(json);
                        SessionContentResumeReader.ApplyImageObservationEvent(observations, observationOrder, id, observation,
                                                                             reader.GetInt64(0), invocation);
                        break;
                    case "audit":
                        if (reader.GetInt64(0) == 1) recordedInitialModel ??= SessionContentResumeReader.ReadInitialModel(json, initialModel);
                        if (TryReadRecoveryBoundary(json) is { } boundary)
                            recoveryWindows.Add((reader.GetInt64(0), boundary));
                        break;
                }
            }
        }

        ValidateContentImageObservations(connection, tx, upper, completeProtocolBoundary,
            observations, observationOrder, recoveryWindows, locations, references, token);

        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT EXISTS(SELECT 1 FROM session_turn WHERE session_id=$sid AND turn_id=$turn AND created_commit_pos <= $upper),
                       EXISTS(SELECT 1 FROM session_run WHERE session_id=$sid AND run_id=$run AND started_commit_pos <= $upper)
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            var turnParameter = command.Parameters.Add("$turn", SqliteType.Text);
            var runParameter = command.Parameters.Add("$run", SqliteType.Text);
            foreach (var item in workItems)
            {
                token.ThrowIfCancellationRequested();
                turnParameter.Value = item.SourceTurnId;
                runParameter.Value = item.UpdatedRunId;
                using var reader = command.ExecuteReader();
                if (!reader.Read() || reader.GetInt64(0) == 0 || reader.GetInt64(1) == 0)
                    throw new InvalidDataException("Work item references an unknown turn or run.");
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT role FROM protocol_message WHERE session_id=$sid AND protocol_index=$index AND created_commit_pos <= $upper
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            var indexParameter = command.Parameters.Add("$index", SqliteType.Integer);
            foreach (var index in workItems.SelectMany(item => item.EvidenceMessageIndexes).Distinct())
            {
                token.ThrowIfCancellationRequested();
                indexParameter.Value = index;
                if (command.ExecuteScalar() as string != "Tool")
                    throw new InvalidDataException("Work item references unknown tool evidence.");
            }
        }

        var revisions = ReadContentRunRevisions(connection, tx, upper, entries.Select(entry => entry.RunId), token);
        ContentControlEventsRead = controlCount;
        ContentControlPayloadsParsed = controlCount;
        ContentControlPayloadUtf8Bytes = controlBytes;
        LastUnknownHostObservationPosition = observations.Values
            .Where(entry => entry.Obs.Status == ImageObservationStatus.Unknown &&
                            (entry.InvocationId is null || entry.Obs.ToolCallId is null))
            .Select(entry => entry.CommitPos).DefaultIfEmpty().Max();
        return new SessionCatalogMetadata
        {
            SessionId = _sessionId, WorkspaceRoot = workspace, Title = title, CreatedUtc = created,
            ProjectId = projectId, ProjectAssignmentState = assignment, CommitSequence = upper,
            Model = recordedInitialModel ?? models.FirstOrDefault()?.Model ?? new SessionModelIdentity(initialModel, "https://isolated.invalid/v1", ChatApiKind.ChatCompletions),
            ModelSelections = models, PermissionSelection = legacy, PermissionSelectionV2 = v2,
            PermissionMigration = migration, HasHistoricalRuns = hasRuns, LastRunError = lastError,
            RunRevisions = revisions, WorkItems = workItems, ImageInputs = [],
            ImageObservations = observationOrder.Select(id => observations[id].Obs).ToArray()
        };
    }

    private void ValidateContentImageObservations(
        SqliteConnection connection, SqliteTransaction tx, long upper, int completeProtocolBoundary,
        Dictionary<string, (SessionImageObservation Obs, long CommitPos, string? InvocationId)> observations,
        List<string> observationOrder, List<(long RecoveryCommitPos, int RewoundBoundary)> recoveryWindows,
        SessionContentQueryStore.ImageLocations locations,
        Dictionary<Guid, List<(string Id, ImageObservationReference Image)>> references, CancellationToken token)
    {
        if (observationOrder.Count == 0) return;
        var observedRuns = observationOrder.Select(id => observations[id].Obs.RunId)
            .Distinct(StringComparer.Ordinal).ToArray();
        var knownRuns = new HashSet<string>(StringComparer.Ordinal);
        ReadTextIds("SELECT run_id FROM session_run WHERE session_id=$sid AND started_commit_pos <= $upper AND run_id IN ({0})",
            observedRuns, knownRuns, token);
        foreach (var runId in observedRuns)
            if (!knownRuns.Contains(runId))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Image observation references unknown run '{runId}'.");

        foreach (var id in observationOrder)
        foreach (var image in observations[id].Obs.Images)
        {
            token.ThrowIfCancellationRequested();
            if (!references.TryGetValue(image.InputId, out var list)) references[image.InputId] = list = [];
            list.Add((id, image));
        }

        var observedInputs = references.Keys;
        var canonicalInputs = new Dictionary<Guid, (long Position, string? OriginalTurn, int LogicalIndex)>();
        using (var command = connection.CreateCommand())
        {
            token.ThrowIfCancellationRequested();
            command.Transaction = tx;
            command.CommandText = """
                SELECT m.protocol_index, m.image_input_id, m.created_commit_pos, m.role,
                       t.turn_id, t.created_commit_pos, t.user_input_content_id, p.content_id
                FROM protocol_message m
                LEFT JOIN protocol_message_part p
                  ON p.session_id=m.session_id AND p.message_id=m.message_id AND p.part_index=0
                LEFT JOIN session_turn t ON t.session_id=m.session_id AND t.image_input_id=m.image_input_id
                  AND EXISTS (SELECT 1 FROM timeline_entry u
                        WHERE u.session_id=m.session_id AND u.turn_id=t.turn_id AND u.first_commit_position=t.created_commit_pos
                          AND u.entry_kind='user' AND u.image_input_id=m.image_input_id
                          AND ((t.created_commit_pos=m.created_commit_pos AND p.content_id=t.user_input_content_id)
                            OR (t.created_commit_pos<m.created_commit_pos AND m.run_id IS NULL
                                AND EXISTS (SELECT 1 FROM session_control_event e
                                    WHERE e.session_id=t.session_id AND e.commit_position=t.created_commit_pos
                                      AND e.event_index=u.first_event_index AND e.event_kind='audit'
                                      AND e.payload_json='{"event":"image.accepted"}')
                                AND EXISTS (SELECT 1 FROM content_blob b JOIN content_blob a
                                    ON a.session_id=b.session_id AND a.content_id=t.user_input_content_id
                                    WHERE b.session_id=t.session_id AND b.content_id=p.content_id
                                      AND b.source_owner_id='msg:' || m.message_id || ':part:0'
                                      AND a.source_owner_id='turn:' || t.turn_id AND a.source_scope='user_input'
                                      AND b.source_scope='user_input' AND b.sha256=a.sha256))))
                WHERE m.session_id=$sid AND m.created_commit_pos <= $upper AND m.protocol_index < $boundary
                    AND ($hasRecovery OR m.image_input_id IS NOT NULL) ORDER BY m.protocol_index
                """;
            command.Parameters.AddWithValue("$hasRecovery", recoveryWindows.Count != 0);
            var visibleCount = 0;
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$upper", upper);
            command.Parameters.AddWithValue("$boundary", completeProtocolBoundary);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var protocolIndex = reader.GetInt32(0);
                var createdPosition = reader.GetInt64(2);
                if (recoveryWindows.Any(window => window.RecoveryCommitPos > createdPosition &&
                                                  protocolIndex >= window.RewoundBoundary))
                    continue;
                // 回退保留物理位置，追加输入按未回退的完整消息计数。
                var logicalIndex = recoveryWindows.Count == 0 ? protocolIndex : visibleCount++;
                if (reader.IsDBNull(1) || !Guid.TryParseExact(reader.GetString(1), "N", out var inputId) ||
                    !references.ContainsKey(inputId)) continue;
                if (reader.GetString(3) != "User")
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Canonical image input '{inputId:N}' requires a user message.");
                if (!reader.IsDBNull(4) && reader.GetInt64(5) < createdPosition)
                {
                    // 延迟提交使用两个独立正文，必须分别校验实际字节及其确定性身份。
                    try
                    {
                        SessionContentBlobStore.Read(connection, tx, _sessionId, new SessionContentBlobRef(_sessionId, reader.GetString(6)));
                        SessionContentBlobStore.Read(connection, tx, _sessionId, new SessionContentBlobRef(_sessionId, reader.GetString(7)));
                    }
                    catch (Exception ex) when (ex is SessionStoreDatabaseException or DecoderFallbackException)
                    {
                        throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                            $"Deferred image input '{inputId:N}' failed content validation.", ex);
                    }
                }
                if (!canonicalInputs.TryAdd(inputId, (createdPosition, reader.IsDBNull(4) ? null : reader.GetString(4), logicalIndex)))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Session '{_sessionId}' repeats canonical image input '{inputId:N}'.");
            }
        }

        var missingInputs = observedInputs.Where(input => !canonicalInputs.ContainsKey(input)).ToArray();
        if (missingInputs.Length > 0)
            throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                $"Image observation references non-canonical or unknown image input '{missingInputs[0]:N}'.");

        locations.EnsureLoaded(connection, tx, token);

        var expected = new Dictionary<(Guid Input, Guid Attachment), UserImageAttachment>();
        foreach (var inputId in observedInputs)
        {
            token.ThrowIfCancellationRequested();
            var inputHex = inputId.ToString("N");
            var blobId = locations.Get(inputHex).ContentId;
            var metadata = SessionContentResumeReader.ReadImageInputReferenceMetadata(connection, tx, _sessionId,
                                                                                     inputHex, blobId, token);
            var (position, originalTurn, logicalIndex) = canonicalInputs[inputId];
            if (metadata.AmendmentId is null ? originalTurn != metadata.TurnId :
                originalTurn is not null || !MatchesAmendment(position, metadata.TurnId, metadata.AmendmentId, inputHex, logicalIndex))
                throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                    $"Canonical image input '{inputHex}' has inconsistent turn or amendment ownership.");
            ContentImageMetadataUtf8Bytes += metadata.LogicalUtf8Bytes;
            ContentImageInputsValidated++;
            foreach (var attachment in metadata.Attachments)
                expected.Add((inputId, attachment.Id), attachment);

            foreach (var (observationId, image) in references[inputId])
            {
                token.ThrowIfCancellationRequested();
                if (!metadata.Attachments.Any(attachment => attachment.Id == image.ImageId &&
                        attachment.Number == image.Number &&
                        string.Equals(attachment.Sha256, image.Sha256, StringComparison.Ordinal)))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Image observation '{observationId}' references an attachment that does not match canonical image input metadata.");
                ImageReferenceChecked.Value?.Invoke();
            }
        }

        // 附件主键按 attachment_id 排列，按会话扫描一次再与观察涉及的输入对账。
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = """
                SELECT input_id, attachment_id, mime_type, byte_length, sha256, state
                FROM session_attachment WHERE session_id=$sid
                """;
            command.Parameters.AddWithValue("$sid", _sessionId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                var inputId = Guid.ParseExact(reader.GetString(0), "N");
                if (!references.ContainsKey(inputId)) continue;
                var attachmentId = Guid.ParseExact(reader.GetString(1), "N");
                if (!expected.Remove((inputId, attachmentId), out var attachment))
                    throw new SessionContentStoreException(SessionContentErrorCategory.DataCorruption,
                        $"Unexpected attachment '{attachmentId:N}' for image input '{inputId:N}'.");
                if (reader.GetString(5) != "active" || reader.GetString(2) != attachment.MimeType ||
                    reader.GetInt32(3) != attachment.ByteLength ||
                    !string.Equals(reader.GetString(4), attachment.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new SessionContentStoreException(SessionContentErrorCategory.AttachmentMissingOrDamaged,
                        $"Image input attachment '{attachmentId:N}' does not match its active session_attachment row.");
                ContentImageAttachmentRowsValidated++;
            }
        }
        if (expected.Count != 0)
            throw new SessionContentStoreException(SessionContentErrorCategory.AttachmentMissingOrDamaged,
                $"Missing attachment '{expected.Keys.First().Attachment:N}' in session '{_sessionId}'.");

        bool MatchesAmendment(long position, string turnId, string amendmentId, string inputHex, int logicalIndex)
        {
            using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                SELECT 1 FROM session_control_event e JOIN session_run r
                  ON r.session_id=e.session_id AND r.run_id=json_extract(e.payload_json,'$.runId')
                JOIN timeline_entry u ON u.session_id=e.session_id AND u.display_entry_id=$sid || ':image-input:' || $input
                JOIN session_control_event a ON a.session_id=u.session_id AND a.commit_position=u.first_commit_position
                WHERE e.session_id=$sid AND e.commit_position=$pos AND e.event_kind='run-amendment'
                  AND u.turn_id=$turn AND u.image_input_id=$input AND u.entry_kind='user'
                  AND a.event_kind='run-amendment' AND a.commit_position <= e.commit_position
                  AND json_extract(a.payload_json,'$.canonicalMessageIndex') IS NULL
                  AND json_extract(a.payload_json,'$.id')=$amendment AND json_extract(a.payload_json,'$.turnId')=$turn
                  AND json_extract(a.payload_json,'$.runId')=r.run_id
                  AND replace(json_extract(a.payload_json,'$.imageInputId'),'-','')=$input
                  AND r.turn_id=$turn AND json_extract(e.payload_json,'$.turnId')=$turn
                  AND json_extract(e.payload_json,'$.id')=$amendment
                  AND replace(json_extract(e.payload_json,'$.imageInputId'),'-','')=$input
                  AND json_type(e.payload_json,'$.canonicalMessageIndex')='integer'
                  AND json_extract(e.payload_json,'$.canonicalMessageIndex')=$logical
                """;
            command.Parameters.AddWithValue("$logical", logicalIndex);
            command.Parameters.AddWithValue("$sid", _sessionId);
            command.Parameters.AddWithValue("$pos", position);
            command.Parameters.AddWithValue("$turn", turnId);
            command.Parameters.AddWithValue("$amendment", amendmentId);
            command.Parameters.AddWithValue("$input", inputHex);
            return command.ExecuteScalar() is not null;
        }

        void ReadTextIds(string sql, IReadOnlyCollection<string> ids, HashSet<string> results, CancellationToken cancellationToken)
        {
            foreach (var batch in ids.Chunk(400))
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var command = connection.CreateCommand();
                command.Transaction = tx;
                var parameters = AddIds(command, batch);
                command.CommandText = string.Format(CultureInfo.InvariantCulture, sql, parameters);
                command.Parameters.AddWithValue("$sid", _sessionId);
                command.Parameters.AddWithValue("$upper", upper);
                using var reader = command.ExecuteReader();
                while (reader.Read()) results.Add(reader.GetString(0));
            }
        }

        static string AddIds(SqliteCommand command, IEnumerable<string> ids)
        {
            var names = new List<string>();
            foreach (var id in ids)
            {
                var name = $"$id{names.Count}";
                command.Parameters.AddWithValue(name, id);
                names.Add(name);
            }
            return string.Join(",", names);
        }
    }

    private static int? TryReadRecoveryBoundary(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("event", out var eventElement) ||
            eventElement.ValueKind != JsonValueKind.String ||
            eventElement.GetString() != "session.recovered" ||
            !root.TryGetProperty("rewoundBoundary", out var boundaryElement))
            return null;
        if (boundaryElement.ValueKind == JsonValueKind.Number && boundaryElement.TryGetInt32(out var number)) return number;
        return boundaryElement.ValueKind == JsonValueKind.String &&
               int.TryParse(boundaryElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out number)
            ? number
            : null;
    }

    private List<SessionRunRevision> ReadContentRunRevisions(SqliteConnection connection, SqliteTransaction tx,
        long upper, IEnumerable<string?> runIds, CancellationToken token)
    {
        var revisions = new List<SessionRunRevision>();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT model_selection_revision FROM session_run WHERE session_id=$sid AND run_id=$run AND started_commit_pos <= $upper";
        command.Parameters.AddWithValue("$sid", _sessionId);
        command.Parameters.AddWithValue("$upper", upper);
        var runParameter = command.Parameters.Add("$run", SqliteType.Text);
        foreach (var runId in runIds.Where(id => id is not null).Distinct(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            runParameter.Value = runId!;
            using var reader = command.ExecuteReader();
            if (reader.Read())
            {
                revisions.Add(new SessionRunRevision(runId!, reader.IsDBNull(0) ? null : reader.GetInt64(0)));
                ContentRunRevisionRowsRead++;
                ContentRunRevisionLogicalBytes += Encoding.UTF8.GetByteCount(runId!) + (reader.IsDBNull(0) ? 0 : sizeof(long));
            }
        }
        return revisions;
    }
}
