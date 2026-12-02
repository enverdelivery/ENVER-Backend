using System.Globalization;
using System.Text;
using System.Text.Json;
using Enver.API.Features.Orders.Contracts;
using Microsoft.Net.Http.Headers;

namespace Enver.API.Features.Reports;

public sealed record ReportInput(string Category, string Description, Guid? MediaId)
{
    private const int MaxBodyBytes = 4 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static async Task<(int Status, ReportInput? Input)> ReadAsync(HttpRequest request, CancellationToken token)
    {
        if (request.ContentLength > MaxBodyBytes) return (413, null);
        var encodings = request.Headers.ContentEncoding;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) ||
            (type.Parameters.Count != 0 && (type.Parameters.Count != 1 ||
                !HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase))) ||
            (encodings.Count != 0 && (encodings.Count != 1 || !string.Equals(encodings[0], "identity", StringComparison.OrdinalIgnoreCase))))
            return (415, null);

        var bytes = new byte[MaxBodyBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        if (length > MaxBodyBytes) return (413, null);
        try
        {
            _ = Utf8.GetCharCount(bytes.AsSpan(0, length));
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            return (400, Parse(json.RootElement));
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        { return (400, null); }
        finally { Array.Clear(bytes); }
    }

    private static ReportInput? Parse(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object) return null;
        string? category = null, description = null;
        Guid? media = null;
        foreach (var property in json.EnumerateObject())
        {
            switch (property.Name)
            {
                case "category" when property.Value.ValueKind == JsonValueKind.String:
                    category = property.Value.GetString();
                    if (category is not ("Llegó demasiado tarde" or "Producto incorrecto o en mal estado" or
                        "Producto incompleto" or "No recibí mi pedido" or "Problema o conducta inapropiada" or "Otro motivo"))
                        return null;
                    break;
                case "description" when property.Value.ValueKind == JsonValueKind.String:
                    var normalized = property.Value.GetString()!.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                    if (normalized.Any(c => (char.IsControl(c) && c != '\n') ||
                        c is '\u061c' or '\u200e' or '\u200f' or (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069')))
                        return null;
                    description = normalized.Trim();
                    if (description.Length is < 1 or > 280) return null;
                    break;
                case "mediaId" when property.Value.ValueKind == JsonValueKind.Null:
                    break;
                case "mediaId" when property.Value.ValueKind == JsonValueKind.String && OrderInput.TryId(property.Value.GetString(), out var id):
                    media = id;
                    break;
                default:
                    return null;
            }
        }
        return category is null || description is null ? null : new(category, description, media);
    }

    public static bool TryPage(IQueryCollection query, ReportCursor cursor, Guid author, out int limit, out ReportPosition? after)
    {
        limit = 20;
        after = null;
        foreach (var (key, values) in query)
        {
            if (values.Count != 1 || values[0] is not { Length: > 0 } value) return false;
            if (key == "limit")
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 50)
                    return false;
            }
            else if (key != "cursor" || !cursor.TryDecode(value, author, out after)) return false;
        }
        return true;
    }
}
