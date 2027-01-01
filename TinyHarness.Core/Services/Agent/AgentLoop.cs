using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Context;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.Runtime;
using TinyHarness.Core.Services.Session;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Agent;

internal enum InstructionBoundaryStatus
{
    Unchanged,
    Updated,
    ScopeTooBroad,
    Failed
}

/// <summary>
///     <para>区分首次访问新目录发现规则与已有规则或已探测目录上的真实磁盘变更。</para>
///     <para>
///         Distinguishes first-time rule discovery in newly visited directories from real disk changes to active rules
///         or already-probed directories.
///     </para>
/// </summary>
internal enum InstructionUpdateKind
{
    None,
    ScopeDiscovery,
    DiskChanged
}

internal readonly record struct InstructionBoundaryCheck(
    InstructionBoundaryStatus Status,
    string?                   Error,
    string?                   NewRevision,
    InstructionCoverage?      Coverage,
    InstructionUpdateKind     UpdateKind   = InstructionUpdateKind.None,
    IReadOnlyList<string>?    AddedSources = null);

/// <summary>
///     <para>宿主提供给循环的项目指令边界；所有可靠提交和生效仍由宿主协调。</para>
///     <para>The project-instruction boundary supplied by the host; reliable commits and activation remain host-owned.</para>
/// </summary>
internal interface IAgentInstructionBoundary
{
    Task PrepareUserContextAsync(CancellationToken cancellationToken);

    Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken);

    Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(CancellationToken cancellationToken);

    Task<InstructionBoundaryCheck> CheckToolRoundAsync(
        IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken);

    Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
        IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken);

    Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
        IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken);

    /// <summary>
    ///     <para>记录循环的实际延期决定；诊断不改变边界检查或工具执行结果。</para>
    ///     <para>Records actual loop deferral decisions without changing boundary checks or tool outcomes.</para>
    /// </summary>
    Task RecordDecisionAsync(string phase, string decision, int? deferrals, int steps, int toolExecutions) =>
        Task.CompletedTask;
}

/// <summary>
///     <para>
///         驱动单回合的模型请求、工具授权与顺序执行，维护上下文和宿主事件。
///     </para>
///     <para>
///         Drives model requests, authorization and sequential tool execution for one turn,
///         maintaining context and host events.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         压缩仅在模型请求之间进行，不在审批或工具执行期间进行。
///         共享 ConversationContext 可用于续聊；事件身份由宿主补齐。
///         未注入 PermissionEngine 时跳过授权，仅供测试或简单只读流程使用。
///     </para>
///     <para>
///         Compaction runs only between model requests, never during approval or tool execution.
///         A shared ConversationContext supports continuation; the host stamps event identity.
///         Without PermissionEngine, authorization is skipped; this mode is intended only
///         for tests or simple read-only flows.
///     </para>
/// </remarks>
public sealed partial class AgentLoop
{
    internal const string ContextWindowRejection              = "The context still exceeds the model window after compaction";
    internal const int    MaxDiscoveryDeferralsSinceExecution = 6;
    private readonly IApprovalProvider? _approver;

    /// <summary>
    ///     <para>
    ///         宿主注入的组合授权守卫检查点：返回阻断提示时本次派发不启动；null 由宿主自行处理
    ///         （未注入守卫或指纹一致）。
    ///     </para>
    ///     <para>
    ///         The host-injected composition guard checkpoint: a returned notice keeps this dispatch from
    ///         starting; null means no injected guard or a matching fingerprint.
    ///     </para>
    /// </summary>
    private readonly Func<string?>? _compositionGuardCheck;

    private readonly ConversationContext _context;
    private readonly IHostEventSink?     _events;

    private readonly Func<IReadOnlyList<ToolCallRecord>, CancellationToken, Task>? _executionCheckpoint;
    private readonly Func<ToolExecutionDelta, CancellationToken, Task>?            _incrementalExecutionCheckpoint;

    private readonly IAgentInstructionBoundary? _instructionBoundary;
    private readonly IChatCompletionClient      _model;
    private readonly AgentOptions               _options;
    private readonly PermissionEngine?          _permissions;
    private readonly IRunRecorder?              _recorder;

    /// <summary>
    ///     <para>
    ///         本次运行的工具执行意图与确认记录，供宿主进行中断结算。
    ///     </para>
    ///     <para>
    ///         Execution-intent and confirmation records for host interruption settlement.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         准备、授权、启动和结果回传分别更新记录；执行窗口内取消时保留结果未知，不补造终态。
    ///     </para>
    ///     <para>
    ///         Preparation, authorization, dispatch and result append update the records.
    ///         Cancellation within the execution window leaves an unknown result, never a fabricated terminal state.
    ///     </para>
    /// </remarks>
    private readonly List<ToolCallRecord> _toolCallRecords = [];
    private readonly Dictionary<string, int> _latestToolCallIndexByCallId = new(StringComparer.Ordinal);



    private readonly ToolRegistry _tools;
    private          RunBudget?   _budget;

    private long _eventSequence;
    private long _nextInvocationSequence;

    /// <summary>
    ///     <para>
    ///         本回合服务端报告的累计输入 token，包含压缩摘要请求。
    ///     </para>
    ///     <para>
    ///         Cumulative server-reported input tokens for this turn, including compaction requests.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         未报告可靠 usage 的请求不计入累计；全程无报告时保持 null。
    ///     </para>
    ///     <para>
    ///         Requests without reliable usage do not contribute; the total stays null if none report it.
    ///     </para>
    /// </remarks>
    private long? _reportedInputTokens;

    private long? _reportedOutputTokens;
    private readonly HashSet<Guid> _dispatchedImageInputs = [];
    private readonly HashSet<Guid> _undispatchedImageInputs = [];

    /// <summary>
    ///     <para>
    ///         本回合首个事件接收方故障，随终态结果并入 Error。
    ///     </para>
    ///     <para>
    ///         The first event-sink fault of this turn, merged into Error on the terminal result.
    ///     </para>
    /// </summary>
    private string? _sinkFault;

    public AgentLoop(IChatCompletionClient model, ToolRegistry tools, AgentOptions options,
                     PermissionEngine? permissions, IApprovalProvider? approver, IRunRecorder? recorder = null,
                     IHostEventSink? events = null, ConversationContext? context = null,
                     Func<IReadOnlyList<ToolCallRecord>, CancellationToken, Task>? executionCheckpoint = null)
        : this(model, tools, options, permissions, approver, recorder, events, context, executionCheckpoint, null)
    {
    }

    internal AgentLoop(IChatCompletionClient model, ToolRegistry tools, AgentOptions options,
                       PermissionEngine? permissions, IApprovalProvider? approver, IRunRecorder? recorder,
                       IHostEventSink? events, ConversationContext? context,
                       Func<IReadOnlyList<ToolCallRecord>, CancellationToken, Task>? executionCheckpoint,
                       IAgentInstructionBoundary? instructionBoundary, SessionRunControl? control = null,
                       Func<string?>? compositionGuardCheck = null,
                       Func<ToolExecutionDelta, CancellationToken, Task>? incrementalExecutionCheckpoint = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxAgentSteps);
        _model                          = model;
        _tools                          = tools;
        _options                        = options;
        _permissions                    = permissions;
        _approver                       = approver;
        _recorder                       = recorder;
        _events                         = events;
        _context                        = context ?? new ConversationContext(options.Context);
        _executionCheckpoint            = executionCheckpoint;
        _incrementalExecutionCheckpoint = incrementalExecutionCheckpoint;
        _instructionBoundary            = instructionBoundary;
        _control                        = control;
        _compositionGuardCheck          = compositionGuardCheck;
    }

    /// <summary>
    ///     <para>
    ///         创建跳过授权的主循环，仅供测试和简单只读流程使用。
    ///     </para>
    ///     <para>
    ///         Creates a loop without authorization, intended only for tests and simple read-only flows.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         CLI 始终注入权限引擎。
    ///     </para>
    ///     <para>
    ///         The CLI always supplies a permission engine.
    ///     </para>
    /// </remarks>
    public AgentLoop(IChatCompletionClient model, ToolRegistry tools, AgentOptions options)
        : this(model, tools, options, null, null)
    {
    }

    public IReadOnlyList<ChatMessage> History => _context.Messages;

    /// <summary>
    ///     <para>工具结算经 recorder 确认落盘后的 O(1) 增量回调，用于推进运行投影而不复制全量数组。</para>
    ///     <para>O(1) incremental callback fired after recorder settlement confirmation to advance run projections without copying full arrays.</para>
    /// </summary>
    internal Action<ToolExecutionDelta>? OnToolDeltaConfirmed { private get; init; }

    /// <summary>
    ///     <para>
    ///         重置上下文并执行完整任务，返回终态、最终文本与执行统计。
    ///     </para>
    ///     <para>
    ///         Resets context and runs a complete task, returning terminal state, final text and execution counts.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         跨回合续聊使用 <see cref="RunTurnAsync" />。
    ///     </para>
    ///     <para>
    ///         Use <see cref="RunTurnAsync" /> for cross-turn continuation.
    ///     </para>
    /// </remarks>
    public async Task<AgentResult> RunAsync(string systemPrompt, string userInput, CancellationToken cancellationToken)
    {
        _context.Reset();
        _context.Append(ChatMessage.System(systemPrompt));

        return await RunTurnCoreAsync(systemPrompt, ChatMessage.User(userInput), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         在既有对话上执行新回合，要求系统提示一致且历史工具组完整。
    ///     </para>
    ///     <para>
    ///         Runs a new turn on the existing conversation, requiring a matching system prompt
    ///         and complete historical tool groups.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         空上下文先写入系统提示；校验后只追加新用户输入。
    ///         中断历史应由宿主先回退到最近完整边界；此处仍拒绝不完整工具组，不补造结果或发送无效历史。
    ///     </para>
    ///     <para>
    ///         An empty context receives the system prompt first; validation precedes appending new user input.
    ///         The host must rewind interrupted history to the latest complete boundary.
    ///         This check still rejects incomplete tool groups without fabricating results or sending invalid history.
    ///     </para>
    /// </remarks>
    public Task<AgentResult> RunTurnAsync(
        string systemPrompt, string userInput, CancellationToken cancellationToken) =>
        RunTurnAsync(systemPrompt, ChatMessage.User(userInput), cancellationToken);

    internal UserImageRequestProjection? ImageProjection { private get; init; }
    internal RunImageObservation? ImageObservation { private get; init; }
    internal bool PublishImageInspection { private get; init; }

    internal async Task<AgentResult> RunTurnAsync(
        string systemPrompt, ChatMessage userInput, CancellationToken cancellationToken)
    {
        if (_context.Messages.Count == 0)
        {
            _context.Append(ChatMessage.System(systemPrompt));
        }
        else
        {
            var head = _context.Messages[0];
            if (head.Role != ChatRole.System ||
                !string.Equals(head.Content, systemPrompt, StringComparison.Ordinal))
                throw new
                    InvalidOperationException("The supplied system prompt differs from the conversation's existing system prompt; " +
                                              "continuing a session requires the same instructions.");

            EnsureCompleteToolGroups();
        }

        if (ImageProjection is null && ImageObservation is null && McpImages is null && ContainsImageReplayCredential is null)
            return await RunTurnCoreAsync(systemPrompt, userInput, cancellationToken).ConfigureAwait(false);

        _context.ImageProjection = ImageProjection;
        _context.PublishImageInspectionReferences = PublishImageInspection;
        var existingCredentialGuard = _context.DerivedContentCredentialGuard;
        _context.DerivedContentCredentialGuard = text => IsImageCredential(text) || existingCredentialGuard?.Invoke(text) == true;
        try
        {
            return await RunTurnCoreAsync(systemPrompt, userInput, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _context.ImageProjection = null;
            _context.PublishImageInspectionReferences = false;
            _context.DerivedContentCredentialGuard = existingCredentialGuard;
        }
    }

    /// <summary>
    ///     <para>
    ///         一次回合的共享执行核心：追加用户输入、发布运行开始事件，并驱动主循环到终态。
    ///     </para>
    ///     <para>
    ///         The shared execution core of one turn: append the user input, publish the
    ///         run-started event, and drive the main loop to a terminal state.
    ///     </para>
    /// </summary>
    private async Task<AgentResult> RunTurnCoreAsync(
        string systemPrompt, ChatMessage userInput, CancellationToken cancellationToken)
    {
        // 复用主循环时，事件序号、故障和执行记录仍须隔离到本次运行。
        _eventSequence                  = 0;
        _sinkFault                      = null;
        _modelRequestPersistenceWarning = null;
        _reportedInputTokens            = null;
        _reportedOutputTokens           = null;
        _toolCallRecords.Clear();
        _latestToolCallIndexByCallId.Clear();
        _dispatchedImageInputs.Clear();
        _undispatchedImageInputs.Clear();
        _nextInvocationSequence = 0;
        using var ownedBudget = SharedRunBudget is null ? new RunBudget(_options.Budget, cancellationToken) : null;
        var budget = SharedRunBudget ?? ownedBudget!;
        _budget           = budget;
        cancellationToken = budget.Token;

        var steps                             = 0;
        var toolExecutions                    = 0;
        var compactions                       = 0;
        var diskChangeDeferralsSinceExecution = 0;
        var discoveryDeferralsSinceExecution  = 0;

        try
        {
            if (_instructionBoundary is not null)
                await _instructionBoundary.PrepareUserContextAsync(cancellationToken).ConfigureAwait(false);

            ProjectInstructionsChanged? initialInstructionEvent = null;
            _context.Append(userInput);
            RefreshImageAdmissionFloor();
            if (_recorder is not null)
                await _recorder.StartAsync(systemPrompt, userInput.Content, cancellationToken).ConfigureAwait(false);

            if (_instructionBoundary is not null)
            {
                initialInstructionEvent = await _instructionBoundary.ConfirmInitialCommitAsync(cancellationToken)
                                                                    .ConfigureAwait(false);
                await PublishInstructionChangedAsync(initialInstructionEvent, cancellationToken).ConfigureAwait(false);
            }

            await PublishEventAsync(HostEventKind.RunStarted, null, cancellationToken).ConfigureAwait(false);
            if (userInput.ImageInput is { } initial)
                await RegisterImageAsync(initial, cancellationToken).ConfigureAwait(false);

            var emptyResponseRetries = 0;
            while (_options.MaxAgentSteps == 0 || steps < _options.MaxAgentSteps)
            {
                budget.Check();
                await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                if (await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false)) emptyResponseRetries = 0;
                steps++;

                // 摘要输入也受预算限制，可能需多批压缩；只在模型请求之间进行。
                var definitions = CurrentToolDefinitions() ?? [];
                ChatMessage? permissionNotice;
                while (true)
                {
                    await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                    if (await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false)) emptyResponseRetries = 0;
                    await RefreshRequestInstructionsAsync(cancellationToken).ConfigureAwait(false);

                    permissionNotice = BuildPermissionNotice();
                    if (!await CompactIfNeededAsync(definitions, permissionNotice, cancellationToken).ConfigureAwait(false)) break;
                    compactions++;
                }

                await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                var amendmentApplied = await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false);
                if (amendmentApplied) emptyResponseRetries = 0;
                if (amendmentApplied ||
                    await RefreshRequestInstructionsAsync(cancellationToken).ConfigureAwait(false) ||
                    BuildPermissionNotice() != permissionNotice)
                {
                    steps--;
                    continue;
                }

                var requestVersion = _control?.CaptureModelRequestVersion();
                var request = BuildRequest(definitions, permissionNotice);
                if (PublishImageInspection)
                {
                    ImageObservation?.SetPublishedInputs(_context.InspectionInputs());
                    McpImages?.SetPublishedInputs(_context.InspectionInputs());
                }

                // 按最终消息视图复核窗口，图片投影在读取原件前复核编码字节。
                if (_options.Context is { } context)
                {
                    var total = _context.EstimateProjectedTokens(request.Messages)
                              + TokenEstimator.EstimateToolDefinitions(definitions)
                              + context.ReservedOutputTokens;
                    if (total > context.ContextWindowTokens)
                    {
                        MarkUndispatchedImageBudgetRejection(request.Messages);
                        return await FinishAsync(new AgentResult
                        {
                            Status         = AgentStatus.Failed,
                            Steps          = steps,
                            ToolExecutions = toolExecutions,
                            Compactions    = compactions,
                            Error = $"{ContextWindowRejection} " +
                                    $"({total} > {context.ContextWindowTokens} tokens); the request was not sent."
                        }).ConfigureAwait(false);
                    }
                }

                if (ImageProjection is { } images)
                {
                    RefreshImageAdmissionFloor();
                    if (request.Messages.Sum(images.EstimateEncodedBytes) > UserImageRequestProjection.MaxEncodedImageBytes)
                        MarkUndispatchedImageBudgetRejection(request.Messages);
                    request = request with { UserContent = await images.BuildAsync(request.Messages, cancellationToken)
                                                                       .ConfigureAwait(false) };
                }

                cancellationToken.ThrowIfCancellationRequested();
                _control?.CheckPersistence();
                if ((request.UserContent is not null &&
                     await RefreshRequestInstructionsAsync(cancellationToken).ConfigureAwait(false)) ||
                    BuildPermissionNotice() != permissionNotice ||
                    (_control is not null && requestVersion is { } version &&
                     !await _control.TryCommitModelRequestAsync(version, cancellationToken).ConfigureAwait(false)))
                {
                    steps--;
                    continue;
                }

                // 校准基准必须是发送前的原始输入估算（视图 + 工具定义）；
                // 若先乘已有校准系数，观测比值会振荡而非收敛。
                var estimatedPromptTokens = TokenEstimator.EstimateMessages(request.Messages)
                                          + (ImageProjection is null ? 0 : request.Messages.Sum(ImageProjection.EstimateTokens))
                                          + TokenEstimator.EstimateToolDefinitions(definitions);
                ChatMessage assistant;
                try
                {
                    assistant = await RequestAssistantMessageAsync(request, cancellationToken, estimatedPromptTokens,
                                                                   true, emptyResponseRetries > 0).ConfigureAwait(false);
                    emptyResponseRetries = 0;
                }
                catch (EmptyModelResponseException ex) when (emptyResponseRetries < MaxEmptyModelResponseRetries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    emptyResponseRetries++;
                    ModelRequestDiagnosticLog.Event("model-request",
                                                    $"phase=empty-retry retry={emptyResponseRetries}/{MaxEmptyModelResponseRetries} " +
                                                    $"finishReason={ex.FinishReason ?? "none"} reasoningOnly={(ex.HasReasoning ? "true" : "false")} " +
                                                    $"reasoningChars={ex.ReasoningCharacters} textChars={ex.TextCharacters} " +
                                                    $"outputTokens={ex.OutputTokens}");
                    // 回到主循环顶部重新经历暂停、补充、指令、权限提示、版本校验与上下文管理策略，保持不注入临时提示的原样重试。
                    steps--;
                    continue;
                }
                catch (EmptyModelResponseException ex)
                {
                    throw ex.WithRetries(emptyResponseRetries);
                }

                ValidateCallIds(assistant.ToolCalls);
                ValidateMcpArgumentCredentials(assistant.ToolCalls);
                ValidateBoundToolArguments(assistant, request.Tools);
                _context.Append(assistant);
                var roundAssistantIndex   = _context.Messages.Count - 1;
                var roundRecordStartIndex = _toolCallRecords.Count;
                var initialRoundRecords   = assistant.ToolCalls is { Count: > 0 }
                    ? BeginRound(assistant.ToolCalls)
                    : null;
                RefreshImageAdmissionFloor();
                if (_recorder is not null)
                    await _recorder.RecordAssistantAsync(assistant, cancellationToken).ConfigureAwait(false);

                if (assistant.ToolCalls is null || assistant.ToolCalls.Count == 0)
                {
                    await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                    if (_control is null || await _control.TryFinishAsync(cancellationToken).ConfigureAwait(false))
                        return await FinishAsync(new AgentResult
                        {
                            Status         = AgentStatus.Completed,
                            FinalMessage   = assistant.AnswerText,
                            Steps          = steps,
                            ToolExecutions = toolExecutions,
                            Compactions    = compactions
                        }).ConfigureAwait(false);
                    await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                // 整轮先准备运行基础设施并冻结计划；任一调用无效时整轮不执行请求的操作。
                var roundRecords = initialRoundRecords!;
                var round = await PrepareRoundAsync(_tools, definitions, assistant.ToolCalls, cancellationToken)
                   .ConfigureAwait(false);
                UpdatePreparedRound(round, roundRecords, roundRecordStartIndex);
                if (_instructionBoundary is not null && round.Any(item => item.Preparation is not null))
                {
                    var instructionCheck =
                        await _instructionBoundary
                             .CheckToolRoundAsync(round.Where(item => item.Preparation is not null)
                                                       .Select(item => item.Preparation!).ToArray(),
                                                  cancellationToken).ConfigureAwait(false);
                    var isScopeDiscovery = instructionCheck is
                    {
                        Status: InstructionBoundaryStatus.Updated,
                        UpdateKind: InstructionUpdateKind.ScopeDiscovery
                    };
                    var preflightDeferrals = isScopeDiscovery
                        ? discoveryDeferralsSinceExecution
                        : diskChangeDeferralsSinceExecution;
                    await _instructionBoundary.RecordDecisionAsync("tool-preflight",
                                                                   instructionCheck.Status switch
                                                                   {
                                                                       InstructionBoundaryStatus.Updated when isScopeDiscovery =>
                                                                           discoveryDeferralsSinceExecution >=
                                                                           MaxDiscoveryDeferralsSinceExecution
                                                                               ? "stop-discovery-limit"
                                                                               : "retry",
                                                                       InstructionBoundaryStatus.Updated =>
                                                                           diskChangeDeferralsSinceExecution >= 1
                                                                               ? "stop-deferral-limit"
                                                                               : "retry",
                                                                       InstructionBoundaryStatus.Failed =>
                                                                           "stop-load-failure",
                                                                       InstructionBoundaryStatus.ScopeTooBroad =>
                                                                           "narrow-scope",
                                                                       _ => "proceed"
                                                                   }, preflightDeferrals, steps,
                                                                   toolExecutions).ConfigureAwait(false);
                    switch (instructionCheck.Status)
                    {
                        case InstructionBoundaryStatus.ScopeTooBroad :
                        {
                            AppendDeferredToolResults(round, roundRecords,
                                                      "The tool round was not started because its project instruction scope is too broad. " +
                                                      instructionCheck.Error +
                                                      " Retry with fewer calls or a narrower path; no tool in this round ran.");
                            await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        case InstructionBoundaryStatus.Failed :
                        {
                            AppendDeferredToolResults(round, roundRecords,
                                                      "The tool round was not started because project instructions could not be refreshed. " +
                                                      instructionCheck.Error);
                            await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                            return await FinishAsync(new AgentResult
                            {
                                Status         = AgentStatus.Failed,
                                Error          = instructionCheck.Error,
                                Steps          = steps,
                                ToolExecutions = toolExecutions,
                                Compactions    = compactions
                            }).ConfigureAwait(false);
                        }
                        case InstructionBoundaryStatus.Updated :
                        {
                            if (isScopeDiscovery)
                            {
                                var loadedSummary = instructionCheck.AddedSources is { Count: > 0 }
                                    ? $" ({string.Join(", ", instructionCheck.AddedSources)})"
                                    : string.Empty;
                                AppendDeferredToolResults(round, roundRecords,
                                                          $"Not started because new project instructions were loaded{loadedSummary} at revision {instructionCheck.NewRevision}; retry the tool call under the updated instructions.");
                                if (discoveryDeferralsSinceExecution >= MaxDiscoveryDeferralsSinceExecution)
                                {
                                    await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                                    return await FinishAsync(new AgentResult
                                    {
                                        Status         = AgentStatus.Failed,
                                        Error          = "Project instructions kept discovering new scopes without executing any tool.",
                                        Steps          = steps,
                                        ToolExecutions = toolExecutions,
                                        Compactions    = compactions
                                    }).ConfigureAwait(false);
                                }

                                await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                                var discoveryEvent = await _instructionBoundary
                                                          .ApplyToolRoundUpdateAsync(roundRecords.Values.ToArray(),
                                                                                     cancellationToken).ConfigureAwait(false);
                                await PublishInstructionChangedAsync(discoveryEvent, cancellationToken).ConfigureAwait(false);
                                discoveryDeferralsSinceExecution++;
                                continue;
                            }

                            AppendDeferredToolResults(round, roundRecords,
                                                      $"Not started because project instructions changed to revision {instructionCheck.NewRevision}; the tool round will be retried.");
                            if (diskChangeDeferralsSinceExecution >= 1)
                            {
                                await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                                return await FinishAsync(new AgentResult
                                {
                                    Status = AgentStatus.Failed,
                                    Error =
                                        "Project instructions changed again after the tool round was already deferred once.",
                                    Steps          = steps,
                                    ToolExecutions = toolExecutions,
                                    Compactions    = compactions
                                }).ConfigureAwait(false);
                            }

                            await RecordNotStartedRoundAsync(roundRecords, cancellationToken).ConfigureAwait(false);
                            var changedEvent = await _instructionBoundary
                                                    .ApplyToolRoundUpdateAsync(roundRecords.Values.ToArray(),
                                                                               cancellationToken).ConfigureAwait(false);
                            await PublishInstructionChangedAsync(changedEvent, cancellationToken).ConfigureAwait(false);
                            diskChangeDeferralsSinceExecution++;
                            continue;
                        }
                        default :
                            round = BindInstructionCoverage(round, instructionCheck.Coverage);
                            break;
                    }
                }

                if (_recorder is not null)
                    foreach (var prepared in round)
                        if (prepared.Preparation is not null)
                            await _recorder.RecordPreparedAsync(prepared.Preparation, cancellationToken)
                                           .ConfigureAwait(false);
                foreach (var item in round)
                    if (item.Preparation is not null)
                        await PublishEventAsync(HostEventKind.ToolPrepared, item.Preparation, cancellationToken)
                           .ConfigureAwait(false);

                var invalid = round.FirstOrDefault(item => item.Error is not null);
                if (invalid is not null)
                {
                    foreach (var item in round)
                        _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id,
                                                         item.Error ?? NotExecutedReason(invalid)));

                    if (_recorder is not null)
                        foreach (var item in round)
                        {
                            var record = roundRecords[item.Call.Id];
                            await _recorder
                                 .RecordNotStartedAsync(record.Snapshot(), cancellationToken)
                                 .ConfigureAwait(false);
                            NotifyConfirmedToolDelta(record);
                        }

                    continue;
                }

                var roundNotStartedRecorded = new HashSet<string>(StringComparer.Ordinal);
                var roundRefusals           = new Dictionary<string, string>(StringComparer.Ordinal);
                // 整轮完成授权后才顺序执行获批调用，审批期间不提前产生副作用。
                await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                if (_control?.HasAmendments == true)
                {
                    await DeferForAmendmentAsync(round, roundRecords, cancellationToken,
                                                 roundAssistantIndex, roundNotStartedRecorded, roundRefusals)
                       .ConfigureAwait(false);
                    continue;
                }

                var                       authorized      = new List<AuthorizedRoundCall>(round.Count);
                InstructionBoundaryCheck? approvalRefresh = null;
                try
                {
                    foreach (var item in round)
                    {
                        if (item.Preparation!.McpImageApproval is not null) McpImages?.Track(item.Preparation, roundRecords[item.Call.Id]);
                        var authorization = _permissions is null
                            ? AuthorizationOutcome.Granted
                            : await AuthorizeAsync(item.Preparation!, roundRecords, cancellationToken);
                        authorized.Add(new AuthorizedRoundCall(item, authorization));
                        if (!authorization.Allowed)
                        {
                            roundRefusals[item.Call.Id] = authorization.Reason;
                            if (authorization.PersistedAsDenied)
                            {
                                roundNotStartedRecorded.Add(item.Call.Id);
                                NotifyConfirmedToolDelta(roundRecords[item.Call.Id]);
                            }
                        }
                        if (!authorization.Allowed && item.Preparation.McpImageApproval is not null && McpImages is not null)
                        {
                            // FinishAsync 仅落盘图片观察终态，不写入 tool_call 的 KnownNotStarted，故不得提前标记已落盘。
                            await McpImages.FinishAsync(item.Preparation, authorization.RefusalStatus, authorization.Reason)
                                           .ConfigureAwait(false);
                        }
                        if (_control?.HasAmendments == true) break;
                        if (_instructionBoundary is null || _permissions is null) continue;
                        var check =
                            await _instructionBoundary
                                 .RecheckBeforeDispatchAsync(round.Select(candidate => candidate.Preparation!).ToArray(),
                                                             cancellationToken).ConfigureAwait(false);
                        if (check.Status == InstructionBoundaryStatus.Unchanged) continue;
                        approvalRefresh = check;
                        break;
                    }

                    // 每轮工具循环边界 drain：授权求值、消费与批准产生的授权事件即时落盘，不跨轮积压。
                    await DrainGrantEventsToRecorderAsync(cancellationToken).ConfigureAwait(false);

                    await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested &&
                                                         round.Any(call => call.Preparation?.McpImageApproval is not null))
                {
                    var warning = await SettleDeferredCallsAsync(
                        round, roundRecords, "The run was cancelled before dispatch.", roundAssistantIndex,
                        roundNotStartedRecorded, roundRefusals, CancellationToken.None, swallowPersistenceErrors : true)
                        .ConfigureAwait(false);
                    return await FinishAsync(new AgentResult
                    {
                        Status             = AgentStatus.Cancelled,
                        Error              = "Run cancelled",
                        PersistenceWarning = warning,
                        Steps              = steps,
                        ToolExecutions     = toolExecutions,
                        Compactions        = compactions
                    }).ConfigureAwait(false);
                }
                if (_control?.HasAmendments == true)
                {
                    await DeferForAmendmentAsync(round, roundRecords, cancellationToken,
                                                 roundAssistantIndex, roundNotStartedRecorded, roundRefusals)
                       .ConfigureAwait(false);
                    continue;
                }

                if (approvalRefresh is { } approvalChange && _instructionBoundary is { } approvalBoundary)
                {
                    await approvalBoundary.RecordDecisionAsync("approval-recheck",
                                                               approvalChange.Status ==
                                                               InstructionBoundaryStatus.Failed
                                                                   ? "stop-load-failure"
                                                                   : diskChangeDeferralsSinceExecution >= 1
                                                                       ? "stop-deferral-limit"
                                                                       : "retry",
                                                               diskChangeDeferralsSinceExecution, steps,
                                                               toolExecutions).ConfigureAwait(false);
                    var reason = approvalChange.Status == InstructionBoundaryStatus.Updated
                        ? $"Not started because project instructions changed to revision {approvalChange.NewRevision}; approval is obsolete."
                        : "Not started because project instructions could not be refreshed. " + approvalChange.Error;
                    await SettleDeferredCallsAsync(round, roundRecords, reason, roundAssistantIndex,
                                                   roundNotStartedRecorded, roundRefusals, cancellationToken,
                                                   swallowPersistenceErrors : false).ConfigureAwait(false);
                    if (approvalChange.Status             == InstructionBoundaryStatus.Failed ||
                        diskChangeDeferralsSinceExecution >= 1)
                        return await FinishAsync(new AgentResult
                        {
                            Status = AgentStatus.Failed,
                            Error = approvalChange.Error ??
                                    "Project instructions changed again after the tool round was already deferred once.",
                            Steps          = steps,
                            ToolExecutions = toolExecutions,
                            Compactions    = compactions
                        }).ConfigureAwait(false);
                    var changedEvent = await approvalBoundary
                                            .ApplyToolRoundUpdateAsync(roundRecords.Values.ToArray(), cancellationToken)
                                            .ConfigureAwait(false);
                    await PublishInstructionChangedAsync(changedEvent, cancellationToken).ConfigureAwait(false);
                    diskChangeDeferralsSinceExecution++;
                    continue;
                }

                var roundPreparations = round.Where(candidate => candidate.Preparation is not null)
                                             .Select(candidate => candidate.Preparation!)
                                             .ToArray();
                var dispatchDeferred = false;
                for (var dispatchIndex = 0; dispatchIndex < authorized.Count && !dispatchDeferred; dispatchIndex++)
                {
                    var item           = authorized[dispatchIndex];
                    var dispatchCalls  = authorized.Skip(dispatchIndex).Select(candidate => candidate.RoundCall).ToArray();
                    var record         = roundRecords[item.RoundCall.Call.Id];
                    try
                    {
                        await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                        if (_control?.HasAmendments == true)
                        {
                            await DeferForAmendmentAsync(dispatchCalls, roundRecords, cancellationToken,
                                                         roundAssistantIndex, roundNotStartedRecorded, roundRefusals)
                               .ConfigureAwait(false);
                            dispatchDeferred = true;
                            break;
                        }

                        if (_instructionBoundary is not null)
                        {
                            var dispatchCheck =
                                await _instructionBoundary
                                     .RecheckBeforeDispatchAsync(roundPreparations, cancellationToken)
                                     .ConfigureAwait(false);
                            if (dispatchCheck.Status is InstructionBoundaryStatus.Failed
                                                     or InstructionBoundaryStatus.Updated)
                            {
                                await _instructionBoundary.RecordDecisionAsync("dispatch-recheck",
                                                                               dispatchCheck.Status ==
                                                                               InstructionBoundaryStatus.Failed
                                                                                   ? "stop-load-failure"
                                                                                   : diskChangeDeferralsSinceExecution >= 1
                                                                                       ? "stop-deferral-limit"
                                                                                       : "retry",
                                                                               diskChangeDeferralsSinceExecution, steps,
                                                                               toolExecutions).ConfigureAwait(false);
                                var deferred = authorized.SkipWhile(candidate => !ReferenceEquals(candidate, item))
                                                         .ToArray();
                                var deferredCalls = deferred.Select(candidate => candidate.RoundCall).ToArray();
                                var reason = dispatchCheck.Status == InstructionBoundaryStatus.Updated
                                    ? $"Not started because project instructions changed to revision {dispatchCheck.NewRevision}; the tool round will be retried."
                                    : "The tool was not started because project instructions could not be refreshed. " +
                                      dispatchCheck.Error;
                                await SettleDeferredCallsAsync(deferredCalls, roundRecords, reason, roundAssistantIndex,
                                                               roundNotStartedRecorded, roundRefusals, cancellationToken,
                                                               swallowPersistenceErrors : false).ConfigureAwait(false);

                                if (dispatchCheck.Status == InstructionBoundaryStatus.Updated)
                                {
                                    if (diskChangeDeferralsSinceExecution >= 1)
                                        return await FinishAsync(new AgentResult
                                        {
                                            Status = AgentStatus.Failed,
                                            Error =
                                                "Project instructions changed again after the tool round was already deferred once.",
                                            Steps          = steps,
                                            ToolExecutions = toolExecutions,
                                            Compactions    = compactions
                                        }).ConfigureAwait(false);

                                    var changedEvent =
                                        await _instructionBoundary
                                             .ApplyToolRoundUpdateAsync(deferred.Select(candidate =>
                                                                            roundRecords[candidate.RoundCall.Call
                                                                               .Id]).ToArray(),
                                                                        cancellationToken).ConfigureAwait(false);
                                    await PublishInstructionChangedAsync(changedEvent, cancellationToken)
                                       .ConfigureAwait(false);
                                    diskChangeDeferralsSinceExecution++;
                                    dispatchDeferred = true;
                                    break;
                                }

                                return await FinishAsync(new AgentResult
                                {
                                    Status         = AgentStatus.Failed,
                                    Error          = dispatchCheck.Error,
                                    Steps          = steps,
                                    ToolExecutions = toolExecutions,
                                    Compactions    = compactions
                                }).ConfigureAwait(false);
                            }
                        }

                        if (!item.Authorization.Allowed)
                        {
                            // 审批通道不可用等未落盘拒绝路径须在续发模型前补齐 KnownNotStarted 与 Tool 配对消息。
                            if (_recorder is not null && !roundNotStartedRecorded.Contains(item.RoundCall.Call.Id))
                            {
                                record.State            = ToolCallExecutionState.KnownNotStarted;
                                record.NotStartedReason = item.Authorization.Reason;
                                await _recorder.RecordNotStartedAsync(record.Snapshot(), cancellationToken)
                                               .ConfigureAwait(false);
                                roundNotStartedRecorded.Add(item.RoundCall.Call.Id);
                                NotifyConfirmedToolDelta(record);
                            }

                            _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName, item.RoundCall.Call.Id,
                                                             item.Authorization.Reason));
                            continue;
                        }

                        // 组合授权守卫（每次派发前检查点）：失配或已闩死时本次及剩余调用不启动，
                        // 运行以失败终态收束并附中文提示；不自动重放、不自动重组合运行栈。
                        if (_compositionGuardCheck?.Invoke() is { } guardReason)
                        {
                            await SettleDeferredCallsAsync(dispatchCalls, roundRecords, guardReason, roundAssistantIndex,
                                                           roundNotStartedRecorded, roundRefusals, cancellationToken,
                                                           swallowPersistenceErrors : false).ConfigureAwait(false);
                            return await FinishAsync(new AgentResult
                            {
                                Status         = AgentStatus.Failed,
                                Error          = guardReason,
                                Steps          = steps,
                                ToolExecutions = toolExecutions,
                                Compactions    = compactions
                            }).ConfigureAwait(false);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        await WaitForControlAsync(cancellationToken).ConfigureAwait(false);
                        if (_control?.HasAmendments == true)
                        {
                            await DeferForAmendmentAsync(dispatchCalls, roundRecords, cancellationToken,
                                                         roundAssistantIndex, roundNotStartedRecorded, roundRefusals)
                               .ConfigureAwait(false);
                            dispatchDeferred = true;
                            break;
                        }

                        try
                        {
                            budget.CheckTool();
                        }
                        catch (RunBudgetExceededException)
                        {
                            await SettleDeferredCallsAsync(dispatchCalls, roundRecords,
                                                           "Not started because the run budget was reached.",
                                                           roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                                           CancellationToken.None, swallowPersistenceErrors : false)
                               .ConfigureAwait(false);
                            throw;
                        }

                        // 派发前持久化未知状态；仅传递本轮调用的不可变快照，不复制历史轮次数组。
                        record.State = ToolCallExecutionState.UnknownResult;
                        try
                        {
                            SessionContentMcpImageObservationFact? atomicMcpIntent = null;
                            if (record.SideEffects)
                            {
                                if (item.RoundCall.Preparation!.McpImageApproval is not null &&
                                    McpImages is not null &&
                                    _recorder is SessionContentRunRecorder)
                                    atomicMcpIntent = McpImages.CreateAtomicIntentFact(item.RoundCall.Preparation!);

                                await CommitExecutionIntentCheckpointAsync(record, roundRecordStartIndex,
                                                                           cancellationToken, atomicMcpIntent)
                                   .ConfigureAwait(false);
                            }

                            if (atomicMcpIntent is null &&
                                item.RoundCall.Preparation!.McpImageApproval is not null &&
                                McpImages is not null)
                                await McpImages.RecordIntentAsync(item.RoundCall.Preparation, cancellationToken)
                                               .ConfigureAwait(false);
                            await PublishEventAsync(HostEventKind.ToolStarted, item.RoundCall.Preparation!,
                                                    cancellationToken).ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        catch (Exception)
                        {
                            record.State = ToolCallExecutionState.KnownNotStarted;
                            throw;
                        }

                        // 检查点、ToolStarted 回调和诊断之后复核。持久规则派发及提案提交在取得规则锁后再复核，
                        // 失配时将本轮剩余调用标记为未启动。
                        if (_instructionBoundary is not null && _control?.PersistenceFailure is null)
                            await _instructionBoundary.RecordDecisionAsync("tool-start", "reset-deferrals",
                                                                           diskChangeDeferralsSinceExecution +
                                                                           discoveryDeferralsSinceExecution, steps,
                                                                           toolExecutions).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        // 派发前任意检查点（暂停等待、指令复检、检查点写入等）取消均统一收尾，补齐本轮剩余调用，防止尾部回退丢失已确认结果。
                        if (record.State == ToolCallExecutionState.UnknownResult)
                            record.State = ToolCallExecutionState.KnownNotStarted;
                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls, roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status             = AgentStatus.Cancelled,
                            Error              = "Run cancelled",
                            PersistenceWarning = deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }
                    // 最终派发复核使用整轮准备范围，避免剩余调用缩窄后漏掉前序调用激活的子目录规则。
                    async Task CheckFinalDispatchAsync(CancellationToken token)
                    {
                        try
                        {
                            await EnsureFinalDispatchAsync(roundPreparations, token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not FinalDispatchBlockedException and not OperationCanceledException)
                        {
                            throw new FinalDispatchBlockedException($"Final dispatch validation failed: {ex.Message}",
                                                                    innerException: ex);
                        }
                        catch (OperationCanceledException)
                        {
                            foreach (var call in dispatchCalls)
                                MarkRecordState(roundRecords, call.Call.Id, ToolCallExecutionState.KnownNotStarted);
                            throw;
                        }
                    }

                    void CountDispatch()
                    {
                        diskChangeDeferralsSinceExecution = 0;
                        discoveryDeferralsSinceExecution  = 0;
                        budget.ToolStarted();
                        toolExecutions++;
                    }

                    ToolResult result;
                    try
                    {
                        await CheckFinalDispatchAsync(cancellationToken).ConfigureAwait(false);
                        result = await ExecutePreparedAsync(item.RoundCall.Tool!, item.RoundCall.Preparation!,
                                                            item.Authorization.Dispatch, CheckFinalDispatchAsync,
                                                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (FinalDispatchBlockedException block)
                    {
                        var note   = PersistentCommandRuleService.GetActivationInterruptionNote(block);
                        var reason = note is null ? block.Message : $"{block.Message} {note}";
                        if (block.CommittedResult is { } committed)
                        {
                            // 工具调用已有已知的持久副作用，但该调用的宿主进程没有启动；
                            // 先显式恢复 UnknownResult 并保留模型可见结果，待结果可靠落盘后再确认状态，
                            // 防止提交后的复检取消把它留在 KnownNotStarted 而绕过落盘失败后的检查阻断。
                            record.State = ToolCallExecutionState.UnknownResult;
                            CountDispatch();
                            var deferRuleCancelContext = _recorder is SessionContentRunRecorder;
                            if (!deferRuleCancelContext)
                                _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName, item.RoundCall.Call.Id,
                                                                 committed.Content));
                            reason        = committed.Content;
                            dispatchCalls = dispatchCalls[1..];
                            if (_recorder is not null)
                                try
                                {
                                    await _recorder.RecordResultAsync(item.RoundCall.Preparation!, committed,
                                                                      CancellationToken.None).ConfigureAwait(false);
                                    if (deferRuleCancelContext)
                                        _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName,
                                                                         item.RoundCall.Call.Id, committed.Content));
                                }
                                catch (Exception ex)
                                {
                                    var remainingReason = block.Cancelled || cancellationToken.IsCancellationRequested
                                        ? "The run was cancelled before this call started."
                                        : "Not started because an earlier tool's result could not be reliably recorded.";
                                    var remainingWarning = await SettleDeferredCallsAsync(
                                        dispatchCalls, roundRecords, remainingReason,
                                        roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                        CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                                    await PublishEventAsync(HostEventKind.ToolFinished,
                                                            new ToolExecutionOutcome(item.RoundCall.Preparation!, committed),
                                                            CancellationToken.None).ConfigureAwait(false);
                                    var primaryWarning =
                                        block.InnerException is RunJournalUnavailableException journalFailure &&
                                        !string.IsNullOrWhiteSpace(journalFailure.Failure)
                                            ? journalFailure.Failure
                                            : ex.Message;
                                    return await FinishAsync(new AgentResult
                                    {
                                        Status = block.Cancelled || cancellationToken.IsCancellationRequested
                                            ? AgentStatus.Cancelled
                                            : AgentStatus.Failed,
                                        Error =
                                            $"{committed.Content} The result was not reliably recorded; later tools were stopped.",
                                        PersistenceWarning = string.IsNullOrWhiteSpace(primaryWarning)
                                            ? remainingWarning
                                            : primaryWarning,
                                        Steps          = steps,
                                        ToolExecutions = toolExecutions,
                                        Compactions    = compactions
                                    }).ConfigureAwait(false);
                                }

                            record.State = ToolCallExecutionState.ConfirmedResult;
                            await PublishEventAsync(HostEventKind.ToolFinished,
                                                    new ToolExecutionOutcome(item.RoundCall.Preparation!, committed),
                                                    CancellationToken.None).ConfigureAwait(false);
                        }

                        var deferredReason = block.CommittedResult is null ? reason : block.Message;
                        foreach (var call in dispatchCalls)
                            MarkRecordState(roundRecords, call.Call.Id, ToolCallExecutionState.KnownNotStarted);

                        if (block.InnerException is RunJournalUnavailableException journal)
                        {
                            foreach (var call in dispatchCalls)
                            {
                                var callReason = roundRefusals.TryGetValue(call.Call.Id, out var refused)
                                    ? refused
                                    : deferredReason;
                                roundRecords[call.Call.Id].NotStartedReason ??= callReason;
                                if (!HasRoundToolResultInContext(call.Call.Id, roundAssistantIndex))
                                    _context.Append(ChatMessage.Tool(call.Call.FunctionName, call.Call.Id, callReason));
                            }
                            return await FinishAsync(new AgentResult
                            {
                                Status = AgentStatus.Failed,
                                Error = reason,
                                PersistenceWarning = journal.Failure,
                                Steps = steps,
                                ToolExecutions = toolExecutions,
                                Compactions = compactions
                            }).ConfigureAwait(false);
                        }

                        if (block.Cancelled)
                        {
                            var deferredWarning = await SettleDeferredCallsAsync(
                                dispatchCalls, roundRecords, "The run was cancelled before this call started.",
                                roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                            return await FinishAsync(new AgentResult
                            {
                                Status             = AgentStatus.Cancelled,
                                Error              = reason,
                                PersistenceWarning = deferredWarning,
                                Steps              = steps,
                                ToolExecutions     = toolExecutions,
                                Compactions        = compactions
                            }).ConfigureAwait(false);
                        }

                        if (block.AmendmentPending)
                        {
                            if (note is null)
                                await DeferForAmendmentAsync(dispatchCalls, roundRecords, cancellationToken,
                                                             roundAssistantIndex, roundNotStartedRecorded, roundRefusals)
                                    .ConfigureAwait(false);
                            else
                            {
                                await SettleDeferredCallsAsync(dispatchCalls, roundRecords, deferredReason,
                                                               roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                                               cancellationToken, swallowPersistenceErrors : false)
                                   .ConfigureAwait(false);
                                await ApplyAmendmentsAsync(cancellationToken).ConfigureAwait(false);
                            }
                            dispatchDeferred = true;
                            break;
                        }

                        if (_instructionBoundary is not null && block.InstructionCheck is { } final)
                            await _instructionBoundary.RecordDecisionAsync("dispatch-final-recheck",
                                                                           final.Status ==
                                                                           InstructionBoundaryStatus.Failed
                                                                               ? "stop-load-failure"
                                                                               : "stop-stale-plan",
                                                                           diskChangeDeferralsSinceExecution +
                                                                           discoveryDeferralsSinceExecution, steps,
                                                                           toolExecutions).ConfigureAwait(false);
                        await SettleDeferredCallsAsync(dispatchCalls, roundRecords, deferredReason,
                                                       roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                                       CancellationToken.None, swallowPersistenceErrors : false)
                           .ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status         = AgentStatus.Failed,
                            Error          = reason,
                            Steps          = steps,
                            ToolExecutions = toolExecutions,
                            Compactions    = compactions
                        }).ConfigureAwait(false);
                    }
                    catch (ImageObservationNotStartedException)
                    {
                        await SettleDeferredCallsAsync(dispatchCalls, roundRecords,
                                                       "Not started because the run was cancelled.",
                                                       roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                                       CancellationToken.None, swallowPersistenceErrors : false)
                           .ConfigureAwait(false);
                        throw;
                    }
                    catch (RunBudgetExceededException ex)
                    {
                        if (!ex.ToolKnownNotStarted) CountDispatch();
                        await SettleDeferredCallsAsync(ex.ToolKnownNotStarted ? dispatchCalls : dispatchCalls[1..],
                                                       roundRecords, "Not started because the run budget was reached.",
                                                       roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                                       CancellationToken.None, swallowPersistenceErrors : false)
                           .ConfigureAwait(false);
                        throw;
                    }
                    catch (OperationCanceledException ex) when (
                        PersistentCommandRuleService.GetActivationInterruptionNote(ex) is { } note)
                    {
                        record.State            = ToolCallExecutionState.KnownNotStarted;
                        record.NotStartedReason = note;
                        _context.Append(ChatMessage.Tool(record.ToolName, record.CallId, note));
                        string? persistenceWarning = null;
                        if (_recorder is not null && !roundNotStartedRecorded.Contains(record.CallId))
                            try
                            {
                                await _recorder.RecordNotStartedAsync(record.Snapshot(), CancellationToken.None)
                                               .ConfigureAwait(false);
                                NotifyConfirmedToolDelta(record);
                                roundNotStartedRecorded.Add(record.CallId);
                            }
                            catch (Exception writeError)
                            {
                                persistenceWarning = writeError.Message;
                            }

                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls[1..], roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status             = AgentStatus.Cancelled,
                            Error              = $"Run cancelled. {note}",
                            PersistenceWarning = persistenceWarning ?? deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }
                    catch (ToolExecutionCanceledException ex)
                    {
                        CountDispatch();
                        result       = ex.Result;
                        if (item.RoundCall.Preparation!.McpImageApproval is not null && McpImages is not null)
                        {
                            if (_recorder is SessionContentRunRecorder)
                            {
                                var (unknownFact, _) = McpImages.PrepareAtomicTerminalSettlement(
                                    item.RoundCall.Preparation, ImageObservationStatus.Unknown, result.Content);
                                await McpImages.ApplyConfirmedAtomicTerminalAsync(
                                    item.RoundCall.Preparation, unknownFact, notify : true).ConfigureAwait(false);
                            }
                            else
                            {
                                await McpImages.FinishAsync(item.RoundCall.Preparation, ImageObservationStatus.Unknown, result.Content)
                                               .ConfigureAwait(false);
                            }
                        }
                        record.State = ToolCallExecutionState.UnknownResult;
                        var deferExecCancelContext = _recorder is SessionContentRunRecorder;
                        if (!deferExecCancelContext)
                            _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName, item.RoundCall.Call.Id,
                                                             result.Content));
                        string? persistenceWarning = null;
                        if (_recorder is not null)
                            try
                            {
                                await _recorder.RecordResultAsync(item.RoundCall.Preparation!, result,
                                                                  CancellationToken.None).ConfigureAwait(false);
                                if (deferExecCancelContext)
                                    _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName,
                                                                     item.RoundCall.Call.Id, result.Content));
                            }
                            catch (Exception writeError)
                            {
                                persistenceWarning = writeError.Message;
                            }

                        await PublishEventAsync(HostEventKind.ToolFinished,
                                                new ToolExecutionOutcome(item.RoundCall.Preparation!, result),
                                                CancellationToken.None).ConfigureAwait(false);
                        // 保留当前调用的 UnknownResult 与检查阻断，同时补齐同轮后续未启动调用，避免整组上下文回退。
                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls[1..], roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status = AgentStatus.Cancelled,
                            Error =
                                "Run cancelled after tool execution started; partial results were retained for inspection.",
                            PersistenceWarning = persistenceWarning ?? deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested &&
                                                             record.State == ToolCallExecutionState.KnownNotStarted)
                    {
                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls, roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status             = AgentStatus.Cancelled,
                            Error              = "Run cancelled",
                            PersistenceWarning = deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }
                    catch
                    {
                        if (record.State == ToolCallExecutionState.UnknownResult) CountDispatch();
                        throw;
                    }

                    if (result.ConfirmedNotDispatched && result.CanceledWithKnownOutcome)
                    {
                        var deferNotStartedUntilConfirmed = _recorder is SessionContentRunRecorder;
                        if (!deferNotStartedUntilConfirmed)
                        {
                            record.State            = ToolCallExecutionState.KnownNotStarted;
                            record.NotStartedReason = result.Content;
                            _context.Append(ChatMessage.Tool(record.ToolName, record.CallId, result.Content));
                        }

                        string? persistenceWarning = null;
                        if (_recorder is not null && !roundNotStartedRecorded.Contains(record.CallId))
                            try
                            {
                                var snapshot = record.Snapshot();
                                snapshot.State            = ToolCallExecutionState.KnownNotStarted;
                                snapshot.NotStartedReason = result.Content;
                                await _recorder.RecordNotStartedAsync(snapshot, CancellationToken.None)
                                               .ConfigureAwait(false);
                                if (deferNotStartedUntilConfirmed)
                                {
                                    record.State            = ToolCallExecutionState.KnownNotStarted;
                                    record.NotStartedReason = result.Content;
                                    _context.Append(ChatMessage.Tool(record.ToolName, record.CallId, result.Content));
                                }

                                NotifyConfirmedToolDelta(record);
                                roundNotStartedRecorded.Add(record.CallId);
                            }
                            catch (Exception ex)
                            {
                                // 增量路径落盘失败时绝不伪造内存已完成配对，保持事务 A 的 UnknownResult 阻断。
                                persistenceWarning = ex.Message;
                            }

                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls[1..], roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status             = AgentStatus.Cancelled,
                            Error              = "Run cancelled",
                            PersistenceWarning = persistenceWarning ?? deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }

                    if (result.ConfirmedNotDispatched && item.RoundCall.Preparation!.McpImageApproval is not null)
                    {
                        await RecordImageNotStartedAsync(item.RoundCall.Preparation, record, result).ConfigureAwait(false);
                        roundNotStartedRecorded.Add(record.CallId);
                        _context.Append(ChatMessage.Tool(record.ToolName, record.CallId, result.Content));
                        if (cancellationToken.IsCancellationRequested)
                        {
                            var deferredWarning = await SettleDeferredCallsAsync(
                                dispatchCalls[1..], roundRecords, "The run was cancelled before this call started.",
                                roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                            return await FinishAsync(new AgentResult
                            {
                                Status             = AgentStatus.Cancelled,
                                Error              = "Run cancelled",
                                PersistenceWarning = deferredWarning,
                                Steps              = steps,
                                ToolExecutions     = toolExecutions,
                                Compactions        = compactions
                            }).ConfigureAwait(false);
                        }
                        continue;
                    }

                    // 未被最终守卫废弃的派发才计入执行预算并重置指令延期次数。
                    CountDispatch();

                    if (item.RoundCall.Preparation!.McpImageApproval is not null) result = ProtectImageResult(result);
                    if (record.Capability == InspectMediaTool.Capability &&
                        ImageObservationText.IsUnsafeToolResult(result.Content, IsImageCredential))
                        result = result with { Succeeded = false, Content = "The auxiliary observation result was withheld because it contained protected content." };

                    var deferContextAppendUntilConfirmed = _recorder is SessionContentRunRecorder;
                    // 旧 JSONL 路径保留先追加内存上下文再写审计的既有行为；增量路径须在事务 B 确认后才推进上下文，
                    // 防止事务 B 失败或响应丢失时未确认工具结果在内存中伪造出已完成协议边界。
                    if (!deferContextAppendUntilConfirmed)
                        _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName, item.RoundCall.Call.Id,
                                                         result.Content));
                    Models.Persistence.SessionImageObservation? confirmedMcpObservation = null;
                    // 持久化确认失败时仍保持 UnknownResult，调用链立即结束且后续工具不会启动。
                    if (_recorder is not null)
                        try
                        {
                            // 工具结果已产生，结果落盘不接受运行取消令牌，避免已提交文件状态丢失。
                            if (_recorder is SessionContentRunRecorder contentRecorder &&
                                item.RoundCall.Preparation!.McpImageApproval is not null &&
                                McpImages is not null)
                            {
                                var obsStatus = result.ExecutionIncomplete ? ImageObservationStatus.Unknown :
                                    !result.Succeeded ? ImageObservationStatus.Failed :
                                    result.OutputTruncated ? ImageObservationStatus.Partial : ImageObservationStatus.Completed;
                                var (settledFact, atomicTerminal) = McpImages.PrepareAtomicTerminalSettlement(
                                    item.RoundCall.Preparation!, obsStatus, result.Content);
                                await contentRecorder.RecordResultWithMcpTerminalAsync(
                                    item.RoundCall.Preparation!, result,
                                    result.ExecutionIncomplete ? null : atomicTerminal, CancellationToken.None)
                                    .ConfigureAwait(false);
                                confirmedMcpObservation = settledFact;
                            }
                            else
                            {
                                await _recorder.RecordResultAsync(item.RoundCall.Preparation!, result, CancellationToken.None)
                                               .ConfigureAwait(false);
                            }
                        }
                        catch (Exception ex)
                        {
                            var deferredReason = cancellationToken.IsCancellationRequested
                                ? "The run was cancelled before this call started."
                                : "Not started because an earlier tool's result could not be reliably recorded.";
                            var deferredWarning = await SettleDeferredCallsAsync(
                                dispatchCalls[1..], roundRecords, deferredReason,
                                roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                                CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                            return await FinishAsync(new AgentResult
                            {
                                Status = cancellationToken.IsCancellationRequested
                                    ? AgentStatus.Cancelled
                                    : AgentStatus.Failed,
                                Error =
                                    "The tool ran but its result was not reliably recorded; later tools were stopped.",
                                PersistenceWarning = string.IsNullOrWhiteSpace(ex.Message)
                                    ? deferredWarning
                                    : ex.Message,
                                Steps              = steps,
                                ToolExecutions     = toolExecutions,
                                Compactions        = compactions
                            }).ConfigureAwait(false);
                        }

                    if (deferContextAppendUntilConfirmed)
                        _context.Append(ChatMessage.Tool(item.RoundCall.Call.FunctionName, item.RoundCall.Call.Id,
                                                         result.Content));

                    if (item.RoundCall.Preparation.McpImageApproval is not null && McpImages is not null)
                    {
                        if (_recorder is SessionContentRunRecorder)
                        {
                            if (!result.ExecutionIncomplete) record.State = ToolCallExecutionState.ConfirmedResult;
                            if (confirmedMcpObservation is not null)
                                await McpImages.ApplyConfirmedAtomicTerminalAsync(
                                    item.RoundCall.Preparation, confirmedMcpObservation, notify : true)
                                    .ConfigureAwait(false);
                        }
                        else
                        {
                            await FinishMcpImageAsync(item.RoundCall.Preparation, record, result).ConfigureAwait(false);
                        }
                    }

                    if (result.ExecutionIncomplete ||
                        result.PatchChanges?.Any(change => change.State == PatchChange.UnknownState) == true)
                    {
                        MarkRecordState(roundRecords, item.RoundCall.Call.Id, ToolCallExecutionState.UnknownResult);
                        NotifyConfirmedToolDelta(record);
                        await PublishEventAsync(HostEventKind.ToolFinished,
                                                new ToolExecutionOutcome(item.RoundCall.Preparation!, result),
                                                CancellationToken.None).ConfigureAwait(false);
                        // 保留当前调用的 UnknownResult 与检查阻断，同时补齐同轮后续未启动调用，避免整组上下文回退。
                        var deferredReason = cancellationToken.IsCancellationRequested
                            ? "The run was cancelled before this call started."
                            : "Not started because an earlier tool in this round left file outcomes unknown.";
                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls[1..], roundRecords, deferredReason,
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        const string baseError =
                            "The tool execution is incomplete or left file outcomes unknown; later tools were stopped pending inspection.";
                        var error = string.IsNullOrWhiteSpace(result.Content)
                            ? baseError
                            : $"{baseError} Tool error: {result.Content}";
                        return await FinishAsync(new AgentResult
                        {
                            Status = cancellationToken.IsCancellationRequested
                                ? AgentStatus.Cancelled
                                : AgentStatus.Failed,
                            Error              = error,
                            PersistenceWarning = deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }

                    MarkRecordState(roundRecords, item.RoundCall.Call.Id, ToolCallExecutionState.ConfirmedResult);
                    NotifyConfirmedToolDelta(record);
                    await PublishEventAsync(HostEventKind.ToolFinished,
                                            new ToolExecutionOutcome(item.RoundCall.Preparation!, result),
                                            CancellationToken.None).ConfigureAwait(false);

                    if (result.CanceledWithKnownOutcome || cancellationToken.IsCancellationRequested)
                    {
                        var deferredWarning = await SettleDeferredCallsAsync(
                            dispatchCalls[1..], roundRecords, "The run was cancelled before this call started.",
                            roundAssistantIndex, roundNotStartedRecorded, roundRefusals,
                            CancellationToken.None, swallowPersistenceErrors : true).ConfigureAwait(false);
                        return await FinishAsync(new AgentResult
                        {
                            Status             = AgentStatus.Cancelled,
                            Error              = "Run cancelled",
                            PersistenceWarning = deferredWarning,
                            Steps              = steps,
                            ToolExecutions     = toolExecutions,
                            Compactions        = compactions
                        }).ConfigureAwait(false);
                    }
                }

                if (dispatchDeferred)
                    continue;
            }

            return await FinishAsync(new AgentResult
            {
                Status         = AgentStatus.StepLimitReached,
                FinalMessage   = string.Empty,
                Steps          = steps,
                ToolExecutions = toolExecutions,
                Compactions    = compactions
            }).ConfigureAwait(false);
        }
        catch (RunBudgetExceededException ex)
        {
            return await FinishAsync(new AgentResult
            {
                Status         = AgentStatus.BudgetLimitReached,
                Steps          = steps,
                ToolExecutions = toolExecutions,
                Compactions    = compactions,
                Error          = ex.Message
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            return await FinishAsync(new AgentResult
            {
                Status         = AgentStatus.Cancelled,
                Steps          = steps,
                ToolExecutions = toolExecutions,
                Compactions    = compactions,
                Error          = PersistentCommandRuleService.GetActivationInterruptionNote(ex) is { } note
                    ? $"Run cancelled. {note}"
                    : "Run cancelled"
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // SDK 超时也可能抛取消异常；只有调用方令牌已取消才进入上面的取消分支。
            return await FinishAsync(new AgentResult
            {
                Status         = AgentStatus.Failed,
                Steps          = steps,
                ToolExecutions = toolExecutions,
                Compactions    = compactions,
                Error          = ex.Message
            }).ConfigureAwait(false);
        }
    }

    private async Task<AgentResult> FinishAsync(AgentResult result)
    {
        if (_control is not null)
        {
            await _control.SealAsync().ConfigureAwait(false);
            await PublishControlHistoryAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var budget = _budget?.Snapshot;
        if (budget is not null && _undispatchedImageInputs.Count > 0)
            budget = budget with { UndispatchedImageInputIds = _undispatchedImageInputs.Order().ToArray() };
        // 缺失 usage 仍表示未报告，不能补成零。
        result = result with
        {
            Budget = budget,
            ToolExecutions = McpImages is null ? result.ToolExecutions : budget?.ToolExecutions ?? result.ToolExecutions,
            Status = budget?.LimitReason is not null ? AgentStatus.BudgetLimitReached : result.Status,
            Error = budget?.LimitReason is { } reason
                ? $"Run budget reached: {reason}. {result.Error}".TrimEnd()
                : result.Error,
            InputTokens = _reportedInputTokens,
            OutputTokens = _reportedOutputTokens,
            ToolCalls = _toolCallRecords.ToArray(),
            PersistenceWarning = _modelRequestPersistenceWarning is null
                ? result.PersistenceWarning
                : string.IsNullOrWhiteSpace(result.PersistenceWarning)
                    ? _modelRequestPersistenceWarning
                    : $"{result.PersistenceWarning}; {_modelRequestPersistenceWarning}"
        };

        if (_recorder is null || _control?.PersistenceFailure is not null)
            return await PublishRunFinishedAsync(result).ConfigureAwait(false);
        try
        {
            await _recorder.CompleteAsync(result, _context.Messages, CancellationToken.None).ConfigureAwait(false);
            if (McpImages is not null) await McpImages.SettlePendingAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = result with
            {
                PersistenceWarning = string.IsNullOrWhiteSpace(result.PersistenceWarning)
                    ? ex.Message
                    : $"{result.PersistenceWarning}; {ex.Message}"
            };
        }

        return await PublishRunFinishedAsync(result).ConfigureAwait(false);
    }

    private void MarkUndispatchedImageBudgetRejection(IReadOnlyList<ChatMessage> messages)
    {
        if (_control is not { } control) return;

        foreach (var message in messages)
            if (message.ImageInput is { } fact && fact.TurnId == control.Run.TurnId &&
                !_dispatchedImageInputs.Contains(fact.Input.Id))
                _undispatchedImageInputs.Add(fact.Input.Id);
    }

    /// <summary>
    ///     <para>
    ///         发布运行终态，并把展示故障并入 Error 而不改写执行状态。
    ///     </para>
    ///     <para>
    ///         Publishes terminal events, merging display faults into Error without changing execution status.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         终态交付不使用取消令牌；失败终态先发布 RunError。
    ///         取消或非失败终态不发布 RunError，事件接收方失败不能抹去真实执行结果。
    ///     </para>
    ///     <para>
    ///         Terminal delivery uses no cancellation token; a failed terminal first publishes RunError.
    ///         Cancelled and non-failed terminals omit RunError. Sink failures must not erase the actual outcome.
    ///     </para>
    /// </remarks>
    private async Task<AgentResult> PublishRunFinishedAsync(AgentResult result)
    {
        if (_instructionBoundary is not null && _control?.PersistenceFailure is null)
            await _instructionBoundary.RecordDecisionAsync("run-finished", result.Status.ToString(), null,
                                                           result.Steps, result.ToolExecutions).ConfigureAwait(false);
        if (_events is null) return result;

        if (_sinkFault is not null)
            result = result with
            {
                Error = string.IsNullOrWhiteSpace(result.Error)
                    ? $"Host event sink failed during the run: {_sinkFault}"
                    : $"{result.Error}; host event sink failed during the run: {_sinkFault}"
            };

        if (result.Status == AgentStatus.Failed && !string.IsNullOrEmpty(result.Error))
            try
            {
                await _events.PublishAsync(new HostEvent
                                           {
                                               Kind     = HostEventKind.RunError,
                                               Sequence = Interlocked.Increment(ref _eventSequence),
                                               Payload  = result.Error
                                           },
                                           CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _sinkFault ??= ex.Message;
            }

        try
        {
            await _events.PublishAsync(new HostEvent
                                       {
                                           Kind     = HostEventKind.RunFinished,
                                           Sequence = Interlocked.Increment(ref _eventSequence),
                                           Payload  = result
                                       },
                                       CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            result = result with
            {
                Error = string.IsNullOrWhiteSpace(result.Error)
                    ? $"Host event sink failed: {ex.Message}"
                    : $"{result.Error}; host event sink failed: {ex.Message}"
            };
        }

        return result;
    }

    /// <summary>
    ///     <para>
    ///         发布运行内顺序递增的宿主事件；未配置接收方时不执行操作。
    ///     </para>
    ///     <para>
    ///         Publishes host events with increasing per-run sequence numbers; does nothing without a sink.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         每次运行的序号从 1 开始。展示失败只记录首个故障并随终态上报，不终止执行；
    ///         运行自身取消导致的异常原样传播，不误记为展示故障。
    ///     </para>
    ///     <para>
    ///         Each run starts its sequence at 1. Display failures record the first fault for terminal reporting
    ///         without aborting execution; exceptions caused by run cancellation propagate,
    ///         rather than being misclassified as display faults.
    ///     </para>
    /// </remarks>
    private async ValueTask PublishEventAsync(
        HostEventKind kind, object? payload, CancellationToken cancellationToken)
    {
        if (_events is null) return;

        var @event = new HostEvent
        {
            Kind     = kind,
            Sequence = Interlocked.Increment(ref _eventSequence),
            Payload  = payload
        };
        try
        {
            await _events.PublishAsync(@event, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _sinkFault ??= ex.Message;
        }
    }

    /// <summary>
    ///     <para>
    ///         校验历史中不存在不完整的工具原子组；实现由 <see cref="ChatHistoryInvariants" /> 提供，
    ///         与会话续聊的恢复校验共用同一不变量。
    ///     </para>
    ///     <para>
    ///         Verifies the history carries no incomplete tool group; the implementation
    ///         lives in <see cref="ChatHistoryInvariants" /> and is shared with the
    ///         resume-side validation of session continuation.
    ///     </para>
    /// </summary>
    private void EnsureCompleteToolGroups() => ChatHistoryInvariants.EnsureCompleteToolGroups(_context.Messages);

    /// <summary>
    ///     <para>发布已可靠提交的项目指令元数据事件；null 表示本次边界没有生效变化。</para>
    ///     <para>Publishes metadata for a reliably committed instruction change; null means no effective change.</para>
    /// </summary>
    private async ValueTask PublishInstructionChangedAsync(
        ProjectInstructionsChanged? payload, CancellationToken cancellationToken)
    {
        if (payload is null) return;
        await PublishEventAsync(HostEventKind.ProjectInstructionsChanged, payload, cancellationToken)
           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>为整轮准备对象绑定同一指令覆盖凭据，保留工具私有执行计划。</para>
    ///     <para>Binds one instruction-coverage credential to every prepared plan while preserving tool-private state.</para>
    /// </summary>
    private static IReadOnlyList<RoundCall> BindInstructionCoverage(
        IReadOnlyList<RoundCall> round, InstructionCoverage? coverage)
    {
        if (coverage is null) return round;

        var bound = new List<RoundCall>(round.Count);
        foreach (var item in round)
            bound.Add(item.Preparation is null
                          ? item
                          : RoundCall.Ready(item.Call, item.Tool!, item.Preparation.WithInstructionCoverage(coverage)));

        return bound;
    }

    private void AppendDeferredToolResults(
        IReadOnlyList<RoundCall> round, Dictionary<string, ToolCallRecord> records, string reason)
    {
        foreach (var item in round)
        {
            records[item.Call.Id].NotStartedReason = reason;
            _context.Append(ChatMessage.Tool(item.Call.FunctionName, item.Call.Id, reason));
        }
    }

    private async Task RecordNotStartedRoundAsync(
        Dictionary<string, ToolCallRecord> records, CancellationToken cancellationToken)
    {
        if (_recorder is null) return;
        foreach (var record in records.Values)
        {
            await _recorder.RecordNotStartedAsync(record.Snapshot(), cancellationToken).ConfigureAwait(false);
            NotifyConfirmedToolDelta(record);
        }
    }

    /// <summary>
    ///     <para>
    ///         用当前模型视图（经 Context Manager 构建）和已注册工具构造下一次模型请求。
    ///     </para>
    ///     <para>
    ///         Builds the next model request from the current model view and registered tools.
    ///     </para>
    /// </summary>
    private ChatCompletionRequest BuildRequest(IReadOnlyList<ToolDefinition> definitions, ChatMessage? permissionNotice) => new()
    {
        Model           = _options.Model,
        ReasoningEffort = _options.ReasoningEffort,
        Messages        = _context.BuildRequestView(permissionNotice),
        Tools           = definitions.Count == 0 ? null : definitions
    };

    private async Task<bool> RefreshRequestInstructionsAsync(CancellationToken cancellationToken)
    {
        if (_instructionBoundary is null) return false;

        var revision = _context.ProjectInstructions?.Revision;
        var change = await _instructionBoundary.RefreshBeforeModelRequestAsync(cancellationToken).ConfigureAwait(false);
        await PublishInstructionChangedAsync(change, cancellationToken).ConfigureAwait(false);
        return _context.ProjectInstructions?.Revision != revision;
    }

    /// <summary>
    ///     <para>
    ///         返回随普通请求发送的工具定义；注册表为空时不发送 tools。
    ///     </para>
    ///     <para>
    ///         Returns the tool definitions sent with regular requests, or none when the registry is empty.
    ///     </para>
    /// </summary>
    private List<ToolDefinition>? CurrentToolDefinitions()
    {
        if (_tools.Count == 0) return null;

        var definitions = new List<ToolDefinition>(_tools.Count);
        foreach (var tool in _tools.Values) definitions.Add(tool.Definition);

        return definitions;
    }

    /// <summary>
    ///     <para>
    ///         预算超限时，用禁用工具的摘要请求压缩最旧一批完整回合。
    ///     </para>
    ///     <para>
    ///         Compacts the oldest batch of complete turns with a tools-disabled summary request
    ///         when the budget is exceeded.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         失败或非法摘要不破坏本地历史，并锁定重试直到对话增长。
    ///     </para>
    ///     <para>
    ///         Failed or invalid summaries leave local history intact and latch retries until the conversation grows.
    ///     </para>
    /// </remarks>
    /// <returns>
    ///     <para>
    ///         已应用压缩时返回 true；预算仍超限时可继续调用。
    ///         返回 false 表示未应用压缩，包括已容纳、无可折叠内容或摘要失败。
    ///     </para>
    ///     <para>
    ///         Returns true after applying compaction; call again if the budget is still exceeded.
    ///         Returns false if none was applied, including a fitting view, no foldable content or a failed summary.
    ///     </para>
    /// </returns>
    private async Task<bool> CompactIfNeededAsync(
        IReadOnlyList<ToolDefinition> definitions, ChatMessage? permissionNotice, CancellationToken cancellationToken)
    {
        if (!_context.Enabled) return false;

        if (!_context.RequiresCompaction(definitions, permissionNotice)) return false;

        var foldMessages = _context.BuildCompactionMessages(definitions, permissionNotice);
        if (foldMessages.Count == 0) return false;

        ChatMessage summary;
        try
        {
            // 摘要不得请求工具或产生副作用。
            var summaryRequest = new ChatCompletionRequest
            {
                Model           = _options.Model,
                ReasoningEffort = _options.ReasoningEffort,
                Messages        = foldMessages,
                Tools           = null
            };
            // 摘要按自身输入校准并累计 usage，但内部文本不得作为回答展示。
            var estimatedSummaryTokens = TokenEstimator.EstimateMessages(foldMessages);
            summary = await RequestAssistantMessageAsync(summaryRequest, cancellationToken, estimatedSummaryTokens,
                                                         false).ConfigureAwait(false);
            if (summary.ToolCalls is { Count: > 0 })
            {
                _context.MarkCompactionAttempted(CompactionFailureReason.ToolCallsNotAllowed);
                await PublishCompactionFailureAsync(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or RunBudgetExceededException ||
                                   _modelRequestPersistenceWarning is not null)
        {
            throw;
        }
        catch (Exception ex)
        {
            _context.MarkCompactionAttempted(ex switch
            {
                EmptyModelResponseException => CompactionFailureReason.EmptySummary,
                InvalidDataException        => CompactionFailureReason.IncompleteResponse,
                _                           => CompactionFailureReason.ModelRequestFailed
            });
            await PublishCompactionFailureAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        // 摘要 usage 可能更新校准；前后估算使用同一口径。
        var before = _context.EstimateProjectedTokens(_context.BuildRequestView(permissionNotice));
        if (!_context.TryApplyCompaction(summary.Content, permissionNotice))
        {
            await PublishCompactionFailureAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        var after  = _context.EstimateProjectedTokens(_context.BuildRequestView(permissionNotice));
        RefreshImageAdmissionFloor();
        var change = new ContextChange(before, after);
        await PublishEventAsync(HostEventKind.CompactionApplied, change, cancellationToken).ConfigureAwait(false);
        if (_recorder is not null)
            await _recorder.RecordCompactionAsync(change, cancellationToken).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    ///     <para>向宿主和同一权威日志发布具体拒绝原因，不泄露模型内部正文。</para>
    ///     <para>Publishes the rejection reason to the host and the same authoritative log without internal model text.</para>
    /// </summary>
    private async Task PublishCompactionFailureAsync(CancellationToken cancellationToken)
    {
        var reason = _context.LastCompactionFailure;
        await PublishEventAsync(HostEventKind.CompactionFailed, reason, cancellationToken).ConfigureAwait(false);
        if (_recorder is not null)
            await _recorder.RecordCompactionFailedAsync(reason, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         在追加 assistant 消息或执行工具前，拒绝空白或重复的工具调用 ID。
    ///     </para>
    ///     <para>
    ///         Rejects blank or duplicate tool-call IDs before appending the assistant message or executing tools.
    ///     </para>
    /// </summary>
    private static void ValidateCallIds(IReadOnlyList<ChatToolCall>? calls)
    {
        if (calls is null) return;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Id))
                throw new
                    InvalidDataException("The model returned an empty tool call id; no tool in the round was started.");
            if (!ids.Add(call.Id))
                throw new
                    InvalidDataException($"The model returned duplicate tool call id '{call.Id}'; no tool in the round was started.");
        }
    }

    private static async Task<IReadOnlyList<RoundCall>> PrepareRoundAsync(
        ToolRegistry tools, IReadOnlyList<ToolDefinition> definitions, IReadOnlyList<ChatToolCall> calls,
        CancellationToken cancellationToken)
    {
        var round = new List<RoundCall>(calls.Count);
        foreach (var call in calls)
        {
            if (!tools.TryGetValue(call.FunctionName, out var tool))
            {
                round.Add(RoundCall.Failed(call, $"Unknown tool: {call.FunctionName}"));
                continue;
            }

            try
            {
                var preparation = await tool.PrepareAsync(call, cancellationToken).ConfigureAwait(false);
                round.Add(RoundCall.Ready(call, tool, preparation));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var source = definitions.FirstOrDefault(definition => definition.Name == call.FunctionName)?.ExternalCallTarget;
                round.Add(RoundCall.Failed(call, $"Tool '{call.FunctionName}' failed to prepare: {ex.Message}",
                                           source));
            }
        }

        return round;
    }

    /// <summary>
    ///     <para>
    ///         生成整轮被无效调用拦截时，其余调用未执行的原因。
    ///     </para>
    ///     <para>
    ///         Explains why another call in a round containing an invalid call was not executed.
    ///     </para>
    /// </summary>
    private static string NotExecutedReason(RoundCall invalid) =>
        $"Not executed: the round contains an invalid call '{invalid.Call.Id}' ({invalid.Call.FunctionName}) — " +
        $"{invalid.Error}";

    private async Task EnsureFinalDispatchAsync(
        IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _control?.CheckPersistence();
        if (_control?.HasAmendments == true)
            throw FinalDispatchBlockedException.ForAmendment();

        var instructionCheck = _instructionBoundary is null
            ? (InstructionBoundaryCheck?)null
            : await _instructionBoundary.RecheckBeforeDispatchAsync(preparations, cancellationToken)
                                        .ConfigureAwait(false);
        var compositionBlock = _compositionGuardCheck?.Invoke();
        cancellationToken.ThrowIfCancellationRequested();
        _control?.CheckPersistence();
        if (_control?.HasAmendments == true)
            throw FinalDispatchBlockedException.ForAmendment();

        if (instructionCheck is { Status: not InstructionBoundaryStatus.Unchanged } check)
            throw new FinalDispatchBlockedException(check.Status == InstructionBoundaryStatus.Updated
                ? $"Not started because project instructions changed to revision {check.NewRevision} after the dispatch checkpoint; the tool round was not started."
                : "The tool was not started because project instructions could not be refreshed. " + check.Error,
                check);
        if (compositionBlock is not null)
            throw new FinalDispatchBlockedException(compositionBlock);
    }

    private sealed class FinalDispatchBlockedException(
        string reason, InstructionBoundaryCheck? instructionCheck = null, bool amendmentPending = false,
        bool cancelled = false, Exception? innerException = null)
        : Exception(reason, innerException)
    {
        public InstructionBoundaryCheck? InstructionCheck { get; } = instructionCheck;
        public bool AmendmentPending { get; } = amendmentPending;
        public bool Cancelled { get; } = cancelled;
        public ToolResult? CommittedResult { get; set; }

        public static FinalDispatchBlockedException ForAmendment() =>
            new("A user amendment invalidated the dispatch plan.", amendmentPending: true);
    }

    /// <summary>
    ///     <para>
    ///         执行已准备且获批的调用，将普通工具异常转换为模型可见的失败结果。
    ///     </para>
    ///     <para>
    ///         Executes a prepared, approved call, converting ordinary tool exceptions into model-facing failures.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         仅在整轮准备及授权结束后调用；派发前先经引擎复核（硬限制、拒绝记忆、分类与授权存活，
    ///         计划携带冻结范围时另做当前快照一致性检查），任一失效即不执行且不自动重放。
    ///         取消与 ToolExecutionUncertainException 原样传播，未知执行状态不得伪装为已确认失败。
    ///     </para>
    ///     <para>
    ///         Call only after round-wide preparation and authorization; before dispatch the engine
    ///         revalidates (hard limits, denial memory, classification, grant liveness, plus the current
    ///         snapshot equality check when the plan carries a frozen scope) — any lapse leaves the call
    ///         unexecuted with no automatic replay. Cancellation and ToolExecutionUncertainException
    ///         propagate; unknown execution state must not appear as confirmed failure.
    ///     </para>
    /// </remarks>
    private async Task<ToolResult> ExecutePreparedAsync(
        ITool             tool, ToolPreparation preparation, PermissionEngine.DispatchAuthorization? authorization,
        Func<CancellationToken, Task> checkFinalDispatch, CancellationToken cancellationToken)
    {
        // 冻结范围与当前能力必须一致；扩大或撤销后都不执行旧计划、不自动重放。
        // 规则命中与「批准并保存」的首次执行都在跨进程规则锁内复核，并把锁传递到
        // HostProcessBackend 直到进程完成启动。
        if (_permissions is { } permissions)
        {
            var hasPendingRuleSave = authorization?.PendingRuleSave is not null;
            if ((authorization?.MatchedRuleId is not null || hasPendingRuleSave) &&
                permissions.CommandRules is { } ruleService)
            {
                FileStream startLock;
                try
                {
                    startLock = await ruleService.AcquireExecutionLockAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    throw new FinalDispatchBlockedException("The run was cancelled before this call started.",
                                                            cancelled: true, innerException: ex);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    if (_control?.HasAmendments == true)
                        throw FinalDispatchBlockedException.ForAmendment();

                    return new ToolResult
                    {
                        Succeeded = false,
                        Content   = $"Could not acquire command-rules lock before dispatch: {ex.Message}"
                    };
                }

                await using (startLock)
                {
                    await checkFinalDispatch(cancellationToken).ConfigureAwait(false);

                    // 先消费并复核「原批准」：授权修订、硬限制或拒绝记忆任一失效即拒绝，
                    // 绝不把失效的旧凭据换成新凭据，也绝不落盘。
                    var frozen = FrozenCapabilityScopeReader.FromPreparation(preparation);
                    var approvedEvaluation = permissions.RevalidateForDispatch(
                        preparation, frozen is null ? null : permissions.Grants.Snapshot(), authorization,
                        ruleLockHeld: true);
                    if (approvedEvaluation.Decision == PermissionDecision.Deny)
                        return new ToolResult
                        {
                            Succeeded = false,
                            Content   = approvedEvaluation.Reason
                        };

                    // 原批准仍然有效之后才提交其绑定的规则提案；换绑保留原凭据的授权修订。
                    var (saveFailure, commit, saveAuditWarning) = await CommitPendingRuleSaveAsync(
                                                            tool, preparation, authorization, permissions, ruleService,
                                                            checkFinalDispatch, cancellationToken)
                                                       .ConfigureAwait(false);
                    if (saveFailure is not null) return saveFailure;

                    if (commit is not null)
                    {
                        // 保存后的首次启动必须按新规则在锁内复核到启动，与既有规则命中同一条路径。
                        // 确认落盘是规则提交点。审计之后重新检查首次启动，已完成的规则提交仍需如实回报。
                        PermissionEvaluation ruleEvaluation;
                        try
                        {
                            await checkFinalDispatch(cancellationToken).ConfigureAwait(false);
                            authorization = permissions.RebindToRuleDispatch(authorization!, preparation, commit);
                            ruleEvaluation = permissions.RevalidateForDispatch(
                                preparation, frozen is null ? null : permissions.Grants.Snapshot(), authorization,
                                ruleLockHeld: true);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (_control?.HasAmendments == true)
                                throw FinalDispatchBlockedException.ForAmendment();
                        }
                        catch (FinalDispatchBlockedException block)
                        {
                            block.CommittedResult = RuleSavedWithoutLaunch(commit, block.Message, saveAuditWarning);
                            throw;
                        }
                        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
                        {
                            const string reason = "The run was cancelled.";
                            throw new FinalDispatchBlockedException(reason, cancelled: true, innerException: ex)
                            {
                                CommittedResult = RuleSavedWithoutLaunch(commit, reason, saveAuditWarning)
                            };
                        }

                        if (permissions.AuthorizationRevision != authorization.AuthorizationRevision)
                            return RuleSavedWithoutLaunch(commit, "Authorization invalidated before dispatch.", saveAuditWarning);
                        if (ruleEvaluation.Decision == PermissionDecision.Deny)
                            return RuleSavedWithoutLaunch(commit, ruleEvaluation.Reason, saveAuditWarning);

                        using var ruleScope = HostProcessDispatchLock.Attach(startLock, ruleEvaluation.LaunchBinding);
                        ToolResult result;
                        try
                        {
                            result = await ExecuteToolAsync(tool, preparation, authorization, checkFinalDispatch,
                                                            cancellationToken).ConfigureAwait(false);
                        }
                        catch (FinalDispatchBlockedException block)
                        {
                            block.CommittedResult ??= RuleSavedWithoutLaunch(commit, block.Message, saveAuditWarning);
                            throw;
                        }
                        catch (OperationCanceledException ex) when (
                            cancellationToken.IsCancellationRequested && ruleScope.WasCancelledBeforeStart(ex))
                        {
                            // 规则已生效，仅本次派发的启动前检查点能证明命令未启动。
                            const string reason = "The run was cancelled before this call started.";
                            throw new FinalDispatchBlockedException(reason, cancelled: true, innerException: ex)
                            {
                                CommittedResult = RuleSavedWithoutLaunch(commit, reason, saveAuditWarning)
                            };
                        }
                        return result.ProcessLaunchFailed
                            ? RuleSavedWithoutLaunch(commit, result.Content, saveAuditWarning, result)
                            : WithRuleSaveAuditWarning(result, saveAuditWarning);
                    }

                    using var lockScope = HostProcessDispatchLock.Attach(startLock, approvedEvaluation.LaunchBinding);
                    return await ExecuteToolAsync(tool, preparation, authorization, checkFinalDispatch,
                                                  cancellationToken).ConfigureAwait(false);
                }
            }

            var normalFrozen = FrozenCapabilityScopeReader.FromPreparation(preparation);
            var normalEvaluation = permissions.RevalidateForDispatch(
                preparation, normalFrozen is null ? null : permissions.Grants.Snapshot(), authorization);
            if (normalEvaluation.Decision == PermissionDecision.Deny)
                return new ToolResult
                {
                    Succeeded = false,
                    ConfirmedNotDispatched = preparation.McpImageApproval is not null,
                    Content   = normalEvaluation.Reason
                };

            // 单次批准的人宿审批在派发复核时产生了绑定（卡片展示的可执行文件与目录身份）；
            // 必须交给后端，使启动按卡片身份复核，而不是让裸命令在启动时重新解析。
            if (normalEvaluation.LaunchBinding is not null)
            {
                using var approvedScope = HostProcessDispatchLock.Attach(null, normalEvaluation.LaunchBinding);
                return await ExecuteToolAsync(tool, preparation, authorization, checkFinalDispatch, cancellationToken)
                   .ConfigureAwait(false);
            }
        }

        return await ExecuteToolAsync(tool, preparation, authorization, checkFinalDispatch, cancellationToken)
           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>
    ///         在最终派发守卫之后提交「批准并保存」的冻结规则提案：成功时把本轮凭据换成规则派发凭据，
    ///         使启动前复核与跨进程规则锁覆盖首次执行，并记录审批结论与审计；失败时返回未执行结果。
    ///     </para>
    ///     <para>
    ///         Commits the frozen "approve and save" rule proposal after the final dispatch guards: on success the
    ///         round's credential becomes a rule-dispatch credential so the pre-start recheck and the
    ///         cross-process rule lock cover the first execution, and the approval outcome plus audit are
    ///         recorded; on failure a not-started result is returned.
    ///     </para>
    /// </summary>
    private async Task<(ToolResult? Failure, PersistentCommandRuleCommitResult? Commit, string? AuditWarning)>
        CommitPendingRuleSaveAsync(
            ITool tool, ToolPreparation preparation, PermissionEngine.DispatchAuthorization? authorization,
            PermissionEngine permissions, PersistentCommandRuleService ruleService,
            Func<CancellationToken, Task> checkFinalDispatch, CancellationToken cancellationToken)
    {
        if (authorization?.PendingRuleSave is not { } pendingSave) return (null, null, null);
        authorization.PendingRuleSave = null;
        var guarded = tool as WorkspaceAccessState.GuardedTool;
        var frozen = FrozenCapabilityScopeReader.FromPreparation(preparation);

        async Task ValidateBeforeReplaceAsync(CancellationToken token)
        {
            // 原批准已在派发入口消费；替换重试沿用该凭据复核当前限制与拒绝条件。
            await checkFinalDispatch(token).ConfigureAwait(false);
            guarded?.ValidateExecutionPlan(preparation);
            var evaluation = permissions.RevalidateConsumedRuleChangeApproval(
                preparation, frozen is null ? null : permissions.Grants.Snapshot(), authorization);
            token.ThrowIfCancellationRequested();
            if (_control?.HasAmendments == true)
                throw FinalDispatchBlockedException.ForAmendment();
            if (evaluation.Decision == PermissionDecision.Deny)
                throw new InvalidDataException(evaluation.Reason);
        }

        PersistentCommandRuleCommitResult commit;
        try
        {
            guarded?.ValidateExecutionPlan(preparation);
            if (_control?.HasAmendments == true)
                throw FinalDispatchBlockedException.ForAmendment();
            commit = await ruleService.CommitProposalLockedAsync(pendingSave.Proposal, cancellationToken,
                                                                ValidateBeforeReplaceAsync,
                                                                 _control is null ? null : CommitBeforeAmendmentAsync)
                                      .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException
                                      or InvalidOperationException)
        {
            var note = PersistentCommandRuleService.GetActivationInterruptionNote(ex);
            return (new ToolResult
            {
                Succeeded = false,
                Content   = $"Could not save persistent rule: {ex.Message}. The command was not started. {note}".TrimEnd()
            }, null, null);
        }

        // 规则已经落盘：此后的审批记录与审计失败只能作为本次提交的告警，不能再报告为「保存失败」。
        var warnings = new List<string>();
        try
        {
            await RecordApprovalAsync(
                                         preparation,
                                         $"allow (single operation + saved persistent-rule {commit.RuleId} {commit.RuleRevision})",
                                         cancellationToken)
               .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(commit.AuditWarning))
                await RecordApprovalAsync(preparation, $"rule audit warning: {commit.AuditWarning}", cancellationToken)
                   .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            warnings.Add(ex.Message);
        }

        if (await TryRecordRuleSaveAuditAsync(commit, cancellationToken).ConfigureAwait(false) is { } auditWarning)
            warnings.Add(auditWarning);

        return (null, commit, warnings.Count == 0 ? null : string.Join("; ", warnings));
    }

    private static ToolResult RuleSavedWithoutLaunch(
        PersistentCommandRuleCommitResult commit, string reason, string? auditWarning, ToolResult? result = null) =>
        WithRuleSaveAuditWarning((result ?? new ToolResult()) with
        {
            Succeeded = false,
            Content   = $"Persistent rule '{commit.RuleId}' was saved. The command was not started. {reason}"
        }, auditWarning);

    /// <summary>
    ///     <para>
    ///         执行已通过派发复核的工具调用：规则变更只提交审批卡展示并经人工确认的冻结提案，
    ///         其余工具按冻结计划执行；副作用结果写入会话审计。
    ///     </para>
    ///     <para>
    ///         Runs a tool call that passed dispatch revalidation: rule changes commit only the frozen proposal
    ///         shown on the approval card and confirmed by the human, other tools run the frozen plan, and
    ///         side-effect outcomes feed the session audit.
    ///     </para>
    ///     <para>
    ///         外部调用沿异步流接收已消费的派发证据，在准备发送时复核整轮，并与补充受理串行装填许可。
    ///     </para>
    ///     <para>
    ///         External calls receive consumed dispatch evidence along the async flow so they can recheck the round
    ///         when ready to send and serialize arming the permit with amendment acceptance.
    ///     </para>
    /// </summary>
    private async Task<ToolResult> ExecuteToolAsync(
        ITool tool, ToolPreparation preparation, PermissionEngine.DispatchAuthorization? authorization,
        Func<CancellationToken, Task> checkFinalDispatch, CancellationToken cancellationToken)
    {
        async Task RecheckAndCommitExternalDispatchAsync(
            Func<CancellationToken, Task>? validateTarget, Action commit, CancellationToken token)
        {
            try
            {
                await checkFinalDispatch(token).ConfigureAwait(false);
                await CommitBeforeAmendmentAsync(commit, token, validateTarget).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested)
            {
                throw new FinalDispatchBlockedException("The run was cancelled before this call started.",
                                                        cancelled: true, innerException: ex);
            }
        }

        async Task ValidateRuleProposalDispatchAsync(CancellationToken token)
        {
            await checkFinalDispatch(token).ConfigureAwait(false);
            // 派发入口已消费单次凭据；持锁复核沿用签发时的授权修订与当前拒绝条件。
            if (_permissions is not { } permissions)
                throw new InvalidDataException("Authorization invalidated before saving the rule; re-issue the call.");

            var frozen = FrozenCapabilityScopeReader.FromPreparation(preparation);
            var evaluation = permissions.RevalidateConsumedRuleChangeApproval(
                preparation, frozen is null ? null : permissions.Grants.Snapshot(), authorization);
            token.ThrowIfCancellationRequested();
            if (_control?.HasAmendments == true)
                throw FinalDispatchBlockedException.ForAmendment();
            if (evaluation.Decision == PermissionDecision.Deny)
                throw new InvalidDataException(evaluation.Reason);
        }

        async Task<ToolResult> StartToolAsync()
        {
            if (_control is null || preparation.Capability == ToolCapabilities.McpCall)
                return await tool.ExecuteAsync(preparation, cancellationToken).ConfigureAwait(false);

            Task<ToolResult>? execution = null;
            try
            {
                // 只持有受理锁到执行入口；耗时的工具任务在锁外等待。
                await CommitBeforeAmendmentAsync(() => execution = ExecuteAsync(), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                throw new FinalDispatchBlockedException("The run was cancelled before this call started.",
                                                        cancelled: true, innerException: ex);
            }

            return await execution!.ConfigureAwait(false);

            async Task<ToolResult> ExecuteAsync() => await tool.ExecuteAsync(preparation, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            // 规则变更只能提交审批卡展示并经人工确认的冻结提案；未携带提案时不得在执行阶段重新解析目标，
            // 否则会提交用户没看到的内容或读取未经边界检查的文件。
            if (preparation.Capability == "permission.rules.write" && authorization?.ConfirmedRuleProposal is null)
                return new ToolResult
                {
                    Succeeded = false,
                    Content   = "The rule change was not executed: no verified, human-confirmed diff exists " +
                                "for this call (the target could not be verified against the resource boundary). " +
                                "Nothing was committed."
                };

            var result = authorization?.ConfirmedRuleProposal is { } confirmedProposal
                ? await ManageCommandRulesTool.DispatchConfirmedProposalAsync(
                        tool, preparation, confirmedProposal, ValidateRuleProposalDispatchAsync, cancellationToken,
                         _control is null ? null : CommitBeforeAmendmentAsync)
                    .ConfigureAwait(false)
                : await DispatchEvidenceScope.InvokeAsync(_permissions, preparation, authorization,
                                                          RecheckAndCommitExternalDispatchAsync,
                                                          StartToolAsync)
                    .ConfigureAwait(false);
            if (result.Succeeded                                        &&
                preparation.Capability == "permission.rules.write"      &&
                _recorder is { } ruleAuditRecorder)
            {
                var summary = ExtractRuleAuditSummary(preparation, result.Content);
                try
                {
                    await ruleAuditRecorder.RecordGrantEventsAsync(
                        [
                            GrantEventAudit.AuthorizationChanged(summary, DateTimeOffset.UtcNow, static reason => reason)
                        ], cancellationToken).ConfigureAwait(false);
                }
                catch (Exception auditEx)
                {
                    // 规则本身已提交生效：分别报告提交成功与会话审计告警，不把已生效变更伪装成工具失败。
                    result = new ToolResult
                    {
                        Succeeded = true,
                        Content   = AppendSessionAuditWarning(result.Content, auditEx.Message)
                    };
                }
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ToolExecutionUncertainException
                                      and not RunBudgetExceededException
                                      and not FinalDispatchBlockedException)
        {
            return new ToolResult
            {
                Succeeded = false,
                Content   = $"Tool '{preparation.ToolName}' failed: {ex.Message} " +
                            PersistentCommandRuleService.GetActivationInterruptionNote(ex)
            };
        }
    }

    /// <summary>
    ///     <para>
    ///         在派发阶段记录「批准并保存」的实际提交结果：更新对应工具调用记录，并写入会话审计；
    ///         审计失败不回滚已生效的规则，也不伪装成命令失败。
    ///     </para>
    ///     <para>
    ///         Records the actual commit outcome of "approve and save" at the dispatch stage: updates the tool-call
    ///         record and writes the session audit; an audit failure neither rolls back the effective rule nor
    ///         masquerades as a command failure.
    ///     </para>
    /// </summary>
    private async Task RecordApprovalAsync(
        ToolPreparation preparation, string outcome, CancellationToken cancellationToken)
    {
        var record = _latestToolCallIndexByCallId.TryGetValue(preparation.CallId, out var index)
            ? _toolCallRecords[index]
            : null;
        if (record is not null) record.Approval = outcome;
        if (_recorder is null) return;

        // 只记录已有结论：不再为了日志重新求值。派发路径此刻可能正持有规则锁，
        // 重新求值会再次加载并等待同一把锁，还会把已保存规则误记成 Ask。
        if (_recorder is IStructuredAuthorizationRunRecorder structured)
            await structured.RecordStructuredPermissionAsync(
                preparation, PermissionDecision.Allow, SessionContentAuthorizationStatus.ExplicitlyAllowed,
                outcome, null, cancellationToken).ConfigureAwait(false);
        else
            await _recorder.RecordPermissionAsync(preparation, PermissionDecision.Allow, outcome, cancellationToken)
                           .ConfigureAwait(false);
    }

    /// <summary>
    ///     <para>把「批准并保存」的规则提交写入会话授权变更审计；失败只作为告警记录，不改变执行结果。</para>
    ///     <para>
    ///         Writes the "approve and save" rule commit into the session authorization-changed audit; a failure is
    ///         recorded as a warning only and never changes the execution outcome.
    ///     </para>
    /// </summary>
    private async Task<string?> TryRecordRuleSaveAuditAsync(
        PersistentCommandRuleCommitResult commit, CancellationToken cancellationToken)
    {
        if (_recorder is not { } ruleAuditRecorder) return null;
        try
        {
            await ruleAuditRecorder.RecordGrantEventsAsync(
                [
                    GrantEventAudit.AuthorizationChanged(commit.AuditSummary, DateTimeOffset.UtcNow,
                                                         static reason => reason)
                ], cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            // 规则已生效：审计失败只作为本次提交的告警回报，不改变执行结果。
            return ex.Message;
        }
    }

    private static string ExtractRuleAuditSummary(ToolPreparation preparation, string resultContent)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(resultContent) is System.Text.Json.Nodes.JsonObject obj &&
                obj["auditSummary"]?.GetValue<string>() is { Length: > 0 } summary)
                return summary;
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return $"command-rule committed ({preparation.Summary})";
    }

    /// <summary>
    ///     <para>
    ///         把本次「批准并保存」的审计告警附加到本次工具结果；无告警时原样返回。
    /// </para>
    ///     <para>
    ///         Attaches this commit's "approve and save" audit warning to this tool result; returns the result
    ///         unchanged when there is no warning.
    ///     </para>
    /// </summary>
    private static ToolResult WithRuleSaveAuditWarning(ToolResult result, string? warning) =>
        string.IsNullOrWhiteSpace(warning)
            ? result
            : result with { Content = AppendSessionAuditWarning(result.Content, warning) };

    private static string AppendSessionAuditWarning(string resultContent, string warning)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(resultContent) is System.Text.Json.Nodes.JsonObject obj)
            {
                obj["sessionAuditWarning"] = warning;
                return obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return $"{resultContent}\n[session audit warning: {warning}]";
    }

    /// <summary>
    ///     <para>
    ///         在助手工具请求进入上下文后立即建立已知未启动记录，防止准备或预检阶段取消时缺少执行记录。
    ///     </para>
    ///     <para>
    ///         Creates initial known-not-started records as soon as assistant tool calls enter context, preventing
    ///         missing execution records when cancellation occurs during preparation or preflight.
    ///     </para>
    /// </summary>
    private Dictionary<string, ToolCallRecord> BeginRound(IReadOnlyList<ChatToolCall> calls)
    {
        var records = new Dictionary<string, ToolCallRecord>(calls.Count, StringComparer.Ordinal);
        foreach (var call in calls)
        {
            var record = new ToolCallRecord
            {
                CallId       = call.Id,
                InvocationId = NextInvocationId(),
                ToolName     = call.FunctionName,
                Summary      = $"{call.FunctionName}()",
                State        = ToolCallExecutionState.KnownNotStarted
            };
            records[call.Id] = record;
            _latestToolCallIndexByCallId[call.Id] = _toolCallRecords.Count;
            _toolCallRecords.Add(record);
        }

        return records;
    }

    private void NotifyConfirmedToolDelta(ToolCallRecord record)
    {
        if (OnToolDeltaConfirmed is null) return;
        var order    = _latestToolCallIndexByCallId.TryGetValue(record.CallId, out var idx) ? idx : _toolCallRecords.Count;
        var snapshot = record.Snapshot();
        OnToolDeltaConfirmed(new ToolExecutionDelta(snapshot, order, [snapshot], order, IsExecutionIntent : false));
    }

    private Task CommitExecutionIntentCheckpointAsync(
        ToolCallRecord record, int roundRecordStartIndex, CancellationToken cancellationToken,
        SessionContentMcpImageObservationFact? mcpImageObservationIntent = null)
    {
        if (_incrementalExecutionCheckpoint is not null)
        {
            var count = Math.Max(0, _toolCallRecords.Count - roundRecordStartIndex);
            var roundSnapshots = new ToolCallRecord[count];
            for (var i = 0; i < count; i++)
                roundSnapshots[i] = _toolCallRecords[roundRecordStartIndex + i].Snapshot();
            var primaryOrder = _latestToolCallIndexByCallId.TryGetValue(record.CallId, out var idx)
                ? idx
                : roundRecordStartIndex;
            return _incrementalExecutionCheckpoint(
                new ToolExecutionDelta(record.Snapshot(), primaryOrder, roundSnapshots, roundRecordStartIndex,
                                       IsExecutionIntent : true,
                                       McpImageObservationIntent : mcpImageObservationIntent),
                cancellationToken);
        }

        return _executionCheckpoint is not null
            ? _executionCheckpoint(_toolCallRecords.Select(call => call.Snapshot()).ToArray(), cancellationToken)
            : Task.CompletedTask;
    }

    /// <summary>
    ///     <para>
    ///         工具准备完成后原地补齐本轮执行记录的能力、副作用标记、摘要与准备错误，保留原有调用标识。
    ///     </para>
    ///     <para>
    ///         Enriches the round's execution records in place with capability, side-effect flag, summary and
    ///         preparation errors after preparation completes, preserving each original invocation identity.
    ///     </para>
    /// </summary>
    private void UpdatePreparedRound(
        IReadOnlyList<RoundCall> round, Dictionary<string, ToolCallRecord> records, int roundRecordStartIndex)
    {
        for (var index = 0; index < round.Count; index++)
        {
            var item     = round[index];
            var existing = records[item.Call.Id];
            var updated = item.Preparation is { } preparation
                ? new ToolCallRecord
                {
                    CallId       = item.Call.Id,
                    InvocationId = existing.InvocationId,
                    ToolName     = item.Call.FunctionName,
                    Capability   = preparation.Capability,
                    SideEffects  = !ToolCapabilities.IsReadOnly(preparation.Capability),
                    Summary      = preparation.Summary,
                    State        = existing.State
                }
                : new ToolCallRecord
                {
                    CallId             = item.Call.Id,
                    InvocationId       = existing.InvocationId,
                    ToolName           = item.Call.FunctionName,
                    Summary            = $"{item.Call.FunctionName}()",
                    PreparationError   = item.Error,
                    ExternalCallTarget = item.ExternalCallTarget,
                    State              = existing.State
                };
            records[item.Call.Id]                           = updated;
            _toolCallRecords[roundRecordStartIndex + index] = updated;
        }
    }

    /// <summary>
    ///     <para>按本次运行中的出现顺序分配调用标识，准备失败也占用序号。</para>
    ///     <para>Assigns an invocation identity in run appearance order, including failed preparations.</para>
    /// </summary>
    private string NextInvocationId() => $"call-{checked(++_nextInvocationSequence):D8}";

    /// <summary>
    ///     <para>
    ///         更新本轮某个调用的执行状态；记录实例在累积列表与本轮字典间共享，就地更新。
    ///     </para>
    ///     <para>
    ///         Updates the execution state of one call of the round; the record instance is
    ///         shared between the accumulated list and the round dictionary, updated in place.
    ///     </para>
    /// </summary>
    private static void MarkRecordState(
        Dictionary<string, ToolCallRecord> records, string callId, ToolCallExecutionState state) =>
        records[callId].State = state;


    /// <summary>
    ///     <para>
    ///         表示模型一轮中已经准备完成或准备失败的单个调用。
    ///     </para>
    ///     <para>
    ///         Represents one model-round call after preparation, either ready or failed.
    ///     </para>
    /// </summary>
    private sealed record RoundCall(ChatToolCall Call, ITool? Tool, ToolPreparation? Preparation, string? Error)
    {
        public ExternalCallTarget? ExternalCallTarget { get; private init; }

        /// <summary>
        ///     <para>
        ///         创建可进入授权阶段的调用记录。
        ///     </para>
        ///     <para>
        ///         Creates a call record ready for authorization.
        ///     </para>
        /// </summary>
        public static RoundCall Ready(ChatToolCall call, ITool tool, ToolPreparation preparation) =>
            new(call, tool, preparation, null);

        /// <summary>
        ///     <para>
        ///         创建携带准备错误、禁止执行的调用记录。
        ///     </para>
        ///     <para>
        ///         Creates a non-executable call record carrying its preparation error.
        ///     </para>
        /// </summary>
        public static RoundCall Failed(ChatToolCall call, string error, ExternalCallTarget? externalCallTarget = null) =>
            new(call, null, null, error) { ExternalCallTarget = externalCallTarget };
    }

    /// <summary>
    ///     <para>
    ///         将准备结果与对应权限结论绑定，供顺序执行阶段使用。
    ///     </para>
    ///     <para>
    ///         Couples a prepared round call with its authorization outcome for sequential dispatch.
    ///     </para>
    /// </summary>
    private sealed record AuthorizedRoundCall(RoundCall RoundCall, AuthorizationOutcome Authorization);
}
