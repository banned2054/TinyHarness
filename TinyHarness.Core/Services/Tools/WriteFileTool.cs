using System.Text;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     <para>
///         工作区文件新建与整文件写入工具。Prepare 阶段解析并校验目标路径与内容上限，
///         Execute 阶段在工作区与资源策略复检后写入文件并记录变更事实。
///     </para>
///     <para>
///         Workspace file creation and full-content write tool. Prepare resolves and validates the target path
///         and content limit; Execute re-verifies workspace and resource policies, writes the file, and records
///         file-change facts.
///     </para>
/// </summary>
public sealed class WriteFileTool(Workspace workspace, ResourceAccessPolicy? resourcePolicy = null) : ITool
{
    private const int MaxContentChars = 256 * 1024;
    private const int MaxFileBytes    = 4   * 1024 * 1024;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Path to the workspace file to write."
            },
            ["content"] = new JsonObject
            {
                ["type"]        = "string",
                ["maxLength"]   = MaxContentChars,
                ["description"] = "Full text content to write to the file."
            },
            ["overwrite"] = new JsonObject
            {
                ["type"]        = "boolean",
                ["description"] = "When true, allows overwriting an existing file; defaults to false."
            }
        },
        ["required"] = new JsonArray("path", "content")
    };

    public ToolDefinition Definition { get; } = new()
    {
        Name        = "write_file",
        Description = "Creates a new workspace file or overwrites an existing file with full content.",
        Parameters  = Schema
    };

    /// <summary>
    ///     <para>校验写入参数与目标路径，并生成供审批和执行使用的不可变计划。</para>
    ///     <para>Validates write arguments and target path, producing an immutable plan for approval and execution.</para>
    /// </summary>
    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args      = ToolArgs.ParseObject(call);
        var path      = JsonArgs.Required(args, "path");
        var content   = JsonArgs.RequiredAllowEmpty(args, "content");
        var overwrite = JsonArgs.OptionalBool(args, "overwrite", false);

        if (content.Length > MaxContentChars)
            throw new InvalidDataException($"write_file: 'content' exceeds the {MaxContentChars} character limit.");

        var absolute       = workspace.ResolveInside(path, "write path");
        var classification = resourcePolicy?.Evaluate(absolute, "write path");
        var display        = workspace.ToDisplay(absolute);

        args["path"]      = display;
        args["content"]   = content;
        args["overwrite"] = overwrite;
        args["_plan"] = new JsonObject
        {
            ["path"]      = absolute,
            ["content"]   = content,
            ["overwrite"] = overwrite
        };

        return new ToolPreparation
        {
            ToolName               = Definition.Name,
            CallId                 = call.Id,
            Arguments              = args,
            Capability             = "filesystem.write",
            ExecutionPolicy        = WorkspaceFileToolPolicy.Identity(workspace.Root),
            Summary                = $"write_file: write {display}",
            TargetPaths            = [absolute],
            ResourceClassification = classification,
            InstructionScopes      = [new InstructionScope(absolute, InstructionScopeKind.File)]
        };
    }

    /// <summary>
    ///     <para>复检路径与权限后创建或覆写目标文件，并记录变更事实。</para>
    ///     <para>Re-checks path and policy, creates or overwrites the target file, and records change facts.</para>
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
                return Failed($"{display} is a directory; write_file cannot overwrite it.");

            var exists = File.Exists(absolute);
            if (exists && !plan.Overwrite)
                return Failed($"File already exists: {display}; use edit_file or set overwrite=true.");

            if (exists)
                workspace.EnsureFinalTargetInside(absolute, false, "File");
            else
                ApplyPatchTool.EnsureNewFileInside(workspace, absolute);

            resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");

            var outputBytes = Encoding.UTF8.GetByteCount(plan.Content);
            if (outputBytes > MaxFileBytes)
                throw new InvalidDataException($"Output for '{display}' exceeds the 4 MiB file limit.");

            if (!exists)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parent = Path.GetDirectoryName(absolute);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                ApplyPatchTool.EnsureNewFileInside(workspace, absolute);
            }
            else
            {
                workspace.EnsureFinalTargetInside(absolute, false, "File");
            }

            resourcePolicy?.EnsureNotPermissionProtected(absolute, "File");

            var operation = exists ? PatchChange.ModifyOperation : PatchChange.CreateOperation;
            var change    = new PatchChange(display, operation, plan.Content, PatchChange.UnknownState);
            changes.Add(change);

            var failure = await ApplyPatchTool.WriteUtf8WithOutcomeAsync(
                absolute, plan.Content, !exists, cancellationToken, workspace, resourcePolicy,
                preparation.Coverage is null ? null : preparation.Coverage.EnsureCoveredDirectory)
                .ConfigureAwait(false);
            if (failure is not null)
            {
                if (failure.Exception is OperationCanceledException)
                    return ApplyPatchTool.HandleSingleFileWriteCancellation("write_file", display, failure, changes,
                                                                            cancellationToken);

                return ApplyPatchTool.CreateWriteFailureResult("write_file", failure, changes);
            }

            changes[^1] = change with { State = PatchChange.ConfirmedState };

            return new ToolResult
            {
                Succeeded    = true,
                Content      = $"{(exists ? "Overwrote" : "Created")} {display} ({outputBytes} byte(s)).",
                PatchChanges = changes.ToArray()
            };
        }
        catch (OperationCanceledException ex) when (ex is not ToolExecutionCanceledException &&
                                                    cancellationToken.IsCancellationRequested)
        {
            if (changes.Count == 0)
                return ApplyPatchTool.CreateCanceledBeforeWriteResult("write_file", display);

            throw new ToolExecutionCanceledException(new ToolResult
            {
                Succeeded           = false,
                ExecutionIncomplete = true,
                Content             = "write_file was cancelled; recorded file state may be partial.",
                PatchChanges        = changes.ToArray()
            }, cancellationToken, ex);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return ApplyPatchTool.CreateExceptionFailureResult("write_file", ex, changes);
        }
    }

    private static ToolResult Failed(string message) => new()
    {
        Succeeded = false,
        Content   = $"write_file failed: {message}"
    };

    private static WritePlan ReadPlan(ToolPreparation preparation)
    {
        var obj = preparation.Arguments["_plan"] as JsonObject
               ?? throw new InvalidDataException("write_file: missing prepared plan.");
        var path      = obj["path"]?.GetValue<string>() ?? throw new InvalidDataException("write_file: missing path.");
        var content   = obj["content"]?.GetValue<string>() ?? string.Empty;
        var overwrite = obj["overwrite"]?.GetValue<bool>() ?? false;
        return new WritePlan(path, content, overwrite);
    }

    private sealed record WritePlan(string Path, string Content, bool Overwrite);
}
