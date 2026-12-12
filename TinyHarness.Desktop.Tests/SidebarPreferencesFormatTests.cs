using NUnit.Framework;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Desktop.Services;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

public sealed class SidebarPreferencesFormatTests
{
    [Test]
    public async Task MigrationPreservesUnknownFieldsAndNullListsWhileDesktopRequiresKnownFieldsAndRepairsNulls()
    {
        using var directory = new TestTempDir();
        var json = JsonSerializer.Serialize(new
        {
            schema = SessionStoreSidebarPreferencesReader.CurrentSchema,
            extra = true,
            stores = new[] { new { storeDirectory = directory.Root, manualSessionOrder = (string[]?)null } }
        });
        var file = directory.WriteFile("desktop-sidebar.json", json);
        var imported = await SessionStoreSidebarPreferencesReader.ReadAsync(file, directory.Root, CancellationToken.None);
        Assert.That(imported.ManualSessionOrder, Is.Empty);
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(json));

        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SidebarPreferencesStore.LoadAsync(file, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain(file).And.Contain("invalid JSON"));
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(json));

        var document = JsonNode.Parse(json)!.AsObject();
        document.Remove("extra");
        await File.WriteAllTextAsync(file, document.ToJsonString());
        var preferences = await SidebarPreferencesStore.LoadAsync(file, CancellationToken.None);
        Assert.That(preferences.Stores.Single().ManualSessionOrder, Is.Empty);
        var repaired = JsonNode.Parse(await File.ReadAllTextAsync(file));
        Assert.That(repaired!["stores"]![0]!["manualSessionOrder"]!.AsArray(), Is.Empty);
    }

    [Test]
    public async Task DesktopCountsCollapsedCategoriesAgainstTheStoreEntryBudget()
    {
        using var directory = new TestTempDir();
        var ids = Enumerable.Range(0, 10_000).Select(id => id.ToString(CultureInfo.InvariantCulture)).ToArray();
        var stores = Enumerable.Range(0, 5).Select(i => new
        {
            storeDirectory = Path.Combine(directory.Root, $"store-{i}"),
            manualSessionOrder = ids
        }).ToArray();
        var json = JsonSerializer.Serialize(new
        {
            schema = SessionStoreSidebarPreferencesReader.CurrentSchema,
            collapsedCategoryKeys = new[] { "recent" },
            stores
        });
        var file = directory.WriteFile("desktop-sidebar.json", json);
        var imported = await SessionStoreSidebarPreferencesReader.ReadAsync(file, stores[0].storeDirectory, CancellationToken.None);
        Assert.That(imported.ManualSessionOrder, Is.EqualTo(ids));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => SidebarPreferencesStore.LoadAsync(file, CancellationToken.None));
        Assert.That(error!.Message, Does.Contain(file).And.Contain("50000 total entries"));
        Assert.That(await File.ReadAllTextAsync(file), Is.EqualTo(json));
    }
}
