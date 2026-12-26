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
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Cli.Services;

/// <summary>
///     <para>
///         R3-D CLI 隔离 SQLite v3 运行入口：在隔离临时业务库上构造并驱动真实
///         <see cref="ChatSessionHost" /> 与 <see cref="ChatSessionConsole" />，
///         持有跨进程同 Session 执行锁，不改动生产默认 JSONL 路径。
///     </para>
///     <para>
///         R3-D isolated SQLite v3 runner for the CLI: creates and drives a real
///         <see cref="ChatSessionHost" /> and <see cref="ChatSessionConsole" /> against an isolated business database,
///         holding the cross-process same-session execution lock without altering production JSONL defaults.
///     </para>
/// </summary>
internal static class IsolatedV3CliRunner
{
    /// <summary>
    ///     <para>打开或恢复一个绑定到隔离 v3 业务库并持有独占执行锁的 CLI 会话宿主。</para>
    ///     <para>Opens or resumes a CLI session host bound to the isolated v3 business database under an exclusive lock.</para>
    /// </summary>
    internal static async Task<ChatSessionHost> OpenHostAsync(
        SessionContentIncrementalStore store,
        string                         workspaceRoot,
        SessionModelIdentity           model,
        AgentOptions                   agentOptions,
        IChatCompletionClient          modelClient,
        ToolRegistry                   tools,
        string                         systemPrompt,
        string?                        sessionId         = null,
        SessionApprovalMode?           approvalMode      = null,
        IReadOnlyDictionary<string, string>? knownSecrets = null,
        PermissionEngine?              permissions       = null,
        IApprovalProvider?             approver          = null,
        CancellationToken              cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(agentOptions);
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);

        if (sessionId is null)
        {
            var host = new ChatSessionHost(
                workspaceRoot, model, agentOptions, modelClient, tools, systemPrompt,
                permissions          : permissions,
                approver             : approver,
                sessionWriterFactory : sid => SessionContentIsolatedRuntime.CreateLockedWriter(store, sid, knownSecrets));
            try
            {
                if (approvalMode is { } mode)
                    await host.ChangeApprovalModeAsync(mode, cancellationToken).ConfigureAwait(false);
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        var normalizedId = sessionId.ToLowerInvariant();
        var lockStream   = SessionContentIsolatedRuntime.AcquireSessionLock(store.Database.StoreDirectory, normalizedId);
        SessionContentStoreWriter? innerWriter = null;
        SessionContentLockedWriter? lockedWriter = null;
        try
        {
            var snapshot = await SessionContentIsolatedRuntime
                                .ReadPersistedSessionAsync(store.Database, normalizedId, cancellationToken)
                                .ConfigureAwait(false);
            var restored = SessionResume.Restore(snapshot, workspaceRoot, model, systemPrompt, agentOptions.Context);
            innerWriter  = await SessionContentStoreWriter
                                .OpenExistingAsync(store, normalizedId, knownSecrets, ownsStore : false, cancellationToken)
                                .ConfigureAwait(false);
            lockedWriter = new SessionContentLockedWriter(innerWriter, lockStream);
            return new ChatSessionHost(
                restored.Session, restored.Context, agentOptions, modelClient, tools, systemPrompt,
                permissions     : permissions,
                approver        : approver,
                sessionWriter   : lockedWriter,
                needsInspection : restored.NeedsInspection);
        }
        catch
        {
            if (lockedWriter is not null)
                lockedWriter.Dispose();
            else if (innerWriter is not null)
            {
                innerWriter.Dispose();
                lockStream.Dispose();
            }
            else
                lockStream.Dispose();
            throw;
        }
    }

#if DEBUG
    internal const string ProbeArgument = "--r3d-v3-probe";

    private static readonly HashSet<string> AllowedProbeModes = new(StringComparer.Ordinal)
    {
        "hold-and-write",
        "crash-hold",
        "crash-after-tool-side-effect",
        "try-open-expect-locked",
        "resume-and-write"
    };

    /// <summary>
    ///     <para>仅供 Debug 下 R3-D 真实双进程验收使用的受控隔离探针；所有路径均从单一临时根派生并先校验参数。</para>
    ///     <para>Controlled isolated probe for Debug R3-D dual-process verification; derives all paths from one temp root and validates args first.</para>
    /// </summary>
    internal static async Task<int> RunProbeAsync(string[] args)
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

        var storeDir    = R3DProbePaths.EnsureChildPath(fullRoot, "isolated-store");
        var workDir     = R3DProbePaths.EnsureChildPath(fullRoot, "workspace");
        var effectsDir  = R3DProbePaths.EnsureChildPath(fullRoot, "effects");
        var readyFile   = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.ready");
        var releaseFile = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.release");
        var markerFile  = R3DProbePaths.EnsureChildPath(effectsDir, "side-effect-marker.txt");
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

        if (mode == "try-open-expect-locked")
        {
            try
            {
                using var _ = await OpenHostAsync(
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
                $"cli-{mode}-reply",
                onEnterComplete : async ct =>
                {
                    await WriteExclusiveAtomicAsync(readyFile, $"ACTIVE:{mode}").ConfigureAwait(false);
                    await WaitForFileAsync(releaseFile, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                });
            var host = await OpenHostAsync(
                store, workDir, model, options, barrierClient, new ToolRegistry([]),
                prompt, sessionId : sessionId, cancellationToken : CancellationToken.None).ConfigureAwait(false);
            try
            {
                var sessionFile = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.session");
                await WriteExclusiveAtomicAsync(sessionFile, host.Session.Id).ConfigureAwait(false);
                var run = await host.SubmitTurnAsync($"cli {mode}", CancellationToken.None).ConfigureAwait(false);
                if (run.Result?.Status != AgentStatus.Completed)
                {
                    await Console.Error.WriteLineAsync($"Run failed: {run.Result?.Error}").ConfigureAwait(false);
                    return 3;
                }

                if (mode == "crash-hold")
                {
                    // 模拟异常退出：不释放托管锁句柄，由操作系统内核在进程终止时释放。
                    Environment.Exit(99);
                }
                return 0;
            }
            finally
            {
                host.Dispose();
            }
        }

        if (mode == "crash-after-tool-side-effect")
        {
            var tool        = new ProbeCrashSideEffectTool(markerFile);
            var toolClient  = new ScriptedToolCrashClient(tool.Definition.Name);
            var permissions = new PermissionEngine(workDir, resourcePolicy : new ProbeWorkspaceResourcePolicy(workDir));
            permissions.SetApprovalMode(SessionApprovalMode.HumanApproval);
            var approvedFile = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.approved");
            var approver     = new ProbeApproveOnce(approvedFile);
            var host = await OpenHostAsync(
                store, workDir, model, options, toolClient, new ToolRegistry([tool]),
                prompt, sessionId : sessionId, approvalMode : SessionApprovalMode.HumanApproval,
                permissions : permissions, approver : approver,
                cancellationToken : CancellationToken.None).ConfigureAwait(false);
            try
            {
                var sessionFile = R3DProbePaths.EnsureChildPath(fullRoot, $"{tag}.session");
                await WriteExclusiveAtomicAsync(sessionFile, host.Session.Id).ConfigureAwait(false);
                var run = await host.SubmitTurnAsync("cli crash tool", CancellationToken.None).ConfigureAwait(false);
                await Console.Error.WriteLineAsync($"ERROR: expected crash exit 99 during side-effect tool. status={run.Result?.Status}, error={run.Result?.Error}").ConfigureAwait(false);
                return 5;
            }
            finally
            {
                host.Dispose();
            }
        }

        if (mode == "resume-and-write")
        {
            using var host = await OpenHostAsync(
                store, workDir, model, options, new ProbeChatClient("cli-resumed-reply"), new ToolRegistry([]),
                prompt, sessionId : sessionId, cancellationToken : CancellationToken.None).ConfigureAwait(false);
            var run = await host.SubmitTurnAsync("cli resume", CancellationToken.None).ConfigureAwait(false);
            if (run.Result?.Status != AgentStatus.Completed)
            {
                await Console.Error.WriteLineAsync($"Resume run failed: {run.Result?.Error}").ConfigureAwait(false);
                return 4;
            }

            await WriteExclusiveAtomicAsync(readyFile, host.Session.Id).ConfigureAwait(false);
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

    private sealed class ScriptedToolCrashClient(string toolName) : IChatCompletionClient
    {
        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new ChatStreamEvent
            {
                Kind                   = ChatStreamEventKind.ToolCallDelta,
                ToolCallIndex          = 0,
                ToolCallId             = "call_crash_1",
                ToolCallFunctionName   = toolName,
                ToolCallArgumentsDelta = "{}"
            };
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "tool_calls" };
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

    private sealed class ProbeApproveOnce(string? approvedFile = null) : IApprovalProvider
    {
        public int CallCount { get; private set; }

        public async Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (approvedFile is not null)
                await WriteExclusiveAtomicAsync(approvedFile, $"approved:{CallCount}").ConfigureAwait(false);
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        }
    }

    private sealed class ProbeCrashSideEffectTool(string markerFile) : ITool
    {
        public ToolDefinition Definition { get; } = new()
        {
            Name        = "r3d_probe_marker",
            Description = "Writes one isolated marker line then crashes before Tx B.",
            Parameters  = new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }
        };

        public ToolPreparation Prepare(ChatToolCall call) => new()
        {
            ToolName    = Definition.Name,
            CallId      = call.Id,
            Arguments   = new System.Text.Json.Nodes.JsonObject(),
            Capability  = "filesystem.write",
            Summary     = "write isolated probe marker",
            TargetPaths = [markerFile]
        };

        public async Task<ToolResult> ExecuteAsync(
            ToolPreparation preparation, CancellationToken cancellationToken)
        {
            await using (var fs = new FileStream(markerFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(fs))
            {
                await writer.WriteLineAsync($"exec:{DateTimeOffset.UtcNow:O}").ConfigureAwait(false);
            }
            // 模拟事务 A 已提交、工具已执行一次、事务 B 未结算前的异常退出。
            Environment.Exit(99);
            return new ToolResult { Succeeded = true, Content = "unreachable" };
        }
    }
#endif
}
