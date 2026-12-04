using Amazon;
using Amazon.BedrockRuntime;
using Amazon.Rekognition;
using Enver.API.Features.ContentModeration;
using Enver.API.Features.Media;
using Enver.API.Infrastructure.Aws;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Enver.RuntimeConfig.Materializer")]

namespace Enver.API.Composition;

internal static class ModerationServiceCollectionExtensions
{
    internal static void AddModerationProviders(this IServiceCollection services)
    {
        services.AddSingleton(sp => ModerationSettings.Read(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IOptions<MediaOptions>>().Value));
        services.AddSingleton(sp => sp.GetRequiredService<ModerationSettings>().Policy);
        // Scoped SDK clients are constructed only when their provider is invoked.
        services.AddScoped<ITextModerationProvider, RuntimeText>();
        services.AddScoped<IImageModerationProvider, RuntimeImage>();
    }

    internal sealed record ModerationSettings(ModerationPolicy Policy, string Region, string Bucket,
        string GuardrailId, string GuardrailVersion, float Confidence, string Model)
    {
        internal static ModerationSettings Read(IConfiguration configuration, MediaOptions media)
        {
            var c = configuration.GetSection("AiModeration");
            string Get(string key) => c[key] ?? "";
            var region = Get("Text:Region"); var id = Get("Text:GuardrailIdentifier"); var guardrail = Get("Text:GuardrailVersion");
            var policy = Get("PolicyVersion"); var model = Get("Image:ModelVersion");
            var enabled = bool.TryParse(Get("Enabled"), out var flag) && flag &&
                Get("Text:Provider") == "Bedrock" && Get("Image:Provider") == "Rekognition" &&
                region == Get("Image:Region") && region == media.Region && region.Length is > 0 and <= 32 && region.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') &&
                !string.IsNullOrWhiteSpace(media.BucketName) && id.Length is > 0 and <= 2048 && !id.Any(char.IsWhiteSpace) &&
                guardrail.Length is > 0 and <= 8 && guardrail[0] != '0' && guardrail.All(char.IsAsciiDigit) &&
                policy.Length is > 0 and <= 64 && policy.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.') &&
                ModerationTaxonomyPolicy.Supports(model);
            if (!float.TryParse(Get("Image:MinConfidence"), System.Globalization.NumberStyles.AllowDecimalPoint,
                    System.Globalization.CultureInfo.InvariantCulture, out var confidence) || !float.IsFinite(confidence) || confidence is < 1 or > 100)
                enabled = false;
            return new(new(enabled, policy), region, media.BucketName ?? "", id, guardrail, confidence, model);
        }
    }

    private sealed class RuntimeText(ModerationSettings settings) : ITextModerationProvider
    {
        public async Task<ModerationDecision> ModerateAsync(ModerationText content, CancellationToken token)
        {
            if (!settings.Policy.Enabled) return new(ProviderOutcome.Unavailable, "bedrock");
            using var client = new AmazonBedrockRuntimeClient(new AmazonBedrockRuntimeConfig
            { RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region), MaxErrorRetry = 0 });
            return await new BedrockGuardrailTextModerationProvider(client, settings.GuardrailId, settings.GuardrailVersion)
                .ModerateAsync(content, token);
        }
    }

    private sealed class RuntimeImage(ModerationSettings settings) : IImageModerationProvider
    {
        public async Task<ModerationDecision> ModerateAsync(ModerationImage image, CancellationToken token)
        {
            if (!settings.Policy.Enabled) return new(ProviderOutcome.Unavailable, "rekognition");
            using var client = new AmazonRekognitionClient(new AmazonRekognitionConfig
            { RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region), MaxErrorRetry = 0 });
            return await new RekognitionImageModerationProvider(client, settings.Bucket, settings.Confidence, settings.Model)
                .ModerateAsync(image, token);
        }
    }
}
