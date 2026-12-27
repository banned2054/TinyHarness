using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Models.Persistence;

/// <summary>
///     <para>会话历史与实时输出共用的本地展示条目；正文与工具内容保留原文，不包含任意 object 载荷。</para>
///     <para>A local display item shared by stored history and live output, preserving text and tool content without arbitrary object payloads.</para>
/// </summary>
public sealed record SessionHistoryItem
{
    [JsonIgnore]
    internal Services.Persistence.ContentStore.SessionContentTimelineEntry? ContentRow { get; init; }

    public required string  Id        { get; init; }
    public          long    Sequence  { get; init; }
    public required string  SessionId { get; init; }
    public required string  TurnId    { get; init; }
    public          string? RunId     { get; init; }
    public required string  Kind      { get; init; }
    public          string? Text      { get; init; }

    [JsonIgnore]
    internal UserImageInput? ImageInput { get; init; }

    internal long ImageMetadataBytes { get; init; }

    /// <summary>
    ///     <para>
    ///         读取层的未绑定输入投影标记：仅当该条目因缺少正式 <c>history</c> 记录而直接由
    ///         <c>turn</c>／<c>run-amendment</c> 来源记录合成时为 <see langword="true" />；已绑定正式
    ///         <c>history</c>（即使在恢复路径下按输入位置展示或补回图片事实）仍为 <see langword="false" />。
    ///         只在内存中传递，不写入日志。
    ///     </para>
    ///     <para>
    ///         Reader-side unbound input-projection flag: <see langword="true" /> only when the item was synthesized
    ///         directly from a <c>turn</c> or <c>run-amendment</c> source record because no formal <c>history</c>
    ///         record was bound; items bound to formal <c>history</c> (even when placed at the input position or
    ///         enriched with an image fact during recovery) keep <see langword="false" />. Carried in memory only and
    ///         never written to the log.
    ///     </para>
    /// </summary>
    [JsonIgnore]
    internal bool IsProjectedInput { get; init; }

    [JsonInclude, JsonPropertyName("imageInput"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal JsonElement? ImageInputPayload
    {
        get => ImageInput is { } input
            ? JsonSerializer.SerializeToElement(input, SessionImageJsonContext.Default.UserImageInput)
            : null;
        init => ImageInput = value?.Deserialize(SessionImageJsonContext.Default.UserImageInput);
    }

    /// <summary>
    ///     <para>计算含图用户输入的稳定展示身份，供历史条目、实时事件与目录条目统一对齐。</para>
    ///     <para>Computes the stable display identity of an image-bearing user input so history items, live events, and catalog entries align.</para>
    /// </summary>
    internal static string ImageInputDisplayId(string sessionId, Guid imageInputId) =>
        $"{sessionId}:image-input:{imageInputId:N}";

    /// <summary>
    ///     <para>让恢复展示和实时含图条目按输入身份去重。</para>
    ///     <para>Lets recovered and live image history items deduplicate by input identity.</para>
    /// </summary>
    internal SessionHistoryItem WithImageInputDisplayId() => ImageInput is { } input
        ? this with { Id = ImageInputDisplayId(SessionId, input.Id) }
        : this;

    /// <summary>
    ///     <para>助手的可读推理原文；与正文分开展示，不含 opaque 载荷，旧日志缺失时为空。</para>
    ///     <para>Readable assistant reasoning as received, shown apart from the body without opaque payloads; null when absent in older logs.</para>
    /// </summary>
    public string? Reasoning { get; init; }

    public string? CallId { get; init; }

    /// <summary>
    ///     <para>未脱敏的本次运行调用序号；旧历史缺失时按脱敏 CallId 关联。</para>
    ///     <para>The unredacted per-run invocation ordinal; older history without it correlates by redacted CallId.</para>
    /// </summary>
    public string? InvocationId { get; init; }

    public string? ToolName      { get; init; }
    public string? ArgumentsJson { get; init; }
    public string? Capability    { get; init; }
    public string? Summary       { get; init; }

    /// <summary>
    ///     <para>供工具卡展示的脱敏 MCP 服务标识。</para>
    ///     <para>The redacted MCP server identity for the tool card.</para>
    /// </summary>
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? McpServerId { get; init; }

    /// <summary>
    ///     <para>供工具卡展示的脱敏 MCP 原始工具名。</para>
    ///     <para>The redacted original MCP tool name for the tool card.</para>
    /// </summary>
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? McpOriginalToolName { get; init; }

    public IReadOnlyList<string>? TargetPaths { get; init; }

    public string? ExecutionPolicy  { get; init; }
    public string? Approval         { get; init; }
    public string? PreparationError { get; init; }

    /// <summary>
    ///     <para>工具未开始的独立原因，不与准备错误或授权拒绝混淆。</para>
    ///     <para>The separate reason a tool did not start, distinct from preparation errors and permission denials.</para>
    /// </summary>
    public string? NotStartedReason { get; init; }

    public string? State           { get; init; }
    public bool?   Succeeded       { get; init; }
    public int?    ExitCode        { get; init; }
    public bool    TimedOut        { get; init; }
    public bool    OutputTruncated { get; init; }
    public string? Stdout          { get; init; }
    public string? Stderr          { get; init; }

    public IReadOnlyList<PatchChange>? PatchChanges { get; init; }

    public bool    OutputIncomplete { get; init; }
    public string? OutputWarning    { get; init; }
}

/// <summary>
///     <para>历史展示条目的稳定种类。</para>
///     <para>Stable kinds of session history display items.</para>
/// </summary>
public static class SessionHistoryKind
{
    public const string User                = "user";
    public const string Process             = "process";
    public const string Final               = "final";
    public const string Tool                = "tool";
    public const string ProjectInstructions = "project-instructions";
}

[JsonSerializable(typeof(SessionHistoryItem))]
[JsonSerializable(typeof(PatchChange))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             GenerationMode = JsonSourceGenerationMode.Metadata |
                                              JsonSourceGenerationMode.Serialization)]
public sealed partial class SessionHistoryJsonContext : JsonSerializerContext;
