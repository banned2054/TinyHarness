using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text;
using TinyHarness.Core.Exceptions;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>
///         会话正文隔离业务库的冻结 SQLite schema v3 定义与规范全定义核验器。
///         通过内存标准库生成 v2 与 v3 的真实 <c>sqlite_schema</c> 规范定义，对表、索引、部分索引谓词、
///         主键/外键/CHECK/UNIQUE 与全部 20 个触发器执行完整 SQL 定义等价比对。
///     </para>
///     <para>
///         Frozen SQLite schema v3 DDL and canonical full-definition verifier for the isolated session-content business
///         database. Builds reference v2 and v3 <c>sqlite_schema</c> definitions in memory and verifies exact normalized
///         SQL equality across all tables, indexes, partial-index predicates, constraints, and all 20 triggers.
///     </para>
/// </summary>
internal static partial class SessionContentSchema
{
    internal const int TargetSchemaVersion = 3;
    internal const int TargetContentFormatVersion = 1;

    internal const string ContentFormatVersionKey = "content_format_version";
    internal const string ContentCutoverStateKey  = "content_cutover_state";
    internal const string ContentMigrationIdKey   = "content_migration_id";
    internal const string ContentCutoverNone      = "None";
    internal const string ContentCutoverCompleted = "Completed";

    internal static readonly string[] RequiredV2Tables =
    [
        SessionStoreDatabase.MetaTableName,
        "project",
        "project_order",
        "pinned_project",
        "pinned_session",
        "archived_session",
        "session_order",
        "session_placement",
        "collapsed_group",
        SessionStoreDatabase.TombstoneTableName
    ];

    internal static readonly string[] RequiredV2Indexes =
    [
        "ux_project_root_key",
        "ix_session_placement_project",
        SessionStoreDatabase.TombstoneStateIndex
    ];

    internal static readonly string[] RequiredV2MetaKeys =
    [
        SessionStoreDatabase.SchemaVersionKey,
        SessionStoreDatabase.StoreIdentityKey,
        SessionStoreDatabase.CreatedUtcKey
    ];

    internal static readonly string[] ResidualV3MetaKeysForbiddenInV2 =
    [
        ContentFormatVersionKey,
        ContentCutoverStateKey,
        ContentMigrationIdKey
    ];

    internal static readonly string[] V3Tables =
    [
        "session",
        "commit_batch",
        "batch_event_slot",
        "content_blob",
        "session_image_input",
        "session_turn",
        "session_run",
        "protocol_message",
        "protocol_message_part",
        "tool_call",
        "tool_call_event",
        "tool_patch_file",
        "inspection_acknowledgement",
        "model_request",
        "context_checkpoint",
        "context_checkpoint_retained_span",
        "timeline_entry",
        "session_attachment",
        "session_control_event"
    ];

    internal static readonly string[] V3Indexes =
    [
        "ix_timeline_session_pos",
        "ix_timeline_session_run_pos",
        "ux_timeline_tool_invocation",
        "ix_protocol_message_session_idx",
        "ix_tool_call_unsettled_unknown",
        "ix_model_request_ended",
        "ix_model_request_session",
        "ix_session_activity_keyset"
    ];

    internal static readonly string[] V3Triggers =
    [
        "trg_session_reject_tombstoned_insert",
        "trg_commit_batch_reject_tombstoned_insert",
        "trg_batch_event_slot_bounds",
        "trg_batch_event_slot_no_update",
        "trg_tool_call_event_slot_match",
        "trg_control_event_slot_match",
        "trg_protocol_message_slot_match",
        "trg_protocol_message_no_update",
        "trg_inspection_ack_slot_match",
        "trg_context_checkpoint_slot_match",
        "trg_context_checkpoint_immutable_identity",
        "trg_commit_batch_no_update",
        "trg_tool_call_event_no_update",
        "trg_control_event_no_update",
        "trg_inspection_ack_no_update",
        "trg_content_blob_no_update",
        "trg_session_immutable_identity",
        "trg_session_run_immutable_identity",
        "trg_tool_call_immutable_identity",
        "trg_timeline_entry_immutable_identity"
    ];

    /// <summary>
    ///     <para>v3 全部 19 张表按外键逆序排列的删除顺序，用于墓碑受控清理。</para>
    ///     <para>Reverse foreign-key deletion order for all 19 v3 tables used during controlled tombstone cleanup.</para>
    /// </summary>
    internal static readonly string[] ReverseFkDeleteOrder =
    [
        "session_control_event",
        "session_attachment",
        "timeline_entry",
        "context_checkpoint_retained_span",
        "context_checkpoint",
        "model_request",
        "inspection_acknowledgement",
        "tool_patch_file",
        "tool_call_event",
        "protocol_message_part",
        "tool_call",
        "protocol_message",
        "session_run",
        "session_turn",
        "session_image_input",
        "content_blob",
        "batch_event_slot",
        "commit_batch",
        "session"
    ];


    private static readonly Lazy<Dictionary<(string Type, string Name), string>> CanonicalV2Definitions =
        new(() => BuildCanonicalSchemaDefinitions(CanonicalV2SchemaSql));

    private static readonly Lazy<Dictionary<(string Type, string Name), string>> CanonicalV3Definitions =
        new(() => BuildCanonicalSchemaDefinitions(CanonicalV2SchemaSql + "\n" + V3UpgradeSql));

    /// <summary>
    ///     <para>
    ///         核验 v2 升级前提：版本号为 2、元数据身份与建库时间合法、无残留 v3 正文元数据键、
    ///         全部 v2 表与索引与规范 <c>sqlite_schema</c> 全定义完全一致，且不存在同名 v3 对象冲突。
    ///     </para>
    ///     <para>
    ///         Verifies v2 upgrade preconditions: schema version 2, valid store identity and creation timestamp,
    ///         no residual v3 content metadata keys, exact canonical <c>sqlite_schema</c> equality for all v2 tables
    ///         and indexes, and no conflicting v3 tables, indexes, or triggers.
    ///     </para>
    /// </summary>
    internal static string VerifyV2UpgradePreconditions(SqliteConnection connection, SqliteTransaction? tx)
    {
        var version = ReadMetaString(connection, tx, SessionStoreDatabase.SchemaVersionKey);
        if (version != "2")
            throw new SessionStoreDatabaseException(
                $"Expected v2 business database before upgrading to v3, found schema_version='{version ?? "(null)"}'.");

        var storeIdentity = VerifyRequiredV2Metadata(connection, tx);
        using (var residual = connection.CreateCommand())
        {
            residual.Transaction = tx;
            residual.CommandText = """
                SELECT 1 FROM store_meta WHERE key GLOB 'content_migration_*'
                    OR key GLOB 'content_cutover_*' OR key IN ('post_cutover_write_count', 'store_epoch') LIMIT 1;
                """;
            if (residual.ExecuteScalar() != null)
                throw new SessionStoreDatabaseException("Unexpected residual v3 metadata on v2 database.");
        }

        // 拒绝 v2 库中残留的正文元数据，绝不静默覆盖。
        foreach (var residualKey in ResidualV3MetaKeysForbiddenInV2)
        {
            if (ReadMetaString(connection, tx, residualKey) is not null)
                throw new SessionStoreDatabaseException(
                    $"v2 precondition failed: residual v3 metadata key '{residualKey}' already exists in store_meta.");
        }

        var actual = ReadNormalizedSchemaDefinitions(connection, tx);
        VerifyExpectedDefinitionsMatch(actual, CanonicalV2Definitions.Value, "v2", allowExtraTriggers : false);

        var conflicting = new List<string>();
        foreach (var table in V3Tables)
            if (actual.ContainsKey(("table", table))) conflicting.Add($"table:{table}");
        foreach (var index in V3Indexes)
            if (actual.ContainsKey(("index", index))) conflicting.Add($"index:{index}");
        foreach (var trigger in V3Triggers)
            if (actual.ContainsKey(("trigger", trigger))) conflicting.Add($"trigger:{trigger}");

        if (conflicting.Count > 0)
            throw new SessionStoreDatabaseException(
                $"v2 database already contains conflicting v3 object(s): [{string.Join(", ", conflicting)}].");

        return storeIdentity;
    }

    /// <summary>
    ///     <para>
    ///         轻量核验 v3 元数据（版本号、格式版本、可识别的切换态、有效 <c>store_identity</c> 与 <c>created_utc</c>），
    ///         返回库身份与当前切换态；当 <paramref name="requireNormalIsolatedCutoverNone" /> 为 <c>true</c> 时，
    ///         仅允许 <c>content_cutover_state = 'None'</c> 执行隔离常规业务读写。
    ///     </para>
    ///     <para>
    ///         Lightweight verification of v3 metadata (schema version, format version, recognized cutover state,
    ///         valid <c>store_identity</c>, and <c>created_utc</c>), returning store identity and cutover state;
    ///         when <paramref name="requireNormalIsolatedCutoverNone" /> is true, only <c>'None'</c> is permitted for
    ///         normal isolated business operations.
    ///     </para>
    /// </summary>
    internal static (string StoreIdentity, string CutoverState) VerifyV3Metadata(
        SqliteConnection connection, SqliteTransaction? tx,
        string? expectedStoreIdentity = null, bool requireNormalIsolatedCutoverNone = true)
    {
        // 同一次查询检查 None 禁用的迁移键，避免每次常规打开追加往返。
        var metaValues = new Dictionary<string, string?>(5, StringComparer.Ordinal);
        var metaCmd = SessionContentCommandCache.Rent(connection, tx, """
            SELECT key, value FROM store_meta
            WHERE key IN ($k1, $k2, $k3, $k4, $k5)
            UNION ALL
            SELECT 'migration_residue', '1' WHERE EXISTS (
                SELECT 1 FROM store_meta WHERE key GLOB 'content_migration_*'
                    OR (key GLOB 'content_cutover_*' AND key <> 'content_cutover_state')
                    OR key = 'post_cutover_write_count'
            );
            """, "$k1", "$k2", "$k3", "$k4", "$k5");
        metaCmd[0] = SessionStoreDatabase.SchemaVersionKey;
        metaCmd[1] = SessionStoreDatabase.StoreIdentityKey;
        metaCmd[2] = SessionStoreDatabase.CreatedUtcKey;
        metaCmd[3] = ContentFormatVersionKey;
        metaCmd[4] = ContentCutoverStateKey;
        using (var metaReader = metaCmd.ExecuteReader())
        {
            while (metaReader.Read())
                metaValues[metaReader.GetString(0)] = metaReader.IsDBNull(1) ? null : metaReader.GetString(1);
        }

        metaValues.TryGetValue(SessionStoreDatabase.SchemaVersionKey, out var schemaVersion);
        if (schemaVersion != "3")
            throw new SessionStoreDatabaseException(
                $"Expected v3 business database, found schema_version='{schemaVersion ?? "(null)"}'.");

        metaValues.TryGetValue(SessionStoreDatabase.StoreIdentityKey, out var storeIdentity);
        if (!IsLowerHex32(storeIdentity))
            throw new SessionStoreDatabaseException(
                $"Invalid or missing '{SessionStoreDatabase.StoreIdentityKey}' in store_meta: '{storeIdentity ?? "(null)"}'.");

        metaValues.TryGetValue(SessionStoreDatabase.CreatedUtcKey, out var createdUtc);
        if (string.IsNullOrWhiteSpace(createdUtc) ||
            !long.TryParse(createdUtc, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new SessionStoreDatabaseException(
                $"Invalid or missing '{SessionStoreDatabase.CreatedUtcKey}' in store_meta: '{createdUtc ?? "(null)"}'.");

        var verifiedStoreIdentity = storeIdentity!;
        if (expectedStoreIdentity is not null &&
            !string.Equals(verifiedStoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
            throw new SessionStoreDatabaseException(
                $"Store identity mismatch: expected '{expectedStoreIdentity}', found '{verifiedStoreIdentity}'. The database file may have been replaced.");

        metaValues.TryGetValue(ContentFormatVersionKey, out var contentFormat);
        if (contentFormat != "1")
            throw new SessionStoreDatabaseException(
                $"v3 database has invalid '{ContentFormatVersionKey}'='{contentFormat ?? "(null)"}'; expected '1'.");

        metaValues.TryGetValue(ContentCutoverStateKey, out var cutoverState);
        if (cutoverState is not ("None" or "Importing" or "Switching" or "Completed"))
            throw new SessionStoreDatabaseException(
                $"v3 database has invalid '{ContentCutoverStateKey}'='{cutoverState ?? "(null)"}'.");

        if (requireNormalIsolatedCutoverNone && cutoverState != ContentCutoverNone)
            throw new SessionStoreDatabaseException(
                $"Isolated v3 database cannot serve normal operations while '{ContentCutoverStateKey}' is '{cutoverState}'; only '{ContentCutoverNone}' is allowed without authority verification.");

        if (cutoverState == ContentCutoverNone && metaValues.ContainsKey("migration_residue"))
            throw new SessionStoreDatabaseException("Unexpected residual v3 metadata before content cutover.");
        return (verifiedStoreIdentity, cutoverState);
    }

    /// <summary>
    ///     <para>
    ///         深度核验 v3 业务库：核对 v3 元数据及全部 v2/v3 表、索引、部分索引谓词、外键、CHECK、UNIQUE
    ///         与全部 20 个触发器的真实 <c>sqlite_schema</c> 规范定义，同时拒绝任何未授权额外触发器。
    ///     </para>
    ///     <para>
    ///         Deeply verifies a v3 business database: validates v3 metadata and exact canonical <c>sqlite_schema</c>
    ///         SQL equality for every v2/v3 table, index, partial-index predicate, FK, CHECK, UNIQUE, and all 20
    ///         triggers while rejecting any unauthorized extra triggers.
    ///     </para>
    /// </summary>
    internal static (string StoreIdentity, string CutoverState) VerifyV3Structure(
        SqliteConnection connection, SqliteTransaction? tx,
        string? expectedStoreIdentity = null, bool requireNormalIsolatedCutoverNone = true)
    {
        var meta   = VerifyV3Metadata(connection, tx, expectedStoreIdentity, requireNormalIsolatedCutoverNone);
        var actual = ReadNormalizedSchemaDefinitions(connection, tx);
        VerifyExpectedDefinitionsMatch(actual, CanonicalV3Definitions.Value, "v3", allowExtraTriggers : false);
        return meta;
    }

    internal static string? ReadMetaString(SqliteConnection connection, SqliteTransaction? tx, string key)
    {
        var cmd = SessionContentCommandCache.Rent(connection, tx,
                                                  $"SELECT value FROM {SessionStoreDatabase.MetaTableName} WHERE key = $key;", "$key");
        cmd[0] = key;
        return cmd.ExecuteScalar() as string;
    }

    internal static void UpsertMeta(SqliteConnection connection, SqliteTransaction tx, string key, string value)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"""
            INSERT INTO {SessionStoreDatabase.MetaTableName} (key, value) VALUES ($key, $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$val", value);
        cmd.ExecuteNonQuery();
    }

    internal static string NormalizeSqlDefinition(string sql)
    {
        var sb             = new StringBuilder(sql.Length);
        var inSingleQuote  = false;
        var inDoubleQuote  = false;
        var pendingSpace   = false;

        for (var i = 0; i < sql.Length; i++)
        {
            var ch = sql[i];
            if (inSingleQuote)
            {
                sb.Append(ch);
                if (ch == '\'')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '\'')
                    {
                        sb.Append(sql[++i]);
                    }
                    else
                    {
                        inSingleQuote = false;
                    }
                }
                continue;
            }

            if (inDoubleQuote)
            {
                sb.Append(ch);
                if (ch == '"')
                {
                    if (i + 1 < sql.Length && sql[i + 1] == '"')
                    {
                        sb.Append(sql[++i]);
                    }
                    else
                    {
                        inDoubleQuote = false;
                    }
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(ch);
            if (ch == '\'') inSingleQuote = true;
            else if (ch == '"') inDoubleQuote = true;
        }

        return sb.ToString();
    }

    private static string VerifyRequiredV2Metadata(SqliteConnection connection, SqliteTransaction? tx)
    {
        var storeIdentity = ReadMetaString(connection, tx, SessionStoreDatabase.StoreIdentityKey);
        if (!IsLowerHex32(storeIdentity))
            throw new SessionStoreDatabaseException(
                $"Invalid or missing '{SessionStoreDatabase.StoreIdentityKey}' in store_meta: '{storeIdentity ?? "(null)"}'.");

        var createdUtc = ReadMetaString(connection, tx, SessionStoreDatabase.CreatedUtcKey);
        if (string.IsNullOrWhiteSpace(createdUtc) ||
            !long.TryParse(createdUtc, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            throw new SessionStoreDatabaseException(
                $"Invalid or missing '{SessionStoreDatabase.CreatedUtcKey}' in store_meta: '{createdUtc ?? "(null)"}'.");

        return storeIdentity!;
    }

    private static bool IsLowerHex32(string? value) =>
        value is { Length: 32 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static Dictionary<(string Type, string Name), string> BuildCanonicalSchemaDefinitions(string ddlSql)
    {
        using var conn = new SqliteConnection("Data Source=:memory:;Pooling=false");
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = ddlSql;
            cmd.ExecuteNonQuery();
        }

        return ReadNormalizedSchemaDefinitions(conn, tx : null);
    }

    private static Dictionary<(string Type, string Name), string> ReadNormalizedSchemaDefinitions(
        SqliteConnection connection, SqliteTransaction? tx)
    {
        var result = new Dictionary<(string Type, string Name), string>();
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT type, name, sql
            FROM sqlite_schema
            WHERE type IN ('table', 'index', 'trigger') AND name NOT LIKE 'sqlite_%';
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var type = reader.GetString(0);
            var name = reader.GetString(1);
            var sql  = reader.IsDBNull(2) ? string.Empty : NormalizeSqlDefinition(reader.GetString(2));
            result[(type, name)] = sql;
        }

        return result;
    }

    private static void VerifyExpectedDefinitionsMatch(
        Dictionary<(string Type, string Name), string> actual,
        Dictionary<(string Type, string Name), string> expected,
        string                                         schemaLabel,
        bool                                           allowExtraTriggers)
    {
        foreach (var (key, expectedSql) in expected)
        {
            if (!actual.TryGetValue(key, out var actualSql))
                throw new SessionStoreDatabaseException(
                    $"{schemaLabel} schema incomplete: missing {key.Type} '{key.Name}'.");

            if (!string.Equals(actualSql, expectedSql, StringComparison.Ordinal))
                throw new SessionStoreDatabaseException(
                    $"{schemaLabel} schema definition mismatch on {key.Type} '{key.Name}'.");
        }

        if (!allowExtraTriggers)
        {
            var extraTriggers = actual.Keys
                                      .Where(k => k.Type == "trigger" && !expected.ContainsKey(k))
                                      .Select(k => k.Name)
                                      .OrderBy(n => n, StringComparer.Ordinal)
                                      .ToArray();
            if (extraTriggers.Length > 0)
                throw new SessionStoreDatabaseException(
                    $"{schemaLabel} schema contains unauthorized extra trigger(s): [{string.Join(", ", extraTriggers)}].");
        }
    }
}
