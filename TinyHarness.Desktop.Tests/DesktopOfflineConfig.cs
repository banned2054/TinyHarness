using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions.Configuration;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>保存桌面离线测试共用的用户配置。</para>
///     <para>Saves the user configuration shared by offline desktop tests.</para>
/// </summary>
internal static class DesktopOfflineConfig
{
    internal static Task SaveAsync(string path, string store, string endpoint) =>
        UserConfigStore.SaveAsync(path, new UserConfig
        {
            DefaultProfile = "offline", Profiles =
            [
                new UserProfile
                {
                    Name         = "offline", Endpoint = endpoint, ApiKeyCredentialTarget = "fixture",
                    DefaultModel = "offline",
                    Models       = [new UserProfileModel { Id = "offline", ContextWindowTokens = 128_000 }]
                }
            ],
            Settings = new UserConfigSettings { SessionStoreDirectory = store }
        }, CancellationToken.None);
}
