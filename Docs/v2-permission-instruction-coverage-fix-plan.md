# V2 权限会话外部路径指令覆盖修复计划

状态：待实施（2026-12-04，`runtime-tmp-v2` 阶段 4 真机验收第 6 项发现）。

## 1. 现场问题

在 `runtime-tmp-v2` 阶段 4 真机验收第 6 项（C2 授权读取窗口整树退出语义）中，新建 Desktop V2 权限会话并在「请求批准」模式下触发 `list_files` 访问工作区外 C2 目录 `C:\Users\banned\.kube`；即便用户在审批卡中显式批准了「本轮（Turn）」授权，工具执行仍立即失败：

```text
Tool 'list_files' failed: Argument 'instruction coverage': path 'C:\Users\banned\.kube'
escapes the workspace root 'D:\Build\SandboxTest'.
```

影响范围：
- 所有新建 V2 权限会话中，经用户审批放行的工作区外文件工具调用（`list_files`、`read_file`、`search_text`、`apply_patch`）均会在执行期被 `InstructionCoverage.EnsureCoveredDirectory` 硬拒；
- 间接阻断依赖活跃 `additional-path-read` Grant 进入 `AuthorizedReadCoordinator` 的 C2 沙箱 Shell 授权读取窗口（`runtime-tmp-v2` 验收矩阵 #1 后半段 / 第 6 项）。

## 2. 根因分析

权限架构重构切到 V2 后，新建会话只写入 `Session.PermissionSelectionV2`，旧版 `Session.PermissionSelection` 恒为 `null`。但 [ChatSessionHost.cs](../TinyHarness.Core/Services/Session/ChatSessionHost.cs) 中两处与项目说明预检和指令覆盖相关的逻辑仍只检查了旧字段 `host.Session.PermissionSelection`：

1. **[ChatSessionHost.cs:1088-1089](../TinyHarness.Core/Services/Session/ChatSessionHost.cs#L1083-L1091)**：
   - 构造 `InstructionCoverage` 时传入 `allowExternalPaths: host.Session.PermissionSelection is not null`，对所有 V2 会话恒为 `false`；
   - 导致 [ProjectInstructionSnapshot.cs:478-479](../TinyHarness.Core/Models/ProjectInstructions/ProjectInstructionSnapshot.cs#L475-L483) 的 `EnsureCoveredDirectory` 跳过外部路径放行分支，对任何工作区外路径直接经 `_workspace.ResolveInside(..., "instruction coverage")` 抛越界异常。
2. **[ChatSessionHost.cs:987-988](../TinyHarness.Core/Services/Session/ChatSessionHost.cs#L983-L998)**：
   - `LoadForScopesAsync` 过滤 `InstructionScopes` 时使用 `host.Session.PermissionSelection is null || Workspace.IsInside(...)`，对所有 V2 会话恒为 `true`；
   - 未将工作区外工具目标从项目说明预检范围中剔除，违背“不在审批前读取其他项目规则文件”的原设计约束。

## 3. 修复方案

1. **统一权限会话判断**：
   - 在 `ChatSessionHost` 提取单一辅助判定，同时覆盖 `Session.PermissionSelectionV2`、历史 `Session.PermissionSelection` 与显式注入的 `_permissions`（实施前核对无权限模式单测契约，确保无权限会话仍保持 `allowExternalPaths = false`、不放松外部路径边界）。
   - 同步修复 `ChatSessionHost.cs` 第 987 行（过滤外部 `InstructionScopes`）与第 1089 行（传入正确的 `allowExternalPaths`）。
2. **排查同类遗漏**：
   - 全仓检查仍直接引用旧 `PermissionSelection` 的非迁移代码路径，确认无其他因忽略 `PermissionSelectionV2` 导致的逻辑分叉。

## 4. 验证与补测计划

1. **离线回归单测（`TinyHarness.Tests`）**：
   - V2 会话（`PermissionSelectionV2 != null` 且 `PermissionSelection == null`）下，经批准的工作区外 `list_files` / `read_file` 通过 `InstructionCoverage` 校验，且预检不把外部路径送入 `LoadForToolScopeAsync`；
   - 无权限会话下，工作区外路径继续在 `InstructionCoverage` 边界 fail-closed；
   - V2 会话批准 C2 路径（Turn 范围）后，同轮 `shell` 携带 `authorized_read_paths` 正确进入 `AuthorizedReadCoordinator`。
2. **真机补测（补齐 `runtime-tmp-v2` 第 6 项）**：
   - 新开 V2 会话前准备无害 C2 测试文件（如 `%USERPROFILE%\.kube\c2-test.txt`）；
   - 「请求批准」模式下先经 `list_files` 审批该目录（选「本轮（Turn）」），紧接着在同轮通过 `shell` 读取该文件并派生一个 3 秒退出的普通子进程（避免 `-WindowStyle Hidden` 触发模型拒答）；
   - 核对：沙箱切至专用授权账户且成功读取内容 → 宿主等待整树退出后恢复窗口且不抛 `ToolExecutionUncertainException` → 下一轮普通 `shell` 再次被内核拒读 → `%LOCALAPPDATA%\TinyHarness\authorized-read-state\authorized_read_state.json` 未禁用且槽位归零。
   - 补测通过后将完整真机验收结论补充记录至 [sandbox-runtime-temp-isolation-plan.md](sandbox-runtime-temp-isolation-plan.md)。
