using System.Text.Json;
using System.Text.Json.Nodes;
using TinyHarness.Core.Models.Configuration;

namespace TinyHarness.Core.Services.ChatCompletions.Configuration;

public static partial class UserConfigStore
{
    private static MediaSettings? BindMediaSettings(JsonElement settings)
    {
        if (!settings.TryGetProperty("media", out var media) || media.ValueKind == JsonValueKind.Null) return null;
        if (media.ValueKind != JsonValueKind.Object)
            return Invalid(media, "settings.media must be an object.", wholeSection: true);
        if (!media.TryGetProperty("image", out var image) || image.ValueKind == JsonValueKind.Null) return null;
        if (image.ValueKind != JsonValueKind.Object || !HasOnly(image, "backend", "timing", "model", "mcp"))
            return Invalid(image, "settings.media.image must contain only backend, timing and one backend target.");

        var backend = Read(image, "backend") switch
        {
            "disabled" => ImageAssistanceBackend.Disabled,
            "model" => ImageAssistanceBackend.Model,
            "mcp" => ImageAssistanceBackend.Mcp,
            _ => (ImageAssistanceBackend?)null
        };
        var timing = (image.TryGetProperty("timing", out _) ? Read(image, "timing") : "auto") switch
        {
            "auto" => ImageAssistanceTiming.Auto,
            "onDemand" => ImageAssistanceTiming.OnDemand,
            "preRead" => ImageAssistanceTiming.PreRead,
            _ => (ImageAssistanceTiming?)null
        };
        if (backend is null || timing is null)
            return Invalid(image, "Unknown image assistance backend or timing.");

        ImageAssistanceModel? target = null;
        var hasModel = image.TryGetProperty("model", out var model) && model.ValueKind != JsonValueKind.Null;
        if (backend == ImageAssistanceBackend.Model)
        {
            if (!hasModel ||
                model.ValueKind != JsonValueKind.Object ||
                !HasOnly(model, "profile", "id") ||
                Read(model, "profile") is not { } profile ||
                Read(model, "id") is not { } id)
                return Invalid(image, "Image assistance requires an explicit model profile and ID.");
            target = new ImageAssistanceModel(profile, id);
        }
        else if (hasModel)
            return Invalid(image, "This image backend cannot specify a model.");

        ImageAssistanceMcp? mcp = null;
        var hasMcp = image.TryGetProperty("mcp", out var server) && server.ValueKind != JsonValueKind.Null;
        if (backend == ImageAssistanceBackend.Mcp)
        {
            if (!hasMcp ||
                server.ValueKind != JsonValueKind.Object ||
                !HasOnly(server, "serverId", "tool", "mapping") ||
                Read(server, "serverId") is not { } serverId ||
                Read(server, "tool") is not { } tool ||
                Read(server, "mapping") is not ("image-v1" or "images-v1"))
                return Invalid(image, "Image assistance requires an MCP server ID, tool and supported mapping.");
            mcp = new ImageAssistanceMcp(serverId, tool, Read(server, "mapping")!);
        }
        else if (hasMcp)
            return Invalid(image, "This image backend cannot specify an MCP target.");

        return new MediaSettings { Image = new() { Backend = backend.Value, Timing = timing.Value, Model = target, Mcp = mcp } };

        static string? Read(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

        static bool HasOnly(JsonElement obj, params string[] fields)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            return obj.EnumerateObject().All(entry => fields.Contains(entry.Name) && seen.Add(entry.Name));
        }

        static MediaSettings Invalid(JsonElement value, string error, bool wholeSection = false) => new()
        {
            RejectedJson = wholeSection ? value.GetRawText() : null,
            Image = new ImageAssistanceSettings
            {
                ConfigurationError = error,
                RejectedJson = wholeSection ? null : value.GetRawText()
            }
        };
    }

    private static JsonNode? WriteMediaSettings(MediaSettings media) =>
        media.RejectedJson is { } rejected ? JsonNode.Parse(rejected) :
        new JsonObject { ["image"] = media.Image is { } image ? WriteImageAssistance(image) : null };

    private static JsonNode? WriteImageAssistance(ImageAssistanceSettings image)
    {
        if (image.RejectedJson is { } rejected) return JsonNode.Parse(rejected);
        if (image.Backend == ImageAssistanceBackend.Mcp &&
            (image.Model is not null || image.Mcp is not { Mapping: "image-v1" or "images-v1" } selected ||
             string.IsNullOrWhiteSpace(selected.ServerId) || string.IsNullOrWhiteSpace(selected.Tool)) ||
            image.Backend != ImageAssistanceBackend.Mcp && image.Mcp is not null)
            throw new InvalidDataException("The selected MCP image backend and target are inconsistent.");
        var node = new JsonObject
        {
            ["backend"] = image.Backend switch
            {
                ImageAssistanceBackend.Disabled => "disabled",
                ImageAssistanceBackend.Model => "model",
                ImageAssistanceBackend.Mcp => "mcp",
                _ => throw new InvalidDataException("Unknown image assistance backend.")
            },
            ["timing"] = image.Timing switch
            {
                ImageAssistanceTiming.Auto => "auto",
                ImageAssistanceTiming.OnDemand => "onDemand",
                ImageAssistanceTiming.PreRead => "preRead",
                _ => throw new InvalidDataException("Unknown image assistance timing.")
            }
        };
        if (image.Model is { } model) node["model"] = new JsonObject { ["profile"] = model.Profile, ["id"] = model.Id };
        if (image.Mcp is { } mcp)
            node["mcp"] = new JsonObject { ["serverId"] = mcp.ServerId, ["tool"] = mcp.Tool, ["mapping"] = mcp.Mapping };
        return node;
    }
}
