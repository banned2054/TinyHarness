using System.Security.Cryptography;
using System.Text;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.ProjectInstructions;

/// <summary>
///     <para>一次规则加载生成的快照、因预算淘汰的历史来源路径及本次实际从磁盘读取的总字节数。</para>
///     <para>
///         The snapshot produced by a rule load, historical source paths evicted by resource budgets, and actual total
///         bytes read from disk during this load.
///     </para>
/// </summary>
internal sealed record InstructionLoadResult(
    ProjectInstructionSnapshot Snapshot,
    IReadOnlySet<string>       BudgetEvictedSources,
    int                        ActualReadBytes);

/// <summary>
///     <para>在固定工作区内有界发现并严格读取项目规则；不执行模型、授权或持久化操作。</para>
///     <para>
///         Discovers and strictly reads bounded project rules inside a fixed workspace, without model, permission, or
///         persistence operations.
///     </para>
/// </summary>
public sealed class ProjectInstructionLoader(Workspace workspace)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>
    ///     <para>优先加载本轮目标祖先链，并在文档数、探测数与渲染预算内按最近使用顺序保留历史规则；无工具范围时刷新当前集合。</para>
    ///     <para>
    ///         Loads current target ancestor chains first and retains historical rules by recency within document,
    ///         discovery, and render budgets; refreshes the active set when scopes are empty.
    ///     </para>
    /// </summary>
    public async Task<ProjectInstructionSnapshot> LoadAsync(ProjectInstructionSnapshot? previous,
                                                            IReadOnlyList<InstructionScope> scopes,
                                                            CancellationToken cancellationToken)
    {
        try
        {
            var result = await LoadCandidateAsync(previous, scopes, cancellationToken).ConfigureAwait(false);
            return result.Snapshot;
        }
        catch (InstructionScopeLimitException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    /// <summary>
    ///     <para>供工具派发边界区分可缩小范围的超限、历史预算淘汰与不可恢复的规则读取失败。</para>
    ///     <para>
    ///         Lets the tool dispatch boundary distinguish narrowable scope limits, budget evictions of historical
    ///         rules, and unrecoverable rule-read failures.
    ///     </para>
    /// </summary>
    internal Task<InstructionLoadResult> LoadForToolScopeAsync(
        ProjectInstructionSnapshot? previous, IReadOnlyList<InstructionScope> scopes,
        CancellationToken cancellationToken) =>
        LoadCandidateAsync(previous, scopes, cancellationToken);

    private async Task<InstructionLoadResult> LoadCandidateAsync(
        ProjectInstructionSnapshot? previous, IReadOnlyList<InstructionScope> scopes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(scopes);
        cancellationToken.ThrowIfCancellationRequested();
        if (previous is not null) ProjectInstructionRenderer.Validate(previous);
        var rootAttributes = Attributes(workspace.Root);
        if (rootAttributes is null || (rootAttributes.Value & FileAttributes.Directory) == 0)
            throw new
                InvalidDataException($"Project instruction workspace '{workspace.Root}' does not exist or is not a directory.");

        var previousDocumentsByPath = previous?.Documents.ToDictionary(document => document.SourcePath, PathComparer);
        var requiredDirectories     = new HashSet<string>(PathComparer);
        AddChain(workspace.Root, requiredDirectories);

        if (scopes.Count == 0)
        {
            foreach (var directory in previous?.ProbedDirectories ?? [])
                AddChain(workspace.ResolveInside(directory, "tracked instruction directory"), requiredDirectories);

            var previousOmissionScopes = previous?.Omissions
                                                  .Select(omission => omission.ScopeDirectory)
                                                  .ToHashSet(PathComparer);
            var previousDocumentLastUsed = previous?.Documents
                                                    .ToDictionary(document => document.ScopeDirectory,
                                                                  document => document.LoadedUtc, PathComparer);
            // 无工具范围刷新时沿用上一快照的文档优先级，避免 1 MiB 读取预算在刷新阶段把当前文档反挤为省略项。
            var orderedRefreshDirectories = requiredDirectories
                                           .OrderBy(directory =>
                                                        previousDocumentLastUsed?.ContainsKey(directory) == true
                                                            ? 0
                                                            : previousOmissionScopes?.Contains(directory) == true
                                                                ? 2
                                                                : 1)
                                           .ThenByDescending(directory =>
                                                                 previousDocumentLastUsed is not null &&
                                                                 previousDocumentLastUsed.TryGetValue(directory, out var used)
                                                                     ? used
                                                                     : DateTimeOffset.MinValue)
                                           .ThenByDescending(Depth)
                                           .ThenBy(path => path, StringComparer.Ordinal)
                                           .ToArray();

            var (refreshDocuments, refreshOmissions, refreshBytes) =
                await ReadDirectorySetAsync(orderedRefreshDirectories, previousDocumentsByPath,
                                            preserveUnchangedLoadedUtc : true, cancellationToken)
                   .ConfigureAwait(false);
            return new InstructionLoadResult(
                ProjectInstructionRenderer.CreateWithOmissions(refreshDocuments, requiredDirectories.ToArray(),
                                                               refreshOmissions),
                new HashSet<string>(PathComparer), refreshBytes);
        }

        foreach (var scope in scopes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(scope.Kind) || scope.MaxDepth < 0 ||
                scope.MaxEntries is < 1 or > ProjectInstructionLimits.MaxDiscoveryEntries)
                throw new InvalidDataException("Invalid project instruction access scope or traversal budget.");
            if (Path.IsPathRooted(scope.Path) &&
                !Workspace.IsInside(workspace.Root, Path.GetFullPath(scope.Path)))
                continue;
            var target     = workspace.ResolveInside(scope.Path, "instruction scope");
            var directory  = scope.Kind == InstructionScopeKind.File ? Path.GetDirectoryName(target)! : target;
            var attributes = scope.Kind != InstructionScopeKind.File ? Attributes(target) : null;
            if (attributes is { } targetAttributes && (targetAttributes & FileAttributes.Directory) == 0)
                directory = Path.GetDirectoryName(target)!;
            AddChain(directory, requiredDirectories);
            EnsureNoLinks(directory, true);
        }

        // 第一层：仅当前目标祖先链参与硬上限判定；只有当前操作本身超限时才要求模型缩小范围。
        var orderedRequiredDirectories = requiredDirectories
                                        .OrderByDescending(Depth)
                                        .ThenBy(path => path, StringComparer.Ordinal)
                                        .ToArray();
        var (documents, omissions, totalBytes) =
            await ReadDirectorySetAsync(orderedRequiredDirectories, previousDocumentsByPath,
                                        preserveUnchangedLoadedUtc : false, cancellationToken)
               .ConfigureAwait(false);
        // 区分单次加载的实际磁盘读取字节数与最终快照保留字节数，防止试读被淘汰的历史规则突破 1 MiB 读取预算。
        var actualReadBytes      = totalBytes;
        var probedDirectories    = new HashSet<string>(requiredDirectories, PathComparer);
        var budgetEvictedSources = new HashSet<string>(PathComparer);

        // 第二层：按最近使用顺序尝试保留历史已发现规则，绝不挤占当前目标正文，也不因历史累积触发 ScopeTooBroad。
        if (previous is not null)
        {
            var historicalCandidates = previous.Documents
                                               .Select(document => (document.ScopeDirectory, document.SourcePath,
                                                                    LastUsedUtc : document.LoadedUtc))
                                               .Concat(previous.Omissions.Select(omission => (omission.ScopeDirectory,
                                                                                              omission.SourcePath,
                                                                                              LastUsedUtc : omission.LastWriteUtc)))
                                               .Where(candidate => !requiredDirectories.Contains(candidate.ScopeDirectory))
                                               .OrderByDescending(candidate => candidate.LastUsedUtc)
                                               .ThenByDescending(candidate => Depth(candidate.ScopeDirectory))
                                               .ThenBy(candidate => candidate.ScopeDirectory, StringComparer.Ordinal)
                                               .ToArray();

            if (historicalCandidates.Length > 0)
            {
                var baselineRequiredLengths = ProjectInstructionRenderer.MeasureRenderedLengths(documents, omissions);
                var requiredSources         = documents.Select(document => document.SourcePath).ToArray();

                foreach (var candidate in historicalCandidates)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 已被更深历史候选连同祖先链整体纳入时跳过，不再重复读取。
                    if (probedDirectories.Contains(candidate.ScopeDirectory)) continue;

                    var absoluteDirectory = workspace.ResolveInside(candidate.ScopeDirectory,
                                                                    "tracked instruction directory");
                    var candidateChain = CollectChain(absoluteDirectory);
                    var missingDirectories = candidateChain
                                            .Where(directory => !probedDirectories.Contains(directory))
                                            .OrderByDescending(Depth)
                                            .ThenBy(path => path, StringComparer.Ordinal)
                                            .ToArray();
                    if (probedDirectories.Count + missingDirectories.Length > ProjectInstructionLimits.MaxProbedDirectories)
                    {
                        budgetEvictedSources.Add(candidate.SourcePath);
                        continue;
                    }

                    // 以完整未覆盖祖先链为原子单元读取，保证 ProbedDirectories 中绝不残留被淘汰的祖先规则，
                    // 使后续无范围刷新（before-model）成为快照不动点。
                    var unitDocuments    = new List<ProjectInstructionDocument>();
                    var unitOmissions    = new List<ProjectInstructionOmission>();
                    var unitBytes        = 0;
                    var candidatePresent = false;
                    var exceededBudget   = false;
                    foreach (var relativeDirectory in missingDirectories)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var dirAbsolute = workspace.ResolveInside(relativeDirectory, "tracked instruction directory");
                        EnsureNoLinks(dirAbsolute, true);
                        var source            = Path.Combine(dirAbsolute, "AGENTS.md");
                        var isTargetCandidate = PathComparer.Equals(relativeDirectory, candidate.ScopeDirectory);
                        EnsureNoLinks(source, false);
                        var sourceAttributes = Attributes(source);
                        if (sourceAttributes is null)
                        {
                            if (isTargetCandidate) break;
                            continue;
                        }

                        if ((sourceAttributes.Value & FileAttributes.Directory) != 0)
                            throw new
                                InvalidDataException($"Instruction source '{workspace.ToDisplay(source)}' is a directory.");

                        if (isTargetCandidate) candidatePresent = true;

                        var remainingSnapshotBytes = ProjectInstructionLimits.MaxTotalBytes - totalBytes - unitBytes;
                        var sourceLength           = new FileInfo(source).Length;
                        if (sourceLength <= ProjectInstructionLimits.MaxDocumentBytes &&
                            sourceLength <= remainingSnapshotBytes)
                        {
                            // 超过单文档渲染上限（32 KiB）或超出本次实际读取预算（1 MiB）的历史文档直接淘汰，不产生磁盘正文读取。
                            if (sourceLength > ProjectInstructionLimits.MaxRenderedBytes ||
                                actualReadBytes + sourceLength > ProjectInstructionLimits.MaxTotalBytes)
                            {
                                exceededBudget = true;
                                break;
                            }
                        }

                        var localOmissions = new List<ProjectInstructionOmission>();
                        var document = await ReadDocumentAsync(source, relativeDirectory, remainingSnapshotBytes,
                                                               localOmissions, cancellationToken)
                                          .ConfigureAwait(false);
                        if (document is null && localOmissions.Count == 0)
                        {
                            if (isTargetCandidate)
                            {
                                candidatePresent = false;
                                break;
                            }
                            continue;
                        }

                        if (document is not null)
                        {
                            actualReadBytes += document.ByteCount;
                            if (previousDocumentsByPath is not null &&
                                previousDocumentsByPath.TryGetValue(document.SourcePath, out var previousDocument) &&
                                string.Equals(previousDocument.ContentHash, document.ContentHash,
                                              StringComparison.OrdinalIgnoreCase))
                                document = document with { LoadedUtc = previousDocument.LoadedUtc };

                            unitDocuments.Add(document);
                            unitBytes += document.ByteCount;
                        }
                        else
                        {
                            unitOmissions.AddRange(localOmissions);
                        }

                        if (documents.Count + omissions.Count + unitDocuments.Count + unitOmissions.Count >
                            ProjectInstructionLimits.MaxDocuments)
                        {
                            exceededBudget = true;
                            break;
                        }
                    }

                    if (!candidatePresent)
                        // 磁盘上已删除的历史规则不再保留，也不记入预算淘汰，交由边界按真实磁盘变更处理。
                        continue;

                    if (exceededBudget)
                    {
                        budgetEvictedSources.Add(candidate.SourcePath);
                        continue;
                    }

                    var trialDocuments = new List<ProjectInstructionDocument>(documents.Count + unitDocuments.Count);
                    trialDocuments.AddRange(documents);
                    trialDocuments.AddRange(unitDocuments);
                    var trialOmissions = new List<ProjectInstructionOmission>(omissions.Count + unitOmissions.Count);
                    trialOmissions.AddRange(omissions);
                    trialOmissions.AddRange(unitOmissions);
                    var trialLengths = ProjectInstructionRenderer.MeasureRenderedLengths(trialDocuments, trialOmissions);
                    // 历史文档与历史省略项统一遵守同一保护标准：不得减少任何当前目标文档的可渲染字符数。
                    var protectsRequired = requiredSources.All(requiredSource =>
                                                                   trialLengths[requiredSource] >=
                                                                   baselineRequiredLengths[requiredSource]);
                    var unitDocsFitUntruncated = unitDocuments.All(unitDoc =>
                                                                       trialLengths[unitDoc.SourcePath] ==
                                                                       unitDoc.Content.Length);
                    if (!protectsRequired || !unitDocsFitUntruncated)
                    {
                        budgetEvictedSources.Add(candidate.SourcePath);
                        continue;
                    }

                    documents.AddRange(unitDocuments);
                    omissions.AddRange(unitOmissions);
                    totalBytes += unitBytes;
                    probedDirectories.UnionWith(missingDirectories);
                }
            }
        }

        return new InstructionLoadResult(
            ProjectInstructionRenderer.CreateWithOmissions(documents, probedDirectories.ToArray(), omissions),
            budgetEvictedSources, actualReadBytes);
    }

    private async Task<(List<ProjectInstructionDocument> Documents, List<ProjectInstructionOmission> Omissions, int TotalBytes)>
        ReadDirectorySetAsync(
            IReadOnlyList<string> orderedDirectories,
            Dictionary<string, ProjectInstructionDocument>? previousDocumentsByPath,
            bool preserveUnchangedLoadedUtc,
            CancellationToken cancellationToken)
    {
        var documents  = new List<ProjectInstructionDocument>();
        var omissions  = new List<ProjectInstructionOmission>();
        var totalBytes = 0;
        foreach (var relativeDirectory in orderedDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var absoluteDirectory = workspace.ResolveInside(relativeDirectory, "instruction directory");
            EnsureNoLinks(absoluteDirectory, true);
            var source = Path.Combine(absoluteDirectory, "AGENTS.md");
            var document = await ReadDocumentAsync(source, relativeDirectory,
                                                   ProjectInstructionLimits.MaxTotalBytes - totalBytes,
                                                   omissions, cancellationToken).ConfigureAwait(false);
            if (document is not null)
            {
                if (preserveUnchangedLoadedUtc &&
                    previousDocumentsByPath is not null &&
                    previousDocumentsByPath.TryGetValue(document.SourcePath, out var previousDocument) &&
                    string.Equals(previousDocument.ContentHash, document.ContentHash,
                                  StringComparison.OrdinalIgnoreCase))
                    document = document with { LoadedUtc = previousDocument.LoadedUtc };

                documents.Add(document);
                totalBytes += document.ByteCount;
            }

            if (documents.Count + omissions.Count > ProjectInstructionLimits.MaxDocuments)
                throw new
                    InstructionScopeLimitException($"Project instructions exceed the 64-document budget at '{workspace.ToDisplay(source)}'. Narrow the operation.");
        }

        return (documents, omissions, totalBytes);
    }

    private static int Depth(string path) => path == "." ? 0 : path.Count(character => character == '/') + 1;

    private List<string> CollectChain(string absoluteDirectory)
    {
        var chain   = new List<string>();
        var current = workspace.ResolveInside(absoluteDirectory, "instruction directory");
        while (true)
        {
            chain.Add(workspace.ToDisplay(current));
            if (PathComparer.Equals(current.TrimEnd(Path.DirectorySeparatorChar),
                                    workspace.Root.TrimEnd(Path.DirectorySeparatorChar))) break;
            current = Path.GetDirectoryName(current)
                   ?? throw new InvalidDataException("Instruction discovery could not reach the workspace root.");
        }

        return chain;
    }

    /// <summary>
    ///     <para>加入根到目标的全部祖先，包含尚不存在的目录。</para>
    ///     <para>Adds every ancestor from the root to the target, including missing directories.</para>
    /// </summary>
    private void AddChain(string absoluteDirectory, HashSet<string> directories)
    {
        var current = workspace.ResolveInside(absoluteDirectory, "instruction directory");
        while (true)
        {
            directories.Add(workspace.ToDisplay(current));
            if (directories.Count > ProjectInstructionLimits.MaxProbedDirectories)
                throw new
                    InstructionScopeLimitException("Project instruction discovery exceeds 2,048 tracked directories; narrow the operation.");
            if (PathComparer.Equals(current.TrimEnd(Path.DirectorySeparatorChar),
                                    workspace.Root.TrimEnd(Path.DirectorySeparatorChar))) break;
            current = Path.GetDirectoryName(current)
                   ?? throw new InvalidDataException("Instruction discovery could not reach the workspace root.");
        }
    }

    /// <summary>
    ///     <para>严格限长读取规则，保留 BOM 身份；已观测不稳定时只重试一次。</para>
    ///     <para>Reads rules under a strict length bound, retaining BOM identity and retrying observed instability only once.</para>
    /// </summary>
    private async Task<ProjectInstructionDocument?> ReadDocumentAsync(
        string source, string scope, int remainingBytes, List<ProjectInstructionOmission> omissions,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            EnsureNoLinks(source, false);
            var attributes = Attributes(source);
            if (attributes is null) return null;
            if ((attributes.Value & FileAttributes.Directory) != 0)
                throw new InvalidDataException($"Instruction source '{workspace.ToDisplay(source)}' is a directory.");
            var before = new FileInfo(source);
            var length = before.Length;
            var timestamp = before.LastWriteTimeUtc;
            if (length > ProjectInstructionLimits.MaxDocumentBytes || length > remainingBytes)
            {
                omissions.Add(new ProjectInstructionOmission
                {
                    SourcePath = workspace.ToDisplay(source),
                    ScopeDirectory = scope,
                    ByteCount = length,
                    LastWriteUtc = timestamp,
                    Reason = length > ProjectInstructionLimits.MaxDocumentBytes
                        ? "source-byte-limit"
                        : "total-byte-limit"
                });
                return null;
            }

            try
            {
                await using var stream = new FileStream(source, FileMode.Open, FileAccess.Read,
                                                        FileShare.ReadWrite | FileShare.Delete, 4_096,
                                                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                var buffer = new byte[Math.Min(ProjectInstructionLimits.MaxDocumentBytes, remainingBytes) + 1];
                var count = 0;
                while (count < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken).ConfigureAwait(false);
                    if (read == 0) break;
                    count += read;
                }

                EnsureNoLinks(source, false);
                var after = new FileInfo(source);
                if (!after.Exists || after.Length != length || count != length || after.LastWriteTimeUtc != timestamp)
                {
                    if (attempt == 0) continue;
                    throw new
                        InvalidDataException($"Instruction source '{workspace.ToDisplay(source)}' changed during both reads.");
                }

                var bom = count >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF;
                var offset = bom ? 3 : 0;
                string content;
                try
                {
                    content = StrictUtf8.GetString(buffer, offset, count - offset);
                }
                catch (DecoderFallbackException ex)
                {
                    throw new
                        InvalidDataException($"Instruction source '{workspace.ToDisplay(source)}' is not valid UTF-8.",
                                             ex);
                }

                if (content.Length == 0) return null;
                return new ProjectInstructionDocument
                {
                    SourcePath = workspace.ToDisplay(source),
                    ScopeDirectory = scope,
                    Content = content,
                    ContentHash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, count))),
                    ByteCount = count,
                    HasUtf8Bom = bom,
                    LoadedUtc = DateTimeOffset.UtcNow
                };
            }
            catch (FileNotFoundException) when (attempt == 0)
            {
            }
            catch (DirectoryNotFoundException) when (attempt == 0)
            {
            }
            catch (Exception ex) when (ex is (IOException or UnauthorizedAccessException) and not InvalidDataException)
            {
                throw new IOException($"Cannot read instruction source '{workspace.ToDisplay(source)}': {ex.Message}",
                                      ex);
            }
        }

        throw new
            InvalidDataException($"Instruction source '{workspace.ToDisplay(source)}' could not be read consistently.");
    }

    /// <summary>
    ///     <para>拒绝自动规则链中的重解析点，包括指令文件自身与工作区根。</para>
    ///     <para>Rejects reparse points in automatic instruction chains, including the source file and workspace root.</para>
    /// </summary>
    private void EnsureNoLinks(string absolutePath, bool isDirectory)
    {
        workspace.ResolveInside(absolutePath, "instruction path");
        var current = absolutePath;
        while (Workspace.IsInside(workspace.Root, current))
        {
            var attributes = Attributes(current);
            if (attributes is { } value && (value & FileAttributes.ReparsePoint) != 0)
                throw new
                    InvalidDataException($"Instruction discovery refuses linked path '{workspace.ToDisplay(current)}'.");
            if (PathComparer.Equals(current.TrimEnd(Path.DirectorySeparatorChar),
                                    workspace.Root.TrimEnd(Path.DirectorySeparatorChar))) break;
            current = Path.GetDirectoryName(current)
                   ?? throw new InvalidDataException("Instruction path could not reach the workspace root.");
        }
    }

    /// <summary>
    ///     <para>只有明确缺失返回 null，权限或 I/O 故障保持失败。</para>
    ///     <para>Returns null only for explicit absence, preserving access and I/O failures.</para>
    /// </summary>
    private static FileAttributes? Attributes(string path)
    {
        try
        {
            return File.GetAttributes(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}
