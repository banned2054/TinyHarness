using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Session;

/// <summary>
///     <para>一次普通 Run 向外部工具提供者提出的发现请求：运行身份、保留的内置工具名与工具调用时限。</para>
///     <para>
///         The discovery request one ordinary run hands to the external tool provider: the run identity, the reserved
///         built-in tool names and the tool call timeout.
///     </para>
/// </summary>
public sealed class SessionMcpToolRequest
{
    public required string SessionId { get; init; }

    public required string RunId { get; init; }

    public required string WorkspaceRoot { get; init; }

    /// <summary>
    ///     <para>已被内置工具与宿主自有工具占用的名称；外部工具与之撞名时不注册。</para>
    ///     <para>
    ///         Names already taken by built-in and host-owned tools; an external tool with such a name is not
    ///         registered.
    ///     </para>
    /// </summary>
    public required IReadOnlyList<string> ReservedToolNames { get; init; }

    /// <summary>
    ///     <para>单次外部工具调用的时限，覆盖从发送到拿到回答的整段时间；非正值使用提供者的缺省时限。</para>
    ///     <para>
    ///         The timeout of one external tool call, covering the whole time from sending to receiving the answer; a
    ///         non-positive value selects the provider's default.
    ///     </para>
    /// </summary>
    public required TimeSpan ToolTimeout { get; init; }

    /// <summary>
    ///     <para>检查宿主已登记的实际凭据，供本 Run 的外部工具检查待发送参数。</para>
    ///     <para>Checks credentials registered by the host for validating this run's outbound tool arguments.</para>
    /// </summary>
    internal Func<string, bool>? ContainsKnownCredential { get; init; }

    /// <summary>
    ///     <para>由宿主复核全局沙箱就绪与当前运行许可；缺失时 stdio 不启动。</para>
    ///     <para>Rechecks global sandbox readiness and current run admission through the host; absent means no stdio launch.</para>
    /// </summary>
    internal Func<CancellationToken, ValueTask<bool>>? EnsureMcpStdioSandboxReadyAsync { get; init; }

    /// <summary>
    ///     <para>仅向人工审批当前冻结的 stdio 启动，独立于每次工具调用审批。</para>
    ///     <para>Asks a human to approve only this frozen stdio launch, independently of per-call approval.</para>
    /// </summary>
    internal Func<McpStdioLaunchApprovalRequest, CancellationToken, Task<ApprovalResolution>>? ApproveStdioStartAsync { get; init; }

    /// <summary>
    ///     <para>补充输入使旧启动审批失效，不取消整个 Run 或 HTTP 发现。</para>
    ///     <para>An amendment invalidates the prior launch approval without cancelling the run or HTTP discovery.</para>
    /// </summary>
    internal CancellationToken StdioStartInvalidationToken { get; init; }

    /// <summary>
    ///     <para>记录启动复核时的暂停修订，并在 Windows 恢复挂起线程时提交。</para>
    ///     <para>Captures the pause revision for launch validation and commits when Windows resumes the suspended thread.</para>
    /// </summary>
    internal (Func<long> PauseRevision, Action<long, Action, CancellationToken> Commit)? StdioStartControl { get; init; }
}

/// <summary>
///     <para>一次 Run 专用的外部工具集合；释放时关闭它持有的连接与传输。</para>
///     <para>
///         The external tool set dedicated to one run; releasing it closes the connections and transports it owns.
///     </para>
/// </summary>
public interface ISessionMcpToolSet : IAsyncDisposable
{
    /// <summary>
    ///     <para>本 Run 发现并登记的外部工具。</para>
    ///     <para>The external tools discovered and registered for this run.</para>
    /// </summary>
    IReadOnlyList<ITool> Tools { get; }
}

/// <summary>
///     <para>
///         普通 Run 的外部 MCP 工具提供者。宿主在提交实际任务后、首个模型请求前调用一次，得到本 Run 专用的
///         工具集合并合并进同一个不可变 <see cref="ToolRegistry" />；只读 worker、会话标题生成与 AI 审核员
///         不经过这个入口。实现不得因单个 server 的问题抛出异常，这类问题以可见诊断报告并跳过该 server。
///     </para>
///     <para>
///         The external MCP tool provider for ordinary runs. The host calls it once after an actual task is submitted
///         and before the first model request, obtaining the tool set dedicated to this run and merging it into the same
///         immutable <see cref="ToolRegistry" />; read-only workers, session title generation and AI reviewers never go
///         through this entry. Implementations must not throw for a single server's problems, which are reported as
///         visible diagnostics with that server skipped.
///     </para>
/// </summary>
public interface ISessionMcpToolProvider
{
    /// <summary>
    ///     <para>为一次 Run 发现外部工具；调用方取消通过 <paramref name="cancellationToken" /> 中断发现。</para>
    ///     <para>
    ///         Discovers external tools for one run; caller cancellation interrupts discovery through
    ///         <paramref name="cancellationToken" />.
    ///     </para>
    /// </summary>
    Task<ISessionMcpToolSet> CreateAsync(SessionMcpToolRequest request, CancellationToken cancellationToken);
}
