using System.Text.Json;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Permissions;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>旧 JSONL 会话日志的只读格式契约与控制记录校验，供迁移、对账与 v3 兼容边界共享。</para>
///     <para>
///         Read-only format contract and control-record validation for legacy JSONL session logs, shared by
///         migration, reconciliation, and v3 compatibility boundaries.
///     </para>
/// </summary>
public static class SessionLogFormat
{
    /// <summary>
    ///     <para>旧 JSONL 批次的格式标识。</para>
    ///     <para>The format identifier of legacy JSONL batches.</para>
    /// </summary>
    public const string FormatName = "tinyharness.session-log/1";

    /// <summary>
    ///     <para>旧 JSONL 会话日志文件名后缀。</para>
    ///     <para>The file-name suffix of legacy JSONL session logs.</para>
    /// </summary>
    public const string LogFileSuffix = ".session.jsonl";

    /// <summary>
    ///     <para>单批写入的最大字节数。</para>
    ///     <para>The maximum byte size of a single batch.</para>
    /// </summary>
    public const int MaxSnapshotBytes = 8 * 1024 * 1024;

    /// <summary>
    ///     <para>单个日志文件允许的最大字节数。</para>
    ///     <para>The maximum byte size allowed for a single log file.</para>
    /// </summary>
    public const long MaxLogBytes = 256L * 1024 * 1024;

    /// <summary>
    ///     <para>按会话 ID 与批次序号生成确定性批次 ID。</para>
    ///     <para>Builds the deterministic batch ID from the session ID and batch sequence.</para>
    /// </summary>
    internal static string BatchId(string sessionId, long sequence) => $"{sessionId}:{sequence:D20}";

    /// <summary>
    ///     <para>按会话 ID、批次序号与批内位置生成确定性记录 ID。</para>
    ///     <para>Builds the deterministic record ID from session ID, batch sequence, and in-batch index.</para>
    /// </summary>
    internal static string RecordId(string sessionId, long sequence, int index) =>
        $"{sessionId}:{sequence:D20}:{index:D4}";

    /// <summary>
    ///     <para>
    ///         校验必需控制记录的已知 kind 与强类型 payload；未知 kind 或缺失字段一律拒绝，ID 由写入方分配故须为空。
    ///     </para>
    ///     <para>
    ///         Validates the known kind and typed payload of a required control record; unknown kinds or missing fields
    ///         are rejected, and IDs must be empty because the writer assigns them.
    ///     </para>
    /// </summary>
    internal static void ValidateControlRecord(SessionLogRecord record)
    {
        if (!string.IsNullOrEmpty(record.Id))
            throw new SessionStoreException("Control record IDs are assigned by the writer.");
        switch (record.Kind)
        {
            case "session-title" :
                (record.Payload.Deserialize(SessionLogJsonContext.Default.SessionTitle)
              ?? throw new InvalidDataException("Missing session title state.")).Validate();
                break;
            case "permission-selection" :
                // /1 与 /2 共用 kind；按 payload 的 schema 字段分发，未知协议一律拒绝。
                // /1 旧记录走迁移流程，不在运行时直接生效。
                var permissionSchema = ReadSchemaName(record.Payload);
                if (permissionSchema == SessionPermissionSelectionV2.CurrentSchema)
                    (record.Payload.Deserialize(PermissionPersistenceJsonContext.Default
                                                   .SessionPermissionSelectionV2)
                  ?? throw new InvalidDataException("Missing permission selection.")).Validate();
                else
                    (record.Payload.Deserialize(PermissionPersistenceJsonContext.Default.LegacyPermissionSelection)
                  ?? throw new InvalidDataException("Missing permission selection.")).Validate();
                break;
            case "permission-migration" :
                (record.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionMigrationRecord)
              ?? throw new InvalidDataException("Missing permission migration record.")).Validate();
                break;
            case "permission-grant-event" :
                // 授权事件为必需记录：旧程序按未知 kind 拒读（符合必需记录哲学）；恢复不重建可执行授权。
                (record.Payload.Deserialize(PermissionPersistenceJsonContext.Default.PermissionGrantEventRecord)
              ?? throw new InvalidDataException("Missing permission grant event record.")).Validate();
                break;
            case "model-selection" :
                (record.Payload.Deserialize(SessionLogJsonContext.Default.SessionModelSelection)
              ?? throw new InvalidDataException("Missing model selection payload.")).Validate();
                break;
            case "run-amendment" :
                (record.Payload.Deserialize(SessionLogJsonContext.Default.RunAmendment)
              ?? throw new InvalidDataException("Missing amendment payload.")).Validate();
                break;
            case "user-input" :
                (record.Payload.Deserialize(SessionImageJsonContext.Default.SessionImageInputFact)
              ?? throw new InvalidDataException("Missing user-input fact.")).ValidateAndGetText();
                break;
            case SessionImageObservation.Kind :
                SessionImageObservation.Read(record.Payload);
                break;
            case "work-item" :
                (record.Payload.Deserialize(SessionLogJsonContext.Default.SessionWorkItem)
              ?? throw new InvalidDataException("Missing work-item payload.")).Validate();
                break;
            default : throw new SessionStoreException($"Unknown control record kind '{record.Kind}'.");
        }
    }

    /// <summary>
    ///     <para>读取控制记录 payload 的 schema 名称；缺失或非字符串返回 null，由分发端按未知协议拒绝。</para>
    ///     <para>
    ///         Reads a control-record payload's schema name; missing or non-string values return null for the
    ///         dispatcher to reject as an unknown schema.
    ///     </para>
    /// </summary>
    internal static string? ReadSchemaName(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object        &&
        payload.TryGetProperty("schema", out var schema) &&
        schema.ValueKind == JsonValueKind.String
            ? schema.GetString()
            : null;
}

/// <summary>
///     <para>历史分页共享的条目数与 UTF-8 字节预算上限，供 v3 内容目录、Desktop 与索引探针共用。</para>
///     <para>
///         Shared item-count and UTF-8 byte budget limits for history paging, used by the v3 content catalog,
///         Desktop, and index probe.
///     </para>
/// </summary>
public static class SessionHistoryPagingLimits
{
    /// <summary>
    ///     <para>单页最大历史条目数。</para>
    ///     <para>The maximum number of history items in one page.</para>
    /// </summary>
    public const int MaxPageItems = 200;

    /// <summary>
    ///     <para>单页最大 UTF-8 投影字节数。</para>
    ///     <para>The maximum UTF-8 projected byte size of one page.</para>
    /// </summary>
    public const int MaxPageBytes = 8 * 1024 * 1024;
}

/// <summary>
///     <para>旧 JSONL 路径解析与测试零旧访问探针；生产代码不应触发旧路径解析。</para>
///     <para>
///         Legacy JSONL path resolution and the test zero-legacy-access probe; production code must not resolve
///         legacy paths.
///     </para>
/// </summary>
internal static class SessionLogAccessProbe
{
    internal static readonly AsyncLocal<Action<string>?> LegacyAccessForTests = new();

    /// <summary>
    ///     <para>解析旧 JSONL 日志路径并触发旧访问探针回调。</para>
    ///     <para>Resolves a legacy JSONL log path and invokes the legacy-access probe callback.</para>
    /// </summary>
    internal static string LegacyLogPath(string directory, string id)
    {
        var path = Path.Combine(directory, id + SessionLogFormat.LogFileSuffix);
        LegacyAccessForTests.Value?.Invoke(path);
        return path;
    }
}
