namespace Enver.API.Features.Users.Contracts;

public sealed class PaymentPair(string titular, string clabe)
{
    public string Titular { get; } = titular;
    public string Clabe { get; } = clabe;
}

public sealed class MaskedPaymentDetails(string titular, string clabeLast4)
{
    public string Titular { get; } = titular;
    public string ClabeLast4 { get; } = clabeLast4;
}
