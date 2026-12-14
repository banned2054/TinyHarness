namespace TinyHarness.Core.Models.Configuration;

/// <summary>
///     <para>用户级媒体辅助设置。</para>
///     <para>User-level settings for media assistance.</para>
/// </summary>
public sealed record MediaSettings
{
    public ImageAssistanceSettings? Image { get; init; }
    internal string? RejectedJson { get; init; }
}

/// <summary>
///     <para>图片辅助读取所选后端，缺省关闭。</para>
///     <para>Selected backend for image assistance, disabled by default.</para>
/// </summary>
public enum ImageAssistanceBackend
{
    Disabled,
    Model,
    Mcp
}

/// <summary>
///     <para>辅助模型读取图片的时机。</para>
///     <para>When the auxiliary model observes images.</para>
/// </summary>
public enum ImageAssistanceTiming
{
    Auto,
    OnDemand,
    PreRead
}

/// <summary>
///     <para>按可信目录的供应商和模型 ID 引用视觉模型。</para>
///     <para>References the vision model by provider and model ID in the trusted catalog.</para>
/// </summary>
public sealed record ImageAssistanceModel(string Profile, string Id);

/// <summary>
///     <para>引用已配置的 MCP 服务、原始工具名和图片映射。</para>
///     <para>References a configured MCP server, original tool name and image mapping.</para>
/// </summary>
public sealed record ImageAssistanceMcp(string ServerId, string Tool, string Mapping);

/// <summary>
///     <para>图片辅助读取设置及读取时发现的配置错误。</para>
///     <para>Image assistance settings and any error found while reading them.</para>
/// </summary>
public sealed record ImageAssistanceSettings
{
    public ImageAssistanceBackend Backend { get; init; }
    public ImageAssistanceTiming Timing { get; init; }
    public ImageAssistanceModel? Model { get; init; }
    public ImageAssistanceMcp? Mcp { get; init; }
    public string? ConfigurationError { get; internal init; }
    internal string? RejectedJson { get; init; }
}
