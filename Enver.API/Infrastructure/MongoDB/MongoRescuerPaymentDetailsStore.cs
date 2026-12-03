using Enver.API.Configuration;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

public sealed class MongoRescuerPaymentDetailsStore(IMongoDatabase database, MongoDbOptions options) : IRescuerPaymentDetailsStore
{
    public const string CollectionName = "rescuerPaymentDetails";
    private readonly IMongoCollection<BsonDocument> details = database.GetCollection<BsonDocument>(CollectionName)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority).WithWriteConcern(Durable(options));
    private readonly IMongoCollection<BsonDocument> orders = database.GetCollection<BsonDocument>(MongoOrderStore.CollectionName);
    private readonly IMongoCollection<BsonDocument> users = database.GetCollection<BsonDocument>(options.UsersCollectionName);
    private readonly MongoAccountWriteBoundary boundary = new(database, options);

    private static WriteConcern Durable(MongoDbOptions options) =>
        new("majority", TimeSpan.FromMilliseconds(options.OperationTimeoutMilliseconds), journal: true);

    public Task<PaymentResult<EncryptedPaymentDetails>> ReadOwnAsync(Guid owner, RequestBudget budget) =>
        RunAsync(async token => From(await details.Find(ById(owner)).FirstOrDefaultAsync(token)),
            new PaymentResult<EncryptedPaymentDetails>(PaymentStatus.Unavailable), budget);

    public Task<PaymentStatus> ReplaceAsync(EncryptedPaymentDetails value, RequestBudget budget) =>
        RunAsync(token => boundary.RunAsync(async (session, ct) =>
        {
            if (!await boundary.TouchAsync(session, [value.Owner], ct)) return PaymentStatus.Forbidden;
            var result = await details.ReplaceOneAsync(session, ById(value.Owner), RescuerPaymentDetailsDocument.From(value).ToBsonDocument(),
                new ReplaceOptions { IsUpsert = true }, ct);
            return result.IsAcknowledged && (result.MatchedCount == 1 || result.UpsertedId is not null)
                ? PaymentStatus.Confirmed : PaymentStatus.Unavailable;
        }, token), PaymentStatus.Unavailable, budget);

    public Task<PaymentStatus> DeleteAsync(Guid owner, RequestBudget budget) =>
        RunAsync(async token =>
        {
            var result = await details.DeleteOneAsync(ById(owner), token);
            return result.IsAcknowledged ? PaymentStatus.Confirmed : PaymentStatus.Unavailable;
        }, PaymentStatus.Unavailable, budget);

    public Task<PaymentResult<EncryptedPaymentDetails>> ReadForOrderAsync(Guid owner, Guid orderId, RequestBudget budget) =>
        RunAsync(async token =>
        {
            using var session = await database.Client.StartSessionAsync(new ClientSessionOptions { CausalConsistency = false }, token);
            session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, Durable(options)));
            // Resolve only the fields necessary to authorize, in the same snapshot as the encrypted row.
            var result = await ObserveAsync(session, owner, orderId, token);
            await session.CommitTransactionAsync(token);
            return result;
        }, new PaymentResult<EncryptedPaymentDetails>(PaymentStatus.Unavailable), budget);

    private async Task<PaymentResult<EncryptedPaymentDetails>> ObserveAsync(IClientSessionHandle session, Guid owner, Guid orderId,
        CancellationToken token)
    {
        if (!await IsActiveAsync(session, owner, token)) return new(PaymentStatus.Forbidden);
        var order = await orders.Find(session, new BsonDocument { { "_id", Uuid(orderId) }, { "ownerId", Uuid(owner) } })
            .Project(Builders<BsonDocument>.Projection.Include("status").Include("rescuerId").Exclude("_id"))
            .FirstOrDefaultAsync(token);
        if (order is null) return new(PaymentStatus.Missing);
        var status = order.GetValue("status", BsonNull.Value);
        if (!status.IsInt32 || !Enum.IsDefined((OrderStatus)status.AsInt32)) return new(PaymentStatus.Unavailable);
        if ((OrderStatus)status.AsInt32 is not (OrderStatus.Accepted or OrderStatus.OnTheWay or OrderStatus.Arrived or OrderStatus.AwaitingConfirmation))
            return new(PaymentStatus.Missing);

        var assigned = order.GetValue("rescuerId", BsonNull.Value);
        if (assigned.IsBsonNull) return new(PaymentStatus.Missing);
        if (assigned is not BsonBinaryData { SubType: BsonBinarySubType.UuidStandard } binary) return new(PaymentStatus.Unavailable);
        var recipient = binary.ToGuid();
        if (recipient == Guid.Empty || recipient == owner || !await IsActiveAsync(session, recipient, token))
            return new(PaymentStatus.Missing);
        return From(await details.Find(session, ById(recipient)).FirstOrDefaultAsync(token));
    }

    private async Task<bool> IsActiveAsync(IClientSessionHandle session, Guid id, CancellationToken token)
    {
        var account = await users.Find(session, new BsonDocument("_id", Uuid(id)))
            .Project(Builders<BsonDocument>.Projection.Include("status").Exclude("_id")).FirstOrDefaultAsync(token);
        if (account is null) return false;
        return account.GetValue("status", BsonNull.Value) switch
        {
            BsonString { Value: "Active" } => true,
            BsonString { Value: "Disabled" or "DeletionLocked" } => false,
            _ => throw new FormatException("Estado de cuenta BSON inválido.")
        };
    }

    private static BsonBinaryData Uuid(Guid value) => new(value, GuidRepresentation.Standard);
    private static BsonDocument ById(Guid value) => new("_id", Uuid(value));
    private static PaymentResult<EncryptedPaymentDetails> From(BsonDocument? row) =>
        row is null ? new(PaymentStatus.Missing) : new(PaymentStatus.Confirmed, RescuerPaymentDetailsDocument.Read(row));

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> call, T unavailable, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            operation.ThrowIfCancellationRequested();
            var result = await call(operation.Token).WaitAsync(operation.Token);
            operation.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException or FormatException
            or BsonSerializationException or NotSupportedException or InvalidOperationException)
        { return unavailable; }
    }
}
