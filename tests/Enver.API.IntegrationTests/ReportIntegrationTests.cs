using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Enver.API.Configuration;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Reports;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using static Enver.API.IntegrationTests.OrdersIntegrationTests;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class ReportIntegrationTests(AuthenticationDependenciesFixture fixture)
{
    private const string History = "/api/v1/users/me/reports";
    private const string Description = "synthetic-private-report-canary";
    private const string Valid = $$"""{"category":"Otro motivo","description":"{{Description}}"}""";
    private const string Different = """{"category":"Otro motivo","description":"otro texto"}""";
    private const string Category = "Otro motivo";
    private static string CreatePath(Guid id) => $"{Root}/{id:D}/reports";
    private static string DetailPath(Guid id) => $"/api/v1/reports/{id:D}";

    [Fact]
    public async Task Reports_http_enforces_state_ownership_and_private_keyset_over_real_mongo()
    {
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false);
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        var owner = await SeedAsync(scope, "rpt-owner@uttt.edu.mx", setup);
        var rescuer = await SeedAsync(scope, "rpt-rescuer@uttt.edu.mx", setup);
        var stranger = await SeedAsync(scope, "rpt-stranger@uttt.edu.mx", setup);
        var orders = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var reports = scope.Database.GetCollection<BsonDocument>(MongoReportStore.CollectionName);
        using (var empty = await Reply(scope.Client, rescuer.Token, HttpMethod.Get, History, 200))
        {
            Assert.Empty(empty.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, empty.RootElement.GetProperty("nextCursor").ValueKind);
        }

        var published = await CreateOrderAsync(scope, owner.Token);
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 409, "order_state_conflict", Valid);
        await Reject(stranger.Token, HttpMethod.Post, CreatePath(published), 404, "not_found", Valid);
        await Reject(owner.Token, HttpMethod.Post, CreatePath(Guid.NewGuid()), 404, "not_found", Valid);
        foreach (var state in new[] { OrderStatus.Completed, OrderStatus.Cancelled, OrderStatus.Accepted })
        {
            await SetOrderAsync(orders, published, state, state == OrderStatus.Accepted ? null : rescuer.Id);
            await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 409, "order_state_conflict", Valid);
        }
        await SetOrderAsync(orders, published, OrderStatus.Accepted, rescuer.Id);
        await Reject(rescuer.Token, HttpMethod.Post, CreatePath(published), 404, "not_found", Valid);
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 400, "validation_failed", Valid.Insert(1, "\"authorId\":\"client\","));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 400, "validation_failed", Valid.Insert(1, "\"category\":\"Otro motivo\","));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 400, "validation_failed", Valid.Replace(Category, "otro motivo"));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 400, "validation_failed", Valid.Replace(Description, "\\t"));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 413, "payload_too_large", new string(' ', 4097));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 503, "temporarily_unavailable",
            Valid.Insert(1, $"\"mediaId\":\"{Guid.NewGuid():D}\","));
        Assert.Equal(0, await reports.CountDocumentsAsync(new BsonDocument()));

        var ids = new List<Guid>();
        Guid firstReport = default;
        foreach (var state in new[] { OrderStatus.Accepted, OrderStatus.OnTheWay, OrderStatus.Arrived, OrderStatus.AwaitingConfirmation })
        {
            var id = state == OrderStatus.Accepted ? published : await CreateOrderAsync(scope, owner.Token);
            await SetOrderAsync(orders, id, state, rescuer.Id);
            var before = await orders.Find(ById(id)).SingleAsync();
            using var response = await SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(id), payload: Valid);
            using var created = await JsonAsync(response, 201);
            var reportId = created.RootElement.GetProperty("id").GetGuid();
            ids.Add(reportId);
            if (id == published) firstReport = reportId;
            Assert.Equal(DetailPath(reportId), response.Headers.Location?.OriginalString);
            Assert.Equal(new[] { "category", "createdAt", "description", "id", "imageUrl", "orderId" },
                created.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray());
            Assert.Equal(JsonValueKind.Null, created.RootElement.GetProperty("imageUrl").ValueKind);
            Assert.Equal(DateTimeKind.Utc, created.RootElement.GetProperty("createdAt").GetDateTime().Kind);
            Assert.Equal(before, await orders.Find(ById(id)).SingleAsync());
        }

        await SetOrderAsync(orders, published, OrderStatus.Completed, rescuer.Id);
        using (var replay = await Reply(scope.Client, owner.Token, HttpMethod.Post, CreatePath(published), 200, Valid.Replace(Description, $"  {Description}  ")))
            Assert.Equal(firstReport, replay.RootElement.GetProperty("id").GetGuid());
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 409, "report_already_exists", Different);
        using (var own = await Reply(scope.Client, owner.Token, HttpMethod.Get, DetailPath(firstReport), 200))
            Assert.Equal(Description, own.RootElement.GetProperty("description").GetString());
        await Reject(rescuer.Token, HttpMethod.Get, DetailPath(firstReport), 404, "not_found");
        await Reject(stranger.Token, HttpMethod.Get, DetailPath(firstReport), 404, "not_found");
        await Reject(owner.Token, HttpMethod.Get, DetailPath(Guid.NewGuid()), 404, "not_found");
        await Reject(owner.Token, HttpMethod.Get, DetailPath(firstReport) + "?foo=bar", 400, "validation_failed");
        await Reject(owner.Token, HttpMethod.Get, History, 400, "validation_failed", """{}""");

        var persisted = await reports.Find(ById(firstReport)).SingleAsync();
        Assert.Equal(owner.Id, persisted["authorId"].AsBsonBinaryData.ToGuid());
        Assert.Equal(rescuer.Id, persisted["rescuerId"].AsBsonBinaryData.ToGuid());
        Assert.Equal(published, persisted["orderId"].AsBsonBinaryData.ToGuid());
        Assert.Equal(new[] { "_id", "authorId", "category", "createdAt", "description", "orderId", "rescuerId" }, persisted.Names.Order().ToArray());
        using (var indexes = await reports.Indexes.ListAsync())
        {
            var definitions = (await indexes.ToListAsync()).ToDictionary(i => i["name"].AsString);
            Assert.True(definitions["report_relation"]["unique"].AsBoolean);
            Assert.Equal(new BsonDocument { { "orderId", 1 }, { "authorId", 1 } }, definitions["report_relation"]["key"]);
            Assert.Equal(new BsonDocument { { "authorId", 1 }, { "createdAt", -1 }, { "_id", -1 } }, definitions["report_history"]["key"]);
            Assert.True(definitions["report_media"]["unique"].AsBoolean);
            Assert.True(definitions["report_media"].Contains("partialFilterExpression"));
        }
        // Empate real en BSON: comprobar orden y ausencia de duplicados entre páginas.
        await reports.UpdateManyAsync(new BsonDocument(), Builders<BsonDocument>.Update.Set("createdAt", persisted["createdAt"]));
        using var page = await Reply(scope.Client, owner.Token, HttpMethod.Get, History + "?limit=2", 200);
        var cursor = page.RootElement.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        var items = page.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.All(items, item => Assert.Equal(new[] { "category", "createdAt", "id", "orderId" }, item.EnumerateObject().Select(p => p.Name).Order().ToArray()));
        using var continuation = await Reply(scope.Client, owner.Token, HttpMethod.Get, History + $"?limit=2&cursor={cursor}", 200);
        Assert.Equal(ids.OrderByDescending(id => id.ToString("D"), StringComparer.Ordinal), items.Concat(
            continuation.RootElement.GetProperty("items").EnumerateArray()).Select(item => item.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, continuation.RootElement.GetProperty("nextCursor").ValueKind);
        await Reject(stranger.Token, HttpMethod.Get, History + $"?cursor={cursor}", 400, "validation_failed");
        await Reject(owner.Token, HttpMethod.Get, History + "?cursor=invalid", 400, "validation_failed");
        await Reject(owner.Token, HttpMethod.Get, History + "?limit=1&limit=2", 400, "validation_failed");

        await reports.UpdateOneAsync(ById(firstReport), Builders<BsonDocument>.Update.Set("description", BsonNull.Value));
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 409, "report_already_exists", Valid);
        using (var sanitized = await Reply(scope.Client, owner.Token, HttpMethod.Get, DetailPath(firstReport), 200))
            Assert.Equal(JsonValueKind.Null, sanitized.RootElement.GetProperty("description").ValueKind);
        var user = await scope.Documents.Find(ById(owner.Id)).SingleAsync();
        Assert.NotNull(user);
        await scope.Documents.UpdateOneAsync(ById(owner.Id), Builders<BsonDocument>.Update.Set("status", "Disabled"));
        await Reject(owner.Token, HttpMethod.Get, History, 403, "forbidden");
        await Reject(owner.Token, HttpMethod.Post, CreatePath(published), 403, "forbidden", Valid);
        await Reject(owner.Token, HttpMethod.Get, DetailPath(firstReport), 403, "forbidden");
        Assert.Contains(scope.Logs.Messages, line => line.StartsWith("Reports Create ", StringComparison.Ordinal));
        foreach (var canary in new[] { Description, owner.Token, owner.Id.ToString("D"), rescuer.Id.ToString("D"), cursor })
            Assert.DoesNotContain(scope.Logs.Messages, line => line.Contains(canary, StringComparison.Ordinal));

        async Task Reject(string token, HttpMethod method, string path, int code, string problem, string? body = null)
        {
            using var response = await SendAsync(scope, token, method, path, payload: body);
            await scope.AssertProblemAsync(response, code, problem);
        }
    }

    [Fact]
    public async Task Reports_two_hosts_reconcile_duplicate_uncertain_ack_and_stale_validation_against_real_mongo()
    {
        var overlap = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = 0;
        Task MeetAsync(RequestBudget budget)
        {
            if (Interlocked.Increment(ref waiting) == 2) overlap.TrySetResult();
            return overlap.Task.WaitAsync(budget.Token);
        }
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false,
            probeRegistrationStore: false, configureServices: AddProbe);
        var peer = scope.AddHost(configureServices: AddProbe);
        using var setup = new RequestBudget(15000, default);
        var first = scope.Services.GetRequiredService<StoreProbe>();
        var second = scope.GetHostServices(1).GetRequiredService<StoreProbe>();
        foreach (var services in new[] { scope.Services, scope.GetHostServices(1) }) await WarmAsync(services, setup);
        Assert.True(await first.EnsureIndexesAsync(setup));
        Assert.True(await second.EnsureIndexesAsync(setup));
        var owner = await SeedAsync(scope, "rpt-race-owner@uttt.edu.mx", setup);
        var rescuer = await SeedAsync(scope, "rpt-race-rescuer@uttt.edu.mx", setup);
        var orders = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var reports = scope.Database.GetCollection<BsonDocument>(MongoReportStore.CollectionName);
        var id = await Order(OrderStatus.Accepted);
        first.BeforeInsert = second.BeforeInsert = MeetAsync;
        var responses = await Task.WhenAll(
            SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(id), payload: Valid),
            SendClientAsync(peer, owner.Token, HttpMethod.Post, CreatePath(id), Valid));
        using var created = Assert.Single(responses, response => (int)response.StatusCode == 201);
        using var replay = Assert.Single(responses, response => (int)response.StatusCode == 200);
        Assert.Equal(await created.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(1, await reports.CountDocumentsAsync(Relation(id)));
        first.BeforeInsert = second.BeforeInsert = null;

        // Fallo inyectado en el puerto tras insert real confirmado; no simula una caída de red real.
        id = await Order(OrderStatus.Accepted);
        first.LoseAck = true;
        using (var recovered = await Reply(scope.Client, owner.Token, HttpMethod.Post, CreatePath(id), 200, Valid))
            Assert.Equal(id, recovered.RootElement.GetProperty("orderId").GetGuid());
        Assert.Equal(1, await reports.CountDocumentsAsync(Relation(id)));
        id = await Order(OrderStatus.Accepted);
        first.LoseAck = first.FailReadAfterAck = true;
        await Reject(id, 503, "temporarily_unavailable", Valid);
        using var retried = await Reply(peer, owner.Token, HttpMethod.Post, CreatePath(id), 200, Valid);
        Assert.Equal(1, await reports.CountDocumentsAsync(Relation(id)));

        // La primera lectura vio ausencia; otro escritor gana antes de devolver el conflicto.
        foreach (var (text, expected) in new (string?, int)[] { (Description, 200), ("otro", 409), (null, 409) })
        {
            id = await Order(OrderStatus.Completed);
            first.OnMissing = async (order, author, budget) => Assert.Equal(ReportStoreStatus.Confirmed,
                await second.InsertAsync(new(Guid.NewGuid(), order, author, rescuer.Id, Category, text, null, DateTime.UtcNow), budget));
            if (expected == 200)
            {
                using var result = await Reply(scope.Client, owner.Token, HttpMethod.Post, CreatePath(id), 200, Valid);
                Assert.Equal(id, result.RootElement.GetProperty("orderId").GetGuid());
            }
            else await Reject(id, 409, "report_already_exists", Valid);
        }
        id = await Order(OrderStatus.Completed);
        first.OnMissing = (_, _, _) => { first.FailNextRead = true; return Task.CompletedTask; };
        await Reject(id, 503, "temporarily_unavailable", Valid);
        await Reject(id, 409, "order_state_conflict", Valid);

        id = await Order(OrderStatus.Accepted);
        first.OnMissing = async (order, author, budget) => Assert.Equal(ReportStoreStatus.Confirmed,
            await second.InsertAsync(new(Guid.NewGuid(), order, author, rescuer.Id, Category, Description, null, DateTime.UtcNow), budget));
        await Reject(id, 409, "report_already_exists", Valid.Insert(1, $"\"mediaId\":\"{Guid.NewGuid():D}\","));

        async Task<Guid> Order(OrderStatus status)
        {
            var order = await CreateOrderAsync(scope, owner.Token);
            await SetOrderAsync(orders, order, status, rescuer.Id);
            return order;
        }
        BsonDocument Relation(Guid order) => new() { { "orderId", Binary(order) }, { "authorId", Binary(owner.Id) } };
        async Task Reject(Guid order, int status, string code, string body)
        {
            using var response = await SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(order), payload: body);
            await scope.AssertProblemAsync(response, status, code);
        }
    }

    [Fact]
    public async Task Reports_evidence_uses_real_reservations_and_mongo_but_only_local_object_storage()
    {
        var storage = new ObjectStorage();
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IOrderMediaStorage>(storage));
                services.Replace(ServiceDescriptor.Scoped<IReportEvidence>(sp => new ReportEvidenceService(sp.GetRequiredService<OrderMediaService>(),
                    storage, sp.GetRequiredService<IOptions<RateLimitingOptions>>().Value.PseudonymizationKeyBase64)));
            });
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope.Services, setup);
        var owner = await SeedAsync(scope, "rpt-photo-owner@uttt.edu.mx", setup);
        var rescuer = await SeedAsync(scope, "rpt-photo-rescuer@uttt.edu.mx", setup);
        var id = await CreateOrderAsync(scope, owner.Token);
        var orders = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var reports = scope.Database.GetCollection<BsonDocument>(MongoReportStore.CollectionName);
        await SetOrderAsync(orders, id, OrderStatus.Accepted, rescuer.Id);

        var media = Guid.NewGuid();
        var reservations = scope.Services.GetRequiredService<IMediaReservationStore>();
        var now = DateTime.UtcNow.AddSeconds(-1);
        var key = $"staging/orders/{owner.Id:D}/{media:D}.png";
        var payload = Valid.Insert(1, $"\"mediaId\":\"{media:D}\",");
        var foreignMedia = Guid.NewGuid();
        Assert.True(await reservations.ReserveAsync(new(foreignMedia, rescuer.Id, $"staging/orders/{rescuer.Id:D}/{foreignMedia:D}.png",
            "image/png", MediaStatus.Pending, now, now.AddMinutes(5)), setup));
        using (var denied = await SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(id),
            payload: Valid.Insert(1, $"\"mediaId\":\"{foreignMedia:D}\",")))
            await scope.AssertProblemAsync(denied, 404, "not_found");

        Assert.True(await reservations.ReserveAsync(new(media, owner.Id, key, "image/png", MediaStatus.Pending, now, now.AddMinutes(5)), setup));
        storage.Objects[key] = new("image/jpeg", 20, "synthetic-etag", null, null);
        using (var invalid = await SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(id), payload: payload))
            await scope.AssertProblemAsync(invalid, 409, "media_not_usable");
        Assert.Equal(0, await reports.CountDocumentsAsync(new BsonDocument()));
        storage.Objects[key] = storage.Objects[key] with { ContentType = "image/png" };

        using var created = await Reply(scope.Client, owner.Token, HttpMethod.Post, CreatePath(id), 201, payload);
        var report = created.RootElement.GetProperty("id").GetGuid();
        var url = created.RootElement.GetProperty("imageUrl").GetString();
        Assert.Equal(ObjectStorage.Url, url);
        Assert.False(created.RootElement.TryGetProperty("mediaId", out _));
        Assert.Equal(media, (await reports.Find(ById(report)).SingleAsync())["mediaId"].AsBsonBinaryData.ToGuid());
        Assert.Equal(1, storage.Copies);
        var signs = storage.Signs;
        using (var hidden = await SendAsync(scope, rescuer.Token, HttpMethod.Get, DetailPath(report)))
            await scope.AssertProblemAsync(hidden, 404, "not_found");
        using (var list = await Reply(scope.Client, owner.Token, HttpMethod.Get, History, 200))
            Assert.False(Assert.Single(list.RootElement.GetProperty("items").EnumerateArray()).TryGetProperty("imageUrl", out _));
        Assert.Equal(signs, storage.Signs);

        using (var denied = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, Guid.NewGuid(),
            Payload.Replace("\"mediaId\":null", $"\"mediaId\":\"{media:D}\"", StringComparison.Ordinal)))
            await scope.AssertProblemAsync(denied, 409, "media_not_usable");
        Assert.Equal(1, storage.Copies);

        storage.FailSigning = true;
        using (var replay = await Reply(scope.Client, owner.Token, HttpMethod.Post, CreatePath(id), 200, payload))
            Assert.Equal(JsonValueKind.Null, replay.RootElement.GetProperty("imageUrl").ValueKind);
        var final = $"orders/{media:D}";
        storage.Objects[final] = storage.Objects[final] with { Attachment = "mismatched-purpose" };
        signs = storage.Signs;
        using (var uncertain = await SendAsync(scope, owner.Token, HttpMethod.Get, DetailPath(report)))
            await scope.AssertProblemAsync(uncertain, 503, "temporarily_unavailable");
        Assert.Equal(signs, storage.Signs);
        Assert.DoesNotContain(scope.Logs.Messages, line => line.Contains(ObjectStorage.Url, StringComparison.Ordinal));

        // La promoción termina después de cerrar otro pedido: la relectura impide dar de alta el reporte.
        var closingOrder = await CreateOrderAsync(scope, owner.Token);
        await SetOrderAsync(orders, closingOrder, OrderStatus.AwaitingConfirmation, rescuer.Id);
        var closingMedia = Guid.NewGuid();
        var closingKey = $"staging/orders/{owner.Id:D}/{closingMedia:D}.png";
        Assert.True(await reservations.ReserveAsync(new(closingMedia, owner.Id, closingKey, "image/png", MediaStatus.Pending,
            now, now.AddMinutes(5)), setup));
        storage.Objects[closingKey] = new("image/png", 20, "synthetic-etag", null, null);
        storage.AfterCopy = () => SetOrderAsync(orders, closingOrder, OrderStatus.Completed, rescuer.Id);
        using (var afterClose = await SendAsync(scope, owner.Token, HttpMethod.Post, CreatePath(closingOrder),
            payload: Valid.Insert(1, $"\"mediaId\":\"{closingMedia:D}\",")))
            await scope.AssertProblemAsync(afterClose, 409, "order_state_conflict");
        Assert.Equal(1, await reports.CountDocumentsAsync(new BsonDocument()));
        Assert.True(storage.Objects.ContainsKey($"orders/{closingMedia:D}"));
        Assert.Equal(signs, storage.Signs);
    }

    private static void AddProbe(IServiceCollection services)
    {
        services.AddSingleton(sp => new StoreProbe(new MongoReportStore(sp.GetRequiredService<IMongoDatabase>(),
            sp.GetRequiredService<IOptions<MongoDbOptions>>().Value)));
        services.Replace(ServiceDescriptor.Singleton<IReportStore>(sp => sp.GetRequiredService<StoreProbe>()));
    }

    private static async Task<Guid> CreateOrderAsync(RegistrationTestScope scope, string token)
    {
        using var response = await SendAsync(scope, token, HttpMethod.Post, Root, Guid.NewGuid(), Payload);
        using var json = await JsonAsync(response, 201);
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task WarmAsync(IServiceProvider services, RequestBudget budget)
    {
        var redis = await services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(budget.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(budget.Token);
    }

    private static BsonBinaryData Binary(Guid id) => new(id, GuidRepresentation.Standard);
    private static BsonDocument ById(Guid id) => new("_id", Binary(id));
    private static Task SetOrderAsync(IMongoCollection<BsonDocument> orders, Guid id, OrderStatus status, Guid? rescuer) =>
        orders.UpdateOneAsync(ById(id), Builders<BsonDocument>.Update.Set("status", (int)status)
            .Set("rescuerId", rescuer is { } value ? (BsonValue)Binary(value) : BsonNull.Value));

    private static async Task<JsonDocument> Reply(HttpClient client, string token, HttpMethod method, string path, int status, string? body = null)
    {
        using var response = await SendClientAsync(client, token, method, path, body);
        return await JsonAsync(response, status);
    }

    private static async Task<HttpResponseMessage> SendClientAsync(HttpClient client, string token, HttpMethod method, string path, string? body)
    {
        using var request = new HttpRequestMessage(method, path) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    private sealed class StoreProbe(IReportStore inner) : IReportStore
    {
        public Func<RequestBudget, Task>? BeforeInsert;
        public Func<Guid, Guid, RequestBudget, Task>? OnMissing;
        public bool LoseAck, FailReadAfterAck, FailNextRead;
        public Task<bool> EnsureIndexesAsync(RequestBudget budget) => inner.EnsureIndexesAsync(budget);
        public async Task<ReportStoreStatus> InsertAsync(Report report, RequestBudget budget)
        {
            if (BeforeInsert is { } wait) await wait(budget);
            var result = await inner.InsertAsync(report, budget);
            if (result != ReportStoreStatus.Confirmed || !LoseAck) return result;
            LoseAck = false;
            FailNextRead = FailReadAfterAck;
            return ReportStoreStatus.Unavailable;
        }
        public async Task<ReportStoreResult<Report>> FindByRelationAsync(Guid orderId, Guid authorId, RequestBudget budget)
        {
            if (FailNextRead) { FailNextRead = false; return new(ReportStoreStatus.Unavailable); }
            var result = await inner.FindByRelationAsync(orderId, authorId, budget);
            if (result.Status == ReportStoreStatus.Missing && OnMissing is { } write)
            { OnMissing = null; await write(orderId, authorId, budget); }
            return result;
        }
        public Task<ReportStoreResult<Report>> FindByAuthorAsync(Guid id, Guid authorId, RequestBudget budget) =>
            inner.FindByAuthorAsync(id, authorId, budget);
        public Task<ReportStoreResult<IReadOnlyList<ReportSummary>>> ListAsync(Guid authorId, ReportPosition? after, int take, RequestBudget budget) =>
            inner.ListAsync(authorId, after, take, budget);
    }

    private sealed class ObjectStorage : IOrderMediaStorage
    {
        public const string Url = "https://media.invalid/private-read-canary";
        public readonly Dictionary<string, MediaObject> Objects = [];
        public int Copies, Signs;
        public bool FailSigning;
        public Func<Task>? AfterCopy;

        public Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token) =>
            Task.FromResult<(MediaLookup, MediaObject?)>(Objects.TryGetValue(key, out var value)
                ? (MediaLookup.Found, value) : (MediaLookup.Missing, null));

        public async Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
        {
            if (Objects.GetValueOrDefault(source) == verified && Objects.TryAdd(target, verified with { Attachment = attachment }))
            {
                Copies++;
                if (AfterCopy is { } after) await after().WaitAsync(token);
                return MediaCopyOutcome.Completed;
            }
            return MediaCopyOutcome.Rejected;
        }

        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token)
        {
            Signs++;
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(FailSigning ? null : keys.ToDictionary(key => key, _ => Url));
        }
    }
}
