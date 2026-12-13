using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Permissions;

namespace TinyHarness.Core.Models.Session;

/// <summary>
///     <para>连续会话的内存状态：稳定身份、固定工作区与模型身份、全部用户回合。</para>
///     <para>
///         In-memory state of a continuous session: stable identity, fixed workspace and model identity,
///         and all user turns.
///     </para>
/// </summary>
/// <remarks>
///     <para>
///         认证凭据由调用方按引用解析，不主动存入会话；对话内容仍可能含秘密。
///         不存储或恢复可执行授权；持久化与跨进程恢复由其他服务负责。
///     </para>
///     <para>
///         The caller resolves credentials by reference; they are not proactively stored, though conversation
///         content may contain secrets. Executable authorization is never stored or restored;
///         other services handle persistence and cross-process resume.
///     </para>
/// </remarks>
public sealed partial class ChatSession
{
    private readonly List<SessionModelSelection> _modelSelections = [];
    private readonly List<SessionTurn>           _turns           = [];

    /// <summary>
    ///     <para>创建固定执行目录的未绑定会话，不读写持久化数据。</para>
    ///     <para>Creates an unbound session with a fixed execution directory without accessing persistence.</para>
    /// </summary>
    public ChatSession(
        string id, string workspaceRoot, SessionModelIdentity model, DateTimeOffset? createdUtc = null)
        : this(id, workspaceRoot, model, createdUtc, null)
    {
    }

    /// <summary>
    ///     <para>创建带可选初始项目归属的会话；持久化由调用方提交，归属不授予执行权限。</para>
    ///     <para>
    ///         Creates a session with optional initial project ownership; the caller persists it, and ownership grants no
    ///         execution permissions.
    ///     </para>
    /// </summary>
    public ChatSession(
        string  id, string workspaceRoot, SessionModelIdentity model, DateTimeOffset? createdUtc,
        string? projectId)
        : this(id, workspaceRoot, model, createdUtc, projectId,
               projectId is null
                   ? SessionProjectAssignmentState.PendingInitialization
                   : SessionProjectAssignmentState.Project)
    {
    }

    /// <summary>
    ///     <para>创建带明确归属状态的会话；无项目状态会随初始身份记录持久化。</para>
    ///     <para>Creates a session with an explicit assignment state; no-project state is persisted with the initial identity.</para>
    /// </summary>
    public ChatSession(
        string  id,        string workspaceRoot, SessionModelIdentity model, DateTimeOffset? createdUtc,
        string? projectId, SessionProjectAssignmentState projectAssignmentState)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        ArgumentNullException.ThrowIfNull(model);
        if (projectId is not null && !SessionLogProjectBinding.IsValidProjectId(projectId))
            throw new ArgumentException("A project id must contain exactly 32 lowercase hexadecimal characters.",
                                        nameof(projectId));
        if ((projectId is null     && projectAssignmentState == SessionProjectAssignmentState.Project) ||
            (projectId is not null && projectAssignmentState != SessionProjectAssignmentState.Project))
            throw new ArgumentException("The project id and project-assignment state are inconsistent.",
                                        nameof(projectAssignmentState));
        if (!Enum.IsDefined(projectAssignmentState))
            throw new ArgumentOutOfRangeException(nameof(projectAssignmentState));
        Id                     = id;
        WorkspaceRoot          = Path.GetFullPath(workspaceRoot);
        InitialModel           = model;
        CreatedUtc             = createdUtc ?? DateTimeOffset.UtcNow;
        ProjectId              = projectId;
        ProjectAssignmentState = projectAssignmentState;
    }

    public string Id { get; }

    /// <summary>
    ///     <para>可靠提交的名称状态；待生成时继续使用首条输入摘要。</para>
    ///     <para>The durably committed name state; pending sessions retain the first-input preview.</para>
    /// </summary>
    public SessionTitle Title { get; internal set; } = new();

    /// <summary>
    ///     <para>最近一次可靠提交的权限模式；不是单次或运行期批准。</para>
    ///     <para>The last durably committed permission mode, distinct from one-shot or run-scoped approvals.</para>
    /// </summary>
    public LegacyPermissionSelection? PermissionSelection { get; internal set; }

    /// <summary>
    ///     <para>
    ///         最近一次可靠提交的 /2 审批模式选择；与 /1 选择共存时以迁移记录判定生效链。
    ///         只记录审批人路由，不构成任何可执行授权。
    ///     </para>
    ///     <para>
    ///         The last durably committed /2 approval-mode selection; when a /1 selection coexists, the migration
    ///         record decides the effective chain. It records approver routing only and carries no executable
    ///         authority.
    ///     </para>
    /// </summary>
    public SessionPermissionSelectionV2? PermissionSelectionV2 { get; internal set; }

    /// <summary>
    ///     <para>
    ///         旧模式迁移完成记录；存在即表示 /1 选择已经迁移流程确认，不再触发迁移待确认态。
    ///     </para>
    ///     <para>
    ///         The completed legacy-mode migration record; its presence means the /1 selection went through the
    ///         migration flow and no longer triggers the pending-migration state.
    ///     </para>
    /// </summary>
    public PermissionMigrationRecord? PermissionMigration { get; internal set; }

    /// <summary>
    ///     <para>
    ///         恢复判定为迁移待确认（未迁移的 /1 选择，或无 /2 选择但有历史运行）；确认前禁止模型工具
    ///         执行，由宿主在运行组合时消费，<see cref="Services.Session.ChatSessionHost.ConfirmPermissionMigrationAsync" />
    ///         可靠提交后解除。
    ///     </para>
    ///     <para>
    ///         The recovery verdict is migration-pending (an unmigrated /1 selection, or no /2 selection with
    ///         historical runs); model tool execution stays blocked until confirmation. The host consumes it
    ///         when composing runs, and a reliable confirmation commit clears it.
    ///     </para>
    /// </summary>
    public bool PermissionMigrationPending { get; internal set; }

    /// <summary>
    ///     <para>会话固定的工作区根绝对路径。</para>
    ///     <para>The session's fixed absolute workspace root.</para>
    /// </summary>
    public string WorkspaceRoot { get; }

    /// <summary>
    ///     <para>当前选择的模型身份；未采用选择记录的旧会话沿用初始模型。</para>
    ///     <para>The selected model identity; legacy sessions without selections retain their initial model.</para>
    /// </summary>
    public SessionModelIdentity Model => ModelSelection?.Model ?? InitialModel;

    public SessionModelIdentity                 InitialModel    { get; }
    public SessionModelSelection?               ModelSelection  => _modelSelections.LastOrDefault();
    public IReadOnlyList<SessionModelSelection> ModelSelections => _modelSelections.AsReadOnly();

    /// <summary>
    ///     <para>
    ///         会话的项目归属；旧会话未绑定时为 null，绑定后只能保持或幂等重申同值，不支持转移。
    ///     </para>
    ///     <para>
    ///         The session's project ownership; null for unbound legacy sessions, and once bound it can only
    ///         stay or idempotently restate the same value — ownership is never transferred.
    ///     </para>
    /// </summary>
    public string? ProjectId { get; private set; }

    public SessionProjectAssignmentState ProjectAssignmentState { get; private set; }

    public DateTimeOffset CreatedUtc { get; }

    /// <summary>
    ///     <para>用户最近一次确认 NeedsInspection 检查的时间；未确认时为 null，新的未知结果中断清空旧确认。</para>
    ///     <para>
    ///         When the user last acknowledged NeedsInspection; null before acknowledgement,
    ///         and cleared by a new unknown-result interruption.
    ///     </para>
    /// </summary>
    public DateTimeOffset? InspectionAcknowledgedUtc { get; internal set; }

    public string? PendingInspectionReason { get; internal set; }

    /// <summary>
    ///     <para>按提交顺序排列的用户回合。</para>
    ///     <para>User turns in submission order.</para>
    /// </summary>
    public IReadOnlyList<SessionTurn> Turns => _turns;

    /// <summary>
    ///     <para>
    ///         绑定项目归属：同值重复绑定幂等，明确无项目的会话或绑定到不同项目时拒绝。仅在归属记录可靠提交到
    ///         会话日志后调用，使内存会话与日志镜像一致；未提交归属就绑定会使后续提交被 writer 的一致性检查拒绝。
    ///     </para>
    ///     <para>
    ///         Binds project ownership: rebinding the same value is idempotent, while an explicitly unassigned session
    ///         or a session bound to a different project is rejected. Call only after the ownership record is durably
    ///         committed to the session log so the in-memory session mirrors the journal; binding before that commit
    ///         makes later commits fail the writer's consistency check.
    ///     </para>
    /// </summary>
    /// <exception cref="ArgumentException">
    ///     <para>项目 ID 形态非法。</para>
    ///     <para>The project id is malformed.</para>
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     <para>会话已明确无项目，或已绑定到其他项目。</para>
    ///     <para>The session is explicitly unassigned or already belongs to another project.</para>
    /// </exception>
    public void BindProject(string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        if (!SessionLogProjectBinding.IsValidProjectId(projectId))
            throw new ArgumentException("A project id must contain exactly 32 lowercase hexadecimal characters.",
                                        nameof(projectId));
        if (ProjectAssignmentState == SessionProjectAssignmentState.NoProject)
            throw new InvalidOperationException(
                                                $"Session '{Id}' is explicitly assigned no project; project ownership cannot be added.");
        if (ProjectId is not null && !string.Equals(ProjectId, projectId, StringComparison.Ordinal))
            throw new
                InvalidOperationException($"Session '{Id}' is already bound to project '{ProjectId}'; project ownership is never transferred to '{projectId}'.");
        ProjectId              = projectId;
        ProjectAssignmentState = SessionProjectAssignmentState.Project;
    }

    /// <summary>
    ///     <para>将当前项目归属变为明确无项目；调用前必须已把解除归属事实可靠追加到日志。</para>
    ///     <para>
    ///         Changes the current project assignment to explicit no-project; the unassignment fact must already be durably
    ///         appended to the journal.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>会话不属于指定项目。</para>
    ///     <para>The session is not assigned to the specified project.</para>
    /// </exception>
    internal void UnassignProject(string projectId)
    {
        if (ProjectAssignmentState != SessionProjectAssignmentState.Project || ProjectId != projectId)
            throw new InvalidOperationException(
                                                $"Session '{Id}' is not assigned to project '{projectId}'.");

        ProjectId              = null;
        ProjectAssignmentState = SessionProjectAssignmentState.NoProject;
    }

    /// <summary>
    ///     <para>按已提交的业务库归属把内存会话镜像为明确无项目；仅用于恢复后的权威同步。</para>
    ///     <para>
    ///         Mirrors a committed business placement that has no project into memory; used only to sync authority
    ///         after a restore.
    ///     </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     <para>会话仍带有项目 ID。</para>
    ///     <para>The session still carries a project id.</para>
    /// </exception>
    internal void MarkNoProject()
    {
        if (ProjectId is not null)
            throw new InvalidOperationException(
                                                $"Session '{Id}' still carries project '{ProjectId}' and cannot be marked as no project.");

        ProjectAssignmentState = SessionProjectAssignmentState.NoProject;
    }

    internal void RecordModelSelection(SessionModelSelection selection)
    {
        selection.Validate();
        var previousRevision = ModelSelection?.Revision ?? 0;
        if (selection.Revision != previousRevision + 1)
            throw new InvalidDataException("Model selection revisions must be contiguous.");
        // /2 记录显式携带前驱；与修订递增推导不一致即拒绝，不静默修补。
        if (!selection.IsLegacySchema && selection.PreviousRevision != previousRevision)
            throw new InvalidDataException("Model selection predecessors must continue the recorded chain.");
        _modelSelections.Add(selection);
    }

    internal void AddTurn(SessionTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        _turns.Add(turn);
    }

    internal void RemoveUncommittedTurn(SessionTurn turn)
    {
        if (_turns.Count == 0 || !ReferenceEquals(_turns[^1], turn))
            throw new InvalidOperationException("Only the latest uncommitted turn can be removed.");
        _turns.RemoveAt(_turns.Count - 1);
    }
}
