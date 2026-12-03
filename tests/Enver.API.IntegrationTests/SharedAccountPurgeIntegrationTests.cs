using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Reports;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class SharedAccountPurgeIntegrationTests(AuthenticationDependenciesFixture fixture)
{
    [Fact]
    public Task Purge_preserves_counterpart_history_and_has_no_second_mutation() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var subject = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTime.UnixEpoch.AddDays(100);
        await scope.Users.InsertManyAsync(new[] { subject, other }.Select(id =>
            new UserDocument(id, "Fixture", $"{id:N}@example.test", "fixture", UserStatus.Active, now, now)), cancellationToken: ct);
        var exclusive = OrderRow(subject, null, OrderStatus.Published, Guid.NewGuid());
        var completed = OrderRow(subject, other, OrderStatus.Completed, Guid.NewGuid());
        var cancelled = OrderRow(other, subject, OrderStatus.Cancelled, null);
        var unrelated = OrderRow(other, null, OrderStatus.Published, Guid.NewGuid());
        var orders = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
        await orders.InsertManyAsync([exclusive, completed, cancelled, unrelated], cancellationToken: ct);
        var ratings = Rows(MongoRatingStore.CollectionName);
        var rating = Guid.NewGuid();
        await ratings.InsertOneAsync(new BsonDocument { { "_id", Uuid(rating) }, { "orderId", Uuid(completed.Id) },
            { "authorId", Uuid(other) }, { "recipientId", Uuid(subject) }, { "score", 4 }, { "comment", "private text" }, { "createdAt", now } }, cancellationToken: ct);
        var reportMedia = Guid.NewGuid();
        var hiddenReport = Guid.NewGuid();
        var ownReport = Guid.NewGuid();
        await Rows(MongoReportStore.CollectionName).InsertManyAsync(new[]
        {
            ReportRow(hiddenReport, completed.Id, subject, other, reportMedia),
            ReportRow(ownReport, cancelled.Id, other, subject, null)
        }, cancellationToken: ct);
        var receipts = Rows(MongoOrderRewardStore.ReceiptsCollection);
        await receipts.InsertManyAsync(new[] { exclusive, completed, cancelled }.Select(x => new BsonDocument
        {
            { "_id", new BsonDocument { { "orderId", Uuid(x.Id) }, { "key", Uuid(Guid.NewGuid()) } } }, { "delta", new BsonDecimal128(2) }
        }), cancellationToken: ct);
        await Rows(MongoMediaReservationStore.Reservations).InsertManyAsync(new[] { exclusive.MediaId!.Value, unrelated.MediaId!.Value }
            .Select(id => new BsonDocument { { "_id", Uuid(id) }, { "ownerId", Uuid(subject) } }), cancellationToken: ct);

        using var budget = new RequestBudget(20000, ct);
        var orderStore = new MongoOrderStore(scope.Database, scope.Options);
        var ratingStore = new MongoRatingStore(scope.Database, scope.Options);
        var reportStore = new MongoReportStore(scope.Database, scope.Options);
        Assert.Equal(OrderStoreStatus.Confirmed, (await orderStore.FindVisibleAsync(completed.Id, other, budget)).Status);
        Assert.NotNull(await ratingStore.FindByRelationAsync(completed.Id, other, subject, budget));
        Assert.Equal(ReportStoreStatus.Confirmed, (await reportStore.FindByAuthorAsync(ownReport, other, budget)).Status);
        Assert.Equal(ReportStoreStatus.Missing, (await reportStore.FindByAuthorAsync(hiddenReport, other, budget)).Status);

        using var session = await scope.Client.StartSessionAsync(cancellationToken: ct);
        var purge = new MongoSharedAccountPurge(scope.Database, scope.Options);
        Start();
        await Assert.ThrowsAsync<InvalidOperationException>(() => purge.ExecuteAsync(session, subject, ct));
        await session.CommitTransactionAsync(ct);
        Assert.Equal(4, await orders.CountDocumentsAsync(FilterDefinition<OrderDocument>.Empty, cancellationToken: ct));
        Assert.Equal(MongoAccountDeletionStore.Admission.Locked,
            await new MongoAccountDeletionStore(scope.Database, scope.Options).TryLockAsync(subject, ct));

        var first = await RunAsync();
        Assert.Equal(new[] { exclusive.MediaId.Value }, first.ExclusiveMediaCandidates);
        Assert.Equal(new[] { unrelated.MediaId.Value }, first.StillReferencedMedia);
        Assert.Equal(new[] { exclusive.MediaId.Value, completed.MediaId!.Value, reportMedia }.Order(), first.RemovedMediaReferences);
        Assert.Null(await orders.Find(x => x.Id == exclusive.Id).FirstOrDefaultAsync(ct));
        Assert.Equal(0, await ReceiptCount(exclusive.Id));
        Assert.Equal(0, await ReceiptCount(completed.Id));
        Assert.Equal(1, await ReceiptCount(cancelled.Id));
        var a = (await orderStore.FindVisibleAsync(completed.Id, other, budget)).Value!;
        var b = (await orderStore.FindOwnedAsync(cancelled.Id, other, budget)).Value!;
        Assert.Equal(OrderStatus.Completed, a.Status);
        Assert.Equal(OrderStatus.Cancelled, b.Status);
        Assert.Equal(other, a.RescuerId);
        Assert.Equal(other, b.OwnerId);
        Assert.NotEqual(subject, a.OwnerId);
        Assert.NotEqual(subject, b.RescuerId);
        Assert.NotEqual(a.OwnerId, b.RescuerId);
        Assert.Equal(a.OwnerId, a.Delivery!.Completed!.ActorId);
        Assert.Equal(other, a.Delivery.Accepted!.ActorId);
        Assert.Equal(b.RescuerId, b.Delivery!.Accepted!.ActorId);
        Assert.Equal(now, a.Delivery.Completed.At);
        Assert.Equal(now, b.CancelledAt);
        Assert.Equal(30, a.Draft.Amount);
        Assert.Equal("Usuario eliminado", a.RequesterName);
        Assert.Equal("Name fixture", b.RequesterName);
        Assert.Equal("Pedido histórico", a.Draft.Title);
        Assert.Null(a.Draft.SpecialInstructions);
        Assert.Null(a.Draft.Location.Detail);
        Assert.Null(a.Draft.MediaId);
        Assert.Equal(OrderStoreStatus.Missing, (await orderStore.FindVisibleAsync(completed.Id, Guid.NewGuid(), budget)).Status);
        var afterRating = await ratingStore.FindByRelationAsync(completed.Id, other, a.OwnerId, budget);
        Assert.Equal(4, afterRating!.Score);
        Assert.Null(afterRating.Comment);
        Assert.Null(await ratingStore.FindByRelationAsync(completed.Id, other, subject, budget));
        var visibleReport = (await reportStore.FindByAuthorAsync(ownReport, other, budget)).Value!;
        Assert.Equal(b.RescuerId, visibleReport.RescuerId);
        Assert.Null(visibleReport.Description);
        Assert.Equal(ReportStoreStatus.Missing, (await reportStore.FindByAuthorAsync(hiddenReport, other, budget)).Status);
        var hidden = await Rows(MongoReportStore.CollectionName).Find(new BsonDocument("_id", Uuid(hiddenReport))).SingleAsync(ct);
        Assert.Equal(Uuid(a.OwnerId), hidden["authorId"]);
        Assert.True(hidden["description"].IsBsonNull);
        Assert.False(hidden.Contains("mediaId"));

        var second = await RunAsync();
        Assert.Empty(second.RemovedMediaReferences);
        Assert.Equal(first.ExclusiveMediaCandidates.ToArray(), second.ExclusiveMediaCandidates.ToArray());
        Assert.Equal(3, await orders.CountDocumentsAsync(FilterDefinition<OrderDocument>.Empty, cancellationToken: ct));
        var persisted = await orders.Find(x => x.Id == completed.Id).SingleAsync(ct);
        Assert.NotEqual(completed.IdempotencyKey, persisted.IdempotencyKey);
        Assert.NotEqual(completed.Fingerprint, persisted.Fingerprint);
        Assert.Equal(a.OwnerId, persisted.OwnerId);
        Assert.Equal(UserStatus.DeletionLocked, (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);

        IMongoCollection<BsonDocument> Rows(string name) => scope.Database.GetCollection<BsonDocument>(name);
        Task<long> ReceiptCount(Guid id) => receipts.CountDocumentsAsync(new BsonDocument("_id.orderId", Uuid(id)), cancellationToken: ct);
        void Start() => session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, WriteConcern.WMajority));
        async Task<SharedAccountPurgeResult> RunAsync()
        {
            Start();
            var result = await purge.ExecuteAsync(session, subject, ct);
            await session.CommitTransactionAsync(ct);
            return result;
        }
        OrderDocument OrderRow(Guid owner, Guid? rescuer, OrderStatus status, Guid? media)
        {
            var order = new Order(Guid.NewGuid(), owner, rescuer, "Name fixture",
                new(OrderCategory.Food, "Free title", "Free notes", 30, new("Private location", null, null, null, null), DeliveryPreference.Now, media),
                Order.V1Currency, status, now, now, status == OrderStatus.Cancelled ? now : null)
            {
                Delivery = rescuer is { } r ? new(new(r, now), null, null, null, status == OrderStatus.Completed ? new(owner, now) : null) : null
            };
            return OrderDocument.From(new(order, Guid.NewGuid(), "original"));
        }
        BsonDocument ReportRow(Guid id, Guid order, Guid author, Guid rescuer, Guid? media)
        {
            var row = new BsonDocument { { "_id", Uuid(id) }, { "orderId", Uuid(order) }, { "authorId", Uuid(author) },
                { "rescuerId", Uuid(rescuer) }, { "category", "other" }, { "description", "private text" }, { "createdAt", now } };
            if (media is { } value) row.Add("mediaId", Uuid(value));
            return row;
        }
    });

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
}
