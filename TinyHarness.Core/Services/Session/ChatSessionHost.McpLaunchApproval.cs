using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Core.Services.Session;

/// <summary>
///     <para>供宿主审批的一次 stdio 启动事实；环境只包含传递的变量名。</para>
///     <para>The facts of one stdio launch for host approval; the environment contains forwarded names only.</para>
/// </summary>
internal sealed record McpStdioLaunchApprovalRequest(
    string ServerId, string ExecutablePath, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyList<string> EnvironmentNames, string ProgramIdentity, string Backend, string IsolationDescription)
{
    internal const string Capability = "mcp.start";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly SecretRedactor DiagnosticRedactor = new(null);

    /// <summary>
    ///     <para>生成单次人审请求；关键事实含受保护的值或无法完整转义时返回空。</para>
    ///     <para>Builds a single human approval, or returns null if a material fact contains a secret or cannot be escaped faithfully.</para>
    /// </summary>
    internal ApprovalRequest? CreatePrompt(Func<string, bool>? containsSecret)
    {
        if (!Path.IsPathFullyQualified(ExecutablePath) || !Path.IsPathFullyQualified(WorkingDirectory) ||
            string.IsNullOrWhiteSpace(ServerId) || string.IsNullOrWhiteSpace(ProgramIdentity) ||
            string.IsNullOrWhiteSpace(Backend) || string.IsNullOrWhiteSpace(IsolationDescription))
            return null;

        string[] fields = [ServerId, ExecutablePath, WorkingDirectory, ProgramIdentity, Backend, IsolationDescription,
                           .. Arguments, .. EnvironmentNames];
        try
        {
            foreach (var field in fields) _ = StrictUtf8.GetByteCount(field);
            if (fields.Any(ContainsHiddenValue)) return null;

            var executable = Quote(ExecutablePath);
            var directory  = Quote(WorkingDirectory);
            string[] notes =
            [
                $"Backend: {Quote(Backend)}",
                $"OS isolation: {Quote(IsolationDescription)}",
                $"Program identity: {Quote(ProgramIdentity)}",
                $"Working directory: {directory}",
                $"Arguments: [{string.Join(", ", Arguments.Select(Quote))}]",
                $"Forwarded environment names: [{string.Join(", ", EnvironmentNames.Select(Quote))}]"
            ];
            var preparation = new ToolPreparation
            {
                ToolName = Capability, Capability = Capability, CallId = Guid.NewGuid().ToString("N"),
                Arguments = new JsonObject(), Summary = $"Start MCP stdio server {Quote(ServerId)}",
                TargetPaths = [executable], RiskLevel = ToolRiskLevel.Standard
            };
            if (containsSecret is not null &&
                (containsSecret(executable) || containsSecret(preparation.Summary) || notes.Any(containsSecret)))
                return null;

            return new ApprovalRequest(preparation, PermissionLevel.Level3, [GrantScope.SingleOperation], null, null,
                                       DisplayNotes : notes, RequireHumanApproval : true);
        }
        catch (Exception ex) when (ex is EncoderFallbackException or JsonException or InvalidOperationException)
        {
            return null;
        }

        bool ContainsHiddenValue(string field)
        {
            if (containsSecret?.Invoke(field) == true) return true;
            var redacted = DiagnosticRedactor.Redact(field);
            return redacted != field && redacted.Contains("[REDACTED]", StringComparison.Ordinal);
        }
    }

    private static string Quote(string value) => $"\"{JsonEncodedText.Encode(value)}\"";
}

public sealed partial class ChatSessionHost
{
    internal Func<CancellationToken, ValueTask<bool>>? EnsureMcpStdioSandboxReadyAsync { get; init; }

    /// <summary>
    ///     <para>沿用宿主的进程就绪门，并在等待期间复核可信权限组合。</para>
    ///     <para>Uses the host's process-readiness gate and rechecks trusted permission composition around the wait.</para>
    /// </summary>
    private async ValueTask<bool> CheckMcpStdioLaunchReadinessAsync(
        SessionRunControl control, RunEventCorrelator? events, CancellationToken cancellationToken)
    {
        if (EnsureMcpStdioSandboxReadyAsync is not { } ensureReady) return false;
        while (true)
        {
            var pauseRevision = control.PauseRevision;
            await WaitForMcpStdioControlAsync(control, events, cancellationToken).ConfigureAwait(false);
            if (await Task.Run(CheckCompositionGuard, cancellationToken).ConfigureAwait(false) is not null ||
                !await ensureReady(cancellationToken).ConfigureAwait(false) ||
                await Task.Run(CheckCompositionGuard, cancellationToken).ConfigureAwait(false) is not null)
                return false;

            cancellationToken.ThrowIfCancellationRequested();
            if (control.PauseRevision == pauseRevision) return true;
        }
    }

    /// <summary>
    ///     <para>等待当前 Run 的 stdio 启动确认；补充输入或授权变更使旧答复失效。</para>
    ///     <para>Awaits stdio launch approval for the current run; amendments or authorization changes void the response.</para>
    /// </summary>
    private async Task<ApprovalResolution> PromptMcpStdioLaunchAsync(
        McpStdioLaunchApprovalRequest request, SessionRunControl control, RunEventCorrelator? events,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_approver is null ||
            _permissions is not { DeniesNonReadOnlyCapabilities: false } permissions ||
            InspectionPending || Session.PermissionMigrationPending)
            return ApprovalResolution.Unavailable("The session cannot approve an MCP server launch.");

        var amendment = control.AmendmentToken;
        if (control.HasAmendments)
            return ApprovalResolution.Unavailable("An amendment is pending; the MCP server was not started.");

        var prompt = request.CreatePrompt(_eventRedactor is { } redactor ? redactor.ContainsKnownSecret : null);
        if (prompt is null)
            return ApprovalResolution.Unavailable("The MCP launch details could not be displayed safely.");

        var revision = permissions.AuthorizationRevision;
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(control.Token, cancellationToken, amendment);
        ApprovalResolution resolution;
        try
        {
            resolution = await _approver.PromptAsync(prompt, waiting.Token).ConfigureAwait(false);
            if (resolution.Kind == ApprovalResolutionKind.Granted)
                await WaitForMcpStdioControlAsync(control, events, waiting.Token).ConfigureAwait(false);
            waiting.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (amendment.IsCancellationRequested &&
                                                 !control.Token.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            return ApprovalResolution.Unavailable("An amendment arrived; the MCP server was not started.");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            waiting.Token.ThrowIfCancellationRequested();
            return ApprovalResolution.Unavailable("The MCP launch approval channel is unavailable.");
        }

        if (permissions.AuthorizationRevision != revision || permissions.DeniesNonReadOnlyCapabilities)
            return ApprovalResolution.Unavailable("The session authorization changed; the MCP server was not started.");

        return resolution switch
        {
            { Kind: ApprovalResolutionKind.Granted, Scope: GrantScope.SingleOperation, SavePersistentRuleMatch: null } =>
                ApprovalResolution.Granted(GrantScope.SingleOperation),
            { Kind: ApprovalResolutionKind.Denied } => ApprovalResolution.Denied("The user denied the MCP server launch."),
            _ => ApprovalResolution.Unavailable("No single-operation approval was available for the MCP server launch.")
        };
    }

    private static Task WaitForMcpStdioControlAsync(
        SessionRunControl control, RunEventCorrelator? events, CancellationToken cancellationToken) =>
        control.WaitAsync(state => events?.PublishAsync(new HostEvent { Kind = HostEventKind.RunControlChanged, Payload = state },
                                                       cancellationToken) ?? ValueTask.CompletedTask,
                          cancellationToken);
}
