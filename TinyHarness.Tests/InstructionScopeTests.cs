using TinyHarness.Tests.SessionStorage.R6;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

public class InstructionScopeTests
{
    [Test]
    public async Task CoverageDerivationPreservesThePrivateShellPlanAndFreezesScopeInput()
    {
        using var dir = new TestTempDir();
        var shell = new ShellTool(dir.Workspace);
        var prepared = shell.Prepare(new ChatToolCall("shell1", "shell",
                                                      """{"executable":"tools/runner.exe","arguments":[],"workingDirectory":"."}"""));
        Assert.That(prepared.InstructionScopes.Select(scope => scope.Kind),
                    Is.EqualTo([InstructionScopeKind.Directory, InstructionScopeKind.File]));
        var snapshot =
            await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null, prepared.InstructionScopes,
                                                                        CancellationToken.None);
        var covered = prepared.WithInstructionCoverage(new InstructionCoverage(dir.Root, snapshot));
        Assert.That(covered.ExecutionPlan, Is.SameAs(prepared.ExecutionPlan));
        Assert.That(covered.SessionConstraint, Is.EqualTo(prepared.SessionConstraint));
        Assert.That(covered.SessionGrantConstraint, Is.EqualTo(prepared.SessionGrantConstraint));
        Assert.That(covered.Arguments.ToJsonString(), Is.EqualTo(prepared.Arguments.ToJsonString()));
        Assert.That(prepared.Coverage, Is.Null);
    }

    [Test]
    public async Task RecursiveListingDoesNotActivateDescendantRulesButFileReadsStillRequireThem()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "ROOT_RULE");
        for (var index = 0; index < 3; index++)
            dir.WriteFile($"artifacts/copy{index}/AGENTS.md", new string('x', 16_000));
        dir.WriteBytes("artifacts/invalid/AGENTS.md", [0xFF]);
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("list_files", """{"path":"artifacts","recursive":true,"maxDepth":2}"""));
        client.Enqueue(FakeChatClient.Text("listed"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"artifacts/invalid/data.txt"}""", "read"));
        var loader = new ProjectInstructionLoader(dir.Workspace);
        using var host = Host(dir, client, [new ListFilesTool(dir.Workspace), new ReadFileTool(dir.Workspace)], loader);
        var listed = await host.SubmitTurnAsync("list names", CancellationToken.None);
        Assert.That(listed.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(listed.Result.ToolExecutions, Is.EqualTo(1));
        Assert.That(client.RequestLog[1].Messages.Last(message => message.Role == ChatRole.Tool).Content,
                    Does.Contain("artifacts/copy0/AGENTS.md"));
        Assert.That(client.RequestLog[1].Messages[1].Content, Does.Not.Contain("Source: artifacts/"));
        var read = await host.SubmitTurnAsync("read content", CancellationToken.None);
        Assert.That(read.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(read.Result.ToolExecutions, Is.Zero);
        Assert.That(read.Result.Error, Does.Contain("UTF-8"));
    }

    [Test]
    public async Task BroadSearchDoesNotActivateOversizeSkillRulesOrBlockOtherCalls()
    {
        using var dir = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync();
        dir.WriteFile("AGENTS.md", "ROOT_RULE");
        for (var index = 0; index < 3; index++)
            dir.WriteFile($"artifacts/copy{index}/AGENTS.md", new string('x', 80_000));
        dir.WriteBytes(".agents/skills/react-best-practices/AGENTS.md",
                       new byte[ProjectInstructionLimits.MaxDocumentBytes + 1]);
        dir.WriteFile("artifacts/copy0/data.txt", "needle");
        dir.WriteFile("untouched.txt", "old\n");
        var client = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "write",
                ToolCallFunctionName = "apply_patch",
                ToolCallArgumentsDelta = new JsonObject
                {
                    ["patch"] = "--- a/untouched.txt\n+++ b/untouched.txt\n@@ -1 +1 @@\n-old\n+changed\n"
                }.ToJsonString()
            },
            new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "broad",
                ToolCallFunctionName   = "search_text",
                ToolCallArgumentsDelta = """{"path":".","pattern":"needle"}"""
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.Text("found"));
        var loader = new ProjectInstructionLoader(dir.Workspace);
        using var host =
            new ChatSessionHost(dir.Root,
                                new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                         ChatApiKind.ChatCompletions),
                                new AgentOptions
                                { Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
                                client,
                                new ToolRegistry([
                                    new ApplyPatchTool(dir.Workspace), new SearchTextTool(dir.Workspace)
                                ]), "system",
                                new PermissionEngine(dir.Root, resourcePolicy : new TestResourcePolicy(dir.Root)),
                                V3TestSessionStore.AllowAllApprover,
                                sessionWriterFactory: id => store.CreateWriter(id),
                                instructionLoader: loader);
        var run = await host.SubmitTurnAsync("search", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed), run.Result.Error ?? run.Result.PersistenceWarning);
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(2));
        Assert.That(run.Result.ToolCalls!.All(call => call.State == ToolCallExecutionState.ConfirmedResult),
                    Is.True);
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "untouched.txt")), Is.EqualTo("changed\n"));
        Assert.That(client.RequestLog.Count, Is.EqualTo(2));
        Assert.That(client.RequestLog[1].Messages.Last(message => message.Role == ChatRole.Tool).Content,
                    Does.Contain("artifacts/copy0/data.txt:1: needle"));
        Assert.That(client.RequestLog[1].Messages[1].Content, Does.Not.Contain("Source: artifacts/"));
        var restored = await store.ReadAsync(host.Session.Id, CancellationToken.None);
        Assert.That(restored!.Conversation!.ProjectInstructionRecords.Last().Snapshot.ProbedDirectories,
                    Is.EqualTo(["."]));
    }

    [Test]
    public async Task SiblingFileReadsRetainDiscoveredScopedRulesWithoutRedundantDeferral()
    {
        using var dir = new TestTempDir();
        using var store = await V3TestSessionStore.CreateAsync();
        dir.WriteFile("AGENTS.md", "ROOT_RULE");
        dir.WriteFile("a/AGENTS.md", "A_LOCAL_RULE");
        dir.WriteFile("b/AGENTS.md", "B_LOCAL_RULE");
        dir.WriteFile("a/file.txt", "first");
        dir.WriteFile("b/file.txt", "second");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"a/file.txt"}""", "a_old"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"a/file.txt"}""", "a_new"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"b/file.txt"}""", "b_old"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"b/file.txt"}""", "b_new"));
        client.Enqueue(FakeChatClient.ToolCall("read_file", """{"path":"a/file.txt"}""", "a_again"));
        client.Enqueue(FakeChatClient.Text("done"));
        using var host =
            new ChatSessionHost(dir.Root,
                                new SessionModelIdentity("test-model", "https://example.invalid/v1",
                                                         ChatApiKind.ChatCompletions),
                                new AgentOptions
                                { Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
                                client,
                                new ToolRegistry([new ReadFileTool(dir.Workspace)]), "system",
                                sessionWriterFactory: id => store.CreateWriter(id),
                                instructionLoader: new ProjectInstructionLoader(dir.Workspace));
        var run = await host.SubmitTurnAsync("read both files", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(3));
        Assert.That(client.Requests, Is.EqualTo(6));
        Assert.That(client.RequestLog[1].Messages[1].Content, Does.Contain("A_LOCAL_RULE"));
        Assert.That(client.RequestLog[3].Messages[1].Content,
                    Does.Contain("Scope: a").And.Contain("A_LOCAL_RULE")
                        .And.Contain("Scope: b").And.Contain("B_LOCAL_RULE"));
        var stored = await store.ReadAsync(host.Session.Id, CancellationToken.None);
        var restored = SessionResume.Restore(stored!, dir.Root, "system");
        Assert.That(restored.Context.ProjectInstructions!.Documents.Select(document => document.ScopeDirectory),
                    Is.EqualTo([".", "a", "b"]));
    }

    [Test]
    public async Task RecursiveSearchDoesNotActivateDeepRulesButExplicitFileSearchDoes()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "ROOT_RULE");
        dir.WriteFile("nested/deep/AGENTS.md", "LOCAL_RULE");
        dir.WriteFile("nested/deep/data.txt", "needle");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("search_text", 2, "old", """{"pattern":"needle"}"""));
        client.Enqueue(FakeChatClient.Text("found"));
        client.Enqueue(FakeChatClient.ToolCall("search_text", """{"path":"nested/deep/data.txt","pattern":"needle"}""",
                                               "explicit-old"));
        client.Enqueue(FakeChatClient.ToolCall("search_text", """{"path":"nested/deep/data.txt","pattern":"needle"}""",
                                               "explicit-new"));
        client.Enqueue(FakeChatClient.Text("done"));
        var loader = new ProjectInstructionLoader(dir.Workspace);
        using var host = Host(dir, client, [new SearchTextTool(dir.Workspace)], loader);
        var run = await host.SubmitTurnAsync("search", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(2));
        Assert.That(run.Result.ToolCalls!.All(call => call.State == ToolCallExecutionState.ConfirmedResult),
                    Is.True);
        Assert.That(client.RequestLog[0].Messages.Any(message => message.Content.Contains("LOCAL_RULE")), Is.False);
        Assert.That(client.RequestLog[1].Messages[1].Content, Does.Not.Contain("LOCAL_RULE"));
        Assert.That(client.RequestLog[1].Messages.Last(message => message.Role == ChatRole.Tool).Content,
                    Does.Contain("nested/deep/data.txt:1: needle"));
        var explicitRun = await host.SubmitTurnAsync("search that file", CancellationToken.None);
        Assert.That(explicitRun.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(explicitRun.Result.ToolExecutions, Is.EqualTo(1));
        Assert.That(explicitRun.Result.ToolCalls!.First().State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(client.RequestLog[3].Messages[1].Content, Does.Contain("LOCAL_RULE"));
    }

    [Test]
    public async Task SearchCanVisitNewDescendantsWithoutActivatingTheirRules()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("existing.txt", "needle");
        var tool = new SearchTextTool(dir.Workspace);
        var prepared = tool.Prepare(new ChatToolCall("search", "search_text", """{"pattern":"needle"}"""));
        var snapshot =
            await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null, prepared.InstructionScopes,
                                                                        CancellationToken.None);
        var covered = prepared.WithInstructionCoverage(new InstructionCoverage(dir.Root, snapshot));
        dir.WriteBytes("new/deep/AGENTS.md", [0xFF]);
        dir.WriteFile("new/deep/data.txt", "needle");
        var result = await tool.ExecuteAsync(covered, CancellationToken.None);
        Assert.That(result.Succeeded, Is.True);
        Assert.That(result.Content, Does.Contain("new/deep/data.txt:1: needle"));
        Assert.That(snapshot.ProbedDirectories, Is.EqualTo(["."]));
    }

    [Test]
    public async Task UncoveredPatchDirectoryIsRejectedWithoutCreatingIt()
    {
        using var dir = new TestTempDir();
        var tool = new ApplyPatchTool(dir.Workspace);
        var patch = "--- /dev/null\n+++ b/new/file.txt\n@@ -0,0 +1,1 @@\n+new\n";
        var prepared =
            tool.Prepare(new ChatToolCall("patch", "apply_patch", new JsonObject { ["patch"] = patch }.ToJsonString()));
        var root = await new ProjectInstructionLoader(dir.Workspace).LoadAsync(null, [], CancellationToken.None);
        var result = await tool.ExecuteAsync(prepared.WithInstructionCoverage(new InstructionCoverage(dir.Root, root)),
                                             CancellationToken.None);
        Assert.That(result.Succeeded, Is.False);
        Assert.That(result.Content, Does.Contain("not covered"));
        Assert.That(Directory.Exists(Path.Combine(dir.Root, "new")), Is.False);
    }

    [Test]
    public async Task ApprovalRuleChangeStopsFurtherOldApprovalPromptsAndOldPatchExecution()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "INITIAL_RULE");
        // Level2 流程：目标指向工作区外，使审批真实发生（基线内写入已自动放行）。
        var outsideFile = Path.Combine(Path.GetDirectoryName(dir.Root)!, "approval-rule-outside.txt");
        File.WriteAllText(outsideFile, "old\n");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("write_outside", 2, "old",
                                                new JsonObject { ["target"] = outsideFile }.ToJsonString()));
        client.Enqueue(FakeChatClient.Text("reconsidered"));
        var approver = new ChangeRuleApprover(() => dir.WriteFile("AGENTS.md", "UPDATED_RULE"));
        var loader = new ProjectInstructionLoader(dir.Workspace);
        using var host = Host(dir, client, [new OutsideWriteTool()], loader, approver);
        var run = await host.SubmitTurnAsync("change file", CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
            Assert.That(approver.Prompts, Is.EqualTo(1));
            Assert.That(File.ReadAllText(outsideFile), Is.EqualTo("old\n"));
            Assert.That(client.RequestLog[1].Messages[1].Content, Does.Contain("UPDATED_RULE"));
        });
    }

    /// <summary>
    ///     <para>Level2 写工具：能力为 filesystem.write，目标取自参数 target，可指向工作区外。</para>
    ///     <para>A Level2 write tool: capability filesystem.write with the target argument, which may sit outside.</para>
    /// </summary>
    private sealed class OutsideWriteTool : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name = "write_outside", Description = "test", Parameters = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call)
        {
            var target = JsonNode.Parse(call.ArgumentsJson)!["target"]!.GetValue<string>();
            return new ToolPreparation
            {
                ToolName    = Definition.Name,
                CallId      = call.Id,
                Arguments   = new JsonObject { ["target"] = target },
                Capability  = "filesystem.write",
                Summary     = $"write {target}",
                TargetPaths = [target]
            };
        }

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.FromResult(new ToolResult { Succeeded = true, Content = "written" });
    }

    [Test]
    public async Task PatchChangingAgentsDefersTheRestOfItsRoundAndKeepsTheConfirmedPatch()
    {
        using var dir = new TestTempDir();
        dir.WriteFile("AGENTS.md", "old rule\n");
        dir.WriteFile("file.txt", "old\n");
        var client = new FakeChatClient();
        var arguments = new[]
        {
            new JsonObject { ["patch"] = "--- a/AGENTS.md\n+++ b/AGENTS.md\n@@ -1 +1 @@\n-old rule\n+new rule\n" }
               .ToJsonString(),
            new JsonObject { ["patch"] = "--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n" }.ToJsonString()
        };
        client.Enqueue(ToolCalls("apply_patch", arguments, "self"));
        client.Enqueue(FakeChatClient.Text("done"));
        var loader = new ProjectInstructionLoader(dir.Workspace);
        using var host = Host(dir, client, [new ApplyPatchTool(dir.Workspace)], loader, new ChangeRuleApprover(null));
        var run = await host.SubmitTurnAsync("change rules then file", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
        Assert.That(run.Result.ToolCalls!.Select(call => call.State), Is.EqualTo([
            ToolCallExecutionState.ConfirmedResult, ToolCallExecutionState.KnownNotStarted
        ]));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "file.txt")), Is.EqualTo("old\n"));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(dir.Root, "AGENTS.md")), Is.EqualTo("new rule\n"));
        Assert.That(client.RequestLog[1].Messages[1].Content, Does.Contain("new rule"));
    }

    private static ChatSessionHost Host(TestTempDir dir, FakeChatClient client, IReadOnlyList<ITool> tools,
                                        ProjectInstructionLoader loader, IApprovalProvider? approver = null) =>
        new(dir.Root, new SessionModelIdentity("test-model", "https://example.invalid/v1", ChatApiKind.ChatCompletions),
            new AgentOptions { Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30 },
            client, new ToolRegistry(tools), "system", new PermissionEngine(dir.Root, resourcePolicy : new TestResourcePolicy(dir.Root)), approver,
            instructionLoader: loader);

    private static IReadOnlyList<ChatStreamEvent>
        ToolCalls(string name, IReadOnlyList<string> arguments, string prefix) =>
        arguments.Select((argument, index) => new ChatStreamEvent
        {
            Kind = ChatStreamEventKind.ToolCallDelta,
            ToolCallIndex = index,
            ToolCallId = prefix + index,
            ToolCallFunctionName = name,
            ToolCallArgumentsDelta = argument
        }).Append(new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }).ToArray();

    private sealed class ChangeRuleApprover(Action? change) : IApprovalProvider
    {
        public int Prompts { get; private set; }

        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            if (++Prompts == 1) change?.Invoke();
            return Task.FromResult(ApprovalResolution.Granted(GrantScope.Turn));
        }
    }
}
