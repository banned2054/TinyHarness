using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text.Json;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         槽位目录的 64 位卷序列号与 128 位文件标识（拆成 high/low 两个 <see cref="ulong" />，
///         避免直接序列化 <see cref="UInt128" />）。记录它使"复用的仍是租约描述的那个目录"可被证明：池在复用
///         既有目录前把记录中的身份与重捕获身份逐项比对（记录不带身份时无从比对，不比较），诊断与取证也使用它。
///     </para>
///     <para>
///         The 64-bit volume serial number and 128-bit file identifier of a slot directory, split into high and low
///         <see cref="ulong" /> halves so <see cref="UInt128" /> is never serialized directly. Recording it makes
///         "the reused directory is still the one the lease describes" provable: before reusing an existing directory
///         the pool compares the recorded identity field by field with a freshly captured one (a record without
///         identities has nothing to compare), and diagnostics and forensics use it as well.
///     </para>
/// </summary>
internal sealed record SandboxRuntimeTempSlotDirectoryIdentity(
    ulong VolumeSerialNumber,
    ulong FileIdHigh,
    ulong FileIdLow);

/// <summary>
///     <para>
///         单个槽位的落盘租约记录：schema 版本、槽位索引、状态字符串、该槽位永久 capability SID、两个目录的
///         128 位身份、owner 进程身份（PID + 创建时间）、开机周期标识、记录时刻与被保留时的原因。宿主只在持
///         槽位锁时写入本记录。
///     </para>
///     <para>
///         The on-disk lease record of one slot: schema version, slot index, state string, the slot's permanently
///         persisted capability SID, the 128-bit identities of both directories, the owner process identity
///         (PID plus creation time), the boot identifier, the recording instant, and the retention reason. The host
///         writes this record only while holding the slot lock.
///     </para>
/// </summary>
internal sealed record SandboxRuntimeTempSlotLeaseRecord
{
    public int SchemaVersion { get; init; } = 1;

    public int SlotIndex { get; init; }

    public string State { get; init; } = "";

    public string CapabilitySid { get; init; } = "";

    public SandboxRuntimeTempSlotDirectoryIdentity? SlotRoot { get; init; }

    public SandboxRuntimeTempSlotDirectoryIdentity? WritableDirectory { get; init; }

    public int? OwnerProcessId { get; init; }

    public long? OwnerCreationTimeUtcFileTime { get; init; }

    public int? BootId { get; init; }

    public long? RecordedTickCount64 { get; init; }

    public string? RetainedReason { get; init; }

    public string RecordedAtUtc { get; init; } = "";
}

/// <summary>
///     <para>读取到的租约记录状态：文件缺失、可用，或损坏（必须按保留态处理）。</para>
///     <para>The status of a read lease record: missing, usable, or corrupt (which must be handled as retained).</para>
/// </summary>
internal enum SandboxRuntimeTempSlotLeaseRecordStatus
{
    Missing,
    Valid,
    Corrupt
}

/// <summary>
///     <para>
///         一次租约读取的完整结果：状态、解析后的记录（仅 <see cref="SandboxRuntimeTempSlotLeaseRecordStatus.Valid" />
///         时非空）、解析出的状态枚举与损坏原因。
///     </para>
///     <para>
///         The complete result of one lease read: the status, the parsed record (non-null only for
///         <see cref="SandboxRuntimeTempSlotLeaseRecordStatus.Valid" />), the parsed state enum, and the corruption
///         reason.
///     </para>
/// </summary>
internal sealed record SandboxRuntimeTempSlotLeaseReadResult(
    SandboxRuntimeTempSlotLeaseRecordStatus Status,
    SandboxRuntimeTempSlotLeaseRecord?      Record,
    SandboxRuntimeTempSlotState?            State,
    string?                                 CorruptionReason)
{
    internal static readonly SandboxRuntimeTempSlotLeaseReadResult Missing =
        new(SandboxRuntimeTempSlotLeaseRecordStatus.Missing, null, null, null);

    internal static SandboxRuntimeTempSlotLeaseReadResult Valid(
        SandboxRuntimeTempSlotLeaseRecord record, SandboxRuntimeTempSlotState state) =>
        new(SandboxRuntimeTempSlotLeaseRecordStatus.Valid, record, state, null);

    internal static SandboxRuntimeTempSlotLeaseReadResult Corrupt(string reason) =>
        new(SandboxRuntimeTempSlotLeaseRecordStatus.Corrupt, null, null, reason);
}

/// <summary>
///     <para>
///         租约存储的 I/O 失败包装异常：保留卷级 Win32 错误码，使上层能区分"共享存储根整体不可用"与"本槽位替换或
///         加锁冲突"。
///     </para>
///     <para>
///         The I/O failure wrapper of the lease store: it preserves the Win32 error code so callers can tell "the shared
///         storage root is unavailable as a whole" apart from "this slot's replacement or locking conflict".
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         错误码落在 <c>1..0xFFFF</c> 时，<see cref="Exception.HResult" /> 被设置为 Win32 facility 形态
///         （<c>0x80070000 | code</c>），原始异常保留在 <see cref="Exception.InnerException" /> 链上；错误码不在该范围
///         内时 <see cref="Win32Error" /> 为 null，语义与普通 <see cref="IOException" /> 相同。
///     </para>
///     <para>
///         When the code is within <c>1..0xFFFF</c>, <see cref="Exception.HResult" /> is set to the Win32 facility form
///         (<c>0x80070000 | code</c>) and the original failure stays on the
///         <see cref="Exception.InnerException" /> chain; otherwise <see cref="Win32Error" /> is null and the semantics
///         match a plain <see cref="IOException" />.
///     </para>
/// </remarks>
internal sealed class SandboxRuntimeTempSlotStorageIOException : IOException
{
    private const int MaximumChainDepth = 16;

    // Win32 facility：只有形如 0x8007xxxx 的 HResult 低 16 位才可信，COR_E_IO 等托管错误码不得被当成 Win32 码。
    private const int Win32FacilityMask    = unchecked((int)0xFFFF_0000);
    private const int Win32FacilityHResult = unchecked((int)0x8007_0000);

    /// <summary>
    ///     <para>用消息、可选的 Win32 错误码与原始内部异常构造；非法错误码按"无错误码"处理。</para>
    ///     <para>
    ///         Builds the exception from a message, an optional Win32 error code, and the original inner exception; an
    ///         out-of-range code is treated as no code.
    ///     </para>
    /// </summary>
    internal SandboxRuntimeTempSlotStorageIOException(
        string message, int? win32Error, Exception? innerException = null)
        : base(message, innerException)
    {
        Win32Error = win32Error is >= 1 and <= 0xFFFF ? win32Error : null;
        if (Win32Error is { } code) HResult = Win32FacilityHResult | code;
    }

    /// <summary>
    ///     <para>包装时保留下来的 Win32 错误码；无法确定为合法 Win32 码时为 null。</para>
    ///     <para>The Win32 error code preserved by the wrapper; null when no valid Win32 code could be determined.</para>
    /// </summary>
    internal int? Win32Error { get; }

    /// <summary>
    ///     <para>
    ///         从异常链推导 Win32 错误码：优先取 <see cref="Win32Exception.NativeErrorCode" />，否则只取 Win32 facility
    ///         形态 <see cref="Exception.HResult" /> 的低 16 位；遍历有界，避免异常链自引用时无法结束。
    ///     </para>
    ///     <para>
    ///         Derives a Win32 error code from an exception chain: it prefers
    ///         <see cref="Win32Exception.NativeErrorCode" /> and otherwise takes the low 16 bits of a Win32-facility
    ///         <see cref="Exception.HResult" /> only. The walk is bounded so a self-referential chain cannot loop.
    ///     </para>
    /// </summary>
    internal static int? DeriveWin32Error(Exception? exception)
    {
        var current = exception;
        for (var depth = 0; current is not null && depth < MaximumChainDepth; depth++)
        {
            if (current is Win32Exception { NativeErrorCode: >= 1 and <= 0xFFFF } win32Exception)
                return win32Exception.NativeErrorCode;

            if ((current.HResult & Win32FacilityMask) == Win32FacilityHResult)
            {
                var code = current.HResult & 0xFFFF;
                if (code != 0) return code;
            }

            current = current.InnerException;
        }

        return null;
    }

    /// <summary>
    ///     <para>把可选的 Win32 错误码格式化为诊断文本；没有可推导的错误码时为 <c>unknown</c>。</para>
    ///     <para>
    ///         Formats an optional Win32 error code for diagnostics; yields <c>unknown</c> when none can be derived.
    ///     </para>
    /// </summary>
    internal static string DescribeWin32Error(int? win32Error) =>
        win32Error is { } code ? code.ToString(CultureInfo.InvariantCulture) : "unknown";
}

/// <summary>
///     <para>
///         槽位租约记录的持久化口：跨进程独占锁、容错读取、原子替换写入与记录构造。锁文件以
///         <see cref="FileShare.None" /> 打开并在整段租约期间持有，进程崩溃时由 OS 关闭句柄即释放；记录写入
///         先落同目录临时文件，再用 POSIX 语义原子替换（不支持时降级标准覆盖移动），瞬态冲突有界重试。
///     </para>
///     <para>
///         The persistence port for slot lease records: cross-process exclusive locks, tolerant reads, atomic
///         replace writes, and record construction. The lock file is opened with <see cref="FileShare.None" /> and
///         held for the whole lease, so a crashed process releases it when the OS closes the handle; records are
///         written to a sibling temporary file and then atomically replaced with POSIX semantics (falling back to a
///         plain overwriting move), with bounded retries on transient conflicts.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         所有成员都在拒读刷新门之外调用：租约读写不获取任何拒读刷新门，因此池等待与刷新互不阻塞。读取只把
///         明确的文件/目录缺失视为"无记录"，其余 I/O 或 JSON 故障一律按损坏处理，由池落保留态而不是当成可用槽位。
///     </para>
///     <para>
///         Every member runs outside the deny-read refresh gate: lease reads and writes never acquire it, so pool
///         waiting and refreshes never block each other. Only an explicit missing file or directory counts as
///         "no record"; any other I/O or JSON failure is reported as corrupt so the pool retains the slot instead of
///         treating it as usable.
///     </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class SandboxRuntimeTempSlotLeaseStore
{
    /// <summary>
    ///     <para>当前租约记录 schema 版本；读到的版本不等于它即视为损坏并保留槽位。</para>
    ///     <para>
    ///         The current lease record schema version; any other version read from disk counts as corruption and
    ///         retains the slot.
    ///     </para>
    /// </summary>
    internal const int CurrentSchemaVersion = 1;

    private static readonly int[] ReplaceRetryDelaysMs = [15, 30, 60, 100, 150];
    private static readonly int[] ReadRetryDelaysMs    = [15, 30, 60, 100];

    /// <summary>
    ///     <para>
    ///         尝试取得槽位跨进程独占锁；锁已被其他持有者占用时返回 null 并输出 Win32 错误码，其他打开失败
    ///         包装成带路径与 Win32 错误码的 <see cref="SandboxRuntimeTempSlotStorageIOException" />。返回的流必须在
    ///         整段租约期间保持未释放。
    ///     </para>
    ///     <para>
    ///         Tries to acquire the slot's cross-process exclusive lock; returns null with the Win32 error code when
    ///         another holder owns it, and wraps any other open failure in a
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" /> carrying the path and the Win32 error code. The
    ///         returned stream must stay undisposed for the whole lease.
    ///     </para>
    /// </summary>
    internal static FileStream? TryAcquireLock(string sandboxHome, int slotIndex, out int win32Error)
    {
        var lockPath = SandboxRuntimeTempSlotLayout.LockPath(sandboxHome, slotIndex);
        win32Error = 0;
        try
        {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                                  bufferSize: 1, FileOptions.None);
        }
        catch (IOException ex) when (IsSharingConflict(ex))
        {
            win32Error = ex.HResult & 0xFFFF;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 共享/锁冲突以外的打开失败同样按共享根语义包装：保留可推导的 Win32 码，避免外层只看 COR_E_IO。
            var derivedWin32Error = SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(ex);
            throw new SandboxRuntimeTempSlotStorageIOException(
                $"Cannot open the cross-process lock of the runtime temp slot '{lockPath}' " +
                $"(Win32 error {SandboxRuntimeTempSlotStorageIOException.DescribeWin32Error(derivedWin32Error)}): " +
                ex.Message,
                derivedWin32Error, ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         读取指定槽位的租约记录：文件或元数据目录缺失返回无记录；瞬态共享冲突有界重试；JSON 损坏、
    ///         schema 版本未知、槽位索引不符或状态/能力 SID 不可解析一律返回损坏结果，绝不返回"看起来可用"。
    ///     </para>
    ///     <para>
    ///         Reads the lease record of one slot: a missing file or metadata directory reports no record, transient
    ///         sharing conflicts retry within bounds, and corrupt JSON, an unknown schema version, a mismatched slot
    ///         index, or an unparsable state or capability SID all report corruption instead of a seemingly usable
    ///         record.
    ///     </para>
    /// </summary>
    internal static async Task<SandboxRuntimeTempSlotLeaseReadResult> ReadAsync(
        string sandboxHome, int slotIndex, CancellationToken cancellationToken)
    {
        var leasePath = SandboxRuntimeTempSlotLayout.LeasePath(sandboxHome, slotIndex);
        string content;
        for (var attempt = 0;; attempt++)
        {
            try
            {
                // 共享 Read|Delete：持锁者的原子替换与并发诊断读取都不会被对方的句柄阻塞。
                await using var stream = new FileStream(
                    leasePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
                content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return SandboxRuntimeTempSlotLeaseReadResult.Missing;
            }
            catch (Exception ex) when (attempt < ReadRetryDelaysMs.Length && IsTransientIoFailure(ex))
            {
                await Task.Delay(ReadRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientIoFailure(ex))
            {
                // 瞬态冲突重试耗尽与 JSON/语义损坏区分开：前者通常是另一端长时间持有句柄或访问被拒。
                return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                    $"the lease record stayed unreadable after {ReadRetryDelaysMs.Length + 1} attempts " +
                    $"(sharing/locking conflict or access denial: {ex.GetType().Name}: {ex.Message})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                SandboxDiagnosticLog.Event("runtime-tmp-slot-lease",
                                           $"read-failed slot={slotIndex} type={ex.GetType().Name}");
                return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                    $"the lease record is unreadable ({ex.GetType().Name}: {ex.Message})");
            }
        }

        SandboxRuntimeTempSlotLeaseRecord? record;
        try
        {
            record = JsonSerializer.Deserialize(content,
                                                WindowsSandboxJsonContext.Default.SandboxRuntimeTempSlotLeaseRecord);
        }
        catch (JsonException ex)
        {
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                $"the lease record is not valid JSON ({ex.Message})");
        }

        if (record is null)
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt("the lease record is empty");
        if (record.SchemaVersion != CurrentSchemaVersion)
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                $"unknown lease record schema version {record.SchemaVersion}");
        if (record.SlotIndex != slotIndex)
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                $"the lease record belongs to slot {record.SlotIndex} instead of {slotIndex}");
        if (!TryParseState(record.State, out var state))
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                $"the lease record state '{record.State}' is not a known slot state");

        // 保留态记录可能由损坏恢复写入且不带任何 capability SID（原记录不可信，绝不复用其 SID）；这是读取端对
        // Retained 的唯一豁免，其它状态缺 SID 一律按损坏处理，避免把无法证明身份的槽位当成可用。
        if (!TryParseCapabilitySid(record.CapabilitySid, out _) &&
            state != SandboxRuntimeTempSlotState.Retained)
            return SandboxRuntimeTempSlotLeaseReadResult.Corrupt(
                $"the lease record carries no usable capability SID ('{record.CapabilitySid}')");

        return SandboxRuntimeTempSlotLeaseReadResult.Valid(record, state);
    }

    /// <summary>
    ///     <para>
    ///         原子写入指定槽位的租约记录：先写同目录临时文件，再按 POSIX 语义替换目标（卷/文件系统不支持时
    ///         降级为覆盖移动），瞬态共享/锁冲突在有界重试后仍失败则抛出携带路径与 Win32 错误码的
    ///         <see cref="SandboxRuntimeTempSlotStorageIOException" />。临时文件的清理是尽力而为，不影响写入结论。
    ///     </para>
    ///     <para>
    ///         Atomically writes the lease record of one slot: a sibling temporary file is written first, then the
    ///         destination is replaced with POSIX semantics (falling back to an overwriting move when the volume or
    ///         filesystem does not support it); transient sharing or lock conflicts retry within bounds and finally
    ///         throw a <see cref="SandboxRuntimeTempSlotStorageIOException" /> with the path and Win32 error code.
    ///         Temporary-file cleanup is best effort and never changes the write outcome.
    ///     </para>
    /// </summary>
    /// <exception cref="DirectoryNotFoundException">
    ///     <para>元数据目录不存在：池必须先以容器 ACL 建立它，绝不在此以继承 DACL 现建。</para>
    ///     <para>
    ///         The metadata directory is missing: the pool must create it with the container ACL first, and it is
    ///         never created here with an inherited DACL.
    ///     </para>
    /// </exception>
    /// <exception cref="SandboxRuntimeTempSlotStorageIOException">
    ///     <para>原子替换在重试后仍失败；异常携带目标路径、Win32 错误码与原始异常。</para>
    ///     <para>
    ///         The atomic replace kept failing after retries; the exception carries the destination path, the Win32
    ///         error code, and the original failure.
    ///     </para>
    /// </exception>
    internal static async Task WriteAsync(
        string sandboxHome, int slotIndex, SandboxRuntimeTempSlotLeaseRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var leasePath = SandboxRuntimeTempSlotLayout.LeasePath(sandboxHome, slotIndex);
        var directory = Path.GetDirectoryName(leasePath)!;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(
                $"The runtime temp slot metadata directory '{directory}' is missing; the slot pool must create it " +
                "with the container ACL before writing lease records.");

        var json = JsonSerializer.Serialize(
            record, WindowsSandboxJsonContext.Default.SandboxRuntimeTempSlotLeaseRecord);
        var tempPath = Path.Combine(
            directory, Path.GetFileName(leasePath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            await ReplaceFileAsync(tempPath, leasePath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    ///     <para>构造一条常规租约记录并写入当前开机周期标识、monotonic tick 与 UTC 时间戳。</para>
    ///     <para>
    ///         Builds a regular lease record stamped with the current boot identifier, monotonic tick count, and UTC
    ///         timestamp.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotLeaseRecord CreateRecord(
        int                             slotIndex,
        SandboxRuntimeTempSlotState     state,
        SecurityIdentifier?             capabilitySid,
        SandboxRuntimeTempSlotIdentity? slotRoot,
        SandboxRuntimeTempSlotIdentity? writableDirectory,
        SandboxElevatedProcessIdentity? owner,
        string?                         retainedReason) =>
        new()
        {
            SchemaVersion               = CurrentSchemaVersion,
            SlotIndex                   = slotIndex,
            State                       = state.ToString(),
            CapabilitySid               = capabilitySid?.Value ?? "",
            SlotRoot                    = ToDirectoryIdentity(slotRoot),
            WritableDirectory           = ToDirectoryIdentity(writableDirectory),
            OwnerProcessId              = owner?.ProcessId,
            OwnerCreationTimeUtcFileTime = owner?.CreationTimeUtcFileTime,
            BootId                      = SandboxProvisionLeaseStore.TryReadSystemBootId(),
            RecordedTickCount64         = Environment.TickCount64,
            RetainedReason              = retainedReason,
            RecordedAtUtc               = FormatUtcNow()
        };

    /// <summary>
    ///     <para>
    ///         构造一条保留态记录：沿用既有记录中已证明的目录身份、owner 与 capability SID（若有），但刷新
    ///         时间戳、开机周期与保留原因。既有记录损坏时 <paramref name="existing" /> 传 null，此时写入的
    ///         SID 为空并只以 <paramref name="capabilitySid" /> 为准。
    ///     </para>
    ///     <para>
    ///         Builds a retained record: keeps the directory identities, owner, and capability SID proven by the
    ///         existing record (when present) while refreshing the timestamp, boot identifier, and retention
    ///         reason. Pass null <paramref name="existing" /> for a corrupt record; the written SID is then empty and
    ///         only <paramref name="capabilitySid" /> applies.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         保留态允许 capability SID 为空：损坏记录既不可信也不可复用，写入端因此只在能证明时才保留 SID，
    ///         读取端仅对 <see cref="SandboxRuntimeTempSlotState.Retained" /> 豁免"SID 必须可解析"，其它状态仍
    ///         fail-closed。
    ///     </para>
    ///     <para>
    ///         A retained record may carry an empty capability SID: a corrupt record is neither trusted nor reused, so
    ///         the writer keeps the SID only when it can be proven, and the reader exempts only
    ///         <see cref="SandboxRuntimeTempSlotState.Retained" /> from the "SID must parse" rule while every other
    ///         state still fails closed.
    ///     </para>
    /// </remarks>
    internal static SandboxRuntimeTempSlotLeaseRecord CreateRetainedRecord(
        int                                  slotIndex,
        string                               retainedReason,
        SandboxRuntimeTempSlotLeaseRecord?   existing,
        SecurityIdentifier?                  capabilitySid) =>
        new()
        {
            SchemaVersion               = CurrentSchemaVersion,
            SlotIndex                   = slotIndex,
            State                       = SandboxRuntimeTempSlotState.Retained.ToString(),
            CapabilitySid               = capabilitySid?.Value ?? existing?.CapabilitySid ?? "",
            SlotRoot                    = existing?.SlotRoot,
            WritableDirectory           = existing?.WritableDirectory,
            OwnerProcessId              = existing?.OwnerProcessId,
            OwnerCreationTimeUtcFileTime = existing?.OwnerCreationTimeUtcFileTime,
            BootId                      = SandboxProvisionLeaseStore.TryReadSystemBootId(),
            RecordedTickCount64         = Environment.TickCount64,
            RetainedReason              = retainedReason,
            RecordedAtUtc               = FormatUtcNow()
        };

    /// <summary>
    ///     <para>按状态名大小写敏感解析枚举；数值字符串与未定义值一律拒绝。</para>
    ///     <para>
    ///         Parses the state enum from its name case-sensitively; numeric strings and undefined values are
    ///         rejected.
    ///     </para>
    /// </summary>
    internal static bool TryParseState(string? text, out SandboxRuntimeTempSlotState state)
    {
        state = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!Enum.TryParse(text, ignoreCase: false, out state)) return false;

        // 只接受状态名的精确形态：Enum.TryParse 也接受 "0" 之类的数值字符串，落盘契约不允许这种形态。
        return string.Equals(Enum.GetName(state), text, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>解析 capability SID 文本；空白、非法 SID 或宽泛/特殊主体一律拒绝。</para>
    ///     <para>
    ///         Parses capability SID text; blank values, malformed SIDs, and overly broad or special principals are
    ///         rejected.
    ///     </para>
    /// </summary>
    internal static bool TryParseCapabilitySid(string? text, out SecurityIdentifier? sid)
    {
        sid = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try
        {
            sid = new SecurityIdentifier(text.Trim());
        }
        catch (ArgumentException)
        {
            return false;
        }

        if (SandboxRuntimeTempSlotAclSpec.IsOverlyBroad(sid))
        {
            sid = null;
            return false;
        }

        return true;
    }

    /// <summary>
    ///     <para>把槽位目录身份拆成 64 位卷序列号与 128 位文件标识的 high/low 两段。</para>
    ///     <para>
    ///         Splits a slot directory identity into the 64-bit volume serial number and the high/low halves of the
    ///         128-bit file identifier.
    ///     </para>
    /// </summary>
    internal static SandboxRuntimeTempSlotDirectoryIdentity? ToDirectoryIdentity(
        SandboxRuntimeTempSlotIdentity? identity) =>
        identity is null
            ? null
            : new SandboxRuntimeTempSlotDirectoryIdentity(identity.VolumeSerialNumber,
                                                          (ulong)(identity.FileId >> 64), (ulong)identity.FileId);

    /// <summary>
    ///     <para>按统一格式生成记录时间戳（UTC，秒精度，带 <c>Z</c>）。</para>
    ///     <para>Produces the record timestamp in the shared format (UTC, second precision, trailing <c>Z</c>).</para>
    /// </summary>
    internal static string FormatUtcNow() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static async Task ReplaceFileAsync(
        string tempPath, string destinationPath, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(tempPath, destinationPath, overwrite: true);
            return;
        }

        var usePosixRename = true;
        for (var attempt = 0;; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (usePosixRename)
            {
                if (SandboxRuntimeTempSlotNative.TryReplaceFilePosix(tempPath, destinationPath, out var win32Error))
                    return;

                if (win32Error is SandboxRuntimeTempSlotNative.ErrorInvalidFunction or
                    SandboxRuntimeTempSlotNative.ErrorNotSupported or
                    SandboxRuntimeTempSlotNative.ErrorInvalidParameter)
                {
                    // 卷/文件系统不支持 POSIX 重命名时降级到标准覆盖移动，并沿用同一有界重试循环。
                    usePosixRename = false;
                }
                else if (IsTransientReplaceWin32Error(win32Error) && attempt < ReplaceRetryDelaysMs.Length)
                {
                    await Task.Delay(ReplaceRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }
                else
                {
                    throw new SandboxRuntimeTempSlotStorageIOException(
                        $"Cannot atomically replace the runtime temp slot lease record '{destinationPath}' " +
                        $"(Win32 error {win32Error}).",
                        win32Error, new Win32Exception(win32Error));
                }
            }

            try
            {
                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (IsTransientIoFailure(ex) && attempt < ReplaceRetryDelaysMs.Length)
            {
                await Task.Delay(ReplaceRetryDelaysMs[attempt], cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 降级移动的失败同样保留可推导的 Win32 码：卷级故障必须能被外层分类器识别，而不是只剩 COR_E_IO。
                var win32Error = SandboxRuntimeTempSlotStorageIOException.DeriveWin32Error(ex);
                throw new SandboxRuntimeTempSlotStorageIOException(
                    $"Cannot replace the runtime temp slot lease record '{destinationPath}' " +
                    $"(Win32 error {SandboxRuntimeTempSlotStorageIOException.DescribeWin32Error(win32Error)}): " +
                    ex.Message,
                    win32Error, ex);
            }
        }
    }

    private static bool IsTransientReplaceWin32Error(int win32Error) =>
        win32Error is SandboxRuntimeTempSlotNative.ErrorSharingViolation or
            SandboxRuntimeTempSlotNative.ErrorLockViolation or
            SandboxRuntimeTempSlotNative.ErrorAccessDenied;

    private static bool IsTransientIoFailure(Exception ex)
    {
        if (ex is UnauthorizedAccessException) return true;
        if (ex is not IOException io) return false;
        var win32Error = io.HResult & 0xFFFF;
        return IsSharingConflict(io) || win32Error == SandboxRuntimeTempSlotNative.ErrorAccessDenied;
    }

    private static bool IsSharingConflict(IOException ex) =>
        (ex.HResult & 0xFFFF) is SandboxRuntimeTempSlotNative.ErrorSharingViolation or
            SandboxRuntimeTempSlotNative.ErrorLockViolation;

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException
                                      or UnauthorizedAccessException)
        {
        }
    }
}
