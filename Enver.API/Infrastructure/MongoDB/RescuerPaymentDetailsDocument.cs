using Enver.API.Features.Users.Application;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace Enver.API.Infrastructure.MongoDB;

[BsonIgnoreExtraElements(false)]
internal sealed class RescuerPaymentDetailsDocument
{
    [BsonId, BsonRequired, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; init; }
    [BsonElement("keyVersion"), BsonRequired] public int KeyVersion { get; init; }
    [BsonElement("nonce"), BsonRequired] public required byte[] Nonce { get; init; }
    [BsonElement("tag"), BsonRequired] public required byte[] Tag { get; init; }
    [BsonElement("ciphertext"), BsonRequired] public required byte[] Ciphertext { get; init; }

    public static RescuerPaymentDetailsDocument From(EncryptedPaymentDetails row) => new()
    { Id = row.Owner, KeyVersion = row.KeyVersion, Nonce = row.Nonce, Tag = row.Tag, Ciphertext = row.Ciphertext };

    public static EncryptedPaymentDetails Read(BsonDocument row)
    {
        if (row.ElementCount != 5 || row.GetValue("_id", BsonNull.Value) is not BsonBinaryData { SubType: BsonBinarySubType.UuidStandard } id ||
            row.GetValue("keyVersion", BsonNull.Value) is not BsonInt32 { Value: > 0 } version)
            throw new FormatException("Formato BSON bancario incompatible.");
        return new(id.ToGuid(), version.Value, Bytes("nonce", 12, 12), Bytes("tag", 16, 16), Bytes("ciphertext", 1, 1024));

        byte[] Bytes(string name, int min, int max) =>
            row.GetValue(name, BsonNull.Value) is BsonBinaryData { SubType: BsonBinarySubType.Binary } bin &&
            bin.Bytes.Length >= min && bin.Bytes.Length <= max ? bin.Bytes : throw new BsonSerializationException("Formato BSON bancario incompatible.");
    }
}
