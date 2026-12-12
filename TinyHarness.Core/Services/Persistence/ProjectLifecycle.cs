using TinyHarness.Core.Exceptions;
using TinyHarness.Core.Models.Project;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>在目录册锁或数据库事务内判定已有项目的修订变更。</para>
///     <para>Determines revision transitions of an existing project under a catalog lock or database transaction.</para>
/// </summary>
internal static class ProjectLifecycle
{
    internal static Project Rename(
        Project project, string name, long expectedRevision, DateTimeOffset? utcNow, string? filePath = null)
    {
        if (project.IsDeleting)
            throw new ProjectStoreException($"Project '{project.Id}' is being deleted and cannot be renamed.");
        if (project.Revision != expectedRevision)
            throw new ProjectStoreException($"{Describe(project, filePath)} changed while it was being edited " +
                                            $"(stored revision {project.Revision}, expected {expectedRevision}); reload it and retry.");

        return project with
        {
            Name = name,
            Revision = project.Revision + 1,
            UpdatedUtc = utcNow ?? DateTimeOffset.UtcNow
        };
    }

    /// <summary>
    ///     <para>已标记的项目返回原实例以便继续解绑；首次标记才检查预期修订。</para>
    ///     <para>Returns the original instance when already marked so unassignment can resume. Only a new marker checks the expected revision.</para>
    /// </summary>
    internal static Project BeginDeletion(
        Project project, long expectedRevision, DateTimeOffset? utcNow, string? filePath = null)
    {
        if (project.IsDeleting) return project;
        if (project.Revision != expectedRevision)
            throw new ProjectStoreException($"{Describe(project, filePath)} changed while deletion was being confirmed " +
                                            $"(stored revision {project.Revision}, expected {expectedRevision}); reload it and retry.");

        return project with
        {
            IsDeleting = true,
            Revision = project.Revision + 1,
            UpdatedUtc = utcNow ?? DateTimeOffset.UtcNow
        };
    }

    internal static void EnsureDeletionCanComplete(Project project, long expectedRevision, string? filePath = null)
    {
        if (!project.IsDeleting)
            throw new ProjectStoreException($"Project '{project.Id}' is not marked for deletion.");
        if (project.Revision != expectedRevision)
            throw new ProjectStoreException($"{Describe(project, filePath)} changed while deletion was being completed " +
                                            $"(stored revision {project.Revision}, expected {expectedRevision}); reload and retry.");
    }

    private static string Describe(Project project, string? filePath) =>
        filePath is null ? $"Project '{project.Id}'" : $"Project '{project.Id}' in '{filePath}'";
}
