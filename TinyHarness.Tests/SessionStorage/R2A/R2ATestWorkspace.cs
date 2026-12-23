using Microsoft.Data.Sqlite;

namespace TinyHarness.Tests.SessionStorage.R2A;

/// <summary>
///     <para>
///         可释放的隔离测试工作区：在当前临时根下创建唯一子目录；释放时仅针对 Windows 瞬态共享冲突
///         （<c>ERROR_SHARING_VIOLATION</c>/<c>ERROR_LOCK_VIOLATION</c>）执行有界重试，最终仍失败时原样抛出不吞错。
///     </para>
///     <para>
///         Disposable isolated test workspace under the current temp root: performs bounded retries solely for
///         transient sharing/lock violations on disposal, rethrowing without swallowing if cleanup still fails.
///     </para>
/// </summary>
internal sealed class R2ATestWorkspace : IDisposable
{
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation    = unchecked((int)0x80070021);
    private const int MaxDeleteAttempts       = 6;

    internal R2ATestWorkspace(string prefix)
    {
        RootPath = Path.Combine(Path.GetTempPath(), $"th-r2a-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootPath);
    }

    internal string RootPath { get; }

    public void Dispose()
    {
        if (!Directory.Exists(RootPath)) return;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(RootPath, recursive : true);
                return;
            }
            catch (IOException ex) when (IsTransientSharingViolation(ex) && attempt < MaxDeleteAttempts)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static bool IsTransientSharingViolation(IOException ex) =>
        ex.HResult is HResultSharingViolation or HResultLockViolation;
}
