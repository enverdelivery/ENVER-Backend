using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace Enver.API.Features.Reports;

public sealed class ReportCursor
{
    private const int PositionSize = 24, TagSize = 32;
    private readonly byte[] key;

    public ReportCursor(string rootKeyBase64)
    {
        var root = Convert.FromBase64String(rootKeyBase64);
        try { key = HMACSHA256.HashData(root, "enver:reports:cursor:v1"u8); }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    public string Encode(Guid author, ReportPosition position)
    {
        Span<byte> bytes = stackalloc byte[PositionSize + TagSize];
        BinaryPrimitives.WriteInt64BigEndian(bytes, position.CreatedAt.Ticks);
        position.Id.TryWriteBytes(bytes[8..]);
        Sign(author, bytes[..PositionSize], bytes[PositionSize..]);
        return WebEncoders.Base64UrlEncode(bytes);
    }

    public bool TryDecode(string cursor, Guid author, out ReportPosition? position)
    {
        position = null;
        if (cursor.Length != 75) return false;
        byte[] bytes;
        try { bytes = WebEncoders.Base64UrlDecode(cursor); }
        catch (FormatException) { return false; }
        if (bytes.Length != PositionSize + TagSize || WebEncoders.Base64UrlEncode(bytes) != cursor) return false;
        Span<byte> expected = stackalloc byte[TagSize];
        Sign(author, bytes.AsSpan(0, PositionSize), expected);
        if (!CryptographicOperations.FixedTimeEquals(expected, bytes.AsSpan(PositionSize))) return false;
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        var id = new Guid(bytes.AsSpan(8, 16));
        if (ticks < 0 || ticks > DateTime.MaxValue.Ticks || id == Guid.Empty) return false;
        position = new(new DateTime(ticks, DateTimeKind.Utc), id);
        return true;
    }

    private void Sign(Guid author, ReadOnlySpan<byte> position, Span<byte> destination)
    {
        Span<byte> signed = stackalloc byte[16 + PositionSize];
        author.TryWriteBytes(signed);
        position.CopyTo(signed[16..]);
        HMACSHA256.HashData(key, signed, destination);
    }
}
