using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

/// <summary>
///     <para>
///         阶段 3 覆盖：<see cref="SandboxTargetEnvironment.BuildForSlot" /> 的七个用户目录、显式 temp 根与可信覆盖顺序；
///         受管 NuGet scratch 的键规范化（大小写与尾分隔符等价、不同路径不同 key）、默认缓存与外部可信缓存映射、
///         <c>NUGET_SCRATCH</c> 覆盖与密钥过滤、受保护 DACL 契约的篡改/缺失/过宽拒绝、ReadOnly 零写与槽位边界，
///         以及策略身份跨执行稳定且随配置变化。全部离线，不启动真实沙箱、不调用 helper。
///     </para>
///     <para>
///         Stage-3 coverage: <see cref="SandboxTargetEnvironment.BuildForSlot" />'s seven user directories, explicit temp
///         root, and trusted override order; managed NuGet scratch key normalization (case and trailing-separator
///         equivalence, distinct keys for distinct paths), default-vs-external-cache mapping, <c>NUGET_SCRATCH</c>
///         override and secret filtering, protected-DACL contract refusal on tampering/missing/over-broad grants,
///         ReadOnly zero-write and slot boundaries, and a policy identity that is stable across executions and changes
///         with configuration. Everything runs offline without a real sandbox or helper.
///     </para>
/// </summary>
[TestFixture]
public class SandboxManagedNuGetScratchTests
{
    private const string ScratchKeyRoot = "nuget-scratch";

    // ---- SandboxTargetEnvironment.BuildForSlot ----

    [Test]
    public void BuildForSlot_DerivesSevenUserDirectoriesInsideTheSlot()
    {
        using var dir  = new TestTempDir();
        var       slot = Path.Combine(dir.Root, "runtime-tmp-v2", "slots", "slot-00", "work");

        var environment = SandboxTargetEnvironment.BuildForSlot(slot, null);

        Assert.Multiple(() =>
        {
            Assert.That(environment["TEMP"], Is.EqualTo(slot));
            Assert.That(environment["TMP"], Is.EqualTo(slot));
            Assert.That(environment["USERPROFILE"], Is.EqualTo(slot));
            Assert.That(environment["HOME"], Is.EqualTo(slot));
            Assert.That(environment["DOTNET_CLI_HOME"], Is.EqualTo(slot));
            Assert.That(environment["APPDATA"], Is.EqualTo(Path.Combine(slot, "AppData", "Roaming")));
            Assert.That(environment["LOCALAPPDATA"], Is.EqualTo(Path.Combine(slot, "AppData", "Local")));
        });
        Assert.That(Directory.Exists(slot), Is.False, "BuildForSlot derives paths without creating directories");
    }

    [Test]
    public void BuildForSlot_ExplicitTempRootKeepsUserDirectoriesInTheSlot()
    {
        using var dir        = new TestTempDir();
        var       slot       = Path.Combine(dir.Root, "slot-work");
        var       explicitTmp = Path.Combine(dir.Root, "explicit-tmp");

        var environment = SandboxTargetEnvironment.BuildForSlot(slot, explicitTmp);

        Assert.Multiple(() =>
        {
            Assert.That(environment["TEMP"], Is.EqualTo(explicitTmp));
            Assert.That(environment["TMP"], Is.EqualTo(explicitTmp));
            // 显式 temp 根只接管临时目录；用户 home 与 AppData 仍收敛到槽位。
            Assert.That(environment["USERPROFILE"], Is.EqualTo(slot));
            Assert.That(environment["HOME"], Is.EqualTo(slot));
            Assert.That(environment["DOTNET_CLI_HOME"], Is.EqualTo(slot));
            Assert.That(Workspace.IsInside(slot, environment["APPDATA"]), Is.True);
            Assert.That(Workspace.IsInside(slot, environment["LOCALAPPDATA"]), Is.True);
        });
    }

    [Test]
    public void BuildForSlot_TrustedExtrasOverrideThenSecretsAreRemovedLast()
    {
        using var dir  = new TestTempDir();
        var       slot = Path.Combine(dir.Root, "slot-work");
        var extras = new Dictionary<string, string>
        {
            ["TEMP"]              = Path.Combine(dir.Root, "extra-temp"),
            ["NUGET_SCRATCH"]     = Path.Combine(dir.Root, "extra-scratch"),
            ["SYNTHETIC_SECRET"]  = "test-only"
        };

        var environment = SandboxTargetEnvironment.BuildForSlot(
            slot, null, extras, new Dictionary<string, string> { ["SYNTHETIC_SECRET"] = "test-only" });

        Assert.Multiple(() =>
        {
            Assert.That(environment["TEMP"], Is.EqualTo(extras["TEMP"]), "trusted extras override the slot default");
            Assert.That(environment["NUGET_SCRATCH"], Is.EqualTo(extras["NUGET_SCRATCH"]));
            Assert.That(environment.ContainsKey("SYNTHETIC_SECRET"), Is.False,
                        "known secrets are removed after the trusted override");
            Assert.That(environment["USERPROFILE"], Is.EqualTo(slot), "unoverridden directories stay in the slot");
        });
    }

    [Test]
    public void BuildForSlot_RejectsRelativeInputs()
    {
        TestAssert.Throws<ArgumentException>(() => SandboxTargetEnvironment.BuildForSlot("relative-slot", null));
        using var dir = new TestTempDir();
        TestAssert.Throws<ArgumentException>(() =>
                                                 SandboxTargetEnvironment.BuildForSlot(Path.Combine(dir.Root, "slot"),
                                                                                       "relative-tmp"));
    }

    [Test]
    public void BuildSlotTemplate_UsesFixedPlaceholderAndNeverLeaksConcreteSlotPaths()
    {
        using var dir = new TestTempDir();
        var       tmp = Path.Combine(dir.Root, "explicit-tmp");
        var       scratch = Path.Combine(dir.Root, "scratch-key");

        var template = SandboxTargetEnvironment.BuildSlotTemplate(tmp, scratch, toolsRoot: null);
        var other    = SandboxTargetEnvironment.BuildSlotTemplate(tmp, scratch, toolsRoot: null);

        Assert.Multiple(() =>
        {
            Assert.That(template["USERPROFILE"], Is.EqualTo("<runtime-tmp-slot>"));
            Assert.That(template["TEMP"], Is.EqualTo(tmp));
            Assert.That(template["NUGET_SCRATCH"], Is.EqualTo(scratch));
            // 模板不含任何绝对槽位路径，因此同配置两次构造逐键相同。
            Assert.That(template.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase),
                        Is.EqualTo(other.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)));
        });
    }

    // ---- 键规范化与映射 ----

    [Test]
    public void Key_NormalizesCaseAndTrailingSeparatorToTheSameKey()
    {
        var root = Path.Combine(Path.GetTempPath(), "tinyharness-nuget-cache");

        var baseline = SandboxManagedNuGetScratchLayout.Key(root);
        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchLayout.Key(root.ToUpperInvariant()), Is.EqualTo(baseline));
            Assert.That(SandboxManagedNuGetScratchLayout.Key(root.ToLowerInvariant()), Is.EqualTo(baseline));
            Assert.That(SandboxManagedNuGetScratchLayout.Key(root + Path.DirectorySeparatorChar),
                        Is.EqualTo(baseline));
            Assert.That(SandboxManagedNuGetScratchLayout.IsKey(baseline), Is.True);
            Assert.That(baseline, Has.Length.EqualTo(SandboxManagedNuGetScratchLayout.KeyLength));
        });
    }

    [Test]
    public void Key_FinalPathSeamConvergesAliasesAndFallsBackToLexical()
    {
        var root = Path.Combine(Path.GetTempPath(), "tinyharness-nuget-alias");

        var lexical = SandboxManagedNuGetScratchLayout.Key(root);
        // 接缝解析到同一最终落点（例如 junction 与 8.3 短名的别名）：映射到同一 key。
        var resolved = SandboxManagedNuGetScratchLayout.Key(root, _ => root.ToUpperInvariant());
        // 解析失败（null/空白）回退词法：与不带接缝的结果一致。
        var fallback = SandboxManagedNuGetScratchLayout.Key(root, _ => null);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.EqualTo(lexical), "an alias resolving to the same final path must share one key");
            Assert.That(fallback, Is.EqualTo(lexical), "a failed final-path resolution falls back to lexical normalization");
            Assert.That(SandboxManagedNuGetScratchLayout.Key(root, _ => Path.Combine(root, "elsewhere")),
                        Is.Not.EqualTo(lexical), "a different final path must yield a different key");
        });
    }

    [Test]
    public void Key_DistinctPathsMapToDistinctDirectories()
    {
        var first  = Path.Combine(Path.GetTempPath(), "tinyharness-cache-a");
        var second = Path.Combine(Path.GetTempPath(), "tinyharness-cache-b");

        using var home = new TestTempDir();
        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchLayout.Key(first),
                        Is.Not.EqualTo(SandboxManagedNuGetScratchLayout.Key(second)));
            Assert.That(SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, first),
                        Is.Not.EqualTo(SandboxManagedNuGetScratchLayout.KeyDirectory(home.Root, second)));
        });
    }

    [Test]
    public void KeyDirectory_LivesUnderTheManagedScratchContainer()
    {
        using var dir = new TestTempDir();
        var       key = SandboxManagedNuGetScratchLayout.Key(Path.Combine(dir.Root, "nuget-cache"));
        var       keyDirectory = SandboxManagedNuGetScratchLayout.KeyDirectory(dir.Root, Path.Combine(dir.Root,
                                                                                                     "nuget-cache"));

        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(keyDirectory),
                        Is.EqualTo(Path.Combine(dir.Root, ScratchKeyRoot)));
            Assert.That(Path.GetFileName(keyDirectory), Is.EqualTo(key));
            Assert.That(SandboxManagedNuGetScratchLayout.ContainerDirectory(dir.Root),
                        Is.EqualTo(Path.Combine(dir.Root, ScratchKeyRoot)));
        });
    }

    [Test]
    public void CapabilitySid_IsDeterministicPerKeyAndDistinctAcrossKeys()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir   = new TestTempDir();
        var       first = SandboxManagedNuGetScratchLayout.Key(Path.Combine(dir.Root, "cache-a"));
        var       second = SandboxManagedNuGetScratchLayout.Key(Path.Combine(dir.Root, "cache-b"));

        Assert.Multiple(() =>
        {
            Assert.That(SandboxManagedNuGetScratchLayout.CapabilitySid(first).Value,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.CapabilitySid(first).Value));
            Assert.That(SandboxManagedNuGetScratchLayout.CapabilitySid(first).Value,
                        Is.Not.EqualTo(SandboxManagedNuGetScratchLayout.CapabilitySid(second).Value));
            Assert.That(SandboxManagedNuGetScratchLayout.CapabilitySid(first).Value,
                        Does.Match(@"^S-1-5-21-\d+-\d+-\d+-\d+$"));
        });
    }

    // ---- Composer 接线 ----

    [Test]
    public void Compose_DefaultCacheMapsToScratchAndExternalTrustedCacheMapsElsewhere()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var external  = new TestTempDir();

        var defaultComposed = WindowsSandboxComposer.Compose(Settings(home), workspace.Root);
        var defaultCache    = Path.Combine(home.Components.SandboxHome, "nuget-cache");
        var defaultScratch  = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome, defaultCache);

        var externalComposed = WindowsSandboxComposer.Compose(Settings(home) with
            {
                ExtraEnvironment = new Dictionary<string, string> { ["NUGET_PACKAGES"] = external.Root }
            }, workspace.Root);
        var externalScratch = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome, external.Root);

        Assert.Multiple(() =>
        {
            Assert.That(defaultComposed.TargetEnvironment["NUGET_SCRATCH"], Is.EqualTo(defaultScratch));
            Assert.That(externalComposed.TargetEnvironment["NUGET_SCRATCH"], Is.EqualTo(externalScratch));
            Assert.That(defaultScratch, Is.Not.EqualTo(externalScratch));
            // 受管 scratch 是宿主资产，绝不进入 helper 的 write_roots 或有效写根。
            Assert.That(defaultComposed.Policy.EffectiveWriteRoots, Does.Not.Contain(defaultScratch));
            Assert.That(externalComposed.Policy.EffectiveWriteRoots, Does.Not.Contain(externalScratch));
            Assert.That(Directory.Exists(defaultScratch), Is.True, "composition creates the managed scratch key");
        });
    }

    /// <summary>
    ///     <para>
    ///         组合期创建的 key 目录必须与规划得到的 scratch 根同源：当缓存根是 junction 别名、最终落点与词法路径不同
    ///         时，组合期通过最终路径解析接缝创建的目录必须恰好等于 <c>Plan.NuGetScratchRoot</c>，否则执行期
    ///         <c>EnsureForExecution</c> 会因为打不开另一条 key 路径而让每条命令 fail-closed。
    ///     </para>
    ///     <para>
    ///         The key directory composition creates must come from the same source as the planned scratch root: when
    ///         the cache root is a junction alias whose final location differs from its lexical path, the directory
    ///         created through the final-path resolution seam must equal <c>Plan.NuGetScratchRoot</c> exactly;
    ///         otherwise execution-time <c>EnsureForExecution</c> cannot open the other key path and every command
    ///         fails closed.
    ///     </para>
    /// </summary>
    [Test]
    public void Compose_AliasedCacheRootCreatesExactlyThePlannedScratchRoot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var target    = new TestTempDir();
        using var linkHome  = new TestTempDir();
        var       alias     = Path.Combine(linkHome.Root, "nuget-cache-alias");
        if (!SandboxRuntimeTempSlotTestSupport.TryCreateJunction(alias, target.Root))
            Assert.Ignore("Directory junctions are unavailable on this machine.");

        // 别名与最终落点的词法形态不同：只有带接缝的派生才会收敛到同一 key。
        Assert.That(Path.GetFullPath(alias), Is.Not.EqualTo(Path.GetFullPath(target.Root)));
        var lexicalKey     = SandboxManagedNuGetScratchLayout.Key(alias);
        var resolvedBySeam = SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam?.Invoke(alias);
        Assert.That(resolvedBySeam, Is.Not.Null, "the seam must resolve an existing junction on Windows");
        Assert.That(SandboxManagedNuGetScratchLayout.Key(alias, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam),
                    Is.Not.EqualTo(lexicalKey), "the fixture must make the alias diverge from its lexical key");

        var settings = Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["NUGET_PACKAGES"] = alias }
        };
        var plan     = WindowsSandboxPolicyPlanner.Plan(settings, workspace.Root);
        var composed = WindowsSandboxComposer.Compose(settings, workspace.Root);
        var slotEnvironment = SandboxTargetEnvironment.BuildForSlot(
            Path.Combine(workspace.Root, "runtime-slot"), explicitSandboxTempRoot: null,
            extraVariables: plan.TrustedEnvironmentExtras);

        // 规划与组合各自解析别名，但两者必须落到同一个 key 目录；组合期创建的就是该目录。
        var plannedKeyRoot = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome, alias,
                                                                          SandboxManagedNuGetScratchLayout
                                                                              .FinalPathResolutionSeam);
        Assert.Multiple(() =>
        {
            Assert.That(plan.NuGetCacheRoot,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.NormalizePath(
                            alias, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)),
                        "the planned cache root passed to spawn must use the physical final path");
            Assert.That(plan.TargetEnvironment["NUGET_PACKAGES"], Is.EqualTo(plan.NuGetCacheRoot),
                        "the key source and the actual environment must use one normalized package root");
            Assert.That(composed.TargetEnvironment["NUGET_PACKAGES"], Is.EqualTo(plan.NuGetCacheRoot),
                        "composition must keep the normalized package root");
            Assert.That(slotEnvironment["NUGET_PACKAGES"], Is.EqualTo(plan.NuGetCacheRoot),
                        "the per-slot spawn environment must keep the same normalized package root");
            Assert.That(plan.NuGetScratchRoot, Is.EqualTo(plannedKeyRoot),
                        "the planner must resolve the alias through the shared seam");
            Assert.That(Path.GetFileName(plan.NuGetScratchRoot), Is.Not.EqualTo(lexicalKey),
                        "the planned key must be derived from the alias's final location");
            Assert.That(composed.TargetEnvironment["NUGET_SCRATCH"], Is.EqualTo(plan.NuGetScratchRoot),
                        "composition must consume the planned scratch root, not a second derivation");
            Assert.That(Directory.Exists(plan.NuGetScratchRoot), Is.True,
                        "composition must create exactly the planned key directory");
            Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.KeyDirectory(
                            home.Components.SandboxHome, alias)), Is.False,
                        "the lexical key directory must never be created for an aliased cache root");
        });
    }

    [Test]
    public void Plan_UsesTheLastNormalizedNugetPackagesOverrideForRootEnvironmentAndScratchKey()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var firstCache = new TestTempDir();
        using var effectiveCache = new TestTempDir();
        var extras = new Dictionary<string, string>
        {
            ["nuget_packages"] = firstCache.Root,
            ["NUGET_PACKAGES"] = effectiveCache.Root
        };

        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with { ExtraEnvironment = extras }, workspace.Root);

        Assert.Multiple(() =>
        {
            Assert.That(plan.NuGetCacheRoot,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.NormalizePath(
                            effectiveCache.Root, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)));
            Assert.That(plan.TargetEnvironment["NUGET_PACKAGES"], Is.EqualTo(plan.NuGetCacheRoot));
            Assert.That(plan.NuGetScratchRoot,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome,
                                                                                plan.NuGetCacheRoot)));
        });
    }

    [Test]
    public void Plan_NormalizesAnExplicitNugetHttpCachePathForTheTargetEnvironment()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var httpCache = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["NUGET_HTTP_CACHE_PATH"] = httpCache.Root + Path.DirectorySeparatorChar
            }
        }, workspace.Root);

        Assert.Multiple(() =>
        {
            Assert.That(plan.TargetEnvironment["NUGET_HTTP_CACHE_PATH"],
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.NormalizePath(
                            httpCache.Root, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)));
            Assert.That(plan.EffectiveHttpCacheRoot,
                        Is.EqualTo(SandboxManagedNuGetScratchLayout.NormalizePath(
                            httpCache.Root, SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)));
        });
    }

    [Test]
    public void Plan_ConvergesTwoSharedLocalAppDataAliasesToOneEffectiveHttpCache()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home       = new SandboxTestHome();
        using var workspace  = new TestTempDir();
        using var parent     = new TestTempDir();
        using var sharedData = new TestTempDir();
        using var tempRoot   = new TestTempDir();
        var aliasA = Path.Combine(parent.Root, "alias-a");
        var aliasB = Path.Combine(parent.Root, "alias-b");
        if (!SandboxRuntimeTempSlotTestSupport.TryCreateJunction(aliasA, sharedData.Root) ||
            !SandboxRuntimeTempSlotTestSupport.TryCreateJunction(aliasB, sharedData.Root))
            Assert.Ignore("Directory junctions are unavailable on this machine.");

        var first = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            SandboxTempRoot  = tempRoot.Root,
            ExtraEnvironment = new Dictionary<string, string> { ["LOCALAPPDATA"] = aliasA }
        }, workspace.Root);
        var second = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            SandboxTempRoot  = tempRoot.Root,
            ExtraEnvironment = new Dictionary<string, string> { ["LOCALAPPDATA"] = aliasB }
        }, workspace.Root);

        var expected = SandboxManagedNuGetScratchLayout.NormalizePath(
            Path.Combine(sharedData.Root, "NuGet", "v3-cache"),
            SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);
        var slotWork = Path.Combine(parent.Root, "slot-work");
        Assert.Multiple(() =>
        {
            Assert.That(first.EffectiveHttpCacheRoot, Is.EqualTo(expected));
            Assert.That(second.EffectiveHttpCacheRoot, Is.EqualTo(expected));
            Assert.That(first.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
            Assert.That(first.TrustedEnvironmentExtras["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
            Assert.That(second.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
            Assert.That(second.TrustedEnvironmentExtras["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
            // 按槽位重建时叠加可信覆盖层，别名不会把实际 spawn 值分裂成两个锁名。
            Assert.That(SandboxTargetEnvironment.BuildForSlot(slotWork, null,
                            first.TrustedEnvironmentExtras)["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
            Assert.That(SandboxTargetEnvironment.BuildForSlot(slotWork, null,
                            second.TrustedEnvironmentExtras)["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(expected));
        });
    }

    [Test]
    public void Plan_DerivesTheSharedDefaultHttpCacheWhenNoPathIsConfigured()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var localAppData = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["LOCALAPPDATA"] = localAppData.Root }
        }, workspace.Root);

        var normalized = SandboxManagedNuGetScratchLayout.NormalizePath(
            Path.Combine(localAppData.Root, "NuGet", "v3-cache"),
            SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);

        Assert.Multiple(() =>
        {
            // 共享默认值同样回写两层，保证 spawn 与绑定登记拿到同一规范路径。
            Assert.That(plan.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(normalized));
            Assert.That(plan.TrustedEnvironmentExtras["NUGET_HTTP_CACHE_PATH"], Is.EqualTo(normalized));
            Assert.That(plan.EffectiveHttpCacheRoot, Is.EqualTo(normalized));
        });
    }

    [Test]
    public void Plan_DerivesTheSharedDefaultHttpCacheWhenThePathIsBlank()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var localAppData = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["LOCALAPPDATA"] = localAppData.Root,
                ["NUGET_HTTP_CACHE_PATH"] = "  "
            }
        }, workspace.Root);

        Assert.That(plan.EffectiveHttpCacheRoot,
                    Is.EqualTo(SandboxManagedNuGetScratchLayout.NormalizePath(
                        Path.Combine(plan.TargetEnvironment["LOCALAPPDATA"], "NuGet", "v3-cache"),
                        SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam)));
    }

    [Test]
    public void Plan_DoesNotInferSharedHttpCacheFromStaticSandboxTempRoot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var tempRoot = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(
            Settings(home) with { SandboxTempRoot = tempRoot.Root }, workspace.Root);

        Assert.That(plan.EffectiveHttpCacheRoot, Is.Null);
    }

    [Test]
    public void Plan_FilteredExplicitHttpCacheFallsBackWhenLocalAppDataIsSlotLocal()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var cache = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string>
            {
                ["NUGET_HTTP_CACHE_PATH"] = cache.Root
            }
        }, workspace.Root, new Dictionary<string, string> { ["NUGET_HTTP_CACHE_PATH"] = cache.Root });

        Assert.That(plan.EffectiveHttpCacheRoot, Is.Null);
    }

    [Test]
    public void Plan_FilteredCanonicalHttpCacheFailsWhenLocalAppDataIsShared()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var localAppData = new TestTempDir();
        var canonicalHttpCache = SandboxManagedNuGetScratchLayout.NormalizePath(
            Path.Combine(localAppData.Root, "NuGet", "v3-cache"),
            SandboxManagedNuGetScratchLayout.FinalPathResolutionSeam);
        var secrets = new Dictionary<string, string> { ["NUGET_HTTP_CACHE_PATH"] = canonicalHttpCache };
        var settings = Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["LOCALAPPDATA"] = localAppData.Root }
        };

        var error = TestAssert.Throws<InvalidOperationException>(() =>
            WindowsSandboxPolicyPlanner.Plan(settings, workspace.Root, secrets));

        Assert.That(error!.Message, Does.Contain("NUGET_HTTP_CACHE_PATH").And.Contain("knownSecrets"));
    }

    [Test]
    public void Plan_NormalizesWhitespaceOnlyHttpCacheOverrideToEmptyDefault()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["NUGET_HTTP_CACHE_PATH"] = "   " }
        }, workspace.Root);

        Assert.Multiple(() =>
        {
            Assert.That(plan.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.Empty);
            Assert.That(plan.EffectiveHttpCacheRoot, Is.Null);
        });
    }

    [Test]
    public void Plan_DoesNotBindThePerSlotLocalAppDataHttpCacheDefault()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home), workspace.Root);

        Assert.Multiple(() =>
        {
            Assert.That(plan.TargetEnvironment.ContainsKey("LOCALAPPDATA"), Is.False);
            Assert.That(plan.EffectiveHttpCacheRoot, Is.Null);
        });
    }

    [Test]
    public void Plan_PreservesAnEmptyNugetHttpCachePathAsTheNugetDefault()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var plan = WindowsSandboxPolicyPlanner.Plan(Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["NUGET_HTTP_CACHE_PATH"] = "" }
        }, workspace.Root);

        Assert.Multiple(() =>
        {
            Assert.That(plan.TargetEnvironment.ContainsKey("NUGET_HTTP_CACHE_PATH"), Is.True);
            Assert.That(plan.TargetEnvironment["NUGET_HTTP_CACHE_PATH"], Is.Empty);
            Assert.That(plan.EffectiveHttpCacheRoot, Is.Null, "a per-slot LOCALAPPDATA default stays unbound");
        });
    }

    /// <summary>
    ///     <para>
    ///         组合期与规划共用同一最终路径解析接缝定义：<c>FinalPathResolutionSeam</c> 在 Windows 上可解析、非 Windows
    ///         上为 null，且 <c>EnsureForComposition</c> 在该接缝给出的 key 与规划根一致时构造出同一目录。这里用注入
    ///         的解析委托代替真实链接，验证两处使用同一份委托而不是各自推算。
    ///     </para>
    ///     <para>
    ///         Composition and planning share one final-path resolution seam definition: <c>FinalPathResolutionSeam</c>
    ///         resolves on Windows and is null elsewhere, and <c>EnsureForComposition</c> builds exactly the planned
    ///         directory once the seam yields the same key. A injected resolver stands in for a real link so the test
    ///         proves both sites use one delegate instead of independent derivations.
    ///     </para>
    /// </summary>
    [Test]
    public void Composition_UsesTheInjectedFinalPathSeamForTheSameKeyAsThePlannedRoot()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home     = new SandboxTestHome();
        using var cache    = new TestTempDir();
        using var target   = new TestTempDir();
        // 注入桩：把缓存根解析到一个固定最终落点，模拟 junction/8.3 别名的收敛语义。
        string? Resolve(string path) => target.Root;

        var plannedKeyRoot = SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome, cache.Root,
                                                                          Resolve);
        var spec = SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [],
            SandboxManagedNuGetScratchLayout.CapabilitySid(Path.GetFileName(plannedKeyRoot)));

        var created = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            home.Components.SandboxHome, cache.Root, spec, Resolve);

        Assert.Multiple(() =>
        {
            Assert.That(created.Directory, Is.EqualTo(plannedKeyRoot),
                        "the created key directory must be the key derived through the same seam");
            Assert.That(created.CapabilitySid.Value, Is.EqualTo(spec.CapabilitySid.Value));
            Assert.That(Directory.Exists(plannedKeyRoot), Is.True);
            Assert.That(Directory.Exists(SandboxManagedNuGetScratchLayout.KeyDirectory(home.Components.SandboxHome,
                                                                                       cache.Root)),
                        Is.False, "the lexical key must not be created when the seam resolves elsewhere");
        });
    }

    [Test]
    public void Compose_TrustedNugetScratchOverrideWinsAndSecretsAreFiltered()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var overrideDir = new TestTempDir();

        var composed = WindowsSandboxComposer.Compose(Settings(home) with
            {
                ExtraEnvironment = new Dictionary<string, string>
                {
                    ["NUGET_SCRATCH"]    = overrideDir.Root,
                    ["SYNTHETIC_SECRET"] = "test-only"
                }
            }, workspace.Root, new Dictionary<string, string> { ["SYNTHETIC_SECRET"] = "test-only" });

        Assert.Multiple(() =>
        {
            Assert.That(composed.TargetEnvironment["NUGET_SCRATCH"], Is.EqualTo(overrideDir.Root));
            Assert.That(composed.TargetEnvironment.ContainsKey("SYNTHETIC_SECRET"), Is.False);
        });
    }

    [Test]
    public void Compose_RejectsScratchOutsideSelectedKeyBeforeDeclaringOwnership()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home = new SandboxTestHome();
        var sandboxHome = home.Components.SandboxHome;
        var cache = Path.Combine(sandboxHome, "nuget-cache");
        var container = SandboxManagedNuGetScratchLayout.ContainerDirectory(sandboxHome);
        var owner = SandboxManagedNuGetScratchOwnership.ResolveOwnerPath(SandboxManagedNuGetScratchLayout.Key(cache));
        var settings = Settings(home) with
        {
            ExtraEnvironment = new Dictionary<string, string> { ["NUGET_SCRATCH"] = Path.Combine(container, "other") }
        };

        var error = Assert.Throws<InvalidOperationException>(() => WindowsSandboxComposer.Compose(settings, home.WorkspaceRoot));

        Assert.Multiple(() =>
        {
            Assert.That(error!.Message, Does.Contain("NUGET_SCRATCH").And.Contain("outside the selected key"));
            Assert.That(File.Exists(owner), Is.False);
            Assert.That(Directory.Exists(container), Is.False);
        });
        Assert.DoesNotThrow(() => WindowsSandboxComposer.Compose(Settings(home), home.WorkspaceRoot));
    }

    [Test]
    public void Compose_UserWriteRootInsideManagedScratchIsRefused()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       container = Path.Combine(home.Components.SandboxHome, ScratchKeyRoot);

        // 写根等于或覆盖受管 scratch：策略解析在规范化阶段即按双向互斥拒绝（ArgumentException）。
        var error = TestAssert.Throws<ArgumentException>(() =>
            WindowsSandboxComposer.Compose(Settings(home) with { AdditionalWriteRoots = [container] },
                                           workspace.Root));
        TestAssert.Contains("managed NuGet scratch root", error!.Message, StringComparison.Ordinal);
    }

    [Test]
    public void Compose_GrantScopeInsideManagedScratchIsRefused()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        var       container = Path.Combine(home.Components.SandboxHome, ScratchKeyRoot);
        var       policy    = SandboxPolicyResolver.Resolve(SandboxPolicyKind.WorkspaceWrite, workspace.Root,
                                                            new Dictionary<string, string> { ["TEMP"] = workspace.Root });

        var error = TestAssert.Throws<InvalidOperationException>(() =>
            WindowsSandboxComposer.ResolveGrantScope(policy, home.Components, null, [container], null));

        Assert.Multiple(() =>
        {
            TestAssert.Contains("grant write root", error!.Message, StringComparison.Ordinal);
            TestAssert.Contains("managed NuGet scratch container", error.Message, StringComparison.Ordinal);
        });
    }

    [Test]
    public void ProtectedManifest_CarriesManagedScratchContainer()
    {
        using var home      = new SandboxTestHome();
        var       container = Path.Combine(home.Components.SandboxHome, ScratchKeyRoot);

        var manifest = SandboxProtectedPathsStore.ComposeManifest(home.Components, null);

        Assert.That(manifest.Any(path => string.Equals(Path.GetFullPath(path), Path.GetFullPath(container),
                                                       StringComparison.OrdinalIgnoreCase)),
                    Is.True, $"manifest must protect '{container}'");
    }

    [Test]
    public void Compose_LeavesALegacyHomeTmpUntouchedAndOutOfRootsAndEnvironment()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        // 预置带历史残留的旧 home 下的 tmp 目录：组合既不得扫描它，也不得把它带进环境或写根。
        var legacyTmp = Path.Combine(home.Components.SandboxHome, "tmp");
        Directory.CreateDirectory(Path.Combine(legacyTmp, "AppData", "Local"));
        File.WriteAllText(Path.Combine(legacyTmp, "AppData", "Local", "stale.txt"), "historical");

        var composed = WindowsSandboxComposer.Compose(Settings(home), workspace.Root);

        Assert.Multiple(() =>
        {
            // 残留原样保留（不清理、不重写），且没有新增任何条目。
            Assert.That(File.ReadAllText(Path.Combine(legacyTmp, "AppData", "Local", "stale.txt")),
                        Is.EqualTo("historical"));
            Assert.That(composed.Policy.EffectiveWriteRoots, Does.Not.Contain(legacyTmp));
            Assert.That(composed.Policy.TempWriteRoots, Is.Empty);
            Assert.That(composed.Policy.EffectiveWriteRoots, Does.Not.Contain(Path.Combine(legacyTmp, "AppData")));
            foreach (var name in new[] { "TEMP", "TMP", "USERPROFILE", "HOME", "DOTNET_CLI_HOME", "APPDATA",
                                         "LOCALAPPDATA" })
                Assert.That(composed.TargetEnvironment.ContainsKey(name), Is.False,
                            $"an unconfigured temp root must not emit a static {name}");
            // 新的受管 scratch 与旧 tmp 是不同位置，二者不重叠。
            Assert.That(Workspace.IsInside(legacyTmp, composed.TargetEnvironment["NUGET_SCRATCH"]), Is.False);
        });
    }

    [Test]
    public void Compose_ExplicitSandboxTempRootKeepsTheStaticTempBoundary()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var home      = new SandboxTestHome();
        using var workspace = new TestTempDir();
        using var explicitTmp = new TestTempDir();

        var composed = WindowsSandboxComposer.Compose(Settings(home) with { SandboxTempRoot = explicitTmp.Root },
                                                      workspace.Root);

        Assert.Multiple(() =>
        {
            // 显式配置保持既有授权：静态 temp 根进入环境与有效写根，并被创建。
            Assert.That(composed.TargetEnvironment["TEMP"], Is.EqualTo(explicitTmp.Root));
            Assert.That(composed.TargetEnvironment["TMP"], Is.EqualTo(explicitTmp.Root));
            Assert.That(composed.TargetEnvironment["USERPROFILE"], Is.EqualTo(explicitTmp.Root));
            Assert.That(composed.TargetEnvironment["DOTNET_CLI_HOME"], Is.EqualTo(explicitTmp.Root));
            Assert.That(composed.Policy.TempWriteRoots, Is.EqualTo([explicitTmp.Root]));
            Assert.That(composed.Policy.EffectiveWriteRoots, Does.Contain(explicitTmp.Root));
            Assert.That(Directory.Exists(explicitTmp.Root), Is.True);
            // 默认派生的旧 home 下的 tmp 目录 仍不创建。
            Assert.That(Directory.Exists(Path.Combine(home.Components.SandboxHome, "tmp")), Is.False);
        });
    }

    // ---- 受保护 DACL 契约 ----

    [Test]
    public void Contract_AcceptsCreatedScratchAndRefusesTamperedMissingOrOverBroadDacl()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir = new TestTempDir();
        var       spec = ScratchSpec(dir.Root, "cache");
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, Path.Combine(dir.Root, "cache"), spec);

        Assert.That(Directory.Exists(scratch.Directory), Is.True);
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(scratch.Directory, spec));

        // 缺失：删除 key 目录后按路径校验必须 fail-closed 并带路径。
        Directory.Delete(scratch.Directory, false);
        var missing = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchContract.ValidateRoot(scratch.Directory, spec));
        Assert.That(missing!.Message, Does.Contain(scratch.Directory));

        // 重建后追加 Everyone 过宽写 ACE：契约拒绝。
        var recreated = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, Path.Combine(dir.Root, "cache"), spec);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(recreated.Directory, security =>
            security.AddAccessRule(new FileSystemAccessRule(
                                       everyone, FileSystemRights.Modify,
                                       InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                       PropagationFlags.None, AccessControlType.Allow)));

        var broad = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchContract.ValidateRoot(recreated.Directory, spec));
        Assert.That(broad!.Message, Does.Contain(recreated.Directory));
    }

    [Test]
    public void Contract_RefusesReadOnlyTokenWritesButAcceptsWorkspaceWriteToken()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir  = new TestTempDir();
        var       spec = ScratchSpec(dir.Root, "cache", includeAccount: true);
        // 组合期先建立完整 DACL，执行期再复核同一契约（真实链路为先组合后执行）。
        var       scratch = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, Path.Combine(dir.Root, "cache"), spec);
        // 执行期校验按本次 spawn 实际携带的 cap_sids 构造第二轮；这里用本 scratch capability SID 模拟可写令牌。
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchInitializer.EnsureForExecution(
                                      scratch.Directory, spec, [spec.CapabilitySid]));

        // WorkspaceWrite 令牌（共享组 + 账户 + capability）与 ReadOnly 令牌（仅账户）都在同一句柄上评估：
        // 前者获得 scratch 写权限，后者为零写——契约通过即证明两条令牌语义都已核对。
        Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(scratch.Directory, spec));

        // 去掉 capability SID 的写 ACE：WorkspaceWrite 令牌不再具备写权限，契约必须拒绝。
        SandboxRuntimeTempSlotTestSupport.RemoveAllowRules(scratch.Directory, spec.CapabilitySid.Value);
        var error = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchContract.ValidateRoot(scratch.Directory, spec));
        Assert.That(error!.Message, Does.Contain("required write"));
    }

    [Test]
    public void Composition_RepairsHostOnlySkeletonToPrincipalAwareContractAtExecution()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir = new TestTempDir();
        // 组合期：仅宿主专用骨架（共享组与账户集合为空）。
        var skeleton = ScratchSpec(dir.Root, "cache", includeShared: false, includeAccount: false);
        var created = SandboxManagedNuGetScratchInitializer.EnsureForComposition(
            dir.Root, Path.Combine(dir.Root, "cache"), skeleton);

        // 执行期：带共享组与账户 SID 的完整模板应在同一 key 目录上补齐并通过契约。
        var full = ScratchSpec(dir.Root, "cache", includeAccount: true);
        var repaired = SandboxManagedNuGetScratchInitializer.EnsureForExecution(
            created.Directory, full, [full.CapabilitySid]);

        Assert.Multiple(() =>
        {
            Assert.That(repaired.Directory, Is.EqualTo(created.Directory));
            Assert.That(repaired.Identity.Matches(created.Identity), Is.True);
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(repaired.Directory, full));
        });
    }

    [Test]
    public void Provisioning_RefreshesAStaleManagedGroupDaclButNeverRepairsAnArbitraryOne()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var dir = new TestTempDir();
        var       cache = Path.Combine(dir.Root, "cache");
        // 旧一代受管组（一个已不存在的共享组）建立 key 目录，模拟受管组重建前的 DACL；组合期把该代写入
        // 可信代际记录，provisioning 刷新据此证明磁盘主体属于历史代并迁移。
        var staleSpec = ScratchSpec(dir.Root, "cache", includeAccount: true, sharedSids:
                                        [new SecurityIdentifier("S-1-5-21-1-2-3-1009")]);
        var       created = SandboxManagedNuGetScratchInitializer.EnsureForComposition(dir.Root, cache, staleSpec);
        var       current = ScratchSpec(dir.Root, "cache", includeAccount: true);
        var       keyPath = SandboxManagedNuGetScratchLayout.KeyDirectory(dir.Root, cache);

        // provisioning 刷新：现有 DACL 恰是本模板的已记录旧代主体，按当前组就地重建后契约成立。
        var refreshed = SandboxManagedNuGetScratchInitializer.EnsureForProvisioning(dir.Root, keyPath, current);
        Assert.Multiple(() =>
        {
            Assert.That(refreshed.Directory, Is.EqualTo(created.Directory));
            Assert.That(refreshed.Identity.Matches(created.Identity), Is.True);
            Assert.DoesNotThrow(() => SandboxManagedNuGetScratchContract.ValidateRoot(keyPath, current));
        });

        // 任意坏 DACL（追加 Everyone 过宽写 ACE）：刷新必须 fail-closed，且不改写该 DACL。
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        SandboxRuntimeTempSlotTestSupport.Tamper(keyPath, security =>
            security.AddAccessRule(new FileSystemAccessRule(
                                       everyone, FileSystemRights.Modify,
                                       InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                                       PropagationFlags.None, AccessControlType.Allow)));

        var refused = TestAssert.Throws<SandboxManagedNuGetScratchException>(() =>
            SandboxManagedNuGetScratchInitializer.EnsureForProvisioning(dir.Root, keyPath, current));
        Assert.Multiple(() =>
        {
            Assert.That(refused!.Message, Does.Contain(keyPath));
            // 未被静默修好：宽泛主体仍在磁盘上，任何后续校验仍拒绝。
            var stillBroad = SandboxRuntimeTempSlotTestSupport.ReadAccess(keyPath).GetAccessRules(
                true, false, typeof(SecurityIdentifier));
            Assert.That(stillBroad.Cast<FileSystemAccessRule>()
                                   .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                                rule.IdentityReference.Value == everyone.Value),
                        Is.True, "a failed refresh must never rewrite the on-disk DACL");
            Assert.Throws<SandboxManagedNuGetScratchException>(() =>
                SandboxManagedNuGetScratchContract.ValidateRoot(keyPath, current));
        });
    }

    [Test]
    public void Contract_RejectsCapabilitySidNotDerivedFromTheKey()
    {
        using var dir = new TestTempDir();
        var       keyDirectory = SandboxManagedNuGetScratchLayout.KeyDirectory(
            dir.Root, Path.Combine(dir.Root, "cache"));

        // 伪造的 cap SID 与 key 的确定性派生不符：校验入口在触碰 ACL 之前拒绝。
        var spec = SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)],
            [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)],
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SlotCapabilitySid));

        TestAssert.Throws<ArgumentException>(() =>
            SandboxManagedNuGetScratchContract.ValidateRoot(keyDirectory, spec));
    }

    // ---- 身份 ----

    [Test]
    public void PolicyIdentity_IsStableAcrossExecutionsAndChangesWithScratchOrTempConfiguration()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var workspace = new TestTempDir();
        using var homeA     = new SandboxTestHome();
        using var homeB     = new SandboxTestHome();
        using var external  = new TestTempDir();
        using var tempRoot  = new TestTempDir();

        var baseline = WindowsSandboxComposer.Compose(Settings(homeA), workspace.Root).ExecutionPolicy.PolicyIdentity;
        var again    = WindowsSandboxComposer.Compose(Settings(homeA), workspace.Root).ExecutionPolicy.PolicyIdentity;
        var otherHome = WindowsSandboxComposer.Compose(Settings(homeB), workspace.Root)
                                                     .ExecutionPolicy.PolicyIdentity;
        var externalCache = WindowsSandboxComposer.Compose(Settings(homeA) with
            {
                ExtraEnvironment = new Dictionary<string, string> { ["NUGET_PACKAGES"] = external.Root }
            }, workspace.Root).ExecutionPolicy.PolicyIdentity;
        var explicitTemp = WindowsSandboxComposer.Compose(Settings(homeA) with { SandboxTempRoot = tempRoot.Root },
                                                          workspace.Root).ExecutionPolicy.PolicyIdentity;

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.EqualTo(baseline), "identical configuration yields one identity across executions");
            TestAssert.Contains("runtimeTemp=slot", baseline, StringComparison.Ordinal);
            TestAssert.Contains("policyVersion=9", baseline, StringComparison.Ordinal);
            Assert.That(otherHome, Is.Not.EqualTo(baseline), "a different home changes the scratch mapping");
            Assert.That(externalCache, Is.Not.EqualTo(baseline), "an external NUGET_PACKAGES changes the scratch mapping");
            Assert.That(explicitTemp, Is.Not.EqualTo(baseline), "an explicit temp root changes the identity");
            // 身份只绑定模板哈希，绝不包含具体槽位路径或 capability SID。
            Assert.That(baseline, Does.Not.Contain("runtime-tmp-v2"),
                        "the identity must never carry concrete slot paths");
        });
    }

    // ---- 工具 ----

    private static WindowsSandboxSettings Settings(SandboxTestHome home) => new()
    {
        Enabled              = true,
        SetupExecutablePath  = home.Components.SetupExecutablePath,
        RunnerExecutablePath = home.Components.RunnerExecutablePath,
        SandboxHome          = home.Components.SandboxHome
    };

    private static SandboxManagedNuGetScratchAclSpec ScratchSpec(
        string home, string cacheName, bool includeShared = true, bool includeAccount = true,
        IReadOnlyList<SecurityIdentifier>? sharedSids = null)
    {
        var key = SandboxManagedNuGetScratchLayout.Key(Path.Combine(home, cacheName));
        return SandboxManagedNuGetScratchAclSpec.Create(
            new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.HostUserSid()),
            [new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
            sharedSids ??
            (includeShared ? [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxSharedSid)] : []),
            includeAccount ? [new SecurityIdentifier(SandboxRuntimeTempSlotTestSupport.SandboxAccountSid)] : [],
            SandboxManagedNuGetScratchLayout.CapabilitySid(key));
    }
}
