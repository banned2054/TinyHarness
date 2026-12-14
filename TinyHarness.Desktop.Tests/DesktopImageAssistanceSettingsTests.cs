using NUnit.Framework;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Desktop.ViewModels;
using TinyHarness.Tests;

namespace TinyHarness.Desktop.Tests;

[TestFixture]
public sealed class DesktopImageAssistanceSettingsTests
{
    [TestCase(ImageAssistanceTiming.Auto)]
    [TestCase(ImageAssistanceTiming.OnDemand)]
    [TestCase(ImageAssistanceTiming.PreRead)]
    public async Task SettingsPersistExplicitTargetAndSurviveOtherSettingsWrites(ImageAssistanceTiming timing)
    {
        using var root = new TestTempDir();
        var path = await CreateConfigAsync(root);
        var panel = new SettingsPanelViewModel(new GeneralSettingsSectionViewModel(path),
                                               new CatalogSettingsViewModel(path, () => Task.CompletedTask));
        await panel.OpenAsync();
        Assert.That(panel.HasError, Is.False, panel.ErrorText);
        var editor = panel.ImageAssistance;
        Assert.That(editor.SelectedBackend.Value, Is.EqualTo(ImageAssistanceBackend.Disabled));
        Assert.That(editor.Models.Select(item => item.Label), Is.EqualTo(new[] { "first / vision", "second / vision" }));
        editor.SelectedBackend = editor.Backends.Single(choice => choice.Value == ImageAssistanceBackend.Model);
        Assert.That(editor.SaveCommand.CanExecute(null), Is.False);
        editor.SelectedTiming = editor.Timings.Single(choice => choice.Value == timing);
        editor.SelectedModel = editor.Models.Single(item => item.Target.Profile == "second");
        await editor.SaveCommand.ExecuteAsync();
        Assert.That(editor.SaveCommand.LastError, Is.Null, editor.Notice);

        panel.Permissions.UseCurrentModel = true;
        await panel.Permissions.WaitForAutoSaveAsync();
        var reopened = new ImageAssistanceSettingsViewModel(path);
        await reopened.LoadAsync();
        Assert.Multiple(() =>
        {
            Assert.That(reopened.SelectedTiming.Value, Is.EqualTo(timing));
            Assert.That(reopened.SelectedModel?.Target, Is.EqualTo(new ImageAssistanceModel("second", "vision")));
            Assert.That(reopened.HasNotice, Is.False);
            Assert.That(panel.Permissions.HasAutoSaveError, Is.False, panel.Permissions.Notice);
        });
        var saved = await UserConfigStore.LoadAsync(path, default);
        Assert.That(saved.Settings!.Permissions!.UseCurrentModel, Is.True);

        reopened.SelectedBackend = reopened.Backends.Single(choice => choice.Value == ImageAssistanceBackend.Disabled);
        await reopened.SaveCommand.ExecuteAsync();
        saved = await UserConfigStore.LoadAsync(path, default);
        Assert.That(saved.Settings!.Media!.Image!.Backend, Is.EqualTo(ImageAssistanceBackend.Disabled));
        Assert.That(saved.Settings.Media.Image.Model, Is.Null);
        Assert.That(saved.DefaultProfile, Is.EqualTo("first"));
    }

    [TestCase("image-v1", ImageAssistanceTiming.OnDemand)]
    [TestCase("images-v1", ImageAssistanceTiming.PreRead)]
    public async Task McpRequiresExplicitAllowedTargetAndMapping(string mapping, ImageAssistanceTiming timing)
    {
        using var root = new TestTempDir();
        var path = await CreateConfigAsync(root);
        var config = await UserConfigStore.LoadAsync(path, default);
        var active = new McpServerSettings
        {
            Id = "vision", Enabled = true, Url = "https://vision.invalid/mcp", AllowedTools = ["compare", "describe"]
        };
        var servers = new McpServersSettings
        {
            Servers = new Dictionary<string, McpServerSettings>
            {
                ["vision"] = active,
                ["off"] = active with { Id = "off", Enabled = false }
            }
        };
        await UserConfigStore.SaveAsync(path, config with { Settings = config.Settings! with { McpServers = servers } }, default);
        var editor = new ImageAssistanceSettingsViewModel(path);
        await editor.LoadAsync();
        editor.SelectedBackend = editor.Backends.Single(choice => choice.Value == ImageAssistanceBackend.Mcp);
        Assert.That(editor.Tools.Select(tool => tool.Tool), Is.EquivalentTo(new[] { "compare", "describe" }));
        Assert.That(editor.SelectedTool, Is.Null);
        editor.SelectedTool = new McpToolChoice("off", "compare");
        Assert.That(editor.SelectedTool, Is.Null);
        editor.SelectedTool = editor.Tools.Single(item => item.Tool == "describe");
        editor.SelectedMapping = "unknown";
        Assert.That(editor.SaveCommand.CanExecute(null), Is.False);
        editor.SelectedMapping = mapping;
        editor.SelectedTiming = editor.Timings.Single(choice => choice.Value == timing);
        await editor.SaveCommand.ExecuteAsync();
        Assert.That(editor.SaveCommand.LastError, Is.Null, editor.Notice);
        var saved = await UserConfigStore.LoadAsync(path, default);
        Assert.That(saved.Settings!.Media!.Image!.Mcp, Is.EqualTo(new ImageAssistanceMcp("vision", "describe", mapping)));
        Assert.That(saved.Settings.McpServers!.Servers.Count, Is.EqualTo(2));
        await editor.LoadAsync();
        Assert.That(editor.SelectedTiming.Value, Is.EqualTo(timing));
        Assert.That(editor.SelectedTool, Is.EqualTo(new McpToolChoice("vision", "describe")));
        Assert.That(editor.SelectedMapping, Is.EqualTo(mapping));
        editor.AcceptBaseline(saved with { Settings = saved.Settings with { McpServers = null } });
        Assert.That(editor.SelectedTool, Is.Null);
        Assert.That(editor.Notice, Does.Contain("vision / describe"));
        Assert.That(editor.SaveCommand.CanExecute(null), Is.False);
    }

    [TestCase("unsupported")]
    [TestCase("renamed")]
    [TestCase("missing-endpoint")]
    public async Task MissingOrUnqualifiedTargetKeepsItsIdentityUntilExplicitReplacement(string change)
    {
        using var root = new TestTempDir();
        var path = await CreateConfigAsync(root);
        var original = await UserConfigStore.LoadAsync(path, default);
        var settings = original.Settings! with
        {
            Media = new MediaSettings
            {
                Image = new ImageAssistanceSettings
                {
                    Backend = ImageAssistanceBackend.Model,
                    Model = new ImageAssistanceModel("second", "vision")
                }
            }
        };
        var configured = original with { Settings = settings };
        await UserConfigStore.SaveAsync(path, configured, default);
        var editor = new ImageAssistanceSettingsViewModel(path);
        await editor.LoadAsync();
        var stillPresent = configured.Profiles.Single(item => item.Name == "first");
        var second = configured.Profiles.Single(item => item.Name == "second");
        var changed = configured with
        {
            Profiles = [stillPresent, change switch
            {
                "renamed" => second with { Name = "renamed" },
                "missing-endpoint" => second with { Endpoint = "" },
                _ => second with { Models = [new UserProfileModel { Id = "vision", ContextWindowTokens = 64000 }] }
            }]
        };
        await UserConfigStore.SaveAsync(path, changed, default);
        editor.AcceptBaseline(changed);
        Assert.That(editor.SelectedModel, Is.Null);
        Assert.That(editor.Notice, Does.Contain("second / vision"));
        if (change == "missing-endpoint") Assert.That(editor.Notice, Does.Contain("尚未配置 Endpoint"));
        Assert.That(editor.Models.Select(item => item.Target.Profile), Does.Not.Contain("second"));
        Assert.That(editor.SaveCommand.CanExecute(null), Is.False);
        await editor.LoadAsync();
        Assert.That(editor.SelectedModel, Is.Null);
        Assert.That(editor.Notice, Does.Contain("second / vision"));
        Assert.That((await UserConfigStore.LoadAsync(path, default)).Settings!.Media!.Image!.Model,
                    Is.EqualTo(new ImageAssistanceModel("second", "vision")));

        editor.SelectedModel = editor.Models.Single(item => item.Target.Profile == "first");
        await editor.SaveCommand.ExecuteAsync();
        Assert.That(editor.HasNotice, Is.False, editor.Notice);
        Assert.That((await UserConfigStore.LoadAsync(path, default)).Settings!.Media!.Image!.Model,
                    Is.EqualTo(new ImageAssistanceModel("first", "vision")));
    }

    [TestCase("""{"image":{"backend":"unrecognized"}}""")]
    [TestCase("true")]
    public async Task InvalidMediaRemainsVisibleUntilExplicitSaveRepairsIt(string mediaJson)
    {
        using var root = new TestTempDir();
        var path = await CreateConfigAsync(root);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        json["settings"]!["media"] = JsonNode.Parse(mediaJson);
        var invalid = json.ToJsonString();
        await File.WriteAllTextAsync(path, invalid);

        var editor = new ImageAssistanceSettingsViewModel(path);
        await editor.LoadAsync();
        Assert.That(editor.UsesVisionModel, Is.False);
        Assert.That(editor.HasNotice, Is.True);
        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(invalid));
        await editor.SaveCommand.ExecuteAsync();
        Assert.That(editor.HasNotice, Is.False, editor.Notice);
        var saved = await UserConfigStore.LoadAsync(path, default);
        Assert.That(saved.Settings!.Media!.Image!.ConfigurationError, Is.Null);
        Assert.That(saved.Settings.Media.Image.Backend, Is.EqualTo(ImageAssistanceBackend.Disabled));
    }

    private static async Task<string> CreateConfigAsync(TestTempDir root)
    {
        var path = Path.Combine(root.Root, "config.json");
        var vision = new UserProfileModel { Id = "vision", SupportsImageInput = true, ContextWindowTokens = 64000 };
        await UserConfigStore.SaveAsync(path, new UserConfig
        {
            DefaultProfile = "first",
            Profiles =
            [
                new UserProfile
                {
                    Name = "first", Endpoint = "https://first.invalid/v1", DefaultModel = "text",
                    Models = [new UserProfileModel { Id = "text", ContextWindowTokens = 64000 }, vision]
                },
                new UserProfile
                {
                    Name = "second", Endpoint = "https://second.invalid/v1", DefaultModel = "vision", Models = [vision]
                }
            ],
            Settings = new UserConfigSettings
            {
                Permissions = new PermissionSettings
                {
                    UseCurrentModel = false, ReviewerProfile = "first", ReviewerModel = "text"
                }
            }
        }, default);
        return path;
    }
}
