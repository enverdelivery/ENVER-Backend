using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.ContentModeration;

public enum ContentModerationStatus { Pending, Approved, Rejected }
public enum ProviderOutcome { Unavailable, Approved, Rejected }
public sealed record ModerationText(string Title, string? SpecialInstructions, string RequesterDisplayName);
public sealed record ModerationImage(string Key, string VersionId);
internal static class ModerationImageIdentity
{
    internal static bool IsVersioned(string? value) => !string.IsNullOrWhiteSpace(value) &&
        value != "null" && value.Length <= 1024 && !value.Any(char.IsControl);
}
public sealed record ModerationDecision(ProviderOutcome Outcome, string Provider, string? ReasonCode = null, double? Confidence = null);

public interface ITextModerationProvider
{
    Task<ModerationDecision> ModerateAsync(ModerationText content, CancellationToken token);
}

public interface IImageModerationProvider
{
    Task<ModerationDecision> ModerateAsync(ModerationImage image, CancellationToken token);
}

public sealed record ModerationReceipt(string Fingerprint, ContentModerationStatus Status, Guid LeaseId,
    DateTime LeaseUntil, string PolicyVersion);

public interface IOrderModerationStore
{
    Task<OrderStoreResult<ModerationReceipt>> ReadAsync(Guid owner, Guid key, RequestBudget budget);
    Task<OrderStoreResult<ModerationReceipt>> ClaimAsync(Guid owner, Guid key, string fingerprint,
        string policyVersion, DateTime now, RequestBudget budget);
    Task<bool> RejectAsync(OrderCreation creation, ModerationReceipt claim, ModerationDecision text,
        ModerationDecision? image, string? imageVersion, DateTime now, RequestBudget budget);
    Task<OrderStoreResult<Order>> PublishAsync(OrderCreation creation, ModerationReceipt claim,
        ModerationDecision text, ModerationDecision? image, string? imageVersion, DateTime now, RequestBudget budget);
}
