using System.Globalization;
using System.Text.Json.Nodes;
using Enver.API.Features.ContentModeration;

namespace Enver.RuntimeConfig.Materializer;

// Non-secret opt-in values. The protected runtime JSON remains the only container source.
internal sealed record ModerationMaterialization(string PolicyVersion, string GuardrailId, string GuardrailVersion, float MinConfidence)
{
    internal static ModerationMaterialization Parse(string policy, string id, string version, string confidence)
    {
        if (policy.Length is < 1 or > 64 || !policy.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.') ||
            id.Length is < 1 or > 2048 || !id.All(ch => ch is >= 'a' and <= 'z' || char.IsAsciiDigit(ch)) ||
            version.Length is < 1 or > 8 || version[0] == '0' || !version.All(char.IsAsciiDigit) ||
            !float.TryParse(confidence, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ||
            !float.IsFinite(number) || number is < 1 or > 100)
            throw new DeliveryFailure("usage-invalid");
        return new(policy, id, version, number);
    }

    internal static JsonObject Map(string region, ModerationMaterialization? settings) => new()
    {
        ["Enabled"] = settings is not null,
        ["PolicyVersion"] = settings?.PolicyVersion ?? "",
        ["Text"] = new JsonObject
        {
            ["Provider"] = "Bedrock", ["Region"] = region,
            ["GuardrailIdentifier"] = settings?.GuardrailId ?? "", ["GuardrailVersion"] = settings?.GuardrailVersion ?? ""
        },
        ["Image"] = new JsonObject
        {
            ["Provider"] = "Rekognition", ["Region"] = region,
            ["ModelVersion"] = ModerationTaxonomyPolicy.ModelVersion, ["MinConfidence"] = settings?.MinConfidence ?? 80f
        }
    };
}
