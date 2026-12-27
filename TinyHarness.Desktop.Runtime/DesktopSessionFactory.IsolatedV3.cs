using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Desktop.Runtime;

public sealed partial class DesktopSessionFactory
{
    /// <summary>
    ///     <para>
    ///         在隔离临时 SQLite v3 业务库上打开或恢复真实 <see cref="DesktopSession" />：
    ///         新建或通过 <see cref="SessionContentResumeReader" /> 严格恢复，并持有跨进程同 Session 执行锁。
    ///         不改动生产默认 JSONL 路径。
    ///     </para>
    ///     <para>
    ///         Opens or resumes a real <see cref="DesktopSession" /> backed by an isolated SQLite v3 business database:
    ///         creates a new session or strictly resumes via <see cref="SessionContentResumeReader" />, holding the
    ///         cross-process same-session execution lock. Production JSONL defaults remain untouched.
    ///     </para>
    /// </summary>
    internal async Task<DesktopSession> OpenIsolatedV3Async(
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
        Func<DesktopApproval?, ValueTask>? onApprovalChanged = null,
        CancellationToken              cancellationToken = default,
        Func<DesktopEvent, ValueTask>?  onEvent           = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(agentOptions);
        ArgumentNullException.ThrowIfNull(modelClient);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);

        var approvals = new DesktopApprovalProvider(onApprovalChanged, text => text);
        var sink = onEvent is null ? null : new DesktopEventSink(onEvent, knownSecrets ?? new Dictionary<string, string>(), true);
        if (sessionId is null)
        {
            var host = new ChatSessionHost(
                workspaceRoot, model, agentOptions, modelClient, tools, systemPrompt,
                permissions          : permissions,
                approver             : approvals,
                events               : sink,
                sessionWriterFactory : sid => SessionContentIsolatedRuntime.CreateLockedWriter(store, sid, knownSecrets));
            try
            {
                if (approvalMode is { } mode)
                    await host.ChangeApprovalModeAsync(mode, cancellationToken).ConfigureAwait(false);
                return new DesktopSession(host, approvals);
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        // 先获取跨进程独占执行锁，再读取严格恢复快照并构造宿主，防止与 CLI 或另一 Desktop 进程并发写同 Session。
        var normalizedId = sessionId.ToLowerInvariant();
        var lockStream   = SessionContentIsolatedRuntime.AcquireSessionLock(store.Database.StoreDirectory, normalizedId);
        SessionContentStoreWriter? innerWriter = null;
        SessionContentLockedWriter? lockedWriter = null;
        ChatSessionHost? resumedHost = null;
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
            resumedHost  = new ChatSessionHost(
                restored.Session, restored.Context, agentOptions, modelClient, tools, systemPrompt,
                permissions     : permissions,
                approver        : approvals,
                events          : sink,
                sessionWriter   : lockedWriter,
                needsInspection : restored.NeedsInspection);
            return new DesktopSession(resumedHost, approvals);
        }
        catch
        {
            if (resumedHost is not null)
                resumedHost.Dispose();
            else if (lockedWriter is not null)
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
}
