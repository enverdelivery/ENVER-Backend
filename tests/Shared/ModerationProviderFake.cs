using Enver.API.Features.ContentModeration;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.Testing;

internal sealed class ModerationProviderFake : ITextModerationProvider, IImageModerationProvider
{
    internal readonly System.Collections.Concurrent.ConcurrentQueue<ModerationText> Text = new();
    internal readonly System.Collections.Concurrent.ConcurrentQueue<ModerationImage> Images = new();
    internal ProviderOutcome TextOutcome { get; set; } = ProviderOutcome.Approved;
    internal ProviderOutcome ImageOutcome { get; set; } = ProviderOutcome.Approved;

    public Task<ModerationDecision> ModerateAsync(ModerationText content, CancellationToken token)
    {
        Text.Enqueue(content);
        return Task.FromResult(new ModerationDecision(TextOutcome, "fixture"));
    }

    public Task<ModerationDecision> ModerateAsync(ModerationImage image, CancellationToken token)
    {
        Images.Enqueue(image);
        return Task.FromResult(new ModerationDecision(ImageOutcome, "fixture"));
    }

    internal void Register(IServiceCollection services, bool enabled = true)
    {
        services.AddSingleton(new ModerationPolicy(enabled, "fixture-v1"));
        services.AddSingleton<ITextModerationProvider>(this);
        services.AddSingleton<IImageModerationProvider>(this);
    }
}
