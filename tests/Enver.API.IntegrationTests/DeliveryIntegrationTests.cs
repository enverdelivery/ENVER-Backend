using System.Collections.Concurrent;
using System.Text.Json;
using Enver.API.Features.Orders.Application;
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
using static Enver.API.IntegrationTests.OrdersIntegrationTests;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class DeliveryIntegrationTests(AuthenticationDependenciesFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public Task Http_lifecycle_enforces_server_eligibility_participation_paging_and_replays() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        var eligibility = new DeliveryEligibility();
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<IRescuerEligibility>(eligibility)));
        using var setup = new RequestBudget(15000, default);
        var redis = await scope.Services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
        var owner = await SeedAsync(scope, "delivery-owner@uttt.edu.mx", setup);
        var rescuer = await SeedAsync(scope, "delivery-rescuer@uttt.edu.mx", setup);
        var stranger = await SeedAsync(scope, "delivery-stranger@uttt.edu.mx", setup);
        var id = await CreateAsync();
        var second = await CreateAsync();
        var foreign = await CreateAsync();
        var cancelled = await CreateAsync();
        var path = Path(id);

        using (var mode = await SendAsync(scope, rescuer.Token, HttpMethod.Put, "/api/v1/users/me/active-role",
            payload: """{"activeRole":"Rescatista"}"""))
        using (var json = await JsonAsync(mode, 200))
        {
            Assert.Equal("Rescatista", json.RootElement.GetProperty("activeRole").GetString());
            Assert.False(json.RootElement.GetProperty("rescuerEnabled").GetBoolean());
        }
        await Reject(HttpMethod.Post, path + "/accept", rescuer.Token, 403, "forbidden");
        eligibility.Values[rescuer.Id] = new(null);
        await Reject(HttpMethod.Post, path + "/accept", rescuer.Token, 503, "temporarily_unavailable");
        eligibility.Values[owner.Id] = new(new(true, null));
        eligibility.Values[rescuer.Id] = new(new(true, null));
        eligibility.Values[stranger.Id] = new(new(true, null));
        await Reject(HttpMethod.Post, path + "/accept", owner.Token, 403, "forbidden");
        await Reject(HttpMethod.Post, Root + "/invalid/accept", rescuer.Token, 400, "validation_failed");
        await Reject(HttpMethod.Post, path + $"/accept?rescuerId={stranger.Id:D}", rescuer.Token, 400, "validation_failed");
        await Reject(HttpMethod.Post, path + "/accept", rescuer.Token, 400, "validation_failed",
            $$"""{"assignedTo":"{{stranger.Id:D}}"}""");

        await Step(cancelled, "cancel", owner.Token, "Cancelado");
        await Reject(HttpMethod.Post, Path(cancelled) + "/accept", rescuer.Token, 404, "not_found");
        var collection = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var cancelledRow = await Row(cancelled);
        Assert.Equal((int)OrderStatus.Cancelled, cancelledRow["status"].AsInt32);
        Assert.True(cancelledRow["rescuerId"].IsBsonNull);
        Assert.False(cancelledRow.Contains("delivery"));
        Assert.False((await Row(id)).Contains("delivery"));

        await Step(id, "accept", rescuer.Token, "Aceptado");
        await Step(second, "accept", rescuer.Token, "Aceptado");
        await Step(foreign, "accept", stranger.Token, "Aceptado");
        var accepted = await Row(id);
        await Reject(HttpMethod.Post, path + "/accept", stranger.Token, 404, "not_found");
        await Reject(HttpMethod.Post, path + "/start-delivery", stranger.Token, 404, "not_found");
        await Reject(HttpMethod.Post, path + "/start-delivery", owner.Token, 403, "forbidden");
        await Reject(HttpMethod.Post, path + "/arrive", rescuer.Token, 409, "order_state_conflict");
        Assert.Equal(accepted, await Row(id));

        // El permiso de accept se revalida aun en retry, pero no bloquea la entrega ya asignada.
        eligibility.Values.TryRemove(rescuer.Id, out _);
        await Reject(HttpMethod.Post, path + "/accept", rescuer.Token, 403, "forbidden");
        await Step(id, "start-delivery", rescuer.Token, "En camino");
        await Step(id, "arrive", rescuer.Token, "Llegué");
        var arrived = await Row(id);
        await Step(id, "arrive", rescuer.Token, "Llegué");
        Assert.Equal(arrived, await Row(id));
        await Step(id, "request-completion", rescuer.Token, "Esperando confirmación");
        await Reject(HttpMethod.Post, path + "/confirm-completion", rescuer.Token, 403, "forbidden");
        await Reject(HttpMethod.Post, path + "/confirm-completion", stranger.Token, 404, "not_found");
        await Step(id, "confirm-completion", owner.Token, "Completado");

        var completed = await Row(id);
        eligibility.Values[rescuer.Id] = new(new(true, null));
        foreach (var action in new[] { "accept", "start-delivery", "arrive", "request-completion" })
            await Step(id, action, rescuer.Token, "Completado");
        await Step(id, "confirm-completion", owner.Token, "Completado");
        Assert.Equal(completed, await Row(id));
        Assert.Equal(rescuer.Id, completed["rescuerId"].AsBsonBinaryData.ToGuid());
        Assert.True(completed["cancelledAt"].IsBsonNull);
        Assert.Equal(5, completed["delivery"].AsBsonDocument.ElementCount);
        foreach (var (name, actor) in new[] { ("accepted", rescuer.Id), ("started", rescuer.Id), ("arrived", rescuer.Id),
                     ("completionRequested", rescuer.Id), ("completed", owner.Id) })
        {
            var mark = completed["delivery"][name];
            Assert.Equal(actor, mark["actorId"].AsBsonBinaryData.ToGuid());
            Assert.InRange(mark["at"].AsBsonDateTime.ToUniversalTime(), completed["createdAt"].AsBsonDateTime.ToUniversalTime(),
                completed["updatedAt"].AsBsonDateTime.ToUniversalTime());
        }

        // Empatar fecha para comprobar desempate por UUID y cursor ligado a usuario y listado.
        await collection.UpdateOneAsync(Filter(second), Builders<BsonDocument>.Update.Set("createdAt", completed["createdAt"]));
        var expected = new[] { id, second }.OrderByDescending(x => x.ToString("D"), StringComparer.Ordinal).ToArray();
        var statuses = new Dictionary<Guid, string> { [id] = "Completado", [second] = "Aceptado" };
        var assigned = Root + "/assigned-to-me";
        using var firstResponse = await SendAsync(scope, rescuer.Token, HttpMethod.Get, assigned + "?limit=1");
        using var firstPage = await JsonAsync(firstResponse, 200);
        AssertPage(firstPage, expected[0], statuses[expected[0]]);
        var cursor = firstPage.RootElement.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        using var nextResponse = await SendAsync(scope, rescuer.Token, HttpMethod.Get, assigned + "?limit=1&cursor=" + cursor);
        using var nextPage = await JsonAsync(nextResponse, 200);
        AssertPage(nextPage, expected[1], statuses[expected[1]]);
        Assert.Equal(JsonValueKind.Null, nextPage.RootElement.GetProperty("nextCursor").ValueKind);
        using (var foreignResponse = await SendAsync(scope, stranger.Token, HttpMethod.Get, assigned))
        using (var foreignPage = await JsonAsync(foreignResponse, 200)) AssertPage(foreignPage, foreign, "Aceptado");
        await Reject(HttpMethod.Get, assigned + "?cursor=" + cursor, stranger.Token, 400, "validation_failed");
        await Reject(HttpMethod.Get, Root + "/mine?cursor=" + cursor, rescuer.Token, 400, "validation_failed");
        await Reject(HttpMethod.Get, assigned + $"?rescuerId={stranger.Id:D}", rescuer.Token, 400, "validation_failed");

        async Task<Guid> CreateAsync()
        {
            using var response = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, Guid.NewGuid(), Payload);
            using var json = await JsonAsync(response, 201);
            return json.RootElement.GetProperty("id").GetGuid();
        }

        async Task Reject(HttpMethod method, string url, string token, int status, string code, string? payload = null)
        {
            using var response = await SendAsync(scope, token, method, url, payload: payload);
            await scope.AssertProblemAsync(response, status, code);
        }

        async Task Step(Guid order, string action, string token, string status)
        {
            using var response = await SendAsync(scope, token, HttpMethod.Post, Path(order) + "/" + action);
            using var json = await JsonAsync(response, 200);
            Assert.Equal(status, json.RootElement.GetProperty("status").GetString());
            Assert.Equal(order, json.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("Salón 302", json.RootElement.GetProperty("location").GetProperty("detail").GetString());
            Assert.False(json.RootElement.TryGetProperty("delivery", out _));
            Assert.False(json.RootElement.TryGetProperty("rescuerId", out _));
        }

        Task<BsonDocument> Row(Guid order) => collection.Find(Filter(order)).SingleAsync();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Concurrent_accept_competes_in_Mongo_with_accept_or_cancel(bool competeWithCancel) =>
        RunDeliveryRaceAsync(competeWithCancel, 1);

    [Fact]
    public Task Accept_vs_accept_setup_and_race_are_stable_in_one_fixture() => RunDeliveryRaceAsync(false, 5);

    private Task RunDeliveryRaceAsync(bool competeWithCancel, int iterations) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        var iteration = 0;
        var phase = "fixture";
        void Log(string message) => output.WriteLine($"Delivery {iteration}/{iterations} {phase}: {message}");
        var raceWriteConflicts = new int[2];
        void Trace(int contender, string text)
        {
            Log($"{(contender == 0 ? "A" : "B")} {text}");
            if (phase == "race" && text == "Mongo update MongoCommandException code=112 TransientTransactionError")
                Interlocked.Increment(ref raceWriteConflicts[contender]);
        }
        using var actor = new Mongo026Actor(scope, text => Trace(0, text), traceIndexInitialization: true, traceTransactionOutcome: true);
        using var peer = new Mongo026Actor(scope, text => Trace(1, text), traceTransactionOutcome: true);
        await Mongo026Evidence.WarmAsync(actor.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        var first = new MongoOrderStore(actor.Database, scope.Options);
        var second = new MongoOrderStore(peer.Database, scope.Options);
        for (iteration = 1; iteration <= iterations; iteration++)
        {
            phase = "setup";
            Log(iteration == 1 ? "START lazy index initialization" : "START reuse initialized store");
            await RunIterationAsync();
        }

        async Task RunIterationAsync()
        {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
        var owner = Guid.NewGuid();
        var rescuerA = Guid.NewGuid();
        var rescuerB = Guid.NewGuid();
        await scope.Users.InsertManyAsync(new[] { owner, rescuerA, rescuerB }.Select(id =>
            new UserDocument(id, "Fixture", $"{id:N}@example.test", "fixture",
                Enver.API.Features.Authentication.Core.UserStatus.Active, now, now)));
        var order = new Order(Guid.NewGuid(), owner, null, "Público",
            new(OrderCategory.Food, "Torta", null, 30, new("Salón", null, null, null, null), DeliveryPreference.Now, null),
            Order.V1Currency, OrderStatus.Published, now, now, null);
        using var setup = new RequestBudget(10000, default);
        var account = await scope.Users.Find(x => x.Id == owner).SingleAsync();
        Log($"orderId={order.Id:D} ownerStatus={account.Status} insertAttempt=1");
        Assert.Equal(Enver.API.Features.Authentication.Core.UserStatus.Active, account.Status);
        var inserted = await first.InsertAsync(new(order, Guid.NewGuid(), "fixture"), setup);
        Log($"insertStatus={inserted.Status}");
        var documents = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
        var persisted = await documents.Find(x => x.Id == order.Id).SingleOrDefaultAsync();
        Log($"persisted={(persisted is null ? "NO" : "YES")} initialStatus={persisted?.Status}");
        Assert.Equal(OrderStoreStatus.Confirmed, inserted.Status);
        Assert.NotNull(persisted);
        Assert.Equal(OrderStatus.Published, persisted.Status);
        Assert.Null(persisted.CancelledAt);
        Assert.Null(persisted.RescuerId);
        Assert.Null(persisted.Delivery);
        Log("PASS");

        phase = "race";
        Array.Clear(raceWriteConflicts);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OrderStoreResult<Order>> WriteA(RequestBudget b) =>
            first.AdvanceDeliveryAsync(order.Id, rescuerA, OrderDeliveryAction.Accept, now.AddMilliseconds(1), b);
        Task<OrderStoreResult<Order>> WriteB(RequestBudget b) => competeWithCancel
            ? second.CancelPublishedAsync(order.Id, owner, now.AddMilliseconds(2), b)
            : second.AdvanceDeliveryAsync(order.Id, rescuerB, OrderDeliveryAction.Accept, now.AddMilliseconds(2), b);
        var a = Compete(WriteA);
        var b = Compete(WriteB);
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        Log($"A={results[0].Status} B={results[1].Status}");
        var winner = Assert.Single(results, x => x.Status == OrderStoreStatus.Confirmed).Value!;
        var loser = results[0].Status == OrderStoreStatus.Confirmed ? 1 : 0;
        Assert.Null(results[loser].Value);
        Assert.Equal(winner, (await second.FindOwnedAsync(order.Id, owner, setup)).Value);
        if (results[loser].Status == OrderStoreStatus.Unavailable)
        {
            // The bounded boundary can exhaust all three attempts before the winner commits.
            // Accept only positively observed write-conflict exhaustion, not arbitrary 503s.
            Assert.Equal(3, Volatile.Read(ref raceWriteConflicts[loser]));
            phase = "loser-replay";
            using var replayBudget = new RequestBudget(10000, default);
            var replay = await (loser == 0 ? WriteA(replayBudget) : WriteB(replayBudget));
            Assert.Equal(OrderStoreStatus.Missing, replay.Status);
            Assert.Null(replay.Value);
            Assert.Equal(winner, (await second.FindOwnedAsync(order.Id, owner, setup)).Value);
        }
        else Assert.Equal(OrderStoreStatus.Missing, results[loser].Status);
        if (competeWithCancel && results[1].Status == OrderStoreStatus.Confirmed)
        {
            Assert.Equal(OrderStatus.Cancelled, winner.Status);
            Assert.Null(winner.RescuerId);
            Assert.Null(winner.Delivery);
            Assert.Equal(winner.UpdatedAt, winner.CancelledAt);
        }
        else
        {
            var winnerActor = results[0].Status == OrderStoreStatus.Confirmed ? rescuerA : rescuerB;
            Assert.Equal(OrderStatus.Accepted, winner.Status);
            Assert.Equal(winnerActor, winner.RescuerId);
            Assert.Equal(new OrderDeliveryMark(winnerActor, winner.UpdatedAt), winner.Delivery?.Accepted);
            Assert.Null(winner.Delivery?.Started);
            Assert.Null(winner.CancelledAt);
        }
        Log($"PASS finalStatus={winner.Status}");

        async Task<OrderStoreResult<Order>> Compete(Func<RequestBudget, Task<OrderStoreResult<Order>>> write)
        {
            await start.Task;
            using var budget = new RequestBudget(10000, default);
            return await write(budget);
        }
        }
    });

    private static string Path(Guid id) => $"{Root}/{id:D}";
    private static FilterDefinition<BsonDocument> Filter(Guid id) =>
        Builders<BsonDocument>.Filter.Eq("_id", new BsonBinaryData(id, GuidRepresentation.Standard));

    private static void AssertPage(JsonDocument page, Guid expected, string status)
    {
        var item = Assert.Single(page.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(expected, item.GetProperty("id").GetGuid());
        Assert.Equal(status, item.GetProperty("status").GetString());
        Assert.False(item.TryGetProperty("location", out _));
        Assert.False(item.TryGetProperty("specialInstructions", out _));
    }

    private sealed record EligibilityResult(RescuerEligibility? Value);
    private sealed class DeliveryEligibility : IRescuerEligibility
    {
        internal ConcurrentDictionary<Guid, EligibilityResult> Values { get; } = new();
        public ValueTask<RescuerEligibility?> ReadAsync(Guid id, RequestBudget budget) =>
            ValueTask.FromResult(Values.TryGetValue(id, out var result) ? result.Value : new(false, null));
    }
}
