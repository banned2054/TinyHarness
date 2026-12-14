using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Models.ChatCompletions;

/// <summary>
///     发送到 Chat Completions 端点的内部请求，只建模基线协议确实需要的字段。
///     A request to the Chat Completions endpoint. Only the fields required by the
///     baseline protocol are modelled; unsupported optional features are omitted
///     rather than guessed.
/// </summary>
public sealed record ChatCompletionRequest
{
    public required string Model { get; init; }

    public ModelReasoningEffort? ReasoningEffort { get; init; }

    public required IReadOnlyList<ChatMessage> Messages { get; init; }

    public IReadOnlyList<ToolDefinition>? Tools { get; init; }
    internal int? MaxOutputTokens { get; init; }

    /// <summary>
    ///     <para>由请求投影按用户消息下标提供的有序图文，仅在本次派发中使用。</para>
    ///     <para>Ordered text and images projected by user message index for this dispatch only.</para>
    /// </summary>
    internal IReadOnlyDictionary<int, IReadOnlyList<ProjectedUserContent>>? UserContent { get; init; }
}
