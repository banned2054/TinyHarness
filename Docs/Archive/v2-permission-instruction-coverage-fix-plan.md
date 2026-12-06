# V2 权限会话外部路径指令覆盖修复计划

已于 2026-12-05 实施并通过离线回归验证，2026-12-06 完成现场用例 6 真机补测并归档。缺陷于 2026-12-04 在 `runtime-tmp-v2` 阶段 4 的现场用例 6 中发现。

## 1. 现场问题

**现场用例 6 对应主计划真机验收矩阵 #1 后半**，验证 C2 授权窗口是否保持到整棵进程树退出。矩阵 #6 检查槽位 DACL 契约和槽位根防篡改。[主计划验收矩阵](sandbox-runtime-temp-isolation-plan.md#5-验收矩阵)

在新建的 Desktop V2 权限会话中，用户在「请求批准」模式下为访问工作区外 C2 目录的 `list_files` 调用选择了「本轮（Turn）」。获批后，工具在执行期报出以下错误。

```text
Tool 'list_files' failed: Argument 'instruction coverage': path 'C:\Users\banned\.kube'
escapes the workspace root 'D:\Build\SandboxTest'.
```

同一检查也影响工作区外的 `read_file`、`search_text` 和 `apply_patch`。权限引擎按基线自动放行或经审批放行的外部调用都可能被误拒。本次现场记录止于 `list_files` 的指令覆盖报错，C2 授权窗口和整树退出时序仍待验证。

### Grant 生效时点

权限引擎接受 C2 读取请求的「本轮（Turn）」批准时，`AgentLoop` 会在文件工具派发前登记活跃的 `additional-path-read` Grant。之后的普通工具执行错误按工具结果处理，已登记的 Grant 继续按其生命周期生效，直至用户回合结束或提前撤销。现场是否登记成功，应以授权审计为准。[审批处理](../../TinyHarness.Core/Services/Agent/AgentLoop.Permissions.cs#L132-L189) · [回合结束处理](../../TinyHarness.Core/Services/Session/ChatSessionHost.cs#L525-L542)

工作区沙箱 `shell` 在准备阶段冻结活跃 Grant 快照。同一批次内的工具会在审批前统一准备，因此补测应在**同一用户回合的后续工具批次**准备 `shell`，使它拿到刚获批的读根。获批根落入沙箱的拒读范围时，后端将该读根分流为 `authorized_read_paths`，并由 `AuthorizedReadCoordinator` 协调授权窗口。[工具批次准备](../../TinyHarness.Core/Services/Agent/AgentLoop.cs#L420-L429) · [Shell 授权快照](../../TinyHarness.Core/Services/Tools/ShellTool.cs#L272-L310) · [C2 路由](../../TinyHarness.Core/Services/Runtime/WindowsSandbox/AuthorizedReadCoordinator.cs#L211-L219)

## 2. 根因分析

权限架构重构切到 V2 后，新建 V2 会话写入 `Session.PermissionSelectionV2`，旧版 `Session.PermissionSelection` 为空。`ChatSessionHost` 中与项目说明预检和指令覆盖相关的两处判断仍只读取旧字段。

1. 构造 `InstructionCoverage` 时，`allowExternalPaths` 在仅有 V2 选择的会话中为 `false`，导致 `EnsureCoveredDirectory` 对已放行的工作区外目标抛越界异常。[宿主覆盖凭据](../../TinyHarness.Core/Services/Session/ChatSessionHost.cs#L1083-L1091) · [目录覆盖检查](../../TinyHarness.Core/Models/ProjectInstructions/ProjectInstructionSnapshot.cs#L475-L483)
2. `LoadForScopesAsync` 过滤 `InstructionScopes` 时，旧字段为空会让工作区外目标进入加载器。加载器目前会跳过工作区外绝对路径，宿主仍需在交给加载器前按项目范围过滤。[宿主预检](../../TinyHarness.Core/Services/Session/ChatSessionHost.cs#L983-L998) · [加载器路径检查](../../TinyHarness.Core/Services/ProjectInstructions/ProjectInstructionLoader.cs#L65-L84)

## 3. 修复方案

1. **统一权限会话判断**
   - 在 `ChatSessionHost` 提取单一辅助判定，同时覆盖 `Session.PermissionSelectionV2`、历史 `Session.PermissionSelection` 与显式注入的 `_permissions`。无权限会话保持 `allowExternalPaths = false`。外部目标的基线许可、审批和派发复核仍由权限引擎决定。
   - 同步修复 `ChatSessionHost.cs` 第 987 行（过滤外部 `InstructionScopes`）与第 1089 行（传入正确的 `allowExternalPaths`）。
2. **排查同类遗漏**
   - 全仓检查仍直接引用旧 `PermissionSelection` 的非迁移代码路径，确认无其他因忽略 `PermissionSelectionV2` 导致的逻辑分叉。

## 4. 验证与补测计划

### 离线回归单测（`TinyHarness.Tests`）

- 通过 `ChatSessionHost`、文件工具和项目说明加载器验证仅有 V2 选择的会话。获批的工作区外 `list_files` / `read_file` 正常完成，审批被拒的调用保持未派发，预检传给加载器的范围限于工作区。
- 覆盖历史权限选择、仅显式注入权限引擎以及无权限会话。无权限会话的工作区外调用在 `InstructionCoverage` 边界继续 fail-closed。
- V2 会话接受 C2 读取的 Turn 批准后，验证后续工具批次的工作区沙箱 `shell` 拿到活跃读根，后端生成 `authorized_read_paths` 并进入 `AuthorizedReadCoordinator`。

### 真机补测（现场用例 6，矩阵 #1 后半）

使用仅含无害数据的独立测试目录，确认该目录命中本次测试策略的 C2 分类和普通沙箱拒读范围。在启用「请求批准」的 V2 会话中通过 `list_files` 取得 Turn 授权，再让同一用户回合后续工具批次的工作区沙箱 `shell` 读取测试文件，并产生一个在 runner 退出后仍存活一段可观测时间的后代进程。

留存以下证据，并用脱敏时间线关联工具调用 ID、Grant ID、runner 和后代进程的 PID 以及槽位编号。

1. **授权生效。** 记录 Turn Grant 生效，Shell 进入 C2 窗口并使用专用授权账户成功读取测试文件。
2. **整树退出。** 记录 runner 已退出时外层 Job 中仍有后代存活，且授权窗口仍处于持有状态。随后记录后代退出、外层 Job 的 `ActiveProcesses` 归零。
3. **恢复与释放。** 记录 Job 归零后才开始恢复 ACL，恢复成功并清除本次 `WindowOpen` 守卫后才释放授权窗口。本次执行正常结束，无 `ToolExecutionUncertainException`。
4. **终态核对。** 记录下一用户回合的普通沙箱 `shell` 对同一文件收到内核拒读、本次执行未留下授权禁用状态，以及本次槽位租约已回收。

以上证据用于签收 #1 后半的正常退出路径。等待超时后终止外层 Job 并确认归零，以及仍无法确认整树退出时持久化禁用，分别记录已有证据或标为未验证。补测结果按矩阵编号回填到主计划。[整树退出契约](sandbox-runtime-temp-isolation-plan.md#32-外层嵌套-job-与进程树退出语义)

## 5. 真机补测记录（2026-12-06）

- **测试环境**：Windows 10.0.26300，使用 `banned2054/codex@cd3862b2f624ed3f19e9929a1459454d59afcb0b` 编译的沙箱组件，启用 `HumanApproval` 的 V2 会话（`Session.PermissionSelection = null`、`Session.PermissionSelectionV2 = HumanApproval`），测试目标为 `C:\Users\banned\.kube\c2-verify-case6.txt`（独立无害测试文件，运行后已清理），槽位 `slot-00`。
- **正常退出路径（已通过）**：
  1. **授权生效**：Turn 1 批次 1 `list_files`（`call_c2_list`）经审批获得 Turn Grant（`grant-b1244c3919c248509700f47c3eef3bfa`）并成功列举 `.kube`；批次 2 `shell`（`call_c2_shell`）进入 C2 授权窗口（`window acquired` → `disable persisted kind=WindowOpen` → `version=7` 授权刷新），以 `r9000p-16pro\tinyharnessauthoff` 成功读取测试文件并派生 `Start-Sleep -Seconds 6` 的后代进程（`PID=11496`），runner 随即退出 `0`。
  2. **整树退出**：runner 退出后协调器继续持窗约 5.8 秒，待后代 `PID=11496` 退出且外层 Job 进程树清空后才进入恢复。
  3. **恢复与释放**：Job 归零后执行退出恢复刷新（`helper exit code=0`、`authorized-read|restore ok` 清除 `WindowOpen`、`window released`），Turn 1 正常完成且无 `ToolExecutionUncertainException`。
  4. **终态核对**：Turn 2（下一用户回合）普通沙箱账户 `r9000p-16pro\tinyharnessoffline`（`version=5`）读取同一文件收到内核拒绝（`访问被拒绝`）；`AuthorizedReadDisableState.Disabled = False`；`runtime-tmp-v2\slots` 剩余槽位数 `0`。
- **未验证边界**：外层 Job 等待超时后的强制终止路径，以及无法确认整树退出时持久化禁用状态路径本次未实测，保留为未验证边界。
