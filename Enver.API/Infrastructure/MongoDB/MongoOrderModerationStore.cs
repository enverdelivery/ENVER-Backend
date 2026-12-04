using Enver.API.Configuration;
using Enver.API.Features.ContentModeration;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

internal sealed class MongoOrderModerationStore(IMongoDatabase database, MongoDbOptions options, MongoOrderStore orders)
    : IOrderModerationStore
{
    internal const string CollectionName = "orderModerationReceipts";
    private readonly IMongoCollection<BsonDocument> rows = database.GetCollection<BsonDocument>(CollectionName)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority);
    private readonly MongoAccountWriteBoundary boundary = new(database, options);
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
    private static FilterDefinition<BsonDocument> Identity(Guid owner, Guid key) =>
        F.Eq("_id", new BsonDocument { { "owner", Uuid(owner) }, { "key", Uuid(key) } });

    private static ModerationReceipt Parse(BsonDocument row) => new(row["fingerprint"].AsString,
        Enum.Parse<ContentModerationStatus>(row["status"].AsString), row["leaseId"].AsBsonBinaryData.ToGuid(),
        row["leaseUntil"].ToUniversalTime(), row["policyVersion"].AsString);

    private readonly SemaphoreSlim indexGate = new(1);
    private volatile bool indexed;

    private async Task EnsureIndexAsync(CancellationToken token)
    {
        if (indexed) return;
        await indexGate.WaitAsync(token);
        try
        {
            if (indexed) return;
            await rows.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("ownerId")), cancellationToken: token);
            indexed = true;
        }
        finally { indexGate.Release(); }
    }

    private async Task<OrderStoreResult<T>> RunAsync<T>(Func<CancellationToken, Task<T?>> work, RequestBudget budget) where T : class
    {
        using var call = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            call.ThrowIfCancellationRequested();
            var result = await work(call.Token);
            call.ThrowIfCancellationRequested();
            return result is null ? new(OrderStoreStatus.Missing) : new(OrderStoreStatus.Confirmed, result);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException or FormatException or
            KeyNotFoundException or InvalidCastException or ArgumentException)
        { return new(OrderStoreStatus.Unavailable); }
    }

    public Task<OrderStoreResult<ModerationReceipt>> ReadAsync(Guid owner, Guid key, RequestBudget budget) =>
        RunAsync<ModerationReceipt>(async ct => await rows.Find(Identity(owner, key)).FirstOrDefaultAsync(ct) is { } row
            ? Parse(row) : null, budget);

    public Task<OrderStoreResult<ModerationReceipt>> ClaimAsync(Guid owner, Guid key, string fingerprint,
        string policyVersion, DateTime now, RequestBudget budget) => RunAsync<ModerationReceipt>(async ct =>
    {
        await EnsureIndexAsync(ct);
        return await boundary.RunAsync<ModerationReceipt?>(async (session, token) =>
        {
            if (!await boundary.TouchAsync(session, [owner], token)) return null;
            var filter = Identity(owner, key);
            var row = await rows.Find(session, filter).FirstOrDefaultAsync(token);
            if (row is not null)
            {
                var current = Parse(row);
                if (current.Status != ContentModerationStatus.Pending || current.LeaseUntil > now || current.Fingerprint != fingerprint)
                    return null;
            }
            var lease = Guid.NewGuid();
            var until = now.AddSeconds(10);
            var update = Builders<BsonDocument>.Update.SetOnInsert("ownerId", Uuid(owner))
                .SetOnInsert("fingerprint", fingerprint).SetOnInsert("createdAt", now)
                .Set("status", nameof(ContentModerationStatus.Pending)).Set("updatedAt", now)
                .Set("policyVersion", policyVersion).Set("leaseId", Uuid(lease)).Set("leaseUntil", until);
            await rows.UpdateOneAsync(session, filter, update, new UpdateOptions { IsUpsert = true }, token);
            return new(fingerprint, ContentModerationStatus.Pending, lease, until, policyVersion);
        }, ct);
    }, budget);

    private static BsonValue Evidence(ModerationDecision? decision) => decision is null ? BsonNull.Value : new BsonDocument
    {
        { "outcome", decision.Outcome.ToString() }, { "provider", decision.Provider },
        { "reason", decision.ReasonCode is null ? BsonNull.Value : new BsonString(decision.ReasonCode) },
        { "confidence", decision.Confidence is { } n && double.IsFinite(n) ? new BsonDouble(n) : BsonNull.Value }
    };

    private async Task<bool> FinishAsync(IClientSessionHandle session, OrderCreation creation, ModerationReceipt claim,
        ModerationDecision text, ModerationDecision? image, string? version, DateTime now,
        ContentModerationStatus status, CancellationToken ct)
    {
        var order = creation.Order;
        if (!await boundary.TouchAsync(session, [order.OwnerId], ct)) return false;
        var filter = Identity(order.OwnerId, creation.IdempotencyKey) & F.Eq("fingerprint", creation.Fingerprint) &
            F.Eq("leaseId", Uuid(claim.LeaseId)) & F.Gt("leaseUntil", now) &
            new BsonDocument("$expr", new BsonDocument("$gt", new BsonArray { "$leaseUntil", "$$NOW" })) &
            F.Eq("policyVersion", claim.PolicyVersion) & F.Eq("status", nameof(ContentModerationStatus.Pending));
        var update = Builders<BsonDocument>.Update.Set("status", status.ToString()).Set("updatedAt", now)
            .Set("mediaId", order.Draft.MediaId is { } mediaId ? (BsonValue)Uuid(mediaId) : BsonNull.Value)
            .Set("textModeration", Evidence(text)).Set("imageModeration", Evidence(image))
            .Set("mediaVersion", version is null ? (BsonValue)BsonNull.Value : new BsonString(version));
        update = status == ContentModerationStatus.Approved
            ? update.Set("approvedAt", now).Set("orderId", Uuid(order.Id)) : update.Set("rejectedAt", now);
        return (await rows.UpdateOneAsync(session, filter, update, cancellationToken: ct)).ModifiedCount == 1;
    }

    public async Task<bool> RejectAsync(OrderCreation creation, ModerationReceipt claim, ModerationDecision text,
        ModerationDecision? image, string? imageVersion, DateTime now, RequestBudget budget)
    {
        if (text.Outcome == ProviderOutcome.Rejected ? image is not null || imageVersion is not null :
            text.Outcome != ProviderOutcome.Approved || image?.Outcome != ProviderOutcome.Rejected ||
            !creation.Order.Draft.MediaId.HasValue || !ModerationImageIdentity.IsVersioned(imageVersion)) return false;
        var result = await RunAsync<object>(ct => boundary.RunAsync<object?>(async (s, t) =>
            await FinishAsync(s, creation, claim, text, image, imageVersion, now, ContentModerationStatus.Rejected, t)
                ? this : null, ct), budget);
        return result.Status == OrderStoreStatus.Confirmed;
    }

    public Task<OrderStoreResult<Order>> PublishAsync(OrderCreation creation, ModerationReceipt claim,
        ModerationDecision text, ModerationDecision? image, string? imageVersion, DateTime now, RequestBudget budget) =>
        RunAsync<Order>(async ct =>
        {
            if (creation.Order.Status != OrderStatus.Published || text.Outcome != ProviderOutcome.Approved || (creation.Order.Draft.MediaId.HasValue
                    ? image?.Outcome != ProviderOutcome.Approved || !ModerationImageIdentity.IsVersioned(imageVersion)
                    : image is not null || imageVersion is not null)) return null;
            await orders.EnsureIndexesAsync(ct);
            return await boundary.RunAsync<Order?>(async (session, token) =>
            {
                if (!await FinishAsync(session, creation, claim, text, image, imageVersion, now,
                    ContentModerationStatus.Approved, token)) return null;
                await orders.InsertModeratedAsync(session, creation, imageVersion, token);
                return creation.Order with { ModeratedMediaVersion = imageVersion };
            }, ct);
        }, budget);
}
