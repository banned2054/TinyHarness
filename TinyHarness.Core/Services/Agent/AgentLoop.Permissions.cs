using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Agent;

public sealed partial class AgentLoop
{
    /// <summary>
    ///     <para>把实际权限作为本次请求的宿主事实注入，不改写持久化对话。</para>
    ///     <para>Injects effective permissions as host facts for this request without rewriting persisted conversation.</para>
    /// </summary>
    private ChatMessage? BuildPermissionNotice() => BuildPermissionNotice(_permissions);

    internal static ChatMessage? BuildPermissionNotice(PermissionEngine? permissions, SessionApprovalMode? recordedMode = null)
    {
        if ((recordedMode ?? permissions?.SelectedApprovalMode) is not { } mode) return null;
        var activeRulesText = string.Empty;
        if (permissions is { CommandRules: { } ruleService })
        {
            var activeRules = ruleService.GetActiveForWorkspace(permissions.WorkspaceRoot);
            if (activeRules.Count > 0)
            {
                var summary = string.Join("; ", activeRules.Select(entry =>
                    $"{entry.Rule.Id} ({PersistentCommandRuleStore.MatchToString(entry.Rule.Match)}: " +
                    $"{entry.Rule.Executable} {string.Join(' ', entry.Rule.Arguments)} @ cwd={entry.Rule.WorkingDirectory})"));
                activeRulesText = $" 当前工作区已生效的持久宿主命令规则（可直接用 mode=direct、executionScope=host 调用）：{summary}。";
            }
        }

        return ChatMessage.System(
                                        $"当前审批模式：{mode.Label()}。{mode.Description()} " +
                                        "沙箱基线操作（工作区读写、读根、沙箱 Shell）自动执行；其余操作需审批。" +
                                        "权限机制只决定工具审批，不扩大用户的任务授权。项目外路径请明确提交；" +
                                        "shell 的 executionScope=host 会以 TinyHarness 进程身份、无 OS 沙箱隔离地在宿主执行，默认需要单次审批；" +
                                        "仅当 mode=direct 调用命中当前工作区已确认的持久命令规则时可跳过逐次审批，审批拒绝后不得绕过。" +
                                        "如需新增、修改、停用或删除持久命令规则，请使用 list_command_rules 与 manage_command_rules 工具提交结构化变更并交由人工确认。" +
                                        activeRulesText +
                                        "workspace 命令对受保护路径（如 .git）报 Permission denied 等沙箱边界错误时，不要原样重试：" +
                                        "先确认此前步骤没有留下不确定的副作用；仅当用户已明确授权对应操作时，才改用 executionScope=host 重新提交该命令并等待审批；" +
                                        "用户已拒绝、撤销或收窄授权的操作不得再次申请，被拒绝的同一操作不会再次询问。");
    }

    /// <summary>
    ///     <para>
    ///         计算并记录调用的授权结论：引擎求值、授权复用、按模式路由审批、拒绝记忆与不可用处置。
    ///     </para>
    ///     <para>
    ///         Decides and records invocation authorization: engine evaluation, grant reuse, mode-routed approval,
    ///         denial memory and unavailable handling.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         引擎 Allow 时原子消费匹配的单次授权；批准范围是 SingleOperation 时不存储授权（只覆盖本次尝试），
    ///         Turn 与 Session 授权入登记表，并绑定一次性派发凭据供执行前复核。
    ///         拒绝（人工或 AI）写入拒绝记忆；通道不可用保持未执行、不转人工、不写拒绝记忆。
    ///         任务取消仍终止运行；审批作废（用户补充）返回 Granted 由补充延后整轮。
    ///     </para>
    ///     <para>
    ///         On engine Allow the matching single-operation grant is consumed atomically; an approved
    ///         SingleOperation scope stores nothing (it covers exactly this attempt), while Turn and Session grants
    ///         enter the registry and bind a single-dispatch credential for execution-time revalidation.
    ///         Denials (human or AI) feed denial memory; an unavailable channel leaves the operation unexecuted
    ///         without human fallback and without denial memory. Task cancellation still ends the run; an approval
    ///         obsoleted by a user amendment returns Granted so the amendment defers the whole round.
    ///     </para>
    /// </remarks>
    private async Task<AuthorizationOutcome> AuthorizeAsync(
        ToolPreparation preparation, Dictionary<string, ToolCallRecord> records, CancellationToken cancellationToken)
    {
        var revision   = _permissions!.AuthorizationRevision;
        var evaluation = _permissions!.Evaluate(preparation);
        switch (evaluation.Decision)
        {
            case PermissionDecision.Allow :
            {
                if (evaluation.MatchedRuleId is { } matchedRuleId)
                {
                    var ruleDispatch = _permissions.CreateDispatchAuthorization(
                        preparation, revision,
                        matchedRuleId: matchedRuleId,
                        matchedRuleRevision: evaluation.MatchedRuleRevision,
                        matchedConfirmationId: evaluation.MatchedConfirmationId);
                    var ruleApproval = $"allow (persistent-rule {matchedRuleId} {evaluation.MatchedRuleRevision})";
                    records[preparation.CallId].Approval = ruleApproval;
                    await RecordPermissionAsync(preparation, evaluation, ruleApproval,
                                                SessionContentAuthorizationStatus.PolicyAutoAllowed, null,
                                                cancellationToken)
                       .ConfigureAwait(false);
                    await PublishResolutionAsync(ApprovalResolution.Granted(GrantScope.SingleOperation),
                                                 cancellationToken).ConfigureAwait(false);
                    return new AuthorizationOutcome(true, string.Empty, ruleDispatch);
                }

                var grant = evaluation.Level == PermissionLevel.Level1 ? null : _permissions.ConsumeGrant(preparation);
                if (evaluation.Level != PermissionLevel.Level1 && grant is null)
                    return await UnavailableAsync(preparation, evaluation, records,
                                                  "The matching grant is no longer available.", cancellationToken)
                       .ConfigureAwait(false);
                var dispatch = _permissions.CreateDispatchAuthorization(preparation, revision,
                                                                        grant?.Scope == GrantScope.SingleOperation
                                                                            ? null
                                                                            : grant?.GrantId,
                                                                        grant?.Scope == GrantScope.SingleOperation,
                                                                        grant?.ExpiresUtc);
                var approval = grant is { } spent
                    ? $"allow ({spent.Scope} grant {spent.GrantId})"
                    : "allow";
                records[preparation.CallId].Approval = approval;
                var allowStatus = ToolCapabilities.IsReadOnly(preparation.Capability)
                    ? SessionContentAuthorizationStatus.NotRequired
                    : SessionContentAuthorizationStatus.PolicyAutoAllowed;
                await RecordPermissionAsync(preparation, evaluation, approval, allowStatus, null, cancellationToken)
                   .ConfigureAwait(false);
                await PublishResolutionAsync(new ApprovalResolution(ApprovalResolutionKind.Granted, grant?.Scope, null),
                                             cancellationToken).ConfigureAwait(false);
                return new AuthorizationOutcome(true, string.Empty, dispatch);
            }

            case PermissionDecision.Deny :
            {
                var reason = $"{evaluation.Reason} Denied: {preparation.Summary}";
                records[preparation.CallId].Approval = reason;
                await RecordPermissionAsync(preparation, evaluation, reason,
                                            SessionContentAuthorizationStatus.ExplicitlyDenied, reason,
                                            cancellationToken).ConfigureAwait(false);
                await PublishResolutionAsync(ApprovalResolution.Denied(evaluation.Reason), cancellationToken)
                   .ConfigureAwait(false);
                return AuthorizationOutcome.Denied(reason, persistedAsDenied : true);
            }

            default :
            {
                var approvalProvider = _approver ??
                                       throw new
                                           InvalidOperationException("An approval provider is required when the permission engine returns Ask.");
                var allowedScopes = GrantScopeOptions.AllowedForPreparation(evaluation.Level, preparation);
                // 人审路由与规则变更的差异审查分开：规则变更和外部 MCP 调用都必须人工确认，
                // AI 自动审核模式也不代批；只有规则变更需要在弹卡前构建冻结差异提案。
                var isRuleChange         = preparation.Capability == "permission.rules.write";
                var requireHumanApproval = isRuleChange || preparation.Capability == ToolCapabilities.McpCall;

                // 审批展示前（已通过全部硬限制并进入 Level 3 宿主审批点）预先解析并冻结宿主直接调用的目标身份，
                // 使「仅批准本次」「批准并保存规则（exact/prefix）」共用同一份已验证目标，启动时按卡片所示身份复核。
                // 候选可执行文件只在引擎判定该目标无需额外审批即可读取时才解析；受保护或已知敏感位置不会被读取。
                PermissionEngine.ApprovedHostTarget? approvedHostTarget = null;
                PersistentCommandRuleProposal? exactRuleProposal   = null;
                PersistentCommandRuleProposal? prefixRuleProposal  = null;
                PersistentCommandRuleProposal? ruleWriteProposal   = null;
                if (PermissionEngine.RequiresApprovedHostTarget(preparation))
                {
                    if (FrozenCapabilityScopeReader.TryGetProcessPlan(preparation) is not
                        { IsDirectInvocation: true } hostDirectPlan ||
                        (approvedHostTarget = TryResolveApprovedHostTarget(hostDirectPlan)) is null)
                        return await UnavailableAsync(preparation, evaluation, records,
                                                      "the host direct invocation target could not be verified",
                                                      cancellationToken).ConfigureAwait(false);

                    if (_permissions.CommandRules is { } preRuleService)
                    {
                        try
                        {
                            exactRuleProposal = await preRuleService.PrepareProposalFromHostDirectCallAsync(
                                _permissions.WorkspaceRoot, hostDirectPlan, PersistentCommandRuleMatchKind.Exact,
                                "approval-prompt", cancellationToken, approvedHostTarget).ConfigureAwait(false);
                            prefixRuleProposal = await preRuleService.PrepareProposalFromHostDirectCallAsync(
                                _permissions.WorkspaceRoot, hostDirectPlan, PersistentCommandRuleMatchKind.Prefix,
                                "approval-prompt", cancellationToken, approvedHostTarget).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                        {
                            exactRuleProposal  = null;
                            prefixRuleProposal = null;
                        }
                    }
                }
                else if (isRuleChange)
                {
                    // 规则变更的差异在全部硬限制通过后才构建：受保护或敏感目标在读取前就被拒绝，
                    // 审批卡展示的正是随后提交的冻结提案。
                    string? ruleError = null;
                    if (_permissions.CommandRules is { } ruleWriteService)
                        (ruleWriteProposal, ruleError) = await TryBuildRuleWriteProposalAsync(preparation, ruleWriteService,
                                                                                 cancellationToken).ConfigureAwait(false);
                    // 没有可核实的冻结差异时不弹一张「可批准但提交必然失败」的卡：
                    // 直接按通道不可用如实报告原因，规则保持原状态。
                    if (ruleWriteProposal is null)
                        return await UnavailableAsync(preparation, evaluation, records,
                                                      (ruleError ?? "Command rule service unavailable.") + " Nothing was committed.",
                                                      cancellationToken).ConfigureAwait(false);
                }

                var canSavePersistentRule = exactRuleProposal is not null && prefixRuleProposal is not null;
                var request = new ApprovalRequest(preparation, evaluation.Level,
                                                  allowedScopes, null, null,
                                                  ApprovalDisplay.DescribeLines(preparation, evaluation.Level,
                                                                                    allowedScopes,
                                                                                    _permissions.Grants
                                                                                       .SnapshotGrants(),
                                                                                    _permissions.WorkspaceRoot,
                                                                                    canSavePersistentRule,
                                                                                    approvedHostTarget?.ResolvedExecutable,
                                                                                    approvedHostTarget?.ExecutableSha256,
                                                                                    ruleWriteProposal),
                                                  requireHumanApproval,
                                                  canSavePersistentRule);
                await PublishEventAsync(HostEventKind.ApprovalRequested, request, cancellationToken)
                   .ConfigureAwait(false);
                var amendmentToken = _control?.AmendmentToken ?? CancellationToken.None;
                using var approvalToken =
                    CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, amendmentToken);
                ApprovalResolution resolution;
                try
                {
                    resolution = await approvalProvider.PromptAsync(request, approvalToken.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (amendmentToken.IsCancellationRequested &&
                                                         !cancellationToken.IsCancellationRequested)
                {
                    await PublishResolutionAsync(
                                                 ApprovalResolution.Unavailable("approval obsolete: user amendment"),
                                                 cancellationToken)
                       .ConfigureAwait(false);
                    return AuthorizationOutcome.Granted;
                }

                switch (resolution.Kind)
                {
                    case ApprovalResolutionKind.Granted :
                    {
                        var scope = resolution.Scope ?? GrantScope.SingleOperation;
                        if (!request.AllowedScopes.Contains(scope))
                            return await UnavailableAsync(preparation, evaluation, records,
                                                          $"The approval returned scope {scope} outside the allowed set.",
                                                          cancellationToken).ConfigureAwait(false);
                        if (resolution.SavePersistentRuleMatch is { } requestedMatch &&
                            (!canSavePersistentRule || requestedMatch is not (PersistentCommandRuleMatchKind.Exact
                                                                             or PersistentCommandRuleMatchKind.Prefix)))
                            return await UnavailableAsync(preparation, evaluation, records,
                                                          "This approval cannot save a command rule for the frozen invocation.",
                                                          cancellationToken).ConfigureAwait(false);
                        if (_permissions.AuthorizationRevision != revision)
                            return await UnavailableAsync(preparation, evaluation, records,
                                                          "Authorization changed while approval was pending.",
                                                          cancellationToken).ConfigureAwait(false);
                        string? grantId = null;
                        string  approval;
                        switch (scope)
                        {
                            // 单次批准只覆盖当前调用，不存为授权；存入登记表会误批后续相同调用。
                            case GrantScope.SingleOperation :
                                approval = "allow (single operation)";
                                break;
                            case GrantScope.Turn :
                                grantId = _permissions.Grants
                                                      .Add(GrantScope.Turn, preparation, evaluation.MissingCapabilities
                                                              .FirstOrDefault(m => m is "additional-path-write" or
                                                                                  "additional-path-read"
                                                                               or "metadata-write")).GrantId;
                                approval = $"allow (turn grant {grantId})";
                                break;
                            default :
                                grantId = _permissions.Grants
                                                      .Add(GrantScope.Session, preparation, evaluation
                                                              .MissingCapabilities
                                                              .FirstOrDefault(m => m is "additional-path-write" or
                                                                                  "additional-path-read"
                                                                               or "metadata-write")).GrantId;
                                approval = $"allow (session grant {grantId})";
                                break;
                        }

                        // 人工宿主审批的「仅批准本次」也携带审批卡所示的冻结目标身份：
                        // 卡片展示的就是实际启动的程序与目录，派发与启动都按这份身份复核。
                        // 规则变更则绑定审批卡展示的冻结提案：执行阶段只能提交这份被确认的内容。
                        var dispatch =
                            preparation.Capability == "permission.rules.write" && ruleWriteProposal is not null
                                ? _permissions.CreateConfirmedRuleWriteDispatchAuthorization(preparation, revision,
                                      ruleWriteProposal)
                                : scope == GrantScope.SingleOperation && approvedHostTarget is not null
                                    ? _permissions.CreateApprovedHostDispatchAuthorization(preparation, revision,
                                          approvedHostTarget)
                                    : _permissions.CreateDispatchAuthorization(preparation, revision, grantId,
                                          scope == GrantScope.SingleOperation);

                        // 「批准并保存」的持久写入延后到派发阶段（最终守卫之后）：
                        // 若本轮随后因用户补充或项目指令变化被废弃，则不得留下已写入的持久授权。
                        // 这里只把审批时冻结的规则提案绑定到派发凭据，派发前再原子提交。
                        if (resolution.SavePersistentRuleMatch is { } saveMatch)
                        {
                            var frozenProposal = saveMatch == PersistentCommandRuleMatchKind.Prefix
                                ? prefixRuleProposal!
                                : exactRuleProposal!;
                            dispatch.PendingRuleSave = new PermissionEngine.PendingRuleSave(frozenProposal);
                        }
                        // 可信授权变更：批准同一绑定操作即精确解除其拒绝记忆，并写入 authorization-changed 审计。
                        if (_permissions.ReleaseDenialForApproval(preparation) && _recorder is { } recorder)
                            await recorder.RecordGrantEventsAsync(
                                                                  [
                                                                      GrantEventAudit.AuthorizationChanged(
                                                                       "approval granted for the same bound operation",
                                                                       DateTimeOffset.UtcNow,
                                                                       static reason => reason)
                                                                  ],
                                                                  cancellationToken).ConfigureAwait(false);

                        records[preparation.CallId].Approval = approval;
                        await RecordPermissionAsync(preparation, evaluation, approval,
                                                    SessionContentAuthorizationStatus.ExplicitlyAllowed, null,
                                                    cancellationToken)
                           .ConfigureAwait(false);
                        await PublishResolutionAsync(ApprovalResolution.Granted(scope), cancellationToken)
                           .ConfigureAwait(false);
                        return new AuthorizationOutcome(true, string.Empty, dispatch);
                    }

                    case ApprovalResolutionKind.Denied :
                    {
                        // 拒绝写入拒绝记忆：同一操作不再弹卡、不再询问，也绝不转人工。
                        _permissions.RecordDenial(preparation);
                        var reason =
                            $"Permission denied by the approver: {resolution.Reason ?? preparation.Summary}";
                        records[preparation.CallId].Approval = reason;
                        await RecordPermissionAsync(preparation, evaluation, reason,
                                                    SessionContentAuthorizationStatus.ExplicitlyDenied, reason,
                                                    cancellationToken)
                           .ConfigureAwait(false);
                        await PublishResolutionAsync(resolution, cancellationToken).ConfigureAwait(false);
                        return AuthorizationOutcome.Denied(reason, persistedAsDenied : true);
                    }

                    default :
                        return await UnavailableAsync(preparation, evaluation, records,
                                                      resolution.Reason ?? "The approval channel is unavailable.",
                                                      cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         在审批展示前解析宿主直接调用的目标（可执行文件、工作区、工作目录）并冻结其身份。
    ///         解析前先按引擎的资源分类确认目标可无额外审批读取；受保护或已知敏感位置、不可解析或不一致
    ///         时返回 null，调用不可批准。
    ///     </para>
    ///     <para>
    ///         Resolves and freezes the host direct-invocation target (executable, workspace, working directory)
    ///         before the approval card is rendered. Resolution only proceeds when the engine's resource
    ///         classification allows reading the target without extra approval; protected or known-sensitive
    ///         locations, unresolvable targets, and identity mismatches return null and make the call unavailable.
    ///     </para>
    /// </summary>
    private PermissionEngine.ApprovedHostTarget? TryResolveApprovedHostTarget(
        PreparedProcessExecution hostPlan)
    {
        if (_permissions is null) return null;

        var rawExecutable = !string.IsNullOrWhiteSpace(hostPlan.ResolvedExecutable)
            ? hostPlan.ResolvedExecutable
            : hostPlan.Executable;

        // 候选路径解析只做词法与 PATH 查找，不打开文件；随后把「读取准入」交给解析器，
        // 由它对实际打开句柄解析出的最终落点判定，通过后才读内容。分类后落点变化不会造成越权读取。
        if (!PersistentCommandExecutableResolver.TryResolveLaunchCandidatePath(
                rawExecutable, hostPlan.WorkingDirectory, out var candidatePath, out _) ||
            candidatePath is null)
            return null;
        if (!_permissions.IsReadAllowedWithoutApproval(candidatePath)) return null;

        var workingDirIdentity = SandboxFinalPathResolver.TryResolveDirectoryIdentity(hostPlan.WorkingDirectory);
        if (workingDirIdentity is null) return null;
        var workspaceFinal = SandboxFinalPathResolver.TryGetFinalDirectoryPath(_permissions.WorkspaceRoot);
        if (workspaceFinal is null || !Workspace.IsInside(workspaceFinal, workingDirIdentity.FinalPath)) return null;

        if (!PersistentCommandExecutableResolver.TryResolveForLaunch(candidatePath, hostPlan.WorkingDirectory,
                                                                     _permissions.IsReadAllowedWithoutApproval,
                                                                     out var resolvedExecutable, out _) ||
            resolvedExecutable is null)
            return null;

        // 冻结计划已携带身份/哈希时必须一致，避免卡片展示与调用实际目标分离。
        if (hostPlan.ExecutableIdentity is { } frozenIdentity &&
            !PersistentCommandExecutableResolver.MatchesIdentity(resolvedExecutable.Identity, frozenIdentity))
            return null;
        if (!string.IsNullOrWhiteSpace(hostPlan.ExecutableSha256) &&
            !string.Equals(resolvedExecutable.Sha256, hostPlan.ExecutableSha256, StringComparison.Ordinal))
            return null;

        return new PermissionEngine.ApprovedHostTarget(resolvedExecutable.Path,
                                      resolvedExecutable.Identity,
                                      resolvedExecutable.Sha256,
                                      workspaceFinal,
                                      workingDirIdentity.FinalPath,
                                      workingDirIdentity);
    }

    /// <summary>
    ///     <para>
    ///         在规则变更的审批点构建冻结提案：此时 worker 只读、未信任工作区、NeedsInspection 与拒绝记忆
    ///         均已通过，提案解析的目标才能被读取。create/update 的可执行文件先做候选路径解析并按资源
    ///         分类确认可读，之后才解析文件身份与哈希；解析或校验失败返回 null，审批卡不展示未经核实的差异。
    ///     </para>
    ///     <para>
    ///         Builds the frozen proposal at the rule-change approval point, after worker read-only, untrusted
    ///         workspace, NeedsInspection, and denial memory all passed, so targets the proposal resolves may be
    ///         read. For create/update the executable is first resolved to a candidate path and checked against
    ///         the resource classification before its file identity and digest are read; a resolution or
    ///         validation failure returns null and the card never shows unverified diff content.
    ///     </para>
    /// </summary>
    private async Task<(PersistentCommandRuleProposal? Proposal, string? Error)> TryBuildRuleWriteProposalAsync(
        ToolPreparation preparation, PersistentCommandRuleService ruleService, CancellationToken cancellationToken)
    {
        if (_permissions is null || FrozenCapabilityScopeReader.TryGetRuleChange(preparation) is not { } change)
            return (null, "Missing command rule preparation.");

        try
        {
            // 提案会解析并读取目标，因此先确认「将要读取的可执行文件」处于可无额外审批读取的范围。
            // create/update 有显式候选，enable/confirm 复用已存规则里的绝对路径；
            // disable/delete 只改启用位或删除条目，不读取程序，因此不做读准入检查。
            var readsTarget = change.Action is PersistentCommandRuleAction.Create
                                               or PersistentCommandRuleAction.Update
                                               or PersistentCommandRuleAction.Enable
                                               or PersistentCommandRuleAction.Confirm;
            if (readsTarget)
            {
                string targetExecutable;
                string targetWorkingDirectory;
                if (change.Intent is { Candidate: { } rawCandidate })
                {
                    targetExecutable       = rawCandidate.Executable;
                    targetWorkingDirectory = rawCandidate.WorkingDirectory;
                }
                else
                {
                    var loaded = await ruleService.LoadAsync(cancellationToken).ConfigureAwait(false);
                    var existing = loaded.Entries
                                         .FirstOrDefault(entry => entry.Rule.Id == change.RuleId &&
                                                                  entry.Rule.InWorkspace(change.Workspace))?.Rule;
                    if (!loaded.IsValid) return (null, "Cannot load the command rules or revocation ledger.");
                    if (existing is null) return (null, "Rule does not exist in the current workspace.");
                    targetExecutable       = existing.Executable;
                    targetWorkingDirectory = existing.WorkingDirectory;
                }

                // 候选路径解析只做词法与 PATH 查找，不打开文件；受保护或敏感目标在任何内容读取前被拒绝。
                if (!PersistentCommandExecutableResolver.TryResolveCandidatePath(
                        targetExecutable, targetWorkingDirectory, out var candidatePath, out _) ||
                    candidatePath is null)
                    return (null, "The rule executable could not be resolved or is unsupported.");
                if (!_permissions.IsReadAllowedWithoutApproval(candidatePath))
                    return (null, "The rule executable is outside the resource boundary for pre-approval reads.");
            }

            // 读取准入随提案构建一起下传：服务解析目标句柄的最终落点同样受该判定约束。
            var proposal = await ruleService.PrepareInWorkspaceAsync(change.Workspace, change.Action, change.RuleId,
                change.Candidate, change.ExpectedRevision, "model-proposal", cancellationToken,
                _permissions.IsReadAllowedWithoutApproval).ConfigureAwait(false);
            return (proposal, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // 只返回可操作的原因，避免把宿主路径或底层异常直接暴露给模型。
            var reason = ex switch
            {
                InvalidDataException when ex.Data[PersistentCommandRuleService.ProposalDiagnostic] is string diagnostic =>
                    diagnostic,
                UnauthorizedAccessException => "Access denied while verifying the command rule.",
                IOException => "I/O failure while verifying the command rule.",
                _ => "Cannot verify the rule definition, executable or workspace. Check the rules and target paths."
            };
            return (null, reason);
        }
    }

    /// <summary>
    ///     <para>
    ///         权限链路边界 drain：把授权求值、消费与批准产生的授权事件作为必需控制记录落盘。
    ///         无持久化 recorder 或无事件时不执行操作；writer 失败向上传播（不静默丢事件）。
    ///     </para>
    ///     <para>
    ///         The permission-chain boundary drain: grant events from evaluation, consumption and approval are
    ///         persisted as required control records. No-ops without a persistence recorder or without events;
    ///         writer failures propagate (events are never dropped silently).
    ///     </para>
    /// </summary>
    internal async Task DrainGrantEventsToRecorderAsync(CancellationToken cancellationToken)
    {
        var events = _permissions?.Grants.DrainEvents();
        if (events is not { Count: > 0 } || _recorder is null) return;
        await _recorder.RecordGrantEventsAsync(
                                               events.Select(grantEvent =>
                                                                 GrantEventAudit.FromEvent(grantEvent,
                                                                     static path => path)).ToArray(),
                                               cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>记录通道不可用：操作保持未执行，不转人工、不写拒绝记忆，原因如实回传。</para>
    ///     <para>
    ///         Records an unavailable channel: the operation stays unexecuted without human fallback or denial
    ///         memory, and the reason returns verbatim.
    ///     </para>
    /// </summary>
    private async Task<AuthorizationOutcome> UnavailableAsync(
        ToolPreparation preparation, PermissionEvaluation evaluation, Dictionary<string, ToolCallRecord> records,
        string          detail,      CancellationToken    cancellationToken)
    {
        var reason = $"Approval unavailable; the operation was not executed: {detail}";
        records[preparation.CallId].Approval = reason;
        await RecordPermissionAsync(preparation, evaluation, reason, structuredStatus : null, deniedReason : null,
                                    cancellationToken).ConfigureAwait(false);
        await PublishResolutionAsync(ApprovalResolution.Unavailable(detail), cancellationToken).ConfigureAwait(false);
        return AuthorizationOutcome.Denied(reason) with { Unavailable = true };
    }

    /// <summary>
    ///     <para>
    ///         发布审批结论事件；与审计记录一一对应，宿主据此呈现每次权限结论（含规则自动
    ///         允许/拒绝），事件通道只读，不反向影响执行。
    ///     </para>
    ///     <para>
    ///         Publishes the approval-resolution event, one per audit-recorded decision, so
    ///         hosts can render every outcome (rule-based allows and denies included); the
    ///         event channel stays read-only and never influences execution.
    ///     </para>
    /// </summary>
    private async ValueTask PublishResolutionAsync(ApprovalResolution resolution, CancellationToken cancellationToken)
    {
        await PublishEventAsync(HostEventKind.ApprovalResolved, resolution, cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordPermissionAsync(
        ToolPreparation                    preparation,
        PermissionEvaluation               evaluation,
        string                             outcome,
        SessionContentAuthorizationStatus? structuredStatus,
        string?                            deniedReason,
        CancellationToken                  cancellationToken)
    {
        if (_recorder is IStructuredAuthorizationRunRecorder structured)
            await structured.RecordStructuredPermissionAsync(
                preparation, evaluation.Decision, structuredStatus, outcome, deniedReason, cancellationToken)
               .ConfigureAwait(false);
        else if (_recorder is not null)
            await _recorder.RecordPermissionAsync(preparation, evaluation.Decision, outcome, cancellationToken)
                           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         权限阶段的内部结果：是否放行、回传模型的拒绝原因，以及一次性派发凭据。
    ///     </para>
    ///     <para>
    ///         The internal authorization result: the allow flag, a model-facing denial reason and a single-dispatch
    ///         credential.
    ///     </para>
    /// </summary>
    private sealed record AuthorizationOutcome(
        bool                                    Allowed,
        string                                  Reason,
        PermissionEngine.DispatchAuthorization? Dispatch = null)
    {
        internal bool Unavailable       { get; init; }
        internal bool PersistedAsDenied { get; init; }
        internal ImageObservationStatus RefusalStatus =>
            Unavailable ? ImageObservationStatus.NotDispatched : ImageObservationStatus.Rejected;

        public static AuthorizationOutcome Granted { get; } = new(true, string.Empty);

        /// <summary>
        ///     <para>创建带说明的拒绝结果。</para>
        ///     <para>Creates a denied outcome with an explanatory reason.</para>
        /// </summary>
        public static AuthorizationOutcome Denied(string reason, bool persistedAsDenied = false) =>
            new(false, reason) { PersistedAsDenied = persistedAsDenied };
    }
}
