using TinyHarness.Core.Models.Runtime;

namespace TinyHarness.Core.Services.Runtime;

/// <summary>
///     <para>
///         在当前异步流内把规则派发跨进程锁与复核绑定传递给 <see cref="HostProcessBackend" />，
///         使锁在复核与 <c>ProcessExecution.Start</c> 之间持续持有，并在进程启动完成后立即释放。
///     </para>
///     <para>
///         Carries the cross-process rule-dispatch lock and revalidated launch binding along the current
///         async flow to <see cref="HostProcessBackend" /> so the lock spans revalidation and
///         <c>ProcessExecution.Start</c> and is released immediately once the process has started.
///     </para>
/// </summary>
internal static class HostProcessDispatchLock
{
    private static readonly AsyncLocal<LockSlot?> Current = new();

    internal static HostProcessLaunchBinding? CurrentBinding => Current.Value?.Binding;

    internal static Scope Attach(IDisposable? lockHandle, HostProcessLaunchBinding? binding = null)
    {
        if (lockHandle is null && binding is null)
            throw new ArgumentNullException(nameof(lockHandle), "A dispatch lock or a launch binding is required.");

        var previous  = Current.Value;
        var slot      = new LockSlot(lockHandle, binding);
        Current.Value = slot;
        return new Scope(slot, previous);
    }

    internal static void ReleaseAfterStart() => Current.Value?.ReleaseOnce();

    internal sealed class Scope(LockSlot slot, LockSlot? previous) : IDisposable
    {
        public void Dispose()
        {
            slot.ReleaseOnce();
            Current.Value = previous;
        }
    }

    internal sealed class LockSlot(IDisposable? handle, HostProcessLaunchBinding? binding)
    {
        private IDisposable? _handle = handle;

        public HostProcessLaunchBinding? Binding { get; } = binding;

        public void ReleaseOnce() => Interlocked.Exchange(ref _handle, null)?.Dispose();
    }
}
