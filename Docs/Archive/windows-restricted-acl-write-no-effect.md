# Windows 受限宿主下 Desktop 测试设置 ACL 后仍可列举目录

2026-12-12 归档。**Desktop 测试超时的原因已查明，项目侧验收已完成。外层受限宿主为何返回成功却未保留 ACL 变更，仍未确定。**

这里的“受限宿主”指 Codex 启动测试进程时使用的外层执行环境。测试在刷新 Desktop 前[直接设置并回读目录权限](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L725-L741)，没有调用 [TinyHarness 自带的 Windows 沙箱组件](../README.md#windows-沙箱组件)。受限宿主中，`DirectoryInfo.SetAccessControl` 正常返回，但回读的目录自主访问控制列表（DACL）与设置前一致，后台仍能列举会话日志，因此旧测试等不到枚举失败的摘要。

项目保留真实 ACL 用例和原有权限断言。在外层 Codex 沙箱外的普通非管理员 Windows 宿主上，测试读回拒绝规则并确认枚举遭拒，真实 ACL 和异常注入各通过 2/2。受限宿主仅通过两项异常注入，两项真实 ACL 均未验收。后续执行遵循[仓库验证策略](../../AGENTS.md#验证策略)。本次未修改 TinyHarness 生产权限逻辑，也未确认 MXC 是根因。

## 两个测试为何等满 60 秒

Windows，Release，`net11.0`。原用例位于 `TinyHarness.Desktop.Tests.DesktopStartupOrganizeTests`。

- [`ExceptionRoundClearsStaleIssuesAndMarksUnboundGroupsWithSummary`](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L563) 在 `sessions` 中创建 3 份日志，检查新异常能否替换上一轮的待处理明细。
- [`ExceptionRoundAfterStoreSwitchDoesNotMarkOldStoreUnboundGroups`](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L591) 切换到只有 1 份日志的 `sessions-2`，检查新异常是否只标在当前目录的未绑定组上。

旧测试释放写锁后，给当前身份添加拒绝列举目录的显式规则（`Deny ListDirectory`），随即刷新并等待 `OrganizeNotice` 包含 `Cannot enumerate`。首次超时记录只有断言结果。随后在隔离副本中保留旧断言并记录执行过程，确认两组目录均存在、身份匹配，存储状态均为 `Legacy`。

| 复现阶段 | 受限宿主 | 普通非管理员宿主 |
| --- | --- | --- |
| 刷新前回读与枚举 | 未读到拒绝规则，仍可列出全部日志 | 读到拒绝规则，枚举抛出 `UnauthorizedAccessException` |
| 后台整理 | 索引对账成功，定向整理约 100 毫秒完成 | 对账失败，回退完整整理，枚举再次遭拒 |
| 最终摘要和旧测试结果 | 摘要为空，两项各等待约 60 秒后失败 | 出现 `Cannot enumerate`，两项通过 |

前三批对照共观察到受限宿主 **12 次均未生效**，普通宿主 **8 次均生效**。这里统计的是实际枚举结果，其中两次普通宿主运行在后续文本断言处失败。

## 同一目录的双进程对照

另取 3 份日志的用例，使用同一份加观测代码的测试程序集，在两类宿主各运行一次。每次由独立的普通宿主进程只读观察。通过卷标识和 128 位文件 ID 核实，每组内的测试进程与观察者访问同一个目录对象。

| 观察项 | 受限宿主写入 | 普通宿主写入 |
| --- | --- | --- |
| 内存中有拒绝规则，托管调用正常返回 | 是 | 是 |
| 测试进程和观察者回读 DACL | 均与原值一致 | 均读到拒绝规则 |
| 恢复前观察者枚举 | 仍可列出 3 份日志 | 拒绝访问 |
| 目录元数据 `ChangeTime` | 未变 | 变化 |
| 设置至恢复期间的权限变化通知 | 0 次 | 2 次，分别对应设置与恢复 |

以受限组开始调用 `SetAccessControl` 为零点，**2.13 毫秒**时调用返回，**2.25 毫秒**时首次回读已与原值一致。观察者在 **13.31 毫秒**和 **478.66 毫秒**时均能枚举全部日志。测试到 **497.19 毫秒**才开始恢复权限。两组均核实恢复后的 DACL 和日志数量，观察器均未报告错误。

这些结果排除了测试提前恢复、复用内存权限对象、观察错目录和 Desktop 刷新清除规则。未观察到“写入后迅速恢复”的迹象，但离散采样和零通知不能排除极短暂的变化。

## .NET 调用与独立原生对照

两组实测的 `AccessRulesModified` 均从添加前的 `false` 变成添加后的 `true`，在设置返回后变回 `false`。这与“没有待提交修改”不符。

核对 .NET 11.0.0 和 11.0.1 源码及本机程序集 IL 后确认，标准路径由 `FileSystemSecurity.Persist` 经 `NativeObjectSecurity.Persist` 调用 `SetNamedSecurityInfoW`。非零返回值会引发异常。成功路径清除修改标志，不会重新读取目录验证效果。

**原用例没有直接记录该次原生调用及其返回值。** 只有在确实沿标准路径调用了该函数的前提下，才能从托管方法正常返回推断返回值为零。`Marshal.GetLastPInvokeError()` 不能替代该函数的直接返回值。

另在 Windows 内部版本 26300、PowerShell 7.7.0、.NET 11.0.0 下做非管理员合成对照。两类宿主各用独立目录，先经 .NET 设置，再单独调用 `SetNamedSecurityInfoW`（`SecurityInfo = 0x20000004`）。每轮开始前和恢复后均确认 DACL 与原值一致、未含目标拒绝规则且能枚举 3 份日志。四轮均恢复成功，临时目录已清理。

| 宿主（北京时间） | .NET 设置 | 独立原生调用直接返回值 | 两种写法各自的回读与枚举 |
| --- | --- | --- | --- |
| 受限（17:16:05） | 正常返回 | `0` | DACL 未变，仍可列出 3 份日志 |
| 普通（17:16:20） | 正常返回 | `0` | 读到目标拒绝规则，枚举遭拒（`0x80070005`） |

独立原生调用也复现了受限组的现象，直接改用原生 API 无法解决本次问题。表中返回值仅属于独立对照，不能补作原用例的调用记录。

### 同一目录的原生复测

为排除两组目录和初始权限差异，后续由同一用户在两种宿主上先后对同一目录执行原生调用。两轮的初始权限一致，提交的二进制 DACL 相同。独立的普通宿主进程持续观察 95 秒，共采样 880 次。

| 写入宿主 | 原生返回值 | 返回后首次回读 | 3.6 秒后回读 | 独立观察者在恢复前枚举 |
| --- | --- | --- | --- | --- |
| 普通 | `0` | 75 微秒后已生效 | 仍生效 | 枚举遭拒 |
| 受限 | `0` | 135 微秒后未生效 | 仍未生效 | 可列出 3 份日志 |

两轮均已恢复权限并清理临时资源。观察者与写入进程的结果一致，排除了只有受限进程回读异常的解释。采样无法确定调用期间或首次回读前是否发生过短暂变化。

## 宿主与官方支持边界

两次受限组命令使用 Codex CLI 0.177.1。双进程对照（北京时间 16:35:29.650 至 16:35:35.425）和独立合成对照（17:16:04.038 至 17:16:05.252）均与同期 [MXC 启动器](https://github.com/openai/codex/blob/rust-v0.177.1/codex-rs/mxc-sandbox/src/windows.rs)的等待时段吻合。没有启动器与被测进程的直接映射，无法据此确认实际后端或归因于 MXC。

该版 Codex [锁定的 MXC SDK 1.1.0](https://github.com/openai/codex/blob/rust-v0.177.1/codex-rs/Cargo.lock#L10514-L10516) 在 [ProcessContainer 策略](https://github.com/microsoft/mxc/blob/c66201839d63cae2239db5e92f1f1d6076cf5181/docs/containment-policy/1.0.0/policy.md#L39-L50)中只将 `readwritePaths` 定义为路径读写授权，`fallback.allowDaclMutation` 仅为兼容保留，运行时忽略。Windows [设置 DACL](https://learn.microsoft.com/en-us/windows/win32/api/aclapi/nf-aclapi-setnamedsecurityinfow) 另要求调用方拥有 `WRITE_DAC` 或为对象所有者。公开契约未承诺可写目录支持修改 DACL，也未将返回成功但 DACL 不变列为预期行为。

## 归档时的测试判定与结果

两个原用例仍走[真实 ACL 检查](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L707)。只有未读到目标拒绝规则、DACL 与原值相同、后台枚举数量也未变时，才报告 `Inconclusive`。读到规则且枚举确实遭拒后，才继续检查异常摘要和分组。测试在 `finally` 中移除本次规则并复核原权限和日志数量。

另两个以 `InjectedExceptionRound` 开头的用例在[目标整理轮次注入一次异常](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L643)，通过[分组发布时的快照](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L664)验证旧明细清除、当前组补标和跨目录隔离。它们不验证文件系统权限。

12 月 12 日非管理员复测与此前结果一致。两组 311 个输出文件的哈希一致，隔离副本均设 `MSTest.EnableParentProcessQuery=false`，命令参数仅隔离路径不同。两组退出码均为 0，均有两项 ACL 恢复记录，临时工作目录已清理。

| 宿主（北京时间） | 真实 ACL 两项 | 注入异常两项 |
| --- | --- | --- |
| 受限（17:16） | 2 项 `NotExecuted`，未验收 | 2 项 `Passed` |
| 普通（17:17） | 2 项 `Passed` | 2 项 `Passed` |

## 复验条件与取证限制

1. 历史授权仅适用于当次对照。重新执行真实 ACL 测试须另获明确授权并满足 opt-in 要求。通过 Codex 执行时，须用 `require_escalated` 申请平台审批，获批后在外层沙箱外的普通非管理员宿主上单独验收。遵守[仓库验证与收尾规则](../../AGENTS.md#测试资源与产物管理)，仅在本次自建、无重解析点的临时目录使用原用例和合成日志，不改共享路径或机器策略。异常和取消时也须恢复并复核权限，确认进程退出后再清理。
2. 在普通宿主启动一次性 PowerShell 子进程，仅为该子进程设置独立的 `TEMP`、`TMP`、`DOTNET_CLI_HOME` 和 `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0`。启动前记录用户和机器级持久化 `PATH`，结束后核对两者均未变化。进入 Release（`net11.0`）输出副本，按以下命令为本次运行新建独立结果目录。两类宿主对照时保持程序集、配置与筛选一致。

   ```powershell
   $suite = 'TinyHarness.Desktop.Tests.DesktopStartupOrganizeTests'
   $cases = @(
       'ExceptionRoundAfterStoreSwitchDoesNotMarkOldStoreUnboundGroups'
       'ExceptionRoundClearsStaleIssuesAndMarksUnboundGroupsWithSummary'
       'InjectedExceptionRoundAfterStoreSwitchDoesNotMarkOldStoreUnboundGroups'
       'InjectedExceptionRoundClearsStaleIssuesAndMarksUnboundGroupsWithSummary'
   )
   $filter = ($cases | ForEach-Object { "FullyQualifiedName=$suite.$_" }) -join '|'
   $results = (New-Item -ItemType Directory -Path "results-$([guid]::NewGuid())" -ErrorAction Stop).FullName
   $started = [DateTimeOffset]::Now
   dotnet vstest .\TinyHarness.Desktop.Tests.dll "--TestCaseFilter:$filter" "--ResultsDirectory:$results" "--Logger:trx;LogFileName=run.trx"
   $exitCode = $LASTEXITCODE
   $ended = [DateTimeOffset]::Now
   ```

3. 确认 `$exitCode` 为 0，且新目录中的 `run.trx` 起止时间落在 `$started` 至 `$ended` 之间。按名称核对 `UnitTestResult` 恰好四条，`$cases` 中每项各出现一次且均为 `Passed`。两项真实用例还须有枚举遭拒和 `ACL restored` 记录，原目录应恢复 3 份日志，切换后的目录应恢复 1 份。**全部满足才可判定四项通过。** 即使汇总 `notExecuted="0"`，逐项 `NotExecuted` 也不能计为通过。仅定位问题时可单跑一项真实用例，单列结果。

宿主启动失败应单列。普通宿主曾因 VSTest 父进程查询报 Win32 5 而执行 0 项。遇到此问题时只在两组隔离输出副本的 `TinyHarness.Desktop.Tests.runtimeconfig.json` 中关闭该查询。受限组在开关两种状态下均复现 ACL 问题。

进一步归因需要在同一轮中关联宿主与被测进程、记录原用例实际调用的原生返回值，并核对设置至首次回读之间同一目录的权限变化。现有证据仍无法确定写入在哪一层失去效果。

## 可选本地证据

下列路径相对仓库根目录，计划保留至 2026-12-19。临时源码和观测程序已清理，当前测试不会自动生成双进程时间线。

- `.tmp/ad71d3/e/` 中的 `trace.txt`、`results.json` 和 `host-abort.txt` 记录旧测试执行分支与宿主启动对照。
- `.tmp/ao9cd5/e/summary.json` 和 `.tmp/av23b6/e/` 中的 `summary.json`、`after-ordinary.trx`、`after-restricted.trx` 记录测试调整及首次验收结果。
- `.tmp/ac91d7r/e/`（受限）和 `.tmp/ac91d7o/e/`（普通）中的 `manifest.json`、`run.trx` 记录四项复测的运行条件、逐项结果与收尾。
- `.tmp/ac73e9/e/` 中的 `method.txt`、`r-test.txt`、`r-observer.txt`、`o-test.txt`、`o-observer.txt`、`results.json` 和 `cleanup.json` 记录观测方法、两组时间线及收尾。前缀 `r` 和 `o` 分别表示受限和普通写入组。
