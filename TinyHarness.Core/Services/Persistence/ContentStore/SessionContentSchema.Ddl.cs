namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal static partial class SessionContentSchema
{
    /// <summary>
    ///     <para>与 <see cref="SessionStoreDatabase" /> 冻结 v2 完全一致的标准建表 DDL，用于构建内存对照基准。</para>
    ///     <para>Canonical v2 DDL matching frozen <see cref="SessionStoreDatabase" />, used to build the in-memory reference snapshot.</para>
    /// </summary>
    internal const string CanonicalV2SchemaSql = """
        CREATE TABLE IF NOT EXISTS store_meta (
            key   TEXT NOT NULL PRIMARY KEY,
            value TEXT NOT NULL,
            CHECK (typeof(key) = 'text'),
            CHECK (typeof(value) = 'text')
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS project (
            id          TEXT    NOT NULL PRIMARY KEY,
            name        TEXT    NOT NULL,
            root_path   TEXT    NOT NULL,
            root_key    TEXT    NOT NULL,
            revision    INTEGER NOT NULL,
            is_deleting INTEGER NOT NULL DEFAULT 0,
            created_utc INTEGER NOT NULL,
            updated_utc INTEGER NOT NULL,
            CHECK (typeof(id) = 'text' AND length(id) = 32),
            CHECK (typeof(name) = 'text' AND length(name) BETWEEN 1 AND 200),
            CHECK (typeof(root_path) = 'text' AND length(root_path) BETWEEN 1 AND 2048),
            CHECK (typeof(root_key) = 'text' AND length(root_key) BETWEEN 1 AND 2048),
            CHECK (typeof(revision) = 'integer' AND revision >= 1),
            CHECK (typeof(is_deleting) = 'integer' AND is_deleting IN (0, 1)),
            CHECK (typeof(created_utc) = 'integer'),
            CHECK (typeof(updated_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE UNIQUE INDEX IF NOT EXISTS ux_project_root_key ON project (root_key);

        CREATE TABLE IF NOT EXISTS project_order (
            project_id TEXT    NOT NULL PRIMARY KEY,
            position   INTEGER NOT NULL,
            CHECK (typeof(project_id) = 'text' AND length(project_id) = 32),
            CHECK (typeof(position) = 'integer' AND position >= 0)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS pinned_project (
            project_id TEXT    NOT NULL PRIMARY KEY,
            position   INTEGER NOT NULL,
            CHECK (typeof(project_id) = 'text' AND length(project_id) = 32),
            CHECK (typeof(position) = 'integer' AND position >= 0)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS pinned_session (
            session_id TEXT    NOT NULL PRIMARY KEY,
            position   INTEGER NOT NULL,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32),
            CHECK (typeof(position) = 'integer' AND position >= 0)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS archived_session (
            session_id TEXT NOT NULL PRIMARY KEY,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS session_order (
            session_id TEXT    NOT NULL PRIMARY KEY,
            position   INTEGER NOT NULL,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32),
            CHECK (typeof(position) = 'integer' AND position >= 0)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS session_placement (
            session_id  TEXT    NOT NULL PRIMARY KEY,
            project_id  TEXT    NULL REFERENCES project (id) ON DELETE RESTRICT,
            updated_utc INTEGER NOT NULL,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32),
            CHECK (project_id IS NULL OR typeof(project_id) = 'text'),
            CHECK (typeof(updated_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_session_placement_project
            ON session_placement (project_id, session_id);

        CREATE TABLE IF NOT EXISTS collapsed_group (
            group_key TEXT NOT NULL PRIMARY KEY,
            CHECK (typeof(group_key) = 'text' AND length(group_key) >= 1)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS session_tombstone (
            session_id    TEXT    NOT NULL PRIMARY KEY,
            state         TEXT    NOT NULL,
            requested_utc INTEGER NOT NULL,
            updated_utc   INTEGER NOT NULL,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32),
            CHECK (typeof(state) = 'text' AND state IN ('pending', 'deleted')),
            CHECK (typeof(requested_utc) = 'integer'),
            CHECK (typeof(updated_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS ix_session_tombstone_state
            ON session_tombstone (state, session_id);
        """;

    /// <summary>
    ///     <para>冻结的 v2 → v3 升级 DDL（19 张表、7 个索引、20 个触发器）。</para>
    ///     <para>Frozen v2-to-v3 upgrade DDL (19 tables, 7 indexes, 20 triggers).</para>
    /// </summary>
    internal const string V3UpgradeSql = """
        CREATE TABLE session (
            session_id                           TEXT    NOT NULL PRIMARY KEY,
            workspace_root                       TEXT    NOT NULL,
            initial_model_id                     TEXT    NOT NULL,
            title                                TEXT    NULL,
            title_pending_generation             INTEGER NOT NULL DEFAULT 1,
            last_commit_position                 INTEGER NOT NULL DEFAULT 0,
            complete_protocol_boundary           INTEGER NOT NULL DEFAULT 0,
            acknowledged_through_commit_position INTEGER NOT NULL DEFAULT 0,
            active_run_id                        TEXT    NULL,
            created_utc                          INTEGER NOT NULL,
            updated_utc                          INTEGER NOT NULL,
            last_activity_utc                    INTEGER NOT NULL,
            legacy_source_fingerprint            TEXT    NULL,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32 AND session_id NOT GLOB '*[^0-9a-f]*'),
            CHECK (typeof(workspace_root) = 'text' AND length(workspace_root) BETWEEN 1 AND 2048),
            CHECK (typeof(initial_model_id) = 'text' AND length(initial_model_id) >= 1),
            CHECK (title_pending_generation IN (0, 1)),
            CHECK (last_commit_position >= 0),
            CHECK (complete_protocol_boundary >= 0),
            CHECK (acknowledged_through_commit_position >= 0 AND acknowledged_through_commit_position <= last_commit_position),
            CHECK (typeof(created_utc) = 'integer'),
            CHECK (typeof(updated_utc) = 'integer'),
            CHECK (typeof(last_activity_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE TABLE commit_batch (
            session_id       TEXT    NOT NULL,
            commit_position  INTEGER NOT NULL,
            commit_id        TEXT    NOT NULL,
            event_count      INTEGER NOT NULL,
            payload_sha256   TEXT    NOT NULL,
            written_utc      INTEGER NOT NULL,
            legacy_batch_id  TEXT    NULL,
            PRIMARY KEY (session_id, commit_position),
            UNIQUE (session_id, commit_id),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            CHECK (commit_position >= 1),
            CHECK (typeof(commit_id) = 'text' AND length(commit_id) BETWEEN 1 AND 128),
            CHECK (event_count >= 1),
            CHECK (typeof(payload_sha256) = 'text' AND length(payload_sha256) = 64 AND payload_sha256 NOT GLOB '*[^0-9a-f]*'),
            CHECK (typeof(written_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE TABLE batch_event_slot (
            session_id      TEXT    NOT NULL,
            commit_position INTEGER NOT NULL,
            event_index     INTEGER NOT NULL,
            event_id        TEXT    NOT NULL,
            event_table     TEXT    NOT NULL,
            PRIMARY KEY (session_id, commit_position, event_index),
            UNIQUE (session_id, event_id),
            UNIQUE (session_id, commit_position, event_index, event_id),
            FOREIGN KEY (session_id, commit_position) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (event_table IN (
                'tool_call_event', 'session_control_event', 'protocol_message',
                'inspection_acknowledgement', 'context_checkpoint', 'session_lifecycle'
            ))
        ) WITHOUT ROWID;

        CREATE TABLE content_blob (
            session_id      TEXT    NOT NULL,
            content_id      TEXT    NOT NULL,
            source_scope    TEXT    NOT NULL,
            source_owner_id TEXT    NOT NULL,
            body_text       TEXT    NOT NULL,
            byte_length     INTEGER NOT NULL,
            sha256          TEXT    NOT NULL,
            created_utc     INTEGER NOT NULL,
            PRIMARY KEY (session_id, content_id),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            CHECK (typeof(session_id) = 'text' AND length(session_id) = 32 AND session_id NOT GLOB '*[^0-9a-f]*'),
            CHECK (typeof(content_id) = 'text' AND length(content_id) BETWEEN 1 AND 128),
            CHECK (source_scope IN (
                'user_input', 'assistant_text', 'assistant_reasoning', 'protocol_opaque',
                'tool_arguments', 'tool_protocol_result', 'tool_ui_result',
                'tool_stdout', 'tool_stderr', 'tool_patch_diff',
                'audit_summary', 'compaction_summary', 'project_instructions'
            )),
            CHECK (typeof(source_owner_id) = 'text' AND length(source_owner_id) >= 3 AND instr(source_owner_id, ':') > 1),
            CHECK (typeof(body_text) = 'text'),
            CHECK (typeof(byte_length) = 'integer' AND byte_length >= 0),
            CHECK (typeof(sha256) = 'text' AND length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9a-f]*'),
            CHECK (typeof(created_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE TABLE session_image_input (
            session_id         TEXT    NOT NULL,
            input_id           TEXT    NOT NULL,
            model_epoch        INTEGER NOT NULL,
            created_commit_pos INTEGER NOT NULL,
            created_utc        INTEGER NOT NULL,
            PRIMARY KEY (session_id, input_id),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, created_commit_pos) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (typeof(input_id) = 'text' AND length(input_id) = 32 AND input_id NOT GLOB '*[^0-9a-f]*'),
            CHECK (model_epoch >= 0),
            CHECK (typeof(created_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE TABLE session_turn (
            session_id             TEXT    NOT NULL,
            turn_id                TEXT    NOT NULL,
            turn_order             INTEGER NOT NULL,
            user_input_content_id  TEXT    NOT NULL,
            image_input_id         TEXT    NULL,
            created_commit_pos     INTEGER NOT NULL,
            created_utc            INTEGER NOT NULL,
            PRIMARY KEY (session_id, turn_id),
            UNIQUE (session_id, turn_order),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, user_input_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, image_input_id) REFERENCES session_image_input (session_id, input_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, created_commit_pos) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (typeof(turn_id) = 'text' AND length(turn_id) >= 1),
            CHECK (turn_order >= 0)
        ) WITHOUT ROWID;

        CREATE TABLE session_run (
            session_id               TEXT    NOT NULL,
            turn_id                  TEXT    NOT NULL,
            run_id                   TEXT    NOT NULL,
            run_order                INTEGER NOT NULL,
            model_selection_revision INTEGER NULL,
            status                   TEXT    NULL,
            is_detached_by_recovery  INTEGER NOT NULL DEFAULT 0,
            error_redacted           TEXT    NULL,
            final_message_id         TEXT    NULL,
            steps                    INTEGER NOT NULL DEFAULT 0,
            tool_executions          INTEGER NOT NULL DEFAULT 0,
            started_commit_pos       INTEGER NOT NULL,
            finished_commit_pos      INTEGER NULL,
            started_utc              INTEGER NOT NULL,
            finished_utc             INTEGER NULL,
            PRIMARY KEY (session_id, run_id),
            UNIQUE (session_id, turn_id, run_id),
            UNIQUE (session_id, turn_id, run_order),
            FOREIGN KEY (session_id, turn_id) REFERENCES session_turn (session_id, turn_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, started_commit_pos) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, finished_commit_pos) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (typeof(run_id) = 'text' AND length(run_id) >= 1),
            CHECK (run_order >= 0),
            CHECK (is_detached_by_recovery IN (0, 1)),
            CHECK (steps >= 0 AND tool_executions >= 0),
            CHECK (finished_commit_pos IS NULL OR finished_commit_pos >= started_commit_pos)
        ) WITHOUT ROWID;

        CREATE TABLE protocol_message (
            session_id           TEXT    NOT NULL,
            message_id           TEXT    NOT NULL,
            protocol_index       INTEGER NOT NULL,
            run_id               TEXT    NULL,
            role                 TEXT    NOT NULL,
            tool_call_id         TEXT    NULL,
            tool_name            TEXT    NULL,
            image_input_id       TEXT    NULL,
            created_commit_pos   INTEGER NOT NULL,
            created_event_index  INTEGER NOT NULL,
            event_id             TEXT    NOT NULL,
            PRIMARY KEY (session_id, message_id),
            UNIQUE (session_id, protocol_index),
            UNIQUE (session_id, event_id),
            UNIQUE (session_id, created_commit_pos, created_event_index),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, run_id) REFERENCES session_run (session_id, run_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, image_input_id) REFERENCES session_image_input (session_id, input_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, created_commit_pos, created_event_index, event_id) REFERENCES batch_event_slot (session_id, commit_position, event_index, event_id) ON DELETE RESTRICT,
            CHECK (typeof(message_id) = 'text' AND length(message_id) >= 1),
            CHECK (protocol_index >= 0),
            CHECK (created_event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (role IN ('System', 'User', 'Assistant', 'Tool')),
            CHECK (role != 'Tool' OR (tool_call_id IS NOT NULL AND length(tool_call_id) >= 1))
        ) WITHOUT ROWID;

        CREATE TABLE tool_call (
            session_id                             TEXT    NOT NULL,
            turn_id                                TEXT    NOT NULL,
            run_id                                 TEXT    NOT NULL,
            invocation_id                          TEXT    NOT NULL,
            invocation_id_is_synthetic             INTEGER NOT NULL DEFAULT 0,
            call_id                                TEXT    NOT NULL,
            declaration_ordinal                    INTEGER NOT NULL,
            round_index                            INTEGER NOT NULL,
            tool_name                              TEXT    NOT NULL,
            capability                             TEXT    NULL,
            side_effects                           INTEGER NOT NULL DEFAULT 0,
            display_entry_id                       TEXT    NOT NULL,
            arguments_content_id                   TEXT    NULL,
            protocol_result_content_id             TEXT    NULL,
            ui_result_content_id                   TEXT    NULL,
            stdout_content_id                      TEXT    NULL,
            stderr_content_id                      TEXT    NULL,
            lifecycle                              TEXT    NOT NULL,
            outcome                                TEXT    NOT NULL,
            business_succeeded                     INTEGER NULL,
            authorization_status                   TEXT    NOT NULL,
            has_durable_intent                     INTEGER NOT NULL DEFAULT 0,
            requires_mcp_image_observation_intent  INTEGER NOT NULL DEFAULT 0,
            has_mcp_image_observation_intent       INTEGER NOT NULL DEFAULT 0,
            not_started_reason                     TEXT    NULL,
            preparation_error                      TEXT    NULL,
            approval_outcome                       TEXT    NULL,
            pending_inspection_reason              TEXT    NULL,
            exit_code                              INTEGER NULL,
            timed_out                              INTEGER NOT NULL DEFAULT 0,
            output_truncated                       INTEGER NOT NULL DEFAULT 0,
            output_incomplete                      INTEGER NOT NULL DEFAULT 0,
            output_warning                         TEXT    NULL,
            last_outcome_commit_position           INTEGER NOT NULL,
            row_version                            INTEGER NOT NULL DEFAULT 1,
            PRIMARY KEY (session_id, run_id, invocation_id),
            UNIQUE (session_id, run_id, declaration_ordinal),
            UNIQUE (session_id, display_entry_id),
            UNIQUE (session_id, run_id, invocation_id, display_entry_id),
            FOREIGN KEY (session_id, turn_id, run_id) REFERENCES session_run (session_id, turn_id, run_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, arguments_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, protocol_result_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, ui_result_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, stdout_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, stderr_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, last_outcome_commit_position) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (typeof(invocation_id) = 'text' AND length(invocation_id) >= 1),
            CHECK (invocation_id_is_synthetic IN (0, 1)),
            CHECK (typeof(call_id) = 'text' AND length(call_id) >= 1),
            CHECK (declaration_ordinal >= 0 AND round_index >= 0),
            CHECK (typeof(tool_name) = 'text' AND length(tool_name) >= 1),
            CHECK (typeof(display_entry_id) = 'text' AND length(display_entry_id) >= 1),
            CHECK (side_effects IN (0, 1)),
            CHECK (lifecycle IN ('Declared', 'Prepared', 'Authorized', 'IntentCommitted', 'Settled')),
            CHECK (outcome IN ('Pending', 'KnownNotStarted', 'ConfirmedResult', 'UnknownResult', 'Corrupted')),
            CHECK (business_succeeded IS NULL OR business_succeeded IN (0, 1)),
            CHECK (authorization_status IN ('None', 'NotRequired', 'PolicyAutoAllowed', 'ExplicitlyAllowed', 'ExplicitlyDenied')),
            CHECK (has_durable_intent IN (0, 1)),
            CHECK (requires_mcp_image_observation_intent IN (0, 1)),
            CHECK (has_mcp_image_observation_intent IN (0, 1)),
            CHECK (timed_out IN (0, 1) AND output_truncated IN (0, 1) AND output_incomplete IN (0, 1)),
            CHECK (row_version >= 1)
        ) WITHOUT ROWID;

        CREATE TABLE protocol_message_part (
            session_id          TEXT    NOT NULL,
            message_id          TEXT    NOT NULL,
            part_index          INTEGER NOT NULL,
            part_kind           TEXT    NOT NULL,
            content_id          TEXT    NULL,
            protocol_item_id    TEXT    NULL,
            phase               TEXT    NULL,
            opaque_sha256       TEXT    NULL,
            run_id              TEXT    NULL,
            invocation_id       TEXT    NULL,
            tool_call_id        TEXT    NULL,
            tool_name           TEXT    NULL,
            PRIMARY KEY (session_id, message_id, part_index),
            FOREIGN KEY (session_id, message_id) REFERENCES protocol_message (session_id, message_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, run_id, invocation_id) REFERENCES tool_call (session_id, run_id, invocation_id) ON DELETE RESTRICT,
            CHECK (part_index >= 0),
            CHECK (part_kind IN ('text', 'assistant_text_item', 'reasoning', 'opaque_reasoning', 'tool_call_declaration', 'tool_result')),
            CHECK (opaque_sha256 IS NULL OR (length(opaque_sha256) = 64 AND opaque_sha256 NOT GLOB '*[^0-9a-f]*')),
            CHECK ((run_id IS NULL) = (invocation_id IS NULL)),
            CHECK (part_kind NOT IN ('tool_call_declaration', 'tool_result') OR (run_id IS NOT NULL AND invocation_id IS NOT NULL))
        ) WITHOUT ROWID;

        CREATE TABLE tool_call_event (
            session_id       TEXT    NOT NULL,
            commit_position  INTEGER NOT NULL,
            event_index      INTEGER NOT NULL,
            event_id         TEXT    NOT NULL,
            run_id           TEXT    NOT NULL,
            invocation_id    TEXT    NOT NULL,
            event_kind       TEXT    NOT NULL,
            outcome_after    TEXT    NOT NULL,
            payload_json     TEXT    NOT NULL,
            PRIMARY KEY (session_id, commit_position, event_index),
            UNIQUE (session_id, event_id),
            FOREIGN KEY (session_id, commit_position, event_index, event_id) REFERENCES batch_event_slot (session_id, commit_position, event_index, event_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, run_id, invocation_id) REFERENCES tool_call (session_id, run_id, invocation_id) ON DELETE RESTRICT,
            CHECK (event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (event_kind IN ('Declared', 'Prepared', 'Authorized', 'IntentCommitted', 'KnownNotStarted', 'ConfirmedResult', 'UnknownResult')),
            CHECK (outcome_after IN ('Pending', 'KnownNotStarted', 'ConfirmedResult', 'UnknownResult', 'Corrupted'))
        ) WITHOUT ROWID;

        CREATE TABLE tool_patch_file (
            session_id       TEXT    NOT NULL,
            run_id           TEXT    NOT NULL,
            invocation_id    TEXT    NOT NULL,
            file_index       INTEGER NOT NULL,
            target_path      TEXT    NOT NULL,
            operation        TEXT    NOT NULL,
            patch_state      TEXT    NOT NULL,
            diff_content_id  TEXT    NULL,
            PRIMARY KEY (session_id, run_id, invocation_id, file_index),
            FOREIGN KEY (session_id, run_id, invocation_id) REFERENCES tool_call (session_id, run_id, invocation_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, diff_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            CHECK (file_index >= 0),
            CHECK (typeof(target_path) = 'text' AND length(target_path) >= 1),
            CHECK (operation IN ('create', 'modify', 'delete', 'rename')),
            CHECK (patch_state IN ('confirmed', 'unknown'))
        ) WITHOUT ROWID;

        CREATE TABLE inspection_acknowledgement (
            session_id                           TEXT    NOT NULL,
            acknowledgement_id                   TEXT    NOT NULL,
            commit_position                      INTEGER NOT NULL,
            event_index                          INTEGER NOT NULL,
            event_id                             TEXT    NOT NULL,
            acknowledged_through_commit_position INTEGER NOT NULL,
            acknowledged_utc                     INTEGER NOT NULL,
            PRIMARY KEY (session_id, acknowledgement_id),
            UNIQUE (session_id, event_id),
            UNIQUE (session_id, commit_position, event_index),
            FOREIGN KEY (session_id, commit_position, event_index, event_id) REFERENCES batch_event_slot (session_id, commit_position, event_index, event_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, acknowledged_through_commit_position) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            CHECK (typeof(acknowledgement_id) = 'text' AND length(acknowledgement_id) >= 1),
            CHECK (event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (acknowledged_through_commit_position >= 1 AND acknowledged_through_commit_position < commit_position),
            CHECK (typeof(acknowledged_utc) = 'integer')
        ) WITHOUT ROWID;

        CREATE TABLE model_request (
            session_id                 TEXT    NOT NULL,
            request_id                 TEXT    NOT NULL,
            run_id                     TEXT    NULL,
            request_kind               TEXT    NOT NULL,
            model_id                   TEXT    NOT NULL,
            protocol                   TEXT    NOT NULL,
            outcome                    TEXT    NOT NULL,
            started_utc                INTEGER NOT NULL,
            ended_utc                  INTEGER NOT NULL,
            raw_input_tokens           INTEGER NULL,
            raw_cached_input_tokens    INTEGER NULL,
            raw_output_tokens          INTEGER NULL,
            raw_reasoning_tokens       INTEGER NULL,
            usage_trust_level          TEXT    NOT NULL,
            estimated_budget_tokens    INTEGER NULL,
            PRIMARY KEY (session_id, request_id),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, run_id) REFERENCES session_run (session_id, run_id) ON DELETE RESTRICT,
            CHECK (typeof(request_id) = 'text' AND length(request_id) >= 1),
            CHECK (request_kind IN ('primary', 'compaction', 'vision', 'subagent', 'retry')),
            CHECK (protocol IN ('chat-completions', 'responses')),
            CHECK (usage_trust_level IN ('verified', 'missing', 'inconsistent', 'partial')),
            CHECK (ended_utc >= started_utc)
        ) WITHOUT ROWID;

        CREATE TABLE context_checkpoint (
            session_id               TEXT    NOT NULL,
            checkpoint_id            TEXT    NOT NULL,
            checkpoint_ordinal       INTEGER NOT NULL,
            fold_start_message_index INTEGER NOT NULL,
            fold_end_message_index   INTEGER NOT NULL,
            model_selection_revision INTEGER NULL,
            summary_content_id       TEXT    NOT NULL,
            status                   TEXT    NOT NULL,
            created_commit_pos       INTEGER NOT NULL,
            created_event_index      INTEGER NOT NULL,
            event_id                 TEXT    NOT NULL,
            PRIMARY KEY (session_id, checkpoint_id),
            UNIQUE (session_id, checkpoint_ordinal),
            UNIQUE (session_id, event_id),
            UNIQUE (session_id, created_commit_pos, created_event_index),
            FOREIGN KEY (session_id) REFERENCES session (session_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, summary_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, created_commit_pos, created_event_index, event_id) REFERENCES batch_event_slot (session_id, commit_position, event_index, event_id) ON DELETE RESTRICT,
            CHECK (checkpoint_ordinal >= 1),
            CHECK (created_event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (fold_start_message_index >= 0 AND fold_end_message_index > fold_start_message_index),
            CHECK (status IN ('active', 'superseded', 'invalidated'))
        ) WITHOUT ROWID;

        CREATE TABLE context_checkpoint_retained_span (
            session_id           TEXT    NOT NULL,
            checkpoint_id        TEXT    NOT NULL,
            span_index           INTEGER NOT NULL,
            message_id           TEXT    NOT NULL,
            protocol_index       INTEGER NOT NULL,
            offset_unit          TEXT    NOT NULL,
            start_offset         INTEGER NOT NULL,
            end_offset           INTEGER NOT NULL,
            excerpt_sha256       TEXT    NOT NULL,
            PRIMARY KEY (session_id, checkpoint_id, span_index),
            FOREIGN KEY (session_id, checkpoint_id) REFERENCES context_checkpoint (session_id, checkpoint_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, message_id) REFERENCES protocol_message (session_id, message_id) ON DELETE RESTRICT,
            CHECK (span_index >= 0),
            CHECK (offset_unit IN ('utf16_code_unit', 'utf8_byte')),
            CHECK (start_offset >= 0 AND end_offset >= start_offset),
            CHECK (length(excerpt_sha256) = 64 AND excerpt_sha256 NOT GLOB '*[^0-9a-f]*')
        ) WITHOUT ROWID;

        CREATE TABLE timeline_entry (
            session_id                    TEXT    NOT NULL,
            display_entry_id              TEXT    NOT NULL,
            first_commit_position         INTEGER NOT NULL,
            first_event_index             INTEGER NOT NULL,
            last_settled_commit_position  INTEGER NOT NULL,
            row_version                   INTEGER NOT NULL DEFAULT 1,
            turn_id                       TEXT    NOT NULL,
            run_id                        TEXT    NULL,
            invocation_id                 TEXT    NULL,
            entry_kind                    TEXT    NOT NULL,
            summary_text                  TEXT    NULL,
            primary_content_id            TEXT    NULL,
            reasoning_content_id          TEXT    NULL,
            image_input_id                TEXT    NULL,
            PRIMARY KEY (session_id, display_entry_id),
            UNIQUE (session_id, first_commit_position, first_event_index),
            FOREIGN KEY (session_id, first_commit_position) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, last_settled_commit_position) REFERENCES commit_batch (session_id, commit_position) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, turn_id) REFERENCES session_turn (session_id, turn_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, turn_id, run_id) REFERENCES session_run (session_id, turn_id, run_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, run_id, invocation_id, display_entry_id) REFERENCES tool_call (session_id, run_id, invocation_id, display_entry_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, primary_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, reasoning_content_id) REFERENCES content_blob (session_id, content_id) ON DELETE RESTRICT,
            FOREIGN KEY (session_id, image_input_id) REFERENCES session_image_input (session_id, input_id) ON DELETE RESTRICT,
            CHECK (typeof(display_entry_id) = 'text' AND length(display_entry_id) >= 1),
            CHECK (first_event_index >= 0),
            CHECK (last_settled_commit_position >= first_commit_position),
            CHECK (row_version >= 1),
            CHECK (entry_kind IN ('user', 'process', 'final', 'tool', 'project-instructions')),
            CHECK (
                (entry_kind = 'tool' AND run_id IS NOT NULL AND invocation_id IS NOT NULL) OR
                (entry_kind IN ('process', 'final') AND run_id IS NOT NULL AND invocation_id IS NULL) OR
                (entry_kind = 'user' AND run_id IS NULL AND invocation_id IS NULL) OR
                (entry_kind = 'project-instructions' AND invocation_id IS NULL)
            )
        ) WITHOUT ROWID;

        CREATE TABLE session_attachment (
            session_id       TEXT    NOT NULL,
            input_id         TEXT    NOT NULL,
            attachment_id    TEXT    NOT NULL,
            relative_path    TEXT    NOT NULL,
            mime_type        TEXT    NOT NULL,
            byte_length      INTEGER NOT NULL,
            sha256           TEXT    NOT NULL,
            state            TEXT    NOT NULL,
            created_utc      INTEGER NOT NULL,
            PRIMARY KEY (session_id, attachment_id),
            FOREIGN KEY (session_id, input_id) REFERENCES session_image_input (session_id, input_id) ON DELETE RESTRICT,
            CHECK (typeof(input_id) = 'text' AND length(input_id) = 32 AND input_id NOT GLOB '*[^0-9a-f]*'),
            CHECK (typeof(attachment_id) = 'text' AND length(attachment_id) = 32 AND attachment_id NOT GLOB '*[^0-9a-f]*'),
            CHECK (mime_type IN ('image/png', 'image/jpeg')),
            CHECK (byte_length > 0),
            CHECK (length(sha256) = 64 AND sha256 NOT GLOB '*[^0-9a-f]*'),
            CHECK (state IN ('active', 'missing', 'deleted'))
        ) WITHOUT ROWID;

        CREATE TABLE session_control_event (
            session_id       TEXT    NOT NULL,
            commit_position  INTEGER NOT NULL,
            event_index      INTEGER NOT NULL,
            event_id         TEXT    NOT NULL,
            event_kind       TEXT    NOT NULL,
            revision         INTEGER NULL,
            payload_json     TEXT    NOT NULL,
            PRIMARY KEY (session_id, commit_position, event_index),
            UNIQUE (session_id, event_id),
            FOREIGN KEY (session_id, commit_position, event_index, event_id) REFERENCES batch_event_slot (session_id, commit_position, event_index, event_id) ON DELETE RESTRICT,
            CHECK (event_index >= 0),
            CHECK (typeof(event_id) = 'text' AND length(event_id) >= 1),
            CHECK (event_kind IN (
                'model-selection', 'permission-selection', 'permission-migration',
                'permission-grant-event', 'project-instructions', 'run-amendment',
                'work-item', 'image-observation', 'session-title', 'audit'
            ))
        ) WITHOUT ROWID;

        CREATE INDEX ix_timeline_session_pos
            ON timeline_entry (session_id, first_commit_position, first_event_index);

        CREATE INDEX ix_timeline_session_run_pos
            ON timeline_entry (session_id, run_id, first_commit_position, first_event_index)
            WHERE run_id IS NOT NULL;

        CREATE UNIQUE INDEX ux_timeline_tool_invocation
            ON timeline_entry (session_id, run_id, invocation_id)
            WHERE invocation_id IS NOT NULL;

        CREATE INDEX ix_protocol_message_session_idx
            ON protocol_message (session_id, protocol_index);

        CREATE INDEX ix_tool_call_unsettled_unknown
            ON tool_call (session_id, outcome, last_outcome_commit_position)
            WHERE side_effects = 1 AND outcome = 'UnknownResult';

        CREATE INDEX ix_model_request_ended
            ON model_request (ended_utc, request_id);

        CREATE INDEX ix_model_request_session
            ON model_request (session_id, started_utc, request_id);

        CREATE INDEX ix_session_activity_keyset
            ON session (last_activity_utc DESC, session_id ASC);

        CREATE TRIGGER trg_session_reject_tombstoned_insert
        BEFORE INSERT ON session
        WHEN EXISTS (SELECT 1 FROM session_tombstone WHERE session_id = NEW.session_id)
        BEGIN
            SELECT RAISE(ABORT, 'Cannot insert or resurrect a tombstoned session.');
        END;

        CREATE TRIGGER trg_commit_batch_reject_tombstoned_insert
        BEFORE INSERT ON commit_batch
        WHEN EXISTS (SELECT 1 FROM session_tombstone WHERE session_id = NEW.session_id)
        BEGIN
            SELECT RAISE(ABORT, 'Cannot commit new batches into a tombstoned (pending or deleted) session.');
        END;

        CREATE TRIGGER trg_batch_event_slot_bounds
        BEFORE INSERT ON batch_event_slot
        WHEN NEW.event_index >= (
            SELECT event_count FROM commit_batch
            WHERE session_id = NEW.session_id AND commit_position = NEW.commit_position
        )
        BEGIN
            SELECT RAISE(ABORT, 'batch_event_slot.event_index exceeds commit_batch.event_count.');
        END;

        CREATE TRIGGER trg_batch_event_slot_no_update
        BEFORE UPDATE ON batch_event_slot
        BEGIN
            SELECT RAISE(ABORT, 'batch_event_slot is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_tool_call_event_slot_match
        BEFORE INSERT ON tool_call_event
        WHEN NOT EXISTS (
            SELECT 1 FROM batch_event_slot
            WHERE session_id = NEW.session_id
              AND commit_position = NEW.commit_position
              AND event_index = NEW.event_index
              AND event_id = NEW.event_id
              AND event_table = 'tool_call_event'
        )
        BEGIN
            SELECT RAISE(ABORT, 'tool_call_event must match a batch_event_slot reserved for tool_call_event with identical event_id.');
        END;

        CREATE TRIGGER trg_control_event_slot_match
        BEFORE INSERT ON session_control_event
        WHEN NOT EXISTS (
            SELECT 1 FROM batch_event_slot
            WHERE session_id = NEW.session_id
              AND commit_position = NEW.commit_position
              AND event_index = NEW.event_index
              AND event_id = NEW.event_id
              AND event_table = 'session_control_event'
        )
        BEGIN
            SELECT RAISE(ABORT, 'session_control_event must match a batch_event_slot reserved for session_control_event with identical event_id.');
        END;

        CREATE TRIGGER trg_protocol_message_slot_match
        BEFORE INSERT ON protocol_message
        WHEN NOT EXISTS (
            SELECT 1 FROM batch_event_slot
            WHERE session_id = NEW.session_id
              AND commit_position = NEW.created_commit_pos
              AND event_index = NEW.created_event_index
              AND event_id = NEW.event_id
              AND event_table = 'protocol_message'
        )
        BEGIN
            SELECT RAISE(ABORT, 'protocol_message must match a batch_event_slot reserved for protocol_message with identical event_id.');
        END;

        CREATE TRIGGER trg_protocol_message_no_update
        BEFORE UPDATE ON protocol_message
        BEGIN
            SELECT RAISE(ABORT, 'protocol_message is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_inspection_ack_slot_match
        BEFORE INSERT ON inspection_acknowledgement
        WHEN NOT EXISTS (
            SELECT 1 FROM batch_event_slot
            WHERE session_id = NEW.session_id
              AND commit_position = NEW.commit_position
              AND event_index = NEW.event_index
              AND event_id = NEW.event_id
              AND event_table = 'inspection_acknowledgement'
        )
        BEGIN
            SELECT RAISE(ABORT, 'inspection_acknowledgement must match a batch_event_slot reserved for inspection_acknowledgement with identical event_id.');
        END;

        CREATE TRIGGER trg_context_checkpoint_slot_match
        BEFORE INSERT ON context_checkpoint
        WHEN NOT EXISTS (
            SELECT 1 FROM batch_event_slot
            WHERE session_id = NEW.session_id
              AND commit_position = NEW.created_commit_pos
              AND event_index = NEW.created_event_index
              AND event_id = NEW.event_id
              AND event_table = 'context_checkpoint'
        )
        BEGIN
            SELECT RAISE(ABORT, 'context_checkpoint must match a batch_event_slot reserved for context_checkpoint with identical event_id.');
        END;

        CREATE TRIGGER trg_context_checkpoint_immutable_identity
        BEFORE UPDATE ON context_checkpoint
        WHEN NEW.session_id IS NOT OLD.session_id
          OR NEW.checkpoint_id IS NOT OLD.checkpoint_id
          OR NEW.checkpoint_ordinal IS NOT OLD.checkpoint_ordinal
          OR NEW.fold_start_message_index IS NOT OLD.fold_start_message_index
          OR NEW.fold_end_message_index IS NOT OLD.fold_end_message_index
          OR NEW.summary_content_id IS NOT OLD.summary_content_id
          OR NEW.created_commit_pos IS NOT OLD.created_commit_pos
          OR NEW.created_event_index IS NOT OLD.created_event_index
          OR NEW.event_id IS NOT OLD.event_id
        BEGIN
            SELECT RAISE(ABORT, 'context_checkpoint immutable identity and event slot binding cannot be modified.');
        END;

        CREATE TRIGGER trg_commit_batch_no_update
        BEFORE UPDATE ON commit_batch
        BEGIN
            SELECT RAISE(ABORT, 'commit_batch is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_tool_call_event_no_update
        BEFORE UPDATE ON tool_call_event
        BEGIN
            SELECT RAISE(ABORT, 'tool_call_event is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_control_event_no_update
        BEFORE UPDATE ON session_control_event
        BEGIN
            SELECT RAISE(ABORT, 'session_control_event is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_inspection_ack_no_update
        BEFORE UPDATE ON inspection_acknowledgement
        BEGIN
            SELECT RAISE(ABORT, 'inspection_acknowledgement is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_content_blob_no_update
        BEFORE UPDATE ON content_blob
        BEGIN
            SELECT RAISE(ABORT, 'content_blob is append-only and cannot be updated.');
        END;

        CREATE TRIGGER trg_session_immutable_identity
        BEFORE UPDATE ON session
        WHEN NEW.session_id IS NOT OLD.session_id
          OR NEW.workspace_root IS NOT OLD.workspace_root
          OR NEW.initial_model_id IS NOT OLD.initial_model_id
          OR NEW.created_utc IS NOT OLD.created_utc
        BEGIN
            SELECT RAISE(ABORT, 'session immutable identity columns cannot be modified.');
        END;

        CREATE TRIGGER trg_session_run_immutable_identity
        BEFORE UPDATE ON session_run
        WHEN NEW.session_id IS NOT OLD.session_id
          OR NEW.turn_id IS NOT OLD.turn_id
          OR NEW.run_id IS NOT OLD.run_id
          OR NEW.run_order IS NOT OLD.run_order
          OR NEW.started_commit_pos IS NOT OLD.started_commit_pos
          OR NEW.started_utc IS NOT OLD.started_utc
        BEGIN
            SELECT RAISE(ABORT, 'session_run immutable identity columns cannot be modified.');
        END;

        CREATE TRIGGER trg_tool_call_immutable_identity
        BEFORE UPDATE ON tool_call
        WHEN NEW.session_id IS NOT OLD.session_id
          OR NEW.run_id IS NOT OLD.run_id
          OR NEW.invocation_id IS NOT OLD.invocation_id
          OR NEW.invocation_id_is_synthetic IS NOT OLD.invocation_id_is_synthetic
          OR NEW.turn_id IS NOT OLD.turn_id
          OR NEW.call_id IS NOT OLD.call_id
          OR NEW.declaration_ordinal IS NOT OLD.declaration_ordinal
          OR NEW.round_index IS NOT OLD.round_index
          OR NEW.tool_name IS NOT OLD.tool_name
          OR NEW.display_entry_id IS NOT OLD.display_entry_id
        BEGIN
            SELECT RAISE(ABORT, 'tool_call immutable identity columns cannot be modified.');
        END;

        CREATE TRIGGER trg_timeline_entry_immutable_identity
        BEFORE UPDATE ON timeline_entry
        WHEN NEW.session_id IS NOT OLD.session_id
          OR NEW.display_entry_id IS NOT OLD.display_entry_id
          OR NEW.first_commit_position IS NOT OLD.first_commit_position
          OR NEW.first_event_index IS NOT OLD.first_event_index
          OR NEW.turn_id IS NOT OLD.turn_id
          OR NEW.run_id IS NOT OLD.run_id
          OR NEW.invocation_id IS NOT OLD.invocation_id
          OR NEW.entry_kind IS NOT OLD.entry_kind
        BEGIN
            SELECT RAISE(ABORT, 'timeline_entry immutable identity and first position cannot be modified.');
        END;
        """;
}
