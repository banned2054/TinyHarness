using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>由当前 Run 提供逻辑声明、参数校验与已生效的图片选择。</para>
///     <para>Supplies the logical declaration, validation and effective image selections from the current run.</para>
/// </summary>
internal sealed record McpImageToolBinding(
    ToolDefinition Definition, Action<JsonObject> ValidateArguments, Func<JsonObject, McpImagePayload> Prepare,
    Func<CancellationToken, Task<bool>> IsCurrentAsync, int? ResultCharacterLimit = null,
    Func<bool>? MatchesActiveTarget = null);
