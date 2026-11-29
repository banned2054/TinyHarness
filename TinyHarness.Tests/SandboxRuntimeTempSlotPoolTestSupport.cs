using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         槽位池、租约存储与后台追踪器测试的共享夹具：主体模板、容器与元数据目录准备、租约记录读写、真实
///         <c>waitfor.exe</c> 子进程与轮询等待。所有成员只在 Windows 上调用，测试本身以
///         <c>OperatingSystem.IsWindows()</c> 守卫，ACL 操作只发生在 <see cref="TestTempDir" /> 内。
///     </para>
///     <para>
///         Shared fixtures for the slot pool, lease store, and background tracker tests: principal templates, container
///         and metadata directory preparation, lease record reads and writes, a real <c>waitfor.exe</c> child process,
///         and polling waits. Every member is called on Windows only, the tests guard with
///         <c>OperatingSystem.IsWindows()</c>, and ACL work happens only inside <see cref="TestTempDir" />.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotPoolTestSupport
{
    internal static SandboxRuntimeTempSlotPrincipals CreatePrincipals(
        string? sharedSid = null, string? accountSid = null) =>
        new([new SecurityIdentifier(sharedSid ?? SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [new SecurityIdentifier(accountSid ?? SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)]);

    /// <summary>
    ///     <para>按同一容器主体模板准备 <c>runtime-tmp-v2</c>、<c>slots</c> 与 <c>metadata</c> 目录（幂等）。</para>
    ///     <para>
    ///         Prepares the <c>runtime-tmp-v2</c>, <c>slots</c>, and <c>metadata</c> directories with the shared
    ///         container template (idempotently).
    ///     </para>
    /// </summary>
    internal static void EnsureMetadataDirectories(TestTempDir home)
    {
        var spec = SandboxRuntimeTempSlotInitializer.CreateContainerTemplate(
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)]);
        SandboxRuntimeTempSlotInitializer.EnsureContainerDirectories(
            home.Root, spec,
            [SandboxRuntimeTempSlotLayout.SlotsDirectoryName, SandboxRuntimeTempSlotLayout.MetadataDirectoryName]);
    }

    internal static Task<SandboxRuntimeTempSlotLeaseReadResult> ReadLeaseAsync(
        TestTempDir home, int slotIndex, CancellationToken cancellationToken = default) =>
        SandboxRuntimeTempSlotLeaseStore.ReadAsync(home.Root, slotIndex, cancellationToken);

    internal static Task WriteLeaseAsync(
        TestTempDir home, int slotIndex, SandboxRuntimeTempSlotLeaseRecord record,
        CancellationToken cancellationToken = default) =>
        SandboxRuntimeTempSlotLeaseStore.WriteAsync(home.Root, slotIndex, record, cancellationToken);

    internal static SandboxRuntimeTempSlotLeaseRecord NewRecord(
        int                             slotIndex,
        SandboxRuntimeTempSlotState     state,
        string?                         capabilitySid   = null,
        SandboxRuntimeTempSlotIdentity? slotRoot        = null,
        SandboxRuntimeTempSlotIdentity? writable        = null,
        SandboxElevatedProcessIdentity? owner           = null,
        string?                         retainedReason  = null) =>
        SandboxRuntimeTempSlotLeaseStore.CreateRecord(
            slotIndex, state, new SecurityIdentifier(capabilitySid ?? SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid),
            slotRoot, writable, owner, retainedReason);

    /// <summary>
    ///     <para>当前进程的 owner 身份，但创建时间被替换成一个不可能的值：OS 因此把旧持有者判定为已退出（PID 复用）。</para>
    ///     <para>
    ///         The current process owner identity with an impossible creation time, so the OS reports the previous
    ///         owner as exited (PID reuse) — a deterministic "crashed host" simulation.
    ///     </para>
    /// </summary>
    internal static SandboxElevatedProcessIdentity ExitedOwnerIdentity() =>
        new(Environment.ProcessId, 1L);

    internal static Process StartWaitFor(string name, int seconds)
    {
        var startInfo = new ProcessStartInfo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "waitfor.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow  = true
        };
        startInfo.ArgumentList.Add("/t");
        startInfo.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(name);
        return Process.Start(startInfo) ??
               throw new InvalidOperationException("Failed to start waitfor.exe for the slot pool test.");
    }

    internal static string UniqueSignal(string prefix) => $"SL{prefix}{Guid.NewGuid():N}"[..24];

    /// <summary>
    ///     <para>清除只读属性并尽力删除目录树，供 <c>Reclaimed == false</c> 测试清理故意保留的只读文件。</para>
    ///     <para>
    ///         Clears read-only attributes and best-effort deletes the tree, so the
    ///         <c>Reclaimed == false</c> test can clean up the read-only file it deliberately retained.
    ///     </para>
    /// </summary>
    internal static void ClearReadOnlyAndDelete(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理尽力而为：残留由报告说明。
        }
    }
}
