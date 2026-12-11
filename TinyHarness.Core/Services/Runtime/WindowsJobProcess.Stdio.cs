using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.Core.Services.Runtime;

internal static partial class WindowsJobProcess
{
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int  HandleListAttribute        = 0x00020002;
    private const int  JobListAttribute           = 0x0002000D;

    /// <summary>
    ///     <para>复核冻结目标，以三个专用管道和关闭即终止的 Job 直接启动程序。</para>
    ///     <para>Revalidates the frozen targets and launches directly with three private pipes and a kill-on-close Job.</para>
    /// </summary>
    internal static async Task<StdioProcess> StartStdioAsync(
        ResolvedCommandExecutable executable, IReadOnlyList<string> arguments, SandboxFileIdentity workingDirectory,
        IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken,
        Action<int>? onSuspended = null, Action<Action>? commitResume = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local MCP process ownership requires Windows.");
        cancellationToken.ThrowIfCancellationRequested();

        using var stdin = await StdioPipe.CreateAsync(PipeDirection.Out, cancellationToken).ConfigureAwait(false);
        using var stdout = await StdioPipe.CreateAsync(PipeDirection.In, cancellationToken).ConfigureAwait(false);
        using var stderr = await StdioPipe.CreateAsync(PipeDirection.In, cancellationToken).ConfigureAwait(false);
        var jobHandle = CreateJobObjectW(IntPtr.Zero, null);
        SandboxProcessTreeJob? job = null;
        StdioProcess? child = null;
        var transferred = false;
        try
        {
            ThrowIfInvalid(jobHandle, "create the local MCP process Job Object");
            var limits = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation { LimitFlags = JobObjectLimitKillOnClose }
            };
            if (!SetInformationJobObject(jobHandle, ExtendedLimitInformationClass, ref limits,
                                         (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
                throw LastWin32("configure the local MCP process Job Object");

            job = SandboxProcessTreeJob.FromHandle(jobHandle);
            var launch = new StdioLaunch(job, cancellationToken, onSuspended, commitResume);
            using (launch.RegisterCancellation())
            {
                var processId = StartStdioExecutable(executable, arguments, workingDirectory, environment,
                                                     stdin, stdout, stderr, launch);
                cancellationToken.ThrowIfCancellationRequested();
                child = new StdioProcess(processId, stdin.TakeParent(), stdout.TakeParent(), stderr.TakeParent(), job);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transferred = true;
            return child;
        }
        catch (Exception launchError)
        {
            try
            {
                if (child is not null)
                {
                    child.Abort();
                    await child.DisposeAsync().ConfigureAwait(false);
                }
                else if (job is not null)
                    await SandboxProcessTreeExit.ConfirmWholeTreeExitAsync(job, TimeSpan.Zero, StdioProcess.ExitGrace)
                                                .ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                throw new StdioStartCleanupException(launchError, cleanupError);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            // 成功后原生 Job 的唯一所有权已转移给 stdio 进程。
            if (!transferred) jobHandle.Dispose();
        }
    }

    private static int StartStdioExecutable(
        ResolvedCommandExecutable executable, IReadOnlyList<string> arguments, SandboxFileIdentity workingDirectory,
        IReadOnlyDictionary<string, string> environment, StdioPipe stdin, StdioPipe stdout, StdioPipe stderr,
        StdioLaunch launch)
    {
        if (!PersistentCommandExecutableResolver.TryOpenAndVerifyLocked(executable.Path, executable.Identity,
                                                                         executable.Sha256, out var executableLock, out _) ||
            executableLock is null)
            throw new IOException("The approved local MCP executable could not be locked and verified.");

        using (executableLock)
        {
            if (!SandboxFinalPathResolver.TryOpenAndVerifyDirectoryLocked(workingDirectory.FinalPath, workingDirectory, null,
                                                                         out var directoryLock, out _) ||
                directoryLock is null)
                throw new IOException("The approved local MCP working directory could not be locked and verified.");

            using (directoryLock)
            {
                launch.CancellationToken.ThrowIfCancellationRequested();
                var startInfo = new ProcessStartInfo
                {
                    FileName         = executable.Path,
                    WorkingDirectory = workingDirectory.FinalPath
                };
                foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
                startInfo.Environment.Clear();
                foreach (var (name, value) in environment) startInfo.Environment.Add(name, value);

                // 同步旧 Shell 启动，避免它意外继承 stdio 启动期间短暂存在的子端句柄。
                lock (ProcessStartHandleGate)
                    return StartWithRestrictedInheritance(startInfo, stdin, stdout, stderr, launch);
            }
        }
    }

    private static unsafe int StartWithRestrictedInheritance(
        ProcessStartInfo startInfo, StdioPipe stdin, StdioPipe stdout, StdioPipe stderr, StdioLaunch launch)
    {
        using var inputHandle  = stdin.DuplicateChildForLaunch();
        using var outputHandle = stdout.DuplicateChildForLaunch();
        using var errorHandle  = stderr.DuplicateChildForLaunch();
        nint* handles = stackalloc nint[]
        {
            inputHandle.DangerousGetHandle(), outputHandle.DangerousGetHandle(), errorHandle.DangerousGetHandle()
        };
        var jobHandle = launch.JobHandle.DangerousGetHandle();
        nuint bytes = 0;
        _ = InitializeProcThreadAttributeList(0, 2, 0, ref bytes);
        if (bytes == 0) throw LastWin32("calculate local MCP launch attribute size");

        var attributes = Marshal.AllocHGlobal(checked((nint)bytes));
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref bytes))
                throw LastWin32("initialize local MCP launch attributes");

            try
            {
                if (!UpdateProcThreadAttribute(attributes, 0, HandleListAttribute, (nint)handles, (nuint)(3 * sizeof(nint)), 0, 0) ||
                    !UpdateProcThreadAttribute(attributes, 0, JobListAttribute, (nint)(&jobHandle), (nuint)sizeof(nint), 0, 0))
                    throw LastWin32("bind the local MCP Job and pipe handle list");

                var startup = new StdioStartupInfo
                {
                    Info = new StartupInfo
                    {
                        Size           = (uint)Marshal.SizeOf<StdioStartupInfo>(),
                        Flags          = StartfUseStdHandles,
                        StandardInput  = handles[0],
                        StandardOutput = handles[1],
                        StandardError  = handles[2]
                    },
                    Attributes = attributes
                };
                return launch.CreateProcess(startInfo, ref startup);
            }
            finally
            {
                DeleteProcThreadAttributeList(attributes);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(attributes);
        }
    }

    private sealed class StdioLaunch(SandboxProcessTreeJob job, CancellationToken cancellationToken,
                                     Action<int>? onSuspended, Action<Action>? commitResume)
    {
        private readonly Lock _gate = new();
        private bool _created;

        internal SafeFileHandle JobHandle => job.Handle;
        internal CancellationToken CancellationToken => cancellationToken;

        internal CancellationTokenRegistration RegisterCancellation() =>
            cancellationToken.UnsafeRegister(static state => ((StdioLaunch)state!).Abort(), this);

        internal int CreateProcess(ProcessStartInfo startInfo, ref StdioStartupInfo startup)
        {
            // 显式环境块替换整个父环境。空环境仍须以双 NUL 结尾。
            var executable  = startInfo.FileName;
            var commandLine = new StringBuilder(BuildCommandLine(startInfo, null));
            var environment = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(startInfo.Environment));
            try
            {
                ProcessInformation created;
                lock (_gate)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!CreateProcessWithAttributes(executable, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                                                     CreateSuspended | CreateNoWindow | CreateUnicodeEnvironment | ExtendedStartupInfoPresent,
                                                     environment, startInfo.WorkingDirectory, ref startup, out created))
                        throw LastWin32("start the local MCP executable in its Job");

                    _created = true;
                }

                using var process = new SafeProcessHandle(created.Process, ownsHandle : true);
                using var thread = new SafeFileHandle(created.Thread, ownsHandle : true);
                cancellationToken.ThrowIfCancellationRequested();
                // 复核期间允许取消回调立即终止已经在 Job 内的挂起进程。
                VerifyStdioProcessImage(process, executable);
                var processId = checked((int)created.ProcessId);
                onSuspended?.Invoke(processId);

                // Run 取消持有控制锁后才终止 Job；先从外层进入提交，保持相同的锁顺序。
                if (commitResume is null) Resume();
                else commitResume(Resume);

                return processId;

                void Resume()
                {
                    lock (_gate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (ResumeThread(thread) == uint.MaxValue) throw LastWin32("resume the local MCP process in its Job");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(environment);
            }
        }

        private void Abort()
        {
            lock (_gate)
            {
                if (!_created) return;
                try
                {
                    job.Terminate();
                }
                catch (Win32Exception)
                {
                    // 启动回收路径会再次尝试终止，并确认 Job 归零。
                }
            }
        }
    }

    private static void VerifyStdioProcessImage(SafeProcessHandle process, string executable)
    {
        var image = new StringBuilder(32768);
        var capacity = (uint)image.Capacity;
        if (!QueryFullProcessImageNameW(process, 0, image, ref capacity))
            throw LastWin32("verify the suspended local MCP process image");
        if (!string.Equals(image.ToString(), executable, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Windows started a different image from the approved local MCP executable.");
    }

    internal sealed class StdioStartCleanupException(Exception launchError, Exception cleanupError) :
        IOException("Local MCP launch failed and whole-tree exit could not be confirmed.",
                    new AggregateException(launchError, cleanupError));

    [StructLayout(LayoutKind.Sequential)]
    private struct StdioStartupInfo
    {
        public StartupInfo Info;
        public IntPtr      Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithAttributes(
        string applicationName, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string currentDirectory, ref StdioStartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(nint attributes, int count, int flags, ref nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        nint attributes, uint flags, nint attribute, nint value, nuint bytes, nint previousValue, nint returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint attributes);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        SafeProcessHandle process, uint flags, StringBuilder image, ref uint capacity);

    private sealed class StdioPipe(NamedPipeServerStream parent, NamedPipeClientStream child) : IDisposable
    {
        private bool _parentDetached;

        internal static async Task<StdioPipe> CreateAsync(PipeDirection parentDirection, CancellationToken cancellationToken)
        {
            var name = $"tinyharness-mcp-{Guid.NewGuid():N}";
            var parent = new NamedPipeServerStream(name, parentDirection, 1, PipeTransmissionMode.Byte,
                                                   PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly |
                                                   PipeOptions.FirstPipeInstance);
            NamedPipeClientStream? child = null;
            try
            {
                var childDirection = parentDirection == PipeDirection.In ? PipeDirection.Out : PipeDirection.In;
                child = new NamedPipeClientStream(".", name, childDirection, PipeOptions.None, TokenImpersonationLevel.Anonymous);
                cancellationToken.ThrowIfCancellationRequested();
                child.Connect(0);
                await parent.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                if (!GetNamedPipeClientProcessId(parent.SafePipeHandle, out var pid) || pid != (uint)Environment.ProcessId)
                    throw new IOException("The local MCP pipe peer could not be verified.");

                return new StdioPipe(parent, child);
            }
            catch
            {
                child?.Dispose();
                parent.Dispose();
                throw;
            }
        }

        internal SafeFileHandle DuplicateChildForLaunch()
        {
            var localProcess = GetCurrentProcess();
            if (!DuplicateHandle(localProcess, child.SafePipeHandle.DangerousGetHandle(), localProcess,
                                 out var handle, 0, true, DuplicateSameAccess))
                throw LastWin32("duplicate a local MCP child pipe handle");

            return handle;
        }

        internal Stream TakeParent()
        {
            _parentDetached = true;
            return parent;
        }

        public void Dispose()
        {
            child.Dispose();
            if (!_parentDetached) parent.Dispose();
        }
    }

    /// <summary>
    ///     <para>持有 stdio 管道和整树 Job，直到管道释放并确认为空。</para>
    ///     <para>Owns the stdio pipes and the Job through pipe release and confirmed whole-tree exit.</para>
    /// </summary>
    internal sealed class StdioProcess(
        int processId, Stream standardInput, Stream standardOutput, Stream standardError, SandboxProcessTreeJob job)
        : IAsyncDisposable
    {
        private readonly Lock _gate = new();
        private Task? _shutdown;
        private bool  _aborted;
        private bool  _jobClosed;

        internal static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(3);

        internal int ProcessId { get; } = processId;
        internal Stream StandardInput { get; } = standardInput;
        internal Stream StandardOutput { get; } = standardOutput;
        internal Stream StandardError { get; } = standardError;

        internal void Abort()
        {
            lock (_gate)
            {
                if (_aborted || _jobClosed) return;
                _aborted = true;
                try
                {
                    job.Terminate();
                }
                catch (Win32Exception)
                {
                    // 回收路径会再次终止并核对计数。取消回调不能抛出。
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate) return new ValueTask(_shutdown ??= StopAsync());
        }

        private async Task StopAsync()
        {
            List<Exception>? failures = null;
            ClosePipe(StandardInput);
            try
            {
                var grace = _aborted ? TimeSpan.Zero : TimeSpan.FromMilliseconds(150);
                await SandboxProcessTreeExit.ConfirmWholeTreeExitAsync(job, grace, ExitGrace).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                (failures ??= []).Add(ex);
            }
            finally
            {
                lock (_gate)
                {
                    _jobClosed = true;
                    job.Dispose();
                }

                ClosePipe(StandardOutput);
                ClosePipe(StandardError);
            }

            if (failures is [var failure]) ExceptionDispatchInfo.Throw(failure);
            if (failures is not null) throw new AggregateException("Local MCP process cleanup failed.", failures);

            void ClosePipe(Stream pipe)
            {
                try
                {
                    pipe.Dispose();
                }
                catch (Exception ex)
                {
                    (failures ??= []).Add(ex);
                }
            }
        }
    }
}
