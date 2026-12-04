using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Enver.API.Features.ContentModeration;

namespace Enver.API.Infrastructure.Aws;

internal sealed class BedrockGuardrailTextModerationProvider(IAmazonBedrockRuntime client, string id, string version)
    : ITextModerationProvider
{
    public async Task<ModerationDecision> ModerateAsync(ModerationText content, CancellationToken token)
    {
        static GuardrailContentBlock Block(string value) => new() { Text = new() { Text = value } };
        var blocks = new List<GuardrailContentBlock> { Block(content.Title), Block(content.RequesterDisplayName) };
        if (content.SpecialInstructions is { Length: > 0 } instructions) blocks.Add(Block(instructions));
        var reply = await client.ApplyGuardrailAsync(new ApplyGuardrailRequest
        {
            GuardrailIdentifier = id, GuardrailVersion = version, Source = GuardrailContentSource.INPUT, Content = blocks
        }, token);
        if (reply.HttpStatusCode != System.Net.HttpStatusCode.OK) return new(ProviderOutcome.Unavailable, "bedrock");
        return reply.Action?.Value switch
        {
            "NONE" => new(ProviderOutcome.Approved, "bedrock"),
            "GUARDRAIL_INTERVENED" => new(ProviderOutcome.Rejected, "bedrock", "text_policy"),
            _ => new(ProviderOutcome.Unavailable, "bedrock")
        };
    }
}

internal sealed class RekognitionImageModerationProvider(IAmazonRekognition client, string bucket, float threshold, string model)
    : IImageModerationProvider
{
    public async Task<ModerationDecision> ModerateAsync(ModerationImage image, CancellationToken token)
    {
        if (!ModerationTaxonomyPolicy.Supports(model) ||
            !image.Key.StartsWith("orders/", StringComparison.Ordinal) || image.Key.Length != 43 ||
            !Guid.TryParseExact(image.Key[7..], "D", out var id) || id == Guid.Empty ||
            !ModerationImageIdentity.IsVersioned(image.VersionId)) return new(ProviderOutcome.Unavailable, "rekognition");
        var reply = await client.DetectModerationLabelsAsync(new DetectModerationLabelsRequest
        {
            Image = new() { S3Object = new() { Bucket = bucket, Name = image.Key, Version = image.VersionId } },
            MinConfidence = threshold
        }, token);
        if (reply.HttpStatusCode != System.Net.HttpStatusCode.OK || reply.ModerationModelVersion != model)
            return new(ProviderOutcome.Unavailable, "rekognition");
        float? rejected = null;
        foreach (var label in reply.ModerationLabels ?? [])
        {
            if (label.Confidence is not { } n || !float.IsFinite(n) || n is < 0 or > 100 ||
                !ModerationTaxonomyPolicy.TryClassify(label.TaxonomyLevel, label.Name, label.ParentName, out var blocked))
                return new(ProviderOutcome.Unavailable, "rekognition");
            if (blocked && n >= threshold && (rejected is null || n > rejected.Value)) rejected = n;
        }
        return rejected is { } confidence ? new(ProviderOutcome.Rejected, "rekognition", "image_policy", confidence)
            : new(ProviderOutcome.Approved, "rekognition");
    }
}
