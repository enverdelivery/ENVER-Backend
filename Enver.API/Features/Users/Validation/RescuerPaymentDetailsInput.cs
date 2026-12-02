using System.Text;
using System.Text.Json;
using Enver.API.Features.Users.Contracts;
using Microsoft.Net.Http.Headers;

namespace Enver.API.Features.Users.Validation;

public static class RescuerPaymentDetailsInput
{
    private const int MaxBytes = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<(int Error, PaymentPair? Pair)> ReadAsync(HttpRequest request, CancellationToken token)
    {
        if (request.ContentLength > MaxBytes) return (413, null);
        var encodings = request.Headers.ContentEncoding;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            (type.Parameters.Count != 0 && (type.Parameters.Count != 1 ||
                !HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase))) ||
            (encodings.Count != 0 && (encodings.Count != 1 || !string.Equals(encodings[0], "identity", StringComparison.OrdinalIgnoreCase))))
            return (415, null);

        var bytes = new byte[MaxBytes + 1];
        try
        {
            var size = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (size > MaxBytes) return (413, null);
            _ = Utf8.GetCharCount(bytes.AsSpan(0, size));
            using var json = JsonDocument.Parse(bytes.AsMemory(0, size), new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            return Parse(json.RootElement) is { } pair ? (0, pair) : (400, null);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException or ArgumentException)
        { return (400, null); }
        finally { Array.Clear(bytes); }
    }

    internal static PaymentPair? Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;
        string? titular = null, clabe = null;
        foreach (var field in json.EnumerateObject())
        {
            if (field.Value.ValueKind != JsonValueKind.String) return null;
            switch (field.Name)
            {
                case "titular" when titular is null: titular = NormalizeTitular(field.Value.GetString()!); if (titular is null) return null; break;
                case "clabe" when clabe is null: clabe = field.Value.GetString(); if (clabe is null || !ValidClabe(clabe)) return null; break;
                default: return null;
            }
        }
        return titular is not null && clabe is not null ? new(titular, clabe) : null;
    }

    private static string? NormalizeTitular(string value)
    {
        var normalized = value.Normalize(NormalizationForm.FormC);
        var output = new StringBuilder(40);
        var count = 0;
        var haveLetter = false;
        var space = false;
        foreach (var rune in normalized.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                space = count != 0;
                haveLetter = false;
                continue;
            }
            if (Rune.IsLetter(rune)) haveLetter = true;
            else if (!haveLetter || Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark))
                return null;
            if (space) { output.Append(' '); count++; space = false; }
            if (++count > 40) return null;
            SpanAppend(output, rune);
        }
        return count == 0 ? null : output.ToString();
    }

    private static void SpanAppend(StringBuilder output, Rune rune)
    {
        Span<char> chars = stackalloc char[2];
        output.Append(chars[..rune.EncodeToUtf16(chars)]);
    }

    private static bool ValidClabe(string value)
    {
        if (value.Length != 18 || !value.All(char.IsAsciiDigit)) return false;
        ReadOnlySpan<int> weights = [3, 7, 1];
        var sum = 0;
        for (var i = 0; i < 17; i++) sum += (value[i] - '0') * weights[i % 3];
        return value[17] - '0' == (10 - sum % 10) % 10;
    }
}
