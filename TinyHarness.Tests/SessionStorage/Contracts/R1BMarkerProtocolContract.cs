using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core.Services.Persistence;

namespace TinyHarness.Tests.SessionStorage.Contracts;

///     <para>
///         Backup kind distinguishing organization-only DB backups (S2, without legacy JSONL/images), complete
///         authoritative session backups (S7), and fault-preservation snapshots (S3–S5).
///     </para>
/// </summary>
public enum BackupKind
{
    OrganizationOnly,
    AuthoritativeRestorable,
    FaultPreservationSnapshot
}

/// <summary>
///     <para>备份内解析校验后的组织迁移标记语义模型（统一表示真实生产 v1 与冻结 v2 组织标记，禁止以单一布尔替代批次状态）。</para>
///     <para>Validated organization-migration marker model covering real production v1 and frozen v2 markers without replacing batch state with a single boolean.</para>
/// </summary>
public sealed record ValidatedOrgMigrationMarker(
    string                                                                  Schema,
    int                                                                     ProtocolVersion,
    string                                                                  MigrationId,
    string                                                                  StoreIdentity,
    DateTimeOffset                                                          StartedUtc,
    DateTimeOffset                                                          UpdatedUtc,
    IReadOnlyDictionary<SessionStoreMigrationBatch, SessionStoreBatchState> Batches,
    IReadOnlyDictionary<SessionStoreMigrationBatch, string>                 SourceFingerprints,
    string?                                                                 LastError,
    string?                                                                 UpgradedForContentMigrationId,
    DateTimeOffset?                                                         UpgradedUtc)
{
    public bool IsComplete =>
        Batches.Count == SessionStoreMigrationMarker.BatchOrder.Length &&
        SessionStoreMigrationMarker.BatchOrder.All(b =>
            Batches.GetValueOrDefault(b) == SessionStoreBatchState.Switched &&
            !string.IsNullOrWhiteSpace(SourceFingerprints.GetValueOrDefault(b)));
}

/// <summary>
///     <para>未来用于阻断 G1 旧客户端的组织迁移标记 v2 持久化 JSON 文档（camelCase、严格保留原 v1 三批次事实并新增正文迁移关联）。</para>
///     <para>Frozen v2 organization-migration marker JSON document for blocking G1 legacy clients, preserving all v1 batch facts and linking the content migration id.</para>
/// </summary>
public sealed class OrgMigrationMarkerV2Document
{
    public const string CurrentSchema = "tinyharness.session-store-migration/2";

    public string                                     Schema                        { get; set; } = CurrentSchema;
    public string                                     MigrationId                   { get; set; } = string.Empty;
    public string?                                    StoreIdentity                 { get; set; }
    public long                                       StartedUtcMs                  { get; set; }
    public long                                       UpdatedUtcMs                  { get; set; }
    public Dictionary<string, OrgMigrationBatchState> Batches                       { get; set; } = new(StringComparer.Ordinal);
    public string?                                    LastError                     { get; set; }
    public string                                     UpgradedForContentMigrationId { get; set; } = string.Empty;
    public long                                       UpgradedUtcMs                 { get; set; }
}

/// <summary>
///     <para>组织迁移标记 v2 单个批次的持久化状态与来源指纹（与生产 v1 批次字段保持一致）。</para>
///     <para>Per-batch persisted state and source fingerprint for the v2 organization marker, matching production v1 batch fields.</para>
/// </summary>
public sealed class OrgMigrationBatchState
{
    public string  State             { get; set; } = "pending";
    public string? SourceFingerprint { get; set; }
}

/// <summary>
///     <para>正文权威标记持久化 JSON 文档（Schema tinyharness.session-content-authority/1，camelCase，独立保存组织与正文两类迁移身份）。</para>
///     <para>Persisted content-authority marker JSON document (schema tinyharness.session-content-authority/1, camelCase, keeping organization and content migration ids distinct).</para>
/// </summary>
public sealed class ContentAuthorityMarkerDocument
{
    public const string CurrentSchema = "tinyharness.session-content-authority/1";

    public string Schema                  { get; set; } = CurrentSchema;
    public string ContentMigrationId      { get; set; } = string.Empty;
    public string OrganizationMigrationId { get; set; } = string.Empty;
    public string StoreIdentity           { get; set; } = string.Empty;
    public string State                   { get; set; } = string.Empty;
    public int    SqliteSchemaVersion     { get; set; }
    public int    ContentFormatVersion    { get; set; }
    public long   StartedUtcMs            { get; set; }
    public long   UpdatedUtcMs            { get; set; }
}

/// <summary>
///     <para>校验通过的正文权威标记语义模型。</para>
///     <para>Validated content-authority marker semantic model.</para>
/// </summary>
public sealed record ValidatedContentAuthorityMarker(
    string         Schema,
    string         ContentMigrationId,
    string         OrganizationMigrationId,
    string         StoreIdentity,
    string         State,
    int            SqliteSchemaVersion,
    int            ContentFormatVersion,
    DateTimeOffset StartedUtc,
    DateTimeOffset UpdatedUtc);

/// <summary>
///     <para>R1-B 完整备份清单（Schema tinyharness.session-store-backup/2），分别记录组织迁移身份、正文迁移身份、备份用途及标记 SHA-256。</para>
///     <para>R1-B complete backup manifest (schema tinyharness.session-store-backup/2) recording distinct org/content migration ids, backup kind, and marker SHA-256 checksums.</para>
/// </summary>
public sealed record CompleteBackupManifest(
    string                                       BackupFormatVersion,
    string                                       BackupKind,
    string                                       StoreIdentity,
    int                                          SqliteSchemaVersion,
    int                                          SessionContentFormatVersion,
    string                                       DbCutoverState,
    string?                                      OrganizationMigrationId,
    string?                                      ContentMigrationId,
    string?                                      OrgMarkerSha256,
    string?                                      ContentAuthorityMarkerSha256,
    DateTimeOffset                               CreatedUtc,
    string                                       DbSha256,
    long                                         DbByteLength,
    BackupCommitSummary                          CommitSummary,
    IReadOnlyList<BackupAttachmentManifestEntry> Attachments)
{
    public const string CurrentFormatVersion = "tinyharness.session-store-backup/2";
}

/// <summary>
///     <para>测试侧 NativeAOT 兼容的标记与备份清单 JSON 源生成上下文（强制 camelCase、禁止未知属性、禁止重复属性）。</para>
///     <para>Test-side NativeAOT-compatible JSON source generation context for markers and backup manifests (camelCase, disallowing unmapped and duplicate properties).</para>
/// </summary>
[JsonSerializable(typeof(OrgMigrationMarkerV2Document))]
[JsonSerializable(typeof(ContentAuthorityMarkerDocument))]
[JsonSerializable(typeof(CompleteBackupManifest))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false,
    WriteIndented = true,
    GenerationMode = JsonSourceGenerationMode.Metadata | JsonSourceGenerationMode.Serialization)]
internal sealed partial class R1BMarkerJsonContext : JsonSerializerContext;

/// <summary>
///     <para>
///         R1-B 标记协议解析、升级与序列化助手：生产 v1 组织标记直接复用真实生产
///         <see cref="SessionStoreMigration.ReadMarkerAsync" /> 路径校验；v2 组织标记与正文权威标记采用严格
///         camelCase + 禁止重复/未知属性的 NativeAOT 源生成 JSON 解析。
///     </para>
///     <para>
///         R1-B marker protocol parser, promoter, and serializer: delegates production v1 org markers directly to
///         <see cref="SessionStoreMigration.ReadMarkerAsync" />, and validates frozen v2 org and content-authority
///         markers with strict camelCase NativeAOT source-generated JSON deserialization.
///     </para>
/// </summary>
public static class R1BMarkerProtocol
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    ///     <para>从真实生产 v1 组织迁移标记无损升级构造冻结 v2 组织标记文档（保留原迁移身份与全部三批次指纹）。</para>
    ///     <para>Promotes a completed production v1 organization marker to a frozen v2 document while preserving original migration id and all three batch fingerprints.</para>
    /// </summary>
    public static OrgMigrationMarkerV2Document PromoteV1ToV2(
        SessionStoreMigrationMarker v1Marker, string contentMigrationId, DateTimeOffset upgradedUtc)
    {
        ArgumentNullException.ThrowIfNull(v1Marker);
        if (v1Marker.Schema != SessionStoreMigrationMarker.CurrentSchema)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               $"Expected production v1 marker schema, got '{v1Marker.Schema}'.");
        if (!v1Marker.IsComplete)
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "Cannot promote an incomplete v1 organization migration marker to v2.");
        AttachmentPathGuard.RequireValidHex32(v1Marker.StoreIdentity ?? string.Empty, "v1Marker.storeIdentity");
        AttachmentPathGuard.RequireValidHex32(contentMigrationId, nameof(contentMigrationId));

        var batches = new Dictionary<string, OrgMigrationBatchState>(StringComparer.Ordinal);
        foreach (var batch in SessionStoreMigrationMarker.BatchOrder)
        {
            var fp = v1Marker.SourceFingerprints.GetValueOrDefault(batch);
            if (string.IsNullOrWhiteSpace(fp))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"Switched batch '{batch}' is missing its source fingerprint.");
            batches[BatchName(batch)] = new OrgMigrationBatchState
            {
                State             = "switched",
                SourceFingerprint = fp
            };
        }

        var upgradedMs = upgradedUtc.ToUnixTimeMilliseconds();
        var updatedMs  = v1Marker.UpdatedUtc.ToUnixTimeMilliseconds();
        if (upgradedMs < updatedMs)
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               "v2 upgradedUtcMs cannot precede v1 updatedUtcMs.");

        return new OrgMigrationMarkerV2Document
        {
            Schema                        = OrgMigrationMarkerV2Document.CurrentSchema,
            MigrationId                   = v1Marker.MigrationId,
            StoreIdentity                 = v1Marker.StoreIdentity,
            StartedUtcMs                  = v1Marker.StartedUtc.ToUnixTimeMilliseconds(),
            UpdatedUtcMs                  = updatedMs,
            Batches                       = batches,
            LastError                     = v1Marker.LastError,
            UpgradedForContentMigrationId = contentMigrationId,
            UpgradedUtcMs                 = upgradedMs
        };
    }

    public static byte[] SerializeOrgMarkerV2(OrgMigrationMarkerV2Document doc) =>
        JsonSerializer.SerializeToUtf8Bytes(doc, R1BMarkerJsonContext.Default.OrgMigrationMarkerV2Document);

    public static byte[] SerializeContentMarker(ContentAuthorityMarkerDocument doc) =>
        JsonSerializer.SerializeToUtf8Bytes(doc, R1BMarkerJsonContext.Default.ContentAuthorityMarkerDocument);

    public static byte[] SerializeBackupManifest(CompleteBackupManifest manifest) =>
        JsonSerializer.SerializeToUtf8Bytes(manifest, R1BMarkerJsonContext.Default.CompleteBackupManifest);

    public static CompleteBackupManifest DeserializeBackupManifest(byte[] rawBytes)
    {
        var json = DecodeStrictUtf8(rawBytes, "backup manifest");
        try
        {
            return JsonSerializer.Deserialize(json, R1BMarkerJsonContext.Default.CompleteBackupManifest)
                ?? throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                      "Backup manifest JSON must be an object.");
        }
        catch (JsonException ex)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Backup manifest JSON is invalid: {ex.Message}", ex);
        }
    }

    /// <summary>
    ///     <para>
    ///         读取并严格校验目录中的 <c>session-store-migration.json</c>：v1 委托给真实生产
    ///         <see cref="SessionStoreMigration.ReadMarkerAsync" />，v2 按冻结协议解析校验，未知 schema 拒绝为 UnsupportedVersion。
    ///     </para>
    ///     <para>
    ///         Reads and strictly validates <c>session-store-migration.json</c> in a directory: delegates v1 to real
    ///         production <see cref="SessionStoreMigration.ReadMarkerAsync" />, validates v2 strictly, and rejects unknown schemas.
    ///     </para>
    /// </summary>
    public static ValidatedOrgMigrationMarker ReadAndValidateOrgMarkerFromDirectory(
        string markerDirectory, byte[] rawBytes, string expectedStoreIdentity)
    {
        var schema = PeekSchemaString(rawBytes, "organization migration marker");
        if (schema == SessionStoreMigrationMarker.CurrentSchema)
        {
            // 直接复用真实生产读取与验证路径（SessionStoreMigrationStateStore.ReadAsync）。
            var prodRead = SessionStoreMigration.ReadMarkerAsync(markerDirectory, CancellationToken.None)
                                                .GetAwaiter().GetResult();
            if (prodRead.Status != SessionStoreMarkerReadStatus.Present || prodRead.Marker is null)
                throw new StorageContractException(
                    StorageErrorCategory.DataCorruption,
                    $"Production v1 organization marker validation failed ({prodRead.Status}): {prodRead.Detail ?? "unknown"}.");

            var m = prodRead.Marker;
            if (!m.IsComplete)
                throw new StorageContractException(
                    StorageErrorCategory.InconsistentMigrationState,
                    $"Production v1 organization marker '{m.MigrationId}' is not complete (pending: {string.Join(", ", m.PendingBatches)}).");

            if (string.IsNullOrEmpty(m.StoreIdentity))
                throw new StorageContractException(
                    StorageErrorCategory.DataCorruption,
                    "Completed production v1 organization marker is missing storeIdentity.");

            AttachmentPathGuard.RequireValidHex32(m.StoreIdentity, "orgMarker.storeIdentity");
            if (!string.Equals(m.StoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
                throw new StorageContractException(
                    StorageErrorCategory.IdentityOrOwnershipConflict,
                    $"Organization migration marker identity '{m.StoreIdentity}' mismatches expected store '{expectedStoreIdentity}'.");

            return new ValidatedOrgMigrationMarker(
                m.Schema, 1, m.MigrationId, m.StoreIdentity, m.StartedUtc, m.UpdatedUtc,
                m.Batches, m.SourceFingerprints, m.LastError, null, null);
        }

        if (schema == OrgMigrationMarkerV2Document.CurrentSchema)
            return ParseAndValidateOrgMarkerV2(rawBytes, expectedStoreIdentity);

        throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                           $"Unsupported organization migration marker schema '{schema}'.");
    }

    public static ValidatedOrgMigrationMarker ParseAndValidateOrgMarkerV2(byte[] rawBytes, string expectedStoreIdentity)
    {
        var json = DecodeStrictUtf8(rawBytes, "v2 organization migration marker");
        OrgMigrationMarkerV2Document? doc;
        try
        {
            doc = JsonSerializer.Deserialize(json, R1BMarkerJsonContext.Default.OrgMigrationMarkerV2Document);
        }
        catch (JsonException ex)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"v2 organization migration marker JSON is damaged: {ex.Message}", ex);
        }

        if (doc is null)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization migration marker must be a JSON object.");
        if (doc.Schema != OrgMigrationMarkerV2Document.CurrentSchema)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               $"Unsupported v2 organization migration marker schema '{doc.Schema}'.");
        if (!AttachmentPathGuard.IsValidHex32(doc.MigrationId))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization marker requires a 32-hex migrationId.");
        if (!AttachmentPathGuard.IsValidHex32(doc.StoreIdentity))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization marker requires a 32-hex storeIdentity.");
        if (!string.Equals(doc.StoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"v2 organization marker storeIdentity '{doc.StoreIdentity}' mismatches expected '{expectedStoreIdentity}'.");
        if (!AttachmentPathGuard.IsValidHex32(doc.UpgradedForContentMigrationId))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization marker requires a 32-hex upgradedForContentMigrationId.");
        if (doc.StartedUtcMs <= 0 || doc.UpdatedUtcMs <= 0 || doc.UpgradedUtcMs <= 0 ||
            doc.UpdatedUtcMs < doc.StartedUtcMs || doc.UpgradedUtcMs < doc.UpdatedUtcMs)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization marker timestamps are missing or out of order.");

        if (doc.Batches is null || doc.Batches.Count != SessionStoreMigrationMarker.BatchOrder.Length)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "v2 organization marker must contain exactly the three known batches.");

        var batches      = new Dictionary<SessionStoreMigrationBatch, SessionStoreBatchState>();
        var fingerprints = new Dictionary<SessionStoreMigrationBatch, string>();
        foreach (var batch in SessionStoreMigrationMarker.BatchOrder)
        {
            var name = BatchName(batch);
            if (!doc.Batches.TryGetValue(name, out var entry) || entry is null)
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"v2 organization marker is missing required batch '{name}'.");
            if (entry.State == "pending")
                throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                                   $"v2 organization marker batch '{name}' is still pending; v2 requires all org batches switched.");
            if (entry.State != "switched")
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"v2 organization marker batch '{name}' has invalid state '{entry.State}'.");
            if (string.IsNullOrWhiteSpace(entry.SourceFingerprint))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"v2 organization marker switched batch '{name}' is missing sourceFingerprint.");

            batches[batch]      = SessionStoreBatchState.Switched;
            fingerprints[batch] = entry.SourceFingerprint;
        }

        return new ValidatedOrgMigrationMarker(
            doc.Schema, 2, doc.MigrationId, doc.StoreIdentity!,
            DateTimeOffset.FromUnixTimeMilliseconds(doc.StartedUtcMs),
            DateTimeOffset.FromUnixTimeMilliseconds(doc.UpdatedUtcMs),
            batches, fingerprints, doc.LastError,
            doc.UpgradedForContentMigrationId,
            DateTimeOffset.FromUnixTimeMilliseconds(doc.UpgradedUtcMs));
    }

    public static ValidatedContentAuthorityMarker ParseAndValidateContentMarker(
        byte[] rawBytes, string expectedStoreIdentity, int expectedSchemaVersion, int expectedContentFormatVersion)
    {
        var schema = PeekSchemaString(rawBytes, "content authority marker");
        if (schema != ContentAuthorityMarkerDocument.CurrentSchema)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               $"Unsupported content authority marker schema '{schema}'.");

        var json = DecodeStrictUtf8(rawBytes, "content authority marker");
        ContentAuthorityMarkerDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize(json, R1BMarkerJsonContext.Default.ContentAuthorityMarkerDocument);
        }
        catch (JsonException ex)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"Content authority marker JSON is damaged: {ex.Message}", ex);
        }

        if (doc is null)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Content authority marker must be a JSON object.");
        if (!AttachmentPathGuard.IsValidHex32(doc.ContentMigrationId))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Content authority marker requires a 32-hex contentMigrationId.");
        if (!AttachmentPathGuard.IsValidHex32(doc.OrganizationMigrationId))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Content authority marker requires a 32-hex organizationMigrationId.");
        if (!AttachmentPathGuard.IsValidHex32(doc.StoreIdentity))
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Content authority marker requires a 32-hex storeIdentity.");
        if (!string.Equals(doc.StoreIdentity, expectedStoreIdentity, StringComparison.Ordinal))
            throw new StorageContractException(StorageErrorCategory.IdentityOrOwnershipConflict,
                                               $"Content authority marker storeIdentity '{doc.StoreIdentity}' mismatches expected '{expectedStoreIdentity}'.");
        if (doc.SqliteSchemaVersion != expectedSchemaVersion ||
            doc.ContentFormatVersion != expectedContentFormatVersion)
            throw new StorageContractException(StorageErrorCategory.UnsupportedVersion,
                                               "Content authority marker version contradicts backup database version.");
        if (doc.State is not ("Importing" or "Switching" or "Completed"))
            throw new StorageContractException(StorageErrorCategory.InconsistentMigrationState,
                                               $"Invalid content authority marker state '{doc.State}'.");
        if (doc.StartedUtcMs <= 0 || doc.UpdatedUtcMs <= 0 || doc.UpdatedUtcMs < doc.StartedUtcMs)
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               "Content authority marker timestamps are missing or out of order.");

        return new ValidatedContentAuthorityMarker(
            doc.Schema, doc.ContentMigrationId, doc.OrganizationMigrationId, doc.StoreIdentity,
            doc.State, doc.SqliteSchemaVersion, doc.ContentFormatVersion,
            DateTimeOffset.FromUnixTimeMilliseconds(doc.StartedUtcMs),
            DateTimeOffset.FromUnixTimeMilliseconds(doc.UpdatedUtcMs));
    }

    private static string DecodeStrictUtf8(byte[] rawBytes, string label)
    {
        if (rawBytes.Length == 0)
            throw new StorageContractException(StorageErrorCategory.DataCorruption, $"{label} is empty.");
        string json;
        try
        {
            json = StrictUtf8.GetString(rawBytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"{label} is not valid UTF-8: {ex.Message}", ex);
        }

        if (json.Length > 0 && json[0] == '\uFEFF') json = json[1..];
        return json;
    }

    private static string PeekSchemaString(byte[] rawBytes, string label)
    {
        var json = DecodeStrictUtf8(rawBytes, label);
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new StorageContractException(StorageErrorCategory.DataCorruption, $"{label} must be a JSON object.");

            string? schema = null;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "schema", StringComparison.Ordinal)) continue;
                if (schema is not null)
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"{label} contains duplicate 'schema' property.");
                if (prop.Value.ValueKind != JsonValueKind.String)
                    throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                       $"{label} 'schema' property must be a string.");
                schema = prop.Value.GetString();
            }

            if (string.IsNullOrWhiteSpace(schema))
                throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                                   $"{label} is missing required 'schema' string property.");
            return schema;
        }
        catch (JsonException ex)
        {
            throw new StorageContractException(StorageErrorCategory.DataCorruption,
                                               $"{label} JSON is damaged: {ex.Message}", ex);
        }
    }

    private static string BatchName(SessionStoreMigrationBatch batch) => batch switch
    {
        SessionStoreMigrationBatch.OrganizationState => "organizationState",
        SessionStoreMigrationBatch.ProjectCatalog    => "projectCatalog",
        SessionStoreMigrationBatch.SessionPlacement  => "sessionPlacement",
        _ => throw new ArgumentOutOfRangeException(nameof(batch))
    };
}
