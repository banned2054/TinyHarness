using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         离线验证槽位主体解析器的部署代判定：legacy 单组普通执行允许缺少授权组，普通组缺失或任何非“组不存在”
///         的翻译错误 fail-closed，C2 授权执行始终要求两组；marker 与凭据代际分别判定（v6 marker + v7 凭据仍要求
///         授权组），读取或 JSON 失败一律不允许降级，且单组 fallback 不进入缓存。
///     </para>
///     <para>
///         Offline validation of the slot principal resolver's deployment-generation judgement: a legacy single-group
///         ordinary execution may miss the authorization group, a missing ordinary group or any translation error
///         other than a genuinely missing group fails closed, and a C2 authorized execution always requires both
///         groups; the marker generation and the credential generation are judged separately (a v6 marker with v7
///         credentials still requires the authorization group), read or JSON failures never allow the fallback, and
///         the single-group fallback never enters the cache.
///     </para>
/// </summary>
[TestFixture]
[SupportedOSPlatform("windows")]
public class SandboxRuntimeTempSlotPrincipalsResolverTests
{
    private static readonly SecurityIdentifier UsersSid      = new("S-1-5-21-7-7-7-1101");
    private static readonly SecurityIdentifier AuthorizedSid = new("S-1-5-21-7-7-7-1102");
    private static readonly SecurityIdentifier AccountSid    = new("S-1-5-21-7-7-7-1103");

    [Test]
    public void Resolve_LegacyOrdinaryHomeWithOnlyTheOrdinaryGroup_AllowsTheSingleGroupFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        var principals = Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false);

        Assert.Multiple(() =>
        {
            Assert.That(principals.SandboxSharedSids.Select(sid => sid.Value),
                        Is.EqualTo(new[] { UsersSid.Value }),
                        "a confirmed legacy ordinary home may fall back to the ordinary group alone");
            Assert.That(principals.SandboxAccountSids.Select(sid => sid.Value),
                        Is.EqualTo(new[] { AccountSid.Value }));
        });
    }

    [Test]
    public void Resolve_MissingOrdinaryGroup_FailsClosed()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        var error = Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: false, usersPresent: false, authorizedPresent: false));

        TestAssert.Contains(SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName, error!.Message,
                            StringComparison.Ordinal);
    }

    [Test]
    public void Resolve_AuthorizedReadRequiresTheAuthorizationGroupEvenOnALegacyHome()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        var error = Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: true, usersPresent: true, authorizedPresent: false));

        TestAssert.Contains(SandboxRuntimeTempSlotPrincipalsResolver.SandboxAuthorizedUsersGroupName, error!.Message,
                            StringComparison.Ordinal);
    }

    [Test]
    public void Resolve_V7CredentialsWithALegacyMarker_RequireTheAuthorizationGroup()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, WindowsSandboxComponents.AuthorizedSetupVersion);

        // 凭据代际优先于 marker：v7 凭据说明授权账户对与授权组已 provisioning，授权组缺失必须 fail-closed。
        Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false));
    }

    [Test]
    public void Resolve_TcpLoopbackV6MarkerWithV7Credentials_RequiresTheAuthorizationGroup()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.TcpLoopbackSetupVersion);
        WriteUsers(home, WindowsSandboxComponents.AuthorizedSetupVersion);

        // TCP 环回模式合法地出现“v6 marker + v7 凭据”：不能只凭 marker 推断 legacy。
        Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false,
                          allowTcpLoopback: true));
    }

    [Test]
    public void Resolve_TcpLoopbackV6MarkerWithV5Credentials_AllowsTheSingleGroupFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.TcpLoopbackSetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        var principals = Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false,
                                 allowTcpLoopback: true);

        Assert.That(principals.SandboxSharedSids.Select(sid => sid.Value), Is.EqualTo(new[] { UsersSid.Value }));
    }

    [Test]
    public void Resolve_NonMissingTranslationError_FailsClosedEvenOnALegacyHome()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);
        var components = CreateComponents(home);

        // 只有“组确实不存在”才允许 legacy 降级；RPC/账户数据库错误必须原样上抛而不是被当成缺失。
        Assert.Throws<Win32Exception>(
            () => SandboxRuntimeTempSlotPrincipalsResolver.Resolve(
                AccountSid, components, authorizedReadRequired: false,
                name => name == SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName
                    ? UsersSid
                    : throw new Win32Exception(1722, "simulated RPC server unavailable")));
    }

    [Test]
    public void Resolve_MissingMarker_ForbidsTheSingleGroupFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        // 没有 marker，也没有授权组：legacy 代际无法被证明，禁止单组降级。
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false));
    }

    [Test]
    public void Resolve_CorruptCredentialsFile_ForbidsTheSingleGroupFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        home.WriteFile(Path.Combine(".sandbox-secrets", "sandbox_users.json"), "{not json");

        Assert.Throws<InvalidOperationException>(
            () => Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false));
    }

    [Test]
    public void Resolve_DoesNotCacheTheSingleGroupFallback_SoALaterUpgradeResolvesBothGroups()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        WriteMarker(home, WindowsSandboxComponents.SetupVersion);
        WriteUsers(home, SandboxUsersFile.RequiredVersion);

        var legacy = Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: false);
        Assert.That(legacy.SandboxSharedSids, Has.Count.EqualTo(1));

        // 同一 home 升级后再解析：单组 fallback 未被缓存，因此两组都能解析出来。
        var upgraded = Resolve(home, authorizedReadRequired: false, usersPresent: true, authorizedPresent: true);
        Assert.That(upgraded.SandboxSharedSids.Select(sid => sid.Value),
                    Is.EqualTo(new[] { UsersSid.Value, AuthorizedSid.Value }));
    }

    [Test]
    public void Resolve_BothGroupsPresent_ReturnsBothGroupsWithoutReadingGenerationFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestTempDir();
        // 不写 marker/凭据：两组都存在时根本不需要代际证据。
        var principals = Resolve(home, authorizedReadRequired: true, usersPresent: true, authorizedPresent: true);

        Assert.Multiple(() =>
        {
            Assert.That(principals.SandboxSharedSids.Select(sid => sid.Value),
                        Is.EqualTo(new[] { UsersSid.Value, AuthorizedSid.Value }));
            Assert.That(principals.SandboxAccountSids.Select(sid => sid.Value),
                        Is.EqualTo(new[] { AccountSid.Value }));
        });
    }

    private static SandboxRuntimeTempSlotPrincipals Resolve(
        TestTempDir home, bool authorizedReadRequired, bool usersPresent, bool authorizedPresent,
        bool allowTcpLoopback = false) =>
        SandboxRuntimeTempSlotPrincipalsResolver.Resolve(
            AccountSid, CreateComponents(home, allowTcpLoopback), authorizedReadRequired,
            name => name switch
            {
                SandboxRuntimeTempSlotPrincipalsResolver.SandboxUsersGroupName => usersPresent ? UsersSid : null,
                SandboxRuntimeTempSlotPrincipalsResolver.SandboxAuthorizedUsersGroupName =>
                    authorizedPresent ? AuthorizedSid : null,
                _ => throw new InvalidOperationException($"Unexpected sandbox group lookup '{name}'.")
            });

    private static WindowsSandboxComponents CreateComponents(TestTempDir home, bool allowTcpLoopback = false) =>
        new()
        {
            SandboxHome          = home.Root,
            SetupExecutablePath  = Path.Combine(home.Root, "sandbox-setup.exe"),
            RunnerExecutablePath = Path.Combine(home.Root, "sandbox-runner.exe"),
            AllowTcpLoopback     = allowTcpLoopback
        };

    private static void WriteMarker(TestTempDir home, uint version) =>
        home.WriteFile(Path.Combine(".sandbox", "setup_marker.json"),
                       JsonSerializer.Serialize(new SandboxSetupMarker { Version = version },
                                                WindowsSandboxJsonContext.Default.SandboxSetupMarker));

    private static void WriteUsers(TestTempDir home, uint version) =>
        home.WriteFile(Path.Combine(".sandbox-secrets", "sandbox_users.json"),
                       JsonSerializer.Serialize(new SandboxUsersFile
                       {
                           Version = version,
                           Offline = new SandboxUserCredential
                           {
                               Username          = "tinyharness-test-offline",
                               ProtectedPassword = "AA=="
                           },
                           Online  = new SandboxUserCredential
                           {
                               Username          = "tinyharness-test-online",
                               ProtectedPassword = "AA=="
                           }
                       }, WindowsSandboxJsonContext.Default.SandboxUsersFile));
}
