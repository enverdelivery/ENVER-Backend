using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Users.Contracts;
using Enver.API.Http;

namespace Enver.API.Features.Users.Application;

public sealed class RescuerPaymentDetailsService(IUserStore users, IRescuerPaymentDetailsStore store, IPaymentDetailsProtector protector)
{
    internal bool Available => protector.Available;

    internal async Task<PaymentStatus> AuthorizeOwnAsync(Guid owner, RequestBudget budget)
    {
        var account = await users.FindByIdAsync(owner, budget);
        if (budget.Cause != BudgetCancellationCause.None) return PaymentStatus.Unavailable;
        return account switch
        {
            { Status: UserReadStatus.Found, User: { } user } when user.Id == owner =>
                user.Status == UserStatus.Active ? PaymentStatus.Confirmed : PaymentStatus.Forbidden,
            { Status: UserReadStatus.NotFound } => PaymentStatus.Forbidden,
            _ => PaymentStatus.Unavailable
        };
    }

    internal async Task<PaymentResult<MaskedPaymentDetails>> ReadOwnAsync(Guid owner, RequestBudget budget)
    {
        var read = await store.ReadOwnAsync(owner, budget);
        if (read.Status != PaymentStatus.Confirmed) return new(read.Status);
        return Open(owner, read) is { } pair ? new(PaymentStatus.Confirmed, Mask(pair)) : new(PaymentStatus.Unavailable);
    }

    internal async Task<PaymentResult<MaskedPaymentDetails>> PutOwnAsync(Guid owner, PaymentPair pair, RequestBudget budget)
    {
        var encrypted = protector.Encrypt(owner, pair);
        if (encrypted is null) return new(PaymentStatus.Unavailable);
        if (await store.ReplaceAsync(encrypted, budget) == PaymentStatus.Confirmed)
            return new(PaymentStatus.Confirmed, Mask(pair));
        if (budget.Cause != BudgetCancellationCause.None) return new(PaymentStatus.Unavailable);
        var current = Open(owner, await store.ReadOwnAsync(owner, budget));
        return current is not null && current.Titular == pair.Titular && current.Clabe == pair.Clabe
            ? new(PaymentStatus.Confirmed, Mask(current)) : new(PaymentStatus.Unavailable);
    }

    internal async Task<PaymentStatus> DeleteOwnAsync(Guid owner, RequestBudget budget)
    {
        if (await store.DeleteAsync(owner, budget) == PaymentStatus.Confirmed) return PaymentStatus.Confirmed;
        return budget.Cause == BudgetCancellationCause.None &&
            (await store.ReadOwnAsync(owner, budget)).Status == PaymentStatus.Missing ? PaymentStatus.Confirmed : PaymentStatus.Unavailable;
    }

    internal async Task<PaymentResult<PaymentPair>> ReadForOrderAsync(Guid owner, Guid order, RequestBudget budget)
    {
        var read = await store.ReadForOrderAsync(owner, order, budget);
        if (read.Status != PaymentStatus.Confirmed) return new(read.Status);
        return read.Value is { } row && row.Owner != owner && Open(row.Owner, read) is { } pair
            ? new(PaymentStatus.Confirmed, pair) : new(PaymentStatus.Unavailable);
    }

    private PaymentPair? Open(Guid owner, PaymentResult<EncryptedPaymentDetails> read) =>
        read is { Status: PaymentStatus.Confirmed, Value: { } row } ? protector.Decrypt(owner, row) : null;

    private static MaskedPaymentDetails Mask(PaymentPair pair) => new(pair.Titular, pair.Clabe[^4..]);
}
