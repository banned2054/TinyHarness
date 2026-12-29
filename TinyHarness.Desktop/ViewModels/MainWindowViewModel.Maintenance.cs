using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Desktop.ViewModels;

public sealed partial class MainWindowViewModel
{
    public StoreMaintenanceViewModel Maintenance { get; }
    public bool StoreBlocked => IsStoreBlockedForWrite(_storeDirectory);

    /// <summary>
    ///     <para>暂停日常写入并等待闲置会话释放，成功切换后重新加载。</para>
    ///     <para>Quiesces writers and reloads the store after a successful switch.</para>
    /// </summary>
    private async Task<MaintenanceResult> MaintainStoreAsync(string action, string backup, string target)
    {
        var token = _lifetime.Token;
        var root = _storeDirectory ?? throw new InvalidOperationException();
        SessionViewModel[] Pages() => Sessions.Concat(_failedDrafts).Append(_newConversation).Append(SelectedSession)
                            .OfType<SessionViewModel>().Distinct().ToArray();
        var pages = Pages();
        if (pages.Any(page => page.IsRunning) || _factory.AdmissionsClosed)
            throw new SessionContentStoreException(SessionContentErrorCategory.LockConflictOrBusy, "Session busy.");
        var idle = _factory.BeginMaintenance();
        try
        {
            foreach (var page in pages) page.SendCommand.RefreshCanExecute();
            await idle.WaitAsync(token);
            _projectSyncSource?.Cancel();
            if (ProjectSyncLoopCompletion is { } loop) await loop;
            await StopOrganizeMigrationAsync();
            await _refreshGate.WaitAsync(token);
            MaintenanceResult result;
            try
            {
                if (root != _storeDirectory) throw new InvalidOperationException();
                pages = Pages();
                if (pages.Any(page => page.BusyForMaintenance))
                    throw new SessionContentStoreException(SessionContentErrorCategory.LockConflictOrBusy, "Session busy.");
                foreach (var page in pages) await page.ReleaseRuntimeForDeletionAsync();
                if (Pages().Except(pages).Any() || pages.Any(page => page.BusyForMaintenance))
                    throw new SessionContentStoreException(SessionContentErrorCategory.LockConflictOrBusy, "Session changed.");
                var service = new SessionContentMaintenance(root);
                result = await Task.Run(() => action switch
                {
                    "status" => service.InspectAsync(token),
                    "preserve" => service.PreserveAsync(backup, token),
                    "prepare" => service.PrepareAsync(backup, token),
                    "migrate" => service.MigrateAsync(backup, token),
                    "resume" => service.ResumeAsync(backup, token),
                    "abort" => service.AbortAsync(backup, target, token),
                    "preview" => service.PrepareRollbackAsync(backup, token),
                    "rollback" => service.RollbackAsync(backup, target, new(true, "Desktop", "Confirmed isolated recovery", Maintenance.PreviewDelta, Maintenance.PreviewHash), token),
                    _ => throw new InvalidOperationException()
                }, token);
            }
            finally
            {
                _refreshGate.Release();
            }
            if (result is { ExitCode: 0, State: MigrationState.S7 } && action is "migrate" or "resume")
            {
                _factory.SetReopening(true);
                await InitializeAsync();
                if (RuntimeForStore(root) is not { IsReadOnly: false }) throw new InvalidOperationException("重开失败。");
            }
            return result;
        }
        finally
        {
            _factory.SetReopening(false);
            foreach (var page in pages) page.SendCommand.RefreshCanExecute();
            OnPropertyChanged(nameof(StoreBlocked));
            StartProjectCatalogSyncLoop();
        }
    }
}
