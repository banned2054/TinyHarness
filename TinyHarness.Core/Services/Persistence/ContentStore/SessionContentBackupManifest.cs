using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using static TinyHarness.Core.Services.Persistence.ContentStore.SessionContentMigrationMarkers;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal enum BackupKind { OrganizationOnly, FaultPreservationSnapshot, AuthoritativeRestorable, DriftedReadOnlySnapshot }

internal sealed record BackupEntry(string Path, string Type, long Length, string Sha256);

internal sealed record LegacyManifest(
    int Version, string State, string SourceFingerprint, BackupEntry[] Files);

/// <summary>
///     <para>清单只用于对账，恢复权限由库和标记共同决定。</para>
///     <para>The manifest supports reconciliation. Database and markers determine restore eligibility.</para>
/// </summary>
internal sealed record SessionContentBackupManifest(
    string Schema, string BackupKind, string StoreIdentity, string OrganizationMigrationId,
    string? ContentMigrationId, int SchemaVersion, SessionLegacyRootSnapshot Legacy, BackupEntry[] Files);

[JsonSerializable(typeof(LegacyManifest))]
[JsonSerializable(typeof(SessionContentBackupManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                             AllowDuplicateProperties = false, RespectNullableAnnotations = true,
                             RespectRequiredConstructorParameters = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
internal sealed partial class BackupJson : JsonSerializerContext
{
    internal const string LegacyName = "legacy-manifest.json";
    internal const string Name = "backup-manifest.json";
    internal const string Schema = "tinyharness.session-store-backup/2";

    internal static async Task<T> ReadAsync<T>(string root, string name, JsonTypeInfo<T> type, CancellationToken token)
        where T : class
    {
        await using var file = SessionMigrationReadHandles.Read(SessionContentBackupFiles.Resolve(root, name));
        Require(file.Length <= 32 * 1024 * 1024, Error.BudgetExceeded);
        try
        {
            return await JsonSerializer.DeserializeAsync(file, type, token).ConfigureAwait(false) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new SessionContentStoreException(Error.DataCorruption, "Invalid backup manifest.", ex);
        }
    }

    internal static async Task WriteAsync<T>(
        string root, string name, T manifest, JsonTypeInfo<T> type, CancellationToken token)
    {
        await using var file = SessionContentBackupFiles.NewFile(SessionContentBackupFiles.Resolve(root, name));
        await JsonSerializer.SerializeAsync(file, manifest, type, token).ConfigureAwait(false);
        await file.FlushAsync(token).ConfigureAwait(false);
        file.Flush(true);
    }
}
