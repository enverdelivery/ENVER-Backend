using System.Text;
using System.Text.Json;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.ContentModeration;
using Enver.Testing;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    [Fact]
    public async Task Order_media_is_verified_promoted_once_and_projected_only_after_order_visibility()
    {
        var owner = Account("owner"); var rescuer = Account("rescuer"); var stranger = Account("stranger");
        var data = new MediaOrderFixture(owner, rescuer, stranger);
        using var host = new Harness(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(OrdersController).Assembly);
            services.AddSingleton<IUserStore>(data);
            services.AddSingleton<IUserProfileStore>(new ProfileFixture());
            services.AddSingleton<IRescuerEligibility>(new ProfileFixture { Eligibility = new(true, null) });
            services.AddSingleton<IMediaReservationStore>(data);
            services.AddSingleton<IOrderMediaReservations>(data);
            services.AddSingleton<IMediaUploadSigner>(data);
            services.AddSingleton<IOrderMediaStorage>(data);
            services.AddSingleton<IOrderStore>(data);
            services.AddSingleton<IOrderModerationStore>(data);
            new ModerationProviderFake().Register(services);
            services.AddScoped<OrderModeration>();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(new OrderCursor(Convert.ToBase64String(new byte[32])));
            services.AddSingleton(Options.Create(new MediaOptions { MaxReservationsPerWindow = 10, ReservationWindowMinutes = 10 }));
            services.AddScoped<MediaPresignService>();
            services.AddScoped<OrderMediaService>();
            services.AddScoped<OrderService>();
            services.AddScoped<OrderDeliveryService>();
        });
        const string root = "/api/v1/orders";
        var key = Guid.NewGuid();
        var mediaId = await Presign();
        var staging = data.Reservations[mediaId].ObjectKey;
        var valid = new MediaObject("image/png", 20, "etag", null, null);
        await Reject(owner, Guid.NewGuid(), Guid.NewGuid(), 404, "not_found");
        await Reject(stranger, mediaId, key, 404, "not_found");
        Assert.Equal(0, data.Heads);
        await Reject(owner, mediaId, key, 409, "media_not_usable");
        foreach (var bad in new[] { valid with { ContentType = "image/jpeg" }, valid with { Size = 0 }, valid with { Size = 5_242_881 } })
        {
            data.Objects[staging] = bad;
            await Reject(owner, mediaId, key, 409, "media_not_usable");
        }
        using (var malformed = await Send(owner, HttpMethod.Post, root, Body(mediaId).Insert(1, "\"objectKey\":\"client/override\","), key))
            Assert.Equal(400, (int)malformed.StatusCode);
        var reservation = data.Reservations[mediaId];
        data.Reservations[mediaId] = reservation with { ObjectKey = "staging/orders/wrong.png" };
        var headsBeforeCorruptReservation = data.Heads;
        await Reject(owner, mediaId, key, 409, "media_not_usable");
        Assert.Equal(headsBeforeCorruptReservation, data.Heads);
        data.Reservations[mediaId] = reservation with { CreatedAt = reservation.CreatedAt.AddMinutes(-10), UploadExpiresAt = reservation.UploadExpiresAt.AddMinutes(-10) };
        data.Objects[staging] = valid;
        await Reject(owner, mediaId, key, 409, "media_not_usable");
        data.Reservations[mediaId] = reservation;
        Assert.Equal(0, data.Copies);
        Assert.Empty(data.Orders);

        data.Objects[staging] = valid;
        var copyCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var copyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        data.OnCopy = async token =>
        {
            copyStarted.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { copyCanceled.TrySetResult(); }
        };
        using (var client = host.Server.CreateClient())
        using (var disconnect = new CancellationTokenSource())
        using (var request = new HttpRequestMessage(HttpMethod.Post, root)
        {
            Content = new StringContent(Body(mediaId), Encoding.UTF8, "application/json")
        })
        {
            request.Headers.Add("Authorization", "Bearer " + host.Issuer.Issue(owner.Id).AccessToken!);
            request.Headers.Add("Idempotency-Key", key.ToString("D"));
            var pending = client.SendAsync(request, disconnect.Token);
            try
            {
                await copyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await disconnect.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { using var response = await pending; });
                await copyCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { await disconnect.CancelAsync(); }
        }
        Assert.Empty(data.Orders);
        Assert.Equal(0, data.FinishedCopies);

        data.OnCopy = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        await Reject(owner, mediaId, key, 503, "temporarily_unavailable");
        Assert.Empty(data.Orders);
        Assert.Equal(0, data.FinishedCopies);
        data.OnCopy = null;
        data.DropCopy = true;
        await Reject(owner, mediaId, key, 503, "temporarily_unavailable");
        Assert.Empty(data.Orders);
        data.FailInsert = true;
        await Reject(owner, mediaId, key, 503, "temporarily_unavailable");
        Assert.Equal(1, data.Copies);
        Assert.Empty(data.Orders);
        data.Objects.Remove(staging); // Lifecycle may have removed staging before the retry.
        data.Reservations[mediaId] = reservation with { CreatedAt = reservation.CreatedAt.AddMinutes(-10), UploadExpiresAt = reservation.UploadExpiresAt.AddMinutes(-10) };
        await Reject(owner, mediaId, Guid.NewGuid(), 409, "media_not_usable");
        data.LoseInsertReply = true;
        using var created = await Reply(await Send(owner, HttpMethod.Post, root, Body(mediaId), key), 200);
        var id = created.RootElement.GetProperty("id").GetGuid();
        var path = $"{root}/{id:D}";
        Assert.Equal(mediaId, created.RootElement.GetProperty("mediaId").GetGuid());
        Assert.Equal(mediaId, Assert.Single(data.Orders.Values).Order.Draft.MediaId);
        AssertImage(created.RootElement);
        var heads = data.Heads;
        using (var replay = await Reply(await Send(owner, HttpMethod.Post, root, Body(mediaId), key), 200))
            Assert.Equal(id, replay.RootElement.GetProperty("id").GetGuid());
        await Reject(owner, Guid.NewGuid(), key, 409, "idempotency_conflict");
        Assert.Equal(heads, data.Heads);
        Assert.Equal(1, data.Copies);

        using (var feed = await Reply(await Send(stranger, HttpMethod.Get, root), 200)) AssertImage(Assert.Single(feed.RootElement.GetProperty("items").EnumerateArray()));
        using (var mine = await Reply(await Send(owner, HttpMethod.Get, root + "/mine"), 200)) AssertImage(Assert.Single(mine.RootElement.GetProperty("items").EnumerateArray()));
        using (var detail = await Reply(await Send(stranger, HttpMethod.Get, path), 200))
        {
            AssertImage(detail.RootElement);
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("mediaId").ValueKind);
        }
        data.FailReadSigning = true;
        using (var replay = await Reply(await Send(owner, HttpMethod.Post, root, Body(mediaId), key), 200))
        {
            Assert.Equal(id, replay.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(mediaId, replay.RootElement.GetProperty("mediaId").GetGuid());
            Assert.Equal(JsonValueKind.Null, replay.RootElement.GetProperty("imageUrl").ValueKind);
        }
        using (var feed = await Reply(await Send(stranger, HttpMethod.Get, root), 200))
            Assert.Equal(JsonValueKind.Null, Assert.Single(feed.RootElement.GetProperty("items").EnumerateArray()).GetProperty("imageUrl").ValueKind);
        using (var detail = await Reply(await Send(owner, HttpMethod.Get, path), 200))
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("imageUrl").ValueKind);
        using (var accepted = await Reply(await Send(rescuer, HttpMethod.Post, path + "/accept"), 200))
        {
            Assert.Equal("Aceptado", accepted.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, accepted.RootElement.GetProperty("imageUrl").ValueKind);
        }
        Assert.Equal(heads, data.Heads);
        Assert.Equal(1, data.Copies);
        data.FailReadSigning = false;
        using (var assigned = await Reply(await Send(rescuer, HttpMethod.Get, root + "/assigned-to-me"), 200)) AssertImage(Assert.Single(assigned.RootElement.GetProperty("items").EnumerateArray()));
        var signs = data.Signs;
        using (var hidden = await Send(stranger, HttpMethod.Get, path)) Assert.Equal(404, (int)hidden.StatusCode);
        Assert.Equal(signs, data.Signs);

        data.ReadBlocked = owner.Id;
        using (var detail = await Reply(await Send(rescuer, HttpMethod.Get, path), 200))
        {
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("imageUrl").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("mediaId").ValueKind);
        }
        using (var assigned = await Reply(await Send(rescuer, HttpMethod.Get, root + "/assigned-to-me"), 200))
            Assert.Equal(JsonValueKind.Null, Assert.Single(assigned.RootElement.GetProperty("items").EnumerateArray()).GetProperty("imageUrl").ValueKind);
        Assert.Equal(signs, data.Signs);
        data.ReadBlocked = null;
        data.OnReadSigning = () => data.ReadBlocked = rescuer.Id;
        using (var detail = await Reply(await Send(owner, HttpMethod.Get, path), 200))
        {
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("imageUrl").ValueKind);
            Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("mediaId").ValueKind);
        }
        Assert.Equal(signs + 1, data.Signs);
        data.OnReadSigning = null;
        data.ReadBlocked = null;

        var secondMedia = await Presign();
        data.Objects[data.Reservations[secondMedia].ObjectKey] = valid;
        data.MaskMissingFinalAsForbidden = true;
        using (var second = await Reply(await Send(owner, HttpMethod.Post, root, Body(secondMedia), Guid.NewGuid()), 201))
        {
            Assert.Equal(secondMedia, second.RootElement.GetProperty("mediaId").GetGuid());
            Assert.NotNull(second.RootElement.GetProperty("imageUrl").GetString());
        }
        signs = data.Signs;
        data.LoseInsertReply = true;
        var noPhotoKey = Guid.NewGuid();
        using (var uncertain = await Reply(await Send(owner, HttpMethod.Post, root, Body(null), noPhotoKey), 200))
            Assert.Equal(JsonValueKind.Null, uncertain.RootElement.GetProperty("imageUrl").ValueKind);
        using (var noPhoto = await Reply(await Send(owner, HttpMethod.Post, root, Body(null), noPhotoKey), 200))
            Assert.Equal(JsonValueKind.Null, noPhoto.RootElement.GetProperty("imageUrl").ValueKind);
        using (var noPhoto = await Reply(await Send(owner, HttpMethod.Post, root, Body(null), Guid.NewGuid()), 201))
            Assert.Equal(JsonValueKind.Null, noPhoto.RootElement.GetProperty("imageUrl").ValueKind);
        Assert.Equal(signs, data.Signs);

        static User Account(string name) => User.Create(name, name + "@uttt.edu.mx", Harness.SensitiveSentinel, DateTime.UtcNow);
        static string Body(Guid? id) => "{\"selectedCategory\":\"Comida\",\"orderTitle\":\"Torta\",\"tarifa\":\"30.00\",\"locationDetail\":\"Patio\",\"deliveryTime\":\"Ahora\",\"mediaId\":" + JsonSerializer.Serialize(id) + "}";
        Task<HttpResponseMessage> Send(User account, HttpMethod method, string path, string? body = null, Guid? idempotency = null) =>
            host.SendAsync(host.Issuer.Issue(account.Id).AccessToken!, path, method,
                body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
                r => { if (idempotency is { } value) r.Headers.Add("Idempotency-Key", value.ToString("D")); });
        async Task<Guid> Presign()
        {
            using var json = await Reply(await Send(owner, HttpMethod.Post, "/api/v1/media/presign", """{"fileName":"foto.png","contentType":"image/png"}"""), 201);
            return json.RootElement.GetProperty("mediaId").GetGuid();
        }
        async Task Reject(User who, Guid media, Guid requestKey, int status, string code)
        {
            using var json = await Reply(await Send(who, HttpMethod.Post, root, Body(media), requestKey), status);
            Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        }
        static async Task<JsonDocument> Reply(HttpResponseMessage response, int status)
        {
            using (response)
            {
                Assert.Equal(status, (int)response.StatusCode);
                Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
                return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            }
        }
        void AssertImage(JsonElement json) => Assert.StartsWith($"https://media.invalid/orders/{mediaId:D}?", json.GetProperty("imageUrl").GetString());
    }

    private sealed class MediaOrderFixture(params User[] accounts) : IUserStore, IMediaReservationStore, IOrderMediaReservations,
        IMediaUploadSigner, IOrderMediaStorage, IOrderStore, IOrderModerationStore
    {
        public readonly Dictionary<Guid, MediaReservation> Reservations = [];
        public readonly Dictionary<string, MediaObject> Objects = [];
        public readonly Dictionary<(Guid, Guid), OrderCreation> Orders = [];
        public int Copies, Heads, Signs, FinishedCopies;
        public Func<CancellationToken, Task>? OnCopy;
        public bool DropCopy, FailInsert, LoseInsertReply, MaskMissingFinalAsForbidden, FailReadSigning;
        public Guid? ReadBlocked;
        public Action? OnReadSigning;
        public Task<MediaLookup> CheckActiveOwnerAsync(Guid owner, RequestBudget budget) =>
            Task.FromResult(ReadBlocked != owner && accounts.Any(u => u.Id == owner && u.Status == UserStatus.Active) ? MediaLookup.Found : MediaLookup.AccessDenied);
        public Task<bool> StartCopyAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget) => Task.FromResult(true);
        public Task FinishCopyAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget)
        { FinishedCopies++; return Task.CompletedTask; }

        public ValueTask<UserReadResult> FindByIdAsync(Guid id, RequestBudget budget) => ValueTask.FromResult(accounts.SingleOrDefault(u => u.Id == id) is { } user
            ? new UserReadResult(UserReadStatus.Found, user) : new(UserReadStatus.NotFound));
        public ValueTask<UserReadResult> FindByNormalizedEmailAsync(string email, RequestBudget budget) => throw new NotSupportedException();
        public ValueTask<UserInsertResult> InsertAsync(User value, RequestBudget budget) => throw new NotSupportedException();
        public ValueTask<UserCredentialUpdateResult> CompareExchangePasswordHashAsync(Guid id, string expectedPasswordHash,
            UserStatus expectedStatus, string newPasswordHash, DateTime updatedAtUtc, RequestBudget budget) => throw new NotSupportedException();
        public Task<QuotaOutcome> ChargeAsync(Guid owner, DateTime start, DateTime end, int limit, RequestBudget budget) => Task.FromResult(QuotaOutcome.Granted);
        public Task<bool> ReserveAsync(MediaReservation reservation, RequestBudget budget) => Task.FromResult(Reservations.TryAdd(reservation.MediaId, reservation));
        public Task<SignedMediaUpload?> SignAsync(MediaReservation reservation, CancellationToken token) => Task.FromResult<SignedMediaUpload?>(
            new("https://media.invalid", new Dictionary<string, string> { ["key"] = reservation.ObjectKey }));
        public Task<(MediaLookup, MediaReservation?)> FindOwnedAsync(Guid mediaId, Guid owner, RequestBudget budget) => Task.FromResult(
            Reservations.TryGetValue(mediaId, out var value) && value.OwnerId == owner
                ? (MediaLookup.Found, (MediaReservation?)(value with { Managed = true, UploadCompleted = true })) : (MediaLookup.Missing, null));
        public Task<(MediaLookup, MediaObject?)> HeadAsync(string key, CancellationToken token)
        {
            Heads++;
            var missing = MaskMissingFinalAsForbidden && key.StartsWith("orders/", StringComparison.Ordinal) ? MediaLookup.AccessDenied : MediaLookup.Missing;
            return Task.FromResult(Objects.TryGetValue(key, out var obj) ? (MediaLookup.Found, (MediaObject?)obj) : (missing, null));
        }
        public async Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
        {
            if (OnCopy is { } wait) await wait(token);
            if (DropCopy) DropCopy = false;
            else if (Objects.GetValueOrDefault(source) == verified && Objects.TryAdd(target, verified with { Attachment = attachment, VersionId = "fixture-version" }))
            { Copies++; return MediaCopyOutcome.Completed; }
            return MediaCopyOutcome.Rejected;
        }
        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token)
        {
            Signs++;
            OnReadSigning?.Invoke();
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(FailReadSigning ? null : keys.ToDictionary(k => k, k => $"https://media.invalid/{k}?signed={Signs}"));
        }
        public Task<OrderStoreResult<OrderCreation>> FindCreationAsync(Guid owner, Guid key, RequestBudget budget) => Result(Orders.GetValueOrDefault((owner, key)));
        public async Task<string?> SignVersionAsync(ModerationImage image, CancellationToken token)
        {
            Assert.Equal("fixture-version", image.VersionId);
            return (await SignReadsAsync([image.Key], token))?.GetValueOrDefault(image.Key);
        }
        public Task<OrderStoreResult<ModerationReceipt>> ReadAsync(Guid owner, Guid key, RequestBudget budget) => Result<ModerationReceipt>(null);
        public Task<OrderStoreResult<ModerationReceipt>> ClaimAsync(Guid owner, Guid key, string fingerprint, string policy,
            DateTime now, RequestBudget budget) => Result(new ModerationReceipt(fingerprint, ContentModerationStatus.Pending,
                Guid.NewGuid(), now.AddSeconds(10), policy));
        public Task<bool> RejectAsync(OrderCreation creation, ModerationReceipt claim, ModerationDecision text,
            ModerationDecision? image, string? version, DateTime now, RequestBudget budget) => throw new NotSupportedException();
        public Task<OrderStoreResult<Order>> PublishAsync(OrderCreation creation, ModerationReceipt claim, ModerationDecision text,
            ModerationDecision? image, string? version, DateTime now, RequestBudget budget) =>
            InsertAsync(creation with { Order = creation.Order with { ModeratedMediaVersion = version } }, budget);
        public Task<OrderStoreResult<Order>> InsertAsync(OrderCreation value, RequestBudget budget)
        {
            if (FailInsert) { FailInsert = false; return Task.FromResult(new OrderStoreResult<Order>(OrderStoreStatus.Unavailable)); }
            if (!Orders.TryAdd((value.Order.OwnerId, value.IdempotencyKey), value)) return Task.FromResult(new OrderStoreResult<Order>(OrderStoreStatus.Duplicate));
            if (LoseInsertReply) { LoseInsertReply = false; return Task.FromResult(new OrderStoreResult<Order>(OrderStoreStatus.Unavailable)); }
            return Result(value.Order);
        }
        public Task<OrderStoreResult<Order>> FindVisibleAsync(Guid id, Guid viewer, RequestBudget budget) => Result(Orders.Values.Select(x => x.Order).SingleOrDefault(o => o.Id == id && o.IsVisibleTo(viewer)));
        public Task<OrderStoreResult<IReadOnlyList<Order>>> ListAsync(OrderListing listing, Guid viewer, OrderPosition? after, int take, RequestBudget budget) =>
            Result<IReadOnlyList<Order>>(Orders.Values.Select(x => x.Order).Where(o => listing switch
            { OrderListing.Feed => o.Status == OrderStatus.Published, OrderListing.Mine => o.OwnerId == viewer, _ => o.RescuerId == viewer }).Take(take).ToArray());
        public Task<OrderStoreResult<Order>> AdvanceDeliveryAsync(Guid id, Guid actor, OrderDeliveryAction action, DateTime now, RequestBudget budget)
        {
            var match = Orders.Single(x => x.Value.Order.Id == id);
            var updated = match.Value.Order with { RescuerId = actor, Status = OrderStatus.Accepted };
            Orders[match.Key] = match.Value with { Order = updated };
            return Result(updated);
        }
        Task<OrderStoreResult<Order>> IOrderStore.FindOwnedAsync(Guid id, Guid owner, RequestBudget budget) => throw new NotSupportedException();
        public Task<OrderStoreResult<Order>> CancelPublishedAsync(Guid id, Guid owner, DateTime now, RequestBudget budget) => throw new NotSupportedException();
        private static Task<OrderStoreResult<T>> Result<T>(T? value) where T : class => Task.FromResult(value is null
            ? new OrderStoreResult<T>(OrderStoreStatus.Missing) : new(OrderStoreStatus.Confirmed, value));
    }
}
