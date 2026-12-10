using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>
///         持久宿主命令规则的可信宿主服务：统一负责规则加载、观察撤销持久化、生效态评估、匹配、
///         冻结对象差异提案构建、跨进程锁保护的基线提交、可信确认记录同步、审计记录以及派发启动锁协调。
///     </para>
///     <para>
///         Trusted host service for persistent host command rules: loads rules, persists observed revocations,
///         evaluates effective status, matches frozen invocations, builds normalized diff proposals with frozen
///         target identities, commits under a cross-process lock with baseline and identity checks, writes audit
///         records, and coordinates dispatch start locking.
///     </para>
/// </summary>
public sealed class PersistentCommandRuleService
{
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>>
        PendingRevokedConfirmationsByConfig = new(OperatingSystem.IsWindows()
                                                      ? StringComparer.OrdinalIgnoreCase
                                                      : StringComparer.Ordinal);

    // 内层字典仅在对应规则文件的跨进程锁内访问。
    private static readonly ConcurrentDictionary<string, Dictionary<string, (Guid? Ledger, Guid? Rule)>>
        PendingRuleRevocationsByFile = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly TimeProvider _clock;
    private readonly string       _rulesFilePath;
    private readonly string       _userConfigPath;

    public PersistentCommandRuleService(string userConfigPath, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userConfigPath);
        _userConfigPath = Path.GetFullPath(userConfigPath);
        _rulesFilePath  = PersistentCommandRuleStore.GetDefaultRulesFilePath(_userConfigPath);
        _clock          = clock ?? TimeProvider.System;
    }

    public string UserConfigPath => _userConfigPath;
    public string RulesDirectory => PersistentCommandRuleStore.GetRulesDirectory(_userConfigPath);
    public string RulesFilePath  => _rulesFilePath;
    public string AuditFilePath  => PersistentCommandRuleStore.GetAuditFilePath(_rulesFilePath);

    /// <summary>
    ///     <para>
    ///         仅供测试：在首次基线检查之后、最终原子替换之前调用的钩子，用于验证替换前的并发手工编辑复核。
    ///         生产路径不设置该钩子。
    ///     </para>
    ///     <para>
    ///         Test-only hook invoked after the first baseline check and before the final atomic replace, used to
    ///         verify the pre-replace concurrent-edit recheck. Production paths never set it.
    ///     </para>
    /// </summary>
    internal Action? BeforeAtomicReplaceHookForTests { get; set; }

    internal Action? BeforeRuleReevaluationForTests { get; set; }

    /// <summary>
    ///     <para>获取与规则提交共用的跨进程锁；规则驱动的宿主进程启动须持锁直到进程完成启动。</para>
    ///     <para>
    ///         Acquires the cross-process lock shared with rule commits; rule-authorized host process starts
    ///         hold this lock until process start completes.
    ///     </para>
    /// </summary>
    public Task<FileStream> AcquireExecutionLockAsync(CancellationToken cancellationToken) =>
        PersistentCommandRuleStore.OpenLockAsync(_rulesFilePath, cancellationToken);

    /// <summary>
    ///     <para>在跨进程规则锁内异步成对读取规则文件与可信确认记录，持久化观察到的外部撤销，并评估每条规则的当前生效状态。</para>
    ///     <para>
    ///         Asynchronously loads the rules file and trusted confirmations as a consistent pair under the
    ///         cross-process rule lock, persists observed external revocations, and evaluates each rule's status.
    ///     </para>
    /// </summary>
    public async Task<PersistentCommandRuleLoadResult> LoadAsync(CancellationToken cancellationToken)
    {
        FileStream fileLock;
        try
        {
            fileLock = await PersistentCommandRuleStore.OpenLockAsync(_rulesFilePath, cancellationToken)
                                                       .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, ex.Message);
        }

        await using (fileLock)
        {
            string? json;
            try
            {
                json = await PersistentCommandRuleStore.ReadRulesJsonAsync(_rulesFilePath, cancellationToken)
                                                       .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, ex.Message);
            }

            PersistentCommandRuleSet ruleSet;
            try
            {
                ruleSet = PersistentCommandRuleStore.ParseRulesJson(json, _rulesFilePath);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.InvalidRulesFile, ex.Message);
            }

            IReadOnlyList<PersistentCommandRuleConfirmation> trustedConfirmations;
            try
            {
                var config = await UserConfigStore.LoadAsync(_userConfigPath, cancellationToken).ConfigureAwait(false);
                trustedConfirmations = config.Settings?.Permissions?.CommandRuleConfirmations ?? [];
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                // 用户配置 JSON 损坏同样按 fail-closed 处理：撤回全部规则授权并回落普通审批，
                // 不让解析异常从权限匹配路径冒出。
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other,
                                         $"Could not load trusted rule confirmations from '{_userConfigPath}': {ex.Message}",
                                         ruleSet);
            }

            var (ledger, ledgerError) = await PersistentCommandRuleStore.ReadRevocationLedgerStateAsync(
                _rulesFilePath, cancellationToken).ConfigureAwait(false);
            return await EvaluateLoadedRulesLockedAsync(ruleSet, trustedConfirmations, ledger, ledgerError,
                                                        cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     <para>在跨进程规则锁内同步成对读取规则文件与可信确认记录，供同步权限求值与派发复核路径使用；读取或校验失败按 fail-closed 返回空生效集。</para>
    ///     <para>
    ///         Synchronously loads rules and confirmations as a consistent pair under the cross-process rule lock
    ///         for evaluation and dispatch revalidation; fails closed with no active rules on any error.
    ///     </para>
    /// </summary>
    public PersistentCommandRuleLoadResult LoadSync(bool lockAlreadyHeld = false)
    {
        FileStream? fileLock = null;
        if (!lockAlreadyHeld)
        {
            try
            {
                fileLock = PersistentCommandRuleStore.OpenLockSync(_rulesFilePath);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, ex.Message);
            }
        }

        using (fileLock)
        {
            string? json;
            try
            {
                json = PersistentCommandRuleStore.ReadRulesJsonSync(_rulesFilePath);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, ex.Message);
            }

            PersistentCommandRuleSet ruleSet;
            try
            {
                ruleSet = PersistentCommandRuleStore.ParseRulesJson(json, _rulesFilePath);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.InvalidRulesFile, ex.Message);
            }

            IReadOnlyList<PersistentCommandRuleConfirmation> trustedConfirmations;
            try
            {
                var config = UserConfigStore.LoadAsync(_userConfigPath, CancellationToken.None).GetAwaiter().GetResult();
                trustedConfirmations = config.Settings?.Permissions?.CommandRuleConfirmations ?? [];
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
            {
                return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other,
                                         $"Could not load trusted rule confirmations from '{_userConfigPath}': {ex.Message}",
                                         ruleSet);
            }

            var (ledger, ledgerError) = PersistentCommandRuleStore.ReadRevocationLedgerState(_rulesFilePath);
            return EvaluateLoadedRulesLockedAsync(ruleSet, trustedConfirmations, ledger, ledgerError, CancellationToken.None)
                  .GetAwaiter().GetResult();
        }
    }

    private async Task<PersistentCommandRuleLoadResult> EvaluateLoadedRulesLockedAsync(
        PersistentCommandRuleSet ruleSet, IReadOnlyList<PersistentCommandRuleConfirmation> trustedConfirmations,
        PersistentCommandRuleStore.RevocationLedger? ledger, string? ledgerError, CancellationToken cancellationToken)
    {
        IReadOnlyList<PersistentCommandRuleConfirmation> eligible = ledger is null
            ? []
            : trustedConfirmations.Where(c => ledger.IsConfirmationCurrent(c.ConfirmationId, c.RuleId)).ToArray();

        // 账本不可读时只处理规则文本与既有待撤记录，不核查任何目标身份或内容。
        var observedCandidates = ledger is null ? trustedConfirmations : eligible;
        var activeRevisions = ruleSet.Rules.ToDictionary(r => r.Id, GetActiveRevision, StringComparer.Ordinal);
        var stale = observedCandidates.Where(c => activeRevisions.GetValueOrDefault(c.RuleId) != c.RuleRevision).ToArray();
        var ruleChanges = ledger is null ? [] : PlanObservedRuleRevocations(ledger, activeRevisions, stale);
        var changedRules = ruleChanges.Select(change => change.RuleId).ToHashSet(StringComparer.Ordinal);
        var pendingIds = stale.Select(c => c.ConfirmationId).ToHashSet(StringComparer.Ordinal);
        pendingIds.UnionWith(eligible.Where(c => changedRules.Contains(c.RuleId)).Select(c => c.ConfirmationId));
        pendingIds.UnionWith(trustedConfirmations.Where(c => IsPendingRevocation(c.ConfirmationId) ||
                                                            ledger?.Ids.Contains(c.ConfirmationId) == true)
                                                 .Select(c => c.ConfirmationId));

        RecordPendingRevocations(pendingIds);
        var evaluated = EvaluateRuleSet(ruleSet, eligible, out var driftedIds);
        pendingIds.UnionWith(driftedIds);
        var persistenceError = await TryPersistObservedRevocationsLockedAsync(ruleSet, trustedConfirmations, pendingIds,
                                                                             ruleChanges, cancellationToken)
                                  .ConfigureAwait(false);

        if (ledger is null)
            return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.RevocationLedgerUnreadable,
                                     $"Revocation ledger is unreadable: {ledgerError}", ruleSet);
        if (persistenceError is not null)
            return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, persistenceError, ruleSet);
        if (pendingIds.Count == 0 && ruleChanges.Length == 0) return evaluated;

        BeforeRuleReevaluationForTests?.Invoke();
        var remaining = eligible.Where(c => !pendingIds.Contains(c.ConfirmationId)).ToArray();
        var reevaluated = EvaluateRuleSet(ruleSet, remaining, out var lateDrifts);
        if (lateDrifts.Count == 0) return reevaluated;

        persistenceError = await TryPersistObservedRevocationsLockedAsync(ruleSet, remaining, lateDrifts, [],
                                                                         cancellationToken).ConfigureAwait(false);
        if (persistenceError is not null)
            return CreateLoadFailure(PersistentCommandRuleLoadFailureKind.Other, persistenceError, ruleSet);

        // 第二次观察到的漂移已持久撤销，直接更新展示状态，最多进行两次身份检查。
        return reevaluated with
        {
            Entries = reevaluated.Entries.Select(e =>
                e.Confirmation is { } c && lateDrifts.Contains(c.ConfirmationId)
                    ? e with
                    {
                        Status = PersistentCommandRuleStatus.PendingConfirmation,
                        Confirmation = null,
                        Diagnostic = "Rule has not been confirmed."
                    }
                    : e).ToArray()
        };
    }

    private PersistentCommandRuleLoadResult CreateLoadFailure(
        PersistentCommandRuleLoadFailureKind failureKind, string fileError, PersistentCommandRuleSet? ruleSet = null)
    {
        var revision = ruleSet is null ? string.Empty : PersistentCommandRuleStore.ComputeFileRevision(ruleSet);
        return new PersistentCommandRuleLoadResult(_rulesFilePath, revision, [], fileError) { FailureKind = failureKind };
    }

    /// <summary>
    ///     <para>返回当前工作区内已生效的持久命令规则列表，供模型提示与界面展示。</para>
    ///     <para>Returns active persistent command rules for the specified workspace for model hints and UI display.</para>
    /// </summary>
    public IReadOnlyList<PersistentCommandRuleEntry> GetActiveForWorkspace(string workspaceRoot)
    {
        var loaded = LoadSync();
        if (!loaded.IsValid) return [];

        var workspaceIdentity = ResolveWorkspaceIdentity(workspaceRoot);
        if (workspaceIdentity is null) return [];

        return loaded.Entries
                     .Where(entry => entry.Status == PersistentCommandRuleStatus.Active &&
                                     entry.Confirmation?.WorkspaceIdentity is { } confirmedRoot &&
                                     PersistentCommandExecutableResolver.MatchesIdentity(workspaceIdentity, confirmedRoot))
                     .ToArray();
    }

    /// <summary>
    ///     <para>
    ///         对宿主直接进程调用执行实时规则匹配：先核对工作区、工作目录最终路径与参数是否命中已确认的活动规则，
    ///         仅在命中候选规则后才校验可执行文件身份与内容哈希，避免读取或哈希未确认的宿主文件。
    ///     </para>
    ///     <para>
    ///         Matches a host direct invocation against active confirmed rules: checks workspace, canonical working
    ///         directory, and arguments first, and verifies the executable identity and SHA-256 only against a
    ///         confirmed candidate rule so unconfirmed host files are never read or hashed.
    ///     </para>
    /// </summary>
    public PersistentCommandRuleMatch? TryMatchHostDirect(
        string workspaceRoot, PreparedProcessExecution execution,
        string? expectedRuleId = null, string? expectedRuleRevision = null,
        string? expectedConfirmationId = null, bool lockAlreadyHeld = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(execution);

        // 解释器、脚本、管道与 mode=shell 永远不参与持久命令规则匹配。
        if (execution.RawCmdCommand is not null) return null;

        var loaded = LoadSync(lockAlreadyHeld);
        if (!loaded.IsValid || loaded.Entries.Count == 0) return null;

        var workspaceIdentity = ResolveWorkspaceIdentity(workspaceRoot);
        if (workspaceIdentity is null) return null;
        var workspaceFinal = workspaceIdentity.FinalPath;

        var workingDirIdentity = SandboxFinalPathResolver.TryResolveDirectoryIdentity(execution.WorkingDirectory);
        if (workingDirIdentity is null || !Workspace.IsInside(workspaceFinal, workingDirIdentity.FinalPath))
            return null;

        var candidateExecutable = !string.IsNullOrWhiteSpace(execution.ResolvedExecutable)
            ? execution.ResolvedExecutable
            : execution.Executable;

        foreach (var entry in loaded.Entries)
        {
            if (entry.Status != PersistentCommandRuleStatus.Active || entry.Confirmation is not { } confirmation)
                continue;

            if (expectedRuleId is not null && !string.Equals(entry.Rule.Id, expectedRuleId, StringComparison.Ordinal))
                continue;
            if (expectedRuleRevision is not null &&
                !string.Equals(entry.Revision, expectedRuleRevision, StringComparison.Ordinal))
                continue;
            if (expectedConfirmationId is not null &&
                !string.Equals(confirmation.ConfirmationId, expectedConfirmationId, StringComparison.Ordinal))
                continue;

            if (confirmation.WorkspaceIdentity is not { } confirmedRoot ||
                !PersistentCommandExecutableResolver.MatchesIdentity(workspaceIdentity, confirmedRoot))
                continue;
            if (!string.Equals(confirmation.WorkingDirectoryFinalPath, workingDirIdentity.FinalPath, PathComparison))
                continue;
            // 目录身份必须与确认记录一致：同路径替换工作子目录后，新目录不得复用旧确认。
            if (!TryGetConfirmedWorkingDirectoryIdentity(confirmation, out var confirmedWorkingDirIdentity) ||
                !PersistentCommandExecutableResolver.MatchesIdentity(workingDirIdentity,
                                                                     confirmedWorkingDirIdentity))
                continue;

            if (!ArgumentsMatch(entry.Rule.Match, entry.Rule.Arguments, execution.Arguments))
                continue;

            var confirmedIdentity = new SandboxFileIdentity(confirmation.ExecutableFinalPath,
                                                            confirmation.ExecutableVolumeSerialNumber,
                                                            confirmation.ExecutableFileIndexHigh,
                                                            confirmation.ExecutableFileIndexLow);
            if (!PersistentCommandExecutableResolver.TryVerifyAgainstConfirmation(
                    candidateExecutable, workingDirIdentity.FinalPath, confirmedIdentity,
                    confirmation.ExecutableSha256, out var liveExecutable) ||
                liveExecutable is null)
                continue;

            if (execution.ExecutableIdentity is { } frozenIdentity &&
                !PersistentCommandExecutableResolver.MatchesIdentity(liveExecutable.Identity, frozenIdentity))
                continue;
            if (!string.IsNullOrWhiteSpace(execution.ExecutableSha256) &&
                !string.Equals(liveExecutable.Sha256, execution.ExecutableSha256, StringComparison.Ordinal))
                continue;

            return new PersistentCommandRuleMatch(entry.Rule, entry.Revision, confirmation,
                                                  liveExecutable.Path, liveExecutable.Identity,
                                                  liveExecutable.Sha256, workspaceFinal,
                                                  workingDirIdentity.FinalPath, workingDirIdentity);
        }

        return null;
    }

    /// <summary>
    ///     <para>
    ///         评估规则集并回传本次新观察到的身份漂移确认 ID；已记录过的漂移不重复计入。
    ///     </para>
    ///     <para>
    ///         Evaluates the rule set and returns the identity-drift confirmation IDs first observed in this
    ///         evaluation; already-recorded drifts are not counted twice.
    ///     </para>
    /// </summary>
    private PersistentCommandRuleLoadResult EvaluateRuleSet(
        PersistentCommandRuleSet ruleSet, IReadOnlyList<PersistentCommandRuleConfirmation> confirmations,
        out HashSet<string> newlyDrifted)
    {
        newlyDrifted         = new HashSet<string>(StringComparer.Ordinal);
        var confirmationById = confirmations.ToDictionary(c => c.RuleId, StringComparer.Ordinal);
        var entries          = new List<PersistentCommandRuleEntry>(ruleSet.Rules.Count);
        foreach (var rule in ruleSet.Rules)
        {
            var revision = PersistentCommandRuleStore.ComputeRuleRevision(rule);
            confirmationById.TryGetValue(rule.Id, out var confirmation);

            if (!rule.Enabled)
            {
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.Disabled,
                                                           null, "Rule is disabled."));
                continue;
            }

            if (confirmation is not null && IsPendingRevocation(confirmation.ConfirmationId))
            {
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.PendingConfirmation,
                                                           null,
                                                           "Rule confirmation was revoked after observing external changes (pending persistence)."));
                continue;
            }

            if (confirmation is null || !string.Equals(confirmation.RuleRevision, revision, StringComparison.Ordinal))
            {
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.PendingConfirmation,
                                                           null,
                                                           confirmation is null
                                                               ? "Rule has not been confirmed."
                                                               : "Rule content changed since last confirmation."));
                continue;
            }

            if (confirmation.WorkspaceIdentity is not { } confirmedRoot)
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.PendingConfirmation,
                                                           null, "Workspace root identity was never bound. Confirm the rule again."));
                continue;
            }

            var workspaceIdentity = ResolveWorkspaceIdentity(rule.WorkspaceRoot);
            if (workspaceIdentity is null ||
                !PersistentCommandExecutableResolver.MatchesIdentity(workspaceIdentity, confirmedRoot))
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.WorkspaceChanged,
                                                           confirmation,
                                                           "Workspace root identity or final path changed since confirmation."));
                continue;
            }

            var combinedWorkingDir = Path.GetFullPath(Path.Combine(rule.WorkspaceRoot, rule.WorkingDirectory));
            var workingDirIdentity = ResolveDirectoryIdentity(combinedWorkingDir);
            if (workingDirIdentity is null                                          ||
                !Workspace.IsInside(workspaceIdentity.FinalPath, workingDirIdentity.FinalPath) ||
                !string.Equals(workingDirIdentity.FinalPath, confirmation.WorkingDirectoryFinalPath, PathComparison))
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.WorkspaceChanged,
                                                           confirmation,
                                                           "Working directory is missing, escapes workspace, or resolved to a different final path."));
                continue;
            }

            // 目录身份未绑定（旧记录）或与冻结身份不一致时规则不生效，需重新确认。
            if (!TryGetConfirmedWorkingDirectoryIdentity(confirmation, out var confirmedWorkingDirIdentity) ||
                !PersistentCommandExecutableResolver.MatchesIdentity(workingDirIdentity, confirmedWorkingDirIdentity))
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.WorkspaceChanged,
                                                           confirmation,
                                                           "Working directory file identity changed or was never bound since confirmation."));
                continue;
            }

            // 先按最终落点与文件身份核对，仅当身份仍等于确认记录时才读内容哈希：
// 不在身份已变更的路径上读取未核准的文件。
            var expectedIdentity = new SandboxFileIdentity(confirmation.ExecutableFinalPath,
                                                           confirmation.ExecutableVolumeSerialNumber,
                                                           confirmation.ExecutableFileIndexHigh,
                                                           confirmation.ExecutableFileIndexLow);
            if (!PersistentCommandExecutableResolver.TryResolveFileIdentityForRuleIdentity(
                    rule.Executable, out var liveIdentity, out var identityError) ||
                liveIdentity is null)
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.ExecutableIdentityChanged,
                                                           confirmation,
                                                           identityError ?? "Executable could not be verified."));
                continue;
            }

            if (!PersistentCommandExecutableResolver.MatchesIdentity(liveIdentity, expectedIdentity))
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.ExecutableIdentityChanged,
                                                           confirmation,
                                                           "Executable final path or file identity changed since confirmation."));
                continue;
            }

            if (!PersistentCommandExecutableResolver.TryVerifyAgainstConfirmation(
                    rule.Executable, null, expectedIdentity, confirmation.ExecutableSha256, out var resolvedExec) ||
                resolvedExec is null)
            {
                newlyDrifted.Add(confirmation.ConfirmationId);
                entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.ExecutableIdentityChanged,
                                                           confirmation,
                                                           "Executable content hash changed since confirmation."));
                continue;
            }

            entries.Add(new PersistentCommandRuleEntry(rule, revision, PersistentCommandRuleStatus.Active,
                                                       confirmation, null));
        }

        return new PersistentCommandRuleLoadResult(_rulesFilePath,
                                                   PersistentCommandRuleStore.ComputeFileRevision(ruleSet),
                                                   entries);
    }


    private bool IsPendingRevocation(string confirmationId) =>
        PendingRevokedConfirmationsByConfig.TryGetValue(_userConfigPath, out var set) &&
        set.ContainsKey(confirmationId);

    private void RecordPendingRevocations(HashSet<string> ids)
    {
        if (ids.Count == 0) return;

        var pending = PendingRevokedConfirmationsByConfig.GetOrAdd(_userConfigPath,
            static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));
        foreach (var id in ids) pending[id] = 0;
    }

    private PersistentCommandRuleStore.RuleRevocationChange[] PlanObservedRuleRevocations(
        PersistentCommandRuleStore.RevocationLedger ledger, IReadOnlyDictionary<string, string?> activeRevisions,
        IReadOnlyList<PersistentCommandRuleConfirmation> stale)
    {
        var changed = ledger.RuleStates.Where(pair => pair.Value.ActiveRevision != activeRevisions.GetValueOrDefault(pair.Key))
                           .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);
        // 旧账本没有记录规则定义，当前代次的可信确认可以提供首次撤销依据。
        changed.UnionWith(stale.Select(c => c.RuleId)
                               .Where(id => !ledger.RuleStates.ContainsKey(id) && PersistentCommandRuleStore.IsValidRuleId(id)));

        if (PendingRuleRevocationsByFile.TryGetValue(_rulesFilePath, out var pending))
        {
            foreach (var (ruleId, generation) in pending)
                if (generation == (ledger.Generation, ledger.RuleStates.GetValueOrDefault(ruleId)?.Generation))
                    changed.Add(ruleId);
        }

        if (changed.Count == 0)
        {
            PendingRuleRevocationsByFile.TryRemove(_rulesFilePath, out _);
            return [];
        }

        pending ??= PendingRuleRevocationsByFile.GetOrAdd(_rulesFilePath, static _ => new(StringComparer.Ordinal));
        var changes = changed.Select(id => ledger.PlanRuleChange(id, activeRevisions.GetValueOrDefault(id), revoke: true))
                             .ToArray();
        foreach (var change in changes)
            pending[change.RuleId] = (ledger.Generation, change.Before?.Generation);
        return changes;
    }

    private static string? GetActiveRevision(PersistentCommandRule? rule) =>
        rule is { Enabled: true } ? PersistentCommandRuleStore.ComputeRuleRevision(rule) : null;

    private async Task<string?> TryPersistObservedRevocationsLockedAsync(
        PersistentCommandRuleSet ruleSet, IReadOnlyList<PersistentCommandRuleConfirmation> confirmations,
        HashSet<string> ids, PersistentCommandRuleStore.RuleRevocationChange[] ruleChanges,
        CancellationToken cancellationToken)
    {
        if (ids.Count == 0 && ruleChanges.Length == 0) return null;

        RecordPendingRevocations(ids);
        var removed = confirmations.Where(c => ids.Contains(c.ConfirmationId)).ToArray();
        var ledgerError = await TryWriteLedgerAsync(ids, ruleChanges, cancellationToken).ConfigureAwait(false);
        if (ledgerError is null && ruleChanges.Length > 0)
            PendingRuleRevocationsByFile.TryRemove(_rulesFilePath, out _);

        var settingsError = removed.Length == 0
            ? null
            : await TryRemoveConfirmationsAsync(removed, cancellationToken).ConfigureAwait(false);
        if (ledgerError is null && settingsError is null)
            ClearPendingRevocations(ids);

        var fileRevision = PersistentCommandRuleStore.ComputeFileRevision(ruleSet);
        var outcome = ledgerError is null && settingsError is null ? "revoked" : "revoke-not-persisted";
        var note = BuildRevocationNote(ledgerError, settingsError);
        foreach (var change in ruleChanges)
            await TryAppendAuditLockedAsync("revoke-rule-observed", change.RuleId, change.After.ActiveRevision,
                                            fileRevision, null, "external-json", outcome, note).ConfigureAwait(false);
        foreach (var confirmation in removed)
            await TryAppendAuditLockedAsync("revoke-observed", confirmation.RuleId, confirmation.RuleRevision,
                                            fileRevision, confirmation.ConfirmationId, "external-json", outcome, note)
                .ConfigureAwait(false);

        // 账本成功时，留在可信设置中的旧确认也已无法匹配。
        if (ledgerError is null) return null;

        var detail = settingsError is null
            ? $"the cross-process ledger could not be written ({ledgerError})"
            : $"neither the cross-process ledger nor the trusted settings could be written " +
              $"(ledger: {ledgerError}; settings: {settingsError})";
        return $"Observed revocation is NOT fully persisted: {detail}. " +
               "This process keeps rejecting the old confirmation, but another process or a restart " +
               "may still accept it until persistence succeeds.";
    }

    private async Task<string?> TryWriteLedgerAsync(
        HashSet<string> ids, PersistentCommandRuleStore.RuleRevocationChange[] ruleChanges,
        CancellationToken cancellationToken)
    {
        try
        {
            await PersistentCommandRuleStore.RecordRuleRevocationsLockedAsync(_rulesFilePath, ruleChanges, ids,
                                                                              cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    ///     <para>尝试从可信设置删除指定确认；成功返回 null，失败返回错误描述。</para>
    ///     <para>Attempts to remove the given confirmations from trusted settings; null on success, otherwise the error text.</para>
    /// </summary>
    private async Task<string?> TryRemoveConfirmationsAsync(
        IReadOnlyList<PersistentCommandRuleConfirmation> removed, CancellationToken cancellationToken)
    {
        try
        {
            var ids     = removed.Select(c => c.ConfirmationId).ToHashSet(StringComparer.Ordinal);
            var current = await UserConfigStore.LoadAsync(_userConfigPath, cancellationToken).ConfigureAwait(false);
            var list    = (current.Settings?.Permissions?.CommandRuleConfirmations ?? [])
                         .Where(c => !ids.Contains(c.ConfirmationId))
                         .ToList();
            await SaveConfirmationsListAsync(current, list, cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                       or JsonException)
        {
            return ex.Message;
        }
    }

    private static string BuildRevocationNote(string? ledgerError, string? settingsError) =>
        ledgerError is null && settingsError is null
            ? "Persisted revocation after observing manual disable, delete, or edit."
            : $"Revocation persistence incomplete (ledger: {ledgerError ?? "ok"}; settings: {settingsError ?? "ok"}).";

    private void ClearPendingRevocations(IEnumerable<string> confirmationIds)
    {
        if (!PendingRevokedConfirmationsByConfig.TryGetValue(_userConfigPath, out var set)) return;
        foreach (var id in confirmationIds) set.TryRemove(id, out _);
    }

    private async Task SyncConfirmationAsync(
        string ruleId, PersistentCommandRuleConfirmation? confirmation, CancellationToken cancellationToken)
    {
        var currentConfig      = await UserConfigStore.LoadAsync(_userConfigPath, cancellationToken).ConfigureAwait(false);
        var currentPermissions = currentConfig.Settings?.Permissions ?? new PermissionSettings();
        var list = (currentPermissions.CommandRuleConfirmations ?? [])
                  .Where(c => !string.Equals(c.RuleId, ruleId, StringComparison.Ordinal))
                  .ToList();
        if (confirmation is not null) list.Add(confirmation);

        await SaveConfirmationsListAsync(currentConfig, list, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveConfirmationsListAsync(
        UserConfig currentConfig, List<PersistentCommandRuleConfirmation> list, CancellationToken cancellationToken)
    {
        var updatedConfig = WithCommandRuleConfirmations(currentConfig, list);
        await UserConfigStore.SaveAsync(_userConfigPath, updatedConfig, currentConfig, cancellationToken)
                             .ConfigureAwait(false);
    }

    private static UserConfig WithCommandRuleConfirmations(
        UserConfig currentConfig, List<PersistentCommandRuleConfirmation> list)
    {
        var currentPermissions = currentConfig.Settings?.Permissions ?? new PermissionSettings();
        var updatedPermissions = currentPermissions with
        {
            CommandRuleConfirmations = list.Count == 0 ? null : list
        };
        var updatedSettings = (currentConfig.Settings ?? new UserConfigSettings()) with
        {
            Permissions = updatedPermissions
        };
        return currentConfig with { Settings = updatedSettings };
    }

    /// <summary>
    ///     <para>清除可信设置中的全部命令规则确认记录，返回实际撤销的确认数量。</para>
    ///     <para>Clears every command-rule confirmation from trusted settings and returns how many were revoked.</para>
    /// </summary>
    private async Task<int> ClearAllConfirmationsAsync(
        CancellationToken cancellationToken, bool strictConfigAccess = false)
    {
        var currentConfig = await UserConfigStore.LoadAsync(_userConfigPath, cancellationToken, strictConfigAccess)
                                                 .ConfigureAwait(false);
        if (currentConfig.Settings?.Permissions?.CommandRuleConfirmations is not { Count: > 0 } confirmations) return 0;

        var updatedPermissions = currentConfig.Settings.Permissions with { CommandRuleConfirmations = null };
        var updatedSettings    = currentConfig.Settings with { Permissions = updatedPermissions };
        var updatedConfig      = currentConfig with { Settings = updatedSettings };
        await UserConfigStore.SaveAsync(_userConfigPath, updatedConfig, currentConfig, cancellationToken)
                             .ConfigureAwait(false);
        return confirmations.Count;
    }

    private async Task<string?> TryAppendAuditLockedAsync(
        string action, string ruleId, string? ruleRevision, string fileRevision,
        string? confirmationId, string source, string outcome, string? note, CancellationToken cancellationToken = default)
    {
        try
        {
            var entry = BuildAuditJson(action, ruleId, ruleRevision, fileRevision, confirmationId, source, outcome, note);
            await PersistentCommandRuleStore.AppendAuditLockedAsync(_rulesFilePath, entry, cancellationToken)
                                            .ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return "Authorization audit was cancelled after the rule change committed.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return ex.Message;
        }
    }

    private JsonObject BuildAuditJson(
        string action, string ruleId, string? ruleRevision, string fileRevision,
        string? confirmationId, string source, string outcome, string? note)
    {
        var entry = new JsonObject
        {
            ["timestampUtc"] = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
            ["kind"]         = "command-rule.authorization-changed",
            ["action"]       = action,
            ["ruleId"]       = ruleId,
            ["fileRevision"] = fileRevision,
            ["source"]       = source,
            ["outcome"]      = outcome
        };
        if (!string.IsNullOrWhiteSpace(ruleRevision)) entry["ruleRevision"] = ruleRevision;
        if (!string.IsNullOrWhiteSpace(confirmationId)) entry["confirmationId"] = confirmationId;
        if (!string.IsNullOrWhiteSpace(note)) entry["note"] = note;
        return entry;
    }

    private static bool ArgumentsMatch(
        PersistentCommandRuleMatchKind match,
        IReadOnlyList<string>          ruleArgs,
        IReadOnlyList<string>          actualArgs)
    {
        if (match == PersistentCommandRuleMatchKind.Exact)
        {
            if (ruleArgs.Count != actualArgs.Count) return false;
        }
        else
        {
            if (actualArgs.Count < ruleArgs.Count) return false;
        }

        for (var i = 0; i < ruleArgs.Count; i++)
            if (!string.Equals(ruleArgs[i], actualArgs[i], StringComparison.Ordinal))
                return false;
        return true;
    }

    /// <summary>
    ///     <para>
    ///         从确认记录还原冻结的工作目录身份；卷序列号与文件索引任一缺失视为未绑定，
    ///         返回 false，使旧记录与外部编辑不能命中规则。
    ///     </para>
    ///     <para>
    ///         Reconstructs the frozen working-directory identity from a confirmation record; any missing
    ///         volume serial or file index counts as unbound and returns false, so legacy records and external
    ///         edits never match.
    ///     </para>
    /// </summary>
    private static bool TryGetConfirmedWorkingDirectoryIdentity(
        PersistentCommandRuleConfirmation confirmation, out SandboxFileIdentity identity)
    {
        identity = null!;
        if (confirmation.WorkingDirectoryVolumeSerialNumber is not { } volumeSerial ||
            confirmation.WorkingDirectoryFileIndexHigh is not { } indexHigh           ||
            confirmation.WorkingDirectoryFileIndexLow is not { } indexLow)
            return false;

        identity = new SandboxFileIdentity(confirmation.WorkingDirectoryFinalPath, volumeSerial, indexHigh, indexLow);
        return true;
    }

    private static void VerifyProposalWorkspaceIdentity(string workspaceRoot, SandboxFileIdentity expected)
    {
        var current = ResolveWorkspaceIdentity(workspaceRoot);
        if (current is null || !PersistentCommandExecutableResolver.MatchesIdentity(current, expected))
            throw new InvalidDataException("Workspace root identity changed after confirmation; reload and review the workspace before saving.");
    }

    // 当前仅 Windows 解析器能提供可持久绑定的目录对象身份。
    private static SandboxFileIdentity? ResolveWorkspaceIdentity(string path) =>
        OperatingSystem.IsWindows() ? ResolveDirectoryIdentity(path) : null;

    private static string? ResolveDirectoryFinalPath(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return null;
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return SandboxFinalPathResolver.TryGetFinalDirectoryPath(full);
    }

    /// <summary>
    ///     <para>
    ///         解析目录最终路径与目录身份（卷序列号与文件索引）；路径无效或目录不可访问时返回 null。
    ///     </para>
    ///     <para>
    ///         Resolves the final directory path and its identity (volume serial and file index), returning null
    ///         when the path is invalid or the directory is inaccessible.
    ///     </para>
    /// </summary>
    private static SandboxFileIdentity? ResolveDirectoryIdentity(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return null;
        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return SandboxFinalPathResolver.TryResolveDirectoryIdentity(full);
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
