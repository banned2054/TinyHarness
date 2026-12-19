using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     <para>
///         项目唯一的写入工具。在 Prepare 阶段解析 unified diff、把所有目标路径解析进工作区并生成不可变计划；
///         权限引擎审批该计划，Execute 只应用同一计划，执行期不再重新解析原始模型输入。全部目标先在内存中匹配，
///         任一 hunk 失败都不会写文件。
///     </para>
///     <para>
///         The apply_patch write tool accepts a unified diff, parses it in Prepare, resolves every
///         target path into the workspace and records the resulting immutable plan in the prepared
///         arguments. The Permission Engine approves the plan's target paths; Execute applies exactly
///         that plan and never re-parses or re-resolves raw model input. All targets are matched in
///         memory before the first write, so a failed hunk leaves every file untouched.
///     </para>
///     <para>
///         The optional <see cref="ResourceAccessPolicy" /> classifies every target under the
///         unified resource policy: a patch touching a permission-system protected path is
///         rejected in Prepare and re-checked over final landings in Execute; the strictest
///         remaining class across targets flows into the preparation as an annotation only.
///     </para>
/// </summary>
public sealed class ApplyPatchTool(Workspace workspace, ResourceAccessPolicy? resourcePolicy = null) : ITool
{
    private const int MaxPatchChars = 256 * 1024;
    private const int MaxFiles      = 64;
    private const int MaxFileBytes  = 4  * 1024 * 1024;
    private const int MaxTotalBytes = 16 * 1024 * 1024;

    // 路径同一性沿用 Workspace.IsInside 的 OS 规则，Windows 上仍能检出仅大小写不同的重复目标。
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["patch"] = new JsonObject
            {
                ["type"]      = "string",
                ["maxLength"] = MaxPatchChars,
                ["description"] =
                    "A unified diff to apply. Use one or more file sections of the form "                     +
                    "'--- a/path', '+++ b/path', then '@@ -s[,c] +s[,c] @@' hunks whose lines are "           +
                    "prefixed with ' ' (context), '-' (remove) or '+' (add). New files use "                  +
                    "'--- /dev/null'. File deletion is not supported. "                                       +
                    "Limits: 262144 UTF-16 code units of patch text, 64 files, 4 MiB per input/output file, " +
                    "and 16 MiB of combined input/output per call."
            }
        },
        ["required"] = new JsonArray("patch")
    };

    // 测试专用注入点；只在写入尝试登记 unknown 后、打开文件前触发。
    internal Action<string>? WriteAttemptStarting { get; init; }

    /// <summary>
    ///     <para>测试注入点，在单文件事实确认为已写入后调用。</para>
    ///     <para>A test hook invoked after a file fact has been confirmed written.</para>
    /// </summary>
    internal Action<string>? WriteCompleted { get; init; }

    public ToolDefinition Definition { get; } = new()
    {
        Name        = "apply_patch",
        Description = "Applies a unified diff to one or more workspace files. Returns the files modified.",
        Parameters  = Schema
    };

    /// <summary>
    ///     <para>校验补丁大小和文件数、解析所有 hunk、规范化目标路径，并序列化权威执行计划供审批。</para>
    ///     <para>
    ///         Validates patch/file limits, parses hunks, normalizes targets, and serializes the authoritative plan
    ///         for approval.
    ///     </para>
    /// </summary>
    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args      = ToolArgs.ParseObject(call);
        var patchText = JsonArgs.Required(args, "patch");
        if (patchText.Length > MaxPatchChars)
            throw new InvalidDataException($"apply_patch: patch exceeds the {MaxPatchChars} character limit.");

        var parsed = PatchParser.Parse(patchText);
        if (parsed.Count > MaxFiles)
            throw new InvalidDataException($"apply_patch: patch exceeds the {MaxFiles} file limit.");

        var plan    = new JsonArray();
        var targets = new List<string>();
        var seen    = new HashSet<string>(PathComparer);
        ResourceClassification? classification = null;
        foreach (var file in parsed)
        {
            var absolute = workspace.ResolveInside(file.Path, "patch path");
            if (!seen.Add(absolute))
                throw new
                    InvalidDataException($"apply_patch: '{workspace.ToDisplay(absolute)}' is targeted more than once by this patch; " +
                                         "merge the hunks for one file into a single '--- a/... +++ b/...' section.");

            // 统一资源分类：任一目标命中权限系统保护路径即整份补丁拒绝；
            // 其余类别取最严格聚合注记，授权判定交给权限引擎。
            var targetClassification = resourcePolicy?.Evaluate(absolute, "patch path");
            if (targetClassification is { } evaluated)
                classification = classification is { } aggregate
                    ? new ResourceClassification(ResourceClassification.Strictest(aggregate.Class,
                                               evaluated.Class),
                                                 aggregate.KnownSensitive || evaluated.KnownSensitive)
                    : evaluated;

            targets.Add(absolute);

            var hunks = new JsonArray();
            foreach (var hunk in file.Hunks)
                hunks.Add((JsonNode)new JsonObject
                {
                    ["oldStart"] = hunk.OldStart,
                    ["oldCount"] = hunk.OldCount,
                    ["newStart"] = hunk.NewStart,
                    ["newCount"] = hunk.NewCount,
                    ["oldLines"] = ToArray(hunk.OldLines),
                    ["newLines"] = ToArray(hunk.NewLines)
                });

            plan.Add((JsonNode)new JsonObject
            {
                ["path"]      = absolute,
                ["isNewFile"] = file.IsNewFile,
                ["hunks"]     = hunks
            });
        }

        args["patch"] = patchText; // 原样保留原始输入，供审计与展示。
        args["_plan"] = plan;      // 已解析的权威计划；Execute 只读此字段。

        var display = targets.Select(workspace.ToDisplay).ToList();
        return new ToolPreparation
        {
            ToolName               = Definition.Name,
            CallId                 = call.Id,
            Arguments              = args,
            Capability             = "filesystem.write",
            ExecutionPolicy        = WorkspaceFileToolPolicy.Identity(workspace.Root),
            Summary                = $"apply_patch: modify {display.Count} file(s): {string.Join(", ", display)}",
            TargetPaths            = targets,
            ResourceClassification = classification,
            InstructionScopes      = targets.Select(path => new InstructionScope(path, InstructionScopeKind.File)).ToArray()
        };
    }

    /// <summary>
    ///     <para>分两阶段执行准备计划：先读取并在内存中应用全部文件，再在全部成功后顺序提交写入。</para>
    ///     <para>
    ///         Executes the prepared plan in two phases: apply every file in memory, then commit writes only after
    ///         all succeed.
    ///     </para>
    /// </summary>
    public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        var plan    = ReadPlan(preparation);
        var changes = new List<PatchChange>();

        try
        {
            foreach (var file in plan)
                preparation.Coverage?.EnsureCoveredDirectory(Path.GetDirectoryName(file.Path)!);
            // 第一阶段：逐目标读取并在内存中应用 hunk；任何不匹配都在写入前抛出。
            var applied = new List<(string Path, string Text, bool IsNew, byte[]? ExpectedOriginalSha256)>(plan.Count);
            var totalBytes = 0;
            foreach (var file in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var absolute = file.Path;
                if (Directory.Exists(absolute))
                    return new ToolResult
                    {
                        Succeeded = false,
                        Content   = $"{workspace.ToDisplay(absolute)} is a directory; apply_patch cannot modify it."
                    };

                var exists = File.Exists(absolute);
                switch (exists)
                {
                    case true when file.IsNewFile :
                        return new ToolResult
                        {
                            Succeeded = false,
                            Content =
                                $"File already exists: {workspace.ToDisplay(absolute)}; a new-file patch cannot modify it."
                        };
                    case false when !file.IsNewFile :
                        return new ToolResult
                        {
                            Succeeded = false,
                            Content   = $"File not found: {workspace.ToDisplay(absolute)}"
                        };
                    // 执行期复检最终目标：修改场景叶子已存在可直接检查；新文件路径尚不存在
                    // （链接解析会抛出），改经最近存在的祖先目录校验。
                    case true :
                        workspace.EnsureFinalTargetInside(absolute, false, "File");
                        // 统一资源策略的执行期复核：Prepare 与 Execute 之间新增的链接改向
                        // 不得落入权限系统保护路径。
                        resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");
                        break;
                    default :
                        EnsureNewFileInside(workspace, absolute);
                        resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");
                        break;
                }

                var     original               = string.Empty;
                byte[]? expectedOriginalSha256 = null;
                if (exists)
                {
                    var input = await ReadOriginalAsync(absolute, Math.Min(MaxFileBytes, MaxTotalBytes - totalBytes),
                                                        cancellationToken).ConfigureAwait(false);
                    original               =  input.Text;
                    expectedOriginalSha256 =  input.Sha256;
                    totalBytes             += input.Bytes;
                }

                var text = PatchApplier.Apply(original, file.Hunks);
                if (file.IsNewFile && text.Length > 0 && !text.EndsWith('\n')) text += '\n';

                var outputBytes = Encoding.UTF8.GetByteCount(text);
                if (outputBytes > MaxFileBytes)
                    throw new
                        InvalidDataException($"Output for '{workspace.ToDisplay(absolute)}' exceeds the 4 MiB file limit.");

                totalBytes += outputBytes;
                if (totalBytes > MaxTotalBytes)
                    throw new InvalidDataException("Patch exceeds the 16 MiB combined input/output budget.");

                applied.Add((absolute, text, file.IsNewFile, expectedOriginalSha256));
            }

            // 第二阶段：全部目标匹配成功，开始提交写入。
            var currentFileIndex = -1;
            try
            {
                for (var index = 0; index < applied.Count; index++)
                {
                    currentFileIndex = index;
                    var (path, text, isNew, expectedOriginalSha256) = applied[index];
                    cancellationToken.ThrowIfCancellationRequested();
                    if (isNew)
                    {
                        EnsureNewFileInside(workspace, path);
                        resourcePolicy?.EnsureNotPermissionProtected(path, "File");
                        var parent = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    }
                    else
                    {
                        workspace.EnsureFinalTargetInside(path, false, "File");
                        resourcePolicy?.EnsureNotPermissionProtected(path, "File");
                    }

                    var file   = plan[index];
                    var change = CreateChange(file, PatchChange.UnknownState);
                    changes.Add(change);
                    WriteAttemptStarting?.Invoke(path);

                    // CreateNew 同时防止覆盖校验阶段之后才出现的文件（含并发进程创建的文件）。
                    var failure = await WriteUtf8WithOutcomeAsync(path, text, isNew, cancellationToken, workspace,
                                                                  resourcePolicy,
                                                                  preparation.Coverage is null
                                                                      ? null
                                                                      : preparation.Coverage.EnsureCoveredDirectory,
                                                                  expectedOriginalSha256)
                        .ConfigureAwait(false);
                    if (failure is not null)
                    {
                        if (failure.Exception is OperationCanceledException)
                            return HandleWriteCancellation(plan, index, path, failure, changes, workspace,
                                                           cancellationToken);

                        var summary = BuildPartialProgressSummary(plan, index, workspace);
                        return CreateWriteFailureResult("apply_patch", failure, changes, summary);
                    }

                    // writer 和 stream 都成功释放后，才能升级为 confirmed。
                    changes[^1] = change with { State = PatchChange.ConfirmedState };
                    WriteCompleted?.Invoke(path);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                var summary = currentFileIndex >= 0
                    ? BuildPartialProgressSummary(plan, currentFileIndex, workspace)
                    : null;
                return CreateExceptionFailureResult("apply_patch", ex, changes, summary);
            }

            var changed = plan.Select(f => workspace.ToDisplay(f.Path)).ToList();
            return new ToolResult
            {
                Succeeded    = true,
                Content      = $"Applied patch to {changed.Count} file(s): {string.Join(", ", changed)}",
                PatchChanges = changes.ToArray()
            };
        }
        catch (OperationCanceledException ex) when (ex is not ToolExecutionCanceledException &&
                                                    cancellationToken.IsCancellationRequested)
        {
            if (changes.Count == 0)
                return CreateCanceledBeforeWriteResult("apply_patch");

            if (changes.All(change => change.State == PatchChange.ConfirmedState))
                return CreateCanceledWithProgressResult("apply_patch", plan, changes.Count, workspace, changes);

            // 仅在仍存在未知变更状态时抛出不确定取消异常以触发检查阻断。
            throw new ToolExecutionCanceledException(new ToolResult
            {
                Succeeded           = false,
                ExecutionIncomplete = true,
                Content =
                    "apply_patch was cancelled; recorded file states may be partial.",
                PatchChanges = changes.ToArray()
            }, cancellationToken, ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return CreateExceptionFailureResult("apply_patch", ex, changes);
        }
    }

    /// <summary>
    ///     <para>从已解析计划生成一个带当时 unified diff 的文件变更事实。</para>
    ///     <para>Creates one file-change fact with its original unified diff from the resolved plan.</para>
    /// </summary>
    private PatchChange CreateChange(ResolvedPatchFile file, string state)
    {
        var display = workspace.ToDisplay(file.Path);
        return new PatchChange(
                               display,
                               file.IsNewFile ? PatchChange.CreateOperation : PatchChange.ModifyOperation,
                               BuildDiff(display, file.IsNewFile, file.Hunks),
                               state);
    }

    /// <summary>
    ///     <para>从 hunk 计划重建每个文件的统一差异，使结果不依赖后来的工作区内容。</para>
    ///     <para>Rebuilds each file’s unified diff from planned hunks so facts do not depend on later workspace contents.</para>
    /// </summary>
    private static string BuildDiff(string displayPath, bool isNewFile, IReadOnlyList<PatchHunk> hunks)
    {
        var builder = new StringBuilder();
        builder.Append("--- ").Append(isNewFile ? "/dev/null" : $"a/{displayPath}").Append('\n');
        builder.Append("+++ b/").Append(displayPath).Append('\n');

        foreach (var hunk in hunks)
        {
            builder.Append("@@ -").Append(hunk.OldStart).Append(',').Append(hunk.OldCount)
                   .Append(" +").Append(hunk.NewStart).Append(',').Append(hunk.NewCount)
                   .Append(" @@\n");

            // 先匹配公共前后缀；中间按删除加新增重建，首尾显式输出上下文。
            var prefix = 0;
            while (prefix < hunk.OldLines.Count && prefix < hunk.NewLines.Count &&
                   string.Equals(hunk.OldLines[prefix], hunk.NewLines[prefix], StringComparison.Ordinal))
                prefix++;

            var suffix = 0;
            while (suffix < hunk.OldLines.Count - prefix && suffix < hunk.NewLines.Count - prefix &&
                   string.Equals(hunk.OldLines[^(suffix + 1)], hunk.NewLines[^(suffix + 1)], StringComparison.Ordinal))
                suffix++;

            for (var index = 0; index < prefix; index++)
                builder.Append(' ').Append(hunk.OldLines[index]).Append('\n');

            for (var index = prefix; index < hunk.OldLines.Count - suffix; index++)
                builder.Append('-').Append(hunk.OldLines[index]).Append('\n');

            for (var index = prefix; index < hunk.NewLines.Count - suffix; index++)
                builder.Append('+').Append(hunk.NewLines[index]).Append('\n');

            for (var index = hunk.OldLines.Count - suffix; index < hunk.OldLines.Count; index++)
                builder.Append(' ').Append(hunk.OldLines[index]).Append('\n');
        }

        return builder.ToString();
    }

    // 测试挂钩：仅用于测试覆盖写入中取消、临时文件清理失败与 Windows 替换重试分支，生产代码不设置。
    internal static Action<string>?         BeforeReplaceHookForTesting    { get; set; }
    internal static Action<string>?         DeleteTempFileHookForTesting   { get; set; }
    internal static Action<string, string>? ReplaceFileHookForTesting      { get; set; }
    internal static int?                    ReplaceRetryTimeoutMsForTesting { get; set; }
    internal static int?                    ReplaceRetryDelayMsForTesting   { get; set; }

    /// <summary>
    ///     <para>记录单次文件写入失败的阶段、重试次数、原始异常、目标是否确定未变更及可选清理异常。</para>
    ///     <para>
    ///         Captures the stage, retry count, underlying exception, target-unchanged guarantee, and optional temp
    ///         cleanup exception for a file write failure.
    ///     </para>
    /// </summary>
    internal sealed record FileWriteFailure(
        string Stage, int RetryCount, Exception Exception, bool TargetUnchanged, Exception? CleanupException = null);

    /// <summary>
    ///     <para>通过同目录临时文件原子替换写入 UTF-8（无 BOM）文本，避免取消或写入失败截断原文件。</para>
    ///     <para>
    ///         Writes UTF-8 (no BOM) text via a same-directory temp file and atomic replace so cancellation or write
    ///         failures never truncate the target file.
    ///     </para>
    /// </summary>
    internal static Task WriteUtf8Async(
        string path, string text, bool createNew, CancellationToken cancellationToken,
        Workspace? workspace = null, ResourceAccessPolicy? resourcePolicy = null,
        Action<string>? ensureCoveredDirectory = null) =>
        WriteTextFileAsync(path, text, new UTF8Encoding(false), createNew, cancellationToken,
                           workspace, resourcePolicy, ensureCoveredDirectory);

    /// <summary>
    ///     <para>通过同目录临时文件原子替换写入 UTF-8（无 BOM）文本，并返回结构化写入失败诊断而非抛出写入异常。</para>
    ///     <para>
    ///         Writes UTF-8 (no BOM) text via a same-directory temp file and atomic replace, returning structured
    ///         failure diagnostics instead of throwing write exceptions.
    ///     </para>
    /// </summary>
    internal static Task<FileWriteFailure?> WriteUtf8WithOutcomeAsync(
        string path, string text, bool createNew, CancellationToken cancellationToken,
        Workspace? workspace = null, ResourceAccessPolicy? resourcePolicy = null,
        Action<string>? ensureCoveredDirectory = null, byte[]? expectedOriginalSha256 = null) =>
        WriteTextFileWithOutcomeAsync(path, text, new UTF8Encoding(false), createNew, cancellationToken,
                                      workspace, resourcePolicy, ensureCoveredDirectory, expectedOriginalSha256);

    /// <summary>
    ///     <para>
    ///         使用指定编码通过同目录临时文件原子替换写入文本，保留符号链接目标、文件权限/ACL 及新建防覆盖语义。
    ///     </para>
    ///     <para>
    ///         Writes text with the specified encoding via a same-directory temp file and atomic replace while
    ///         preserving symlink targets, file permissions/ACLs, and create-new non-overwrite semantics.
    ///     </para>
    /// </summary>
    internal static async Task WriteTextFileAsync(
        string path, string text, Encoding encoding, bool createNew, CancellationToken cancellationToken,
        Workspace? workspace = null, ResourceAccessPolicy? resourcePolicy = null,
        Action<string>? ensureCoveredDirectory = null)
    {
        var failure = await WriteTextFileWithOutcomeAsync(path, text, encoding, createNew, cancellationToken,
                                                          workspace, resourcePolicy, ensureCoveredDirectory)
            .ConfigureAwait(false);
        if (failure is null) return;

        if (failure.CleanupException is not null)
            throw new IOException(
                $"{failure.Exception.Message} (failed to delete temporary file: {failure.CleanupException.Message})",
                new AggregateException(failure.Exception, failure.CleanupException));

        throw failure.Exception;
    }

    /// <summary>
    ///     <para>
    ///         使用指定编码通过同目录临时文件原子替换写入文本；在 Windows 上对瞬时替换冲突执行有界重试，
    ///         在每次重试前校验目标未被并发修改，并返回包含失败阶段、重试次数与目标未变更判定的诊断结果。
    ///     </para>
    ///     <para>
    ///         Writes text with the specified encoding via a same-directory temp file and atomic replace, applying
    ///         bounded retries for transient Windows replacement conflicts, checking for concurrent target edits
    ///         before attempts, and returning structured failure diagnostics.
    ///     </para>
    /// </summary>
    internal static async Task<FileWriteFailure?> WriteTextFileWithOutcomeAsync(
        string path, string text, Encoding encoding, bool createNew, CancellationToken cancellationToken,
        Workspace? workspace = null, ResourceAccessPolicy? resourcePolicy = null,
        Action<string>? ensureCoveredDirectory = null, byte[]? expectedOriginalSha256 = null)
    {
        var        stage            = "resolve-target";
        var        attempts         = 0;
        var        inReplaceAttempt = false;
        string?    tempPath         = null;
        Exception? primaryException = null;
        Exception? cleanupException = null;
        var        targetUnchanged  = true;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = ResolveWriteTargetPath(path, createNew);
            if (!createNew)
            {
                ValidateWriteTarget(path, targetPath, workspace, resourcePolicy, ensureCoveredDirectory);
                if (expectedOriginalSha256 is not null)
                    await EnsureTargetMatchesHashAsync(targetPath, expectedOriginalSha256, cancellationToken)
                        .ConfigureAwait(false);
            }

            var directory = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrEmpty(directory)) directory = Directory.GetCurrentDirectory();

            tempPath = Path.Combine(directory, $".tinyharness-write-{Guid.NewGuid():N}.tmp");

            stage = "create-temp";
            var streamOptions = new FileStreamOptions
            {
                Mode       = FileMode.CreateNew,
                Access     = FileAccess.Write,
                Share      = FileShare.None,
                BufferSize = 64 * 1024,
                Options    = FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows())
                streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            await using (var stream = new FileStream(tempPath, streamOptions))
            await using (var writer = new StreamWriter(stream, encoding))
            {
                stage = "write-temp";
                await writer.WriteAsync(text.AsMemory(), cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            BeforeReplaceHookForTesting?.Invoke(tempPath);
            cancellationToken.ThrowIfCancellationRequested();

            if (createNew)
            {
                stage = "create-new";
                File.Move(tempPath, targetPath, overwrite : false);
            }
            else if (OperatingSystem.IsWindows())
            {
                stage = "replace";
                var retryTimeoutMs = ReplaceRetryTimeoutMsForTesting ?? AtomicFileReplacement.DefaultRetryTimeoutMs;
                var retryDelayMs   = ReplaceRetryDelayMsForTesting   ?? AtomicFileReplacement.DefaultRetryDelayMs;
                var replaceAction  = ReplaceFileHookForTesting       ?? DefaultWindowsReplace;

                await AtomicFileReplacement.CommitAsync(
                    tempPath, targetPath, retryTimeoutMs, retryDelayMs, cancellationToken,
                    beforeAttempt : () =>
                    {
                        inReplaceAttempt = false;
                        ValidateWriteTarget(path, targetPath, workspace, resourcePolicy, ensureCoveredDirectory);
                    },
                    destinationExists : _ => true,
                    commitAction : (source, destination, _) =>
                    {
                        attempts++;
                        inReplaceAttempt = true;
                        try
                        {
                            replaceAction(source, destination);
                            inReplaceAttempt = false;
                        }
                        catch (IOException ex) when (AtomicFileReplacement.IsTransientCommitFailure(ex))
                        {
                            // Win32 32/33/1175 保证源与目标保持原名未替换；清零标记避免重试等待期间取消误判为未知。
                            inReplaceAttempt = false;
                            throw;
                        }
                    },
                    validateBeforeAttemptAsync : expectedOriginalSha256 is null
                        ? null
                        : async ct =>
                        {
                            inReplaceAttempt = false;
                            ValidateWriteTarget(path, targetPath, workspace, resourcePolicy, ensureCoveredDirectory);
                            await EnsureTargetMatchesHashAsync(targetPath, expectedOriginalSha256, ct)
                                .ConfigureAwait(false);
                        }).ConfigureAwait(false);
            }
            else
            {
                stage = "unix-replace";
                UnixFileReplacement.Replace(tempPath, targetPath, cancellationToken);
            }
        }
        catch (OperationCanceledException ex) when (ex is not ToolExecutionCanceledException &&
                                                    cancellationToken.IsCancellationRequested)
        {
            primaryException = ex;
            targetUnchanged  = !inReplaceAttempt;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            primaryException = ex;
            targetUnchanged  = IsTargetGuaranteedUnchanged(stage, inReplaceAttempt, ex);
        }
        catch (Exception ex)
        {
            primaryException = ex;
            throw;
        }
        finally
        {
            if (tempPath is not null)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        if (DeleteTempFileHookForTesting is not null)
                            DeleteTempFileHookForTesting(tempPath);
                        else
                            File.Delete(tempPath);
                    }
                }
                catch (Exception cleanupError)
                {
                    Trace.TraceWarning($"Failed to delete temporary file '{tempPath}': {cleanupError.Message}");
                    if (primaryException is null)
                    {
                        primaryException = new IOException(
                            $"Failed to delete temporary file '{tempPath}': {cleanupError.Message}", cleanupError);
                        stage           = "cleanup-temp";
                        targetUnchanged = false;
                    }
                    else
                    {
                        // 保留原始主异常及其 HRESULT（含取消异常），仅单独记录清理失败以阻断降级。
                        cleanupException = cleanupError;
                        targetUnchanged  = false;
                    }
                }
            }
        }

        if (primaryException is null) return null;

        var retryCount = Math.Max(0, attempts - 1);
        return new FileWriteFailure(stage, retryCount, primaryException, targetUnchanged, cleanupException);
    }

    /// <summary>
    ///     <para>根据结构化写入失败构建工具结果；仅当目标确定未变更且临时文件无残留时移除未知变更记录。</para>
    ///     <para>
    ///         Builds a tool result from a structured write failure, removing the uncommitted unknown change entry only
    ///         when the target file is guaranteed unchanged and temporary file cleanup succeeded.
    ///     </para>
    /// </summary>
    internal static ToolResult CreateWriteFailureResult(
        string toolName, FileWriteFailure failure, List<PatchChange> changes, string? partialProgressSummary = null)
    {
        var targetConfirmedUnchanged = failure.TargetUnchanged && failure.CleanupException is null;
        if (targetConfirmedUnchanged && changes.Count > 0 && changes[^1].State == PatchChange.UnknownState)
            changes.RemoveAt(changes.Count - 1);

        var hresult = failure.Exception.HResult != 0
            ? $", HRESULT 0x{failure.Exception.HResult:X8}"
            : string.Empty;
        var cleanupNote = failure.CleanupException is not null
            ? $" (failed to delete temporary file: {failure.CleanupException.Message})"
            : string.Empty;
        var progressNote = string.IsNullOrWhiteSpace(partialProgressSummary)
            ? string.Empty
            : $" {partialProgressSummary}";
        var message =
            $"{toolName} failed at stage '{failure.Stage}' ({failure.Exception.GetType().Name}{hresult}, retries: {failure.RetryCount}): {failure.Exception.Message}{cleanupNote}{progressNote}";

        return new ToolResult
        {
            Succeeded           = false,
            ExecutionIncomplete = !targetConfirmedUnchanged && (changes.Count > 0 || failure.CleanupException is not null),
            Content             = message,
            PatchChanges        = changes.Count == 0 ? null : changes.ToArray()
        };
    }

    /// <summary>
    ///     <para>构建写入开始前被取消的确定性工具结果；目标文件未变更，不触发检查阻断。</para>
    ///     <para>Builds a deterministic cancelled result before any write starts; no files were modified and inspection is not triggered.</para>
    /// </summary>
    internal static ToolResult CreateCanceledBeforeWriteResult(string toolName, string? displayPath = null) => new()
    {
        Succeeded                = false,
        ConfirmedNotDispatched   = true,
        CanceledWithKnownOutcome = true,
        Content                  = string.IsNullOrWhiteSpace(displayPath)
            ? $"{toolName} was cancelled before modifying any files."
            : $"{toolName} was cancelled before modifying {displayPath}; no files were modified."
    };

    /// <summary>
    ///     <para>处理单文件写入阶段捕获到的用户取消：目标确认未变更且无残留临时文件时返回确定结果，否则抛出不确定取消异常。</para>
    ///     <para>
    ///         Handles user cancellation captured during single-file write: returns a deterministic result when the target is
    ///         proven unchanged with no leftover temp file, or throws <see cref="ToolExecutionCanceledException" /> otherwise.
    ///     </para>
    /// </summary>
    internal static ToolResult HandleSingleFileWriteCancellation(
        string toolName, string displayPath, FileWriteFailure failure, List<PatchChange> changes,
        CancellationToken cancellationToken)
    {
        var targetConfirmedUnchanged = failure.TargetUnchanged && failure.CleanupException is null;
        if (!targetConfirmedUnchanged)
            throw CreateUncertainCancellationException(toolName, failure, changes, cancellationToken);

        if (changes.Count > 0 && changes[^1].State == PatchChange.UnknownState)
            changes.RemoveAt(changes.Count - 1);

        if (string.Equals(failure.Stage, "resolve-target", StringComparison.Ordinal))
            return CreateCanceledBeforeWriteResult(toolName, displayPath);

        return new ToolResult
        {
            Succeeded                = false,
            CanceledWithKnownOutcome = true,
            Content                  = $"{toolName} was cancelled at stage '{failure.Stage}' before modifying {displayPath}; no files were modified."
        };
    }

    private static ToolResult HandleWriteCancellation(
        IReadOnlyList<ResolvedPatchFile> plan, int fileIndex, string path, FileWriteFailure failure,
        List<PatchChange> changes, Workspace workspace, CancellationToken cancellationToken)
    {
        var targetConfirmedUnchanged = failure.TargetUnchanged && failure.CleanupException is null;
        if (!targetConfirmedUnchanged)
        {
            var summary = BuildPartialProgressSummary(plan, fileIndex, workspace);
            throw CreateUncertainCancellationException("apply_patch", failure, changes, cancellationToken, summary);
        }

        if (changes.Count > 0 && changes[^1].State == PatchChange.UnknownState)
            changes.RemoveAt(changes.Count - 1);

        if (changes.Count == 0)
        {
            var display = workspace.ToDisplay(path);
            if (string.Equals(failure.Stage, "resolve-target", StringComparison.Ordinal))
                return CreateCanceledBeforeWriteResult("apply_patch");

            return new ToolResult
            {
                Succeeded                = false,
                CanceledWithKnownOutcome = true,
                Content                  = $"apply_patch was cancelled at stage '{failure.Stage}' before modifying {display}; no files were modified."
            };
        }

        return CreateCanceledWithProgressResult("apply_patch", plan, fileIndex, workspace, changes, failure.Stage);
    }

    private static ToolResult CreateCanceledWithProgressResult(
        string toolName, IReadOnlyList<ResolvedPatchFile> plan, int canceledIndex, Workspace workspace,
        List<PatchChange> changes, string? stage = null)
    {
        var succeeded  = plan.Take(canceledIndex).Select(f => workspace.ToDisplay(f.Path)).ToList();
        var notStarted = plan.Skip(canceledIndex).Select(f => workspace.ToDisplay(f.Path)).ToList();
        var progress   = $"Partial {toolName} progress: succeeded=[{string.Join(", ", succeeded)}], " +
                         $"not_started=[{string.Join(", ", notStarted)}].";
        var stageNote = string.IsNullOrWhiteSpace(stage) ? string.Empty : $" at stage '{stage}'";
        return new ToolResult
        {
            Succeeded                = false,
            CanceledWithKnownOutcome = true,
            Content                  = $"{toolName} was cancelled{stageNote} after modifying {changes.Count} of {plan.Count} file(s). {progress}",
            PatchChanges             = changes.ToArray()
        };
    }

    private static ToolExecutionCanceledException CreateUncertainCancellationException(
        string toolName, FileWriteFailure failure, List<PatchChange> changes, CancellationToken cancellationToken,
        string? partialProgressSummary = null)
    {
        var cleanupNote = failure.CleanupException is not null
            ? $" (failed to delete temporary file: {failure.CleanupException.Message})"
            : string.Empty;
        var progressNote = string.IsNullOrWhiteSpace(partialProgressSummary)
            ? string.Empty
            : $" {partialProgressSummary}";
        var message =
            $"{toolName} was cancelled at stage '{failure.Stage}'; recorded file state may be partial{cleanupNote}.{progressNote}";
        return new ToolExecutionCanceledException(new ToolResult
        {
            Succeeded           = false,
            ExecutionIncomplete = true,
            Content             = message,
            PatchChanges        = changes.Count == 0 ? null : changes.ToArray()
        }, cancellationToken, failure.Exception);
    }

    private static string? BuildPartialProgressSummary(
        IReadOnlyList<ResolvedPatchFile> plan, int failedIndex, Workspace workspace)
    {
        if (plan.Count <= 1) return null;

        var succeeded  = plan.Take(failedIndex).Select(f => workspace.ToDisplay(f.Path)).ToList();
        var failed     = workspace.ToDisplay(plan[failedIndex].Path);
        var notStarted = plan.Skip(failedIndex + 1).Select(f => workspace.ToDisplay(f.Path)).ToList();

        return $"Partial apply_patch progress: succeeded=[{string.Join(", ", succeeded)}], " +
               $"failed=[{failed}], not_started=[{string.Join(", ", notStarted)}].";
    }

    private static async Task EnsureTargetMatchesHashAsync(
        string targetPath, byte[] expectedOriginalSha256, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(targetPath, FileMode.Open, FileAccess.Read,
                                                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                                FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > MaxFileBytes)
            throw new IOException(
                $"Target file '{targetPath}' was modified concurrently (exceeds {MaxFileBytes} byte limit); aborting replacement to avoid overwriting newer changes.");

        using var hasher     = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var       buffer     = new byte[64 * 1024];
        var       totalBytes = 0;
        while (true)
        {
            var count = Math.Min(buffer.Length, MaxFileBytes - totalBytes + 1);
            var read  = await stream.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;

            totalBytes += read;
            if (totalBytes > MaxFileBytes)
                throw new IOException(
                    $"Target file '{targetPath}' was modified concurrently (exceeds {MaxFileBytes} byte limit); aborting replacement to avoid overwriting newer changes.");

            hasher.AppendData(buffer, 0, read);
        }

        var actualHash = hasher.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedOriginalSha256))
            throw new IOException(
                $"Target file '{targetPath}' was modified concurrently; aborting replacement to avoid overwriting newer changes.");
    }

    /// <summary>
    ///     <para>将未进入写入阶段或外层捕获的文件工具异常转换为包含异常类型与 HRESULT 的工具失败结果。</para>
    ///     <para>Converts a tool exception into a failed <see cref="ToolResult" /> with exception type and HRESULT.</para>
    /// </summary>
    internal static ToolResult CreateExceptionFailureResult(
        string toolName, Exception exception, List<PatchChange> changes, string? partialProgressSummary = null)
    {
        var hresult = exception.HResult != 0 ? $", HRESULT 0x{exception.HResult:X8}" : string.Empty;
        var progressNote = string.IsNullOrWhiteSpace(partialProgressSummary)
            ? string.Empty
            : $" {partialProgressSummary}";
        return new ToolResult
        {
            Succeeded           = false,
            ExecutionIncomplete = changes.Any(change => change.State == PatchChange.UnknownState),
            Content             = $"{toolName} failed ({exception.GetType().Name}{hresult}): {exception.Message}{progressNote}",
            PatchChanges        = changes.Count == 0 ? null : changes.ToArray()
        };
    }

    private static void ValidateWriteTarget(
        string path, string targetPath, Workspace? workspace, ResourceAccessPolicy? resourcePolicy,
        Action<string>? ensureCoveredDirectory)
    {
        // 对解析后的最终链接目标再次校验工作区边界、权限策略与指令覆盖，消除检查到替换之间的不一致。
        workspace?.EnsureFinalTargetInside(targetPath, false, "File");
        resourcePolicy?.EnsureNotPermissionProtected(targetPath, "File");
        if (!string.Equals(targetPath, path, StringComparison.Ordinal))
        {
            var targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir)) ensureCoveredDirectory?.Invoke(targetDir);
        }
    }

    private static void DefaultWindowsReplace(string tempPath, string targetPath)
    {
        // File.Replace 调用 Win32 ReplaceFileW，原子替换内容的同时保留目标文件的 ACL 与元数据。
        File.Replace(tempPath, targetPath, destinationBackupFileName : null, ignoreMetadataErrors : false);
    }

    private static bool IsTargetGuaranteedUnchanged(string stage, bool inReplaceAttempt, Exception ex)
    {
        switch (stage)
        {
            case "resolve-target":
            case "create-temp":
            case "write-temp":
            case "create-new":
                return true;
            case "replace":
                if (!inReplaceAttempt) return true;
                return ex is IOException ioEx && AtomicFileReplacement.IsTransientCommitFailure(ioEx);
            default:
                return false;
        }
    }

    private static string ResolveWriteTargetPath(string path, bool createNew)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is null) return path;

        if (createNew)
            throw new IOException($"Cannot create new file '{path}': a symbolic link already exists at this path.");

        var resolved = info.ResolveLinkTarget(returnFinalTarget : true);
        if (resolved is null || !resolved.Exists)
            throw new IOException($"Cannot overwrite broken symbolic link '{path}'.");

        return resolved.FullName;
    }

    internal static async Task<(string Text, int Bytes, byte[] Sha256)> ReadOriginalAsync(
        string path, int byteLimit, CancellationToken cancellationToken)
    {
        var rawBytes = await ReadRawBytesAsync(path, byteLimit, cancellationToken).ConfigureAwait(false);
        using var stream = new MemoryStream(rawBytes, writable : false);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false), rawBytes.Length,
                SHA256.HashData(rawBytes));
    }

    /// <summary>
    ///     <para>读取原文件并严格识别可保留的编码与 BOM；无法可靠解码时拒绝编辑。</para>
    ///     <para>
    ///         Reads the original file while strictly identifying its preservable encoding and BOM; rejects files
    ///         that cannot be decoded reliably.
    ///     </para>
    /// </summary>
    internal static async Task<(string Text, int Bytes, Encoding Encoding, byte[] Sha256)> ReadOriginalWithEncodingAsync(
        string path, int byteLimit, CancellationToken cancellationToken)
    {
        var rawBytes = await ReadRawBytesAsync(path, byteLimit, cancellationToken).ConfigureAwait(false);
        var (encoding, preambleLength) = DetectEncodingFromBom(rawBytes);
        try
        {
            var text = encoding.GetString(rawBytes, preambleLength, rawBytes.Length - preambleLength);
            return (text, rawBytes.Length, encoding, SHA256.HashData(rawBytes));
        }
        catch (DecoderFallbackException ex)
        {
            throw new
                InvalidDataException($"File '{path}' cannot be decoded reliably as {encoding.EncodingName}: {ex.Message}",
                                     ex);
        }
    }

    private static (Encoding Encoding, int PreambleLength) DetectEncodingFromBom(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return (new UTF8Encoding(encoderShouldEmitUTF8Identifier : true, throwOnInvalidBytes : true), 3);

        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0x00 && bytes[3] == 0x00)
            return (new UTF32Encoding(bigEndian : false, byteOrderMark : true, throwOnInvalidCharacters : true), 4);

        if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 && bytes[2] == 0xFE && bytes[3] == 0xFF)
            return (new UTF32Encoding(bigEndian : true, byteOrderMark : true, throwOnInvalidCharacters : true), 4);

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return (new UnicodeEncoding(bigEndian : false, byteOrderMark : true, throwOnInvalidBytes : true), 2);

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return (new UnicodeEncoding(bigEndian : true, byteOrderMark : true, throwOnInvalidBytes : true), 2);

        return (new UTF8Encoding(encoderShouldEmitUTF8Identifier : false, throwOnInvalidBytes : true), 0);
    }

    private static async Task<byte[]> ReadRawBytesAsync(
        string path, int byteLimit, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                                                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length > byteLimit)
            throw new
                InvalidDataException($"Input '{path}' exceeds the {byteLimit} byte read limit (4 MiB per file, 16 MiB combined input/output budget).");

        using var bytes  = new MemoryStream();
        var       buffer = new byte[64 * 1024];
        while (true)
        {
            // 比剩余预算多探测一个字节，文件增长不会把长度检查变成无限读取或静默截断。
            var count = Math.Min(buffer.Length, byteLimit - (int)bytes.Length + 1);
            var read  = await stream.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;

            if (bytes.Length + read > byteLimit)
                throw new InvalidDataException($"Input '{path}' grew beyond the {byteLimit} byte read limit.");

            bytes.Write(buffer, 0, read);
        }

        return bytes.ToArray();
    }

    /// <summary>
    ///     <para>从准备参数反序列化内部权威计划；字段缺失或结构损坏会拒绝执行。</para>
    ///     <para>Deserializes the authoritative internal plan and rejects missing or malformed fields.</para>
    /// </summary>
    private static IReadOnlyList<ResolvedPatchFile> ReadPlan(ToolPreparation preparation)
    {
        var node = preparation.Arguments["_plan"] as JsonArray
                ?? throw new InvalidDataException("apply_patch: missing prepared plan.");

        var files = new List<ResolvedPatchFile>(node.Count);
        foreach (var item in node)
        {
            var obj = item as JsonObject
                   ?? throw new InvalidDataException("apply_patch: malformed prepared plan.");

            var path = obj["path"]?.GetValue<string>()
                    ?? throw new InvalidDataException("apply_patch: prepared plan is missing a path.");
            var isNew = obj["isNewFile"]?.GetValue<bool>() ?? false;

            var hunks = new List<PatchHunk>();
            foreach (var hunkNode in obj["hunks"] as JsonArray ?? [])
            {
                var hunk = hunkNode as JsonObject
                        ?? throw new InvalidDataException("apply_patch: malformed prepared hunk.");
                hunks.Add(new PatchHunk(hunk["oldStart"]?.GetValue<int>() ??
                                        throw new InvalidDataException("apply_patch: missing oldStart."),
                                        hunk["oldCount"]?.GetValue<int>() ??
                                        throw new InvalidDataException("apply_patch: missing oldCount."),
                                        hunk["newStart"]?.GetValue<int>() ??
                                        throw new InvalidDataException("apply_patch: missing newStart."),
                                        hunk["newCount"]?.GetValue<int>() ??
                                        throw new InvalidDataException("apply_patch: missing newCount."),
                                        ReadStringArray(hunk, "oldLines"),
                                        ReadStringArray(hunk, "newLines")));
            }

            files.Add(new ResolvedPatchFile(path, isNew, hunks));
        }

        return files;
    }

    /// <summary>
    ///     <para>从准备好的 hunk 对象复制字符串行数组。</para>
    ///     <para>Copies a string-line array from a prepared hunk object.</para>
    /// </summary>
    private static IReadOnlyList<string> ReadStringArray(JsonObject hunk, string key)
    {
        var array = hunk[key] as JsonArray ?? [];
        var lines = new List<string>(array.Count);
        foreach (var item in array) lines.Add(item?.GetValue<string>() ?? string.Empty);

        return lines;
    }

    /// <summary>
    ///     <para>
    ///         对尚不存在的新文件检查最近的已有祖先目录，防止经符号链接或 junction 逃逸工作区；
    ///         词法范围已由 Prepare 约束，这里复检最近存在祖先的链接链（叶子创建前不可能是链接）。
    ///     </para>
    ///     <para>
    ///         Verifies that a not-yet-existing file cannot escape the workspace through a symlinked
    ///         ancestor directory. The lexical path was already confined by Prepare; this re-checks
    ///         the nearest existing ancestor's link chain, since the leaf itself cannot be a link
    ///         before it is created.
    ///     </para>
    /// </summary>
    internal static void EnsureNewFileInside(Workspace workspace, string absolute)
    {
        var ancestor = Path.GetDirectoryName(absolute);

        while (ancestor is not null && !Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);

        if (ancestor is not null) workspace.EnsureFinalTargetInside(ancestor, true, "Directory");
    }

    /// <summary>
    ///     <para>把文本行复制为独立 JSON 数组，供不可变准备计划保存。</para>
    ///     <para>Copies text lines into an independent JSON array for the immutable prepared plan.</para>
    /// </summary>
    private static JsonArray ToArray(IEnumerable<string> lines)
    {
        var array = new JsonArray();
        foreach (var line in lines) array.Add((JsonNode?)JsonValue.Create(line));

        return array;
    }

    private sealed record ResolvedPatchFile(string Path, bool IsNewFile, IReadOnlyList<PatchHunk> Hunks);
}
