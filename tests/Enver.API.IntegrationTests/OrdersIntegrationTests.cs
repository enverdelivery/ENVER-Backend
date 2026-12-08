using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Amazon;
using Amazon.BedrockRuntime;
using Amazon.BedrockRuntime.Model;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.ContentModeration;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.Aws;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using Xunit.Sdk;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class OrdersIntegrationTests(AuthenticationDependenciesFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    internal const string Root = "/api/v1/orders";
    internal const string Payload = """
        {"selectedCategory":"Comida","orderTitle":"Torta","specialInstructions":"Sin cebolla","tarifa":"30.01",
        "locationSearch":"No persistir","locationDetail":"Salón 302","selectedLat":20,"selectedLng":-99,
        "selectedAddressLabel":"Edificio B","selectedHabitualPlace":"Salón habitual","deliveryTime":"Ahora","mediaId":null}
        """;

    [Fact]
    public async Task Media_attachment_round_trips_through_real_mongo_and_unique_media_index()
    {
        var storage = new MongoMediaFixture();
        var providers = new ModerationProviderFake();
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: services =>
            {
                services.AddSingleton<IOrderMediaStorage>(storage);
                services.AddSingleton<IManagedMediaStorage>(storage);
                providers.Register(services);
                services.PostConfigure<MediaOptions>(o => { o.MaxReservationsPerWindow = 10; o.ReservationWindowMinutes = 10; });
            });
        using var setup = new RequestBudget(15000, default);
        var redis = await scope.Services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
        var owner = await SeedAsync(scope, "mongo-media-owner@uttt.edu.mx", setup);
        using var presigned = await SendAsync(scope, owner.Token, HttpMethod.Post, "/api/v1/media/presign", payload: """{"fileName":"foto.png","contentType":"image/png"}""");
        using var reservation = await JsonAsync(presigned, 201);
        var mediaId = reservation.RootElement.GetProperty("mediaId").GetGuid();
        var uploadUrl = reservation.RootElement.GetProperty("uploadUrl").GetString()!;
        using var upload = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = new ByteArrayContent(new byte[20]) };
        upload.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
        upload.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var uploaded = await scope.Client.SendAsync(upload);
        using var uploadResult = await JsonAsync(uploaded, 200);
        Assert.Equal(mediaId, uploadResult.RootElement.GetProperty("mediaId").GetGuid());
        var key = Guid.NewGuid();
        var payload = Payload.Replace("\"mediaId\":null", $"\"mediaId\":\"{mediaId:D}\"", StringComparison.Ordinal);
        using var created = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, key, payload);
        using var body = await JsonAsync(created, 201);
        var orderId = body.RootElement.GetProperty("id").GetGuid();
        var rows = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var persisted = await rows.Find(new BsonDocument("_id", new BsonBinaryData(orderId, GuidRepresentation.Standard))).SingleAsync();
        Assert.Equal(mediaId, persisted["mediaId"].AsBsonBinaryData.ToGuid());
        Assert.False(persisted.Contains("imageUrl"));
        using var replay = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, key, payload);
        using var repeated = await JsonAsync(replay, 200);
        Assert.Equal(orderId, repeated.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(1, storage.Promotions);
        Assert.Equal(new ModerationImage($"orders/{mediaId:D}", "fixture-object-version"), Assert.Single(providers.Images));
        Assert.Single(providers.Text);
        Assert.Equal("fixture-object-version", persisted["moderatedMediaVersion"].AsString);
        Assert.EndsWith("versionId=fixture-object-version", body.RootElement.GetProperty("imageUrl").GetString());

        using var disabled = scope.AddHost(configureServices: services =>
        {
            services.AddSingleton<IOrderMediaStorage>(storage);
            providers.Register(services, enabled: false);
        });
        using var detailRequest = new HttpRequestMessage(HttpMethod.Get, $"{Root}/{orderId:D}");
        detailRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
        using var detail = await disabled.SendAsync(detailRequest);
        using var read = await JsonAsync(detail, 200);
        Assert.Equal(orderId, read.RootElement.GetProperty("id").GetGuid());
        Assert.EndsWith("versionId=fixture-object-version", read.RootElement.GetProperty("imageUrl").GetString());
        Assert.Single(providers.Images);
        Assert.Single(providers.Text);

        // The database remains the final authority on uniqueness even if a caller bypasses promotion in a test.
        var store = scope.Services.GetRequiredService<IOrderStore>();
        var original = (await store.FindCreationAsync(owner.Id, key, setup)).Value!;
        var duplicate = original with { Order = original.Order with { Id = Guid.NewGuid() }, IdempotencyKey = Guid.NewGuid() };
        Assert.Equal(OrderStoreStatus.Duplicate, (await store.InsertAsync(duplicate, setup)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bedrock_timeout_or_cancellation_is_unavailable_without_publication(bool canceled)
    {
        using var aws = new InterruptedBedrock(canceled);
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false,
            probeRegistrationStore: false, configureServices: services => services.AddSingleton<ITextModerationProvider>(
                new BedrockGuardrailTextModerationProvider(aws, "fixture", "7")));
        using var setup = new RequestBudget(15000, default);
        var owner = await SeedAsync(scope, "bedrock-timeout@uttt.edu.mx", setup);
        var key = Guid.NewGuid();
        using var reply = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, key, Payload);
        await scope.AssertProblemAsync(reply, 503, "temporarily_unavailable");
        Assert.Equal(1, aws.Calls);
        var store = scope.Services.GetRequiredService<IOrderStore>();
        Assert.Equal(OrderStoreStatus.Missing, (await store.FindCreationAsync(owner.Id, key, setup)).Status);
    }

    private sealed class InterruptedBedrock(bool canceled) : AmazonBedrockRuntimeClient("fixture", "fixture", RegionEndpoint.USEast1)
    {
        internal int Calls;

        public override Task<ApplyGuardrailResponse> ApplyGuardrailAsync(ApplyGuardrailRequest request, CancellationToken token)
        {
            Calls++;
            return canceled ? Task.FromCanceled<ApplyGuardrailResponse>(new CancellationToken(true))
                : Task.FromException<ApplyGuardrailResponse>(new TimeoutException());
        }
    }

    private sealed class MongoMediaFixture : IManagedMediaStorage, IOrderMediaStorage
    {
        public string? UploadedKey;
        public int Promotions;
        private string? target;
        private MediaObject? copy;
        public Task<MediaCopyOutcome> PutAsync(string key, string mime, Stream content, long length, Guid attempt, CancellationToken token)
        { Assert.Equal(20, length); UploadedKey = key; return Task.FromResult(MediaCopyOutcome.Completed); }
        public Task<(MediaLookup, MediaObject?)> HeadAsync(string key, CancellationToken token) => Task.FromResult(key == UploadedKey
            ? (MediaLookup.Found, (MediaObject?)new MediaObject("image/png", 20, "etag", null, null)) : key == target
            ? (MediaLookup.Found, copy) : (MediaLookup.Missing, null));
        public Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string destination, MediaObject verified, string attachment, CancellationToken token)
        { Assert.Equal(UploadedKey, source); target = destination; copy = verified with { Attachment = attachment, VersionId = "fixture-object-version" }; Promotions++; return Task.FromResult(MediaCopyOutcome.Completed); }
        public Task<string?> SignVersionAsync(ModerationImage image, CancellationToken token) =>
            Task.FromResult<string?>($"https://media.invalid/{image.Key}?versionId={image.VersionId}");
        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<string, string>?>(keys.ToDictionary(k => k, k => $"https://media.invalid/{k}?signed=true"));
    }

    [Fact]
    public async Task Moderation_rejection_is_terminal_and_disabled_create_does_not_bypass_or_block_replay()
    {
        var providers = new ModerationProviderFake { TextOutcome = ProviderOutcome.Rejected };
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false,
            probeRegistrationStore: false, configureServices: services => providers.Register(services));
        using var setup = new RequestBudget(15000, default);
        var owner = await SeedAsync(scope, "moderation-owner@uttt.edu.mx", setup);
        var rejected = Guid.NewGuid();
        for (var i = 0; i < 2; i++)
        {
            using var reply = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, rejected, Payload);
            await scope.AssertProblemAsync(reply, 422, "content_rejected");
        }
        var input = Assert.Single(providers.Text);
        Assert.Equal(new ModerationText("Torta", "Sin cebolla", "Nombre Auth"), input);
        Assert.Empty(providers.Images);
        var store = scope.Services.GetRequiredService<IOrderStore>();
        Assert.Equal(OrderStoreStatus.Missing, (await store.FindCreationAsync(owner.Id, rejected, setup)).Status);
        using (var conflict = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, rejected, Payload.Replace("Torta", "Otro")))
            await scope.AssertProblemAsync(conflict, 409, "idempotency_conflict");

        providers.TextOutcome = ProviderOutcome.Approved;
        var approved = Guid.NewGuid();
        using var replyApproved = await SendAsync(scope, owner.Token, HttpMethod.Post, Root, approved, Payload);
        using var order = await JsonAsync(replyApproved, 201);
        var receipt = await scope.Services.GetRequiredService<IOrderModerationStore>().ReadAsync(owner.Id, approved, setup);
        Assert.Equal(ContentModerationStatus.Approved, receipt.Value?.Status);

        using var disabled = scope.AddHost(configureServices: services => providers.Register(services, enabled: false));
        async Task<HttpResponseMessage> DisabledPost(Guid key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Root) { Content = new StringContent(Payload, Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
            request.Headers.Add("Idempotency-Key", key.ToString("D"));
            return await disabled.SendAsync(request);
        }
        using (var paused = await DisabledPost(Guid.NewGuid())) await scope.AssertProblemAsync(paused, 503, "temporarily_unavailable");
        using (var denied = await DisabledPost(rejected)) await scope.AssertProblemAsync(denied, 422, "content_rejected");
        using var replay = await DisabledPost(approved);
        using var repeated = await JsonAsync(replay, 200);
        Assert.Equal(order.RootElement.GetProperty("id").GetGuid(), repeated.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(2, providers.Text.Count);
    }

    [Fact]
    public Task Http_contract_persists_orders_and_enforces_visibility_idempotency_and_cancellation() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false);
        using var setup = new RequestBudget(15000, default);
        // Mismo precalentamiento que la fixture del pipeline; no prepara cuotas ni reintenta requests.
        var redis = await scope.Services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
        var first = await SeedAsync(scope, "order-first@uttt.edu.mx", setup);
        var second = await SeedAsync(scope, "order-second@uttt.edu.mx", setup);
        var profiles = scope.Services.GetRequiredService<IUserProfileStore>();
        Assert.Equal(ProfileStoreStatus.Confirmed, (await profiles.UpdateAsync(first.Id, new("Nombre público", false, null), setup)).Status);
        var key = Guid.NewGuid();

        using (var invalid = await SendAsync(scope, first.Token, HttpMethod.Post, Root, key, Payload.Insert(1, "\"ownerId\":\"other\",")))
            await scope.AssertProblemAsync(invalid, 400, "validation_failed");
        using (var missing = await SendAsync(scope, first.Token, HttpMethod.Post, Root, Guid.NewGuid(),
            Payload.Replace("\"mediaId\":null", $"\"mediaId\":\"{Guid.NewGuid():D}\"", StringComparison.Ordinal)))
            await scope.AssertProblemAsync(missing, 404, "not_found");

        using var created = await SendAsync(scope, first.Token, HttpMethod.Post, Root, key, Payload);
        using var creation = await JsonAsync(created, 201);
        var id = creation.RootElement.GetProperty("id").GetGuid();
        var path = $"{Root}/{id:D}";
        Assert.Equal(path, created.Headers.Location?.OriginalString);
        Assert.Equal("Publicado", creation.RootElement.GetProperty("status").GetString());
        Assert.Equal("30.01", creation.RootElement.GetProperty("cost").GetString());
        Assert.Equal("Nombre público", creation.RootElement.GetProperty("requesterName").GetString());
        Assert.Equal("Salón 302", creation.RootElement.GetProperty("location").GetProperty("detail").GetString());
        Assert.False(creation.RootElement.GetProperty("is100PercentYours").GetBoolean());
        Assert.Equal(JsonValueKind.Null, creation.RootElement.GetProperty("imageUrl").ValueKind);
        foreach (var keyName in new[] { "ownerId", "rescuerId", "email", "fingerprint", "idempotencyKey", "currency", "locationSearch" })
            Assert.False(creation.RootElement.TryGetProperty(keyName, out _));

        using (var replay = await SendAsync(scope, first.Token, HttpMethod.Post, Root, key, Payload.Replace(",\"mediaId\":null", "", StringComparison.Ordinal)))
        using (var json = await JsonAsync(replay, 200)) Assert.Equal(id, json.RootElement.GetProperty("id").GetGuid());
        using (var conflict = await SendAsync(scope, first.Token, HttpMethod.Post, Root, key, Payload.Replace("30.01", "31", StringComparison.Ordinal)))
            await scope.AssertProblemAsync(conflict, 409, "idempotency_conflict");

        using var other = await SendAsync(scope, second.Token, HttpMethod.Post, Root, key, Payload);
        using var otherCreation = await JsonAsync(other, 201);
        var otherId = otherCreation.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(id, otherId);
        var collection = scope.Database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
        var rows = await collection.Find(FilterDefinition<BsonDocument>.Empty).ToListAsync();
        Assert.Equal(2, rows.Count);
        var primary = rows.Single(x => x["_id"].AsBsonBinaryData.ToGuid() == id);
        Assert.Equal(first.Id, primary["ownerId"].AsBsonBinaryData.ToGuid());
        Assert.Equal(BsonType.Decimal128, primary["amount"].BsonType);
        Assert.Equal(Decimal128.Parse("30.01"), primary["amount"].AsDecimal128);
        Assert.Equal("MXN", primary["currency"].AsString);
        Assert.Equal((int)OrderStatus.Published, primary["status"].AsInt32);
        Assert.True(primary["mediaId"].IsBsonNull);
        Assert.False(primary.Contains("locationSearch"));
        using (var indexCursor = await collection.Indexes.ListAsync())
        {
            var indexes = (await indexCursor.ToListAsync()).ToDictionary(x => x["name"].AsString);
            foreach (var paging in new[] { ("feed_page", "status"), ("owner_page", "ownerId"), ("rescuer_page", "rescuerId") })
                Assert.Equal(new BsonDocument { { paging.Item2, 1 }, { "createdAt", -1 }, { "_id", -1 } }, indexes[paging.Item1]["key"]);
            Assert.True(indexes["owner_create_key"]["unique"].AsBoolean);
            Assert.Equal(new BsonDocument { { "ownerId", 1 }, { "idempotencyKey", 1 } }, indexes["owner_create_key"]["key"]);
            Assert.True(indexes["media_attachment"]["unique"].AsBoolean);
            Assert.True(indexes["media_attachment"].Contains("partialFilterExpression"));
        }

        // Fijar empate de reloj en la fixture; la ruta se ordena por UUID binario descendente.
        await collection.UpdateManyAsync(FilterDefinition<BsonDocument>.Empty, Builders<BsonDocument>.Update.Set("createdAt", primary["createdAt"]));
        using (var feed = await SendAsync(scope, first.Token, HttpMethod.Get, Root + "?limit=1"))
        using (var page = await JsonAsync(feed, 200))
        {
            var expected = new[] { id, otherId }.OrderByDescending(x => x.ToString("D"), StringComparer.Ordinal).ToArray();
            var item = Assert.Single(page.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(expected[0], item.GetProperty("id").GetGuid());
            Assert.False(item.TryGetProperty("location", out _));
            Assert.False(item.TryGetProperty("status", out _));
            var cursor = page.RootElement.GetProperty("nextCursor").GetString();
            using var continuation = await SendAsync(scope, first.Token, HttpMethod.Get, Root + "?limit=1&cursor=" + cursor);
            using var next = await JsonAsync(continuation, 200);
            Assert.Equal(expected[1], Assert.Single(next.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.Equal(JsonValueKind.Null, next.RootElement.GetProperty("nextCursor").ValueKind);
            using var foreignCursor = await SendAsync(scope, second.Token, HttpMethod.Get, Root + "?cursor=" + cursor);
            await scope.AssertProblemAsync(foreignCursor, 400, "validation_failed");
        }

        using (var reduced = await SendAsync(scope, second.Token, HttpMethod.Get, path))
        using (var json = await JsonAsync(reduced, 200))
            foreach (var field in new[] { "location", "specialInstructions", "mediaId" }) Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty(field).ValueKind);
        using (var mine = await SendAsync(scope, first.Token, HttpMethod.Get, Root + "/mine"))
        using (var json = await JsonAsync(mine, 200))
            Assert.Equal(id, Assert.Single(json.RootElement.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        using (var notMine = await SendAsync(scope, second.Token, HttpMethod.Get, Root + $"/mine?ownerId={first.Id:D}"))
            await scope.AssertProblemAsync(notMine, 400, "validation_failed");
        using (var denied = await SendAsync(scope, second.Token, HttpMethod.Post, path + "/cancel"))
            await scope.AssertProblemAsync(denied, 404, "not_found");

        using var cancelled = await SendAsync(scope, first.Token, HttpMethod.Post, path + "/cancel");
        using var cancellation = await JsonAsync(cancelled, 200);
        Assert.Equal("Cancelado", cancellation.RootElement.GetProperty("status").GetString());
        var stamp = cancellation.RootElement.GetProperty("updatedAt").GetDateTime();
        using (var repeat = await SendAsync(scope, first.Token, HttpMethod.Post, path + "/cancel"))
        using (var json = await JsonAsync(repeat, 200)) Assert.Equal(stamp, json.RootElement.GetProperty("updatedAt").GetDateTime());
        using (var replay = await SendAsync(scope, first.Token, HttpMethod.Post, Root, key, Payload))
        using (var json = await JsonAsync(replay, 200)) Assert.Equal("Cancelado", json.RootElement.GetProperty("status").GetString());
        using (var hidden = await SendAsync(scope, second.Token, HttpMethod.Get, path))
            await scope.AssertProblemAsync(hidden, 404, "not_found");

        // Simular estado compartido posterior en fixture, no implementar la transición 007.
        var otherFilter = Builders<BsonDocument>.Filter.Eq("_id", new BsonBinaryData(otherId, GuidRepresentation.Standard));
        await collection.UpdateOneAsync(otherFilter, Builders<BsonDocument>.Update.Set("status", (int)OrderStatus.Accepted)
            .Set("rescuerId", new BsonBinaryData(first.Id, GuidRepresentation.Standard)));
        using (var invalidState = await SendAsync(scope, second.Token, HttpMethod.Post, $"{Root}/{otherId:D}/cancel"))
            await scope.AssertProblemAsync(invalidState, 409, "order_state_conflict");
        using (var assigned = await SendAsync(scope, first.Token, HttpMethod.Get, $"{Root}/{otherId:D}"))
        using (var json = await JsonAsync(assigned, 200))
        {
            Assert.Equal("Aceptado", json.RootElement.GetProperty("status").GetString());
            Assert.Equal("Sin cebolla", json.RootElement.GetProperty("specialInstructions").GetString());
        }
        using (var feed = await SendAsync(scope, first.Token, HttpMethod.Get, Root))
        using (var json = await JsonAsync(feed, 200)) Assert.Empty(json.RootElement.GetProperty("items").EnumerateArray());
    });

    [Fact]
    public Task Cancellation_setup_stability_without_concurrent_writes() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        var iteration = 0;
        var phase = "Order store/index init";
        void Log(string message) => output.WriteLine($"Cancel setup {iteration}/10 {phase}: {message}");
        try
        {
            Log("START fixture scope and actors");
            await using var scope = new Mongo024IntegrationScope(fixture);
            using var firstActor = new Mongo026Actor(scope, text => Log($"actor A: {text}"), traceIndexInitialization: true);
            using var peer = new Mongo026Actor(scope, text => Log($"actor B: {text}"), traceIndexInitialization: true);
            await Mongo026Evidence.WarmAsync(firstActor.Client);
            await Mongo026Evidence.WarmAsync(peer.Client);
            IOrderStore[] stores = [new MongoOrderStore(firstActor.Database, scope.Options), new MongoOrderStore(peer.Database, scope.Options)];
            var orders = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
            Log("PASS fixture scope and actors; indexes remain lazy");

            for (iteration = 1; iteration <= 10; iteration++)
            {
                phase = "Account setup";
                Log("START");
                var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
                var owner = Guid.NewGuid();
                var account = new UserDocument(owner, "Fixture", $"{owner:N}@example.test", "fixture", UserStatus.Active, now, now);
                await scope.Users.InsertOneAsync(account);
                Assert.Equal(UserStatus.Active, (await scope.Users.Find(x => x.Id == owner).SingleAsync()).Status);
                Log("PASS");

                phase = "Order store/index init";
                Log(iteration == 1 ? "lazy on first insert of each actor" : "reuse initialized stores");
                phase = "Order creation";
                Log("START");
                var creations = stores.Select(_ => NewCancellationCreation(owner, now)).ToArray();
                using var budget = new RequestBudget(10000, default);
                for (var actor = 0; actor < stores.Length; actor++)
                {
                    var result = await stores[actor].InsertAsync(creations[actor], budget);
                    Log($"actor {actor + 1} insert: {result.Status}");
                    Assert.Equal(OrderStoreStatus.Confirmed, result.Status);
                }
                Log("PASS");

                phase = "State verification";
                Log("START");
                foreach (var creation in creations)
                {
                    var persisted = await stores[0].FindOwnedAsync(creation.Order.Id, owner, budget);
                    Assert.Equal(OrderStoreStatus.Confirmed, persisted.Status);
                    var order = Assert.IsType<Order>(persisted.Value);
                    Assert.Equal(OrderStatus.Published, order.Status);
                    Assert.Null(order.RescuerId);
                    Assert.Null(order.CancelledAt);
                }
                Log("PASS");

                phase = "Cleanup";
                Log("START");
                var orderIds = creations.Select(x => x.Order.Id).ToArray();
                Assert.Equal(2L, (await orders.DeleteManyAsync(Builders<OrderDocument>.Filter.In(x => x.Id, orderIds))).DeletedCount);
                Assert.Equal(1L, (await scope.Users.DeleteOneAsync(x => x.Id == owner)).DeletedCount);
                Log("PASS");
                Log("ITERATION PASS");
            }
            iteration = 0;
            phase = "Cleanup private scope";
        }
        catch (Exception ex)
        {
            // Raw driver messages can contain connection or document data.
            var message = ex is Xunit.Sdk.XunitException ? ex.Message : "driver/fixture message withheld";
            Log($"FAIL {ex.GetType().Name}: {message}");
            throw;
        }
    });

    [Fact]
    public Task Concurrent_cancellation_has_exactly_one_confirmed_mutation() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        var iteration = 0;
        var phase = "fixture setup";
        using var release = new ManualResetEventSlim();
        var armed = 0;
        var arrivals = 0;
        var timedOut = 0;
        void Log(string message) => output.WriteLine($"Cancel race {iteration}/5 {phase}: {message}");
        Action<MongoDB.Driver.Core.Events.CommandStartedEvent> Observe(string actor)
        {
            var entered = 0;
            return command =>
            {
                if (Volatile.Read(ref armed) == 0 || !command.Command.Contains("autocommit")) return;
                Log($"actor {actor} transaction command={command.CommandName}");
                if (command.CommandName != "update" ||
                    command.Command.GetValue("update", "") != scope.Options.UsersCollectionName ||
                    Interlocked.Exchange(ref entered, iteration) == iteration) return;
                Log($"actor {actor} at account write barrier");
                if (Interlocked.Increment(ref arrivals) == 2) release.Set();
                if (!release.Wait(TimeSpan.FromSeconds(2))) Interlocked.Exchange(ref timedOut, 1);
            };
        }
        using var firstActor = new Mongo026Actor(scope, text => Log($"actor A: {text}"), observeCommand: Observe("A"));
        using var peer = new Mongo026Actor(scope, text => Log($"actor B: {text}"), observeCommand: Observe("B"));
        await Mongo026Evidence.WarmAsync(firstActor.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        IOrderStore a = new MongoOrderStore(firstActor.Database, scope.Options), b = new MongoOrderStore(peer.Database, scope.Options);
        var orders = scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName);
        for (iteration = 1; iteration <= 5; iteration++)
        {
            phase = "setup";
            Log("START");
            var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
            var creation = NewCancellationCreation(Guid.NewGuid(), now);
            var order = creation.Order;
            await scope.Users.InsertOneAsync(new UserDocument(order.OwnerId, "Fixture", $"{order.OwnerId:N}@example.test", "fixture",
                UserStatus.Active, now, now));
            using var setup = new RequestBudget(10000, default);
            foreach (var store in new[] { a, b })
            {
                var prepared = await store.InsertAsync(creation with
                    { Order = order with { Id = Guid.NewGuid() }, IdempotencyKey = Guid.NewGuid() }, setup);
                Log($"sequential insert={prepared.Status}");
                Assert.Equal(OrderStoreStatus.Confirmed, prepared.Status);
            }
            var created = await a.InsertAsync(creation, setup);
            Log($"target insert={created.Status}");
            Assert.Equal(OrderStoreStatus.Confirmed, created.Status);
            var initial = await orders.Find(x => x.Id == order.Id).SingleAsync();
            Assert.Equal(OrderStatus.Published, initial.Status);
            Assert.Null(initial.CancelledAt);
            Assert.Null(initial.RescuerId);
            Assert.Null(initial.Delivery);
            Log("PASS");

            phase = "race";
            arrivals = timedOut = 0;
            release.Reset();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<OrderStoreResult<Order>> Cancel(IOrderStore store, int offset)
            {
                await start.Task;
                using var budget = new RequestBudget(10000, default);
                return await store.CancelPublishedAsync(order.Id, order.OwnerId, now.AddMilliseconds(offset), budget);
            }
            var cancelA = Cancel(a, 1);
            var cancelB = Cancel(b, 2);
            Volatile.Write(ref armed, 1);
            start.SetResult();
            OrderStoreResult<Order>[] results;
            try { results = await Task.WhenAll(cancelA, cancelB); }
            finally { Volatile.Write(ref armed, 0); }
            var count = results.Count(x => x.Status == OrderStoreStatus.Confirmed);
            Log($"A={results[0].Status} B={results[1].Status} confirmed={count} barrier={arrivals}/2 timeout={timedOut}");
            phase = "final state";
            var final = await orders.Find(x => x.Id == order.Id).SingleAsync();
            Log($"status={final.Status} assigned={final.RescuerId is not null} delivery={final.Delivery is not null} cancelledAt={final.CancelledAt:O} updatedAt={final.UpdatedAt:O}");
            Assert.True(arrivals == 2 && timedOut == 0, "Both transactions must reach the account write barrier before release.");
            Assert.Equal(1, count);
            Assert.Equal(OrderStatus.Cancelled, final.Status);
            Assert.Null(final.RescuerId);
            Assert.Null(final.Delivery);
            var expectedTime = now.AddMilliseconds(results[0].Status == OrderStoreStatus.Confirmed ? 1 : 2);
            Assert.Equal(expectedTime, final.CancelledAt);
            Assert.Equal(expectedTime, final.UpdatedAt);
            Assert.Equal(creation.IdempotencyKey, final.IdempotencyKey);
            Assert.Equal(creation.Fingerprint, final.Fingerprint);
            Assert.Single(results, x => x.Status == OrderStoreStatus.Missing);
            var changed = Assert.Single(results, x => x.Status == OrderStoreStatus.Confirmed).Value;
            Assert.Equal(final.ToOrder(), changed);
            Log("ITERATION PASS");
        }
    });

    [Fact]
    public Task Concurrent_creation_and_lost_ack_preserve_idempotency() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var firstActor = new Mongo026Actor(scope, output.WriteLine);
        using var peer = new Mongo026Actor(scope, output.WriteLine);
        await Mongo026Evidence.WarmAsync(firstActor.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        IOrderStore a = new MongoOrderStore(firstActor.Database, scope.Options), b = new MongoOrderStore(peer.Database, scope.Options);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
        var creation = NewCancellationCreation(Guid.NewGuid(), now);
        var order = creation.Order;
        await scope.Users.InsertOneAsync(new UserDocument(order.OwnerId, "Fixture", $"{order.OwnerId:N}@example.test", "fixture",
            Enver.API.Features.Authentication.Core.UserStatus.Active, now, now));
        using var first = new RequestBudget(10000, default);
        using var second = new RequestBudget(10000, default);
        // Ejecutar el DDL inicial antes de medir la carrera de escrituras de negocio.
        foreach (var store in new[] { a, b })
        {
            var prepared = await store.InsertAsync(creation with
                { Order = order with { Id = Guid.NewGuid() }, IdempotencyKey = Guid.NewGuid() }, first);
            output.WriteLine($"Cancellation setup insert: {prepared.Status}");
            Assert.Equal(OrderStoreStatus.Confirmed, prepared.Status);
        }
        var inserts = await Task.WhenAll(a.InsertAsync(creation, first), b.InsertAsync(creation with { Order = order with { Id = Guid.NewGuid() } }, second));
        output.WriteLine($"Concurrent inserts: {inserts[0].Status}/{inserts[1].Status}");
        Assert.Single(inserts, x => x.Status == OrderStoreStatus.Confirmed);
        Assert.Single(inserts, x => x.Status == OrderStoreStatus.Duplicate);

        // Simular ACK perdido al llamar al servicio: Mongo sí confirmó el primer insert.
        var uncertain = new LoseFirstInsertAck(new MongoOrderModerationStore(scope.Database, scope.Options,
            new MongoOrderStore(scope.Database, scope.Options)));
        var providers = new ModerationProviderFake();
        var account = Mongo024IntegrationScope.User();
        await scope.Users.InsertOneAsync(UserDocument.FromUser(account));
        var service = new OrderService(scope.Store, new MongoUserProfileStore(scope.Database, scope.Options), a, TimeProvider.System,
            new OrderModeration(new(true, "fixture"), uncertain, providers, providers,
                new OrderMediaService(new MongoMediaReservationStore(scope.Database, scope.Options), new MongoMediaFixture(), TimeProvider.System),
                TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<OrderModeration>.Instance));
        var key = Guid.NewGuid();
        using var retryBudget = new RequestBudget(10000, default);
        Assert.Equal(OrderOutcome.Ok, (await service.CreateAsync(account, key, order.Draft, retryBudget)).Outcome);
        Assert.Equal(OrderOutcome.Ok, (await service.CreateAsync(account, key, order.Draft, retryBudget)).Outcome);
        Assert.Equal(1, uncertain.InsertAttempts);
        Assert.Single(providers.Text);
    });

    private static OrderCreation NewCancellationCreation(Guid owner, DateTime now) => new(
        new Order(Guid.NewGuid(), owner, null, "Público",
            new(OrderCategory.Food, "Torta", null, 30, new("Salón", null, null, null, null), DeliveryPreference.Now, null),
            Order.V1Currency, OrderStatus.Published, now, now, null), Guid.NewGuid(), "fixture");

    [Fact]
    public Task Expired_moderation_lease_cannot_publish_and_reclaimed_lease_commits_both_records() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        var owner = Mongo024IntegrationScope.User();
        await scope.Users.InsertOneAsync(UserDocument.FromUser(owner));
        var orders = new MongoOrderStore(scope.Database, scope.Options);
        var receipts = new MongoOrderModerationStore(scope.Database, scope.Options, orders);
        using var budget = new RequestBudget(15000, default);
        var now = DateTime.UtcNow;
        var creation = NewCancellationCreation(owner.Id, now);
        var old = (await receipts.ClaimAsync(owner.Id, creation.IdempotencyKey, creation.Fingerprint, "v1", now.AddSeconds(-20), budget)).Value!;
        var approval = new ModerationDecision(ProviderOutcome.Approved, "fixture");
        Assert.Equal(OrderStoreStatus.Missing, (await receipts.PublishAsync(creation, old, approval, null, null, now, budget)).Status);
        Assert.Equal(OrderStoreStatus.Missing, (await orders.FindCreationAsync(owner.Id, creation.IdempotencyKey, budget)).Status);
        var claim = (await receipts.ClaimAsync(owner.Id, creation.IdempotencyKey, creation.Fingerprint, "v2", now, budget)).Value!;
        Assert.NotEqual(old.LeaseId, claim.LeaseId);
        Assert.Equal(OrderStoreStatus.Missing, (await receipts.PublishAsync(creation, old, approval, null, null, now, budget)).Status);
        Assert.Equal(OrderStoreStatus.Confirmed, (await receipts.PublishAsync(creation, claim, approval, null, null, now, budget)).Status);
        Assert.Equal(ContentModerationStatus.Approved, (await receipts.ReadAsync(owner.Id, creation.IdempotencyKey, budget)).Value?.Status);
        Assert.Equal(creation.Order.Id, (await orders.FindCreationAsync(owner.Id, creation.IdempotencyKey, budget)).Value?.Order.Id);
    });

    private sealed class LoseFirstInsertAck(IOrderModerationStore store) : IOrderModerationStore
    {
        public int InsertAttempts { get; private set; }
        public async Task<OrderStoreResult<Order>> PublishAsync(OrderCreation creation, ModerationReceipt claim,
            ModerationDecision text, ModerationDecision? image, string? version, DateTime now, RequestBudget budget)
        {
            InsertAttempts++;
            Assert.Equal(OrderStoreStatus.Confirmed, (await store.PublishAsync(creation, claim, text, image, version, now, budget)).Status);
            return new(OrderStoreStatus.Unavailable);
        }
        public Task<OrderStoreResult<ModerationReceipt>> ReadAsync(Guid owner, Guid key, RequestBudget budget) => store.ReadAsync(owner, key, budget);
        public Task<OrderStoreResult<ModerationReceipt>> ClaimAsync(Guid owner, Guid key, string fingerprint,
            string policy, DateTime now, RequestBudget budget) => store.ClaimAsync(owner, key, fingerprint, policy, now, budget);
        public Task<bool> RejectAsync(OrderCreation creation, ModerationReceipt claim, ModerationDecision text,
            ModerationDecision? image, string? version, DateTime now, RequestBudget budget) => throw new NotSupportedException();
    }

    internal static async Task<(Guid Id, string Token)> SeedAsync(RegistrationTestScope scope, string email, RequestBudget budget)
    {
        var user = User.Create("Nombre Auth", email, "synthetic-not-for-login", DateTime.UtcNow);
        Assert.Equal(UserInsertStatus.Confirmed, (await scope.Services.GetRequiredService<IUserStore>().InsertAsync(user, budget)).Status);
        var token = scope.Services.GetRequiredService<IAccessTokenIssuer>().Issue(user.Id);
        Assert.Equal(AccessTokenIssueStatus.Issued, token.Status);
        return (user.Id, token.AccessToken!);
    }

    internal static async Task<HttpResponseMessage> SendAsync(RegistrationTestScope scope, string token, HttpMethod method,
        string path, Guid? key = null, string? payload = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (key is { } id) request.Headers.Add("Idempotency-Key", id.ToString("D"));
        if (payload is not null) request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        return await scope.Client.SendAsync(request);
    }

    internal static async Task<JsonDocument> JsonAsync(HttpResponseMessage response, int status)
    {
        if (status != 503 && (int)response.StatusCode == 503)
            await MongoDiagnosticCapture.UnexpectedAsync(status == 201 && response.RequestMessage is { Method: var m, RequestUri.AbsolutePath: Root } && m == HttpMethod.Post
                ? "CREATE_ORDER" : "HTTP_JSON");
        if (status == 201 && (int)response.StatusCode != status &&
            response.RequestMessage is { Method: var method, RequestUri.AbsolutePath: Root } && method == HttpMethod.Post)
            throw await CreateOrderStatusMismatch.CaptureAsync(response, status);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    // Only canonical, sanitized API errors are recorded verbatim. Unexpected bodies
    // can contain credentials or documents and must not leak into shared TRX artifacts.
    internal sealed class CreateOrderStatusMismatch(string diagnostic) : XunitException(diagnostic)
    {
        internal static async Task<CreateOrderStatusMismatch> CaptureAsync(HttpResponseMessage response, int expected)
        {
            var actual = (int)response.StatusCode;
            var contentType = response.Content.Headers.ContentType;
            var code = "(not recorded)";
            var detail = code;
            var traceId = code;
            var raw = "(withheld: response did not match the sanitized error contract)";
            try
            {
                var body = await response.Content.ReadAsStringAsync();
                if (body.Length == 0) raw = "(empty)";
                else if (contentType?.MediaType == "application/problem+json" && body.Length <= 4096 && actual is 400 or 401 or 409 or 413 or 415 or 429 or 500 or 503)
                {
                    using var json = JsonDocument.Parse(body);
                    var root = json.RootElement;
                    var problem = ApiProblemDetails.Create(new Microsoft.AspNetCore.Http.DefaultHttpContext(), actual);
                    if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 6 &&
                        root.TryGetProperty("status", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var found) && found == actual &&
                        Text(root, "type") == problem.Type && Text(root, "title") == problem.Title && Text(root, "detail") == problem.Detail &&
                        Text(root, "code") == (string)problem.Extensions["code"]! && Text(root, "traceId") is { } trace &&
                        RequestContextMiddleware.IsAllowedTraceId(trace))
                    {
                        code = Text(root, "code")!;
                        detail = problem.Detail!;
                        traceId = trace;
                        raw = body;
                    }
                }
            }
            catch (Exception error) when (error is JsonException or IOException or HttpRequestException or OperationCanceledException)
            {
                raw = $"(unavailable: {error.GetType().Name})";
            }
            return new($"POST {Root}: expected HTTP {expected}; actual HTTP {actual}; Content-Type={contentType?.ToString() ?? "(none)"}; code={code}; detail={detail}; traceId={traceId}; raw body={raw}");
        }

        private static string? Text(JsonElement root, string key) =>
            root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
