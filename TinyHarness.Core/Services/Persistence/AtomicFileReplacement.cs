namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>
///         把同目录已落盘的临时文件原子提交到目标路径，并在 Windows 瞬时文件占用或目标暂不可移除时执行有界重试。
///     </para>
///     <para>
///         Atomically commits a same-directory temporary file to its destination path with bounded retries for transient
///         Windows sharing, locking, and target-removal conflicts.
///     </para>
/// </summary>
internal static class AtomicFileReplacement
{
    /// <summary>
    ///     <para>瞬时提交冲突的默认有界重试窗口（毫秒）。</para>
    ///     <para>The default bounded retry window in milliseconds for transient commit conflicts.</para>
    /// </summary>
    internal const int DefaultRetryTimeoutMs = 2000;

    /// <summary>
    ///     <para>两次瞬时重试之间的默认等待间隔（毫秒）。</para>
    ///     <para>The default delay in milliseconds between transient retry attempts.</para>
    /// </summary>
    internal const int DefaultRetryDelayMs = 25;

    /// <summary>
    ///     <para>Win32 <c>ERROR_SHARING_VIOLATION</c>（32）对应的 HRESULT。</para>
    ///     <para>The HRESULT for Win32 <c>ERROR_SHARING_VIOLATION</c> (32).</para>
    /// </summary>
    internal const int SharingViolationHResult = unchecked((int)0x80070020);

    /// <summary>
    ///     <para>Win32 <c>ERROR_LOCK_VIOLATION</c>（33）对应的 HRESULT。</para>
    ///     <para>The HRESULT for Win32 <c>ERROR_LOCK_VIOLATION</c> (33).</para>
    /// </summary>
    internal const int LockViolationHResult = unchecked((int)0x80070021);

    /// <summary>
    ///     <para>
    ///         Win32 <c>ERROR_UNABLE_TO_REMOVE_REPLACED</c>（1175）对应的 HRESULT：
    ///         <c>ReplaceFileW</c> 未能移除旧目标且两侧文件保持原名，因此可幂等重试。
    ///     </para>
    ///     <para>
    ///         The HRESULT for Win32 <c>ERROR_UNABLE_TO_REMOVE_REPLACED</c> (1175): <c>ReplaceFileW</c> could not
    ///         remove the target and left both files under their original names, so retrying stays idempotent.
    ///     </para>
    /// </summary>
    internal const int UnableToRemoveReplacedHResult = unchecked((int)0x80070497);

    /// <summary>
    ///     <para>判断 <see cref="IOException" /> 是否属于可幂等重试的 Windows 文件提交瞬时冲突。</para>
    ///     <para>Determines whether an <see cref="IOException" /> is a retryable transient Windows file-commit conflict.</para>
    /// </summary>
    internal static bool IsTransientCommitFailure(IOException exception) =>
        OperatingSystem.IsWindows() &&
        exception.HResult is SharingViolationHResult or LockViolationHResult or UnableToRemoveReplacedHResult;

    /// <summary>
    ///     <para>
    ///         将已写入的临时文件提交到目标路径：目标已存在时调用 <see cref="File.Replace(string, string, string?)" />，
    ///         否则调用 <see cref="File.Move(string, string)" />；命中瞬时冲突时按默认窗口有界重试，其余错误立即抛出。
    ///     </para>
    ///     <para>
    ///         Commits a written temporary file to the destination path using <see cref="File.Replace(string, string, string?)" />
    ///         when the target exists or <see cref="File.Move(string, string)" /> otherwise, retrying transient conflicts
    ///         within the default window and immediately propagating all other errors.
    ///     </para>
    /// </summary>
    /// <param name="tempPath">
    ///     <para>同目录临时文件路径。</para>
    ///     <para>The same-directory temporary file path.</para>
    /// </param>
    /// <param name="destinationPath">
    ///     <para>目标文件路径。</para>
    ///     <para>The destination file path.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>用于取消重试等待的令牌。</para>
    ///     <para>Token used to cancel retry waits.</para>
    /// </param>
    /// <param name="beforeAttempt">
    ///     <para>每次提交尝试前执行的可选校验回调（例如检查目标不是符号链接或目录）。</para>
    ///     <para>Optional validation callback invoked before each attempt (for example, checking leaf file invariants).</para>
    /// </param>
    /// <param name="destinationExists">
    ///     <para>可选的目标存在性判断；为 <see langword="null" /> 时默认使用 <see cref="File.Exists(string?)" />。</para>
    ///     <para>Optional destination existence check; defaults to <see cref="File.Exists(string?)" /> when <see langword="null" />.</para>
    /// </param>
    /// <param name="validateBeforeAttemptAsync">
    ///     <para>每次替换尝试前等待的可选校验，早于同步路径与基线检查。</para>
    ///     <para>Optional awaited validation on each attempt, followed by synchronous path and baseline checks.</para>
    /// </param>
    /// <param name="commitAttemptAsync">
    ///     <para>可选的单次提交协调回调，覆盖同步基线检查与替换，不覆盖异步校验或重试等待。</para>
    ///     <para>Optional coordination for one commit attempt, covering synchronous baseline checks and replacement, and excluding async validation and retry delays.</para>
    /// </param>
    internal static Task CommitAsync(
        string tempPath, string destinationPath, CancellationToken cancellationToken,
        Action? beforeAttempt = null, Func<string, bool>? destinationExists = null,
        Func<CancellationToken, Task>? validateBeforeAttemptAsync = null,
        Func<Action, CancellationToken, Task>? commitAttemptAsync = null) =>
        CommitAsync(tempPath, destinationPath, DefaultRetryTimeoutMs, DefaultRetryDelayMs,
                    cancellationToken, beforeAttempt, destinationExists, ReplaceOrMove, validateBeforeAttemptAsync,
                    commitAttemptAsync);

    /// <summary>
    ///     <para>带显式重试参数与提交委托的内部重载，供确定性单元测试验证各类 HRESULT 重试与取消行为。</para>
    ///     <para>
    ///         Internal overload with explicit retry timing and commit action for deterministic unit tests of
    ///         HRESULT retry and cancellation behavior.
    ///     </para>
    /// </summary>
    internal static async Task CommitAsync(
        string tempPath, string destinationPath, int retryTimeoutMs, int retryDelayMs,
        CancellationToken cancellationToken, Action? beforeAttempt, Func<string, bool>? destinationExists,
        Action<string, string, bool> commitAction, Func<CancellationToken, Task>? validateBeforeAttemptAsync = null,
        Func<Action, CancellationToken, Task>? commitAttemptAsync = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tempPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        ArgumentOutOfRangeException.ThrowIfNegative(retryTimeoutMs);
        ArgumentOutOfRangeException.ThrowIfNegative(retryDelayMs);
        ArgumentNullException.ThrowIfNull(commitAction);

        var checkExists = destinationExists ?? File.Exists;
        var deadline    = Environment.TickCount64 + retryTimeoutMs;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (validateBeforeAttemptAsync is not null)
            {
                await validateBeforeAttemptAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var replacing = false;
            void Attempt()
            {
                beforeAttempt?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                replacing = true;
                commitAction(tempPath, destinationPath, checkExists(destinationPath));
            }

            try
            {
                if (commitAttemptAsync is null)
                    Attempt();
                else
                    await commitAttemptAsync(Attempt, cancellationToken).ConfigureAwait(false);

                return;
            }
            catch (IOException ex) when (replacing && IsTransientCommitFailure(ex) && Environment.TickCount64 < deadline)
            {
                // 仅重试不会破坏源/目标原名的瞬时冲突（32/33/1175）；1176/1177 与权限错误立即上抛。
                await Task.Delay(retryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     <para>生成同目录唯一临时文件名；所有权在独占创建成功后取得。</para>
    ///     <para>Creates a unique sibling name. Ownership begins only after exclusive creation.</para>
    /// </summary>
    internal static string CreateTempPath(string destinationPath) =>
        destinationPath + ".tmp-" + Guid.NewGuid().ToString("N");

    /// <summary>
    ///     <para>独占创建临时文件，写入并关闭后提交。失败时仅清理本次成功创建的文件。</para>
    ///     <para>Exclusively creates, writes, closes, and commits a temporary file. Only a file created here is cleaned up on failure.</para>
    /// </summary>
    internal static async Task WriteAsync(
        string tempPath, string destinationPath, byte[] bytes, CancellationToken cancellationToken,
        Action? afterFlush = null, Action? beforeAttempt = null)
    {
        var created = false;
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write,
                                                     FileShare.None, 4096, FileOptions.Asynchronous))
            {
                created = true;
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            afterFlush?.Invoke();
            await CommitAsync(tempPath, destinationPath, cancellationToken, beforeAttempt).ConfigureAwait(false);
        }
        catch
        {
            if (created) TryDeleteTempFile(tempPath);
            throw;
        }
    }

    /// <summary>
    ///     <para>尽力清理未提交的临时文件，并保留原始保存异常。</para>
    ///     <para>Best-effort deletes an uncommitted temporary file while preserving the original save error.</para>
    /// </summary>
    private static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 临时文件清理失败时保留原始保存异常。
        }
    }

    private static void ReplaceOrMove(string tempPath, string destinationPath, bool exists)
    {
        if (exists)
            File.Replace(tempPath, destinationPath, null);
        else
            File.Move(tempPath, destinationPath);
    }
}
