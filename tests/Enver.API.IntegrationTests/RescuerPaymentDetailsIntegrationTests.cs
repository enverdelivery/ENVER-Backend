using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Enver.API.Configuration;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Enver.API.Infrastructure.Security;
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
public sealed class RescuerPaymentDetailsIntegrationTests(AuthenticationDependenciesFixture fixture)
{
    private const string Own = "/api/v1/users/me/rescuer-payment-details";
    private const string Holder = "Titular Sintetico";
    private const string Clabe = "000000000000012344";
    private const string OtherClabe = "000000000000056782";
    private const string Body = $$"""{"titular":"{{Holder}}","clabe":"{{Clabe}}"}""";
    private const string OtherBody = $$"""{"titular":"Otro Sintetico","clabe":"{{OtherClabe}}"}""";

    [Fact]
    public async Task Payment_default_host_denies_all_four_operations_without_creating_storage_and_preserves_profile()
    {
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false);
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        var owner = await SeedAsync(scope, "payment-default@uttt.edu.mx", setup);
        foreach (var (method, path, body) in new[] { (HttpMethod.Get, Own, null), (HttpMethod.Put, Own, Body),
            (HttpMethod.Delete, Own, null), (HttpMethod.Get, OrderPath(Guid.NewGuid()), null) })
            await Reject(scope, owner.Token, method, path, 503, "temporarily_unavailable", body);
        using var collections = await scope.Database.ListCollectionNamesAsync();
        Assert.DoesNotContain(MongoRescuerPaymentDetailsStore.CollectionName, await collections.ToListAsync());
        using var profile = await Reply(scope.Client, owner.Token, HttpMethod.Get, "/api/v1/users/me");
        Assert.False(profile.RootElement.GetProperty("rescuerEnabled").GetBoolean());
        Assert.False(profile.RootElement.TryGetProperty("clabe", out _));
        using var enrollment = await Reply(scope.Client, owner.Token, HttpMethod.Get, "/api/v1/users/me/rescuer-status");
        Assert.False(enrollment.RootElement.GetProperty("rescuerEnabled").GetBoolean());
    }

    [Fact]
    public async Task Payment_routes_enforce_masking_order_window_and_ciphertext_integrity_on_real_mongo()
    {
        var keys = new FixtureKeys();
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: s => s.Replace(ServiceDescriptor.Singleton<IPaymentDetailsKeys>(keys)));
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        var owner = await SeedAsync(scope, "payment-requester@uttt.edu.mx", setup);
        var rescuer = await SeedAsync(scope, "payment-recipient@uttt.edu.mx", setup);
        var outsider = await SeedAsync(scope, "payment-outsider@uttt.edu.mx", setup);

        await Reject(scope, rescuer.Token, HttpMethod.Get, Own, 404, "not_found");
        await Reject(scope, rescuer.Token, HttpMethod.Put, Own + "?userId=" + outsider.Id, 400, "validation_failed", Body);
        await Reject(scope, rescuer.Token, HttpMethod.Put, Own, 400, "validation_failed", Body.Insert(1, "\"titular\":\"Duplicado\","));
        await Reject(scope, rescuer.Token, HttpMethod.Put, Own, 400, "validation_failed", """{"titular":"Prueba"}""");
        await Reject(scope, rescuer.Token, HttpMethod.Put, Own, 413, "payload_too_large", Body.PadRight(4097));
        await Reject(scope, rescuer.Token, HttpMethod.Delete, Own, 400, "validation_failed", "{}");
        using (var masked = await Reply(scope.Client, rescuer.Token, HttpMethod.Put, Own, Body))
            AssertMasked(masked, Holder, Clabe);
        await Reject(scope, outsider.Token, HttpMethod.Get, Own, 404, "not_found");
        var rows = scope.Database.GetCollection<BsonDocument>(MongoRescuerPaymentDetailsStore.CollectionName);
        var raw = await rows.Find(ById(rescuer.Id)).SingleAsync();
        Assert.Equal(new[] { "_id", "ciphertext", "keyVersion", "nonce", "tag" }, raw.Names.Order().ToArray());
        Assert.Equal(rescuer.Id, raw["_id"].AsBsonBinaryData.ToGuid());
        Assert.Equal(1, raw["keyVersion"].AsInt32);
        Assert.Equal(12, raw["nonce"].AsBsonBinaryData.Bytes.Length);
        Assert.Equal(16, raw["tag"].AsBsonBinaryData.Bytes.Length);
        Assert.False(raw.ToBson().AsSpan().IndexOf(Encoding.UTF8.GetBytes(Holder)) >= 0);
        Assert.False(raw.ToBson().AsSpan().IndexOf(Encoding.UTF8.GetBytes(Clabe)) >= 0);
        using (var index = await rows.Indexes.ListAsync()) Assert.Equal("_id_", Assert.Single(await index.ToListAsync())["name"].AsString);
        keys.Version = 2;
        using (var masked = await Reply(scope.Client, rescuer.Token, HttpMethod.Get, Own)) AssertMasked(masked, Holder, Clabe);
        using (var replacement = await Reply(scope.Client, rescuer.Token, HttpMethod.Put, Own, Body)) AssertMasked(replacement, Holder, Clabe);
        var rotated = await rows.Find(ById(rescuer.Id)).SingleAsync();
        Assert.Equal(2, rotated["keyVersion"].AsInt32);
        Assert.NotEqual(raw["nonce"], rotated["nonce"]);
        await rows.UpdateOneAsync(ById(rescuer.Id), Builders<BsonDocument>.Update.Set("keyVersion", 99));
        await Reject(scope, rescuer.Token, HttpMethod.Get, Own, 503, "temporarily_unavailable");
        await rows.UpdateOneAsync(ById(rescuer.Id), Builders<BsonDocument>.Update.Set("keyVersion", 2L));
        await Reject(scope, rescuer.Token, HttpMethod.Get, Own, 503, "temporarily_unavailable");
        var corrupt = rotated.DeepClone().AsBsonDocument;
        var modified = corrupt["ciphertext"].AsBsonBinaryData.Bytes.ToArray();
        modified[0] ^= 1;
        corrupt["ciphertext"] = new BsonBinaryData(modified);
        await rows.ReplaceOneAsync(ById(rescuer.Id), corrupt);
        await Reject(scope, rescuer.Token, HttpMethod.Get, Own, 503, "temporarily_unavailable");
        await rows.ReplaceOneAsync(ById(rescuer.Id), rotated);
        var moved = rotated.DeepClone().AsBsonDocument;
        moved["_id"] = Uuid(outsider.Id);
        await rows.InsertOneAsync(moved);
        await Reject(scope, outsider.Token, HttpMethod.Get, Own, 503, "temporarily_unavailable");

        var order = await CreateOrderAsync(scope, owner.Token);
        var path = OrderPath(order);
        var orders = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        await Reject(scope, owner.Token, HttpMethod.Get, OrderPath(Guid.NewGuid()), 404, "not_found");
        await Reject(scope, owner.Token, HttpMethod.Get, "/api/v1/orders/invalid/rescuer-payment-details", 400, "validation_failed");
        await Reject(scope, outsider.Token, HttpMethod.Get, path, 404, "not_found"); // Even though the published Order is visible.
        foreach (var state in new[] { OrderStatus.Published, OrderStatus.Cancelled, OrderStatus.Completed })
        {
            await SetOrderAsync(orders, order, state, rescuer.Id);
            await Reject(scope, owner.Token, HttpMethod.Get, path, 404, "not_found");
        }
        await SetOrderAsync(orders, order, OrderStatus.Accepted, null);
        await Reject(scope, owner.Token, HttpMethod.Get, path, 404, "not_found");
        foreach (var state in new[] { OrderStatus.Accepted, OrderStatus.OnTheWay, OrderStatus.Arrived, OrderStatus.AwaitingConfirmation })
        {
            await SetOrderAsync(orders, order, state, rescuer.Id);
            var before = await orders.Find(ById(order)).SingleAsync();
            using var disclosed = await Reply(scope.Client, owner.Token, HttpMethod.Get, path);
            AssertFull(disclosed, Holder, Clabe);
            Assert.Equal(before, await orders.Find(ById(order)).SingleAsync());
        }
        await Reject(scope, rescuer.Token, HttpMethod.Get, path, 404, "not_found");
        await Reject(scope, outsider.Token, HttpMethod.Get, path, 404, "not_found");
        await SetAccountAsync(scope, rescuer.Id, "Disabled");
        await Reject(scope, owner.Token, HttpMethod.Get, path, 404, "not_found");
        await Reject(scope, rescuer.Token, HttpMethod.Put, Own, 403, "forbidden", Body);
        await SetAccountAsync(scope, owner.Id, "Disabled");
        await Reject(scope, owner.Token, HttpMethod.Get, path, 403, "forbidden");
        await SetAccountAsync(scope, owner.Id, "Active");
        await SetAccountAsync(scope, rescuer.Id, "Active");
        foreach (var _ in Enumerable.Range(0, 2))
            await Delete(scope.Client, rescuer.Token);
        await Reject(scope, owner.Token, HttpMethod.Get, path, 404, "not_found");
        await Reject(scope, rescuer.Token, HttpMethod.Get, Own, 404, "not_found");
        Assert.DoesNotContain(scope.Logs.Messages, m => m.Contains(Clabe, StringComparison.Ordinal) ||
            m.Contains(Holder, StringComparison.Ordinal) || m.Contains("clabeLast4", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Payment_two_hosts_replace_or_delete_atomically_and_reconcile_only_confirmable_state()
    {
        var keys = new FixtureKeys();
        var overlap = 0;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Meet(RequestBudget budget)
        {
            if (Interlocked.Increment(ref overlap) == 2) ready.SetResult();
            return ready.Task.WaitAsync(budget.Token);
        }
        void Compose(IServiceCollection s)
        {
            s.Replace(ServiceDescriptor.Singleton<IPaymentDetailsKeys>(keys));
            s.AddSingleton(sp => new WriteProbe(new MongoRescuerPaymentDetailsStore(sp.GetRequiredService<IMongoDatabase>(),
                sp.GetRequiredService<IOptions<MongoDbOptions>>().Value)));
            s.Replace(ServiceDescriptor.Singleton<IRescuerPaymentDetailsStore>(sp => sp.GetRequiredService<WriteProbe>()));
        }
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false, configureServices: Compose);
        var peer = scope.AddHost(configureServices: Compose);
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        await WarmAsync(scope.GetHostServices(1), setup);
        var user = await SeedAsync(scope, "payment-race@uttt.edu.mx", setup);
        var rows = scope.Database.GetCollection<BsonDocument>(MongoRescuerPaymentDetailsStore.CollectionName);
        var first = scope.Services.GetRequiredService<WriteProbe>();
        var second = scope.GetHostServices(1).GetRequiredService<WriteProbe>();
        // Warm and remove a synthetic row so the first race tests upsert with an existing collection but no document.
        using (var initial = await Reply(scope.Client, user.Token, HttpMethod.Put, Own, Body)) AssertMasked(initial, Holder, Clabe);
        await Delete(scope.Client, user.Token);
        first.BeforeWrite = second.BeforeWrite = Meet;
        var replies = await Task.WhenAll(Send(scope.Client, user.Token, HttpMethod.Put, Own, Body), Send(peer, user.Token, HttpMethod.Put, Own, OtherBody));
        foreach (var reply in replies)
            using (reply) Assert.Contains((int)reply.StatusCode, new[] { 200, 503 });
        Assert.Contains(replies, r => (int)r.StatusCode == 200);
        var row = await rows.Find(ById(user.Id)).SingleAsync();
        var protector = scope.Services.GetRequiredService<IPaymentDetailsProtector>();
        AssertWholePair(row, protector, user.Id);

        overlap = 0;
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var mixed = await Task.WhenAll(Send(scope.Client, user.Token, HttpMethod.Put, Own, Body), Send(peer, user.Token, HttpMethod.Delete, Own));
        using (mixed[0]) Assert.Equal(200, (int)mixed[0].StatusCode);
        using (mixed[1]) Assert.Equal(204, (int)mixed[1].StatusCode);
        row = await rows.Find(ById(user.Id)).SingleOrDefaultAsync();
        if (row is not null) Assert.Equal(Clabe, AssertWholePair(row, protector, user.Id).Clabe);
        first.BeforeWrite = second.BeforeWrite = null;

        first.AfterWrite = _ => Task.CompletedTask; // Hide the result after actual Mongo ACK, not a network fault.
        using (var recovered = await Reply(scope.Client, user.Token, HttpMethod.Put, Own, Body)) AssertMasked(recovered, Holder, Clabe);
        first.AfterWrite = _ => Task.CompletedTask;
        await Delete(scope.Client, user.Token);
        Assert.Equal(0, await rows.CountDocumentsAsync(ById(user.Id)));

        first.AfterWrite = async _ =>
        {
            using var response = await Reply(peer, user.Token, HttpMethod.Put, Own, OtherBody);
            AssertMasked(response, "Otro Sintetico", OtherClabe);
        };
        await Reject(scope, user.Token, HttpMethod.Put, Own, 503, "temporarily_unavailable", Body);
        first.AfterWrite = async _ =>
        {
            using var response = await Reply(peer, user.Token, HttpMethod.Put, Own, OtherBody);
            AssertMasked(response, "Otro Sintetico", OtherClabe);
        };
        await Reject(scope, user.Token, HttpMethod.Delete, Own, 503, "temporarily_unavailable");
        Assert.Equal(OtherClabe, AssertWholePair(await rows.Find(ById(user.Id)).SingleAsync(), protector, user.Id).Clabe);
    }

    [Fact]
    public async Task Payment_snapshot_spans_sources_and_honors_the_observation_boundary_for_three_mutations()
    {
        var keys = new FixtureKeys();
        var trace = new ConcurrentQueue<(string Name, string? Concern, long? Txn, Guid? Session)>();
        SnapshotBarrier? hold = null;
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: s =>
            {
                s.Replace(ServiceDescriptor.Singleton<IPaymentDetailsKeys>(keys));
                s.AddSingleton(sp =>
                {
                    var options = sp.GetRequiredService<IOptions<MongoDbOptions>>().Value;
                    var settings = MongoClientFactory.CreateSettings(options);
                    settings.ClusterConfigurator = c => c.Subscribe<CommandStartedEvent>(e =>
                    {
                        if (e.CommandName is not ("find" or "commitTransaction") || !e.Command.TryGetValue("txnNumber", out var txn)) return;
                        var name = e.Command.GetValue("find", "commit").AsString;
                        trace.Enqueue((name, e.Command.GetValue("readConcern", new BsonDocument()).AsBsonDocument
                            .GetValue("level", BsonNull.Value) is BsonString level ? level.Value : null, txn.ToInt64(),
                            e.Command["lsid"]["id"].AsBsonBinaryData.ToGuid()));
                        if (name == MongoOrderStore.CollectionName) Volatile.Read(ref hold)?.AtOrders();
                    });
                    return new SnapshotClient(new MongoClient(settings));
                });
                s.Replace(ServiceDescriptor.Singleton<IRescuerPaymentDetailsStore>(sp =>
                {
                    var options = sp.GetRequiredService<IOptions<MongoDbOptions>>().Value;
                    return new MongoRescuerPaymentDetailsStore(sp.GetRequiredService<SnapshotClient>().Client.GetDatabase(options.DatabaseName), options);
                }));
            });
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        var owner = await SeedAsync(scope, "payment-snapshot-owner@uttt.edu.mx", setup);
        var recipient = await SeedAsync(scope, "payment-snapshot-recipient@uttt.edu.mx", setup);
        var order = await CreateOrderAsync(scope, owner.Token);
        var orders = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName)
            .WithWriteConcern(new WriteConcern("majority", journal: true));
        var rows = scope.Database.GetCollection<BsonDocument>(MongoRescuerPaymentDetailsStore.CollectionName)
            .WithWriteConcern(new WriteConcern("majority", journal: true));
        var path = OrderPath(order);
        foreach (var change in new Func<Task>[]
        {
            () => SetOrderAsync(orders, order, OrderStatus.Completed, recipient.Id),
            () => rows.DeleteOneAsync(ById(recipient.Id)),
            () => SetAccountAsync(scope, recipient.Id, "Disabled")
        })
        {
            await SetOrderAsync(orders, order, OrderStatus.AwaitingConfirmation, recipient.Id);
            await SetAccountAsync(scope, recipient.Id, "Active");
            using (var put = await Reply(scope.Client, recipient.Token, HttpMethod.Put, Own, Body)) AssertMasked(put, Holder, Clabe);
            trace.Clear();
            using var barrier = new SnapshotBarrier();
            Volatile.Write(ref hold, barrier);
            // The observer pauses before the Order find, after the first users read selected a snapshot.
            var read = Task.Run(() => Reply(scope.Client, owner.Token, HttpMethod.Get, path));
            try
            {
                await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await change();
            }
            finally { Volatile.Write(ref hold, null); barrier.Release.Set(); }
            using (var disclosed = await read) AssertFull(disclosed, Holder, Clabe);
            var observed = trace.ToArray();
            Assert.Equal(new[] { "users", "orders", "users", "rescuerPaymentDetails", "commit" }, observed.Select(x => x.Name));
            Assert.Equal("snapshot", observed[0].Concern);
            Assert.Single(observed.Select(x => (x.Session, x.Txn)).Distinct());
            // An operation starting after the mutation cannot disclose the pre-mutation tuple.
            await Reject(scope, owner.Token, HttpMethod.Get, path, 404, "not_found");
        }
    }

    private static async Task<Guid> CreateOrderAsync(RegistrationTestScope scope, string token)
    {
        using var response = await SendAsync(scope, token, HttpMethod.Post, Root, Guid.NewGuid(), Payload);
        using var json = await JsonAsync(response, 201);
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static void AssertMasked(JsonDocument reply, string holder, string clabe)
    {
        var row = reply.RootElement;
        Assert.Equal(new[] { "clabeLast4", "titular" }, row.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(holder, row.GetProperty("titular").GetString());
        Assert.Equal(clabe[^4..], row.GetProperty("clabeLast4").GetString());
    }

    private static void AssertFull(JsonDocument reply, string holder, string clabe)
    {
        var row = reply.RootElement;
        Assert.Equal(new[] { "clabe", "titular" }, row.EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(holder, row.GetProperty("titular").GetString());
        Assert.Equal(clabe, row.GetProperty("clabe").GetString());
    }

    private static Enver.API.Features.Users.Contracts.PaymentPair AssertWholePair(BsonDocument raw, IPaymentDetailsProtector protector, Guid id)
    {
        var pair = protector.Decrypt(id, new(id, raw["keyVersion"].AsInt32, raw["nonce"].AsByteArray, raw["tag"].AsByteArray, raw["ciphertext"].AsByteArray));
        Assert.NotNull(pair);
        Assert.True(pair.Titular == Holder && pair.Clabe == Clabe || pair.Titular == "Otro Sintetico" && pair.Clabe == OtherClabe);
        return pair;
    }

    private static async Task WarmAsync(IServiceProvider services, RequestBudget budget)
    {
        var redis = await services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(budget.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(budget.Token);
    }
    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
    private static BsonDocument ById(Guid id) => new("_id", Uuid(id));
    private static string OrderPath(Guid id) => $"{Root}/{id:D}/rescuer-payment-details";
    private static Task SetOrderAsync(IMongoCollection<BsonDocument> orders, Guid id, OrderStatus status, Guid? rescuer) =>
        orders.UpdateOneAsync(ById(id), Builders<BsonDocument>.Update.Set("status", (int)status)
            .Set("rescuerId", rescuer is { } assigned ? (BsonValue)Uuid(assigned) : BsonNull.Value));
    private static Task SetAccountAsync(RegistrationTestScope scope, Guid id, string status) =>
        scope.Documents.WithWriteConcern(new WriteConcern("majority", journal: true))
            .UpdateOneAsync(ById(id), Builders<BsonDocument>.Update.Set("status", status));

    private static async Task Reject(RegistrationTestScope scope, string token, HttpMethod method,
        string path, int status, string code, string? body = null)
    {
        using var response = await Send(scope.Client, token, method, path, body);
        await scope.AssertProblemAsync(response, status, code);
        var payload = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Clabe, payload);
        Assert.DoesNotContain(Holder, payload);
    }

    private static async Task Delete(HttpClient client, string token)
    {
        using var response = await Send(client, token, HttpMethod.Delete, Own);
        Assert.Equal(204, (int)response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    private static async Task<JsonDocument> Reply(HttpClient client, string token, HttpMethod method, string path, string? body = null)
    {
        using var response = await Send(client, token, method, path, body);
        return await JsonAsync(response, 200);
    }
    private static async Task<HttpResponseMessage> Send(HttpClient client, string token, HttpMethod method, string path, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private sealed class FixtureKeys : IPaymentDetailsKeys
    {
        private readonly byte[][] keys = [RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32)];
        public int Version { get; set; } = 1;
        public int? CurrentVersion => Version;
        public bool TryGetKey(int version, out ReadOnlyMemory<byte> key)
        { key = version is 1 or 2 ? keys[version - 1] : default; return !key.IsEmpty; }
    }

    private sealed class WriteProbe(IRescuerPaymentDetailsStore inner) : IRescuerPaymentDetailsStore
    {
        public Func<RequestBudget, Task>? BeforeWrite, AfterWrite;
        public Task<PaymentResult<EncryptedPaymentDetails>> ReadOwnAsync(Guid owner, RequestBudget budget) => inner.ReadOwnAsync(owner, budget);
        public Task<PaymentResult<EncryptedPaymentDetails>> ReadForOrderAsync(Guid owner, Guid orderId, RequestBudget budget) =>
            inner.ReadForOrderAsync(owner, orderId, budget);
        public Task<PaymentStatus> ReplaceAsync(EncryptedPaymentDetails value, RequestBudget budget) =>
            ObserveAsync(() => inner.ReplaceAsync(value, budget), budget);
        public Task<PaymentStatus> DeleteAsync(Guid owner, RequestBudget budget) =>
            ObserveAsync(() => inner.DeleteAsync(owner, budget), budget);
        private async Task<PaymentStatus> ObserveAsync(Func<Task<PaymentStatus>> write, RequestBudget budget)
        {
            if (BeforeWrite is { } ready) await ready(budget);
            var result = await write();
            if (result != PaymentStatus.Confirmed || AfterWrite is not { } after) return result;
            AfterWrite = null;
            await after(budget);
            return PaymentStatus.Unavailable;
        }
    }

    private sealed class SnapshotClient(MongoClient client) : IDisposable
    {
        public MongoClient Client { get; } = client;
        public void Dispose() => Client.Dispose();
    }
    private sealed class SnapshotBarrier : IDisposable
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new(false);
        public void AtOrders() { Reached.TrySetResult(); Assert.True(Release.Wait(TimeSpan.FromSeconds(5))); }
        public void Dispose() => Release.Dispose();
    }
}
