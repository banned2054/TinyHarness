using System.Text.Json;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;

namespace TinyHarness.Core.Services.McpClient;

/// <summary>
///     <para>
///         一次读取到的 MCP 连接设置快照：通过校验的 server 及其配置诊断，或读取失败的原因。
///         <see cref="LoadError" /> 非 null 时快照不可信，调用方必须按“没有可用连接”处理。
///     </para>
///     <para>
///         One snapshot of the MCP connection settings: validated servers with their configuration diagnostics, or the
///         reason the read failed. A non-null <see cref="LoadError" /> makes the snapshot untrusted and callers must treat
///         it as "no usable connection".
///     </para>
/// </summary>
public sealed record McpSettingsSnapshot
{
    /// <summary>
    ///     <para>读取失败的原因（只含异常类型）；null 表示读取成功。</para>
    ///     <para>The reason the read failed (exception type only); null when the read succeeded.</para>
    /// </summary>
    public string? LoadError { get; init; }

    /// <summary>
    ///     <para>读取到的设置；读取失败时为空设置。</para>
    ///     <para>The settings that were read; empty settings when the read failed.</para>
    /// </summary>
    public required McpServersSettings Settings { get; init; }

    /// <summary>
    ///     <para>没有任何 server 的空快照。</para>
    ///     <para>An empty snapshot without any server.</para>
    /// </summary>
    public static McpSettingsSnapshot Empty { get; } = new() { Settings = new McpServersSettings() };
}

/// <summary>
///     <para>
///         MCP 连接设置的当前来源。发现与每次派发前都会重新读取：用户禁用或修改连接后，旧的准备计划作废。
///         CLI 与 Desktop 组合根提供基于用户配置文件的实现。
///     </para>
///     <para>
///         The source of the current MCP connection settings. It is read again for discovery and before every dispatch:
///         once the user disables or modifies a connection, older prepared plans are void. The CLI and Desktop composition
///         roots supply the implementation backed by the user config file.
///     </para>
/// </summary>
public interface IMcpSettingsSource
{
    /// <summary>
    ///     <para>读取当前设置；实现不得缓存，也不得在失败时抛出，而应返回带 <see cref="McpSettingsSnapshot.LoadError" /> 的快照。</para>
    ///     <para>
    ///         Reads the current settings; implementations must not cache and must not throw on failure, returning a
    ///         snapshot with <see cref="McpSettingsSnapshot.LoadError" /> instead.
    ///     </para>
    /// </summary>
    Task<McpSettingsSnapshot> GetAsync(CancellationToken cancellationToken);
}

/// <summary>
///     <para>
///         从用户配置文件读取 MCP 连接设置。文件缺失视为没有 server；格式或读取错误只报告异常类型，
///         不把文件内容或异常报文带入诊断。
///     </para>
///     <para>
///         Reads MCP connection settings from the user config file. A missing file means no servers; format or read
///         errors report the exception type only and never carry file content or exception text into diagnostics.
///     </para>
/// </summary>
public sealed class UserConfigMcpSettingsSource(string filePath) : IMcpSettingsSource
{
    /// <summary>
    ///     <para>读取并绑定用户配置中的 settings.mcpServers。</para>
    ///     <para>Reads and binds settings.mcpServers from the user config.</para>
    /// </summary>
    public async Task<McpSettingsSnapshot> GetAsync(CancellationToken cancellationToken)
    {
        try
        {
            var config = await UserConfigStore.LoadAsync(filePath, cancellationToken).ConfigureAwait(false);
            return new McpSettingsSnapshot { Settings = config.Settings?.McpServers ?? new McpServersSettings() };
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException
                                      or IOException or UnauthorizedAccessException)
        {
            // 快照不可信时保持“没有可用连接”，由调用方 fail-closed；原因只留异常类型。
            return new McpSettingsSnapshot
            {
                Settings  = new McpServersSettings(),
                LoadError = $"the user config could not be read ({ex.GetType().Name})"
            };
        }
    }
}
