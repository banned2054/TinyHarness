using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     <para>
///         受管 NuGet scratch 的可信代际记录：绑定规范 home 路径、容器 128 位身份、当前受管组代际与有界的历史
///         代际，并把“已记录的迁移意图”与“已完成迁移”分成独立可选字段。provisioning 刷新只有在本记录证明
///         磁盘上的非管理主体恰好属于某条历史代时，才允许把旧代 DACL 迁移到当前模板；记录缺失、损坏、home
///         不符或容器身份不符一律视为不可证明。
///     </para>
///     <para>
///         The trusted generation record of the managed NuGet scratch: it binds the canonical home path, the
///         container's 128-bit identity, the current managed-group generation, and a bounded history of previous
///         generations, with separate optional fields for a recorded migration intent and a completed migration.
///         The provisioning refresh migrates an old-generation DACL to the current template only when this record
///         proves the on-disk non-management principals exactly match a recorded previous generation; a missing,
///         corrupt, home-mismatched, or identity-mismatched record is never proof.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         记录落在 <c>&lt;sandboxHome&gt;\nuget-scratch\.generation.json</c>：名称不是 64 位十六进制 key，刷新枚举
///         会跳过它，绝不按 key 目录处理。文件由同一受管句柄边界创建并写受保护显式 DACL，沙箱写主体在容器上
///         被拒写，因此记录只能由宿主写入。读写 API 假定调用方已持有按 home 键控的拒读刷新门，本类型不自行取门。
///     </para>
///     <para>
///         The record lives at <c>&lt;sandboxHome&gt;\nuget-scratch\.generation.json</c>: its name is not a 64-character
///         hex key, so the refresh enumeration skips it and never treats it as a key directory. The file is created
///         inside the same managed-handle boundary with a protected explicit DACL, and sandbox write principals are
///         denied writes on the container, so only the host can write it. The read/write APIs assume the caller already
///         deny-read refresh gate; this type never acquires the gate itself.
///     </para>
/// </remarks>
internal sealed record SandboxManagedScratchGenerationRecord
{
    /// <summary>
    ///     <para>当前记录 schema 版本；未知版本按记录不可信处理。</para>
    ///     <para>The current record schema version; an unknown version makes the record untrusted.</para>
    /// </summary>
    internal const int CurrentSchemaVersion = 1;

    /// <summary>
    ///     <para>历史代际的上界：超出时只保留最近若干代，避免记录无限增长。</para>
    ///     <para>The upper bound of previous generations: older entries beyond it are dropped so the record stays bounded.</para>
    /// </summary>
    internal const int MaximumPreviousGenerations = 8;

    /// <summary>
    ///     <para>最大合法当前代；读取端仍接受该值，推进端到达后必须拒绝再次递增。</para>
    ///     <para>The largest legal current generation; reads still accept it, while advancement must refuse another increment.</para>
    /// </summary>
    internal const int MaximumCurrentGeneration = int.MaxValue - 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    /// <summary>
    ///     <para>规范化的最终 home 路径（去尾分隔符），比较时大小写不敏感。</para>
    ///     <para>The canonical final home path with the trailing separator removed, compared case-insensitively.</para>
    /// </summary>
    public string HomePath { get; init; } = "";

    public ulong? ContainerVolumeSerialNumber { get; init; }

    public ulong? ContainerFileIdHigh { get; init; }

    public ulong? ContainerFileIdLow { get; init; }

    /// <summary>
    ///     <para>当前受管组代际编号；空共享组集合（宿主专用骨架）同样占用一个代际。</para>
    ///     <para>The current managed-group generation ordinal; the empty shared-group set (host-only skeleton) also takes one generation.</para>
    /// </summary>
    public int CurrentGeneration { get; init; }

    /// <summary>
    ///     <para>当前代际的共享受管组 SID；空数组表示宿主专用骨架代。</para>
    ///     <para>The shared managed-group SIDs of the current generation; an empty array means the host-only skeleton generation.</para>
    /// </summary>
    public string[] CurrentSharedGroupSids { get; init; } = [];

    /// <summary>
    ///     <para>有界的历史代际，最近的一代在末尾，最多 <see cref="MaximumPreviousGenerations" /> 条。</para>
    ///     <para>The bounded previous generations, the most recent last, at most <see cref="MaximumPreviousGenerations" /> entries.</para>
    /// </summary>
    public SandboxManagedScratchGenerationEntry[] PreviousGenerations { get; init; } = [];

    /// <summary>
    ///     <para>已记录的迁移意图所指历史代；null 表示没有待完成的迁移意图。</para>
    ///     <para>The history generation named by a recorded migration intent; null means no pending migration intent.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MigrationIntentGeneration { get; init; }

    /// <summary>
    ///     <para>已记录的迁移意图主体集合；必须与 <see cref="MigrationIntentGeneration" /> 同时存在或同时为空。</para>
    ///     <para>The principals named by a recorded migration intent; present exactly when <see cref="MigrationIntentGeneration" /> is present.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MigrationIntentSharedGroupSids { get; init; }

    /// <summary>
    ///     <para>已完成迁移的历史代；null 表示尚未记录完成证据。</para>
    ///     <para>The history generation whose migration was completed; null means no completion evidence is recorded.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MigrationCompletedGeneration { get; init; }

    /// <summary>
    ///     <para>已完成迁移的主体集合；必须与 <see cref="MigrationCompletedGeneration" /> 同时存在或同时为空。</para>
    ///     <para>The principals whose migration was completed; present exactly when <see cref="MigrationCompletedGeneration" /> is present.</para>
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MigrationCompletedSharedGroupSids { get; init; }

    public string RecordedAtUtc { get; init; } = "";
}

/// <summary>
///     <para>
///         一条历史代际：代际编号、该代的共享受管组 SID 集合与该代记录时刻。旧代 DACL 迁移只承认与某条历史
///         代集合相等的观测主体集合。
///     </para>
///     <para>
///         One previous generation: its ordinal, the shared managed-group SID set of that generation, and when it was
///         recorded. Old-generation DACL migration only accepts an observed principal set equal to one of these.
///     </para>
/// </summary>
internal sealed record SandboxManagedScratchGenerationEntry(
    int Generation,
    string[] SharedGroupSids,
    string RecordedAtUtc);

/// <summary>
///     <para>代际记录的读取状态：文件缺失、可信，或不可信（损坏、未知版本、home 或容器身份不符）。</para>
///     <para>The read status of a generation record: missing, trusted, or untrusted (corrupt, unknown version, or bound to another home/container).</para>
/// </summary>
internal enum SandboxManagedScratchGenerationRecordStatus
{
    Missing,
    Valid,
    Untrusted
}

/// <summary>
///     <para>
///         一次代际记录读取的完整结果：状态、可信时的记录与不可信时的原因。原因文本可直接进入问题列表，也用于
///         诊断事件，绝不携带未解释的空值。
///     </para>
///     <para>
///         The complete result of one generation-record read: the status, the record when trusted, and the reason when
///         untrusted. The reason text can go straight into a problem list or a diagnostic event and never carries an
///         unexplained empty value.
///     </para>
/// </summary>
internal sealed record SandboxManagedScratchGenerationRecordReadResult(
    SandboxManagedScratchGenerationRecordStatus Status,
    SandboxManagedScratchGenerationRecord?      Record,
    string?                                     Reason,
    bool                                        RequiresUpgrade = false)
{
    internal static readonly SandboxManagedScratchGenerationRecordReadResult Missing =
        new(SandboxManagedScratchGenerationRecordStatus.Missing, null, null);

    internal static SandboxManagedScratchGenerationRecordReadResult Valid(
        SandboxManagedScratchGenerationRecord record, bool requiresUpgrade = false) =>
        new(SandboxManagedScratchGenerationRecordStatus.Valid, record, null, requiresUpgrade);

    internal static SandboxManagedScratchGenerationRecordReadResult Untrusted(string reason) =>
        new(SandboxManagedScratchGenerationRecordStatus.Untrusted, null, reason);
}

/// <summary>
///     <para>
///         代际记录文件的受管安全边界：owner、DACL 保护标志与显式 ACE 列表都来自已验证的容器模板，记录文件
///         的读取与原子写入都只在该边界内通过句柄相对打开完成。
///     </para>
///     <para>
///         The managed security boundary of the generation-record file: the owner, DACL-protection flag, and
///         explicit ACE list come from the validated container template, and both reads and atomic writes open the
///         record only through a handle-relative operation inside that boundary.
///     </para>
/// </summary>
internal sealed record SandboxManagedScratchGenerationRecordSecurity(
    SecurityIdentifier                                      Owner,
    bool                                                    DaclProtected,
    IReadOnlyList<SandboxRuntimeTempSlotNative.RawAclEntry> DaclEntries,
    IReadOnlyList<SandboxRuntimeTempSlotNative.RawAclEntry> LegacyInheritedDaclEntries);

/// <summary>
///     <para>
///         旧代迁移的可证明结论：仅 <see cref="Proven" /> 允许重建；其余取值让调用方区分"观测集合为空（骨架）"、
///         "记录中没有该代"与"观测集合混入当前代 SID"，便于把真实原因写进问题与诊断。
///     </para>
///     <para>
///         The provability verdict for old-generation migration: only <see cref="Proven" /> allows a rebuild; the other
///         values let callers distinguish "the observed set is empty (skeleton)", "the record has no such generation",
///         and "the observed set mixes in current-generation SIDs", so problems and diagnostics carry the real reason.
///     </para>
/// </summary>
internal enum SandboxManagedScratchGenerationProof
{
    Proven,
    EmptyObserved,
    NoRecordedGeneration,
    OverlapsCurrentGeneration
}

/// <summary>
///     <para>
///         代际记录的落盘与可信校验：原子写入（同目录唯一临时文件 + 覆盖移动）、共享读取、schema/home/容器身份
///         与 SID 形态校验，以及把当前受管组推成新一代并截断历史。所有 API 假定调用方已持 home 门。
///     </para>
///     <para>
///         Persistence and trust validation of the generation record: atomic writes (a unique sibling temporary file
///         followed by an overwriting move), shared reads, schema/home/container-identity and SID-shape checks, and
///         promotion of the current managed groups into a new generation with bounded history. Every API assumes the
///         caller already holds the home gate.
///     </para>
/// </summary>
[SupportedOSPlatform("windows")]
internal static class SandboxManagedScratchGenerationRecordStore
{
    /// <summary>
    ///     <para>记录文件名：含点且不是 key 形态，刷新枚举因此跳过它。</para>
    ///     <para>The record file name: it contains a dot and is not key-shaped, so the refresh enumeration skips it.</para>
    /// </summary>
    internal const string RecordFileName = ".generation.json";

    private const int MaximumRecordBytes = 128 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false,
                                                          throwOnInvalidBytes: true);

    /// <summary>
    ///     <para>
    ///         返回某个容器目录内的代际记录路径（容器目录本身，而不是 sandbox home）；不检查文件或目录是否存在。
    ///         调用方必须传入已解析的最终容器路径，使 junction/8.3 别名落到同一记录文件。
    ///     </para>
    ///     <para>
    ///         Returns the generation-record path inside one container directory (the container itself, not the
    ///         sandbox home); neither the file nor the directory is required to exist. Callers must pass the resolved
    ///         final container path so junction and 8.3 aliases land on the same record file.
    ///     </para>
    /// </summary>
    internal static string ResolveRecordPath(string containerDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(containerDirectory);
        return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(containerDirectory)), RecordFileName);
    }

    /// <summary>
    ///     <para>
    ///         规范化 home 以便与记录比较：尝试解析最终落点（junction/8.3 别名收敛），解析失败回落词法路径；两者
    ///         都去尾分隔符。
    ///     </para>
    ///     <para>
    ///         Normalizes a home for record comparison: the final location is resolved when possible (converging
    ///         junction and 8.3 aliases) and the lexical path is the fallback; both lose the trailing separator.
    ///     </para>
    /// </summary>
    internal static string NormalizeHome(string sandboxHome)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sandboxHome);
        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sandboxHome));
        var finalPath = SandboxFinalPathResolver.TryGetFinalPath(lexical);
        return string.IsNullOrWhiteSpace(finalPath)
            ? lexical
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(finalPath));
    }

    /// <summary>
    ///     <para>规范化已解析的规范 home（例如组合期由 home 句柄读到的最终路径）：只去尾分隔符。</para>
    ///     <para>Normalizes an already resolved canonical home (for example the final path read from the home handle at composition): trailing separator only.</para>
    /// </summary>
    internal static string NormalizeCanonicalHome(string canonicalPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalPath);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(canonicalPath));
    }

    /// <summary>
    ///     <para>
    ///         从已验证的容器模板生成记录文件的受管安全边界：owner 为宿主，DACL 受保护且只包含管理主体的显式
    ///         完全控制 ACE，沙箱共享主体没有任何读取或写入权限。
    ///     </para>
    ///     <para>
    ///         Builds the record file's managed security boundary from the validated container template: the owner
    ///         is the host, the DACL is protected with explicit full-control ACEs for management only, and sandbox
    ///         shared principals receive no read or write access.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecordSecurity BuildRecordSecurity(
        SandboxManagedNuGetScratchContainerAclSpec containerSpec,
        SandboxRuntimeTempSlotNative.RawSecurity  validatedContainerSecurity)
    {
        ArgumentNullException.ThrowIfNull(containerSpec);
        ArgumentNullException.ThrowIfNull(validatedContainerSecurity);
        ValidateContainerSecuritySnapshot(containerSpec, validatedContainerSecurity);

        var management = new List<SecurityIdentifier> { containerSpec.HostOwner };
        foreach (var sid in containerSpec.ManagementSids)
            if (!management.Any(existing => string.Equals(existing.Value, sid.Value, StringComparison.OrdinalIgnoreCase)))
                management.Add(sid);

        var entries = management.Select(sid => new SandboxRuntimeTempSlotNative.RawAclEntry(
                                          false, sid, SandboxManagedNuGetScratchAcl.ManagementRights,
                                          SandboxRuntimeTempSlotNative.NoInherit))
                                .ToArray();
        var legacyEntries = validatedContainerSecurity.Aces
            .Where(ace => ace.ObjectInherit)
            .Select(ace => new SandboxRuntimeTempSlotNative.RawAclEntry(
                ace.Denied, ace.Sid, ace.Mask, SandboxRuntimeTempSlotNative.NoInherit))
            .ToArray();
        return new SandboxManagedScratchGenerationRecordSecurity(
            containerSpec.HostOwner, DaclProtected: true, entries, legacyEntries);
    }

    /// <summary>
    ///     <para>
    ///         从调用方已验证的容器模板构造记录安全边界，不重新查询容器；旧版文件预期值将可继承到普通文件的
    ///         ACE 投影为叶文件形态，清除传播标志但保留 SID 与完整权限掩码。调用方必须先验证同一容器句柄的契约。
    ///     </para>
    ///     <para>
    ///         Builds the record security boundary from the caller-validated container template without rereading the
    ///         container; expected legacy-file ACEs project entries inherited by regular files to leaf form, clearing
    ///         propagation flags while retaining each SID and complete access mask. Callers must validate the container
    ///         contract on the same handle first.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecordSecurity BuildRecordSecurity(
        SandboxManagedNuGetScratchContainerAclSpec containerSpec)
    {
        ArgumentNullException.ThrowIfNull(containerSpec);
        var management = new List<SecurityIdentifier> { containerSpec.HostOwner };
        foreach (var sid in containerSpec.ManagementSids)
            if (!management.Any(existing => string.Equals(existing.Value, sid.Value, StringComparison.OrdinalIgnoreCase)))
                management.Add(sid);

        var entries = management.Select(sid => new SandboxRuntimeTempSlotNative.RawAclEntry(
                                          false, sid, SandboxManagedNuGetScratchAcl.ManagementRights,
                                          SandboxRuntimeTempSlotNative.NoInherit))
                                .ToArray();
        var legacyEntries = SandboxManagedNuGetScratchAcl.BuildContainerDacl(containerSpec)
            .Where(entry => (entry.Inheritance & SandboxRuntimeTempSlotNative.ObjectInheritAce) != 0)
            .Select(entry => entry with { Inheritance = SandboxRuntimeTempSlotNative.NoInherit })
            .ToArray();
        return new SandboxManagedScratchGenerationRecordSecurity(
            containerSpec.HostOwner, DaclProtected: true, entries, legacyEntries);
    }

    private static void ValidateContainerSecuritySnapshot(
        SandboxManagedNuGetScratchContainerAclSpec       spec,
        SandboxRuntimeTempSlotNative.RawSecurity         security)
    {
        var expected = SandboxManagedNuGetScratchAcl.BuildContainerDacl(spec);
        if (!security.DaclPresent || !security.DaclProtected ||
            !string.Equals(security.Owner.Value, spec.HostOwner.Value, StringComparison.OrdinalIgnoreCase) ||
            security.Aces.Count != expected.Count)
            throw new InvalidDataException("The validated container security snapshot does not match its template.");

        var unmatched = security.Aces.ToList();
        foreach (var wanted in expected)
        {
            var index = unmatched.FindIndex(actual =>
                !actual.Inherited && !actual.InheritOnly && !actual.NoPropagateInherit &&
                actual.Denied == wanted.Denied &&
                string.Equals(actual.Sid.Value, wanted.Sid.Value, StringComparison.OrdinalIgnoreCase) &&
                SandboxRuntimeTempSlotContract.Expand(actual.Mask) ==
                SandboxRuntimeTempSlotContract.Expand(wanted.Mask) &&
                ((actual.ContainerInherit ? SandboxRuntimeTempSlotNative.ContainerInheritAce : 0) |
                 (actual.ObjectInherit ? SandboxRuntimeTempSlotNative.ObjectInheritAce : 0)) == wanted.Inheritance);
            if (index < 0)
                throw new InvalidDataException("The validated container security snapshot does not match its template.");
            unmatched.RemoveAt(index);
        }
    }

    /// <summary>
    ///     <para>
    ///         以已验证容器句柄为边界读取并校验代际记录：先相对打开普通文件并核对类型、非重解析、owner 与
    ///         DACL，再从句柄读取；文件缺失返回缺失，JSON 损坏、未知 schema、home 不符、容器身份不符、SID 形态
    ///         异常、安全不符或代际编号越界（小于 1 或等于 <see cref="int.MaxValue" />）返回不可信原因。
    ///     </para>
    ///     <para>
    ///         Reads and validates the generation record inside a validated container-handle boundary: the record is
    ///         opened relatively as a regular file and its type, non-reparse state, owner, and DACL are checked before
    ///         reading through the handle. A missing file reports missing; corrupt JSON, an unknown schema, a different
    ///         home, a different container identity, a malformed SID, a security mismatch, or an out-of-range generation
    ///         (below 1 or equal to <see cref="int.MaxValue" />) reports an untrusted reason.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecordReadResult TryRead(
        SafeFileHandle containerHandle, string containerPath, string normalizedHome,
        SandboxRuntimeTempSlotIdentity containerIdentity,
        SandboxManagedScratchGenerationRecordSecurity recordSecurity)
    {
        ArgumentNullException.ThrowIfNull(containerHandle);
        ArgumentNullException.ThrowIfNull(containerIdentity);
        ArgumentNullException.ThrowIfNull(recordSecurity);

        var recordPath = ResolveRecordPath(containerPath);
        string content;
        var requiresUpgrade = false;
        SafeFileHandle? recordHandle = null;
        try
        {
            // 全部从已验证的容器句柄相对打开；记录路径只用于诊断，不参与内核解析。
            SandboxRuntimeTempSlotNative.RequireDirectory(containerHandle, containerPath, out _);
            recordHandle = SandboxRuntimeTempSlotNative.OpenChildRegularFile(
                containerHandle, RecordFileName,
                SandboxRuntimeTempSlotNative.ReadControl        | SandboxRuntimeTempSlotNative.FileReadAttributes |
                SandboxRuntimeTempSlotNative.FileReadData       | SandboxRuntimeTempSlotNative.Synchronize,
                out var openError, SandboxRuntimeTempSlotNative.FileShareAll);
            if (recordHandle is null)
            {
                if (openError is SandboxRuntimeTempSlotNative.ErrorFileNotFound or
                                SandboxRuntimeTempSlotNative.ErrorPathNotFound)
                    return SandboxManagedScratchGenerationRecordReadResult.Missing;
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                    $"the generation record could not be opened through the container handle " +
                    $"(Win32 error {openError})");
            }

            var fileInformation = SandboxRuntimeTempSlotNative.RequireRegularFile(recordHandle, recordPath);
            if (fileInformation.NumberOfLinks != 1)
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                    $"the generation record '{recordPath}' has {fileInformation.NumberOfLinks} hard links; exactly one is required");

            if (!TryValidateRecordSecurity(recordHandle, recordPath, recordSecurity, out var securityProblem))
            {
                if (!TryValidateLegacyRecordSecurity(recordHandle, recordPath, recordSecurity,
                                                     out var legacySecurityProblem))
                    return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                        $"{securityProblem}; legacy ACL validation failed: {legacySecurityProblem}");
                requiresUpgrade = true;
            }

            var length = RandomAccess.GetLength(recordHandle);
            if (length > MaximumRecordBytes)
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                    $"the record is larger than {MaximumRecordBytes} bytes");
            content = StrictUtf8.GetString(ReadAllBytesFromHandle(recordHandle, checked((int)length)));
            if (content.Length > 0 && content[0] == '\uFEFF') content = content[1..];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Missing;
        }
        catch (DecoderFallbackException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                "the record is not valid UTF-8");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or IOException or
                                       UnauthorizedAccessException or ArgumentException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"the record is unreadable ({ex.GetType().Name}: {ex.Message})");
        }
        finally
        {
            recordHandle?.Dispose();
        }

        return DeserializeAndValidate(content, normalizedHome, containerIdentity, requiresUpgrade);
    }

    /// <summary>
    ///     <para>
    ///         按路径读取并校验代际记录的兼容入口：仅供既有调用点与取证扰动使用；生产刷新与组合必须改用接收
    ///         已验证容器句柄和安全边界的重载。
    ///     </para>
    ///     <para>
    ///         Compatibility entry point that reads and validates a record by path: it exists for legacy call
    ///         sites and evidence-only mutations; production refresh and composition must use the overload taking
    ///         a validated container handle and security boundary.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecordReadResult TryRead(
        string containerPath, string normalizedHome, SandboxRuntimeTempSlotIdentity containerIdentity)
    {
        ArgumentNullException.ThrowIfNull(containerIdentity);
        var recordPath = ResolveRecordPath(containerPath);
        string content;
        try
        {
            var info = new FileInfo(recordPath);
            if (!info.Exists) return SandboxManagedScratchGenerationRecordReadResult.Missing;
            if (info.Length > MaximumRecordBytes)
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                    $"the record is larger than {MaximumRecordBytes} bytes");

            // 共享读允许另一端（持门的并发诊断读取）与原子替换同时进行；严格 UTF-8 使坏字节直接判为不可信。
            using var stream = new FileStream(recordPath, FileMode.Open, FileAccess.Read,
                                              FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream, StrictUtf8, detectEncodingFromByteOrderMarks: true);
            content = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Missing;
        }
        catch (DecoderFallbackException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                "the record is not valid UTF-8");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"the record is unreadable ({ex.GetType().Name}: {ex.Message})");
        }

        return DeserializeAndValidate(content, normalizedHome, containerIdentity);
    }

    /// <summary>
    ///     <para>
    ///         对已反序列化的代际记录执行全部可信校验；纯内存调用点可用它判定不可信原因而不接触文件系统。
    ///     </para>
    ///     <para>
    ///         Runs every trust check on a deserialized record; pure in-memory call sites can use it to determine
    ///         an untrusted reason without touching the file system.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecordReadResult ValidateTrustedRecord(
        SandboxManagedScratchGenerationRecord record, string normalizedHome,
        SandboxRuntimeTempSlotIdentity containerIdentity)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(containerIdentity);

        if (record.SchemaVersion != SandboxManagedScratchGenerationRecord.CurrentSchemaVersion)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"unknown generation record schema version {record.SchemaVersion}");

        var homeProblem = CompareHomePath(record.HomePath, normalizedHome);
        if (homeProblem is not null)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(homeProblem);
        if (record.ContainerVolumeSerialNumber != containerIdentity.VolumeSerialNumber ||
            record.ContainerFileIdHigh != (ulong)(containerIdentity.FileId >> 64) ||
            record.ContainerFileIdLow != (ulong)containerIdentity.FileId)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                "the record is bound to a different container identity than the current container");

        if (record.CurrentGeneration < 1)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"the record carries an invalid current generation {record.CurrentGeneration}");
        // 读取端仍接受 MaximumCurrentGeneration；只拒绝会让下一次递增回绕的 int.MaxValue。
        if (record.CurrentGeneration == int.MaxValue)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"the record carries the current generation {record.CurrentGeneration}: the generation would " +
                "overflow on the next increment");
        var currentProblem = ValidateSharedSids(record.CurrentSharedGroupSids, "current");
        if (currentProblem is not null)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(currentProblem);
        if (record.PreviousGenerations is null)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                "the record's previous generations are missing");
        if (record.PreviousGenerations.Length > SandboxManagedScratchGenerationRecord.MaximumPreviousGenerations)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                "the record's previous generations exceed the bounded history");

        foreach (var entry in record.PreviousGenerations)
        {
            if (entry is null || entry.Generation < 1 || entry.Generation >= record.CurrentGeneration)
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                    "the record contains an invalid previous generation entry");
            var entryProblem = ValidateSharedSids(entry.SharedGroupSids, $"generation {entry.Generation}");
            if (entryProblem is not null)
                return SandboxManagedScratchGenerationRecordReadResult.Untrusted(entryProblem);
        }

        var markerProblem = ValidateMigrationMarkers(record);
        if (markerProblem is not null)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(markerProblem);

        return SandboxManagedScratchGenerationRecordReadResult.Valid(record);
    }

    private static SandboxManagedScratchGenerationRecordReadResult DeserializeAndValidate(
        string content, string normalizedHome, SandboxRuntimeTempSlotIdentity containerIdentity,
        bool requiresUpgrade = false)
    {
        SandboxManagedScratchGenerationRecord? record;
        try
        {
            record = JsonSerializer.Deserialize(
                content, WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord);
        }
        catch (JsonException ex)
        {
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted(
                $"the record is not valid JSON ({ex.Message})");
        }

        if (record is null)
            return SandboxManagedScratchGenerationRecordReadResult.Untrusted("the record is empty");
        var validated = ValidateTrustedRecord(record, normalizedHome, containerIdentity);
        return validated.Status == SandboxManagedScratchGenerationRecordStatus.Valid && requiresUpgrade
            ? validated with { RequiresUpgrade = true }
            : validated;
    }

    /// <summary>
    ///     <para>
    ///         <see cref="BuildNext" /> 的非抛出形式：当前组集合需要递增而记录已到达
    ///         <see cref="SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration" /> 时返回 false 与原因，
    ///         不构造候选记录，让调用方先记入问题并保留容器与 key 原 ACL。
    ///     </para>
    ///     <para>
    ///         Non-throwing form of <see cref="BuildNext" />: when the current group set requires an increment and the
    ///         record is already at <see cref="SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration" />, it
    ///         returns false with a reason and builds no candidate, so callers can record a problem first and keep
    ///         the original container and key ACLs.
    ///     </para>
    /// </summary>
    internal static bool TryBuildNext(
        SandboxManagedScratchGenerationRecord?       trustedRecord,
        string                                       normalizedHome,
        SandboxRuntimeTempSlotIdentity               containerIdentity,
        IReadOnlyList<SecurityIdentifier>            currentSharedSids,
        out SandboxManagedScratchGenerationRecord?   next,
        out string?                                  failureReason)
    {
        var advanceFailure = CheckAdvanceBounds(trustedRecord, currentSharedSids);
        if (advanceFailure is not null)
        {
            next          = null;
            failureReason = advanceFailure;
            return false;
        }

        next          = BuildNext(trustedRecord, normalizedHome, containerIdentity, currentSharedSids);
        failureReason = null;
        return true;
    }

    /// <summary>
    ///     <para>
    ///         以可信旧记录与当前受管组构造下一条记录：当前组集合不变时保持代际编号与历史；变化时把旧代压入
    ///         历史（最近的一代在末尾并截断到上界）并递增代际编号。到达
    ///         <see cref="SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration" /> 后再次切换直接抛出
    ///         <see cref="InvalidOperationException" />，不写记录也不改 ACL。组集合变化产生的意图只引用旧记录中
    ///         已验证的主体集合，绝不按观察到的 DACL 补造历史。
    ///     </para>
    ///     <para>
    ///         Builds the next record from a trusted previous record and the current managed groups: an unchanged set
    ///         keeps the generation ordinal and history, while a change pushes the old generation into the history
    ///         (most recent last, truncated to the bound) and increments the ordinal. A further switch at
    ///         <see cref="SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration" /> throws
    ///         <see cref="InvalidOperationException" /> before any record write or ACL rewrite. A change records an
    ///         intent referring only to principals already validated in the previous record, never fabricating
    ///         history from an observed DACL.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecord BuildNext(
        SandboxManagedScratchGenerationRecord? trustedRecord,
        string                                  normalizedHome,
        SandboxRuntimeTempSlotIdentity          containerIdentity,
        IReadOnlyList<SecurityIdentifier>       currentSharedSids)
    {
        ArgumentNullException.ThrowIfNull(containerIdentity);
        ArgumentNullException.ThrowIfNull(currentSharedSids);

        var advanceFailure = CheckAdvanceBounds(trustedRecord, currentSharedSids);
        if (advanceFailure is not null)
            throw new InvalidOperationException(
                $"the generation record cannot be advanced: {advanceFailure}");

        var current    = NormalizeSidSet(currentSharedSids.Select(sid => sid.Value));
        var generation = 1;
        var previous   = new List<SandboxManagedScratchGenerationEntry>();
        int?    intentGeneration   = null;
        string[]? intentSids       = null;
        int?    completedGeneration = null;
        string[]? completedSids    = null;
        if (trustedRecord is not null)
        {
            var recordedCurrent = NormalizeSidSet(trustedRecord.CurrentSharedGroupSids);
            if (SetEquals(recordedCurrent, current))
            {
                // 组集合未变化：保持代际编号、历史与迁移证据，绝不因一次无变化的刷新丢弃可迁移的旧代。
                generation = trustedRecord.CurrentGeneration;
                previous.AddRange(trustedRecord.PreviousGenerations);
                intentGeneration    = trustedRecord.MigrationIntentGeneration;
                intentSids          = trustedRecord.MigrationIntentSharedGroupSids?.ToArray();
                completedGeneration = trustedRecord.MigrationCompletedGeneration;
                completedSids       = trustedRecord.MigrationCompletedSharedGroupSids?.ToArray();
            }
            else
            {
                generation = trustedRecord.CurrentGeneration + 1;
                previous.AddRange(trustedRecord.PreviousGenerations);
                previous.Add(new SandboxManagedScratchGenerationEntry(
                                 trustedRecord.CurrentGeneration, recordedCurrent, trustedRecord.RecordedAtUtc));
                intentGeneration    = trustedRecord.CurrentGeneration;
                intentSids          = recordedCurrent;
                completedGeneration = null;
                completedSids       = null;
            }
        }

        // 只保留最近若干代：新代在末尾，历史过长时丢弃最旧条目，记录大小始终有界。
        var trimmed = previous.Count > SandboxManagedScratchGenerationRecord.MaximumPreviousGenerations
            ? previous.Skip(previous.Count - SandboxManagedScratchGenerationRecord.MaximumPreviousGenerations)
                      .ToArray()
            : previous.ToArray();
        return new SandboxManagedScratchGenerationRecord
        {
            SchemaVersion                     = SandboxManagedScratchGenerationRecord.CurrentSchemaVersion,
            HomePath                          = normalizedHome,
            ContainerVolumeSerialNumber       = containerIdentity.VolumeSerialNumber,
            ContainerFileIdHigh               = (ulong)(containerIdentity.FileId >> 64),
            ContainerFileIdLow                = (ulong)containerIdentity.FileId,
            CurrentGeneration                 = generation,
            CurrentSharedGroupSids            = current,
            PreviousGenerations               = trimmed,
            MigrationIntentGeneration         = intentGeneration,
            MigrationIntentSharedGroupSids    = intentSids,
            MigrationCompletedGeneration      = completedGeneration,
            MigrationCompletedSharedGroupSids = completedSids,
            RecordedAtUtc                     = FormatUtcNow()
        };
    }

    /// <summary>
    ///     <para>
    ///         在成功重建某条历史代的 DACL 后记录完成证据；源代与主体集合必须精确匹配已有历史条目，禁止用观测
    ///         到的 DACL 新建历史。返回带完成字段的新记录，意图字段保留以供取证。
    ///     </para>
    ///     <para>
    ///         Records completion evidence after a history generation's DACL was rebuilt: the source generation and
    ///         principal set must exactly match an existing history entry, so an observed DACL can never create new
    ///         history. Returns a new record with completion fields while retaining the intent for forensics.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationRecord MarkMigrationCompleted(
        SandboxManagedScratchGenerationRecord record, int sourceGeneration, IReadOnlyList<string> sourceSharedSids)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(sourceSharedSids);
        var markerProblem = ValidateMigrationMarker(record, sourceGeneration, sourceSharedSids, "completion");
        if (markerProblem is not null) throw new ArgumentException(markerProblem, nameof(sourceGeneration));

        return record with
        {
            MigrationCompletedGeneration      = sourceGeneration,
            MigrationCompletedSharedGroupSids = NormalizeSidSet(sourceSharedSids)
        };
    }

    /// <summary>
    ///     <para>
    ///         判断观测到的非管理主体集合是否可证明为某条历史代：先用完整 SID 集合匹配任一可信历史代，命中即
    ///         证明成立（即使与当前代共享普通组 SID）；匹配失败时才按既有交集分类拒绝混合集合、部分集合与未知
    ///         主体。这覆盖 v5 单组升级到双组时保留普通组、只增加授权组的历史代。
    ///     </para>
    ///     <para>
    ///         Determines whether the observed non-management principals prove a recorded previous generation: the
    ///         complete SID set is first matched against every trusted history entry, and a hit proves the migration
    ///         even when a common group SID also belongs to the current generation. Only after that match fails does
    ///         the existing overlap classification reject mixed, partial, and unknown sets. This covers the v5
    ///         single-group to dual-group upgrade that keeps the ordinary group SID and only adds an authorized group.
    ///     </para>
    /// </summary>
    internal static SandboxManagedScratchGenerationProof ProvePreviousGeneration(
        SandboxManagedScratchGenerationRecord record, IReadOnlyList<string> observedSharedSids)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(observedSharedSids);

        var observed = NormalizeSidSet(observedSharedSids);
        if (observed.Length == 0) return SandboxManagedScratchGenerationProof.EmptyObserved;

        // 历史全量匹配优先：旧单组集合可以是当前双组集合的子集，仍必须作为可信历史代迁移。
        if (record.PreviousGenerations.Any(entry =>
                SetEquals(NormalizeSidSet(entry.SharedGroupSids), observed)))
            return SandboxManagedScratchGenerationProof.Proven;

        var current = NormalizeSidSet(record.CurrentSharedGroupSids);
        if (observed.Any(value => current.Contains(value, StringComparer.OrdinalIgnoreCase)))
            return SandboxManagedScratchGenerationProof.OverlapsCurrentGeneration;

        return SandboxManagedScratchGenerationProof.NoRecordedGeneration;
    }

    /// <summary>
    ///     <para>
    ///         在已验证容器句柄与安全边界内比较并写入候选记录：现有记录不可信时直接抛出，保留取证信息，不覆盖；
    ///         内容未变化且无需升级或强制持久化时返回 false，实际完成原子写入与 flush 后返回 true。
    ///     </para>
    ///     <para>
    ///         Compares and writes a candidate inside the validated container-handle and security boundary: an
    ///         untrusted existing record throws so its evidence is preserved; returns false when unchanged and neither
    ///         upgrade nor forced persistence is required, and true after an atomic write and flush completes.
    ///     </para>
    /// </summary>
    internal static bool WriteIfChanged(
        SafeFileHandle                                   containerHandle,
        string                                           containerPath,
        string                                           normalizedHome,
        SandboxRuntimeTempSlotIdentity                   containerIdentity,
        SandboxManagedScratchGenerationRecord            candidate,
        SandboxManagedScratchGenerationRecordSecurity    recordSecurity,
        bool                                              forcePersistence = false)
    {
        var existing = TryRead(containerHandle, containerPath, normalizedHome, containerIdentity, recordSecurity);
        if (existing.Status == SandboxManagedScratchGenerationRecordStatus.Untrusted)
            throw new InvalidDataException(existing.Reason ?? "the existing generation record is untrusted");
        if (existing is { Status: SandboxManagedScratchGenerationRecordStatus.Valid, Record: { } current } &&
            HasSameGenerationState(current, candidate) && !existing.RequiresUpgrade && !forcePersistence)
            return false;

        Write(containerHandle, containerPath, normalizedHome, containerIdentity, candidate, recordSecurity);
        return true;
    }

    /// <summary>
    ///     <para>
    ///         以已验证容器句柄为边界原子写入代际记录：现有目标必须是普通文件、非重解析且满足 owner/DACL 边界；
    ///         临时文件在同一容器内由该句柄创建并写明受保护 DACL，再通过 <c>FileRenameInfoEx</c> 相对替换目标。
    ///         任何核对失败都在替换前抛出，绝不放宽容器或 key 的 ACL。
    ///     </para>
    ///     <para>
    ///         Atomically writes the generation record inside a validated container-handle boundary: an existing
    ///         target must be a regular, non-reparse file satisfying the owner/DACL boundary; a sibling temporary file
    ///         is created through the same handle with the protected DACL and then relatively replaces the target via
    ///         <c>FileRenameInfoEx</c>. Any failed check throws before replacement and never relaxes container or key
    ///         ACLs.
    ///     </para>
    /// </summary>
    internal static void Write(
        SafeFileHandle                                containerHandle,
        string                                        containerPath,
        string                                        normalizedHome,
        SandboxRuntimeTempSlotIdentity                containerIdentity,
        SandboxManagedScratchGenerationRecord         record,
        SandboxManagedScratchGenerationRecordSecurity recordSecurity)
    {
        ArgumentNullException.ThrowIfNull(containerHandle);
        ArgumentNullException.ThrowIfNull(containerIdentity);
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(recordSecurity);

        var trusted = ValidateTrustedRecord(record, normalizedHome, containerIdentity);
        if (trusted.Status != SandboxManagedScratchGenerationRecordStatus.Valid)
            throw new InvalidDataException(trusted.Reason ?? "the candidate generation record is untrusted");

        var recordPath = ResolveRecordPath(containerPath);
        SafeFileHandle? existing = null;
        try
        {
            SandboxRuntimeTempSlotNative.RequireDirectory(containerHandle, containerPath, out _);
            existing = SandboxRuntimeTempSlotNative.OpenChildRegularFile(
                containerHandle, RecordFileName,
                SandboxRuntimeTempSlotNative.ReadControl | SandboxRuntimeTempSlotNative.FileReadAttributes |
                SandboxRuntimeTempSlotNative.Synchronize,
                out var openError, SandboxRuntimeTempSlotNative.FileShareAll);
            if (existing is null)
            {
                if (openError is not (SandboxRuntimeTempSlotNative.ErrorFileNotFound or
                                      SandboxRuntimeTempSlotNative.ErrorPathNotFound))
                    throw new Win32Exception(openError, $"Cannot inspect the generation record '{recordPath}'.");
            }
            else
            {
                var fileInformation = SandboxRuntimeTempSlotNative.RequireRegularFile(existing, recordPath);
                if (fileInformation.NumberOfLinks != 1)
                    throw new InvalidDataException(
                        $"The generation record '{recordPath}' has {fileInformation.NumberOfLinks} hard links; exactly one is required.");
                if (!TryValidateRecordSecurity(existing, recordPath, recordSecurity, out var securityProblem) &&
                    !TryValidateLegacyRecordSecurity(existing, recordPath, recordSecurity,
                                                     out var legacySecurityProblem))
                    throw new InvalidDataException(
                        $"{securityProblem}; legacy ACL validation failed: {legacySecurityProblem}");
            }
        }
        finally
        {
            existing?.Dispose();
        }

        var bytes = StrictUtf8.GetBytes(JsonSerializer.Serialize(
            record, WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord));
        var tempName = RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var tempPath = Path.Combine(Path.GetDirectoryName(recordPath)!, tempName);
        SafeFileHandle? tempHandle = null;
        var replaced = false;
        try
        {
            tempHandle = SandboxRuntimeTempSlotNative.CreateNewChildFile(
                containerHandle, tempName,
                SandboxRuntimeTempSlotNative.ReadControl        | SandboxRuntimeTempSlotNative.FileReadData |
                SandboxRuntimeTempSlotNative.FileWriteData      | SandboxRuntimeTempSlotNative.FileWriteAttributes |
                SandboxRuntimeTempSlotNative.DeleteAccess       | SandboxRuntimeTempSlotNative.WriteOwner |
                SandboxRuntimeTempSlotNative.GenericWrite       |
                SandboxRuntimeTempSlotNative.Synchronize,
                SandboxRuntimeTempSlotNative.FileShareReadWrite,
                recordSecurity.DaclEntries,
                writeThrough: true);

            // 临时文件是本次写入自己创建的主体：owner 不符时仅修正该文件，绝不触碰容器或 key。
            var ownerResult = SandboxRuntimeTempSlotNative.SetOwner(tempHandle, recordSecurity.Owner);
            if (ownerResult != 0)
                throw new Win32Exception((int)ownerResult, $"Cannot pin the owner of '{tempPath}'.");
            if (!TryValidateRecordSecurity(tempHandle, tempPath, recordSecurity, out var tempSecurityProblem))
                throw new InvalidDataException(tempSecurityProblem!);

            RandomAccess.SetLength(tempHandle, bytes.Length);
            WriteAllBytesToHandle(tempHandle, bytes);
            SandboxRuntimeTempSlotNative.FlushFileBuffers(tempHandle, tempPath);
            if (!SandboxRuntimeTempSlotNative.TryReplaceChildFilePosix(
                    containerHandle, RecordFileName, tempHandle, out var replaceError))
                throw new Win32Exception(replaceError,
                    $"Cannot atomically replace the generation record '{recordPath}' (Win32 error {replaceError}); " +
                    "the generation record could not be persisted.");
            replaced = true;
            SandboxRuntimeTempSlotNative.FlushFileBuffers(tempHandle, recordPath);
        }
        catch
        {
            if (!replaced && tempHandle is not null)
                SandboxRuntimeTempSlotNative.TryMarkDeleteOnClose(tempHandle, out _);
            throw;
        }
        finally
        {
            tempHandle?.Dispose();
        }
    }

    /// <summary>
    ///     <para>
    ///         在记录内容（除记录时刻外）未变化时跳过写入：组合期每次都会确保记录，比较后跳过可避免无意义的
    ///         文件替换；内容变化时原子写入。写入失败原样抛出，由调用方转换为问题或失败。
    ///     </para>
    ///     <para>
    ///         Skips the write when the record content (except the recording instant) is unchanged: composition
    ///         ensures the record on every run, and comparing first avoids pointless file replacement; changed content
    ///         is written atomically. Write failures propagate so callers can turn them into problems or failures.
    ///     </para>
    /// </summary>
    internal static void WriteIfChanged(
        string containerPath, string normalizedHome, SandboxRuntimeTempSlotIdentity containerIdentity,
        SandboxManagedScratchGenerationRecord candidate)
    {
        ArgumentNullException.ThrowIfNull(containerIdentity);
        ArgumentNullException.ThrowIfNull(candidate);
        var existing = TryRead(containerPath, normalizedHome, containerIdentity);
        if (existing is { Status: SandboxManagedScratchGenerationRecordStatus.Valid, Record: { } current } &&
            HasSameGenerationState(current, candidate))
            return;

        Write(containerPath, candidate);
    }

    /// <summary>
    ///     <para>
    ///         原子写入代际记录：同目录唯一临时文件写完后覆盖移动到目标路径；临时文件清理是尽力而为，不影响写入
    ///         结论。容器目录缺失时抛出 <see cref="DirectoryNotFoundException" />，绝不在此以继承 DACL 现建目录。
    ///     </para>
    ///     <para>
    ///         Atomically writes the generation record: a unique sibling temporary file is written and then moved over
    ///         the destination; temporary-file cleanup is best effort and never changes the write outcome. A missing
    ///         container directory throws <see cref="DirectoryNotFoundException" />; the directory is never created
    ///         here with an inherited DACL.
    ///     </para>
    /// </summary>
    internal static void Write(string containerPath, SandboxManagedScratchGenerationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var recordPath = ResolveRecordPath(containerPath);
        var directory  = Path.GetDirectoryName(recordPath)!;
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(
                $"The managed NuGet scratch container '{directory}' is missing; the generation record is written " +
                "only after the container exists with its protected DACL.");

        var json = JsonSerializer.Serialize(
            record, WindowsSandboxJsonContext.Default.SandboxManagedScratchGenerationRecord);
        var tempPath = Path.Combine(
            directory, Path.GetFileName(recordPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, recordPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static string? CheckAdvanceBounds(
        SandboxManagedScratchGenerationRecord? trustedRecord, IReadOnlyList<SecurityIdentifier> currentSharedSids)
    {
        if (trustedRecord is null) return null;

        if (trustedRecord.CurrentGeneration is < 1 or int.MaxValue)
            return $"the trusted record carries an invalid current generation {trustedRecord.CurrentGeneration}";

        var current   = NormalizeSidSet(currentSharedSids.Select(sid => sid.Value));
        var recorded  = NormalizeSidSet(trustedRecord.CurrentSharedGroupSids);
        if (SetEquals(recorded, current)) return null;

        if (trustedRecord.CurrentGeneration >= SandboxManagedScratchGenerationRecord.MaximumCurrentGeneration)
            return $"the trusted record is at generation {trustedRecord.CurrentGeneration}, the maximum legal " +
                   $"generation; refusing to advance to {trustedRecord.CurrentGeneration + 1}";
        return null;
    }

    private static string? ValidateMigrationMarkers(SandboxManagedScratchGenerationRecord record)
    {
        if (record.MigrationIntentGeneration is not null)
        {
            var problem = ValidateMigrationMarker(
                record, record.MigrationIntentGeneration.Value, record.MigrationIntentSharedGroupSids, "intent");
            if (problem is not null) return problem;
        }
        else if (record.MigrationIntentSharedGroupSids is not null)
            return "the record's migration intent SIDs are present without a generation";

        if (record.MigrationCompletedGeneration is not null)
        {
            var problem = ValidateMigrationMarker(
                record, record.MigrationCompletedGeneration.Value, record.MigrationCompletedSharedGroupSids,
                "completion");
            if (problem is not null) return problem;
        }
        else if (record.MigrationCompletedSharedGroupSids is not null)
            return "the record's migration completion SIDs are present without a generation";

        return null;
    }

    private static string? ValidateMigrationMarker(
        SandboxManagedScratchGenerationRecord record, int generation, IReadOnlyList<string>? sids, string label)
    {
        if (sids is null)
            return $"the record's migration {label} SIDs are missing for generation {generation}";
        if (generation < 1 || generation >= record.CurrentGeneration || record.PreviousGenerations is null)
            return $"the record's migration {label} generation {generation} is not a previous generation";

        var entry = record.PreviousGenerations.FirstOrDefault(
            candidate => candidate is not null && candidate.Generation == generation);
        if (entry is null || entry.SharedGroupSids is null)
            return $"the record's migration {label} generation {generation} is not bounded in the history";

        var sidProblem = ValidateSharedSids(sids.ToArray(), $"migration {label}");
        if (sidProblem is not null) return sidProblem;
        return SetEquals(NormalizeSidSet(sids), NormalizeSidSet(entry.SharedGroupSids))
            ? null
            : $"the record's migration {label} principals differ from generation {generation} in the history";
    }

    private static byte[] ReadAllBytesFromHandle(SafeFileHandle handle, int length)
    {
        var bytes  = new byte[length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (read == 0)
                throw new EndOfStreamException("The generation record ended before its declared length.");
            offset += read;
        }

        return bytes;
    }

    private static void WriteAllBytesToHandle(SafeFileHandle handle, byte[] bytes)
    {
        var offset = 0;
        while (offset < bytes.Length)
        {
            // RandomAccess.Write 是整段写入且不返回字节数；用剩余片段长度推进，异常时直接上抛。
            var remaining = bytes.AsSpan(offset);
            RandomAccess.Write(handle, remaining, offset);
            offset += remaining.Length;
        }
    }

    private static bool TryValidateRecordSecurity(
        SafeFileHandle                                   handle,
        string                                           path,
        SandboxManagedScratchGenerationRecordSecurity    expected,
        out string?                                      problem)
    {
        try
        {
            var security = SandboxRuntimeTempSlotNative.ReadSecurity(handle, path);
            if (!security.DaclPresent || security.DaclProtected != expected.DaclProtected)
            {
                problem = $"the generation record '{path}' does not carry the managed protected DACL";
                return false;
            }
            if (!string.Equals(security.Owner.Value, expected.Owner.Value, StringComparison.OrdinalIgnoreCase))
            {
                problem = $"the generation record '{path}' owner is {security.Owner.Value}, expected " +
                          $"{expected.Owner.Value}";
                return false;
            }
            if (security.Aces.Count != expected.DaclEntries.Count)
            {
                problem = $"the generation record '{path}' DACL does not match the managed container template";
                return false;
            }

            for (var index = 0; index < expected.DaclEntries.Count; index++)
            {
                var rawAce = security.Aces[index];
                if (rawAce.Inherited || rawAce.NoPropagateInherit)
                {
                    problem = $"the generation record '{path}' DACL contains an inherited or no-propagate ACE";
                    return false;
                }

                var actual        = ToRawAclEntry(rawAce);
                var expectedEntry = expected.DaclEntries[index];
                if (actual.Denied != expectedEntry.Denied ||
                    !string.Equals(actual.Sid.Value, expectedEntry.Sid.Value, StringComparison.OrdinalIgnoreCase) ||
                    SandboxRuntimeTempSlotContract.Expand(actual.Mask) !=
                    SandboxRuntimeTempSlotContract.Expand(expectedEntry.Mask) ||
                    actual.Inheritance != expectedEntry.Inheritance)
                {
                    problem = $"the generation record '{path}' DACL does not match the managed container template";
                    return false;
                }
            }

            problem = null;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            problem = $"the generation record '{path}' security could not be read ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    private static bool TryValidateLegacyRecordSecurity(
        SafeFileHandle                                   handle,
        string                                           path,
        SandboxManagedScratchGenerationRecordSecurity    expected,
        out string?                                      problem)
    {
        try
        {
            if (expected.LegacyInheritedDaclEntries.Count == 0)
            {
                problem = $"the generation record '{path}' has no validated legacy ACL template";
                return false;
            }

            var security = SandboxRuntimeTempSlotNative.ReadSecurity(handle, path);
            if (!security.DaclPresent || security.DaclProtected ||
                !string.Equals(security.Owner.Value, expected.Owner.Value, StringComparison.OrdinalIgnoreCase) ||
                security.Aces.Count != expected.LegacyInheritedDaclEntries.Count)
            {
                problem = $"the generation record '{path}' does not carry the expected inherited legacy ACL";
                return false;
            }

            var unmatched = security.Aces.ToList();
            foreach (var expectedEntry in expected.LegacyInheritedDaclEntries)
            {
                var index = unmatched.FindIndex(actual =>
                    actual.Inherited && !actual.Denied && !actual.InheritOnly && !actual.NoPropagateInherit &&
                    string.Equals(actual.Sid.Value, expectedEntry.Sid.Value, StringComparison.OrdinalIgnoreCase) &&
                    SandboxRuntimeTempSlotContract.Expand(actual.Mask) ==
                    SandboxRuntimeTempSlotContract.Expand(expectedEntry.Mask) &&
                    ((actual.ContainerInherit ? SandboxRuntimeTempSlotNative.ContainerInheritAce : 0) |
                     (actual.ObjectInherit ? SandboxRuntimeTempSlotNative.ObjectInheritAce : 0)) ==
                    expectedEntry.Inheritance);
                if (index < 0)
                {
                    problem = $"the generation record '{path}' has an unexpected, missing, or over-permissive inherited ACE";
                    return false;
                }

                unmatched.RemoveAt(index);
            }

            problem = null;
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException)
        {
            problem = $"the legacy generation record '{path}' security could not be read ({ex.GetType().Name}: {ex.Message})";
            return false;
        }
    }

    private static SandboxRuntimeTempSlotNative.RawAclEntry ToRawAclEntry(SandboxRuntimeTempSlotNative.RawAce ace)
    {
        // 受管记录只写显式 ACE；继承与 NO_PROPAGATE_INHERIT 已在调用点单独拒绝。
        var inheritance = SandboxRuntimeTempSlotNative.NoInherit;
        if (ace.InheritOnly) inheritance |= SandboxRuntimeTempSlotNative.InheritOnlyAce;
        if (ace.ContainerInherit) inheritance |= SandboxRuntimeTempSlotNative.ContainerInheritAce;
        if (ace.ObjectInherit) inheritance |= SandboxRuntimeTempSlotNative.ObjectInheritAce;
        return new SandboxRuntimeTempSlotNative.RawAclEntry(ace.Denied, ace.Sid, ace.Mask, inheritance);
    }

    private static string? CompareHomePath(string recorded, string expected)
    {
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(recorded));
            return string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"the record is bound to home '{recorded}' instead of '{expected}'";
        }
        catch (ArgumentException)
        {
            return $"the recorded home path '{recorded}' is invalid";
        }
    }

    private static string? ValidateSharedSids(string[]? sids, string label)
    {
        if (sids is null) return $"the record's {label} shared-group SIDs are missing";

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in sids)
        {
            if (string.IsNullOrWhiteSpace(value))
                return $"the record's {label} shared-group SIDs contain a blank entry";

            SecurityIdentifier parsed;
            try
            {
                parsed = new SecurityIdentifier(value.Trim());
            }
            catch (ArgumentException)
            {
                return $"the record's {label} shared-group SIDs contain the unparsable SID '{value}'";
            }

            // 记录只能由已验证的受管组模板产生：宽泛或特殊主体不可能出现在历史代中，出现即按不可信处理。
            if (SandboxRuntimeTempSlotAclSpec.IsOverlyBroad(parsed))
                return $"the record's {label} shared-group SIDs contain the broad or special principal " +
                       $"'{parsed.Value}'";

            if (!distinct.Add(parsed.Value))
                return $"the record's {label} shared-group SIDs contain the duplicate SID '{parsed.Value}'";
        }

        return null;
    }

    private static bool HasSameGenerationState(
        SandboxManagedScratchGenerationRecord left, SandboxManagedScratchGenerationRecord right)
    {
        if (left.SchemaVersion != right.SchemaVersion ||
            left.CurrentGeneration != right.CurrentGeneration ||
            left.ContainerVolumeSerialNumber != right.ContainerVolumeSerialNumber ||
            left.ContainerFileIdHigh != right.ContainerFileIdHigh ||
            left.ContainerFileIdLow != right.ContainerFileIdLow ||
            !string.Equals(left.HomePath, right.HomePath, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!SetEquals(NormalizeSidSet(left.CurrentSharedGroupSids),
                       NormalizeSidSet(right.CurrentSharedGroupSids)))
            return false;

        if (left.PreviousGenerations.Length != right.PreviousGenerations.Length) return false;
        for (var index = 0; index < left.PreviousGenerations.Length; index++)
        {
            var leftEntry  = left.PreviousGenerations[index];
            var rightEntry = right.PreviousGenerations[index];
            if (leftEntry.Generation != rightEntry.Generation ||
                !SetEquals(NormalizeSidSet(leftEntry.SharedGroupSids),
                           NormalizeSidSet(rightEntry.SharedGroupSids)))
                return false;
        }

        return left.MigrationIntentGeneration == right.MigrationIntentGeneration &&
               left.MigrationCompletedGeneration == right.MigrationCompletedGeneration &&
               SameOptionalSidSet(left.MigrationIntentSharedGroupSids, right.MigrationIntentSharedGroupSids) &&
               SameOptionalSidSet(left.MigrationCompletedSharedGroupSids, right.MigrationCompletedSharedGroupSids);
    }

    private static bool SameOptionalSidSet(string[]? left, string[]? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return SetEquals(NormalizeSidSet(left), NormalizeSidSet(right));
    }

    private static string[] NormalizeSidSet(IEnumerable<string> sids)
    {
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in sids)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            distinct.Add(value.Trim());
        }

        return distinct.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool SetEquals(IReadOnlyList<string> left, IReadOnlyList<string> right) =>
        left.Count == right.Count &&
        left.All(value => right.Contains(value, StringComparer.OrdinalIgnoreCase));

    private static string FormatUtcNow() =>
        DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件清理尽力而为：残留文件不是 key 形态，刷新会跳过它，不影响写入结论。
        }
    }
}
