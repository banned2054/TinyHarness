using Microsoft.Win32.SafeHandles;
using System.Globalization;
using System.Runtime.Versioning;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>单次退出交接的结果：<see cref="HandedOff" /> 表示接续进程已确认持有 Job 与锁句柄。</para>
///     <para>
///         The outcome of one shutdown hand-off: <see cref="HandedOff" /> means the continuation process confirmed it
///         holds the job and lock handles.
///     </para>
/// </summary>
internal enum SandboxRuntimeTempSlotHandoffOutcome
{
    HandedOff,
    Failed
}

/// <summary>
///     <para>
///         一次宿主退出交接的计数：按整树退出证据回收、成功交给接续进程、落保留态、失败以及追踪循环已自然
///         终结的入口数。查询失败／无证据保留、交接失败与回收失败同时计入 <see cref="Failed" /> 与
///         <see cref="Retained" />；成功交接计 <see cref="HandedOff" />，已自然完成计
///         <see cref="AlreadyCompleted" />。交接已提交后的本地句柄清理失败只计 <see cref="Failed" />，
///         不再计 <see cref="Retained" />。
///     </para>
///     <para>
///         The counts of one host-shutdown hand-off: entries reclaimed on whole-tree exit evidence, handed off
///         successfully, retained, failed, and already finished by their tracking loop. Query failures, retentions
///         without evidence, failed hand-offs, and failed reclamation count both as <see cref="Failed" /> and as
///         <see cref="Retained" />; a committed hand-off counts as <see cref="HandedOff" />, and a loop that already
///         finished counts as <see cref="AlreadyCompleted" />. A local-handle cleanup failure after a committed
///         hand-off counts only as <see cref="Failed" />, never as <see cref="Retained" />.
///     </para>
/// </summary>
internal readonly record struct SandboxRuntimeTempSlotShutdownCounts(
    int Reclaimed,
    int HandedOff,
    int Retained,
    int Failed,
    int AlreadyCompleted);

/// <summary>
///     <para>
///         退出交接的握手文件协议（宿主与接续进程共用）：父进程原子写 handles 文件，接续进程回写 ack（
///         <c>READY &lt;nonce&gt; &lt;pid&gt; &lt;activeProcesses&gt;</c> 或 <c>ERROR &lt;nonce&gt; &lt;reason&gt;</c>），
///         父进程确认后再原子写 commit；没有 commit 的接续进程不修改任何租约状态。
///     </para>
///     <para>
///         The handshake-file protocol shared by the host and the continuation process: the parent atomically writes
///         the handles file, the continuation process writes an acknowledgement
///         (<c>READY &lt;nonce&gt; &lt;pid&gt; &lt;activeProcesses&gt;</c> or
///         <c>ERROR &lt;nonce&gt; &lt;reason&gt;</c>), and the parent posts the commit only after validating it; a
///         continuation process without a commit changes no lease state.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         文件全部位于租约元数据目录（受保护显式 DACL，仅宿主身份可写），不新建目录；所有写入先落同目录唯一临时
///         文件再覆盖移动，避免轮询端读到半截内容。
///     </para>
///     <para>
///         Every file lives in the lease metadata directory (protected explicit DACL, writable only by the host
///         identity) and no directory is created; each write lands in a uniquely named sibling temporary file first and
///         is then moved over the destination, so pollers never read a half-written file.
///     </para>
/// </remarks>
internal static class SandboxRuntimeTempSlotHandoffFiles
{
    internal const string ReadyPrefix = "READY";
    internal const string ErrorPrefix = "ERROR";
    internal const string CommitPrefix = "COMMIT";

    private static readonly int[] ReplaceRetryDelaysMs = [15, 30, 60, 100, 150];

    /// <summary>
    ///     <para>为一次交接生成三个握手文件路径（均位于该 home 的租约元数据目录）。</para>
    ///     <para>
    ///         Produces the three handshake-file paths of one hand-off, all inside that home's lease metadata
    ///         directory.
    ///     </para>
    /// </summary>
    internal static (string HandlesPath, string AckPath, string CommitPath) CreatePaths(
        string sandboxHome, int slotIndex, string nonce)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentException.ThrowIfNullOrWhiteSpace(nonce);

        var directory = SandboxRuntimeTempSlotLayout.MetadataDirectory(sandboxHome);
        var stem      = $"{SandboxRuntimeTempSlotLayout.SlotName(slotIndex)}.handoff-{nonce}";
        return (Path.Combine(directory, stem + ".handles"),
                Path.Combine(directory, stem + ".ack"),
                Path.Combine(directory, stem + ".commit"));
    }

    /// <summary>
    ///     <para>格式化 handles 文件内容（<c>job</c>、<c>lock</c> 为已复制到接续进程的十进制句柄值）。</para>
    ///     <para>
    ///         Formats the handles file (<c>job</c> and <c>lock</c> are the decimal handle values already duplicated
    ///         into the continuation process).
    ///     </para>
    /// </summary>
    internal static string FormatHandles(long jobHandle, long lockHandle, string nonce) =>
        $"job={jobHandle.ToString(CultureInfo.InvariantCulture)}\n" +
        $"lock={lockHandle.ToString(CultureInfo.InvariantCulture)}\n" +
        $"nonce={nonce}\n";

    internal static string FormatCommit(string nonce) => $"{CommitPrefix} {nonce}\n";

    internal static string FormatReady(string nonce, int processId, int activeProcesses) =>
        $"{ReadyPrefix} {nonce} {processId.ToString(CultureInfo.InvariantCulture)} " +
        $"{activeProcesses.ToString(CultureInfo.InvariantCulture)}\n";

    internal static string FormatError(string nonce, string reason) => $"{ErrorPrefix} {nonce} {reason}\n";

    /// <summary>
    ///     <para>
    ///         解析 handles 文件；要求 job/lock 都是正十进制数且 nonce 与本次交接一致，任何多余内容都拒绝。
    ///     </para>
    ///     <para>
    ///         Parses the handles file; job and lock must both be positive decimals and the nonce must match this
    ///         hand-off, and any extra content is refused.
    ///     </para>
    /// </summary>
    internal static bool TryParseHandles(
        string content, string expectedNonce, out long jobHandle, out long lockHandle)
    {
        jobHandle  = 0;
        lockHandle = 0;
        string? nonce = null;
        foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("job=", StringComparison.Ordinal))
            {
                if (!long.TryParse(line[4..], NumberStyles.None, CultureInfo.InvariantCulture, out jobHandle) ||
                    jobHandle <= 0)
                    return false;
            }
            else if (line.StartsWith("lock=", StringComparison.Ordinal))
            {
                if (!long.TryParse(line[5..], NumberStyles.None, CultureInfo.InvariantCulture, out lockHandle) ||
                    lockHandle <= 0)
                    return false;
            }
            else if (line.StartsWith("nonce=", StringComparison.Ordinal))
            {
                nonce = line[6..];
            }
            else
            {
                return false;
            }
        }

        return jobHandle > 0 &&
               lockHandle > 0 &&
               string.Equals(nonce, expectedNonce, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>
    ///         解析 ack：仅当 nonce 一致、pid 等于被启动的接续进程且活跃进程数非负时才接受；<c>ERROR</c> 行与格式
    ///         错误的说明写入 <paramref name="failure" />。
    ///     </para>
    ///     <para>
    ///         Parses the acknowledgement and accepts it only when the nonce matches, the pid equals the launched
    ///         continuation process, and the active process count is non-negative; <c>ERROR</c> lines and malformed
    ///         content put their reason into <paramref name="failure" />.
    ///     </para>
    /// </summary>
    internal static bool TryParseAck(
        string content, string expectedNonce, int expectedProcessId, out int activeProcesses, out string? failure)
    {
        activeProcesses = 0;
        failure         = null;
        var tokens = content.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            failure = "the acknowledgement is empty";
            return false;
        }

        if (string.Equals(tokens[0], ErrorPrefix, StringComparison.Ordinal))
        {
            failure = tokens.Length > 1 ? string.Join(' ', tokens[1..]) : "the reaper rejected the hand-off";
            return false;
        }

        if (!string.Equals(tokens[0], ReadyPrefix, StringComparison.Ordinal) || tokens.Length != 4)
        {
            failure = $"the acknowledgement is malformed ('{content.Trim()}')";
            return false;
        }

        if (!string.Equals(tokens[1], expectedNonce, StringComparison.Ordinal))
        {
            failure = "the acknowledgement nonce does not match this hand-off";
            return false;
        }

        if (!int.TryParse(tokens[2], NumberStyles.None, CultureInfo.InvariantCulture, out var processId) ||
            processId != expectedProcessId)
        {
            failure = $"the acknowledgement process id '{tokens[2]}' is not the reaper process";
            return false;
        }

        if (!int.TryParse(tokens[3], NumberStyles.None, CultureInfo.InvariantCulture, out activeProcesses) ||
            activeProcesses < 0)
        {
            failure = $"the acknowledgement active process count '{tokens[3]}' is invalid";
            return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>校验 commit 文件内容与本次交接的 nonce 一致。</para>
    ///     <para>Checks that the commit content carries this hand-off's nonce.</para>
    /// </summary>
    internal static bool IsCommit(string content, string nonce) =>
        string.Equals(content.Trim(), $"{CommitPrefix} {nonce}", StringComparison.Ordinal);

    /// <summary>
    ///     <para>原子写入握手文件：先写同目录唯一临时文件，再覆盖移动到目标；瞬态共享冲突有界重试后仍失败则原样上抛。</para>
    ///     <para>
    ///         Atomically writes a handshake file: a uniquely named sibling temporary file is written first and then
    ///         moved over the destination; transient sharing conflicts retry within bounds and otherwise propagate.
    ///     </para>
    /// </summary>
    internal static async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(path)
                     ?? throw new ArgumentException($"The handshake file path has no directory: '{path}'.", nameof(path));
        var tempPath = Path.Combine(directory, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(tempPath, content, cancellationToken).ConfigureAwait(false);

            // 读端以 FileShare.Delete 打开，正常不会阻塞替换；瞬态共享冲突仍按有界重试兜底。
            for (var attempt = 0;; attempt++)
            {
                try
                {
                    File.Move(tempPath, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) &&
                                           attempt < ReplaceRetryDelaysMs.Length)
                {
                    await Task.Delay(ReplaceRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    /// <summary>
    ///     <para>
    ///         读取握手文件；文件或目录缺失、以及并发替换造成的瞬态 I/O 冲突都返回 null，由调用方按轮询重试。
    ///     </para>
    ///     <para>
    ///         Reads a handshake file; a missing file or directory, and transient I/O conflicts caused by concurrent
    ///         replacement, return null so the caller retries on its poll interval.
    ///     </para>
    /// </summary>
    internal static async Task<string?> TryReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            // 共享读写与删除：读端绝不阻塞另一端用同目录临时文件覆盖替换握手文件。
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 文件缺失与并发替换造成的瞬态共享冲突都按"还没出现"处理，由调用方轮询重试。
            return null;
        }
    }

    /// <summary>
    ///     <para>尽力删除握手文件；删除失败不影响交接结论（残留由元数据目录统一随 home 清理）。</para>
    ///     <para>
    ///         Best-effort deletion of a handshake file; a deletion failure never changes the hand-off outcome
    ///         (leftovers go away with the metadata directory when the home is removed).
    ///     </para>
    /// </summary>
    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
///     <para>
///         宿主退出前的槽位租约交接收敛点：遍历有待处理入口的共享追踪器，并在单个入口上完成"复制句柄 +
///         启动接续进程 + ack/commit 握手"。交接失败一律由调用方落保留态，绝不把宿主退出当整树退出证据。
///     </para>
///     <para>
///         The convergence point for slot-lease hand-offs before a host exit: it sweeps the shared trackers with
///         pending entries and performs the per-entry "duplicate handles, start the continuation process, ack/commit
///         handshake" sequence. A failed hand-off is always retained by the caller, and a host exit is never accepted
///         as whole-tree exit evidence.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotShutdownHandoff
{
    /// <summary>
    ///     <para>
    ///         对所有仍有待处理入口的共享追踪器执行一次宿主退出交接，并把同一份共享预算传给每个追踪器后汇总计数；
    ///         各追踪器内部保证幂等，因此重复调用只会在首次真正执行。
    ///     </para>
    ///     <para>
    ///         Runs the host-shutdown hand-off once over every shared tracker that still has pending entries, passing
    ///         one shared budget to each tracker and aggregating the counts; each tracker is idempotent, so repeated
    ///         calls only act the first time.
    ///     </para>
    /// </summary>
    /// <param name="budget">
    ///     <para>本次退出交接唯一的排空等待与握手总预算，必须非空。</para>
    ///     <para>The single drain-wait and handshake budget of this shutdown hand-off; it must not be null.</para>
    /// </param>
    internal static async Task<SandboxRuntimeTempSlotShutdownCounts> HandOffAllTrackersAsync(
        SandboxRuntimeTempSlotShutdownBudget budget, SandboxRuntimeTempSlotReaperLaunch launch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(launch);

        var reclaimed = 0;
        var handedOff = 0;
        var retained  = 0;
        var failed    = 0;
        var already   = 0;
        foreach (var tracker in SandboxRuntimeTempSlotBackgroundTracker.SnapshotForShutdown())
        {
            var counts = await tracker.HandOffAllAsync(budget, launch, cancellationToken).ConfigureAwait(false);
            reclaimed += counts.Reclaimed;
            handedOff += counts.HandedOff;
            retained  += counts.Retained;
            failed    += counts.Failed;
            already   += counts.AlreadyCompleted;
        }

        return new SandboxRuntimeTempSlotShutdownCounts(reclaimed, handedOff, retained, failed, already);
    }

    /// <summary>
    ///     <para>
    ///         用启动描述的默认排空等待与默认握手预算创建共享预算，再执行一次宿主退出交接；供不自行调整期限的
    ///         生产入口（CLI、Desktop 与测试宿主）使用。
    ///     </para>
    ///     <para>
    ///         Creates a shared budget from the launch descriptor's default drain wait and default handshake allowance
    ///         and then runs one host-shutdown hand-off; used by production entries that do not tune the deadlines
    ///         (CLI, Desktop, and the test host).
    ///     </para>
    /// </summary>
    internal static Task<SandboxRuntimeTempSlotShutdownCounts> HandOffAllTrackersAsync(
        SandboxRuntimeTempSlotReaperLaunch launch, CancellationToken cancellationToken) =>
        HandOffAllTrackersAsync(
            new SandboxRuntimeTempSlotShutdownBudget(SandboxRuntimeTempSlotReaperLaunch.DefaultWaitBudget,
                                                     SandboxRuntimeTempSlotReaperLaunch.DefaultHandshakeBudget),
            launch, cancellationToken);

    /// <summary>
    ///     <para>
    ///         为单个入口执行接续交接：把外层 Job 句柄与租约锁句柄复制到新启动的 reaper，在共享握手预算的剩余量内
    ///         等待其确认（ack）后写 commit。成功时返回
    ///         <see cref="SandboxRuntimeTempSlotHandoffOutcome.HandedOff" />，调用方放弃宿主侧句柄并交由追踪器释放
    ///         本地副本；目录回收由接续进程完成。
    ///     </para>
    ///     <para>
    ///         Performs the continuation hand-off for one entry: duplicates the outer job handle and the lease lock
    ///         handle into a freshly started reaper and posts the commit once the reaper acknowledges within the
    ///         remaining shared handshake allowance. On success it returns
    ///         <see cref="SandboxRuntimeTempSlotHandoffOutcome.HandedOff" />; the caller gives up its host-side handles
    ///         and lets the tracker release the local copies, while the continuation process reclaims the directory.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         锁句柄复制到接续进程：成功交接后宿主释放自己的本地副本，租约不再写磁盘状态，目录由接续进程回收。
    ///         失败路径删除本次握手文件并记录诊断，不写任何租约状态；共享握手预算耗尽时直接按失败保留槽位。
    ///     </para>
    ///     <para>
    ///         The lock handle is duplicated into the continuation process: after a successful hand-off the host
    ///         releases its local copy, the lease writes no lease state, and the continuation process reclaims the
    ///         directory. Failure paths delete this hand-off's files and record diagnostics without writing any lease
    ///         state; an exhausted shared handshake allowance fails closed and retains the slot immediately.
    ///     </para>
    /// </remarks>
    internal static async Task<SandboxRuntimeTempSlotHandoffOutcome> TryHandOffAsync(
        string sandboxHome,
        ISandboxRuntimeTempSlotLease lease,
        SandboxProcessTreeJob processTree,
        SandboxRuntimeTempSlotReaperLaunch launch,
        SandboxRuntimeTempSlotShutdownBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(processTree);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentNullException.ThrowIfNull(budget);

        var slotIndex = lease.SlotIndex;
        var handshakeBudget = budget.RemainingHandshake;
        if (handshakeBudget <= TimeSpan.Zero)
        {
            SandboxDiagnosticLog.Event("runtime-tmp-slot-handoff", $"handshake-budget-exhausted slot={slotIndex}");
            return SandboxRuntimeTempSlotHandoffOutcome.Failed;
        }

        // 只读取锁句柄用于复制：成功交接后由追踪器释放宿主副本，失败时租约仍持有并负责保留态。
        SafeFileHandle? lockHandle;
        try
        {
            lockHandle = lease is SandboxRuntimeTempSlotLease concrete
                ? concrete.LockHandleForShutdownHandoff
                : null;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 锁已被释放或另一终结者正在收尾：没有可交接的锁句柄，按失败保留槽位。
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-handoff",
                $"lock-handle-unreadable slot={lease.SlotIndex} type={ex.GetType().Name}");
            return SandboxRuntimeTempSlotHandoffOutcome.Failed;
        }

        if (lockHandle is null)
        {
            SandboxDiagnosticLog.Event(
                "runtime-tmp-slot-handoff",
                $"lock-handle-unavailable slot={lease.SlotIndex} lease='{lease.GetType().Name}'");
            return SandboxRuntimeTempSlotHandoffOutcome.Failed;
        }

        var nonce = Guid.NewGuid().ToString("N");
        var paths = SandboxRuntimeTempSlotHandoffFiles.CreatePaths(sandboxHome, slotIndex, nonce);
        var launched = await SandboxRuntimeTempSlotReaperLauncher.TryLaunchAsync(
                                 launch, sandboxHome, slotIndex, processTree.Handle, lockHandle,
                                 paths.HandlesPath, paths.AckPath, paths.CommitPath, nonce, handshakeBudget,
                                 cancellationToken)
                             .ConfigureAwait(false);
        if (!launched)
        {
            // 交接失败：清理本次握手文件；调用方 RetireAsync(false) 落 Retained（fail-closed）。
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(paths.HandlesPath);
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(paths.AckPath);
            SandboxRuntimeTempSlotHandoffFiles.TryDelete(paths.CommitPath);
            SandboxDiagnosticLog.Event("runtime-tmp-slot-handoff", $"handoff-failed slot={slotIndex}");
            return SandboxRuntimeTempSlotHandoffOutcome.Failed;
        }

        SandboxDiagnosticLog.Event("runtime-tmp-slot-handoff", $"handoff-committed slot={slotIndex} nonce={nonce}");
        return SandboxRuntimeTempSlotHandoffOutcome.HandedOff;
    }
}