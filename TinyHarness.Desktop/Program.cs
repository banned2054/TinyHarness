using Avalonia;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.ProjectInstructions;

namespace TinyHarness.Desktop;

internal static class Program
{
    /// <summary>
    ///     <para>优先分派受限目录授权子进程，再启动桌面或无窗口的离线验证。</para>
    ///     <para>
    ///         Dispatches the restricted directory-grant helper before starting the desktop or windowless offline
    ///         verification.
    ///     </para>
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args is [TinyHarness.Core.Services.Runtime.WindowsJobProcess.ConsoleHostArgument])
            return TinyHarness.Core.Services.Runtime.WindowsJobProcess.RunConsoleHost();

        // 接续进程入口：在 Avalonia、诊断日志与单实例逻辑之前同步运行生产 reaper，不启动 GUI 消息循环。
        if (OperatingSystem.IsWindows() && SandboxRuntimeTempSlotReaper.IsCommandLine(args))
            return SandboxRuntimeTempSlotReaper.RunCommandLineAsync(args, Console.Error).GetAwaiter().GetResult();

        if (args.FirstOrDefault() == ProcessWorkspaceAclGrant.HelperArgument)
        {
            if (args.Length != 2) return 2;
            try
            {
                return ProcessWorkspaceAclGrant.ExecuteHelperAsync(args[1]).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // 子进程失败仅返回状态，不启动窗口或将授权请求写入诊断日志。
                return 1;
            }
        }

        // 离线 smoke 只使用自身的临时目录。
        if (args.Contains("--offline-smoke", StringComparer.Ordinal))
            return OfflineSmoke.RunAsync().GetAwaiter().GetResult();

#if DEBUG
        if (args.Length > 0 && args[0] == R3DV3Probe.ProbeArgument)
            return R3DV3Probe.RunAsync(args[1..]).GetAwaiter().GetResult();
#endif

        ProjectInstructionDiagnosticLog.Initialize();
        // 沙箱细节与模型请求/重试观测仅在 Debug 构建记录；项目规则元数据在两种配置中均可诊断。
        SandboxDiagnosticLog.Initialize();
        ModelRequestDiagnosticLog.Initialize();
        DesktopLifecycleDiagnostics.Initialize();
        HistoryTrace.Initialize();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            DesktopLifecycleDiagnostics.Record("desktop-loop-returned");
            return 0;
        }
        catch (Exception exception)
        {
            DesktopLifecycleDiagnostics.Record("desktop-loop-faulted", exception);
            throw;
        }
        finally
        {
            HistoryTrace.Shutdown();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
