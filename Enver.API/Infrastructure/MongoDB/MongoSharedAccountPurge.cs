using Enver.API.Configuration;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

// Provisional until the caller confirms commit. No reservations or external objects are changed here.
internal sealed record SharedAccountPurgeResult(IReadOnlyList<Guid> ExclusiveMediaCandidates,
    IReadOnlyList<Guid> StillReferencedMedia, IReadOnlyList<Guid> RemovedMediaReferences);

internal sealed class MongoSharedAccountPurge(IMongoDatabase database, MongoDbOptions options)
{
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;
    private static readonly string[] DeliveryActors = ["accepted", "started", "arrived", "completionRequested", "completed"];
    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);

    internal async Task<SharedAccountPurgeResult> ExecuteAsync(IClientSessionHandle session, Guid subject, CancellationToken token)
    {
        if (subject == Guid.Empty || !session.IsInTransaction)
            throw new InvalidOperationException("Shared purge requires a subject and an active transaction.");
        if (!await database.GetCollection<UserDocument>(options.UsersCollectionName)
            .Find(session, x => x.Id == subject && x.Status == UserStatus.DeletionLocked).AnyAsync(token))
            throw new InvalidOperationException("Shared purge requires a locked account.");

        var old = Uuid(subject);
        var orders = Collection(MongoOrderStore.CollectionName);
        var ratings = Collection(MongoRatingStore.CollectionName);
        var reports = Collection(MongoReportStore.CollectionName);
        var receipts = Collection(MongoOrderRewardStore.ReceiptsCollection);
        var reservations = Collection(MongoMediaReservationStore.Reservations);
        // Inventory grants, not just references: the reservation transaction serializes with
        // DeletionLocked, including grants whose POST has not yet reached staging.
        var owned = (await reservations.Find(session, F.Eq("ownerId", old)).Project(new BsonDocument("_id", 1))
            .ToListAsync(token)).Select(x => ReadId(x["_id"])).ToHashSet();
        var removed = new HashSet<Guid>();

        var orderFilter = OrderIdentity(old);
        var ratingFilter = RatingIdentity(old);
        var reportFilter = ReportIdentity(old);
        var linkedIds = (await RelationIdsAsync(ratings, ratingFilter)).Concat(await RelationIdsAsync(reports, reportFilter)).Distinct().ToArray();
        if (linkedIds.Length > 0) orderFilter |= F.In("_id", linkedIds);
        var candidates = await orders.Find(session, orderFilter).ToListAsync(token);
        var presentIds = candidates.Select(x => x["_id"]).ToHashSet();
        if (linkedIds.Any(x => !presentIds.Contains(x)))
            throw new InvalidOperationException("Shared purge cannot classify an orphaned history relation.");

        // Admission normally excludes these; never anonymize an in-flight delivery if the caller is wrong.
        var decoded = candidates.Select(x => (Row: x, Order: BsonSerializer.Deserialize<OrderDocument>(x))).ToArray();
        if (decoded.Any(x => AccountDeletionPolicy.ActiveStates.Contains(x.Order.Status)))
            throw new InvalidOperationException("Shared purge cannot change an active delivery.");

        foreach (var (row, order) in decoded)
        {
            var id = row["_id"];
            var relation = F.Eq("orderId", id);
            var ownerRemoved = order.OwnerId == subject;
            if (ownerRemoved && order.Status == OrderStatus.Published && order.RescuerId is null && order.Delivery is null &&
                !await ratings.Find(session, relation).AnyAsync(token) && !await reports.Find(session, relation).AnyAsync(token))
            {
                TrackMedia(row, removed);
                await receipts.DeleteManyAsync(session, F.Eq("_id.orderId", id), cancellationToken: token);
                await orders.DeleteOneAsync(session, F.Eq("_id", id), cancellationToken: token);
                continue;
            }

            var marker = Uuid(Guid.NewGuid());
            var changes = new BsonDocument
            {
                { "title", "Pedido histórico" }, { "specialInstructions", BsonNull.Value },
                { "location", new BsonDocument { { "detail", BsonNull.Value }, { "lat", BsonNull.Value },
                    { "lng", BsonNull.Value }, { "addressLabel", BsonNull.Value }, { "habitualPlaceLabel", BsonNull.Value } } },
                { "mediaId", BsonNull.Value }
            };
            if (ownerRemoved)
            {
                changes.Add("ownerId", marker);
                changes.Add("requesterName", "Usuario eliminado");
                changes.Add("idempotencyKey", Uuid(Guid.NewGuid()));
                changes.Add("fingerprint", Guid.NewGuid().ToString("N"));
                // Receipts cannot be replayed when the original owner no longer owns the order.
                await receipts.DeleteManyAsync(session, F.Eq("_id.orderId", id), cancellationToken: token);
            }
            if (order.RescuerId == subject) changes.Add("rescuerId", marker);
            if (row.GetValue("delivery", BsonNull.Value) is BsonDocument delivery)
                foreach (var role in DeliveryActors)
                    if (delivery.GetValue(role, BsonNull.Value) is BsonDocument mark && mark.GetValue("actorId", BsonNull.Value).Equals(old))
                        changes.Add($"delivery.{role}.actorId", marker);
            TrackMedia(row, removed);
            await orders.UpdateOneAsync(session, F.Eq("_id", id), new BsonDocument
            { { "$set", changes }, { "$unset", new BsonDocument("moderatedMediaVersion", 1) } }, cancellationToken: token);

            foreach (var rating in await ratings.Find(session, relation & ratingFilter).ToListAsync(token))
                await RedactAsync(ratings, rating, "comment", ["authorId", "recipientId"], marker, false);
            foreach (var report in await reports.Find(session, relation & reportFilter).ToListAsync(token))
                await RedactAsync(reports, report, "description", ["authorId", "rescuerId"], marker, true);
        }

        var lookup = owned.Concat(removed).Distinct().Select(Uuid).ToArray();
        var referenced = new HashSet<Guid>();
        if (lookup.Length > 0)
            foreach (var collection in new[] { orders, reports })
                foreach (var row in await collection.Find(session, MediaReferences(lookup))
                    .Project(new BsonDocument("mediaId", 1)).ToListAsync(token))
                    TrackMedia(row, referenced);
        return new(owned.Except(referenced).Order().ToArray(), referenced.Order().ToArray(), removed.Order().ToArray());

        async Task<IEnumerable<BsonValue>> RelationIdsAsync(IMongoCollection<BsonDocument> collection, FilterDefinition<BsonDocument> filter) =>
            (await collection.Find(session, filter).Project(new BsonDocument("orderId", 1)).ToListAsync(token)).Select(x => x["orderId"]);

        async Task RedactAsync(IMongoCollection<BsonDocument> collection, BsonDocument row, string text,
            string[] actors, BsonBinaryData marker, bool evidence)
        {
            var set = new BsonDocument(text, BsonNull.Value);
            foreach (var field in actors)
                if (row[field].Equals(old)) set.Add(field, marker);
            var update = new BsonDocument("$set", set);
            if (evidence)
            {
                TrackMedia(row, removed);
                update.Add("$unset", new BsonDocument("mediaId", 1));
            }
            await collection.UpdateOneAsync(session, F.Eq("_id", row["_id"]), update, cancellationToken: token);
        }
    }

    internal static FilterDefinition<BsonDocument> OrderIdentity(BsonBinaryData subject) =>
        F.Eq("ownerId", subject) | F.Eq("rescuerId", subject) |
        F.Or(DeliveryActors.Select(x => F.Eq($"delivery.{x}.actorId", subject)));

    internal static FilterDefinition<BsonDocument> RatingIdentity(BsonBinaryData subject) =>
        F.Eq("authorId", subject) | F.Eq("recipientId", subject);

    internal static FilterDefinition<BsonDocument> ReportIdentity(BsonBinaryData subject) =>
        F.Eq("authorId", subject) | F.Eq("rescuerId", subject);

    // The existing unique media indexes are partial on BSON binary. Make the same
    // condition explicit so Mongo can select those indexes for exact UUID lookups.
    internal static FilterDefinition<BsonDocument> MediaReferences(IEnumerable<BsonBinaryData> ids) =>
        F.Type("mediaId", BsonType.Binary) & F.In("mediaId", ids);

    private IMongoCollection<BsonDocument> Collection(string name) => database.GetCollection<BsonDocument>(name);
    private static Guid ReadId(BsonValue value) => value.AsBsonBinaryData.ToGuid(GuidRepresentation.Standard);
    private static void TrackMedia(BsonDocument row, HashSet<Guid> ids)
    {
        if (row.TryGetValue("mediaId", out var media) && !media.IsBsonNull) ids.Add(ReadId(media));
    }
}
