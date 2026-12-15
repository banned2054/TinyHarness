using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Cli.Services;

/// <summary>
///     <para>
///         展示副作用范围、执行分类与原始补丁预览，并读取本次运行的审批结论；命令摘要仍隐藏已知密钥。
///         非交互输入不是拒绝：返回 Unavailable，明确表示操作未执行。
///     </para>
///     <para>
///         Shows the side-effect scope, execution level and original patch preview, then reads one run-scoped
///         resolution; command summaries still hide known keys. Non-interactive input is not a denial — it
///         returns Unavailable, stating plainly that nothing executed.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         只有调用方显式声明交互输入时才读取审批；重定向输入即使包含有效批准词也不授予权限。
///         注入读取器的测试须显式传入 <c>interactive: true</c>，不依赖测试宿主的控制台状态。
///     </para>
///     <para>
///         An approval is read only when the caller explicitly declares interactive input; redirected input
///         never grants permission even when it contains a valid approval word. Tests that inject a reader
///         must pass <c>interactive: true</c> instead of relying on the test host's console state.
///     </para>
/// </remarks>
internal sealed class ConsoleApprovalProvider(
    TextReader                           input,
    TextWriter                           output,
    IReadOnlyDictionary<string, string>? knownSecrets = null,
    bool                                 interactive  = false) : IApprovalProvider
{
    private readonly DisplaySecretRedactor _redactor = new(knownSecrets);

    /// <summary>
    ///     <para>创建使用标准输入输出的交互式审批器；输入被重定向时按非交互处理。</para>
    ///     <para>
    ///         Creates an interactive approval provider backed by standard input and output; a redirected
    ///         input is treated as non-interactive.
    ///     </para>
    /// </summary>
    public ConsoleApprovalProvider() : this(Console.In, Console.Out, null, !Console.IsInputRedirected)
    {
    }

    /// <summary>
    ///     <para>
    ///         显示执行分类、副作用摘要、规范化目标、补丁预览与可授权范围，再把输入映射为审批结论。
    ///         调用方未声明交互输入时返回 Unavailable；无法识别的输入按拒绝处理。
    ///         外部 MCP 调用使用独立标题与选项：只有“确认本次外部调用”与“拒绝”，不显示规则保存或 Turn/Session 范围。
    ///     </para>
    ///     <para>
    ///         Shows the execution level, side-effect summary, normalized targets, patch preview and grantable
    ///         scopes, then maps the input to a resolution. Without a declared interactive input the provider
    ///         returns Unavailable; unrecognized input is treated as a denial. An external MCP call uses its own
    ///         title and options: only "confirm this one external call" and "deny", with no rule saving and no
    ///         Turn/Session scope.
    ///     </para>
    /// </summary>
    public async Task<ApprovalResolution> PromptAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!interactive)
        {
            await output.WriteLineAsync("! A side effect requires approval, but non-interactive input cannot approve it.")
                        .ConfigureAwait(false);
            return ApprovalResolution.Unavailable("No interactive approval input is available; the operation was not executed.");
        }

        var preparation = request.Preparation;
        if (preparation.McpImageApproval is not null)
            return ApprovalResolution.Unavailable("The CLI cannot preview MCP images. Review this request in Desktop.");

        var isExternal  = request.IsExternalCall;
        var isMcpLaunch = preparation.Capability == McpStdioLaunchApprovalRequest.Capability;
        if (isMcpLaunch && LaunchDetailsWouldBeHidden(request))
            return ApprovalResolution.Unavailable("The MCP launch details could not be displayed safely.");

        await output.WriteLineAsync().ConfigureAwait(false);
        // 规则变更批准即提交持久变更；外部 MCP 调用把参数发往外部 server：两者各用独立标题，不套用普通副作用措辞。
        await output.WriteLineAsync(request.IsRuleChange
                                        ? "! Agent requests a persistent command-rule change:"
                                        : isExternal
                                            ? "! Agent requests an external MCP call:"
                                            : isMcpLaunch ? "! Start a local MCP stdio server:"
                                            : "! Agent requests a side effect:")
                    .ConfigureAwait(false);
        await output.WriteLineAsync($"  level: {DescribeLevel(request.Level, isExternal)}").ConfigureAwait(false);
        if (preparation.RiskLevel == ToolRiskLevel.Elevated)
            await output
                 .WriteLineAsync("  RISK: elevated — shell syntax can chain commands, redirect output, and expand variables.")
                 .ConfigureAwait(false);

        // 命令摘要与外部 MCP 调用摘要都会离开本机边界（执行或发往外部 server）：已知密钥在展示时隐藏并标记。
        var commandRedactor = preparation.Capability is "process.execute" or ToolCapabilities.McpCall || isMcpLaunch
            ? _redactor : null;
        await output.WriteLineAsync($"  {TerminalDisplay.Format(preparation.Summary, commandRedactor)}")
                    .ConfigureAwait(false);
        foreach (var target in preparation.TargetPaths)
            await output.WriteLineAsync($"  target: {TerminalDisplay.Format(target, isMcpLaunch ? _redactor : null)}")
                        .ConfigureAwait(false);

        if (preparation.ToolName == "apply_patch")
        {
            var patch = preparation.Arguments["patch"]?.GetValue<string>()
                     ?? throw new InvalidDataException("Cannot approve apply_patch without a patch preview.");
            await output.WriteLineAsync("  Proposed diff (control characters are escaped):").ConfigureAwait(false);
            await output.WriteLineAsync(TerminalDisplay.Format(patch)).ConfigureAwait(false);
        }
        else if (preparation.ToolName == "edit_file")
        {
            var target = preparation.Arguments["target"]?.GetValue<string>()
                      ?? throw new InvalidDataException("Cannot approve edit_file without target text.");
            var replacement = preparation.Arguments["replacement"]?.GetValue<string>()
                           ?? throw new InvalidDataException("Cannot approve edit_file without replacement text.");
            var replaceAll = preparation.Arguments["replaceAll"]?.GetValue<bool>() ?? false;
            await output.WriteLineAsync($"  mode: {(replaceAll ? "replace all occurrences" : "replace unique match")}")
                        .ConfigureAwait(false);
            await output.WriteLineAsync("  Proposed edit (control characters are escaped):").ConfigureAwait(false);
            await output.WriteLineAsync("  --- target").ConfigureAwait(false);
            await output.WriteLineAsync(TerminalDisplay.Format(target)).ConfigureAwait(false);
            await output.WriteLineAsync("  +++ replacement").ConfigureAwait(false);
            await output.WriteLineAsync(TerminalDisplay.Format(replacement)).ConfigureAwait(false);
        }
        else if (preparation.ToolName == "write_file")
        {
            var content = preparation.Arguments["content"]?.GetValue<string>()
                       ?? throw new InvalidDataException("Cannot approve write_file without content preview.");
            var overwrite = preparation.Arguments["overwrite"]?.GetValue<bool>() ?? false;
            await output.WriteLineAsync($"  mode: {(overwrite ? "create or overwrite existing file" : "create new file only")}")
                        .ConfigureAwait(false);
            await output.WriteLineAsync("  Proposed content (control characters are escaped):").ConfigureAwait(false);
            await output.WriteLineAsync(TerminalDisplay.Format(content)).ConfigureAwait(false);
        }

        if (preparation.RequiresNetworkAccess)
            await output
                 .WriteLineAsync("  NETWORK: full network access inside the sandbox (possibly through your local proxy); not a domain-level narrow grant.")
                 .ConfigureAwait(false);
        // 展示事实行与 CLI/桌面两端一致：后端与隔离声明、文件与网络权限、有效期、活动授权摘要。
        foreach (var displayNote in request.DisplayNotes ?? [])
            await output.WriteLineAsync($"  fact: {TerminalDisplay.Format(_redactor.Redact(displayNote))}")
                        .ConfigureAwait(false);
        if (request.ReviewerNote is { } note)
            await output.WriteLineAsync($"  reviewer: {TerminalDisplay.Format(note)}").ConfigureAwait(false);

        var scopes = request.AllowedScopes;
        if (request.IsRuleChange)
        {
            // 持久规则变更只有「确认并保存」与「拒绝」两个结论；按次措辞在这里会造成误解。
            await output.WriteLineAsync("  This approval commits one persistent rule change; it is not a one-time command grant.")
                        .ConfigureAwait(false);
            await output.WriteLineAsync("  [y]es confirms and saves this exact rule change / [d]eny.").ConfigureAwait(false);
        }
        else if (isExternal)
        {
            // 外部 MCP 调用只有“确认本次”与“拒绝”：没有可保存的规则，也不提供 Turn/Session 范围。
            await output.WriteLineAsync(
                                         "  This confirmation covers this one external call only; grants and standing trust do " +
                                         "not apply, and there is no rule to save.")
                        .ConfigureAwait(false);
            await output.WriteLineAsync("  [y]es confirms this one external call / [d]eny.").ConfigureAwait(false);
        }
        else if (isMcpLaunch)
        {
            await output.WriteLineAsync("  [y]es starts this server for this run / [d]eny. Tool calls require separate approval.")
                        .ConfigureAwait(false);
        }
        else
        {
            await output.WriteLineAsync(ScopeHelp(scopes, request.CanSavePersistentRule)).ConfigureAwait(false);
            await output.WriteLineAsync("  Turn/session approvals last for the remainder of this run/session only;")
                        .ConfigureAwait(false);
            await output.WriteLineAsync("  they never survive a restart and are not saved as reusable authority.")
                        .ConfigureAwait(false);
            if (request.CanSavePersistentRule)
                await output.WriteLineAsync("  [a] allows this call only; [r]/[p] approves this call AND saves a confirmed persistent host rule.")
                            .ConfigureAwait(false);
        }
        await output.WriteAsync("  choice: ").ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        var line = input switch
        {
            ChatInputRouter router when isMcpLaunch =>
                await router.ReadStdioLaunchApprovalLineAsync(cancellationToken).ConfigureAwait(false),
            ExclusiveInputReader exclusive when isExternal || isMcpLaunch =>
                await exclusive.ReadExternalApprovalLineAsync(cancellationToken).ConfigureAwait(false),
            _ => await input.ReadLineAsync(cancellationToken).ConfigureAwait(false)
        };
        if (isExternal || isMcpLaunch) cancellationToken.ThrowIfCancellationRequested();
        if (line is null)
            return ApprovalResolution.Unavailable("No interactive input available; the operation was not executed.");

        var choice = line.Trim().ToLowerInvariant();
        if (isMcpLaunch)
            return choice is "y" or "yes"
                ? ApprovalResolution.Granted(GrantScope.SingleOperation)
                : ApprovalResolution.Denied("The MCP server launch was not approved.");

        if (request.IsRuleChange)
        {
            // 只接受明确的保存确认；once/allow once 这类按次措辞按未识别处理，避免误导为一次性授权。
            if (choice is "y" or "yes") return ApprovalResolution.Granted(GrantScope.SingleOperation);
            if (choice is "d" or "deny" or "n" or "no")
                return ApprovalResolution.Denied("Denied by the user.");
            return ApprovalResolution.Denied(
                $"Unrecognized confirmation '{choice}' for a persistent rule change; treated as a denial.");
        }

        if (request.CanSavePersistentRule && choice is "r" or "rule" or "save")
            return ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Exact);
        if (request.CanSavePersistentRule && choice is "p" or "prefix")
            return ApprovalResolution.GrantedAndSaveRule(PersistentCommandRuleMatchKind.Prefix);
        if (choice is "t" or "turn" && scopes.Contains(GrantScope.Turn))
            return ApprovalResolution.Granted(GrantScope.Turn);
        if (choice is "s" or "session" && scopes.Contains(GrantScope.Session))
            return ApprovalResolution.Granted(GrantScope.Session);
        if (choice is "a" or "allow" or "once" or "allow once" or "y" or "yes")
            return ApprovalResolution.Granted(GrantScope.SingleOperation);
        if (choice is "d" or "deny" or "n" or "no")
            return ApprovalResolution.Denied("Denied by the user.");

        // 无法识别的输入按拒绝处理：宁可不执行。
        return ApprovalResolution.Denied($"Unrecognized approval input '{choice}'; treated as a denial.");
    }

    private bool LaunchDetailsWouldBeHidden(ApprovalRequest request) =>
        _redactor.Redact(request.Preparation.ToolName) != request.Preparation.ToolName ||
        _redactor.Redact(request.Preparation.Summary) != request.Preparation.Summary ||
        request.Preparation.TargetPaths.Any(path => _redactor.Redact(path) != path) ||
        (request.DisplayNotes?.Any(note => _redactor.Redact(note) != note) ?? false);

    /// <summary>把执行分类转成面向终端的说明；外部 MCP 调用不是本机执行，按“发往外部 server 的单次请求”说明。</summary>
    private static string DescribeLevel(PermissionLevel level, bool externalCall) => externalCall
        ? $"{(int)level} (external MCP call: one request is sent from this computer to the server below; single operation only)"
        : level switch
        {
            PermissionLevel.Level1 => "1 (sandbox baseline)",
            PermissionLevel.Level2 => "2 (sandbox add-on: outside paths, metadata writes or network)",
            PermissionLevel.Level3 => "3 (host execution, no OS isolation, single operation only)",
            _                      => "unclassified (fail-closed approval)"
        };

    /// <summary>按可授权范围生成输入说明。</summary>
    private static string ScopeHelp(IReadOnlyList<GrantScope> scopes, bool canSavePersistentRule)
    {
        var parts = new List<string> { "[a]llow once" };
        if (canSavePersistentRule)
        {
            parts.Add("[r]ule (approve + save exact host rule)");
            parts.Add("[p]refix (approve + save prefix host rule; allows appended args)");
        }
        if (scopes.Contains(GrantScope.Turn)) parts.Add("[t]urn (this run)");
        if (scopes.Contains(GrantScope.Session)) parts.Add("[s]ession (this running instance, explicit opt-in)");
        return "  " + string.Join(" / ", parts) + " / [d]eny.";
    }
}
