using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Tools;

/// <summary>
///     列举工作区目录内容的只读工具。目录名以“/”结尾；递归时跳过常见构建与版本控制目录，
///     并通过统一遍历器限制数量和链接行为。可选的 <see cref="WorkerReadPolicy" /> 只由
///     WorkerRunner 注入：Prepare 拒绝范围外的显式路径，枚举结果逐项过滤且被排除目录不下降。
///     list_files: lists the entries of a workspace directory. Directory entries are
///     suffixed with '/'; recursive walks omit and never descend into well-known
///     build/version-control directories (see <see cref="DirectoryWalker" />). The
///     optional <see cref="WorkerReadPolicy" />, injected only by the WorkerRunner,
///     rejects out-of-scope explicit paths in Prepare and filters enumeration results
///     without descending into excluded directories. The optional
///     <see cref="ResourceAccessPolicy" /> classifies the target under the unified
///     resource policy: permission-system protected paths are rejected in Prepare and
///     re-checked over the final landing in Execute; other classes become annotations.
/// </summary>
public sealed class ListFilesTool(
    Workspace             workspace,
    WorkerReadPolicy?     workerPolicy   = null,
    ResourceAccessPolicy? resourcePolicy = null) : ITool
{
    private const int MaxEntries = 500;

    private static readonly JsonObject Schema = new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = new JsonObject
            {
                ["type"]        = "string",
                ["description"] = "Directory to inspect, relative to the workspace root (default \".\")."
            },
            ["recursive"] = new JsonObject
            {
                ["type"]        = "boolean",
                ["description"] = "Recurse into subdirectories (default false)."
            },
            ["maxDepth"] = new JsonObject
            {
                ["type"]        = "integer",
                ["description"] = "Maximum recursion depth when recursive (default: unlimited)."
            }
        }
    };

    public ToolDefinition Definition { get; } = new()
    {
        Name = "list_files",
        Description = "Lists files and directories inside the workspace. Returns one entry per line; " +
                      "directories end with '/'. Paths are relative to the workspace root.",
        Parameters = Schema
    };

    /// <summary>
    ///     <para>校验路径与遍历参数；只读计划的规则范围限于列举目标的祖先链。</para>
    ///     <para>
    ///         Validates paths and traversal arguments; the read-only plan's instruction scope follows the target's ancestor
    ///         chain.
    ///     </para>
    /// </summary>
    public ToolPreparation Prepare(ChatToolCall call)
    {
        var args      = ToolArgs.ParseObject(call);
        var rawPath   = JsonArgs.Optional(args, "path", ".");
        var recursive = JsonArgs.OptionalBool(args, "recursive", false);
        var maxDepth  = JsonArgs.OptionalInt(args, "maxDepth");
        if (maxDepth is < 1)
            throw new InvalidDataException("Tool argument 'maxDepth' must be a positive integer when provided.");

        if (!recursive && maxDepth is not null)
            throw new InvalidDataException("Tool argument 'maxDepth' requires 'recursive' to be true.");

        var (absolute, classification) = WorkspaceFileToolPolicy.FreezeReadTarget(workspace, rawPath, args, workerPolicy, resourcePolicy);
        return new ToolPreparation
        {
            ToolName        = Definition.Name,
            CallId          = call.Id,
            Arguments       = args,
            Capability      = "filesystem.list",
            ExecutionPolicy = WorkspaceFileToolPolicy.Identity(workspace.Root),
            Summary = $"list_files {workspace.ToDisplay(absolute)}" + (recursive
                ? maxDepth is null ? " (recursive)" : $" (recursive, depth {maxDepth})"
                : string.Empty),
            TargetPaths            = [absolute],
            ResourceClassification = classification,
            InstructionScopes =
            [
                new InstructionScope(absolute, InstructionScopeKind.Directory)
            ]
        };
    }

    /// <summary>
    ///     重新确认最终路径边界后列举目录，返回稳定排序的相对路径并明确标注截断。
    ///     Rechecks the final path boundary, lists the directory, and returns sorted relative paths with explicit truncation.
    /// </summary>
    public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        var absolute = ToolArgs.ReadAbsolute(preparation, "path");
        if (!Directory.Exists(absolute))
            return Task.FromResult(new ToolResult
            {
                Succeeded = false,
                Content   = $"Directory not found: {workspace.ToDisplay(absolute)}"
            });

        workspace.EnsureFinalTargetInside(absolute, true, "Directory");
        // 统一资源策略的执行期复核：Prepare 与 Execute 之间新增的链接改向不得落入权限系统保护路径。
        resourcePolicy?.EnsureNotPermissionProtected(absolute, "Directory");
        // 工作区链接边界之外的第二层：显式列举的目录经链接解析后的落点也必须落在
        // worker 读取范围内，否则 junction 可能把 focus 外目录的内容列出来。
        // A second layer beyond the workspace link boundary: the resolved landing of an explicitly
        // listed directory must also be inside the worker read scope, or a junction could list
        // names from outside the focus.
        workerPolicy?.EnsureFinalAccessAllowed(absolute);
        preparation.Coverage?.EnsureCoveredDirectory(absolute);
        var recursive = JsonArgs.OptionalBool(preparation.Arguments, "recursive", false);
        var maxDepth  = JsonArgs.OptionalInt(preparation.Arguments, "maxDepth");

        var sensitiveSkipped = 0;
        var excludeEntry = WorkspaceFileToolPolicy.CreateReadEntryExclusion(workerPolicy, resourcePolicy,
                                                                           preparation.ResourceClassification,
                                                                           () => sensitiveSkipped++);
        var result = DirectoryWalker.CollectEntries(absolute, recursive, maxDepth, MaxEntries, cancellationToken,
                                                    excludeEntry);
        if (result.Entries.Count == 0)
            return Task.FromResult(new ToolResult
            {
                Succeeded = true,
                Content   = $"(no entries in {workspace.ToDisplay(absolute)})"
            });

        var lines = new List<string>(result.Entries.Count);
        foreach (var entry in result.Entries)
        {
            var isDir = Directory.Exists(entry);
            lines.Add(workspace.ToDisplay(entry) + (isDir ? "/" : string.Empty));
        }

        if (result.Truncated) lines.Add($"... (only the first {MaxEntries} entries are shown)");

        if (sensitiveSkipped > 0)
            lines.Add($"... (skipped {sensitiveSkipped} path(s) inside sensitive locations that were not approved " +
                      "for this listing)");

        return Task.FromResult(new ToolResult { Succeeded = true, Content = string.Join('\n', lines) });
    }
}
