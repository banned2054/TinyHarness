using TinyHarness.Core.Models.Permissions;
using TinyHarness.Core.Models.Persistence;
using TinyHarness.Core.Models.Session;

namespace TinyHarness.Core.Services.Persistence;

/// <summary>
///     <para>Desktop 首屏使用的轻量元数据投影，不携带完整对话正文。</para>
///     <para>The lightweight metadata projection used by the Desktop first screen, without full conversation bodies.</para>
/// </summary>
internal sealed record SessionCatalogMetadata
{
    public string                          SessionId              { get; init; } = string.Empty;
    public SessionTitle                    Title                  { get; init; } = new();
    public string                          WorkspaceRoot          { get; init; } = string.Empty;
    public string?                         ProjectId              { get; init; }
    public SessionProjectAssignmentState   ProjectAssignmentState { get; init; }
    public SessionModelIdentity?           Model                  { get; init; }
    public IReadOnlyList<SessionModelSelection> ModelSelections   { get; init; } = [];

    /// <summary>
    ///     <para>最新的模型选择；与严格恢复的 <see cref="PersistedSession.ModelSelection" /> 语义一致。</para>
    ///     <para>The latest model selection; matches the strict recovery's <see cref="PersistedSession.ModelSelection" /> semantics.</para>
    /// </summary>
    public SessionModelSelection? ModelSelection => ModelSelections.LastOrDefault();
    public LegacyPermissionSelection?      PermissionSelection    { get; init; }
    public SessionPermissionSelectionV2?   PermissionSelectionV2  { get; init; }
    public PermissionMigrationRecord?      PermissionMigration    { get; init; }
    public DateTimeOffset                  CreatedUtc             { get; init; }
    public long                            CommitSequence         { get; init; }
    public bool                            HasHistoricalRuns      { get; init; }
    public string?                         LastRunError           { get; init; }
    public IReadOnlyList<SessionRunRevision> RunRevisions         { get; init; } = [];
    public IReadOnlyList<KeyValuePair<Guid, SessionImageInputFact>> ImageInputs { get; init; } = [];
    public IReadOnlyList<SessionImageObservation> ImageObservations { get; init; } = [];
    public IReadOnlyList<SessionWorkItem> WorkItems { get; init; } = [];
}

/// <summary>
///     <para>一次运行及其模型选择修订号，用于恢复历史 Run 标签。</para>
///     <para>One run and its model-selection revision, used to restore historical run labels.</para>
/// </summary>
internal sealed record SessionRunRevision(string RunId, long? ModelSelectionRevision);
