using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Serialization;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime;

/// <summary>
///     <para>目录授权的已确认结果或仍未知的终态。</para>
///     <para>A confirmed directory-grant outcome or an indeterminate end state.</para>
/// </summary>
public enum WorkspaceGrantOutcome
{
    Completed,
    Declined,
    Failed,
    DidNotFinish
}

/// <summary>
///     <para>授权已确认失败，且没有仍在运行的授权子进程；失败可能已产生部分 ACL 变更。</para>
///     <para>A confirmed grant failure with no running grant child; partial ACL changes may have occurred.</para>
/// </summary>
public sealed class WorkspaceGrantFailureException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);

/// <summary>
///     <para>可替换的目录权限检查与显式授权边界。</para>
///     <para>Replaceable directory permission checks and explicit authorization boundary.</para>
/// </summary>
public interface IWorkspaceAclGrant
{
    /// <summary>
    ///     <para>只读检查既有沙箱权限或普通 helper 的 ACL 准备能力，包含子项继承状态。</para>
    ///     <para>Checks existing sandbox permissions or the normal helper's preparation access, including child inheritance.</para>
    /// </summary>
    Task<bool> CanChangePermissionsAsync(WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>宿主确认精确范围后，以普通权限准备当前工作区；不启动组件或提权。</para>
    ///     <para>Prepares the current workspace at normal privilege after host scope consent, without components or elevation.</para>
    /// </summary>
    Task PrepareWithoutElevationAsync(WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>严格只读复核沙箱根授权及子项继承；管理能力不代表已就绪。</para>
    ///     <para>Strictly reads sandbox root grants and child inheritance; management access does not establish readiness.</para>
    /// </summary>
    Task<bool> IsReadyAsync(WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>仅在宿主确认之后申请授权；取消后结果可能仍未知。</para>
    ///     <para>Requests a grant only after host consent; cancellation may leave its result unknown.</para>
    /// </summary>
    Task<WorkspaceGrantOutcome> GrantAsync(WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken);
}

/// <summary>
///     <para>只为已确认目录启动专用 UAC 授权子进程；不运行 provisioning 或项目命令。</para>
///     <para>Starts a dedicated UAC grant child for a confirmed directory without provisioning or project commands.</para>
/// </summary>
public sealed partial class ProcessWorkspaceAclGrant(
    IReadOnlyList<string>   protectedPaths,
    IReadOnlyList<string>   writeRoots,
    WindowsSandboxSettings? sandboxSettings  = null,
    string?                 appBaseDirectory = null) : IWorkspaceAclGrant
{
    public const string HelperArgument = "--internal-workspace-acl";

    /// <inheritdoc />
    public async Task<bool> CanChangePermissionsAsync(
        WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return true;
        if (sandboxSettings is not null)
        {
            var preparedSids = await WorkspaceSandboxAclContext
                                    .TryGetPreparedRootSidsAsync(sandboxSettings, identity, cancellationToken)
                                    .ConfigureAwait(false);
            if (preparedSids is not null &&
                await WorkspaceAclInheritance.FindMissingAsync(identity, cancellationToken, preparedSids)
                                             .ConfigureAwait(false) is null)
                return true;
        }

        return WorkspaceDirectoryAcl.CanChangePermissions(identity) &&
               await WorkspaceAclInheritance.CanManageAsync(identity, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> IsReadyAsync(
        WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        identity.EnsureUnchanged();
        if (!OperatingSystem.IsWindows() || sandboxSettings is null) return false;
        using var pinned = WorkspaceDirectoryAcl.Pin(identity);
        var preparedSids = await WorkspaceSandboxAclContext
                                .TryGetPreparedRootSidsAsync(sandboxSettings, identity, cancellationToken)
                                .ConfigureAwait(false);
        return preparedSids is not null &&
               await WorkspaceAclInheritance.FindMissingAsync(identity, cancellationToken, preparedSids)
                                            .ConfigureAwait(false) is null;
    }

    /// <inheritdoc />
    public async Task PrepareWithoutElevationAsync(
        WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Windows ACL preparation is required.");
        ValidatePreparationScope(identity);
        using var pinned = WorkspaceDirectoryAcl.Pin(identity);
        if (await IsReadyAsync(identity, cancellationToken).ConfigureAwait(false)) return;
        var settings = sandboxSettings ??
                       throw new InvalidOperationException("Workspace preparation requires trusted sandbox settings.");
        await WorkspaceAclInheritance.ValidateRepairTreeAsync(identity, cancellationToken).ConfigureAwait(false);
        if (!WorkspaceDirectoryAcl.CanChangePermissions(identity) ||
            !await WorkspaceAclInheritance.CanManageAsync(identity, cancellationToken).ConfigureAwait(false))
            throw new
                UnauthorizedAccessException("Normal-privilege workspace ACL preparation requires READ_CONTROL | WRITE_DAC.");
        var sandbox = await WorkspaceSandboxAclContext.CaptureAsync(settings, identity, cancellationToken,
                                                                    appBaseDirectory : appBaseDirectory)
                                                      .ConfigureAwait(false);
        // 宿主侧核对走带门重载：此刻 CaptureAsync 的门已释放，方法内自取门读表，避免读到
        // 另一端门内整表写回的中间态（共享冲突/半 JSON/陈旧映射 → 误报 mapping changed）。
        var grantSids = await sandbox.ValidateAsync(identity, cancellationToken, new GlobalDenyReadRefreshGate())
                                     .ConfigureAwait(false);
        var requiredSids = new HashSet<string>(grantSids, StringComparer.OrdinalIgnoreCase);
        await WorkspaceSandboxAclRepair.RunAsync(
                                                 () => WorkspaceDirectoryAcl.GrantSandboxWritePermissions(identity,
                                                          grantSids),
                                                 () => WorkspaceDirectoryAcl.ReapplyInheritance(identity),
                                                 token => WorkspaceAclInheritance.FindMissingAsync(identity, token,
                                                      requiredSids),
                                                 cancellationToken).ConfigureAwait(false);
        if (!await IsReadyAsync(identity, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Workspace ACL preparation did not establish sandbox readiness.");
    }

    /// <inheritdoc />
    public async Task<WorkspaceGrantOutcome> GrantAsync(
        WorkspaceDirectoryIdentity identity, CancellationToken cancellationToken)
    {
        var started = false;
        try
        {
            return await GrantCoreAsync(identity, () => started = true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!started)
        {
            return WorkspaceGrantOutcome.Declined;
        }
        catch (Exception ex) when (!started && ex is not WorkspaceGrantFailureException)
        {
            throw new WorkspaceGrantFailureException(ex.Message, ex);
        }
    }

    private async Task<WorkspaceGrantOutcome> GrantCoreAsync(
        WorkspaceDirectoryIdentity identity, Action onStarted, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("UAC grants require Windows.");
        ValidatePreparationScope(identity);
        var executable = Environment.ProcessPath ??
                         throw new InvalidOperationException("Cannot locate TinyHarness executable.");
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            throw new
                InvalidOperationException("Directory authorization requires a published TinyHarness executable outside sandbox write roots.");
        ValidateProtectedPaths(identity, [executable, .. protectedPaths]);
        foreach (var root in writeRoots)
            if (Workspace.IsInside(root, executable))
                throw new
                    InvalidOperationException("The authorization executable lies inside a sandbox write root. Publish outside all write roots first.");
        // 可执行文件的祖先也不得通过链接重定向到项目控制的位置。
        WorkspaceDirectoryIdentity.Capture(Path.GetDirectoryName(executable)!);
        if (new FileInfo(executable).LinkTarget is not null)
            throw new InvalidDataException("The authorization executable may not be a link.");
        using var caller  = Process.GetCurrentProcess();
        using var current = WindowsIdentity.GetCurrent();
        if (sandboxSettings is not null)
            foreach (var root in writeRoots)
                if (Workspace.IsInside(root,
                                       WindowsSandboxComponents.ResolveSandboxHome(sandboxSettings.SandboxHome,
                                                sandboxSettings.AllowTcpLoopback)))
                    throw new InvalidDataException("The sandbox home must lie outside every write root.");
        var sandbox = sandboxSettings is null
            ? null
            : await WorkspaceSandboxAclContext.CaptureAsync(sandboxSettings, identity, cancellationToken,
                                                            appBaseDirectory : appBaseDirectory)
                                              .ConfigureAwait(false);
        // 组件路径显式传给提权 helper：helper 不复用本端解析结果，但在修改 ACL 前独立复核组件与授权目标、
        // 受管 scratch 容器的位置关系，防止授权完成后把组件暴露成沙箱可写面。
        string[]? componentPaths = null;
        if (sandboxSettings is { } componentSettings)
        {
            var resolved = WindowsSandboxComponentResolver.RequireValidPaths(componentSettings, appBaseDirectory);
            componentPaths =
            [
                resolved.Setup.CandidatePath!, resolved.Runner.CandidatePath!
            ];
        }

        var request = new WorkspaceAclRequest(identity, current.User!.Value, caller.Id,
                                              caller.StartTime.ToUniversalTime().Ticks, protectedPaths.ToArray(),
                                              sandbox, componentPaths, writeRoots.ToArray());
        using var channel = new WorkspaceGrantChannel(request.CallerSid);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute  = true,
                Verb             = "runas",
                WindowStyle      = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(executable),
                Arguments        = HelperArgument + " " + channel.Name
            }
        };
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("无法启动目录授权子进程。");
            onStarted();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return WorkspaceGrantOutcome.Declined;
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        WorkspaceAclResponse response;
        var exchange = channel.SendAsync(process.Id, request, linked.Token);
        var exited = process.WaitForExitAsync(linked.Token);
        try
        {
            response = await ReceiveBeforeExitAsync(exchange, exited, linked.Token).ConfigureAwait(false);
            await exited.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await linked.CancelAsync().ConfigureAwait(false);
            // 管道断开与进程退出通知可能相差数毫秒，另给退出确认一个有界窗口。
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }

            // 启动后任何协议或等待失败都必须先确认退出，否则禁止自动重试。
            if (TryConfirmExit(process))
                throw new WorkspaceGrantFailureException($"目录授权子进程已退出，但未能确认授权成功：{ex.Message}", ex);
            return WorkspaceGrantOutcome.DidNotFinish;
        }

        return ConfirmResponse(response, process.ExitCode);
    }

    // helper 已退出时只等待短暂的缓冲响应排空，不继续耗尽整个授权期限。
    internal static async Task<WorkspaceAclResponse> ReceiveBeforeExitAsync(
        Task<WorkspaceAclResponse> exchange, Task exited, CancellationToken token)
    {
        if (await Task.WhenAny(exchange, exited).WaitAsync(token).ConfigureAwait(false) == exited)
            return await exchange.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        return await exchange.ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         只读检查授权范围及程序位置：目标与写根不得覆盖 home、运行时临时槽容器或受管 NuGet scratch 容器
    ///         （等于/落入容器同样拒绝），可信组件不得落在这些根内，也不得暴露提权租约目录、C2 禁用状态与受保护
    ///         路径；不启动子进程、不修改 ACL。
    ///     </para>
    ///     <para>
    ///         Checks the grant scope and executable placement read-only: the target and write roots must not
    ///         cover the home, the runtime temp slot container, or the managed NuGet scratch container (equaling or
    ///         falling inside them is refused too), trusted components must stay outside those roots, and neither
    ///         the provisioning lease directory, C2 disable state, nor protected paths may be exposed; no child
    ///         process starts and no ACL changes.
    ///     </para>
    /// </summary>
    public void ValidatePreparationScope(WorkspaceDirectoryIdentity identity)
    {
        identity.EnsureUnchanged();
        var executable = Environment.ProcessPath ??
                         throw new InvalidOperationException("Cannot locate TinyHarness executable.");
        foreach (var root in writeRoots.Prepend(identity.Path))
            if (Workspace.IsInside(root, executable))
                throw new InvalidDataException($"当前程序位于沙箱写根内：{executable}。请将完整程序发布到所有写根之外的独立目录，启动后再修复权限。");
        var provisionLeaseDirectory   = SandboxProvisionLeaseStore.ResolveDefaultLeaseDirectory();
        var authorizedStateDir        = AuthorizedReadDisableFile.DefaultSharedStateDirectory;
        var scratchOwnershipDirectory = SandboxManagedNuGetScratchOwnership.ResolveDirectory();
        var paths = new List<string>(protectedPaths)
        {
            executable, provisionLeaseDirectory, authorizedStateDir, scratchOwnershipDirectory
        };
        if (sandboxSettings is { } settings)
        {
            var resolved = WindowsSandboxComponentResolver.RequireValidPaths(settings, appBaseDirectory);
            var home     = WindowsSandboxComponents.ResolveSandboxHome(settings.SandboxHome, settings.AllowTcpLoopback);
            // 运行时临时槽容器承载槽位租约与元数据、受管 NuGet scratch 容器承载宿主独占 DACL：待授权目标或任一写根
            // 覆盖 home/容器、等于容器或落入容器都在修改 ACL 之前拒绝；不依赖共享清单，也不要求容器已创建。
            WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer([identity.Path], home,
                                                                                     "workspace ACL preparation write root");
            WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer(writeRoots, home,
                                                                                     "workspace ACL preparation write root");
            WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratch([identity.Path], home,
                                                                           "workspace ACL preparation write root");
            WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratch(writeRoots, home,
                                                                           "workspace ACL preparation write root");
            // 这里只做位置复核而不要求组件已安装：本检查也会在 provisioning 之前运行，缺失组件由后续组合或
            // 状态检查如实报告，不能因“尚未安装”被误判成越界。
            var componentWriteRoots = WindowsSandboxComponentResolver.ComponentExclusionRoots(
                [identity.Path, .. writeRoots], home);
            RequireComponentOutsideRoots(resolved.Setup.CandidatePath!, "Windows sandbox setup executable",
                                         componentWriteRoots);
            RequireComponentOutsideRoots(resolved.Runner.CandidatePath!, "Windows sandbox runner executable",
                                         componentWriteRoots);
            paths.Add(resolved.Setup.CandidatePath!);
            paths.Add(resolved.Runner.CandidatePath!);
            paths.Add(home);
            // 共享同一 home 时，已登记的另一端安装组件与权限系统路径同样不得落入本次授权或写根范围。
            paths.AddRange(SandboxProtectedPathsStore.ReadRegisteredPathsForHome(home));
        }

        // 持久提权租约目录与共享 C2 禁用状态目录须按最终落点与全部待授权目标及有效写根双向互斥，防止经 junction 暴露给沙箱。
        foreach (var root in writeRoots.Prepend(identity.Path))
        {
            if (WindowsSandboxComposer.OverlapsProtection(root, provisionLeaseDirectory))
                throw new InvalidDataException(
                    $"Protected provisioning lease directory '{provisionLeaseDirectory}' overlaps sandbox write or authorization root '{root}'.");
            if (WindowsSandboxComposer.OverlapsProtection(root, authorizedStateDir))
                throw new InvalidDataException(
                    $"Protected authorized-read disable state directory '{authorizedStateDir}' overlaps sandbox write or authorization root '{root}'.");
            if (WindowsSandboxComposer.OverlapsProtection(root, scratchOwnershipDirectory))
                throw new InvalidDataException(
                    $"Protected managed NuGet scratch ownership declaration directory '{scratchOwnershipDirectory}' " +
                    $"overlaps sandbox write or authorization root '{root}'.");
        }

        ValidateProtectedPaths(identity, paths);
        foreach (var root in writeRoots)
        foreach (var path in paths)
            if (Workspace.IsInside(root, path))
                throw new InvalidDataException($"Protected path '{path}' lies inside a sandbox write root.");
        WorkspaceDirectoryIdentity.Capture(Path.GetDirectoryName(executable)!);
        if (new FileInfo(executable).LinkTarget is not null)
            throw new InvalidDataException("The authorization executable may not be a link.");
    }

    /// <summary>
    ///     <para>执行固定授权请求，校验原进程身份及目录身份，并独立复核沙箱 home 与槽位容器边界；不解析其他命令。</para>
    ///     <para>
    ///         Executes a fixed grant request after verifying caller and directory identities and independently
    ///         re-checking the sandbox home and slot-container boundary; parses no other commands.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         提权 helper 侧经 <c>ValidateAsync</c> 读 cap_sid 表不取跨进程拒读刷新门：helper 以
    ///         提权完整性级别运行，跨完整性级别的互斥体访问权限未经验证，本进程内不等待刷新门。
    ///         撕裂读（撞上门内整表写回的中间态）的后果是授权判定 Failed（fail-closed，可重试），
    ///         不会以半读表为依据改动 ACL。
    ///     </para>
    ///     <para>
    ///         The elevated helper reads the cap_sid table through <c>ValidateAsync</c> without taking
    ///         the cross-process deny-read refresh gate: the helper runs at an elevated integrity
    ///         level and cross-integrity-level mutex access is unverified, so this process never
    ///         waits on the refresh gate. A torn read (hitting the in-gate write's intermediate
    ///         state) fails the grant verdict (fail-closed, retryable) and never changes ACLs based
    ///         on a half-read table.
    ///     </para>
    /// </remarks>
    public static async Task<int> ExecuteHelperAsync(string pipeName)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("UAC grants require Windows.");
        if (!WorkspaceGrantChannel.IsValidName(pipeName))
            throw new InvalidDataException("Invalid authorization channel name.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var pipe     = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        var request = await WorkspaceGrantChannel.ReceiveAsync(pipe, deadline.Token).ConfigureAwait(false);
        WorkspaceAclResponse response;
        var stage = "caller-identity";
        try
        {
            using var parent = Process.GetProcessById(request.CallerProcessId);
            if (parent.StartTime.ToUniversalTime().Ticks != request.CallerStartTicks ||
                !string.Equals(parent.MainModule?.FileName, Environment.ProcessPath,
                               StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Workspace authorization caller identity changed.");
            if (!OpenProcessToken(parent.Handle, 8, out var token))
                throw new Win32Exception(Marshal.GetLastPInvokeError(),
                                         "Cannot verify workspace authorization caller token.");
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (identity.User?.Value != request.CallerSid)
                    throw new InvalidDataException("Workspace authorization SID does not match the original caller.");
            }

            stage = "protected-paths";
            ValidateProtectedPaths(request.Directory, [Environment.ProcessPath!, .. request.ProtectedPaths]);
            using var pinned = WorkspaceDirectoryAcl.Pin(request.Directory);
            stage = "repair-tree";
            await WorkspaceAclInheritance.ValidateRepairTreeAsync(request.Directory, deadline.Token)
                                         .ConfigureAwait(false);
            if (request.Sandbox is { } sandbox)
            {
                // 提权 helper 不信任请求里的旧快照：在 GrantSandboxWritePermissions/ReapplyInheritance 之前
                // 独立复核 sandbox home 与待授权目标，任何越界都在修改 ACL 之前失败返回。
                stage = "sandbox-home-scope";
                ValidateSandboxHomeAndGrantTarget(request.Directory, sandbox, request.ComponentPaths,
                                                  request.WriteRoots);
                stage = "sandbox-identity";
                ValidateProtectedPaths(request.Directory, [sandbox.SandboxHome]);
                // 提权 helper 侧读表不取跨进程门（调用无门重载）：跨完整性级别互斥体访问权限未经
                // 验证；撕裂读后果为授权判定 Failed（fail-closed，可重试）。
                var grantSids = await sandbox.ValidateAsync(request.Directory, deadline.Token)
                                             .ConfigureAwait(false);
                var requiredSids = new HashSet<string>(grantSids, StringComparer.OrdinalIgnoreCase);
                await WorkspaceSandboxAclRepair.RunAsync(() =>
                                                         {
                                                             stage = "root-grant";
                                                             WorkspaceDirectoryAcl
                                                                .GrantSandboxWritePermissions(request.Directory,
                                                                 grantSids);
                                                             WorkspaceDirectoryAcl
                                                                .GrantChangePermissions(request.Directory,
                                                                          request.CallerSid);
                                                         },
                                                         () =>
                                                         {
                                                             stage = "inheritance-propagation";
                                                             WorkspaceDirectoryAcl
                                                                .ReapplyInheritance(request.Directory);
                                                         },
                                                         cancellation =>
                                                         {
                                                             stage = "inheritance-verification";
                                                             return WorkspaceAclInheritance
                                                                .FindMissingAsync(request.Directory, cancellation,
                                                                                  requiredSids);
                                                         },
                                                         deadline.Token).ConfigureAwait(false);
            }
            else
            {
                stage = "caller-grant";
                WorkspaceDirectoryAcl.GrantChangePermissions(request.Directory, request.CallerSid);
            }

            response = new WorkspaceAclResponse(true, null);
        }
        catch (Exception ex)
        {
            response =
                new WorkspaceAclResponse(false,
                                         $"{stage}: {ex.GetType().Name}: {ex.Message[..Math.Min(ex.Message.Length, 1800)]}");
        }

        // 工作超时后仍须留出独立的响应期限，否则取消本身会掩盖失败原因。
        using var replyDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await WorkspaceGrantChannel
             .WriteAsync(pipe, response, WorkspaceAclJsonContext.Default.WorkspaceAclResponse, replyDeadline.Token)
             .ConfigureAwait(false);
        return response.Succeeded ? 0 : 1;
    }

    internal static void ValidateProtectedPaths(WorkspaceDirectoryIdentity identity, IReadOnlyList<string> paths)
    {
        WorkspaceDirectoryAcl.ValidateGrantTarget(identity.Path);
        foreach (var path in paths)
            if (Workspace.IsInside(identity.Path, path))
                throw new InvalidDataException($"Directory authorization would expose protected path '{path}'.");
    }

    /// <summary>
    ///     <para>
    ///         提权 helper 侧的独立范围复核：沙箱 home 必须存在、可捕获目录身份且不是链接，授权目标与
    ///         home 下的运行时临时槽容器、受管 NuGet scratch 容器双向互斥（覆盖 home 或容器、等于容器、
    ///         落入容器都拒绝），且请求中的可信组件不得位于授权目标、写根或两个容器内。只信任 helper
    ///         在当前文件系统上重新读取的状态，不信任请求里的旧路径快照。
    ///     </para>
    ///     <para>
    ///         The elevated helper's independent scope re-check: the sandbox home must exist, expose a
    ///         capturable directory identity, and not be a link; the authorization target must stay
    ///         bidirectionally clear of the runtime temp slot and managed NuGet scratch containers under that
    ///         home (covering the home or container, equaling it, or falling inside it is refused); and the
    ///         requested trusted components must not fall inside the authorization target, a write root, or either
    ///         container. Only the filesystem state the helper re-reads now is trusted, never the request's
    ///         stale path snapshot.
    ///     </para>
    /// </summary>
    internal static void ValidateSandboxHomeAndGrantTarget(
        WorkspaceDirectoryIdentity target, WorkspaceSandboxAclContext sandbox,
        IReadOnlyList<string>? componentPaths = null, IReadOnlyList<string>? writeRoots = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(sandbox);
        if (!Directory.Exists(sandbox.SandboxHome))
            throw new InvalidDataException(
                $"The sandbox home '{sandbox.SandboxHome}' does not exist; refusing the workspace ACL grant.");
        // 先拒绝链接 home 再捕获身份：链接 home 的语义消息必须稳定，不能被 Capture 对 reparse point 的
        // 实现细节异常取代。
        if (new DirectoryInfo(sandbox.SandboxHome).LinkTarget is not null)
            throw new InvalidDataException($"The sandbox home '{sandbox.SandboxHome}' may not be a link.");
        WorkspaceDirectoryIdentity.Capture(sandbox.SandboxHome);

        WindowsSandboxComposer.ValidateWriteRootsAgainstRuntimeTempSlotContainer(
            [target.Path], sandbox.SandboxHome, "workspace authorization target");
        // 受管 NuGet scratch 容器同样不得被授权目标覆盖或落入：key 目录 DACL 只由宿主维护。
        WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratch(
            [target.Path], sandbox.SandboxHome, "workspace authorization target");
        // 跨 home 归属声明目录只由宿主写入：提权 helper 再复核一次，防止经别名暴露给沙箱。
        WindowsSandboxComposer.ValidateWriteRootsAgainstManagedScratchOwnershipDirectory(
            [target.Path], "workspace authorization target");

        if (componentPaths is not { Count: > 0 }) return;

        var placementRoots = WindowsSandboxComponentResolver.ComponentExclusionRoots(
            [target.Path, .. (writeRoots ?? [])], sandbox.SandboxHome);
        foreach (var component in componentPaths)
            RequireComponentOutsideRoots(component, "Windows sandbox component", placementRoots);
    }

    /// <summary>
    ///     <para>
    ///         按词法路径与（可解析时的）句柄最终落点复核一个可信组件不在任何给定根内：与每个根的四组形态
    ///         （根词法/根最终落点 × 组件词法/组件最终落点）任一方向重叠即拒绝。文件当前缺失时只按词法路径判定，
    ///         避免把“尚未安装组件”误报成越界；已存在文件一定同时核对最终落点。
    ///     </para>
    ///     <para>
    ///         Re-checks that one trusted component is outside every given root using the lexical path and, when
    ///         resolvable, the handle-resolved final path: any directional overlap of the four pairings (root
    ///         lexical/final × component lexical/final) is refused. A currently missing file is judged lexically
    ///         only so "component not installed yet" is not misreported as an overlap; an existing file always also
    ///         checks its final landing.
    ///     </para>
    /// </summary>
    internal static void RequireComponentOutsideRoots(
        string componentPath, string label, IReadOnlyList<string> roots)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(componentPath);
        ArgumentNullException.ThrowIfNull(roots);
        var identity = SandboxFinalPathResolver.TryResolveFileIdentity(componentPath);
        if (identity is null && File.Exists(componentPath))
            throw new InvalidDataException(
                $"The {label} '{componentPath}' exists but could not be resolved to a final regular file path; " +
                "refusing the ACL grant (fail closed).");
        if (WindowsSandboxComponentResolver.FindPlacementConflict(componentPath, identity?.FinalPath, roots) is { } root)
            throw new InvalidDataException(
                $"The {label} '{componentPath}' overlaps the sandbox writable or host-managed root '{root}'; " +
                "authorizing this directory would expose the component, refusing the ACL grant.");
    }

    internal static WorkspaceGrantOutcome ClassifyFailedExchange(bool exitConfirmed) => exitConfirmed
        ? WorkspaceGrantOutcome.Failed
        : WorkspaceGrantOutcome.DidNotFinish;

    // 仅在管道响应和子进程退出均已确认后调用，保留有界 helper 错误。
    internal static WorkspaceGrantOutcome ConfirmResponse(WorkspaceAclResponse response, int exitCode)
    {
        if (response.Succeeded && exitCode == 0) return WorkspaceGrantOutcome.Completed;
        var detail = string.IsNullOrWhiteSpace(response.Error) ? "未提供错误详情" : response.Error;
        throw new WorkspaceGrantFailureException($"目录授权子进程已退出（{exitCode}）：{detail[..Math.Min(detail.Length, 2000)]}");
    }

    private static bool TryConfirmExit(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return : MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
}

internal sealed record WorkspaceAclRequest(
    WorkspaceDirectoryIdentity  Directory,
    string                      CallerSid,
    int                         CallerProcessId,
    long                        CallerStartTicks,
    string[]                    ProtectedPaths,
    WorkspaceSandboxAclContext? Sandbox = null,
    string[]?                   ComponentPaths = null,
    string[]?                   WriteRoots = null);

internal sealed record WorkspaceAclResponse(bool Succeeded, string? Error);

[JsonSerializable(typeof(WorkspaceAclRequest))]
[JsonSerializable(typeof(WorkspaceAclResponse))]
[JsonSerializable(typeof(SandboxCapabilitySids))]
internal partial class WorkspaceAclJsonContext : JsonSerializerContext;
