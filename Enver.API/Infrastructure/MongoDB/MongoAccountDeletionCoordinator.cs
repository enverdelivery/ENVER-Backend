using Enver.API.Configuration;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Application;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

internal enum AccountDeletionStageOutcome { Unavailable, ActiveDeliveryConflict, Missing, Forbidden, ReadyForFinalVerification }

// Confirmation must be a durable fence for S3 POSTs already accepted, legacy writers and
// other actors that can still affect the candidates. Expiry alone is not proof. Tracked
// backend copies are checked separately against the current reservation, not the checkpoint.
internal interface IAccountDeletionDrain
{
    Task<bool> ConfirmAsync(Guid subject, CancellationToken token);
}

// Deliberately not ICompleteAccountPurge: success here must never translate to HTTP 204.
internal sealed class MongoAccountDeletionCoordinator(IMongoDatabase database, MongoDbOptions options,
    IAccountMediaVersionCleanup storage, TimeProvider clock, IAccountDeletionDrain? drain = null)
{
    internal const string CollectionName = "accountDeletionMediaPlans";
    private readonly MongoAccountDeletionStore accounts = new(database, options);
    private readonly MongoSharedAccountPurge shared = new(database, options);
    private readonly MongoAccountMediaCleanup media = new(database, options, storage, clock);
    private readonly MongoAccountWriteBoundary boundary = new(database, options);
    private readonly IMongoCollection<BsonDocument> plans = database.GetCollection<BsonDocument>(CollectionName)
        .WithReadPreference(ReadPreference.Primary).WithReadConcern(ReadConcern.Majority).WithWriteConcern(WriteConcern.WMajority);

    internal async Task<AccountDeletionStageOutcome> ExecuteAsync(Guid subject, CancellationToken token,
        Func<IClientSessionHandle, CancellationToken, Task>? commit = null)
    {
        if (subject == Guid.Empty) return AccountDeletionStageOutcome.Missing;
        try
        {
            var admission = await accounts.TryLockAsync(subject, token);
            if (admission != MongoAccountDeletionStore.Admission.Locked)
                return admission switch
                {
                    MongoAccountDeletionStore.Admission.ActiveDelivery => AccountDeletionStageOutcome.ActiveDeliveryConflict,
                    MongoAccountDeletionStore.Admission.Missing => AccountDeletionStageOutcome.Missing,
                    MongoAccountDeletionStore.Admission.Forbidden => AccountDeletionStageOutcome.Forbidden,
                    _ => AccountDeletionStageOutcome.Unavailable
                };
            if (await accounts.HasActiveDeliveryAsync(subject, token)) return AccountDeletionStageOutcome.ActiveDeliveryConflict;
            // Functional drain: compliant reservation and reference writers touch the same account
            // document. The lock seals their writes, but does not revoke POST grants or fence S3.
            if (await accounts.ReadAccountAsync(subject, token) != DeletionAccountState.Locked)
                return AccountDeletionStageOutcome.Unavailable;
            if (drain is not null && !await drain.ConfirmAsync(subject, token)) return AccountDeletionStageOutcome.Unavailable;

            var id = new BsonDocument("_id", Uuid(subject));
            var checkpoint = await plans.Find(id).FirstOrDefaultAsync(token);
            if (checkpoint is null)
            {
                var confirmed = await boundary.RunAsync(async (session, ct) =>
                {
                    if (await plans.Find(session, id).AnyAsync(ct)) return true;
                    await accounts.PurgePrivateAsync(session, subject, ct);
                    var inventory = await shared.ExecuteAsync(session, subject, ct);
                    var plan = await media.CaptureAsync(subject, inventory, session, ct);
                    await plans.InsertOneAsync(session, new BsonDocument
                    {
                        { "_id", Uuid(subject) }, { "createdAt", clock.GetUtcNow().UtcDateTime },
                        { "candidates", new BsonArray(plan.Candidates.Select(x => new BsonDocument
                            { { "id", Uuid(x.Id) }, { "reservation", (BsonValue?)x.Reservation ?? BsonNull.Value } })) },
                        { "completed", false }
                    }, cancellationToken: ct);
                    return true;
                }, token, async ct =>
                {
                    // Positive primary majority evidence only. The checkpoint shares the transaction
                    // with both Mongo stages. Never rerun the mutation on an unknown commit.
                    if (ct.IsCancellationRequested) return false;
                    checkpoint = await plans.Find(id).FirstOrDefaultAsync(ct);
                    return checkpoint is not null;
                }, commit);
                if (!confirmed) return AccountDeletionStageOutcome.Unavailable;
                checkpoint ??= await plans.Find(id).FirstOrDefaultAsync(token);
            }
            if (checkpoint is null) return AccountDeletionStageOutcome.Unavailable;
            if (checkpoint["completed"].AsBoolean) return AccountDeletionStageOutcome.ReadyForFinalVerification;
            var saved = new MongoAccountMediaCleanup.Plan(subject, checkpoint["candidates"].AsBsonArray.Select(x =>
                new MongoAccountMediaCleanup.Candidate(x["id"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard),
                    x["reservation"] as BsonDocument)).ToArray());
            // Legacy grants and reservations belonging to actors not serialized by this lock
            // still require evidence external to the managed-write path.
            var needsExternalFence = saved.Candidates.Any(c => !MongoAccountMediaCleanup.IsManagedBySubject(subject, c));
            if (needsExternalFence && drain is null) return AccountDeletionStageOutcome.Unavailable;
            if (!await media.CanBeginPhysicalCleanupAsync(saved, token)) return AccountDeletionStageOutcome.Unavailable;
            foreach (var item in saved.Candidates)
            {
                var outcome = await media.ExecuteAsync(saved, item, drainConfirmed: true, token);
                if (outcome is not (MediaCleanupOutcome.DeletedAndConfirmed or MediaCleanupOutcome.AlreadyAbsentAndConfirmed
                    or MediaCleanupOutcome.StillReferenced)) return AccountDeletionStageOutcome.Unavailable;
            }

            if (needsExternalFence && (drain is null || !await drain.ConfirmAsync(subject, token)))
                return AccountDeletionStageOutcome.Unavailable;

            var marked = await plans.UpdateOneAsync(id, Builders<BsonDocument>.Update.Set("completed", true)
                .Set("completedAt", clock.GetUtcNow().UtcDateTime), cancellationToken: token);
            return marked.IsAcknowledged && marked.MatchedCount == 1
                ? AccountDeletionStageOutcome.ReadyForFinalVerification : AccountDeletionStageOutcome.Unavailable;
        }
        catch (Exception ex) when (ex is MongoException or BsonException or InvalidOperationException or FormatException
            or TimeoutException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
        { return AccountDeletionStageOutcome.Unavailable; }
    }

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
}
