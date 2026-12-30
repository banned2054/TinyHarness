using TinyHarness.Core.Services.Persistence;

internal static class StartupHook
{
    public static void Initialize()
    {
        var report = Environment.GetEnvironmentVariable("TINYHARNESS_R6A_PROBE")!;
        SessionLogAccessProbe.LegacyAccessForTests.Value = path => File.AppendAllText(report, path + Environment.NewLine);
        File.WriteAllText(report, "ready");
    }
}
