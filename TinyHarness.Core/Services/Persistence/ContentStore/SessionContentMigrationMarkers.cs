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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? UpgradedForContentMigrationId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? UpgradedUtcMs);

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

    /// <summary>
    ///     <para>保留组织 v1 全部事实并将协议升级为 v2，绑定正文迁移标识。</para>
    ///     <para>Preserves all organization v1 facts and upgrades the marker to v2 bound to the content migration id.</para>
    /// </summary>
    internal static OrganizationMarker UpgradeOrganization(
        OrganizationMarker source, string contentMigrationId, long upgradedUtcMs)
    {
        Require(source.Schema == SessionStoreMigrationMarker.CurrentSchema && IsId(contentMigrationId));
        var effectiveUtc = Math.Max(upgradedUtcMs, source.UpdatedUtcMs);
        CheckTime(source.UpdatedUtcMs, effectiveUtc);
        return source with
        {
            Schema = V2,
            UpgradedForContentMigrationId = contentMigrationId,
            UpgradedUtcMs = effectiveUtc
        };
    }

    internal static async Task WriteOrganizationMarkerAsync(
        string root, OrganizationMarker marker, CancellationToken token)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, MigrationMarkerContext.Default.OrganizationMarker);
        ParseOrganization(bytes);
        await WriteMarkerFileAtomicAsync(root, SessionStoreMigration.MarkerFileName, bytes, token).ConfigureAwait(false);
    }

    internal static async Task WriteContentMarkerAsync(
        string root, ContentAuthorityMarker marker, CancellationToken token, Func<IDisposable?>? pinBeforeReplace = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, MigrationMarkerContext.Default.ContentAuthorityMarker);
        ParseContent(bytes);
        await WriteMarkerFileAtomicAsync(root, ContentFile, bytes, token, pinBeforeReplace).ConfigureAwait(false);
    }

    private static async Task WriteMarkerFileAtomicAsync(
        string root, string fileName, byte[] bytes, CancellationToken token, Func<IDisposable?>? pinBeforeReplace = null)
    {
        var target = SessionContentBackupFiles.Resolve(root, fileName);
        var temp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        // 全程固定 store 根目录并按已校验源句柄原子重命名，消除临时文件与目录被替换的 TOCTOU 窗口。
        using var pins = SessionMigrationReadHandles.PinForPublish(root);
        try
        {
            if (File.Exists(target)) SessionMigrationReadHandles.VerifyTargetRegularFile(target);
            var expectedSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            await using (var stream = SessionContentBackupFiles.NewFile(temp))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
                stream.Flush(true);
            }
            await SessionContentBackupFiles.MoveFileVerifiedByHandleAsync(
                temp, target, expectedSha, bytes.LongLength, replaceIfExists: true, token,
                pinBeforeReplace: pinBeforeReplace).ConfigureAwait(false);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch { /* 保留主错误；残留临时文件由外层核对报告。 */ }
            throw;
        }
    }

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
