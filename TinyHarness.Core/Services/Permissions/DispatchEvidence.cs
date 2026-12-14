using TinyHarness.Core.Models.Tools;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>在最终派发守卫通过后、同步提交前复核外部目标。</para>
///     <para>Rechecks the external target after the final dispatch guard and before synchronous commit.</para>
/// </summary>
internal delegate Task ExternalDispatchCommit(
    Func<CancellationToken, Task>? validateTarget, Action commit, CancellationToken cancellationToken);

/// <summary>
///     <para>
///         主循环递交给外部工具的派发证据，绑定权限引擎、冻结计划和已消费的单次凭据。
///         工具可据此在最终派发点复核授权，并将许可装填与补充受理串行化。
///     </para>
///     <para>
///         Dispatch evidence passed by the loop to an external tool, bound to the engine, frozen plan and consumed
///         single-operation credential. The tool can recheck authorization at final dispatch and serialize arming
///         its permit with amendment acceptance.
///     </para>
/// </summary>
internal sealed class DispatchEvidence(
    PermissionEngine permissions, ToolPreparation preparation, PermissionEngine.DispatchAuthorization authorization,
    ExternalDispatchCommit recheckAndCommit)
{
    /// <summary>
    ///     <para>确认签发时的授权修订和当前非只读限制仍允许派发；不重复消费凭据。</para>
    ///     <para>Checks the issued authorization revision and current non-read-only restrictions without spending the credential again.</para>
    /// </summary>
    internal bool IsCurrent =>
        authorization.IsConsumedFor(permissions, preparation, permissions.AuthorizationRevision) &&
        !permissions.DeniesNonReadOnlyCapabilities &&
        permissions.NonReadOnlyBlockReason is null;

    /// <summary>
    ///     <para>比对守卫传入的内层冻结计划；复制指令覆盖凭据不改变计划身份。</para>
    ///     <para>Matches the inner frozen plan passed by the guard; copying instruction coverage preserves its identity.</para>
    /// </summary>
    internal bool Matches(PermissionEngine engine, ToolPreparation execution)
    {
        var authorized = preparation.ExecutionPlan is WorkspaceAccessState.GuardedTool.GuardedPlan guarded
            ? guarded.Preparation
            : preparation;
        return ReferenceEquals(permissions, engine) &&
               execution.ExecutionPlan is not null &&
               ReferenceEquals(authorized.ExecutionPlan, execution.ExecutionPlan) &&
               string.Equals(authorized.CallId, execution.CallId, StringComparison.Ordinal) &&
               string.Equals(authorized.ToolName, execution.ToolName, StringComparison.Ordinal);
    }

    /// <summary>
    ///     <para>复核本轮派发，并在补充受理边界内执行同步提交；阻断由主循环结算。</para>
    ///     <para>Rechecks dispatch and commits synchronously at the amendment boundary; the loop settles any block.</para>
    /// </summary>
    internal Task RecheckAndCommitAsync(
        Func<CancellationToken, Task>? validateTarget, Action commit, CancellationToken cancellationToken) =>
        recheckAndCommit(validateTarget, commit, cancellationToken);
}

/// <summary>
///     <para>
///         派发证据的异步流作用域：只有已消费单次人工批准的外部调用才装填证据，工具包装对内层透明。
///         调用结束后恢复为进入前的值。
///     </para>
///     <para>
///         The async-flow scope populated only for external calls with consumed single-operation human approval.
///         It is transparent through tool wrappers and restores the prior value when the call ends.
///     </para>
/// </summary>
internal static class DispatchEvidenceScope
{
    private static readonly AsyncLocal<DispatchEvidence?> Current = new();

    internal static DispatchEvidence? CurrentEvidence => Current.Value;

    /// <summary>
    ///     <para>在证据作用域内执行一次工具调用；证据只在引擎、计划与凭据相互匹配时成立。</para>
    ///     <para>
    ///         Runs one tool invocation inside the evidence scope; the evidence holds only when engine, plan and
    ///         credential match.
    ///     </para>
    /// </summary>
    internal static async Task<ToolResult> InvokeAsync(
        PermissionEngine? permissions, ToolPreparation preparation,
        PermissionEngine.DispatchAuthorization? authorization, ExternalDispatchCommit recheckAndCommit,
        Func<Task<ToolResult>> execute)
    {
        var previous = Current.Value;
        Current.Value = preparation.Capability == ToolCapabilities.McpCall &&
                        permissions is not null &&
                        authorization is { SingleOperationApproved: true, GrantId: null } &&
                        authorization.IsConsumedFor(permissions, preparation, permissions.AuthorizationRevision)
            ? new DispatchEvidence(permissions, preparation, authorization, recheckAndCommit)
            : null;
        try
        {
            return await execute().ConfigureAwait(false);
        }
        finally
        {
            Current.Value = previous;
        }
    }
}
