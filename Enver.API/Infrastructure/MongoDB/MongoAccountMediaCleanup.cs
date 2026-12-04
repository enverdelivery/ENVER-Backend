using Enver.API.Configuration;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

// The caller must retain this plan across retries, including after confirmed reservation removal.
// It is not an API input and must not be logged or exposed to callers outside the purge workflow.
internal sealed class MongoAccountMediaCleanup(IMongoDatabase database, MongoDbOptions options,
    IAccountMediaVersionCleanup storage, TimeProvider clock)
{
    internal sealed record Candidate(Guid Id, BsonDocument? Reservation);
    internal sealed record Plan(Guid Subject, IReadOnlyList<Candidate> Candidates);
    private readonly IMongoDatabase consistent = database.WithReadPreference(ReadPreference.Primary)
        .WithReadConcern(ReadConcern.Majority).WithWriteConcern(WriteConcern.WMajority);
    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
    private static readonly BsonDocument ReservationFields = new()
    {
        { "_id", 1 }, { "ownerId", 1 }, { "objectKey", 1 }, { "contentType", 1 }, { "uploadExpiresAt", 1 }, { "finalKey", 1 },
        { MongoMediaReservationStore.Managed, 1 }
    };
    private static readonly FilterDefinition<BsonDocument> WritesClosed =
        Closed(MongoMediaReservationStore.CopyAttempt) & Closed(MongoMediaReservationStore.UploadAttempt);
    private static FilterDefinition<BsonDocument> Closed(string field) =>
        Builders<BsonDocument>.Filter.Exists(field, false) | Builders<BsonDocument>.Filter.In(field + ".state",
            new[] { MongoMediaReservationStore.CopyCompleted, MongoMediaReservationStore.CopyRejected });

    private static bool IsManagedBySubject(Guid subject, Candidate candidate) => candidate.Reservation is { } row &&
        row.GetValue(MongoMediaReservationStore.Managed, false).Equals(BsonBoolean.True) &&
        row.GetValue("ownerId", BsonNull.Value).Equals(Uuid(subject));

    internal async Task<bool> ConfirmExternalFenceAsync(Plan plan, IAccountDeletionDrain? drain, CancellationToken token)
    {
        if (token.IsCancellationRequested) return false;
        var targets = new List<AccountDeletionDrainTarget>();
        foreach (var candidate in plan.Candidates)
        {
            if (IsManagedBySubject(plan.Subject, candidate)) continue;
            if (drain is null || ValidatedKeys(candidate.Id, candidate.Reservation) is not [var staging, var final])
                return false;
            // The legacy production writer omitted this field; the managed endpoint always writes true.
            // Ambiguous markers and other actors are never covered by the DEV exception.
            var row = candidate.Reservation!;
            targets.Add(new(staging, final, !row.Contains(MongoMediaReservationStore.Managed) &&
                row["ownerId"].Equals(Uuid(plan.Subject))));
        }
        if (targets.Count == 0) return !token.IsCancellationRequested;
        var decision = await drain!.EvaluateAsync(plan.Subject, targets.AsReadOnly(), token);
        return !token.IsCancellationRequested && (decision == AccountDeletionDrainDecision.Confirmed ||
            decision == AccountDeletionDrainDecision.AcceptedLegacyMigrationRisk && targets.All(x => x.IsOwnedLegacyReservation));
    }

    // Call only with the committed inventory from 009, before any cleanup. No writes here.
    internal async Task<Plan?> PrepareAsync(Guid subject, SharedAccountPurgeResult inventory, bool drainConfirmed, CancellationToken token)
    {
        if (!drainConfirmed || subject == Guid.Empty) return null;
        try
        {
            if (!await IsLockedAsync(subject, token)) return null;
            return await CaptureAsync(subject, inventory, null, token);
        }
        catch (Exception ex) when (DependencyFailure(ex)) { return null; }
    }

    internal async Task<bool> CanBeginPhysicalCleanupAsync(Plan plan, CancellationToken token)
    {
        foreach (var candidate in plan.Candidates)
        {
            if (await IsReferencedAsync(candidate.Id, token)) continue;
            var keys = ValidatedKeys(candidate.Id, candidate.Reservation);
            if (keys.Length != 0 && IsManagedBySubject(plan.Subject, candidate))
                await ReconcilePutAsync(plan.Subject, candidate.Id, keys[0], token);
            if (keys.Length == 0 ||
                !await ReservationIsClosedAsync(candidate, token)) return false;
        }
        return true;
    }

    private async Task ReconcilePutAsync(Guid subject, Guid id, string exactStagingKey, CancellationToken token)
    {
        if (storage is not IManagedUploadEvidence evidence) return;
        var field = MongoMediaReservationStore.UploadAttempt;
        var f = Builders<BsonDocument>.Filter;
        var started = f.And(Id(id), f.Eq("ownerId", Uuid(subject)), f.Eq("objectKey", exactStagingKey),
            f.Eq(MongoMediaReservationStore.Managed, true), f.Eq(field + ".state", MongoMediaReservationStore.CopyStarted));
        var row = await Reservations.Find(started).Project(new BsonDocument(field, 1)).FirstOrDefaultAsync(token);
        if (row is null || row[field] is not BsonDocument attempt || attempt.GetValue("id", BsonNull.Value) is not BsonBinaryData identity)
            return;
        var attemptId = identity.ToGuid(GuidRepresentation.Standard);
        if (attemptId == Guid.Empty || !await evidence.ConfirmCommittedAsync(exactStagingKey, attemptId, token)) return;
        await Reservations.UpdateOneAsync(started & f.Eq(field + ".id", identity),
            Builders<BsonDocument>.Update.Set(field + ".state", MongoMediaReservationStore.CopyCompleted), cancellationToken: token);
    }

    internal async Task<Plan> CaptureAsync(Guid subject, SharedAccountPurgeResult inventory, IClientSessionHandle? session, CancellationToken token)
    {
        var removed = inventory.RemovedMediaReferences.ToHashSet();
        var candidates = new List<Candidate>();
        foreach (var id in inventory.ExclusiveMediaCandidates.Concat(inventory.StillReferencedMedia).Concat(removed).Distinct())
        {
            var query = session is null ? Reservations.Find(Id(id)) : Reservations.Find(session, Id(id));
            var row = await query.Project(ReservationFields).FirstOrDefaultAsync(token);
            // A reservation owned by someone else is eligible only if 009 explicitly detached its evidence.
            if (row is not null && !removed.Contains(id) && !row.GetValue("ownerId", BsonNull.Value).Equals(Uuid(subject))) row = null;
            candidates.Add(new Candidate(id, row));
        }
        return new Plan(subject, candidates);
    }

    // The caller has blocked current writers and evaluated the external fence. In DEV the latter may
    // cover expired historical grants by policy rather than by proof of historical S3 termination.
    internal async Task<MediaCleanupOutcome> ExecuteAsync(Plan plan, Candidate candidate, bool drainConfirmed, CancellationToken token)
    {
        if (!drainConfirmed || !plan.Candidates.Contains(candidate)) return MediaCleanupOutcome.Unavailable;
        try
        {
            if (!await IsLockedAsync(plan.Subject, token)) return MediaCleanupOutcome.Unavailable;
            var initial = candidate.Reservation;
            var keys = ValidatedKeys(candidate.Id, initial);
            return await AccountMediaCleanup.ExecuteAsync(drainConfirmed,
                ct => IsReferencedAsync(candidate.Id, ct), ct => ReservationIsClosedAsync(candidate, ct), keys, storage,
                async ct =>
                {
                    // Compare the observed reservation. A retry after its removal rechecks both stable keys.
                    var deleted = await Reservations.DeleteOneAsync(Builders<BsonDocument>.Filter.And(initial!, WritesClosed), ct);
                    return deleted.DeletedCount == 1 || !await Reservations.Find(Id(candidate.Id)).AnyAsync(ct);
                }, token);
        }
        catch (Exception ex) when (DependencyFailure(ex)) { return MediaCleanupOutcome.Unavailable; }
    }

    private async Task<bool> IsReferencedAsync(Guid id, CancellationToken token)
    {
        var filter = MongoSharedAccountPurge.MediaReferences([Uuid(id)]);
        return await Rows(MongoOrderStore.CollectionName).Find(filter).AnyAsync(token) ||
            await Rows(MongoReportStore.CollectionName).Find(filter).AnyAsync(token);
    }

    private async Task<bool> ReservationIsClosedAsync(Candidate candidate, CancellationToken token)
    {
        var current = await Reservations.Find(Id(candidate.Id)).Project(ReservationFields).FirstOrDefaultAsync(token);
        return current is null || (current.Equals(candidate.Reservation) && await Reservations.Find(
            Builders<BsonDocument>.Filter.And(Id(candidate.Id), WritesClosed)).AnyAsync(token));
    }

    internal string[] ValidatedKeys(Guid id, BsonDocument? row)
    {
        if (id == Guid.Empty || row is null || !row["_id"].Equals(Uuid(id)) ||
            row.GetValue("ownerId", BsonNull.Value) is not BsonBinaryData owner ||
            row.GetValue("contentType", BsonNull.Value) is not BsonString mime || MediaPresignService.Extension(mime.Value) is not { } extension ||
            row.GetValue("objectKey", BsonNull.Value) is not BsonString staging ||
            row.GetValue("uploadExpiresAt", BsonNull.Value) is not BsonDateTime expires ||
            (!row.GetValue(MongoMediaReservationStore.Managed, false).Equals(BsonBoolean.True) && expires.ToUniversalTime() > clock.GetUtcNow().UtcDateTime))
            return [];
        var ownerId = owner.ToGuid(GuidRepresentation.Standard);
        var final = OrderMediaService.FinalKey(id);
        var storedFinal = row.GetValue("finalKey", BsonNull.Value);
        if (ownerId == Guid.Empty || staging.Value != OrderMediaService.StagingKey(ownerId, id, extension) ||
            (!storedFinal.IsBsonNull && !storedFinal.Equals(new BsonString(final)))) return [];
        return [staging.Value, final];
    }

    private Task<bool> IsLockedAsync(Guid subject, CancellationToken token) => consistent.GetCollection<UserDocument>(options.UsersCollectionName)
        .Find(x => x.Id == subject && x.Status == UserStatus.DeletionLocked).AnyAsync(token);
    private IMongoCollection<BsonDocument> Rows(string name) => consistent.GetCollection<BsonDocument>(name);
    private IMongoCollection<BsonDocument> Reservations => Rows(MongoMediaReservationStore.Reservations);
    private static BsonDocument Id(Guid id) => new("_id", Uuid(id));
    private static bool DependencyFailure(Exception ex) => ex is MongoException or BsonException or TimeoutException or OperationCanceledException or FormatException;
}
