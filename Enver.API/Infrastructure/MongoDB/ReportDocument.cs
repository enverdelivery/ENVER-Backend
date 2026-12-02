using Enver.API.Features.Reports;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Enver.API.Infrastructure.MongoDB;

[BsonIgnoreExtraElements(false)]
internal sealed class ReportDocument
{
    [BsonId, BsonRequired, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid Id { get; init; }
    [BsonElement("orderId"), BsonRequired, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid OrderId { get; init; }
    [BsonElement("authorId"), BsonRequired, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid AuthorId { get; init; }
    [BsonElement("rescuerId"), BsonRequired, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid RescuerId { get; init; }
    [BsonElement("category"), BsonRequired] public required string Category { get; init; }
    [BsonElement("description"), BsonRequired] public string? Description { get; init; }
    [BsonElement("mediaId"), BsonIgnoreIfNull, BsonGuidRepresentation(GuidRepresentation.Standard)] public Guid? MediaId { get; init; }
    [BsonElement("createdAt"), BsonRequired, BsonDateTimeOptions(Kind = DateTimeKind.Utc)] public DateTime CreatedAt { get; init; }

    public static ReportDocument From(Report row) => new()
    {
        Id = row.Id, OrderId = row.OrderId, AuthorId = row.AuthorId, RescuerId = row.RescuerId,
        Category = row.Category, Description = row.Description, MediaId = row.MediaId, CreatedAt = row.CreatedAt
    };

    public Report ToReport() => new(Id, OrderId, AuthorId, RescuerId, Category, Description, MediaId, CreatedAt);
}
