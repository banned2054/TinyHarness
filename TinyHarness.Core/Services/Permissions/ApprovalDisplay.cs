using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>
///         审批展示补齐的单一来源：按冻结计划与执行分类生成展示事实行（真实执行后端与隔离声明、
///         实际文件权限含本次申请写根、网络权限精确措辞、可授权范围的有效期、已有活动授权摘要），
///         供 CLI 审批器与 Desktop 审批卡一致呈现。外部 MCP 调用与持久规则变更各有独立分支：
///         前者展示目的地、原始工具名与单次确认语义，后者展示冻结差异。展示不授权，授权判定仍属于权限引擎。
///     </para>
///     <para>
///         The single source of the completed approval display: it derives the display fact lines (the real
///         execution backend with its isolation declaration, the effective file permissions including this
///         call's requested write roots, the exact network wording, the scope validity, and existing active
///         grant summaries) from the frozen plan and level, for identical rendering by the CLI approver and the
///         Desktop approval card. External MCP calls and persistent rule changes each have their own branch:
///         the former shows the destination, the original tool name and the single-confirmation semantics, the
///         latter the frozen diff. Display never grants authority; the permission engine still decides.
///     </para>
/// </summary>
public static class ApprovalDisplay
{
    /// <summary>
    ///     <para>
    ///         生成展示事实行：申请层级与真实执行后端、L2/L3 隔离声明、文件权限（广泛读基线、
    ///         本次申请写根）、网络权限（F6 精确措辞）、有效期（可授权范围）与活动授权摘要。
    ///         外部 MCP 调用不走本地执行与路径分支，改为目的地、原始工具名与单次确认语义。
    ///     </para>
    ///     <para>
    ///         Builds the display fact lines: the requested level with the real execution backend, the L2/L3
    ///         isolation declarations, file permissions (the broad-read baseline and this call's requested
    ///         write roots), the network permission (exact F6 wording), scope validity, and active grant summaries.
    ///         An external MCP call skips the local-execution and path branches and shows the destination, the
    ///         original tool name and the single-confirmation semantics instead.
    ///     </para>
    /// </summary>
    public static IReadOnlyList<string> DescribeLines(
        ToolPreparation           preparation,
        PermissionLevel           level,
        IReadOnlyList<GrantScope> allowedScopes,
        IReadOnlyList<Grant>      activeGrants,
        string?                   workspaceRoot           = null,
        bool                      canSavePersistentRule   = false,
        string?                   verifiedExecutablePath  = null,
        string?                   verifiedExecutableSha256 = null,
        PersistentCommandRuleProposal? ruleWriteProposal = null)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(allowedScopes);
        ArgumentNullException.ThrowIfNull(activeGrants);

        var lines            = new List<string>(8);
        if (preparation.Capability == "permission.rules.write")
        {
            lines.Add("backend: trusted host rule service (requires explicit human confirmation; AI auto-approval bypassed)");
            // 差异只能来自授权阶段构建的冻结提案：计划内没有提案说明目标未通过边界检查或无法核实。
            var proposal = ruleWriteProposal ?? FrozenCapabilityScopeReader.TryGetRuleProposal(preparation);
            if (proposal is null)
                lines.Add("diff: unavailable — the rule target could not be verified against the resource boundary; " +
                          "no change will be committed.");
            else
            {
                foreach (var diff in proposal.DiffLines) lines.Add(diff);
                foreach (var fact in proposal.RiskFacts) lines.Add(fact);
            }

            lines.Add("validity: confirms this one persistent rule change (this frozen rule revision will be written; " +
                      "the approved command itself is not a one-time grant)");
            return lines;
        }

        if (preparation.Capability == ToolCapabilities.McpCall)
        {
            lines.AddRange(DescribeExternalCall(preparation));
            return lines;
        }


        var isHostRequest    = preparation.RequestedBackend == ProcessExecutionBackendKind.Host;
        var isProcessExecute = preparation.Capability       == "process.execute";
        // 后端三分展示（H1）：沙箱命令、显式宿主申请与文件工具各自如实；文件工具运行在宿主
        // 进程内、按应用层可信边界检查（D7），展示不宣称 OS 强制。
        lines.Add(isProcessExecute switch
        {
            true when isHostRequest =>
                "backend: HostProcess — no OS sandbox isolation; runs with the host account's actual file and " +
                "network permissions; no UAC elevation",
            true =>
                "backend: WindowsSandbox — same sandbox account identity, non-administrator",
            _ =>
                "backend: host process (workspace file tools) — executes inside the TinyHarness host process " +
                "at the application-layer trusted boundary; not OS-enforced"
        });

        var requestedWriteRoots = preparation.RequestedWriteRoots;
        if (isProcessExecute && isHostRequest)
        {
            // 显式宿主申请（M1）：路由层清除沙箱网络标志，文件与网络权限如实按宿主账户展示。
            lines.Add("file permissions: the host account's actual file permissions (no OS sandbox)");
            lines.Add("network: not sandboxed — follows the host account's actual network permissions");
            lines.Add("host risk: granting a host build/test command also permits its build tasks, test code, and child processes to run on the host.");
            if (!string.IsNullOrWhiteSpace(workspaceRoot))
                lines.Add($"workspace: {workspaceRoot}");
            if (FrozenCapabilityScopeReader.TryGetProcessPlan(preparation) is { } hostPlan)
            {
                var displayExec = verifiedExecutablePath ?? hostPlan.ResolvedExecutable ?? hostPlan.Executable;
                var displaySha  = verifiedExecutableSha256 ?? hostPlan.ExecutableSha256;
                lines.Add($"executable: {displayExec}");
                if (!string.IsNullOrWhiteSpace(displaySha))
                    lines.Add($"executable sha256: {displaySha}");
                lines.Add($"arguments: {PersistentCommandRuleStore.FormatArgumentsJson(hostPlan.Arguments)}");
                lines.Add($"working directory: {hostPlan.WorkingDirectory}");
            }

            if (canSavePersistentRule)
                lines.Add("persistent rule options: exact matches this exact argument array only; prefix allows appending arbitrary additional arguments.");
        }
        else
        {
            lines.Add(requestedWriteRoots.Count > 0
                          ? "file permissions: broad read baseline (not limited to the workspace); requested write roots: " +
                            string.Join(", ", requestedWriteRoots)
                          : "file permissions: broad read baseline (not limited to the workspace); no write roots requested");
            lines.Add(preparation.RequiresNetworkAccess
                          ? "network: full network inside the sandbox — through the configured proxy when one is set " +
                            "(a broken proxy fails fast without direct fallback); direct full network when no proxy is configured"
                          : "network: none (sandbox network stays restricted)");
        }

        var validity = allowedScopes.Count == 0
            ? "(no grantable scope)"
            : string.Join(" / ", allowedScopes.Select(scope => scope switch
            {
                GrantScope.SingleOperation => "allow once (this attempt only)",
                GrantScope.Turn            => "turn (until this run ends)",
                GrantScope.Session         => "session (until this session closes)",
                _                          => scope.ToString()
            }));
        lines.Add($"validity: {validity}");

        var active = activeGrants.Where(grant => grant.State == GrantState.Active).ToArray();
        if (active.Length > 0)
        {
            lines.Add("active grants:");
            foreach (var grant in active) lines.Add("  " + GrantHistoryEntry.Describe(grant));
        }
        else
        {
            lines.Add("active grants: (none)");
        }

        return lines;
    }

    /// <summary>
    ///     <para>
    ///         外部 MCP 调用的事实行：目的地与工具的实际运行位置、登记的原始工具名、单次确认语义，
    ///         以及不存在“批准并保存规则”。目的地取自 Prepare 期写入的结构化注记；注记缺失时只展示
    ///         计划仍能确定的内容，不解析摘要文本。
    ///     </para>
    ///     <para>
    ///         The fact lines of an external MCP call: the destination and where the tool actually runs, the
    ///         registered original tool name, the single-confirmation semantics, and that no "approve and save
    ///         rule" exists. The destination comes from the structured annotation written during Prepare; without
    ///         it only what the plan still determines is shown, and summary text is never parsed.
    ///     </para>
    /// </summary>
    private static IEnumerable<string> DescribeExternalCall(ToolPreparation preparation)
    {
        var target = preparation.ExternalCallTarget;
        var destination = target is null
            ? "an external MCP server"
            : $"MCP server '{target.ServerId}' at {Host(target.Endpoint)}";
        yield return "external call: " + destination +
                     " — one request is sent from this computer to that server; the tool runs there under its " +
                     "own permissions, not in a local sandbox or host process";
        if (target is not null)
            yield return $"original tool name: '{target.OriginalToolName}' (published to the model as " +
                         $"{preparation.ToolName})";
        yield return "validity: confirms this one external call; grants and standing trust do not apply";
        yield return "reusable authority: none — there is no \"approve and save rule\" for an external MCP call; " +
                     "each call needs its own confirmation";
    }

    /// <summary>
    ///     <para>目的地只展示主机与非缺省端口；路径等其余部分由摘要与目标行如实给出。</para>
    ///     <para>The destination shows the host and a non-default port only; the path and the rest appear verbatim in the summary and target lines.</para>
    /// </summary>
    private static string Host(Uri endpoint) =>
        endpoint.IsDefaultPort ? endpoint.Host : endpoint.Authority;
}
