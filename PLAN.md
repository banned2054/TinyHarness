# TinyHarness.NET 计划入口

项目处于预览阶段。版本变化见[更新日志](Docs/CHANGELOG.md)，设计和使用指南见[文档导航](Docs/README.md#documentation)。

## 当前活动计划

- [会话存储重构计划](Docs/session-storage-refactor-plan.md)的 **R0**（[R0 基线报告](Docs/Design/session-storage-baseline.md)）、**R1**（[会话存储统一契约](Docs/Design/session-storage-contract.md)）、**R2-A**、**R2-B** 与 **R2-C** 均已完成并通过独立 Review。**R2-D 本轮实施与收尾已通过独立复核（仅实施审查，未发现需继续改代码的问题），进一步性能优化延期**：常规存储+双协议回归 **287/287 全绿**（`R2DWriteFairnessTests` 8/8、干净环境 2W1R 全项 MET、`win-x64` NativeAOT 0 警告发布与原生离线 smoke 全过）；但须严格区分“实施复核通过”与“原冻结性能准入通过”——**3 项原冻结写入阈值仍未达标**（干净环境复测 `1284.35>575 ms`、`3101.05>2106.33 ms`、`6.009>4.0 ms`；同窗归因 `Single1000` 为同机 R0 的 `0.608×`、`Multi5x50` 为 `1.40×`；钉住 WAL 末 200 批均值约 `51.62/53.92` 帧/批），独立 `[Explicit]` 零退避 40 次压力对照失败保留。**不改阈值、不冒称性能准入通过；R3～R6 未启动，未授权生产切换或用户数据迁移**（生产 `schema_version` 仍为 2）。详见 [R2-D 实测结论与架构决策](Docs/Design/session-storage-contract.md#r2-d-decisions) 与 [专项计划 R2-D 状态](Docs/session-storage-refactor-plan.md#r2-d-report)。

- [Desktop 会话时间线](Docs/desktop-conversation-rendering-and-paging-plan.md)已实施至 M4。保留 Core 既有失败和 Desktop 跳过项的验收边界。Windows 真机窗口切换、触控板惯性仍待验证，M5／M6 按 §3.5、§3.6 实测决定。

- [多模态输入](Docs/multimodal-input-plan.md#native-image-progress)的三个图片阶段已本地提交。原生图片遗留项、[辅助视觉模型](Docs/multimodal-input-plan.md#vision-model)和 [MCP 图片理解](Docs/multimodal-input-plan.md#vision-mcp)的受限环境回归及真实环境验证范围见专项计划。

## 后续方案

- [用量统计与会话上下文计划](Docs/usage-and-context-plan.md)（草案，未排期）。展示单个会话的上下文占用与累计用量，支持从全局按月、周、日、小时下钻到分钟。建议先统一请求计数，再接入子智能体。
- [内置子智能体（Subagent）计划](Docs/subagent-plan.md)（草案，未排期）。先支持单个只读调查任务，再支持有并发上限的多任务协作。写入与跨轮恢复单独评审。
- [MCP 客户端接入计划](Docs/mcp-client-plan.md)（待评审）。让 CLI 和 Desktop 会话调用用户配置的外部 MCP 工具，先完成 Streamable HTTP，再接入本地 stdio。
- 无项目会话独立工具目录（写目录与内置文件工具隔离）及新平台沙箱后端评估（如 Windows 11 24H2+ MXC）。

## 待调查与验证

- **空响应中断**。收到 `stop` 却无正文或工具调用时，先核对模型、供应商和流式适配层诊断。仅在确认未启动工具时评估有界重试，保留取消和预算限制，不重放已完成的编辑。
- **过度调查**。比较静态提示、运行中提醒和可选阶段切换对首次有效修改耗时、任务完成质量、必要验证及误中断率的影响。只读任务单独评价，不按耗时或调用次数强制切换，也不恢复全模型默认预算上限。
- **进程输出编码**。宿主与 Windows 沙箱已有修复。跨平台仍需分别核对 Direct、Shell 的 stdout／stderr 原始字节、混合编码、跨块字符、固定头尾裁剪和回放。保留 Windows 控制台握手，尊重其他平台 Locale，不强制覆盖 `LC_ALL`。
- **Windows PowerShell 5.1 文件读取**。控制台代码页不决定无 BOM 文件的解码。新会话优先使用 `read_file`、`search_text`，用 PowerShell 读取已知 UTF-8 文件时显式指定 `-Encoding UTF8`。旧会话沿用已保存提示，不改写命令、文件或历史。真实模型遵循情况与重开后的显示待验。

## 维护入口

- [权限与审批](Docs/Guides/permission-modes.md) · [Windows 沙箱](Docs/Design/windows-sandbox-management.md) · [本地原文与脱敏](Docs/Design/session-persistence-design.md#44-按用途和出口处理脱敏)
- <a id="session-list-sqlite-index"></a>[会话列表与 SQLite 索引](Docs/Design/session-list-index-design.md) · [工作规则](AGENTS.md)

旧计划与验收记录可从 Git 历史查阅。历史结果不代表当前验证通过，也不授予后续操作权限。
