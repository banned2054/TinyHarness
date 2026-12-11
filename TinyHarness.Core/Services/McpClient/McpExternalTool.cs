using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         一个已登记的外部工具：来源 server 与目的地、登记的原始工具名（派发始终使用它）、发布给模型的名称
///         与声明，以及准备时用来判断“连接与目录是否仍然有效”的配置和目录修订。
///     </para>
///     <para>
///         One registered external tool: its source server and destination, the registered original tool name (always used
///         for dispatch), the name and declaration published to the model, and the configuration and catalog revisions
///         used to decide at preparation time whether the connection and catalog are still current.
///     </para>
/// </summary>
internal sealed record McpToolRegistration
{
    public required string ServerId { get; init; }

    public required Uri Endpoint { get; init; }

    public required McpServerConnection Connection { get; init; }

    public required string OriginalToolName { get; init; }

    public required string ToolName { get; init; }

    public required string Description { get; init; }

    public required JsonObject Schema { get; init; }

    public required string ConfigFingerprint { get; init; }

    public required string CatalogFingerprint { get; init; }
}
