using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TinyHarness.Core.Services.Runtime;

internal static partial class WindowsJobProcess
{
    internal const string ConsoleHostArgument = "--internal-powershell-console";
    private const string Payload = "TINYHARNESS_INTERNAL_PS_LINE";

    internal static string SystemPowerShell =>
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static string PowerShellLine(string executable, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo(executable);
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        var line = BuildCommandLine(info, null);
        if (line.Length >= 32767)
            throw new InvalidDataException("PowerShell command exceeds 32767 UTF-16 units including the terminator.");
        return line;
    }

    internal static void PrepareConsoleHost(ProcessStartInfo info, IReadOnlyList<string> arguments)
    {
        // 单独传递已转义的目标命令行，避免再次引用消耗目标命令行长度。
        info.Environment[Payload] = PowerShellLine(SystemPowerShell, arguments);
        var entry = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name;
        info.FileName = entry is "TinyHarness" or "TinyHarness.Desktop" &&
                        !string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? Environment.ProcessPath!
            : Path.Combine(AppContext.BaseDirectory, "TinyHarness.exe");
        info.ArgumentList.Add(ConsoleHostArgument);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetConsoleOutputCP(uint codePage);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int AllocConsole();

    [DllImport("kernel32.dll")]
    private static extern int FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetExitCodeProcess(SafeFileHandle process, out int exitCode);

    internal static int RunConsoleHost()
    {
        var line = Environment.GetEnvironmentVariable(Payload);
        if (string.IsNullOrEmpty(line)) return 1;
        Environment.SetEnvironmentVariable(Payload, null);
        var startup = new StartupInfo
        {
            Size           = (uint)Marshal.SizeOf<StartupInfo>(),
            Flags          = StartfUseStdHandles,
            StandardInput  = GetStdHandle(-10),
            StandardOutput = GetStdHandle(-11),
            StandardError  = GetStdHandle(-12)
        };

        // 即使从交互终端手动启动内部入口，也只能更改本进程新建的控制台。
        FreeConsole();
        if (AllocConsole() == 0 || SetConsoleOutputCP(65001) == 0 ||
            !CreateProcessW(SystemPowerShell, new StringBuilder(line), IntPtr.Zero, IntPtr.Zero, true, 0,
                            IntPtr.Zero, Environment.CurrentDirectory, ref startup, out var child))
        {
            Console.Error.WriteLine(LastWin32("start UTF-8 PowerShell").Message);
            return 1;
        }

        using var process = new SafeFileHandle(child.Process, true);
        using var thread = new SafeFileHandle(child.Thread, true);
        if (WaitForSingleObject(process, uint.MaxValue) == 0 && GetExitCodeProcess(process, out var exitCode) != 0)
            return exitCode;

        Console.Error.WriteLine(LastWin32("wait for PowerShell").Message);
        return 1;
    }
}
