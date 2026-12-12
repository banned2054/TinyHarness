namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>为双工作区测试派生路径，仅在准备配置时创建两个工作区。</para>
///     <para>Derives paths for two workspaces and creates them when preparing the configuration.</para>
/// </summary>
internal abstract class OfflineWorkspacePair
{
    protected OfflineWorkspacePair(string prefix, string first, string second)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        First  = Path.Combine(root, first);
        Second = Path.Combine(root, second);
        Store  = Path.Combine(root, "sessions");
        Config = Path.Combine(root, "user.json");
    }

    public string First  { get; }
    public string Second { get; }
    public string Store  { get; }
    public string Config { get; }

    protected Task PrepareAsync(string endpoint)
    {
        Directory.CreateDirectory(First);
        Directory.CreateDirectory(Second);
        return DesktopOfflineConfig.SaveAsync(Config, Store, endpoint);
    }
}
