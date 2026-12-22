using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Models;
using TinyHarness.Desktop.Services;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>侧栏折叠状态与宽度偏好持久化：旧配置兼容、非法宽度拒绝、其他偏好保存不丢新字段。</para>
///     <para>
///         Sidebar collapse state and width preference persistence: legacy compatibility, invalid-width rejection,
///         and preserving the new fields when saving other preferences.
///     </para>
/// </summary>
[TestFixture]
public sealed class DesktopSidebarCollapseTests
{
    [Test]
    public async Task LegacyPreferencesWithoutNewFieldsLoadAsExpandedWithNoPreferredWidth()
    {
        using var directory = new TestTempDir();
        var json = JsonSerializer.Serialize(new
        {
            schema = SessionStoreSidebarPreferencesReader.CurrentSchema,
            isProjectMode = true,
            collapsedCategoryKeys = new[] { "recent" },
            stores = Array.Empty<object>()
        });
        var file = directory.WriteFile("desktop-sidebar.json", json);

        var preferences = await SidebarPreferencesStore.LoadAsync(file, CancellationToken.None);

        Assert.That(preferences.IsSidebarCollapsed, Is.False, "旧配置缺省为展开。");
        Assert.That(preferences.PreferredSidebarWidth, Is.Null, "旧配置不写入宽度偏好。");
        Assert.That(preferences.CollapsedCategoryKeys, Is.EqualTo(new[] { "recent" }));
    }

    [Test]
    public async Task CollapsedStateAndPreferredWidthRoundTripThroughStore()
    {
        using var directory = new TestTempDir();
        var file = directory.WriteFile("desktop-sidebar.json", "{}");
        var saved = new SidebarPreferences { IsSidebarCollapsed = true, PreferredSidebarWidth = 420 };

        await SidebarPreferencesStore.SaveAsync(file, saved, CancellationToken.None);
        var loaded = await SidebarPreferencesStore.LoadAsync(file, CancellationToken.None);

        Assert.That(loaded.IsSidebarCollapsed, Is.True);
        Assert.That(loaded.PreferredSidebarWidth, Is.EqualTo(420));
    }

    [Test]
    public async Task InvalidPreferredWidthIsRejectedOnLoad()
    {
        using var directory = new TestTempDir();
        var json = JsonSerializer.Serialize(new
        {
            schema = SessionStoreSidebarPreferencesReader.CurrentSchema,
            preferredSidebarWidth = -5,
            stores = Array.Empty<object>()
        });
        var file = directory.WriteFile("desktop-sidebar.json", json);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            () => SidebarPreferencesStore.LoadAsync(file, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain("preferredSidebarWidth"));
    }

    [Test]
    public async Task SavingOtherPreferencesPreservesCollapseStateAndWidth()
    {
        using var directory = new TestTempDir();
        var file = directory.WriteFile("desktop-sidebar.json", "{}");
        var saved = new SidebarPreferences
        {
            IsSidebarCollapsed = true,
            PreferredSidebarWidth = 360,
            ModelPickerStyle = ModelPickerStyleCodec.ClassicListValue
        };

        await SidebarPreferencesStore.SaveAsync(file, saved, CancellationToken.None);

        var raw = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        Assert.That((bool)raw["isSidebarCollapsed"]!, Is.True);
        Assert.That((double)raw["preferredSidebarWidth"]!, Is.EqualTo(360));
        Assert.That((string)raw["modelPickerStyle"]!, Is.EqualTo(ModelPickerStyleCodec.ClassicListValue));
    }
}
