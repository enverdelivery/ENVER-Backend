using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Enver.API.Features.ContentModeration;
using Enver.API.Infrastructure.Aws;
using System.Net;

namespace Enver.API.UnitTests;

public sealed class AwsModerationProvidersTests
{
    [Theory]
    [InlineData("NONE", ProviderOutcome.Approved)]
    [InlineData("GUARDRAIL_INTERVENED", ProviderOutcome.Rejected)]
    [InlineData("UNKNOWN", ProviderOutcome.Unavailable)]
    public async Task Bedrock_sends_only_text_to_pinned_input_guardrail(string action, ProviderOutcome outcome)
    {
        using var fake = new BedrockStub(action);
        var result = await new BedrockGuardrailTextModerationProvider(fake, "fixture", "7")
            .ModerateAsync(new("title", "notes", "Display Name"), default);
        Assert.Equal(outcome, result.Outcome);
        var request = Assert.IsType<ApplyGuardrailRequest>(fake.Request);
        Assert.Equal("INPUT", request.Source.Value);
        Assert.Equal("7", request.GuardrailVersion);
        Assert.Equal(new[] { "title", "Display Name", "notes" }, request.Content.Select(b => b.Text.Text));
    }

    [Theory]
    [InlineData("immutable", "7.0", 80, ProviderOutcome.Rejected)]
    [InlineData("immutable", "7.0", 79, ProviderOutcome.Approved)]
    [InlineData("immutable", "8.0", 99, ProviderOutcome.Unavailable)]
    [InlineData("null", "7.0", 99, ProviderOutcome.Unavailable)]
    public async Task Rekognition_uses_exact_version_and_enforces_model_and_threshold(string version, string model,
        int confidence, ProviderOutcome outcome)
    {
        using var fake = new RekognitionStub(model, confidence);
        var key = $"orders/{Guid.NewGuid():D}";
        var result = await new RekognitionImageModerationProvider(fake, "fixture", 80, "7.0")
            .ModerateAsync(new(key, version), default);
        Assert.Equal(outcome, result.Outcome);
        if (version == "null") { Assert.Null(fake.Request); return; }
        var request = Assert.IsType<DetectModerationLabelsRequest>(fake.Request);
        Assert.Equal(80f, request.MinConfidence);
        Assert.Equal(("fixture", key, version), (request.Image.S3Object.Bucket, request.Image.S3Object.Name, request.Image.S3Object.Version));
        Assert.Null(request.Image.Bytes);
    }

    [Theory]
    [InlineData("Weapon Violence", 3, "Graphic Violence", ProviderOutcome.Rejected)]
    [InlineData("Weapon Violence", 3, null, ProviderOutcome.Rejected)]
    [InlineData("Weapon Violence", 2, "Graphic Violence", ProviderOutcome.Unavailable)]
    [InlineData("Unknown leaf", 3, "Graphic Violence", ProviderOutcome.Unavailable)]
    [InlineData("Weapon Violence", 3, "Alcohol Use", ProviderOutcome.Unavailable)]
    [InlineData("Drinking", 3, "Alcohol Use", ProviderOutcome.Approved)]
    public async Task Rekognition_resolves_labels_without_parent_records(string name, int level, string? parent, ProviderOutcome expected)
    {
        using var fake = new RekognitionStub("7.0", 95, name, level, parent);
        var result = await new RekognitionImageModerationProvider(fake, "fixture", 80, "7.0")
            .ModerateAsync(new($"orders/{Guid.NewGuid():D}", "exact-version"), default);
        Assert.Equal(expected, result.Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(-1f)]
    [InlineData(101f)]
    public async Task Rekognition_fails_closed_on_invalid_label_confidence(float? confidence)
    {
        using var fake = new RekognitionStub("7.0", confidence);
        var result = await new RekognitionImageModerationProvider(fake, "fixture", 80, "7.0")
            .ModerateAsync(new($"orders/{Guid.NewGuid():D}", "exact-version"), default);
        Assert.Equal(ProviderOutcome.Unavailable, result.Outcome);
    }

    [Fact]
    public async Task Rekognition_does_not_call_aws_when_configured_taxonomy_is_unsupported()
    {
        using var fake = new RekognitionStub("6.1", 95);
        var result = await new RekognitionImageModerationProvider(fake, "fixture", 80, "6.1")
            .ModerateAsync(new($"orders/{Guid.NewGuid():D}", "exact-version"), default);
        Assert.Equal(ProviderOutcome.Unavailable, result.Outcome);
        Assert.Null(fake.Request);
    }

    private sealed class BedrockStub(string action) : AmazonBedrockRuntimeClient("fixture", "fixture", RegionEndpoint.USEast1)
    {
        internal ApplyGuardrailRequest? Request;
        public override Task<ApplyGuardrailResponse> ApplyGuardrailAsync(ApplyGuardrailRequest request, CancellationToken token)
        {
            Request = request;
            return Task.FromResult(new ApplyGuardrailResponse { HttpStatusCode = HttpStatusCode.OK, Action = action });
        }
    }

    private sealed class RekognitionStub(string model, float? confidence, string name = "Weapons", int level = 2,
        string? parent = "Violence") : AmazonRekognitionClient("fixture", "fixture", RegionEndpoint.USEast1)
    {
        internal DetectModerationLabelsRequest? Request;
        public override Task<DetectModerationLabelsResponse> DetectModerationLabelsAsync(DetectModerationLabelsRequest request, CancellationToken token)
        {
            Request = request;
            return Task.FromResult(new DetectModerationLabelsResponse
            {
                HttpStatusCode = HttpStatusCode.OK, ModerationModelVersion = model,
                ModerationLabels = [new() { Name = name, ParentName = parent, TaxonomyLevel = level, Confidence = confidence }]
            });
        }
    }
}
