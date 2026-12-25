using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Core.Services.Persistence;

public interface IRunRecorder
{
    string? DisplayWarning => null;

    Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken);

    Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>在继续请求模型前记录已知未启动的调用；默认不执行操作。</para>
    ///     <para>Records a known-not-started invocation before the next model request; the default is a no-op.</para>
    /// </summary>
    Task RecordNotStartedAsync(ToolCallRecord record, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task RecordPermissionAsync(
        ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken);

    Task RecordResultAsync(ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken);

    Task RecordCompactionAsync(ContextChange change, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>记录不含模型正文的压缩拒绝原因。</para>
    ///     <para>Records a compaction rejection reason without model text.</para>
    /// </summary>
    Task RecordCompactionFailedAsync(CompactionFailureReason reason, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    Task RecordModelUsageAsync(
        int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>记录请求时间和活动计数，不含正文、推理或传输头；默认不执行操作。</para>
    ///     <para>
    ///         Records request timings and activity counts without text, reasoning or transport headers; defaults to a
    ///         no-op.
    ///     </para>
    /// </summary>
    Task RecordModelRequestAsync(ModelRequestProgress progress, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    ///     <para>记录模型完成拼装的 assistant 正文与工具调用，供实时与历史展示共用。</para>
    ///     <para>Records the assembled assistant text and tool calls for shared live and historical display.</para>
    /// </summary>
    Task RecordAssistantAsync(ChatMessage assistantMessage, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>
    ///     <para>
    ///         把授权事件与可信授权变更作为必需控制记录落盘；宿主在权限链路边界 drain 后调用，
    ///         无持久化的 recorder 缺省不执行操作。
    ///     </para>
    ///     <para>
    ///         Persists grant events and trusted authorization changes as required control records; hosts drain
    ///         at permission-chain boundaries and call this, and recorders without persistence default to a no-op.
    ///     </para>
    /// </summary>
    Task RecordGrantEventsAsync(IReadOnlyList<PermissionGrantEventRecord> events,
                                CancellationToken                         cancellationToken) =>
        Task.CompletedTask;

    Task CompleteAsync(AgentResult       result, IReadOnlyList<ChatMessage> messages,
                       CancellationToken cancellationToken);
}

/// <summary>
///     <para>接收结构化授权结论的内部 recorder 接缝，避免由自由文本 outcome 反推授权或拒绝状态。</para>
///     <para>Internal recorder seam accepting structured authorization outcomes so callers never infer grants or denials from free-form outcome text.</para>
/// </summary>
internal interface IStructuredAuthorizationRunRecorder : IRunRecorder
{
    Task RecordStructuredPermissionAsync(
        ToolPreparation                    preparation,
        PermissionDecision                 decision,
        SessionContentAuthorizationStatus? status,
        string                             outcome,
        string?                            deniedReason,
        CancellationToken                  cancellationToken);
}

/// <summary>
///     <para>支持宿主 MCP 图片预读记录的内部 recorder 接缝。</para>
///     <para>Internal recorder seam supporting host-initiated MCP image pre-read recording.</para>
/// </summary>
internal interface IHostImageRunRecorder : IRunRecorder
{
    Task RecordHostImagePreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken);
}

internal sealed class SecretRedactor
{
    private static readonly Regex SecretAssignment =
        new("(?<name>api[-_ ]?key|access[-_ ]?token|token|password|secret)(?<separator>\\s*[:=]\\s*)(?<value>\\\"(?:\\\\.|[^\\\"\\\\])*\\\"|'[^']*'|[^\\s,;}]*)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> SensitiveJsonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "accesstoken", "token", "password", "secret"
    };

    private readonly IReadOnlyDictionary<string, string>? _knownSecrets;

    public SecretRedactor(IReadOnlyDictionary<string, string>? knownSecrets) => _knownSecrets = knownSecrets;

    public string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        if (TryRedactJson(value, out var redactedJson)) return redactedJson;

        return SecretAssignment.Replace(RedactKnownSecrets(value), static match =>
        {
            var original = match.Groups["value"].Value;
            var replacement = original.StartsWith('"') ? "\"[REDACTED]\""
                : original.StartsWith('\'')            ? "'[REDACTED]'"
                                                         : "[REDACTED]";
            return match.Groups["name"].Value + match.Groups["separator"].Value + replacement;
        });
    }

    public string? RedactNullable(string? value) => value is null ? null : Redact(value);

    /// <summary>
    ///     <para>检查已登记的实际密钥，沿用显示脱敏的序数匹配。</para>
    ///     <para>Checks registered credential values with the same ordinal matching as display redaction.</para>
    /// </summary>
    internal bool ContainsKnownSecret(string value) =>
        (_knownSecrets?.Values ?? []).Any(secret => !string.IsNullOrEmpty(secret) &&
                                                    value.Contains(secret, StringComparison.Ordinal));

    private string RedactKnownSecrets(string value)
    {
        // 切换模型后仍使用同一秘密来源；旧值由组合层保留，不随凭据路由变化丢失。
        foreach (var secret in (_knownSecrets?.Values ?? []).Where(secret => !string.IsNullOrEmpty(secret))
                                                            .Distinct(StringComparer.Ordinal)
                                                            .OrderByDescending(secret => secret.Length))
            value = value.Replace(secret, "[REDACTED]", StringComparison.Ordinal);

        return value;
    }

    public ToolCallRecord Redact(ToolCallRecord record) => new()
    {
        CallId           = Redact(record.CallId),
        InvocationId     = record.InvocationId,
        ToolName         = Redact(record.ToolName),
        Capability       = RedactNullable(record.Capability),
        SideEffects      = record.SideEffects,
        Summary          = Redact(record.Summary),
        PreparationError = RedactNullable(record.PreparationError),
        NotStartedReason = RedactNullable(record.NotStartedReason),
        Approval         = RedactNullable(record.Approval),
        State            = record.State
    };

    /// <summary>
    ///     <para>创建脱敏消息投影并保持文本条目与聚合正文一致；不修改可续聊原文。</para>
    ///     <para>
    ///         Creates a redacted message projection with consistent item and aggregate text, without changing resumable
    ///         originals.
    ///     </para>
    /// </summary>
    public ChatMessage Redact(ChatMessage message)
    {
        var content = Redact(message.Content);
        var textItems = message.TextItems?.Select(item => new AssistantTextItem(Redact(item.Text),
                                                                                    RedactNullable(item.MessageId),
                                                                                    RedactNullable(item.Phase)))
                               .ToArray();
        if (textItems is not null)
        {
            // 跨条目秘密或 JSON 规范化可能改变拼接结果；诊断投影保守隐藏正文，避免残留秘密或矛盾内容。
            if (!string.Equals(content, string.Concat(textItems.Select(item => item.Text)), StringComparison.Ordinal))
                textItems = textItems.Select(item => item with { Text = "[REDACTED]" }).ToArray();
            content = string.Concat(textItems.Select(item => item.Text));
        }

        return new ChatMessage
        {
            Role       = message.Role,
            Content    = content,
            TextItems  = textItems,
            Name       = RedactNullable(message.Name),
            ToolCallId = RedactNullable(message.ToolCallId),
            ToolCalls = message.ToolCalls?.Select(call =>
                                                      new ChatToolCall(Redact(call.Id), Redact(call.FunctionName),
                                                                       Redact(call.ArgumentsJson))).ToArray(),
            // 检查投影中的 opaque 字段同样必须脱敏；此投影不能用于无损续聊。
            Reasoning = message.Reasoning?.Select(entry => new ReasoningContent(RedactNullable(entry.Text),
                                                                                    RedactNullable(entry.ProtectedData),
                                                                                    RedactNullable(entry.ItemId)))
                               .ToArray()
        };
    }

    private bool TryRedactJson(string value, out string redacted)
    {
        redacted = string.Empty;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(value);
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        using (var output = new MemoryStream())
        {
            using (var writer = new Utf8JsonWriter(output))
            {
                WriteRedactedJson(document.RootElement, writer);
            }

            redacted = Encoding.UTF8.GetString(output.ToArray());
        }

        return true;
    }

    // 在解码后的 JSON 值上匹配秘密，由 writer 转义替换值，避免破坏语法或重解析字符串。
    private void WriteRedactedJson(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object :
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(RedactKnownSecrets(property.Name));
                    if (IsSensitiveJsonName(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
                        writer.WriteStringValue("[REDACTED]");
                    else
                        WriteRedactedJson(property.Value, writer);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array :
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteRedactedJson(item, writer);

                writer.WriteEndArray();
                break;

            case JsonValueKind.String :
                writer.WriteStringValue(RedactKnownSecrets(element.GetString()!));
                break;

            default :
                element.WriteTo(writer);
                break;
        }
    }

    private static bool IsSensitiveJsonName(string name)
    {
        var normalized = new string(name.Where(char.IsLetterOrDigit).ToArray());
        return SensitiveJsonNames.Contains(normalized);
    }
}

[JsonSerializable(typeof(AuditRecord))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             GenerationMode = JsonSourceGenerationMode.Metadata |
                                              JsonSourceGenerationMode.Serialization)]
public sealed partial class PersistenceJsonContext : JsonSerializerContext;
