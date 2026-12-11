using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Services.McpClient;

public sealed partial class McpToolProvider
{
    private const int MaximumStdioEnvironmentCharacters = 8192;

    internal Action<int>? StdioProcessSuspended { get; init; }

    private sealed record ApprovedStdioLaunch(PreparedMcpStdioLaunch Launch, McpCredentialFilter Protection,
                                              long WorkspaceRevision, long PermissionRevision, long PauseRevision);

    /// <summary>
    ///     <para>启动前校验可信配置与后端，等待本次人工确认，再复核冻结计划。</para>
    ///     <para>Validates trusted settings and backend, awaits one human confirmation, then rechecks the frozen launch.</para>
    /// </summary>
    private async Task<ApprovedStdioLaunch?> ApproveStdioAsync(
        McpServerSettings server, McpServersSettings settings, SessionMcpToolRequest request,
        ApprovedStdioLaunch? interrupted, CancellationToken cancellationToken)
    {
        if (server.Stdio is not { } stdio || McpServerSettingsValidator.GetError(server) is not null)
            return SkipStdio(server.Id, "The stdio server configuration is invalid");
        if (stdio.Backend != ProcessExecutionBackendKind.Host || !OperatingSystem.IsWindows())
            return SkipStdio(server.Id, "The selected backend does not provide both stdio and process-tree ownership");
        if (WorkspaceAccess.IsReadOnly || _permissions.DeniesNonReadOnlyCapabilities ||
            _permissions.NonReadOnlyBlockReason is not null)
            return SkipStdio(server.Id, "The current workspace or session does not allow stdio launch");
        if (request.EnsureMcpStdioSandboxReadyAsync is not { } ensureSandbox ||
            request.ApproveStdioStartAsync is not { } approve)
            return SkipStdio(server.Id, "The sandbox readiness or human launch approval channel is unavailable");

        var workspaceRevision = WorkspaceAccess.Revision;
        var permissionRevision = _permissions.AuthorizationRevision;
        var fingerprint = McpFingerprint.Of(ConfigIdentity(server));
        using var launchCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, request.StdioStartInvalidationToken);
        var launchToken = launchCancellation.Token;
        try
        {
            launchToken.ThrowIfCancellationRequested();
            if (!await ensureSandbox(launchToken).ConfigureAwait(false))
                return SkipStdio(server.Id, "The sandbox is not ready for host process execution");
            if (interrupted is not null &&
                (!IsStdioRevisionCurrent(interrupted.WorkspaceRevision, interrupted.PermissionRevision) ||
                 await ReadApprovedStdioCredentialsAsync(server, stdio, request, interrupted.Launch, fingerprint, launchToken)
                      .ConfigureAwait(false) is null))
                return SkipStdio(server.Id, "The approved configuration or permissions changed while the run was paused");
            if (!TryResolveStdioEnvironment(stdio, settings, request, out var environment, out var credentialValues))
                return SkipStdio(server.Id, "The stdio launch configuration or environment intersects a protected credential or an environment limit");

            var launch = await Task.Run(() => PrepareStdioLaunch(stdio, environment), launchToken).ConfigureAwait(false);
            launchToken.ThrowIfCancellationRequested();
            if (launch is null)
                return SkipStdio(server.Id, "The local executable or working directory could not be verified");
            if (!IsStdioRevisionCurrent(workspaceRevision, permissionRevision))
                return SkipStdio(server.Id, "The workspace or session authorization changed before launch approval");
            if (ContainsStdioCredential(launch, request, credentialValues))
                return SkipStdio(server.Id, "The stdio launch details contain a protected credential");

            var approval = new McpStdioLaunchApprovalRequest(server.Id, launch.Executable.Path, launch.Arguments,
                                                            launch.WorkingDirectory.FinalPath, launch.Environment.Keys.Order(StringComparer.Ordinal).ToArray(),
                                                            launch.Executable.Sha256, "HostProcess", "None (host account permissions)");
            var resolution = await approve(approval, launchToken).ConfigureAwait(false);
            launchToken.ThrowIfCancellationRequested();
            if (resolution is not { Kind: ApprovalResolutionKind.Granted, Scope: GrantScope.SingleOperation, SavePersistentRuleMatch: null })
                return SkipStdio(server.Id, "The user did not approve this single stdio launch");

            var pauseRevision = request.StdioStartControl?.PauseRevision() ?? 0;
            if (!IsStdioRevisionCurrent(workspaceRevision, permissionRevision) ||
                !await ensureSandbox(launchToken).ConfigureAwait(false))
                return SkipStdio(server.Id, "The workspace, session authorization or sandbox readiness changed after launch approval");
            var currentCredentials = await ReadApprovedStdioCredentialsAsync(server, stdio, request, launch, fingerprint, launchToken)
                                      .ConfigureAwait(false);
            if (currentCredentials is null)
                return SkipStdio(server.Id, "The configuration or protected environment changed after launch approval");
            if (!IsStdioRevisionCurrent(workspaceRevision, permissionRevision))
                return SkipStdio(server.Id, "The workspace or session authorization changed after launch approval");

            launchToken.ThrowIfCancellationRequested();
            // B 持有文件与目录身份，在真正创建进程时复核；这里冻结离开启动边界后应屏蔽的值。
            string[] launchValues = [stdio.Command, launch.Executable.Path, stdio.WorkingDirectory, launch.WorkingDirectory.FinalPath,
                                     .. launch.Arguments, .. launch.Environment.Keys, .. launch.Environment.Values];
            var protection = McpCredentialFilter.ForStdio(launchValues, credentialValues.Concat(currentCredentials),
                                                         request.ContainsKnownCredential);
            return new ApprovedStdioLaunch(launch, protection, workspaceRevision, permissionRevision, pauseRevision);
        }
        catch (OperationCanceledException) when (launchToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SkipStdio(server.Id, "The Run changed during stdio launch approval");
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SkipStdio(server.Id, $"The stdio launch could not be prepared ({ex.GetType().Name})");
        }
    }

    private async Task<string[]?> ReadApprovedStdioCredentialsAsync(
        McpServerSettings server, McpStdioSettings stdio, SessionMcpToolRequest request, PreparedMcpStdioLaunch launch,
        string fingerprint, CancellationToken cancellationToken)
    {
        var latest = await _settings.GetAsync(cancellationToken).ConfigureAwait(false);
        if (latest.LoadError is not null ||
            !latest.Settings.Servers.TryGetValue(server.Id, out var current) || !current.Enabled ||
            fingerprint != McpFingerprint.Of(ConfigIdentity(current)) ||
            !TryResolveStdioEnvironment(stdio, latest.Settings, request, out var environment, out var credentials) ||
            !SameEnvironment(launch.Environment, environment) || ContainsStdioCredential(launch, request, credentials))
            return null;

        return credentials;
    }

    private void CommitStdioResume(
        ApprovedStdioLaunch approved, SessionMcpToolRequest request, Action resume, CancellationToken cancellationToken)
    {
        if (request.StdioStartControl is { } control) control.Commit(approved.PauseRevision, ConfirmAndResume, cancellationToken);
        else ConfirmAndResume();

        void ConfirmAndResume()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsStdioRevisionCurrent(approved.WorkspaceRevision, approved.PermissionRevision))
                throw new InvalidOperationException("MCP launch authorization changed before the process was resumed.");
            resume();
        }
    }

    private ApprovedStdioLaunch? SkipStdio(string serverId, string reason)
    {
        Report(McpDiagnosticKind.Discovery, serverId, null, reason + "; the stdio server was skipped.");
        return null;
    }

    private bool IsStdioRevisionCurrent(long workspaceRevision, long permissionRevision) =>
        !WorkspaceAccess.IsReadOnly && WorkspaceAccess.Revision == workspaceRevision &&
        _permissions is { DeniesNonReadOnlyCapabilities: false, NonReadOnlyBlockReason: null } &&
        _permissions.AuthorizationRevision == permissionRevision;

    private static PreparedMcpStdioLaunch? PrepareStdioLaunch(
        McpStdioSettings stdio, IReadOnlyDictionary<string, string> environment)
    {
        if (!PreparedMcpStdioLaunch.IsLocalExecutablePath(stdio.Command) ||
            !PreparedMcpStdioLaunch.IsLocalPath(stdio.WorkingDirectory) ||
            !PersistentCommandExecutableResolver.TryResolveAbsolute(stdio.Command, out var executable, out _) ||
            executable is null || !PreparedMcpStdioLaunch.IsLocalExecutablePath(executable.Path)) return null;

        var directory = SandboxFinalPathResolver.TryResolveDirectoryIdentity(stdio.WorkingDirectory);
        return directory is not null && PreparedMcpStdioLaunch.IsLocalPath(directory.FinalPath)
            ? new PreparedMcpStdioLaunch(executable, stdio.Arguments, directory, environment)
            : null;
    }

    private bool TryResolveStdioEnvironment(
        McpStdioSettings stdio, McpServersSettings settings, SessionMcpToolRequest request,
        out Dictionary<string, string> environment, out string[] credentialValues)
    {
        environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var credentialNames = settings.Servers.Values.Where(server => server.Transport == McpTransportKind.StreamableHttp)
                                      .Select(server => server.BearerTokenEnvironmentVariable).OfType<string>()
                                      .Concat(settings.ModelCredentialEnvironmentNames).Where(name => name.Length > 0)
                                      .ToHashSet(StringComparer.OrdinalIgnoreCase);
        credentialValues = credentialNames.Select(_readEnvironmentVariable).OfType<string>().Where(value => value.Length > 0).ToArray();
        var known = request.ContainsKnownCredential;
        var protectedValues = credentialValues;
        bool IsProtected(string value) => known?.Invoke(value) == true ||
                                          protectedValues.Any(secret => value.Contains(secret, StringComparison.Ordinal));

        if (IsProtected(stdio.Command) || IsProtected(stdio.WorkingDirectory) || stdio.Arguments.Any(IsProtected)) return false;
        var characters = 0;
        foreach (var name in stdio.EnvironmentAllowlist)
        {
            if (credentialNames.Contains(name) || IsProtected(name)) return false;
            if (_readEnvironmentVariable(name) is not { } value) continue;
            if (value.Length > MaximumStdioEnvironmentCharacters || value.Any(char.IsControl) || IsProtected(value)) return false;
            characters += name.Length + value.Length + 2;
            if (characters > MaximumStdioEnvironmentCharacters) return false;
            environment.Add(name, value);
        }

        return true;
    }

    private static bool ContainsStdioCredential(
        PreparedMcpStdioLaunch launch, SessionMcpToolRequest request, string[] credentialValues)
    {
        string[] fields = [launch.Executable.Path, launch.WorkingDirectory.FinalPath, .. launch.Arguments,
                           .. launch.Environment.Keys, .. launch.Environment.Values];
        return fields.Any(field => request.ContainsKnownCredential?.Invoke(field) == true ||
                                   credentialValues.Any(secret => field.Contains(secret, StringComparison.Ordinal)));
    }

    private static bool SameEnvironment(IReadOnlyDictionary<string, string> approved, IReadOnlyDictionary<string, string> current) =>
        approved.Count == current.Count && approved.All(pair => current.TryGetValue(pair.Key, out var value) && pair.Value == value);
}
