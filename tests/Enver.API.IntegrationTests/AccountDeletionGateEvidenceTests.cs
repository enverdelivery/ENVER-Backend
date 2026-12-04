using System.Diagnostics;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Ratings;
using Enver.API.Features.Reports;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit.Abstractions;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionGateEvidenceTests(AuthenticationDependenciesFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public Task Observes_winning_plans_and_measures_the_local_synchronous_purge() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        var db = scope.Database;
        using var setup = new RequestBudget(45000, default);
        var ct = setup.Token;
        const int background = 2048;
        var users = scope.Options.UsersCollectionName;
        var orders = MongoOrderStore.CollectionName;
        var reports = MongoReportStore.CollectionName;
        var ratings = MongoRatingStore.CollectionName;
        var reservations = MongoMediaReservationStore.Reservations;
        var now = DateTime.UtcNow.AddMinutes(-1);
        var account = Guid.NewGuid();
        var peer = Guid.NewGuid();
        await scope.Users.InsertManyAsync([User(account), User(peer)], cancellationToken: ct);
        var sample = OrderRow(account, peer, null, OrderStatus.Completed);
        Assert.Equal(Enver.API.Features.Orders.Application.OrderStoreStatus.Confirmed,
            (await new MongoOrderStore(db, scope.Options).InsertAsync(new(sample, Guid.NewGuid(), "fixture"), setup)).Status);
        Assert.True(await new MongoReportStore(db, scope.Options).EnsureIndexesAsync(setup));
        await new MongoRescuerEligibilityStore(db, scope.Options).PrepareAsync(setup);
        Assert.Equal(RatingInsert.Confirmed, await new MongoRatingStore(db, scope.Options)
            .InsertAsync(new(Guid.NewGuid(), sample.Id, account, peer, 5, null, now), setup));

        await scope.Users.InsertManyAsync(Enumerable.Range(0, background).Select(_ => User(Guid.NewGuid())), cancellationToken: ct);
        await db.GetCollection<OrderDocument>(orders).InsertManyAsync(Enumerable.Range(0, background).Select(i =>
        {
            var rescuer = Guid.NewGuid();
            var order = OrderRow(Guid.NewGuid(), rescuer, Guid.NewGuid(), i % 3 == 0 ? OrderStatus.Accepted : OrderStatus.Completed) with
                { Delivery = new(new(rescuer, now), null, null, null, null) };
            return OrderDocument.From(new(order, Guid.NewGuid(), "fixture"));
        }), cancellationToken: ct);
        await Rows(reports).InsertManyAsync(Enumerable.Range(0, background).Select(_ => ReportRow(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())), cancellationToken: ct);
        await Rows(ratings).InsertManyAsync(Enumerable.Range(0, background).Select(_ => new BsonDocument
        {
            { "_id", Uuid(Guid.NewGuid()) }, { "orderId", Uuid(Guid.NewGuid()) }, { "authorId", Uuid(Guid.NewGuid()) }, { "recipientId", Uuid(Guid.NewGuid()) }
        }), cancellationToken: ct);
        await Rows(reservations).InsertManyAsync(Enumerable.Range(0, background).Select(_ => Reservation(Guid.NewGuid(), Guid.NewGuid())), cancellationToken: ct);
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            await Rows(collection).InsertManyAsync(Enumerable.Range(0, background).Select(_ => new BsonDocument(field, Uuid(Guid.NewGuid()))), cancellationToken: ct);
        await db.CreateCollectionAsync(MongoAccountDeletionCoordinator.CollectionName, cancellationToken: ct);

        var possibleMedia = Uuid(Guid.NewGuid());
        var deletedId = Uuid(Guid.NewGuid()); // absence is the expensive read in the final transaction
        var f = Builders<BsonDocument>.Filter;
        await Explain("account-id", users, f.Eq("_id", Uuid(account)), 1);
        await Explain("active-delivery", orders, MongoAccountDeletionStore.ActiveDelivery(account).Render(OrderRender()), 1);
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            await Explain("private-" + collection, collection, f.Eq(field, deletedId));
        await Explain("shared-order-identities", orders, MongoSharedAccountPurge.OrderIdentity(Uuid(account)));
        await Explain("shared-rating-identities", ratings, MongoSharedAccountPurge.RatingIdentity(Uuid(account)));
        await Explain("shared-report-identities", reports, MongoSharedAccountPurge.ReportIdentity(Uuid(account)));
        await Explain("shared-reservation-inventory", reservations, f.Eq("ownerId", deletedId));
        await Explain("media-reservation-id", reservations, f.Eq("_id", possibleMedia), 1);
        await Explain("media-order-reference", orders, MongoSharedAccountPurge.MediaReferences([possibleMedia]), 1);
        await Explain("media-report-reference", reports, MongoSharedAccountPurge.MediaReferences([possibleMedia]), 1);
        await Explain("final-order-absence", orders, MongoSharedAccountPurge.OrderIdentity(deletedId), 1);
        await Explain("final-report-absence", reports, MongoSharedAccountPurge.ReportIdentity(deletedId), 1);
        await Explain("final-rating-absence", ratings, MongoSharedAccountPurge.RatingIdentity(deletedId), 1);
        await Explain("final-reservation-owner-absence", reservations, f.Eq("ownerId", deletedId), 1);
        await Explain("final-reservation-id-absence", reservations, f.In("_id", new[] { possibleMedia }), 1);

        foreach (var size in new[] { 1, 16 })
        {
            for (var repeat = 1; repeat <= 3; repeat++)
            {
                var subject = Guid.NewGuid();
                await scope.Users.InsertOneAsync(User(subject), cancellationToken: ct);
                var storage = new AccountMediaCleanupIntegrationTests.VersionedStorage();
                for (var j = 0; j < size; j++)
                {
                    var orderMedia = Guid.NewGuid(); var reportMedia = Guid.NewGuid();
                    var order = OrderRow(subject, peer, orderMedia, OrderStatus.Completed);
                    await db.GetCollection<OrderDocument>(orders).InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "fixture")), cancellationToken: ct);
                    await Rows(reports).InsertOneAsync(ReportRow(order.Id, subject, peer, reportMedia), cancellationToken: ct);
                    foreach (var mediaId in new[] { orderMedia, reportMedia })
                    {
                        await Rows(reservations).InsertOneAsync(Reservation(subject, mediaId), cancellationToken: ct);
                        storage.Versions[OrderMediaService.StagingKey(subject, mediaId, "jpg")] = ["staging", "null", "staging-marker"];
                        storage.Versions[OrderMediaService.FinalKey(mediaId)] = ["final", "null", "final-marker"];
                    }
                }
                foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
                    await Rows(collection).InsertOneAsync(new BsonDocument(field, Uuid(subject)), cancellationToken: ct);

                var accounts = new MongoAccountDeletionStore(db, scope.Options);
                var service = new AccountDeletionService(accounts, new MongoCompleteAccountPurge(db, scope.Options, storage, storage, TimeProvider.System));
                using var budget = new RequestBudget(2000, ct);
                var started = Stopwatch.GetTimestamp();
                var outcome = await service.ExecuteAsync(subject, budget.Token);
                var elapsed = Stopwatch.GetElapsedTime(started);
                var state = await accounts.ReadAccountAsync(subject, ct);
                var plan = await Rows(MongoAccountDeletionCoordinator.CollectionName).Find(f.Eq("_id", Uuid(subject))).FirstOrDefaultAsync(ct);
                output.WriteLine($"BUDGET orders={size} reports={size} candidates={size * 2} versionsPerKey=3 repeat={repeat} elapsedMs={elapsed.TotalMilliseconds:F1} outcome={outcome} cancellation={budget.Cause} state={state} checkpoint={(plan is null ? "none" : plan["completed"].ToString())} deletes={storage.Calls.Count} finalChecks={storage.VerifiedKeys.Count}");
                // The evidence probe does not hide or normalize a slow outcome; only a timely
                // completion may count toward the measured 2 s gate. This double adds no AWS delay.
                if (outcome == AccountDeletionOutcome.Completed)
                {
                    Assert.Equal(DeletionAccountState.Missing, state);
                    Assert.Null(plan);
                    Assert.Equal(size * 4, storage.VerifiedKeys.Count);
                }
                else Assert.Equal(AccountDeletionOutcome.Unavailable, outcome);
            }
        }

        async Task Explain(string name, string collection, FilterDefinition<BsonDocument> filter, int? limit = null)
        {
            var find = new BsonDocument { { "find", collection }, { "filter", filter.Render(new(Rows(collection).DocumentSerializer, db.Settings.SerializerRegistry)) } };
            if (limit is { } max) find.Add("limit", max);
            var result = await db.RunCommandAsync<BsonDocument>(new BsonDocument { { "explain", find }, { "verbosity", "executionStats" } }, cancellationToken: ct);
            var winning = result["queryPlanner"]["winningPlan"].AsBsonDocument;
            var fields = PlanNodes(winning).Where(x => x.Contains("stage"))
                .Select(x => x["stage"].AsString + (x.TryGetValue("indexName", out var index) ? ":" + index.AsString : "")).Distinct();
            var stats = result["executionStats"];
            output.WriteLine($"PLAN {name} {string.Join(',', fields)} keys={stats["totalKeysExamined"]} docs={stats["totalDocsExamined"]} returned={stats["nReturned"]}");
        }
        RenderArgs<OrderDocument> OrderRender() => new(db.GetCollection<OrderDocument>(orders).DocumentSerializer, db.Settings.SerializerRegistry);
        IMongoCollection<BsonDocument> Rows(string name) => db.GetCollection<BsonDocument>(name);
        UserDocument User(Guid id) => new(id, "Fixture", $"{id:N}@example.invalid", "fixture", UserStatus.Active, now, now);
        Order OrderRow(Guid owner, Guid rescuer, Guid? media, OrderStatus status) => new(Guid.NewGuid(), owner, rescuer, "Fixture",
            new(OrderCategory.Food, "Fixture", null, 30, new("Fixture", null, null, null, null), DeliveryPreference.Now, media),
            Order.V1Currency, status, now, now, null);
        BsonDocument Reservation(Guid owner, Guid media) => new()
        {
            { "_id", Uuid(media) }, { "ownerId", Uuid(owner) }, { "contentType", "image/jpeg" },
            { "objectKey", OrderMediaService.StagingKey(owner, media, "jpg") }, { "uploadExpiresAt", now }, { MongoMediaReservationStore.Managed, true }
        };
        BsonDocument ReportRow(Guid order, Guid owner, Guid rescuer, Guid media) => new()
        {
            { "_id", Uuid(Guid.NewGuid()) }, { "orderId", Uuid(order) }, { "authorId", Uuid(owner) }, { "rescuerId", Uuid(rescuer) },
            { "category", "Otro motivo" }, { "description", "synthetic" }, { "createdAt", now }, { "mediaId", Uuid(media) }
        };
    });

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
    private static IEnumerable<BsonDocument> PlanNodes(BsonValue node)
    {
        if (node is BsonDocument doc)
        {
            yield return doc;
            foreach (var child in doc.Values)
            foreach (var descendant in PlanNodes(child)) yield return descendant;
        }
        else if (node is BsonArray array)
            foreach (var child in array)
            foreach (var descendant in PlanNodes(child)) yield return descendant;
    }
}
