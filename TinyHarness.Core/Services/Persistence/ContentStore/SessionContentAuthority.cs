using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using static TinyHarness.Core.Services.Persistence.ContentStore.MigrationOperation;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>表示经过结构校验的库内事实。</para>
///     <para>Represents database facts after structural verification.</para>
/// </summary>
internal sealed record MigrationDatabase(
    int Version, string StoreIdentity, string MigrationId, string Cutover, string? ContentId, string? SourceFingerprint);

/// <summary>
///     <para>组织、正文标记与库内状态的组合。</para>
///     <para>Combines organization, content marker and database state.</para>
/// </summary>
internal enum MigrationState { S1, S2, S3, S4, S5, S6, S7, S8, S9 }

/// <summary>
///     <para>区分常规访问、显式续作和备份用途。</para>
///     <para>Separates ordinary access, explicit recovery and backup purposes.</para>
/// </summary>
[Flags]
internal enum MigrationOperation
{
    Diagnose = 1, ReadLegacy = 2, WriteLegacy = 4, Organize = 8, Import = 16, Resume = 32,
    VerifySwitch = 64, FinishMarker = 128, Restore = 256, ReadContent = 512, WriteContent = 1024,
    OrganizationBackup = 2048, PreserveFault = 4096, Backup = 8192, RollbackAfterVerification = 16384
}

/// <summary>
///     <para>描述协议允许的操作，执行前仍须独立授权和互斥。</para>
///     <para>Describes protocol permissions subject to authorization and locking.</para>
/// </summary>
internal sealed record SessionContentAuthority(MigrationState State, MigrationOperation Allowed, string? Reason)
{
    internal static readonly SessionContentAuthority Invalid = new(MigrationState.S9, Diagnose, "InconsistentMigrationState");

    /// <summary>
    ///     <para>根据已解析的独立证据判定权威，缺库与损坏必须区分。</para>
    ///     <para>Evaluates validated evidence, distinguishing an absent store from damage.</para>
    /// </summary>
    internal static SessionContentAuthority Evaluate(
        OrganizationMarker? org, ContentAuthorityMarker? content, MigrationDatabase? db, SessionLegacyRootSnapshot current)
    {
        if (org is null)
            return db is null && content is null
                ? new(MigrationState.S1, Diagnose | ReadLegacy | WriteLegacy | Organize, null)
                : Invalid;

        var upgraded = org.Schema == V2;
        if (content != null && (content.OrganizationMigrationId != org.MigrationId ||
                                content.StoreIdentity != org.StoreIdentity ||
                                content.SqliteSchemaVersion != 3 ||
                                content.ContentFormatVersion != 1 ||
                                (content.State == "Completed") != (content.LegacyRootSnapshot != null)) ||
            upgraded && (content is null || org.UpgradedForContentMigrationId != content.ContentMigrationId))
            return Invalid;

        if (db != null)
        {
            if (db.StoreIdentity != org.StoreIdentity || db.MigrationId != org.MigrationId ||
                db.Version is not (2 or 3) || db.Version == 2 && db.Cutover != "None" ||
                db.Cutover is not ("None" or "Importing" or "Switching" or "Completed"))
                return Invalid;

            if (db.Cutover == "None")
            {
                if (db.ContentId != null || db.SourceFingerprint != null) return Invalid;
            }
            else if (content is null || db.ContentId != content.ContentMigrationId ||
                     db.SourceFingerprint is not { Length: 64 } || !db.SourceFingerprint.All(char.IsAsciiHexDigitLower))
                return Invalid;
        }

        if (content?.State == "Completed" && db?.Cutover != "Completed")
            return new(MigrationState.S6, Diagnose | Restore, "MatchingBackupRequired");
        if (db is null) return Invalid;
        if (db.Cutover is "Importing" or "Switching" && db.SourceFingerprint != current.Fingerprint())
            return Invalid;

        return (upgraded, content?.State, db.Cutover) switch
        {
            (false, null, "None") =>
                new(MigrationState.S2, Diagnose | ReadLegacy | WriteLegacy | Import | OrganizationBackup, null),
            (false, "Importing", "None" or "Importing") =>
                new(MigrationState.S3, Diagnose | Resume | PreserveFault | RollbackAfterVerification, "ImportInProgress"),
            (false, "Switching", "Importing" or "Switching") =>
                new(MigrationState.S4, Diagnose | VerifySwitch | PreserveFault | RollbackAfterVerification, "SwitchInProgress"),
            (_, "Switching", "Completed") =>
                new(MigrationState.S5, Diagnose | FinishMarker | PreserveFault, "ExternalCompletionRequired"),
            (true, "Completed", "Completed") when content.LegacyRootSnapshot != null =>
                content.LegacyRootSnapshot.Compare(current).IsEmpty
                    ? new(MigrationState.S7, Diagnose | ReadContent | WriteContent | Backup, null)
                    : new(MigrationState.S8, Diagnose | ReadContent | Backup, "LegacySourceModifiedAfterCutover"),
            _ => Invalid
        };
    }
}
