using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Tests.SessionStorage.R6;

namespace TinyHarness.Tests;

public class ProjectInstructionBoundaryTests
{
    private static readonly SessionModelIdentity Model = new("test-model", "https://example.invalid/v1",
                                                             ChatApiKind.ChatCompletions);

    [Test]
    public async Task SecondInstructionChangeAfterDeferral_FailsWithoutExecutingOldCalls()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("fake", "{}", "old_1"));
        client.Enqueue(FakeChatClient.ToolCall("fake", "{}", "old_2"));

        var tool = new FakeTool("fake");
        var boundary = new SequencedInstructionBoundary(
                                                        [
                                                            new InstructionBoundaryCheck(InstructionBoundaryStatus
                                                               .Updated, null, "revision-2", null),
                                                            new InstructionBoundaryCheck(InstructionBoundaryStatus
                                                               .Unchanged, null, null, null)
                                                        ],
                                                        [
                                                            new InstructionBoundaryCheck(InstructionBoundaryStatus
                                                               .Updated, null, "revision-3", null)
                                                        ]);
        var approver = new ScriptedApprover();
        approver.Enqueue(ApprovalResolution.Granted(GrantScope.SingleOperation));
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(),
                                 new PermissionEngine(".", resourcePolicy :
                                                      new TestResourcePolicy(Path.GetFullPath("."))),
                                 approver, null, null, null, null, boundary);

        var result = await loop.RunAsync("sys", "inspect nested scope", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Error, Does.Contain("changed again"));
        Assert.That(client.Requests, Is.EqualTo(2));
        Assert.That(tool.ExecuteCount, Is.EqualTo(0));
        Assert.That(approver.Prompts, Is.EqualTo(1));
        Assert.That(result.ToolCalls!.Select(record => record.State),
                    Is.EqualTo([
                        ToolCallExecutionState.KnownNotStarted, ToolCallExecutionState.KnownNotStarted
                    ]));
        Assert.That(result.ToolCalls![0].InvocationId, Is.Not.EqualTo(result.ToolCalls[1].InvocationId));
        Assert.That(boundary.ApplyCalls, Is.EqualTo(1));
        Assert.That(loop.History.Count(message => message.Role == ChatRole.Tool), Is.EqualTo(2));
        Assert.That(loop.History.Where(message => message.Role == ChatRole.Tool)
                        .All(message => message.Content.Contains("project instructions changed")), Is.True);
        Assert.DoesNotThrow(() => ChatHistoryInvariants.EnsureCompleteToolGroups(loop.History));
    }

    [Test]
    public async Task InstructionChangeDuringDispatch_KeepsConfirmedResultAndDefersLaterCalls()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("fake", 2, "round"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tool = new FakeTool("fake");
        var boundary =
            new SequencedInstructionBoundary([
                                                 new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null,
                                                                              null, null)
                                             ],
                                             [
                                                 new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null,
                                                                              null, null),
                                                 new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null,
                                                                              null, null),
                                                 new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null,
                                                                              "revision-2", null)
                                             ]);
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(), null, null, null, null, null, null,
                                 boundary);

        var result = await loop.RunAsync("sys", "run two calls", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(client.Requests, Is.EqualTo(2));
        Assert.That(boundary.ApplyCalls, Is.EqualTo(1));
        Assert.That(result.ToolCalls![0].State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(result.ToolCalls[1].State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(loop.History.Count(message => message.Role == ChatRole.Tool), Is.EqualTo(2));
    }

    [Test]
    public async Task InstructionLoadFailure_FailsWholeToolRoundWithoutExecution()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("fake", 2, "round"));

        var tool = new FakeTool("fake");
        var boundary = new SequencedInstructionBoundary([
            new InstructionBoundaryCheck(InstructionBoundaryStatus.Failed, "instruction probe failed", null, null)
        ], []);
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(), null, null, null, null, null, null,
                                 boundary);

        var result = await loop.RunAsync("sys", "run", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Error, Is.EqualTo("instruction probe failed"));
        Assert.That(tool.ExecuteCount, Is.EqualTo(0));
        Assert.That(result.ToolCalls!.Select(record => record.State),
                    Is.EqualTo([
                        ToolCallExecutionState.KnownNotStarted, ToolCallExecutionState.KnownNotStarted
                    ]));
        Assert.That(loop.History.Count(message => message.Role == ChatRole.Tool), Is.EqualTo(2));
    }

    [Test]
    public void ClearTemporaryAllows_PreservesDenialsAndInspectionBlock()
    {
        var preparation = new ToolPreparation
        {
            ToolName   = "apply_patch",
            CallId     = "call_1",
            Arguments  = [],
            Capability = "filesystem.write",
            Summary    = "write"
        };
        var engine = new PermissionEngine(".", resourcePolicy : new TestResourcePolicy(Path.GetFullPath(".")));
        engine.Grants.Add(GrantScope.SingleOperation, preparation);
        Assert.That(engine.Evaluate(preparation).Decision, Is.EqualTo(PermissionDecision.Allow));
        engine.RevokeGrants();
        Assert.That(engine.Evaluate(preparation).Decision, Is.EqualTo(PermissionDecision.Ask));

        engine.Grants.Add(GrantScope.Turn, preparation);
        Assert.That(engine.Evaluate(preparation).Decision, Is.EqualTo(PermissionDecision.Allow));
        engine.RecordDenial(preparation);
        engine.SetNonReadOnlyBlock("inspection pending");

        engine.RevokeGrants();

        Assert.That(engine.Evaluate(preparation).Decision, Is.EqualTo(PermissionDecision.Deny));
        Assert.That(engine.NonReadOnlyBlockReason, Is.EqualTo("inspection pending"));
    }

    [Test]
    public async Task HostRefreshContinuesFromCurrentSnapshotAcrossTurns()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "ROOT_FIRST_RULE");
        dir.WriteFile("nested/AGENTS.md", "LOCAL_RULE_KEEP");
        var loader  = new ProjectInstructionLoader(dir.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("scoped", "{}", "discover_local"));
        client.Enqueue(FakeChatClient.Text("local rules loaded"));
        client.Enqueue(FakeChatClient.Text("next turn"));
        var tool = new ScopedInstructionTool(Path.Combine(dir.Root, "nested"));
        using var host = new ChatSessionHost(dir.Root, Model, Options(), client, new ToolRegistry([tool]),
                                             "sys", instructionLoader : loader, initialInstructions : initial);

        await host.SubmitTurnAsync("inspect local scope", CancellationToken.None);
        dir.WriteFile("AGENTS.md", "ROOT_SECOND_RULE");
        await host.SubmitTurnAsync("continue", CancellationToken.None);

        Assert.That(client.Requests, Is.EqualTo(3));
        Assert.That(client.RequestLog[0].Messages.Any(message => message.Content.Contains("ROOT_FIRST_RULE")),
                    Is.True);
        Assert.That(client.RequestLog[1].Messages.Any(message => message.Content.Contains("LOCAL_RULE_KEEP")),
                    Is.True);
        var nextView = client.RequestLog[2].Messages;
        Assert.That(nextView.Any(message => message.Content.Contains("ROOT_SECOND_RULE")), Is.True);
        Assert.That(nextView.Any(message => message.Content.Contains("LOCAL_RULE_KEEP")), Is.True);
        Assert.That(nextView.Any(message => message.Content.Contains("ROOT_FIRST_RULE")), Is.False);
    }

    [Test]
    public async Task SameRevisionScopeDiscovery_CommitsScopesOnlyWithoutEventOrGrantReset()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        // Level2 写目标：受保护元数据（.git/nested）内的写入需要审批，同时保持指令作用域在工作区内。
        var nested = Directory.CreateDirectory(Path.Combine(workspace.Root, ".git", "nested"));

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("scoped", "{}"));
        client.Enqueue(FakeChatClient.ToolCall("scoped", "{}", "call_2"));
        client.Enqueue(FakeChatClient.Text("done"));
        var tool     = new ScopedInstructionTool(nested.FullName, "filesystem.write");
        var approver = new ScriptedApprover();
        approver.Enqueue(ApprovalResolution.Granted(GrantScope.Turn));
        var events = new TestHostEventSink();
        using var host = new ChatSessionHost(workspace.Root, Model, Options(), client, new ToolRegistry([tool]),
                                             "sys",
                                             new PermissionEngine(workspace.Root,
                                                                  resourcePolicy :
                                                                  new TestResourcePolicy(workspace.Root)), approver,
                                             events,
                                             sessionWriterFactory : sessionId =>
                                                 store.CreateWriter(sessionId),
                                             instructionLoader : loader, initialInstructions : initial);

        var run = await host.SubmitTurnAsync("write twice", CancellationToken.None);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(2));
        Assert.That(approver.Prompts, Is.EqualTo(1));
        Assert.That(events.Events.Count(@event => @event.Kind == HostEventKind.ProjectInstructionsChanged),
                    Is.EqualTo(1));

        var restored = await store.ReadAsync(host.Session.Id, CancellationToken.None);
        TestAssert.NotNull(restored);
        var records = restored!.Conversation!.ProjectInstructionRecords;
        Assert.That(records.Select(record => record.Action),
                    Is.EqualTo(["rules-applied", "scopes-tracked"]));
        Assert.That(records[1].Revision, Is.EqualTo(records[0].Revision));
    }

    [Test]
    public async Task LoaderFailureCompletesOldToolGroupAsKnownNotStartedAndFailsRun()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        Directory.CreateDirectory(Path.Combine(workspace.Root, "nested"));
        await File.WriteAllBytesAsync(Path.Combine(workspace.Root, "nested", "AGENTS.md"),
                                      [0xFF, 0xFE, 0x00]);
        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("scoped", "{}", "invalid_local"));
        var    tool = new ScopedInstructionTool(Path.Combine(workspace.Root, "nested"));
        string sessionId;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, new ToolRegistry([tool]),
                                              "sys",
                                              sessionWriterFactory : sessionId =>
                                                  store.CreateWriter(sessionId),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            var run = await host.SubmitTurnAsync("inspect invalid local rules", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(run.Result.ToolCalls!.Single().NotStartedReason,
                        Does.Contain("not started").And.Contain("UTF-8"));
            Assert.That(host.InspectionPending, Is.False);
        }

        Assert.That(tool.ExecuteCount, Is.EqualTo(0));
        Assert.That(client.Requests, Is.EqualTo(1));
        var restored = await store.ReadAsync(sessionId, CancellationToken.None);
        TestAssert.NotNull(restored);
        var messages = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.Messages;
        var reason   = restored!.Turns.Single().Runs.Single().ToolCalls!.Single().NotStartedReason;
        Assert.That(reason, Does.Contain("not started").And.Contain("UTF-8"));
        var history =
            await store.ReadHistoryItemsAsync(sessionId);
        Assert.That(history.Single(item => item.Kind == "tool").NotStartedReason, Is.EqualTo(reason));
        Assert.That(messages.Count(message => message is { Role: ChatRole.Assistant, ToolCalls.Count: 1 }),
                    Is.EqualTo(1));
        Assert.That(messages.Single(message => message.Role == ChatRole.Tool).Content,
                    Does.Contain("project instructions").And.Contains("not started").Or
                        .Contains("could not be refreshed"));
        Assert.DoesNotThrow(() => ChatHistoryInvariants.EnsureCompleteToolGroups(messages));
    }

    [Test]
    public async Task InstructionChangeDuringExecutionCheckpoint_BlocksDispatchBeforeStart()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("fake", "{}", "checkpoint_round"));
        client.Enqueue(FakeChatClient.Text("done"));
        var tool        = new FakeTool("fake");
        var boundary    = new CheckpointAwareInstructionBoundary();
        var checkpoints = 0;
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(), null, null, null, null, null,
                                 (_, _) =>
                                 {
                                     checkpoints++;
                                     boundary.Changed = true;
                                     return Task.CompletedTask;
                                 }, boundary);

        var result = await loop.RunAsync("sys", "run", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(checkpoints, Is.EqualTo(1));
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Error, Does.Contain("revision-2"));
            Assert.That(tool.ExecuteCount, Is.Zero, "The old plan must not start after the checkpoint callback.");
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(boundary.DispatchChecks, Is.EqualTo(2), "The guard must be rechecked after the checkpoint.");
            Assert.That(boundary.ApplyCalls, Is.Zero, "A blocked dispatch must not commit the stale round.");
            Assert.That(result.Budget?.ToolExecutions, Is.Zero, "An unstarted call must not consume the tool budget.");
        });
    }

    [Test]
    public async Task InstructionChangeDuringToolStartDecision_BlocksDispatchBeforeStart()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("fake", "{}", "decision_round"));
        client.Enqueue(FakeChatClient.Text("done"));
        var tool     = new FakeTool("fake");
        var boundary = new ToolStartDecisionInstructionBoundary();
        var loop = new AgentLoop(client, new ToolRegistry([tool]), Options(), null, null, null, null, null, null,
                                 boundary);

        var result = await loop.RunAsync("sys", "run", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(boundary.ToolStartDecisions, Is.EqualTo(1));
            Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(result.Error, Does.Contain("revision-2"));
            Assert.That(tool.ExecuteCount, Is.Zero,
                        "The tool must not start after the decision callback changes the guard.");
            Assert.That(result.ToolExecutions, Is.Zero);
            Assert.That(result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(boundary.DispatchChecks, Is.EqualTo(2),
                        "The final guard must observe a change made during the tool-start decision write.");
            Assert.That(boundary.ApplyCalls, Is.Zero, "A blocked dispatch must not commit the stale round.");
            Assert.That(result.Budget?.ToolExecutions, Is.Zero, "An unstarted call must not consume the tool budget.");
        });
    }

    [Test]
    public async Task MultiToolRoundWithSubdirectoryAndSiblingDirectory_CompletesWithoutFalseFinalDispatchFailure()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE");
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        client.Enqueue(MultiToolRound(
                                      ("call_1", "list_files", """{"path":"packages"}"""),
                                      ("call_2", "read_file", """{"path":"packages/README.md"}"""),
                                      ("call_3", "read_file", """{"path":"docs/architecture.md"}""")));
        client.Enqueue(MultiToolRound(
                                      ("retry_1", "list_files", """{"path":"packages"}"""),
                                      ("retry_2", "read_file", """{"path":"packages/README.md"}"""),
                                      ("retry_3", "read_file", """{"path":"docs/architecture.md"}""")));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([
            new ListFilesTool(workspace.Workspace),
            new ReadFileTool(workspace.Workspace)
        ]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("inspect packages and docs", CancellationToken.None);
        }

        var restored = await store.ReadAsync(sessionId, CancellationToken.None);
        TestAssert.NotNull(restored);
        var messages = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.Messages;

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.Error, Is.Null);
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(3));
            Assert.That(client.Requests, Is.EqualTo(3));
            Assert.That(client.RequestLog[1].Messages.Any(message => message.Content.Contains("PACKAGES_RULE")),
                        Is.True);
            Assert.That(run.Result.ToolCalls!.Take(3).Select(call => call.State),
                        Is.All.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(run.Result.ToolCalls!.Skip(3).Select(call => call.State),
                        Is.All.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.DoesNotThrow(() => ChatHistoryInvariants.EnsureCompleteToolGroups(messages));
        });
    }

    [Test]
    public async Task MultiToolRoundWithRealDiskEditAtFinalDispatchCheckpoint_BlocksRemainingTool()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE");
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        client.Enqueue(MultiToolRound(
                                      ("call_1", "read_file", """{"path":"packages/README.md"}"""),
                                      ("call_2", "read_file", """{"path":"docs/architecture.md"}""")));
        client.Enqueue(MultiToolRound(
                                      ("retry_1", "read_file", """{"path":"packages/README.md"}"""),
                                      ("retry_2", "read_file", """{"path":"docs/architecture.md"}""")));

        var events = new ToolStartedEventSink(preparation =>
        {
            if (preparation.CallId == "retry_2")
                workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE_UPDATED");
        });
        var        tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              events : events,
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("inspect packages and docs", CancellationToken.None);
        }

        var restored = await store.ReadAsync(sessionId, CancellationToken.None);
        TestAssert.NotNull(restored);
        var messages = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.Messages;

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.Error, Does.Contain("after the dispatch checkpoint"));
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(2));
            Assert.That(run.Result.ToolCalls!.Select(call => call.State),
                        Is.EqualTo([
                            ToolCallExecutionState.KnownNotStarted,
                            ToolCallExecutionState.KnownNotStarted,
                            ToolCallExecutionState.ConfirmedResult,
                            ToolCallExecutionState.KnownNotStarted
                        ]));
            Assert.That(run.Result.ToolCalls![3].NotStartedReason,
                        Does.Contain("after the dispatch checkpoint"));
            Assert.DoesNotThrow(() => ChatHistoryInvariants.EnsureCompleteToolGroups(messages));
        });
    }

    [Test]
    public async Task MonorepoWorkflow_RetainsScopedRulesWithoutPingPongOrEmptyDirectoryAccumulation()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE");
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("packages/core/tools/src/pipeline.ts", "export const pipeline = 1;");
        workspace.WriteFile("docs/AGENTS.md", "DOCS_RULE");
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        // 1. 首次进入 packages：发现 packages/AGENTS.md（延期一次后执行）
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_2"));
        // 2. 回到根目录列举：不再卸载 packages/AGENTS.md，不延期直接执行
        client.Enqueue(FakeChatClient.ToolCall("list_files", """{"path":"."}""", "root_1"));
        // 3. 再次进入 packages 深层子目录：不延期直接执行
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/core/tools/src/pipeline.ts"}""", "pkg_3"));
        // 4. 首次进入 docs：发现 docs/AGENTS.md（延期一次后执行）
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_2"));
        // 5. 再次切回 packages：不延期直接执行
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_4"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([
            new ListFilesTool(workspace.Workspace),
            new ReadFileTool(workspace.Workspace)
        ]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model,
                                              new AgentOptions
                                              {
                                                  Model                     = "test-model",
                                                  MaxAgentSteps             = 20,
                                                  DefaultToolTimeoutSeconds = 30
                                              },
                                              client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("inspect monorepo", CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(5));
            Assert.That(client.Requests, Is.EqualTo(8));
            // 首次发现提示里明确携带新增规则来源，不误报为破坏性变更。
            Assert.That(client.RequestLog[1].Messages.Any(message =>
                                                              message.Role == ChatRole.Tool &&
                                                              message.Content.Contains("packages/AGENTS.md",
                                                                                       StringComparison.Ordinal)),
                        Is.True);
            Assert.That(client.RequestLog[5].Messages.Any(message =>
                                                              message.Role == ChatRole.Tool &&
                                                              message.Content.Contains("docs/AGENTS.md",
                                                                                       StringComparison.Ordinal)),
                        Is.True);
            // 最终规则同时保留 packages 与 docs 各自作用域，且不包含此前探测过的空子目录 packages/core/tools/src。
            Assert.That(finalSnapshot.Documents.Select(document => document.ScopeDirectory),
                        Is.EqualTo([".", "docs", "packages"]));
            Assert.That(finalSnapshot.ProbedDirectories,
                        Does.Not.Contain("packages/core/tools/src").And.Not.Contain("packages/core"));
        });
    }

    [Test]
    public async Task ConsecutiveScopeDiscoveriesWithoutExecution_SucceedWithinDiscoveryLimit()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE");
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("docs/AGENTS.md", "DOCS_RULE");
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        // 连续两次未执行工具即切换目录分别发现新规则：属于正常探索，不触发一次延期上限。
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        using var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                             sessionWriterFactory : id => store.CreateWriter(id),
                                             instructionLoader : loader, initialInstructions : initial);
        var run = await host.SubmitTurnAsync("explore packages then docs", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(4));
            Assert.That(run.Result.ToolCalls!.Select(call => call.State),
                        Is.EqualTo([
                            ToolCallExecutionState.KnownNotStarted,
                            ToolCallExecutionState.KnownNotStarted,
                            ToolCallExecutionState.ConfirmedResult
                        ]));
        });
    }

    [Test]
    public async Task ConsecutiveScopeDiscoveriesExceedingLimitWithoutExecution_StopsGracefully()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        var client = new FakeChatClient();
        for (var index = 0; index <= AgentLoop.MaxDiscoveryDeferralsSinceExecution; index++)
        {
            var dir = $"pkg_{index}";
            workspace.WriteFile($"{dir}/AGENTS.md", $"RULE_{index}");
            workspace.WriteFile($"{dir}/file.txt", $"data_{index}");
            client.Enqueue(FakeChatClient.ToolCall("read_file", $$"""{"path":"{{dir}}/file.txt"}""", $"call_{index}"));
        }

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var tools   = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        using var host = new ChatSessionHost(workspace.Root, Model,
                                             new AgentOptions
                                             {
                                                 Model                     = "test-model",
                                                 MaxAgentSteps             = 20,
                                                 DefaultToolTimeoutSeconds = 30
                                             },
                                             client, tools, "sys",
                                             sessionWriterFactory : id => store.CreateWriter(id),
                                             instructionLoader : loader, initialInstructions : initial);
        var run = await host.SubmitTurnAsync("keep switching scopes", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.Error, Does.Contain("kept discovering new scopes without executing any tool"));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
            Assert.That(client.Requests, Is.EqualTo(AgentLoop.MaxDiscoveryDeferralsSinceExecution + 1));
        });
    }

    [Test]
    public async Task AgentsFileCreatedInAlreadyProbedDirectory_IsTreatedAsDiskChangeAndEnforcesStrictLimit()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("sub/file.txt", "content");

        var loader = new ProjectInstructionLoader(workspace.Workspace);
        // 预先将 sub 记入已探测集合（当前无 sub/AGENTS.md）。
        var initial = await loader.LoadAsync(null, [new InstructionScope("sub/file.txt", InstructionScopeKind.File)],
                                             CancellationToken.None);
        var requestCount = 0;
        var client = new FakeChatClient
        {
            CancelMidStream = () =>
            {
                requestCount++;
                if (requestCount == 1) workspace.WriteFile("sub/AGENTS.md", "NEW_ON_DISK_V1");
                else if (requestCount == 2) workspace.WriteFile("sub/AGENTS.md", "NEW_ON_DISK_V2");
            }
        };
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"sub/file.txt"}""", "call_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"sub/file.txt"}""", "call_2"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        using var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                             sessionWriterFactory : id => store.CreateWriter(id),
                                             instructionLoader : loader, initialInstructions : initial);
        var run = await host.SubmitTurnAsync("read sub", CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.Error, Does.Contain("already deferred once"));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
            Assert.That(client.Requests, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task DeletedActiveAgentsFile_TriggersDiskChangeDeferralAndStopsTrackingRemovedDirectory()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_RULE");
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [new InstructionScope("packages/README.md", InstructionScopeKind.File)],
                                             CancellationToken.None);
        var deleted = false;
        var client = new FakeChatClient
        {
            CancelMidStream = () =>
            {
                if (deleted) return;
                deleted = true;
                File.Delete(Path.Combine(workspace.Root, "packages", "AGENTS.md"));
            }
        };
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "call_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "call_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("read docs after packages rule deleted", CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(3));
            Assert.That(finalSnapshot.Documents.Select(document => document.ScopeDirectory), Is.EqualTo(["."]));
            Assert.That(finalSnapshot.ProbedDirectories, Is.EqualTo([".", "docs"]));
        });
    }

    [Test]
    public async Task AccumulatedRulesExceedRenderBudget_CurrentTargetChainRemainsFullyVisible()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        var rootRule     = "ROOT_RULE_MARKER\n"     + new string('r', 5  * 1024);
        var packagesRule = "PACKAGES_RULE_MARKER\n" + new string('p', 20 * 1024);
        var docsRule     = "DOCS_RULE_MARKER\n"     + new string('d', 20 * 1024);
        workspace.WriteFile("AGENTS.md", rootRule);
        workspace.WriteFile("packages/AGENTS.md", packagesRule);
        workspace.WriteFile("packages/README.md", "package readme");
        workspace.WriteFile("docs/AGENTS.md", docsRule);
        workspace.WriteFile("docs/architecture.md", "architecture doc");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        // 先访问 packages（根 5 KiB + packages 20 KiB = 25 KiB），再访问 docs（根 5 KiB + docs 20 KiB = 25 KiB）。
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/README.md"}""", "pkg_2"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("read packages then docs", CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;
        var docsPrompt    = client.RequestLog[3].Messages[1].Content;

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(2));
            Assert.That(client.Requests, Is.EqualTo(5));
            // 渲染预算下优先保障当前 docs 祖先链（根 + docs 均完整可见），历史 packages 规则被有界淘汰。
            Assert.That(docsPrompt, Does.Contain("ROOT_RULE_MARKER").And.Contain("DOCS_RULE_MARKER"));
            Assert.That(docsPrompt, Does.Not.Contain("omitted docs/AGENTS.md").And.Not.Contain("omitted AGENTS.md"));
            Assert.That(finalSnapshot.Documents.Select(document => document.ScopeDirectory),
                        Is.EqualTo([".", "docs"]));
        });
    }

    [Test]
    public async Task Accumulated64Rules_Reading65thRuleDirectoryEvictsOldestWithoutScopeTooBroad()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "R");
        var initialScopes = new List<InstructionScope>();
        for (var index = 0; index < ProjectInstructionLimits.MaxDocuments - 1; index++)
        {
            var dir = $"p{index:D2}";
            workspace.WriteFile($"{dir}/AGENTS.md", $"R{index:D2}");
            workspace.WriteFile($"{dir}/f.txt", "ok");
            initialScopes.Add(new InstructionScope($"{dir}/f.txt", InstructionScopeKind.File));
        }

        workspace.WriteFile("p63/AGENTS.md", "NEW_65TH_RULE");
        workspace.WriteFile("p63/f.txt", "target65");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, initialScopes, CancellationToken.None);
        Assert.That(initial.Documents.Count, Is.EqualTo(ProjectInstructionLimits.MaxDocuments));

        // 显式为历史规则构造有序的最近使用时间，令 p00 最旧，验证 64 上限淘汰精确移除最旧条目。
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);
        var agedDocuments = initial.Documents
                                   .Select(document => document.ScopeDirectory == "."
                                               ? document with { LoadedUtc = baseTime }
                                               : document with
                                               {
                                                   LoadedUtc = baseTime.AddSeconds(int.Parse(document.ScopeDirectory[1..]))
                                               })
                                   .ToArray();
        initial = ProjectInstructionRenderer.Create(agedDocuments, initial.ProbedDirectories);

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"p63/f.txt"}""", "new_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"p63/f.txt"}""", "new_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("read 65th scoped file", CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;
        var refreshed     = await loader.LoadAsync(finalSnapshot, [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(3));
            Assert.That(finalSnapshot.Documents.Count, Is.EqualTo(ProjectInstructionLimits.MaxDocuments));
            Assert.That(finalSnapshot.Documents.Any(document => document.ScopeDirectory == "p63"), Is.True);
            Assert.That(finalSnapshot.Documents.Any(document => document.ScopeDirectory == "p00"), Is.False);
            Assert.That(finalSnapshot.ProbedDirectories, Does.Not.Contain("p00"));
            Assert.That(finalSnapshot.Documents.Any(document => document.ScopeDirectory == "p62"), Is.True);
            Assert.That(refreshed.Revision, Is.EqualTo(finalSnapshot.Revision));
            Assert.That(client.RequestLog[1].Messages[1].Content, Does.Contain("NEW_65TH_RULE"));
        });
    }

    [Test]
    public async Task NewDiscoveryMovingOldRuleToReadBudgetOmission_IsNotMisclassifiedAsDiskChange()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", new string('r', 1024));
        workspace.WriteFile("pkg_a/AGENTS.md", new string('a', 1020 * 1024));
        workspace.WriteFile("pkg_a/f.txt", "a");
        workspace.WriteFile("docs/AGENTS.md", new string('d', 5 * 1024));
        workspace.WriteFile("docs/f.txt", "d");

        var loader = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [new InstructionScope("pkg_a/f.txt", InstructionScopeKind.File)],
                                             CancellationToken.None);
        Assert.That(initial.Documents.Any(document => document.ScopeDirectory == "pkg_a"), Is.True);

        var requestCount = 0;
        var client = new FakeChatClient
        {
            CancelMidStream = () =>
            {
                requestCount++;
                // 在首次预算重排（请求 1）之后、工具尚未执行前制造一次真实磁盘编辑（请求 2）：
                // 若请求 1 已被误判为 DiskChanged，请求 2 会直接撞上 once 上限失败；正确归类为 ScopeDiscovery 时磁盘变更额度仍完整。
                if (requestCount == 2)
                    workspace.WriteFile("AGENTS.md", "EDITED_" + new string('r', 1017));
            }
        };
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/f.txt"}""", "d_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/f.txt"}""", "d_2"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/f.txt"}""", "d_3"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("discover docs under 1 MiB read budget then handle one real edit",
                                                   CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;
        var refreshed     = await loader.LoadAsync(finalSnapshot, [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(client.Requests, Is.EqualTo(4));
            Assert.That(finalSnapshot.Documents.Select(document => document.ScopeDirectory),
                        Is.EqualTo([".", "docs"]));
            Assert.That(finalSnapshot.Documents[0].Content, Does.StartWith("EDITED_"));
            Assert.That(finalSnapshot.Omissions.Any(omission =>
                                                        omission.ScopeDirectory == "pkg_a" &&
                                                        omission.Reason == "total-byte-limit"),
                        Is.True);
            Assert.That(refreshed.Revision, Is.EqualTo(finalSnapshot.Revision));
        });
    }

    [Test]
    public async Task NestedHistoricalRuleEviction_DoesNotReloadEvictedAncestorOnBeforeModelRefresh()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE\n" + new string('r', 5 * 1024));
        workspace.WriteFile("packages/AGENTS.md", "PACKAGES_ANCESTOR\n" + new string('p', 20 * 1024));
        workspace.WriteFile("packages/core/AGENTS.md", "CORE_CHILD\n" + new string('c', 2 * 1024));
        workspace.WriteFile("packages/core/file.ts", "export const x = 1;");
        workspace.WriteFile("docs/AGENTS.md", "DOCS_RULE\n" + new string('d', 20 * 1024));
        workspace.WriteFile("docs/architecture.md", "arch");

        var loader  = new ProjectInstructionLoader(workspace.Workspace);
        var initial = await loader.LoadAsync(null, [], CancellationToken.None);
        var client  = new FakeChatClient();
        // 先读取嵌套的 packages/core，使 packages 与 packages/core 均进入历史集合；再读取 docs。
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/core/file.ts"}""", "core_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"packages/core/file.ts"}""", "core_2"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("read nested core then docs", CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;
        var refreshed     = await loader.LoadAsync(finalSnapshot, [], CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(2));
            Assert.That(client.Requests, Is.EqualTo(5));
            // packages 因渲染预算被淘汰时，其子目录 packages/core 也不得单独残留进 ProbedDirectories。
            Assert.That(finalSnapshot.Documents.Select(document => document.ScopeDirectory), Is.EqualTo([".", "docs"]));
            Assert.That(finalSnapshot.ProbedDirectories, Does.Not.Contain("packages").And.Not.Contain("packages/core"));
            Assert.That(refreshed.Revision, Is.EqualTo(finalSnapshot.Revision));
        });
    }

    [Test]
    public async Task HistoricalOmissionDoesNotTruncateCurrentTargetBody()
    {
        using var workspace = new TestTempDir();
        using var store     = await V3TestSessionStore.CreateAsync();
        workspace.WriteFile("AGENTS.md", "ROOT_RULE");
        workspace.WriteFile("big/AGENTS.md", new string('b', ProjectInstructionLimits.MaxDocumentBytes + 128));
        workspace.WriteFile("big/file.txt", "big");
        workspace.WriteFile("docs/AGENTS.md", "DOCS_PREFIX\n" + new string('d', 40 * 1024));
        workspace.WriteFile("docs/architecture.md", "arch");

        var loader = new ProjectInstructionLoader(workspace.Workspace);
        var docsOnly = await loader.LoadAsync(null, [new InstructionScope("docs/architecture.md", InstructionScopeKind.File)],
                                              CancellationToken.None);
        var baselineDocsLength = ProjectInstructionRenderer.MeasureRenderedLengths(docsOnly.Documents, docsOnly.Omissions)["docs/AGENTS.md"];

        var initial = await loader.LoadAsync(null, [new InstructionScope("big/file.txt", InstructionScopeKind.File)],
                                             CancellationToken.None);
        Assert.That(initial.Omissions.Any(omission => omission.ScopeDirectory == "big"), Is.True);

        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_1"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"docs/architecture.md"}""", "docs_2"));
        client.Enqueue(FakeChatClient.Text("done"));

        var tools = new ToolRegistry([new ReadFileTool(workspace.Workspace)]);
        string     sessionId;
        SessionRun run;
        using (var host = new ChatSessionHost(workspace.Root, Model, Options(), client, tools, "sys",
                                              sessionWriterFactory : id => store.CreateWriter(id),
                                              instructionLoader : loader, initialInstructions : initial))
        {
            sessionId = host.Session.Id;
            run       = await host.SubmitTurnAsync("read docs with historical source-limit omission",
                                                   CancellationToken.None);
        }

        var restored      = await store.ReadAsync(sessionId, CancellationToken.None);
        var finalSnapshot = SessionResume.Restore(restored!, workspace.Root, Model, "sys").Context.ProjectInstructions!;
        var actualDocsLength = ProjectInstructionRenderer.MeasureRenderedLengths(finalSnapshot.Documents, finalSnapshot.Omissions)["docs/AGENTS.md"];

        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), $"error={run.Result.Error}");
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            Assert.That(actualDocsLength, Is.EqualTo(baselineDocsLength));
            Assert.That(finalSnapshot.Omissions, Is.Empty);
            Assert.That(finalSnapshot.ProbedDirectories, Does.Not.Contain("big"));
        });
    }

    private static IReadOnlyList<ChatStreamEvent> MultiToolRound(
        params (string Id, string Name, string ArgumentsJson)[] calls)
    {
        var events = new List<ChatStreamEvent>(calls.Length + 1);
        for (var index = 0; index < calls.Length; index++)
            events.Add(new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = index,
                ToolCallId             = calls[index].Id,
                ToolCallFunctionName   = calls[index].Name,
                ToolCallArgumentsDelta = calls[index].ArgumentsJson
            });

        events.Add(new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" });
        return events;
    }

    private sealed class ToolStartedEventSink(Action<ToolPreparation> onToolStarted) : IHostEventSink
    {
        public ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            if (@event is { Kind: HostEventKind.ToolStarted, Payload: ToolPreparation preparation })
                onToolStarted(preparation);
            return ValueTask.CompletedTask;
        }
    }

    private static AgentOptions Options() => new()
    {
        Model                     = "test-model",
        MaxAgentSteps             = 10,
        DefaultToolTimeoutSeconds = 30
    };

    private sealed class ScriptedApprover : IApprovalProvider
    {
        private readonly Queue<ApprovalResolution> _actions = new();
        public           int                       Prompts { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            Prompts++;
            return Task.FromResult(_actions.Dequeue());
        }

        public void Enqueue(ApprovalResolution action) => _actions.Enqueue(action);
    }

    // B6R 后所有工具 preparation 恒携带策略身份（与生产文件工具同一身份源），否则批准授权的
    // grant-event 审计会因缺 policyIdentityRevision 拒落盘。
    private sealed class ScopedInstructionTool(string scopeDirectory, string capability = "filesystem.read") : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = "scoped",
            Description = "Scoped test tool",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName          = Definition.Name,
            CallId            = call.Id,
            Arguments         = [],
            Capability        = capability,
            ExecutionPolicy   = WorkspaceFileToolPolicy.Identity(scopeDirectory),
            Summary           = "scoped tool",
            TargetPaths       = [scopeDirectory],
            InstructionScopes = [new InstructionScope(scopeDirectory, InstructionScopeKind.Directory)]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return Task.FromResult(new ToolResult { Succeeded = true, Content = "scoped ok" });
        }
    }

    private sealed class CheckpointAwareInstructionBoundary : IAgentInstructionBoundary
    {
        public bool Changed        { get; set; }
        public int  ApplyCalls     { get; private set; }
        public int  DispatchChecks { get; private set; }

        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(Unchanged());

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            DispatchChecks++;
            return Task.FromResult(DispatchChecks == 1 || !Changed
                                       ? Unchanged()
                                       : new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null,
                                                                      "revision-2", null));
        }

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            return Task.FromResult<ProjectInstructionsChanged?>(null);
        }

        private static InstructionBoundaryCheck Unchanged() =>
            new(InstructionBoundaryStatus.Unchanged, null, null, null);
    }

    [Test]
    public async Task CancelDuringRecheckBeforeDispatchAfterFirstTool_PairsRemainingCallsAndPreservesFirstToolResult()
    {
        using var dir       = new TestTempDir();
        using var cts       = new CancellationTokenSource();
        var       firstPath = dir.WriteFile("first.txt", "before\n");
        var       editTool  = new EditFileTool(dir.Workspace);
        var       laterTool = new FakeTool("later");
        var       editArgs  = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "edit_1",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = editArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "later_2",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.Text("continued with complete tool history"));

        var boundary = new CancelOnSecondDispatchRecheckBoundary(cts, firstPath);
        var loop = new AgentLoop(client, new ToolRegistry([editTool, laterTool]), Options(),
                                 null, null, null, null, null, null, boundary);

        var cancelled = await loop.RunTurnAsync("sys", "edit then later", cts.Token);

        Assert.That(cancelled.Status, Is.EqualTo(AgentStatus.Cancelled));
        Assert.That(cancelled.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                    Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(cancelled.ToolCalls!.Single(call => call.CallId == "later_2").State,
                    Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));
        Assert.That(laterTool.ExecuteCount, Is.Zero);
        Assert.That(ChatHistoryInvariants.LastCompleteBoundary(loop.History), Is.EqualTo(loop.History.Count));
        Assert.That(loop.History.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_1" }).Content,
                    Does.Contain("Edited first.txt"));
        Assert.That(loop.History.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_2" }).Content,
                    Does.Contain("cancelled before this call started"));

        // 紧接着续聊：第一条已提交编辑与第二条未启动结果都在发给模型的上下文中，未被尾部回退抹除。
        var followUp = await loop.RunTurnAsync("sys", "continue", CancellationToken.None);
        Assert.That(followUp.Status, Is.EqualTo(AgentStatus.Completed));
        var nextMessages = client.RequestLog[1].Messages;
        Assert.That(nextMessages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_1" }).Content,
                    Does.Contain("Edited first.txt"));
        Assert.That(nextMessages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_2" }).Content,
                    Does.Contain("cancelled before this call started"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CancelDuringCheckToolRoundPreflight_RecordsKnownNotStartedWithoutTriggeringInspection(bool legacy)
    {
        using var workspace = new TestTempDir();
        using var directory = legacy ? null : await V3TestSessionStore.CreateAsync();
        using var journal   = legacy ? new TestTempDir() : null;
        using var cts       = new CancellationTokenSource();
        workspace.WriteFile("first.txt", "before\n");
        var editTool = new EditFileTool(workspace.Workspace);
        var editArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("edit_file", editArgs, "edit_1"));

        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspace.Root, Model);
        var context = new TinyHarness.Core.Services.Context.ConversationContext(Options().Context);
        if (!legacy)
            session.RecordModelSelection(new SessionModelSelection
            {
                Revision                = 1,
                PreviousRevision        = 0,
                SelectedUtc             = DateTimeOffset.UtcNow,
                ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
                ProjectionVersion       = SessionModelSelection.CurrentProjectionVersion,
                Model                   = Model,
                Context                 = Options().Context,
                MessageBoundary         = 0
            });
        var turn    = new SessionTurn(Guid.NewGuid().ToString("N"), "edit during preflight");
        var run     = new SessionRun(Guid.NewGuid().ToString("N"), session.Id, turn.Id);
        turn.AddRun(run);
        session.AddTurn(turn);

        string sessionId;
        using (ISessionStoreWriter writer = legacy
                   ? new SessionStoreWriter(journal!.Root, session.Id)
                   : directory!.CreateWriter(session.Id))
        {
            var recorder = writer.CreateRunRecorder(session.Id, turn.Id, run.Id,
                                                    token => writer.CommitAsync(session, context, token), null)!;
            var boundary = new CancelInCheckToolRoundBoundary(cts);
            var loop = new AgentLoop(client, new ToolRegistry([editTool]), Options(),
                                     null, null, recorder, null, context, null, boundary);

            var result = await loop.RunTurnAsync("sys", "edit during preflight", cts.Token);
            run.Finish(result);

            Assert.That(result.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(result.ToolExecutions, Is.Zero);
            var record = TestAssert.Single(result.ToolCalls!);
            Assert.That(record.CallId, Is.EqualTo("edit_1"));
            Assert.That(record.InvocationId, Is.EqualTo("call-00000001"));
            Assert.That(record.Capability, Is.EqualTo("filesystem.write"));
            Assert.That(record.SideEffects, Is.True);
            Assert.That(record.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));

            await writer.CommitAsync(session, context, CancellationToken.None);
            sessionId = session.Id;
        }

        // 旧日志将未配对的尾部交给 Restore 回退，保留该读者契约。
        if (legacy)
        {
            using var reopened = await SessionStoreWriter.OpenExistingAsync(journal!.Root, sessionId, null, default);
            var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, "sys");
            Assert.That(restored.NeedsInspection, Is.Null);
            Assert.That(restored.RewoundTail, Is.True);
            return;
        }

        // v3 在读快照时按完整协议边界截取。核对物理尾部仍在，模型视图仅含完整前缀。
        using var lease = await directory!.ResumeAsync(sessionId);
        var snapshot = await directory.ReadAsync(sessionId);
        await using var connection = await directory.OpenConnectionAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.protocol_index, p.role FROM protocol_message p
            JOIN session s ON s.session_id = p.session_id
            WHERE p.session_id = $id AND p.protocol_index >= s.complete_protocol_boundary
            """;
        command.Parameters.AddWithValue("$id", sessionId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetInt32(0), Is.EqualTo(snapshot.Conversation!.Messages.Count));
        Assert.That(reader.GetString(1), Is.EqualTo("assistant").IgnoreCase);
        Assert.That(await reader.ReadAsync(), Is.False);
        var resumed = SessionResume.Restore(snapshot, workspace.Root, Model, "sys");
        Assert.That(resumed.NeedsInspection, Is.Null);
        Assert.That(resumed.Context.Messages.Select(message => message.Role),
                    Is.EqualTo(new[] { ChatRole.System, ChatRole.User }));
        Assert.That(resumed.Context.Messages[^1].Content, Is.EqualTo("edit during preflight"));
        directory.AssertNoLegacyArtifacts();
    }

    private sealed class CancelInCheckToolRoundBoundary(CancellationTokenSource cts) : IAgentInstructionBoundary
    {
        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null, null, null));
        }

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null, null, null));

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);
    }

    private sealed class CancelOnSecondDispatchRecheckBoundary(CancellationTokenSource cts, string firstPath)
        : IAgentInstructionBoundary
    {
        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null, null, null));

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            // 等第一个工具实际完成磁盘编辑后，在第二个工具的派发前复检处注入取消。
            if (File.ReadAllText(firstPath) == "after\n")
            {
                cts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return Task.FromResult(new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null, null, null));
        }

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);
    }

    // 模拟生产 Debug 诊断写入：工具启动决定的异步等待期间发生组合身份漂移。
    private sealed class ToolStartDecisionInstructionBoundary : IAgentInstructionBoundary
    {
        private bool _changed;

        public int ApplyCalls         { get; private set; }
        public int DispatchChecks     { get; private set; }
        public int ToolStartDecisions { get; private set; }

        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(Unchanged());

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            DispatchChecks++;
            return Task.FromResult(_changed
                                       ? new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null,
                                                                      "revision-2", null)
                                       : Unchanged());
        }

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            return Task.FromResult<ProjectInstructionsChanged?>(null);
        }

        public async Task RecordDecisionAsync(
            string phase, string decision, int? deferrals, int steps, int toolExecutions)
        {
            if (phase != "tool-start") return;
            ToolStartDecisions++;
            await Task.Yield();
            _changed = true;
        }

        private static InstructionBoundaryCheck Unchanged() =>
            new(InstructionBoundaryStatus.Unchanged, null, null, null);
    }

    private sealed class SequencedInstructionBoundary(
        IReadOnlyList<InstructionBoundaryCheck> roundChecks,
        IReadOnlyList<InstructionBoundaryCheck> dispatchChecks) : IAgentInstructionBoundary
    {
        private int _dispatchIndex;
        private int _roundIndex;

        public int ApplyCalls { get; private set; }

        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(roundChecks[_roundIndex++]);

        public Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(dispatchChecks[_dispatchIndex++]);

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken)
        {
            ApplyCalls++;
            return Task.FromResult<ProjectInstructionsChanged?>(null);
        }
    }
}
