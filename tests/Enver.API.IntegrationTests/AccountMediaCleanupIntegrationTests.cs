using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Orders.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit.Abstractions;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountMediaCleanupIntegrationTests(AuthenticationDependenciesFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public Task Cleanup_rechecks_history_and_only_removes_metadata_after_confirmed_absence() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture, output.WriteLine);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var subject = Guid.NewGuid(); var counterpart = Guid.NewGuid();
        var one = Guid.NewGuid(); var multiple = Guid.NewGuid(); var shared = Guid.NewGuid();
        var detached = Guid.NewGuid(); var absent = Guid.NewGuid(); var pending = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-15);
        await scope.Users.InsertOneAsync(new UserDocument(subject, "Fixture", $"{subject:N}@example.test", "fixture",
            UserStatus.Active, now, now), cancellationToken: ct);
        await scope.Users.InsertOneAsync(new UserDocument(counterpart, "Fixture", $"{counterpart:N}@example.test", "fixture",
            UserStatus.Active, now, now), cancellationToken: ct);
        var fake = new VersionedStorage();
        var reservations = scope.Database.GetCollection<BsonDocument>(MongoMediaReservationStore.Reservations);
        var store = new MongoMediaReservationStore(scope.Database, scope.Options);
        using var budget = new RequestBudget(20000, ct);
        foreach (var id in new[] { one, multiple, shared, detached, absent, pending })
        {
            var owner = id == detached ? counterpart : subject;
            Assert.True(await store.ReserveAsync(new MediaReservation(id, owner, OrderMediaService.StagingKey(owner, id, "jpg"),
                "image/jpeg", MediaStatus.Pending, now, id == pending ? DateTime.UtcNow.AddMinutes(5) : now.AddMinutes(5)), budget));
            if (id != absent) fake.Versions[OrderMediaService.FinalKey(id)] = id == multiple ? ["v1", "v2", "v3", "marker"] : ["v1"];
        }
        fake.Versions[OrderMediaService.StagingKey(subject, one, "jpg")] = ["staging"];
        Assert.Equal(QuotaOutcome.Granted, await store.ChargeAsync(subject, now, DateTime.UtcNow.AddMinutes(3), 5, budget));

        var cleanup = new MongoAccountMediaCleanup(scope.Database, scope.Options, fake, TimeProvider.System);
        // The committed 009 inventory says the evidence was removed; another reference may still survive.
        var inventory = new SharedAccountPurgeResult([one, multiple, absent, pending], [shared], [detached, shared]);
        Assert.Null(await cleanup.PrepareAsync(subject, inventory, true, ct));
        Assert.Equal(1, (await scope.Users.UpdateOneAsync(x => x.Id == subject,
            Builders<UserDocument>.Update.Set(x => x.Status, UserStatus.DeletionLocked), cancellationToken: ct)).ModifiedCount);
        Assert.Null(await cleanup.PrepareAsync(subject, inventory, false, ct));
        var plan = (await cleanup.PrepareAsync(subject, inventory, true, ct))!;
        Assert.Equal(MediaCleanupOutcome.Unavailable, await Run(one, false));
        Assert.Empty(fake.Calls);

        var order = new Order(Guid.NewGuid(), counterpart, null, "Fixture",
            new(OrderCategory.Food, "Item", null, 10, new("Location", null, null, null, null), DeliveryPreference.Now, shared),
            Order.V1Currency, OrderStatus.Cancelled, now, now, now);
        await scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
            .InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "fixture")), cancellationToken: ct);
        var reports = scope.Database.GetCollection<BsonDocument>(MongoReportStore.CollectionName);
        var reportId = Guid.NewGuid();
        await reports.InsertOneAsync(new BsonDocument { { "_id", Uuid(reportId) }, { "mediaId", Uuid(shared) } }, cancellationToken: ct);
        Assert.Equal(MediaCleanupOutcome.StillReferenced, await Run(shared)); // Both refs
        await scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName).DeleteOneAsync(x => x.Id == order.Id, ct);
        Assert.Equal(MediaCleanupOutcome.StillReferenced, await Run(shared)); // Report alone
        await scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
            .InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "fixture")), cancellationToken: ct);
        Assert.Empty(fake.Calls);
        Assert.True(await HasReservation(shared));
        var orderStore = new MongoOrderStore(scope.Database, scope.Options);
        var visible = await orderStore.FindVisibleAsync(order.Id, counterpart, budget);
        Assert.Equal(OrderStoreStatus.Confirmed, visible.Status);
        var signer = new OrderMediaService(store, fake, TimeProvider.System);
        // Preserve conflicting live references physically, but do not sign another owner's key.
        Assert.Empty(await signer.ReadVisibleAsync([visible.Value!], counterpart, budget));
        Assert.Empty(await signer.ReadVisibleAsync([visible.Value!], Guid.NewGuid(), budget));

        Assert.Equal(MediaCleanupOutcome.NotConfirmable, await Run(pending));
        Assert.True(await HasReservation(pending));
        Assert.Equal(MediaCleanupOutcome.DeletedAndConfirmed, await Run(one));
        Assert.Empty(fake.Versions[OrderMediaService.StagingKey(subject, one, "jpg")]);
        Assert.Empty(fake.Versions[OrderMediaService.FinalKey(one)]);
        Assert.False(await HasReservation(one));
        Assert.Equal(MediaCleanupOutcome.AlreadyAbsentAndConfirmed, await Run(one));
        Assert.Equal(MediaCleanupOutcome.AlreadyAbsentAndConfirmed, await Run(absent));
        Assert.False(await HasReservation(absent));

        var multiKey = OrderMediaService.FinalKey(multiple);
        fake.Faults[multiKey] = "partial";
        Assert.Equal(MediaCleanupOutcome.Unavailable, await Run(multiple));
        Assert.Equal(new[] { "v2", "v3", "marker" }, fake.Versions[multiKey]);
        Assert.True(await HasReservation(multiple));
        fake.Faults.Remove(multiKey);
        Assert.Equal(MediaCleanupOutcome.DeletedAndConfirmed, await Run(multiple));
        Assert.Empty(fake.Versions[multiKey]);
        Assert.False(await HasReservation(multiple));

        var detachedKey = OrderMediaService.FinalKey(detached);
        foreach (var fault in new[] { "403", "timeout", "unknown", "network" })
        {
            fake.Faults[detachedKey] = fault;
            Assert.Contains(await Run(detached), new[] { MediaCleanupOutcome.Unavailable, MediaCleanupOutcome.NotConfirmable });
            Assert.True(await HasReservation(detached));
        }
        fake.Faults.Remove(detachedKey);
        Assert.Equal(MediaCleanupOutcome.DeletedAndConfirmed, await Run(detached));
        Assert.False(await HasReservation(detached));
        Assert.Single(fake.Versions[OrderMediaService.FinalKey(shared)]);
        Assert.Equal(1, await scope.Database.GetCollection<BsonDocument>(MongoMediaReservationStore.Quotas)
            .CountDocumentsAsync(new BsonDocument("_id.ownerId", Uuid(subject)), cancellationToken: ct));

        Task<MediaCleanupOutcome> Run(Guid id, bool drained = true) =>
            cleanup.ExecuteAsync(plan, plan.Candidates.Single(x => x.Id == id), drained, ct);
        Task<bool> HasReservation(Guid id) => reservations.Find(new BsonDocument("_id", Uuid(id))).AnyAsync(ct);
    });

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);

    internal sealed class VersionedStorage : IAccountMediaVersionCleanup, IAccountMediaVersionAbsence, IOrderMediaStorage, IManagedUploadEvidence
    {
        internal Dictionary<string, List<string>> Versions { get; } = [];
        internal Dictionary<string, string> Faults { get; } = [];
        internal List<string> Calls { get; } = [];
        internal Dictionary<string, Guid> CommittedAttempts { get; } = [];
        internal List<string> VerifiedKeys { get; } = [];
        public Task<bool> ConfirmAbsentAsync(string key, CancellationToken token)
        {
            VerifiedKeys.Add(key);
            return Task.FromResult(!Faults.ContainsKey(key) &&
                (!Versions.TryGetValue(key, out var versions) || versions.Count == 0));
        }
        public Task<bool> ConfirmCommittedAsync(string exactKey, Guid attempt, CancellationToken token) =>
            Task.FromResult(CommittedAttempts.TryGetValue(exactKey, out var confirmed) && confirmed == attempt);
        public Task<MediaCleanupOutcome> DeleteAndConfirmAbsentAsync(string key, CancellationToken token)
        {
            Calls.Add(key);
            switch (Faults.GetValueOrDefault(key))
            {
                case "partial": Versions[key].RemoveAt(0); return Task.FromResult(MediaCleanupOutcome.Unavailable);
                case "403": return Task.FromResult(MediaCleanupOutcome.Unavailable);
                case "unknown": return Task.FromResult(MediaCleanupOutcome.NotConfirmable);
                case "timeout": throw new TimeoutException();
                case "network": throw new IOException();
            }
            if (!Versions.TryGetValue(key, out var versions) || versions.Count == 0)
                return Task.FromResult(MediaCleanupOutcome.AlreadyAbsentAndConfirmed);
            versions.Clear();
            return Task.FromResult(MediaCleanupOutcome.DeletedAndConfirmed);
        }
        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, string>?>(keys.Where(k => Versions.TryGetValue(k, out var v) && v.Count > 0)
                .ToDictionary(k => k, k => $"https://media.example.test/{k}"));
        public Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token) => throw new NotSupportedException();
        public Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token) => throw new NotSupportedException();
    }
}
