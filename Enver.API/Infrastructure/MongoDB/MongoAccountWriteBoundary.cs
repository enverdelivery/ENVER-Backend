using Enver.API.Configuration;
using Enver.API.Features.Authentication.Core;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

internal sealed class MongoAccountWriteBoundary(IMongoDatabase database, MongoDbOptions options)
{
    private readonly IMongoCollection<UserDocument> users = database.GetCollection<UserDocument>(options.UsersCollectionName);

    internal async Task<bool> TouchAsync(IClientSessionHandle session, IEnumerable<Guid> subjects, CancellationToken token)
    {
        foreach (var subject in subjects.Distinct().Order())
        {
            var active = Builders<UserDocument>.Filter.Where(x => x.Id == subject && x.Status == UserStatus.Active);
            // A no-op update does not establish a write conflict. BSON dates add milliseconds.
            var touch = Builders<UserDocument>.Update.Pipeline(new BsonDocument[]
            {
                new("$set", new BsonDocument("updatedAt", new BsonDocument("$add", new BsonArray { "$updatedAt", 1 })))
            });
            if ((await users.UpdateOneAsync(session, active, touch, cancellationToken: token)).ModifiedCount != 1)
                return false;
        }
        return true;
    }

    internal async Task<T> RunAsync<T>(Func<IClientSessionHandle, CancellationToken, Task<T>> work, CancellationToken token,
        Func<CancellationToken, Task<T>>? reconcileCommit = null,
        Func<IClientSessionHandle, CancellationToken, Task>? commit = null)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var session = await database.Client.StartSessionAsync(cancellationToken: token);
            session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary,
                new WriteConcern("majority", TimeSpan.FromMilliseconds(options.OperationTimeoutMilliseconds), journal: true)));
            var committing = false;
            try
            {
                var result = await work(session, token);
                token.ThrowIfCancellationRequested();
                committing = true;
                await (commit is null ? session.CommitTransactionAsync(token) : commit(session, token));
                return result;
            }
            catch (MongoException ex) when (!committing && attempt < 2 && ex.HasErrorLabel("TransientTransactionError")) { }
            catch (Exception ex) when (committing && reconcileCommit is not null &&
                ex is MongoException or TimeoutException or OperationCanceledException)
            { return await reconcileCommit(token); }
        }
    }
}
