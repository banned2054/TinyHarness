using System.Text.Json;
using TinyHarness.Core.Services.Persistence.ContentStore;
using TinyHarness.Cli.Models;
using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Cli.Commands;

/// <summary>
///     <para>
///         会话业务库的离线管理入口：检查迁移状态、显式执行或续作迁移、备份、校验备份与恢复备份。
///         所有子命令都不解析 API key、不调用模型、不运行工具，也不改写旧会话日志。
///     </para>
///     <para>
///         The offline management entry for the session business database: inspect the migration state, run or resume
///         the explicit migration, back up, verify a backup, and restore a backup. No subcommand resolves API keys,
///         calls a model, runs tools, or rewrites legacy session logs.
///     </para>
/// </summary>
/// <remarks>
///     <para>回退默认仅保全和预览，确认后只发布到独立目录。</para>
///     <para>Rollback preserves and previews by default, publishing only to a separate directory after confirmation.</para>
/// </remarks>
internal static class SessionStoreCommand
{
    /// <summary>
    ///     <para>调度 session store 子命令并返回进程退出码。</para>
    ///     <para>Dispatches the session store subcommand and returns its process exit code.</para>
    /// </summary>
    public static async Task<int> ExecuteAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken) => options.StoreOperation switch
    {
        "status" or "preserve" or "prepare" or "migrate" or "resume" or "abort" or "rollback" =>
            await MaintainAsync(context, options, cancellationToken),
        "backup"  => await BackupAsync(context, options, cancellationToken).ConfigureAwait(false),
        "verify"  => await VerifyAsync(context, options, cancellationToken).ConfigureAwait(false),
        "restore" => await RestoreAsync(context, options, cancellationToken).ConfigureAwait(false),
        _ => throw new InvalidOperationException($"Unknown session store subcommand '{options.StoreOperation}'.")
    };

    /// <summary>
    ///     <para>共享离线维护状态和退出码。</para>
    ///     <para>Shares offline maintenance status and exit codes.</para>
    /// </summary>
    private static async Task<int> MaintainAsync(CommandContext context, CliOptions options, CancellationToken token)
    {
        var service = new SessionContentMaintenance(options.StoreDirectoryPath!, sidebar: options.StoreSidebarPreferencesPath);
        var backup = options.StoreBackupPath!;
        var target = options.StoreOutputPath!;
        var result = options.StoreOperation switch
        {
            "status" => await service.InspectAsync(token),
            "preserve" => await service.PreserveAsync(backup, token),
            "prepare" => await service.PrepareAsync(backup, token),
            "migrate" => await service.MigrateAsync(backup, token),
            "resume" => await service.ResumeAsync(backup, token),
            "abort" => await service.AbortAsync(backup, target, token),
            "rollback" when options.ConfirmRollback =>
                await service.RollbackAsync(backup, target, new(true, "CLI", "Confirmed isolated recovery", PreviewHash: options.PreviewHash), token),
            "rollback" => await service.PrepareRollbackAsync(backup, token),
            _ => throw new InvalidOperationException()
        };
        var output = options.StoreJson
            ? JsonSerializer.Serialize(result, MaintenanceJson.Default.MaintenanceResult)
            : $"{result} backup={result.Evidence?.Backup} trial={result.Evidence?.Trial} " +
              $"snapshot={result.Snapshot} restored={result.Restored}";
        await context.Io.WriteLineAsync(output, token);
        return result.ExitCode;
    }
    /// <summary>
    ///     <para>把业务库备份到 <c>--output</c> 目录并打印备份元数据；不覆盖已存在的备份文件。</para>
    ///     <para>Backs the business database up into the <c>--output</c> directory and prints its metadata without overwriting an existing backup file.</para>
    /// </summary>
    private static async Task<int> BackupAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken)
    {
        var io = context.Io;
        try
        {
            var info = await SessionStoreBackup.CreateAsync(options.StoreDirectoryPath!, options.StoreOutputPath!,
                                                            cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Backup        : {info.Path}", cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Store identity: {info.StoreIdentity}", cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Schema version: {info.SchemaVersion}", cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Length        : {info.LengthBytes} bytes", cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (SessionStoreBackupException ex)
        {
            await io.WriteErrorLineAsync($"Backup failed ({ex.Kind}): {ex.Message}", cancellationToken)
                    .ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    ///     <para>只读校验备份；有效返回 0，缺失、损坏或版本不支持返回 1。</para>
    ///     <para>Read-only verifies a backup; valid returns 0 while missing, damaged, or unsupported returns 1.</para>
    /// </summary>
    private static async Task<int> VerifyAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken)
    {
        var io = context.Io;
        try
        {
            var verification = await SessionStoreBackup.VerifyAsync(options.StoreBackupPath!, cancellationToken)
                                                      .ConfigureAwait(false);
            await io.WriteLineAsync($"Backup        : {Path.Combine(Path.GetFullPath(options.StoreBackupPath!),
                                                                          SessionStoreDatabase.DatabaseFileName)}",
                                    cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Verification  : {verification.Status}", cancellationToken).ConfigureAwait(false);
            if (verification.Detail is { Length: > 0 } detail)
                await io.WriteLineAsync($"Detail        : {detail}", cancellationToken).ConfigureAwait(false);
            if (verification.StoreIdentity is { Length: > 0 } identity)
                await io.WriteLineAsync($"Store identity: {identity}", cancellationToken).ConfigureAwait(false);
            if (verification.SchemaVersion is { } version)
                await io.WriteLineAsync($"Schema version: {version}", cancellationToken).ConfigureAwait(false);
            return verification.Status == SessionStoreBackupVerificationStatus.Valid ? 0 : 1;
        }
        catch (SessionStoreBackupException ex)
        {
            await io.WriteErrorLineAsync($"Backup verification failed ({ex.Kind}): {ex.Message}", cancellationToken)
                    .ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>
    ///     <para>需要 <c>--yes</c> 才把备份恢复到目标 store；成功后打印恢复与恢复前快照路径。</para>
    ///     <para>Restores a backup into the target store only with <c>--yes</c>; on success it prints the restored database and pre-restore snapshot paths.</para>
    /// </summary>
    private static async Task<int> RestoreAsync(
        CommandContext context, CliOptions options, CancellationToken cancellationToken)
    {
        var io        = context.Io;
        var storePath = Path.GetFullPath(options.StoreDirectoryPath!);
        try
        {
            await SessionStoreBackup.RestoreAsync(options.StoreDirectoryPath!, options.StoreBackupPath!,
                                                  cancellationToken).ConfigureAwait(false);
            await io.WriteLineAsync($"Restored      : {SessionStoreDatabase.PathFor(storePath)}", cancellationToken)
                    .ConfigureAwait(false);
            await io.WriteLineAsync("Derived index files were removed for re-derivation; legacy JSON files and the backup " +
                                    "source were left untouched.",
                                    cancellationToken).ConfigureAwait(false);
            return 0;
        }
        catch (SessionStoreBackupException ex)
        {
            await io.WriteErrorLineAsync($"Restore failed ({ex.Kind}): {ex.Message}", cancellationToken)
                    .ConfigureAwait(false);
            return 1;
        }
    }
}
