using System.Collections.Concurrent;

namespace TinyHarness.Core.Services.Runtime;

/// <summary>
///     <para>为活动运行登记凭据保护，释放时只移除本次登记。</para>
///     <para>Registers a credential for protection during an active run and removes only this registration on disposal.</para>
/// </summary>
internal sealed class ScopedKnownCredential : IDisposable
{
    private readonly ConcurrentDictionary<string, string> _knownCredentials;
    private readonly string _registration = Guid.NewGuid().ToString("N");

    internal ScopedKnownCredential(ConcurrentDictionary<string, string> knownCredentials, string credential)
    {
        _knownCredentials = knownCredentials;
        if (!_knownCredentials.TryAdd(_registration, credential))
            throw new InvalidOperationException("Could not register the auxiliary credential for protection.");
    }

    public void Dispose() => _knownCredentials.TryRemove(_registration, out _);
}
