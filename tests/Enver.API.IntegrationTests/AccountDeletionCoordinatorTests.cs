using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionCoordinatorTests(AuthenticationDependenciesFixture fixture)
{
    [Theory]
    [InlineData("happy")]
    [InlineData("active")]
    [InlineData("no-drain")]
    [InlineData("partial")]
    [InlineData("unknown-storage")]
    [InlineData("ack-committed")]
    [InlineData("ack-aborted")]
    public Task Coordinates_and_resumes_without_final_account_removal(string scenario) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = timeout.Token;
        var subject = Guid.NewGuid(); var other = Guid.NewGuid(); var mediaId = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-20);
        var key = OrderMediaService.FinalKey(mediaId);
        await scope.Users.InsertOneAsync(new UserDocument(subject, "Fixture", $"{subject:N}@example.test", "fixture", UserStatus.Active, now, now), cancellationToken: ct);
        var order = new Order(Guid.NewGuid(), subject, other, "Fixture",
            new(OrderCategory.Food, "Fixture", null, 30, new("Fixture", null, null, null, null), DeliveryPreference.Now, mediaId),
            Order.V1Currency, scenario == "active" ? OrderStatus.Accepted : OrderStatus.Completed, now, now, null);
        var orders = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
        await orders.InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "fixture")), cancellationToken: ct);
        var profiles = Rows(MongoUserProfileStore.CollectionName);
        await profiles.InsertOneAsync(new BsonDocument("_id", Uuid(subject)), cancellationToken: ct);
        var reservations = Rows(MongoMediaReservationStore.Reservations);
        await reservations.InsertOneAsync(new BsonDocument
        {
            { "_id", Uuid(mediaId) }, { "ownerId", Uuid(subject) }, { "contentType", "image/jpeg" },
            { "objectKey", OrderMediaService.StagingKey(subject, mediaId, "jpg") }, { "uploadExpiresAt", now },
            { "unneededFixtureField", "not persisted" }
        }, cancellationToken: ct);
        var plans = Rows(MongoAccountDeletionCoordinator.CollectionName);
        var storage = new AccountMediaCleanupIntegrationTests.VersionedStorage();
        storage.Versions[key] = ["v1", "v2", "v3"];
        if (scenario == "partial") storage.Faults[key] = "partial";
        if (scenario == "unknown-storage") storage.Faults[key] = "unknown";
        var drain = new Drain(scenario != "no-drain");
        var coordinator = NewCoordinator();
        var commits = 0;
        Func<IClientSessionHandle, CancellationToken, Task>? loseAck = scenario.StartsWith("ack-", StringComparison.Ordinal)
            ? async (session, token) =>
            {
                commits++;
                Assert.Empty(storage.Calls);
                if (scenario == "ack-committed") await session.CommitTransactionAsync(token);
                else await session.AbortTransactionAsync(token);
                throw new TimeoutException();
            } : null;

        var first = await coordinator.ExecuteAsync(subject, ct, loseAck);
        if (scenario == "no-drain")
        {
            Assert.Equal(AccountDeletionStageOutcome.Unavailable, first);
            Assert.Empty(storage.Calls);
            var pending = await PlanAsync();
            Assert.False(pending["completed"].AsBoolean);
            Assert.True(await reservations.Find(new BsonDocument("_id", Uuid(mediaId))).AnyAsync(ct));
            Assert.Equal(UserStatus.DeletionLocked, (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);
            return;
        }
        if (scenario is "active" or "ack-aborted")
        {
            Assert.Equal(scenario == "active" ? AccountDeletionStageOutcome.ActiveDeliveryConflict : AccountDeletionStageOutcome.Unavailable, first);
            Assert.Empty(storage.Calls);
            Assert.Null(await PlanAsync());
            Assert.True(await profiles.Find(new BsonDocument("_id", Uuid(subject))).AnyAsync(ct));
            Assert.Equal(subject, (await orders.Find(x => x.Id == order.Id).SingleAsync(ct)).OwnerId);
            if (scenario != "ack-aborted")
            {
                Assert.Equal(scenario == "active" ? UserStatus.Active : UserStatus.DeletionLocked,
                    (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);
                return;
            }
            Assert.Equal(1, commits);
            first = await NewCoordinator().ExecuteAsync(subject, ct);
        }
        else if (scenario == "ack-committed") Assert.Equal(1, commits);

        var checkpoint = (await PlanAsync())!;
        Assert.Null(await profiles.Find(new BsonDocument("_id", Uuid(subject))).FirstOrDefaultAsync(ct));
        var marker = (await orders.Find(x => x.Id == order.Id).SingleAsync(ct)).OwnerId;
        Assert.NotEqual(subject, marker);
        var saved = Assert.Single(checkpoint["candidates"].AsBsonArray)["reservation"].AsBsonDocument;
        Assert.False(saved.Contains("unneededFixtureField"));
        if (scenario is "partial" or "unknown-storage")
        {
            Assert.Equal(AccountDeletionStageOutcome.Unavailable, first);
            Assert.False(checkpoint["completed"].AsBoolean);
            Assert.True(await reservations.Find(new BsonDocument("_id", Uuid(mediaId))).AnyAsync(ct));
            storage.Faults.Clear();
            first = await NewCoordinator().ExecuteAsync(subject, ct);
        }
        Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, first);
        Assert.Empty(storage.Versions[key]);
        Assert.True((await PlanAsync())!["completed"].AsBoolean);
        var count = storage.Calls.Count;
        Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await NewCoordinator().ExecuteAsync(subject, ct));
        Assert.Equal(count, storage.Calls.Count);
        Assert.Equal(checkpoint["candidates"], (await PlanAsync())!["candidates"]);
        Assert.Equal(marker, (await orders.Find(x => x.Id == order.Id).SingleAsync(ct)).OwnerId);
        Assert.Equal(UserStatus.DeletionLocked, (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);

        MongoAccountDeletionCoordinator NewCoordinator() => new(scope.Database, scope.Options, storage, TimeProvider.System, drain);
        IMongoCollection<BsonDocument> Rows(string name) => scope.Database.GetCollection<BsonDocument>(name);
        Task<BsonDocument> PlanAsync() => plans.Find(new BsonDocument("_id", Uuid(subject))).FirstOrDefaultAsync(ct);
    });

    private sealed class Drain(bool confirmed) : IAccountDeletionDrain
    {
        public Task<AccountDeletionDrainDecision> EvaluateAsync(Guid subject, IReadOnlyList<AccountDeletionDrainTarget> targets,
            CancellationToken token) => Task.FromResult(confirmed ? AccountDeletionDrainDecision.Confirmed : AccountDeletionDrainDecision.Unavailable);
    }

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
}
