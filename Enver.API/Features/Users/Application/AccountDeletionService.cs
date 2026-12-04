using Enver.API.Features.Orders.Core;

namespace Enver.API.Features.Users.Application;

internal enum AccountDeletionOutcome { Unavailable, Completed, Missing, Forbidden, ActiveDelivery }
internal enum DeletionAccountState { Unknown, Missing, Disabled, Active, Locked }

// Host admission marker only; existing deletion state and the purger are unchanged.
internal sealed class AccountDeletionBridge;

internal interface IAccountDeletionPreflight
{
    Task<DeletionAccountState> ReadAccountAsync(Guid subject, CancellationToken token);
    Task<bool> HasActiveDeliveryAsync(Guid subject, CancellationToken token);
}

// A complete implementation must recheck admission at its serialization point.
internal interface ICompleteAccountPurge
{
    Task<AccountDeletionOutcome> ExecuteAsync(Guid subject, CancellationToken token);
}

internal sealed class AccountDeletionService(IAccountDeletionPreflight preflight, ICompleteAccountPurge? purge = null)
{
    internal async Task<AccountDeletionOutcome> ExecuteAsync(Guid subject, CancellationToken token)
    {
        if (subject == Guid.Empty) return AccountDeletionOutcome.Missing;
        var state = await preflight.ReadAccountAsync(subject, token);
        if (state == DeletionAccountState.Locked)
            return purge is null ? AccountDeletionOutcome.Unavailable : await purge.ExecuteAsync(subject, token);
        if (state != DeletionAccountState.Active)
            return state switch
            {
                DeletionAccountState.Missing => AccountDeletionOutcome.Missing,
                DeletionAccountState.Disabled => AccountDeletionOutcome.Forbidden,
                _ => AccountDeletionOutcome.Unavailable
            };
        if (await preflight.HasActiveDeliveryAsync(subject, token)) return AccountDeletionOutcome.ActiveDelivery;
        return purge is null ? AccountDeletionOutcome.Unavailable : await purge.ExecuteAsync(subject, token);
    }
}

internal static class AccountDeletionPolicy
{
    internal static IReadOnlyList<OrderStatus> ActiveStates { get; } = Array.AsReadOnly(new[]
    {
        OrderStatus.Accepted, OrderStatus.OnTheWay, OrderStatus.Arrived, OrderStatus.AwaitingConfirmation
    });

    internal static bool MayDeleteOrder(OrderStatus status, bool isOwner, bool assigned, bool hasSharedHistory) =>
        status == OrderStatus.Published && isOwner && !assigned && !hasSharedHistory;
}
