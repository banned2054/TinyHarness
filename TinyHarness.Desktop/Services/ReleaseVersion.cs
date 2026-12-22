using System.Globalization;
using System.Text.RegularExpressions;

namespace TinyHarness.Desktop.Services;

/// <summary>
///     <para>
///         语义化版本（SemVer 2.0）解析与比较：支持可选 v 前缀、预发布标识与构建元数据；
///         构建元数据不参与优先级比较。
///     </para>
///     <para>
///         Semantic version (SemVer 2.0) parsing and comparison: supports an optional v prefix, prerelease identifiers,
///         and build metadata; build metadata never affects precedence.
///     </para>
/// </summary>
public sealed partial record ReleaseVersion : IComparable<ReleaseVersion>
{
    private ReleaseVersion(int major, int minor, int patch, string? prerelease, string? buildMetadata)
    {
        Major         = major;
        Minor         = minor;
        Patch         = patch;
        Prerelease    = prerelease;
        BuildMetadata = buildMetadata;
    }

    internal int     Major         { get; }
    internal int     Minor         { get; }
    internal int     Patch         { get; }
    internal string? Prerelease    { get; }
    internal string? BuildMetadata { get; }

    /// <summary>
    ///     <para>是否为预发布版本（存在预发布标识）。</para>
    ///     <para>Whether this is a prerelease version (prerelease identifiers are present).</para>
    /// </summary>
    internal bool IsPrerelease => Prerelease is not null;

    /// <summary>
    ///     <para>解析版本字符串；非法格式返回 null，不抛异常。</para>
    ///     <para>Parses a version string; invalid input returns null without throwing.</para>
    /// </summary>
    internal static ReleaseVersion? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = VersionPattern().Match(text.Trim());
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
            return null;

        var prerelease = match.Groups["prerelease"].Success ? match.Groups["prerelease"].Value : null;
        if (prerelease is not null && !IsValidPrerelease(prerelease)) return null;

        var build = match.Groups["build"].Success ? match.Groups["build"].Value : null;
        if (build is not null && build.Length == 0) return null;

        return new ReleaseVersion(major, minor, patch, prerelease, build);
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;
        var core = Major.CompareTo(other.Major);
        if (core != 0) return core;
        core = Minor.CompareTo(other.Minor);
        if (core != 0) return core;
        core = Patch.CompareTo(other.Patch);
        if (core != 0) return core;
        if (!IsPrerelease && !other.IsPrerelease) return 0;
        if (!IsPrerelease) return 1;
        if (!other.IsPrerelease) return -1;

        var left  = Prerelease!.Split('.');
        var right = other.Prerelease!.Split('.');
        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var comparison = CompareIdentifier(left[i], right[i]);
            if (comparison != 0) return comparison;
        }

        return left.Length.CompareTo(right.Length);
    }

    /// <summary>
    ///     <para>返回规范版本文本（保留预发布标识，忽略 v 前缀与构建元数据）。</para>
    ///     <para>Returns the canonical version text (keeps prerelease identifiers; omits any v prefix and build metadata).</para>
    /// </summary>
    public override string ToString() =>
        Prerelease is null
            ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}")
            : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{Prerelease}");

    private static int CompareIdentifier(string left, string right)
    {
        var leftNumeric  = IsNumericIdentifier(left);
        var rightNumeric = IsNumericIdentifier(right);
        if (leftNumeric && rightNumeric)
        {
            // 超长数字标识按长度与字典序比较，避免溢出；SemVer 不允许前导零。
            return left.Length != right.Length
                ? left.Length.CompareTo(right.Length)
                : string.CompareOrdinal(left, right);
        }

        if (leftNumeric) return -1;
        if (rightNumeric) return 1;
        return string.CompareOrdinal(left, right);
    }

    private static bool IsNumericIdentifier(string identifier) =>
        identifier.Length > 0 && identifier.All(char.IsAsciiDigit);

    private static bool IsValidPrerelease(string prerelease)
    {
        foreach (var identifier in prerelease.Split('.'))
        {
            if (identifier.Length == 0) return false;
            if (!identifier.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) return false;
            // 纯数字标识不允许前导零（"0" 本身允许）。
            if (IsNumericIdentifier(identifier) && identifier.Length > 1 && identifier[0] == '0') return false;
        }

        return true;
    }

    [GeneratedRegex(@"^[vV]?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-(?<prerelease>[0-9A-Za-z.-]+))?(?:\+(?<build>[0-9A-Za-z.-]+))?$",
                    RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
