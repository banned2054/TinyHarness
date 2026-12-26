using System.Text.Json.Nodes;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R2B;

namespace TinyHarness.Tests.SessionStorage.R3B;

/// <summary>
///     <para>
///         真实 Core 路径工具完整五维生命周期、事务 A/B 闭环、多调用失败停后续、特殊工具、脱敏授权审计、
///         MCP 图片预读阻断与 F1～F13 全切点故障注入测试（均在隔离临时 v3 SQLite 业务库上运行，使用模拟副作用）。
///     </para>
///     <para>
///         Real Core path tests covering the full five-dimensional tool lifecycle, Transaction A/B closure,
///         multi-call stop-on-failure, special tools, redacted grant-event audits, MCP image pre-read blocking,
///         and contract fault cutpoints F1–F13 on isolated temporary v3 SQLite databases with simulated side effects.
///     </para>
/// </summary>
public sealed class R3BToolLifecycleAndFaultTests
{
    private static readonly SessionModelIdentity TestModel =
        new("test-provider", "test-model", ChatApiKind.ChatCompletions);

    private static AgentOptions CreateOptions(int maxSteps = 10, bool enableWorkItems = false) => new()
    {
        Model                     = TestModel.ModelId,
        MaxAgentSteps             = maxSteps,
        DefaultToolTimeoutSeconds = 30,
        EnableWorkItems           = enableWorkItems
    };

    [Test]
    public async Task RealCorePath_FullFiveDimensionalLifecycle_ReadOnlyAndSideEffectConfirmedSuccessAndFailure()
    {
        using var ws       = new R2BTestWorkspace("r3b-5d-lifecycle");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var roTool   = new ScriptedTool("read_item", "filesystem.read", "read item");
        var okSeTool = new ScriptedTool("write_ok", "filesystem.write", "write ok",
                                        targetPathPrefix : Path.Combine(ws.RootPath, "outside-ok"));
        var failSeTool = new ScriptedTool("write_fail", "filesystem.write", "write fail",
                                          targetPathPrefix : Path.Combine(ws.RootPath, "outside-fail"),
                                          execute : (_, _) => Task.FromResult(new ToolResult
                                          {
                                              Succeeded = false,
                                              ExitCode  = 2,
                                              Content   = "explicit business failure"
                                          }));
        var tools = new ToolRegistry([roTool, okSeTool, failSeTool]);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("read_item", """{"p":"1"}""", "c_ro"));
        model.Enqueue(FakeChatClient.ToolCall("write_ok", """{"p":"2"}""", "c_se_ok"));
        model.Enqueue(FakeChatClient.ToolCall("write_fail", """{"p":"3"}""", "c_se_fail"));
        model.Enqueue(FakeChatClient.Text("Lifecycle complete."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
        var sink     = new TestHostEventSink();

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(10),
            model,
            tools,
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            events : sink,
            sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid));

        var run = await host.SubmitTurnAsync("Run RO + SE ok + SE explicit failure.", CancellationToken.None);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(roTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(okSeTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(failSeTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(host.InspectionPending, Is.False);
        Assert.That(Directory.GetFiles(storeDir, "*.session.jsonl"), Is.Empty);

        var snapshot = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snapshot.CanStrictResume, Is.True);
        Assert.That(snapshot.CanDispatchSideEffects, Is.True);
        Assert.That(snapshot.RequiresInspection, Is.False);
        Assert.That(snapshot.ToolCalls, Has.Count.EqualTo(3));

        var roSnap = snapshot.ToolCalls.Single(t => t.CallId == "c_ro");
        Assert.That(roSnap.SideEffects, Is.False);
        Assert.That(roSnap.HasDurableIntent, Is.False);
        Assert.That(roSnap.AuthorizationStatus, Is.EqualTo(SessionContentAuthorizationStatus.NotRequired));
        Assert.That(roSnap.Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(roSnap.BusinessSucceeded, Is.True);

        var seOkSnap = snapshot.ToolCalls.Single(t => t.CallId == "c_se_ok");
        Assert.That(seOkSnap.SideEffects, Is.True);
        Assert.That(seOkSnap.HasDurableIntent, Is.True);
        Assert.That(seOkSnap.AuthorizationStatus, Is.EqualTo(SessionContentAuthorizationStatus.ExplicitlyAllowed));
        Assert.That(seOkSnap.Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(seOkSnap.BusinessSucceeded, Is.True);

        // T10：明确业务失败必须落盘为 ConfirmedResult(BusinessSucceeded=false)，不阻断检查。
        var seFailSnap = snapshot.ToolCalls.Single(t => t.CallId == "c_se_fail");
        Assert.That(seFailSnap.SideEffects, Is.True);
        Assert.That(seFailSnap.HasDurableIntent, Is.True);
        Assert.That(seFailSnap.Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(seFailSnap.BusinessSucceeded, Is.False);
        Assert.That(seFailSnap.RequiresInspection, Is.False);
    }

    [Test]
    public async Task MultiCallSameRound_PartialUnknownPatchStopsSubsequentCalls_AndAcknowledgeThenReblockWorks()
    {
        using var ws       = new R2BTestWorkspace("r3b-patch-ack-reblock");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var patchOkTool = new ScriptedTool("patch_ok", "filesystem.write", "patch ok",
                                           targetPathPrefix : Path.Combine(ws.RootPath, "p-ok"),
                                           execute : (_, _) => Task.FromResult(new ToolResult
                                           {
                                               Succeeded = true,
                                               Content   = "patched a.cs",
                                               PatchChanges =
                                               [
                                                   new PatchChange("a.cs", "modify", "+ok", PatchChange.ConfirmedState)
                                               ]
                                           }));
        var patchUnknownTool = new ScriptedTool("patch_unknown", "filesystem.write", "patch partial unknown",
                                                targetPathPrefix : Path.Combine(ws.RootPath, "p-unk"),
                                                execute : (_, _) => Task.FromResult(new ToolResult
                                                {
                                                    Succeeded = false,
                                                    Content   = "b.cs confirmed, c.cs unknown",
                                                    PatchChanges =
                                                    [
                                                        new PatchChange("b.cs", "modify", "+b", PatchChange.ConfirmedState),
                                                        new PatchChange("c.cs", "modify", "+c", PatchChange.UnknownState)
                                                    ]
                                                }));
        var thirdTool = new ScriptedTool("write_third", "filesystem.write", "third should not run",
                                         targetPathPrefix : Path.Combine(ws.RootPath, "p-third"));

        var tools = new ToolRegistry([patchOkTool, patchUnknownTool, thirdTool]);
        var model = new FakeChatClient();

        // Turn 1: 同轮 3 个副作用调用；第 2 条含 unknown 补丁 -> 停止第 3 条并保持 UnknownResult + 阻断。
        model.Enqueue(
        [
            ToolCallDelta(0, "c1", "patch_ok", "{}"),
            ToolCallDelta(1, "c2", "patch_unknown", "{}"),
            ToolCallDelta(2, "c3", "write_third", "{}"),
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        // Turn 2（未确认前尝试派发副作用 -> 应被阻断）
        model.Enqueue(FakeChatClient.ToolCall("write_third", "{}", "c4_blocked"));
        model.Enqueue(FakeChatClient.Text("Blocked as expected."));
        // Turn 3（确认后派发新副作用且再次产生 UnknownResult -> 再次阻断 T15）
        model.Enqueue(FakeChatClient.ToolCall("patch_unknown", "{}", "c5_reblock"));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(8),
            model,
            tools,
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid));

        var run1 = await host.SubmitTurnAsync("Apply patches.", CancellationToken.None);
        Assert.That(run1.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(patchOkTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(patchUnknownTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(thirdTool.ExecuteCount, Is.EqualTo(0),
                    "Subsequent call in the same round must stop when an earlier call leaves unknown patch state.");
        Assert.That(host.InspectionPending, Is.True);

        var snap1 = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snap1.RequiresInspection, Is.True);
        Assert.That(snap1.CanDispatchSideEffects, Is.False);
        var c1 = snap1.ToolCalls.Single(t => t.CallId == "c1");
        var c2 = snap1.ToolCalls.Single(t => t.CallId == "c2");
        var c3 = snap1.ToolCalls.Single(t => t.CallId == "c3");
        Assert.That(c1.Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
        Assert.That(c1.PatchFiles, Has.Count.EqualTo(1));
        Assert.That(c1.PatchFiles[0].State, Is.EqualTo(SessionContentPatchFileState.Confirmed));
        Assert.That(c2.Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        Assert.That(c2.PatchFiles, Has.Count.EqualTo(2));
        Assert.That(c2.PatchFiles[1].State, Is.EqualTo(SessionContentPatchFileState.Unknown));
        Assert.That(c3.Outcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));

        // Turn 2: 未确认检查前，副作用调用被拒，不得执行。
        var run2 = await host.SubmitTurnAsync("Try side effect before ack.", CancellationToken.None);
        Assert.That(run2.Result?.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(thirdTool.ExecuteCount, Is.EqualTo(0));

        // T14: 用户检查确认 -> 解除阻断，但历史 c2 仍保留 UnknownResult（不洗白）。
        await host.AcknowledgeInspectionAsync(CancellationToken.None);
        Assert.That(host.InspectionPending, Is.False);
        var snapAfterAck = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snapAfterAck.RequiresInspection, Is.False);
        Assert.That(snapAfterAck.CanDispatchSideEffects, Is.True);
        Assert.That(snapAfterAck.AcknowledgedThroughCommitPosition, Is.GreaterThan(0));
        Assert.That(snapAfterAck.ToolCalls.Single(t => t.CallId == "c2").Outcome,
                    Is.EqualTo(SessionContentToolOutcome.UnknownResult));

        // T15: 确认后新回合再次出现 UnknownResult -> 立即重新阻断。
        var run3 = await host.SubmitTurnAsync("Trigger new unknown patch.", CancellationToken.None);
        Assert.That(run3.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(host.InspectionPending, Is.True);
        var snapReblocked = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
        Assert.That(snapReblocked.RequiresInspection, Is.True);
        Assert.That(snapReblocked.CanDispatchSideEffects, Is.False);
    }

    [Test]
    public async Task SpecialTools_WorkItems_MediaInspect_AndRedactedGrantAudit_PersistThroughRealCorePath()
    {
        using var ws       = new R2BTestWorkspace("r3b-special-tools");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        const string secretValue = "SUPER_SECRET_KEY_98765";
        var mediaTool = new ScriptedTool(
            InspectMediaTool.Name,
            InspectMediaTool.Capability,
            $"inspect with {secretValue}",
            targetPathPrefix : Path.Combine(ws.RootPath, $"media-{secretValue}"),
            execute : (_, _) => Task.FromResult(new ToolResult
            {
                Succeeded           = false,
                ExecutionIncomplete = true,
                Content             = "vision call interrupted"
            }));

        var tools = new ToolRegistry([mediaTool]);
        var model = new FakeChatClient();
        // Round 1: work_items update（只读能力 session.work，走 CommitControlAsync 落库 work-item 控制事件）
        model.Enqueue(FakeChatClient.ToolCall(
            SessionWorkItemTool.ToolName,
            """{"action":"update","title":"Verify R3-B special tools","status":"in_progress"}""",
            "c_work_1"));
        // Round 2: inspect_media（非只读能力 model.image.inspect，经审批 + 授权审计脱敏 + TxA + 执行不完整 -> UnknownResult）
        model.Enqueue(FakeChatClient.ToolCall(InspectMediaTool.Name, """{}""", "c_media_1"));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.Session));
        var secrets  = new Dictionary<string, string>(StringComparer.Ordinal) { ["apiKey"] = secretValue };

        using var host = new ChatSessionHost(
            workDir,
            TestModel,
            CreateOptions(8, enableWorkItems : true),
            model,
            tools,
            "You are a test assistant.",
            permissions : permissions,
            approver : approver,
            knownSecrets : secrets,
            sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid, knownSecrets : secrets));

        var run = await host.SubmitTurnAsync("Update work item and inspect media.", CancellationToken.None);

        Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(host.Session.WorkItems, Has.Count.EqualTo(1));
        Assert.That(host.Session.WorkItems[0].Title, Is.EqualTo("Verify R3-B special tools"));
        Assert.That(mediaTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(host.InspectionPending, Is.True);

        // 直接核对 SQLite 控制事件表：work-item 与脱敏 permission-grant-event 均已落库且不含明文密钥。
        await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
        var workItemCount = QueryControlEventCount(conn, host.Session.Id, "work-item");
        var grantEvents   = QueryControlEventPayloads(conn, host.Session.Id, "permission-grant-event");
        Assert.That(workItemCount, Is.EqualTo(1));
        Assert.That(grantEvents, Is.Not.Empty);
        Assert.That(grantEvents.Any(p => p.Contains(secretValue, StringComparison.Ordinal)), Is.False,
                    "Grant-event audit payloads must redact known secrets.");
    }

    [Test]
    public async Task HostMcpPreRead_RequiredRecordFailureBlocksDispatch_AndUnknownHostObservationBlocksSideEffects()
    {
        using var ws       = new R2BTestWorkspace("r3b-mcp-preread");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        var seTool = new ScriptedTool("write_item", "filesystem.write", "write item",
                                      targetPathPrefix : Path.Combine(ws.RootPath, "mcp-se"));
        var tools = new ToolRegistry([seTool]);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("write_item", "{}", "c_after_grant_fail"));
        model.Enqueue(FakeChatClient.Text("Done."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.Session));

        // 1. 必需授权审计记录（RecordGrantEventsAsync）落盘失败时，禁止进入 TxA 与派发副作用工具。
        var batchCount = 0;
        SessionContentStoreWriter? writer = null;
        using (var host = new ChatSessionHost(
                   workDir,
                   TestModel,
                   CreateOptions(6),
                   model,
                   tools,
                   "You are a test assistant.",
                   permissions : permissions,
                   approver : approver,
                   sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
                   {
                       BeforeCommitFaultHook = (_, _) =>
                       {
                           batchCount++;
                           // 1=Sys+Turn+Run, 2=ModelReq, 3=Declare+Asst, 4=Prepared, 5=Authorized, 6=GrantEvents（TxA 之前）
                           if (batchCount == 6)
                               throw new IOException("Simulated failure persisting required grant-event audit.");
                       }
                   }))
        {
            var run = await host.SubmitTurnAsync("Grant audit failure blocks dispatch.", CancellationToken.None);
            Assert.That(seTool.ExecuteCount, Is.EqualTo(0),
                        "When required grant-event audit commit fails, side-effect tool must never execute.");
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            var snapAfterGrantFail = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(snapAfterGrantFail.ToolCalls.Single().HasDurableIntent, Is.False,
                        "Grant-event audit failure must stop before TxA intent commit.");
            await using (var checkConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None))
            {
                Assert.That(QueryControlEventCount(checkConn, host.Session.Id, "permission-grant-event"), Is.EqualTo(0));
            }

            // 2. 宿主独立 MCP 图片预读观察处于 Unknown 时，阻断后续副作用派发，直至终态结算。
            writer!.BeforeCommitFaultHook = null;
            var obsId = Guid.NewGuid().ToString("N");
            var obsKey = $"mcp-host-{obsId}";
            await writer.CommitHostMcpObservationAsync(
                run.Id,
                new SessionContentMcpImageObservationFact(obsId, obsKey, "Unknown", "MCP pre-read outcome pending."),
                CancellationToken.None);

            var blockedSnap = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(blockedSnap.RequiresInspection, Is.True);
            Assert.That(blockedSnap.CanDispatchSideEffects, Is.False);
            Assert.That(blockedSnap.UnacknowledgedHostMcpObservations, Contains.Item(obsId));

            // 结算为 Completed 后阻断解除。
            await writer.CommitHostMcpObservationAsync(
                run.Id,
                new SessionContentMcpImageObservationFact(obsId, obsKey, "Completed", "Image summary ok."),
                CancellationToken.None);

            var clearedSnap = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(clearedSnap.RequiresInspection, Is.False);
            Assert.That(clearedSnap.CanDispatchSideEffects, Is.True);
        }
    }

    [Test]
    public async Task FaultCutpoints_F1_To_F5_PreDispatchCancellationFailureAndLostTxAResponse()
    {
        // F1（准备后取消）、F2（批准后 TxA 前取消）、F3（权限拒绝拦截）、F4（TxA 提交前失败）、F5（TxA 响应丢失+重开 CommitId 核对）
        await AssertPreDispatchCutpointAsync("F1", cancelOnPrepare : true);
        await AssertPreDispatchCutpointAsync("F2", cancelOnApprove : true);
        await AssertPreDispatchCutpointAsync("F3", denyApproval : true);
        await AssertPreDispatchCutpointAsync("F4", failTxABeforeCommit : true);
        await AssertPreDispatchCutpointAsync("F5", loseTxAResponseAfterCommit : true);
    }

    [Test]
    public async Task FaultCutpoints_F6_And_F7_CancelledAfterTxACommitAndInExecutionInterruption()
    {
        // F6: TxA 落盘后、派发前观察到取消（CancelledAfterCommit -> 不毒化 -> TxB 收敛 KnownNotStarted -> 外部执行 0 次）
        {
            using var ws       = new R2BTestWorkspace("r3b-f6-cancel-after-txa");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var seTool = new ScriptedTool("write_f6", "filesystem.write", "write f6",
                                          targetPathPrefix : Path.Combine(ws.RootPath, "f6"));
            var tools = new ToolRegistry([seTool]);
            var model = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("write_f6", "{}", "c_f6"));

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
            using var cts = new CancellationTokenSource();
            var postCommitCount = 0;

            SessionContentStoreWriter? writer = null;
            using var host = new ChatSessionHost(
                workDir,
                TestModel,
                CreateOptions(6),
                model,
                tools,
                "You are a test assistant.",
                permissions : permissions,
                approver : approver,
                sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
                {
                    AfterCommitUncertainHook = () =>
                    {
                        postCommitCount++;
                        // SingleOperation 无 GrantEvents 批次：1=Sys+Turn+Run, 2=ModelReq, 3=Declare+Asst, 4=Prepared, 5=Authorized, 6=TxA
                        if (postCommitCount == 6)
                        {
                            cts.Cancel();
                            throw new OperationCanceledException(cts.Token);
                        }
                    }
                });

            var run = await host.SubmitTurnAsync("Cancel right after TxA.", cts.Token);

            Assert.That(seTool.ExecuteCount, Is.EqualTo(0), "F6: Tool must not execute when cancelled after TxA before dispatch.");
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(writer!.IsHealthy, Is.True, "F6: CancelledAfterCommit must not poison the writer.");

            var snap = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.False);
            Assert.That(snap.CanDispatchSideEffects, Is.True);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.KnownNotStarted));
        }

        // 三阶段取消（CancelledDuringExecution）：TxA 事务执行中收到取消异常 -> 结果不确定，毒化写入器且绝不派发副作用
        {
            using var ws       = new R2BTestWorkspace("r3b-cancel-during-txa");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var seTool = new ScriptedTool("write_cancel_mid", "filesystem.write", "write cancel mid",
                                          targetPathPrefix : Path.Combine(ws.RootPath, "cancel-mid"));
            var tools = new ToolRegistry([seTool]);
            var model = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("write_cancel_mid", "{}", "c_cancel_mid"));

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
            using var cts = new CancellationTokenSource();
            var batchNum = 0;

            SessionContentStoreWriter? writer = null;
            using var host = new ChatSessionHost(
                workDir,
                TestModel,
                CreateOptions(6),
                model,
                tools,
                "You are a test assistant.",
                permissions : permissions,
                approver : approver,
                sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
                {
                    BeforeCommitFaultHook = (_, _) =>
                    {
                        batchNum++;
                        // 1=Sys+Turn+Run, 2=Declare+Asst, 3=Prepared, 4=Authorized, 5=TxA
                        if (batchNum == 5)
                            cts.Cancel();
                    }
                });

            var run = await host.SubmitTurnAsync("Cancel during TxA execution.", cts.Token);

            Assert.That(seTool.ExecuteCount, Is.EqualTo(0),
                        "CancelledDuringExecution at TxA must never dispatch the side-effect tool.");
            Assert.That(writer!.IsHealthy, Is.False,
                        "CancelledDuringExecution has uncertain outcome and must poison the writer.");
            Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.ExecutionRecords, Is.Null,
                        "Unconfirmed TxA must not advance SessionRun.ExecutionRecords.");
        }

        // F7: 工具执行中中断（ExecutionIncomplete）-> 外部执行 1 次 -> TxB（CancellationToken.None）保守落盘 UnknownResult
        {
            using var ws       = new R2BTestWorkspace("r3b-f7-in-exec");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            using var cts = new CancellationTokenSource();
            var seTool = new ScriptedTool("write_f7", "filesystem.write", "write f7",
                                          targetPathPrefix : Path.Combine(ws.RootPath, "f7"),
                                          execute : (_, _) =>
                                          {
                                              cts.Cancel();
                                              return Task.FromResult(new ToolResult
                                              {
                                                  Succeeded           = false,
                                                  ExecutionIncomplete = true,
                                                  Content             = "interrupted mid-write"
                                              });
                                          });
            var tools = new ToolRegistry([seTool]);
            var model = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("write_f7", "{}", "c_f7"));

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));

            using var host = new ChatSessionHost(
                workDir,
                TestModel,
                CreateOptions(6),
                model,
                tools,
                "You are a test assistant.",
                permissions : permissions,
                approver : approver,
                sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid));

            var run = await host.SubmitTurnAsync("Interrupt during execution.", cts.Token);

            Assert.That(seTool.ExecuteCount, Is.EqualTo(1));
            Assert.That(host.InspectionPending, Is.True);
            var snap = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(snap.RequiresInspection, Is.True);
            Assert.That(snap.CanDispatchSideEffects, Is.False);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }
    }

    [Test]
    public async Task FaultCutpoints_F8_To_F13_TxBFailure_LostTxBResponse_AbnormalExitRecovery_AndAckFailure()
    {
        // F8/F9: 工具已返回但 TxB 提交前失败 -> 执行 1 次、同轮后续停止、UI 不发布未确认结果、重开保持 TxA UnknownResult
        {
            using var ws       = new R2BTestWorkspace("r3b-f8-f9-txb-fail");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var tool1 = new ScriptedTool("w1", "filesystem.write", "w1", targetPathPrefix : Path.Combine(ws.RootPath, "f9-1"));
            var tool2 = new ScriptedTool("w2", "filesystem.write", "w2", targetPathPrefix : Path.Combine(ws.RootPath, "f9-2"));
            var tools = new ToolRegistry([tool1, tool2]);
            var model = new FakeChatClient();
            model.Enqueue(
            [
                ToolCallDelta(0, "c_f9_1", "w1", "{}"),
                ToolCallDelta(1, "c_f9_2", "w2", "{}"),
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
            ]);

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
            var sink     = new TestHostEventSink();
            var batchNum = 0;

            string sessionId;
            using (var host = new ChatSessionHost(
                       workDir,
                       TestModel,
                       CreateOptions(6),
                       model,
                       tools,
                       "You are a test assistant.",
                       permissions : permissions,
                       approver : approver,
                       events : sink,
                       sessionWriterFactory : sid => new SessionContentStoreWriter(store, sid)
                       {
                           BeforeCommitFaultHook = (_, _) =>
                           {
                               batchNum++;
                               // SingleOperation 无 GrantEvents 批次：1=Sys+Turn+Run, 2=ModelReq, 3=Declare(2)+Asst, 4=Prep1, 5=Prep2, 6=Auth1, 7=Auth2, 8=TxA1, 9=TxB1
                               if (batchNum == 9)
                                   throw new IOException("F9: simulated TxB pre-commit disk failure.");
                           }
                       }))
            {
                sessionId = host.Session.Id;
                var run = await host.SubmitTurnAsync("F9 TxB failure.", CancellationToken.None);
                Assert.That(tool1.ExecuteCount, Is.EqualTo(1));
                Assert.That(tool2.ExecuteCount, Is.EqualTo(0), "F9: Second tool in round must not run after TxB failure.");
                Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
                var toolHistoryFor1 = sink.Events.Where(e => e.Kind == HostEventKind.HistoryItemCompleted)
                                          .Select(e => TestAssert.TypeOf<SessionHistoryItem>(e.Payload))
                                          .Where(h => h.Kind == SessionHistoryKind.Tool && h.CallId == "c_f9_1")
                                          .ToList();
                Assert.That(toolHistoryFor1, Is.Empty, "F9: Failed TxB must not publish unconfirmed UI history.");
            }

            // 重开核对：c_f9_1 保持 TxA 的 UnknownResult + 阻断，绝不重放。
            var reopenedSnap = await store.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(reopenedSnap.RequiresInspection, Is.True);
            Assert.That(reopenedSnap.CanDispatchSideEffects, Is.False);
            Assert.That(reopenedSnap.ToolCalls.Single(t => t.CallId == "c_f9_1").Outcome,
                        Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }

        // F10: TxB 已落盘但响应丢失 -> 毒化停写、UI 不发布、重开按 CommitId 只读核对出真实 ConfirmedResult
        {
            using var ws       = new R2BTestWorkspace("r3b-f10-txb-lost");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var tool1 = new ScriptedTool("w10", "filesystem.write", "w10", targetPathPrefix : Path.Combine(ws.RootPath, "f10"));
            var tools = new ToolRegistry([tool1]);
            var model = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("w10", "{}", "c_f10"));

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
            var sink     = new TestHostEventSink();
            var postNum  = 0;
            string? lostTxBCommitId = null;
            string  sessionId;
            SessionContentStoreWriter? writer = null;

            using (var host = new ChatSessionHost(
                       workDir,
                       TestModel,
                       CreateOptions(6),
                       model,
                       tools,
                       "You are a test assistant.",
                       permissions : permissions,
                       approver : approver,
                       events : sink,
                       sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
                       {
                           AfterCommitUncertainHook = () =>
                           {
                               postNum++;
                               // SingleOperation 无 GrantEvents 批次：1=Sys+Turn+Run, 2=ModelReq, 3=Declare+Asst, 4=Prep, 5=Auth, 6=TxA, 7=TxB
                               if (postNum == 7)
                               {
                                   lostTxBCommitId = writer!.LastSubmittedCommitId;
                                   throw new IOException("F10: simulated lost response after TxB commit.");
                               }
                           }
                       }))
            {
                sessionId = host.Session.Id;
                var run = await host.SubmitTurnAsync("F10 lost TxB response.", CancellationToken.None);
                Assert.That(tool1.ExecuteCount, Is.EqualTo(1));
                Assert.That(writer!.IsHealthy, Is.False);
                Assert.That(run.Result?.Status, Is.EqualTo(AgentStatus.Failed));
            }

            // 重开独立 store 按 CommitId 核对磁盘真实终态（F10）并执行 F11/F12 悬空 Run 显式恢复。
            await using var reopenedStore = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
            Assert.That(lostTxBCommitId, Is.Not.Null);
            var receipt = await reopenedStore.FindCommitByIdAsync(sessionId, lostTxBCommitId!, CancellationToken.None);
            Assert.That(receipt, Is.Not.Null, "F10: Reopen CommitId reconciliation must prove TxB landed on disk.");

            var snapBeforeRecover = await reopenedStore.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snapBeforeRecover.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.ConfirmedResult));
            Assert.That(snapBeforeRecover.ActiveRunId, Is.Not.Null,
                        "F12: Crashed/poisoned run without FinishRun stays active with Status=null (never fabricated).");
            Assert.That(snapBeforeRecover.Runs.Single().Status, Is.Null);

            using var reopenedWriter = await SessionContentStoreWriter.OpenExistingAsync(reopenedStore, sessionId);
            await reopenedWriter.RecoverDanglingRunAsync(
                snapBeforeRecover.ActiveRunId!,
                snapBeforeRecover.CompleteProtocolBoundary,
                "recover dangling run after simulated process crash",
                CancellationToken.None);

            var snapAfterRecover = await reopenedStore.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);
            Assert.That(snapAfterRecover.ActiveRunId, Is.Null);
            Assert.That(snapAfterRecover.Runs.Single().IsDetachedByRecovery, Is.True);
            Assert.That(snapAfterRecover.Runs.Single().Status, Is.Null,
                        "F12: Recovery detaches dangling run without fabricating terminal status.");
        }

        // F13: 检查确认提交前失败 -> 仍阻断；重试确认成功 -> 解除阻断且保留历史 UnknownResult
        {
            using var ws       = new R2BTestWorkspace("r3b-f13-ack-fail");
            var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
            var       workDir  = Path.Combine(ws.RootPath, "workspace");
            Directory.CreateDirectory(workDir);

            var db = new SessionContentDatabase(storeDir);
            await db.CreateNewAsync(CancellationToken.None);
            await using var store = new SessionContentIncrementalStore(db);

            var incompleteTool = new ScriptedTool("w13", "filesystem.write", "w13",
                                                  targetPathPrefix : Path.Combine(ws.RootPath, "f13"),
                                                  execute : (_, _) => Task.FromResult(new ToolResult
                                                  {
                                                      Succeeded           = false,
                                                      ExecutionIncomplete = true,
                                                      Content             = "incomplete"
                                                  }));
            var tools = new ToolRegistry([incompleteTool]);
            var model = new FakeChatClient();
            model.Enqueue(FakeChatClient.ToolCall("w13", "{}", "c_f13"));

            var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approver = new ScriptedApprovalProvider(_ => ApprovalResolution.Granted(GrantScope.SingleOperation));
            SessionContentStoreWriter? writer = null;

            using var host = new ChatSessionHost(
                workDir,
                TestModel,
                CreateOptions(6),
                model,
                tools,
                "You are a test assistant.",
                permissions : permissions,
                approver : approver,
                sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid));

            await host.SubmitTurnAsync("Leave unknown result for F13.", CancellationToken.None);
            Assert.That(host.InspectionPending, Is.True);

            writer!.BeforeCommitFaultHook = (_, _) => throw new IOException("F13: simulated ack commit failure.");
            Assert.That(
                async () => await host.AcknowledgeInspectionAsync(CancellationToken.None),
                Throws.TypeOf<InvalidOperationException>());
            Assert.That(host.InspectionPending, Is.True, "F13: Failed ack must retain inspection block.");

            var snapStillBlocked = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(snapStillBlocked.RequiresInspection, Is.True);

            writer.BeforeCommitFaultHook = null;
            await host.AcknowledgeInspectionAsync(CancellationToken.None);
            Assert.That(host.InspectionPending, Is.False);
            var snapUnblocked = await store.ReadSessionSnapshotAsync(host.Session.Id, CancellationToken.None);
            Assert.That(snapUnblocked.RequiresInspection, Is.False);
            Assert.That(snapUnblocked.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }
    }

    private static async Task AssertPreDispatchCutpointAsync(
        string cutpoint,
        bool   cancelOnPrepare            = false,
        bool   cancelOnApprove            = false,
        bool   denyApproval               = false,
        bool   failTxABeforeCommit        = false,
        bool   loseTxAResponseAfterCommit = false)
    {
        using var ws       = new R2BTestWorkspace($"r3b-{cutpoint.ToLowerInvariant()}");
        var       storeDir = Path.Combine(ws.RootPath, "isolated-store");
        var       workDir  = Path.Combine(ws.RootPath, "workspace");
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None);
        await using var store = new SessionContentIncrementalStore(db);

        using var cts = new CancellationTokenSource();
        var seTool = new ScriptedTool("w_pre", "filesystem.write", $"write {cutpoint}",
                                      targetPathPrefix : Path.Combine(ws.RootPath, cutpoint));
        var tools = new ToolRegistry([seTool]);
        var model = new FakeChatClient();
        model.Enqueue(FakeChatClient.ToolCall("w_pre", "{}", $"c_{cutpoint}"));
        if (denyApproval) model.Enqueue(FakeChatClient.Text("Denied cleanly."));

        var permissions = new PermissionEngine(workDir, resourcePolicy : new TestResourcePolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ScriptedApprovalProvider(_ =>
        {
            if (denyApproval) return ApprovalResolution.Denied($"denied at {cutpoint}");
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        });

        var batchAttempt  = 0;
        var postCommit    = 0;
        var committedNum  = 0;
        string? lostCommitId = null;
        SessionContentStoreWriter? writer = null;
        string sessionId;

        using (var host = new ChatSessionHost(
                   workDir,
                   TestModel,
                   CreateOptions(6),
                   model,
                   tools,
                   "You are a test assistant.",
                   permissions : permissions,
                   approver : approver,
                   sessionWriterFactory : sid => writer = new SessionContentStoreWriter(store, sid)
                   {
                       BatchCommittedObserver = (cancelOnPrepare || cancelOnApprove)
                           ? _ =>
                           {
                               committedNum++;
                               // 1=Sys+Turn+Run, 2=ModelReq, 3=Declare+Asst, 4=Prepared, 5=Authorized
                               if (cancelOnPrepare && committedNum == 4) cts.Cancel();
                               if (cancelOnApprove && committedNum == 5) cts.Cancel();
                           }
                           : null,
                       BeforeCommitFaultHook = failTxABeforeCommit
                           ? (_, _) =>
                           {
                               batchAttempt++;
                               // SingleOperation 无 GrantEvents 批次：1=Sys+Turn+Run, 2=ModelReq, 3=Declare+Asst, 4=Prep, 5=Auth, 6=TxA
                               if (batchAttempt == 6) throw new IOException("F4: simulated TxA pre-commit failure.");
                           }
                           : null,
                       AfterCommitUncertainHook = loseTxAResponseAfterCommit
                           ? () =>
                           {
                               postCommit++;
                               if (postCommit == 6)
                               {
                                   lostCommitId = writer!.LastSubmittedCommitId;
                                   throw new IOException("F5: simulated lost response after TxA commit.");
                               }
                           }
                           : null
                   }))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync($"Cutpoint {cutpoint}.", cts.Token);

            Assert.That(seTool.ExecuteCount, Is.EqualTo(0), $"{cutpoint}: External tool must never execute.");

            if (failTxABeforeCommit || loseTxAResponseAfterCommit)
                Assert.That(run.ExecutionRecords, Is.Null,
                            $"{cutpoint}: Unconfirmed TxA must not advance SessionRun.ExecutionRecords.");
        }

        await using var reopenedStore = new SessionContentIncrementalStore(new SessionContentDatabase(storeDir));
        var snap = await reopenedStore.ReadSessionSnapshotAsync(sessionId, CancellationToken.None);

        // 核对 F1/F2 确实到达并持久化了目标前置阶段（Prepared / Authorized）且未进入 TxA。
        if (cancelOnPrepare || cancelOnApprove)
        {
            await using var conn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None);
            using var evCmd = conn.CreateCommand();
            evCmd.CommandText = "SELECT event_kind FROM tool_call_event WHERE session_id = $sid ORDER BY commit_position ASC, event_index ASC;";
            evCmd.Parameters.AddWithValue("$sid", sessionId);
            var kinds = new List<string>();
            using var reader = evCmd.ExecuteReader();
            while (reader.Read()) kinds.Add(reader.GetString(0));

            Assert.That(kinds, Does.Contain("Prepared"), $"{cutpoint}: Must have persisted Prepared phase.");
            Assert.That(kinds, Does.Not.Contain("ExecutionIntentCommitted"), $"{cutpoint}: Must not reach TxA.");
            if (cancelOnPrepare)
                Assert.That(kinds, Does.Not.Contain("Authorized"), "F1: Must stop before Authorized phase.");
            if (cancelOnApprove)
                Assert.That(kinds, Does.Contain("Authorized"), "F2: Must have persisted Authorized phase before cancellation.");
        }

        if (loseTxAResponseAfterCommit)
        {
            Assert.That(writer!.IsHealthy, Is.False);
            Assert.That(lostCommitId, Is.Not.Null);
            var found = await reopenedStore.FindCommitByIdAsync(sessionId, lostCommitId!, CancellationToken.None);
            Assert.That(found, Is.Not.Null, "F5: Reopen CommitId check must find committed TxA.");
            Assert.That(snap.RequiresInspection, Is.True);
            Assert.That(snap.CanDispatchSideEffects, Is.False);
            Assert.That(snap.ToolCalls.Single().Outcome, Is.EqualTo(SessionContentToolOutcome.UnknownResult));
        }
        else
        {
            Assert.That(snap.RequiresInspection, Is.False, $"{cutpoint}: Must not leave inspection block.");
            Assert.That(snap.CanDispatchSideEffects, Is.True);
            if (failTxABeforeCommit)
                Assert.That(snap.ToolCalls.Single().HasDurableIntent, Is.False);
        }
    }

    private static ChatStreamEvent ToolCallDelta(int index, string id, string name, string args) => new()
    {
        Kind                   = ChatStreamEventKind.ToolCallDelta,
        ToolCallIndex          = index,
        ToolCallId             = id,
        ToolCallFunctionName   = name,
        ToolCallArgumentsDelta = args
    };

    private static int QueryControlEventCount(Microsoft.Data.Sqlite.SqliteConnection conn, string sessionId, string kind)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM session_control_event WHERE session_id = $sid AND event_kind = $kind;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$kind", kind);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static List<string> QueryControlEventPayloads(
        Microsoft.Data.Sqlite.SqliteConnection conn, string sessionId, string kind)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload_json FROM session_control_event WHERE session_id = $sid AND event_kind = $kind;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.Parameters.AddWithValue("$kind", kind);
        using var reader = cmd.ExecuteReader();
        var list = new List<string>();
        while (reader.Read()) list.Add(reader.GetString(0));
        return list;
    }

    private sealed class ScriptedApprovalProvider(Func<ApprovalRequest, ApprovalResolution> resolve) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(resolve(request));
    }

    private sealed class ScriptedTool(
        string                                                  name,
        string                                                  capability,
        string                                                  summary,
        string?                                                 targetPathPrefix = null,
        Action?                                                 onPrepare        = null,
        Func<ToolPreparation, CancellationToken, Task<ToolResult>>? execute      = null) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = summary,
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call)
        {
            onPrepare?.Invoke();
            return new ToolPreparation
            {
                ToolName    = Definition.Name,
                CallId      = call.Id,
                Arguments   = new JsonObject(),
                Capability  = capability,
                Summary     = $"{summary}({call.Id})",
                TargetPaths = targetPathPrefix is null ? [] : [$"{targetPathPrefix}-{call.Id}.txt"]
            };
        }

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            if (execute is not null) return execute(preparation, cancellationToken);
            return Task.FromResult(new ToolResult
            {
                Succeeded = true,
                Content   = $"{Definition.Name} ok #{ExecuteCount}"
            });
        }
    }
}
