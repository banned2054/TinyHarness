using System.Collections;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Tests;

public sealed class HostProcessCancellationTests
{
    /// <summary>
    ///     <para>验证身份复核后的取消阻止真实宿主命令启动，并在返回前释放派发锁。</para>
    ///     <para>
    ///         Verifies that cancellation after identity checks skips host process launch
    ///         and releases the dispatch lock before returning.
    ///     </para>
    /// </summary>
    [Test]
    [Platform("Win")]
    public async Task ExecuteAsync_CancelledAfterLaunchVerification_SkipsProcessStartAndReleasesDispatchLock()
    {
        using var root = new TestTempDir();
        const string markerName = "started.txt";
        var source = root.WriteFile(Path.Combine("source", markerName), "started");
        var workingDirectory = root.CreateDirectory("work");
        var marker = Path.Combine(workingDirectory, markerName);
        var lockPath = Path.Combine(root.Root, "dispatch.lock");

        var executable = Path.Combine(Environment.SystemDirectory, "xcopy.exe");
        Assert.That(PersistentCommandExecutableResolver.TryResolveAbsolute(executable, out var resolved, out var error),
                    Is.True, error);
        var target = TestAssert.NotNull(resolved);
        var workspace = TestAssert.NotNull(SandboxFinalPathResolver.TryResolveDirectoryIdentity(root.Root));
        var directory = TestAssert.NotNull(SandboxFinalPathResolver.TryResolveDirectoryIdentity(workingDirectory));
        var binding = new HostProcessLaunchBinding(target.Path, target.Identity, target.Sha256,
                                                  workspace.FinalPath, directory.FinalPath, directory)
        {
            WorkspaceIdentity = workspace
        };

        var execution = new PreparedProcessExecution(target.Path, [source, ".", "/Y"], workingDirectory,
                                                     30, false, null);
        var backend = new HostProcessBackend();
        var stdout = new RecordingOutputCapture();
        var stderr = new RecordingOutputCapture();
        using var cancellation = new CancellationTokenSource();
        using var startLock = new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        using var scope = HostProcessDispatchLock.Attach(startLock, binding);
        var lockHandle = startLock.SafeFileHandle;

        // 后端完成可执行文件和目录复核后才枚举参数，在这里同步取消可避开对哈希耗时的依赖。
        var cancelledExecution = execution with
        {
            Arguments = new CallbackArguments(execution.Arguments, () =>
            {
                Assert.That(lockHandle.IsClosed, Is.False);
                cancellation.Cancel();
            })
        };
        var cancelled = await TestAssert.ThrowsAsync<OperationCanceledException>(
            () => backend.ExecuteAsync(cancelledExecution, stdout, stderr, cancellation.Token));

        Assert.That(cancelled.CancellationToken, Is.EqualTo(cancellation.Token));
        Assert.That(lockHandle.IsClosed, Is.True);
        Assert.That(File.Exists(marker), Is.False);
        // 即使进程在写标记之前就被回收，已启动的进程流也会在 EOF 时推送空块。
        Assert.That(stdout.Chunks, Is.Empty);
        Assert.That(stderr.Chunks, Is.Empty);

        using var retryLock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var retryScope = HostProcessDispatchLock.Attach(retryLock, binding);
        var result = await backend.ExecuteAsync(execution, new RecordingOutputCapture(), new RecordingOutputCapture(),
                                                CancellationToken.None);

        Assert.That(result, Is.EqualTo(new ProcessExecutionResult(0, false, null)));
        Assert.That(await File.ReadAllTextAsync(marker), Is.EqualTo("started"));
    }

    /// <summary>
    ///     <para>在启动参数被枚举时同步触发测试动作。</para>
    ///     <para>Runs a test action synchronously when launch arguments are enumerated.</para>
    /// </summary>
    private sealed class CallbackArguments(IReadOnlyList<string> arguments, Action onEnumerate) : IReadOnlyList<string>
    {
        public int Count => arguments.Count;

        public string this[int index] => arguments[index];

        public IEnumerator<string> GetEnumerator()
        {
            onEnumerate();
            return arguments.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
