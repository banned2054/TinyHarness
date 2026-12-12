# Windows 受限宿主下 Desktop 测试设置 ACL 后仍可列举目录

2026-12-12 · **测试超时已解释，ACL 未生效的底层原因仍待查。** 受限宿主中，`DirectoryInfo.SetAccessControl` 正常返回，但回读的目录自主访问控制列表（DACL）与设置前一致，后台仍能列举会话日志。普通非管理员宿主上，相同测试能读回拒绝规则，枚举也确实遭拒。

此处的“受限宿主”指运行测试进程的环境。现有记录未确定其具体后端，也未证明 TinyHarness 的生产权限逻辑存在缺陷。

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

## .NET 调用边界

两组实测的 `AccessRulesModified` 均从添加前的 `false` 变成添加后的 `true`，在设置返回后变回 `false`。这与“没有待提交修改”不符。

此前对 .NET 11.0.0 和 11.0.1 相关源码及本机程序集的核对表明，正常路径由 `FileSystemSecurity.Persist` 经 `NativeObjectSecurity.Persist` 调用 `SetNamedSecurityInfoW`。托管层检查原生返回码，普通访问拒绝会引发异常。成功路径清除修改标志，不会重新读取目录验证效果。

**尚未直接记录该次原生调用及其返回码。** 托管方法正常返回只能说明调用方未收到异常。现有证据无法判断请求在哪一层失去效果，也不能断言 Windows 返回了成功或某个宿主组件忽略了写入。

## 当前测试如何判定

两个原用例仍走[真实 ACL 检查](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L707)。只有未读到目标拒绝规则、DACL 与原值相同、后台枚举数量也未变时，才报告 `Inconclusive`。读到规则且枚举确实遭拒后，才继续检查异常摘要和分组。测试在 `finally` 中移除本次规则并复核原权限和日志数量。

另两个以 `InjectedExceptionRound` 开头的用例在[目标整理轮次注入一次异常](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L643)，通过[分组发布时的快照](../../TinyHarness.Desktop.Tests/DesktopStartupOrganizeTests.cs#L664)验证旧明细清除、当前组补标和跨目录隔离。它们不验证文件系统权限。

最终对照中，普通宿主的真实 ACL 与注入用例各通过 2/2。受限宿主的注入用例通过 2/2，两个真实用例在 TRX 中均为 **`NotExecuted`，即使命令退出码为 0 也不能计为通过**。

## 下一会话从哪里继续

1. 优先核对当次测试宿主的实际后端、版本和已有诊断记录。关键缺口是原生调用是否发生、返回码是什么，以及同一目录在首次回读前是否有权限变化记录。缺少记录时保留未决结论。
2. 如需重新执行真实 ACL 测试，须另获明确授权，遵守[仓库验证与收尾规则](../../AGENTS.md)。仅在本次自建、无重解析点的临时目录使用原用例和合成日志。保持非管理员身份，不改共享路径或机器策略。异常和取消时也须恢复并复核权限，确认进程退出后再清理。
3. 最小复核可只选第一项真实用例，比较两类宿主上相同 Release 程序集、相同运行配置的结果。记录设置前后 DACL 是否变化、实际枚举结果、恢复结果及逐项 TRX。

宿主启动失败应单列。普通宿主曾因 VSTest 父进程查询报 Win32 5 而执行 0 项。有效对照只在两组隔离输出副本中关闭了该查询（`MSTest.EnableParentProcessQuery=false`）。受限组在开关两种状态下均复现 ACL 问题。

## 可选本地证据

下列路径相对仓库根目录，计划保留至 2026-12-19。临时源码和观测程序已清理，当前测试不会自动生成双进程时间线。

- `.tmp/ad71d3/e/` 中的 `trace.txt`、`results.json` 和 `host-abort.txt` 记录旧测试执行分支与宿主启动对照。
- `.tmp/ao9cd5/e/summary.json` 和 `.tmp/av23b6/e/` 中的 `summary.json`、`after-ordinary.trx`、`after-restricted.trx` 记录测试调整及最终逐项结果。
- `.tmp/ac73e9/e/` 中的 `method.txt`、`r-test.txt`、`r-observer.txt`、`o-test.txt`、`o-observer.txt`、`results.json` 和 `cleanup.json` 记录观测方法、两组时间线及收尾。前缀 `r` 和 `o` 分别表示受限和普通写入组。
