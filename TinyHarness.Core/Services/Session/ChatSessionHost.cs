using System.Diagnostics;
using System.Text.Json;
using TinyHarness.Core.Models.Agent;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.ProjectInstructions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Agent;
using TinyHarness.Core.Services.ChatCompletions;
using TinyHarness.Core.Services.Context;
using TinyHarness.Core.Services.McpClient;
using TinyHarness.Core.Services.Permissions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Core.Services.ProjectInstructions;
using TinyHarness.Core.Services.Tools;
using TinyHarness.Core.Services.Runtime;

namespace TinyHarness.Core.Services.Session;

/// <summary>
///     <para>
///         协调固定身份与系统提示的会话生命周期，共享跨回合上下文；每回合创建独立运行与循环，
///         同一时刻仅允许一个活动运行。
///     </para>
///     <para>
///         Coordinates a session with fixed identity and system prompt, sharing context across turns;
///         each turn creates a separate run and loop, with only one active run at a time.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         副作用前提交安全意图，终态后结算中断并追加会话事实；未知副作用触发 NeedsInspection，
///         仅用户检查确认可解除，模型输出不能建立或解除阻断。
///     </para>
///     <para>
///         Commits safe intent before side effects, then settles interruptions and appends session facts;
///         unknown side effects
///         trigger NeedsInspection, cleared only by user inspection and acknowledgement, never model output.
///     </para>
///     <para>
///         不主动存储凭据或恢复可执行授权；协议与本地历史保留原文，可能含秘密，诊断与审计另行脱敏。
///         恢复时沿用已校验的会话、上下文与写入端，在原身份和提交序号上继续。
///     </para>
///     <para>
///         Credentials are not proactively stored and executable authorization is not restored;
///         protocol and local history preserve text and may contain secrets, while diagnostics and audits are redacted.
///         Resume continues the validated session, context and writer under the existing identity and commit sequence.
///     </para>
/// </remarks>
public sealed partial class ChatSessionHost : IDisposable
{
    /// <summary>
    ///     <para>
    ///         迁移待确认期间的固定门禁理由：所有模型工具能力一律拒绝（含只读，无例外），
    ///         模型可见；工具保持注册，确认后由宿主解除。
    ///     </para>
    ///     <para>
    ///         The fixed gate reason while migration is pending: every model tool capability is denied
    ///         (read-only included, no exceptions), visible to the model; tools stay registered and the
    ///         host lifts the gate on confirmation.
    ///     </para>
    /// </summary>
    internal const string PermissionMigrationBlockNote =
        "permission migration pending; confirm to enable tool execution";

    /// <summary>
    ///     <para>
    ///         组合授权指纹失配的端到端提示：撤销授权并闩死会话后，发送与工具派发均以此文案阻断。
    ///     </para>
    ///     <para>
    ///         The end-to-end notice for a composition-fingerprint mismatch: after revoking grants and
    ///         latching the session, sends and tool dispatches are blocked with this text.
    ///     </para>
    /// </summary>
    internal const string CompositionInvalidatedNotice =
        "常设授权配置已变更，本次会话的授权快照已失效，请重新打开会话后继续";

    private readonly IApprovalProvider?          _approver;
    private readonly PermissionCompositionGuard? _compositionGuard;
    private readonly ConversationContext         _context;
    private readonly SecretRedactor?             _eventRedactor;
    private readonly IHostEventSink?             _events;
    private readonly ProjectInstructionSnapshot? _initialInstructions;
    private readonly ProjectInstructionLoader?   _instructionLoader;
    /// <summary>
    ///     <para>外部 MCP 工具提供者；未注入时会话没有任何外部工具。</para>
    ///     <para>The external MCP tool provider; a session without one has no external tools.</para>
    /// </summary>
    private readonly ISessionMcpToolProvider?    _mcpTools;
    private readonly PermissionEngine?           _permissions;
    private readonly Func<string, IRunRecorder>? _recorderFactory;
    private readonly ISessionStoreWriter?        _sessionWriter;
    private readonly string                      _systemPrompt;
    private readonly ToolRegistry                _tools;

    private readonly Lock                         _runLifecycleGate = new();
    private          IRunRecorder?                _activeRecorder;
    private          int                          _activeRuns;
    private          SessionModelBinding?         _binding;

    /// <summary>
    ///     <para>
    ///         组合授权失效闩：置位后发送与工具派发立即阻断，不再逐项重算指纹；仅随会话生命周期存在。
    ///     </para>
    ///     <para>
    ///         The composition-invalidation latch: once set, sends and tool dispatches are blocked
    ///         immediately without per-call recomputation; it lives only for the session's lifetime.
    ///     </para>
    /// </summary>
    private int _compositionInvalidated;

    /// <summary>
    ///     <para>当前 NeedsInspection 阻断原因；null 表示未阻断，仅用户检查确认可清除。</para>
    ///     <para>
    ///         The current NeedsInspection reason; null while unblocked, cleared only by user
    ///         inspection and acknowledgement.
    ///     </para>
    /// </summary>
    private string? _inspectionNote;

    private AgentOptions _options;

    public ChatSessionHost(string                               workspaceRoot,
                           SessionModelIdentity                 model,
                           AgentOptions                         options,
                           IChatCompletionClient                modelClient,
                           ToolRegistry                         tools,
                           string                               systemPrompt,
                           PermissionEngine?                    permissions          = null,
                           IApprovalProvider?                   approver             = null,
                           IHostEventSink?                      events               = null,
                           Func<string, IRunRecorder>?          recorderFactory      = null,
                           Func<string, ISessionStoreWriter>?   sessionWriterFactory = null,
                           ProjectInstructionLoader?            instructionLoader    = null,
                           ProjectInstructionSnapshot?          initialInstructions  = null,
                           IReadOnlyDictionary<string, string>? knownSecrets         = null,
                           string?                              credentialRoute      = null,
                           bool                                 ownsModelClient      = true,
                           ModelTimeouts?                       modelTimeouts        = null,
                           PermissionCompositionGuard?          compositionGuard     = null,
                           ISessionMcpToolProvider?             mcpTools            = null)
        : this(new ChatSession(NewId(), workspaceRoot, model), ContextFor(options), options,
               // 新会话必须携带可执行客户端；仅恢复接管允许未绑定等待显式重选目标。
               modelClient ?? throw new ArgumentNullException(nameof(modelClient)), tools,
               systemPrompt, permissions, approver, events, recorderFactory, sessionWriterFactory, null,
               instructionLoader, initialInstructions, knownSecrets, credentialRoute, ownsModelClient,
               modelTimeouts, compositionGuard, mcpTools)
    {
    }

    /// <summary>
    ///     <para>接管 <see cref="SessionResume" /> 重建的会话、上下文及已打开的写入端。</para>
    ///     <para>Takes over the session and context rebuilt by <see cref="SessionResume" /> and an open writer.</para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         写入端须已持锁并续种提交序号；构造失败时仍由调用方释放。
    ///         未确认的检查原因在启动时阻断非只读能力，仅 <see cref="AcknowledgeInspectionAsync" /> 可解除。
    ///     </para>
    ///     <para>
    ///         The writer must hold the lock and have its commit sequence seeded; the caller disposes it
    ///         if construction fails. Unacknowledged inspection reasons block non-read-only capabilities at startup,
    ///         cleared only by <see cref="AcknowledgeInspectionAsync" />.
    ///     </para>
    ///     <para>
    ///         <paramref name="credentialRoute" /> 只记录进首个种子选择；已带选择的会话（含恢复）不据此改写历史路由来源。
    ///     </para>
    ///     <para>
    ///         <paramref name="credentialRoute" /> is recorded only into the first seeded selection; sessions that
    ///         already carry selections (including restored ones) never have their historical route provenance rewritten.
    ///     </para>
    ///     <para>
    ///         <paramref name="modelClient" /> 成功构造后由宿主通过当前绑定拥有并释放；传 null 以未绑定状态接管已恢复会话，
    ///         供目标模型待显式重选时先取得历史与写入端——此时禁止发送，直到通过
    ///         <c>ChangeModelAsync</c> 应用候选绑定。构造失败时客户端仍归调用方。
    ///     </para>
    ///     <para>
    ///         On successful construction the host owns and releases <paramref name="modelClient" /> through its
    ///         current binding; passing null takes over a restored session unbound, for targets awaiting explicit
    ///         re-selection — sending stays prohibited until a candidate binding is applied through
    ///         <c>ChangeModelAsync</c>. On failure the client stays with the caller.
    ///     </para>
    ///     <para>
    ///         <paramref name="modelTimeouts" /> 是组合层构造 <paramref name="modelClient" /> 时实际采用的超时策略，
    ///         仅记录进运行时绑定供策略变化判定；null 沿用 <see cref="ModelTimeouts.Default" />，不进入持久化选择。
    ///     </para>
    ///     <para>
    ///         <paramref name="modelTimeouts" /> is the timeout policy the composition actually adopted when building
    ///         <paramref name="modelClient" />; it is recorded only on the runtime binding for policy-change
    ///         detection, and null selects <see cref="ModelTimeouts.Default" /> without entering the persisted
    ///         selection.
    ///     </para>
    ///     <para>
    ///         <paramref name="mcpTools" /> 是可选的外部 MCP 工具提供者。传入后，普通 Run 在首个模型请求前发现一次
    ///         外部工具并合并进同一个注册表；只读 worker、标题生成与 AI 审核员不经过这里，因此不注册外部工具。
    ///     </para>
    ///     <para>
    ///         <paramref name="mcpTools" /> is the optional external MCP tool provider. When supplied, an ordinary run
    ///         discovers external tools once before its first model request and merges them into the same registry;
    ///         read-only workers, title generation and AI reviewers never pass through here and therefore register none.
    ///     </para>
    /// </remarks>
    public ChatSessionHost(ChatSession                          session,
                           ConversationContext                  context,
                           AgentOptions                         options,
                           IChatCompletionClient?               modelClient,
                           ToolRegistry                         tools,
                           string                               systemPrompt,
                           PermissionEngine?                    permissions         = null,
                           IApprovalProvider?                   approver            = null,
                           IHostEventSink?                      events              = null,
                           Func<string, IRunRecorder>?          recorderFactory     = null,
                           ISessionStoreWriter?                 sessionWriter       = null,
                           string?                              needsInspection     = null,
                           ProjectInstructionLoader?            instructionLoader   = null,
                           ProjectInstructionSnapshot?          initialInstructions = null,
                           IReadOnlyDictionary<string, string>? knownSecrets        = null,
                           string?                              credentialRoute     = null,
                           bool                                 ownsModelClient     = true,
                           ModelTimeouts?                       modelTimeouts       = null,
                           PermissionCompositionGuard?          compositionGuard    = null,
                           ISessionMcpToolProvider?             mcpTools           = null)
        : this(session, context, options, modelClient, tools, systemPrompt, permissions, approver, events,
               recorderFactory, sessionWriter is null ? null : _ => sessionWriter, needsInspection,
               instructionLoader, initialInstructions, knownSecrets, credentialRoute, ownsModelClient,
               modelTimeouts, compositionGuard, mcpTools)
    {
    }

    /// <summary>
    ///     <para>校验固定模型与系统提示，建立必要的检查阻断，最后打开或接管写入端；失败即拒绝启动。</para>
    ///     <para>
    ///         Validates the fixed model and system prompt, establishes required inspection blocking,
    ///         and opens or takes over the writer last; any failure rejects startup.
    ///     </para>
    /// </summary>
    private ChatSessionHost(ChatSession                          session,
                            ConversationContext                  context,
                            AgentOptions                         options,
                            IChatCompletionClient?               modelClient,
                            ToolRegistry                         tools,
                            string                               systemPrompt,
                            PermissionEngine?                    permissions,
                            IApprovalProvider?                   approver,
                            IHostEventSink?                      events,
                            Func<string, IRunRecorder>?          recorderFactory,
                            Func<string, ISessionStoreWriter>?   sessionWriterFactory,
                            string?                              needsInspection,
                            ProjectInstructionLoader?            instructionLoader,
                            ProjectInstructionSnapshot?          initialInstructions,
                            IReadOnlyDictionary<string, string>? knownSecrets,
                            string?                              credentialRoute,
                            bool                                 ownsModelClient,
                            ModelTimeouts?                       modelTimeouts,
                            PermissionCompositionGuard?          compositionGuard,
                            ISessionMcpToolProvider?             mcpTools)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        if (credentialRoute is not null && string.IsNullOrWhiteSpace(credentialRoute))
            throw new ArgumentException("The credential route must be a non-empty string when provided.",
                                        nameof(credentialRoute));
        // 未绑定接管（modelClient 为 null）等待显式选择目标：构造时不要求启动参数匹配会话或保存选择，
        // 不得为绕过校验伪造旧模型客户端；绑定就位前禁止发送。
        if (modelClient is not null &&
            !string.Equals(options.Model, session.Model.ModelId, StringComparison.Ordinal))
            throw new
                ArgumentException($"AgentOptions.Model '{options.Model}' does not match the session model identity '{session.Model.ModelId}'.",
                                  nameof(options));

        if (context.Messages.Count > 0)
        {
            var head = context.Messages[0];
            if (head.Role != ChatRole.System || !string.Equals(head.Content, systemPrompt, StringComparison.Ordinal))
                throw new
                    ArgumentException("The restored conversation's system message differs from this host's system prompt; " +
                                      "a resumed session requires identical instructions.", nameof(context));
        }

        Session              = session;
        _options             = options;
        _tools               = tools;
        _systemPrompt        = systemPrompt;
        _permissions         = permissions;
        _compositionGuard    = compositionGuard;
        _mcpTools            = mcpTools;
        _approver            = approver;
        _events              = events;
        _recorderFactory     = recorderFactory;
        _context             = context;
        _instructionLoader   = instructionLoader;
        _initialInstructions = initialInstructions;
        _eventRedactor       = knownSecrets is null ? null : new SecretRedactor(knownSecrets);
        if (_eventRedactor is { } derivedContentRedactor)
            _context.DerivedContentCredentialGuard = derivedContentRedactor.ContainsKnownSecret;
        // 新中断会清空旧确认；保留的确认时间表示该中断已由用户检查。
        var pending = session.PendingInspectionReason ?? needsInspection;
        if (pending is not null && session.InspectionAcknowledgedUtc is null)
        {
            _inspectionNote                 = pending;
            session.PendingInspectionReason = pending;
            _permissions?.SetNonReadOnlyBlock(pending);
        }

        if (session.ModelSelection is null)
            session.RecordModelSelection(new SessionModelSelection
            {
                Revision                = 1,
                PreviousRevision        = 0,
                SelectedUtc             = DateTimeOffset.UtcNow,
                Model                   = session.Model,
                ProfileHint             = null,
                CredentialRoute         = credentialRoute,
                Context                 = options.Context,
                ReasoningEffort         = options.ReasoningEffort,
                ReasoningCapabilities   = null,
                ReasoningMappingVersion = ReasoningEffortMappings.CurrentVersion,
                ProjectionVersion       = SessionModelSelection.CurrentProjectionVersion,
                MessageBoundary         = 0
            });
        else if (modelClient is not null &&
                 (session.ModelSelection.Context         != options.Context ||
                  session.ModelSelection.ReasoningEffort != options.ReasoningEffort))
            throw new
                ArgumentException("Options must match the restored model selection; change it explicitly after restoring.",
                                  nameof(options));
        _context.BindModel(session.ModelSelection!);

        // 客户端的绑定转交在构造成功返回后才完成；写入端工厂抛出时构造未完成，
        // 客户端仍归调用方释放（构造失败的宿主实例不会被返回，也不会自行释放，不产生双重释放）。
        if (modelClient is not null)
            _binding = new SessionModelBinding(session.ModelSelection!.Model, modelClient,
                                               session.ModelSelection.Context,
                                               session.ModelSelection.ReasoningEffort,
                                               session.ModelSelection.CredentialRoute,
                                               session.ModelSelection.ProfileHint,
                                               session.ModelSelection.ReasoningCapabilities,
                                               ownsModelClient,
                                               session.ModelSelection.NetworkRouteIdentity,
                                               modelTimeouts);
        _sessionWriter = sessionWriterFactory?.Invoke(session.Id);
    }

    /// <summary>
    ///     <para>本宿主服务的会话，包含稳定身份与全部回合。</para>
    ///     <para>The session served by this host, including stable identity and all turns.</para>
    /// </summary>
    public ChatSession Session { get; }

    /// <summary>
    ///     <para>当前是否存在活动运行；同一会话最多一个。</para>
    ///     <para>Whether a run is active; at most one per session.</para>
    /// </summary>
    public bool HasActiveRun => Volatile.Read(ref _activeRuns) == 1;

    /// <summary>
    ///     <para>当前活动运行的标识；自运行创建起至收尾结束前有效，供界面可靠识别运行生命周期。</para>
    ///     <para>
    ///         The active run identifier from run creation until teardown completes, providing the UI a reliable
    ///         source of truth for run lifecycle checks.
    ///     </para>
    /// </summary>
    internal string? ActiveRunId => Volatile.Read(ref _activeControl)?.Run.Id;

    /// <summary>
    ///     <para>线程安全地判定指定运行是否已在宿主中达到终态；当前活动运行始终返回 false。</para>
    ///     <para>
    ///         Thread-safely checks whether the given run has reached a terminal result on this host; always returns
    ///         false for the currently active run.
    ///     </para>
    /// </summary>
    internal bool IsFinishedRun(string runId)
    {
        if (string.IsNullOrEmpty(runId)) return false;
        if (string.Equals(ActiveRunId, runId, StringComparison.Ordinal)) return false;
        lock (_runLifecycleGate)
        {
            var turns = Session.Turns;
            for (var index = turns.Count - 1; index >= 0; index--)
            {
                var runs = turns[index].Runs;
                for (var runIndex = runs.Count - 1; runIndex >= 0; runIndex--)
                {
                    var run = runs[runIndex];
                    if (string.Equals(run.Id, runId, StringComparison.Ordinal))
                        return run.Result is not null;
                }
            }
        }

        return false;
    }

    /// <summary>
    ///     <para>测试接缝：为本宿主的模型请求观测和等待计时注入可控时钟；生产不设置。</para>
    ///     <para>Test seam injecting a controllable clock for model-request observations and wait timers; unset in production.</para>
    /// </summary>
    internal TimeProvider? ModelRequestTimeProvider { private get; set; }

    /// <summary>
    ///     <para>是否已有可执行模型绑定；未绑定宿主在应用候选选择前禁止发送。</para>
    ///     <para>
    ///         Whether an executable model binding exists; an unbound host refuses sending until a candidate selection is
    ///         applied.
    ///     </para>
    /// </summary>
    public bool HasModelBinding => Volatile.Read(ref _binding) is not null;

    /// <summary>
    ///     <para>
    ///         当前绑定客户端实际采用的超时策略；未绑定时返回默认值。组合层据此在复用前判断
    ///         超时策略是否变化，变化时必须构造新客户端而不是复用。
    ///     </para>
    ///     <para>
    ///         The timeout policy the current binding's client actually uses; the default is returned while unbound.
    ///         The composition checks it before reuse: a changed policy requires building a new client instead of
    ///         reusing the old one.
    ///     </para>
    /// </summary>
    public ModelTimeouts EffectiveModelTimeouts =>
        Volatile.Read(ref _binding)?.EffectiveTimeouts ?? ModelTimeouts.Default;

    /// <summary>
    ///     <para>
    ///         最近一次已被替换绑定（或未采纳候选）的客户端释放失败说明；不影响已提交选择或请求行为，
    ///         释放不重试、不回滚。
    ///     </para>
    ///     <para>
    ///         The last failure reported while releasing a superseded binding's (or an unadopted candidate's) client;
    ///         committed selections and request behavior stay unaffected — release is neither retried nor rolled back.
    ///     </para>
    /// </summary>
    public string? BindingReleaseWarning { get; private set; }

    /// <summary>
    ///     <para>是否存在待用户确认的 NeedsInspection；阻断期间拒绝所有非只读能力，即使未注入权限引擎。</para>
    ///     <para>
    ///         Whether NeedsInspection awaits user acknowledgement; all non-read-only capabilities are denied
    ///         while blocked, even without an injected permission engine.
    ///     </para>
    /// </summary>
    public bool InspectionPending => _inspectionNote is not null;

    /// <summary>
    ///     <para>阻断原因与中断事实摘要；展示时使用脱敏检查输出，未阻断时为 null。</para>
    ///     <para>
    ///         The blocking reason and interruption summary; displayed through redacted inspection output,
    ///         null while unblocked.
    ///     </para>
    /// </summary>
    public string? InspectionPendingNote => _inspectionNote;

    /// <summary>
    ///     <para>
    ///         最近一次日志提交失败的说明；成功提交时清空。非空须向用户报告“本次未可靠保存”，
    ///         有效前缀仍可检查，不确定写入后的 writer 停止追加，回合终态不证明落盘成功。
    ///     </para>
    ///     <para>
    ///         The last journal-commit failure, cleared by a successful commit. A non-null value must be
    ///         reported as "not reliably saved this time"; the valid prefix remains inspectable and an uncertain
    ///         writer stops appending. A turn's terminal result does not prove persistence.
    ///     </para>
    /// </summary>
    public string? PersistenceWarning { get; private set; }

    /// <summary>
    ///     <para>实时历史展示故障；与日志保存警告分开，且不会改变工具执行确认。</para>
    ///     <para>Live-history display failures, separate from persistence warnings and execution confirmation.</para>
    /// </summary>
    public string? DisplayWarning { get; private set; }

    /// <summary>
    ///     <para>权威 JSONL 会话日志绝对路径；未注入写入端时为 null。</para>
    ///     <para>The absolute path of the authoritative JSONL session log; null without a writer.</para>
    /// </summary>
    public string? PersistencePath => _sessionWriter?.SnapshotPath;

    public void Dispose()
    {
        var previous = Interlocked.CompareExchange(ref _activeRuns, -1, 0);
        if (previous == -1) return;
        if (previous != 0)
            throw new InvalidOperationException("Wait for the active session operation before disposing.");
        try
        {
            _sessionWriter?.Dispose();
        }
        finally
        {
            // 关闭回收当前绑定持有的客户端；失败单独记录，不掩盖 writer 释放结果，也不抛出掩盖关闭流程。
            try
            {
                _binding?.Dispose();
            }
            catch (Exception ex)
            {
                Trace.TraceError("Model client disposal failed while disposing the session host: {0}", ex.Message);
            }
        }
    }

    private static ConversationContext ContextFor(AgentOptions options) =>
        new((options ?? throw new ArgumentNullException(nameof(options))).Context);

    /// <summary>
    ///     <para>提交新用户回合，执行至终态，结算中断并尝试追加会话事实。</para>
    ///     <para>
    ///         Submits a new user turn, executes to a terminal result, settles interruptions
    ///         and attempts to append session facts.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         先记录回合与运行；执行栈异常转换为失败或取消终态。取消不阻止终态保存，
    ///         保存失败记录为 <see cref="PersistenceWarning" />，不改写终态。
    ///     </para>
    ///     <para>
    ///         The turn and run are recorded first; execution-stack exceptions become failed or cancelled
    ///         terminal results. Cancellation does not prevent terminal persistence; save failures become
    ///         <see cref="PersistenceWarning" /> without rewriting the result.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <para>已有活动运行时，在创建任何回合记录前拒绝提交。</para>
    ///     <para>An active run rejects submission before any turn record is created.</para>
    /// </exception>
    public Task<SessionRun> SubmitTurnAsync(string userInput, CancellationToken cancellationToken) =>
        SubmitTurnCoreAsync(userInput, null, cancellationToken);

    internal Task<SessionRun> SubmitTurnAsync(PreparedUserImageInput input, CancellationToken cancellationToken) =>
        SubmitTurnCoreAsync(input.Input.ValidateAndGetText(), input, cancellationToken);

    internal bool SupportsImageInput => Volatile.Read(ref _binding)?.SupportsImageInput == true;

    private async Task<SessionRun> SubmitTurnCoreAsync(
        string userInput, PreparedUserImageInput? images, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userInput);
        EnsureModelOperationsAllowed();
        // 组合授权守卫（发送入口检查点）：失配即撤销授权并闩死会话，本次发送在创建任何回合记录前被阻断。
        if (CheckCompositionGuard() is { } guardNotice)
            throw new InvalidOperationException(guardNotice);
        if (Interlocked.CompareExchange(ref _activeRuns, 1, 0) != 0)
            throw new
                InvalidOperationException("This session already has an active run; a session processes one run at a time (PLAN §5). " +
                                          "Wait for the current turn to finish before submitting another one.");
        if (Volatile.Read(ref _binding) is null)
        {
            // 未绑定宿主（恢复后待重选目标）禁止发送；不伪造客户端或悄悄改用全局默认。
            Interlocked.Exchange(ref _activeRuns, 0);
            throw new
                InvalidOperationException("This session has no model binding yet; select a model (e.g. '/models use <model-id>') before sending.");
        }

        DisplayWarning = null;

        RestoreUndispatchedImageExclusions();
        var turnId = NewId();
        var run = new SessionRun(NewId(), Session.Id, turnId, modelSelection: Session.ModelSelection);
        var initialProjection = SupportsImageInput && _sessionWriter is SessionStoreWriter or IIncrementalSessionStoreWriter
            ? CreateImageProjection(_sessionWriter, run.ModelSelection!.ContinuationEpoch)
            : null;
        var assistance = Volatile.Read(ref _imageAssistance);
        FrozenVisionTarget? visionTarget = null;
        var imageAvailability = initialProjection is not null
            ? new ImageInputAvailability(ImageInputRoute.Native, "Images are read by the current model.")
            : new ImageInputAvailability(ImageInputRoute.Unavailable, "Image input requires a persistent session.");
        SessionImageInputFact? imageInput = null;
        IReadOnlyList<Guid> newOriginals = [];
        try
        {
            if (initialProjection is null && _sessionWriter is SessionStoreWriter or IIncrementalSessionStoreWriter)
                imageAvailability = ResolveImageAssistance(assistance, out visionTarget);
            if (images is not null)
            {
                if (!imageAvailability.IsAvailable)
                    throw new InvalidOperationException(imageAvailability.Message);
                if (_sessionWriter is not SessionStoreWriter and not IIncrementalSessionStoreWriter)
                    throw new InvalidOperationException("图片输入需要持久化会话。");
                EnsureImageInputIsNew(images.Input.Id);
                imageInput = new SessionImageInputFact(SessionImageInputFact.SchemaName, turnId, null,
                                                    Session.ModelSelection!.ContinuationEpoch, images.Input);
                if (initialProjection is not null)
                {
                    UserImageRequestProjection.ValidateImageBytes([images.Input]);
                    _context.ValidateImageAdmission(ChatMessage.User(userInput) with { ImageInput = imageInput },
                                                    initialProjection, _systemPrompt,
                                                    ComposeRunTools(run, null).Values.Select(tool => tool.Definition).ToArray(),
                                                    AgentLoop.BuildPermissionNotice(_permissions, RecordedApprovalMode()));
                }
                newOriginals = _sessionWriter switch
                {
                    SessionStoreWriter legacyImageWriter =>
                        await legacyImageWriter.SaveImagesAsync(images, cancellationToken).ConfigureAwait(false),
                    IIncrementalSessionStoreWriter incrementalImageWriter =>
                        await incrementalImageWriter.SaveImagesAsync(images, cancellationToken).ConfigureAwait(false),
                    _ => throw new InvalidOperationException("图片输入需要持久化会话。")
                };
            }
        }
        catch
        {
            Interlocked.Exchange(ref _activeRuns, 0);
            throw;
        }

        var turn = new SessionTurn(turnId, userInput) { ImageInput = imageInput };
        lock (_runLifecycleGate)
        {
            Session.AddTurn(turn);
            turn.AddRun(run);
        }
        using var control = CreateRunControl(run, cancellationToken);
        var exposeInspect = imageAvailability.Route == ImageInputRoute.OnDemand &&
                            (imageInput is not null || _context.InspectionInputs().Any());
        control.ImageAvailability = imageAvailability.Route == ImageInputRoute.OnDemand && !exposeInspect
            ? new ImageInputAvailability(ImageInputRoute.Unavailable,
                                         "This run did not publish inspect_media. Send the image in the next turn.")
            : imageAvailability;
        var initialMessage = ChatMessage.User(userInput) with { ImageInput = imageInput };
        if (initialProjection is not null)
            control.SetImageAdmissionFloor(_context.MinimumEncodedImageBytes(initialProjection, _systemPrompt, initialMessage));
        Volatile.Write(ref _activeControl, control);
        var events = _events is null ? null : new RunEventCorrelator(Session.Id, run.TurnId, run.Id, _events);
        RunBudget? budget = null;
        var initialCommitConfirmed = false;
        try
        {
            budget = new RunBudget(_options.Budget, control.Token);
            if (_sessionWriter is IIncrementalSessionStoreWriter writer && _approver is not null && CanDiscoverExternalTools())
                await writer.CommitBeforeMcpApprovalAsync(Session, _context, cancellationToken).ConfigureAwait(false);
            else if (_sessionWriter is not null)
                await _sessionWriter.CommitAsync(Session, _context, cancellationToken).ConfigureAwait(false);
            initialCommitConfirmed = true;
            control.Ready();
            UserTurnCommitted?.Invoke();
            // 外部 MCP 工具只在普通 Run 的首个模型请求前发现一次，并随本 Run 的循环一起释放。
            budget.Check();
            AgentResult result;
            await using (var externalTools = await DiscoverExternalToolsAsync(run, control, events, budget.Token, exposeInspect)
               .ConfigureAwait(false))
            {
                budget.Check();
                using var observation = CreateImageObservation(visionTarget, imageAvailability, run, control, budget, events,
                    externalTools is McpRunToolSet mcpTools ? mcpTools.ContainsCredential : null);
                if (exposeInspect) observation?.ProtectCredential();
                var mcpImages = imageAvailability.McpTarget is { } target && imageAvailability.IsAvailable
                    ? BindMcpImages(run, assistance!.User, target, imageAvailability.Route, externalTools as McpRunToolSet, events)
                    : null;
                if (mcpImages?.Error is { } error)
                {
                    control.ImageAvailability = new(ImageInputRoute.Unavailable, error);
                    exposeInspect = false;
                }
                var loop = ComposeRunLoop(run, externalTools, control, events, budget, imageInput, observation, exposeInspect,
                                          mcpImages);
                result = await loop.RunTurnAsync(_systemPrompt, initialMessage, budget.Token).ConfigureAwait(false);
            }
            if (!string.IsNullOrWhiteSpace(result.PersistenceWarning))
                PersistenceWarning = result.PersistenceWarning;
            FinishRun(run, result);
            return run;
        }
        catch (Exception ex) when (imageInput is not null && !initialCommitConfirmed)
        {
            lock (_runLifecycleGate) Session.RemoveUncommittedTurn(turn);
            if (_sessionWriter is SessionStoreWriter imageWriter)
            {
                if (!imageWriter.IsHealthy) PersistenceWarning = ex.Message;
                await imageWriter.RollbackNewImagesAsync(newOriginals, ex).ConfigureAwait(false);
            }
            else if (_sessionWriter is IIncrementalSessionStoreWriter incrementalImageWriter)
            {
                if (!incrementalImageWriter.IsHealthy) PersistenceWarning = ex.Message;
                await incrementalImageWriter.RollbackNewImagesAsync(newOriginals, ex).ConfigureAwait(false);
            }
            throw;
        }
        catch (Exception ex) when (budget?.DeadlineReached == true)
        {
            FinishRun(run, new AgentResult
            {
                Status         = AgentStatus.BudgetLimitReached,
                Error          = ex is OperationCanceledException or RunBudgetExceededException
                    ? "Run budget reached: wall-clock."
                    : $"Run budget reached: wall-clock. {ex.Message}",
                ToolExecutions = budget.Snapshot.ToolExecutions,
                Budget         = budget.Snapshot,
                ToolCalls      = run.ExecutionRecords
            });
            return run;
        }
        catch (OperationCanceledException) when (control.Token.IsCancellationRequested)
        {
            // 循环之外的调用方取消也须留下终态；其他取消异常交由失败分支保留原因。
            FinishRun(run, new AgentResult
            {
                Status         = AgentStatus.Cancelled,
                Error          = "Run cancelled",
                ToolExecutions = budget?.Snapshot.ToolExecutions ?? 0,
                Budget         = budget?.Snapshot,
                ToolCalls      = run.ExecutionRecords
            });
            return run;
        }
        catch (Exception ex)
        {
            FinishRun(run, new AgentResult
            {
                Status         = AgentStatus.Failed,
                Error          = ex.Message,
                ToolExecutions = budget?.Snapshot.ToolExecutions ?? 0,
                Budget         = budget?.Snapshot,
                ToolCalls      = run.ExecutionRecords
            });
            return run;
        }
        finally
        {
            budget?.Dispose();
            await control.SealAsync().ConfigureAwait(false);
            try
            {
                if (imageInput is null || initialCommitConfirmed)
                {
                    string? historySaveFailure = null;
                    try
                    {
                        // 首次模型前结束时，仍按输入顺序保留已接收的补充及其所属的首条消息。
                        var initialInput = initialCommitConfirmed && !control.InitialUserHistoryCommitted ? userInput : null;
                        if (_sessionWriter is not { IsHealthy: false })
                            await OpenAmendmentHistoryAsync(control, initialInput, CancellationToken.None, imageInput?.Input)
                               .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        historySaveFailure = ex.Message;
                    }

                    await PublishRemainingUserHistoryAsync(control, events).ConfigureAwait(false);
                    // 先回退不完整尾部再提交，避免 canonical 历史携带无法续传的工具组。
                    SettleInterruption(run);
                    if (await CommitSnapshotAsync().ConfigureAwait(false)) PersistenceWarning = historySaveFailure;
                }
            }
            finally
            {
                DisplayWarning ??= _activeRecorder?.DisplayWarning;
                // 运行终态：Turn 授权到期，Session 授权与拒绝记忆跨回合保留；到期事件在 recorder
                // 释放前落盘，审计失败不吞掉也不阻断运行收尾（警告如实展示）。
                _permissions?.ExpireTurnGrants();
                try
                {
                    if (_sessionWriter is { IsHealthy: false }) _permissions?.Grants.DrainEvents();
                    else await DrainRunGrantEventsAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    DisplayWarning = (DisplayWarning is { } warning ? warning + " " : string.Empty) +
                                     "Grant-event audit is incomplete: "                            + ex.Message;
                }

                _activeRecorder = null;
                Volatile.Write(ref _activeControl, null);
                Interlocked.Exchange(ref _activeRuns, 0);
            }

            // 在首轮/本轮回复完整收尾后再通知完成，避免自动标题与主模型请求开局并发。
            if (run.Result?.Status == AgentStatus.Completed) TurnCompleted?.Invoke();
        }
    }

    private void FinishRun(SessionRun run, AgentResult result)
    {
        lock (_runLifecycleGate) run.Finish(result);
    }

    private void EnsureImageInputIsNew(Guid inputId)
    {
        if (Session.Turns.Any(turn => turn.ImageInput?.Input.Id == inputId) ||
            Session.Amendments.Any(amendment => amendment.ImageInputId == inputId))
            throw new InvalidOperationException("这份图片输入已经保存。请查看当前会话历史。");
    }

    internal Func<UserImageAttachment, CancellationToken, Task>? BeforeImageReadForTests { get; set; }

    private void RestoreUndispatchedImageExclusions()
    {
        var excluded = new HashSet<Guid>();
        var byRun = new Dictionary<string, Guid[]>(StringComparer.Ordinal);
        var oldRejections = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in Session.Turns)
        {
            foreach (var run in turn.Runs)
            {
                if (run.Result is { Status: not AgentStatus.Completed, Budget.UndispatchedImageInputIds: { } inputs })
                    byRun[run.Id] = inputs;
                else if (run.Result is { Status: AgentStatus.Failed, Budget.ModelRequests: 0, Error: { } error } &&
                         error.StartsWith(AgentLoop.ContextWindowRejection, StringComparison.Ordinal))
                    // 较早的日志没有输入标记；仅当计数证明整轮无模型请求时采纳预算拒绝证据。
                    oldRejections.Add(run.Id);
            }

            if (turn.ImageInput is { } fact && turn.Runs.All(run => run.Result?.Status != AgentStatus.Completed) &&
                turn.Runs.Any(run => WasRejected(run.Id, fact.Input.Id)))
                excluded.Add(fact.Input.Id);
        }

        foreach (var amendment in Session.Amendments)
            if (amendment.ImageInputId is { } id && WasRejected(amendment.RunId, id))
                excluded.Add(id);

        _context.UndispatchedImageInputIds = excluded;

        bool WasRejected(string runId, Guid inputId) =>
            oldRejections.Contains(runId) || (byRun.TryGetValue(runId, out var inputs) && inputs.Contains(inputId));
    }

    /// <summary>
    ///     <para>历史仅重放已完成运行的原图；失败或未结算运行保留本地事实和模型文字占位。</para>
    ///     <para>Replays originals only from completed historical runs; failed or interrupted runs retain local facts and text placeholders.</para>
    /// </summary>
    private UserImageRequestProjection CreateImageProjection(ISessionStoreWriter writer, long epoch, SessionRun? activeRun = null)
    {
        var excluded = new HashSet<Guid>();
        var incompleteRuns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in Session.Turns)
        {
            foreach (var run in turn.Runs)
                if (run.Id != activeRun?.Id && run.Result?.Status != AgentStatus.Completed) incompleteRuns.Add(run.Id);

            if (turn.Id != activeRun?.TurnId && turn.ImageInput is { } fact &&
                turn.Runs.All(run => run.Result?.Status != AgentStatus.Completed))
                excluded.Add(fact.Input.Id);
        }

        foreach (var amendment in Session.Amendments)
            if (amendment.ImageInputId is { } inputId && incompleteRuns.Contains(amendment.RunId)) excluded.Add(inputId);

        return new UserImageRequestProjection(epoch, ReadOriginalAsync, excluded);

        async Task<byte[]> ReadOriginalAsync(UserImageAttachment image, CancellationToken cancellationToken)
        {
            if (BeforeImageReadForTests is { } beforeRead)
                await beforeRead(image, cancellationToken).ConfigureAwait(false);
            return writer switch
            {
                SessionStoreWriter legacyWriter => await legacyWriter.ReadImageAsync(image, cancellationToken).ConfigureAwait(false),
                IIncrementalSessionStoreWriter incWriter => await incWriter.ReadImageAsync(image, cancellationToken).ConfigureAwait(false),
                _ => throw new InvalidOperationException("Image input requires a persistent session.")
            };
        }
    }

    /// <summary>
    ///     <para>在用户完成检查并确认后解除非只读阻断，立即保存确认时间；未阻断时不操作。</para>
    ///     <para>
    ///         Clears non-read-only blocking after user inspection and acknowledgement, immediately saving
    ///         the acknowledgement time; a no-op while unblocked.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         确认可靠保存后才解除阻断，恢复时不重复阻断；保存失败保留内存阻断并报告失败。
    ///         取消在确认前检查，确认保存不受后续取消影响。
    ///     </para>
    ///     <para>
    ///         Unblocks only after the acknowledgement is reliably saved, preventing repeated blocking on resume.
    ///         A failed save retains the in-memory block and reports failure. Cancellation is checked before
    ///         acknowledgement and does not interrupt its persistence afterward.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     <para>活动运行期间不能确认检查。</para>
    ///     <para>Inspection cannot be acknowledged while a run is active.</para>
    /// </exception>
    public async Task AcknowledgeInspectionAsync(CancellationToken cancellationToken)
    {
        if (!InspectionPending) return;

        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.CompareExchange(ref _activeRuns, 1, 0) != 0)
            throw new InvalidOperationException("Inspection cannot be acknowledged while a run is active.");

        try
        {
            var acknowledgedUtc = DateTimeOffset.UtcNow;
            if (_sessionWriter is SessionStoreWriter legacyWriter)
            {
                if (!legacyWriter.IsHealthy)
                {
                    PersistenceWarning = legacyWriter.WriteFailure ??
                                         "The session journal is poisoned after an earlier write failure.";
                    throw new InvalidOperationException(
                        "Inspection acknowledgement was not reliably saved; non-read-only actions remain blocked.");
                }

                try
                {
                    await legacyWriter.CommitSessionStateWithPendingOverrideAsync(
                        Session, _context, pendingInspectionReason : null,
                        pendingInspectionAcknowledgedUtc : acknowledgedUtc, CancellationToken.None).ConfigureAwait(false);
                    PersistenceWarning = null;
                }
                catch (Exception ex)
                {
                    PersistenceWarning = ex.Message;
                    throw new InvalidOperationException(
                        "Inspection acknowledgement was not reliably saved; non-read-only actions remain blocked.", ex);
                }

                Session.InspectionAcknowledgedUtc = acknowledgedUtc;
                Session.PendingInspectionReason   = null;
            }
            else if (_sessionWriter is IIncrementalSessionStoreWriter incrementalWriter)
            {
                if (!incrementalWriter.IsHealthy)
                {
                    PersistenceWarning = incrementalWriter.WriteFailure ??
                                         "The isolated session store is poisoned after an earlier write failure.";
                    throw new InvalidOperationException(
                        "Inspection acknowledgement was not reliably saved; non-read-only actions remain blocked.");
                }

                try
                {
                    await incrementalWriter.CommitInspectionAcknowledgementAsync(
                        Session, acknowledgedUtc, CancellationToken.None).ConfigureAwait(false);
                    PersistenceWarning = null;
                }
                catch (SessionContentStoreException ex) when (
                    ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
                {
                    // 检查确认已落盘后才观察到取消：先同步已确认投影与阻断状态，再抛出取消异常。
                    PersistenceWarning                = null;
                    Session.InspectionAcknowledgedUtc = acknowledgedUtc;
                    Session.PendingInspectionReason   = null;
                    _inspectionNote                   = null;
                    _permissions?.SetNonReadOnlyBlock(null);
                    throw new OperationCanceledException(ex.Message, ex, cancellationToken);
                }
                catch (Exception ex)
                {
                    PersistenceWarning = ex.Message;
                    throw new InvalidOperationException(
                        "Inspection acknowledgement was not reliably saved; non-read-only actions remain blocked.", ex);
                }

                Session.InspectionAcknowledgedUtc = acknowledgedUtc;
                Session.PendingInspectionReason   = null;
            }
            else
            {
                var previousAcknowledgement = Session.InspectionAcknowledgedUtc;
                var previousReason          = Session.PendingInspectionReason;
                Session.InspectionAcknowledgedUtc = acknowledgedUtc;
                Session.PendingInspectionReason   = null;
                if (!await CommitSnapshotAsync().ConfigureAwait(false))
                {
                    Session.InspectionAcknowledgedUtc = previousAcknowledgement;
                    Session.PendingInspectionReason   = previousReason;
                    throw new
                        InvalidOperationException("Inspection acknowledgement was not reliably saved; non-read-only actions remain blocked.");
                }
            }

            _inspectionNote = null;
            _permissions?.SetNonReadOnlyBlock(null);
        }
        finally
        {
            Interlocked.Exchange(ref _activeRuns, 0);
        }
    }

    private async Task CheckpointExecutionAsync(
        SessionRun run, ToolExecutionDelta delta, CancellationToken cancellationToken)
    {
        if (_sessionWriter is null) return;

        var pendingReason = $"run '{run.Id}' may have started side-effect tools whose results " +
                            "were not reliably saved; inspect the workspace before continuing.";
        if (_sessionWriter is IIncrementalSessionStoreWriter incrementalWriter)
        {
            // 事务 A：原子提交副作用执行意图与已验证完整协议边界；确认后才推进内存投影。
            var boundary = ChatHistoryInvariants.LastCompleteBoundary(_context.Messages);
            if (boundary < 0)
                throw new InvalidOperationException(
                    "Execution intent was not reliably saved; the tool was not started. " +
                    "The conversation tail is not at a valid protocol boundary.");
            try
            {
                await incrementalWriter.CommitExecutionIntentDeltaAsync(
                    Session, run, delta, boundary, pendingReason, cancellationToken).ConfigureAwait(false);
                run.ApplyConfirmedExecutionDeltas(delta.RoundRecords, delta.RoundStartOrder);
                PersistenceWarning = null;
            }
            catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledBeforeExecution)
            {
                throw new OperationCanceledException(ex.Message, ex, cancellationToken);
            }
            catch (SessionContentStoreException ex) when (ex.Category == SessionContentErrorCategory.CancelledAfterCommit)
            {
                // TxA 已落盘但随后观察到取消：推进已确认投影并抛出取消异常，由主循环在派发前以 TxB 收敛为 KnownNotStarted。
                run.ApplyConfirmedExecutionDeltas(delta.RoundRecords, delta.RoundStartOrder);
                throw new OperationCanceledException(ex.Message, ex, cancellationToken);
            }
            catch (Exception ex)
            {
                PersistenceWarning = ex.Message;
                throw new InvalidOperationException(
                    "Execution intent was not reliably saved; the tool was not started. " + ex.Message, ex);
            }

            return;
        }

        // 旧 JSONL 与自定义写入端路径：通过只读叠加视图或隔离待写投影提交，await 期间不修改活动 SessionRun 或 Session；
        // 仅在提交确认返回后才将本轮增量按声明顺序应用到活动 SessionRun。
        var safeContext    = CompleteContextSnapshot();
        var pendingOverlay = run.CreatePendingExecutionOverlay(delta.RoundRecords, delta.RoundStartOrder);
        try
        {
            if (_sessionWriter is SessionStoreWriter legacyWriter)
            {
                await legacyWriter.CommitExecutionIntentWithPendingStateAsync(
                    Session, safeContext, run, pendingOverlay, pendingReason,
                    pendingInspectionAcknowledgedUtc : null, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var pendingSession = BuildPendingIntentSessionProjection(Session, run, pendingOverlay, pendingReason);
                await _sessionWriter.CommitExecutionIntentAsync(pendingSession, safeContext, cancellationToken)
                                    .ConfigureAwait(false);
            }

            run.ApplyConfirmedExecutionDeltas(delta.RoundRecords, delta.RoundStartOrder);
            PersistenceWarning = null;
        }
        catch (Exception ex)
        {
            PersistenceWarning = ex.Message;
            throw new InvalidOperationException("Execution intent was not reliably saved; the tool was not started. " +
                                                ex.Message, ex);
        }
    }

    private static ChatSession BuildPendingIntentSessionProjection(
        ChatSession                        source,
        SessionRun                         activeRun,
        SessionRun.PendingExecutionOverlay pendingOverlay,
        string                             pendingInspectionReason)
    {
        var projected = new ChatSession(source.Id, source.WorkspaceRoot, source.InitialModel,
                                        source.CreatedUtc, source.ProjectId, source.ProjectAssignmentState)
        {
            Title                      = source.Title,
            PermissionSelection        = source.PermissionSelection,
            PermissionSelectionV2      = source.PermissionSelectionV2,
            PermissionMigration        = source.PermissionMigration,
            PermissionMigrationPending = source.PermissionMigrationPending,
            PendingInspectionReason    = pendingInspectionReason,
            InspectionAcknowledgedUtc  = null
        };
        foreach (var selection in source.ModelSelections)
            projected.RecordModelSelection(selection);

        foreach (var turn in source.Turns)
        {
            if (!string.Equals(turn.Id, activeRun.TurnId, StringComparison.Ordinal))
            {
                projected.AddTurn(turn);
                continue;
            }

            var projectedTurn = new SessionTurn(turn.Id, turn.UserInput, turn.CreatedUtc)
            {
                ImageInput = turn.ImageInput
            };
            foreach (var candidateRun in turn.Runs)
            {
                if (!ReferenceEquals(candidateRun, activeRun))
                {
                    projectedTurn.AddRun(candidateRun);
                    continue;
                }

                var projectedRun = new SessionRun(candidateRun.Id, candidateRun.SessionId, candidateRun.TurnId,
                                                  candidateRun.StartedUtc, candidateRun.ModelSelection);
                projectedRun.RecordExecutionIntent(pendingOverlay.Enumerate().ToArray());
                projectedTurn.AddRun(projectedRun);
            }

            projected.AddTurn(projectedTurn);
        }

        return projected;
    }

    /// <summary>
    ///     <para>结算终态后的中断：整体回退不完整尾部工具组，未知副作用触发 NeedsInspection 并清空旧确认。</para>
    ///     <para>
    ///         Settles interruptions after a terminal result: rewinds an incomplete trailing tool group whole,
    ///         and unknown side effects trigger NeedsInspection and clear earlier acknowledgement.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         在日志提交前仅修改内存，保留执行记录，不拆分工具原子组或补造结果。
    ///         无法判定时阻断副作用，不抛出异常掩盖终态或阻止保存。
    ///     </para>
    ///     <para>
    ///         Changes memory only before journal commit, retaining execution records without splitting
    ///         atomic tool groups or fabricating results. Unclassifiable interruptions block side effects;
    ///         no exception escapes to mask the terminal result or prevent saving.
    ///     </para>
    /// </remarks>
    private void SettleInterruption(SessionRun run)
    {
        try
        {
            var boundary = ChatHistoryInvariants.LastCompleteBoundary(_context.Messages);
            if (boundary < 0)
            {
                // 历史中段损坏不能靠尾部回退修复，保守阻断副作用。
                LatchNeedsInspection("the conversation tail could not be settled to a complete protocol boundary; " +
                                     "side effects stay blocked pending inspection.");
                return;
            }

            var incompleteTail = boundary < _context.Messages.Count;
            if (incompleteTail) _context.TruncateToMessageCount(boundary);
            var status = run.Result?.Status.ToString().ToLowerInvariant() ?? "unfinished";
            var unknown = run.Result?.ToolCalls?
                              .Where(record => record.State == ToolCallExecutionState.UnknownResult && record.SideEffects)
                              .ToArray();
            if (unknown is { Length: > 0 })
                // 外部 MCP 调用的副作用落在 server 一侧：提示同时指向对应外部服务，而不只是本地工作区。
                LatchNeedsInspection($"run '{run.Id}' ({status}) left side-effect tools with unknown results: " +
                                     string.Join("; ", unknown.Select(record => $"{record.ToolName} ({record.Summary})")) +
                                     ". The workspace may carry their effects; inspect it before allowing more side effects." +
                                     (unknown.Any(record => record.Capability == ToolCapabilities.McpCall)
                                         ? " MCP calls run on the external server named in each summary; check that service as well."
                                         : string.Empty));
            else if (_context.ImageObservations.Any(observation => observation.RunId == run.Id &&
                         observation.ToolCallId is null && observation.Status == ImageObservationStatus.Unknown))
                LatchNeedsInspection(RunImageObservation.UnknownPreReadReason);
            else if (incompleteTail && run.Result?.ToolCalls is not { Count: > 0 })
                // 缺少执行记录，无法证明副作用未发生。
                LatchNeedsInspection($"run '{run.Id}' ({status}) ended mid tool execution without execution records; " +
                                     "its side effects cannot be proven absent.");
        }
        catch (Exception)
        {
            LatchNeedsInspection("interruption settlement could not classify the run's tail; side effects stay " +
                                 "blocked pending inspection.");
        }
    }

    /// <summary>
    ///     <para>建立 NeedsInspection 并使旧确认失效；新中断须重新由用户检查确认。</para>
    ///     <para>
    ///         Latches NeedsInspection and invalidates earlier acknowledgement;
    ///         a new interruption requires renewed user inspection and acknowledgement.
    ///     </para>
    /// </summary>
    private void LatchNeedsInspection(string reason)
    {
        _inspectionNote                   = reason;
        Session.PendingInspectionReason   = reason;
        Session.InspectionAcknowledgedUtc = null;
        _permissions?.SetNonReadOnlyBlock(reason);
    }

    /// <summary>
    ///     <para>追加当前会话增量；失败转换为 <see cref="PersistenceWarning" />，不掩盖执行终态。</para>
    ///     <para>
    ///         Appends current session increments; failures become <see cref="PersistenceWarning" /> without
    ///         masking the execution outcome.
    ///     </para>
    /// </summary>
    private async Task<bool> CommitSnapshotAsync()
    {
        if (_sessionWriter is null) return true;

        if (!_sessionWriter.IsHealthy)
        {
            PersistenceWarning = _sessionWriter.WriteFailure ??
                                 "The session journal is poisoned after an earlier write failure.";
            return false;
        }

        try
        {
            await _sessionWriter.CommitAsync(Session, _context, CancellationToken.None).ConfigureAwait(false);
            PersistenceWarning = null;
            return true;
        }
        catch (Exception ex)
        {
            PersistenceWarning = ex.Message;
            return false;
        }
    }

    /// <summary>
    ///     <para>组合独立循环、共享上下文与身份关联事件；待检查时保证非只读阻断生效。</para>
    ///     <para>
    ///         Composes a fresh loop, shared context and identity-correlated events;
    ///         ensures non-read-only blocking while inspection is pending.
    ///     </para>
    /// </summary>
    private AgentLoop ComposeRunLoop(SessionRun run, ISessionMcpToolSet? externalToolSet,
                                    SessionRunControl control, RunEventCorrelator? events, RunBudget budget,
                                    SessionImageInputFact? imageInput, RunImageObservation? observation, bool exposeInspect,
                                    RunMcpImageObservation? mcpImages)
    {
        var recorder = _recorderFactory?.Invoke(run.Id) ??
                       _sessionWriter?.CreateRunRecorder(Session.Id, run.TurnId, run.Id,
                                                         token => _sessionWriter.CommitAsync(Session, _context, token),
                                                         PublishHistoryItemAsync);
        _activeRecorder = recorder;
        if (recorder is SessionLogRunRecorder logRecorder) logRecorder.InitialImageInput = imageInput?.Input;
        if (recorder is SessionContentRunRecorder contentRecorder)
            contentRecorder.AttachRuntimeContext(Session, _context, imageInput?.Input);
        var permissions = _permissions;
        if (RecordedApprovalMode() is { } mode)
        {
            permissions ??= new PermissionEngine(Session.WorkspaceRoot);
            permissions.SetApprovalMode(mode);
        }

        if (InspectionPending)
        {
            // 检查阻断优先于迁移阻断：两者共用引擎的非只读阻断槽位。
            permissions ??= new PermissionEngine(Session.WorkspaceRoot);
            permissions.SetNonReadOnlyBlock(_inspectionNote);
        }

        var instructions = _instructionLoader is null
            ? null
            : new ProjectInstructionBoundary(this, run, _instructionLoader);

        var inspect = exposeInspect ? mcpImages?.Tool ?? new InspectMediaTool(observation!) : null;
        var tools = ComposeRunTools(run, externalToolSet?.Tools, inspect);
        control.ModelTools = tools.Values.Select(tool => tool.Definition).ToArray();

        // 历史回放即使没有工具目录，也需要当前 Run 和宿主已登记的凭据检查。
        Func<JsonElement, bool>? containsMcpReplayCredential = externalToolSet switch
        {
            McpRunToolSet mcpRun => mcpRun.ContainsArgumentCredential,
            _ when _eventRedactor is { } redactor =>
                arguments => McpCredentialFilter.ContainsDecodedText(arguments, redactor.ContainsKnownSecret),
            _ => null
        };

        return new AgentLoop(_binding!.Client, tools, _options, permissions, _approver, recorder, events, _context,
                             executionCheckpoint : null,
                             instructions, control, CheckCompositionGuard,
                             incrementalExecutionCheckpoint : _sessionWriter is null
                                 ? null
                                 : (delta, token) => CheckpointExecutionAsync(run, delta, token))
        {
            SharedRunBudget            = budget,
            McpReplaySession           = Session,
            ImageObservation           = observation,
            McpImages                  = mcpImages,
            PublishImageInspection     = exposeInspect,
            ContainsImageReplayCredential = externalToolSet is McpRunToolSet credentialTools
                ? credentialTools.ContainsCredential : _eventRedactor is { } knownSecrets ? knownSecrets.ContainsKnownSecret : null,
            ImageProjection = SupportsImageInput && _sessionWriter is SessionStoreWriter or IIncrementalSessionStoreWriter
                ? CreateImageProjection(_sessionWriter, run.ModelSelection!.ContinuationEpoch, run)
                : null,
#if DEBUG
            DiagnosticRunId            = run.Id,
#endif
            ContainsMcpReplayCredential = containsMcpReplayCredential,
            TimeProvider                = ModelRequestTimeProvider ?? TimeProvider.System,
            OnToolDeltaConfirmed        = delta => run.ApplyConfirmedExecutionDelta(delta.PrimaryRecord, delta.PrimaryOrder)
        };

        async ValueTask PublishHistoryItemAsync(SessionHistoryItem item, CancellationToken token)
        {
            if (item.Kind != SessionHistoryKind.User)
            {
                if (events is not null) await events.PublishHistoryItemAsync(item, token).ConfigureAwait(false);
                return;
            }

            control.InitialUserHistoryCommitted = true;
            try
            {
                if (events is not null) await events.PublishHistoryItemAsync(item, token).ConfigureAwait(false);
            }
            finally
            {
                await OpenAmendmentHistoryAsync(control, null, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    ///     <para>
    ///         在首个模型请求前发现本 Run 的外部 MCP 工具。未注入提供者、未注入权限引擎、工作区只读或未信任，
    ///         或会话处于副作用阻断（待检查、权限迁移待确认）时不调用提供者，直接跳过发现与注册。
    ///     </para>
    ///     <para>
    ///         Discovers this run's external MCP tools before the first model request. Without a provider, without an
    ///         injected permission engine, with a read-only or untrusted workspace, or while the session blocks side
    ///         effects (inspection pending, permission migration pending), the provider is not called and discovery and
    ///         registration are skipped.
    ///     </para>
    /// </summary>
    /// <returns>
    ///     <para>本 Run 的外部工具集合；跳过时为 <see langword="null" />。</para>
    ///     <para>This run's external tool set, or <see langword="null" /> when skipped.</para>
    /// </returns>
    private async Task<ISessionMcpToolSet?> DiscoverExternalToolsAsync(
        SessionRun run, SessionRunControl control, RunEventCorrelator? events, CancellationToken cancellationToken,
        bool exposeInspect)
    {
        // 外部调用一律非只读且必须经权限引擎派发：引擎缺失或硬拒绝非只读能力时不注册任何外部工具。
        if (!CanDiscoverExternalTools()) return null;

        var reserved = new List<string>(_tools.Keys);
        if (exposeInspect) reserved.Add(InspectMediaTool.Name);
        if (_options.EnableWorkItems) reserved.Add(SessionWorkItemTool.ToolName);
        return await _mcpTools!.CreateAsync(new SessionMcpToolRequest
        {
            SessionId               = Session.Id,
            RunId                   = run.Id,
            WorkspaceRoot           = Session.WorkspaceRoot,
            ReservedToolNames       = reserved,
            ToolTimeout             = TimeSpan.FromSeconds(_options.DefaultToolTimeoutSeconds ?? 0),
            ContainsKnownCredential = _eventRedactor is null ? null : _eventRedactor.ContainsKnownSecret,
            EnsureMcpStdioSandboxReadyAsync = EnsureMcpStdioSandboxReadyAsync is null ? null :
                token => CheckMcpStdioLaunchReadinessAsync(control, events, token),
            ApproveStdioStartAsync = _approver is null ? null :
                (request, token) => PromptMcpStdioLaunchAsync(request, control, events, token),
            StdioStartInvalidationToken = control.AmendmentToken,
            StdioStartControl = (() => control.PauseRevision, control.CommitStdioStart)
        }, cancellationToken).ConfigureAwait(false);
    }

    private bool CanDiscoverExternalTools() =>
        _mcpTools is not null && _permissions is { DeniesNonReadOnlyCapabilities: false } &&
        !InspectionPending && !Session.PermissionMigrationPending;

    private SessionApprovalMode? RecordedApprovalMode()
    {
        if (Session.PermissionMigrationPending) return SessionApprovalMode.HumanApproval;
        if (Session.PermissionSelectionV2 is { } selection) return selection.ApprovalMode;
        return Session.PermissionSelection is { } legacy
            ? LegacyPermissionSelectionMapper.FromLegacyName(legacy.Mode) ?? SessionApprovalMode.HumanApproval
            : null;
    }

    private ToolRegistry ComposeRunTools(SessionRun run, IReadOnlyList<ITool>? externalTools, ITool? inspect = null)
    {
        var tools = _tools;
        if (externalTools is not null || _options.EnableWorkItems || inspect is not null)
        {
            var values = new List<ITool>(ComposeTools(externalTools, inspect is not null));
            if (inspect is not null) values.Add(inspect);
            if (_options.EnableWorkItems)
                values.Add(new SessionWorkItemTool(() => Session.WorkItems, WorkEvidenceCandidates,
                                                   (id, title, status, evidence, token) =>
                                                       UpdateWorkItemAsync(run, id, title, status, evidence, token)));
            tools = new ToolRegistry(values);
        }

        // 迁移待确认时保留工具声明，直到用户确认前均在准备期阻止执行。
        return Session.PermissionMigrationPending
            ? new ToolRegistry(tools.Values.Select(tool => new MigrationPendingToolGate(tool)))
            : tools;
    }

    /// <summary>
    ///     <para>
    ///         合并内置工具与本 Run 的外部工具：内置工具原样保留并占住名称，外部工具撞名（序数相同或仅大小写不同）
    ///         即丢弃，发现结果因此不可能挤掉或替换内置工具。
    ///     </para>
    ///     <para>
    ///         Merges built-in tools with this run's external tools: built-in tools stay verbatim and own their names, and
    ///         an external tool whose name collides (equal ordinally or differing only by case) is dropped, so a discovery
    ///         result can never displace or replace a built-in tool.
    ///     </para>
    /// </summary>
    private IEnumerable<ITool> ComposeTools(IReadOnlyList<ITool>? externalTools, bool hasImageObservationTool)
    {
        foreach (var tool in _tools.Values) yield return tool;

        if (externalTools is null) yield break;

        var names = new HashSet<string>(_tools.Keys, StringComparer.OrdinalIgnoreCase);
        if (hasImageObservationTool) names.Add(InspectMediaTool.Name);
        if (_options.EnableWorkItems) names.Add(SessionWorkItemTool.ToolName);
        foreach (var tool in externalTools)
        {
            if (string.IsNullOrWhiteSpace(tool.Definition.Name) || !names.Add(tool.Definition.Name)) continue;
            yield return tool;
        }
    }

    private IReadOnlyList<ProjectInstructionRecord> RetainedInstructionRecords(int boundary)
    {
        var retained = new List<ProjectInstructionRecord>();
        foreach (var record in _context.ProjectInstructionRecords)
        {
            if (record.CanonicalMessageIndex is { } index && index >= boundary) break;
            retained.Add(record);
        }

        return retained;
    }

    private static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>
    ///     <para>
    ///         迁移待确认门禁的工具门：注册与定义保持原样（模型视图不变），但任何调用都在准备期以
    ///         固定理由拒绝，绝不进入执行；确认迁移后宿主不再包装，工具按原样组合。
    ///     </para>
    ///     <para>
    ///         The tool gate of the pending-migration state: registration and definitions stay verbatim
    ///         (the model view is unchanged) while every invocation is rejected at preparation with the fixed
    ///         reason and never executes; after confirmation the host composes the unwrapped tools.
    ///     </para>
    /// </summary>
    private sealed class MigrationPendingToolGate(ITool inner) : ITool
    {
        public ToolDefinition Definition => inner.Definition;

        public ToolPreparation Prepare(ChatToolCall call) => throw
            // 准备期即拒绝：不进入授权与执行，拒绝理由对模型可见（D9 严格口径，无只读例外）。
            new InvalidDataException(PermissionMigrationBlockNote);

        public Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken) =>
            throw new InvalidOperationException(PermissionMigrationBlockNote);
    }

    /// <summary>
    ///     <para>
    ///         把宿主的项目指令加载、可靠提交、权限失效和元数据事件适配为 Agent Loop 的窄边界。
    ///     </para>
    ///     <para>
    ///         Adapts the host's instruction loading, reliable commits, permission invalidation and metadata
    ///         events to the narrow boundary consumed by the Agent Loop.
    ///     </para>
    /// </summary>
    private sealed class ProjectInstructionBoundary(
        ChatSessionHost          host,
        SessionRun               run,
        ProjectInstructionLoader loader) : IAgentInstructionBoundary
    {
        private ProjectInstructionRecord?   _pendingRecord;
        private ProjectInstructionSnapshot? _toolRoundSnapshot;

        public async Task PrepareUserContextAsync(CancellationToken cancellationToken)
        {
            // 后续回合必须从当前有效快照继续；initial 只用于尚未纳入宿主管理的新会话。
            var previous = host._context.ProjectInstructions ?? host._initialInstructions;
            var snapshot = await LoadTrackedSnapshotAsync("turn-start", previous, cancellationToken)
               .ConfigureAwait(false);
            StageIfChanged(snapshot);
        }

        public async Task<ProjectInstructionsChanged?> ConfirmInitialCommitAsync(CancellationToken cancellationToken)
        {
            if (_pendingRecord is null) return null;

            // Recorder.Start 已提交初始批次；这里再走同一 writer，缺省增量时为空操作，
            // 但可覆盖自定义 recorder 未完成初始提交的低层用法。
            return await CommitPendingAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<ProjectInstructionsChanged?> RefreshBeforeModelRequestAsync(
            CancellationToken cancellationToken)
        {
            // 工具轮发现的无规则目录只改变探测集合；在同一运行内保留该候选，完整边界后再可靠提交。
            var previous = _toolRoundSnapshot ?? host._context.ProjectInstructions;
            var snapshot = await LoadTrackedSnapshotAsync("before-model", previous, cancellationToken)
               .ConfigureAwait(false);
            _toolRoundSnapshot = snapshot;

            var current = host._context.ProjectInstructions;
            if (SnapshotUnchanged(current, snapshot)) return null;

            StageIfChanged(snapshot);
            return await CommitPendingAsync(cancellationToken).ConfigureAwait(false);
        }

        public async Task<InstructionBoundaryCheck> CheckToolRoundAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            try
            {
                var result = await LoadForScopesAsync("tool-preflight", preparations, cancellationToken)
                   .ConfigureAwait(false);
                return CheckSnapshot(result);
            }
            catch (InstructionScopeLimitException ex)
            {
                await LogFailureAsync("tool-preflight", "scope-too-broad", ex, preparations).ConfigureAwait(false);
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.ScopeTooBroad, ex.Message, null, null);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                await LogFailureAsync("tool-preflight", "failed", ex, preparations).ConfigureAwait(false);
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Failed, ex.Message, null, null);
            }
        }

        public async Task<InstructionBoundaryCheck> RecheckBeforeDispatchAsync(
            IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            try
            {
                var result = await LoadForScopesAsync("before-dispatch", preparations, cancellationToken)
                   .ConfigureAwait(false);
                return CheckSnapshot(result);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                await LogFailureAsync("before-dispatch", "failed", ex, preparations).ConfigureAwait(false);
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Failed, ex.Message, null, null);
            }
        }

        public async Task<ProjectInstructionsChanged?> ApplyToolRoundUpdateAsync(
            IReadOnlyList<ToolCallRecord> records, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(records);
            if (_toolRoundSnapshot is not { } snapshot)
                throw
                    new InvalidOperationException("No project instruction update was discovered for this tool round.");

            StageIfChanged(snapshot);
            return await CommitPendingAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        ///     <para>把循环决定与宿主身份及候选版本关联，不把诊断当作生效或工具执行事实。</para>
        ///     <para>
        ///         Correlates loop decisions with host identities and candidate revisions, never treating diagnostics as
        ///         activation or execution facts.
        ///     </para>
        /// </summary>
        public Task RecordDecisionAsync(string phase, string decision, int? deferrals, int steps, int toolExecutions)
        {
            var level = decision switch
            {
                "stop-deferral-limit" or "stop-discovery-limit" or "stop-load-failure" or nameof(AgentStatus.Failed) =>
                    ProjectInstructionLogLevel.Error,
                "narrow-scope" or nameof(AgentStatus.StepLimitReached) or nameof(AgentStatus.BudgetLimitReached) =>
                    ProjectInstructionLogLevel.Warning,
                "retry"                        => ProjectInstructionLogLevel.Information,
                _ when phase == "run-finished" => ProjectInstructionLogLevel.Information,
                _                              => ProjectInstructionLogLevel.Debug
            };
#if !DEBUG
            if (level == ProjectInstructionLogLevel.Debug) return Task.CompletedTask;
#endif
            return ProjectInstructionDiagnosticLog.EventAsync($"event=decision|{DiagnosticIdentity()}|phase={phase}" +
                                                              $"|decision={decision}|deferrals={deferrals}|steps={steps}" +
                                                              $"|tool_executions={toolExecutions}" +
                                                              $"|active_revision={host._context.ProjectInstructions?.Revision}" +
                                                              $"|candidate_revision={_toolRoundSnapshot?.Revision}",
                                                              host._eventRedactor, level);
        }

        private async Task<InstructionLoadResult> LoadForScopesAsync(
            string phase, IReadOnlyList<ToolPreparation> preparations, CancellationToken cancellationToken)
        {
            var scopes = preparations.SelectMany(preparation => preparation.InstructionScopes)
                                     .Where(scope => !host.HasPermissionAuthority ||
                                                     Workspace.IsInside(host.Session.WorkspaceRoot, scope.Path))
                                     .Distinct()
                                     .ToArray();
            var previous = _toolRoundSnapshot ?? host._context.ProjectInstructions;
            var result = await loader.LoadForToolScopeAsync(previous, scopes, cancellationToken)
                                     .ConfigureAwait(false);
            await LogSnapshotAsync(phase, host._context.ProjectInstructions, result.Snapshot, preparations)
               .ConfigureAwait(false);
            _toolRoundSnapshot = result.Snapshot;
            return result;
        }

        private async Task<ProjectInstructionSnapshot> LoadTrackedSnapshotAsync(
            string phase, ProjectInstructionSnapshot? previous, CancellationToken cancellationToken)
        {
            try
            {
                var snapshot = await loader.LoadAsync(previous, [], cancellationToken).ConfigureAwait(false);
                await LogSnapshotAsync(phase, host._context.ProjectInstructions ?? previous, snapshot, [])
                   .ConfigureAwait(false);
                return snapshot;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException
                                                                       or UnauthorizedAccessException)
            {
                await LogFailureAsync(phase, "failed", exception, []).ConfigureAwait(false);
                throw;
            }
        }

        private string DiagnosticIdentity() =>
            $"session={host.Session.Id}|turn={run.TurnId}|run={run.Id}";

        private string DescribeScopes(IReadOnlyList<ToolPreparation> preparations) =>
            string.Join(";", preparations.SelectMany(preparation => preparation.InstructionScopes.Select(scope =>
                                                                  $"{preparation.CallId}@{preparation.ToolName}:{scope.Kind}:{(Path.IsPathRooted(scope.Path) ? Path.GetRelativePath(host.Session.WorkspaceRoot, scope.Path) : scope.Path)}")));

        /// <summary>
        ///     <para>仅在 Debug 保留范围和来源状态差异；不推断省略来源的磁盘正文。</para>
        ///     <para>
        ///         Records scope and source-state differences only in Debug, without inferring omitted source contents.
        ///     </para>
        /// </summary>
        private Task LogSnapshotAsync(string                     phase,    ProjectInstructionSnapshot?    previous,
                                      ProjectInstructionSnapshot snapshot, IReadOnlyList<ToolPreparation> preparations)
        {
#if DEBUG
            if (!ProjectInstructionDiagnosticLog.IsEnabled) return Task.CompletedTask;
            var oldSources = previous?.Documents.ToDictionary(document => document.SourcePath,
                                                              OperatingSystem.IsWindows()
                                                                  ? StringComparer.OrdinalIgnoreCase
                                                                  : StringComparer.Ordinal);
            var changed = snapshot.Documents.Where(document => oldSources is not null &&
                                                               oldSources.TryGetValue(document.SourcePath,
                                                                        out var old) &&
                                                               !string.Equals(old.ContentHash, document.ContentHash,
                                                                              StringComparison.OrdinalIgnoreCase))
                                  .Select(document => document.SourcePath);
            return ProjectInstructionDiagnosticLog.EventAsync($"event=check|{DiagnosticIdentity()}|phase={phase}" +
                                                              $"|workspace={host.Session.WorkspaceRoot}" +
                                                              $"|requested_scopes={DescribeScopes(preparations)}" +
                                                              $"|status={(previous?.Revision == snapshot.Revision ? "unchanged" : "updated")}" +
                                                              $"|scope_set_changed={previous?.DiscoveryFingerprint != snapshot.DiscoveryFingerprint}" +
                                                              $"|previous_revision={previous?.Revision}|candidate_revision={snapshot.Revision}" +
                                                              $"|previous_renderer={previous?.RendererVersion}|renderer={snapshot.RendererVersion}" +
                                                              $"|shared_content_changed={string.Join(';', changed)}" +
                                                              $"|previous_sources={DescribeSources(previous)}" +
                                                              $"|candidate_sources={DescribeSources(snapshot)}",
                                                              host._eventRedactor, ProjectInstructionLogLevel.Debug);
#else
            return Task.CompletedTask;
#endif
        }

        private Task LogFailureAsync(string                         phase, string status, Exception exception,
                                     IReadOnlyList<ToolPreparation> preparations) =>
            ProjectInstructionDiagnosticLog.EventAsync($"event=check|{DiagnosticIdentity()}|phase={phase}"       +
                                                       $"|status={status}|error_type={exception.GetType().Name}" +
                                                       $"|requested_scopes={DescribeScopes(preparations)}"       +
                                                       $"|active_revision={host._context.ProjectInstructions?.Revision}",
                                                       host._eventRedactor, ProjectInstructionLogLevel.Error);

        private static string DescribeSources(ProjectInstructionSnapshot? snapshot) => snapshot is null
            ? string.Empty
            : string.Join(';', snapshot.Documents.Select(document =>
                                                             $"{document.SourcePath}[scope={document.ScopeDirectory},bytes={document.ByteCount},sha256={document.ContentHash},bom={document.HasUtf8Bom}]")
                                       .Concat(snapshot.Omissions.Select(omission =>
                                                                             $"{omission.SourcePath}[scope={omission.ScopeDirectory},bytes={omission.ByteCount},omitted={omission.Reason},mtime={omission.LastWriteUtc:O}]")));

        private static bool SnapshotUnchanged(
            ProjectInstructionSnapshot? previous, ProjectInstructionSnapshot snapshot) =>
            previous is not null                               &&
            previous.Revision             == snapshot.Revision &&
            previous.DiscoveryFingerprint == snapshot.DiscoveryFingerprint;

        private InstructionBoundaryCheck CheckSnapshot(InstructionLoadResult result)
        {
            var snapshot = result.Snapshot;
            var current  = host._context.ProjectInstructions;
            if (current?.Revision == snapshot.Revision)
                return new InstructionBoundaryCheck(InstructionBoundaryStatus.Unchanged, null, null,
                                                    new InstructionCoverage(host.Session.WorkspaceRoot, snapshot,
                                                                            host.HasPermissionAuthority));

            var (updateKind, addedSources) = ClassifyInstructionUpdate(current, snapshot, result.BudgetEvictedSources);
            return new InstructionBoundaryCheck(InstructionBoundaryStatus.Updated, null, snapshot.Revision, null,
                                                updateKind, addedSources);
        }

        /// <summary>
        ///     <para>区分首次目录发现及预算重排/淘汰与已有规则被修改、删除或在已探测目录新建的真实磁盘变更。</para>
        ///     <para>
        ///         Distinguishes first-time directory discovery and budget reallocation/eviction from real disk changes
        ///         where an active rule was modified, removed, or created inside an already-probed directory.
        ///     </para>
        /// </summary>
        private static (InstructionUpdateKind Kind, IReadOnlyList<string>? AddedSources) ClassifyInstructionUpdate(
            ProjectInstructionSnapshot? current,
            ProjectInstructionSnapshot  snapshot,
            IReadOnlySet<string>        budgetEvictedSources)
        {
            if (current is null) return (InstructionUpdateKind.DiskChanged, null);

            var pathComparer      = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var probed            = new HashSet<string>(current.ProbedDirectories, pathComparer);
            var nextDocuments     = snapshot.Documents.ToDictionary(document => document.SourcePath, pathComparer);
            var nextOmissions     = snapshot.Omissions.ToDictionary(omission => omission.SourcePath, pathComparer);
            var budgetReallocated = budgetEvictedSources.Count > 0;

            foreach (var document in current.Documents)
            {
                if (nextDocuments.TryGetValue(document.SourcePath, out var next))
                {
                    if (!pathComparer.Equals(document.ScopeDirectory, next.ScopeDirectory) ||
                        !string.Equals(document.ContentHash, next.ContentHash, StringComparison.OrdinalIgnoreCase))
                        return (InstructionUpdateKind.DiskChanged, null);
                    continue;
                }

                // 总读取预算重排使旧文档转为省略项：仅在字节数未变且修改时间未晚于上次读取时视为非磁盘变更。
                if (nextOmissions.TryGetValue(document.SourcePath, out var reallocatedOmission) &&
                    pathComparer.Equals(document.ScopeDirectory, reallocatedOmission.ScopeDirectory) &&
                    reallocatedOmission.Reason == "total-byte-limit" &&
                    reallocatedOmission.ByteCount == document.ByteCount &&
                    reallocatedOmission.LastWriteUtc <= document.LoadedUtc)
                {
                    budgetReallocated = true;
                    continue;
                }

                if (budgetEvictedSources.Contains(document.SourcePath)) continue;

                return (InstructionUpdateKind.DiskChanged, null);
            }

            foreach (var omission in current.Omissions)
            {
                if (nextOmissions.TryGetValue(omission.SourcePath, out var next))
                {
                    if (!pathComparer.Equals(omission.ScopeDirectory, next.ScopeDirectory) ||
                        omission.Reason != next.Reason                                     ||
                        omission.ByteCount != next.ByteCount                               ||
                        omission.LastWriteUtc != next.LastWriteUtc)
                        return (InstructionUpdateKind.DiskChanged, null);
                    continue;
                }

                if (omission.Reason == "total-byte-limit" &&
                    nextDocuments.TryGetValue(omission.SourcePath, out var restoredDocument) &&
                    pathComparer.Equals(omission.ScopeDirectory, restoredDocument.ScopeDirectory) &&
                    restoredDocument.ByteCount == omission.ByteCount)
                {
                    budgetReallocated = true;
                    continue;
                }

                if (budgetEvictedSources.Contains(omission.SourcePath)) continue;

                return (InstructionUpdateKind.DiskChanged, null);
            }

            var previousSources = new HashSet<string>(
                current.Documents.Select(document => document.SourcePath)
                       .Concat(current.Omissions.Select(omission => omission.SourcePath)),
                pathComparer);
            var addedSources = new List<string>();

            foreach (var document in snapshot.Documents)
            {
                if (previousSources.Contains(document.SourcePath)) continue;
                // 目录已探测过而此时出现新规则，说明磁盘上新建了 AGENTS.md，按真实磁盘变更处理。
                if (probed.Contains(document.ScopeDirectory)) return (InstructionUpdateKind.DiskChanged, null);
                addedSources.Add(document.SourcePath);
            }

            foreach (var omission in snapshot.Omissions)
            {
                if (previousSources.Contains(omission.SourcePath)) continue;
                if (probed.Contains(omission.ScopeDirectory)) return (InstructionUpdateKind.DiskChanged, null);
                addedSources.Add(omission.SourcePath);
            }

            return addedSources.Count > 0 || budgetReallocated
                ? (InstructionUpdateKind.ScopeDiscovery, addedSources.ToArray())
                : (InstructionUpdateKind.DiskChanged, null);
        }

        private void StageIfChanged(ProjectInstructionSnapshot snapshot)
        {
            var current = host._context.ProjectInstructions;
            if (SnapshotUnchanged(current, snapshot)) return;

            var reason = current is null
                ? "initial"
                : current.Documents.Count > snapshot.Documents.Count
                    ? "removed"
                    : current.Revision == snapshot.Revision
                        ? "scope-discovered"
                        : "changed";
            _pendingRecord = host._context.StageProjectInstructions(snapshot, reason, run.TurnId, run.Id);
        }

        private async Task<ProjectInstructionsChanged?> CommitPendingAsync(CancellationToken cancellationToken)
        {
            if (_pendingRecord is not { } record) return null;

            if (host._sessionWriter is not null)
            {
                if (!host._sessionWriter.IsHealthy)
                    throw new
                        InvalidOperationException("The session journal is poisoned; changed project instructions were not activated.");

                try
                {
                    await host._sessionWriter.CommitAsync(host.Session, host._context, cancellationToken)
                              .ConfigureAwait(false);
                    host.PersistenceWarning = null;
                }
                catch (Exception ex)
                {
                    host.PersistenceWarning = ex.Message;
                    throw new
                        InvalidOperationException("Changed project instructions were not reliably saved; the request was not sent.",
                                                  ex);
                }
            }

            host._context.ConfirmProjectInstructions();
            await ProjectInstructionDiagnosticLog.EventAsync($"event=applied|{DiagnosticIdentity()}"           +
                                                             $"|action={record.Action}|reason={record.Reason}" +
                                                             $"|previous_revision={record.PreviousRevision}|active_revision={record.Revision}",
                                                             host._eventRedactor,
                                                             record.Action == "rules-applied"
                                                                 ? ProjectInstructionLogLevel.Information
                                                                 : ProjectInstructionLogLevel.Debug)
                                                 .ConfigureAwait(false);
            if (record.Action == "rules-applied")
            {
                var notices = ProjectInstructionRenderer.BudgetNotices(record.Snapshot);
                if (notices.Count > 0)
                    await ProjectInstructionDiagnosticLog.EventAsync($"event=budget|{DiagnosticIdentity()}" +
                                                                     $"|active_revision={record.Revision}"  +
                                                                     $"|adjustments={string.Join(';', notices)}",
                                                                     host._eventRedactor,
                                                                     ProjectInstructionLogLevel.Warning)
                                                         .ConfigureAwait(false);
            }

            if (record.Action == "rules-applied") host._permissions?.RevokeGrants();

            _toolRoundSnapshot = record.Snapshot;
            _pendingRecord     = null;
            // scopes-tracked 没有 effective rules 变化；只由统一 writer 发布 history item。
            return record.Action == "rules-applied" ? ChangedEvent(record) : null;
        }

        private ProjectInstructionsChanged ChangedEvent(ProjectInstructionRecord record)
        {
            var snapshot = record.Snapshot;
            var sources = snapshot.Documents
                                  .Select(document => $"{document.SourcePath} (scope: {document.ScopeDirectory})")
                                  .Select(source => host._eventRedactor?.Redact(source) ?? source)
                                  .ToArray();

            return new ProjectInstructionsChanged(record.Action, record.Revision, record.PreviousRevision,
                                                  record.Reason,
                                                  snapshot.Documents.Count, snapshot.ProbedDirectories.Count,
                                                  snapshot.DiscoveryFingerprint,
                                                  snapshot.RenderedHash, snapshot.RendererVersion, sources);
        }
    }

    /// <summary>
    ///     <para>转发循环事件并补齐会话、回合与运行身份，使循环不依赖会话层。</para>
    ///     <para>
    ///         Forwards loop events with session, turn and run identities, keeping the loop independent
    ///         of the session layer.
    ///     </para>
    /// </summary>
    private sealed class RunEventCorrelator(string sessionId, string turnId, string runId, IHostEventSink inner)
        : IHostEventSink
    {
        private long _sequence;
        public  bool IncludeReasoningText => inner.IncludeReasoningText;
        bool IHostEventSink.IncludeToolPreviews => inner.IncludeToolPreviews;

        public async ValueTask PublishAsync(HostEvent @event, CancellationToken cancellationToken)
        {
            await inner.PublishAsync(@event with
                                     {
                                         Sequence = Interlocked.Increment(ref _sequence),
                                         SessionId = sessionId,
                                         TurnId = turnId,
                                         RunId = runId
                                     },
                                     cancellationToken)
                       .ConfigureAwait(false);
        }

        public ValueTask PublishHistoryItemAsync(SessionHistoryItem item, CancellationToken cancellationToken) =>
            inner.PublishAsync(new HostEvent
            {
                Kind      = HostEventKind.HistoryItemCompleted,
                Sequence  = Interlocked.Increment(ref _sequence),
                SessionId = sessionId,
                TurnId    = turnId,
                RunId     = runId,
                Payload   = item
            }, cancellationToken);
    }
}
