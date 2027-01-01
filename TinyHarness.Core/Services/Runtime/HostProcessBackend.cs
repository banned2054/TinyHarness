using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TinyHarness.Core.Models.Runtime;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime;

/// <summary>
///     <para>在宿主上执行已准备的进程计划，捕获输出并在超时或取消时回收进程树。</para>
///     <para>
///         Executes a prepared process plan on the host, captures output,
///         and reclaims the process tree on timeout or cancellation.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         启动前观察到取消时跳过启动。进程启动后取消会丢弃输出，清理使用独立宽限。
///         无法确认进程树回收时抛出 <see cref="ToolExecutionUncertainException" />，不返回已确认结果。
///     </para>
///     <para>
///         Cancellation observed before launch skips process startup. Cancellation after launch discards output,
///         and cleanup uses an independent grace period.
///         Unconfirmed process-tree reclamation throws <see cref="ToolExecutionUncertainException" />
///         instead of returning a confirmed result.
///     </para>
/// </remarks>
public sealed class HostProcessBackend : IProcessExecutionBackend
{
    private readonly IReadOnlyDictionary<string, string> _knownSecrets;

    /// <summary>
    ///     <para>构造宿主后端，并从子进程环境移除已知秘密对应的环境变量。</para>
    ///     <para>
    ///         Constructs the host backend and removes environment variables
    ///         associated with known secrets from the child environment.
    ///     </para>
    /// </summary>
    public HostProcessBackend(IReadOnlyDictionary<string, string>? knownSecrets = null) =>
        _knownSecrets = knownSecrets ?? new Dictionary<string, string>(StringComparer.Ordinal);

    public async Task<ProcessExecutionResult> ExecuteAsync(PreparedProcessExecution execution,
                                                           IProcessOutputCapture    stdoutCapture,
                                                           IProcessOutputCapture    stderrCapture,
                                                           CancellationToken        cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(execution);
        ArgumentNullException.ThrowIfNull(stdoutCapture);
        ArgumentNullException.ThrowIfNull(stderrCapture);

        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(execution.TimeoutSeconds));
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken,
                 timeoutSource.Token);
        using var        captureSource = new CancellationTokenSource();
        ProcessExecution processExecution;
        ProcessStartInfo startInfo;
        FileStream?      verifiedExecutableLock = null;
        SafeFileHandle?  verifiedDirectoryLock  = null;
        SafeFileHandle?  verifiedWorkspaceLock  = null;
        try
        {
            var binding = HostProcessDispatchLock.CurrentBinding;
            if (binding is not null && !execution.IsDirectInvocation)
            {
                const string message = "Shell-mode commands cannot run with a direct host launch binding.";
                throw new ProcessExecutionStartException(message, new InvalidDataException(message));
            }

            var resolvedExecutable = binding?.ResolvedExecutable ?? execution.ResolvedExecutable;
            var expectedExecIdentity = binding?.ExecutableIdentity ?? execution.ExecutableIdentity;
            var expectedExecSha256 = binding?.ExecutableSha256 ?? execution.ExecutableSha256;

            // 对带有冻结文件身份与哈希的宿主直接调用，启动前以 FileShare.Read 锁定并复核目标，
            // 持有句柄直到进程启动完成，封闭复核到 CreateProcess 之间的替换/原地改写窗口。
            if (execution.IsDirectInvocation                    &&
                !string.IsNullOrWhiteSpace(resolvedExecutable)   &&
                expectedExecIdentity is { } expectedIdentity     &&
                !string.IsNullOrWhiteSpace(expectedExecSha256))
            {
                if (!PersistentCommandExecutableResolver.TryOpenAndVerifyLocked(
                        resolvedExecutable, expectedIdentity, expectedExecSha256,
                        out verifiedExecutableLock, out var verifyError,
                        allowInterpreters: binding?.AllowInterpreters == true))
                {
                    var message = verifyError
                               ?? $"Executable '{resolvedExecutable}' failed launch-time verification.";
                    throw new ProcessExecutionStartException(message, new InvalidDataException(message));
                }
            }

            var verifiedWorkingDir = binding?.WorkingDirectoryFinalPath ?? execution.VerifiedWorkingDirectory;
            var expectedDirIdentity = binding?.WorkingDirectoryIdentity ?? execution.WorkingDirectoryIdentity;
            var expectedWorkspaceRoot = binding?.WorkspaceFinalPath ?? execution.VerifiedWorkspaceRoot;

            if (binding?.WorkspaceIdentity is { } workspaceIdentity)
            {
                if (!SandboxFinalPathResolver.TryOpenAndVerifyDirectoryLocked(
                        binding.WorkspaceFinalPath, workspaceIdentity, null,
                        out verifiedWorkspaceLock, out var workspaceVerifyError) ||
                    verifiedWorkspaceLock is null)
                {
                    var message = $"Workspace root '{binding.WorkspaceFinalPath}' failed launch-time identity verification.";
                    throw new ProcessExecutionStartException(message, new InvalidDataException(workspaceVerifyError ?? message));
                }
            }

            // 对带有冻结工作目录身份的宿主直接调用，启动前锁定目录句柄并复核最终路径、身份与工作区边界，
            // 持有句柄直到进程启动完成，并将验证后的最终路径传给 CreateProcess。
            if (execution.IsDirectInvocation                   &&
                !string.IsNullOrWhiteSpace(verifiedWorkingDir) &&
                expectedDirIdentity is { } dirIdentity)
            {
                if (!SandboxFinalPathResolver.TryOpenAndVerifyDirectoryLocked(
                        verifiedWorkingDir, dirIdentity, expectedWorkspaceRoot,
                        out verifiedDirectoryLock, out var dirVerifyError))
                {
                    var message = dirVerifyError
                               ?? $"Working directory '{verifiedWorkingDir}' failed launch-time verification.";
                    throw new ProcessExecutionStartException(message, new InvalidDataException(message));
                }
            }

            startInfo = BuildStartInfo(execution, binding);
            // 同步复核与参数准备期间可能收到取消，必须在真正启动前再检查调用方的令牌。
            HostProcessDispatchLock.ThrowIfCancelledBeforeStart(cancellationToken);
            processExecution = ProcessExecution.Start(startInfo, execution.RawCmdCommand);
        }
        catch (ProcessExecutionStartException)
        {
            throw;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            throw new ProcessExecutionStartException(ex.Message, ex);
        }
        finally
        {
            verifiedDirectoryLock?.Dispose();
            verifiedWorkspaceLock?.Dispose();
            verifiedExecutableLock?.Dispose();
            // 规则派发锁只持有到启动阶段结束，避免在子进程运行期间阻塞规则管理操作。
            HostProcessDispatchLock.ReleaseAfterStart();
        }

        using (processExecution)
        {
            var processTask = processExecution.Process.WaitForExitAsync(CancellationToken.None);
            // 两个 reader 尚未读取过；只消费底层字节，避免默认代码页先行转换。
            var stdoutTask = PumpAsync(processExecution.StandardOutput.BaseStream, startInfo.StandardOutputEncoding,
                                       stdoutCapture, captureSource.Token);
            var stderrTask = PumpAsync(processExecution.StandardError.BaseStream, startInfo.StandardErrorEncoding,
                                       stderrCapture, captureSource.Token);
            var allTasks    = new[] { processTask, stdoutTask, stderrTask };
            var timedOut    = false;
            try
            {
                await WaitForExecutionAsync(allTasks, linkedSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linkedSource.IsCancellationRequested)
            {
                await TerminateAndDrainAsync(processExecution, allTasks, captureSource,
                                             cancellationToken.IsCancellationRequested
                                                 ? "cancellation"
                                                 : $"the {execution.TimeoutSeconds}s timeout").ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    stdoutCapture.Discard();
                    stderrCapture.Discard();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                timedOut = true;
            }
            catch (Exception executionError) when (executionError is not OperationCanceledException)
            {
                try
                {
                    await TerminateAndDrainAsync(processExecution, allTasks, captureSource,
                                                 "an execution or output-capture failure",
                                                 executionError).ConfigureAwait(false);
                }
                catch (Exception cleanupError)
                {
                    throw new
                        ToolExecutionUncertainException($"Process execution failed ({executionError.Message}) and process-tree cleanup also failed " +
                                                        $"({cleanupError.Message}).",
                                                        new AggregateException(executionError, cleanupError));
                }

                stdoutCapture.Discard();
                stderrCapture.Discard();
                throw new
                    IOException($"Failed while executing or capturing output from '{execution.Executable}': {executionError.Message}",
                                executionError);
            }

            int? exitCode = processExecution.Process.HasExited ? processExecution.Process.ExitCode : null;
            return new ProcessExecutionResult(exitCode, timedOut, null);
        }
    }

    private ProcessStartInfo BuildStartInfo(PreparedProcessExecution execution, HostProcessLaunchBinding? binding)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName               = binding?.ResolvedExecutable ?? execution.ResolvedExecutable ?? execution.Executable,
            WorkingDirectory       = binding?.WorkingDirectoryFinalPath ?? execution.VerifiedWorkingDirectory ?? execution.WorkingDirectory,
            UseShellExecute        = false,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            CreateNoWindow         = true
        };
        if (execution.UsesUtf8Output)
        {
            WindowsJobProcess.PrepareConsoleHost(startInfo, execution.Arguments);
            startInfo.StandardOutputEncoding = Encoding.UTF8;
            startInfo.StandardErrorEncoding  = Encoding.UTF8;
        }
        else
        {
            foreach (var argument in execution.Arguments) startInfo.ArgumentList.Add(argument);
        }

        foreach (var secret in _knownSecrets) startInfo.Environment.Remove(secret.Key);

        return startInfo;
    }

    /// <summary>
    ///     <para>分块捕获一条重定向进程流，并在流结束时冲刷捕获器尾部。</para>
    ///     <para>
    ///         Captures a redirected process stream in chunks
    ///         and flushes the capture's tail at end-of-stream.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>先排空字节解码器，再以唯一的空字符块冲刷跨块脱敏尾部。</para>
    ///     <para>Flushes the byte decoder before the single empty character block that completes redaction.</para>
    /// </remarks>
    private static async Task PumpAsync(
        Stream stream, Encoding? encoding, IProcessOutputCapture capture, CancellationToken cancellationToken)
    {
        var decoder = new ProcessOutputDecoder(capture, encoding);
        var buffer  = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;

            await decoder.AppendAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        await decoder.FlushAsync(cancellationToken).ConfigureAwait(false);
        await capture.AppendAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForExecutionAsync(IEnumerable<Task> tasks, CancellationToken cancellationToken)
    {
        var pending = tasks.ToList();
        while (pending.Count != 0)
        {
            var completed = await Task.WhenAny(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            pending.Remove(completed);
            await completed.ConfigureAwait(false);
        }
    }

    private static async Task TerminateAndDrainAsync(ProcessExecution          execution,
                                                     IReadOnlyCollection<Task> tasks,
                                                     CancellationTokenSource   captureSource,
                                                     string                    reason,
                                                     Exception?                knownFailure = null)
    {
        Exception? terminationError = null;
        try
        {
            execution.Terminate();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            terminationError = ex;
        }

        var completion = Task.WhenAll(tasks);
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException) when (!completion.IsCompleted)
        {
            captureSource.Cancel();
            execution.CloseOutput();
            try
            {
                await completion.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 以随后抛出的上下文清理错误为准；Task.WhenAll 已观察所有子任务。
            }

            throw new
                ToolExecutionUncertainException($"Timed out draining process output after {reason}; the process tree was termination-requested" +
                                                (terminationError is null
                                                    ? "."
                                                    : $", but termination failed: {terminationError.Message}"),
                                                terminationError);
        }
        catch (Exception drainError)
        {
            var drainErrors = completion.Exception?.Flatten().InnerExceptions ?? [drainError];
            IReadOnlyList<Exception> unexpectedErrors = knownFailure is null
                ? drainErrors
                : drainErrors.Where(error => !ReferenceEquals(error, knownFailure)).ToArray();
            if (unexpectedErrors.Count != 0 || terminationError is not null)
            {
                var cleanupErrors = unexpectedErrors.ToList();
                if (terminationError is not null) cleanupErrors.Insert(0, terminationError);

                throw new
                    ToolExecutionUncertainException($"Process-tree cleanup encountered an additional failure after {reason}: " +
                                                    string.Join("; ", cleanupErrors.Select(error => error.Message)),
                                                    new AggregateException(cleanupErrors));
            }
        }

        if (terminationError is not null)
            throw new
                ToolExecutionUncertainException($"Failed to terminate the process tree after {reason}: {terminationError.Message}",
                                                terminationError);
    }

    private sealed class ProcessExecution : IDisposable
    {
        private readonly WindowsJobProcess.RunningProcess? _windowsProcess;
        private          bool                              _outputClosed;

        private ProcessExecution(Process process, StreamReader standardOutput, StreamReader standardError,
                                 WindowsJobProcess.RunningProcess? windowsProcess)
        {
            Process         = process;
            StandardOutput  = standardOutput;
            StandardError   = standardError;
            _windowsProcess = windowsProcess;
        }

        public Process      Process        { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError  { get; }

        public void Dispose()
        {
            CloseOutput();
            if (_windowsProcess is not null)
                _windowsProcess.Dispose();
            else
                Process.Dispose();
        }

        public static ProcessExecution Start(ProcessStartInfo startInfo, string? rawCmdCommand)
        {
            if (OperatingSystem.IsWindows())
            {
                var process = WindowsJobProcess.Start(startInfo, rawCmdCommand);
                return new ProcessExecution(process.Process, process.StandardOutput, process.StandardError,
                                            process);
            }

            if (rawCmdCommand is not null)
                throw new PlatformNotSupportedException("Raw cmd execution is available only on Windows.");

            var managedProcess = new Process { StartInfo = startInfo };
            if (managedProcess.Start())
                return new ProcessExecution(managedProcess, managedProcess.StandardOutput,
                                            managedProcess.StandardError, null);
            managedProcess.Dispose();
            throw new InvalidOperationException($"Failed to start executable '{startInfo.FileName}'.");
        }

        public void Terminate()
        {
            if (_windowsProcess is not null)
            {
                _windowsProcess.Terminate();
                return;
            }

            if (Process.HasExited)
                throw new
                    InvalidOperationException("Cannot terminate descendants after the root process has exited on this platform.");

            Process.Kill(true);
        }

        public void CloseOutput()
        {
            if (_outputClosed) return;

            _outputClosed = true;
            StandardOutput.Dispose();
            StandardError.Dispose();
        }
    }
}
