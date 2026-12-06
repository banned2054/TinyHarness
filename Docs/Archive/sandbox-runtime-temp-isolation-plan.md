# 沙箱运行时临时写根隔离与按契约校验计划（`runtime-tmp-v2`）

状态：阶段 1／阶段 2／阶段 3 已实施，阶段 4 核心真机验收已于 2026-12-06 完成并归档（未单测边界见 §7）。

## 1. 背景与问题

当前所有共享同一个 `windows-sandbox-home` 的会话与进程共用同一个 `<sandboxHome>\tmp` 作为默认临时写根（同时承载 `TEMP`、`TMP`、`DOTNET_CLI_HOME`、`HOME`、`USERPROFILE` 与两类 `AppData`）。

2026-11-25 与 2026-11-26 真机运行中暴露出以下问题：
1. 当上层目录（如 `AppData`）新增可继承 allow ACE 后，`tmp` 下残留的历史旧子目录（例如 `tmp\.dotnet`、`AppData`、`NuGetScratch`，owner 可能为旧沙箱账号 SID）若未同步继承该 ACE，会触发刷新后写继承校验（`WorkspaceAclInheritance.ValidateAsync`）fail-closed，阻断所有工作区 Shell 启动。
2. 对共享 `tmp` 直接执行“失败即清扫整树”或“按路径定点删首错”均不成立：
   - **并发误伤**：多个会话、并发命令及后台后代进程共享同一目录，刷新门释放后已启动的 runner 仍可关闭并按路径重开文件；缺少归属与进程树退出证明时删除会破坏其他正常执行。
   - **TOCTOU 与硬链接**：先按路径检查重解析点再按路径枚举/改属性/删除存在竞态，清除只读属性还可能通过硬链接波及 `tmp` 之外的文件。
   - **入口不一致**：普通 preflight 与 C2 恢复路径（`AuthorizedReadCoordinator`）共用 `SandboxPostRefreshValidation`，必须统一契约，不能只在单侧补丁自愈。

## 2. 目标与非目标

### 目标
1. **每次 Shell 执行独占一个沙箱自有临时写根**，旧 `<sandboxHome>\tmp` 退出新命令的环境、写根与热路径扫描。
2. **宿主单独管理槽位受保护显式 DACL 与契约校验**：槽位不再进入 Rust helper 的 `write_roots`，使上层新增继承 ACE 不再干扰沙箱自有新临时根的就绪判定；所有实际 spawn（含普通执行与 C2 内层执行）在启动前经同一契约校验并 fail-closed。
3. **进程树退出证明、跨进程租约与句柄绑定回收**：采用 Windows 嵌套外层 Job 跟踪整棵进程树退出；在 CLI 与 Desktop 共用同一 `sandboxHome` 的双进程场景下，确保分配、使用、后台后代占用、退役与回收互不干扰且对重解析点与硬链接保守处理。
4. **保持既有安全与构建约束**：普通宿主权限无 UAC 依赖、NativeAOT 兼容（`LibraryImport` + `SafeFileHandle` + 源生成 JSON）、保留 `ReadOnly` 对默认临时目录的只读边界、不放松用户工作区与用户声明额外写根的既有继承校验。

### 非目标
- 不自动清理仍可能被旧进程使用的历史 `<sandboxHome>\tmp`；旧树留到确认停用后再单独处理。
- 不改变用户工作区、用户显式声明的 `AdditionalWriteRoots` 或自定义 `SandboxTempRoot` 的既有 ACL 继承校验与授权边界。
- 首版不默认将 `DOTNET_CLI_HOME` 拆分为常驻目录，待测过冷启动代价后再评估。
- 首版不主动改写既有 `<sandboxHome>\nuget-cache` 与 `<sandboxHome>\tools` 的既有目录结构（两者若受上层继承漂移影响，登记为已知边界或后续按同类受保护 DACL 契约治理）。
- 首版不修改固定版本 Rust runner，也不改变单沙箱账户共享模型；因此**不提供整棵子树对独立 DACL 子项的硬隔离**（见 3.1 与 3.3 已接受边界，该需求若后续成为发布门槛须另行设计独立方案）。

## 3. 核心设计（方案 3 + 4）

### 3.1 新容器、有界独占槽位与 SID 归属
- 引入宿主管理的独立容器与元数据目录：
  - 槽位容器与两层槽位结构：`<sandboxHome>\runtime-tmp-v2\slots\slot-XX`（父容器与槽位根 `slot-XX` 均位于沙箱写权限之外，显式拒绝 `WriteBits` 含 `FILE_ADD_FILE` 与 `FILE_WRITE_ATTRIBUTES`，杜绝运行期将槽位根原地改为重解析点）；沙箱实际可写根位于受管子目录 `<sandboxHome>\runtime-tmp-v2\slots\slot-XX\work`；
  - 租约与槽位元数据目录：纳入 `WindowsSandboxComposer` 的完整性保护路径与写根互斥校验（与 `SandboxProvisionLeaseStore` 同级，禁止任何用户配置写根重叠）。
- 采用**有界、独占的槽位池**，同一次分配原子产出本次执行的槽位路径、capability SID 与目标环境：
  - 每个槽位拥有固定路径键和独立 capability SID；
  - 若确认 Rust runner 启动受限 token 仅消费 `spawn_request.capability_sids` 而不反查 `<sandboxHome>\cap_sid`，槽位 SID 表独立持久化在宿主受保护的 `runtime-tmp-v2` 元数据中，避免与 Rust helper 争抢 `<sandboxHome>\cap_sid` 与 `DenyReadRefreshGate`；否则槽位 SID 的 get-or-create 须严格在 `DenyReadRefreshGate` 内完成；
  - `WorkspaceWrite` 下，`capability_sids[0]` 仍保留工作区根 SID（维持宿主侧首项约定），本次槽位 SID 追加于其后；固定版本 runner 会对 `capability_sids` 中每个 SID 调用 `allow_null_device`，因此新增的槽位 SID 也会进入 NUL 设备 ACL 更新路径，NUL 设备 ACE 数量的增长上界由**有界槽位池与固定每槽位持久化 SID**控制，而非依赖排序避免写入；
  - `ReadOnly` 下不向 spawn token 追加槽位写 SID，完整保留 `SandboxPolicyResolver` 既有只读边界，本次默认临时根必须保持只读；
  - 本次 runner token 仅携带本次分配槽位的 capability，父容器与其他槽位不得因共享账号、`Everyone` 或共同祖先写权限而获得同等写访问。在单沙箱账户 + 固定版本 Rust runner（`WRITE_RESTRICTED` 且沙箱账户 SID 位于 restricting SIDs）模型下，跨槽写隔离覆盖**槽位根以及沿用槽位写权限规则的子项**（通过槽位根向子项传播 `OWNER RIGHTS (S-1-3-4: READ_CONTROL)` 剥夺子项所有者的默认隐式 `WRITE_DAC`）；若槽位内进程主动为子项设置受保护 DACL（`SE_DACL_PROTECTED` 阻断继承）或通过显式 ACE 改写写授权，此类独立 DACL 子项不在根目录 ACL 约束范围内，登记为共享账户模型下已接受的边界。
- 会话的 `PolicyIdentity`（递增 `WindowsSandboxComposer.PolicyIdentityVersion`）记录分配规则与可信配置（保持会话冻结身份稳定），具体槽位路径与 capability SID 绑定单次执行；应用层 `DeriveRuntimeWriteRoots` 同步更新为新容器与常驻受管目录边界。

### 3.2 外层嵌套 Job 与进程树退出语义
- 启动 runner 时使用外层宿主 Job Object（兼容 Windows 8+ 嵌套 Job，与 Rust runner 内部 Job 嵌套）：
  - `WindowsSandboxRunnerLauncher` 以 `CREATE_SUSPENDED` 启动 `CreateProcessWithLogonW` → `AssignProcessToJobObject` 将 runner 挂入宿主外层 Job → `ResumeThread`，消除 runner 抢先派生逃逸子进程的竞态；
  - 第一阶段真机优先验证：普通宿主权限下 `CreateProcessWithLogonW` 跨账户返回的进程句柄能否可靠挂载外层 Job，并与 Rust runner 内部 Job 正常嵌套。
- 区分普通 Shell 与 C2 授权执行的后台后代语义：
  - **普通 Shell**：保留 Rust runner 在非超时退出分支调用 `preserve_descendants()` 的既有后台兼容行为；命令返回后，宿主后台追踪器继续持有外层 Job 句柄，槽位保持占用状态，直到外层 Job 确认整棵进程树清空（`ActiveProcesses == 0`）且无 helper 引用该目录后，才进入退役与回收；
  - **C2 授权执行**：以**整棵进程树退出**作为授权窗口正常结束的前提——`ReclaimRunnerAsync` 后继续限时确认外层 Job 清空，超时未空则主动终止外层 Job 并再次确认；若仍无法确认整树退出，则抛出 `ToolExecutionUncertainException`，触发 `AuthorizedReadCoordinator` 持久化禁用。
- **宿主崩溃与证据不足**：跨进程新宿主无法接管已崩溃旧宿主的匿名 Job；凡退出证据不足的槽位保持**保留状态**（不强行删除或复用），其余空闲槽位继续服务新执行。

### 3.3 宿主独管受保护显式 DACL 与统一契约校验
- 槽位**不进入** Rust helper 的 `write_roots`，避免 helper 为其补刷通用写 ACE 或触发全树继承扫描；由宿主在分配/重建槽位时直接设置**受保护的显式 DACL**（`PROTECTED_DACL_SECURITY_INFORMATION`），阻断上层 `AppData` 新增继承 ACE 渗入。
- 槽位 DACL 与契约校验核对项（普通执行与 C2 内层执行在分配槽位后、spawn 前共用同一校验实现，任一异常均 fail-closed）：
  - 64 位卷序列号与 128 位文件 ID（`FileIdInfo`，兼容 NTFS 与 ReFS，防目录被替换）、owner、受保护 DACL 标志、非空 DACL、显式 deny 与传播标志；
  - 所需写/读权限下限与上限（拒绝白名单主体在根或子项上被扩大到模板之外的越权位如 `WRITE_DAC`/`WRITE_OWNER`/`FILE_DELETE_CHILD`）、规范 ACE 顺序、`OWNER RIGHTS (S-1-3-4)` 子项继承约束及禁止出现的越权权限（按固定版本 runner 实际 `WRITE_RESTRICTED` 令牌与沙箱账户 SID 语义评估，覆盖可写根与沿用槽位写权限规则的子项；子项自行创建受保护 DACL 或显式 ACE 改写授权属于单账户共享模型下已接受的已知边界，根目录校验不涵盖此类独立子项 DACL）；
  - 防止沙箱删除或原地重解析点化槽位根自身（`slot-XX` 对沙箱不可写且显式拒绝全部 `WriteBits`，可写面落于 `slot-XX\work`，即使子项被改为重解析点，回收器也仅解除子项链接而不泄漏槽位）。
- **C2 恢复路径与槽位边界**：
  - 旧 `<sandboxHome>\tmp` 退出默认静态写根后，`AuthorizedReadCoordinator` 的入口恢复（`RecoverInsideWindowAsync`）与退出恢复（`RestoreAsync`）均不分配也不接触槽位；
  - `SandboxPostRefreshValidation` 在入口恢复与普通 preflight 中继续校验静态写根（工作区、用户 `AdditionalWriteRoots`、显式 `SandboxTempRoot` 及受管常驻写根）与组读根就绪；
  - 本次独占槽位的契约校验统一发生在内层 `WindowsSandboxBackend.ExecuteAsync` 拿到槽位之后、实际 spawn 之前，确保所有 spawn 必过校验且普通/C2 语义完全一致。

### 3.4 环境变量与共享缓存拆分
- `SandboxTargetEnvironment` 在单次执行期按本次槽位生成环境：
  - 默认 `TEMP`、`TMP`、`USERPROFILE`、`HOME`、`APPDATA`、`LOCALAPPDATA` 与首版 `DOTNET_CLI_HOME` 均指向本次独占槽位（及其受管子目录）；
  - **受管 `NUGET_SCRATCH`**：共用同一个 `NUGET_PACKAGES` 的进程必须共用同一个受管 `NUGET_SCRATCH`（包括通过可信 `extraEnvironment` 显式指向外部同一包缓存的情况，按规范化 `NUGET_PACKAGES` 路径稳定映射），避免按次切换 `TEMP` 拆散 NuGet 跨进程并发锁；
  - 新增受管常驻目录（如 `NUGET_SCRATCH`）须建立自身独立的受保护显式 DACL 与契约校验，避免重蹈 `<sandboxHome>\tmp` 上层继承漂移的覆辙；
  - 可信显式环境变量覆盖保留原有授权与覆盖优先级，在线账户 Windows profile 保持独立生命周期。

### 3.5 跨进程槽位池、耗尽处理与句柄绑定保守回收
- **池耗尽规则**：所有槽位均在用或处于保留态时，在 `DenyReadRefreshGate` **之外**限时等待（支持 `CancellationToken`，绝不持拒读刷新门等槽位）；超时仍无可用槽位则 fail-closed，并明确报出在用槽位数与因退出证据不足而被保留的槽位数。
- **跨进程租约**：复用 `SandboxProvisionLeaseStore` 已验证的原子临时文件替换写入、系统 BootId 与进程身份（PID + 64 位 UTC 创建时间）识别模式；租约独立于拒读刷新门，记录槽位的分配、启动、后台占用、退役与回收状态（使用 `System.Text.Json` 源生成）。
- **句柄绑定保守回收**：
  - 回收器仅认领已确认整树退出且卷/文件 ID 匹配的退役槽位目录；
  - 所有枚举与删除操作绑定到已打开并校验的 `SafeFileHandle` 目录句柄（避免路径级 TOCTOU）；
  - 对重解析点仅解除链接本身不递归跟进，对硬链接与只读属性采取保守策略（避免通过清除只读属性修改外部共享文件）；
  - 为枚举深度、条目数、取消与瞬态重试设置明确上界。

## 4. 实施阶段规划

1. **阶段 1：单槽位垂直闭环与核心假设真机验证**
   - 先落地单槽位垂直闭环：槽位目录初始化（宿主受保护显式 DACL + 契约校验）、`CREATE_SUSPENDED` 外层嵌套 Job 挂载与进程树退出判定（普通后台保留 / C2 强制整树退出）、`SafeFileHandle` 句柄绑定保守回收与离线单测；
   - 真机优先验证外层 Job 与 Rust runner 内部 Job 的嵌套兼容性、跨账户 `AssignProcessToJobObject` 权限以及同沙箱账户跨槽写隔离，确认无需修改 Rust runner 后再进入下一阶段。
2. **阶段 2：跨进程槽位池、租约状态机与统一校验接线**
   - 将单槽位扩展为有界跨进程槽位池与租约状态机（池耗尽在拒读刷新门外限时等待、崩溃保留态与诊断信息）；
   - 接入 `WindowsSandboxBackend`、`AuthorizedReadCoordinator` 与 `SandboxPostRefreshValidation`，落定“C2 恢复不碰槽位 + 所有实际 spawn 统一校验本次槽位 + `ReadOnly` 不带槽位写 SID”契约。
3. **阶段 3：环境拆分、受管 `NUGET_SCRATCH` 与策略身份收口**
   - 接入 `WindowsSandboxPolicyPlanner`、`WindowsSandboxComposer`（含 `PolicyIdentityVersion` 递增、完整性路径互斥、`DeriveRuntimeWriteRoots` 更新）与 `SandboxTargetEnvironment`；
   - 实现按 `NUGET_PACKAGES` 共享的受管 `NUGET_SCRATCH` 及其独立 ACL 契约，使旧 `<sandboxHome>\tmp` 彻底退出新命令热路径；评估并实测 `DOTNET_CLI_HOME` 随槽冷启动代价。
4. **阶段 4：全量回归、NativeAOT 与双进程真机验收**
   - 按第 5 节验收矩阵执行离线回归、NativeAOT publish 与真机验收；验证通过后更新 `PLAN.md` 并按流程归档。

## 5. 验收矩阵

- **离线单元测试**：单槽位与多槽位分配/互斥/门外限时等待/崩溃残留保留、租约状态机、受保护 DACL 与缺失/越权 ACE 拒绝、`ReadOnly` 权限边界、句柄绑定回收的重解析点/只读/上界行为、普通执行与 C2 恢复/执行校验一致性、`NUGET_SCRATCH` 按 `NUGET_PACKAGES` 映射一致性。
- **NativeAOT 验收**：CLI 与 Desktop 发布无新增 trim/AOT 警告，`LibraryImport` 与源生成 JSON 离线 smoke 通过。
- **真机验收**（显式 opt-in）：
  1. 外层嵌套 Job 挂载 `CreateProcessWithLogonW` 启动的 Rust runner 正常运作：普通命令后台后代保持槽位占用并在后代退出后自动回收；C2 命令在整树退出前不释放授权窗口；
  2. 同一沙箱账户下并发占用不同槽位时，实测 A 槽位 token 无法向 B 槽位根、父容器或沿用槽位写权限规则的 B 槽位子项写入或通过隐式 `WRITE_DAC` 改写 DACL（子项主动设置独立受保护 DACL / 显式 ACE 登记为单账户已知边界）；
  3. `ReadOnly` 策略下单独验收：本次命令的默认临时根保持只读，无法写入槽位根或其子项；
  4. CLI 与 Desktop 共用同一 `sandboxHome` 并发执行 Shell 与并发回收，互不干扰临时目录；
  5. 旧 `<sandboxHome>\tmp` 中存在旧 owner（`...-1007`）和上层新增继承 ACE 时，新命令不再被阻断，且实测新 token 对旧树无写权限；
  6. 槽位根缺少必要权限、存在超模板上限的越权权限、ACE 顺序异常、缺少 `OWNER RIGHTS` 继承约束或被篡改时在 spawn 前 fail-closed；且实测沙箱令牌在运行期既无法删除 `slot-XX` 根，也无法对其执行 `FSCTL_SET_REPARSE_POINT` 原地重解析点化；
  7. 宿主异常退出后，证据不足的槽位不被误删且其余空闲槽位可用，池耗尽时给出清晰原因；
  8. 共享 `NUGET_PACKAGES`（含默认与外部可信配置覆盖）+ 对应受管 `NUGET_SCRATCH` 下的并发 `dotnet restore` 正常通过。

## 6. 阶段 3 实施与本地验证记录（2026-11-30）

状态：已实施，本地验证通过；阶段 4 真机验收项仍为待验收（见 6.3），本记录不等于验收通过。

### 6.1 实施内容

1. **槽位环境（`SandboxTargetEnvironment`）**
   - 新增 `BuildForSlot`：按本次独占槽位生成 `TEMP`、`TMP`、`HOME`、`USERPROFILE`、`APPDATA`、`LOCALAPPDATA` 与 `DOTNET_CLI_HOME`；`TEMP`/`TMP` 在未显式配置 `SandboxTempRoot` 时指向槽位可写目录，其余用户目录始终收敛到槽位（`APPDATA`/`LOCALAPPDATA` 落在槽位内受管子目录）。
   - 默认 `<sandboxHome>\tmp` 退出默认环境、静态写根、刷新扫描与目录创建；旧目录保留，不删除、不扫描、不授权。显式 `SandboxTempRoot` 与可信 `extraEnvironment` 覆盖 `TEMP`/`TMP` 的既有语义保留（可信覆盖优先，已知密钥最后过滤）。
   - 组合期新增 `BuildCompositionEnvironment`（未配置显式 temp 根时不写入七个用户目录键）与仅用于身份哈希的 `BuildSlotTemplate`（固定占位根 `<runtime-tmp-slot>`）；`SandboxPolicyResolver` 拒绝占位符出现在任何读写根或环境值中。
   - `WindowsSandboxBackend` 每次执行用 `BuildForSlot` 叠加组合期可信覆盖层重建环境；未显式提供覆盖层时逐键记录诊断，不静默丢弃显式配置。

2. **受管 `NUGET_SCRATCH`（`SandboxManagedNuGetScratchLayout`／`SandboxManagedNuGetScratchInitializer`／`SandboxManagedNuGetScratchContract`／`SandboxManagedNuGetScratchExecution`）**
   - 按最终生效的 `NUGET_PACKAGES` 规范化映射：`FinalPathResolutionSeam` 接缝 → `GetFullPath`、去尾分隔符、大小写不敏感 → SHA-256 定长键 → `<sandboxHome>\nuget-scratch\<key>`。同一缓存共用同一 scratch、不同缓存相互分离；默认缓存与可信外部缓存覆盖均覆盖，规划器与组合期创建共用同一条最终路径接缝。
   - `NUGET_SCRATCH` 由 `BuildTrustedEnvironmentExtras` 作为受管默认值注入，注入顺序先于可信 extras 覆盖，最终仍受 `knownSecrets` 过滤。
   - 受保护显式 DACL 与契约校验：组合期 `EnsureForComposition`（home 必须已 provisioning）、执行期 `EnsureForExecution`、provisioning `EnsureForProvisioning` 三处共用同一契约；新建目录在创建瞬间套用受保护显式 DACL 并复验，已存在目录只读校验，仅组合期宿主专用骨架可在执行期就地补齐为主体感知模板，其余不符 fail-closed。
   - 写根互斥：`ValidateWriteRootsAgainstManagedScratch` 接入组合期、执行期 refresh、C2 恢复（`AuthorizedReadCoordinator`）、provisioning 与工作区 ACL grant 准备；`SandboxPolicyResolver.RequireManagedScratchOutsideRoots` 拒绝用户写根、附加读根与临时根的双向重叠；`SandboxProtectedPathsStore` 清单纳入 scratch 容器。
   - spawn 接线：`WorkspaceWrite` 下 scratch capability SID 追加在槽位 SID 之后进入 spawn `cap_sids`，且该列表就是契约校验第二轮所用的同一份列表；`ReadOnly` 零追加并核对 scratch 根零写；scratch 确保失败按启动期失败（`ProcessExecutionStartException`）回收槽位，命令不会启动。
   - provisioning 在提权完成后按当前受管组受控刷新 scratch DACL：仅当现有 DACL 恰为“本受管 scratch 模板、但主体属于另一代受管组”时重建；刷新失败不改变 provisioning 终态，但并入事后就绪检查（`Ready=false`），其他异常一律 fail-closed。

3. **策略身份 v9（`WindowsSandboxComposer`）**
   - `PolicyIdentityVersion` 由 8 递增到 9；身份绑定 `runtimeTemp=slot`、显式 temp 根、`NUGET_PACKAGES` 与 `NUGET_SCRATCH` 映射、槽位环境模板哈希（固定占位根），不绑定具体槽位路径与 capability SID，因此旧 v8 身份按设计失效。
   - `DeriveRuntimeWriteRoots` 更新为 `[nuget-cache, nuget-scratch/<key>, tools]`；scratch 作为宿主独管写根同时进入组合期配置根、组件写根、共享保护清单、执行期 refresh、C2 恢复、provisioner 与 ACL grant 的写根互斥校验。

### 6.2 本地验证结果

- 构建：`dotnet build -c Release` 构建 `TinyHarness.Core` 与 `TinyHarness.Tests`，0 错误。
- 定向测试：`dotnet test -c Release --filter` 的 13 组定向过滤器合计 304 通过／0 失败／0 跳过。
- 相邻回归：不含本轮定向过滤器的相邻既有测试 287 通过／1 跳过／0 失败。
- 全量回归：`TinyHarness.Tests` 2725 通过／12 跳过／0 失败；`TinyHarness.Desktop.Tests` 432 通过／4 跳过／0 失败。
- NativeAOT：按仓库约束对 `TinyHarness.Cli` 执行 `win-x64` NativeAOT publish（产物位于仓库外目录），0 警告；产物 `--help` 与 `sandbox status` smoke 均退出码 `0`。产物随后已清理，仓库内无新增发布产物，持久化 `PATH` 未被污染。
- 缺陷复现：P1（scratch capability SID 未进入 spawn `cap_sids`）与 P2（组合期词法 key 与规划器最终路径接缝不一致）均通过独立扰动先复现失败、修复后转绿，未以放宽断言方式通过。

### 6.3 遗留边界与阶段 4 待验收项

以下各项均为**未验证**，不得视为已通过：

- 真实 provisioning／`verify` 流程、CLI 与 Desktop 双进程真机验收、共享 `NUGET_PACKAGES` + 对应 `NUGET_SCRATCH` 下的并发 `dotnet restore`、Desktop `--offline-smoke` 与 GUI 路径。
- 真实受管组代际重建下的 scratch DACL 刷新（当前只有离线单测与结构等价判据）；8.3 短名别名收敛（junction 路径已覆盖，短名未实测）。
- `<home>\nuget-scratch` 未纳入 `WindowsSandboxComponents.ProtectedHomeSubpaths`，属应用层 C1 分类缺口，尚待评估。
- `EnsureForProvisioning` 判断“另一代受管组”目前依据 DACL 结构等价，未核验主体身份本身。（该边界已于 2026-12-01 收尾修复中由代际记录的主体 SID 与容器身份证明取代，见 §6.5。）

### 6.4 冷启动测量

测量状态：已实测，但仅限本节列出的命令与离线环境；真实沙箱受限令牌下的启动、真实编译、空包缓存 restore、联网首跑等均为**未实测**（见“测量局限”）。

- **环境**：SDK 11.0.100，Windows 10.0.26300，32 逻辑核；全程离线（代理指向死地址 `127.0.0.1:9`）；`NUGET_PACKAGES` 指向本机已有缓存；所有子进程统一设置 `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0`、`DOTNET_CLI_TELEMETRY_OPTOUT=1`、`DOTNET_NOLOGO=1`、`MSBUILDDISABLENODEREUSE=1`。
- **方法**：A（空 home）与 B（复用 home）交替执行，各 10 个样本。主命令为 `dotnet msbuild TinyHarness.Core/TinyHarness.Core.csproj -t:GetTargetPath -nologo -v:q -nodeReuse:false`，会真实初始化 CLI home；次命令为已预热的 up-to-date 构建 `dotnet build TinyHarness.Core -c Release --no-restore`。

| 命令（场景） | A 空 home 中位数 | B 复用 home 中位数 | 中位数差 | 均值差 | 配对差 |
| --- | --- | --- | --- | --- | --- |
| 主命令（`-t:GetTargetPath`，真实初始化 CLI home） | 642.2 ms | 605.5 ms | +36.8 ms（+6.1%） | +31.0 ms（+5.1%） | 9/10 为正 |
| 次命令（`--no-restore`，已预热 up-to-date） | 963.4 ms | 964.2 ms | −0.8 ms（−0.1%） | +13.9 ms（+1.5%） | 混合 |

主命令样本标准差：A 25.7 ms、B 23.5 ms。次命令在该模式下空 home 无可测惩罚。

**初始化证据**：

- 空 home 首跑新增 3 个 0 字节文件：`.dotnet/11.0.100.dotnetFirstUseSentinel`、`.dotnet/11.0.100.aspNetCertificateSentinel`、`AppData/Local/NuGet/Migrations/1`；build 模式另创建 210 字节的 `AppData/Roaming/NuGet/NuGet.Config`。
- `dotnet --info` 与 `dotnet --list-sdks` 不写 home，因此“启动会初始化 CLI home”必须指明具体命令。

**关键发现**：

1. 槽位冷启动代价约 30–50 ms/次（约 6%）；单凭此不足以否决按槽位 `DOTNET_CLI_HOME`，但该结论未覆盖真实受限令牌、真实编译与空包缓存。
2. `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH` 必须设为 `0`/`false`，否则首跑会把 `<DOTNET_CLI_HOME>\.dotnet\tools` 写入持久用户 `PATH`（实测发生，已清理）。
3. 联网首跑还可能触发 workload 广告与 SDK 漏洞缓存（单次探针 7.2 s）；离线时不发生，触发频率未测。

**测量局限（未实测）**：

- 真实沙箱受限令牌下的启动；
- 真实编译（非 up-to-date）；
- 空包缓存 restore；
- 联网首跑频率；
- 并发负载；
- 受限令牌下 PATH 写入是否仍发生。

**资源与事件**：

- BENCH 目录已删除。
- 测量脚本缺陷：PowerShell 5.1 以 GBK 解码 UTF-8 无 BOM 脚本，导致环境变量丢失，曾造成 22 条用户 `PATH` 污染；已清理并从测量前备份恢复，终态用户 `PATH` 93 条、机器 `PATH` 25 条，无 bench 条目与重复，`C:\Users\banned\.dotnet\tools` 在位。
- 无残留 dotnet／MSBuild／VBCSCompiler 进程；仓库状态未变。
- 附带发现：`Scripts/clean-test-artifacts.ps1` 在 Windows PowerShell 5.1 下因 UTF-8 无 BOM 中文解析失败，清理时改为按明确归属手工处理；该问题非阶段 3 改动，记录待后续修。

### 6.5 收尾修复（2026-12-01）

状态：三项收尾修复已实施。代际记录的后续复核补齐了旧文件升级、执行期骨架补齐、迁移完成判定和持久化。阶段 4 真机验收仍待执行。

1. **槽位 PATH 安全默认值**：`SandboxTargetEnvironment.BuildForSlot` 只要重定向了 `DOTNET_CLI_HOME`，就同时默认写入 `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0`，阻止 SDK 首次运行把 `<临时 CLI home>\.dotnet\tools` 写进持久用户 `PATH`。判定与写入同源，仍先于可信附加变量覆盖与密钥过滤，因此可信 `extraEnvironment` 可以显式覆盖该值；组合期静态形态（未配置临时根、不写 `DOTNET_CLI_HOME`）不注入该键。
2. **跨 home 协调目录固定位置**：受管 scratch 归属声明的协调目录不再接受环境变量覆盖，固定为当前用户 `%LOCALAPPDATA%\tinyharness\managed-nuget-scratch\coordination`（解析顺序：进程内测试接缝 → LocalApplicationData，路径串不变）。LocalApplicationData 无法确定为绝对路径时抛出 `InvalidOperationException`，不回退 `Path.GetTempPath()`、也不按当前目录猜测；错误消息明确说明无法确定当前用户 LocalApplicationData、拒绝猜测协调目录、生产协调目录必须让同一宿主用户的 CLI 与 Desktop 指向同一位置。组合期 `EnsureForComposition` 不吞该异常（Compose fail-closed），provisioning `RefreshForProvisioning` 沿用既有 `IOException`／`UnauthorizedAccessException`／`InvalidOperationException` 捕获，把它转为问题项并保持 `Ready=false`，provisioning 终态仍为 Completed。此前环境变量与各进程 `TEMP` 可把同一物理 `NUGET_PACKAGES` 分流到两个声明目录，使两个 home 各自“首次声明”而绕过冲突检测；修复后该分流不再可能。测试隔离改走仅供测试的进程内接缝：`TinyHarness.Core` 新增 `InternalsVisibleTo("TinyHarness.Desktop.Tests")`，Desktop 的 `SandboxManagedNuGetScratchOwnershipScope` 改为保存/恢复该接缝，不再设置进程环境变量。
3. **代际记录证明旧代迁移**。`<sandboxHome>\nuget-scratch\.generation.json` 记录规范 home、容器的 128 位身份、当前受管组及有界历史。provisioning 只有在非管理主体完整匹配某条可信历史代时，才重建该旧代的 DACL。已有记录须在受控容器内经同一文件句柄核对身份、所有者、DACL 和内容。符合旧版继承模板的记录可原子升级为受保护 DACL。来源或内容无法证明时保留记录及 ACL，并报告就绪问题。
   - Compose、普通执行、C2 执行和 provisioning 的 ACL 更新共用同一个 home 门。新容器先以宿主专用模板建立身份。开放容器或 key ACL 前，用写透文件句柄写入迁移意图，在同目录原子替换前后执行原生刷新。即使相同意图已可读，本次确需改写 ACL 时也须确认成功持久化。已经核对当前部署组的执行路径才能补齐骨架。持久化失败即停止 ACL 改写。
   - 只有 provisioning 在同一门内核对容器与全部现存受管 key 后提交全局完成标记。Compose 和执行期只处理选中的 key。中断时，已持久化的历史仍可用于重试或后续代际切换。
   - 读取和推进均接受第 1 代至 `int.MaxValue - 1`。达到上限后允许继续使用同一组集合，切换组集合时在写记录和 ACL 前失败。

已知边界（未验证或不在当前契约内）：

- 协调目录本身未纳入 C1 保护清单（`WindowsSandboxComponents.ProtectedHomeSubpaths`）；它位于用户 LocalApplicationData 下、不属于沙箱 home，写入面与宿主用户相同。
- 协调目录按 Windows 用户作用域定位：不同用户共用同一物理 `NUGET_PACKAGES` 时各自看到独立声明目录，跨用户冲突检测不在当前契约内；声明不设过期或轮换。
- 记录缺失时，provisioning 只有在容器及全部现存受管 key 均符合当前契约后才补写第 1 代的空历史记录。缺少可信历史的旧代 ACL 仍需人工核对。真实受管组重建、ReFS 和断电恢复仍待验收。
- 2026-12-01 至 2026-12-02 在 Windows NTFS 上用保留目录的独立入口执行 26 项定向检查，全部通过。覆盖旧版记录升级、部分 key 迁移、执行期代际补齐、落盘失败及重试、后端只读和可写路径。Core、CLI 与测试项目 Release 编译成功，测试项目仍有既有的 CA1416 警告。CLI 的 win-x64 NativeAOT 发布验证通过，原生产物 `--help` 返回 0，隔离空 home 的只读 `sandbox status` 返回预期的缺少 marker 诊断与退出码 1。本轮验证目录保留，用户和机器持久化 PATH 前后相同。阶段 4 另行验收。

### 6.6 阶段 3 review 收尾与综合验证（2026-12-02）

状态：本轮六项复查修复已实施；以下仅记录本轮测试结果，阶段 4 验收仍未完成。

1. **NuGet 包缓存路径同源**：归一可信环境键与重复项，`NUGET_PACKAGES` 的有效值同时用于目标环境、缓存根、scratch key 与 Compose 创建；缓存路径先解析最终落点，再由同一路径派生 key。
2. **HTTP 缓存锁协调**：显式非空 `NUGET_HTTP_CACHE_PATH` 以规范物理路径进入 spawn，并按 HTTP 缓存单独绑定唯一有效 `NUGET_SCRATCH`；冲突拒绝，缺失绝对 scratch 时给出诊断。空值保留 NuGet 默认行为，默认 HTTP 缓存不改变按包缓存隔离。
3. **组 SID 刷新**：移除长驻进程内的成功 SID 缓存；每次解析当前受管组，同时保留 legacy 单组判定与执行前组复核。
4. **读根边界**：用户附加读根与受管 scratch 容器（含 key）按词法和最终落点双向互斥；基线广泛读祖先保持合法，grant 读根在构造及执行期分别复核。
5. **句柄所有权**：provisioning 刷新在目录校验失败时由 `finally` 释放尚未移交的句柄。
6. **测试目录收尾**：代际刷新用例改用 `TestTempDir` 的可释放目录；成功及断言失败均经 `using` 清理。

**验证结果**：受限环境定向测试 279 项通过；另有 1 项 NTFS junction 测试以普通宿主权限通过。`DesktopLazySandboxTests` 8 项通过；14 项代际刷新用例使用专用 `TEMP` 后完成，并检查 TinyHarness 测试目录零残留（这 14 项包含在 279 项内）。Core、CLI、Tests 的 Release 构建通过。win-x64 NativeAOT 本地 publish 通过；产物 `--help` 退出码为 0，隔离空 home 的 `sandbox status` 退出码为 1，并报告缺少 setup marker。

预跑旧二进制的 9 个管理测试受共享租约目录与默认 home 限制，未计入通过结果。阶段 4 真机验收、双进程共享缓存并发 restore 与真实受管组重建仍未验收。

## 7. 阶段 4 真机验收与归档边界记录（2026-12-04 至 2026-12-06）

- **2026-12-04 现场验收**：矩阵 #1 前半、#2、#3（`ReadOnly` 只读边界）、#4（同账户跨槽写隔离与槽位根防删／防篡改）、#5（CLI + Desktop 双进程并发 `dotnet restore`，5 轮全过且结束零残留）及 #7 主链路（`status` → `provision` → `verify` 16/17）通过。
- **2026-12-06 补测**（基于 `banned2054/codex@cd3862b2f624ed3f19e9929a1459454d59afcb0b` 沙箱组件）：
  - **矩阵 #6（槽位根防护与 spawn 前 fail-closed）**：真实沙箱令牌运行期尝试删除 `slot-00` 根与调用 `FSCTL_SET_REPARSE_POINT` 均返回 Win32 `ERROR_ACCESS_DENIED (5)`，同时 `slot-00\work` 正常可写；`SandboxRuntimeTempSlotTests` + `WindowsSandboxBackendSlotWiringTests` 74/74 通过，覆盖缺少权限、越权、ACE 顺序异常、缺少 `OWNER RIGHTS` 与目录篡改时的 spawn 前 fail-closed。
  - **矩阵 #1 后半（C2 授权窗口整树退出）**：随 [V2 权限会话外部路径指令覆盖修复计划](v2-permission-instruction-coverage-fix-plan.md#5-真机补测记录2026-12-06) 现场用例 6 补测通过；runner 退出后窗口持续持有至 6 秒后代进程退出、Job 归零后才恢复 ACL 并释放窗口，下一用户回合恢复内核拒读，结束零禁用残留与零槽位残留。
- **归档保留的未验证边界**：#7 可选强杀保留态（7B）、外层 Job 等待超时强制终止与退出未知持久化禁用路径、真实受管组代际切换下的 scratch DACL 刷新、8.3 短名别名收敛及真实 Desktop GUI 交互路径未单独真机实测，按原边界保留。
