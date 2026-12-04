using System.Net;
using System.Net.Http.Headers;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionHttpContractTests(AuthenticationDependenciesFixture fixture)
{
    private const string Me = "/api/v1/users/me";

    [Fact]
    public async Task Deletes_only_the_validated_subject_and_returns_an_empty_204_after_purge()
    {
        var storage = new LocalStorage();
        await using var scope = await OpenAsync(storage);
        using var setup = new RequestBudget(15000, default);
        var (subject, jwt) = await OrdersIntegrationTests.SeedAsync(scope, "delete-owner@uttt.edu.mx", setup);
        var (peer, peerJwt) = await OrdersIntegrationTests.SeedAsync(scope, "delete-peer@uttt.edu.mx", setup);
        var ct = setup.Token;
        var image = await ReserveAsync(scope, subject, setup);
        var evidence = await ReserveAsync(scope, subject, setup);
        var exclusiveKeys = new[] { SeedVersions(storage, subject, image), SeedVersions(storage, subject, evidence) }
            .SelectMany(keys => keys).Order(StringComparer.Ordinal).ToArray();
        var peerImage = await ReserveAsync(scope, peer, setup);
        var peerKeys = SeedVersions(storage, peer, peerImage);
        var historical = await OrderAsync(scope, subject, peer, OrderStatus.Completed, image, setup);
        var orderRows = Rows(scope, MongoOrderStore.CollectionName);
        Assert.Equal(1, (await orderRows.UpdateOneAsync(Id(historical),
            Builders<BsonDocument>.Update.Set("moderatedMediaVersion", "fixture-version"), cancellationToken: ct)).ModifiedCount);
        var exclusive = await OrderAsync(scope, subject, null, OrderStatus.Published, null, setup);
        var reportId = Guid.NewGuid();
        var ratingId = Guid.NewGuid();
        var reports = Rows(scope, MongoReportStore.CollectionName);
        var ratings = Rows(scope, MongoRatingStore.CollectionName);
        await reports.InsertOneAsync(new BsonDocument
        {
            { "_id", Uuid(reportId) }, { "orderId", Uuid(historical) }, { "authorId", Uuid(subject) }, { "rescuerId", Uuid(peer) },
            { "category", "Otro motivo" }, { "description", "synthetic private report" }, { "mediaId", Uuid(evidence) }, { "createdAt", DateTime.UtcNow }
        }, cancellationToken: ct);
        await ratings.InsertOneAsync(new BsonDocument
        {
            { "_id", Uuid(ratingId) }, { "orderId", Uuid(historical) }, { "authorId", Uuid(subject) }, { "recipientId", Uuid(peer) },
            { "score", 5 }, { "comment", "synthetic private rating" }, { "createdAt", DateTime.UtcNow }
        }, cancellationToken: ct);
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
        {
            await Rows(scope, collection).InsertManyAsync(new[] { subject, peer }.Select(id =>
                new BsonDocument { { field, Uuid(id) }, { "synthetic", "private fixture data" } }), cancellationToken: ct);
        }
        var receipts = Rows(scope, MongoOrderModerationStore.CollectionName);
        Assert.Equal(1, await receipts.CountDocumentsAsync(new BsonDocument("ownerId", Uuid(subject)), cancellationToken: ct));

        using (var noAuth = await scope.Client.DeleteAsync(Me, ct)) Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
        using (var body = await DeleteAsync(scope, jwt, payload: $$"""{"sub":"{{peer:D}}"}"""))
            await scope.AssertProblemAsync(body, 400, "validation_failed");
        using (var query = await DeleteAsync(scope, jwt, $"{Me}?sub={peer:D}"))
            await scope.AssertProblemAsync(query, 400, "validation_failed");
        await AssertStateAsync(scope, subject, DeletionAccountState.Active, ct);
        await AssertStateAsync(scope, peer, DeletionAccountState.Active, ct);
        Assert.False(await Plans(scope).Find(Id(subject)).AnyAsync(ct));
        Assert.Empty(storage.Versions.Calls);

        using (var response = await DeleteAsync(scope, jwt)) await Assert204Async(response);
        await AssertRemovedAsync(scope, subject, ct);
        Assert.Equal(0, await receipts.CountDocumentsAsync(new BsonDocument("ownerId", Uuid(subject)), cancellationToken: ct));
        Assert.Equal(1, await receipts.CountDocumentsAsync(new BsonDocument("ownerId", Uuid(peer)), cancellationToken: ct));
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            Assert.Equal(1, await Rows(scope, collection).CountDocumentsAsync(new BsonDocument(field, Uuid(peer)), cancellationToken: ct));
        await AssertStateAsync(scope, peer, DeletionAccountState.Active, ct);
        Assert.False(await Orders(scope).Find(x => x.Id == exclusive).AnyAsync(ct));
        var order = await Orders(scope).Find(x => x.Id == historical).SingleAsync(ct);
        Assert.NotEqual(subject, order.OwnerId);
        Assert.NotEqual(Guid.Empty, order.OwnerId);
        Assert.NotEqual(peer, order.OwnerId);
        Assert.Equal(peer, order.RescuerId);
        Assert.Equal(OrderStatus.Completed, order.Status);
        Assert.Equal(30, order.Amount);
        Assert.Equal(Order.V1Currency, order.Currency);
        Assert.Equal("Pedido histórico", order.Title);
        Assert.Equal("Usuario eliminado", order.RequesterName);
        Assert.Null(order.Location.Detail);
        Assert.Null(order.SpecialInstructions);
        Assert.Null(order.MediaId);
        Assert.False((await orderRows.Find(Id(historical)).SingleAsync(ct)).Contains("moderatedMediaVersion"));
        Assert.Equal(peer, order.Delivery?.Accepted?.ActorId);
        Assert.Equal(order.OwnerId, order.Delivery?.Completed?.ActorId);
        var report = await reports.Find(Id(reportId)).SingleAsync(ct);
        var rating = await ratings.Find(Id(ratingId)).SingleAsync(ct);
        Assert.Equal(Uuid(order.OwnerId), report["authorId"]);
        Assert.Equal(Uuid(order.OwnerId), rating["authorId"]);
        Assert.Equal(Uuid(peer), report["rescuerId"]);
        Assert.Equal(Uuid(peer), rating["recipientId"]);
        Assert.Equal(Uuid(historical), report["orderId"]);
        Assert.Equal(Uuid(historical), rating["orderId"]);
        Assert.Equal("Otro motivo", report["category"].AsString);
        Assert.Equal(5, rating["score"].AsInt32);
        Assert.True(report["description"].IsBsonNull);
        Assert.True(rating["comment"].IsBsonNull);
        Assert.False(report.Contains("mediaId"));
        Assert.Equal(exclusiveKeys, storage.Versions.VerifiedKeys.Order(StringComparer.Ordinal));
        Assert.All(exclusiveKeys, key => Assert.Empty(storage.Versions.Versions[key]));
        Assert.All(peerKeys, key => Assert.Equal(3, storage.Versions.Versions[key].Count));
        Assert.True(await Reservations(scope).Find(Id(peerImage)).AnyAsync(ct));
        using var peerRead = await OrdersIntegrationTests.SendAsync(scope, peerJwt, HttpMethod.Get, $"/api/v1/orders/{historical:D}");
        Assert.Equal(HttpStatusCode.OK, peerRead.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejects_active_delivery_for_either_role_without_purging(bool owner)
    {
        var storage = new LocalStorage();
        await using var scope = await OpenAsync(storage);
        using var setup = new RequestBudget(10000, default);
        var (subject, jwt) = await OrdersIntegrationTests.SeedAsync(scope, "active-subject@uttt.edu.mx", setup);
        var (peer, _) = await OrdersIntegrationTests.SeedAsync(scope, "active-peer@uttt.edu.mx", setup);
        var ct = setup.Token;
        var order = await OrderAsync(scope, owner ? subject : peer, owner ? peer : subject, OrderStatus.Accepted, null, setup);
        var profiles = Rows(scope, MongoUserProfileStore.CollectionName);
        await profiles.InsertOneAsync(Id(subject), cancellationToken: ct);

        using var response = await DeleteAsync(scope, jwt);
        await scope.AssertProblemAsync(response, 409, "active_delivery_conflict");
        await AssertStateAsync(scope, subject, DeletionAccountState.Active, ct);
        Assert.True(await profiles.Find(Id(subject)).AnyAsync(ct));
        Assert.False(await Plans(scope).Find(Id(subject)).AnyAsync(ct));
        Assert.Equal(OrderStatus.Accepted, (await Orders(scope).Find(x => x.Id == order).SingleAsync(ct)).Status);
        Assert.Empty(storage.Versions.Calls);
        Assert.Empty(storage.Versions.VerifiedKeys);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejects_managed_put_while_in_flight_or_when_its_outcome_is_unknown(bool inFlight)
    {
        var storage = new LocalStorage();
        await using var scope = await OpenAsync(storage);
        using var setup = new RequestBudget(10000, default);
        var (subject, jwt) = await OrdersIntegrationTests.SeedAsync(scope, "open-upload@uttt.edu.mx", setup);
        var ct = setup.Token;
        var media = await ReserveAsync(scope, subject, setup);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/media/{media:D}/upload")
        {
            Content = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xD9])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        request.Content.Headers.ContentLength = 4;
        var upload = scope.Client.SendAsync(request, ct);
        try
        {
            var attempt = await storage.Dispatched.Task.WaitAsync(ct);
            if (inFlight) Assert.False(upload.IsCompleted);
            else
            {
                storage.Terminal.TrySetResult(MediaCopyOutcome.Unknown);
                var unknown = await upload;
                await scope.AssertProblemAsync(unknown, 503, "temporarily_unavailable");
            }

            using var deletion = await DeleteAsync(scope, jwt);
            await scope.AssertProblemAsync(deletion, 503, "temporarily_unavailable");
            await AssertStateAsync(scope, subject, DeletionAccountState.Locked, ct);
            Assert.False((await Plans(scope).Find(Id(subject)).SingleAsync(ct))["completed"].AsBoolean);
            var row = await Reservations(scope).Find(Id(media)).SingleAsync(ct);
            Assert.Equal(Uuid(attempt), row[MongoMediaReservationStore.UploadAttempt]["id"]);
            Assert.Equal(MongoMediaReservationStore.CopyStarted, row[MongoMediaReservationStore.UploadAttempt]["state"].AsString);
            Assert.Empty(storage.Versions.Calls);
            Assert.Empty(storage.Versions.VerifiedKeys);
            if (inFlight) Assert.False(upload.IsCompleted);
        }
        finally
        {
            storage.Terminal.TrySetResult(MediaCopyOutcome.Unknown);
            using var drained = await upload;
        }
    }

    [Fact]
    public async Task Not_confirmable_then_completed_checkpoint_revalidates_exact_keys_and_retries_safely()
    {
        var storage = new LocalStorage();
        await using var scope = await OpenAsync(storage);
        using var setup = new RequestBudget(15000, default);
        var (subject, jwt) = await OrdersIntegrationTests.SeedAsync(scope, "retry-owner@uttt.edu.mx", setup);
        var (peer, _) = await OrdersIntegrationTests.SeedAsync(scope, "retry-peer@uttt.edu.mx", setup);
        var ct = setup.Token;
        var media = await ReserveAsync(scope, subject, setup);
        var keys = SeedVersions(storage, subject, media);
        var order = await OrderAsync(scope, subject, peer, OrderStatus.Completed, media, setup);
        var profiles = Rows(scope, MongoUserProfileStore.CollectionName);
        await profiles.InsertOneAsync(Id(subject), cancellationToken: ct);
        storage.Versions.Faults[keys[1]] = "unknown"; // Stage 010 cannot confirm the final key.

        using (var blocked = await DeleteAsync(scope, jwt)) await scope.AssertProblemAsync(blocked, 503, "temporarily_unavailable");
        await AssertStateAsync(scope, subject, DeletionAccountState.Locked, ct);
        var initial = await Plans(scope).Find(Id(subject)).SingleAsync(ct);
        Assert.False(initial["completed"].AsBoolean);
        Assert.True(await Reservations(scope).Find(Id(media)).AnyAsync(ct));
        Assert.False(await profiles.Find(Id(subject)).AnyAsync(ct));
        Assert.Empty(storage.Versions.Versions[keys[0]]);
        Assert.Equal(3, storage.Versions.Versions[keys[1]].Count);
        var redacted = await HistoryRow();

        storage.Versions.Faults.Clear();
        // The next request completes stage 010 itself. Inject a late version only when
        // 011 starts its authoritative listing; the checkpoint was not inserted by the test.
        storage.BeforeNextVerify = () => storage.Versions.Versions[keys[1]].Add("late-version");
        using (var blocked = await DeleteAsync(scope, jwt)) await scope.AssertProblemAsync(blocked, 503, "temporarily_unavailable");
        var completed = await Plans(scope).Find(Id(subject)).SingleAsync(ct);
        Assert.True(completed["completed"].AsBoolean);
        Assert.Equal(initial["candidates"], completed["candidates"]);
        Assert.Equal(initial["createdAt"], completed["createdAt"]);
        Assert.False(await Reservations(scope).Find(Id(media)).AnyAsync(ct));
        var deletes = storage.Versions.Calls.ToArray();
        Assert.Equal(keys, storage.Versions.VerifiedKeys);
        storage.Versions.VerifiedKeys.Clear();

        using (var blocked = await DeleteAsync(scope, jwt)) await scope.AssertProblemAsync(blocked, 503, "temporarily_unavailable");
        await AssertStateAsync(scope, subject, DeletionAccountState.Locked, ct);
        Assert.Equal(keys, storage.Versions.VerifiedKeys);
        Assert.Equal(deletes, storage.Versions.Calls);
        Assert.Equal(completed, await Plans(scope).Find(Id(subject)).SingleAsync(ct));
        Assert.Equal(redacted, await HistoryRow());
        Assert.False(await profiles.Find(Id(subject)).AnyAsync(ct));

        // Model the late version becoming absent; the completed-plan retry never deletes it blindly.
        Assert.Equal("late-version", Assert.Single(storage.Versions.Versions[keys[1]]));
        storage.Versions.Versions[keys[1]].Clear();
        storage.Versions.VerifiedKeys.Clear();
        using (var response = await DeleteAsync(scope, jwt)) await Assert204Async(response);
        await AssertRemovedAsync(scope, subject, ct);
        Assert.Equal(keys, storage.Versions.VerifiedKeys);
        Assert.Equal(redacted, await HistoryRow());
        using (var gone = await DeleteAsync(scope, jwt)) Assert.Equal(HttpStatusCode.Unauthorized, gone.StatusCode);
        Assert.Equal(deletes, storage.Versions.Calls);

        Task<BsonDocument> HistoryRow() => Rows(scope, MongoOrderStore.CollectionName).Find(Id(order)).SingleAsync(ct);
    }

    private async Task<RegistrationTestScope> OpenAsync(LocalStorage storage)
    {
        var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IManagedMediaStorage>(storage));
                services.Replace(ServiceDescriptor.Singleton<IAccountMediaVersionCleanup>(storage.Versions));
                services.Replace(ServiceDescriptor.Singleton<IAccountMediaVersionAbsence>(storage));
            });
        using var setup = new RequestBudget(10000, default);
        try
        {
            var redis = await scope.Services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
            await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
            Assert.IsType<MongoCompleteAccountPurge>(scope.Services.GetRequiredService<ICompleteAccountPurge>());
            return scope;
        }
        catch { await scope.DisposeAsync(); throw; }
    }

    private static async Task Assert204Async(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    private static async Task AssertRemovedAsync(RegistrationTestScope scope, Guid subject, CancellationToken ct)
    {
        await AssertStateAsync(scope, subject, DeletionAccountState.Missing, ct);
        Assert.False(await Plans(scope).Find(Id(subject)).AnyAsync(ct));
        Assert.False(await Reservations(scope).Find(new BsonDocument("ownerId", Uuid(subject))).AnyAsync(ct));
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            Assert.False(await Rows(scope, collection).Find(new BsonDocument(field, Uuid(subject))).AnyAsync(ct));
    }

    private static async Task AssertStateAsync(RegistrationTestScope scope, Guid id, DeletionAccountState expected, CancellationToken ct) =>
        Assert.Equal(expected, await scope.Services.GetRequiredService<IAccountDeletionPreflight>().ReadAccountAsync(id, ct));

    private static async Task<Guid> ReserveAsync(RegistrationTestScope scope, Guid owner, RequestBudget setup)
    {
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var reserve = new MediaReservation(id, owner, OrderMediaService.StagingKey(owner, id, "jpg"),
            "image/jpeg", MediaStatus.Pending, now, now.AddMinutes(5), Managed: true);
        Assert.True(await scope.Services.GetRequiredService<IMediaReservationStore>().ReserveAsync(reserve, setup));
        return id;
    }

    private static async Task<Guid> OrderAsync(RegistrationTestScope scope, Guid owner, Guid? peer, OrderStatus status, Guid? media, RequestBudget setup)
    {
        var now = DateTime.UtcNow;
        var order = new Order(Guid.NewGuid(), owner, peer, "Synthetic private name",
            new(OrderCategory.Food, "Synthetic private title", "Synthetic private instructions", 30,
                new("Synthetic private location", null, null, null, null), DeliveryPreference.Now, media),
            Order.V1Currency, status, now.AddMinutes(-10), now, null)
        {
            Delivery = status == OrderStatus.Completed && peer is { } rescuer ? new(
                new(rescuer, now.AddMinutes(-9)), new(rescuer, now.AddMinutes(-8)), new(rescuer, now.AddMinutes(-3)),
                new(rescuer, now.AddMinutes(-2)), new(owner, now)) : null
        };
        await Orders(scope).InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "synthetic")), cancellationToken: setup.Token);
        return order.Id;
    }

    private static string[] SeedVersions(LocalStorage storage, Guid subject, Guid media)
    {
        string[] keys = [OrderMediaService.StagingKey(subject, media, "jpg"), OrderMediaService.FinalKey(media)];
        foreach (var key in keys) storage.Versions.Versions[key] = ["v1", "null", "delete-marker"];
        return keys;
    }

    private static Task<HttpResponseMessage> DeleteAsync(RegistrationTestScope scope, string jwt, string path = Me, string? payload = null) =>
        OrdersIntegrationTests.SendAsync(scope, jwt, HttpMethod.Delete, path, payload: payload);
    private static IMongoCollection<OrderDocument> Orders(RegistrationTestScope scope) =>
        scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
    private static IMongoCollection<BsonDocument> Rows(RegistrationTestScope scope, string name) => scope.Database.GetCollection<BsonDocument>(name)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority);
    private static IMongoCollection<BsonDocument> Plans(RegistrationTestScope scope) => Rows(scope, MongoAccountDeletionCoordinator.CollectionName);
    private static IMongoCollection<BsonDocument> Reservations(RegistrationTestScope scope) => Rows(scope, MongoMediaReservationStore.Reservations);
    private static BsonDocument Id(Guid id) => new("_id", Uuid(id));
    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);

    private sealed class LocalStorage : IManagedMediaStorage, IAccountMediaVersionAbsence
    {
        internal AccountMediaCleanupIntegrationTests.VersionedStorage Versions { get; } = new();
        internal TaskCompletionSource<Guid> Dispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<MediaCopyOutcome> Terminal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Action? BeforeNextVerify { get; set; }

        public async Task<MediaCopyOutcome> PutAsync(string key, string mime, Stream content, long length, Guid attempt, CancellationToken token)
        {
            Dispatched.SetResult(attempt);
            return await Terminal.Task.WaitAsync(token);
        }

        public Task<bool> ConfirmAbsentAsync(string key, CancellationToken token)
        {
            var before = BeforeNextVerify;
            BeforeNextVerify = null;
            before?.Invoke();
            return Versions.ConfirmAbsentAsync(key, token);
        }
    }
}
