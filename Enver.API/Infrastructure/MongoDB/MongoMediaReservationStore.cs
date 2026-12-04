using Enver.API.Configuration;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

public sealed class MongoMediaReservationStore(IMongoDatabase database, MongoDbOptions options) : IMediaReservationStore, IOrderMediaReservations, IManagedMediaWrites
{
    public const string Reservations = "mediaReservations", Quotas = "mediaReservationQuotas";
    internal const string CopyAttempt = "copyAttempt";
    internal const string UploadAttempt = "uploadAttempt", Managed = "backendManaged";
    internal const string CopyStarted = "started", CopyCompleted = "completed", CopyRejected = "rejected";
    private readonly IMongoCollection<BsonDocument> reservations = database.GetCollection<BsonDocument>(Reservations);
    private readonly IMongoCollection<BsonDocument> quotas = database.GetCollection<BsonDocument>(Quotas);
    private readonly MongoAccountWriteBoundary boundary = new(database, options);
    private readonly MongoAccountDeletionStore accounts = new(database, options);
    private volatile bool ttlReady;
    private readonly SemaphoreSlim ttlGate = new(1);

    public async Task<QuotaOutcome> ChargeAsync(Guid owner, DateTime windowStart, DateTime windowEnd, int limit, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            operation.ThrowIfCancellationRequested();
            if (!ttlReady)
            {
                await ttlGate.WaitAsync(operation.Token);
                try
                {
                    if (!ttlReady)
                    {
                        await quotas.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"),
                            new CreateIndexOptions { Name = "quota_expiry", ExpireAfter = TimeSpan.Zero }), cancellationToken: operation.Token).WaitAsync(operation.Token);
                        ttlReady = true;
                    }
                }
                finally { ttlGate.Release(); }
            }
            var id = new BsonDocument { { "ownerId", Uuid(owner) }, { "windowStart", windowStart } };
            var f = Builders<BsonDocument>.Filter;
            var filter = f.Eq("_id", id) & f.Lt("count", limit);
            var update = Builders<BsonDocument>.Update.Inc("count", 1).SetOnInsert("expiresAt", windowEnd.AddDays(1));
            Task<UpdateResult> ApplyAsync(bool upsert) => quotas.UpdateOneAsync(filter, update,
                new UpdateOptions { IsUpsert = upsert }, operation.Token).WaitAsync(operation.Token);
            UpdateResult result;
            try { result = await ApplyAsync(true); }
            catch (MongoWriteException ex) when (ex.WriteConcernError is null && ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
            { operation.ThrowIfCancellationRequested(); result = await ApplyAsync(false); }
            operation.ThrowIfCancellationRequested();
            return result.ModifiedCount == 1 || result.UpsertedId is not null ? QuotaOutcome.Granted : QuotaOutcome.Exceeded;
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException)
        { return QuotaOutcome.Unavailable; }
    }

    public async Task<bool> ReserveAsync(MediaReservation reservation, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            operation.ThrowIfCancellationRequested();
            return await boundary.RunAsync(async (session, ct) =>
            {
                if (!await boundary.TouchAsync(session, [reservation.OwnerId], ct)) return false;
                var row = new BsonDocument
                {
                    { "_id", Uuid(reservation.MediaId) }, { "ownerId", Uuid(reservation.OwnerId) },
                    { "objectKey", reservation.ObjectKey }, { "contentType", reservation.ContentType }, { "status", "pending" },
                    { "createdAt", reservation.CreatedAt }, { "uploadExpiresAt", reservation.UploadExpiresAt },
                    { "finalKey", BsonNull.Value }, { "verifiedSize", BsonNull.Value }
                };
                if (reservation.Managed) row.Add(Managed, true);
                await reservations.InsertOneAsync(session, row, cancellationToken: ct);
                return true;
            }, operation.Token).WaitAsync(operation.Token);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException) { return false; }
    }

    public Task<bool> StartCopyAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget) =>
        StartAsync(CopyAttempt, owner, mediaId, attempt, startedAt, budget);

    public Task<bool> StartUploadAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget) =>
        StartAsync(UploadAttempt, owner, mediaId, attempt, startedAt, budget);

    private async Task<bool> StartAsync(string field, Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        var f = Builders<BsonDocument>.Filter;
        var filter = f.Eq("_id", Uuid(mediaId)) & f.Eq("ownerId", Uuid(owner)) & f.Eq("status", "pending")
            & f.Gt("uploadExpiresAt", startedAt) & (f.Exists(field, false) | f.Eq(field + ".state", CopyRejected));
        filter &= field == UploadAttempt ? f.Eq(Managed, true) : f.Ne(Managed, true) | f.Eq(UploadAttempt + ".state", CopyCompleted);
        var update = Builders<BsonDocument>.Update.Set(field, new BsonDocument
        { { "id", Uuid(attempt) }, { "state", CopyStarted }, { "startedAt", startedAt } });
        try
        {
            return await boundary.RunAsync(async (session, ct) =>
                await boundary.TouchAsync(session, [owner], ct) &&
                (await reservations.UpdateOneAsync(session, filter, update, cancellationToken: ct)).ModifiedCount == 1,
                operation.Token).WaitAsync(operation.Token);
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException) { return false; }
    }

    public async Task FinishCopyAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget) =>
        _ = await FinishAsync(CopyAttempt, owner, mediaId, attempt, outcome, budget);

    public Task<bool> FinishUploadAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget) =>
        FinishAsync(UploadAttempt, owner, mediaId, attempt, outcome, budget);

    private async Task<bool> FinishAsync(string field, Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget)
    {
        if (outcome is not (MediaCopyOutcome.Completed or MediaCopyOutcome.Rejected)) return false;
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        var f = Builders<BsonDocument>.Filter;
        try
        {
            // Only the matching dispatched attempt may transition. This update is allowed after
            // DeletionLocked; it cannot grant a new write and is required to release the fence.
            return (await reservations.WithWriteConcern(WriteConcern.WMajority).UpdateOneAsync(
                f.Eq("_id", Uuid(mediaId)) & f.Eq("ownerId", Uuid(owner)) & f.Eq(field + ".id", Uuid(attempt))
                    & f.Eq(field + ".state", CopyStarted),
                Builders<BsonDocument>.Update.Set(field + ".state", outcome == MediaCopyOutcome.Completed ? CopyCompleted : CopyRejected),
                cancellationToken: operation.Token).WaitAsync(operation.Token)).ModifiedCount == 1;
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException) { return false; }
    }

    public async Task<MediaLookup> CheckActiveOwnerAsync(Guid owner, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            return (await accounts.ReadAccountAsync(owner, operation.Token).WaitAsync(operation.Token)) switch
            {
                DeletionAccountState.Active => MediaLookup.Found,
                DeletionAccountState.Unknown => MediaLookup.Unavailable,
                _ => MediaLookup.AccessDenied
            };
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException or BsonException)
        { return MediaLookup.Unavailable; }
    }

    public async Task<(MediaLookup Status, MediaReservation? Reservation)> FindOwnedAsync(Guid mediaId, Guid owner, RequestBudget budget)
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            operation.ThrowIfCancellationRequested();
            var row = await reservations.Find(new BsonDocument { { "_id", Uuid(mediaId) }, { "ownerId", Uuid(owner) } })
                .FirstOrDefaultAsync(operation.Token).WaitAsync(operation.Token);
            operation.ThrowIfCancellationRequested();
            if (row is null) return (MediaLookup.Missing, null);
            return (MediaLookup.Found, new(mediaId, owner, row["objectKey"].AsString, row["contentType"].AsString,
                row["status"].AsString == "pending" ? MediaStatus.Pending : MediaStatus.Rejected,
                row["createdAt"].AsBsonDateTime.ToUniversalTime(), row["uploadExpiresAt"].AsBsonDateTime.ToUniversalTime(), row.GetValue(Managed, false).AsBoolean)
            {
                UploadCompleted = row.GetValue(UploadAttempt, BsonNull.Value) is BsonDocument upload &&
                    upload.GetValue("state", BsonNull.Value) == CopyCompleted
            });
        }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException or
            FormatException or InvalidCastException or KeyNotFoundException or ArgumentOutOfRangeException)
        { return (MediaLookup.Unavailable, null); }
    }

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
}
