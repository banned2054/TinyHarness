using System.Diagnostics;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    private int     _sessionDeletionDialogVersion;
    private string? _sessionDeletionErrorText;
    private bool    _sessionDeletionOpen;
    private bool    _sessionDeletionRunning;

    private SessionViewModel? _sessionDeletionTarget;

    internal Action<string>? DeletionCutForTests { get; set; }
    internal Func<string, string, string, CancellationToken, Task>? DeleteSessionLogOverride { get; set; }

    public RelayCommand<SessionViewModel> OpenSessionDeletionCommand    { get; }
    public RelayCommand                   ConfirmSessionDeletionCommand { get; }
    public RelayCommand                   CancelSessionDeletionCommand  { get; }

    public bool IsSessionDeletionOpen
    {
        get => _sessionDeletionOpen;
        private set => SetProperty(ref _sessionDeletionOpen, value);
    }

    public bool IsSessionDeletionRunning
    {
        get => _sessionDeletionRunning;
        private set
        {
            if (!SetProperty(ref _sessionDeletionRunning, value)) return;
            OnPropertyChanged(nameof(CanConfirmSessionDeletion));
        }
    }

    public string SessionDeletionTargetName => _sessionDeletionTarget?.Title ?? string.Empty;
    public string SessionDeletionPrompt     => "此操作会永久删除会话记录，且无法恢复。";

    public string? SessionDeletionErrorText
    {
        get => _sessionDeletionErrorText;
        private set
        {
            if (!SetProperty(ref _sessionDeletionErrorText, value)) return;
            OnPropertyChanged(nameof(HasSessionDeletionError));
        }
    }

    public bool HasSessionDeletionError   => SessionDeletionErrorText is not null;
    public bool CanConfirmSessionDeletion => !IsSessionDeletionRunning && _sessionDeletionTarget is not null;

    /// <summary>
    ///     <para>只允许删除当前归档视图中的正式归档会话；按通用设置显示确认或直接删除。</para>
    ///     <para>Deletes only established archived sessions in the archive view, with confirmation when enabled.</para>
    /// </summary>
    private void OpenSessionDeletion(SessionViewModel? session)
    {
        if (!IsArchiveView              || session is not { IsArchived: true, CanPin: true } ||
            !Sessions.Contains(session) || IsSessionDeletionRunning || !CanUseArchiveState(session.StoreDirectory!))
            return;

        _sessionDeletionTarget = session;
        _sessionDeletionDialogVersion++;
        SessionDeletionErrorText = null;
        IsSessionDeletionOpen    = Settings.General.ShowArchivedSessionDeletionPrompt;
        NotifySessionDeletionProperties();
        if (!IsSessionDeletionOpen) _ = ConfirmSessionDeletionAsync();
    }

    /// <summary>
    ///     <para>释放本地宿主后持有会话 writer 锁删除日志，再清理归档、置顶、索引与旧侧栏投影。</para>
    ///     <para>
    ///         Deletes the log under its writer lock after releasing the local host, then clears archive, pin, index, and
    ///         legacy sidebar projections.
    ///     </para>
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         删除不预读历史：日志内容严格性属于恢复路径，损坏日志也可被用户明确地永久删除。
    ///     </para>
    ///     <para>
    ///         Deletion never preloads history: journal strictness belongs to restore paths, and a damaged
    ///         journal can still be permanently deleted by explicit user intent.
    ///     </para>
    /// </remarks>
    private async Task ConfirmSessionDeletionAsync()
    {
        if (!CanConfirmSessionDeletion      || _sessionDeletionTarget is not { } session ||
            session.Id is not { } sessionId || session.StoreDirectory is not { } storeDirectory)
            return;

        if (!session.TryBeginDeleteMutation())
        {
            const string message = "会话正在打开、运行或切换；请等待操作完成后重试。";
            if (IsSessionDeletionOpen) SessionDeletionErrorText = message;
            else Notice                                         = message;
            return;
        }

        var dialogVersion = _sessionDeletionDialogVersion;
        var workspaceRoot = session.WorkspaceRoot;
        IsSessionDeletionRunning = true;
        SessionDeletionErrorText = null;
        var refreshAcquired = false;
        try
        {
            await _refreshGate.WaitAsync(_lifetime.Token);
            refreshAcquired = true;
            var protectedStoreDirectory = await ResolveProtectedDirectoryAsync(workspaceRoot, _lifetime.Token);
            if (!SameSidebarStore(protectedStoreDirectory, storeDirectory))
                throw new SessionStoreException(
                                                "The configured session-store directory changed before session deletion; reload history and retry.");

            // 历史加载只服务 UI 投影：删除、资源释放与并发保护都不依赖它，选中与续聊路径会按需加载。
            await session.ReleaseRuntimeForDeletionAsync();
            if (DeleteSessionLogOverride is { } deleteSessionLog)
            {
                await deleteSessionLog(protectedStoreDirectory, workspaceRoot, sessionId, _lifetime.Token);
            }
            else if (DatabaseForStore(protectedStoreDirectory) is { } v3Db)
            {
                if (v3Db.IsReadOnly)
                    throw new SessionContentStoreException(
                        SessionContentErrorCategory.ReadOnly,
                        $"会话存储为只读模式（{SessionContentAccess.LegacyDriftWarning}），禁止删除会话。");

                try
                {
                    await SessionContentDeletion.DeleteProductionAsync(
                        v3Db, sessionId.ToLowerInvariant(),
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lifetime.Token, DeletionCutForTests);
                    await PreparePinStateAsync(protectedStoreDirectory, CancellationToken.None);
                    await PrepareArchiveStateAsync(protectedStoreDirectory, CancellationToken.None);
                    await PrepareStoreOrganizationAsync(protectedStoreDirectory, CancellationToken.None);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    if (!await IsSessionDeletionRecordedAsync(protectedStoreDirectory, sessionId)) throw;
                    RemoveDeletedSessionRow(session);
                    if (_sessionDeletionDialogVersion == dialogVersion) CloseSessionDeletion();
                    Notice = $"会话已从列表移除，删除收尾未完成：{_factory.Redact(exception.Message)}";
                    return;
                }
            }
            else
            {
                throw new SessionContentStoreException(
                    SessionContentErrorCategory.InconsistentMigrationState,
                    "会话存储需要完成迁移或恢复后才能删除会话。");
            }
            RemoveDeletedSessionRow(session);

            if (_sessionDeletionDialogVersion == dialogVersion) CloseSessionDeletion();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // 窗口关闭时结束尚未取得日志删除锁的操作。
        }
        catch (Exception exception)
        {
            if (_sessionDeletionDialogVersion == dialogVersion && IsSessionDeletionOpen)
                SessionDeletionErrorText = _factory.Redact(exception.Message);
            else
                Notice = _factory.Redact(exception.Message);
        }
        finally
        {
            if (refreshAcquired) _refreshGate.Release();
            session.EndDeleteMutation();
            IsSessionDeletionRunning = false;
            NotifySessionDeletionProperties();
        }
    }

    /// <summary>
    ///     <para>用生产读取路径的持久删除标记判定会话是否已撤下。</para>
    ///     <para>Checks whether the session was withdrawn using the durable markers that production reads honor.</para>
    /// </summary>
    private async Task<bool> IsSessionDeletionRecordedAsync(string storeDirectory, string sessionId)
    {
        try
        {
            if (DatabaseForStore(storeDirectory) is { } v3Db)
            {
                await using var conn = await v3Db.OpenVerifiedV3ConnectionAsync(_lifetime.Token);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM session_tombstone WHERE session_id = $sid LIMIT 1;";
                cmd.Parameters.AddWithValue("$sid", sessionId.ToLowerInvariant());
                return await cmd.ExecuteScalarAsync(_lifetime.Token) is not null;
            }

            return false;
        }
        catch (Exception exception) when (exception is SessionContentStoreException or SessionStoreMigrationException
                                           or SessionStoreException or IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Session deletion state could not be read: {0}", _factory.Redact(exception.Message));
            return false;
        }
    }

    private void RemoveDeletedSessionRow(SessionViewModel session)
    {
        Sessions.Remove(session);
        RebuildProjects();
        if (ReferenceEquals(SelectedSession, session))
            SelectedSession = ConversationDraft();
    }

    /// <summary>
    ///     <para>把 Core 清理区域映射为界面提示标签，保持既有提示顺序与文案。</para>
    ///     <para>Maps Core cleanup areas to notice labels, preserving the established order and wording.</para>
    /// </summary>
    private static string DescribeSessionCleanupIssues(IReadOnlyList<SessionStoreCleanupIssue> issues) =>
        string.Join("；", issues.Select(issue => issue.Area switch
        {
            SessionStoreCleanupArea.ArchiveState     => "归档状态",
            SessionStoreCleanupArea.PinState         => "置顶状态",
            SessionStoreCleanupArea.SessionPlacement => "会话归属",
            SessionStoreCleanupArea.SessionDeletion  => "删除收尾",
            _                                        => "旧侧栏顺序"
        }));

    private void CancelSessionDeletion()
    {
        if (IsSessionDeletionRunning) return;
        CloseSessionDeletion();
    }

    private void CloseSessionDeletion()
    {
        IsSessionDeletionOpen    = false;
        _sessionDeletionTarget   = null;
        SessionDeletionErrorText = null;
        _sessionDeletionDialogVersion++;
        NotifySessionDeletionProperties();
    }

    private void NotifySessionDeletionProperties()
    {
        OnPropertyChanged(nameof(SessionDeletionTargetName));
        OnPropertyChanged(nameof(SessionDeletionPrompt));
        OnPropertyChanged(nameof(CanConfirmSessionDeletion));
        OnPropertyChanged(nameof(HasSessionDeletionError));
    }
}
