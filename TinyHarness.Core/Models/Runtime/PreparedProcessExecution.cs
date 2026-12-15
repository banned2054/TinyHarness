namespace TinyHarness.Core.Models.Runtime;

using TinyHarness.Core.Models.Runtime.WindowsSandbox;
using TinyHarness.Core.Services.Runtime.WindowsSandbox;

/// <summary>
///     Prepare 阶段冻结的进程执行计划：直接启动的 executable、逐项 arguments、工作目录、
///     超时秒数，以及 Windows cmd 专用的原始命令尾。权限审批与执行后端消费同一实例，
///     执行阶段不再重新解释原始模型参数。
///     The frozen process-execution plan produced by Prepare: a directly launched
///     executable, per-item arguments, working directory, timeout in seconds, and
///     the raw command tail used only for Windows cmd. Approval and the execution
///     backend consume the same instance; raw model arguments are never
///     re-interpreted at execution time.
/// </summary>
/// <remarks>
///     <para>
///         NetworkAccessEnabled 表达该命令获得的逐次在线审批；常设网络策略由执行后端自带，
///         两者任一为真即按在线执行。GrantScope 是 Prepare 期冻结的沙箱能力扩展（活动 grant
///         根的快照解析结果），仅供 WindowsSandbox 后端消费；host 后端忽略它，撤销与存活性
///         由授权侧在执行前复核。
///     </para>
///     <para>
///         NetworkAccessEnabled carries the per-command online grant; the standing
///         network policy lives with the execution backend, and either one being true
///         selects online execution. GrantScope is the sandbox capability extension
///         frozen at Prepare (the snapshot-resolved active grant roots), consumed only
///         by the WindowsSandbox backend; the host backend ignores it, and revocation
///         and liveness are re-checked by the authorization side before execution.
///     </para>
/// </remarks>
public sealed record PreparedProcessExecution(
    string                Executable,
    IReadOnlyList<string> Arguments,
    string                WorkingDirectory,
    int                   TimeoutSeconds,
    bool                  WorkspaceExecutable,
    string?               RawCmdCommand,
    bool                  NetworkAccessEnabled     = false,
    SandboxGrantScope?    GrantScope               = null,
    string?               ResolvedExecutable       = null,
    SandboxFileIdentity?  ExecutableIdentity       = null,
    string?               ExecutableSha256         = null,
    string?               VerifiedWorkingDirectory = null,
    SandboxFileIdentity?  WorkingDirectoryIdentity = null,
    string?               VerifiedWorkspaceRoot    = null)
{
    // RawCmdCommand 只编码 cmd 的原始命令尾；其他 shell 模式同样经解释器执行。
    internal bool UsesShellInterpreter { get; init; }

    // 仅在能够确认子进程输出为 UTF-8（如注入 UTF-8 初始化前缀的 Windows PowerShell）时显式指定 UTF-8 解码，
    // 避免把 cmd 或原生命令的系统代码页输出误按 UTF-8 解码。
    internal bool UsesUtf8Output { get; init; }

    internal bool IsDirectInvocation => !UsesShellInterpreter && RawCmdCommand is null;
}

/// <summary>
///     <para>
///         宿主启动时绑定已复核的可执行文件和工作目录身份，持久规则额外绑定工作区根身份。
///         <c>HostProcessBackend</c> 锁定并复核这些对象，直到进程启动。
///     </para>
///     <para>
///         Binds the verified executable and working directory for one host launch, plus the workspace root
///         for persistent rules. <c>HostProcessBackend</c> locks and verifies these objects through process start.
///     </para>
/// </summary>
/// <param name="AllowInterpreters">
///     <para>
///         单次人工宿主审批绑定的启动目标允许解释器与脚本（审批绑定完整参数）；持久命令规则绑定的
///         目标仍应用解释器准入排除。默认 false 保持持久规则语义。
///     </para>
///     <para>
///         The launch target bound by a single human host approval allows interpreters and scripts (the
///         approval binds the exact argument array), while a persistent-rule target keeps the interpreter
///         admission exclusion. Defaults to false, preserving persistent-rule semantics.
///     </para>
/// </param>
public sealed record HostProcessLaunchBinding(
    string              ResolvedExecutable,
    SandboxFileIdentity ExecutableIdentity,
    string              ExecutableSha256,
    string              WorkspaceFinalPath,
    string              WorkingDirectoryFinalPath,
    SandboxFileIdentity WorkingDirectoryIdentity,
    bool                AllowInterpreters = false)
{
    internal SandboxFileIdentity? WorkspaceIdentity { get; init; }
}
