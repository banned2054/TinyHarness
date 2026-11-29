using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.RuntimeTempSlotTestHost;

/// <summary>
///     <para>
///         离线回归专用的测试宿主入口：分派生产接续进程命令与三个隐藏测试命令，命令之外只打印用法并返回 2。
///     </para>
///     <para>
///         The offline-regression test host entry point: it dispatches the production continuation-process command and
///         the three hidden test commands, and otherwise prints usage and returns 2.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         测试宿主复用 Core 的生产退出交接与接续进程实现，只把准备槽位、启动后台后代、交接后保持存活与重新
///         分配槽位的测试命令移出发布 CLI；测试命令运行前不初始化 GUI、诊断日志或用户配置。
///     </para>
///     <para>
///         The test host reuses Core's production shutdown hand-off and continuation-process implementation and only
///         moves the test commands that prepare a slot, start a background descendant, stay alive after the hand-off,
///         and re-allocate a slot out of the release CLI; running a test command never initializes a GUI, diagnostic
///         logs, or user configuration.
///     </para>
/// </remarks>
internal static class Program
{
    /// <summary>
    ///     <para>
    ///         分派测试宿主命令：接续进程命令直接交给生产实现，测试命令在正常返回前执行与生产宿主相同的
    ///         槽位租约退出交接；保持存活的命令在交接落 report 后等待测试写入的 signal 文件再退出。
    ///     </para>
    ///     <para>
    ///         Dispatches the test host commands: the continuation-process command goes straight to the production
    ///         implementation, while the test commands perform the same slot-lease shutdown hand-off as a production
    ///         host before returning normally; the stay-alive command writes its hand-off report and then waits for a
    ///         test-owned signal file before exiting.
    ///     </para>
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            await Console.Error.WriteLineAsync("The runtime temp slot test host requires Windows.").ConfigureAwait(false);
            return 2;
        }

        if (SandboxRuntimeTempSlotReaper.IsCommandLine(args))
            return await SandboxRuntimeTempSlotReaper.RunCommandLineAsync(args, Console.Error).ConfigureAwait(false);

        var command = args.FirstOrDefault();
        int exitCode;
        if (command is RuntimeTempSlotTestCommands.HostCommandName or
                       RuntimeTempSlotTestCommands.HostWithSignalCommandName)
            exitCode = await RuntimeTempSlotTestCommands.RunHostAsync(args[1..], Console.Error).ConfigureAwait(false);
        else if (command == RuntimeTempSlotTestCommands.AcquireCommandName)
            exitCode = await RuntimeTempSlotTestCommands.RunAcquireAsync(args[1..], Console.Error).ConfigureAwait(false);
        else
        {
            await Console.Error.WriteLineAsync(
                                   $"Usage: {RuntimeTempSlotTestCommands.HostCommandName} <home> <reportPath> " +
                                   $"<seconds> | {RuntimeTempSlotTestCommands.HostWithSignalCommandName} <home> " +
                                   $"<reportPath> <seconds> <signalPath> | " +
                                   $"{RuntimeTempSlotTestCommands.AcquireCommandName} <home> <reportPath>")
                         .ConfigureAwait(false);
            return 2;
        }

        // 与生产宿主一致：正常返回（任何退出码）才交接仍在追踪的槽位租约，抛出异常的路径保持 fail-closed。
        var counts = await HandOffRuntimeTempSlotLeasesAsync().ConfigureAwait(false);
        if (command == RuntimeTempSlotTestCommands.HostWithSignalCommandName)
            exitCode = await RuntimeTempSlotTestCommands.FinishHostWithSignalAsync(
                                   args[1..], counts, Console.Error, exitCode)
                       .ConfigureAwait(false);
        return exitCode;
    }

    /// <summary>
    ///     <para>
    ///         复用 Core 的生产退出交接把仍在追踪的槽位租约交给接续进程，返回交接计数；异常与失败只写 stderr
    ///         警告，不改变退出码。
    ///     </para>
    ///     <para>
    ///         Reuses Core's production shutdown hand-off to hand still-tracked slot leases to the continuation
    ///         process and returns its counts; failures and exceptions only write a stderr warning and never change
    ///         the exit code.
    ///     </para>
    /// </summary>
    private static async Task<SandboxRuntimeTempSlotShutdownCounts> HandOffRuntimeTempSlotLeasesAsync()
    {
        if (!OperatingSystem.IsWindows()) return default;
        try
        {
            var counts = await SandboxRuntimeTempSlotShutdownHandoff.HandOffAllTrackersAsync(
                                     SandboxRuntimeTempSlotReaperLaunch.ForCurrentProcess(), CancellationToken.None)
                                 .ConfigureAwait(false);
            if (counts.Failed == 0) return counts;

            await Console.Error.WriteLineAsync(
                                   $"warning: {counts.Failed} runtime temp slot lease(s) could not be handed off at " +
                                   "shutdown and stay retained until the process-tree exit evidence is available.")
                         .ConfigureAwait(false);
            return counts;
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"warning: runtime temp slot shutdown hand-off failed: {ex.Message}")
                         .ConfigureAwait(false);
            return default;
        }
    }
}