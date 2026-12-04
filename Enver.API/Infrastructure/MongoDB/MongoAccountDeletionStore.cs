using Enver.API.Configuration;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Users.Application;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

internal sealed class MongoAccountDeletionStore(IMongoDatabase database, MongoDbOptions options) : IAccountDeletionPreflight
{
    internal enum Admission { Unavailable, Missing, Forbidden, ActiveDelivery, Locked }
    private readonly MongoAccountWriteBoundary boundary = new(database, options);
    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);

    public async Task<DeletionAccountState> ReadAccountAsync(Guid subject, CancellationToken token)
    {
        var row = await database.GetCollection<UserDocument>(options.UsersCollectionName)
            .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Linearizable)
            .Find(x => x.Id == subject, new FindOptions { MaxTime = TimeSpan.FromMilliseconds(options.OperationTimeoutMilliseconds) })
            .Project(x => new { x.Status }).FirstOrDefaultAsync(token);
        return row?.Status switch
        {
            null => DeletionAccountState.Missing,
            UserStatus.Active => DeletionAccountState.Active,
            UserStatus.Disabled => DeletionAccountState.Disabled,
            UserStatus.DeletionLocked => DeletionAccountState.Locked,
            _ => DeletionAccountState.Unknown
        };
    }

    internal static FilterDefinition<OrderDocument> ActiveDelivery(Guid subject)
    {
        var filter = Builders<OrderDocument>.Filter;
        var participant = filter.Eq(x => x.OwnerId, subject) | filter.Eq(x => x.RescuerId, (Guid?)subject);
        return participant & filter.In(x => x.Status, AccountDeletionPolicy.ActiveStates);
    }

    public Task<bool> HasActiveDeliveryAsync(Guid subject, CancellationToken token) =>
        database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
            .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority)
            .Find(ActiveDelivery(subject)).AnyAsync(token);

    internal Task<Admission> TryLockAsync(Guid subject, CancellationToken token, Func<CancellationToken, Task>? afterPreflight = null,
        Func<IClientSessionHandle, CancellationToken, Task>? commit = null) => boundary.RunAsync(async (session, ct) =>
    {
        var users = database.GetCollection<UserDocument>(options.UsersCollectionName);
        var account = await users.Find(session, x => x.Id == subject).Project(x => new { x.Status }).FirstOrDefaultAsync(ct);
        if (account is null) return Admission.Missing;
        if (account.Status == UserStatus.DeletionLocked) return Admission.Locked;
        if (account.Status != UserStatus.Active) return Admission.Forbidden;
        if (await database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
            .Find(session, ActiveDelivery(subject)).AnyAsync(ct)) return Admission.ActiveDelivery;
        if (afterPreflight is not null) await afterPreflight(ct);

        var filter = Builders<UserDocument>.Filter.Where(x => x.Id == subject && x.Status == UserStatus.Active);
        var changed = await users.UpdateOneAsync(session, filter,
            Builders<UserDocument>.Update.Set(x => x.Status, UserStatus.DeletionLocked), cancellationToken: ct);
        if (changed.ModifiedCount != 1) throw new InvalidOperationException("Account admission was not confirmed.");
        return Admission.Locked;
    }, token, ct => ReconcileLockAsync(subject, ct), commit);

    private async Task<Admission> ReconcileLockAsync(Guid subject, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Admission.Unavailable;
        try
        {
            return await ReadAccountAsync(subject, token) == DeletionAccountState.Locked ? Admission.Locked : Admission.Unavailable;
        }
        catch (Exception ex) when (ex is MongoException or BsonException or TimeoutException or OperationCanceledException or FormatException)
        { return Admission.Unavailable; }
    }

    // Disconnected stage: the future orchestrator supplies the transaction after admission.
    internal async Task PurgePrivateAsync(IClientSessionHandle session, Guid subject, CancellationToken token)
    {
        if (!session.IsInTransaction || subject == Guid.Empty)
            throw new InvalidOperationException("Private purge requires a subject and an active transaction.");

        var users = database.GetCollection<UserDocument>(options.UsersCollectionName);
        if (!await users.Find(session, x => x.Id == subject && x.Status == UserStatus.DeletionLocked).AnyAsync(token))
            throw new InvalidOperationException("Private purge requires a locked account.");

        foreach (var (collection, field) in PrivateData)
            await database.GetCollection<BsonDocument>(collection)
                .DeleteManyAsync(session, Builders<BsonDocument>.Filter.Eq(field, Uuid(subject)), cancellationToken: token);
    }

    internal static IReadOnlyList<(string Collection, string Field)> PrivateData { get; } = Array.AsReadOnly(new (string, string)[]
    {
        (MongoUserProfileStore.CollectionName, "_id"),
        (MongoRescuerPaymentDetailsStore.CollectionName, "_id"),
        (MongoRescuerEligibilityStore.Grants, "_id"),
        (MongoRescuerEligibilityStore.Events, "userId"),
        (MongoOrderModerationStore.CollectionName, "ownerId")
    });
}
