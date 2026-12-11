using System.Collections.Frozen;
using System.Collections.Immutable;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>显式 HostProcess 启动的冻结输入。调用方须先核验后端就绪并取得本次人工批准。</para>
///     <para>Frozen inputs for explicit HostProcess launch. The caller must check backend readiness and obtain human approval.</para>
/// </summary>
internal sealed class PreparedMcpStdioLaunch
{
    internal PreparedMcpStdioLaunch(
        ResolvedCommandExecutable executable, IReadOnlyList<string> arguments, SandboxFileIdentity workingDirectory,
        IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        if (!IsLocalExecutablePath(executable.Path) || !IsLocalExecutablePath(executable.Identity.FinalPath))
            throw new ArgumentException("Local MCP launch requires a direct local Windows executable.", nameof(executable));
        if (!IsLocalPath(workingDirectory.FinalPath))
            throw new ArgumentException("Local MCP launch requires a fixed local working directory.", nameof(workingDirectory));

        Executable       = executable;
        Arguments        = arguments.ToImmutableArray();
        WorkingDirectory = workingDirectory;
        if (Arguments.Any(argument => argument is null || argument.Contains('\0')))
            throw new ArgumentException("Local MCP launch contains an invalid argument.", nameof(arguments));

        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in environment)
            if (string.IsNullOrEmpty(name) || name.AsSpan().ContainsAny('=', '\0') ||
                value is null || value.Contains('\0') || !variables.TryAdd(name, value))
                throw new ArgumentException("Local MCP launch contains an invalid or duplicate environment entry.", nameof(environment));

        Environment = variables.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    internal ResolvedCommandExecutable Executable { get; }
    internal ImmutableArray<string> Arguments { get; }
    internal SandboxFileIdentity WorkingDirectory { get; }
    internal FrozenDictionary<string, string> Environment { get; }

    internal static bool IsLocalExecutablePath(string path)
    {
        if (!IsLocalPath(path) ||
            !".exe".Equals(Path.GetExtension(path), StringComparison.OrdinalIgnoreCase) ||
            PersistentCommandExecutableResolver.IsDisallowedExecutable(path)) return false;

        return Path.GetFileNameWithoutExtension(path).ToUpperInvariant() is not
            ("DOTNET" or "RUNDLL32" or "REGSVR32" or "MSIEXEC" or "MSBUILD" or "INSTALLUTIL" or "CSI");
    }

    internal static bool IsLocalPath(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(path)) return false;
        var root = Path.GetPathRoot(path);
        return root is { Length: 3 } && char.IsAsciiLetter(root[0]) && root[1] == ':' &&
               new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram;
    }
}
