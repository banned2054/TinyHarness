using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Tests;

/// <summary>
///     <para>验证真实会话日志写入故障下的副作用阻断、poison 与恢复边界。</para>
///     <para>Verifies side-effect blocking, writer poisoning, and recovery boundaries under real journal write faults.</para>
/// </summary>
public sealed class SessionJournalFaultTests
{
    private const string SystemPrompt = "You are a test harness inspecting a workspace.";

    private static readonly SessionModelIdentity Model = new("test-model", "https://example.invalid/v1",
                                                             ChatApiKind.ChatCompletions);

    private static readonly AgentOptions Options = new()
    {
        Model = "test-model", MaxAgentSteps = 10, DefaultToolTimeoutSeconds = 30
    };

    [Test]
    public async Task IntentBeforeWriteFailure_PreventsToolStart()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("write", "{}"));
        var                 tool       = new FakeTool("write");
        SessionStoreWriter? writer     = null;
        var                 faultCount = 0;
        using var host = NewHost(workspace.Root, directory.Root, client, [tool], id =>
        {
            writer = new SessionStoreWriter(directory.Root, id)
            {
                InjectWriteFault = (batch, phase) =>
                {
                    if (phase == "before-write" && HasExecutionIntent(batch))
                    {
                        faultCount++;
                        throw new IOException("injected execution-intent fault");
                    }
                }
            };
            return writer;
        });

        var run = await host.SubmitTurnAsync("write", CancellationToken.None);

        Assert.That(faultCount, Is.EqualTo(1));
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(host.PersistenceWarning, Does.Contain("injected execution-intent fault"));
        Assert.That(writer!.IsHealthy, Is.False);
    }

    [Test]
    public async Task ResultBeforeWriteFailure_PoisonsWriterAndBlocksSecondToolAfterRestart()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("write", 2, "call"));
        var                 tool       = new FakeTool("write");
        SessionStoreWriter? writer     = null;
        var                 faultCount = 0;
        var host = NewHost(workspace.Root, directory.Root, client, [tool], id =>
        {
            writer = new SessionStoreWriter(directory.Root, id)
            {
                InjectWriteFault = (batch, phase) =>
                {
                    if (phase == "before-write" && HasToolHistory(batch, "call_1"))
                    {
                        faultCount++;
                        throw new IOException("injected tool-result fault");
                    }
                }
            };
            return writer;
        });

        var run = await host.SubmitTurnAsync("write twice", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        Assert.That(faultCount, Is.EqualTo(1));
        Assert.That(writer!.IsHealthy, Is.False);
        Assert.That(host.InspectionPending, Is.True);
        var poisonError =
            await Assert.ThrowsAsync<SessionStoreException>(() => writer.AppendRecordsAsync([
                new SessionLogRecord(string.Empty, "audit", JsonSerializer.SerializeToElement(new { }))
            ], CancellationToken.None));
        Assert.That(poisonError!.Message, Does.Contain("poisoned"));

        var sessionId = host.Session.Id;
        host.Dispose();
        using var reopened = await SessionStoreWriter.OpenExistingAsync(directory.Root, sessionId, null,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Not.Null);
        Assert.That(reopened.LoadedSnapshot!.Turns.Single().Runs.Single().ToolCalls!
                            .Single(call => call.CallId == "call_1").State,
                    Is.EqualTo(nameof(ToolCallExecutionState.UnknownResult)));
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
    }

    [TestCase("after-line")]
    [TestCase("after-flush")]
    public async Task ResultConfirmationFault_DoesNotRetryAndLeavesValidSequence(string phase)
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("write", 2, "call"));
        var                 tool             = new FakeTool("write");
        SessionStoreWriter? writer           = null;
        var                 targetFaultCount = 0;
        using (var host = NewHost(workspace.Root, directory.Root, client, [tool], id =>
               {
                   writer = new SessionStoreWriter(directory.Root, id)
                   {
                       InjectWriteFault = (batch, writePhase) =>
                       {
                           if (writePhase != phase || !HasToolHistory(batch, "call_1")) return;
                           targetFaultCount++;
                           throw new IOException($"injected {phase} fault");
                       }
                   };
                   return writer;
               }))
        {
            var run = await host.SubmitTurnAsync("write twice", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(tool.ExecuteCount, Is.EqualTo(1));
            Assert.That(host.InspectionPending, Is.True);
        }

        Assert.That(targetFaultCount, Is.EqualTo(1));
        Assert.That(writer!.IsHealthy, Is.False);
        var sessionId            = writer.SessionId;
        var sequenceBeforeReopen = writer.CommitSequence;
        using var reopened = await SessionStoreWriter.OpenExistingAsync(directory.Root, sessionId, null,
                                                                        CancellationToken.None);
        Assert.That(reopened.CommitSequence, Is.InRange(sequenceBeforeReopen, sequenceBeforeReopen + 1));
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.Session.Turns.Single().Runs.Single().ExecutionRecords, Is.Not.Null);
        Assert.That(tool.ExecuteCount, Is.EqualTo(1));
        var resumedSequence = reopened.CommitSequence;
        await reopened.CommitAsync(restored.Session, restored.Context, CancellationToken.None);
        Assert.That(reopened.CommitSequence, Is.EqualTo(resumedSequence));
    }

    [Test]
    public async Task AcknowledgementSurvivesRestartAndNewUnknownResultInvalidatesIt()
    {
        using var workspace   = new TestTempDir();
        using var directory   = new TestTempDir();
        var       firstClient = new FakeChatClient();
        firstClient.Enqueue(FakeChatClient.ToolCall("slow-one", "{}", "call_one"));
        var    firstTool = BlockingTool("slow-one", out var firstStarted);
        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, firstClient, [firstTool]))
        {
            sessionId = host.Session.Id;
            await CancelDuringToolAsync(host, firstStarted);
            Assert.That(host.InspectionPending, Is.True);
            await host.AcknowledgeInspectionAsync(CancellationToken.None);
        }

        var resumedWriter = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                       CancellationToken.None, enableRunRecorder: true);
        var firstRestoration =
            SessionResume.Restore(resumedWriter.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(firstRestoration.NeedsInspection, Is.Null);

        var secondClient = new FakeChatClient();
        secondClient.Enqueue(FakeChatClient.ToolCall("slow-two", "{}", "call_two"));
        var secondTool = BlockingTool("slow-two", out var secondStarted);
        using (var resumedHost = new ChatSessionHost(firstRestoration.Session, firstRestoration.Context, Options,
                                                     secondClient, new ToolRegistry([secondTool]), SystemPrompt,
                                                     approver : new GrantOnceApprover(),
                                                     sessionWriter : resumedWriter))
        {
            // 旧会话恢复即迁移待确认（D9）：先确认迁移解除非只读阻断，再进入检查确认场景。
            await resumedHost.ConfirmPermissionMigrationAsync(SessionApprovalMode.HumanApproval);
            Assert.That(resumedHost.Session.PermissionMigrationPending, Is.False);
            await CancelDuringToolAsync(resumedHost, secondStarted);
            Assert.That(resumedHost.InspectionPending, Is.True);
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        Assert.That(reopened.LoadedSnapshot!.InspectionAcknowledgedUtc, Is.Null);
        var finalRestoration = SessionResume.Restore(reopened.LoadedSnapshot, workspace.Root, Model, SystemPrompt);
        Assert.That(finalRestoration.NeedsInspection, Is.Not.Null);
        Assert.That(firstTool.ExecuteCount, Is.EqualTo(1));
        Assert.That(secondTool.ExecuteCount, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DistinctInvocationsRestoreWithOriginalOrLegacyRedactedCallIds(bool legacyRedacted)
    {
        using var    workspace    = new TestTempDir();
        using var    directory    = new TestTempDir();
        const string firstCallId  = "known-secret-call-one";
        const string secondCallId = "known-secret-call-two";
        var          client       = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = firstCallId,
                ToolCallFunctionName = "work", ToolCallArgumentsDelta                   = "{}"
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = secondCallId,
                ToolCallFunctionName = "work", ToolCallArgumentsDelta                   = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.Text("done"));
        var tool = new FakeTool("work");
        var secrets = new Dictionary<string, string>
        {
            ["FIRST"]  = firstCallId,
            ["SECOND"] = secondCallId
        };
        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [tool], id =>
                                      new LegacyJsonlFixture(directory.Root, id, secrets, enableRunRecorder: true)))
        {
            var run = await host.SubmitTurnAsync("run two calls", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(tool.ExecuteCount, Is.EqualTo(2));
            sessionId = host.Session.Id;
        }

        if (legacyRedacted)
        {
            // 模拟旧 writer 已经脱敏的本地记录，协议消息保持原样；读取不能猜回旧 CallId。
            var path  = Path.Combine(directory.Root, sessionId + SessionLogFormat.LogFileSuffix);
            var lines = await File.ReadAllLinesAsync(path);
            for (var i = 0; i < lines.Length; i++)
            {
                var batch = System.Text.Json.Nodes.JsonNode.Parse(lines[i])!;
                foreach (var record in batch["records"]!.AsArray())
                {
                    var kind    = record!["kind"]!.GetValue<string>();
                    var payload = record["payload"]!;
                    if (kind == "history" && payload["callId"] is not null)
                        payload["callId"] = "[REDACTED]";
                    if (kind == "run" && payload["run"]!["toolCalls"] is System.Text.Json.Nodes.JsonArray calls)
                        foreach (var call in calls)
                            call!["callId"] = "[REDACTED]";
                }

                lines[i] = batch.ToJsonString();
            }

            await File.WriteAllLinesAsync(path, lines);
        }

        var page = await new SessionHistoryReader().ReadPageAsync(directory.Root, sessionId, 200, null,
                                                                  CancellationToken.None);
        var history = page.Items.Where(item => item.Kind == SessionHistoryKind.Tool).ToArray();
        Assert.That(history.Select(item => item.CallId),
                    Is.EqualTo(legacyRedacted ? new[] { "[REDACTED]", "[REDACTED]" } : [firstCallId, secondCallId]));
        Assert.That(history.Select(item => item.InvocationId), Is.EqualTo(["call-00000001", "call-00000002"]));
        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Select(call => call.InvocationId),
                    Is.EqualTo(["call-00000001", "call-00000002"]));
        Assert.That(restored.Context.Messages.SelectMany(message => message.ToolCalls ?? []).Select(call => call.Id),
                    Is.EqualTo([firstCallId, secondCallId]));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReusedRawCallIdAcrossRounds_KeepsAppearanceOrderIncludingPreparationFailure(
        bool firstPrepareFails)
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       client    = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall(firstPrepareFails ? "missing" : "work", "{}", "smoke_call"));
        client.Enqueue(FakeChatClient.ToolCall("work", "{}", "smoke_call"));
        client.Enqueue(FakeChatClient.Text("done"));
        client.Enqueue(FakeChatClient.ToolCall("work", "{}", "smoke_call"));
        client.Enqueue(FakeChatClient.Text("second run done"));
        var    tool = new FakeTool("work");
        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [tool]))
        {
            var first = await host.SubmitTurnAsync("two rounds", CancellationToken.None);
            Assert.That(first.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(first.Result.ToolCalls!.Select(call => call.InvocationId),
                        Is.EqualTo(["call-00000001", "call-00000002"]));
            var second = await host.SubmitTurnAsync("new run", CancellationToken.None);
            Assert.That(second.Result!.ToolCalls!.Single().InvocationId, Is.EqualTo("call-00000001"));
            sessionId = host.Session.Id;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(tool.ExecuteCount, Is.EqualTo(firstPrepareFails ? 2 : 3));
        Assert.That(restored.Context.Messages.SelectMany(message => message.ToolCalls ?? []).Select(call => call.Id),
                    Is.EqualTo(["smoke_call", "smoke_call", "smoke_call"]));
    }

    [Test]
    public async Task CancelBetweenPatchFiles_PreservesConfirmedProgressPairsLaterToolAndAllowsImmediateFollowUp()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        var       secondPath   = workspace.WriteFile("second.txt", "before\n");
        var patchTool = new ApplyPatchTool(workspace.Workspace)
        {
            WriteCompleted = _ => cancellation.Cancel()
        };
        var laterTool = new FakeTool("later");
        var patch = "--- a/first.txt\n+++ b/first.txt\n@@ -1 +1 @@\n-before\n+after\n" +
                    "--- a/second.txt\n+++ b/second.txt\n@@ -1 +1 @@\n-before\n+after\n";
        var arguments = new JsonObject { ["patch"] = patch }.ToJsonString();
        var client    = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "patch",
                ToolCallFunctionName = "apply_patch", ToolCallArgumentsDelta            = arguments
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "later",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.ToolCall("later", "{}", "call_followup"));
        client.Enqueue(FakeChatClient.Text("continued cleanly"));

        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [patchTool, laterTool]))
        {
            var run = await host.SubmitTurnAsync("patch files", cancellation.Token);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "patch").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));
            Assert.That(await File.ReadAllTextAsync(secondPath), Is.EqualTo("before\n"));
            Assert.That(laterTool.ExecuteCount, Is.Zero);

            // 立即在同一会话跟进新消息：无检查阻断、已确认进度与未启动配对结果完整传给模型。
            var followUp = await host.SubmitTurnAsync("continue from here", CancellationToken.None);
            Assert.That(followUp.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(followUp.Result.FinalMessage, Is.EqualTo("continued cleanly"));
            Assert.That(laterTool.ExecuteCount, Is.EqualTo(1));
            var followUpMessages = client.RequestLog[1].Messages;
            var patchMessage     = followUpMessages.Single(message => message is { Role: ChatRole.Tool, ToolCallId: "patch" });
            var laterMessage     = followUpMessages.Single(message => message is { Role: ChatRole.Tool, ToolCallId: "later" });
            Assert.That(patchMessage.Content, Does.Contain("succeeded=[first.txt]"));
            Assert.That(patchMessage.Content, Does.Contain("not_started=[second.txt]"));
            Assert.That(laterMessage.Content, Does.Contain("cancelled before this call started"));
            sessionId = host.Session.Id;
        }

        var page = await new SessionHistoryReader().ReadPageAsync(directory.Root, sessionId, 200, null,
                                                                  CancellationToken.None);
        var history = page.Items.Single(item => item is { Kind: SessionHistoryKind.Tool, ToolName: "apply_patch" });
        Assert.That(history.State, Is.EqualTo(nameof(ToolCallExecutionState.ConfirmedResult)));
        Assert.That(history.PatchChanges, Has.Count.EqualTo(1));
        Assert.That(history.PatchChanges![0].Path, Is.EqualTo("first.txt"));
        Assert.That(history.PatchChanges[0].State, Is.EqualTo(PatchChange.ConfirmedState));
        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
    }

    [Test]
    public async Task CancelRightAfterSingleFileCommit_PersistsConfirmedResultAndAllowsFollowUp()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        var patchTool = new ApplyPatchTool(workspace.Workspace)
        {
            WriteCompleted = _ => cancellation.Cancel()
        };
        var laterTool = new FakeTool("later");
        var patch     = "--- a/first.txt\n+++ b/first.txt\n@@ -1 +1 @@\n-before\n+after\n";
        var arguments = new JsonObject { ["patch"] = patch }.ToJsonString();
        var client    = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "patch",
                ToolCallFunctionName = "apply_patch", ToolCallArgumentsDelta            = arguments
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "later",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.Text("saw committed change"));

        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [patchTool, laterTool]))
        {
            var run = await host.SubmitTurnAsync("patch one file", cancellation.Token);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "patch").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(laterTool.ExecuteCount, Is.Zero);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));

            var followUp = await host.SubmitTurnAsync("what happened", CancellationToken.None);
            Assert.That(followUp.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            var patchMessage = client.RequestLog[1].Messages
                                     .Single(message => message is { Role: ChatRole.Tool, ToolCallId: "patch" });
            Assert.That(patchMessage.Content, Does.Contain("Applied patch to 1 file(s): first.txt"));
            sessionId = host.Session.Id;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
    }

    [Test]
    [NonParallelizable]
    public async Task CancelDuringTempCleanupFailure_RemainsUnknownAndBlocksInspection()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        string?   capturedTemp = null;
        var       editTool     = new EditFileTool(workspace.Workspace);
        var arguments = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("edit_file", arguments, "edit_1"));

        string sessionId;
        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cancellation.Cancel();
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            using var host = NewHost(workspace.Root, directory.Root, client, [editTool]);
            var run = await host.SubmitTurnAsync("edit file", cancellation.Token);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.ToolCalls!.Single().State, Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(host.InspectionPending, Is.True);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("before\n"));
            sessionId = host.Session.Id;
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting  = null;
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Not.Null);
    }

    [Test]
    [NonParallelizable]
    public async Task CancelBeforeReplaceWithCleanTempCleanup_PairsLaterToolAndAllowsImmediateFollowUp()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        var       editTool     = new EditFileTool(workspace.Workspace);
        var       laterTool    = new FakeTool("later");
        var arguments = new JsonObject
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
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = arguments
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "later",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);
        client.Enqueue(FakeChatClient.Text("ready to retry"));

        string sessionId;
        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cancellation.Cancel();
            using var host = NewHost(workspace.Root, directory.Root, client, [editTool, laterTool]);
            var run = await host.SubmitTurnAsync("edit file", cancellation.Token);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(laterTool.ExecuteCount, Is.Zero);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("before\n"));
            Assert.That(Directory.GetFiles(workspace.Root, ".tinyharness-write-*"), Is.Empty);

            var followUp = await host.SubmitTurnAsync("try again", CancellationToken.None);
            Assert.That(followUp.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            var editMessage = client.RequestLog[1].Messages
                                    .Single(message => message is { Role: ChatRole.Tool, ToolCallId: "edit_1" });
            var laterMessage = client.RequestLog[1].Messages
                                     .Single(message => message is { Role: ChatRole.Tool, ToolCallId: "later" });
            Assert.That(editMessage.Content, Does.Contain("no files were modified"));
            Assert.That(laterMessage.Content, Does.Contain("cancelled before this call started"));
            sessionId = host.Session.Id;
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = null;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
    }

    [Test]
    [NonParallelizable]
    public async Task CancelSecondToolWithTempCleanupFailureInThreeToolRound_PreservesFirstToolPairsThirdAndBlocksInspection()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        var       secondPath   = workspace.WriteFile("second.txt", "before\n");
        string?   capturedTemp = null;
        var       editTool     = new EditFileTool(workspace.Workspace);
        var       laterTool    = new FakeTool("later");
        var firstArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var secondArgs = new JsonObject
        {
            ["path"]        = "second.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "edit_1",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = firstArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "edit_2",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = secondArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 2, ToolCallId = "later_3",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);

        string sessionId;
        var    writeCount = 0;
        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ =>
            {
                writeCount++;
                if (writeCount == 2) cancellation.Cancel();
            };
            ApplyPatchTool.DeleteTempFileHookForTesting = temp =>
            {
                capturedTemp = temp;
                throw new IOException("injected cleanup failure");
            };

            using var host = NewHost(workspace.Root, directory.Root, client, [editTool, laterTool]);
            var run = await host.SubmitTurnAsync("edit two then later", cancellation.Token);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.PersistenceWarning, Is.Null);
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_2").State,
                        Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later_3").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(host.InspectionPending, Is.True);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(laterTool.ExecuteCount, Is.Zero);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));
            Assert.That(await File.ReadAllTextAsync(secondPath), Is.EqualTo("before\n"));
            sessionId = host.Session.Id;
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting  = null;
            ApplyPatchTool.DeleteTempFileHookForTesting = null;
            if (capturedTemp is not null && File.Exists(capturedTemp)) File.Delete(capturedTemp);
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Not.Null);
        Assert.That(restored.RewoundTail, Is.False);
        Assert.That(TinyHarness.Core.Services.Agent.ChatHistoryInvariants.LastCompleteBoundary(restored.Context.Messages),
                    Is.EqualTo(restored.Context.Messages.Count));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_1" }).Content,
                    Does.Contain("Edited first.txt"));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_2" }).Content,
                    Does.Contain("injected cleanup failure"));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_3" }).Content,
                    Does.Contain("cancelled before this call started"));
    }

    [Test]
    [NonParallelizable]
    public async Task CancelFirstToolWhenLaterToolWasPreviouslyDenied_PreservesDenialReasonWithoutDuplicatePersistence()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       firstPath    = workspace.WriteFile("first.txt", "before\n");
        var       editTool     = new EditFileTool(workspace.Workspace);
        var       laterTool    = new FakeTool("later");
        var editArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        // 第一回合先触发 later 被审批拒绝，写入拒绝记忆。
        client.Enqueue(FakeChatClient.ToolCall("later", "{}", "deny_first"));
        client.Enqueue(FakeChatClient.Text("noted denial"));
        // 第二回合：edit_file 允许并在替换前取消；同轮后面的 later 命中“Previously denied by the approver”。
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
        client.Enqueue(FakeChatClient.Text("followed up cleanly"));

        var permissions = new PermissionEngine(workspace.Root);
        var approver    = new SelectiveTestApprover(toolName => toolName == "edit_file");
        using var host = new ChatSessionHost(workspace.Root, Model, Options, client,
                                             new ToolRegistry([editTool, laterTool]), SystemPrompt,
                                             permissions, approver,
                                             sessionWriterFactory : id => new LegacyJsonlFixture(
                                                 directory.Root, id, enableRunRecorder: true));

        var firstTurn = await host.SubmitTurnAsync("try later first", CancellationToken.None);
        Assert.That(firstTurn.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(laterTool.ExecuteCount, Is.Zero);

        try
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = _ => cancellation.Cancel();
            var cancelledTurn = await host.SubmitTurnAsync("edit then later", cancellation.Token);
            Assert.That(cancelledTurn.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(cancelledTurn.Result.PersistenceWarning, Is.Null);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(cancelledTurn.Result.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(cancelledTurn.Result.ToolCalls!.Single(call => call.CallId == "later_2").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("before\n"));
        }
        finally
        {
            ApplyPatchTool.BeforeReplaceHookForTesting = null;
        }

        // 紧接着续聊：later_2 保留原始拒绝原因（而非被取消文案覆盖），且无任何重复落盘告警。
        var followUp = await host.SubmitTurnAsync("continue", CancellationToken.None);
        Assert.That(followUp.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        Assert.That(host.PersistenceWarning, Is.Null);
        var laterMessage = client.RequestLog[^1].Messages
                                 .Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_2" });
        Assert.That(laterMessage.Content, Does.Contain("Previously denied by the approver"));
    }

    private sealed class SelectiveTestApprover(Func<string, bool> allow) : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(allow(request.Preparation.ToolName)
                                ? ApprovalResolution.Granted(GrantScope.SingleOperation)
                                : ApprovalResolution.Denied("rejected in test"));
    }

    [Test]
    [NonParallelizable]
    public async Task ReturnExecutionIncomplete1176InThreeToolRound_PreservesFirstToolPairsThirdAndBlocksInspection()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var workspace  = new TestTempDir();
        using var directory  = new TestTempDir();
        var       firstPath  = workspace.WriteFile("first.txt", "before\n");
        var       secondPath = workspace.WriteFile("second.txt", "before\n");
        var       editTool   = new EditFileTool(workspace.Workspace);
        var       laterTool  = new FakeTool("later");
        var firstArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var secondArgs = new JsonObject
        {
            ["path"]        = "second.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "edit_1",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = firstArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "edit_2",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = secondArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 2, ToolCallId = "later_3",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);

        string sessionId;
        try
        {
            ApplyPatchTool.ReplaceFileHookForTesting = (temp, dest) =>
            {
                if (dest.EndsWith("second.txt", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("unable to move replacement", unchecked((int)0x80070498));

                File.Replace(temp, dest, destinationBackupFileName : null, ignoreMetadataErrors : false);
            };

            using var host = NewHost(workspace.Root, directory.Root, client, [editTool, laterTool]);
            var run = await host.SubmitTurnAsync("edit two then later", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
            Assert.That(run.Result.PersistenceWarning, Is.Null);
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_2").State,
                        Is.EqualTo(ToolCallExecutionState.UnknownResult));
            Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later_3").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(host.InspectionPending, Is.True);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(laterTool.ExecuteCount, Is.Zero);
            Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));
            Assert.That(await File.ReadAllTextAsync(secondPath), Is.EqualTo("before\n"));
            sessionId = host.Session.Id;
        }
        finally
        {
            ApplyPatchTool.ReplaceFileHookForTesting = null;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Not.Null);
        Assert.That(restored.RewoundTail, Is.False);
        Assert.That(TinyHarness.Core.Services.Agent.ChatHistoryInvariants.LastCompleteBoundary(restored.Context.Messages),
                    Is.EqualTo(restored.Context.Messages.Count));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_1" }).Content,
                    Does.Contain("Edited first.txt"));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_2" }).Content,
                    Does.Contain("0x80070498"));
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_3" }).Content,
                    Does.Contain("left file outcomes unknown"));
    }

    [Test]
    public async Task BudgetExceededWithPreviouslyDeniedLaterTool_PreservesDenialWithoutDuplicatePersistence()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        workspace.WriteFile("first.txt", "before\n");
        var readTool  = new ReadFileTool(workspace.Workspace);
        var editTool  = new EditFileTool(workspace.Workspace);
        var laterTool = new FakeTool("later");
        var editArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("later", "{}", "deny_first"));
        client.Enqueue(FakeChatClient.Text("noted denial"));
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "read_1",
                ToolCallFunctionName = "read_file", ToolCallArgumentsDelta              = "{\"path\":\"first.txt\"}"
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "edit_2",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = editArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 2, ToolCallId = "later_3",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);

        var budgetOptions = new AgentOptions
        {
            Model                     = "test-model",
            MaxAgentSteps             = 10,
            DefaultToolTimeoutSeconds = 30,
            Budget                    = new RunBudgetLimits { MaxToolExecutions = 1 }
        };
        var permissions = new PermissionEngine(workspace.Root);
        var approver    = new SelectiveTestApprover(toolName => toolName != "later");
        string sessionId;
        using (var host = new ChatSessionHost(workspace.Root, Model, budgetOptions, client,
                                              new ToolRegistry([readTool, editTool, laterTool]), SystemPrompt,
                                              permissions, approver,
                                              sessionWriterFactory : id => new LegacyJsonlFixture(
                                                  directory.Root, id, enableRunRecorder: true)))
        {
            var first = await host.SubmitTurnAsync("try later first", CancellationToken.None);
            Assert.That(first.Result!.Status, Is.EqualTo(AgentStatus.Completed));

            var second = await host.SubmitTurnAsync("read edit then denied", CancellationToken.None);
            Assert.That(second.Result!.Status, Is.EqualTo(AgentStatus.BudgetLimitReached));
            Assert.That(second.Result.PersistenceWarning, Is.Null);
            Assert.That(host.PersistenceWarning, Is.Null);
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(second.Result.ToolCalls!.Single(call => call.CallId == "read_1").State,
                        Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
            Assert.That(second.Result.ToolCalls!.Single(call => call.CallId == "edit_2").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(second.Result.ToolCalls!.Single(call => call.CallId == "later_3").State,
                        Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            sessionId = host.Session.Id;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
        Assert.That(restored.Context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_3" }).Content,
                    Does.Contain("Previously denied by the approver"));
    }

    [Test]
    public async Task CancelDuringToolPreparation_RecordsKnownNotStartedWithoutTriggeringInspection()
    {
        using var workspace    = new TestTempDir();
        using var directory    = new TestTempDir();
        using var cancellation = new CancellationTokenSource();
        var       prepareStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var       prepareTool  = new BlockingPrepareTool("edit_probe", prepareStart);
        var       client       = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("edit_probe", "{}", "prep_1"));
        client.Enqueue(FakeChatClient.Text("recovered without inspection"));

        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [prepareTool]))
        {
            var pending = host.SubmitTurnAsync("prepare side-effect tool", cancellation.Token);
            await prepareStart.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            var run = await pending;

            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
            Assert.That(run.Result.ToolExecutions, Is.Zero);
            Assert.That(prepareTool.ExecuteCount, Is.Zero);
            var record = TestAssert.Single(run.Result.ToolCalls!);
            Assert.That(record.CallId, Is.EqualTo("prep_1"));
            Assert.That(record.InvocationId, Is.EqualTo("call-00000001"));
            Assert.That(record.State, Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
            Assert.That(record.SideEffects, Is.False);
            Assert.That(host.InspectionPending, Is.False);
            Assert.That(host.PersistenceWarning, Is.Null);

            var followUp = await host.SubmitTurnAsync("try again", CancellationToken.None);
            Assert.That(followUp.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(followUp.Result.FinalMessage, Is.EqualTo("recovered without inspection"));
            sessionId = host.Session.Id;
        }

        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        Assert.That(restored.NeedsInspection, Is.Null);
        Assert.That(restored.RewoundTail, Is.False);
    }

    [Test]
    public async Task ResultPersistenceFailureInThreeToolRound_PairsLaterCallsInMemoryWhilePreservingInspectionBlock()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       firstPath = workspace.WriteFile("first.txt", "before\n");
        var       secondPath = workspace.WriteFile("second.txt", "before\n");
        var       editTool  = new EditFileTool(workspace.Workspace);
        var       laterTool = new FakeTool("later");
        var firstArgs = new JsonObject
        {
            ["path"]        = "first.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var secondArgs = new JsonObject
        {
            ["path"]        = "second.txt",
            ["target"]      = "before",
            ["replacement"] = "after"
        }.ToJsonString();
        var client = new FakeChatClient();
        client.Enqueue([
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "edit_1",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = firstArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "edit_2",
                ToolCallFunctionName = "edit_file", ToolCallArgumentsDelta              = secondArgs
            },
            new ChatStreamEvent
            {
                Kind                 = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 2, ToolCallId = "later_3",
                ToolCallFunctionName = "later", ToolCallArgumentsDelta                  = "{}"
            },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
        ]);

        var context = new TinyHarness.Core.Services.Context.ConversationContext(Options.Context);
        var session = new ChatSession(Guid.NewGuid().ToString("N"), workspace.Root, Model);
        using var writer = new SessionStoreWriter(directory.Root, session.Id)
        {
            InjectWriteFault = (batch, phase) =>
            {
                if (phase == "before-write" && HasToolHistory(batch, "edit_2"))
                    throw new IOException("injected second tool result fault");
            }
        };
        using var host = new ChatSessionHost(session, context, Options, client,
                                             new ToolRegistry([editTool, laterTool]), SystemPrompt,
                                             sessionWriter : writer);
        var run = await host.SubmitTurnAsync("edit two then later", CancellationToken.None);

        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(run.Result.PersistenceWarning, Does.Contain("journal write failed"));
        Assert.That(host.PersistenceWarning, Does.Contain("injected second tool result fault"));
        Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_1").State,
                    Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "edit_2").State,
                    Is.EqualTo(ToolCallExecutionState.UnknownResult));
        Assert.That(run.Result.ToolCalls!.Single(call => call.CallId == "later_3").State,
                    Is.EqualTo(ToolCallExecutionState.KnownNotStarted));
        Assert.That(laterTool.ExecuteCount, Is.Zero);
        Assert.That(host.InspectionPending, Is.True);
        Assert.That(await File.ReadAllTextAsync(firstPath), Is.EqualTo("after\n"));
        Assert.That(await File.ReadAllTextAsync(secondPath), Is.EqualTo("after\n"));
        // 即使持久化失败，内存中的工具配对也完整保留，不会把前两条已产生的结果整组回退抹除。
        Assert.That(TinyHarness.Core.Services.Agent.ChatHistoryInvariants.LastCompleteBoundary(context.Messages),
                    Is.EqualTo(context.Messages.Count));
        Assert.That(context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_1" }).Content,
                    Does.Contain("Edited first.txt"));
        Assert.That(context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "edit_2" }).Content,
                    Does.Contain("Edited second.txt"));
        Assert.That(context.Messages.Single(m => m is { Role: ChatRole.Tool, ToolCallId: "later_3" }).Content,
                    Does.Contain("could not be reliably recorded"));
    }

    [Test]
    public async Task SettleDeferredCalls_PersistenceFailureOnFirstCallStillPairsAllCallsInContext()
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCalls("work", 3, "call"));
        var tool     = new FakeTool("work");
        var recorder = new FailingNotStartedRecorder();
        var boundary = new UpdatingDispatchBoundary();
        var loop = new TinyHarness.Core.Services.Agent.AgentLoop(
            client, new ToolRegistry([tool]), Options, null, null, recorder, null, null, null, boundary);

        var result = await loop.RunAsync(SystemPrompt, "run three calls", CancellationToken.None);

        Assert.That(result.Status, Is.EqualTo(AgentStatus.Failed));
        Assert.That(result.Error, Does.Contain("injected not-started write failure"));
        Assert.That(recorder.NotStartedCalls, Is.EqualTo(1));
        Assert.That(tool.ExecuteCount, Is.Zero);
        Assert.That(result.ToolCalls, Has.Count.EqualTo(3));
        Assert.That(result.ToolCalls!.All(call => call.State == ToolCallExecutionState.KnownNotStarted), Is.True);
        Assert.That(result.ToolCalls!.All(call => !string.IsNullOrWhiteSpace(call.NotStartedReason)), Is.True);
        // 首项落盘失败时，仍保持原始失败传播，但内存上下文已完整配对所有未启动调用。
        Assert.That(TinyHarness.Core.Services.Agent.ChatHistoryInvariants.LastCompleteBoundary(loop.History),
                    Is.EqualTo(loop.History.Count));
        Assert.That(loop.History.Where(m => m.Role == ChatRole.Tool).Select(m => m.ToolCallId),
                    Is.EqualTo(["call_1", "call_2", "call_3"]));
    }

    private sealed class BlockingPrepareTool(string name, TaskCompletionSource started) : ITool
    {
        public int ExecuteCount { get; private set; }

        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = "Blocks in PrepareAsync until cancelled",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName   = Definition.Name,
            CallId     = call.Id,
            Arguments  = [],
            Capability = "filesystem.write",
            Summary    = $"{Definition.Name}()"
        };

        public async ValueTask<ToolPreparation> PrepareAsync(ChatToolCall call, CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return Prepare(call);
        }

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            ExecuteCount++;
            return Task.FromResult(new ToolResult { Succeeded = true, Content = "ok" });
        }
    }

    private sealed class FailingNotStartedRecorder : IRunRecorder
    {
        public int NotStartedCalls { get; private set; }

        public Task StartAsync(string systemPrompt, string userInput, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPreparedAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordPermissionAsync(
            ToolPreparation preparation, PermissionDecision decision, string outcome, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordResultAsync(ToolPreparation preparation, ToolResult result, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task RecordNotStartedAsync(ToolCallRecord record, CancellationToken cancellationToken)
        {
            NotStartedCalls++;
            throw new IOException("injected not-started write failure");
        }

        public Task RecordCompactionAsync(TinyHarness.Core.Models.Context.ContextChange change,
                                          CancellationToken                             cancellationToken) =>
            Task.CompletedTask;

        public Task RecordModelUsageAsync(
            int? inputTokens, int? outputTokens, string? finishReason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task CompleteAsync(AgentResult result, IReadOnlyList<ChatMessage> messages,
                                  CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class UpdatingDispatchBoundary : TinyHarness.Core.Services.Agent.IAgentInstructionBoundary
    {
        public Task PrepareUserContextAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);

        public Task<TinyHarness.Core.Services.Agent.InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(new TinyHarness.Core.Services.Agent.InstructionBoundaryCheck(
                                TinyHarness.Core.Services.Agent.InstructionBoundaryStatus.Unchanged, null, null, null));

        public Task<TinyHarness.Core.Services.Agent.InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken) =>
            Task.FromResult(new TinyHarness.Core.Services.Agent.InstructionBoundaryCheck(
                                TinyHarness.Core.Services.Agent.InstructionBoundaryStatus.Updated, null, "rev-2", null));

        public Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken) =>
            Task.FromResult<ProjectInstructionsChanged?>(null);
    }

    [Test]
    public async Task ReadOnlyTerminalHistoryBeforeFinalRun_RestoresWithoutExecutionIntent()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        workspace.WriteFile("input.txt", "read-only contents\n");
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("read_file", "{\"path\":\"input.txt\"}"));
        client.Enqueue(FakeChatClient.Text("done"));
        string sessionId;
        using (var host = NewHost(workspace.Root, directory.Root, client, [new ReadFileTool(workspace.Workspace)]))
        {
            var run = await host.SubmitTurnAsync("read input", CancellationToken.None);
            Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
            Assert.That(run.Result.ToolExecutions, Is.EqualTo(1));
            sessionId = host.Session.Id;
        }

        // 直接核验落盘日志不含任何 executionIntent=true 会话状态批次（只读调用不写副作用意图）。
        var logPath          = Path.Combine(directory.Root, sessionId + SessionLogFormat.LogFileSuffix);
        var intentBatchCount = 0;
        foreach (var line in await File.ReadAllLinesAsync(logPath, CancellationToken.None))
        {
            if (!string.IsNullOrWhiteSpace(line) &&
                JsonSerializer.Deserialize(line, SessionLogJsonContext.Default.SessionLogBatch) is { } batch &&
                HasExecutionIntent(batch))
                intentBatchCount++;
        }

        Assert.That(intentBatchCount, Is.Zero);
        using var reopened = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                        CancellationToken.None);
        var restored = SessionResume.Restore(reopened.LoadedSnapshot!, workspace.Root, Model, SystemPrompt);
        var call     = restored.Session.Turns.Single().Runs.Single().Result!.ToolCalls!.Single();
        Assert.That(call.State, Is.EqualTo(ToolCallExecutionState.ConfirmedResult));
        Assert.That(call.SideEffects, Is.False);
        Assert.That(call.InvocationId, Is.EqualTo("call-00000001"));
        Assert.That(restored.NeedsInspection, Is.Null);
    }

    [TestCase("ConfirmedResult", false)]
    [TestCase("ConfirmedResult", true)]
    [TestCase("UnknownResult", false)]
    [TestCase("UnknownResult", true)]
    public async Task ExecutedSideEffectWithoutIntent_IsRejected(string state, bool missingCapability)
    {
        using var workspace      = new TestTempDir();
        using var directory      = new TestTempDir();
        var       sessionId      = await WriteSuccessfulToolSessionAsync(workspace.Root, directory.Root);
        var       sawToolHistory = false;
        await RewriteLogAsync(directory.Root, sessionId, record =>
        {
            var payload = record["payload"]!.AsObject();
            if (record["kind"]!.GetValue<string>() == "run" && !sawToolHistory)
                payload["run"]!["toolCalls"] = new JsonArray();
            if (record["kind"]!.GetValue<string>()  != "history" ||
                payload["kind"]!.GetValue<string>() != SessionHistoryKind.Tool) return;
            sawToolHistory   = true;
            payload["state"] = state;
            if (missingCapability) payload["capability"] = null;
        });

        var error =
            await Assert.ThrowsAsync<SessionStoreException>(() => SessionStoreReader.ReadAsync(directory.Root,
                                                                     sessionId, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("without an execution-intent record"));
    }

    [TestCase("state")]
    [TestCase("callId")]
    [TestCase("toolName")]
    [TestCase("omit")]
    public async Task RunAfterTerminalHistory_CannotDowngradeRenameOrOmitInvocation(string change)
    {
        using var workspace      = new TestTempDir();
        using var directory      = new TestTempDir();
        var       sessionId      = await WriteSuccessfulToolSessionAsync(workspace.Root, directory.Root);
        var       sawToolHistory = false;
        await RewriteLogAsync(directory.Root, sessionId, record =>
        {
            var payload = record["payload"]!.AsObject();
            if (record["kind"]!.GetValue<string>()  == "history" &&
                payload["kind"]!.GetValue<string>() == SessionHistoryKind.Tool)
                sawToolHistory = true;
            if (!sawToolHistory || record["kind"]!.GetValue<string>() != "run") return;
            var run = payload["run"]!.AsObject();
            if (change == "omit") run["toolCalls"] = new JsonArray();
            else run["toolCalls"]![0]![change]     = change == "state" ? "UnknownResult" : "renamed";
        });

        var error =
            await Assert.ThrowsAsync<SessionStoreException>(() => SessionStoreReader.ReadAsync(directory.Root,
                                                                     sessionId, CancellationToken.None));
        Assert.That(error!.Message,
                    Does.Contain(change == "omit" ? "omits completed invocation" : "contradicts its terminal history"));
    }

    [Test]
    public async Task DuplicateTerminalInvocation_IsRejectedDespiteNewJournalRecordId()
    {
        using var workspace = new TestTempDir();
        using var directory = new TestTempDir();
        var       sessionId = await WriteSuccessfulToolSessionAsync(workspace.Root, directory.Root);
        var page = await new SessionHistoryReader().ReadPageAsync(directory.Root, sessionId, 200, null,
                                                                  CancellationToken.None);
        var item = page.Items.Single(entry => entry.Kind == SessionHistoryKind.Tool);
        using var writer = await LegacyJsonlFixture.OpenExistingAsync(directory.Root, sessionId,
                                                                      CancellationToken.None);
        var appended = await writer.AppendRecordsAsync([
            new SessionLogRecord(string.Empty, "history",
                                 JsonSerializer.SerializeToElement(item,
                                                                   SessionHistoryJsonContext.Default
                                                                      .SessionHistoryItem))
        ], CancellationToken.None);
        Assert.That(appended.Single().Id, Is.Not.EqualTo(item.Id));
        var error =
            await Assert.ThrowsAsync<SessionStoreException>(() => SessionStoreReader.ReadAsync(directory.Root,
                                                                     sessionId, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("duplicate terminal history"));
    }

    /// <summary>
    ///     <para>通过真实宿主和 writer 写入一次完整副作用调用。</para>
    ///     <para>Writes a completed side-effect invocation through the real host and writer.</para>
    /// </summary>
    private static async Task<string> WriteSuccessfulToolSessionAsync(string workspace, string directory)
    {
        var client = new FakeChatClient();
        client.Enqueue(FakeChatClient.ToolCall("work", "{}"));
        client.Enqueue(FakeChatClient.Text("done"));
        using var host = NewHost(workspace, directory, client, [new FakeTool("work")]);
        var       run  = await host.SubmitTurnAsync("work", CancellationToken.None);
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Completed));
        return host.Session.Id;
    }

    /// <summary>
    ///     <para>仅篡改小型测试日志中的 typed payload，保留物理批次身份和序号。</para>
    ///     <para>Mutates typed payloads in a small test log while retaining physical batch identity and sequence.</para>
    /// </summary>
    private static async Task RewriteLogAsync(string directory, string sessionId, Action<JsonObject> rewrite)
    {
        var path  = Path.Combine(directory, sessionId + SessionLogFormat.LogFileSuffix);
        var lines = await File.ReadAllLinesAsync(path);
        for (var index = 0; index < lines.Length; index++)
        {
            var batch = JsonNode.Parse(lines[index])!.AsObject();
            foreach (var record in batch["records"]!.AsArray()) rewrite(record!.AsObject());
            lines[index] = batch.ToJsonString();
        }

        await File.WriteAllLinesAsync(path, lines);
    }

    private static ChatSessionHost NewHost(string workspace, string directory, FakeChatClient client,
                                           IReadOnlyList<ITool> tools,
                                           Func<string, ISessionStoreWriter>? writerFactory = null) =>
        new(workspace, Model, Options, client, new ToolRegistry(tools), SystemPrompt,
            sessionWriterFactory : writerFactory ?? (id => new LegacyJsonlFixture(
                                                       directory, id, enableRunRecorder: true)));

    private static bool HasExecutionIntent(SessionLogBatch batch) => batch.Records.Any(record =>
                 record.Kind == "session-state" && record.Payload.TryGetProperty("executionIntent", out var value) &&
                 value.ValueKind == JsonValueKind.True);

    private static bool HasToolHistory(SessionLogBatch batch, string callId) => batch.Records.Any(record =>
                 record.Kind == "history"                            &&
                 record.Payload.TryGetProperty("kind", out var kind) &&
                 kind.GetString() == "tool"                          &&
                 record.Payload.TryGetProperty("callId", out var id) && id.GetString() == callId);

    private static FakeTool BlockingTool(string name, out TaskCompletionSource started)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        started = signal;
        return new FakeTool(name)
        {
            ExecuteOverride = async cancellationToken =>
            {
                signal.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new ToolResult { Succeeded = true, Content = "unreachable" };
            }
        };
    }

    /// <summary>始终授予单次授权的审批器；供恢复宿主的 Ask 路径使用。</summary>
    private sealed class GrantOnceApprover : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request,
                                                    CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
    }

    private static async Task CancelDuringToolAsync(ChatSessionHost host, TaskCompletionSource started)
    {
        using var cancellation = new CancellationTokenSource();
        var       active       = host.SubmitTurnAsync("run a side effect", cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var run = await active;
        Assert.That(run.Result!.Status, Is.EqualTo(AgentStatus.Cancelled));
    }
}
