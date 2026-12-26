using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.IndexProbe;

internal static partial class Program
{
    private const int CrashExitCode = 99;

    /// <summary>
    ///     <para>
    ///         在独立隔离子进程中沿真实 <see cref="ChatSessionHost" /> 路径执行至指定故障切点并立即自退出
    ///         （<see cref="Environment.Exit" />），仅操作调用方传入的隔离目录，用于验证 F8/F11/F12/F13 异常退出恢复。
    ///     </para>
    ///     <para>
    ///         Executes the real <see cref="ChatSessionHost" /> path in an isolated child process until the target
    ///         fault cutpoint and self-exits via <see cref="Environment.Exit" />, touching only caller-supplied
    ///         isolated directories to verify F8/F11/F12/F13 abnormal-exit recovery.
    ///     </para>
    /// </summary>
    private static async Task<int> CoreCrashProbeAsync(
        string storeDir, string workDir, string markerPath, string cutpoint)
    {
        Directory.CreateDirectory(storeDir);
        Directory.CreateDirectory(workDir);

        var db = new SessionContentDatabase(storeDir);
        await db.CreateNewAsync(CancellationToken.None).ConfigureAwait(false);
        await using var store = new SessionContentIncrementalStore(db);

        var modelIdentity = new SessionModelIdentity("probe-model", "https://api.example.invalid/v1",
                                                     ChatApiKind.ChatCompletions);
        var options = new AgentOptions
        {
            Model                     = modelIdentity.ModelId,
            MaxAgentSteps             = 8,
            DefaultToolTimeoutSeconds = 30,
            Context                   = new ContextOptions { ContextWindowTokens = 64_000, ReservedOutputTokens = 2_048 }
        };

        var model = new ProbeFakeChatClient();
        var toolsList = new List<ITool>();
        var isIncomplete = cutpoint is "f13-before" or "f13-after";

        if (cutpoint is "f11-before" or "f11-after")
        {
            toolsList.Add(new ProbeSideEffectTool("w1", Path.Combine(workDir, "..", "ext-w1"), markerPath, false));
            toolsList.Add(new ProbeSideEffectTool("w2", Path.Combine(workDir, "..", "ext-w2"), markerPath, false));
            model.EnqueueStream([
                new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "c_1", ToolCallFunctionName = "w1", ToolCallArgumentsDelta = "{}" },
                new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 1, ToolCallId = "c_2", ToolCallFunctionName = "w2", ToolCallArgumentsDelta = "{}" },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
            ]);
            model.EnqueueText("Both tools completed.");
        }
        else
        {
            toolsList.Add(new ProbeSideEffectTool("w1", Path.Combine(workDir, "..", "ext-w1"), markerPath, isIncomplete));
            model.EnqueueStream([
                new ChatStreamEvent { Kind = ChatStreamEventKind.ToolCallDelta, ToolCallIndex = 0, ToolCallId = "c_1", ToolCallFunctionName = "w1", ToolCallArgumentsDelta = "{}" },
                new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" }
            ]);
            if (!isIncomplete)
                model.EnqueueText("Tool completed.");
        }

        var permissions = new PermissionEngine(workDir, resourcePolicy : new ResourceAccessPolicy(workDir));
        permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
        var approver = new ProbeApprovalProvider();

        var beforeCount = 0;
        var afterCount  = 0;
        SessionContentStoreWriter? writer = null;

        using var host = new ChatSessionHost(
            workDir,
            modelIdentity,
            options,
            model,
            new ToolRegistry(toolsList),
            "You are a crash-probe test assistant.",
            permissions : permissions,
            approver : approver,
            sessionWriterFactory : sid =>
            {
                writer = new SessionContentStoreWriter(store, sid);
                if (cutpoint is "f8" or "f11-before" or "f12-before")
                {
                    var targetBatch = cutpoint switch
                    {
                        "f8"         => 7,  // 1=Sys+Turn+Run, 2=ModelReq1, 3=Declare+Asst, 4=Prep, 5=Auth, 6=TxA, 7=TxB
                        "f11-before" => 11, // 1=Sys+Turn+Run, 2=ModelReq1, 3=Decl(2)+Asst, 4-5=Prep, 6-7=Auth, 8=TxA1, 9=TxB1, 10=TxA2, 11=TxB2+Boundary
                        "f12-before" => 10, // 1..7=tool, 8=ModelReq2, 9=FinalAsst, 10=FinishRun
                        _            => -1
                    };
                    writer.BeforeCommitFaultHook = (_, _) =>
                    {
                        if (++beforeCount == targetBatch)
                            Environment.Exit(CrashExitCode);
                    };
                }
                else if (cutpoint is "f11-after" or "f12-after")
                {
                    var targetBatch = cutpoint switch
                    {
                        "f11-after" => 11,
                        "f12-after" => 10,
                        _           => -1
                    };
                    writer.AfterCommitUncertainHook = () =>
                    {
                        if (++afterCount == targetBatch)
                            Environment.Exit(CrashExitCode);
                    };
                }

                return writer;
            });

        Console.WriteLine($"session_id={host.Session.Id}");
        Console.Out.Flush();

        await host.SubmitTurnAsync($"Crash probe {cutpoint}.", CancellationToken.None).ConfigureAwait(false);

        if (cutpoint == "f13-before")
        {
            writer!.BeforeCommitFaultHook = (_, _) => Environment.Exit(CrashExitCode);
            await host.AcknowledgeInspectionAsync(CancellationToken.None).ConfigureAwait(false);
        }
        else if (cutpoint == "f13-after")
        {
            writer!.AfterCommitUncertainHook = () => Environment.Exit(CrashExitCode);
            await host.AcknowledgeInspectionAsync(CancellationToken.None).ConfigureAwait(false);
        }

        // 若未按预期在切点自退出，返回非 99 码以便父测试明确失败。
        return 0;
    }

    private sealed class ProbeApprovalProvider : IApprovalProvider
    {
        public Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(ApprovalResolution.Granted(GrantScope.SingleOperation));
    }

    private sealed class ProbeSideEffectTool(
        string name, string targetPrefix, string markerPath, bool incomplete) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = name,
            Description = $"probe {name}",
            Parameters  = new JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new JsonObject(),
            Capability  = "filesystem.write",
            Summary     = $"{name}({call.Id})",
            TargetPaths = [$"{targetPrefix}-{call.Id}.txt"]
        };

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            File.AppendAllText(markerPath, $"{preparation.CallId}\n");
            return Task.FromResult(incomplete
                ? new ToolResult { Succeeded = false, ExecutionIncomplete = true, Content = "incomplete" }
                : new ToolResult { Succeeded = true, Content = $"{name} ok" });
        }
    }

    private sealed class ProbeFakeChatClient : IChatCompletionClient
    {
        private readonly Queue<IReadOnlyList<ChatStreamEvent>> _responses = new();

        public void EnqueueStream(IReadOnlyList<ChatStreamEvent> events) => _responses.Enqueue(events);

        public void EnqueueText(string text) => _responses.Enqueue([
            new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = text },
            new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" }
        ]);

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest                      request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var events = _responses.Dequeue();
            foreach (var ev in events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ev;
                await Task.Yield();
            }
        }
    }
}
