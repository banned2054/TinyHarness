using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Services.Session;

namespace TinyHarness.Core.Models.Persistence;

internal sealed record SessionImageObservation(
    string Schema, Guid Id, string RunId, string? ToolCallId, string Key, string Profile, string Model,
    string Endpoint, string Protocol, ImageObservationReference[] Images, string Question, string? Background,
    string SourceText, ImageObservationStatus Status, string Output)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? McpMapping { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? McpInvocationId { get; init; }

    internal const string Kind = "image-observation";
    internal const string SchemaName = "tinyharness.image-observation/1";
    internal const int MaxOutput = 4096;
    internal const int MaxToolCallIdLength = 1024;

    internal SessionLogRecord ToRecord() =>
        new(string.Empty, Kind, JsonSerializer.SerializeToElement(this, ImageObservationJsonContext.Default.SessionImageObservation));

    internal static SessionImageObservation Read(JsonElement payload)
    {
        var observation = payload.Deserialize(ImageObservationJsonContext.Default.SessionImageObservation);
        if (observation is null ||
            observation.Schema != SchemaName ||
            observation.Id == Guid.Empty ||
            string.IsNullOrWhiteSpace(observation.RunId) ||
            observation.ToolCallId is { Length: 0 or > MaxToolCallIdLength } ||
            !IsDigest(observation.Key) ||
            string.IsNullOrWhiteSpace(observation.Profile) ||
            string.IsNullOrWhiteSpace(observation.Model) ||
            !ValidTarget(observation) ||
            observation.Images is not { Length: >= 1 and <= 8 } ||
            observation.Images.Any(image => image is null ||
                                            image.InputId == Guid.Empty || image.ImageId == Guid.Empty ||
                                            image.Number <= 0 || !IsDigest(image.Sha256)) ||
            observation.Images.Select(image => (image.InputId, image.ImageId)).Distinct().Count() != observation.Images.Length ||
            observation.Question is not { Length: <= ImageObservationSelection.MaxQuestion } ||
            observation.Background is { Length: > ImageObservationSelection.MaxBackground } ||
            observation.SourceText is not { Length: <= ImageObservationSelection.MaxSourceText } ||
            !Enum.IsDefined(observation.Status) ||
            (observation.Status == ImageObservationStatus.Unread
                ? observation.Question.Length != 0 || observation.ToolCallId is not null
                : string.IsNullOrWhiteSpace(observation.Question)) ||
            observation.Output is not { Length: > 0 and <= MaxOutput })
            throw new InvalidDataException("Invalid image observation record.");

        return observation;

        static bool ValidTarget(SessionImageObservation value) =>
            value.Protocol == "mcp"
                ? value.McpMapping is "image-v1" or "images-v1" &&
                  (value.Endpoint == string.Empty && value.Status is ImageObservationStatus.Unread or ImageObservationStatus.NotDispatched ||
                   Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var destination) &&
                   destination.Scheme is "http" or "https" or "stdio" &&
                   string.IsNullOrEmpty(destination.UserInfo + destination.Query + destination.Fragment))
                : value.McpMapping is null && value.McpInvocationId is null &&
                  value.Protocol is "chat-completions" or "responses" &&
                  Uri.TryCreate(value.Endpoint, UriKind.Absolute, out var endpoint) &&
                  endpoint.Scheme is "http" or "https";

        static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);
    }
}

internal sealed record ImageObservationReference(Guid InputId, Guid ImageId, int Number, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionImageObservation))]
internal sealed partial class ImageObservationJsonContext : JsonSerializerContext;
