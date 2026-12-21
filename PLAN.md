# TinyHarness.NET 计划入口

更新日期：2026-12-21。

项目当前处于预览阶段，已发布版本见[更新日志](Docs/CHANGELOG.md)。本页维护当前活动计划、后续方案和文档入口。

## 当前活动计划

- [Desktop 无缝会话时间线与按需历史渲染计划](Docs/desktop-conversation-rendering-and-paging-plan.md) 已开展 M1、M2、M3、M4。M4 无按钮时间线、双向有界窗口与资源预算已在本地实施并记录验证结果（Core 3864 通过／1 既有失败，Desktop 640 通过／4 跳过，win-x64 NativeAOT 发布无 trim/AOT 警告、`--offline-smoke` 退出 0），待 review 后提交。M5／M6 按计划第 3.5、3.6 节待实测评估。真实 Windows 窗口切换与触控板惯性回归仍待真机验收。

- [多模态输入支持计划](Docs/multimodal-input-plan.md#native-image-progress)的三个图片阶段均已在本地提交。[辅助视觉模型](Docs/multimodal-input-plan.md#vision-model)完成 8 轮审查，[MCP 图片理解](Docs/multimodal-input-plan.md#vision-mcp)完成 5 轮审查。各阶段记录保留原生图片遗留项、受限环境回归失败及真实环境未验范围。

## 后续方案

- [会话存储重构计划](Docs/session-storage-refactor-plan.md)（草案，待评审）。评估以 SQLite 业务库保存会话正文与增量执行事件，保留工具派发前的可靠提交和严格续聊。与 [Desktop M4～M6](Docs/desktop-conversation-rendering-and-paging-plan.md#storage-handoff) 共用长 Run 验收，组内完整浏览可先在旧后端实施。尚未切换存储或迁移用户数据。
- [用量统计与会话上下文计划](Docs/usage-and-context-plan.md)（草案，未排期）。展示单个会话的上下文占用与累计用量，支持从全局按月、周、日、小时下钻到分钟。建议先统一请求计数，再接入子智能体。
- [内置子智能体（Subagent）计划](Docs/subagent-plan.md)（草案，未排期）。先支持单个只读调查任务，再支持有并发上限的多任务协作。写入与跨轮恢复单独评审。
- [MCP 客户端接入计划](Docs/mcp-client-plan.md)（待评审）。让 CLI 和 Desktop 会话调用用户配置的外部 MCP 工具，先完成 Streamable HTTP，再接入本地 stdio。
- 无项目会话独立工具目录（写目录与内置文件工具隔离）及新平台沙箱后端评估（如 Windows 11 24H2+ MXC）。

### Windows 文件替换失败触发检查阻断（2026-12-17，已修复）

16:42:53，Desktop M2 自举修复的 Run `fd7604b9691449cc8341c08c3aaeb31a` 中，`call-00000074` 编辑 `ProcessSegmentItemViewModel.cs`。会话日志第 466 批允许执行，第 468 批记录“无法删除要被替换的文件。”，未超时，第 470 批记录 Failed 和待检查状态。当时磁盘仍匹配原始目标，未匹配替换内容。错误文本与 Win32 1175 一致，日志未保存 HRESULT，具体占用者或冲突原因未知。没有证据关联到另一路径的 ACL 提示。

已于同日修复：`ApplyPatchTool.WriteTextFileWithOutcomeAsync` 在 Windows 覆写路径复用 `AtomicFileReplacement.CommitAsync` 对 32、33、1175 执行有界重试并保留每次尝试前的目标边界/权限校验；`EditFileTool`、`WriteFileTool`、`ApplyPatchTool` 对可证明目标未变更的失败（替换前阶段、新建防覆盖、Windows 32/33/1175 瞬时冲突耗尽）返回普通工具失败并携带阶段、异常类型、HRESULT 与重试次数，1176/1177 与只读等未知/未完成结果仍保持阻断；`AgentLoop` 在阻断 `AgentResult.Error` 中附带原始工具错误。相关离线测试 `AtomicFileReplacementTests` / `EditAndWriteFileToolTests` / `ApplyPatchToolTests` 73/74 通过（1 项因受限环境缺少符号链接权限跳过）。

### 实施任务中的过度调查（研究备忘，未排期）

2026-12-15 复盘 Windows PowerShell 输出编码修复任务。一次 `deepseek-v4.1-flash` 运行持续约 93 分钟，发起 211 次模型请求，实际执行 241 次工具调用。模型首次报告确认根因后又调查了约 54 分钟。40 次文件写入或编辑请求指向临时实验目录，直到运行取消仍未修改产品源码。末期遇到的跨仓库写入探测被拒，无法解释此前的长时间调查。

用户在 Zcode 中也观察到类似行为。通过 prompt hook 要求证据充分后停止调查，或直接给出分钟级期限，效果都有限。跨环境观察提示模型行为可能是影响因素，具体成因仍待验证。

后续可用同一实施任务对比静态提示、运行中提醒和可选的阶段切换。重点观察模型反复确认同一结论后，新增实验是否仍会改变实现决策。若已有足够证据，可尝试保留已确认事实与真实阻塞，压缩调查上下文，引导模型先完成一个可独立验证的修改。

评估时记录首次有效修改耗时、最终交付质量、必要验证是否完成，以及正常调查被误打断的频率。只读诊断任务不以源码修改衡量进展。暂不据此恢复全模型默认预算上限，也不按耗时或调用次数强制切换阶段。

### 跨平台进程输出编码统一（低优先级，未排期）

2026-12-17，Windows Desktop 通过 `host/direct` 运行 `dotnet test` 时，stdout 中的中文测试状态出现乱码。现有 Windows PowerShell UTF-8 握手未覆盖这条路径。现象与按 GBK 解码 UTF-8 一致，尚未取得原始字节确认。

- 在进程执行层统一处理 Direct 和各类 Shell 的输出，供宿主与沙箱复用。分别捕获 stdout、stderr 原始字节并有界流式解码，保留跨块字符，不按程序名维护白名单。
- 候选顺序为显式编码、BOM、严格 UTF-8、平台回退。Windows 保留现有控制台握手并评估本地代码页回退。macOS 和 Linux 优先 UTF-8，尊重已有 Locale，不强制覆盖 `LC_ALL`。
- 先用原始字节复核 Windows 案例，再分平台验证 Direct 与 Shell、跨块字符及会话回放。明确混合编码、误判和已输出文本无法回退时的处理方式。子进程内部读错文件的问题另行处理。

### Windows PowerShell 5.1 默认读取无 BOM UTF-8 文件乱码（第一阶段引导已完成）

2026-12-16，在新版 Desktop 的 Windows 沙箱中重新读取同一份无 BOM UTF-8 文件。`Get-Content temp.yaml -TotalCount 40` 的中文字段乱码，加上 `-Encoding UTF8` 后正常。两次均退出 0。问题不只存在于旧会话；本次对照也不能判定旧记录是在保存前还是恢复时出现乱码。

控制台代码页 65001 不决定文件解码方式。Windows PowerShell 5.1 默认按系统 ANSI 代码页读取无 BOM 文本，本机按 GBK 解码时中文已损坏，后续 UTF-8 传输无法纠正。此前验收显式指定了 UTF-8，漏测默认读法。

2026-12-16，CLI 和 Desktop 新会话提示词及 Windows shell 工具描述已引导模型优先使用 `read_file` / `search_text`，用 PowerShell 读取或搜索已知 UTF-8 文件时显式传入 `-Encoding UTF8`。不改变默认解码，不自动改写命令、源文件或历史记录。代码页 936 下已用无 BOM 样例复现默认读取差异，显式读取与搜索正确；相关离线测试 Core 126/126、Desktop 2/2 通过。旧会话沿用保存的系统提示。真实模型是否遵循引导、新会话重开后的工具输出显示仍待人工验证。

### DeepSeek 自举开发：空响应中断与流式截断错误（2026-12-15 至 16）

- **任务中断，待调查。** `deepseek-v4.1-flash` 在 TinyHarness 内修改 Unicode 截断逻辑，已写入三份源码，尚未补测试。最后一次编辑成功，随后出现 `Model response contained no usable answer or tool calls`。AgentLoop 收到 `stop`，但没有有效正文或工具调用。同期目录权限提示不能解释该错误；尚未定位到模型、供应商或流式适配层。后续核对请求诊断，评估仅对确认未启动工具的空响应做有界重试，保留取消和预算约束，不重放已完成的编辑。
- **实现错误，已修复。** `ProcessOutputCapture` 每次滚动裁剪都重算头部，导致旧尾部混入头部。预算为 4 时，先输入 `A😀BC😀D` 再追加 `EF`，头部应为 `A` 而非 `AD`，尾部应为 `EF`。接管后新增 8 例，原实现失败 2 例；改为流式保留固定头尾槽位，结束时再避开代理对边界。相关回归 57/57 通过。后续保留同一输入按不同块大小写入的等价性检查。

## 文档入口

- 使用方式与已知限制：[英文 README](README.md)、[中文 README](Docs/README.md)。
- 文档分类与导航：[中文 README 文档导航](Docs/README.md#documentation)。
- 旧计划、设计与阶段记录：[Archive 索引](Docs/Archive/README.md)。
- [持久命令规则计划](Docs/Archive/persistent-command-rules-plan.md) 于 2026-12-10 完成 Windows 宿主执行核心验收，覆盖 Desktop 保存与重启、CLI 复用、参数边界和删除撤销，2026-12-11 归档。真实沙箱与 ACL 验收边界见归档记录。
- [沙箱运行时临时写根隔离与按契约校验（`runtime-tmp-v2`）](Docs/Archive/sandbox-runtime-temp-isolation-plan.md) 与 [V2 权限会话外部路径指令覆盖修复](Docs/Archive/v2-permission-instruction-coverage-fix-plan.md) 已于 2026-12-06 完成核心真机验收并归档（未单测的可选强杀 7B、Job 超时强杀、真实受管组代际刷新、8.3 短名与真实 Desktop GUI 边界保留于各文档）。
- [Windows 沙箱可用性收口计划](Docs/Archive/windows-sandbox-readiness-plan.md) 与 [CLI 工作区 ACL 按需准备](Docs/Archive/cli-workspace-acl-preparation-plan.md) 已于 2026-11-25 完成实施与主闭环真机验收并归档（残留的受阻目录真实 UAC 与已删除旧路径真实簿记清理未真机实测，保留于归档边界记录）。
- [会话存储治理与删除优化](Docs/Archive/session-storage-plan.md) 已于 2026-11-25 归档（S1–S5 实施、审查修复与离线／NativeAOT smoke 已于 2026-11-17 完成；真实用户 store 迁移、真实 GUI、双进程并发恢复与断电现场验收仍待授权，保留于归档边界记录）。
- 权限架构重构已归档。三级执行体系与延迟沙箱初始化仍以[权限契约](Docs/Archive/permission-architecture-plan.md#permission-product-contract)为准，C2 和双进程隔离的结果见[真机验收记录](Docs/Archive/permission-architecture-plan.md#c2-v7-acceptance-2026-11-19)。
- 历史总计划：[MVP／M1–M11](Docs/Archive/PAST_PLAN.md#m1-m11)、[M12–M17](Docs/Archive/PAST_PLAN.md#m12-m17)。
- 本轮移入归档的旧计划：[桌面 GUI 迁移](Docs/Archive/desktop-migration-plan.md)、[供应商与模型选择](Docs/Archive/session-model-switching-design.md)、[项目与会话](Docs/Archive/project-session-plan.md)。原未完成项和未验证范围保留在各文档中，多目录执行仍属另行实施范围。
- 当前本地内容与脱敏边界：[按用途和出口处理](Docs/Archive/session-persistence-design.md#44-按用途和出口处理脱敏)；本地正文与历史保留原文，诊断和审计继续脱敏。
- 持续维护的说明：[权限与审批](Docs/Guides/permission-modes.md)、[打包与发布](Docs/Guides/releasing.md)、[第三方许可维护](Docs/Guides/third-party-notices.md)。
- 工作规则：[AGENTS.md](AGENTS.md)。开始具体变更时读取相关设计或单项计划，并核对实际源码和工作区状态。

归档不取消仍有效的协议、安全、权限、数据完整性和 NativeAOT 约束，也不表示原计划的所有验收均已完成。历史记录不替代当前验证，不授予实施、真实模型调用、机器配置、Git 或发布权限。

<a id="session-list-sqlite-index"></a>

## Session 列表加载与 SQLite 索引

已完成项的最终状态、测量与未验证范围见[归档设计与验收记录](Docs/Archive/session-list-index-design.md#归档前计划入口记录)。
