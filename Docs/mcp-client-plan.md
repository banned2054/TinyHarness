# MCP 客户端接入计划

2026-12-11 · 待评审

TinyHarness 作为 MCP host，连接用户配置的外部 MCP server，把选定的工具声明提供给 AI，并在用户批准后代为调用。首个交付切片覆盖 CLI `run`、CLI `chat` 和 Desktop 的 Streamable HTTP 工具调用。本地 stdio 紧随其后，单独验收进程启动和回收。现有 `tinyharness mcp` 提供只读 `ask_glm` worker，本计划的实施范围限于客户端。 [CLI 服务端入口](../TinyHarness.Cli/Program.cs) · [M9 记录](Archive/m9-demo.md)

## SDK 选择

- MCP 由 Anthropic 发起。官方 C# SDK 位于 `modelcontextprotocol/csharp-sdk`，由 MCP 项目与 Microsoft 协作维护。选用 NuGet 的 `ModelContextProtocol.Core`，调研时的稳定候选为 `2.4.1`。Core 包包含客户端 API 和传输，额外的宿主注册与 ASP.NET Core 服务端包无需引入。该接入独立于模型供应商。 [Anthropic 公告](https://www.anthropic.com/news/model-context-protocol) · [Microsoft 合作公告](https://developer.microsoft.com/blog/microsoft-partners-with-anthropic-to-create-official-c-sdk-for-model-context-protocol/) · [SDK 仓库](https://github.com/modelcontextprotocol/csharp-sdk) · [NuGet 2.4.1](https://packages.nuget.org/packages/ModelContextProtocol.Core/2.4.1)
- SDK 提供 `McpClient.CreateAsync`、`ListToolsAsync` 和 `CallToolAsync`。采用显式 Streamable HTTP 模式，协议协商交给 SDK。v2 支持 `2026-07-28` 的 discovery，也能与仍使用 `initialize` 的实现协商。使用分页重载控制清单读取，调用走接收 `CallToolRequestParams` 的重载，以 `JsonElement` 保留参数的 JSON 类型，实际报文和路由参数头行为由探针核对。 [客户端 API](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Client.McpClient.html) · [调用参数](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Protocol.CallToolRequestParams.html) · [协议兼容说明](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/stateless/stateless.html)
- `v2.4.1` 的 Core 提供 `net10.0` 资产，并为现代目标声明 `IsAotCompatible`。SDK 为常用协议类型提供源生成 JSON 契约。其 `net10.0` 资产依赖 `Microsoft.Extensions.AI.Abstractions >= 10.11.0`，须检查与仓库 `Microsoft.Extensions.AI.OpenAI 11.0.1` 一起还原后的实际依赖图。该版本也修复了带 annotations 的工具结果和结构化结果中显式 `null` 的序列化问题。TinyHarness 的 .NET 11 NativeAOT 和两条模型协议需以实际产物验收。 [Core 项目](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.4.1/src/ModelContextProtocol.Core/ModelContextProtocol.Core.csproj) · [JSON 工具](https://csharp.sdk.modelcontextprotocol.io/api/ModelContextProtocol.McpJsonUtilities.html) · [2.4.1 发布说明](https://github.com/modelcontextprotocol/csharp-sdk/releases/tag/v2.4.1) · [仓库依赖](../TinyHarness.Core/TinyHarness.Core.csproj)

选择 TinyHarness 本地转接 MCP。模型服务继续接收现有的工具声明和 tool result，TinyHarness 持有 MCP 凭据、执行审批和实际派发。Chat Completions 与 Responses 共用这条路径，无需加入供应商专用的 MCP connector，也无需另建 JSON-RPC 实现。

## 配置和首次使用

复用 CLI 与 Desktop 共用的用户配置。建议新增 `settings.mcpServers`，字段名在实施前随配置契约确认。每个 server 默认禁用，启用项还需列出允许发布给模型的 MCP 原始工具名。项目 `tinyharness.json`、`AGENTS.md`、导入的会话、模型输出与 server 返回的说明均无权注册、修改或启用连接。用户配置缺失、没有启用项或白名单为空时无需连接。

```json
{
  "settings": {
    "mcpServers": {
      "reference": {
        "enabled": true,
        "transport": "streamableHttp",
        "url": "https://mcp.example.net/mcp",
        "bearerTokenEnvironmentVariable": "TINYHARNESS_MCP_REFERENCE_TOKEN",
        "allowedTools": ["search_docs", "get_document"]
      }
    }
  }
}
```

- 首版通过用户配置启停和选择工具，两端在普通工具卡与审批中显示 server ID 和工具名。配置展示只显示凭据引用与连接状态。保存供应商、代理或权限设置时须保留 MCP 配置。新增 Desktop 配置编辑页、交互式 OAuth、旧式 HTTP+SSE、MCP Apps、resources、prompts、sampling、elicitation、roots 和任务扩展另行评估。
- HTTP 连接接受 HTTPS，本机验证和本地服务可显式配置无认证的 loopback HTTP。凭据可选，首版只接受 endpoint 专属的 bearer 环境变量引用。禁止 URL 内嵌凭据，关闭自动重定向，服务端返回的地址不改写目标。使用独立的 HTTP 客户端策略，凭据、Cookie 和模型 provider 的认证及代理配置互不继承。
- 仅在普通会话提交实际任务后、首个模型请求前发现工具。被工作区守卫判为只读／未信任，或处于会话副作用阻断时，跳过外部工具的发现与注册。连接或辅助诊断只发送 MCP 协议所需的数据。缺失凭据、无效 MCP 配置项和发现失败均给出可见诊断，跳过受影响的 server，其余工具和会话继续可用。只读 worker、会话标题生成与 AI 审核员不注册外部工具。

## 工具链与运行生命周期

1. **组合入口。** 在 Core 中放置客户端适配与协议 DTO 映射，MCP SDK 类型止于该层。CLI 与 Desktop 组合根向 `ChatSessionHost` 提供可选的客户端配置和连接入口，由普通 Run 在创建 `AgentLoop` 前完成发现并合并现有内置工具，形成单个不可变 `ToolRegistry`。目录与模型定义来自同一份快照。 [CLI 组合根](../TinyHarness.Cli/Program.cs) · [Desktop 组合根](../TinyHarness.Desktop.Runtime/DesktopSessionFactory.cs) · [会话宿主](../TinyHarness.Core/Services/Session/ChatSessionHost.cs) · [工具注册表](../TinyHarness.Core/Services/Tools/ToolRegistry.cs)
2. **发现和命名。** 每次 Run 对已启用的 server 发现一次，跨页按原始名字过滤。以 server ID 与原始工具名生成稳定、模型兼容的名称，例如 `mcp_reference_search_docs`。统一使用 ASCII 字母、数字和下划线，最多 64 字符，替换非法字符或截短时以原始身份追加稳定哈希，组合后与内置名和其他外部名做冲突检查。派发始终用登记的原始工具名。重复条目或冲突给出诊断并禁用歧义项。限制 server、页数、工具数、JSON 深度、描述和 schema 体积，检测循环游标。服务端自报 ID 和描述只作数据。
3. **声明与参数。** 从工具 `inputSchema` 构造 `ToolDefinition.Parameters` 的独立 `JsonObject`，保留嵌套类型、必填字段与约束，继续由 `MicrosoftAiChatClient` 生成两种协议的声明。首版只接收对象 schema 与能按现有工具声明送出的形态。解析参数时拒绝重复键、非对象和超限输入，保留 JSON 数组、数字、布尔、对象及显式 `null`。工具的业务校验仍由 MCP server 处理。对客户端尚不支持的 schema 或会改变出站承载方式的扩展（例如 `x-mcp-header`），不给该工具注册可调用名称，并解释原因。 [工具协议](https://modelcontextprotocol.io/specification/2026-07-28/server/tools) · [本地工具定义](../TinyHarness.Core/Models/Tools/ToolDefinition.cs) · [模型适配](../TinyHarness.Core/Services/ChatCompletions/MicrosoftAiChatClient.cs)
4. **快照与收尾。** 同一 Run 内复用每个 server 的连接和目录，在下个 Run 重新发现。关闭、取消、失败与部分初始化都须释放客户端和传输。派发前同时校验用户配置与宿主权限修订，用户禁用或修改连接、撤销工作区信任、发送补充使审批失效时，旧准备计划作废。恢复历史只读取已经保存的事实，新的用户任务使用当前配置和新快照。服务端可独立改变实现，快照的保证限于本地登记的身份和声明。

## 审批、结果与故障

外部调用实现现有 `ITool` 协议。Prepare 纯本地校验并冻结 server、目标地址、原始工具名、参数、连接和目录修订。Authorize 走 `PermissionEngine` 和既有审批事件，Execute 复核并消费绑定本次派发的一次性凭据，再发送 `tools/call`。模型供应商、MCP server 与描述文本均不能替用户批准。

- 新增独立的外部调用能力，归入非只读操作，明确要求**单次人工确认**，包括「帮我批准」模式。现有未知能力默认可以申请更长 Grant，需显式收紧这条路由，把人审路由与持久命令规则的差异审查分开。执行时确认具备有效权限引擎、工作区守卫和派发凭据。常设网络信任、Shell 命令规则、已有 Grant 和服务端的 `readOnlyHint` 均不产生 MCP 授权。HTTP 按宿主发起的外部服务调用展示，服务端操作受其自身权限约束。 [权限引擎](../TinyHarness.Core/Services/Permissions/PermissionEngine.cs) · [授权范围](../TinyHarness.Core/Models/Permissions/GrantScope.cs) · [审批路由](../TinyHarness.Core/Services/Permissions/AiRoutedApprovalProvider.cs) · [工具接口](../TinyHarness.Core/Services/Tools/ITool.cs)
- 审批卡显示目的地、原始工具名、本次发送的参数及可能的外部副作用。显示使用现有脱敏和转义，并显式标记隐藏内容。值无法安全、完整说明且会影响用户判断时拒绝派发，避免用户批准被截断的请求。日志记录调用标识、目的地、审批和结局，凭据、HTTP 头及完整异常报文不得进入模型、日志或会话。模型输出与 MCP 结果仍按仓库现有会话持久化和出站脱敏边界处理。无可用人工审批通道时返回审批不可用，适用于重定向标准输入的 CLI 调用。 [本地正文与各出口脱敏](Archive/session-persistence-design.md#44-按用途和出口处理脱敏)
- 文本块与 `structuredContent` 转为有界的 `ToolResult.Content`，保留有效 JSON 或给出清楚的超限说明。只报告未支持的图片、音频、资源链接或嵌入内容类型，不自动读取链接，不把 server instructions 当作系统指令。分别限制解析前的传输响应与模型可见结果，并复用 Agent 现有工具次数、时长和上下文预算。 [SDK 工具结果](https://csharp.sdk.modelcontextprotocol.io/v2/api/ModelContextProtocol.Protocol.CallToolResult.html)
- 区分审批拒绝或确认未发送、server 返回 `isError` 的失败、以及已派发后因超时、断线、取消或响应超限而无法确认结果。服务端报错也可能已经产生副作用。对结果未知的调用，沿现有执行不完整、意图记录与 `NeedsInspection` 路径处理，并让提示指向对应外部服务。不得自动重发 `tools/call`。SDK 可能用 GET 恢复响应流，探针要用对端计数区分取回结果与重发工具调用，并验证超时适用于整个调用。 [SDK HTTP 传输源码](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.4.1/src/ModelContextProtocol.Core/Client/StreamableHttpClientSessionTransport.cs) · [Agent 循环](../TinyHarness.Core/Services/Agent/AgentLoop.cs) · [会话中断结算](../TinyHarness.Core/Services/Session/ChatSessionHost.cs)

## 实施顺序与验收

| 阶段 | 交付 | 通过条件 |
|---|---|---|
| 1. SDK 与 NativeAOT 探针 | 在隔离的测试用目录中固定候选包，使用本机无凭据的 Streamable HTTP 测试服务，执行发现、分页、文本与结构化调用。 | .NET 11 禁用反射 JSON，`win-x64` NativeAOT publish 后原生产物调用成功，覆盖新 discovery 和旧 initialize 两条协议协商路径。核查依赖还原、trim/AOT 警告及调用是否被自动重发。失败则先定位 SDK 或宿主调用路径，择版本后复验。 |
| 2. HTTP 共用闭环 | 接入用户配置、发现快照、工具映射、单次审批与结果记录。CLI `run`、新建／续聊 `chat` 与 Desktop 走同一 Core 接入。 | 用脚本模型和本机协议服务完成「发现 → 发布真实 schema → 模型发起调用 → 批准 → 对端恰好调用一次 → 模型收到结果」。覆盖两种模型协议、Desktop Runtime 和审批展示。无配置及拒绝、取消、只读工作区、目标变更均确认无对应出站调用。按项目规范执行 CLI／Desktop 的 NativeAOT publish 与仓库外原生产物 smoke。 |
| 3. 本地 stdio | 扩展同一 server 配置与适配层，支持用户指定的已安装本地程序。发布工具前，由宿主在人机边界确认程序启动，再建立 SDK 客户端并枚举工具。 | 用本地测试进程验证权限、逐行 JSON、stderr 诊断、环境隔离、取消后进程树退出及 NativeAOT 产物。连接失败、审批被拒或执行后端不可用时保留 HTTP 能力。 |

阶段 2 还需覆盖坏 schema、工具名冲突、目录和响应分页限额、配置保存往返、旧会话恢复及日志脱敏。对部分初始化、凭据缺失、超时和断线用对端记录核对零派发或一次派发，并检查未知结果阻断。回归现有 worker 的离线握手／工具清单。默认验证只使用本机测试服务与脚本模型，复用现有测试用目录、离线 smoke 和产物管理。真实远端、模型和 Desktop 界面验收分别记录，另行授权后再做。 [发布与离线验收](Guides/releasing.md)

阶段 3 的启动审批独立于工作区信任和后续工具调用审批。SDK 的 `StdioClientTransport` 会直接启动进程，并默认继承环境，因此要先完成宿主的启动审批。启动为用户配置的绝对可执行路径和参数数组，绑定审核过的程序身份、固定工作目录和最小环境白名单。审批展示所用后端与 OS 隔离状态。先验证现有执行后端能否在现行权限契约下提供双向 stdio 与进程树所有权，再决定采用 SDK 自带启动或接管传输。验收通过后才交付 stdio，后端不可用时跳过该 server。启动及连接由 Run 持有，模型调用不能更换命令、环境或工作目录。 [SDK stdio 源码](https://raw.githubusercontent.com/modelcontextprotocol/csharp-sdk/v2.4.1/src/ModelContextProtocol.Core/Client/StdioClientTransport.cs) · [现行权限契约](Archive/permission-architecture-plan.md#permission-product-contract)
