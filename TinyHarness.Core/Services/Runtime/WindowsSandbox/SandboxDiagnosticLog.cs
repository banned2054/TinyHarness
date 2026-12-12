using System.Diagnostics;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         仅 Debug 构建生效的沙箱诊断文件日志：每进程一个文件，由后台任务异步追加，
///         任何写入失败静默停用；Release 构建中调用点整体消失，不产生日志或副作用。
///     </para>
///     <para>
///         A sandbox diagnostic file log active only in Debug builds: one file per
///         process, appended asynchronously by a background drain, silently disabled on any
///         write failure; Release builds erase the call sites entirely, producing no logs or
///         side effects.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         只记录白名单字段（路径、目录身份、SID、访问掩码、标志、退出码、耗时与本地构造的异常类型/消息），
///         绝不记录 payload、环境变量、命令正文、聊天内容或凭据。默认位置是每用户
///         <c>%LOCALAPPDATA%\tinyharness\logs</c>；只有 <see cref="Initialize" /> 之后的事件会落盘，
///         库级单元测试因此不会写入真实用户目录。
///     </para>
///     <para>
///         Only whitelisted fields are recorded (paths, directory identities, SIDs, access
///         masks, flags, exit codes, durations, and locally constructed exception types and
///         messages) — never payloads, environment variables, command text, chat content, or
///         credentials. The default location is the per-user
///         <c>%LOCALAPPDATA%\tinyharness\logs</c>; only events after <see cref="Initialize" />
///         reach disk, so library-level unit tests never write into the real user directory.
///     </para>
/// </remarks>
public static class SandboxDiagnosticLog
{
    /// <summary>
    ///     <para>写进程与构建头并固定日志文件；未调用前所有事件被丢弃，避免库测试污染真实用户目录。</para>
    ///     <para>
    ///         Writes the process/build header and pins the log file; before it runs all events are dropped so
    ///         library tests never touch the real user directory.
    ///     </para>
    /// </summary>
    [Conditional("DEBUG")]
    public static void Initialize()
    {
#if DEBUG
        if (Log.TryInitialize("sandbox-diagnostic") is not { } logFilePath) return;

        Event("startup",
              $"pid={Environment.ProcessId} process='{Environment.ProcessPath}' build=Debug runtime={Environment.Version} " +
              $"os={Environment.OSVersion}");
        Event("startup", $"log-file='{logFilePath}'");
        Debug.WriteLine($"TinyHarness sandbox diagnostic log: {logFilePath}");
#endif
    }

    /// <summary>
    ///     <para>追加一条单行诊断事件；消息会折叠换行并截断，任何失败静默丢弃，不阻塞执行路径。</para>
    ///     <para>
    ///         Appends a single-line diagnostic event; messages are flattened and truncated, and any failure is
    ///         silently dropped without ever blocking the execution path.
    ///     </para>
    /// </summary>
    [Conditional("DEBUG")]
    public static void Event(string category, string message)
    {
#if DEBUG
        Log.Enqueue(category, message, RunId);
#endif
    }
#if DEBUG
    private static readonly QueuedDiagnosticLog Log   = QueuedDiagnosticLog.CreateSingleLine(8_192);
    private static readonly AsyncLocal<string?> RunId = new();

    /// <summary>
    ///     <para>
    ///         为当前异步流设置诊断 run id，使后续事件自动携带该 id；用 null 清除。
    ///         只影响日志行格式，不改变任何被诊断路径的执行语义。
    ///     </para>
    ///     <para>
    ///         Sets the diagnostic run id for the current async flow so later events carry it automatically;
    ///         pass null to clear. It changes only the log line format, never the semantics of the diagnosed path.
    ///     </para>
    /// </summary>
    internal static void BeginRun(string? runId) => RunId.Value = runId;

    /// <summary>
    ///     <para>测试注入的日志目录；为 null 时使用用户 LocalApplicationData 下的固定目录。</para>
    ///     <para>Log-directory injection for tests; null selects the fixed per-user LocalApplicationData directory.</para>
    /// </summary>
    internal static string? LogDirectoryOverrideForTests
    {
        get => Log.LogDirectoryOverrideForTests;
        set => Log.LogDirectoryOverrideForTests = value;
    }

    internal static Task FlushForTestsAsync() => Log.FlushForTestsAsync();

    internal static void ResetForTests() => Log.ResetForTests();
#endif
}

/// <summary>
///     <para>
///         非条件编译的进程内诊断通道：Release 构建同样保留，供调用方观察必须显式告知的兼容路径事件；
///         没有订阅者时只是一次空调用，不写文件、不阻塞执行。
///     </para>
///     <para>
///         An unconditional in-process diagnostic channel: it survives Release builds so callers can observe
///         compatibility-path events that must be reported explicitly; with no subscriber it is a no-op that never
///         writes files or blocks execution.
///     </para>
/// </summary>
/// <remarks>
///     <para>消息只允许白名单字段（键名、原因与迁移提示），不得携带环境变量值、命令正文或凭据。</para>
///     <para>Messages carry whitelisted fields only (key names, reasons, and migration hints), never environment values, command text, or credentials.</para>
/// </remarks>
internal static class SandboxReleaseDiagnostic
{
    /// <summary>
    ///     <para>订阅 Release 可见诊断；订阅者必须自行决定输出位置。</para>
    ///     <para>Subscribes to Release-visible diagnostics; subscribers choose their own sink.</para>
    /// </summary>
    internal static event Action<string, string>? Reported;

    /// <summary>
    ///     <para>发布一条 Release 可见诊断；调用点保证消息已按白名单脱敏。</para>
    ///     <para>Publishes one Release-visible diagnostic; call sites guarantee the message is whitelist-sanitized.</para>
    /// </summary>
    internal static void Report(string category, string message)
    {
        var handler = Reported;
        if (handler is not null) handler(category, message);
    }
}
