using Enver.API.Http;
using Enver.API.Features.Users.Contracts;

namespace Enver.API.Features.Users.Application;

public enum PaymentStatus { Confirmed, Missing, Forbidden, Unavailable }
public sealed record PaymentResult<T>(PaymentStatus Status, T? Value = null) where T : class;
public sealed record EncryptedPaymentDetails(Guid Owner, int KeyVersion, byte[] Nonce, byte[] Tag, byte[] Ciphertext);

public interface IPaymentDetailsProtector
{
    bool Available { get; }
    EncryptedPaymentDetails? Encrypt(Guid owner, PaymentPair pair);
    PaymentPair? Decrypt(Guid owner, EncryptedPaymentDetails row);
}

public interface IRescuerPaymentDetailsStore
{
    Task<PaymentResult<EncryptedPaymentDetails>> ReadOwnAsync(Guid owner, RequestBudget budget);
    Task<PaymentResult<EncryptedPaymentDetails>> ReadForOrderAsync(Guid owner, Guid orderId, RequestBudget budget);
    Task<PaymentStatus> ReplaceAsync(EncryptedPaymentDetails value, RequestBudget budget);
    Task<PaymentStatus> DeleteAsync(Guid owner, RequestBudget budget);
}
