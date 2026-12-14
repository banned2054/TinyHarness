using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Models.Tools;

/// <summary>
///     随模型请求发送的工具定义，包括名称、描述和参数 JSON Schema。
///     The JSON schema form of a tool, as sent to the model in a request. The schema
///     is a plain JSON fragment (serialized) so the model can validate arguments.
/// </summary>
public sealed record ToolDefinition
{
    public required string Name { get; init; }

    public required string Description { get; init; }

    /// <summary>
    ///     <para>外部 MCP 工具提供的原始参数校验，使用该实例的限额；普通工具为空。</para>
    ///     <para>The external MCP tool's raw argument validation with its instance limits; null for ordinary tools.</para>
    /// </summary>
    internal Action<ChatToolCall>? ValidateExternalMcpArguments { get; init; }

    /// <summary>
    ///     <para>对普通工具取 SDK 转换之前的原始 JSON，并在追加助手历史前验证。</para>
    ///     <para>Uses pre-conversion raw JSON for an ordinary tool and validates before appending assistant history.</para>
    /// </summary>
    internal Action<ChatToolCall>? ValidateRawModelArguments { get; init; }

    internal bool IsImageObservation { get; init; }

    /// <summary>
    ///     <para>外部 MCP 参数追加或回放前的凭据复核，涵盖宿主新登记的凭据。</para>
    ///     <para>Rechecks credentials before appending or replaying MCP arguments, including newly registered host credentials.</para>
    /// </summary>
    internal Action<ChatToolCall>? ValidateExternalMcpCredentials { get; init; }

    /// <summary>
    ///     <para>已登记的外部来源，用于在准备未返回计划时标识历史条目。</para>
    ///     <para>The registered external source, used to identify history entries when preparation returns no plan.</para>
    /// </summary>
    internal ExternalCallTarget? ExternalCallTarget { get; init; }

    /// <summary>
    ///     描述工具参数的 JSON Schema 对象；使用独立 JsonNode 文档以保持可裁剪和 NativeAOT 安全。
    ///     JSON Schema object containing "type"/"properties" describing the arguments
    ///     accepted by the tool. Stored as a JsonObject (a JsonNode) so it stays a
    ///     self-contained, trimming-safe document that can be serialized by a
    ///     source-generated context.
    /// </summary>
    public required JsonObject Parameters { get; init; }
}
