using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         槽位初始化回滚未完成异常：当新建槽位后的步骤失败，且自动 delete-on-close 标记失败或在关闭新建句柄
///         后目录仍未从命名空间移除（含待删除 delete-pending 残留）时抛出，保留原始失败异常
///         （<see cref="Exception.InnerException" />）、回滚错误码与已捕获的新建槽位最终路径及目录身份，供
///         租约层或回收器安全认领残留目录。
///     </para>
///     <para>
///         Thrown when slot initialization fails after directory creation and automatic delete-on-close rollback
///         either fails to mark or leaves the directory present/delete-pending after closing the handle:
///         preserves the original failure (<see cref="Exception.InnerException" />), the rollback error code,
///         and the captured final path and directory identity so the lease store or reclaimer can claim the
///         leftover directory safely.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SandboxRuntimeTempSlotRollbackException : InvalidOperationException
{
    internal SandboxRuntimeTempSlotRollbackException(
        string                          slotPath,
        SandboxRuntimeTempSlotIdentity? leftoverIdentity,
        int                             rollbackWin32Error,
        bool                            deletePendingOrRemaining,
        Exception                       initializationException)
        : base(BuildMessage(slotPath, leftoverIdentity, rollbackWin32Error, deletePendingOrRemaining,
                            initializationException),
               initializationException)
    {
        SlotPath                 = slotPath;
        LeftoverIdentity         = leftoverIdentity;
        RollbackWin32Error       = rollbackWin32Error;
        DeletePendingOrRemaining = deletePendingOrRemaining;
    }

    /// <summary>
    ///     <para>未能确认移除的槽位最终目录路径。</para>
    ///     <para>The resolved final path of the slot directory whose removal could not be confirmed.</para>
    /// </summary>
    internal string SlotPath { get; }

    /// <summary>
    ///     <para>新建目录的卷与文件标识快照（若已捕获），可供后续安全回收。</para>
    ///     <para>The captured volume/file identity snapshot of the newly created directory, if available, for safe later reclamation.</para>
    /// </summary>
    internal SandboxRuntimeTempSlotIdentity? LeftoverIdentity { get; }

    /// <summary>
    ///     <para>回滚标记或移除复核失败时的 Win32 错误码；目录仍存在但无 Win32 错误时为 0。</para>
    ///     <para>The Win32 error code from rollback marking or removal verification, or 0 when the directory simply remained present.</para>
    /// </summary>
    internal int RollbackWin32Error { get; }

    /// <summary>
    ///     <para>是否已成功标记删除但在关闭新建句柄后目录仍存在或处于待删除（delete-pending）状态。</para>
    ///     <para>Whether deletion was marked successfully yet the directory remained present or delete-pending after closing the handle.</para>
    /// </summary>
    internal bool DeletePendingOrRemaining { get; }

    private static string BuildMessage(
        string slotPath, SandboxRuntimeTempSlotIdentity? leftoverIdentity, int rollbackWin32Error,
        bool deletePendingOrRemaining, Exception initializationException)
    {
        var identityText = leftoverIdentity is null
            ? "identity unavailable"
            : leftoverIdentity.FormatForDiagnostics();
        var detail = deletePendingOrRemaining
            ? rollbackWin32Error == 0
                ? "the directory still existed after closing the handle (possible delete-pending leftover)"
                : $"removal verification failed after closing the handle (Win32 error {rollbackWin32Error}; possible delete-pending)"
            : $"automatic delete-on-close marking failed (Win32 error {rollbackWin32Error})";
        return $"Initialization of runtime temp slot '{slotPath}' failed ({initializationException.Message}), and " +
               $"rollback could not confirm removal: {detail} ({identityText}).";
    }
}

/// <summary>
///     <para>
///         槽位初始化器：先验证模板并打开可信 <c>sandboxHome</c> 起点目录（兼容 <c>sandboxHome</c> 自身的
///         junction 别名），从已打开的 <c>home</c> 句柄取得规范最终路径作为所有返回路径与回滚记录的基准；再沿
///         已校验的受管目录句柄链（<c>runtime-tmp-v2</c> → <c>slots</c> → <c>slot-XX</c>，全程拒绝重解析点）
///         原子创建全新槽位目录并直接取得其句柄，写入受保护显式 DACL 并固定 owner，随后在同一句柄上执行契约
///         校验。创建后任一步失败时通过该新建句柄标记删除、关闭句柄并确认目录已从命名空间移除；未能确认移除
///         （含 delete-pending 残留）时保留原异常、错误码与最终路径/目录身份。
///     </para>
///     <para>
///         The slot initializer: validates the template and opens the trusted <c>sandboxHome</c> directory
///         (following any junction alias on <c>sandboxHome</c> itself), reads the canonical final path from that
///         opened handle so all returned and rollback paths remain valid even if an alias changes later, then
///         walks a validated managed handle chain (<c>runtime-tmp-v2</c> → <c>slots</c> → <c>slot-XX</c>,
///         refusing reparse points throughout) to atomically create a brand-new slot directory and obtain its
///         handle directly, writes the protected explicit DACL and pins the owner, and validates the contract on
///         that same handle. Any failure after creation marks the new empty slot for deletion, closes the
///         handle, and verifies removal; if removal cannot be confirmed (including delete-pending leftovers),
///         preserves the original exception, error code, and resolved directory identity.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotInitializer
{
    private const uint ContainerInitAccess = SandboxRuntimeTempSlotNative.ReadControl        |
                                             SandboxRuntimeTempSlotNative.WriteDac           |
                                             SandboxRuntimeTempSlotNative.FileReadAttributes |
                                             SandboxRuntimeTempSlotNative.FileTraverse       |
                                             SandboxRuntimeTempSlotNative.Synchronize;

    private const uint SlotInitAccess = ContainerInitAccess | SandboxRuntimeTempSlotNative.DeleteAccess;

    /// <summary>
    ///     <para>
    ///         在已校验的父容器句柄下为指定索引原子创建全新槽位目录并返回其基于真实最终路径的身份快照；槽位
    ///         目录已存在（尚未确认回收或被提前占位）、受管目录被替换为重解析点、DACL 无法写入、owner 无法
    ///         固定或契约校验失败时均 fail-closed 抛出。若新建目录之后发生失败，自动通过新建句柄标记删除、
    ///         关闭句柄并核实目录已移除；未能确认移除（含 delete-pending）则抛出
    ///         <see cref="SandboxRuntimeTempSlotRollbackException" /> 保留原异常、错误码与目录身份。
    ///     </para>
    ///     <para>
    ///         Atomically creates a brand-new slot directory under the validated parent container handle and returns
    ///         its identity snapshot anchored on the resolved final path; fails closed if the slot already exists, a
    ///         managed directory was replaced by a reparse point, the DACL cannot be written, the owner cannot be
    ///         pinned, or the contract check fails. Any failure after creation marks the new empty directory for
    ///         deletion, closes the handle, and verifies removal; if removal cannot be confirmed (including
    ///         delete-pending), throws <see cref="SandboxRuntimeTempSlotRollbackException" /> carrying the original
    ///         failure, error code, and resolved directory identity.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlot Initialize(
        string                        sandboxHome,
        int                           slotIndex,
        SandboxRuntimeTempSlotAclSpec spec,
        CancellationToken             cancellationToken = default) =>
        Initialize(sandboxHome, slotIndex, spec, cancellationToken, afterSlotCreated: null,
                   tryMarkDeleteOnClose: null, verifyPathMissing: null);

    internal static SandboxRuntimeTempSlot Initialize(
        string                                             sandboxHome,
        int                                                slotIndex,
        SandboxRuntimeTempSlotAclSpec                      spec,
        CancellationToken                                  cancellationToken,
        Action<SafeFileHandle>?                            afterSlotCreated,
        Func<SafeFileHandle, (bool Succeeded, int Error)>? tryMarkDeleteOnClose,
        Func<string, (bool Missing, int Error)>?           verifyPathMissing)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        // 在触碰任何目录或 ACL 之前先校验路径参数与模板。
        _ = SandboxRuntimeTempSlotLayout.ContainerDirectory(sandboxHome);
        var slotName      = SandboxRuntimeTempSlotLayout.SlotName(slotIndex);
        var containerSpec = spec.ToContainerSpec();
        var fullHome      = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));

        // home 属于 provisioning 的产物：这里只在其下建受管容器，缺失即视为未就绪。
        if (!Directory.Exists(fullHome))
            throw new DirectoryNotFoundException(
                $"The sandbox home '{sandboxHome}' does not exist; refusing to create runtime temp slots before provisioning.");

        // 兼容 sandboxHome 自身作为 junction 别名：跟随 home 链接打开后，直接从该已打开句柄读取规范最终路径，
        // 使返回的槽位路径、身份与回滚记录脱离易变别名，即使别名后续被撤销或改指仍可准确校验与回收。
        using var homeHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            fullHome,
            SandboxRuntimeTempSlotNative.FileTraverse | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareAll, "sandbox home", openReparsePoint: false);
        SandboxRuntimeTempSlotNative.RequireDirectory(homeHandle, fullHome, out _);

        var resolvedHome = SandboxFinalPathResolver.TryReadFinalPath(homeHandle);
        if (string.IsNullOrWhiteSpace(resolvedHome))
            throw new Win32Exception(Marshal.GetLastPInvokeError(),
                                     $"Failed to resolve the canonical final path of sandbox home '{sandboxHome}'.");

        var container    = SandboxRuntimeTempSlotLayout.ContainerDirectory(resolvedHome);
        var slots        = SandboxRuntimeTempSlotLayout.SlotsDirectory(resolvedHome);
        var slotPath     = SandboxRuntimeTempSlotLayout.SlotDirectory(resolvedHome, slotIndex);
        var writablePath = SandboxRuntimeTempSlotLayout.WritableDirectory(resolvedHome, slotIndex);

        using var containerHandle = OpenAndInitializeContainer(
            homeHandle, SandboxRuntimeTempSlotLayout.ContainerDirectoryName, container, containerSpec);
        cancellationToken.ThrowIfCancellationRequested();

        using var slotsHandle = OpenAndInitializeContainer(
            containerHandle, SandboxRuntimeTempSlotLayout.SlotsDirectoryName, slots, containerSpec);
        cancellationToken.ThrowIfCancellationRequested();

        // 在已校验且锁定的 slots 父句柄下原子 FILE_CREATE 新槽位根（创建瞬间即带受保护不可写 DACL，
        // 杜绝创建与设权之间的继承窗口），再在其句柄下原子创建带受保护写 DACL 的沙箱可写子目录 work。
        var slotRootDacl = SandboxRuntimeTempSlotAcl.BuildContainerDacl(containerSpec);
        var slotWorkDacl = SandboxRuntimeTempSlotAcl.BuildSlotDacl(spec);
        var slotHandle = SandboxRuntimeTempSlotNative.CreateNewChildDirectory(
            slotsHandle, slotName, SlotInitAccess, SandboxRuntimeTempSlotNative.FileShareReadWrite,
            slotPath, "runtime temp slot", slotRootDacl);
        SafeFileHandle?                 workHandle      = null;
        SandboxRuntimeTempSlotIdentity? createdIdentity = null;
        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(slotHandle, slotPath, out _);
            createdIdentity = SandboxRuntimeTempSlotIdentity.Capture(slotHandle, slotPath);
            cancellationToken.ThrowIfCancellationRequested();
            afterSlotCreated?.Invoke(slotHandle);

            // 槽位根自身采用与容器一致的不可写受保护 DACL（DENY WriteBits + 最小穿越），沙箱无法删根、改权或原地设重解析点。
            SandboxRuntimeTempSlotAcl.ApplyContainerHandle(slotHandle, slotPath, containerSpec);
            SandboxRuntimeTempSlotContract.ValidateContainerHandle(slotHandle, slotPath, containerSpec);

            workHandle = SandboxRuntimeTempSlotNative.CreateNewChildDirectory(
                slotHandle, SandboxRuntimeTempSlotLayout.WritableDirectoryName, SlotInitAccess,
                SandboxRuntimeTempSlotNative.FileShareReadWrite, writablePath, "runtime temp slot writable directory",
                slotWorkDacl);
            SandboxRuntimeTempSlotNative.RequireDirectory(workHandle, writablePath, out _);
            var writableIdentity = SandboxRuntimeTempSlotIdentity.Capture(workHandle, writablePath);
            cancellationToken.ThrowIfCancellationRequested();

            SandboxRuntimeTempSlotAcl.ApplySlotHandle(workHandle, writablePath, spec);
            SandboxRuntimeTempSlotContract.ValidateWritableHandle(workHandle, writableIdentity, spec);
            workHandle.Dispose();
            workHandle = null;
            slotHandle.Dispose();
            return new SandboxRuntimeTempSlot(slotPath, createdIdentity, writablePath, writableIdentity, spec);
        }
        catch (Exception ex)
        {
            if (createdIdentity is null &&
                SandboxRuntimeTempSlotNative.TryGetFileIdInformation(slotHandle, out var fallbackInfo, out _))
                createdIdentity = SandboxRuntimeTempSlotIdentity.FromFileIdInformation(slotPath, fallbackInfo);

            // 若已创建 work 子目录，必须先删除并关闭 work 句柄，否则父目录 slot-XX 非空无法 delete-on-close。
            var workRollbackError = 0;
            if (workHandle is not null)
            {
                var (workMarked, workError) = MarkDeleteOnClose(workHandle);
                workHandle.Dispose();
                if (!workMarked) workRollbackError = workError;
            }

            var (marked, markError) = workRollbackError != 0
                ? (false, workRollbackError)
                : tryMarkDeleteOnClose is null
                    ? MarkDeleteOnClose(slotHandle)
                    : tryMarkDeleteOnClose(slotHandle);
            // 必须先关闭新建句柄，delete-on-close 才会生效，随后才能核实目录是否真正从命名空间消失。
            slotHandle.Dispose();

            if (!marked)
                throw new SandboxRuntimeTempSlotRollbackException(
                    slotPath, createdIdentity, markError, deletePendingOrRemaining: false, ex);

            var (missing, verifyError) = verifyPathMissing is null
                ? VerifyRemoved(slotPath)
                : verifyPathMissing(slotPath);
            if (!missing)
                throw new SandboxRuntimeTempSlotRollbackException(
                    slotPath, createdIdentity, verifyError, deletePendingOrRemaining: true, ex);

            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         以当前进程用户、SYSTEM、Administrators、共享沙箱组、实际沙箱账户 SID 与本槽位 capability SID
    ///         构造模板；沙箱账户 SID 为必填项，在写入任何 DACL 前即拒绝账户 SID 混入共享写主体或宽泛身份。
    ///     </para>
    ///     <para>
    ///         Builds a template from the current process user, SYSTEM, Administrators, shared sandbox groups,
    ///         actual sandbox account SIDs, and this slot's capability SID; sandbox account SIDs are required so
    ///         mixing an account SID into shared write principals or broad identities is refused before any DACL
    ///         is written.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotAclSpec CreateHostTemplate(
        IReadOnlyList<SecurityIdentifier> sandboxSharedSids,
        IReadOnlyList<SecurityIdentifier> sandboxAccountSids,
        SecurityIdentifier                slotCapabilitySid)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        using var identity = WindowsIdentity.GetCurrent();
        var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
        var management = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        return SandboxRuntimeTempSlotAclSpec.Create(
            hostUser, management, sandboxSharedSids, sandboxAccountSids, slotCapabilitySid);
    }

    /// <summary>
    ///     <para>
    ///         以当前宿主用户、SYSTEM、Administrators 与共享沙箱组构造父容器（<c>runtime-tmp-v2</c> 及其子目录）
    ///         模板；该模板不含任何单槽位 capability SID 或沙箱账户 SID，因此多槽位并发初始化完全幂等。
    ///     </para>
    ///     <para>
    ///         Builds the parent-container template (<c>runtime-tmp-v2</c> and its child directories) from the
    ///         current host user, SYSTEM, Administrators, and the shared sandbox groups; the template carries no
    ///         per-slot capability SID and no sandbox account SID, so concurrent slot initialization stays
    ///         idempotent.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempContainerAclSpec CreateContainerTemplate(
        IReadOnlyList<SecurityIdentifier> sandboxSharedSids)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        using var identity = WindowsIdentity.GetCurrent();
        var hostUser = identity.User ?? throw new InvalidOperationException("The current process has no user SID.");
        var management = new[]
        {
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        };
        return SandboxRuntimeTempContainerAclSpec.Create(hostUser, management, sandboxSharedSids);
    }

    /// <summary>
    ///     <para>
    ///         幂等确保父容器及指定子目录存在：先跟随可信 <c>sandboxHome</c> 打开并解析其规范最终路径，再沿
    ///         既有受管句柄链原子新建或复用并校验每个目录的受保护显式 DACL 与 owner。已在的目录先按当前契约只读
    ///         校验，只有同时满足 legacy 单组契约时才就地迁移到当前契约；其余不符一律 fail-closed，绝不静默覆写
    ///         修复任意 DACL。
    ///     </para>
    ///     <para>
    ///         Idempotently ensures the parent container and the requested child directories exist: opens the
    ///         trusted <c>sandboxHome</c> (following an alias) and resolves its canonical final path, then creates
    ///         or reuses and validates every directory along the existing managed handle chain, checking the
    ///         protected explicit DACL and owner. Existing directories are validated read-only against the current
    ///         contract first and migrated in place only when they also satisfy the legacy single-group contract;
    ///         every other mismatch fails closed instead of silently repairing an arbitrary DACL.
    ///     </para>
    /// </summary>
    /// <param name="sandboxHome">
    ///     <para>已 provisioning 的沙箱 home 绝对路径；不存在时不予创建并抛出。</para>
    ///     <para>The absolute path of an already provisioned sandbox home; a missing home is refused rather than created.</para>
    /// </param>
    /// <param name="spec">
    ///     <para>父容器 DACL 模板（见 <see cref="CreateContainerTemplate" />）。</para>
    ///     <para>The parent-container DACL template (see <see cref="CreateContainerTemplate" />).</para>
    /// </param>
    /// <param name="childNames">
    ///     <para>需要确保存在的容器直接子目录名单（单段名称，如 <c>slots</c> 与 <c>metadata</c>）。</para>
    ///     <para>The single-component child directory names to ensure (such as <c>slots</c> and <c>metadata</c>).</para>
    /// </param>
    /// <param name="legacySpec">
    ///     <para>
    ///         可选的 legacy 单组容器模板：仅用于校验既有目录是否属于可迁移的历史布局；为 null 时既有目录只做
    ///         只读校验，绝不迁移。
    ///     </para>
    ///     <para>
    ///         The optional legacy single-group container template, used only to prove that an existing directory
    ///         belongs to the migratable historical layout; null keeps existing directories read-only validated and
    ///         never migrates them.
    ///     </para>
    /// </param>
    internal static void EnsureContainerDirectories(
        string                              sandboxHome,
        SandboxRuntimeTempContainerAclSpec  spec,
        IReadOnlyList<string>               childNames,
        SandboxRuntimeTempContainerAclSpec? legacySpec = null)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(childNames);
        _ = SandboxRuntimeTempSlotLayout.ContainerDirectory(sandboxHome);

        var fullHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));
        if (!Directory.Exists(fullHome))
            throw new DirectoryNotFoundException(
                $"The sandbox home '{sandboxHome}' does not exist; refusing to create runtime temp slot directories " +
                "before provisioning.");

        using var homeHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            fullHome,
            SandboxRuntimeTempSlotNative.FileTraverse | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareAll, "sandbox home", openReparsePoint: false);
        SandboxRuntimeTempSlotNative.RequireDirectory(homeHandle, fullHome, out _);

        var resolvedHome = SandboxFinalPathResolver.TryReadFinalPath(homeHandle);
        if (string.IsNullOrWhiteSpace(resolvedHome))
            throw new Win32Exception(Marshal.GetLastPInvokeError(),
                                     $"Failed to resolve the canonical final path of sandbox home '{sandboxHome}'.");

        var container = SandboxRuntimeTempSlotLayout.ContainerDirectory(resolvedHome);
        using var containerHandle = OpenAndInitializeContainer(
            homeHandle, SandboxRuntimeTempSlotLayout.ContainerDirectoryName, container, spec, legacySpec: legacySpec);

        foreach (var childName in childNames)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(childName);
            using var childHandle = OpenAndInitializeContainer(
                containerHandle, childName, Path.Combine(container, childName), spec, legacySpec: legacySpec);
        }
    }

    private static (bool Succeeded, int Error) MarkDeleteOnClose(SafeFileHandle handle)
    {
        var succeeded = SandboxRuntimeTempSlotNative.TryMarkDeleteOnClose(handle, out var error);
        return (succeeded, error);
    }

    private static (bool Missing, int Error) VerifyRemoved(string path)
    {
        try
        {
            return (SandboxRuntimeTempSlotNative.IsPathMissing(path), 0);
        }
        catch (Win32Exception ex)
        {
            // 例如 STATUS_DELETE_PENDING 经 GetFileAttributesW 常表现为 ERROR_ACCESS_DENIED (5)。
            return (false, ex.NativeErrorCode);
        }
    }

    /// <summary>
    ///     <para>
    ///         在已校验的父句柄下打开或原子新建容器目录并建立其受保护 DACL：新建目录直接写当前模板并校验；
    ///         已存在目录先按当前契约只读校验，仅当 <paramref name="legacySpec" /> 也被满足时才迁移到当前契约。
    ///     </para>
    ///     <para>
    ///         Opens or atomically creates a container directory under a validated parent handle and establishes its
    ///         protected DACL: a new directory takes the current template and is validated, while an existing one is
    ///         validated read-only against the current contract and migrated only when
    ///         <paramref name="legacySpec" /> is satisfied as well.
    ///     </para>
    /// </summary>
    internal static SafeFileHandle OpenAndInitializeContainer(
        SafeFileHandle                                     parentHandle,
        string                                             childName,
        string                                             fullPath,
        SandboxRuntimeTempContainerAclSpec                 spec,
        Action<SafeFileHandle, bool>?                      afterOpened          = null,
        Func<SafeFileHandle, (bool Succeeded, int Error)>? tryMarkDeleteOnClose = null,
        Func<string, (bool Missing, int Error)>?           verifyPathMissing    = null,
        SandboxRuntimeTempContainerAclSpec?                legacySpec           = null)
    {
        var initialProtectedDacl = SandboxRuntimeTempSlotAcl.BuildContainerDacl(spec);
        SafeFileHandle? handle;
        bool            created;
        try
        {
            // 先以 FILE_CREATE + ContainerInitAccess + FileShareAll 原子新建（不提前占用 DELETE，避免并发
            // 打开者因 FileShareReadWrite 命中共享冲突）；若目标已存在则改走无 DeleteAccess 的只读打开路径。
            handle = SandboxRuntimeTempSlotNative.CreateNewChildDirectory(
                parentHandle, childName, ContainerInitAccess, SandboxRuntimeTempSlotNative.FileShareAll,
                fullPath, "runtime temp slot container", initialProtectedDacl);
            created = true;
        }
        catch (IOException)
        {
            created = false;
            handle = SandboxRuntimeTempSlotNative.OpenChild(
                         parentHandle, childName, ContainerInitAccess, out var openError,
                         SandboxRuntimeTempSlotNative.FileShareReadWrite)
                  ?? throw new Win32Exception(openError, $"Cannot open runtime temp slot container '{fullPath}'.");
        }

        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(handle, fullPath, out _);
            afterOpened?.Invoke(handle, created);
            // 仅对本次原子新建的容器补齐/核对 owner 与 DACL；已存在的容器先只读校验当前契约，只有已证明的
            // legacy 单组布局才允许就地迁移，其余一律 fail-closed，绝不静默覆写修复。
            if (created)
            {
                SandboxRuntimeTempSlotAcl.ApplyContainerHandle(handle, fullPath, spec);
                SandboxRuntimeTempSlotContract.ValidateContainerHandle(handle, fullPath, spec);
            }
            else
            {
                ValidateOrMigrateExistingContainer(handle, fullPath, spec, legacySpec);
            }

            return handle;
        }
        catch (Exception ex)
        {
            if (!created)
            {
                handle.Dispose();
                throw;
            }

            // 仅当无并发 FileShareReadWrite 持有者时，同句柄重开 DeleteAccess 才能成功并标记 delete-on-close；
            // 若并发打开者尚存，重开会被 ERROR_SHARING_VIOLATION 拦截，从而避免 POSIX 删除把目录名摘除。
            var (marked, markError) = MarkCreatedContainerDeleteOnClose(handle, tryMarkDeleteOnClose);
            // 必须先关闭容器句柄，delete-on-close 才会生效，随后才能核实目录是否已从命名空间移除。
            handle.Dispose();

            if (!marked)
                throw new InvalidOperationException(
                    $"Initialization of runtime temp container '{fullPath}' failed ({ex.Message}), and " +
                    $"rollback could not mark the newly created directory for deletion (Win32 error {markError}).",
                    ex);

            var (missing, verifyError) = verifyPathMissing is null
                ? VerifyRemoved(fullPath)
                : verifyPathMissing(fullPath);
            if (!missing)
                throw new InvalidOperationException(
                    $"Initialization of runtime temp container '{fullPath}' failed ({ex.Message}), and " +
                    $"rollback could not confirm removal of the newly created directory (Win32 error {verifyError}).",
                    ex);

            throw;
        }
    }

    /// <summary>
    ///     <para>
    ///         校验已存在的容器目录；当前契约不通过时，仅当该目录同时满足 legacy 单组契约才就地迁移到当前契约
    ///         并重新校验。legacy 校验也不通过时按有界规则再核对一次当前契约（容忍并发对端已完成迁移），仍然
    ///         失败即 fail-closed，绝不重写未知 DACL。
    ///     </para>
    ///     <para>
    ///         Validates an existing container directory; when the current contract fails, the directory is migrated
    ///         in place and re-validated only if it also satisfies the legacy single-group contract. When the legacy
    ///         check fails too, the current contract is re-checked once (bounded, tolerating a concurrent peer that
    ///         already migrated) and any remaining failure is fail-closed: an unknown DACL is never rewritten.
    ///     </para>
    /// </summary>
    private static void ValidateOrMigrateExistingContainer(
        SafeFileHandle                      handle,
        string                              containerPath,
        SandboxRuntimeTempContainerAclSpec  spec,
        SandboxRuntimeTempContainerAclSpec? legacySpec)
    {
        try
        {
            SandboxRuntimeTempSlotContract.ValidateContainerHandle(handle, containerPath, spec);
            return;
        }
        catch (SandboxRuntimeTempSlotException)
        {
            if (legacySpec is null) throw;

            try
            {
                SandboxRuntimeTempSlotContract.ValidateContainerHandle(handle, containerPath, legacySpec);
            }
            catch (SandboxRuntimeTempSlotException)
            {
                // 对端可能已在两次校验之间完成迁移：再核对一次当前契约，仍失败则按当前契约的问题清单 fail-closed。
                SandboxRuntimeTempSlotContract.ValidateContainerHandle(handle, containerPath, spec);
                return;
            }

            SandboxDiagnosticLog.Event("runtime-tmp-slot", $"container-upgrade path='{containerPath}'");
            SandboxRuntimeTempSlotAcl.ApplyContainerHandle(handle, containerPath, spec);
            SandboxRuntimeTempSlotContract.ValidateContainerHandle(handle, containerPath, spec);
        }
    }

    /// <summary>
    ///     <para>
    ///         在已存在、身份已由池捕获的槽位上闭环校验或就地迁移：先用同一对 root/work 句柄校验当前契约；
    ///         不通过且存在 legacy 单组候选时，在同一对句柄上完整校验 legacy 契约（双方身份、容器 DACL、
    ///         <c>work</c> DACL 与 foreign capability SIDs）。只有当前契约失败、legacy 契约通过后，才经同句柄
    ///         重开写入当前 DACL，并在原始句柄上复核当前契约；legacy 校验失败时会再复检一次当前契约以容忍并发
    ///         对端刚完成迁移。任一校验失败路径都不写任何 DACL；写入阶段只有身份与 legacy DACL 全部通过后才会
    ///         开始。
    ///     </para>
    ///     <para>
    ///         Closes the validate-or-migrate loop for an existing slot whose identities were already captured by the
    ///         pool: validates the current contract on one root/work handle pair; when that fails and a legacy
    ///         single-group candidate exists, fully validates the legacy contract on the same pair (both identities,
    ///         the container DACL, the <c>work</c> DACL, and foreign capability SIDs). The current DACL is rewritten
    ///         through same-handle reopens only after the current contract failed and the legacy contract passed, and
    ///         the current contract is re-validated on the original handles; a failed legacy check re-checks the
    ///         current contract once to tolerate a concurrent peer that already migrated. No validation failure path
    ///         writes any DACL: the write phase only starts once both identities and the legacy DACL passed.
    ///     </para>
    /// </summary>
    /// <param name="slot">
    ///     <para>既有槽位定义；两个目录身份与最终路径由池在写任何 DACL 之前捕获。</para>
    ///     <para>The existing slot definition whose directory identities and final paths were captured before any DACL write.</para>
    /// </param>
    /// <param name="spec">
    ///     <para>当前槽位 DACL 模板；迁移时同时用于槽位根容器级 DACL 与 <c>work</c> 槽位 DACL。</para>
    ///     <para>The current slot DACL template, used for both the slot-root container DACL and the <c>work</c> slot DACL during migration.</para>
    /// </param>
    /// <param name="legacySpec">
    ///     <para>可选的 legacy 单组模板；null 表示禁止迁移，当前契约失败时直接 fail-closed。</para>
    ///     <para>The optional legacy single-group template; null forbids migration and fails closed when the current contract fails.</para>
    /// </param>
    /// <param name="foreignCapabilitySids">
    ///     <para>其它槽位已持久化的 capability SID，参与跨槽写隔离校验。</para>
    ///     <para>The capability SIDs persisted by other slots, used by the cross-slot write isolation check.</para>
    /// </param>
    /// <exception cref="SandboxRuntimeTempSlotException">
    ///     <para>
    ///         当前契约与 legacy 契约均不通过，且并发复检也未通过；抛出首次当前契约校验的异常，保证调用方看到
    ///         迁移前的真实问题清单。
    ///     </para>
    ///     <para>
    ///         Neither the current nor the legacy contract passes and the concurrent re-check fails too; the first
    ///         current-contract failure is thrown so callers see the real pre-migration problem list.
    ///     </para>
    /// </exception>
    internal static void ValidateOrMigrateExistingSlot(
        SandboxRuntimeTempSlot             slot,
        SandboxRuntimeTempSlotAclSpec      spec,
        SandboxRuntimeTempSlotAclSpec?     legacySpec,
        IReadOnlyList<SecurityIdentifier>  foreignCapabilitySids)
    {
        SandboxRuntimeTempSlotNative.EnsureWindows();
        ArgumentNullException.ThrowIfNull(slot);
        ArgumentNullException.ThrowIfNull(spec);

        using var rootHandle = SandboxRuntimeTempSlotNative.OpenDirectory(
            slot.Directory,
            SandboxRuntimeTempSlotNative.ReadControl       | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.FileTraverse      | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, "runtime temp slot root");
        SandboxRuntimeTempSlotNative.RequireDirectory(rootHandle, slot.Directory, out _);

        using var workHandle = SandboxRuntimeTempSlotNative.OpenChild(
            rootHandle, SandboxRuntimeTempSlotLayout.WritableDirectoryName,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
            SandboxRuntimeTempSlotNative.Synchronize, out var openWorkError);
        if (workHandle is null)
            throw new SandboxRuntimeTempSlotException(
                slot.WritableDirectory,
                [$"writable directory: cannot open '{SandboxRuntimeTempSlotLayout.WritableDirectoryName}' under slot root (Win32 error {openWorkError})"]);
        SandboxRuntimeTempSlotNative.RequireDirectory(workHandle, slot.WritableDirectory, out _);

        try
        {
            SandboxRuntimeTempSlotContract.ValidateSlotHandles(rootHandle, workHandle, slot, spec, foreignCapabilitySids);
            return;
        }
        catch (SandboxRuntimeTempSlotException currentContractFailure)
        {
            if (legacySpec is null) throw;

            try
            {
                // legacy 候选必须在同一对句柄上完整通过：双方身份、容器 DACL 与 work DACL 缺一不可；
                // 模板经 spec 参数显式传入，句柄级校验不读取 slot.AclSpec。
                SandboxRuntimeTempSlotContract.ValidateSlotHandles(
                    rootHandle, workHandle, slot, legacySpec, foreignCapabilitySids);
            }
            catch (SandboxRuntimeTempSlotException)
            {
                // 对端可能已在两次校验之间完成迁移：同一对句柄再核对一次当前契约，仍失败则按首次当前契约的
                // 问题清单 fail-closed，此路径绝不写 DACL。
                try
                {
                    SandboxRuntimeTempSlotContract.ValidateSlotHandles(
                        rootHandle, workHandle, slot, spec, foreignCapabilitySids);
                }
                catch (SandboxRuntimeTempSlotException)
                {
                    ExceptionDispatchInfo.Capture(currentContractFailure).Throw();
                }

                return;
            }

            SandboxDiagnosticLog.Event("runtime-tmp-slot", $"slot-upgrade slot='{slot.Directory}'");
            // 身份与 legacy DACL 均已证明，才经同句柄重开取得 WRITE_DAC 并写入当前契约；写句柄用完立即释放。
            using (var rootWrite = ReopenForDaclWrite(rootHandle, slot.Directory))
                SandboxRuntimeTempSlotAcl.ApplyContainerHandle(rootWrite, slot.Directory, spec.ToContainerSpec());

            using (var workWrite = ReopenForDaclWrite(workHandle, slot.WritableDirectory))
                SandboxRuntimeTempSlotAcl.ApplySlotHandle(workWrite, slot.WritableDirectory, spec);

            SandboxRuntimeTempSlotContract.ValidateSlotHandles(rootHandle, workHandle, slot, spec, foreignCapabilitySids);
        }
    }

    private static SafeFileHandle ReopenForDaclWrite(SafeFileHandle handle, string path)
    {
        // 迁移期间需要写 DACL，并在同一句柄上重新读取目录身份与安全描述符：READ_CONTROL 供 GetSecurityInfo，
        // FILE_READ_ATTRIBUTES 供 GetFileInformationByHandle，避免在只带 WRITE_DAC 的句柄上校验失败。
        var reopened = SandboxRuntimeTempSlotNative.TryReOpenHandle(
            handle,
            SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.WriteDac |
            SandboxRuntimeTempSlotNative.FileReadAttributes | SandboxRuntimeTempSlotNative.FileTraverse,
            SandboxRuntimeTempSlotNative.FileShareReadWrite, out var error);
        return reopened
               ?? throw new Win32Exception(
                   error, $"Cannot reopen '{path}' with READ_CONTROL|WRITE_DAC to migrate its DACL.");
    }

    private static (bool Succeeded, int Error) MarkCreatedContainerDeleteOnClose(
        SafeFileHandle                                     handle,
        Func<SafeFileHandle, (bool Succeeded, int Error)>? tryMarkDeleteOnClose)
    {
        using var deleteHandle = SandboxRuntimeTempSlotNative.TryReOpenHandle(
            handle, SandboxRuntimeTempSlotNative.DeleteAccess | SandboxRuntimeTempSlotNative.Synchronize,
            SandboxRuntimeTempSlotNative.FileShareAll, out var reopenError);
        if (deleteHandle is null) return (false, reopenError);

        return tryMarkDeleteOnClose is null
            ? MarkDeleteOnClose(deleteHandle)
            : tryMarkDeleteOnClose(deleteHandle);
    }
}
