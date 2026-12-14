using System.Text.Json.Nodes;
using TinyHarness.Core.Models.ChatCompletions;
using TinyHarness.Core.Models.Session;
using TinyHarness.Core.Models.Tools;
using TinyHarness.Core.Services.Tools;

namespace TinyHarness.Core.Services.Session;

internal sealed class InspectMediaTool(RunImageObservation observation) : ITool
{
    internal const string Name = "inspect_media";
    internal const string Capability = "model.image.inspect";

    public ToolDefinition Definition { get; } = CreateDefinition(8) with
    {
        ValidateRawModelArguments = call => observation.Select(call)
    };

    internal static ToolDefinition CreateDefinition(int maximumImages, int minimumImages = 1) => new()
    {
        Name = Name,
        IsImageObservation = true,
        Description = "Ask the configured vision model a focused question about one or more published image references. " +
                      "Pixels are sent only after user confirmation. Cite the result as observation and acknowledge gaps.",
        Parameters = new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("attachments", "question"),
            ["properties"] = new JsonObject
            {
                ["attachments"] = new JsonObject
                {
                    ["type"] = "array", ["minItems"] = minimumImages, ["maxItems"] = maximumImages, ["uniqueItems"] = true,
                    ["items"] = new JsonObject { ["type"] = "string" }
                },
                ["question"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 1024 },
                ["context"] = new JsonObject { ["type"] = "string", ["maxLength"] = 2048 }
            }
        }
    };

    public ToolPreparation Prepare(ChatToolCall call) => new()
    {
        ToolName = Name, CallId = call.Id, Capability = Capability, Arguments = new JsonObject(),
        Summary = "Inspect the selected session images with the configured auxiliary model.",
        ExecutionPlan = observation.Select(call), RiskLevel = ToolRiskLevel.Elevated
    };

    public async Task<ToolResult> ExecuteAsync(ToolPreparation preparation, CancellationToken cancellationToken)
    {
        var (fact, reused) = await observation.ObserveAsync((ImageObservationSelection)preparation.ExecutionPlan!,
                                                            preparation.CallId, cancellationToken).ConfigureAwait(false);
        var result = new JsonObject
        {
            ["source"] = "model",
            ["sourceObservation"] = fact.Id.ToString("N"),
            ["target"] = $"{fact.Profile}/{fact.Model}",
            ["status"] = fact.Status.ToString(),
            ["attachments"] = new JsonArray(fact.Images.Select(image => (JsonNode?)JsonValue.Create(
                ImageObservationSource.ReferenceFor(image.InputId, image.ImageId))).ToArray()),
            ["reused"] = reused,
            ["observation"] = fact.Output
        };
        return new ToolResult
        {
            Succeeded = fact.Status is ImageObservationStatus.Completed or ImageObservationStatus.Partial,
            ExecutionIncomplete = fact.Status == ImageObservationStatus.Unknown,
            Content = result.ToJsonString()
        };
    }
}
