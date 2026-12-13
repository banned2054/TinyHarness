using System.Text.Json;
using System.Text.Json.Serialization;
using TinyHarness.Core.Models.ChatCompletions;

namespace TinyHarness.Core.Models.Persistence;

/// <summary>
///     <para>与首发或补充同批保存的必需原图输入事实。</para>
///     <para>Required image input fact committed in the same batch as the initial turn or amendment.</para>
/// </summary>
internal sealed record SessionImageInputFact(
    string Schema, string TurnId, string? AmendmentId, long ModelEpoch, UserImageInput Input)
{
    internal const string SchemaName = "tinyharness.user-input/1";

    internal SessionLogRecord ToRecord(string id = "") =>
        new(id, "user-input", JsonSerializer.SerializeToElement(this, SessionImageJsonContext.Default.SessionImageInputFact));

    internal string ValidateAndGetText()
    {
        if (Schema != SchemaName ||
            string.IsNullOrWhiteSpace(TurnId) ||
            AmendmentId is not null && string.IsNullOrWhiteSpace(AmendmentId) ||
            ModelEpoch < 0 ||
            Input is null)
            throw new InvalidDataException("An image input fact has an invalid schema, source or target epoch.");

        return Input.ValidateAndGetText();
    }
}

[JsonSerializable(typeof(SessionImageInputFact))]
[JsonSerializable(typeof(UserImageInput))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
                             DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class SessionImageJsonContext : JsonSerializerContext;
