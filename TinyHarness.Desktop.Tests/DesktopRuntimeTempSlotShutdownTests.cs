using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.ChatCompletions.Configuration;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Desktop;
using TinyHarness.Desktop.Runtime;
using TinyHarness.Desktop.ViewModels;

namespace TinyHarness.Desktop.Tests;

/// <summary>
///     <para>
///         验证桌面宿主正常关闭时的全局槽位交接：只在窗口释放、全部会话与模型客户端收尾之后执行一次；关闭或移除
///         单个会话不触发；桌面发布产物包含可启动的接续进程入口。
///     </para>
///     <para>
///         Validates the global slot hand-off on a normal desktop shutdown: it runs exactly once when the window is
///         disposed, after every session and model client has been released; closing or removing a single session never
///         triggers it; and the desktop publish shape contains a launchable continuation entry.
///     </para>
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DesktopRuntimeTempSlotShutdownTests
{
    private const string ReaperCommandName = "--internal-runtime-tmp-slot-reaper";

    [Test]
    public async Task WindowShutdown_RunsOneGlobalHandoffAfterTheSessionHostIsDisposed()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = await Fixture.CreateAsync();
        var       model   = new TrackingModel();
        fixture.ClientFactory = (_, _) => model;
        var window = fixture.Window();
        try
        {
            var page = window.SelectedSession!;
            page.Draft = "establish a runtime";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(page.HasOpenRuntime, Is.True, "precondition: the session runtime is open");

            var calls                  = 0;
            var modelDisposedAtHandoff = false;
            window.RuntimeTempSlotShutdownHandoffOverride = _ =>
            {
                Interlocked.Increment(ref calls);
                modelDisposedAtHandoff = model.Disposed;
                return Task.FromResult(0);
            };

            await window.DisposeAsync();
            await window.DisposeAsync();

            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(1), "two DisposeAsync calls must run the global handoff exactly once");
                Assert.That(model.Disposed, Is.True, "the session host must release its model client during shutdown");
                Assert.That(modelDisposedAtHandoff, Is.True,
                            "the global handoff must run only after the session host and model are disposed");
            });

            // 关闭后的提交必须被拒绝，不能悄悄重新打开宿主。
            page.Draft = "after shutdown";
            await Assert.ThrowsAsync<ObjectDisposedException>(() => page.SendAsync());
        }
        finally
        {
            await window.DisposeAsync();
        }
    }

    [Test]
    public async Task ClosingOneSessionDoesNotRunTheGlobalHandoffButWindowShutdownDoes()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = await Fixture.CreateAsync();
        fixture.ClientFactory = (_, _) => new TrackingModel();
        var window = fixture.Window();
        try
        {
            var page = window.SelectedSession!;
            page.Draft = "first turn";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(page.HasOpenRuntime, Is.True, "precondition: the session runtime is open");

            var calls = 0;
            window.RuntimeTempSlotShutdownHandoffOverride = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(0);
            };

            // 单个会话关闭/移除路径必须保持原样：不触发全局交接。
            await page.ReleaseRuntimeForDeletionAsync();
            Assert.Multiple(() =>
            {
                Assert.That(page.HasOpenRuntime, Is.False, "the single session runtime must be released");
                Assert.That(calls, Is.Zero, "closing one session must not run the global shutdown handoff");
            });

            await window.DisposeAsync();
            Assert.That(calls, Is.EqualTo(1), "window disposal must run the global handoff once");
        }
        finally
        {
            await window.DisposeAsync();
        }
    }

    [Test]
    public async Task ShutdownHandoffWithFailedCountsRecordsDiagnosticWithoutChangingOutcome()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = await Fixture.CreateAsync();
        var       model   = new TrackingModel();
        fixture.ClientFactory = (_, _) => model;
        var window = fixture.Window();
#if DEBUG
        var phases           = new ConcurrentQueue<string>();
        var previousObserver = DesktopLifecycleDiagnostics.RecordObserver;
        DesktopLifecycleDiagnostics.RecordObserver = (phase, _, _) => phases.Enqueue(phase);
#endif
        try
        {
            var page = window.SelectedSession!;
            page.Draft = "establish a runtime";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(page.HasOpenRuntime, Is.True, "precondition: the session runtime is open");

            var calls = 0;
            window.RuntimeTempSlotShutdownHandoffOverride = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(3);
            };

            await Assert.DoesNotThrowAsync(async () => await window.DisposeAsync());
            await window.DisposeAsync();

            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(1), "repeated disposal must not repeat the shutdown handoff");
                Assert.That(model.Disposed, Is.True, "a failed handoff count must not block session host disposal");
                Assert.That(page.Completion.IsCompleted, Is.True, "a failed handoff count must not block page completion");
            });

            // 关闭后的提交必须被拒绝；草稿非空才会真正触及已释放的会话通道。
            page.Draft = "after shutdown";
            await Assert.ThrowsAsync<ObjectDisposedException>(() => page.SendAsync());
#if DEBUG
            var records = phases.ToArray();
            Assert.That(records.Count(phase => phase == "runtime-temp-slot-handoff-counts-failed"), Is.EqualTo(1),
                        "failed entries must be recorded once in the fixed diagnostic phase");
            Assert.That(records, Does.Not.Contain("runtime-temp-slot-handoff-failed"),
                        "a failed count is not an exception and must not use the exception phase");
#endif
        }
        finally
        {
#if DEBUG
            DesktopLifecycleDiagnostics.RecordObserver = previousObserver;
#endif
            await window.DisposeAsync();
        }
    }

    [Test]
    public async Task ShutdownHandoffWithoutFailedCountsOmitsDiagnosticPhase()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = await Fixture.CreateAsync();
        var       model   = new TrackingModel();
        fixture.ClientFactory = (_, _) => model;
        var window = fixture.Window();
#if DEBUG
        var phases           = new ConcurrentQueue<string>();
        var previousObserver = DesktopLifecycleDiagnostics.RecordObserver;
        DesktopLifecycleDiagnostics.RecordObserver = (phase, _, _) => phases.Enqueue(phase);
#endif
        try
        {
            var page = window.SelectedSession!;
            page.Draft = "establish a runtime";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(page.HasOpenRuntime, Is.True, "precondition: the session runtime is open");

            var calls = 0;
            window.RuntimeTempSlotShutdownHandoffOverride = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(0);
            };

            await Assert.DoesNotThrowAsync(async () => await window.DisposeAsync());
            await window.DisposeAsync();

            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(1), "repeated disposal must not repeat the shutdown handoff");
                Assert.That(model.Disposed, Is.True, "a successful handoff must not block session host disposal");
                Assert.That(page.Completion.IsCompleted, Is.True, "a successful handoff must not block page completion");
            });

            // 关闭后的提交必须被拒绝；草稿非空才会真正触及已释放的会话通道。
            page.Draft = "after shutdown";
            await Assert.ThrowsAsync<ObjectDisposedException>(() => page.SendAsync());
#if DEBUG
            Assert.That(phases.ToArray(), Does.Not.Contain("runtime-temp-slot-handoff-counts-failed"),
                        "a zero failed count must not record the failed-count diagnostic phase");
#endif
        }
        finally
        {
#if DEBUG
            DesktopLifecycleDiagnostics.RecordObserver = previousObserver;
#endif
            await window.DisposeAsync();
        }
    }

    [Test]
    public async Task ShutdownHandoffThatThrowsRecordsDiagnosticWithoutLeakingOrBlocking()
    {
        if (!OperatingSystem.IsWindows()) return;

        using var fixture = await Fixture.CreateAsync();
        var       model   = new TrackingModel();
        fixture.ClientFactory = (_, _) => model;
        var window = fixture.Window();
#if DEBUG
        var records          = new ConcurrentQueue<(string Phase, Exception? Exception)>();
        var previousObserver = DesktopLifecycleDiagnostics.RecordObserver;
        DesktopLifecycleDiagnostics.RecordObserver = (phase, exception, _) =>
            records.Enqueue((phase, exception));
#endif
        try
        {
            var page = window.SelectedSession!;
            page.Draft = "establish a runtime";
            await page.SendAsync();
            await page.Completion.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(page.HasOpenRuntime, Is.True, "precondition: the session runtime is open");

            var failure = new InvalidOperationException("injected shutdown hand-off failure");
            window.RuntimeTempSlotShutdownHandoffOverride = _ => Task.FromException<int>(failure);

            await Assert.DoesNotThrowAsync(async () => await window.DisposeAsync());
            await window.DisposeAsync();

            Assert.Multiple(() =>
            {
                Assert.That(model.Disposed, Is.True, "a throwing handoff must not block session host disposal");
                Assert.That(page.Completion.IsCompleted, Is.True, "a throwing handoff must not block page completion");
            });

            // 关闭后的提交必须被拒绝；草稿非空才会真正触及已释放的会话通道。
            page.Draft = "after shutdown";
            await Assert.ThrowsAsync<ObjectDisposedException>(() => page.SendAsync());
#if DEBUG
            var snapshot = records.ToArray();
            Assert.That(snapshot.Count(record => record.Phase == "runtime-temp-slot-handoff-failed"), Is.EqualTo(1),
                        "the exception phase must be recorded exactly once even across repeated disposal");
            Assert.That(snapshot.Single(record => record.Phase == "runtime-temp-slot-handoff-failed").Exception,
                        Is.SameAs(failure),
                        "the injected exception instance must be passed to the diagnostic observer");
            Assert.That(snapshot.Select(record => record.Phase),
                        Does.Not.Contain("runtime-temp-slot-handoff-counts-failed"),
                        "a throwing handoff must not record the failed-count diagnostic phase");
#endif
        }
        finally
        {
            window.RuntimeTempSlotShutdownHandoffOverride = null;
#if DEBUG
            DesktopLifecycleDiagnostics.RecordObserver = previousObserver;
#endif
            await window.DisposeAsync();
        }
    }

    [Test]
    public async Task DesktopArtifact_ReaperCommandExitsWithUsageCodeWithoutStartingTheGui()
    {
        if (!OperatingSystem.IsWindows()) return;

        var desktopDll = LocateDesktopDll();
        var startInfo = new ProcessStartInfo("dotnet")
        {
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardInput  = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true
        };
        startInfo.ArgumentList.Add("exec");
        startInfo.ArgumentList.Add(desktopDll);
        startInfo.ArgumentList.Add(ReaperCommandName);
        using var process = Process.Start(startInfo) ??
                            throw new InvalidOperationException(
                                $"Failed to start the Desktop artifact at '{desktopDll}'.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            TryKill(process);
            Assert.Fail("the Desktop artifact did not exit within 10 s; the reaper command must not start a GUI or " +
                        "an Avalonia message loop");
        }

        var errorText = await stderr;
        await stdout;
        Assert.Multiple(() =>
        {
            Assert.That(process.ExitCode, Is.EqualTo(2),
                        "the reaper command without hand-off arguments must return the usage exit code; stderr: " +
                        errorText);
            Assert.That(errorText, Does.Contain("requires the arguments"),
                        "the Desktop artifact must run the production reaper instead of starting the GUI");
        });
    }

    private static string LocateDesktopDll()
    {
        var testOutputDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration       = testOutputDirectory.Parent?.Name;
        var targetFramework     = testOutputDirectory.Name;
        var repositoryRoot      = testOutputDirectory.Parent?.Parent?.Parent?.Parent?.FullName;
        Assert.That(configuration, Is.Not.Null.And.Not.Empty,
                    $"The test configuration could not be inferred from '{AppContext.BaseDirectory}'.");
        Assert.That(targetFramework, Is.Not.Null.And.Not.Empty,
                    $"The test target framework could not be inferred from '{AppContext.BaseDirectory}'.");
        Assert.That(repositoryRoot, Is.Not.Null.And.Not.Empty,
                    $"The repository root could not be inferred from '{AppContext.BaseDirectory}'.");

        var candidate = Path.Combine(repositoryRoot!, "TinyHarness.Desktop", "bin", configuration!, targetFramework!,
                                     "TinyHarness.Desktop.dll");
        Assert.That(File.Exists(candidate), Is.True,
                    $"The Desktop output for {configuration}/{targetFramework} was not found at '{candidate}'; build " +
                    "TinyHarness.Desktop with the same configuration and target framework before running this test.");
        return candidate;
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                      or NotSupportedException)
        {
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), "tinyharness-desktop-slot-handoff-" + Guid.NewGuid().ToString("N"));

        private Fixture()
        {
            Workspace = Path.Combine(_root, "workspace");
            Store     = Path.Combine(_root, "sessions");
            Config    = Path.Combine(_root, "user.json");
            Directory.CreateDirectory(Workspace);
            Directory.CreateDirectory(Store);
        }

        public string Workspace { get; }
        public string Store     { get; }
        public string Config    { get; }

        public Func<TinyHarnessConfig, string, IChatCompletionClient>? ClientFactory { get; set; }

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            await UserConfigStore.SaveAsync(fixture.Config, new UserConfig
            {
                DefaultProfile = "offline",
                Profiles =
                [
                    new UserProfile
                    {
                        Name         = "offline", Endpoint = "https://offline.invalid/v1",
                        ApiKeyCredentialTarget = "fixture", DefaultModel = "offline",
                        Models       = [new UserProfileModel { Id = "offline", ContextWindowTokens = 128_000 }]
                    }
                ],
                Settings = new UserConfigSettings { SessionStoreDirectory = fixture.Store }
            }, CancellationToken.None);
            return fixture;
        }

        public MainWindowViewModel Window() => new(
            new DesktopSessionFactory(ClientFactory ?? ((_, _) => new TrackingModel()), new Credentials(), Config),
            Config, action =>
            {
                action();
                return ValueTask.CompletedTask;
            });

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 临时测试数据清理失败不掩盖测试结果。
            }
        }
    }

    private sealed class Credentials : ICredentialStore
    {
        public bool    IsSupported                              => true;
        public string? Read(string   targetName)                => "offline-test-key";
        public void    Save(string   targetName, string secret) => throw new NotSupportedException();
        public bool    Delete(string targetName)                => throw new NotSupportedException();
    }

    private sealed class TrackingModel : IChatCompletionClient, IDisposable
    {
        public bool Disposed { get; private set; }

        public async IAsyncEnumerable<ChatStreamEvent> CompleteAsync(
            ChatCompletionRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new ChatStreamEvent
                { Kind = ChatStreamEventKind.ContentDelta, ContentDelta = "offline answer" };
            await Task.Yield();
            yield return new ChatStreamEvent { Kind = ChatStreamEventKind.End, FinishReason = "stop" };
        }

        public void Dispose() => Disposed = true;
    }
}