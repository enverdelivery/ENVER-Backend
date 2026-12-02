using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Enver.API.Features.Users.Application;
using Enver.API.Features.Users.Contracts;
using Enver.API.Features.Users.Validation;

namespace Enver.API.Infrastructure.Security;

// Only the test host supplies keys in this increment. Providers must return a stable, read-only
// key for a version and report unavailable without logging or exposing key material.
public interface IPaymentDetailsKeys
{
    int? CurrentVersion { get; }
    bool TryGetKey(int version, out ReadOnlyMemory<byte> key);
}

internal sealed class DisabledPaymentDetailsKeys : IPaymentDetailsKeys
{
    public int? CurrentVersion => null;
    public bool TryGetKey(int version, out ReadOnlyMemory<byte> key) { key = default; return false; }
}

public sealed class PaymentDetailsProtector(IPaymentDetailsKeys keys) : IPaymentDetailsProtector
{
    private const int NonceSize = 12, TagSize = 16, KeySize = 32, MaxCiphertext = 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static ReadOnlySpan<byte> Domain => "enver:payment-details:v1"u8;

    public bool Available => keys.CurrentVersion is int version && version > 0 && Key(version, out _);

    public EncryptedPaymentDetails? Encrypt(Guid owner, PaymentPair pair)
    {
        if (owner == Guid.Empty || keys.CurrentVersion is not int version || version <= 0 || !Key(version, out var key))
            return null;
        var plain = JsonSerializer.SerializeToUtf8Bytes(pair, Json);
        try
        {
            if (plain.Length > MaxCiphertext) return null;
            Span<byte> aad = stackalloc byte[Domain.Length + 20];
            BuildAad(owner, version, aad);
            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var tag = new byte[TagSize];
            var ciphertext = new byte[plain.Length];
            using var aead = new AesGcm(key.Span, TagSize);
            aead.Encrypt(nonce, plain, ciphertext, tag, aad);
            return new(owner, version, nonce, tag, ciphertext);
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public PaymentPair? Decrypt(Guid owner, EncryptedPaymentDetails row)
    {
        if (owner == Guid.Empty || row.Owner != owner || row.KeyVersion <= 0 || !Key(row.KeyVersion, out var key) ||
            row.Nonce is not { Length: NonceSize } || row.Tag is not { Length: TagSize } ||
            row.Ciphertext is not { Length: > 0 and <= MaxCiphertext }) return null;
        var plain = new byte[row.Ciphertext.Length];
        try
        {
            Span<byte> aad = stackalloc byte[Domain.Length + 20];
            BuildAad(owner, row.KeyVersion, aad);
            using var aead = new AesGcm(key.Span, TagSize);
            aead.Decrypt(row.Nonce, row.Ciphertext, row.Tag, plain, aad);
            using var json = JsonDocument.Parse(plain, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            return RescuerPaymentDetailsInput.Parse(json.RootElement);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException or ArgumentException)
        { return null; }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private bool Key(int version, out ReadOnlyMemory<byte> key) =>
        keys.TryGetKey(version, out key) && key.Length == KeySize;

    private static void BuildAad(Guid owner, int version, Span<byte> buffer)
    {
        Domain.CopyTo(buffer);
        owner.TryWriteBytes(buffer[Domain.Length..], bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(buffer[^4..], version);
    }
}
