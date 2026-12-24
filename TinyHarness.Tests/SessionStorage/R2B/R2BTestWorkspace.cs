namespace TinyHarness.Tests.SessionStorage.R2B;

/// <summary>
///     <para>
///         R2-B 隔离测试工作区：在当前临时根下创建唯一子目录，释放时仅对瞬态共享冲突执行有界重试且不全局清池。
///     </para>
///     <para>
///         Isolated R2-B test workspace under the current temp root with bounded retry on transient sharing
///         violations and without calling global SQLite pool clearing.
///     </para>
/// </summary>
internal sealed class R2BTestWorkspace : IDisposable
{
    private const int HResultSharingViolation = unchecked((int)0x80070020);
    private const int HResultLockViolation    = unchecked((int)0x80070021);
    private const int MaxDeleteAttempts       = 6;

    internal R2BTestWorkspace(string prefix)
    {
        RootPath = Path.Combine(Path.GetTempPath(), $"th-r2b-{prefix}-{Guid.NewGuid():N}");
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
                Thread.Sleep(25 * attempt);
            }
        }
    }

    private static bool IsTransientSharingViolation(IOException ex) =>
        ex.HResult is HResultSharingViolation or HResultLockViolation;
}
