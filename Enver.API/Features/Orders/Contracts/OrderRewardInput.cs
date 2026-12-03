using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace Enver.API.Features.Orders.Contracts;

// Representación interna de una solicitud ya parseada, no un DTO para model binding.
internal sealed class OrderRewardInput(Guid orderId, Guid key, decimal delta)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public Guid OrderId { get; } = orderId;
    public Guid Key { get; } = key;
    public decimal Delta { get; } = delta;

    public static async ValueTask<(int ErrorStatus, OrderRewardInput? Input)> ReadAsync(
        HttpRequest request, string? routeId, CancellationToken token)
    {
        var keys = request.Headers[OrderRewardContract.IdempotencyHeader];
        if (!OrderInput.TryId(routeId, out var id) || keys.Count != 1 || !OrderInput.TryId(keys[0], out var key) ||
            request.QueryString.HasValue)
            return (400, null);

        if (request.ContentLength > OrderRewardContract.MaxBodyBytes) return (413, null);
        var encodings = request.Headers.ContentEncoding;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !media.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            (media.Parameters.Count != 0 && (media.Parameters.Count != 1 ||
                !HeaderUtilities.RemoveQuotes(media.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase))) ||
            (encodings.Count != 0 && (encodings.Count != 1 || !string.Equals(encodings[0], "identity", StringComparison.OrdinalIgnoreCase))))
            return (415, null);

        var bytes = new byte[OrderRewardContract.MaxBodyBytes + 1];
        var length = 0;
        try
        {
            while (length < bytes.Length)
            {
                var read = await request.Body.ReadAsync(bytes.AsMemory(length), token);
                if (read == 0) break;
                length += read;
            }
            if (length > OrderRewardContract.MaxBodyBytes) return (413, null);
            _ = Utf8.GetCharCount(bytes.AsSpan(0, length));
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions
            {
                MaxDepth = 4, AllowDuplicateProperties = false, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow
            });
            if (json.RootElement.ValueKind != JsonValueKind.Object) return (400, null);
            var fields = json.RootElement.EnumerateObject();
            if (!fields.MoveNext() || !fields.Current.NameEquals(OrderRewardContract.DeltaField) ||
                fields.Current.Value.ValueKind != JsonValueKind.String ||
                !OrderInput.TryAmount(fields.Current.Value.GetString(), out var amount) || fields.MoveNext())
                return (400, null);
            return (0, new OrderRewardInput(id, key, amount));
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        { return (400, null); }
        finally { Array.Clear(bytes); }
    }
}
