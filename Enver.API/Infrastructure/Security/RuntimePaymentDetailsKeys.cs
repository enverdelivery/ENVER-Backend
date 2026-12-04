using System.Globalization;
using System.Security.Cryptography;

namespace Enver.API.Infrastructure.Security;

/// <summary>Process-lifetime key ring from the protected, non-reloading runtime file.</summary>
public sealed class RuntimePaymentDetailsKeys : IPaymentDetailsKeys, IDisposable
{
    private const int KeyBytes = 32;
    private readonly Dictionary<int, byte[]> keys = [];
    public int? CurrentVersion { get; private set; }

    public RuntimePaymentDetailsKeys(IConfigurationSection? section)
    {
        if (section is null || !bool.TryParse(section["Enabled"], out var enabled) || !enabled)
            return;
        if (section.Value is not null || section.GetChildren().Any(x => x.Key is not ("Enabled" or "CurrentVersion" or "Keys")) ||
            section.GetSection("Enabled").GetChildren().Any() || section.GetSection("CurrentVersion").GetChildren().Any() ||
            !Version(section["CurrentVersion"], out var current)) return;

        var ring = section.GetSection("Keys");
        if (ring.Value is not null) return;
        var entries = ring.GetChildren().Take(33).ToArray();
        if (entries.Length is < 1 or > 32) return;
        Span<char> canonical = stackalloc char[44];
        foreach (var entry in entries)
        {
            var text = entry.Value;
            if (!Version(entry.Key, out var version) || entry.GetChildren().Any() || text is not { Length: 44 }) break;
            var bytes = new byte[KeyBytes];
            // Require canonical base64, separated key material per version, and no zero placeholder.
            if (!Convert.TryFromBase64String(text, bytes, out var count) || count != KeyBytes ||
                !Convert.TryToBase64Chars(bytes, canonical, out var written) || written != 44 ||
                !text.AsSpan().SequenceEqual(canonical) ||
                bytes.AsSpan().IndexOfAnyExcept((byte)0) < 0 ||
                keys.Values.Any(old => CryptographicOperations.FixedTimeEquals(old, bytes)) || !keys.TryAdd(version, bytes))
            {
                CryptographicOperations.ZeroMemory(bytes);
                break;
            }
        }
        canonical.Clear();
        if (keys.Count == entries.Length && keys.ContainsKey(current)) CurrentVersion = current;
        else Dispose();
    }

    public bool TryGetKey(int version, out ReadOnlyMemory<byte> key)
    {
        if (CurrentVersion is not null && keys.TryGetValue(version, out var value)) { key = value; return true; }
        key = default;
        return false;
    }

    public void Dispose()
    {
        CurrentVersion = null;
        foreach (var key in keys.Values) CryptographicOperations.ZeroMemory(key);
        keys.Clear();
    }

    private static bool Version(string? value, out int version) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out version) && version > 0 &&
        string.Equals(value, version.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
}
