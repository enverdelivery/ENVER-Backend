using System.Reflection;
using Enver.API.Configuration;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using static Enver.API.IntegrationTests.OrdersIntegrationTests;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class OrderRewardIntegrationTests(AuthenticationDependenciesFixture fixture)
{
    [Fact]
    public Task Real_reward_receipt_is_atomic_and_Create_still_replays_the_current_order() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await Open();
        var seed = await Seed(scope);
        var key = Guid.NewGuid();
        var before = await Row(scope, seed.Id);
        await Success(await Increase(scope, seed.Owner, seed.Id, key, "10.00"), "30.00");
        await Success(await Increase(scope, seed.Owner, seed.Id, key, "010"), "30.00");
        await Problem(scope, await Increase(scope, seed.Owner, seed.Id, key, "11"), 409, "idempotency_conflict");
        await Problem(scope, await Increase(scope, seed.Other, seed.Id, key, "10"), 404, "not_found");
        using var createReplay = await SendAsync(scope, seed.Owner, HttpMethod.Post, Root, seed.CreateKey, Body("20.00"));
        using var json = await JsonAsync(createReplay, 200);
        Assert.Equal("30.00", json.RootElement.GetProperty("cost").GetString());
        var after = await Row(scope, seed.Id);
        Assert.Equal(BsonType.Decimal128, after["amount"].BsonType);
        Assert.Equal(Decimal128.Parse("30.00"), after["amount"].AsDecimal128);
        Assert.True(after["updatedAt"].ToUniversalTime() >= before["updatedAt"].ToUniversalTime());
        foreach (var field in new[] { "amount", "updatedAt" }) { before.Remove(field); after.Remove(field); }
        Assert.Equal(before, after);
        Assert.Equal(1, await ReceiptCount(scope, seed.Id));
    });

    [Theory]
    [InlineData(OrderStatus.Accepted, true)]
    [InlineData(OrderStatus.Cancelled, false)]
    [InlineData(OrderStatus.Completed, true)]
    [InlineData(OrderStatus.Published, true)]
    public Task State_or_assignment_blocks_new_delta(OrderStatus state, bool assigned) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await Open();
        var seed = await Seed(scope);
        await Orders(scope).UpdateOneAsync(IdFilter(seed.Id), Builders<BsonDocument>.Update.Set("status", (int)state)
            .Set("rescuerId", assigned ? (BsonValue)Uuid(seed.OtherId) : BsonNull.Value));
        await Problem(scope, await Increase(scope, seed.Owner, seed.Id, Guid.NewGuid(), "10"), 409, "order_state_conflict");
        await AssertStored(scope, seed.Id, "20.00", 0, state);
    });

    [Theory]
    [InlineData("99999.98", "0.02")]
    [InlineData("100000.00", "0.01")]
    [InlineData("20.00", "100000.00")]
    public Task Limit_conflict_leaves_amount_and_receipts_unchanged(string amount, string delta) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await Open();
        var seed = await Seed(scope, amount);
        await Problem(scope, await Increase(scope, seed.Owner, seed.Id, Guid.NewGuid(), delta), 409, "reward_limit_exceeded");
        await AssertStored(scope, seed.Id, amount, 0, OrderStatus.Published);
    });

    [Theory]
    [InlineData("distinct")]
    [InlineData("same")]
    [InlineData("cap")]
    [InlineData("accept")]
    [InlineData("cancel")]
    public Task Concurrent_HTTP_requests_compete_after_the_reward_snapshot(string scenario) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        using var barrier = new CasBarrier();
        using var peerMongo = new MongoClient(ObservedSettings(fixture.MongoConnectionString, barrier));
        var mongoStore = RewardStoreProbe.Port.Assembly.GetType("Enver.API.Infrastructure.MongoDB.MongoOrderRewardStore", true)!;
        await using var scope = await Open();
        var peer = scope.AddHost(configureServices: services => services.Replace(ServiceDescriptor.Singleton(RewardStoreProbe.Port, p =>
        {
            var options = p.GetRequiredService<IOptions<MongoDbOptions>>().Value;
            return Activator.CreateInstance(mongoStore, peerMongo.GetDatabase(p.GetRequiredService<IMongoDatabase>().DatabaseNamespace.DatabaseName), options)!;
        })));
        await Warm(scope.GetHostServices(1));
        var seed = await Seed(scope, scenario == "cap" ? "99999.98" : "20.00");
        var first = Guid.NewGuid();
        var waiting = Task.Run(() => Increase(scope, seed.Owner, seed.Id, scenario == "same" ? first : Guid.NewGuid(), scenario == "cap" ? "0.01" : "10", peer));
        try
        {
            await barrier.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (scenario is "accept" or "cancel")
            {
                using var transition = await SendAsync(scope, scenario == "accept" ? seed.Other : seed.Owner, HttpMethod.Post, $"{Root}/{seed.Id:D}/{scenario}");
                using var json = await JsonAsync(transition, 200);
                Assert.Equal("20.00", json.RootElement.GetProperty("cost").GetString());
            }
            else await Success(await Increase(scope, seed.Owner, seed.Id, first, scenario switch { "distinct" => "5", "cap" => "0.01", _ => "10" }),
                scenario switch { "distinct" => "25.00", "cap" => "99999.99", _ => "30.00" });
        }
        finally { barrier.Release.Set(); }

        var response = await waiting;
        switch (scenario)
        {
            case "accept":
            case "cancel":
                await Problem(scope, response, 409, "order_state_conflict");
                await AssertStored(scope, seed.Id, "20.00", 0, scenario == "accept" ? OrderStatus.Accepted : OrderStatus.Cancelled);
                break;
            case "cap":
                await Problem(scope, response, 409, "reward_limit_exceeded");
                await AssertStored(scope, seed.Id, "99999.99", 1, OrderStatus.Published);
                break;
            default:
                var total = scenario == "same" ? "30.00" : "35.00";
                await Success(response, total);
                await AssertStored(scope, seed.Id, total, scenario == "same" ? 1 : 2, OrderStatus.Published);
                break;
        }
    });

    [Theory]
    [InlineData("accept")]
    [InlineData("cancel")]
    public Task Transition_preserves_a_previously_committed_increase(string action) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await Open();
        var seed = await Seed(scope);
        var key = Guid.NewGuid();
        await Success(await Increase(scope, seed.Owner, seed.Id, key, "10"), "30.00");
        await Success(await SendAsync(scope, action == "accept" ? seed.Other : seed.Owner, HttpMethod.Post, $"{Root}/{seed.Id:D}/{action}"), "30.00");
        await Success(await Increase(scope, seed.Owner, seed.Id, key, "10"), "30.00");
        await AssertStored(scope, seed.Id, "30.00", 1, action == "accept" ? OrderStatus.Accepted : OrderStatus.Cancelled);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Uncertain_ACK_reconciles_real_Mongo_without_a_second_write(bool committed) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        var calls = new List<string>();
        await using var scope = await Open(services =>
        {
            var port = RewardStoreProbe.Port;
            var original = services.Single(s => s.ServiceType == port).ImplementationFactory!;
            services.Replace(ServiceDescriptor.Singleton(port, p =>
            {
                var store = original(p);
                var probe = RewardStoreProbe.Create();
                probe.Handle = (method, args) =>
                {
                    calls.Add(method.Name);
                    if (method.Name != "TryIncreaseAsync") return method.Invoke(store, args)!;
                    var unknown = RewardStoreProbe.Result(method, "CommitUnknown");
                    if (!committed) return unknown; // No transaction committed in this arm. ReadAsync is still real.
                    return typeof(OrderRewardIntegrationTests).GetMethod(nameof(LoseAckAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                        .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0]).Invoke(null, [method.Invoke(store, args), unknown])!;
                };
                return probe;
            }));
        });
        var seed = await Seed(scope);
        var response = await Increase(scope, seed.Owner, seed.Id, Guid.NewGuid(), "10");
        if (committed) await Success(response, "30.00");
        else await Problem(scope, response, 503, "temporarily_unavailable");
        Assert.Equal(new[] { "PrepareAsync", "TryIncreaseAsync", "ReadAsync" }, calls);
        await AssertStored(scope, seed.Id, committed ? "30.00" : "20.00", committed ? 1 : 0, OrderStatus.Published);
    });

    private static async Task<T> LoseAckAsync<T>(Task<T> mutation, Task<T> uncertain)
    {
        var applied = (await mutation)!;
        Assert.Equal("Applied", applied.GetType().GetProperty("Status")!.GetValue(applied)!.ToString());
        return await uncertain;
    }

    private static MongoClientSettings ObservedSettings(string uri, CasBarrier barrier)
    {
        var settings = MongoClientSettings.FromConnectionString(uri);
        settings.ClusterConfigurator = c => c.Subscribe<CommandStartedEvent>(e =>
        {
            if (e.CommandName == "findAndModify" && e.Command.Contains("autocommit") && barrier.Arrived.TrySetResult())
                barrier.Release.Wait(TimeSpan.FromSeconds(5));
        });
        return settings;
    }

    private sealed class CasBarrier : IDisposable
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public void Dispose() => Release.Dispose();
    }

    private sealed class Allowed : IRescuerEligibility
    {
        public ValueTask<RescuerEligibility?> ReadAsync(Guid id, RequestBudget budget) => new(new RescuerEligibility(true, null));
    }

    private Task<RegistrationTestScope> Open(Action<IServiceCollection>? configure = null) => RegistrationTestScope.CreateAsync(fixture,
        initializeQuota: false, probeRegistrationStore: false, configureServices: services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IRescuerEligibility>(new Allowed()));
            configure?.Invoke(services);
        });

    private static async Task Warm(IServiceProvider services)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var redis = await services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(timeout.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(timeout.Token);
    }

    private static async Task<(Guid Id, string Owner, string Other, Guid OtherId, Guid CreateKey)> Seed(RegistrationTestScope scope, string amount = "20.00")
    {
        await Warm(scope.Services);
        using var budget = new RequestBudget(15000, default);
        var owner = await SeedAsync(scope, "reward-owner@uttt.edu.mx", budget);
        var other = await SeedAsync(scope, "reward-peer@uttt.edu.mx", budget);
        var key = Guid.NewGuid();
        using var created = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, key, Body(amount));
        using var json = await JsonAsync(created, 201);
        return (json.RootElement.GetProperty("id").GetGuid(), owner.Token, other.Token, other.Id, key);
    }

    private static string Body(string amount) => Payload.Replace("30.01", amount, StringComparison.Ordinal);
    private static async Task<HttpResponseMessage> Increase(RegistrationTestScope scope, string token, Guid id, Guid key, string amount, HttpClient? client = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{Root}/{id:D}/increase-reward")
        { Content = new StringContent($$"""{"incremento":"{{amount}}"}""", System.Text.Encoding.UTF8, "application/json") };
        message.Headers.Authorization = new("Bearer", token);
        message.Headers.Add("Idempotency-Key", key.ToString("D"));
        return await (client ?? scope.Client).SendAsync(message);
    }

    private static async Task Success(HttpResponseMessage response, string amount)
    {
        using (response)
        using (var json = await JsonAsync(response, 200))
        {
            Assert.Null(response.Headers.Location);
            Assert.Equal(amount, json.RootElement.GetProperty("cost").GetString());
        }
    }

    private static async Task Problem(RegistrationTestScope scope, HttpResponseMessage response, int status, string code)
    {
        using (response) await scope.AssertProblemAsync(response, status, code);
    }

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
    private static BsonDocument IdFilter(Guid id) => new("_id", Uuid(id));
    private static IMongoCollection<BsonDocument> Orders(RegistrationTestScope scope) => scope.Database.GetCollection<BsonDocument>("orders");
    private static Task<BsonDocument> Row(RegistrationTestScope scope, Guid id) => Orders(scope).Find(IdFilter(id)).SingleAsync();
    private static Task<long> ReceiptCount(RegistrationTestScope scope, Guid id) => scope.Database.GetCollection<BsonDocument>("orderRewardUpdates")
        .CountDocumentsAsync(new BsonDocument("_id.orderId", Uuid(id)));

    private static async Task AssertStored(RegistrationTestScope scope, Guid id, string amount, long count, OrderStatus status)
    {
        var row = await Row(scope, id);
        Assert.Equal(Decimal128.Parse(amount), row["amount"].AsDecimal128);
        Assert.Equal((int)status, row["status"].AsInt32);
        Assert.Equal(count, await ReceiptCount(scope, id));
    }
}
