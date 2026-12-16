using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     <para>
///         面向模型的只读命令规则查询工具：列出当前工作区或全部持久宿主命令规则及其生效状态与文件修订，
///         不暴露直接写文件能力。
///     </para>
///     <para>
///         Read-only model-facing tool for listing persistent host command rules, their effective status, and the
///         current file revision without exposing direct file access.
///     </para>
/// </summary>
public sealed class ListCommandRulesTool(PersistentCommandRuleService ruleService, string workspaceRoot) : ITool
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    private static readonly JsonObject Schema = new()
    {
        ["type"]       = "object",
        ["properties"] = new JsonObject()
    };

    public ToolDefinition Definition { get; } = new()
    {
        Name        = "list_command_rules",
        Description = "Lists persistent host command rules for the current workspace, their effective status (active/pending/disabled/invalid), and the current fileRevision.",
        Parameters  = Schema
    };

    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args = ToolArgs.ParseObject(call);
        return new ToolPreparation
        {
            ToolName          = Definition.Name,
            CallId            = call.Id,
            Arguments         = args,
            Capability        = "permission.rules.read",
            Summary           = "list_command_rules (scope: workspace)",
            RiskLevel         = ToolRiskLevel.Standard,
            SessionConstraint = "list_command_rules:workspace",
            ExecutionPlan     = "workspace"
        };
    }

    public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        var loaded        = await ruleService.LoadAsync(cancellationToken).ConfigureAwait(false);
        var fullWorkspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));

        // 模型免审批查询严格限定在当前工作区，不暴露其他项目的规则、路径或参数。
        var entries = loaded.Entries
                            .Where(e => string.Equals(e.Rule.WorkspaceRoot, fullWorkspace, PathComparison))
                            .ToArray();

        var rulesArray = new JsonArray();
        foreach (var entry in entries)
        {
            var argsArray = new JsonArray();
            foreach (var arg in entry.Rule.Arguments) argsArray.Add((JsonNode?)JsonValue.Create(arg));

            var item = new JsonObject
            {
                ["id"]               = entry.Rule.Id,
                ["enabled"]          = entry.Rule.Enabled,
                ["status"]           = entry.Status.ToString(),
                ["revision"]         = entry.Revision,
                ["decision"]         = entry.Rule.Decision,
                ["executionScope"]   = entry.Rule.ExecutionScope,
                ["workspaceRoot"]    = entry.Rule.WorkspaceRoot,
                ["workingDirectory"] = entry.Rule.WorkingDirectory,
                ["executable"]       = entry.Rule.Executable,
                ["match"]            = PersistentCommandRuleStore.MatchToString(entry.Rule.Match),
                ["arguments"]        = argsArray
            };
            if (!string.IsNullOrWhiteSpace(entry.Diagnostic)) item["diagnostic"] = entry.Diagnostic;
            rulesArray.Add((JsonNode?)item);
        }

        var output = new JsonObject
        {
            ["fileRevision"] = loaded.FileRevision,
            ["valid"]        = loaded.IsValid,
            ["rules"]        = rulesArray
        };
        if (!string.IsNullOrWhiteSpace(loaded.FileError)) output["fileError"] = loaded.FileError;

        return new ToolResult
        {
            Succeeded = true,
            Content   = output.ToJsonString(IndentedOptions)
        };
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
}

/// <summary>
    ///     <para>
    ///         面向模型的受限命令规则变更工具：只接受规则 ID、结构化字段和期望基线修订。
    ///         准备阶段只校验参数。授权阶段通过硬限制后解析目标并冻结审批差异，派发只提交经确认的提案。
    ///     </para>
    ///     <para>
    ///         Restricted model-facing command rule mutation tool: accepts only rule ID, structured fields, and the
    ///         expected baseline revision. Preparation only validates arguments. Authorization resolves targets and
    ///         freezes the approval diff after hard limits pass; dispatch commits only the confirmed proposal.
    ///     </para>
    /// </summary>
public sealed class ManageCommandRulesTool(
    PersistentCommandRuleService           ruleService,
    string                                 workspaceRoot,
    Func<string, CancellationToken, Task>? onRuleCommittedAudit = null) : ITool
{
    private static readonly JsonSerializerOptions IndentedOptions = new() { WriteIndented = true };

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["action"] = new JsonObject
            {
                ["type"]        = "string",
                ["enum"]        = new JsonArray("create", "update", "enable", "disable", "delete", "confirm"),
                ["description"] = "Structured rule management action."
            },
            ["ruleId"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Identifier unique within the current workspace (ASCII letters, digits, '-', '_', '.')."
            },
            ["expectedRevision"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Expected fileRevision obtained from list_command_rules."
            },
            ["workspaceRoot"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Optional absolute root; must match the current session workspace."
            },
            ["workingDirectory"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Working directory relative to workspaceRoot; defaults to '.'."
            },
            ["executable"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Absolute executable path or bare command name resolvable to a verified executable (required for create/update)."
            },
            ["match"] = new JsonObject
            {
                ["type"]        = "string",
                ["enum"]        = new JsonArray("exact", "prefix"),
                ["description"] = "Argument matching mode. Defaults to 'exact'; 'prefix' allows appended arguments."
            },
            ["arguments"] = new JsonObject
            {
                ["type"]        = "array",
                ["items"]       = new JsonObject { ["type"] = "string" },
                ["description"] = "Argument list for the direct host command."
            },
            ["enabled"] = new JsonObject
            {
                ["type"]        = "boolean",
                ["description"] = "Whether the rule should be enabled (defaults to true for create/update)."
            }
        },
        ["required"] = new JsonArray("action", "ruleId", "expectedRevision")
    };

    public ToolDefinition Definition { get; } = new()
    {
        Name = "manage_command_rules",
        Description =
            "Proposes a structured persistent host command rule change (create, update, enable, disable, delete, or confirm). " +
            "All changes always require explicit human confirmation (even in AI auto-approval mode) and commit atomically " +
            "through the trusted host service against expectedRevision.",
        Parameters = Schema
    };

    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args             = ToolArgs.ParseObject(call);
        var rawAction        = JsonArgs.Required(args, "action").Trim().ToLowerInvariant();
        var ruleId           = JsonArgs.Required(args, "ruleId").Trim();
        var expectedRevision = JsonArgs.Required(args, "expectedRevision").Trim();
        var action           = ParseAction(rawAction);
        if (expectedRevision.Length == 0)
            throw new InvalidDataException("Tool argument 'expectedRevision' must specify the rules file revision.");

        // Prepare 只校验纯参数并冻结「要做什么」，不读取规则文件与任何宿主文件；
        // 目标解析与提案冻结属于授权阶段通过硬限制之后的动作。
        RuleChangeIntent? intent = action is PersistentCommandRuleAction.Create or PersistentCommandRuleAction.Update
            ? ReadChangeIntent(args, ruleId)
            : null;

        var workspace = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceRoot));
        var requested = JsonArgs.Optional(args, "workspaceRoot", workspace).Trim();
        if (!Path.IsPathFullyQualified(requested) ||
            !string.Equals(workspace, Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested)),
                           OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidDataException("Command rules can only be managed in the current workspace.");
        var constraint = $"manage_command_rules:{rawAction}:{ruleId}:{expectedRevision}:{workspace}";
        return new ToolPreparation
        {
            ToolName          = Definition.Name,
            CallId            = call.Id,
            Arguments         = args,
            Capability        = "permission.rules.write",
            Summary           = $"manage_command_rules: {rawAction} '{ruleId}'",
            RiskLevel         = ToolRiskLevel.Elevated,
            SessionConstraint = constraint,
            ExecutionPlan     = new PreparedRuleChange(action, ruleId, expectedRevision, intent, workspace)
        };
    }

    public ValueTask<ToolPreparation> PrepareAsync(ChatToolCall call, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Prepare(call));
    }

    public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<ToolResult>(
            new InvalidDataException("Command rule execution requires a verified, human-confirmed proposal."));
    }

    internal static Task<ToolResult> DispatchConfirmedProposalAsync(
        ITool tool, ToolPreparation preparation, PersistentCommandRuleProposal proposal,
        Func<CancellationToken, Task> validateBeforeCommitAsync, CancellationToken cancellationToken,
        Func<Action, CancellationToken, Task>? commitConfirmationAsync) => tool switch
    {
        WorkspaceAccessState.GuardedTool guarded =>
            guarded.ExecuteConfirmedProposalAsync(preparation, proposal, validateBeforeCommitAsync, cancellationToken,
                                                  commitConfirmationAsync),
        ManageCommandRulesTool ruleTool =>
            ruleTool.ExecuteConfirmedProposalAsync(preparation, proposal, validateBeforeCommitAsync, cancellationToken,
                                                   commitConfirmationAsync),
        _ => throw new InvalidDataException($"Tool '{preparation.ToolName}' cannot commit a confirmed rule proposal.")
    };

    /// <summary>
    ///     <para>
    ///         用审批卡展示并经人工确认的冻结提案提交规则变更：不再解析目标，目标漂移由提交阶段的
    ///         冻结身份复核拒绝。Agent Loop 的规则变更派发只走这个入口，使卡片与提交内容一致。
    ///     </para>
    ///     <para>
    ///         Commits the frozen proposal shown on the approval card and confirmed by the human: targets are not
    ///         re-resolved, and drift is rejected by the frozen-identity checks inside the commit. The Agent Loop
    ///         dispatches rule changes only through this entry so the card and the committed content agree.
    ///     </para>
    /// </summary>
    internal async Task<ToolResult> ExecuteConfirmedProposalAsync(
        ToolPreparation preparation, PersistentCommandRuleProposal confirmedProposal,
        Func<CancellationToken, Task> validateBeforeCommitAsync, CancellationToken cancellationToken,
        Func<Action, CancellationToken, Task>? commitConfirmationAsync = null)
    {
        ArgumentNullException.ThrowIfNull(confirmedProposal);
        if (preparation.ExecutionPlan is not PreparedRuleChange change || !change.Matches(confirmedProposal))
            throw new InvalidDataException("The confirmed rule proposal does not match the prepared rule change.");

        return await CommitAndDescribeAsync(confirmedProposal, validateBeforeCommitAsync, cancellationToken,
                                            commitConfirmationAsync)
            .ConfigureAwait(false);
    }

    private async Task<ToolResult> CommitAndDescribeAsync(
        PersistentCommandRuleProposal proposal, Func<CancellationToken, Task> validateBeforeCommitAsync,
        CancellationToken cancellationToken, Func<Action, CancellationToken, Task>? commitConfirmationAsync)
    {
        var commit = await ruleService.CommitProposalAsync(proposal, cancellationToken, validateBeforeCommitAsync,
                                                          commitConfirmationAsync)
                                      .ConfigureAwait(false);
        string? callbackAuditWarning = null;
        if (onRuleCommittedAudit is not null)
            try
            {
                await onRuleCommittedAudit(commit.AuditSummary, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                callbackAuditWarning = ex.Message;
            }

        var output = new JsonObject
        {
            ["ruleId"]       = commit.RuleId,
            ["action"]       = commit.Action.ToString().ToLowerInvariant(),
            ["ruleRevision"] = commit.RuleRevision,
            ["fileRevision"] = commit.FileRevision,
            ["status"]       = commit.Status?.ToString() ?? "Deleted",
            ["auditSummary"] = commit.AuditSummary
        };
        var combinedAuditWarning = string.Join("; ", new[] { commit.AuditWarning, callbackAuditWarning }
                                                    .Where(w => !string.IsNullOrWhiteSpace(w)));
        if (!string.IsNullOrWhiteSpace(combinedAuditWarning))
            output["auditWarning"] = combinedAuditWarning;

        return new ToolResult
        {
            Succeeded = true,
            Content   = output.ToJsonString(IndentedOptions)
        };
    }

    private static PersistentCommandRuleAction ParseAction(string raw) => raw switch
    {
        "create"  => PersistentCommandRuleAction.Create,
        "update"  => PersistentCommandRuleAction.Update,
        "enable"  => PersistentCommandRuleAction.Enable,
        "disable" => PersistentCommandRuleAction.Disable,
        "delete"  => PersistentCommandRuleAction.Delete,
        "confirm" => PersistentCommandRuleAction.Confirm,
        _         => throw new InvalidDataException($"Unsupported action '{raw}'; expected create, update, enable, disable, delete, or confirm.")
    };

    /// <summary>
    ///     <para>
    ///         读取 create/update 的规则字段并做纯参数校验；不解析可执行文件、不访问文件系统。
    ///         工作区路径要求绝对形式，可执行文件在本阶段只保留原样字符串，解析延后到授权之后。
    ///     </para>
    ///     <para>
    ///         Reads the create/update fields with pure argument validation; no executable resolution and no
    ///         file-system access. The workspace path must be absolute, and the executable stays a verbatim
    ///         string here — resolution is deferred until after authorization.
    ///     </para>
    /// </summary>
    private RuleChangeIntent ReadChangeIntent(JsonObject args, string ruleId)
    {
        var rawWorkspace     = JsonArgs.Optional(args, "workspaceRoot", workspaceRoot).Trim();
        var workingDirectory = JsonArgs.Optional(args, "workingDirectory", ".").Trim();
        var rawExecutable    = JsonArgs.Required(args, "executable").Trim();
        var match            = PersistentCommandRuleStore.ParseMatch(
            JsonArgs.Optional(args, "match", "exact").Trim().ToLowerInvariant(), "match");
        var arguments = JsonArgs.OptionalStringArray(args, "arguments", 256);
        var enabled   = ReadOptionalBool(args, "enabled") ?? true;

        if (!Path.IsPathFullyQualified(rawWorkspace))
            throw new InvalidDataException("Tool argument 'workspaceRoot' must be a fully qualified absolute path.");
        if (Path.IsPathRooted(workingDirectory))
            throw new InvalidDataException("Tool argument 'workingDirectory' must be relative to the workspace root.");

        var candidate = new PersistentCommandRule
        {
            Id               = ruleId,
            Enabled          = enabled,
            Decision         = PersistentCommandRule.AllowDecision,
            ExecutionScope   = PersistentCommandRule.HostScope,
            WorkspaceRoot    = rawWorkspace,
            WorkingDirectory = workingDirectory,
            Executable       = rawExecutable,
            Match            = match,
            Arguments        = arguments
        };
        return new RuleChangeIntent(candidate);
    }

    private static bool? ReadOptionalBool(JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null) return null;
        if (node is JsonValue value)
        {
            if (value.TryGetValue<bool>(out var parsed)) return parsed;
            if (value.GetValueKind() == JsonValueKind.Null) return null;
        }

        throw new InvalidDataException($"Tool argument '{name}' must be a boolean.");
    }

    /// <summary>
    ///     <para>
    ///         Prepare 冻结的规则变更意图：动作、规则 ID、期望基线修订，以及 create/update 的原始规则字段。
    ///         可执行文件此时尚未解析，授权阶段的提案构建负责解析并冻结目标身份。
    ///     </para>
    ///     <para>
    ///         The rule-change intent frozen at preparation: the action, rule ID, expected baseline revision, and
    ///         the raw rule fields for create/update. The executable is still unresolved; the authorization-stage
    ///         proposal build resolves and freezes the target identity.
    ///     </para>
    /// </summary>
    internal sealed record PreparedRuleChange(
        PersistentCommandRuleAction Action,
        string                      RuleId,
        string                      ExpectedRevision,
        RuleChangeIntent?           Intent,
        string                      Workspace)
    {
        public PersistentCommandRule? Candidate => Intent?.Candidate;

        internal bool Matches(PersistentCommandRuleProposal proposal) =>
            proposal.Action == Action &&
            (proposal.Before ?? proposal.After)?.InWorkspace(Workspace) == true &&
            string.Equals(proposal.RuleId, RuleId, StringComparison.Ordinal) &&
            string.Equals(proposal.ExpectedFileRevision, ExpectedRevision, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>create/update 的原始规则字段；可执行文件保持未解析形式。</para>
    ///     <para>The raw rule fields for create/update; the executable stays unresolved.</para>
    /// </summary>
    internal sealed record RuleChangeIntent(PersistentCommandRule Candidate);
}
