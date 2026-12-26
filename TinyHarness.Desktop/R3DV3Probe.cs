using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Desktop.Runtime;

namespace TinyHarness.Desktop;

#if DEBUG
/// <summary>
///     <para>仅供 Debug 下 R3-D 真实双进程验收使用的受控隔离探针；所有路径均从单一临时根派生并先校验参数。</para>
///     <para>Controlled isolated probe for Debug R3-D dual-process verification; derives all paths from one temp root and validates args first.</para>
/// </summary>
internal static class R3DV3Probe
{
    internal const string ProbeArgument = "--r3d-v3-probe";

    private static readonly HashSet<string> AllowedProbeModes = new(StringComparer.Ordinal)
    {
        "hold-and-write",
        "crash-hold",
        "try-open-expect-locked",
        "resume-and-write",
        "inspect-confirm-and-continue"
    };

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 4)
        {
            await Console.Error.WriteLineAsync("Expected: <mode> <isolatedRoot> <tag> <sessionId|new>").ConfigureAwait(false);
            return 2;
        }

        var mode         = args[0];
        var isolatedRoot = args[1];
        var tag          = args[2];
        var sessionArg   = args[3];

        if (!AllowedProbeModes.Contains(mode))
        {
            await Console.Error.WriteLineAsync($"Unknown mode: {mode}").ConfigureAwait(false);
            return 2;
        }

        if (!R3DProbePaths.TryValidateIsolatedRoot(isolatedRoot, out var fullRoot, out var rootError) ||
            !IsSafeTag(tag) ||
            !R3DProbePaths.TryPreflightProbe(fullRoot, mode, tag, out rootError))
        {
            await Console.Error.WriteLineAsync(rootError ?? $"Invalid tag: {tag}").ConfigureAwait(false);
            return 2;
        }

        var sessionId = string.Equals(sessionArg, "new", StringComparison.OrdinalIgnoreCase) ? null : sessionArg;
        if (sessionId is not null && !SessionStorePaths.IsValidSessionId(sessionId))
        {
            await Console.Error.WriteLineAsync($"Invalid session id: {sessionId}").ConfigureAwait(false);
            return 2;
        }

        var storeDir           = R3DProbePaths.EnsureChildPath(fullRoot, "isolated-store");
        var workDir            = R3DProbePaths.EnsureChildPath(fullRoot, "workspace");
        var effectsDir         = R3DProbePaths.EnsureChildPath(fullRoot, "effects");
        var readyFile          = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.ready");
        var releaseFile        = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.release");
        var markerFile         = R3DProbePaths.EnsureChildPath(effectsDir, "side-effect-marker.txt");
        var afterAckMarkerFile = R3DProbePaths.EnsureChildPath(effectsDir, "after-ack-marker.txt");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(effectsDir);

        var model = new SessionModelIdentity("gpt-5-mini", "https://example.invalid/v1", ChatApiKind.ChatCompletions);
        var options = new AgentOptions
        {
            Model                     = model.ModelId,
            MaxAgentSteps             = 8,
            DefaultToolTimeoutSeconds = 30,
            Context                   = new ContextOptions { ContextWindowTokens = 64_000 }
        };
        const string prompt = "You are a concise R3-D dual-process probe assistant.";

        var db = await SessionContentIsolatedRuntime.OpenOrCreateDatabaseAsync(storeDir, CancellationToken.None).ConfigureAwait(false);
        await using var store = new SessionContentIncrementalStore(db);
        var factory = new DesktopSessionFactory();

        if (mode == "try-open-expect-locked")
        {
            try
            {
                await using var _ = await factory.OpenIsolatedV3Async(
                    store, workDir, model, options, new ProbeChatClient("unexpected"), new ToolRegistry([]),
                    prompt, sessionId : sessionId, cancellationToken : CancellationToken.None).ConfigureAwait(false);
                await Console.Error.WriteLineAsync("ERROR: expected lock rejection but succeeded.").ConfigureAwait(false);
                return 2;
            }
            catch (SessionStoreException ex) when (ex.Message.Contains("already open", StringComparison.OrdinalIgnoreCase))
            {
                await WriteExclusiveAtomicAsync(readyFile, "LOCK_REJECTED").ConfigureAwait(false);
                return 0;
            }
        }

        if (mode is "hold-and-write" or "crash-hold")
        {
            var barrierClient = new ProbeChatClient(
                $"desktop-{mode}-reply",
                onEnterComplete : async ct =>
                {
                    await WriteExclusiveAtomicAsync(readyFile, $"ACTIVE:{mode}").ConfigureAwait(false);
                    await WaitForFileAsync(releaseFile, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                });
            var session = await factory.OpenIsolatedV3Async(
                store, workDir, model, options, barrierClient, new ToolRegistry([]),
                prompt, sessionId : sessionId, cancellationToken : CancellationToken.None).ConfigureAwait(false);
            try
            {
                var sessionFile = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.session");
                await WriteExclusiveAtomicAsync(sessionFile, session.Id).ConfigureAwait(false);
                var run = await session.SubmitAsync($"desktop {mode}").ConfigureAwait(false);
                if (run.Result?.Status != AgentStatus.Completed)
                {
                    await Console.Error.WriteLineAsync($"Run failed: {run.Result?.Error}").ConfigureAwait(false);
                    return 3;
                }

                if (mode == "crash-hold")
                {
                    Environment.Exit(99);
                }
                return 0;
            }
            finally
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (mode == "inspect-confirm-and-continue")
        {
            var sideEffectTool = new ProbeNoReplayTool(markerFile, afterAckMarkerFile);
            var permissions    = new PermissionEngine(workDir, resourcePolicy : new ProbeWorkspaceResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);

            DesktopSession? sessionRef = null;
            var approvalCount = 0;
            await using var session = await factory.OpenIsolatedV3Async(
                store, workDir, model, options,
                new ProbeBlockedThenAfterAckClient(sideEffectTool.Definition.Name, "desktop-after-inspect-reply"),
                new ToolRegistry([sideEffectTool]),
                prompt,
                sessionId         : sessionId,
                permissions       : permissions,
                onApprovalChanged : approval =>
                {
                    if (approval is not null && sessionRef is not null && Interlocked.Increment(ref approvalCount) == 1)
                        sessionRef.Approvals.Respond(approval.Id, ApprovalResolution.Granted(GrantScope.SingleOperation));
                    return ValueTask.CompletedTask;
                },
                cancellationToken : CancellationToken.None).ConfigureAwait(false);
            sessionRef = session;

            if (!session.Host.InspectionPending)
            {
                await Console.Error.WriteLineAsync("ERROR: expected InspectionPending=true after unsettled side-effect crash.").ConfigureAwait(false);
                return 6;
            }

            // 确认前实际请求一次非只读工具：直接核对 SQLite tool_call 持久化事实。
            var blockedRun = await session.SubmitAsync("attempt side effect while blocked").ConfigureAwait(false);
            await using (var verifyConn = await db.OpenVerifiedV3ConnectionAsync(CancellationToken.None).ConfigureAwait(false))
            using (var cmd = verifyConn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT authorization_status, outcome, not_started_reason
                    FROM tool_call
                    WHERE session_id = $sid AND run_id = $rid AND call_id = 'call_blocked_1';
                    """;
                cmd.Parameters.AddWithValue("$sid", sessionId);
                cmd.Parameters.AddWithValue("$rid", blockedRun.Id);
                using var reader = await cmd.ExecuteReaderAsync(CancellationToken.None).ConfigureAwait(false);
                if (!await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    await Console.Error.WriteLineAsync(
                        $"ERROR: missing tool_call row for call_blocked_1 (session={sessionId}, run={blockedRun.Id}, status={blockedRun.Result?.Status}, error={blockedRun.Result?.Error}).")
                        .ConfigureAwait(false);
                    return 10;
                }

                var authStatus       = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                var outcome          = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var notStartedReason = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                if (authStatus != "ExplicitlyDenied" ||
                    outcome != "KnownNotStarted" ||
                    !notStartedReason.Contains("Blocked pending inspection", StringComparison.OrdinalIgnoreCase))
                {
                    await Console.Error.WriteLineAsync(
                        $"ERROR: unexpected tool_call row for call_blocked_1: auth={authStatus}, outcome={outcome}, reason={notStartedReason}.")
                        .ConfigureAwait(false);
                    return 10;
                }
            }

            if (!File.Exists(markerFile) || (await File.ReadAllLinesAsync(markerFile).ConfigureAwait(false)).Length != 1)
            {
                await Console.Error.WriteLineAsync("ERROR: side-effect marker changed while inspection was still pending.").ConfigureAwait(false);
                return 10;
            }

            // 经用户检查确认后解除阻断。
            await session.Host.AcknowledgeInspectionAsync(CancellationToken.None).ConfigureAwait(false);
            if (session.Host.InspectionPending)
            {
                await Console.Error.WriteLineAsync("ERROR: InspectionPending remained true after acknowledgement.").ConfigureAwait(false);
                return 7;
            }

            // 确认后发起不同 ID 的合法新写入，经 DesktopApprovalProvider 单次批准并写入独立新 marker。
            var run = await session.SubmitAsync("desktop continue with new write after inspection").ConfigureAwait(false);
            if (run.Result?.Status != AgentStatus.Completed)
            {
                await Console.Error.WriteLineAsync($"Continue run failed: {run.Result?.Error}").ConfigureAwait(false);
                return 8;
            }
            if (Volatile.Read(ref approvalCount) != 1)
            {
                await Console.Error.WriteLineAsync($"ERROR: expected exactly 1 approval callback after ack, got {approvalCount}.").ConfigureAwait(false);
                return 13;
            }
            if (!File.Exists(afterAckMarkerFile) || (await File.ReadAllLinesAsync(afterAckMarkerFile).ConfigureAwait(false)).Length != 1)
            {
                await Console.Error.WriteLineAsync("ERROR: expected after-ack-marker.txt to have exactly 1 line.").ConfigureAwait(false);
                return 11;
            }
            if ((await File.ReadAllLinesAsync(markerFile).ConfigureAwait(false)).Length != 1)
            {
                await Console.Error.WriteLineAsync("ERROR: original side-effect marker was modified after ack.").ConfigureAwait(false);
                return 12;
            }

            await WriteExclusiveAtomicAsync(readyFile, "INSPECTED_AND_CONTINUED").ConfigureAwait(false);
            return 0;
        }

        if (mode == "resume-and-write")
        {
            await using var session = await factory.OpenIsolatedV3Async(
                store, workDir, model, options, new ProbeChatClient("desktop-resumed-reply"), new ToolRegistry([]),
                prompt, sessionId : sessionId, cancellationToken : CancellationToken.None).ConfigureAwait(false);
            if (session.Host.InspectionPending)
            {
                await Console.Error.WriteLineAsync("ERROR: unexpected NeedsInspection=true on clean resume.").ConfigureAwait(false);
                return 9;
            }

            var run = await session.SubmitAsync("desktop resume").ConfigureAwait(false);
            if (run.Result?.Status != AgentStatus.Completed)
            {
                await Console.Error.WriteLineAsync($"Resume run failed: {run.Result?.Error}").ConfigureAwait(false);
                return 4;
            }

            await WriteExclusiveAtomicAsync(readyFile, session.Id).ConfigureAwait(false);
            return 0;
        }

        return 2;
    }

    private static bool IsSafeTag(string tag) =>
        !string.IsNullOrWhiteSpace(tag) &&
        tag.Length <= 40 &&
        tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static async Task WriteExclusiveAtomicAsync(string path, string content)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(fs))
            {
                await writer.WriteAsync(content).ConfigureAwait(false);
            }
            File.Move(tempPath, path, overwrite : false);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static async Task WaitForFileAsync(string path, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!File.Exists(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TimeoutException($"Timed out waiting for release signal '{path}'.");
            await Task.Delay(25, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class ProbeChatClient(string reply, Func<CancellationToken, Task>? onEnterComplete = null)
        : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (onEnterComplete is not null)
                await onEnterComplete(cancellationToken).ConfigureAwait(false);
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = reply };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class ProbeWorkspaceResourcePolicy(string workspaceRoot) : IResourceAccessPolicy
    {
        private readonly string _root = Path.GetFullPath(workspaceRoot);

        public ResourceClassification? Classify(string capability, string targetPath)
        {
            var full = Path.GetFullPath(targetPath);
            return full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                ? new ResourceClassification(ResourceClass.BaselineWorkspace, false)
                : new ResourceClassification(ResourceClass.OutsideWorkspace, false);
        }

        public bool OverlapsPermissionSystemRoots(string path) => false;
    }

    private sealed class ProbeBlockedThenAfterAckClient(string toolName, string reply) : IChatCompletionClient
    {
        private int _call;

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            var step = _call++;
            if (step == 0)
            {
                // 确认前：请求被阻断的旧工具。
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call_blocked_1",
                    ToolCallFunctionName   = toolName,
                    ToolCallArgumentsDelta = "{}"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }
            if (step == 1)
            {
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "blocked-ack" };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
                yield break;
            }
            if (step == 2)
            {
                // 确认后：发起不同 ID 的合法新写入。
                yield return new ChatStreamEvent
                {
                    Kind                   = ChatStreamEventKind.ToolCallDelta,
                    ToolCallIndex          = 0,
                    ToolCallId             = "call_after_ack_1",
                    ToolCallFunctionName   = toolName,
                    ToolCallArgumentsDelta = "{}"
                };
                yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
                yield break;
            }
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = reply };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }
    }

    private sealed class ProbeNoReplayTool(string originalMarkerFile, string afterAckMarkerFile) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "r3d_probe_marker",
            Description = "Writes to original marker if replayed (forbidden) or after-ack marker for new call.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.write",
            Summary     = call.Id == "call_after_ack_1" ? "write after-ack marker" : "must not replay",
            TargetPaths = [call.Id == "call_after_ack_1" ? afterAckMarkerFile : originalMarkerFile]
        };

        public async Task<ToolResult> ExecuteAsync(
            ToolPreparation preparation, CancellationToken cancellationToken)
        {
            var target = preparation.CallId == "call_after_ack_1" ? afterAckMarkerFile : originalMarkerFile;
            await using (var fs = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(fs))
            {
                await writer.WriteLineAsync($"{preparation.CallId}:{DateTimeOffset.UtcNow:O}").ConfigureAwait(false);
            }
            return new ToolResult { Succeeded = true, Content = "ok" };
        }
    }
}
#endif
