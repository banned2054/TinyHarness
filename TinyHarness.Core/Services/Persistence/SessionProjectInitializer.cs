using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Project;
using TinyHarness.Core.Services.Persistence.ContentStore;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>单次会话归属初始化的结果状态：本次追加绑定、已保持既有绑定、writer 被占用待重试，或读取/追加失败。</para>
///     <para>
///         Per-session ownership-initialization outcomes: newly bound this run, existing binding kept, writer held for a
///         later retry, or a read or append failure.
///     </para>
/// </summary>
public enum SessionProjectBindingStatus
{
    Bound,
    AlreadyBound,
    NoProject,
    Pending,
    Failed
}

/// <summary>
///     <para>一个会话的初始化事实：会话 ID、保存的执行根、结果状态、项目 ID 与不含凭据的失败/待处理原因。</para>
///     <para>
///         One session's initialization fact: session id, saved workspace root, outcome, project id, and a
///         credential-free pending or failure reason.
///     </para>
/// </summary>
public sealed record SessionProjectBindingOutcome(
    string                      SessionId,
    string                      WorkspaceRoot,
    SessionProjectBindingStatus Status,
    string?                     ProjectId,
    string?                     Detail);

/// <summary>
///     <para>本次运行创建或复用的项目事实。</para>
///     <para>A project created or reused by this run.</para>
/// </summary>
public sealed record SessionProjectReference(string ProjectId, string PrimaryRoot);

/// <summary>
///     <para>
///         一次初始化运行的整体结果：是否因取消提前结束、续扫游标与是否还有未检查日志、逐会话事实及本次涉及的项目。
///     </para>
///     <para>
///         The aggregate result of one initialization run: whether it ended early on cancellation, the continuation
///         cursor with whether unexamined logs remain, the per-session facts, and the projects involved this run.
///     </para>
/// </summary>
public sealed record SessionProjectInitializationResult(
    bool                                        Cancelled,
    string?                                     NextCursor,
    bool                                        HasMore,
    IReadOnlyList<SessionProjectBindingOutcome> Outcomes,
    IReadOnlyList<SessionProjectReference>      Projects);

/// <summary>
///     <para>
///         幂等的 SQLite v3 业务库归属初始化服务：有界枚举尚无归属行的未墓碑会话，按保存的执行根创建或复用项目，
///         并在事务内仅缺行时插入归属；不扫描 JSONL、不打开旧写入器，也不同步独立索引。
///     </para>
///     <para>
///         An idempotent initializer for SQLite v3 business placements: it enumerates unplaced, non-tombstoned sessions
///         within a bounded batch, creates or reuses one project per saved execution root, and inserts a placement only
///         when its row is missing inside the transaction; it never scans JSONL, opens legacy writers, or syncs a
///         standalone index.
///     </para>
/// </summary>
public static class SessionProjectInitializer
{
    /// <summary>
    ///     <para>初始化当前 v3 store 的未归属会话：按会话 ID 顺序有界检查，逐条报告读取失败、既有绑定与非法根。</para>
    ///     <para>
    ///         Initializes the v3 store's unplaced sessions: examines them in bounded session-id order, reporting
    ///         per-entry read failures, existing bindings, and invalid roots.
    ///     </para>
    /// </summary>
    /// <param name="storeDirectory">
    ///     <para>受保护会话存储目录。</para>
    ///     <para>The protected session-store directory.</para>
    /// </param>
    /// <param name="afterSessionId">
    ///     <para>续扫游标：仅检查按序大于该 ID 的会话；null 从头开始。</para>
    ///     <para>Continuation cursor: only sessions ordered after this id are examined; null starts from the head.</para>
    /// </param>
    /// <param name="maxSessions">
    ///     <para>本次实际检查的最大会话数；null 不限制，剩余部分由 HasMore/NextCursor 指示。</para>
    ///     <para>
    ///         The maximum number of sessions examined this run; null means no limit, with the remainder indicated by
    ///         HasMore/NextCursor.
    ///     </para>
    /// </param>
    /// <param name="utcNow">
    ///     <para>创建项目时使用的时间；null 使用当前时间。</para>
    ///     <para>The timestamp used when creating projects; null uses the current time.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消本次初始化。</para>
    ///     <para>Cancels this initialization.</para>
    /// </param>
    /// <returns>
    ///     <para>逐会话事实、项目事实、取消标记、续扫游标与剩余指示；未检查的会话不在 Outcomes 中。</para>
    ///     <para>
    ///         Per-session facts, project facts, cancellation, the continuation cursor, and the remaining flag; unexamined
    ///         sessions are absent from Outcomes.
    ///     </para>
    /// </returns>
    public static Task<SessionProjectInitializationResult> InitializeAsync(
        string storeDirectory, string? afterSessionId = null, int? maxSessions = null, DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default) =>
        InitializeAsync(storeDirectory, afterSessionId, maxSessions, utcNow, null, cancellationToken);

    /// <summary>
    ///     <para>只检查调用方给定的会话集合：跳过目录枚举与游标推进，对每个给定会话执行与 InitializeAsync 相同的管线。</para>
    ///     <para>
    ///         Examines only the caller-supplied sessions: directory enumeration and cursor advancement are skipped,
    ///         and every given session runs the same pipeline as InitializeAsync.
    ///     </para>
    /// </summary>
    /// <param name="storeDirectory">
    ///     <para>受保护会话存储目录。</para>
    ///     <para>The protected session-store directory.</para>
    /// </param>
    /// <param name="sessionIds">
    ///     <para>本次检查的会话 ID 集合；允许为空集合（返回空结果），ID 大小写不敏感。</para>
    ///     <para>
    ///         The session ids to examine; an empty set is allowed (an empty result), and ids are case-insensitive.
    ///     </para>
    /// </param>
    /// <param name="utcNow">
    ///     <para>创建项目时使用的时间；null 使用当前时间。</para>
    ///     <para>The timestamp used when creating projects; null uses the current time.</para>
    /// </param>
    /// <param name="cancellationToken">
    ///     <para>取消本次初始化。</para>
    ///     <para>Cancels this initialization.</para>
    /// </param>
    /// <returns>
    ///     <para>逐会话事实、项目事实与取消标记；游标为 null，HasMore 仅在取消留下未处理项时为真。</para>
    ///     <para>
    ///         Per-session facts, project facts, and cancellation; the cursor is null and
    ///         <see cref="SessionProjectInitializationResult.HasMore" /> is true only when cancellation left entries
    ///         unprocessed.
    ///     </para>
    /// </returns>
    public static Task<SessionProjectInitializationResult> InitializeSessionsAsync(
        string            storeDirectory, IReadOnlyList<string> sessionIds, DateTimeOffset? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        foreach (var sessionId in sessionIds)
            if (!SessionStorePaths.IsValidSessionId(sessionId))
                throw new ArgumentException("A session id must contain exactly 32 hexadecimal characters.",
                                            nameof(sessionIds));
        return InitializeAsync(storeDirectory, null, null, utcNow,
                               sessionIds.Distinct(StringComparer.Ordinal).ToArray(), cancellationToken);
    }

    internal static async Task<SessionProjectInitializationResult> InitializeAsync(
        string storeDirectory, string? afterSessionId, int? maxSessions, DateTimeOffset? utcNow,
        IReadOnlyList<string>? restrictToIds, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storeDirectory);
        if (maxSessions is < 1)
            throw new ArgumentOutOfRangeException(nameof(maxSessions),
                                                  "The maximum number of sessions to examine must be at least one.");

        if (cancellationToken.IsCancellationRequested)
            return new SessionProjectInitializationResult(true, afterSessionId, true, [], []);

        var runtime = await SessionStoreRuntime.OpenExistingAsync(storeDirectory, cancellationToken)
                                               .ConfigureAwait(false);
        if (runtime.AccessState != MigrationState.S7 || runtime.IsReadOnly)
            throw new SessionContentStoreException(
                                                    SessionContentErrorCategory.ReadOnly,
                                                    $"Session store '{Path.GetFullPath(storeDirectory)}' is not a writable v3 store ({runtime.AccessState}); ownership initialization refused.");

        var outcomes  = new List<SessionProjectBindingOutcome>();
        var projects  = new List<SessionProjectReference>();
        var cancelled = false;
        var database  = runtime.Database;
        List<string> orderedIds;
        try
        {
            orderedIds = await ListUnplacedIdsAsync(database, restrictToIds, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new SessionProjectInitializationResult(true, afterSessionId, true, [], []);
        }

        var eligible = orderedIds.Where(id => afterSessionId is null ||
                                              string.CompareOrdinal(id, afterSessionId) > 0)
                                 .ToList();
        var examined        = maxSessions is { } limit ? eligible.Take(limit).ToList() : eligible;
        var moreFilesRemain = restrictToIds is null && examined.Count < eligible.Count;
        try
        {
            var candidates = new List<(string SessionId, string WorkspaceRoot)>();
            foreach (var sessionId in examined)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                var detail = await SessionContentIsolatedRuntime
                                  .ReadSessionDetailAsync(database, sessionId, cancellationToken).ConfigureAwait(false);
                if (detail is null)
                {
                    outcomes.Add(new SessionProjectBindingOutcome(sessionId, string.Empty,
                                                                  SessionProjectBindingStatus.Failed, null,
                                                                  "The session disappeared or is tombstoned before it could be read."));
                    continue;
                }

                var placement = await SessionStoreRuntimeOrganization
                                     .GetPlacementAsync(database, sessionId, cancellationToken).ConfigureAwait(false);
                if (placement.State == SessionProjectAssignmentState.Project)
                {
                    outcomes.Add(new SessionProjectBindingOutcome(sessionId, detail.WorkspaceRoot,
                                                                  SessionProjectBindingStatus.AlreadyBound,
                                                                  placement.ProjectId, null));
                    continue;
                }

                if (placement.State == SessionProjectAssignmentState.NoProject)
                {
                    outcomes.Add(new SessionProjectBindingOutcome(sessionId, detail.WorkspaceRoot,
                                                                  SessionProjectBindingStatus.NoProject, null, null));
                    continue;
                }

                if (RootValidationError(storeDirectory, detail.WorkspaceRoot) is { } rootError)
                {
                    outcomes.Add(new SessionProjectBindingOutcome(sessionId, detail.WorkspaceRoot,
                                                                  SessionProjectBindingStatus.Failed, null, rootError));
                    continue;
                }

                candidates.Add((sessionId, detail.WorkspaceRoot));
            }

            var rootComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var group in candidates.GroupBy(candidate => ProjectRoots.Normalize(candidate.WorkspaceRoot),
                                                     rootComparer))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                Project project;
                try
                {
                    // 仅对确有未归属候选的执行根创建或复用项目，且在权威状态复核之前不写入归属。
                    // Create or reuse a project only for roots with actually unplaced candidates, before any placement write.
                    project = await SessionStoreRuntimeOrganization
                                   .GetOrCreateProjectAsync(database, group.Key, utcNow, cancellationToken)
                                   .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is ProjectStoreException or SessionStoreException
                                                                       or SessionContentStoreException or IOException
                                                                       or UnauthorizedAccessException)
                {
                    foreach (var candidate in group)
                        outcomes.Add(new SessionProjectBindingOutcome(candidate.SessionId, candidate.WorkspaceRoot,
                                                                      SessionProjectBindingStatus.Failed, null,
                                                                      ex.Message));
                    continue;
                }

                projects.Add(new SessionProjectReference(project.Id, project.PrimaryRoot));
                foreach (var (sessionId, scannedRoot) in group)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    // 插入前复核权威归属：并发初始化或显式解绑已写入时保留先到者的事实。
                    // Re-check the authoritative placement before inserting so a concurrent initialization or explicit
                    // unassignment wins.
                    var placement = await SessionStoreRuntimeOrganization
                                         .GetPlacementAsync(database, sessionId, cancellationToken).ConfigureAwait(false);
                    if (placement.State == SessionProjectAssignmentState.Project)
                    {
                        outcomes.Add(new SessionProjectBindingOutcome(sessionId, scannedRoot,
                                                                      SessionProjectBindingStatus.AlreadyBound,
                                                                      placement.ProjectId, null));
                        continue;
                    }

                    if (placement.State == SessionProjectAssignmentState.NoProject)
                    {
                        outcomes.Add(new SessionProjectBindingOutcome(sessionId, scannedRoot,
                                                                      SessionProjectBindingStatus.NoProject, null, null));
                        continue;
                    }

                    try
                    {
                        var inserted = await SessionStoreRuntimeOrganization
                                            .TryInitializeProjectPlacementAsync(database, sessionId, project.Id,
                                                                                cancellationToken)
                                            .ConfigureAwait(false);
                        if (inserted)
                        {
                            outcomes.Add(new SessionProjectBindingOutcome(sessionId, scannedRoot,
                                                                          SessionProjectBindingStatus.Bound,
                                                                          project.Id, null));
                            continue;
                        }

                        var final = await SessionStoreRuntimeOrganization
                                         .GetPlacementAsync(database, sessionId, cancellationToken).ConfigureAwait(false);
                        outcomes.Add(final.State switch
                        {
                            SessionProjectAssignmentState.Project => new SessionProjectBindingOutcome(sessionId,
                                     scannedRoot, SessionProjectBindingStatus.AlreadyBound, final.ProjectId, null),
                            SessionProjectAssignmentState.NoProject => new SessionProjectBindingOutcome(sessionId,
                                     scannedRoot, SessionProjectBindingStatus.NoProject, null, null),
                            _ => new SessionProjectBindingOutcome(sessionId, scannedRoot,
                                                                  SessionProjectBindingStatus.Failed, null,
                                                                  "The session still has no placement after an initialization attempt.")
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                    catch (Exception ex) when (ex is SessionStoreException or SessionContentStoreException
                                                                           or IOException
                                                                           or UnauthorizedAccessException)
                    {
                        outcomes.Add(new SessionProjectBindingOutcome(sessionId, scannedRoot,
                                                                      SessionProjectBindingStatus.Failed, null,
                                                                      ex.Message));
                    }
                }
            }

            if (cancellationToken.IsCancellationRequested) cancelled = true;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        var factIds    = outcomes.Select(outcome => outcome.SessionId).ToHashSet(StringComparer.Ordinal);
        var nextCursor = afterSessionId;
        if (restrictToIds is null)
            foreach (var sessionId in examined)
            {
                if (!factIds.Contains(sessionId)) break;
                nextCursor = sessionId;
            }

        var hasUnprocessed = examined.Any(sessionId => !factIds.Contains(sessionId));
        return new SessionProjectInitializationResult(cancelled, nextCursor,
                                                      moreFilesRemain || hasUnprocessed,
                                                      outcomes.OrderBy(outcome => outcome.SessionId,
                                                                       StringComparer.Ordinal).ToArray(),
                                                      projects);
    }

    private static async Task<List<string>> ListUnplacedIdsAsync(
        SessionContentDatabase database, IReadOnlyList<string>? restrictToIds, CancellationToken cancellationToken)
    {
        if (restrictToIds is not null)
            return restrictToIds.Select(id => id.ToLowerInvariant())
                                .Distinct(StringComparer.Ordinal)
                                .OrderBy(id => id, StringComparer.Ordinal)
                                .ToList();

        await using var connection = await database.OpenVerifiedV3ConnectionAsync(cancellationToken)
                                                   .ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT s.session_id
            FROM session s
            LEFT JOIN session_placement p ON p.session_id = s.session_id
            WHERE p.session_id IS NULL
              AND NOT EXISTS (SELECT 1 FROM session_tombstone t WHERE t.session_id = s.session_id)
            ORDER BY s.session_id ASC;
            """;
        var ids = new List<string>();
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>
    ///     <para>校验保存的执行根：空白、相对或无法规范化的根返回错误，不改用进程目录推测。</para>
    ///     <para>
    ///         Validates the saved workspace root: blank, relative, or unnormalizable roots return an error instead of being
    ///         guessed against the process directory.
    ///     </para>
    /// </summary>
    private static string? RootValidationError(string storeDirectory, string workspaceRoot)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return "The session's saved workspace root is empty.";
        if (!Path.IsPathFullyQualified(workspaceRoot))
            return $"The session's saved workspace root '{workspaceRoot}' is not an absolute path; " +
                   "it was not resolved against the process directory.";
        try
        {
            ProjectRoots.Normalize(workspaceRoot);
            SessionStorePaths.ResolveProtected(storeDirectory, workspaceRoot);
        }
        catch (Exception ex) when (ex is ProjectStoreException or SessionStoreException or ArgumentException
                                      or InvalidOperationException or
                                         PathTooLongException or NotSupportedException)
        {
            return $"The session's saved workspace root '{workspaceRoot}' cannot be normalized: {ex.Message}";
        }

        return null;
    }
}
