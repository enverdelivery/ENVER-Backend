using System.Security.Claims;
using System.Text.Json;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Security;
using Enver.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionFinalizationTests(AuthenticationDependenciesFixture fixture)
{
    [Theory]
    [InlineData("complete")]
    [InlineData("active")]
    [InlineData("legacy")]
    [InlineData("legacy-live")]
    [InlineData("legacy-in-flight")]
    [InlineData("legacy-unknown")]
    [InlineData("legacy-closed")]
    [InlineData("legacy-checkpoint-without-fence")]
    [InlineData("legacy-accepted")]
    [InlineData("legacy-foreign")]
    [InlineData("legacy-marker-present")]
    [InlineData("legacy-late-after-checkpoint")]
    [InlineData("unknown-put")]
    [InlineData("unknown-copy")]
    [InlineData("partial-storage")]
    [InlineData("unconfirmed-final-list")]
    [InlineData("late-version")]
    [InlineData("remaining-delete-marker")]
    [InlineData("residual-private")]
    [InlineData("residual-reference")]
    [InlineData("residual-identity")]
    [InlineData("unknown-final-commit")]
    public Task Finalization_preserves_checkpoint_until_absence_is_confirmed(string scenario) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var subject = Guid.NewGuid(); var other = Guid.NewGuid(); var mediaId = Guid.NewGuid();
        var now = DateTime.UtcNow.AddMinutes(-20);
        BsonDocument Id(Guid id) => new("_id", Uuid(id));
        IMongoCollection<BsonDocument> Rows(string name) => scope.Database.GetCollection<BsonDocument>(name);
        var plans = Rows(MongoAccountDeletionCoordinator.CollectionName);
        var reservations = Rows(MongoMediaReservationStore.Reservations);
        var quotas = Rows(MongoMediaReservationStore.Quotas);
        var orders = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
        var storage = new AccountMediaCleanupIntegrationTests.VersionedStorage();
        var reservationOwner = scenario == "legacy-foreign" ? other : subject;
        var staging = OrderMediaService.StagingKey(reservationOwner, mediaId, "jpg");
        var final = OrderMediaService.FinalKey(mediaId);
        // For the closed legacy case, both exact keys were already absent.
        storage.Versions[final] = scenario == "legacy-closed" ? [] : ["v1", "null"];
        if (scenario == "partial-storage") storage.Faults[final] = "partial";
        await scope.Users.InsertManyAsync(new[] { subject, other }.Select(id => new UserDocument(id,
            "Synthetic", $"{id:N}@example.invalid", "fixture", UserStatus.Active, now, now)), cancellationToken: ct);
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            await Rows(collection).InsertOneAsync(new BsonDocument(field, Uuid(subject)), cancellationToken: ct);
        await quotas.InsertOneAsync(new BsonDocument("_id", new BsonDocument("ownerId", Uuid(subject))), cancellationToken: ct);
        var reservation = new BsonDocument
        {
            { "_id", Uuid(mediaId) }, { "ownerId", Uuid(reservationOwner) }, { "objectKey", staging },
            { "contentType", "image/jpeg" }, { "uploadExpiresAt", scenario == "legacy-live" ? DateTime.UtcNow.AddMinutes(5) : now }
        };
        var isLegacy = scenario.StartsWith("legacy", StringComparison.Ordinal);
        if (!isLegacy) reservation.Add(MongoMediaReservationStore.Managed, true);
        if (scenario == "legacy-marker-present") reservation.Add(MongoMediaReservationStore.Managed, false);
        if (scenario is "unknown-put" or "unknown-copy" or "legacy-in-flight" or "legacy-unknown")
            reservation.Add(scenario is "unknown-put" or "legacy-in-flight" ? MongoMediaReservationStore.UploadAttempt : MongoMediaReservationStore.CopyAttempt,
                new BsonDocument { { "id", Uuid(Guid.NewGuid()) }, { "state", MongoMediaReservationStore.CopyStarted } });
        await reservations.InsertOneAsync(reservation, cancellationToken: ct);
        var order = new Order(Guid.NewGuid(), subject, other, "Private fixture name",
            new(OrderCategory.Food, "Private fixture title", null, 30, new("Fixture", null, null, null, null), DeliveryPreference.Now, mediaId),
            Order.V1Currency, scenario == "active" ? OrderStatus.Accepted : OrderStatus.Completed, now, now, null);
        await orders.InsertOneAsync(OrderDocument.From(new(order, Guid.NewGuid(), "fixture")), cancellationToken: ct);

        var accounts = new MongoAccountDeletionStore(scope.Database, scope.Options);
        var evidence = new SyntheticDrain(subject, new(staging, final, IsOwnedLegacyReservation: true));
        var cutover = DevelopmentLegacyMediaCutover.TryCreate("development", DevelopmentLegacyMediaCutover.ApprovedCutoverDigest,
            new MediaOptions { BucketName = "enver-dev-media-926925605666", ExpectedBucketOwner = "926925605666", Region = "us-east-1" });
        Assert.NotNull(cutover);
        IAccountDeletionDrain? drain = scenario switch
        {
            "legacy-closed" => evidence,
            "legacy-live" or "legacy-in-flight" or "legacy-unknown" or "legacy-accepted" or "legacy-foreign" or
                "legacy-marker-present" or "legacy-late-after-checkpoint" or "unknown-put" or "unknown-copy" => cutover,
            _ => null
        };
        var purge = new MongoCompleteAccountPurge(scope.Database, scope.Options, storage, storage, TimeProvider.System, drain);
        var service = new AccountDeletionService(accounts, purge);
        if (scenario == "legacy-closed") evidence.Expected = new(staging, OrderMediaService.FinalKey(Guid.NewGuid()), true);
        if (scenario is "unconfirmed-final-list" or "late-version" or "remaining-delete-marker" or "residual-private" or
            "residual-reference" or "residual-identity" or "unknown-final-commit" or "legacy-checkpoint-without-fence" or "legacy-late-after-checkpoint")
        {
            var coordinator = new MongoAccountDeletionCoordinator(scope.Database, scope.Options, storage, TimeProvider.System,
                scenario == "legacy-checkpoint-without-fence" ? evidence : drain);
            Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await coordinator.ExecuteAsync(subject, ct));
            switch (scenario)
            {
                case "unconfirmed-final-list": storage.Faults[final] = "403"; break;
                case "late-version": storage.Versions[final].Add("late"); break;
                case "remaining-delete-marker": storage.Versions[final].Add("delete-marker-only"); break;
                case "legacy-checkpoint-without-fence": storage.Calls.Clear(); break;
                case "legacy-late-after-checkpoint":
                    storage.Calls.Clear();
                    storage.Versions[final].Add("published-after-checkpoint");
                    break;
                case "residual-private": await Rows(MongoUserProfileStore.CollectionName).InsertOneAsync(Id(subject), cancellationToken: ct); break;
                case "residual-reference": await ReinsertRelationAsync("mediaId", mediaId); break;
                case "residual-identity": await ReinsertRelationAsync("recipientId", subject); break;
                case "unknown-final-commit":
                    var calls = 0;
                    Assert.Equal(AccountDeletionOutcome.Unavailable, await purge.FinalizeAsync(subject, ct, async (session, token) =>
                    {
                        calls++;
                        await session.AbortTransactionAsync(token);
                        throw new TimeoutException();
                    }));
                    Assert.Equal(1, calls);
                    Assert.Equal(DeletionAccountState.Locked, await accounts.ReadAccountAsync(subject, ct));
                    Assert.True(await plans.Find(Id(subject)).AnyAsync(ct));
                    break;
            }
        }

        var response = await DeleteAsync();
        if (scenario == "active")
        {
            Assert.Equal(409, response.Status);
            Assert.Equal("active_delivery_conflict", Code(response.Body));
            Assert.Equal(DeletionAccountState.Active, await accounts.ReadAccountAsync(subject, ct));
            Assert.False(await plans.Find(Id(subject)).AnyAsync(ct));
            Assert.Empty(storage.Calls);
            return;
        }
        if (scenario is not ("complete" or "unknown-final-commit" or "legacy-accepted"))
        {
            Assert.Equal(503, response.Status);
            Assert.Equal("temporarily_unavailable", Code(response.Body));
            Assert.Equal(DeletionAccountState.Locked, await accounts.ReadAccountAsync(subject, ct));
            Assert.True(await plans.Find(Id(subject)).AnyAsync(ct));
            if (isLegacy || scenario is "unknown-put" or "unknown-copy")
            {
                Assert.Empty(storage.Calls);
                if (scenario == "legacy-late-after-checkpoint") Assert.Equal(new[] { staging, final }, storage.VerifiedKeys);
                else Assert.Empty(storage.VerifiedKeys);
            }
            if (scenario == "partial-storage")
            {
                Assert.True(await reservations.Find(Id(mediaId)).AnyAsync(ct));
                storage.Faults.Clear();
                response = await DeleteAsync();
            }
            else if (scenario == "legacy-closed")
            {
                evidence.Expected = new(staging, final, true);
                response = await DeleteAsync();
            }
            else return;
        }

        Assert.Equal(204, response.Status);
        Assert.Empty(response.Body);
        Assert.Equal(DeletionAccountState.Missing, await accounts.ReadAccountAsync(subject, ct));
        Assert.Equal(DeletionAccountState.Active, await accounts.ReadAccountAsync(other, ct));
        Assert.False(await plans.Find(Id(subject)).AnyAsync(ct));
        Assert.False(await reservations.Find(Id(mediaId)).AnyAsync(ct));
        foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
            Assert.False(await Rows(collection).Find(new BsonDocument(field, Uuid(subject))).AnyAsync(ct));
        Assert.Equal(1, await quotas.CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct));
        Assert.Empty(storage.Versions[final]);
        Assert.Contains(staging, storage.VerifiedKeys);
        Assert.Contains(final, storage.VerifiedKeys);
        var saved = (await orders.Find(x => x.Id == order.Id).SingleAsync(ct)).ToOrder();
        Assert.NotEqual(subject, saved.OwnerId);
        Assert.Equal(other, saved.RescuerId);
        Assert.Equal(order.Status, saved.Status);
        Assert.Equal("Pedido histórico", (await Rows(MongoOrderStore.CollectionName).Find(Id(order.Id)).SingleAsync(ct))["title"].AsString);
        var actions = storage.Calls.Count;
        Assert.Equal(401, (await DeleteAsync()).Status);
        Assert.Equal(actions, storage.Calls.Count);

        async Task ReinsertRelationAsync(string field, Guid value) =>
            await Rows(field == "mediaId" ? MongoReportStore.CollectionName : MongoRatingStore.CollectionName)
                .InsertOneAsync(new BsonDocument { { "_id", Uuid(Guid.NewGuid()) }, { field, Uuid(value) } }, cancellationToken: ct);

        async Task<(int Status, byte[] Body)> DeleteAsync()
        {
            using var services = ApiProblemDetails.AddSafeApiErrors(new ServiceCollection().AddLogging()).AddSingleton(TimeProvider.System)
                .AddSingleton(service).BuildServiceProvider();
            using var body = new MemoryStream();
            var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };
            context.Request.Method = HttpMethods.Delete;
            context.Response.Body = body;
            // Inject the result of the validated Bearer boundary; full JWT admission
            // and locked/missing/expired token behavior are covered by SecurityTests.
            var identity = new ClaimsPrincipal(new ClaimsIdentity(new[]
            { new Claim("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)) }));
            context.Features.Set(new ValidatedJwtIdentity(identity, subject.ToString("D"), Guid.NewGuid().ToString("D")));
            await new AccountDeletionController { ControllerContext = new() { HttpContext = context } }.Delete();
            return (context.Response.StatusCode, body.ToArray());
        }
    });

    private static string? Code(byte[] body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("code").GetString();
    }

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);

    // Tests the contract for exact-scope evidence, not whether AWS can supply it.
    private sealed class SyntheticDrain(Guid expectedSubject, AccountDeletionDrainTarget expected) : IAccountDeletionDrain
    {
        internal AccountDeletionDrainTarget Expected { get; set; } = expected;
        public Task<AccountDeletionDrainDecision> EvaluateAsync(Guid subject, IReadOnlyList<AccountDeletionDrainTarget> targets,
            CancellationToken token) => Task.FromResult(subject == expectedSubject && targets.Count == 1 && targets[0] == Expected
                ? AccountDeletionDrainDecision.Confirmed : AccountDeletionDrainDecision.Unavailable);
    }
}
