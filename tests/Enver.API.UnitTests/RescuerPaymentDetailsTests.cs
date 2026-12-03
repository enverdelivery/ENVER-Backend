using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Enver.API.Features.Users.Contracts;
using Enver.API.Features.Users.Validation;
using Enver.API.Infrastructure.Security;
using Microsoft.AspNetCore.Http;

namespace Enver.API.UnitTests;

public sealed class RescuerPaymentDetailsTests
{
    private const string Clabe = "000000000000012344"; // Synthetic bank prefix; checksum only.
    private const string Valid = $$"""{"titular":"Nombre De Prueba","clabe":"{{Clabe}}"}""";

    [Fact]
    public async Task Payment_parser_normalizes_unicode_spaces_and_preserves_zeros()
    {
        var input = await ReadAsync(Body("  A\u0301na   測試  "));
        Assert.Equal(0, input.Error);
        Assert.Equal("Ána 測試", input.Pair!.Titular);
        Assert.Equal(Clabe, input.Pair.Clabe);
        var supplementaryLetters = string.Concat(Enumerable.Repeat("\U00010400", 40));
        Assert.Equal(supplementaryLetters, (await ReadAsync(Body(supplementaryLetters))).Pair?.Titular);
        Assert.Equal(400, (await ReadAsync(Body(supplementaryLetters + "A"))).Error);
    }

    [Theory]
    [InlineData("  ")]
    [InlineData("\u0301Ana")]
    [InlineData("A \u0301na")]
    [InlineData("A\u202eB")]
    [InlineData("A\u200fB")]
    [InlineData("A\u00a0B")]
    [InlineData("A\tB")]
    [InlineData("A1")]
    public async Task Payment_parser_rejects_invalid_holder(string invalid) =>
        Assert.Equal(400, (await ReadAsync(Body(invalid))).Error);

    [Theory]
    [InlineData("000000000000012345")]
    [InlineData("00000000000012344")]
    [InlineData("00000000000001234４")]
    [InlineData(" 000000000000012344")]
    public async Task Payment_parser_rejects_noncanonical_or_bad_checksum(string invalid) =>
        Assert.Equal(400, (await ReadAsync(Body("Nombre Prueba", invalid))).Error);

    [Theory]
    [InlineData("""{"titular":"A"}""")]
    [InlineData("""{"clabe":"000000000000012344"}""")]
    [InlineData("""{"Titular":"A","clabe":"000000000000012344"}""")]
    [InlineData("""{"titular":"A","clabe":"000000000000012344","pan":"prohibido"}""")]
    [InlineData("""{"titular":"A","titular":"B","clabe":"000000000000012344"}""")]
    [InlineData("""{"titular":null,"clabe":"000000000000012344"}""")]
    [InlineData("""{"titular":"A","clabe":12344}""")]
    [InlineData("""{"titular":"\uD800","clabe":"000000000000012344"}""")]
    [InlineData("""{"titular":"A","clabe":"000000000000012344",}""")]
    public async Task Payment_requires_exact_json(string json) => Assert.Equal(400, (await ReadAsync(json)).Error);

    [Fact]
    public async Task Payment_enforces_utf8_media_type_encoding_and_bounded_stream()
    {
        Assert.Equal(0, (await ReadAsync(Valid.PadRight(4096), "application/json; charset=utf-8")).Error);
        Assert.Equal(413, (await ReadAsync(Valid.PadRight(4097))).Error);
        Assert.Equal(415, (await ReadAsync(Valid, "application/json; charset=latin1")).Error);
        Assert.Equal(415, (await ReadAsync(Valid, encoding: "gzip")).Error);
        Assert.Equal(415, (await ReadAsync(Valid, "multipart/form-data")).Error);
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream([0xc0, 0x80]);
        Assert.Equal(400, (await RescuerPaymentDetailsInput.ReadAsync(context.Request, default)).Error);
    }

    [Fact]
    public void Payment_cipher_authenticates_user_and_version_supports_previous_key_and_uses_fresh_nonces()
    {
        var keys = new FixtureKeys();
        var protector = new PaymentDetailsProtector(keys);
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var pair = new PaymentPair("Ána De Prueba", Clabe);
        var first = protector.Encrypt(owner, pair)!;
        var repeat = protector.Encrypt(owner, pair)!;
        Assert.NotEqual(first.Nonce, repeat.Nonce);
        Assert.Equal(16, first.Tag.Length);
        keys.CurrentVersion = 2;
        Assert.Equal(pair.Titular, protector.Decrypt(owner, first)?.Titular);
        Assert.Equal(pair.Clabe, protector.Decrypt(owner, first)?.Clabe);
        Assert.Equal(2, protector.Encrypt(owner, pair)?.KeyVersion);
        Assert.Null(protector.Decrypt(other, first with { Owner = other }));
        // Both versions intentionally return the SAME synthetic key to isolate version binding by AAD.
        Assert.Null(protector.Decrypt(owner, first with { KeyVersion = 2 }));
        Assert.Null(protector.Decrypt(owner, first with { KeyVersion = 3 }));
        var corrupt = first.Ciphertext.ToArray();
        corrupt[0] ^= 1;
        Assert.Null(protector.Decrypt(owner, first with { Ciphertext = corrupt }));
        Assert.Null(protector.Decrypt(owner, first with { Tag = new byte[16] }));
        keys.CurrentVersion = null;
        Assert.False(protector.Available);
        Assert.Null(protector.Encrypt(owner, pair));
    }

    private static string Body(string titular, string clabe = Clabe) => JsonSerializer.Serialize(new { titular, clabe });

    private static Task<(int Error, PaymentPair? Pair)> ReadAsync(string json, string type = "application/json", string? encoding = null)
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = type;
        if (encoding is not null) http.Request.Headers.ContentEncoding = encoding;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return RescuerPaymentDetailsInput.ReadAsync(http.Request, default);
    }

    private sealed class FixtureKeys : IPaymentDetailsKeys
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public int? CurrentVersion { get; set; } = 1;
        public bool TryGetKey(int version, out ReadOnlyMemory<byte> value)
        { value = version is 1 or 2 ? key : default; return !value.IsEmpty; }
    }
}
