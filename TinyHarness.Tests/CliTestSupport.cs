using System.Text;
using TinyHarness.Cli.Services;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Tests;

internal sealed class FakeCliConsole(IReadOnlyList<string>? input) : ICliConsole
{
    private readonly StringBuilder  _error  = new();
    private readonly Queue<string?> _input  = new(input ?? []);
    private readonly StringBuilder  _output = new();

    public bool Interactive { get; set; }

    public string Output => _output.ToString();

    public string Error => _error.ToString();

    public bool IsInteractive => Interactive;

    public Task WriteAsync(string text, CancellationToken cancellationToken)
    {
        _output.Append(text);
        return Task.CompletedTask;
    }

    public Task WriteLineAsync(string text, CancellationToken cancellationToken)
    {
        _output.AppendLine(text);
        return Task.CompletedTask;
    }

    public Task WriteErrorLineAsync(string text, CancellationToken cancellationToken)
    {
        _error.AppendLine(text);
        return Task.CompletedTask;
    }

    public Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_input.Count > 0 ? _input.Dequeue() : null);

    public Task<string?> ReadHiddenLineAsync(CancellationToken cancellationToken) =>
        Task.FromResult(_input.Count > 0 ? _input.Dequeue() : null);
}

internal sealed class UnsupportedTestCredentialStore : ICredentialStore
{
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

    public bool IsSupported => false;

    public void Save(string targetName, string secret)
    {
        _entries[targetName] = secret;
    }

    public string? Read(string targetName) => _entries.GetValueOrDefault(targetName);

    public bool Delete(string targetName) => _entries.Remove(targetName);
}
