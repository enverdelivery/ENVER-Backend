using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Enver.API.Infrastructure.Security;
using Microsoft.Extensions.Configuration;

namespace Enver.RuntimeConfig.Materializer;

internal static class PaymentKeyMaterialization
{
    internal const string Section = "PaymentDetailsEncryption";
    private const string Prefix = "arn:aws:secretsmanager:us-east-1:926925605666:secret:enver/dev/api/payment-details-";

    internal static SecretPin Pin(string arn, string version)
    {
        if (!arn.StartsWith(Prefix, StringComparison.Ordinal) || arn.Length != Prefix.Length + 6 ||
            !arn[Prefix.Length..].All(char.IsAsciiLetterOrDigit) || !Guid.TryParseExact(version, "D", out var id) || id == Guid.Empty)
            throw new DeliveryFailure("usage-invalid");
        return new("payment-details", arn, version);
    }

    internal static JsonObject Parse(string value)
    {
        if (value.Length > 8192) throw new DeliveryFailure("schema-invalid");
        var wrapped = Encoding.UTF8.GetBytes("{\"" + Section + "\":" + value + "}");
        try
        {
            using var json = JsonDocument.Parse(wrapped, new JsonDocumentOptions { MaxDepth = 4, AllowDuplicateProperties = false });
            var root = json.RootElement.GetProperty(Section);
            if (json.RootElement.EnumerateObject().Count() != 1 || root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("Enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("CurrentVersion", out var version) || version.ValueKind != JsonValueKind.Number ||
                !root.TryGetProperty("Keys", out var keys) || keys.ValueKind != JsonValueKind.Object ||
                keys.EnumerateObject().Any(k => k.Value.ValueKind != JsonValueKind.String)) throw new DeliveryFailure("schema-invalid");
            using var stream = new MemoryStream(wrapped);
            using var config = (ConfigurationRoot)new ConfigurationBuilder().AddJsonStream(stream).Build();
            using var ring = new RuntimePaymentDetailsKeys(config.GetSection(Section));
            if (ring.CurrentVersion is null) throw new DeliveryFailure("schema-invalid");
            return JsonNode.Parse(root.GetRawText())!.AsObject();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        { throw new DeliveryFailure("schema-invalid"); }
        finally { CryptographicOperations.ZeroMemory(wrapped); }
    }
}
