using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.Orders.Application;

internal enum OrderRewardStoreStatus
{
    Applied, ReceiptExists, NoReceipt, Missing, StateConflict, LimitExceeded, Unavailable, CommitUnknown
}

// ReceiptExists lleva el delta durable y la orden leída; el servicio futuro decide replay o conflicto.
internal sealed class OrderRewardStoreResult(OrderRewardStoreStatus status, Order? order = null, decimal? recordedDelta = null)
{
    public OrderRewardStoreStatus Status { get; } = status;
    public Order? Order { get; } = order;
    public decimal? RecordedDelta { get; } = recordedDelta;
}

internal interface IOrderRewardStore
{
    // Preparación explícita, fuera de las transacciones de negocio.
    Task<bool> PrepareAsync(RequestBudget budget);
    // actor es identidad confiable del llamante, nunca procede del JSON. Este puerto no autentica cuentas.
    Task<OrderRewardStoreResult> TryIncreaseAsync(Guid orderId, Guid actor, Guid key, decimal delta, DateTime now, RequestBudget budget);
    Task<OrderRewardStoreResult> ReadAsync(Guid orderId, Guid actor, Guid key, RequestBudget budget);
}
