using TinyHarness.Core.Services.Persistence;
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
                    "upgrade" => BackupAndMigrateAsync(service, backup, token),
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
            var key = SessionStoreOperations.StoreKey(root);
            var retryOpen = action == "status" &&
                            (RuntimeForStore(root) is not { IsReadOnly: false } ||
                             _storeModes.GetValueOrDefault(key)?.Mode == SessionStoreMode.Blocked);
            if (result is { ExitCode: 0, State: MigrationState.S7 } &&
                (retryOpen || action is "upgrade" or "migrate" or "resume"))
            {
                _factory.SetReopening(true);
                var previousMode = _storeModes.GetValueOrDefault(key);
                Notice = string.Empty;
                await InitializeAsync();
                var mode = _storeModes.GetValueOrDefault(key);
                if (root != _storeDirectory || RuntimeForStore(root) is not { IsReadOnly: false } ||
                    mode?.Mode != SessionStoreMode.Migrated)
                {
                    var detail = _factory.Redact(ReferenceEquals(mode, previousMode) ? Notice : mode?.Detail ?? Notice);
                    return result with { Error = $"重开失败。{detail}", Actions = ["status"] };
                }
                if (IsMigrationOpen) FinishCloseOverlay();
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

    /// <summary>
    ///     <para>仅在备份核验通过且允许迁移时继续迁移。</para>
    ///     <para>Continues only when preparation verifies the backup and permits migration.</para>
    /// </summary>
    private static async Task<MaintenanceResult> BackupAndMigrateAsync(
        SessionContentMaintenance service, string backup, CancellationToken token)
    {
        var prepared = await service.PrepareAsync(backup, token);
        if (prepared.ExitCode != 0 || prepared.Evidence?.Backup != backup || !prepared.Actions.Contains("migrate"))
            return prepared with { Error = prepared.Error ?? "PreparationIncomplete" };
        return await service.MigrateAsync(backup, token);
    }
}
