using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Permissions;

/// <summary>
///     <para>保存宿主决定的工作区访问限制；切换使之前准备的工具计划失效。</para>
///     <para>Holds host-controlled workspace restrictions; transitions invalidate previously prepared tools.</para>
/// </summary>
public sealed class WorkspaceAccessState(WorkspaceDirectoryIdentity identity)
{
    public WorkspaceDirectoryIdentity Identity { get; } = identity;

    public bool IsReadOnly { get; private set; } = true;
    public long Revision   { get; private set; }

    /// <summary>
    ///     <para>在宿主工具边界切换限制，每次切换均废弃旧准备计划。</para>
    ///     <para>Changes restrictions at a host tool boundary, invalidating previous preparations.</para>
    /// </summary>
    public void SetReadOnly(bool readOnly)
    {
        IsReadOnly = readOnly;
        Revision++;
    }

    /// <summary>
    ///     <para>包装工具，使权限状态、目录身份与实际执行保持一致。</para>
    ///     <para>Wraps a tool to bind permissions, directory identity and actual execution.</para>
    /// </summary>
    public ITool Guard(Func<ITool> source) => new GuardedTool(this, source);

    // 派发复核读取内层冻结计划；实际执行仍通过守卫。
    internal sealed class GuardedTool(WorkspaceAccessState state, Func<ITool> source) : ITool
    {
        public ToolDefinition Definition => source().Definition;

        public ToolPreparation Prepare(ChatToolCall call) => Bind(source(), call);

        /// <summary>
        ///     <para>等待内层可取消准备完成，再绑定当前工作区修订。</para>
        ///     <para>Awaits cancellable inner preparation before binding the current workspace revision.</para>
        /// </summary>
        public async ValueTask<ToolPreparation> PrepareAsync(ChatToolCall call, CancellationToken cancellationToken)
        {
            var tool = source();
            var plan = await tool.PrepareAsync(call, cancellationToken).ConfigureAwait(false);
            return Bind(tool, plan);
        }

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
        {
            if (preparation.McpImageApproval is not null && cancellationToken.IsCancellationRequested)
                return Task.FromResult(ImageDispatchRefused("The run was cancelled before the image request was sent."));

            HostProcessDispatchLock.ThrowIfCancelledBeforeStart(cancellationToken);
            GuardedPlan plan;
            try
            {
                plan = ValidateExecutionPlan(preparation);
            }
            catch (Exception ex) when (preparation.McpImageApproval is not null &&
                                       ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Task.FromResult(ImageDispatchRefused("Workspace access changed before the image request was sent."));
            }

            return plan.Tool.ExecuteAsync(WithOuterCoverage(preparation, plan.Preparation), cancellationToken);
        }

        private static ToolResult ImageDispatchRefused(string reason) => new()
        {
            Succeeded = false,
            ConfirmedNotDispatched = true,
            Content = reason
        };

        internal Task<ToolResult> ExecuteConfirmedProposalAsync(
            ToolPreparation preparation, PersistentCommandRuleProposal proposal,
            Func<CancellationToken, Task> validateBeforeCommitAsync, CancellationToken cancellationToken,
            Func<Action, CancellationToken, Task>? commitConfirmationAsync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var plan = ValidateExecutionPlan(preparation);

            async Task ValidateGuardedProposalAsync(CancellationToken token)
            {
                await validateBeforeCommitAsync(token).ConfigureAwait(false);
                ValidateExecutionPlan(preparation);
            }

            return ManageCommandRulesTool.DispatchConfirmedProposalAsync(
                plan.Tool, WithOuterCoverage(preparation, plan.Preparation), proposal,
                ValidateGuardedProposalAsync, cancellationToken, commitConfirmationAsync);
        }

        internal GuardedPlan ValidateExecutionPlan(ToolPreparation preparation)
        {
            if (preparation.ExecutionPlan is not GuardedPlan plan ||
                plan.Owner != this ||
                plan.Revision != state.Revision)
                throw new InvalidOperationException("Workspace access changed; prepare and authorize the tool again.");
            if (state.IsReadOnly && !ToolCapabilities.IsReadOnly(plan.Preparation.Capability))
                throw new
                    InvalidOperationException("This workspace is read-only. Use the host /trust command to change access.");
            state.Identity.EnsureUnchanged();
            return plan;
        }

        private static ToolPreparation WithOuterCoverage(ToolPreparation outer, ToolPreparation inner) =>
            outer.Coverage is { } coverage ? inner.WithInstructionCoverage(coverage) : inner;

        private ToolPreparation Bind(ITool tool, ChatToolCall call) => Bind(tool, tool.Prepare(call));

        private ToolPreparation Bind(ITool tool, ToolPreparation plan)
        {
            var policy = $"{plan.ExecutionPolicy}\nworkspace-access={state.Revision};read-only={state.IsReadOnly}";
            return new ToolPreparation
            {
                ToolName               = plan.ToolName,
                CallId                 = plan.CallId,
                Arguments              = plan.Arguments,
                Capability             = plan.Capability,
                Summary                = plan.Summary,
                RiskLevel              = plan.RiskLevel,
                SessionConstraint      = plan.SessionConstraint,
                SessionGrantConstraint = $"{plan.SessionGrantConstraint ?? plan.SessionConstraint}\n{policy}",
                ExecutionPolicy        = policy,
                TargetPaths            = plan.TargetPaths,
                InstructionScopes      = plan.InstructionScopes,
                // 机械传播内层计划已声明的事实字段；此处不做任何授权判断。
                RequestedBackend       = plan.RequestedBackend,
                RequestedWriteRoots    = plan.RequestedWriteRoots,
                RequiresNetworkAccess  = plan.RequiresNetworkAccess,
                ResourceClassification = plan.ResourceClassification,
                ExternalCallTarget     = plan.ExternalCallTarget,
                McpImageApproval       = plan.McpImageApproval,
                ExecutionPlan          = new GuardedPlan(this, tool, plan, state.Revision)
            };
        }

        // internal：派发前复核（FrozenCapabilityScopeReader）需穿透包装读取冻结的进程计划。
        internal sealed record GuardedPlan(GuardedTool Owner, ITool Tool, ToolPreparation Preparation, long Revision);
    }
}
