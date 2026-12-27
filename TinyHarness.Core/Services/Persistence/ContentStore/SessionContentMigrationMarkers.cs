using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Error = TinyHarness.Core.Services.Persistence.ContentStore.SessionContentErrorCategory;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

/// <summary>
///     <para>保留每批原始状态与来源指纹。</para>
///     <para>Preserves the state and source fingerprint of each batch.</para>
/// </summary>
internal sealed record OrganizationBatch(string State, string SourceFingerprint);

/// <summary>
///     <para>记录三批次事实和可选的正文升级关联。</para>
///     <para>Records the three batches and optional content upgrade link.</para>
/// </summary>
internal sealed record OrganizationMarker(
    string Schema, string MigrationId, string StoreIdentity, long StartedUtcMs, long UpdatedUtcMs,
    ImmutableDictionary<string, OrganizationBatch> Batches, string? LastError,
    string? UpgradedForContentMigrationId, long? UpgradedUtcMs);

/// <summary>
///     <para>分别记录两类迁移身份及完成时的旧根快照。</para>
///     <para>Keeps both migration identities and the legacy snapshot at completion.</para>
/// </summary>
internal sealed record ContentAuthorityMarker(
    string Schema, string ContentMigrationId, string OrganizationMigrationId, string StoreIdentity,
    string State, int SqliteSchemaVersion, int ContentFormatVersion, long StartedUtcMs, long UpdatedUtcMs,
    SessionLegacyRootSnapshot? LegacyRootSnapshot);

/// <summary>
///     <para>严格读取隔离诊断使用的标记。</para>
///     <para>Reads strict markers for isolated diagnostics.</para>
/// </summary>
[JsonSerializable(typeof(OrganizationMarker))]
[JsonSerializable(typeof(ContentAuthorityMarker))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                             AllowDuplicateProperties = false, GenerationMode = JsonSourceGenerationMode.Metadata)]
internal sealed partial class MigrationMarkerContext : JsonSerializerContext;

/// <summary>
///     <para>仅接受组织迁移已完成的来源。</para>
///     <para>Accepts only sources with completed organization migration.</para>
/// </summary>
internal static class SessionContentMigrationMarkers
{
    internal const int MaxMarkerBytes = 4 * 1024 * 1024;
    internal const int MaxSnapshotEntries = 16_384;
    internal const string V2 = "tinyharness.session-store-migration/2";
    internal const string ContentSchema = "tinyharness.session-content-authority/1";
    internal const string ContentFile = "session-content-authority.json";

    /// <summary>
    ///     <para>按协议版本检查升级字段及三批次指纹。</para>
    ///     <para>Checks upgrade fields and all three fingerprints by version.</para>
    /// </summary>
    internal static OrganizationMarker ParseOrganization(ReadOnlySpan<byte> bytes)
    {
        var marker = Read(bytes, MigrationMarkerContext.Default.OrganizationMarker, out var hasUpgrade);
        Require(marker.Schema is SessionStoreMigrationMarker.CurrentSchema or V2, Error.UnsupportedVersion);
        Require(IsId(marker.StoreIdentity) && IsId(marker.MigrationId));
        CheckTime(marker.StartedUtcMs, marker.UpdatedUtcMs);
        if (marker.Schema == V2)
        {
            Require(IsId(marker.UpgradedForContentMigrationId));
            CheckTime(marker.UpdatedUtcMs, marker.UpgradedUtcMs ?? 0);
        }
        else
            Require(!hasUpgrade);

        Require(marker.Batches is { Count: 3 });
        foreach (var name in new[] { "organizationState", "projectCatalog", "sessionPlacement" })
        {
            Require(marker.Batches.TryGetValue(name, out var batch) && batch is not null);
            Require(batch!.State == "switched", batch.State == "pending" ? Error.InconsistentMigrationState : Error.DataCorruption);
            Require(!string.IsNullOrWhiteSpace(batch.SourceFingerprint));
        }
        return marker;
    }

    /// <summary>
    ///     <para>完成标记必须附有可核验的旧根快照。</para>
    ///     <para>Requires a verifiable legacy snapshot on completed markers.</para>
    /// </summary>
    internal static ContentAuthorityMarker ParseContent(ReadOnlySpan<byte> bytes)
    {
        var marker = Read(bytes, MigrationMarkerContext.Default.ContentAuthorityMarker, out _);
        Require(marker.Schema == ContentSchema && marker.SqliteSchemaVersion == 3 && marker.ContentFormatVersion == 1,
                Error.UnsupportedVersion);
        Require(IsId(marker.ContentMigrationId) && IsId(marker.OrganizationMigrationId) && IsId(marker.StoreIdentity));
        CheckTime(marker.StartedUtcMs, marker.UpdatedUtcMs);
        Require(marker.State is "Importing" or "Switching" or "Completed", Error.InconsistentMigrationState);
        Require((marker.State == "Completed") == (marker.LegacyRootSnapshot is not null));
        marker.LegacyRootSnapshot?.Validate();
        return marker;
    }

    internal static bool IsId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    private static void CheckTime(long start, long end) =>
        Require(start > 0 && start <= end && end <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds());

    internal static void Require(bool valid, Error error = Error.DataCorruption)
    {
        if (!valid) throw new SessionContentStoreException(error, "Migration evidence failed validation.");
    }

    private static T Read<T>(ReadOnlySpan<byte> bytes, JsonTypeInfo<T> type, out bool hasUpgrade) where T : class
    {
        try
        {
            Require(bytes.Length <= MaxMarkerBytes, Error.BudgetExceeded);
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            _ = new UTF8Encoding(false, true).GetCharCount(bytes);
            var reader = new Utf8JsonReader(bytes);
            hasUpgrade = false;
            var count = 0;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                if (reader.CurrentDepth == 1 &&
                    (reader.ValueTextEquals("upgradedForContentMigrationId") || reader.ValueTextEquals("upgradedUtcMs")))
                    hasUpgrade = true;
                // 正文协议中第三层属性仅允许旧根快照的路径。
                if (typeof(T) == typeof(ContentAuthorityMarker) && reader.CurrentDepth == 3)
                    Require(++count <= MaxSnapshotEntries, Error.BudgetExceeded);
            }
            return JsonSerializer.Deserialize(bytes, type) ?? throw new JsonException();
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            throw new SessionContentStoreException(Error.DataCorruption, "Invalid migration marker.", ex);
        }
    }
}
