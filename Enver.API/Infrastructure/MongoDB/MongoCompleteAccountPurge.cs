using Enver.API.Configuration;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Application;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

// The host composes this same finalizer with the real storage ports. Release and
// environment qualification are separate from the synchronous confirmation below.
internal sealed class MongoCompleteAccountPurge(IMongoDatabase database, MongoDbOptions options,
    IAccountMediaVersionCleanup cleanup, IAccountMediaVersionAbsence absence, TimeProvider clock,
    IAccountDeletionDrain? drain = null) : ICompleteAccountPurge
{
    private readonly MongoAccountDeletionCoordinator stages = new(database, options, cleanup, clock, drain);
    private readonly MongoAccountMediaCleanup media = new(database, options, cleanup, clock);
    private readonly MongoAccountDeletionStore accounts = new(database, options);
    private readonly MongoAccountWriteBoundary transactions = new(database, options);
    private readonly IMongoDatabase majority = database.WithReadPreference(ReadPreference.Primary)
        .WithReadConcern(ReadConcern.Majority).WithWriteConcern(WriteConcern.WMajority);
    private static readonly FilterDefinitionBuilder<BsonDocument> F = Builders<BsonDocument>.Filter;

    public async Task<AccountDeletionOutcome> ExecuteAsync(Guid subject, CancellationToken token)
    {
        var stage = await stages.ExecuteAsync(subject, token);
        return stage switch
        {
            AccountDeletionStageOutcome.ActiveDeliveryConflict => AccountDeletionOutcome.ActiveDelivery,
            AccountDeletionStageOutcome.Missing => AccountDeletionOutcome.Missing,
            AccountDeletionStageOutcome.Forbidden => AccountDeletionOutcome.Forbidden,
            AccountDeletionStageOutcome.ReadyForFinalVerification => await FinalizeAsync(subject, token),
            _ => AccountDeletionOutcome.Unavailable
        };
    }

    internal async Task<AccountDeletionOutcome> FinalizeAsync(Guid subject, CancellationToken token,
        Func<IClientSessionHandle, CancellationToken, Task>? commit = null)
    {
        if (subject == Guid.Empty) return AccountDeletionOutcome.Missing;
        try
        {
            var id = Uuid(subject);
            var checkpointId = F.Eq("_id", id);
            var plans = Rows(MongoAccountDeletionCoordinator.CollectionName);
            var checkpoint = await plans.Find(checkpointId).FirstOrDefaultAsync(token);
            if (checkpoint is null || !checkpoint.GetValue("completed", false).Equals(BsonBoolean.True) ||
                await accounts.ReadAccountAsync(subject, token) != DeletionAccountState.Locked)
                return AccountDeletionOutcome.Unavailable;

            var plan = MongoAccountDeletionCoordinator.ReadPlan(subject, checkpoint);
            var ids = plan.Candidates.Select(x => Uuid(x.Id)).ToArray();
            if (ids.Distinct().Count() != ids.Length) return AccountDeletionOutcome.Unavailable;

            // Do not trust the completed bit as ongoing proof, including on retry.
            if (!await media.ConfirmExternalFenceAsync(plan, drain, token)) return AccountDeletionOutcome.Unavailable;
            foreach (var candidate in plan.Candidates)
            {
                var keys = media.ValidatedKeys(candidate.Id, candidate.Reservation);
                if (keys.Length != 2) return AccountDeletionOutcome.Unavailable;
                // Read only. In particular, never delete an object that stage 010 preserved
                // because another document referenced it. Without classification it blocks closure.
                foreach (var key in keys)
                    if (!await absence.ConfirmAbsentAsync(key, token)) return AccountDeletionOutcome.Unavailable;
            }
            if (!await media.ConfirmExternalFenceAsync(plan, drain, token)) return AccountDeletionOutcome.Unavailable;

            var removed = await transactions.RunAsync(async (session, ct) =>
            {
                var current = await plans.Find(session, checkpointId).FirstOrDefaultAsync(ct);
                if (!checkpoint.Equals(current)) return false;

                foreach (var (collection, field) in MongoAccountDeletionStore.PrivateData)
                    if (await ExistsAsync(collection, F.Eq(field, id))) return false;

                var mediaReference = MongoSharedAccountPurge.MediaReferences(ids);
                if (await ExistsAsync(MongoOrderStore.CollectionName, MongoSharedAccountPurge.OrderIdentity(id)) ||
                    await ExistsAsync(MongoRatingStore.CollectionName, MongoSharedAccountPurge.RatingIdentity(id)) ||
                    await ExistsAsync(MongoReportStore.CollectionName, MongoSharedAccountPurge.ReportIdentity(id)) ||
                    await ExistsAsync(MongoMediaReservationStore.Reservations, F.Eq("ownerId", id)) ||
                    (ids.Length > 0 && (await ExistsAsync(MongoOrderStore.CollectionName, mediaReference) ||
                        await ExistsAsync(MongoReportStore.CollectionName, mediaReference) ||
                        await ExistsAsync(MongoMediaReservationStore.Reservations, F.In("_id", ids)))))
                    return false;

                // Receipts have no subject identifier. Stage 009 classifies them by
                // order in the same committed transaction that created this checkpoint.
                // Invalidating the subject needs no Valkey/Dynamo writes: the normal
                // authorization path denies missing users, including unenumerated JWTs.
                var users = majority.GetCollection<UserDocument>(options.UsersCollectionName);
                var locked = Builders<UserDocument>.Filter.Where(x => x.Id == subject && x.Status == UserStatus.DeletionLocked);
                var account = await users.DeleteOneAsync(session, locked, cancellationToken: ct);
                if (account.DeletedCount != 1) return false;
                var planDeletion = await plans.DeleteOneAsync(session, checkpointId, cancellationToken: ct);
                if (planDeletion.DeletedCount != 1)
                    throw new InvalidOperationException("Final checkpoint removal was not confirmed.");
                return true;

                Task<bool> ExistsAsync(string collection, FilterDefinition<BsonDocument> filter) =>
                    Rows(collection).Find(session, filter).AnyAsync(ct);
            }, token, commit: commit);

            // Never replay an uncertain commit. Even after ACK, confirm that missing
            // subject is visible at the same boundary used for JWT invalidation.
            return removed && !token.IsCancellationRequested &&
                await accounts.ReadAccountAsync(subject, token) == DeletionAccountState.Missing &&
                !await plans.Find(checkpointId).AnyAsync(token) && !token.IsCancellationRequested
                ? AccountDeletionOutcome.Completed : AccountDeletionOutcome.Unavailable;

        }
        catch (Exception ex) when (ex is MongoException or BsonException or InvalidOperationException or FormatException or
            KeyNotFoundException or InvalidCastException or TimeoutException or OperationCanceledException or IOException or HttpRequestException)
        { return AccountDeletionOutcome.Unavailable; }
    }

    private IMongoCollection<BsonDocument> Rows(string collection) => majority.GetCollection<BsonDocument>(collection);
    private static BsonBinaryData Uuid(Guid subject) => new(subject, GuidRepresentation.Standard);
}
