using NUnit.Framework;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests;

/// <summary>
///     <para>验证原子文件替换对 Windows 瞬时冲突（含 1175）的重试、取消、超时与非瞬时错误即刻失败语义。</para>
///     <para>
///         Verifies retry, cancellation, timeout, and fail-fast semantics of atomic file replacement for transient
///         Windows conflicts including error 1175.
///     </para>
/// </summary>
public class AtomicFileReplacementTests
{
    [Test]
    public async Task CommitAsync_RetriesUnableToRemoveReplacedUntilSuccess()
    {
        if (!OperatingSystem.IsWindows()) return;

        var asyncValidations = 0;
        var beforeAttempts   = 0;
        var attempts         = 0;
        var coordinating     = false;

        await AtomicFileReplacement.CommitAsync("source.tmp", "target.json", retryTimeoutMs : 1000, retryDelayMs : 5,
                                                CancellationToken.None,
                                                beforeAttempt : () =>
                                                {
                                                    Assert.That(coordinating, Is.True);
                                                    beforeAttempts++;
                                                    Assert.That(asyncValidations, Is.EqualTo(beforeAttempts));
                                                },
                                                destinationExists : _ => true,
                                                commitAction : (_, _, exists) =>
                                                {
                                                    Assert.That(coordinating, Is.True);
                                                    Assert.That(exists, Is.True);
                                                    attempts++;
                                                    if (attempts < 3)
                                                        throw new IOException("无法删除要被替换的文件。",
                                                                              AtomicFileReplacement.UnableToRemoveReplacedHResult);
                                                },
                                                validateBeforeAttemptAsync : async _ =>
                                                {
                                                    Assert.That(coordinating, Is.False);
                                                    await Task.Yield();
                                                    asyncValidations++;
                                                },
                                                commitAttemptAsync : (attempt, _) =>
                                                {
                                                    coordinating = true;
                                                    try
                                                    {
                                                        attempt();
                                                        return Task.CompletedTask;
                                                    }
                                                    finally
                                                    {
                                                        coordinating = false;
                                                    }
                                                });

        Assert.That(attempts, Is.EqualTo(3));
        Assert.That(beforeAttempts, Is.EqualTo(3));
    }

    [TestCase(AtomicFileReplacement.SharingViolationHResult)]
    [TestCase(AtomicFileReplacement.LockViolationHResult)]
    [TestCase(AtomicFileReplacement.UnableToRemoveReplacedHResult)]
    public async Task CommitAsync_TransientWindowsHResults_RetryAndSucceed(int hresult)
    {
        if (!OperatingSystem.IsWindows()) return;

        var attempts = 0;

        await AtomicFileReplacement.CommitAsync("source.tmp", "target.json", retryTimeoutMs : 1000, retryDelayMs : 5,
                                                CancellationToken.None,
                                                beforeAttempt : null,
                                                destinationExists : _ => true,
                                                commitAction : (_, _, _) =>
                                                {
                                                    if (++attempts == 1)
                                                        throw new IOException("transient failure", hresult);
                                                });

        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public async Task CommitAsync_UnableToRemoveReplaced_HonorsCancellation()
    {
        if (!OperatingSystem.IsWindows()) return;

        var       attempts = 0;
        using var cts      = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));

        await Assert.CatchAsync<OperationCanceledException>(() =>
            AtomicFileReplacement.CommitAsync("source.tmp", "target.json", retryTimeoutMs : 5000, retryDelayMs : 25,
                                              cts.Token,
                                              beforeAttempt : null,
                                              destinationExists : _ => true,
                                              commitAction : (_, _, _) =>
                                              {
                                                  attempts++;
                                                  throw new IOException("无法删除要被替换的文件。",
                                                                        AtomicFileReplacement.UnableToRemoveReplacedHResult);
                                              })
                                 .WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.That(attempts, Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public async Task CommitAsync_UnableToRemoveReplaced_RethrowsOriginalWhenBudgetExpires()
    {
        if (!OperatingSystem.IsWindows()) return;

        var attempts = 0;

        var ex = await TestAssert.ThrowsAsync<IOException>(() =>
            AtomicFileReplacement.CommitAsync("source.tmp", "target.json", retryTimeoutMs : 60, retryDelayMs : 10,
                                              CancellationToken.None,
                                              beforeAttempt : null,
                                              destinationExists : _ => true,
                                              commitAction : (_, _, _) =>
                                              {
                                                  attempts++;
                                                  throw new IOException("无法删除要被替换的文件。",
                                                                        AtomicFileReplacement.UnableToRemoveReplacedHResult);
                                              }));

        Assert.That(ex.HResult, Is.EqualTo(AtomicFileReplacement.UnableToRemoveReplacedHResult));
        Assert.That(attempts, Is.GreaterThanOrEqualTo(2));
    }

    [TestCase(unchecked((int)0x80070498))] // ERROR_UNABLE_TO_MOVE_REPLACEMENT (1176)
    [TestCase(unchecked((int)0x80070499))] // ERROR_UNABLE_TO_MOVE_REPLACEMENT_2 (1177)
    [TestCase(unchecked((int)0x80070005))] // ERROR_ACCESS_DENIED (5)
    public async Task CommitAsync_NonRetryableErrors_FailImmediatelyWithoutRetry(int hresult)
    {
        var attempts = 0;

        var ex = await TestAssert.ThrowsAsync<IOException>(() =>
            AtomicFileReplacement.CommitAsync("source.tmp", "target.json", retryTimeoutMs : 1000, retryDelayMs : 10,
                                              CancellationToken.None,
                                              beforeAttempt : null,
                                              destinationExists : _ => true,
                                              commitAction : (_, _, _) =>
                                              {
                                                  attempts++;
                                                  throw new IOException("non-retryable failure", hresult);
                                              }));

        Assert.That(ex.HResult, Is.EqualTo(hresult));
        Assert.That(attempts, Is.EqualTo(1));
    }
}
