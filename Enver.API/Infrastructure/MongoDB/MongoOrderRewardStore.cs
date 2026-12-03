using Enver.API.Configuration;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Contracts;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

internal sealed class MongoOrderRewardStore(IMongoDatabase database, MongoDbOptions options) : IOrderRewardStore
{
    internal const string ReceiptsCollection = "orderRewardUpdates";
    private static readonly WriteConcern Durable = new("majority", journal: true);
    private static readonly TransactionOptions Transaction = new(ReadConcern.Snapshot, ReadPreference.Primary, Durable);
    private static readonly FilterDefinitionBuilder<OrderDocument> Orders = Builders<OrderDocument>.Filter;
    private readonly IMongoCollection<OrderDocument> orders = database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority);
    private readonly IMongoCollection<BsonDocument> receipts = database.GetCollection<BsonDocument>(ReceiptsCollection)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority).WithWriteConcern(Durable);
    private volatile bool prepared;
    private readonly MongoAccountWriteBoundary boundary = new(database, options);

    public async Task<bool> PrepareAsync(RequestBudget budget)
    {
        if (prepared) return true;
        using var phase = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            phase.ThrowIfCancellationRequested();
            try { await database.WithWriteConcern(Durable).CreateCollectionAsync(ReceiptsCollection, cancellationToken: phase.Token); }
            catch (MongoCommandException ex) when (ex.Code == 48) { } // NamespaceExists
            await receipts.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(
                Builders<BsonDocument>.IndexKeys.Ascending("_id.orderId"), new() { Name = "reward_order" }), cancellationToken: phase.Token);
            phase.ThrowIfCancellationRequested();
            prepared = true;
            return true;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    public async Task<OrderRewardStoreResult> ReadAsync(Guid orderId, Guid actor, Guid key, RequestBudget budget)
    {
        if (!CanAccess(orderId, actor, key)) return new(OrderRewardStoreStatus.Unavailable);
        using var phase = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            phase.ThrowIfCancellationRequested();
            using var session = await database.Client.StartSessionAsync(new ClientSessionOptions { CausalConsistency = true }, phase.Token);
            var row = await orders.Find(session, Owned(orderId, actor)).FirstOrDefaultAsync(phase.Token);
            if (row is null)
            {
                phase.ThrowIfCancellationRequested();
                return new(OrderRewardStoreStatus.Missing);
            }
            var receipt = await FindReceiptAsync(session, ReceiptId(orderId, key), phase.Token);
            // Si apareció un recibo después de la primera lectura, la orden no puede precederlo.
            if (receipt is not null) row = await orders.Find(session, Owned(orderId, actor)).FirstOrDefaultAsync(phase.Token);
            phase.ThrowIfCancellationRequested();
            return row is null ? new(OrderRewardStoreStatus.Missing) : ReadResult(row, receipt);
        }
        catch (Exception ex) when (Unavailable(ex)) { return new(OrderRewardStoreStatus.Unavailable); }
    }

    public async Task<OrderRewardStoreResult> TryIncreaseAsync(Guid orderId, Guid actor, Guid key, decimal delta, DateTime now,
        RequestBudget budget)
    {
        if (!CanAccess(orderId, actor, key) || now.Kind != DateTimeKind.Utc || delta <= 0 || !ExactCents(delta))
            return new(OrderRewardStoreStatus.Unavailable);

        using var phase = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        var owned = Owned(orderId, actor);
        var receiptId = ReceiptId(orderId, key);
        // Reintentos acotados, con nueva sesión/snapshot, sólo tras un aborto confirmado por Mongo.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var commitDispatched = false;
            try
            {
                phase.ThrowIfCancellationRequested();
                using var session = await database.Client.StartSessionAsync(new ClientSessionOptions { CausalConsistency = false }, phase.Token);
                session.StartTransaction(Transaction);
                var current = await orders.Find(session, owned).FirstOrDefaultAsync(phase.Token);
                OrderRewardStoreResult result;
                if (current is null) result = new(OrderRewardStoreStatus.Missing);
                else
                {
                    var receipt = await FindReceiptAsync(session, receiptId, phase.Token);
                    if (receipt is not null) result = ReadResult(current, receipt);
                    else if (current.Status != OrderStatus.Published || current.RescuerId is not null)
                        result = new(OrderRewardStoreStatus.StateConflict);
                    else if (current.Amount >= OrderRewardContract.MaxTotal)
                        result = new(OrderRewardStoreStatus.LimitExceeded);
                    else if (current.Amount <= 0 || !ExactCents(current.Amount))
                        result = new(OrderRewardStoreStatus.Unavailable);
                    else if (delta > OrderRewardContract.MaxTotal - current.Amount)
                        result = new(OrderRewardStoreStatus.LimitExceeded);
                    else
                    {
                        var next = checked(current.Amount + delta);
                        var cas = owned & Orders.Eq(x => x.Status, OrderStatus.Published) &
                            Orders.Eq(x => x.RescuerId, null) & Orders.Eq(x => x.Amount, current.Amount);
                        var update = Builders<OrderDocument>.Update.Set(x => x.Amount, next).Max(x => x.UpdatedAt, now);
                        var updated = await orders.FindOneAndUpdateAsync(session, cas, update,
                            new FindOneAndUpdateOptions<OrderDocument> { ReturnDocument = ReturnDocument.After }, phase.Token);
                        if (updated is null)
                        {
                            await session.AbortTransactionAsync(phase.Token);
                            continue;
                        }

                        if (!await boundary.TouchAsync(session, [actor], phase.Token))
                            return new(OrderRewardStoreStatus.Unavailable); // Dispose aborts the uncommitted amount change.
                        result = new(OrderRewardStoreStatus.Applied, updated.ToOrder());
                        await receipts.InsertOneAsync(session, new BsonDocument
                        {
                            { "_id", receiptId }, { "delta", new BsonDecimal128(Decimal128.Parse(OrderLabels.Cost(delta))) },
                            { "createdAt", new BsonDateTime(now) }
                        }, cancellationToken: phase.Token);
                    }
                }

                phase.ThrowIfCancellationRequested();
                // Confirmar también snapshots de sólo lectura para no tratar observaciones no durables como definitivas.
                commitDispatched = result.Status == OrderRewardStoreStatus.Applied;
                await session.CommitTransactionAsync(phase.Token);
                phase.ThrowIfCancellationRequested();
                return result;
            }
            catch (MongoCommandException ex) when (!commitDispatched && ex.Code is (112 or 251) &&
                ex.HasErrorLabel("TransientTransactionError")) { } // WriteConflict / NoSuchTransaction: aborto del servidor
            catch (MongoWriteException ex) when (!commitDispatched && ex.WriteConcernError is null &&
                ex.WriteError?.Category == ServerErrorCategory.DuplicateKey) { } // El insert del recibo abortó; releer con snapshot fresco.
            catch (Exception ex) when (Unavailable(ex))
            { return new(commitDispatched ? OrderRewardStoreStatus.CommitUnknown : OrderRewardStoreStatus.Unavailable); }

            // Dar tiempo al ganador de la carrera para confirmar antes de tomar otro snapshot.
            if (attempt < 2)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(10 << attempt), phase.Token); }
                catch (OperationCanceledException) { return new(OrderRewardStoreStatus.Unavailable); }
            }
        }
        return new(OrderRewardStoreStatus.Unavailable);
    }

    private bool CanAccess(Guid orderId, Guid actor, Guid key) =>
        prepared && orderId != Guid.Empty && actor != Guid.Empty && key != Guid.Empty;

    private static bool ExactCents(decimal amount) => decimal.Round(amount, 2) == amount;

    private static FilterDefinition<OrderDocument> Owned(Guid id, Guid actor) => Orders.Eq(x => x.Id, id) & Orders.Eq(x => x.OwnerId, actor);

    private static BsonDocument ReceiptId(Guid orderId, Guid key) => new()
    {
        { "orderId", new BsonBinaryData(orderId, GuidRepresentation.Standard) },
        { "key", new BsonBinaryData(key, GuidRepresentation.Standard) }
    };

    private async Task<BsonDocument?> FindReceiptAsync(IClientSessionHandle session, BsonDocument id, CancellationToken token) =>
        await receipts.Find(session, Builders<BsonDocument>.Filter.Eq("_id", id)).FirstOrDefaultAsync(token);

    private static OrderRewardStoreResult ReadResult(OrderDocument row, BsonDocument? receipt)
    {
        if (receipt is null) return new(OrderRewardStoreStatus.NoReceipt, row.ToOrder());
        if (!receipt.TryGetValue("delta", out var raw) || raw.BsonType != BsonType.Decimal128)
            return new(OrderRewardStoreStatus.Unavailable);
        var delta = Decimal128.ToDecimal(raw.AsDecimal128);
        return delta > 0 && delta <= OrderRewardContract.MaxTotal && ExactCents(delta)
            ? new(OrderRewardStoreStatus.ReceiptExists, row.ToOrder(), delta)
            : new(OrderRewardStoreStatus.Unavailable);
    }

    private static bool Unavailable(Exception ex) => ex is MongoException or BsonException or TimeoutException or
        OperationCanceledException or FormatException or OverflowException;
}
