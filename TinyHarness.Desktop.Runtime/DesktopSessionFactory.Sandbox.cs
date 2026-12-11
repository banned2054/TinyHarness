using System.ComponentModel;
using System.Runtime.CompilerServices;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Desktop.Runtime;

public sealed partial class DesktopSessionFactory
{
    /// <summary>
    ///     <para>隔离测试可替换基线读保护规划；生产默认使用真实的可取消顶层规划。</para>
    ///     <para>
    ///         Allows isolated tests to replace the baseline read-protection planning; production uses the real
    ///         cancellable top-level planning.
    ///     </para>
    /// </summary>
    internal Func<CancellationToken, SandboxBaselineReadProtection?>? BaselineReadProtectionOverride { get; init; }
    internal Func<CancellationToken, ValueTask<bool>>? StdioSandboxReadinessOverride { get; init; }

    /// <summary>
    ///     <para>为两个 Shell 作用域延迟组合执行栈，并为 stdio 提供独立的只读部署检查。</para>
    ///     <para>Defers composition for both shell scopes and supplies an independent read-only deployment check for stdio.</para>
    /// </summary>
    private (PermissionShellTool Shell, Func<CancellationToken, ValueTask<bool>> EnsureReady) CreateDeferredSandboxShell(
        string rulesDirectory, ShellTool hostShell, Func<string, CancellationToken, ShellTool> initialize)
    {
        var deferred   = new DeferredSandboxShell(rulesDirectory, initialize);
        var restricted = new DeferredShellTool(ShellTool.CreateDefinition(windowsRestrictedTokenSandbox : true),
                                               deferred);
        var host = new DeferredShellTool(hostShell.Definition, deferred, hostShell);
        return (new PermissionShellTool(restricted, host), async token =>
        {
            var user = await LoadUserConfigAsync(token).ConfigureAwait(false);
            var settings = user.Settings?.WindowsSandbox;
            var trust = StandingTrustEvaluation.Evaluate(settings, user.Settings?.Permissions);
            var effectiveSettings = StandingTrustEvaluation.EffectiveSandboxSettings(settings, trust);
            return await hostShell.IsSandboxDeploymentReadyForHostLaunchAsync(effectiveSettings, _appBaseDirectory, token)
                                  .ConfigureAwait(false);
        });
    }

    /// <summary>
    ///     <para>任何覆盖规则目录的有效读根都必须有对应的拒读路径。</para>
    ///     <para>Every effective read root covering the rules directory requires a corresponding deny-read path.</para>
    /// </summary>
    private static void EnsureCommandRulesReadProtection(SandboxIsolationPolicy policy, string rulesDirectory)
    {
        if (policy.DenyReadPaths.Any(path => Workspace.IsInside(path, rulesDirectory))) return;
        if (policy.EffectiveReadRoots.Concat(policy.BaselineReadRoots)
                  .Any(path => WindowsSandboxComposer.OverlapsProtection(path, rulesDirectory)))
            throw new InvalidOperationException(
                $"Sandbox unavailable: a sandbox read root exposes command rules directory '{rulesDirectory}'. " +
                "Remove the overlapping read root or restore the deny-read protection, then retry.");
    }

    /// <summary>
    ///     <para>两个 Shell 作用域共享延迟组合；仅复用与当前规则目录身份相符的成功结果。</para>
    ///     <para>
    ///         Both shell scopes share deferred composition, reusing only a successful result for the current rules
    ///         directory identity.
    ///     </para>
    /// </summary>
    private sealed class DeferredSandboxShell(
        string rulesDirectory, Func<string, CancellationToken, ShellTool> initialize)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private Composition? _composition;

        /// <summary>
        ///     <para>验证当前目录并在后台组合；失败或取消后可在同一会话重试。</para>
        ///     <para>Checks the active directory and composes in the background, allowing retries after failure or cancellation.</para>
        /// </summary>
        public async ValueTask<Composition> GetReadyAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var composition = await Task.Run(() => Compose(cancellationToken), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                _composition = composition;
                return composition;
            }
            finally
            {
                _gate.Release();
            }
        }

        private Composition Compose(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RulesDirectoryBinding binding;
            try
            {
                var path = PersistentCommandRuleStore.EnsureRulesDirectoryReady(rulesDirectory);
                var directory = WorkspaceDirectoryIdentity.Capture(path);
                var target = SandboxFinalPathResolver.TryResolveDirectoryIdentity(path)
                          ?? throw new IOException("Cannot resolve the final path and identity.");
                binding = new RulesDirectoryBinding(directory, target);
            }
            catch (Exception ex) when (IsDirectoryFailure(ex))
            {
                throw RulesDirectoryUnavailable(rulesDirectory, ex);
            }

            if (_composition is { } ready && ready.RulesDirectory == binding) return ready;

            using var pinned = binding.Pin();
            var shell = initialize(binding.Target.FinalPath, cancellationToken);
            return new Composition(shell, binding);
        }

        public sealed record Composition(ShellTool WorkspaceShell, RulesDirectoryBinding RulesDirectory);
    }

    private static bool IsDirectoryFailure(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception;

    private static InvalidOperationException RulesDirectoryUnavailable(string path, Exception cause) =>
        new($"Sandbox unavailable: could not secure command rules directory '{path}'. {cause.Message} " +
            "Restore access to a regular directory at this location, then retry.", cause);

    /// <summary>
    ///     <para>绑定配置路径和实际目录，在组合和执行期间固定已验证的落点。</para>
    ///     <para>Binds the configured path and actual directory, pinning the verified target during composition and execution.</para>
    /// </summary>
    private sealed record RulesDirectoryBinding(WorkspaceDirectoryIdentity Configured, SandboxFileIdentity Target)
    {
        public IDisposable? Pin()
        {
            if (!SandboxFinalPathResolver.TryOpenAndVerifyDirectoryLocked(Target.FinalPath, Target, null,
                                                                        out var handle, out var error))
                throw RulesDirectoryUnavailable(Configured.Path, new IOException(error));

            try
            {
                Configured.EnsureUnchanged();
                if (SandboxFinalPathResolver.TryResolveDirectoryIdentity(Configured.Path) != Target)
                    throw new IOException("The configured path no longer resolves to the protected directory.");
                return handle;
            }
            catch (Exception ex) when (IsDirectoryFailure(ex))
            {
                handle?.Dispose();
                throw RulesDirectoryUnavailable(Configured.Path, ex);
            }
        }
    }

    /// <summary>
    ///     <para>为冻结的 Shell 计划保留目录身份，派发前验证并固定该目录。</para>
    ///     <para>Associates each frozen shell plan with its rules directory identity and pins the directory at dispatch.</para>
    /// </summary>
    private sealed class DeferredShellTool(
        ToolDefinition definition, DeferredSandboxShell sandbox, ShellTool? hostShell = null) : ITool
    {
        private readonly ConditionalWeakTable<PreparedProcessExecution, DeferredSandboxShell.Composition> _prepared =
            new();

        public ToolDefinition Definition => definition;

        public ToolPreparation Prepare(ChatToolCall call) =>
            throw new InvalidOperationException("The shell requires cancellable asynchronous preparation.");

        public async ValueTask<ToolPreparation> PrepareAsync(ChatToolCall call, CancellationToken cancellationToken)
        {
            var composition = await sandbox.GetReadyAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var preparation = (hostShell ?? composition.WorkspaceShell).Prepare(call);
            _prepared.Add((PreparedProcessExecution)preparation.ExecutionPlan!, composition);
            return preparation;
        }

        public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preparation.ExecutionPlan is not PreparedProcessExecution plan ||
                !_prepared.TryGetValue(plan, out var composition))
                throw new InvalidDataException("Missing prepared shell plan.");

            using var pinned = await Task.Run(composition.RulesDirectory.Pin, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await (hostShell ?? composition.WorkspaceShell).ExecuteAsync(preparation, cancellationToken)
                                                                 .ConfigureAwait(false);
        }
    }
}
