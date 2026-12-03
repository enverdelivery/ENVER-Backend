using Enver.API.Features.Orders.Core;

namespace Enver.API.Features.Orders.Contracts;

// Contrato sin registro MVC. La proyección de éxito sigue siendo OrderDetail.
internal static class OrderRewardContract
{
    public const string Method = "POST";
    public const string Route = "/api/v1/orders/{id}/increase-reward";
    public const string IdempotencyHeader = "Idempotency-Key";
    public const string DeltaField = "incremento";
    public const int SuccessStatus = StatusCodes.Status200OK;
    public const int MaxBodyBytes = 4 * 1024;
    public const decimal MaxTotal = 99999.99m;

    public static OrderDetail Success(Order order, Guid owner, string? imageUrl = null) =>
        OrderDetail.From(order, owner, imageUrl);

    public static (int Status, string Code) Conflict(OrderRewardConflict conflict) =>
        (StatusCodes.Status409Conflict, conflict switch
        {
            OrderRewardConflict.Idempotency => "idempotency_conflict",
            OrderRewardConflict.State => "order_state_conflict",
            OrderRewardConflict.Limit => "reward_limit_exceeded",
            _ => throw new ArgumentOutOfRangeException(nameof(conflict))
        });
}

internal enum OrderRewardConflict { Idempotency, State, Limit }
