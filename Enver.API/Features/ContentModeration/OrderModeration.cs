using Enver.API.Features.Media;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.ContentModeration;

public sealed record ModerationPolicy(bool Enabled, string Version);

public sealed class OrderModeration(ModerationPolicy policy, IOrderModerationStore receipts,
    ITextModerationProvider textProvider, IImageModerationProvider imageProvider,
    OrderMediaService media, TimeProvider clock, ILogger<OrderModeration> logger)
{
    internal bool Enabled => policy.Enabled && !string.IsNullOrWhiteSpace(policy.Version);

    internal async Task<OrderOutcome?> ReadAsync(Guid owner, Guid key, string fingerprint, RequestBudget budget)
    {
        var result = await receipts.ReadAsync(owner, key, budget);
        if (result is { Status: OrderStoreStatus.Confirmed, Value: { } row })
            return row.Fingerprint != fingerprint ? OrderOutcome.IdempotencyConflict : row.Status switch
            {
                ContentModerationStatus.Rejected => OrderOutcome.ContentRejected,
                ContentModerationStatus.Pending when Enabled => null,
                _ => OrderOutcome.Unavailable
            };
        return result.Status == OrderStoreStatus.Missing && Enabled ? null : OrderOutcome.Unavailable;
    }

    internal async Task<OrderResult> PublishAsync(OrderCreation creation, RequestBudget budget)
    {
        var available = (int)budget.Remaining.TotalMilliseconds - 1000;
        if (available <= 0) return new(OrderOutcome.Unavailable);
        using var work = new RequestBudget(available, budget.Token, clock);
        try { return await AttemptAsync(creation, work); }
        catch (OperationCanceledException) when (budget.Cause != BudgetCancellationCause.Client &&
            work.Cause != BudgetCancellationCause.None)
        {
            // A canceled S3 wait does not settle a dispatched copy. Leave the durable
            // intent as-is; the next same-key request must verify the final object.
            return new(OrderOutcome.Unavailable);
        }
    }

    private async Task<OrderResult> AttemptAsync(OrderCreation creation, RequestBudget budget)
    {
        if (!Enabled) return new(OrderOutcome.Unavailable);
        var order = creation.Order;
        var draft = order.Draft;
        var attempt = await receipts.ClaimAsync(order.OwnerId, creation.IdempotencyKey, creation.Fingerprint,
            policy.Version, clock.GetUtcNow().UtcDateTime, budget);
        if (attempt is not { Status: OrderStoreStatus.Confirmed, Value: { } claim }) return new(OrderOutcome.Unavailable);

        var text = await EvaluateAsync("text", ct => textProvider.ModerateAsync(
            new(draft.Title, draft.SpecialInstructions, order.RequesterName), ct), budget);
        if (text.Outcome == ProviderOutcome.Unavailable) return new(OrderOutcome.Unavailable);
        ModerationDecision? image = null;
        string? version = null;
        if (text.Outcome == ProviderOutcome.Approved && draft.MediaId is { } id)
        {
            var prepared = await media.PrepareModerationAsync(order.OwnerId, id, creation.IdempotencyKey, creation.Fingerprint, budget);
            if (prepared.Image is not { } reference) return new(prepared.Status switch
            {
                MediaAttachment.NotFound => OrderOutcome.NotFound,
                MediaAttachment.NotUsable => OrderOutcome.MediaNotUsable,
                _ => OrderOutcome.Unavailable
            });
            version = reference.VersionId;
            image = await EvaluateAsync("image", ct => imageProvider.ModerateAsync(reference, ct), budget);
            if (image.Outcome == ProviderOutcome.Unavailable) return new(OrderOutcome.Unavailable);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (text.Outcome == ProviderOutcome.Rejected || image?.Outcome == ProviderOutcome.Rejected)
            return new(await receipts.RejectAsync(creation, claim, text, image, version, now, budget)
                ? OrderOutcome.ContentRejected : OrderOutcome.Unavailable);
        var saved = await receipts.PublishAsync(creation, claim, text, image, version, now, budget);
        return saved is { Status: OrderStoreStatus.Confirmed, Value: { } value }
            ? new(OrderOutcome.Created, value) : new(OrderOutcome.Unavailable);
    }

    private async Task<ModerationDecision> EvaluateAsync(string operation,
        Func<CancellationToken, Task<ModerationDecision>> call, RequestBudget budget)
    {
        using var token = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
        token.CancelAfter(TimeSpan.FromSeconds(2));
        var start = clock.GetTimestamp();
        ModerationDecision result;
        try
        {
            result = await call(token.Token).WaitAsync(token.Token);
            if (!Enum.IsDefined(result.Outcome) || token.IsCancellationRequested)
                result = new(ProviderOutcome.Unavailable, operation);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or HttpRequestException or Amazon.Runtime.AmazonClientException or Amazon.Runtime.AmazonServiceException)
        { result = new(ProviderOutcome.Unavailable, operation); }
        logger.LogInformation("Moderation {Operation} {Outcome} in {DurationMs}ms", operation, result.Outcome,
            clock.GetElapsedTime(start).TotalMilliseconds);
        return result;
    }
}
