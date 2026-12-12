# 离线验收故障记录：SQLite 独占锁释放后的对账与 MCP stdio 工具发现

2026-12-12，Windows，.NET SDK `11.0.101`，测试项目 `TinyHarness.Tests`（`net11.0`）。基线提交为 `984a4909f984cfe9a4691ad124c939af5e54e036`。候选取自该提交上的工作树，共 914 个文件，冻结 ZIP 的 SHA-256 为 `c3beed0b7ec5c073f43455a87330c78107cc581d56530c22d99a96248c580d64`，规范化 Git tree 为 `80ea8bff90e30b0d4c344942c6f3e9f235d698f4`。

## SQLite：探针释放独占锁后，对账出现两种失败

测试 `TinyHarness.Tests.SessionIndexCrossProcessTests.CrossProcess_ExclusiveChildLock_BoundsIndexWrites_WhileBusinessCommitStaysHealthy` 用子进程持有索引独占锁，验证业务日志仍能提交、索引写等待有界，并要求探针退出后对账重建一条记录。

| Release 样本 | 通过数 | 观察结果 |
| --- | ---: | --- |
| 候选原样，单项串行启动 10 次 | 8/10 | 第 4 次抛出异常，第 10 次返回报告后断言失败 |
| 基线原样，相同条件单跑 10 次 | 10/10 | 每次都重建一条记录 |
| 候选原样，同一构建按原 Core/CLI 筛选整组复验一次 | 1,422/1,422 | 目标用例在组内通过一次 |
| 候选诊断副本，单项串行启动 25 次 | 25/25 | 15 次记录探针退出和异常，另 10 次保留原释放代码，仅在 SQLite I/O 错误或对账结束后记录 |

- **第 4 次**在最终对账调用 `SessionIndexStore.ListRowsAsync` 时抛出 `SessionIndexException`。内部 `SqliteException` 主码为 10，扩展码为 **1546（`SQLITE_IOERR_TRUNCATE`）**。该次未返回对账报告。
- **第 10 次**已通过持锁期间的日志增长、更新器失败留痕及等待时限断言。探针退出后，对账返回 `report.Rebuilt=0`，期望为 1。该次缺少完整报告和 SQLite 扩展错误码。
- **历史对照**：抽取 `IndexProbeProcess` 之前已有相同的 1 对 0 断言。上轮候选 Release 整组首跑也因该断言得到 1,421/1,422，随后单项 1/1、整组 1,422/1,422。历史和第 10 次均缺少能把断言与扩展码 1546 联系起来的现场，现有样本也无法判断重构是否改变了发生概率。
- **诊断副本**：25 次均在持锁时记录到更新器 `LastFailure` 为 SQLite 5（`database is locked`），随后对账均为 `Available`、`SourceCount=1`、`Rebuilt=1`、`Notes` 为空。记录退出信息的 15 次均为 `KillIssued=true`、`ExitCode=-1`。这些现象也出现在成功运行中。

下次命中时，在测试目录释放前保留**同一进程、同一轮对账**的探针退出时间与状态、完整报告（含 `Availability`、各计数及 `Notes`）或异常链及两个错误码，并保存业务日志、索引数据库及当时存在的伴随文件。第 4 次原样测试收尾时已删除临时 store。

## MCP stdio：工具发现失败与测试宿主启动失败

测试 `TinyHarness.Tests.McpSessionIntegrationTests.ApprovedLocalProcess_PublishesAllowedToolAndStillRequiresCallApproval` 有两个 NUnit 参数项：`(ChatCompletions,True)`、`(Responses,False)`。测试通过本地 stdio 发现工具 `mcp_local_echo`，再以离线模型回放验证工具调用仍需审批。

| 候选复验条件（每种配置各启动一次） | Release | Debug | 执行到的位置 |
| --- | --- | --- | --- |
| 原受限环境，原测试输出 | 0/2 通过 | 0/2 通过 | 两项均已执行。连接 stdio 服务时报告 `UnauthorizedAccessException`，已发现工具数为 0，缺少预期工具；随后在工具列表断言处失败，尚未进入模型回放 |
| 普通用户，原测试输出 | 执行 0 项 | 执行 0 项 | VSTest testhost 注册父进程退出回调时中止。栈为 `SetParentProcessExitCallback` → `SetExitCallback` → `EnsureWatchingForExit` → `ProcessManager.OpenProcess`，错误为 `Win32Exception(5)` |
| 普通用户，独立测试输出副本，关闭父进程查询 | 2/2 通过 | 2/2 通过 | 两个参数项均完成工具发现、调用审批和模型回放 |

上轮 ChangedCore 在受限环境中首跑为 Release 155/157、Debug 187/189。候选与固定基线单跑都在受限环境复现了工具发现错误。普通用户使用副本后，上轮同组分别通过 157/157、189/189。

普通用户原配置的栈定位了 VSTest 打开父进程句柄的阶段。受限环境日志只记录 stdio 连接失败的异常类型，尚不能确定哪个系统调用被拒绝。下次应在受限环境采集 stdio 连接处的原始异常栈、内部异常、原生错误码及父子进程启动和管道建立的先后顺序，以定位首次失败的操作。

## 复验命令与条件

以下 PowerShell 命令从对应源码根目录运行（副本命令从副本目录运行）。先用本地包缓存离线还原，并构建对应配置及测试宿主。每次调用使用独立子进程、临时目录、配置目录、store 和 CLI home，`DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` 仅传给子进程。使用离线回放及现有测试身份。将 `$results` 指向该次独立的 TRX 输出目录。

```powershell
$project = 'TinyHarness.Tests/TinyHarness.Tests.csproj'
$sqlite = 'FullyQualifiedName=TinyHarness.Tests.SessionIndexCrossProcessTests.CrossProcess_ExclusiveChildLock_BoundsIndexWrites_WhileBusinessCommitStaysHealthy'
$mcp = 'FullyQualifiedName=TinyHarness.Tests.McpSessionIntegrationTests.ApprovedLocalProcess_PublishesAllowedToolAndStillRequiresCallApproval'
$options = @('--no-build', '--no-restore', '-m:1', '--logger', 'trx', '--results-directory', $results,
             '--blame-hang', '--blame-hang-timeout', '120s', '--blame-hang-dump-type', 'none')
```

**SQLite 单项**。基线和候选分别复用各自原样构建的 Release 二进制，各串行运行下列命令 10 次，每次重新指定输出目录。沿用原测试调度、断言和时限：探针参数 `hold-lock 15000`，等候持锁信号最多 10 秒，业务提交少于 30 秒，索引写等待少于 20 秒。

```powershell
dotnet test $project -c Release @options --filter $sqlite
```

**MCP 两个参数项**。在原受限环境和普通用户环境中，对原测试输出分别执行下列命令，`$config` 分别取 `Release`、`Debug`。保留完整方法名筛选即可同时命中两个参数项。

```powershell
dotnet test $project -c $config @options --filter $mcp
```

**MCP 普通用户副本对照**。为每个配置完整复制 `TinyHarness.Tests/bin/<配置>/net11.0/` 到独立目录，仅在副本的 `TinyHarness.Tests.runtimeconfig.json` 中把 `runtimeOptions.configProperties` 下的 `MSTest.EnableParentProcessQuery` 改为 JSON 布尔值 `false`。当次逐文件哈希比较仅该文件不同。在相应副本目录沿用上述筛选运行：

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

## 当次证据位置

以下路径相对于仓库根目录，供核查当次运行使用。上面的命令和条件可独立于这些临时文件使用。

- `.tmp/q64aabe/REPORT.md`、`runs.csv`、`history.json` 和同目录下的 `final/evidence/single-04.trx`、`single-10.trx`、`group-1.trx` 记录 SQLite 逐次结果与历史断言。
- `.tmp/ms6834a2e/evidence/` 中的 `results.csv`、`steps.jsonl`、三组 TRX、`ordinary-*.stderr.txt` 及原件／副本 runtimeconfig 记录 MCP 的执行阶段和条件。
- `.tmp/va55a22/ACCEPTANCE.md` 记录上轮首跑、整组复跑及候选指纹。
