using System.Diagnostics;

namespace TinyHarness.Core.Services.ChatCompletions;

/// <summary>
///     <para>
///         仅 Debug 构建生效的模型请求与 SDK 重试诊断日志：每进程一个文件，后台异步追加，
///         任何写入失败静默停用；Release 构建中调用点整体消失，不产生日志或副作用。
///     </para>
///     <para>
///         A model-request and SDK-retry diagnostic file log active only in Debug builds: one file per
///         process, appended asynchronously by a background drain, silently disabled on any write
///         failure; Release builds erase all call sites with no logs or side effects.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         只记录白名单元数据（请求序号、尝试次数、HTTP 方法与路径、状态码、耗时、流阶段、token 计数与异常类型），
///         绝不记录 API 密钥、请求头、查询参数、聊天正文或推理文本。默认位置是每用户
///         <c>%LOCALAPPDATA%\tinyharness\logs</c>；只有 <see cref="Initialize" /> 之后的事件会落盘。
///     </para>
///     <para>
///         Records only whitelisted metadata (request number, attempt count, HTTP method and path,
///         status code, elapsed duration, stream phase, token counts, and exception type) — never API
///         keys, headers, query parameters, chat text, or reasoning content. Defaults to per-user
///         <c>%LOCALAPPDATA%\tinyharness\logs</c>; only events after <see cref="Initialize" /> reach disk.
///     </para>
/// </remarks>
public static class ModelRequestDiagnosticLog
{
    /// <summary>
    ///     <para>写进程与构建头并固定日志文件；未调用前所有事件被丢弃，避免库测试污染真实用户目录。</para>
    ///     <para>
    ///         Writes the process/build header and pins the log file; before it runs all events are dropped
    ///         so library tests never touch the real user directory.
    ///     </para>
    /// </summary>
    [Conditional("DEBUG")]
    public static void Initialize()
    {
#if DEBUG
        if (Log.TryInitialize("model-request-diagnostic") is not { } logFilePath) return;

        Event("startup",
              $"pid={Environment.ProcessId} process='{Environment.ProcessPath}' build=Debug runtime={Environment.Version}");
        Event("startup", $"log-file='{logFilePath}'");
        Debug.WriteLine($"TinyHarness model request diagnostic log: {logFilePath}");
#endif
    }

    /// <summary>
    ///     <para>追加一条单行诊断事件；消息会折叠换行并截断，任何失败静默丢弃，不阻塞请求路径。</para>
    ///     <para>
    ///         Appends a single-line diagnostic event; messages are flattened and truncated, and any failure
    ///         is silently dropped without blocking the request path.
    ///     </para>
    /// </summary>
    [Conditional("DEBUG")]
    public static void Event(string category, string message)
    {
#if DEBUG
        Log.Enqueue(category, message);
#endif
    }

#if DEBUG
    private static readonly QueuedDiagnosticLog Log = QueuedDiagnosticLog.CreateBatched(4_096);

    internal static bool IsEnabled => Log.IsEnabled;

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
