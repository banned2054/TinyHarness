using System.Text.Json.Serialization;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Persistence;

namespace TinyHarness.Core.Services.Persistence.ContentStore;

internal sealed record MigrationOriginEvidence(string OriginState, string SourceFingerprint);

internal sealed record ImportSourceEvidence(
    string ContentMigrationId, string OrganizationMigrationId, string StoreIdentity, string SourceFingerprint,
    string OriginState = "S2");

internal sealed record MigrationSource(
    string Store, string Organization, string Content, long Epoch, string Fingerprint,
    SortedDictionary<string, string> Files, string[] Deleted, string OrganizationDigest);

internal sealed record MigrationProgress(
    MigrationSource Source, long Sequence, string BatchId, string Digest, long Tail, int Version);

internal sealed record MigrationLocation(long Position, int[] Events);
internal sealed record MigrationPart(long Position, string LegacyId, string Digest, int Count);
internal sealed record MigrationMap(
    long Sequence, string BatchId, string Digest, MigrationLocation[][] Records, MigrationPart[] Parts, string[] Warnings);

internal sealed record SessionLegacyArchiveEntry(
    string SourceRelativePath, string ArchiveRelativePath, bool IsDirectory, long ByteLength, string Sha256);

internal sealed record SessionLegacyArchiveManifest(
    int Version, string ContentMigrationId, string OrganizationMigrationId, string StoreIdentity,
    string OriginalSourceFingerprint, SessionLegacyArchiveEntry[] Entries,
    SessionLegacyRootSnapshot ExpectedRemainingSnapshot);

[JsonSerializable(typeof(MigrationOriginEvidence))]
[JsonSerializable(typeof(ImportSourceEvidence))]
[JsonSerializable(typeof(MigrationProgress))]
[JsonSerializable(typeof(ChatMessage[]))]
[JsonSerializable(typeof(PersistedConversation))]
[JsonSerializable(typeof(SessionImageObservation[]))]
[JsonSerializable(typeof(MigrationMap[]))]
[JsonSerializable(typeof(SessionLegacyArchiveManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                             AllowDuplicateProperties = false, RespectNullableAnnotations = true,
                             RespectRequiredConstructorParameters = true, GenerationMode = JsonSourceGenerationMode.Metadata)]
internal sealed partial class SessionContentMigrationJsonContext : JsonSerializerContext;
