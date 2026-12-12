namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>限时获取状态文件的独占保存锁，调用方持锁覆盖整个读改写操作。</para>
///     <para>Acquires a bounded exclusive save lock held by the caller across its read-modify-write operation.</para>
/// </summary>
internal static class StateFileSaveLock
{
    internal const int TimeoutMs = 5000;
    internal const int RetryDelayMs = 25;

    /// <summary>
    ///     <para>重试独占打开时的 I/O 错误。每次尝试前的路径校验失败立即返回给调用方。</para>
    ///     <para>Retries I/O failures from the exclusive open. Path-check failures before an attempt propagate immediately.</para>
    /// </summary>
    internal static async Task<FileStream> AcquireAsync(
        Func<FileStream> open, Func<IOException, Exception> timeout, CancellationToken cancellationToken,
        Action? beforeAttempt = null)
    {
        var deadline = Environment.TickCount64 + TimeoutMs;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            beforeAttempt?.Invoke();
            try
            {
                return open();
            }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(RetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                throw timeout(ex);
            }
        }
    }

    internal static FileStream OpenAsyncHandle(string lockPath) =>
        new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous);
}
