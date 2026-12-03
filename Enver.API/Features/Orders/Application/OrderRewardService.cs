using Enver.API.Features.Orders.Contracts;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.Orders.Application;

internal enum OrderRewardOutcome { Applied, Replay, NotFound, IdempotencyConflict, StateConflict, LimitExceeded, Unavailable }
internal sealed record OrderRewardResult(OrderRewardOutcome Outcome, Order? Order = null);

public sealed class OrderRewardService
{
    private readonly IOrderStore orders;
    private readonly IOrderRewardStore rewards;
    private readonly TimeProvider clock;
    private readonly ILogger<OrderRewardService> logger;

    internal OrderRewardService(IOrderStore orders, IOrderRewardStore rewards, TimeProvider clock, ILogger<OrderRewardService> logger) =>
        (this.orders, this.rewards, this.clock, this.logger) = (orders, rewards, clock, logger);

    // actor procede de una cuenta activa comprobada por el flujo de Orders.
    internal async Task<OrderRewardResult> IncreaseAsync(Guid actor, OrderRewardInput input, RequestBudget budget)
    {
        // Ocultar pedidos ajenos antes de DDL o de consultar cualquier recibo.
        var owned = await orders.FindOwnedAsync(input.OrderId, actor, budget);
        if (budget.Cause != BudgetCancellationCause.None) return new(OrderRewardOutcome.Unavailable);
        if (owned.Status == OrderStoreStatus.Missing) return new(OrderRewardOutcome.NotFound);
        if (owned is not { Status: OrderStoreStatus.Confirmed, Value: { } order }) return new(OrderRewardOutcome.Unavailable);
        if (!IsOwned(order)) return new(OrderRewardOutcome.NotFound);

        if (!await rewards.PrepareAsync(budget)) return new(OrderRewardOutcome.Unavailable);
        var result = await rewards.TryIncreaseAsync(input.OrderId, actor, input.Key, input.Delta, clock.GetUtcNow().UtcDateTime, budget);
        if (result.Status == OrderRewardStoreStatus.CommitUnknown)
        {
            logger.LogInformation("Confirmación incierta de increase-reward; reconciliación sólo por lectura.");
            if (budget.Cause != BudgetCancellationCause.None) return new(OrderRewardOutcome.Unavailable);
            result = await rewards.ReadAsync(input.OrderId, actor, input.Key, budget);
            if (result.Status is not (OrderRewardStoreStatus.ReceiptExists or OrderRewardStoreStatus.Missing))
                return new(OrderRewardOutcome.Unavailable);
        }
        if (budget.Cause != BudgetCancellationCause.None) return new(OrderRewardOutcome.Unavailable);

        return result switch
        {
            { Status: OrderRewardStoreStatus.Applied, Order: { } updated } when IsOwned(updated) => new(OrderRewardOutcome.Applied, updated),
            { Status: OrderRewardStoreStatus.ReceiptExists, Order: { } current, RecordedDelta: { } delta } when IsOwned(current) =>
                delta == input.Delta ? new(OrderRewardOutcome.Replay, current) : new(OrderRewardOutcome.IdempotencyConflict),
            { Status: OrderRewardStoreStatus.Missing } => new(OrderRewardOutcome.NotFound),
            { Status: OrderRewardStoreStatus.StateConflict } => new(OrderRewardOutcome.StateConflict),
            { Status: OrderRewardStoreStatus.LimitExceeded } => new(OrderRewardOutcome.LimitExceeded),
            _ => new(OrderRewardOutcome.Unavailable)
        };

        bool IsOwned(Order candidate) => candidate.Id == input.OrderId && candidate.OwnerId == actor;
    }
}
