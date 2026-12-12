# SQLite 独占锁与 MCP stdio 离线验收故障记录

2026-12-12 归档。验收使用 Windows、.NET SDK `11.0.101` 和 `TinyHarness.Tests`（`net11.0`）。三种失败发生在不同阶段，复验时需分别判断。

| 故障 | 归档时的处理结果 | 仍未确认的部分 |
| --- | --- | --- |
| SQLite 探针退出后首次对账失败 | 正常释放改为父子进程协作，另测强杀后的恢复。协作释放对照通过 30/30 | 历史 `Rebuilt=0` 与 SQLite 1546 是否同源 |
| 受限环境中 MCP 工具列表为空 | 底层测试定位到标准输入命名管道连接被拒绝，普通宿主可完成验收 | 受限环境仍会失败，具体拒绝原因未确定 |
| 普通宿主中 VSTest 未执行任何测试 | 仅在独立测试输出副本关闭父进程查询，Release 和 Debug 各通过 3/3 | 原配置在该宿主上仍无法注册父进程退出回调 |

## SQLite 独占锁释放与首次对账

[跨进程测试](../../TinyHarness.Tests/SessionIndexCrossProcessTests.cs)让子进程持有索引独占锁。持锁期间 JSONL 业务提交必须成功，索引更新器应记录失败，显式索引写入须在限时内失败。释放后第一次对账应重建一条记录。

### 原始样本

| Release 样本 | 通过数 | 观察结果 |
| --- | ---: | --- |
| 候选原样，单项串行启动 10 次 | 8/10 | 第 4 次抛出异常，第 10 次返回报告后断言失败 |
| 基线原样，相同条件单跑 10 次 | 10/10 | 每次都重建一条记录 |
| 候选原样，同一构建按原 Core/CLI 筛选整组复验一次 | 1,422/1,422 | 目标用例在组内通过一次 |
| 候选诊断副本，单项串行启动 25 次 | 25/25 | 15 次记录探针退出和异常，另 10 次保留原释放代码，仅在 SQLite I/O 错误或对账结束后记录 |

- **第 4 次**在最终对账调用 `SessionIndexStore.ListRowsAsync` 时抛出 `SessionIndexException`。内部 `SqliteException` 主码为 10，扩展码为 **1546（`SQLITE_IOERR_TRUNCATE`）**。该次未返回对账报告。
- **第 10 次**已通过持锁期间的日志增长、更新器失败留痕及等待时限断言。探针退出后，对账返回 `report.Rebuilt=0`，期望为 1。该次缺少完整报告和 SQLite 扩展错误码。

抽取 `IndexProbeProcess` 之前已有同样的 1 对 0 断言失败。候选最初整组运行时也因此仅通过 1,421/1,422，随后单项 1/1、整组 1,422/1,422。基线单跑 10 次全过仍不足以判断重构是否改变发生概率。

25 次诊断运行都在持锁时记录到更新器 `LastFailure` 为 SQLite 5（`database is locked`）。之后的对账均为 `Available`、`SourceCount=1`、`Rebuilt=1`、`Notes` 为空。记录退出信息的 15 次均为 `KillIssued=true`、`ExitCode=-1`，说明强杀后也能成功恢复。

### 释放流程与后续验证

原探针定时持锁 15 秒，父进程完成两次写竞争约需 7 秒。此时释放测试资源会强杀仍在运行的探针，等待退出后立即对账。原用例把正常解锁和进程异常终止混在了一起。

- **正常释放**。[探针](../../TinyHarness.IndexProbe/Program.cs)使用 `hold-lock-until-release`。父进程完成持锁断言后发送 `release`，探针回滚事务并关闭连接，再输出 `released`。测试核对退出码 0、持锁写入的 SQLite 主码 5、首次对账的 `Rebuilt=1` 和空 `Notes`，并读回索引核对项目归属、提交序号和 JSONL 字节数。
- **异常终止**。`CrossProcess_TerminatedLockHolder_FreshProcessReconcilesCommittedLog` 保留强杀场景，由新进程执行一次 `reconcile <store> --diagnostics`，验证首次对账和索引行。两条路径均未增加对账重试。
- **对照结果**。沿用冻结的生产源码，原释放方式通过 27/30（原 10 次加补跑 20 次，补跑再次出现 1546），协作释放通过 30/30。随后包含索引分类修复的版本按原筛选通过 1,441/1,441，正常释放和强杀恢复额外复验三轮共 6/6。两批结果对应不同快照。

另行修正了[索引可用性检查](../../TinyHarness.Core/Services/Persistence/SessionIndexStore.cs)。锁竞争和 I/O 失败归为 `Failed`，同一更新器可在后续提交时恢复。明确损坏或非法版本仍归为 `Damaged`。查表和读取版本使用同一延迟读事务，避免并发重建时读到互相矛盾的状态。该分类只作用于可用性检查，不能解释第 4 次 `ListRowsAsync` 抛出的异常，也没有证据表明第 10 次命中了这条分支。

第 4 次的临时 store 已在收尾时删除。复发时应在清理前保留同一轮探针的退出时间与状态、完整对账报告（含 `Availability`、各计数及 `Notes`）或异常链及 SQLite 主码与扩展码，并保存该次合成业务日志、索引库和当时存在的伴随文件。逐条写入失败若只在 `Notes` 留下主码，探针无法补回扩展码。

## MCP stdio 工具发现与 VSTest 启动

[会话集成测试](../../TinyHarness.Tests/McpSessionIntegrationTests.cs)的两个参数项 `(ChatCompletions,True)`、`(Responses,False)` 均要求先批准启动本地进程、发现 `mcp_local_echo`，再通过离线模型回放验证工具调用仍需单独审批。

### 原始样本

| 候选复验条件（每种配置各启动一次） | Release | Debug | 实际执行阶段 |
| --- | --- | --- | --- |
| 受限环境，原测试输出 | 0/2 通过 | 0/2 通过 | 两项均已执行。连接 stdio 服务时报 `UnauthorizedAccessException`，工具列表为空，断言失败时尚未进入模型回放 |
| 普通用户，原测试输出 | 执行 0 项 | 执行 0 项 | VSTest testhost 注册父进程退出回调时中止，调用栈为 `SetParentProcessExitCallback` → `SetExitCallback` → `EnsureWatchingForExit` → `ProcessManager.OpenProcess`，错误为 `Win32Exception(5)` |
| 普通用户，独立副本关闭父进程查询 | 2/2 通过 | 2/2 通过 | 完成工具发现、调用审批和模型回放 |

ChangedCore 在受限环境中首跑为 Release 155/157、Debug 187/189。候选与固定基线单跑均复现工具发现失败。普通用户使用副本后，同组分别通过 157/157、189/189。

### 故障定位与适用环境

原集成测试只记录了连接异常的类型。后续加入[底层握手测试](../../TinyHarness.Tests/McpStdioProcessTransportTests.cs) `Sdk_HandshakesAndCalls_WithLiteralArgumentsAndAnIsolatedEnvironment` 后，受限环境的 Release 和 Debug 各有 3 项执行、0 项通过。底层异常栈显示，[启动代码](../../TinyHarness.Core/Services/Runtime/WindowsJobProcess.Stdio.cs)在父进程连接第一条 stdin 命名管道时进入 `NamedPipeClientStream.TryConnect` 并遭拒绝。此时尚未创建 MCP 子进程。关闭 VSTest 父进程查询不能解决管道访问问题。

普通宿主最初的副本对照同时改了命令入口、工作目录和挂起诊断参数。后续在同一副本中单独切换父进程查询，开启时执行 0 项，关闭后两个配置各通过 3/3。测试保留了 4 秒发现预算和 Chat Completions 参数项的 4.2 秒审批等待。

遇到上述 VSTest 父进程查询错误时，可在**非管理员 Windows 宿主**使用 PowerShell 7.3 或更高版本。先构建对应配置的可信测试输出，再从仓库根目录运行[专用脚本](../../Scripts/test-mcp-stdio.ps1)。

```powershell
pwsh -File Scripts/test-mcp-stdio.ps1 -TestDirectory TinyHarness.Tests/bin/Release/net11.0
pwsh -File Scripts/test-mcp-stdio.ps1 -TestDirectory TinyHarness.Tests/bin/Debug/net11.0
```

脚本只在临时副本关闭父进程查询，用 Windows Job 管理进程树，并核对 TRX 中握手和两个审批参数项均实际通过。默认配置、生产管道权限和对端校验保持不变。

## 原始复验命令与条件

基线提交为 `984a4909f984cfe9a4691ad124c939af5e54e036`。候选取自该提交上的工作树，共 914 个文件，冻结 ZIP 的 SHA-256 为 `c3beed0b7ec5c073f43455a87330c78107cc581d56530c22d99a96248c580d64`，规范化 Git tree 为 `80ea8bff90e30b0d4c344942c6f3e9f235d698f4`，与 `3444c7d` 的文件树一致。

以下命令记录修复前的样本条件。分别从对应源码根目录或指定的副本目录运行。先用本地包缓存离线还原，并构建对应配置及测试宿主。每次调用使用独立子进程、临时目录、配置目录、store 和 CLI home，`DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` 仅传给子进程。使用离线回放及现有测试身份。将 `$results` 指向该次独立的 TRX 输出目录，变更目录后重新生成 `$options`。

```powershell
$project = 'TinyHarness.Tests/TinyHarness.Tests.csproj'
$sqlite = 'FullyQualifiedName=TinyHarness.Tests.SessionIndexCrossProcessTests.CrossProcess_ExclusiveChildLock_BoundsIndexWrites_WhileBusinessCommitStaysHealthy'
$mcp = 'FullyQualifiedName=TinyHarness.Tests.McpSessionIntegrationTests.ApprovedLocalProcess_PublishesAllowedToolAndStillRequiresCallApproval'
$options = @('--no-build', '--no-restore', '-m:1', '--logger', 'trx', '--results-directory', $results,
             '--blame-hang', '--blame-hang-timeout', '120s', '--blame-hang-dump-type', 'none')
```

基线和候选分别复用各自原样构建的 Release 二进制，串行运行 SQLite 单项各 10 次，每次重新指定输出目录。原探针使用 `hold-lock 15000`，等候持锁信号最多 10 秒，业务提交少于 30 秒，索引写等待少于 20 秒。

```powershell
dotnet test $project -c Release @options --filter $sqlite
```

在受限环境和普通宿主中对原测试输出各运行一次 MCP 集成测试，`$config` 分别取 `Release`、`Debug`。完整方法名筛选会同时命中两个参数项。

```powershell
dotnet test $project -c $config @options --filter $mcp
```

普通宿主的历史副本对照按配置完整复制 `TinyHarness.Tests/bin/<配置>/net11.0/` 到独立目录，仅在副本的 `TinyHarness.Tests.runtimeconfig.json` 中把 `runtimeOptions.configProperties` 下的 `MSTest.EnableParentProcessQuery` 改为 JSON 布尔值 `false`。逐文件核对哈希后，确认仅该文件不同。在副本目录沿用上述筛选。

```powershell
dotnet vstest ./TinyHarness.Tests.dll "/TestCaseFilter:$mcp" "/ResultsDirectory:$results" /Logger:trx
```

<details>
<summary>SQLite 整组复验使用的 Core/CLI Release 筛选（100 个类名选择器）</summary>

原筛选按完整类名前缀和末尾的点匹配。保留两个在该配置下无匹配的历史选择器，以便按原条件复验。

```powershell
$classes = @'
AgentLoopTests AiReviewerApprovalTimeoutTests AiReviewerProtocolTests ApiKeyReaderTests
ApprovalDisplayContractTests ApprovalInputInjectionTests AssistantTextPhaseTests AtomicFileReplacementTests
ChatCancellationTests ChatConsoleInputReaderTests ChatModelSelectionTests ChatResumeBindingTests
ChatSessionConsoleTests ChatSessionPersistenceTests ChatSessionTests CliCommandExecutionTests
CommandLineTests CompactionRecoveryTests ConfigResolverTests ConfigurationLoaderTests
ConfigWorkingDirectorySubprocessTests ConsoleApprovalProviderTests ConsoleHostEventSinkTests ContextCompactionTests
ConversationHandoffTests DisplaySecretRedactorTests ExclusiveInputReaderTests GrantEventAuditTests
GrantRegistryTests HostEventStreamTests HostProcessCancellationTests InstructionScopeFilterTests
InstructionScopeTests LegacyPermissionDisplayTests McpConfigTests McpResultFormatterTests
MicrosoftAiChatClientMcpTests ModelCancellationTests ModelCatalogEditorTests ModelReasoningEffortParserTests
ModelRequestDiagnosticLogTests ModelRequestObservationTests ModelResponseCompletionTests ModelSelectionContinuityTests
ModelSelectionContractTests ModelTimeoutsConfigTests PermissionAuthorityInstructionCoverageTests PermissionCompositionGuardTests
PermissionEngineTests PermissionSelectionPersistenceTests PermissionSettingsMigrationTests ProjectInstructionBoundaryTests
ProjectInstructionContextTests ProjectInstructionDiagnosticLogTests ProjectInstructionPersistenceTests ProjectInstructionRendererTests
ReasoningDisplayTests ReviewerTargetResolutionTests RunBudgetTests RunPersistenceTests
SessionCommandTests SessionHistoryPagingTests SessionHistoryTests SessionIndexCrossProcessTests
SessionIndexReconcilerTests SessionIndexStoreTests SessionIndexStoreVersionTests SessionIndexUpdaterTests
SessionJournalFaultTests SessionJournalScaleTests SessionListProjectionTests SessionModelBindingTests
SessionNavigationTests SessionPermissionModeTests SessionProjectBindingTests SessionProjectInitializerTests
SessionProjectUnbinderTests SessionResumeTests SessionRunControlTests SessionStorageBoundaryTests
SessionStoreArchiveStoreTests SessionStoreBackupTests SessionStoreBusinessAuthorityTests SessionStoreDatabaseTests
SessionStoreDeletionTests SessionStoreMigrationTests SessionStoreOperationsTests SessionStorePinStoreTests
SessionStoreTests SessionStoreTombstoneTests SessionTextItemPersistenceTests SessionTitleTests
SessionWorkItemTests StandingTrustMigrationTests StartupModelCredentialsTests StepLimitTests
StreamAccumulatorReasoningTests SyncArchiveProjectionDataVersionTests TokenEstimationTests UserConfigStoreTests
'@ -split '\s+'
$group = ($classes | ForEach-Object { "FullyQualifiedName~TinyHarness.Tests.$_." }) -join '|'
dotnet test $project -c Release @options --filter $group
```

</details>

## 本地证据索引

以下路径相对于仓库根目录，只用于定位当时的临时记录。记录按各批次保留期限清理，复验不依赖这些文件。

- `.tmp/q64aabe/REPORT.md`、`runs.csv`、`history.json` 和同目录下的 `final/evidence/single-04.trx`、`single-10.trx`、`group-1.trx` 记录 SQLite 逐次结果与历史断言。
- `.tmp/ms6834a2e/evidence/` 中的 `results.csv`、`steps.jsonl`、三组 TRX、`ordinary-*.stderr.txt` 及原件／副本 runtimeconfig 记录 MCP 的执行阶段和条件。
- `.tmp/va55a22/ACCEPTANCE.md` 记录候选首跑、整组复跑及候选指纹。
- `.tmp/ix12a3db/summary.csv` 记录两组各 30 次释放对照。`.tmp/y39d4/e/` 中的 `counts.csv`、`locks.txt` 和 `host-*.txt` 记录后续整组、锁恢复和普通宿主三项实测。
- `.tmp/v7d5c/e/failures.txt` 记录受限环境的命名管道异常栈，实际执行数见同目录 `counts.csv`。
