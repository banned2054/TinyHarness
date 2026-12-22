using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Desktop.Services;

/// <summary>
///     <para>显示应用运行环境事实：版本、.NET 运行时、操作系统与架构，并生成可复制的版本信息文本。</para>
///     <para>
///         Reports application runtime facts — version, .NET runtime, operating system and architecture — and builds
///         the copyable version-information text.
///     </para>
/// </summary>
internal static class AppEnvironmentInfo
{
    /// <summary>
    ///     <para>
    ///         应用显示版本：优先 Core 程序集声明的产品版本（发布流程要求 CLI/Core 版本一致，Desktop 发布时传入同一版本）；
    ///         Desktop 程序集未声明版本时本地构建默认为 1.0.0，不能代表产品版本。
    ///     </para>
    ///     <para>
    ///         The displayed application version: the product version declared by the Core assembly first (the release
    ///         workflow requires CLI and Core versions to match and passes the same version to Desktop); the Desktop
    ///         assembly defaults to 1.0.0 in local builds and cannot represent the product version.
    ///     </para>
    /// </summary>
    internal static string DisplayVersion =>
        NormalizeVersion(typeof(TinyHarness.Core.Services.Runtime.WindowsCredentialStore).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion) ??
        NormalizeVersion(typeof(TinyHarness.Desktop.ViewModels.MainWindowViewModel).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion) ??
        "未知";

    /// <summary>
    ///     <para>当前 .NET 运行时版本与会话运行时报告一致，用于显示和复制。</para>
    ///     <para>The current .NET runtime version, matching the session runtime report, for display and copying.</para>
    /// </summary>
    internal static string DotNetRuntimeVersion => RuntimeInformation.FrameworkDescription;

    /// <summary>
    ///     <para>操作系统描述文本。</para>
    ///     <para>The operating-system description text.</para>
    /// </summary>
    internal static string OperatingSystemDescription => RuntimeInformation.OSDescription;

    /// <summary>
    ///     <para>操作系统架构。</para>
    ///     <para>The operating-system architecture.</para>
    /// </summary>
    internal static string ProcessArchitecture => RuntimeInformation.ProcessArchitecture.ToString();

    /// <summary>
    ///     <para>应用许可名称。</para>
    ///     <para>The application license name.</para>
    /// </summary>
    internal static string LicenseName => "Apache-2.0";

    /// <summary>
    ///     <para>组装关于窗口与复制按钮共用的多行版本信息。</para>
    ///     <para>Assembles the multi-line version information shared by the About window and the copy button.</para>
    /// </summary>
    internal static string BuildVersionText() => string.Join(Environment.NewLine,
    [
        "TinyHarness",
        $"版本: {DisplayVersion}",
        $".NET: {DotNetRuntimeVersion}",
        $"操作系统: {OperatingSystemDescription}",
        $"架构: {ProcessArchitecture}",
        $"许可: {LicenseName}"
    ]);

    /// <summary>
    ///     <para>去掉语义化版本中的构建元数据（+hash），只保留版本主体用于显示。</para>
    ///     <para>Removes build metadata (+hash) from the semantic version, keeping only the version body for display.</para>
    /// </summary>
    private static string? NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var value = raw.Trim();
        var plus = value.IndexOf('+');
        return plus > 0 ? value[..plus] : value;
    }
}

/// <summary>
///     <para>通过系统默认浏览器打开一个经校验的外部 HTTPS 地址；只接受固定可信目标，失败报告调用方。</para>
///     <para>
///         Opens a validated external HTTPS address in the system default browser; accepts only fixed trusted targets
///         and reports failures to the caller.
///     </para>
/// </summary>
internal static class ExternalLinkLauncher
{
    internal const string RepositoryUrl = "https://github.com/banned2054/TinyHarness";
    internal const string ReleasesUrl   = "https://github.com/banned2054/TinyHarness/releases";

    /// <summary>
    ///     <para>校验目标属于固定 GitHub 仓库的可信 HTTPS 地址后交给系统浏览器；失败抛出带原因的异常。</para>
    ///     <para>
    ///         Verifies the target is a trusted HTTPS address of the fixed GitHub repository and hands it to the system
    ///         browser; failures throw with a reason.
    ///     </para>
    /// </summary>
    internal static void Open(string url)
    {
        if (!IsTrustedRepositoryUrl(url))
            throw new InvalidOperationException("只允许打开经校验的 TinyHarness GitHub 仓库 HTTPS 地址。");
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("当前平台不支持通过系统浏览器打开链接。");

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    }

    /// <summary>
    ///     <para>只接受固定 GitHub 仓库 HTTPS 地址：scheme 必须 https、host 为 github.com、路径以仓库前缀开头且不含凭据。</para>
    ///     <para>
    ///         Accepts only fixed GitHub repository HTTPS addresses: scheme https, host github.com, path starting with
    ///         the repository prefix, and no embedded credentials.
    ///     </para>
    /// </summary>
    internal static bool IsTrustedRepositoryUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps                  &&
        string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(uri.UserInfo)                &&
        (uri.AbsolutePath.Equals("/banned2054/TinyHarness", StringComparison.OrdinalIgnoreCase) ||
         uri.AbsolutePath.StartsWith("/banned2054/TinyHarness/", StringComparison.OrdinalIgnoreCase));
}
