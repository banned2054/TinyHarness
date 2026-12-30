using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Models.Configuration;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

namespace TinyHarness.IndexProbe;

/// <summary>
///     <para>
///         会话存储跨进程探针：以独立进程执行目录册竞争、冷开测量与 v3 内容库探针，供跨进程测试与仓库外原生产物
///         smoke 使用。全部模式只触碰调用方给定的隔离目录，不读取或改写真实用户数据。
///     </para>
///     <para>
///         Cross-process session-store probe: runs catalog contention, cold-read measurements, and v3 content-store
///         probes in a separate process for cross-process tests and out-of-repo native-artifact smokes. Every mode
///         touches only the isolated directory supplied by the caller and never reads or rewrites real user data.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         非索引模式契约（输出均为单行，进程退出码 0 表示成功）：
///         <c>catalog-create &lt;store&gt; &lt;workspaceRoot&gt;</c> 经 SessionStoreRuntimeOrganization 创建或复用项目并打印项目 ID 与修订号；
///         <c>catalog-rename &lt;store&gt; &lt;projectId&gt; &lt;newName&gt;</c> 读取目录册当前修订号后改名并打印新修订号；
///         <c>sleep &lt;ms&gt;</c> 延时指定毫秒后退出；
///         <c>cold-read</c> 与 <c>content-*</c> 执行旧日志冷开测量与 v3 内容库跨进程探针。
///     </para>
///     <para>
///         Non-index mode contract (single-line output, exit code 0 on success):
///         <c>catalog-create &lt;store&gt; &lt;workspaceRoot&gt;</c> creates or reuses a project through SessionStoreRuntimeOrganization and
///         prints the project ID and revision;
///         <c>catalog-rename &lt;store&gt; &lt;projectId&gt; &lt;newName&gt;</c> renames after reading the catalog's current
///         revision and prints the new revision; <c>sleep &lt;ms&gt;</c> delays for the given milliseconds;
///         <c>cold-read</c> and <c>content-*</c> run legacy cold-read measurements and v3 content-store probes.
///     </para>
/// </remarks>
internal static partial class Program
{
    /// <summary>
    ///     <para>按模式分发执行；未知模式与非法参数以非零退出码失败并写 stderr。</para>
    ///     <para>
    ///         Dispatches by mode; unknown modes and invalid arguments fail with a non-zero exit code and a
    ///         stderr message.
    ///     </para>
    /// </summary>
    /// <param name="args">
    ///     <para>模式名及其参数；首个参数为模式名。</para>
    ///     <para>The mode name followed by its arguments; the first argument selects the mode.</para>
    /// </param>
    /// <returns>
    ///     <para>成功返回 0；任何失败返回 1。</para>
    ///     <para>Zero on success; one on any failure.</para>
    /// </returns>
    private static async Task<int> Main(string[] args)
    {
        var entryTimestamp = Stopwatch.GetTimestamp();
        try
        {
            if (args.Length == 0) throw new ArgumentException("A probe mode is required.");
            // 各模式参数个数固定；缺失时报用法错误而非 IndexOutOfRangeException。未知模式仍由下方分发报错。
            var requiredArgCount = args[0] switch
            {
                "catalog-create"                                                => 3,
                "sandbox-provision-timeout"                                     => 6,
                "sleep"                                                         => 2,
                "catalog-rename"                                                => 4,
                "cold-read"                                                     => 5,
                "content-crash-probe"                                           => 5,
                "core-crash-probe"                                              => 5,
                "content-write-amp"                                             => 3,
                "content-side-effect-amp"                                       => 3,
                "content-profile"                                               => 4,
                "content-natural-write-total"                                    => 4,
                "content-read-cold"                                             => 5,
                "content-read-warm"                                             => 5,
                "content-contend-worker"                                        => 9,
                "content-lock-holder"                                           => 5,
                "content-lock-waiter"                                           => 10,
                "content-native-smoke"                                          => 2,
                _                                                               => 1
            };
            if (args.Length < requiredArgCount)
                throw new ArgumentException($"Mode '{args[0]}' requires {requiredArgCount} arguments.");
            return args[0] switch
            {
                "catalog-create"            => await CatalogCreateAsync(args[1], args[2]),
                "catalog-rename"            => await CatalogRenameAsync(args[1], args[2], string.Join(' ', args.Skip(3))),
                "sleep"                     => await SleepAsync(ParsePositive(args, 1, "milliseconds")),
                "cold-read"                 => await ColdReadAsync(args[1], args[2], args[3], args[4], entryTimestamp),
                "content-crash-probe"       => await ContentCrashProbeAsync(args[1], args[2], args[3], args[4]),
                "core-crash-probe"          => await CoreCrashProbeAsync(args[1], args[2], args[3], args[4]),
                "content-write-amp"         => await ContentWriteAmpBenchmarkAsync(
                    args[1], ParsePositive(args, 2, "calls"), args.Length >= 4 ? ParsePositive(args, 3, "runs") : 1),
                "content-side-effect-amp"   => await ContentSideEffectAmpBenchmarkAsync(
                    args[1], ParsePositive(args, 2, "calls"), args.Length >= 4 ? ParsePositive(args, 3, "runs") : 1),
                "content-natural-write-total" => await ContentNaturalWriteTotalAsync(
                    args[1], ParsePositive(args, 2, "calls"), ParsePositive(args, 3, "runs")),
                "content-profile"           => await ContentProfileAsync(
                    args[1], ParsePositive(args, 2, "calls"), ParsePositive(args, 3, "runs"),
                    args.Length >= 5 && args[4] == "1"),
                "content-read-cold"         => await ContentReadColdAsync(
                    args[1], args[2], args[3], args[4], entryTimestamp),
                "content-read-warm"         => await ContentReadWarmAsync(
                    args[1], args[2], args[3], ParsePositive(args, 4, "repeats")),
                "content-contend-worker"    => await ContentContendWorkerAsync(
                    args[1], args[2], args[3], args[4], args[5], args[6],
                    ParsePositive(args, 7, "iterations"), args[8],
                    args.Length >= 10 && int.TryParse(args[9], NumberStyles.Integer, CultureInfo.InvariantCulture, out var delayMs)
                        ? delayMs : 5),
                "content-lock-holder"       => await ContentLockHolderAsync(
                    args[1], args[2], args[3], ParsePositive(args, 4, "maxHoldMs")),
                "content-lock-waiter"       => await ContentLockWaiterAsync(
                    args[1], args[2], args[3], args[4], args[5], args[6],
                    long.Parse(args[7], CultureInfo.InvariantCulture), args[8], args[9]),
                "content-native-smoke"      => await ContentNativeSmokeAsync(args[1]),
                "sandbox-provision-timeout" => await SandboxProvisionTimeoutAsync(args[1], args[2], args[3],
                                                                                  ParsePositive(args, 4, "milliseconds"),
                                                                                  args[5]),
                _                           => throw new ArgumentException($"Unknown probe mode '{args[0]}'.")
            };
        }
        catch (Exception ex)
        {
            // 只写完整异常一次，供测试断言输出诊断；不再附加单行摘要。
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static int ParsePositive(string[] args, int index, string name)
    {
        if (args.Length <= index || !int.TryParse(args[index], out var value) || value <= 0)
            throw new ArgumentException($"A positive integer {name} is required at position {index}.");
        return value;
    }

    /// <summary>
    ///     <para>经 SessionStoreRuntimeOrganization 公开 API 为给定执行目录创建或复用项目，只写调用方给定的目录册。</para>
    ///     <para>
    ///         Creates or reuses the project for the given execution root through the public SessionStoreRuntimeOrganization API,
    ///         writing only the caller-supplied catalog.
    ///     </para>
    /// </summary>
    private static async Task<int> CatalogCreateAsync(string store, string workspaceRoot)
    {
        var database = (await SessionStoreRuntime.OpenOrInitializeAsync(store, CancellationToken.None)).Database;
        var project = await SessionStoreRuntimeOrganization
                           .GetOrCreateProjectAsync(database, workspaceRoot, null, CancellationToken.None)
                           .ConfigureAwait(false);
        Console.Out.WriteLine($"created={project.Id} revision={project.Revision}");
        return 0;
    }

    /// <summary>
    ///     <para>按当前目录册修订号改名项目；项目不存在或目录册损坏时以非零退出码失败。</para>
    ///     <para>
    ///         Renames a project against the catalog's current revision; a missing project or a damaged catalog
    ///         fails with a non-zero exit code.
    ///     </para>
    /// </summary>
    private static async Task<int> CatalogRenameAsync(string store, string projectId, string newName)
    {
        var database = (await SessionStoreRuntime.OpenExistingAsync(store, CancellationToken.None)).Database;
        var catalog     = await SessionStoreRuntimeOrganization.LoadProjectsAsync(database, CancellationToken.None).ConfigureAwait(false);
        var project = catalog.Projects.FirstOrDefault(item => item.Id == projectId) ??
                      throw new
                          ArgumentException($"Project '{projectId}' was not found in the catalog '{store}'.");
        var renamed = await SessionStoreRuntimeOrganization.RenameProjectAsync(database, projectId, newName, project.Revision, null,
                                                     CancellationToken.None).ConfigureAwait(false);
        Console.Out.WriteLine($"renamed={renamed.Id} revision={renamed.Revision}");
        return 0;
    }

    private static string RandomSessionId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static async Task<int> SleepAsync(int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         在独立进程中执行一次只读会话冷开测量：区分进程启动、目录构建、真实尾窗与完整会话读取，
    ///         并输出 PID、耗时、峰值工作集、GC 次数增量与分配字节增量。
    ///     </para>
    ///     <para>
    ///         Runs one read-only session cold-start measurement in a separate process, separating process startup,
    ///         catalog load, real tail window, and full session read while reporting PID, timings, peak working set,
    ///         GC collection deltas, and allocated-byte delta.
    ///     </para>
    /// </summary>
    private static async Task<int> ColdReadAsync(
        string store, string sessionId, string operation, string parentStartTimestampText, long entryTimestamp)
    {
        if (!long.TryParse(parentStartTimestampText, NumberStyles.Integer, CultureInfo.InvariantCulture,
                           out var parentStartTimestamp))
            throw new ArgumentException("A valid Stopwatch timestamp is required.", nameof(parentStartTimestampText));

        var startupMs   = Math.Max(0, Stopwatch.GetElapsedTime(parentStartTimestamp, entryTimestamp).TotalMilliseconds);
        var gc0Before   = GC.CollectionCount(0);
        var gc1Before   = GC.CollectionCount(1);
        var gc2Before   = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: true);

        double catalogMs = 0;
        double tailMs    = 0;
        double readMs    = 0;

        SessionHistoryCatalog? catalog  = null;
        HistoryWindow?         tail     = null;
        PersistedSession?      restored = null;

        // 核心计时与分配/GC 采样区间仅覆盖目标生产读取调用，不包含后续校验与摘要计算。
        switch (operation)
        {
            case "catalog-only":
            {
                var t0 = Stopwatch.GetTimestamp();
                catalog = await SessionHistoryCatalog.LoadAsync(store, sessionId, CancellationToken.None)
                                                     .ConfigureAwait(false)
                          ?? throw new InvalidDataException($"Session '{sessionId}' catalog returned null.");
                catalogMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                break;
            }
            case "catalog-tail":
            {
                var t0 = Stopwatch.GetTimestamp();
                catalog = await SessionHistoryCatalog.LoadAsync(store, sessionId, CancellationToken.None)
                                                     .ConfigureAwait(false)
                          ?? throw new InvalidDataException($"Session '{sessionId}' catalog returned null.");
                catalogMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

                var t1 = Stopwatch.GetTimestamp();
                tail = await catalog.ReadWindowAsync(
                    new HistoryWindowRequest(HistoryWindowDirection.Tail, null,
                                             SessionHistoryPagingLimits.MaxPageItems, SessionHistoryPagingLimits.MaxPageBytes),
                    CancellationToken.None).ConfigureAwait(false);
                tailMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
                break;
            }
            case "reader-full":
            {
                var t0 = Stopwatch.GetTimestamp();
                restored = await SessionStoreReader.ReadAsync(store, sessionId, CancellationToken.None)
                                                   .ConfigureAwait(false)
                           ?? throw new InvalidDataException($"Session '{sessionId}' reader returned null.");
                readMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                break;
            }
            default:
                throw new ArgumentException($"Unknown cold-read operation '{operation}'.");
        }

        // 在任何后置校验与输出格式化之前立即捕获目标操作的分配量与 GC 增量。
        var allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        var gc0Delta   = GC.CollectionCount(0) - gc0Before;
        var gc1Delta   = GC.CollectionCount(1) - gc1Before;
        var gc2Delta   = GC.CollectionCount(2) - gc2Before;

        // 以下后置完整性信息在计时与分配采样之后提取，不污染核心指标。
        var metaSessionId     = catalog?.Metadata.SessionId ?? restored?.Id ?? "-";
        var commitSeq         = catalog?.ReliableUpperSequence ?? restored?.CommitSequence ?? 0;
        var hasHistoricalRuns = catalog?.Metadata.HasHistoricalRuns ?? (restored is { Turns.Count: > 0 });
        var warningPresent    = catalog?.Warning is not null;
        var entryCount        = catalog?.EntryCount ?? 0;
        var tailCount         = tail?.Items.Count ?? 0;
        var firstTailId       = tail is { Items.Count: > 0 } ? tail.Items[0].Id : "-";
        var lastTailId        = tail is { Items.Count: > 0 } ? tail.Items[^1].Id : "-";
        var tailHasEarlier    = tail?.HasEarlier ?? false;
        var tailHasLater      = tail?.HasLater ?? false;
        var tailOverflow      = tail?.Overflow.Count ?? 0;
        var tailIdsSha256     = tail is { Items.Count: > 0 }
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                  string.Join('\n', tail.Items.Select(i => $"{i.Id}|{i.RunId}|{i.Kind}")))))
            : "-";
        var restoredTurns = restored?.Turns.Count ?? 0;
        var restoredRuns  = restored?.Turns.Sum(turn => turn.Runs.Count) ?? 0;
        var restoredCalls = restored?.Turns.Sum(turn => turn.Runs.Sum(run => run.ToolCalls?.Count ?? 0)) ?? 0;
        var distinctInvocations = restored is null
            ? 0
            : restored.Turns
                      .SelectMany(turn => turn.Runs)
                      .SelectMany(run => run.ToolCalls ?? [])
                      .Select(call => call.InvocationId)
                      .Where(id => !string.IsNullOrEmpty(id))
                      .Distinct(StringComparer.Ordinal)
                      .Count();

        // PeakWorkingSet64 为进程全生命周期指标（含启动、JIT、读取及后置校验）。
        using var proc = Process.GetCurrentProcess();
        var peakWsBytes = proc.PeakWorkingSet64;

        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"pid={Environment.ProcessId}\tstartupMs={startupMs:F3}\tcatalogMs={catalogMs:F3}\ttailMs={tailMs:F3}\t" +
            $"readMs={readMs:F3}\tmetaSessionId={metaSessionId}\tcommitSeq={commitSeq}\t" +
            $"hasHistoricalRuns={(hasHistoricalRuns ? 1 : 0)}\twarningPresent={(warningPresent ? 1 : 0)}\t" +
            $"entryCount={entryCount}\ttailCount={tailCount}\tfirstTailId={firstTailId}\tlastTailId={lastTailId}\t" +
            $"tailHasEarlier={(tailHasEarlier ? 1 : 0)}\ttailHasLater={(tailHasLater ? 1 : 0)}\t" +
            $"tailOverflow={tailOverflow}\ttailIdsSha256={tailIdsSha256}\t" +
            $"restoredTurns={restoredTurns}\trestoredRuns={restoredRuns}\trestoredCalls={restoredCalls}\t" +
            $"distinctInvocations={distinctInvocations}\tpeakWsBytes={peakWsBytes}\tallocBytes={allocDelta}\t" +
            $"gc0={gc0Delta}\tgc1={gc1Delta}\tgc2={gc2Delta}\t" +
            $"framework={RuntimeInformation.FrameworkDescription}\tos={RuntimeInformation.OSDescription.Trim()}\t" +
            $"arch={RuntimeInformation.ProcessArchitecture}\tlogicalCpu={Environment.ProcessorCount}"));
        return 0;
    }

    /// <summary>
    ///     <para>
    ///         在独立子进程中执行一次会超时返回 NotFinished 的 <see cref="WindowsSandboxProvisioner.ProvisionAsync" />：
    ///         启动真实子进程模拟仍在写 ACL 的提权 helper，超时后不杀除该写入者，打印其 PID 并立刻退出（退出码 1），
    ///         用于验证子进程退出并放弃互斥体后跨进程保护仍持续到实际写入者确认退出。
    ///     </para>
    ///     <para>
    ///         Runs a <see cref="WindowsSandboxProvisioner.ProvisionAsync" /> call that times out with
    ///         NotFinished inside a separate child process: spawns a real sleeping child process simulating
    ///         a still-running elevated helper, leaves it alive on timeout, prints its PID, and exits
    ///         immediately (exit code 1) to verify cross-process protection survives CLI exit until the
    ///         actual writer exits.
    ///     </para>
    /// </summary>
    private static async Task<int> SandboxProvisionTimeoutAsync(
        string sandboxHome, string workspaceRoot, string packageDir, int helperDurationMs, string leaseDirectory)
    {
        var leaseRoot = ValidateTestLeaseDirectory(leaseDirectory);
        using var pinnedLeaseRoot = WorkspaceDirectoryAcl.Pin(leaseRoot);
        SandboxProvisionLeaseStore.DefaultLeaseDirectoryOverrideForTests = leaseRoot.Path;
        SandboxManagedNuGetScratchOwnership.DirectoryOverrideForTests = Path.GetDirectoryName(leaseRoot.Path)!;

        var probeDll = Path.Combine(AppContext.BaseDirectory, "TinyHarness.IndexProbe.dll");
        var elevator = new SpawningTimeoutElevator(probeDll, helperDurationMs);
        var provisioner = new WindowsSandboxProvisioner(elevator, new GlobalDenyReadRefreshGate(),
                                                        TimeSpan.FromSeconds(5));
        var plan = provisioner.BuildPlan(new WindowsSandboxSettings { SandboxHome = sandboxHome },
                                         workspaceRoot, Environment.UserName, packageDir);
        var result = await provisioner.ProvisionAsync(plan, CancellationToken.None).ConfigureAwait(false);
        if (result.Outcome != SandboxProvisionOutcome.NotFinished || elevator.SpawnedProcessId is not { } helperPid)
            throw new InvalidOperationException($"Expected NotFinished with a spawned writer PID, got {result.Outcome}.");

        Console.Out.WriteLine($"HELPER_PID={helperPid}");
        Console.Out.Flush();
        return 1;
    }

    private static WorkspaceDirectoryIdentity ValidateTestLeaseDirectory(string directory)
    {
        const string diagnostic = "The probe requires an existing isolated provision-leases directory under the test temp root.";
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException(diagnostic, nameof(directory));

        var full     = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var parent   = Path.GetDirectoryName(full);
        if (parent is null ||
            !string.Equals(Path.GetDirectoryName(parent), tempRoot, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(parent).StartsWith("tinyharness-scratch-owner-", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(full), "provision-leases", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(full))
            throw new ArgumentException(diagnostic, nameof(directory));

        return WorkspaceDirectoryIdentity.Capture(full);
    }

    private sealed class SpawningTimeoutElevator(string probeDllPath, int helperDurationMs) : ISandboxSetupElevator
    {
        public int? SpawnedProcessId { get; private set; }

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents components, string base64Payload, CancellationToken cancellationToken) =>
            ElevateCoreAsync(null);

        public Task<SandboxSetupElevationResult> ElevateAsync(
            WindowsSandboxComponents               components,
            string                                 base64Payload,
            Action<SandboxElevatedProcessIdentity> onProcessStarted,
            CancellationToken                      cancellationToken) =>
            ElevateCoreAsync(onProcessStarted);

        private async Task<SandboxSetupElevationResult> ElevateCoreAsync(
            Action<SandboxElevatedProcessIdentity>? onProcessStarted)
        {
            var startInfo = new ProcessStartInfo("dotnet")
            {
                UseShellExecute        = false,
                CreateNoWindow         = true,
                // 隔离标准流，避免模拟写入子进程继承父 CLI 子进程的 stdout/stderr 管道，
                // 否则调用方 ReadToEndAsync 会一直阻塞到写入子进程结束。
                RedirectStandardInput  = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true
            };
            startInfo.ArgumentList.Add("exec");
            startInfo.ArgumentList.Add(probeDllPath);
            startInfo.ArgumentList.Add("sleep");
            startInfo.ArgumentList.Add(helperDurationMs.ToString());

            var process = Process.Start(startInfo)
                          ?? throw new InvalidOperationException("Failed to start simulated helper writer process.");
            SpawnedProcessId = process.Id;
            var identity = SandboxElevatedProcessIdentity.TryCapture(process)
                           ?? throw new InvalidOperationException("Failed to capture simulated writer process identity.");
            onProcessStarted?.Invoke(identity);

            // 短暂等待后按超时返回 NotFinished，不终止子进程，让其在当前 CLI 进程退出后继续存活。
            await Task.Delay(50).ConfigureAwait(false);
            var exitConfirmation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(async () =>
            {
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                    exitConfirmation.TrySetResult(true);
                }
                catch
                {
                    exitConfirmation.TrySetResult(false);
                }
                finally
                {
                    process.Dispose();
                }
            });
            return SandboxSetupElevationResult.DidNotFinish(exitConfirmation.Task, identity);
        }
    }
}
