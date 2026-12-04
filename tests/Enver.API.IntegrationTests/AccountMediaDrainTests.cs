using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountMediaDrainTests(AuthenticationDependenciesFixture fixture)
{
    [Fact]
    public Task Managed_put_and_lock_have_exactly_one_admission_boundary() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var store = new MongoMediaReservationStore(scope.Database, scope.Options);
        for (var i = 0; i < 5; i++)
        {
            var owner = Guid.NewGuid(); var id = Guid.NewGuid();
            var now = DateTime.UtcNow.AddSeconds(-1);
            using var budget = new RequestBudget(15000, ct);
            await scope.Users.InsertOneAsync(new UserDocument(owner, "Fixture", $"{owner:N}@example.test", "fixture", UserStatus.Active, now, now), cancellationToken: ct);
            var staging = OrderMediaService.StagingKey(owner, id, "jpg");
            Assert.True(await store.ReserveAsync(new(id, owner, staging, "image/jpeg", MediaStatus.Pending, now, now.AddMinutes(5), true), budget));
            var versions = new AccountMediaCleanupIntegrationTests.VersionedStorage();
            var storage = new PutStorage(versions);
            var managed = new ManagedMediaUpload(store, store, storage, TimeProvider.System);
            var coordinator = new MongoAccountDeletionCoordinator(scope.Database, scope.Options, versions, TimeProvider.System);
            using var body = new MemoryStream([1]);
            if (i is 1 or 4)
            {
                Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await coordinator.ExecuteAsync(owner, ct));
                Assert.Equal(403, await managed.ExecuteAsync(owner, id, "image/jpeg", body, 1, budget));
                Assert.False(storage.Started.Task.IsCompleted);
                continue;
            }

            var pending = managed.ExecuteAsync(owner, id, "image/jpeg", body, 1, budget);
            var outcome = i switch { 0 => MediaCopyOutcome.Completed, 2 => MediaCopyOutcome.Rejected, _ => MediaCopyOutcome.Unknown };
            try
            {
                await storage.Started.Task.WaitAsync(ct);
                Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(owner, ct));
                Assert.Empty(versions.Calls);
            }
            finally { storage.Result.TrySetResult(outcome); }
            Assert.Equal(outcome == MediaCopyOutcome.Completed ? 200 : 503, await pending);
            Assert.Equal(outcome == MediaCopyOutcome.Unknown ? AccountDeletionStageOutcome.Unavailable : AccountDeletionStageOutcome.ReadyForFinalVerification,
                await coordinator.ExecuteAsync(owner, ct));
            if (outcome == MediaCopyOutcome.Unknown)
            {
                Assert.Empty(versions.Calls);
                versions.CommittedAttempts[staging] = Guid.NewGuid();
                Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(owner, ct));
                Assert.Empty(versions.Calls);
                versions.CommittedAttempts[staging] = storage.Attempt;
                versions.Versions[staging] = ["committed-with-lost-response"];
                Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await coordinator.ExecuteAsync(owner, ct));
                Assert.Empty(versions.Versions[staging]);
            }
            else Assert.Contains(staging, versions.Calls);
            if (outcome == MediaCopyOutcome.Completed) Assert.Empty(versions.Versions[staging]);
        }
    });

    private sealed class PutStorage(AccountMediaCleanupIntegrationTests.VersionedStorage versions) : IManagedMediaStorage
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<MediaCopyOutcome> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Guid Attempt;
        public async Task<MediaCopyOutcome> PutAsync(string key, string mime, Stream content, long length, Guid attempt, CancellationToken token)
        {
            Attempt = attempt;
            Started.TrySetResult();
            var outcome = await Result.Task.WaitAsync(token);
            if (outcome == MediaCopyOutcome.Completed) versions.Versions[key] = ["uploaded"];
            return outcome;
        }
    }

    [Fact]
    public Task Lock_seals_new_admission_and_a_paused_promotion_but_retains_unpublished_staging() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var budget = new RequestBudget(22000, timeout.Token);
        var ct = budget.Token;
        var subject = Guid.NewGuid();
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddSeconds(-2) };
        var now = clock.Now.UtcDateTime;
        await scope.Users.InsertOneAsync(new UserDocument(subject, "Fixture", $"{subject:N}@example.test", "fixture", UserStatus.Active, now, now), cancellationToken: ct);
        var reservations = new MongoMediaReservationStore(scope.Database, scope.Options);
        var presign = new MediaPresignService(scope.Store, reservations,
            Options.Create(new MediaOptions { MaxReservationsPerWindow = 5, ReservationWindowMinutes = 10 }), clock);
        // Synthetic legacy grant: the production reservation endpoint no longer issues these.
        var id = Guid.NewGuid();
        var staging = OrderMediaService.StagingKey(subject, id, "jpg");
        Assert.True(await reservations.ReserveAsync(new(id, subject, staging, "image/jpeg", MediaStatus.Pending, now, now.AddMinutes(5)), budget));
        clock.Now = clock.Now.AddSeconds(1); // Mongo timestamps have millisecond precision.
        var storage = new PromotionStorage(staging);
        var promotion = new OrderMediaService(reservations, storage, clock);
        var result = promotion.PrepareAsync(subject, id, Guid.NewGuid(), "fixture", budget);
        try
        {
            await storage.Arrived.Task.WaitAsync(ct);
            var accounts = new MongoAccountDeletionStore(scope.Database, scope.Options);
            Assert.Equal(MongoAccountDeletionStore.Admission.Locked, await accounts.TryLockAsync(subject, ct));
            Assert.Equal(403, (await presign.IssueAsync(subject, "image/jpeg", budget)).Status);
            Assert.False(await reservations.ReserveAsync(new(Guid.NewGuid(), subject, staging, "image/jpeg", MediaStatus.Pending, now, now.AddMinutes(5)), budget));
        }
        finally { storage.Release.TrySetResult(); }
        Assert.Equal(MediaAttachment.NotUsable, await result);
        Assert.Equal(0, storage.Copies);
        Assert.Equal(1, await Rows(MongoMediaReservationStore.Reservations).CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty, cancellationToken: ct));
        Assert.False(await Rows(MongoOrderStore.CollectionName).Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(ct));
        Assert.False(await Rows(MongoReportStore.CollectionName).Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(ct));

        var versioned = new AccountMediaCleanupIntegrationTests.VersionedStorage();
        var plans = Rows(MongoAccountDeletionCoordinator.CollectionName);
        var coordinator = new MongoAccountDeletionCoordinator(scope.Database, scope.Options, versioned, clock);
        Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(subject, ct));
        var plan = await plans.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync(ct);
        var candidate = Assert.Single(plan["candidates"].AsBsonArray);
        Assert.Equal(staging, candidate["reservation"]["objectKey"].AsString);
        Assert.Equal(id, candidate["id"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        Assert.Empty(versioned.Calls);

        var attested = new MongoAccountDeletionCoordinator(scope.Database, scope.Options, versioned, clock, new ObjectWritersQuiescent());
        Assert.Equal(AccountDeletionStageOutcome.Unavailable, await attested.ExecuteAsync(subject, ct));
        Assert.Empty(versioned.Calls); // Even empty storage is not evidence while the grant is live.
        versioned.Versions[staging] = ["late-staging"];
        clock.Now = clock.Now.AddSeconds(MediaPresignService.ExpiresIn + 1);
        Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(subject, ct));
        Assert.Empty(versioned.Calls); // Expiry is not evidence that a previously accepted POST ended.
        Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await attested.ExecuteAsync(subject, ct));
        Assert.Empty(versioned.Versions[staging]);
        Assert.Contains(OrderMediaService.FinalKey(id), versioned.Calls);
        Assert.Equal(UserStatus.DeletionLocked, (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);

        IMongoCollection<BsonDocument> Rows(string name) => scope.Database.GetCollection<BsonDocument>(name);
    });

    [Theory]
    [InlineData("completed")]
    [InlineData("rejected")]
    [InlineData("unknown")]
    public Task Physical_cleanup_waits_for_the_dispatched_copy_result(string resolution) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var budget = new RequestBudget(22000, timeout.Token);
        var ct = budget.Token;
        var subject = Guid.NewGuid(); var id = Guid.NewGuid();
        var clock = new Clock { Now = DateTimeOffset.UtcNow };
        var now = clock.Now.UtcDateTime;
        var staging = OrderMediaService.StagingKey(subject, id, "jpg");
        var final = OrderMediaService.FinalKey(id);
        await scope.Users.InsertOneAsync(new UserDocument(subject, "Fixture", $"{subject:N}@example.test", "fixture", UserStatus.Active, now, now), cancellationToken: ct);
        var store = new MongoMediaReservationStore(scope.Database, scope.Options);
        Assert.True(await store.ReserveAsync(new(id, subject, staging, "image/jpeg", MediaStatus.Pending, now.AddSeconds(-1), now.AddMinutes(5)), budget));
        var versions = new AccountMediaCleanupIntegrationTests.VersionedStorage();
        var storage = new PromotionStorage(staging) { PauseCopy = true };
        storage.Release.TrySetResult();
        var promotion = new OrderMediaService(store, storage, clock).PrepareAsync(subject, id, Guid.NewGuid(), "fixture", budget);
        var coordinator = new MongoAccountDeletionCoordinator(scope.Database, scope.Options, versions, clock, new ObjectWritersQuiescent());
        var reservations = scope.Database.GetCollection<BsonDocument>(MongoMediaReservationStore.Reservations);
        var plans = scope.Database.GetCollection<BsonDocument>(MongoAccountDeletionCoordinator.CollectionName);
        try
        {
            await storage.Dispatched.Task.WaitAsync(ct);
            Assert.Equal("started", (await reservations.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync(ct))["copyAttempt"]["state"].AsString);
            clock.Now = clock.Now.AddMinutes(6);
            Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(subject, ct));
            Assert.False((await plans.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync(ct))["completed"].AsBoolean);
            Assert.Empty(versions.Calls);
            if (resolution == "completed") versions.Versions[final] = ["late-final"];
        }
        finally
        {
            storage.CopyResult.TrySetResult(resolution switch
            {
                "completed" => MediaCopyOutcome.Completed, "rejected" => MediaCopyOutcome.Rejected, _ => MediaCopyOutcome.Unknown
            });
        }
        Assert.NotEqual(MediaAttachment.Ready, await promotion);
        var persisted = await reservations.Find(FilterDefinition<BsonDocument>.Empty).SingleAsync(ct);
        Assert.Equal(resolution == "unknown" ? "started" : resolution, persisted["copyAttempt"]["state"].AsString);
        if (resolution == "unknown")
        {
            Assert.Equal(AccountDeletionStageOutcome.Unavailable, await coordinator.ExecuteAsync(subject, ct));
            Assert.Empty(versions.Calls);
            Assert.True(await reservations.Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(ct));
        }
        else
        {
            Assert.Equal(AccountDeletionStageOutcome.ReadyForFinalVerification, await coordinator.ExecuteAsync(subject, ct));
            Assert.Contains(final, versions.Calls);
            Assert.False(await reservations.Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(ct));
            if (resolution == "completed") Assert.Empty(versions.Versions[final]);
        }
        Assert.Equal(UserStatus.DeletionLocked, (await scope.Users.Find(x => x.Id == subject).SingleAsync(ct)).Status);
    });

    private sealed class ObjectWritersQuiescent : IAccountDeletionDrain
    {
        public Task<AccountDeletionDrainDecision> EvaluateAsync(Guid subject, IReadOnlyList<AccountDeletionDrainTarget> targets,
            CancellationToken token) => Task.FromResult(AccountDeletionDrainDecision.Confirmed);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Signer : IMediaUploadSigner
    {
        public int Calls;
        public Task<SignedMediaUpload?> SignAsync(MediaReservation reservation, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<SignedMediaUpload?>(new("https://media.invalid/", new Dictionary<string, string>()));
        }
    }

    private sealed class PromotionStorage(string staging) : IOrderMediaStorage
    {
        public readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Dispatched = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<MediaCopyOutcome> CopyResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool PauseCopy;
        public int Copies;

        public async Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token)
        {
            if (key != staging) return (MediaLookup.Missing, null);
            Arrived.TrySetResult();
            await Release.Task.WaitAsync(token);
            return (MediaLookup.Found, new("image/jpeg", 20, "etag", null, null));
        }

        public Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
        {
            Copies++;
            Dispatched.TrySetResult();
            return PauseCopy ? CopyResult.Task.WaitAsync(token) : Task.FromResult(MediaCopyOutcome.Completed);
        }

        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token) => throw new NotSupportedException();
    }
}
