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

    /// <summary>
    ///     <para>从通过硬限制检查的宿主直接调用构造「保存为持久规则」提案，并在审批前冻结目标可执行文件与目录身份。</para>
    ///     <para>
    ///         Builds a persistent-rule proposal from a host direct invocation after hard-limit checks, freezing
    ///         the target executable identity and canonical directory paths before confirmation.
    ///     </para>
    /// </summary>
    public async Task<PersistentCommandRuleProposal> PrepareProposalFromHostDirectCallAsync(
        string workspaceRoot, PreparedProcessExecution execution,
        PersistentCommandRuleMatchKind match, string source, CancellationToken cancellationToken) =>
        await PrepareProposalFromHostDirectCallCoreAsync(workspaceRoot, execution, match, source, cancellationToken,
                                                         null, null).ConfigureAwait(false);

    /// <summary>
    ///     <para>
    ///         同上，并复用审批卡已解析冻结的目标身份：卡片展示的目标与保存规则绑定的目标必须是同一个，
    ///         两者任一漂移即拒绝。
    ///     </para>
    ///     <para>
    ///         As above while reusing the target identity already resolved and frozen for the approval card: the
    ///         displayed target and the one bound into the saved rule must be identical, and drift in either is
    ///         refused.
    ///     </para>
    /// </summary>
    internal async Task<PersistentCommandRuleProposal> PrepareProposalFromHostDirectCallAsync(
        string workspaceRoot, PreparedProcessExecution execution,
        PersistentCommandRuleMatchKind match, string source, CancellationToken cancellationToken,
        PermissionEngine.ApprovedHostTarget approvedTarget) =>
        await PrepareProposalFromHostDirectCallCoreAsync(workspaceRoot, execution, match, source, cancellationToken,
                                                         approvedTarget, null).ConfigureAwait(false);

    private async Task<PersistentCommandRuleProposal> PrepareProposalFromHostDirectCallCoreAsync(
        string workspaceRoot, PreparedProcessExecution execution,
        PersistentCommandRuleMatchKind match, string source, CancellationToken cancellationToken,
        PermissionEngine.ApprovedHostTarget? approvedTarget,
        PersistentCommandExecutableResolver.ReadAdmissionCheck? readAllowed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(execution);

        if (execution.RawCmdCommand is not null)
            throw new InvalidDataException("Shell-mode invocations cannot be saved as persistent host rules.");

        var fullWorkspace  = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var fullWorkingDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(execution.WorkingDirectory));
        if (!Workspace.IsInside(fullWorkspace, fullWorkingDir))
            throw new InvalidDataException("Working directory must be inside the workspace root.");

        var workspaceIdentity = ResolveWorkspaceIdentity(fullWorkspace)
                             ?? throw new InvalidDataException($"Workspace root '{fullWorkspace}' object identity could not be verified.");
        var workspaceFinal = workspaceIdentity.FinalPath;

        // 审批卡已解析并冻结目标时复用同一份结果：卡片展示的目标与保存规则绑定的目标必须是同一个。
        ResolvedCommandExecutable liveExec;
        string                    workingDirFinal;
        if (approvedTarget is { } approved)
        {
            workingDirFinal = approved.WorkingDirectoryFinalPath;
            if (!string.Equals(workspaceFinal, approved.WorkspaceFinalPath, PathComparison) ||
                !string.Equals(workingDirFinal, ResolveDirectoryFinalPath(fullWorkingDir), PathComparison))
                throw new InvalidDataException("Workspace or working directory changed since the approval card was rendered; re-issue the command.");
            if (!Workspace.IsInside(workspaceFinal, workingDirFinal))
                throw new InvalidDataException("Working directory final path escapes the workspace root.");

            liveExec = new ResolvedCommandExecutable(approved.ResolvedExecutable, approved.ExecutableIdentity,
                                                      approved.ExecutableSha256);
        }
        else
        {
            workingDirFinal = ResolveDirectoryFinalPath(fullWorkingDir)
                           ?? throw new InvalidDataException($"Working directory '{fullWorkingDir}' does not exist.");
            if (!Workspace.IsInside(workspaceFinal, workingDirFinal))
                throw new InvalidDataException("Working directory final path escapes the workspace root.");

            var rawExecutable = !string.IsNullOrWhiteSpace(execution.ResolvedExecutable)
                ? execution.ResolvedExecutable
                : execution.Executable;
            if (!PersistentCommandExecutableResolver.TryResolve(rawExecutable, workingDirFinal, readAllowed,
                                                                out var resolvedExec, out var error) ||
                resolvedExec is null)
                throw new InvalidDataException(error ?? "Executable could not be verified for a persistent host rule.");
            liveExec = resolvedExec;
        }

        if (execution.ExecutableIdentity is { } frozenIdentity &&
            !string.IsNullOrWhiteSpace(execution.ExecutableSha256) &&
            !PersistentCommandExecutableResolver.Matches(liveExec, frozenIdentity, execution.ExecutableSha256))
            throw new InvalidDataException("Target executable changed since the invocation was prepared; re-issue and review the command.");

        var relativeWorkingDir = string.Equals(fullWorkingDir, fullWorkspace, PathComparison)
            ? "."
            : Path.GetRelativePath(fullWorkspace, fullWorkingDir).Replace('\\', '/');

        var loaded = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loaded.IsValid)
            throw new InvalidDataException($"Cannot save a rule while '{_rulesFilePath}' is invalid: {loaded.FileError}");

        var candidate = PersistentCommandRuleStore.NormalizeRule(new PersistentCommandRule
        {
            Id               = GenerateRuleId(liveExec.Path, execution.Arguments, loaded.Entries.Select(e => e.Rule.Id)),
            Enabled          = true,
            Decision         = PersistentCommandRule.AllowDecision,
            ExecutionScope   = PersistentCommandRule.HostScope,
            WorkspaceRoot    = fullWorkspace,
            WorkingDirectory = relativeWorkingDir,
            Executable       = liveExec.Path,
            Match            = match,
            Arguments        = execution.Arguments.ToArray()
        });

        // 若已存在同范围规则则改为确认/启用该规则，避免重复条目。
        var existing = loaded.Entries.FirstOrDefault(e =>
            string.Equals(e.Rule.WorkspaceRoot, candidate.WorkspaceRoot, PathComparison)       &&
            string.Equals(e.Rule.WorkingDirectory, candidate.WorkingDirectory, PathComparison) &&
            string.Equals(e.Rule.Executable, candidate.Executable, PathComparison)             &&
            e.Rule.Match == candidate.Match                                                    &&
            e.Rule.Arguments.SequenceEqual(candidate.Arguments, StringComparer.Ordinal));

        if (existing is not null)
        {
            var action = existing.Rule.Enabled
                ? PersistentCommandRuleAction.Confirm
                : PersistentCommandRuleAction.Enable;
            return await PrepareProposalCoreAsync(action, existing.Rule.Id, null, loaded.FileRevision, source,
                                                  cancellationToken, approvedTarget, readAllowed, workspaceIdentity)
                        .ConfigureAwait(false);
        }

        return await PrepareProposalCoreAsync(PersistentCommandRuleAction.Create, candidate.Id, candidate,
                                              loaded.FileRevision, source, cancellationToken, approvedTarget, readAllowed,
                                              workspaceIdentity)
           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         基于当前规则文件构造结构化变更提案，包含归一化前后状态、基线修订、差异行、宿主风险说明，
    ///         以及在审批前冻结的目标可执行文件身份、内容哈希与工作区/工作目录最终路径。
    ///     </para>
    ///     <para>
    ///         Builds a structured rule-change proposal against the current rules file, including normalized
    ///         before/after states, baseline revision, diff lines, host risk facts, and the frozen executable
    ///         identity, content digest, and canonical workspace/working-directory paths captured before confirmation.
    ///     </para>
    /// </summary>
    public async Task<PersistentCommandRuleProposal> PrepareProposalAsync(
        PersistentCommandRuleAction action,
        string                      ruleId,
        PersistentCommandRule?      candidate,
        string?                     expectedFileRevision,
        string                      source,
        CancellationToken           cancellationToken) =>
        await PrepareProposalCoreAsync(action, ruleId, candidate, expectedFileRevision, source, cancellationToken,
                                       null, null).ConfigureAwait(false);

    /// <summary>
    ///     <para>
    ///         同上，并把读取准入判定下传到目标解析：解析器对实际打开句柄的最终落点判定通过后才读内容，
    ///         使审批前的边界检查与将要读取的对象一致。
    ///     </para>
    ///     <para>
    ///         As above while pushing the read-admission check down to target resolution: the resolver verifies
    ///         the final landing of the actual opened handle before reading content, so the pre-approval boundary
    ///         check applies to the object that would be read.
    ///     </para>
    /// </summary>
    public async Task<PersistentCommandRuleProposal> PrepareProposalAsync(
        PersistentCommandRuleAction action,
        string                      ruleId,
        PersistentCommandRule?      candidate,
        string?                     expectedFileRevision,
        string                      source,
        PersistentCommandExecutableResolver.ReadAdmissionCheck readAllowed,
        CancellationToken           cancellationToken) =>
        await PrepareProposalCoreAsync(action, ruleId, candidate, expectedFileRevision, source, cancellationToken,
                                       null, readAllowed).ConfigureAwait(false);

    /// <summary>
    ///     <para>
    ///         构造变更提案，并在已给出审批卡冻结目标时复用它而不重新读取：卡片展示的目标、
    ///         保存进规则的目标与首次派发复核的目标必须是同一份已批准结果。
    ///     </para>
    ///     <para>
    ///         Builds the proposal and, when an approval-card frozen target is supplied, reuses it without
    ///         re-reading: the displayed target, the target saved into the rule, and the one the first dispatch
    ///         rechecks must all be the same approved result.
    ///     </para>
    /// </summary>
    private async Task<PersistentCommandRuleProposal> PrepareProposalCoreAsync(
        PersistentCommandRuleAction action,
        string                      ruleId,
        PersistentCommandRule?      candidate,
        string?                     expectedFileRevision,
        string                      source,
        CancellationToken           cancellationToken,
        PermissionEngine.ApprovedHostTarget? approvedTarget,
        PersistentCommandExecutableResolver.ReadAdmissionCheck? readAllowed,
        SandboxFileIdentity? expectedWorkspaceIdentity = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);

        var loaded = await LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!loaded.IsValid)
            throw new InvalidDataException($"Cannot modify command rules while '{_rulesFilePath}' is invalid: {loaded.FileError}");

        if (!string.IsNullOrWhiteSpace(expectedFileRevision) &&
            !string.Equals(expectedFileRevision, loaded.FileRevision, StringComparison.Ordinal))
            throw new InvalidDataException("Command rules changed since they were last loaded; reload and review the latest revision before retrying.");

        var existingEntry = loaded.Entries.FirstOrDefault(e => string.Equals(e.Rule.Id, ruleId, StringComparison.Ordinal));
        var before        = existingEntry?.Rule;
        PersistentCommandRule? after;

        switch (action)
        {
            case PersistentCommandRuleAction.Create :
                if (before is not null)
                    throw new InvalidDataException($"Command rule '{ruleId}' already exists.");
                if (candidate is null)
                    throw new InvalidDataException("Rule definition is required to create a command rule.");
                after = NormalizeForProposal(candidate with { Id = ruleId }, readAllowed);
                break;

            case PersistentCommandRuleAction.Update :
                if (before is null)
                    throw new InvalidDataException($"Command rule '{ruleId}' does not exist.");
                if (candidate is null)
                    throw new InvalidDataException("Rule definition is required to update a command rule.");
                after = NormalizeForProposal(candidate with { Id = ruleId }, readAllowed);
                break;

            case PersistentCommandRuleAction.Enable :
                if (before is null)
                    throw new InvalidDataException($"Command rule '{ruleId}' does not exist.");
                after = NormalizeForProposal(before with { Enabled = true }, readAllowed);
                break;

            case PersistentCommandRuleAction.Confirm :
                if (before is null)
                    throw new InvalidDataException($"Command rule '{ruleId}' does not exist.");
                if (!before.Enabled)
                    throw new InvalidDataException($"Command rule '{ruleId}' is disabled; enable it instead of confirming.");
                after = NormalizeForProposal(before, readAllowed);
                break;

            case PersistentCommandRuleAction.Disable :
                if (before is null)
                    throw new InvalidDataException($"Command rule '{ruleId}' does not exist.");
                after = before with { Enabled = false };
                break;

            case PersistentCommandRuleAction.Delete :
                if (before is null)
                    throw new InvalidDataException($"Command rule '{ruleId}' does not exist.");
                after = null;
                break;

            default :
                throw new InvalidDataException($"Unsupported command rule action '{action}'.");
        }

        SandboxFileIdentity? frozenExecIdentity      = null;
        string?              frozenExecSha256        = null;
        string?              frozenWorkspaceFinal    = null;
        SandboxFileIdentity? frozenWorkspaceIdentity = null;
        string?              frozenWorkingDirFinal   = null;
        SandboxFileIdentity? frozenWorkingDirIdentity = null;

        // 审批展示前冻结可执行文件、工作区根和工作目录的身份，提交时在锁内逐项复核。
        // 已给出审批卡冻结目标时不再重新解析：卡片展示的就是保存与首次派发复核的同一目标。
        if (after is { Enabled: true })
        {
            frozenWorkspaceIdentity = ResolveWorkspaceIdentity(after.WorkspaceRoot)
                                   ?? throw new InvalidDataException($"Workspace root '{after.WorkspaceRoot}' object identity could not be verified.");
            frozenWorkspaceFinal = frozenWorkspaceIdentity.FinalPath;
            if (expectedWorkspaceIdentity is not null &&
                !PersistentCommandExecutableResolver.MatchesIdentity(frozenWorkspaceIdentity, expectedWorkspaceIdentity))
                throw new InvalidDataException("Workspace root identity changed while preparing the rule; re-issue the command.");

            if (approvedTarget is { } approved)
            {
                // 审批卡目标必须与规则定义的规范化范围一致；任一不符即视为目标漂移。
                var normalizedCandidate = PersistentCommandRuleStore.NormalizeRule(after);
                if (!string.Equals(normalizedCandidate.Executable, approved.ResolvedExecutable, PathComparison))
                    throw new InvalidDataException("Rule executable differs from the approval-card target; reload and review the proposal.");

                frozenWorkingDirFinal    = approved.WorkingDirectoryFinalPath;
                frozenWorkingDirIdentity = approved.WorkingDirectoryIdentity;
                var combinedApprovedDir  = Path.GetFullPath(Path.Combine(normalizedCandidate.WorkspaceRoot,
                                                                         normalizedCandidate.WorkingDirectory));
                var liveApprovedDir = ResolveDirectoryIdentity(combinedApprovedDir);
                if (!string.Equals(frozenWorkspaceFinal, approved.WorkspaceFinalPath, PathComparison) ||
                    liveApprovedDir is null ||
                    !PersistentCommandExecutableResolver.MatchesIdentity(liveApprovedDir, approved.WorkingDirectoryIdentity) ||
                    !Workspace.IsInside(frozenWorkspaceFinal, frozenWorkingDirFinal))
                    throw new InvalidDataException("Rule workspace or working directory differs from the approval-card target; reload and review the proposal.");

                frozenExecIdentity = approved.ExecutableIdentity;
                frozenExecSha256   = approved.ExecutableSha256;
                after              = normalizedCandidate;
            }
            else
            {
                if (!PersistentCommandExecutableResolver.TryResolveAbsolute(after.Executable, readAllowed,
                                                                            out var resolvedExec, out var execError) ||
                    resolvedExec is null)
                    throw new InvalidDataException(execError ?? $"Executable '{after.Executable}' could not be verified.");

                var combinedWorkingDir = Path.GetFullPath(Path.Combine(after.WorkspaceRoot, after.WorkingDirectory));
                frozenWorkingDirIdentity = ResolveDirectoryIdentity(combinedWorkingDir)
                                        ?? throw new InvalidDataException($"Working directory '{combinedWorkingDir}' does not exist.");
                frozenWorkingDirFinal = frozenWorkingDirIdentity.FinalPath;
                if (!Workspace.IsInside(frozenWorkspaceFinal, frozenWorkingDirFinal))
                    throw new InvalidDataException($"Working directory '{after.WorkingDirectory}' resolves outside workspace '{after.WorkspaceRoot}'.");

                frozenExecIdentity = resolvedExec.Identity;
                frozenExecSha256   = resolvedExec.Sha256;
                after              = after with { Executable = resolvedExec.Path };
            }
        }

        var afterRevision        = after is null ? null : PersistentCommandRuleStore.ComputeRuleRevision(after);
        var requiresConfirmation = action is PersistentCommandRuleAction.Create or PersistentCommandRuleAction.Enable or PersistentCommandRuleAction.Confirm ||
                                   (action == PersistentCommandRuleAction.Update && after is { Enabled: true });

        var diffLines = BuildDiffLines(action, before, after);
        var riskFacts = BuildRiskFacts(action, after, frozenExecSha256, frozenWorkspaceFinal, frozenWorkingDirFinal);

        return new PersistentCommandRuleProposal(action, ruleId, loaded.FileRevision, before, after, afterRevision,
                                                 requiresConfirmation, source, diffLines, riskFacts,
                                                 frozenExecIdentity, frozenExecSha256,
                                                 frozenWorkspaceFinal, frozenWorkingDirFinal,
                                                 frozenWorkingDirIdentity)
        {
            FrozenWorkspaceIdentity = frozenWorkspaceIdentity
        };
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

    /// <summary>
    ///     <para>
    ///         提案阶段的规则归一化：只做纯路径操作，绝不打开或读取目标文件。裸命令名与相对路径先经
    ///         词法/PATH 查找得到候选路径，并让候选落点先过读取准入；内容身份与哈希只在后续唯一一次
    ///         受准入约束的解析中进行。
    ///     </para>
    ///     <para>
    ///         Proposal-stage rule normalization: pure path work only, never opening or reading the target. Bare
    ///         command names and relative paths first resolve to a candidate path lexically/through PATH, and the
    ///         candidate landing passes read admission; content identity and hashing happen only in the single
    ///         later admission-constrained resolution.
    ///     </para>
    /// </summary>
    private static PersistentCommandRule NormalizeForProposal(
        PersistentCommandRule rule, PersistentCommandExecutableResolver.ReadAdmissionCheck? readAllowed)
    {
        var executable = rule.Executable?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(executable) && !Path.IsPathFullyQualified(executable))
        {
            string? workingDirectory;
            try
            {
                workingDirectory = Path.GetFullPath(Path.Combine(
                                                       string.IsNullOrWhiteSpace(rule.WorkspaceRoot) ? "." : rule.WorkspaceRoot,
                                                       string.IsNullOrWhiteSpace(rule.WorkingDirectory) ? "." : rule.WorkingDirectory));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"Rule '{rule.Id}' working directory is invalid: {ex.Message}", ex);
            }

            if (!PersistentCommandExecutableResolver.TryResolveCandidatePath(
                    executable, workingDirectory, out var candidatePath, out var execError) ||
                candidatePath is null)
                throw new InvalidDataException(execError ?? $"Executable '{executable}' could not be resolved.");

            if (readAllowed is not null && !readAllowed(candidatePath))
                throw new InvalidDataException(
                    $"Executable '{candidatePath}' is outside the targets readable before approval.");

            rule = rule with { Executable = candidatePath };
        }

        return PersistentCommandRuleStore.NormalizeRule(rule);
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

    private static string GenerateRuleId(string executablePath, IReadOnlyList<string> arguments, IEnumerable<string> existingIds)
    {
        var taken = new HashSet<string>(existingIds, StringComparer.Ordinal);
        var stem  = SanitizeIdSegment(Path.GetFileNameWithoutExtension(executablePath));
        var sub   = arguments.Count > 0 ? SanitizeIdSegment(arguments[0]) : string.Empty;
        var baseId = string.IsNullOrEmpty(sub) ? $"host-{stem}" : $"host-{stem}-{sub}";
        if (baseId.Length > 64) baseId = baseId[..64].TrimEnd('-');
        if (taken.Add(baseId)) return baseId;

        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{baseId}-{i}";
            if (taken.Add(candidate)) return candidate;
        }

        return $"host-{Guid.NewGuid():N}";
    }

    private static string SanitizeIdSegment(string raw)
    {
        var chars = raw.ToLowerInvariant()
                       .Select(ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-')
                       .ToArray();
        var collapsed = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrEmpty(collapsed) ? "cmd" : collapsed;
    }

    private static IReadOnlyList<string> BuildDiffLines(
        PersistentCommandRuleAction action, PersistentCommandRule? before, PersistentCommandRule? after)
    {
        var lines = new List<string> { $"操作：{FormatAction(action)} 规则 '{after?.Id ?? before?.Id}'" };
        if (before is not null)
        {
            lines.Add($"- 原状态：enabled={before.Enabled}, match={PersistentCommandRuleStore.MatchToString(before.Match)}");
            lines.Add($"- 原工作区：{before.WorkspaceRoot} (cwd: {before.WorkingDirectory})");
            lines.Add($"- 原程序：{before.Executable}");
            lines.Add($"- 原参数：{PersistentCommandRuleStore.FormatArgumentsJson(before.Arguments)}");
        }

        if (after is not null)
        {
            lines.Add($"+ 新状态：enabled={after.Enabled}, match={PersistentCommandRuleStore.MatchToString(after.Match)}");
            lines.Add($"+ 新工作区：{after.WorkspaceRoot} (cwd: {after.WorkingDirectory})");
            lines.Add($"+ 新程序：{after.Executable}");
            lines.Add($"+ 新参数：{PersistentCommandRuleStore.FormatArgumentsJson(after.Arguments)}");
        }

        return lines;
    }

    private static IReadOnlyList<string> BuildRiskFacts(
        PersistentCommandRuleAction action, PersistentCommandRule? after,
        string? frozenExecSha256, string? frozenWorkspaceFinal, string? frozenWorkingDirFinal)
    {
        if (after is null || !after.Enabled)
            return ["此操作将撤销或停用该规则的持久宿主授权；生效中的旧凭据在派发前复核时失效。"];

        var facts = new List<string>
        {
            "宿主执行边界：HostProcess 以当前 TinyHarness 进程身份直接运行，无 OS 沙箱隔离，也无额外 UAC 提权。",
            "实际授权范围：允许该命令在宿主运行时，也意味着允许其构建任务、测试代码及子进程在宿主执行。",
            $"绑定范围：workspace={frozenWorkspaceFinal ?? after.WorkspaceRoot}，workingDirectory={frozenWorkingDirFinal ?? after.WorkingDirectory}，executable={after.Executable}。"
        };
        if (!string.IsNullOrWhiteSpace(frozenExecSha256))
            facts.Add($"程序摘要：{frozenExecSha256}（程序被替换、原地改写或路径变更后需重新确认）。");
        if (after.Match == PersistentCommandRuleMatchKind.Prefix)
            facts.Add("匹配方式（prefix）：按参数项前缀匹配，允许在已确认参数之后追加任意额外参数。");
        else
            facts.Add("匹配方式（exact）：仅匹配完整且逐项一致的参数数组。");

        return facts;
    }

    private static string FormatAction(PersistentCommandRuleAction action) => action switch
    {
        PersistentCommandRuleAction.Create  => "新增",
        PersistentCommandRuleAction.Update  => "修改",
        PersistentCommandRuleAction.Enable  => "启用",
        PersistentCommandRuleAction.Disable => "停用",
        PersistentCommandRuleAction.Delete  => "删除",
        PersistentCommandRuleAction.Confirm => "确认",
        _ => action.ToString()
    };

    private static string BuildAuditSummary(
        PersistentCommandRuleAction action, string ruleId, string? revision, string? confirmationId,
        string source, PersistentCommandRuleStatus? status) =>
        $"command-rule {action.ToString().ToLowerInvariant()} id={ruleId} " +
        $"revision={revision ?? "none"} confirmation={confirmationId ?? "none"} " +
        $"source={source} status={status?.ToString().ToLowerInvariant() ?? "deleted"}";

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}
