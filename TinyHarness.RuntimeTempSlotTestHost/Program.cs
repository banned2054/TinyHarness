using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.RuntimeTempSlotTestHost;

/// <summary>
///     <para>
///         离线回归测试宿主入口：分派跨平台的命令规则权限求值，以及 Windows 上的生产接续进程与槽位测试命令。
///     </para>
///     <para>
///         Entry point for offline regression tests. Dispatches cross-platform command-rule permission evaluation,
///         plus the production continuation process and slot test commands on Windows.
///     </para>
/// </summary>
internal static class Program
{
    /// <summary>
    ///     <para>
    ///         权限求值使用显式指定的测试配置、工作区和 Shell 参数，输出判定后返回。接续进程命令交给生产实现。
    ///         槽位测试命令在正常返回前执行生产租约交接；保持存活的命令写出报告后等待测试信号。
    ///     </para>
    ///     <para>
    ///         Permission evaluation takes an explicit test config, workspace, and shell arguments, then prints the
    ///         verdict and returns. The continuation command delegates to production code. Slot tests hand off leases
    ///         as in production before returning normally. The stay-alive command reports the hand-off and waits for a signal.
    ///     </para>
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        var command = args.FirstOrDefault();
        if (command == PersistentCommandRuleTestCommand.Name)
            return PersistentCommandRuleTestCommand.Run(args[1..]);
        if (command == McpStdioTestCommand.Name)
            return await McpStdioTestCommand.RunAsync(args[1..]).ConfigureAwait(false);

        if (!OperatingSystem.IsWindows())
        {
            await Console.Error.WriteLineAsync("Runtime temp slot commands require Windows.").ConfigureAwait(false);
            return 2;
        }

        if (SandboxRuntimeTempSlotReaper.IsCommandLine(args))
            return await SandboxRuntimeTempSlotReaper.RunCommandLineAsync(args, Console.Error).ConfigureAwait(false);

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
                                   $"{RuntimeTempSlotTestCommands.AcquireCommandName} <home> <reportPath> | " +
                                   PersistentCommandRuleTestCommand.Usage)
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
