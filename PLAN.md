# TinyHarness.NET 计划入口

更新日期：2026-12-14。

项目当前处于预览阶段，已发布版本见[更新日志](Docs/CHANGELOG.md)。本页维护当前活动计划、后续方案和文档入口。

## 当前活动计划

- [多模态输入支持计划](Docs/multimodal-input-plan.md#native-image-progress)的三个图片阶段均已在本地提交。[辅助视觉模型](Docs/multimodal-input-plan.md#vision-model)完成 8 轮审查，[MCP 图片理解](Docs/multimodal-input-plan.md#vision-mcp)完成 5 轮审查。各阶段记录保留原生图片遗留项、受限环境回归失败及真实环境未验范围。

## 后续方案

- [用量统计与会话上下文计划](Docs/usage-and-context-plan.md)（草案，未排期）。展示单个会话的上下文占用与累计用量，支持从全局按月、周、日、小时下钻到分钟。建议先统一请求计数，再接入子智能体。
- [内置子智能体（Subagent）计划](Docs/subagent-plan.md)（草案，未排期）。先支持单个只读调查任务，再支持有并发上限的多任务协作。写入与跨轮恢复单独评审。
- [MCP 客户端接入计划](Docs/mcp-client-plan.md)（待评审）。让 CLI 和 Desktop 会话调用用户配置的外部 MCP 工具，先完成 Streamable HTTP，再接入本地 stdio。
- [Desktop 会话渲染懒加载与尾部优先分页计划](Docs/desktop-conversation-rendering-and-paging-plan.md)：待排期。解决长会话重开停在最早 200 条、折叠态提前实例化全部视觉树及向上翻页尺寸跳变问题。
- 无项目会话独立工具目录（写目录与内置文件工具隔离）及新平台沙箱后端评估（如 Windows 11 24H2+ MXC）。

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
