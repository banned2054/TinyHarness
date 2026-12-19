using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     <para>
///         基于精确文本匹配的局部编辑工具，无需计算 unified diff 行号。Prepare 阶段解析并校验目标路径与参数，
///         Execute 阶段在工作区与资源策略复检后执行唯一匹配（或显式全量）替换并记录变更事实。
///     </para>
///     <para>
///         Exact-text file editing tool that does not require unified diff line numbers. Prepare resolves and
///         validates the target path and arguments; Execute re-verifies workspace and resource policies, applies
///         a unique (or explicit replace-all) match, and records file-change facts.
///     </para>
/// </summary>
public sealed class EditFileTool(Workspace workspace, ResourceAccessPolicy? resourcePolicy = null) : ITool
{
    private const int MaxTextChars = 256 * 1024;
    private const int MaxFileBytes = 4   * 1024 * 1024;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Path to the existing workspace file to edit."
            },
            ["target"] = new JsonObject
            {
                ["type"]        = "string",
                ["maxLength"]   = MaxTextChars,
                ["description"] = "Exact existing text to replace. Must match once unless replaceAll is true."
            },
            ["replacement"] = new JsonObject
            {
                ["type"]        = "string",
                ["maxLength"]   = MaxTextChars,
                ["description"] = "Replacement text (empty string deletes the target text)."
            },
            ["replaceAll"] = new JsonObject
            {
                ["type"]        = "boolean",
                ["description"] = "When true, replaces every occurrence of target; defaults to false."
            }
        },
        ["required"] = new JsonArray("path", "target", "replacement")
    };

    public ToolDefinition Definition { get; } = new()
    {
        Name = "edit_file",
        Description =
            "Replaces exact text in an existing workspace file without requiring unified diff line numbers.",
        Parameters = Schema
    };

    /// <summary>
    ///     <para>校验编辑参数与目标路径，并生成供审批和执行使用的不可变计划。</para>
    ///     <para>Validates edit arguments and target path, producing an immutable plan for approval and execution.</para>
    /// </summary>
    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args        = ToolArgs.ParseObject(call);
        var path        = JsonArgs.Required(args, "path");
        var target      = JsonArgs.RequiredAllowEmpty(args, "target");
        var replacement = JsonArgs.RequiredAllowEmpty(args, "replacement");
        var replaceAll  = JsonArgs.OptionalBool(args, "replaceAll", false);

        if (target.Length == 0) throw new InvalidDataException("edit_file: 'target' must not be empty.");
        if (target.Length > MaxTextChars)
            throw new InvalidDataException($"edit_file: 'target' exceeds the {MaxTextChars} character limit.");
        if (replacement.Length > MaxTextChars)
            throw new InvalidDataException($"edit_file: 'replacement' exceeds the {MaxTextChars} character limit.");

        var absolute       = workspace.ResolveInside(path, "edit path");
        var classification = resourcePolicy?.Evaluate(absolute, "edit path");
        var display        = workspace.ToDisplay(absolute);

        args["path"]        = display;
        args["target"]      = target;
        args["replacement"] = replacement;
        args["replaceAll"]  = replaceAll;
        args["_plan"] = new JsonObject
        {
            ["path"]        = absolute,
            ["target"]      = target,
            ["replacement"] = replacement,
            ["replaceAll"]  = replaceAll
        };

        return new ToolPreparation
        {
            ToolName               = Definition.Name,
            CallId                 = call.Id,
            Arguments              = args,
            Capability             = "filesystem.write",
            ExecutionPolicy        = WorkspaceFileToolPolicy.Identity(workspace.Root),
            Summary                = $"edit_file: edit {display}",
            TargetPaths            = [absolute],
            ResourceClassification = classification,
            InstructionScopes      = [new InstructionScope(absolute, InstructionScopeKind.File)]
        };
    }

    /// <summary>
    ///     <para>复检路径与权限后读取原文件、执行精确文本替换并写回文件。</para>
    ///     <para>Re-checks path and policy, reads the file, performs exact-text replacement, and writes it back.</para>
    /// </summary>
    public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        var plan    = ReadPlan(preparation);
        var changes = new List<PatchChange>();
        var display = workspace.ToDisplay(plan.Path);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var absolute = plan.Path;
            preparation.Coverage?.EnsureCoveredDirectory(Path.GetDirectoryName(absolute)!);

            if (Directory.Exists(absolute))
                return Failed($"{display} is a directory; edit_file cannot modify it.");

            if (!File.Exists(absolute))
                return Failed($"File not found: {display}");

            workspace.EnsureFinalTargetInside(absolute, false, "File");
            resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");

            var input = await ApplyPatchTool.ReadOriginalWithEncodingAsync(absolute, MaxFileBytes, cancellationToken)
                                              .ConfigureAwait(false);
            var original = input.Text;
            var encoding = input.Encoding;
            var (matchedTarget, appliedReplacement) = ResolveLineEndings(original, plan.Target, plan.Replacement);

            var count = CountOccurrences(original, matchedTarget, plan.ReplaceAll);
            if (count == 0)
                return Failed($"target text was not found in {display}.");
            if (!plan.ReplaceAll && count > 1)
                return Failed($"target text matched 2 times or more in {display}; " +
                              "include more surrounding context or set replaceAll=true.");

            var replacementCount = plan.ReplaceAll ? count : 1;
            var preambleBytes    = encoding.GetPreamble().Length;
            var estimatedBytes = (long)preambleBytes + encoding.GetByteCount(original) +
                                 (long)replacementCount *
                                 ((long)encoding.GetByteCount(appliedReplacement) -
                                  encoding.GetByteCount(matchedTarget));
            if (estimatedBytes > MaxFileBytes)
                throw new InvalidDataException($"Output for '{display}' exceeds the 4 MiB file limit.");

            var updated = plan.ReplaceAll
                ? original.Replace(matchedTarget, appliedReplacement, StringComparison.Ordinal)
                : ReplaceFirst(original, matchedTarget, appliedReplacement);

            var outputBytes = (long)preambleBytes + encoding.GetByteCount(updated);
            if (outputBytes > MaxFileBytes)
                throw new InvalidDataException($"Output for '{display}' exceeds the 4 MiB file limit.");

            workspace.EnsureFinalTargetInside(absolute, false, "File");
            resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");

            var preview = BuildDiffPreview(display, matchedTarget, appliedReplacement);
            var change  = new PatchChange(display, PatchChange.ModifyOperation, preview, PatchChange.UnknownState);
            changes.Add(change);

            var failure = await ApplyPatchTool.WriteTextFileWithOutcomeAsync(
                absolute, updated, encoding, false, cancellationToken, workspace, resourcePolicy,
                preparation.Coverage is null ? null : preparation.Coverage.EnsureCoveredDirectory, input.Sha256)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                if (failure.Exception is OperationCanceledException)
                    return ApplyPatchTool.HandleSingleFileWriteCancellation("edit_file", display, failure, changes,
                                                                            cancellationToken);

                return ApplyPatchTool.CreateWriteFailureResult("edit_file", failure, changes);
            }

            changes[^1] = change with { State = PatchChange.ConfirmedState };

            return new ToolResult
            {
                Succeeded    = true,
                Content      = $"Edited {display} ({count} replacement(s)).",
                PatchChanges = changes.ToArray()
            };
        }
        catch (OperationCanceledException ex) when (ex is not ToolExecutionCanceledException &&
                                                    cancellationToken.IsCancellationRequested)
        {
            if (changes.Count == 0)
                return ApplyPatchTool.CreateCanceledBeforeWriteResult("edit_file", display);

            throw new ToolExecutionCanceledException(new ToolResult
            {
                Succeeded           = false,
                ExecutionIncomplete = true,
                Content             = "edit_file was cancelled; recorded file state may be partial.",
                PatchChanges        = changes.ToArray()
            }, cancellationToken, ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ApplyPatchTool.CreateExceptionFailureResult("edit_file", ex, changes);
        }
    }

    private static (string Target, string Replacement) ResolveLineEndings(
        string original, string target, string replacement)
    {
        if (!original.Contains("\r\n", StringComparison.Ordinal)) return (target, replacement);

        if (ContainsBareLf(target))
        {
            var normalized = NormalizeToCrlf(target);
            // 以 LF 开头时，只有完整包含前面的 CR 才能替换该换行。
            if (target[0] == '\n' && normalized.Length > target.Length + 1 &&
                original.Contains("\r" + target, StringComparison.Ordinal))
                throw new InvalidDataException("Target splits a CRLF sequence; include the complete line ending.");
            if (!original.Contains(normalized, StringComparison.Ordinal)) return (target, replacement);
            if (HasExactMatch(original, target))
                throw new InvalidDataException("Target matches both LF and CRLF lines; include more surrounding context.");
            target = normalized;
        }

        return (target, replacement.Contains('\n') ? NormalizeToCrlf(replacement) : replacement);
    }

    private static bool HasExactMatch(string original, string target)
    {
        var index = 0;
        while ((index = original.IndexOf(target, index, StringComparison.Ordinal)) >= 0)
        {
            if (target[0] != '\n' || index == 0 || original[index - 1] != '\r') return true;
            index++;
        }

        return false;
    }

    private static string NormalizeToCrlf(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\n", "\r\n", StringComparison.Ordinal);

    private static bool ContainsBareLf(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (text[i] == '\n' && (i == 0 || text[i - 1] != '\r'))
                return true;

        return false;
    }

    private static int CountOccurrences(string text, string value, bool replaceAll)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            // 唯一性检查包含重叠起点；全量替换按 string.Replace 的非重叠语义计数。
            if (!replaceAll && count == 2) return count;
            index += replaceAll ? value.Length : 1;
        }

        return count;
    }

    private static string ReplaceFirst(string text, string target, string replacement)
    {
        var index = text.IndexOf(target, StringComparison.Ordinal);
        return string.Concat(text.AsSpan(0, index), replacement, text.AsSpan(index + target.Length));
    }

    private static string BuildDiffPreview(string displayPath, string target, string replacement)
    {
        var builder = new StringBuilder();
        builder.Append("--- a/").Append(displayPath).Append('\n');
        builder.Append("+++ b/").Append(displayPath).Append('\n');
        foreach (var line in SplitLines(target)) builder.Append('-').Append(line).Append('\n');
        foreach (var line in SplitLines(replacement)) builder.Append('+').Append(line).Append('\n');
        return builder.ToString();
    }

    private static string[] SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static ToolResult Failed(string message) => new()
    {
        Succeeded = false,
        Content   = $"edit_file failed: {message}"
    };

    private static EditPlan ReadPlan(ToolPreparation preparation)
    {
        var obj = preparation.Arguments["_plan"] as JsonObject
               ?? throw new InvalidDataException("edit_file: missing prepared plan.");
        var path        = obj["path"]?.GetValue<string>() ?? throw new InvalidDataException("edit_file: missing path.");
        var target      = obj["target"]?.GetValue<string>() ?? throw new InvalidDataException("edit_file: missing target.");
        var replacement = obj["replacement"]?.GetValue<string>() ?? string.Empty;
        var replaceAll  = obj["replaceAll"]?.GetValue<bool>() ?? false;
        return new EditPlan(path, target, replacement, replaceAll);
    }

    private sealed record EditPlan(string Path, string Target, string Replacement, bool ReplaceAll);
}
