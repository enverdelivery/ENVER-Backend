using Enver.API.Features.Orders.Core;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Reports;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionIntegrationTests(AuthenticationDependenciesFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Unknown_lock_commit_is_observed_without_replaying_the_write(bool committed) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var budget = new RequestBudget(10000, default);
        var token = budget.Token;
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await scope.Users.InsertOneAsync(new UserDocument(id, "Fixture", $"{id:N}@example.test", "fixture", UserStatus.Active, now, now),
            cancellationToken: token);
        var store = new MongoAccountDeletionStore(scope.Database, scope.Options);
        var writes = 0;
        var outcome = await store.TryLockAsync(id, token, commit: async (session, ct) =>
        {
            writes++;
            if (committed) await session.CommitTransactionAsync(ct);
            else await session.AbortTransactionAsync(ct);
            throw new TimeoutException();
        });
        Assert.Equal(1, writes);
        Assert.Equal(committed ? MongoAccountDeletionStore.Admission.Locked : MongoAccountDeletionStore.Admission.Unavailable, outcome);
        Assert.Equal(committed ? DeletionAccountState.Locked : DeletionAccountState.Active, await store.ReadAccountAsync(id, token));
    });

    [Fact]
    public Task Locked_subject_cannot_persist_enrollment_or_reward() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var budget = new RequestBudget(15000, default);
        var token = budget.Token;
        await Mongo026Evidence.WarmAsync(scope.Client);
        var locked = Guid.NewGuid(); var active = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await scope.Users.InsertManyAsync(new[] { locked, active }.Select(id => new UserDocument(id,
            "Fixture", $"{id:N}@example.test", "fixture", UserStatus.Active, now, now)), cancellationToken: token);
        var orders = new MongoOrderStore(scope.Database, scope.Options);
        var enrollment = new MongoRescuerEligibilityStore(scope.Database, scope.Options);
        var reward = new MongoOrderRewardStore(scope.Database, scope.Options);
        await enrollment.PrepareAsync(budget);
        Assert.True(await reward.PrepareAsync(budget));
        var lockedOrder = await SeedAsync(locked);
        var activeOrder = await SeedAsync(active);
        var key = Guid.NewGuid();
        var deletion = new MongoAccountDeletionStore(scope.Database, scope.Options);
        Assert.Equal(MongoAccountDeletionStore.Admission.Locked, await deletion.TryLockAsync(locked, token));
        Assert.NotEqual(GrantWriteStatus.Confirmed, await enrollment.InsertAsync(new(Guid.NewGuid(), locked, "academic-v1", "academic-policy-v1", now), budget));
        Assert.Equal(GrantReadStatus.Missing, (await enrollment.ReadAsync(locked, budget)).Status);
        Assert.Equal(0, await scope.Database.GetCollection<BsonDocument>(MongoRescuerEligibilityStore.Events)
            .CountDocumentsAsync(new BsonDocument("userId", Uuid(locked)), cancellationToken: token));
        Assert.Equal(GrantWriteStatus.Confirmed, await enrollment.InsertAsync(new(Guid.NewGuid(), active, "academic-v1", "academic-policy-v1", now), budget));
        Assert.NotEqual(OrderRewardStoreStatus.Applied, (await reward.TryIncreaseAsync(lockedOrder, locked, key, 1, now, budget)).Status);
        Assert.Equal(30, (await orders.FindOwnedAsync(lockedOrder, locked, budget)).Value!.Draft.Amount);
        Assert.Equal(0, await scope.Database.GetCollection<BsonDocument>(MongoOrderRewardStore.ReceiptsCollection)
            .CountDocumentsAsync(new BsonDocument("_id.orderId", Uuid(lockedOrder)), cancellationToken: token));
        Assert.Equal(OrderRewardStoreStatus.Applied, (await reward.TryIncreaseAsync(activeOrder, active, key, 1, now, budget)).Status);

        async Task<Guid> SeedAsync(Guid owner)
        {
            var order = new Order(Guid.NewGuid(), owner, null, "Fixture",
                new(OrderCategory.Food, "Item", null, 30, new("Room", null, null, null, null), DeliveryPreference.Now, null),
                Order.V1Currency, OrderStatus.Published, now, now, null);
            Assert.Equal(OrderStoreStatus.Confirmed, (await orders.InsertAsync(new(order, Guid.NewGuid(), "fixture"), budget)).Status);
            return order.Id;
        }
    });

    [Fact]
    public Task Locked_subject_cannot_persist_payment_or_report_but_an_active_subject_can() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var peer = new Mongo026Actor(scope);
        await Mongo026Evidence.WarmAsync(scope.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        using var budget = new RequestBudget(15000, default);
        var token = budget.Token;
        var subject = Guid.NewGuid(); var other = Guid.NewGuid(); var rescuer = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await scope.Users.InsertManyAsync(new[] { subject, other, rescuer }.Select(id => new UserDocument(id,
            "Synthetic", $"{id:N}@example.test", "fixture", UserStatus.Active, now, now)), cancellationToken: token);
        var payments = new MongoRescuerPaymentDetailsStore(peer.Database, scope.Options);
        var reports = new MongoReportStore(peer.Database, scope.Options);
        Assert.Equal(PaymentStatus.Confirmed, await payments.ReplaceAsync(Value(other), budget));
        Assert.True(await reports.EnsureIndexesAsync(budget));

        var deletion = new MongoAccountDeletionStore(scope.Database, scope.Options);
        Assert.Equal(MongoAccountDeletionStore.Admission.Locked, await deletion.TryLockAsync(subject, token));
        Assert.Equal(PaymentStatus.Forbidden, await payments.ReplaceAsync(Value(subject), budget));
        Assert.Equal(PaymentStatus.Missing, (await payments.ReadOwnAsync(subject, budget)).Status);
        var blocked = Sample(subject);
        Assert.NotEqual(ReportStoreStatus.Confirmed, await reports.InsertAsync(blocked, budget));
        Assert.Equal(ReportStoreStatus.Missing, (await reports.FindByAuthorAsync(blocked.Id, subject, budget)).Status);
        Assert.Equal(ReportStoreStatus.Confirmed, await reports.InsertAsync(Sample(other), budget));

        EncryptedPaymentDetails Value(Guid owner) => new(owner, 1, new byte[12], new byte[16], [1, 2]);
        Report Sample(Guid author) => new(Guid.NewGuid(), Guid.NewGuid(), author, rescuer, "otro", "fixture", null, now);
    });

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public Task Admission_and_Accept_share_a_write_boundary(bool acceptFirst, bool lockOwner) =>
        RunAcceptBoundaryAsync(acceptFirst, lockOwner, repetitions: 1);

    [Fact]
    public Task Accept_first_rescuer_lock_setup_and_race_pass_in_one_replica() =>
        RunAcceptBoundaryAsync(acceptFirst: true, lockOwner: false, repetitions: 5);

    [Fact]
    public Task Owner_lock_index_regression_gates_in_one_replica() =>
        RunAcceptBoundaryAsync(acceptFirst: true, lockOwner: true, repetitions: 5, indexGate: true);

    private Task RunAcceptBoundaryAsync(bool acceptFirst, bool lockOwner, int repetitions, bool indexGate = false) => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        var indexCommands = 0;
        var indexFailures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var indexAcks = new System.Collections.Concurrent.ConcurrentQueue<double>();
        using var peer = new Mongo026Actor(scope, output.WriteLine, traceIndexInitialization: true, traceTransactionOutcome: true,
            observeCommand: command =>
            {
                if (command.CommandName != "createIndexes") return;
                Interlocked.Increment(ref indexCommands);
                output.WriteLine($"createIndexes connectionId={command.ConnectionId} endpoint={command.ConnectionId.ServerId.EndPoint}");
                output.WriteLine("indexes=" + string.Join(",", command.Command["indexes"].AsBsonArray.Select(x => x["name"].AsString)));
            }, observeIndexFailure: indexFailures.Enqueue,
            observeIndexSuccess: command => indexAcks.Enqueue(command.Duration.TotalMilliseconds));
        await Mongo026Evidence.WarmAsync(scope.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        var writer = new MongoOrderStore(peer.Database, scope.Options);
        var deletion = new MongoAccountDeletionStore(scope.Database, scope.Options);
        if (indexGate)
        {
            output.WriteLine($"gate=health start {Topology()}");
            var health = peer.Database.GetCollection<BsonDocument>("account_deletion_index_health")
                .WithWriteConcern(WriteConcern.WMajority).WithReadConcern(ReadConcern.Majority)
                .WithReadPreference(ReadPreference.Primary);
            for (var iteration = 1; iteration <= 10; iteration++)
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    using var budget = new RequestBudget(15000, default);
                    await PingPrimaryAsync(budget.Token);
                    var id = Guid.NewGuid().ToString("N");
                    var filter = Builders<BsonDocument>.Filter.Eq("_id", id);
                    Assert.Null(await health.Find(filter).FirstOrDefaultAsync(budget.Token));
                    await health.InsertOneAsync(new BsonDocument("_id", id), cancellationToken: budget.Token);
                    Assert.NotNull(await health.Find(filter).FirstOrDefaultAsync(budget.Token));
                    output.WriteLine($"gate=health iteration={iteration} result=PASS elapsedMs={elapsed.Elapsed.TotalMilliseconds:F2}");
                }
                catch (Exception failure)
                {
                    output.WriteLine($"gate=health iteration={iteration} result=FAIL elapsedMs={elapsed.Elapsed.TotalMilliseconds:F2} {Topology()}");
                    RecordException(failure);
                    throw;
                }
            }

            // Exercise the actual driver's DDL via a fresh store. The first call builds
            // the indexes; the next nine verify the same definitions idempotently.
            for (var iteration = 1; iteration <= 10; iteration++)
            {
                using var budget = new RequestBudget(15000, default);
                await PingPrimaryAsync(budget.Token);
                output.WriteLine($"gate=probe iteration={iteration} ping=PASS primary=YES mode={(iteration == 1 ? "cold" : "existing")}");
                writer = new MongoOrderStore(peer.Database, scope.Options);
                await RunIterationAsync(iteration, setupOnly: true);
                Assert.Equal(iteration, indexCommands);
                Assert.True(indexAcks.TryDequeue(out var duration));
                output.WriteLine($"gate=probe iteration={iteration} result=PASS createIndexesMs={duration:F2}");
            }

            output.WriteLine("gate=setup-only fresh store; same fixture, replica and database");
            writer = new MongoOrderStore(peer.Database, scope.Options);
            for (var iteration = 1; iteration <= 10; iteration++)
                await RunIterationAsync(iteration, setupOnly: true);
            Assert.Equal(11, indexCommands);
            Assert.Empty(indexFailures);

            output.WriteLine("gate=directed-race reuse initialized store");
        }
        for (var iteration = 1; iteration <= repetitions; iteration++)
            await RunIterationAsync(iteration);
        if (indexGate)
        {
            Assert.Equal(11, indexCommands);
            Assert.Empty(indexFailures);
            output.WriteLine($"gate=complete createIndexes={indexCommands} {Topology()}");
        }

        async Task PingPrimaryAsync(CancellationToken token)
        {
            var ping = await peer.Client.GetDatabase("admin").RunCommandAsync<BsonDocument>(
                new BsonDocument("ping", 1), ReadPreference.Primary, token);
            Assert.Equal(1d, ping["ok"].ToDouble());
            Assert.Contains(peer.Client.Cluster.Description.Servers, server =>
                server.Type == MongoDB.Driver.Core.Servers.ServerType.ReplicaSetPrimary &&
                server.State == MongoDB.Driver.Core.Servers.ServerState.Connected);
        }

        string Topology()
        {
            var cluster = peer.Client.Cluster.Description;
            return $"{fixture.MongoLifecycleDiagnostic} cluster={cluster.Type}/{cluster.State} " +
                $"serverSelectionMs={peer.Client.Settings.ServerSelectionTimeout.TotalMilliseconds} " +
                $"socketMs={peer.Client.Settings.SocketTimeout.TotalMilliseconds} operationMs={scope.Options.OperationTimeoutMilliseconds} " +
                $"servers={string.Join(",", cluster.Servers.Select(s => $"{s.EndPoint}/{s.Type}/{s.State}/heartbeat:{s.HeartbeatException?.GetType().Name}"))}";
        }

        void RecordException(Exception failure)
        {
            for (Exception? cause = failure; cause is not null; cause = cause.InnerException)
            {
                output.WriteLine($"cause={cause.GetType().FullName} hresult={cause.HResult}");
                // Only transport diagnostics for the local synthetic fixture; never render
                // server write/command errors, which can contain document contents.
                if (cause is not (MongoConnectionException or TimeoutException or System.Net.Sockets.SocketException)) continue;
                var message = System.Text.RegularExpressions.Regex.Replace(cause.Message, @"mongodb(?:\+srv)?://\S+", "[mongo-uri]");
                var password = MongoUrl.Create(fixture.MongoConnectionString).Password;
                if (!string.IsNullOrEmpty(password))
                    message = message.Replace(password, "[redacted]", StringComparison.Ordinal)
                        .Replace(Uri.EscapeDataString(password), "[redacted]", StringComparison.Ordinal);
                output.WriteLine($"message={message}");
                if (cause is MongoConnectionException connection) output.WriteLine($"connectionId={connection.ConnectionId}");
                var stack = new System.Diagnostics.StackTrace(cause).GetFrames().Take(8)
                    .Select(frame => frame.GetMethod()).OfType<System.Reflection.MethodBase>()
                    .Select(method => $"{method.DeclaringType?.FullName}.{method.Name}");
                output.WriteLine($"stack={string.Join(" <- ", stack)}");
            }
        }

        async Task RunIterationAsync(int iteration, bool setupOnly = false)
        {
        using var budget = new RequestBudget(15000, default);
        var token = budget.Token;
        output.WriteLine($"iteration={iteration} phase=setup");
        var owner = Guid.NewGuid(); var rescuer = Guid.NewGuid();
        var subject = lockOwner ? owner : rescuer;
        var now = DateTime.UtcNow;
        await scope.Users.InsertManyAsync(new[] { owner, rescuer }.Select(id => new UserDocument(id,
            "Synthetic", $"{id:N}@example.test", "fixture", UserStatus.Active, now, now)), cancellationToken: token);
        var order = new Order(Guid.NewGuid(), owner, null, "Synthetic",
            new(OrderCategory.Food, "Item", null, 30, new("Room", null, null, null, null), DeliveryPreference.Now, null),
            Order.V1Currency, OrderStatus.Published, now, now, null);
        var setup = await writer.InsertAsync(new(order, Guid.NewGuid(), "fixture"), budget);
        output.WriteLine($"iteration={iteration} phase=setup orderStoreStatus={setup.Status}");
        UserStatus? ownerState = null, rescuerState = null;
        OrderStatus? orderState = null;
        try
        {
            var status = await scope.Users.Find(x => x.Id == owner || x.Id == rescuer)
                .Project(x => new { x.Id, x.Status }).ToListAsync(token);
            ownerState = status.SingleOrDefault(x => x.Id == owner)?.Status;
            rescuerState = status.SingleOrDefault(x => x.Id == rescuer)?.Status;
            var persistedSetup = await scope.Database.GetCollection<OrderDocument>(MongoOrderStore.CollectionName)
                .Find(x => x.Id == order.Id).Project(x => new { x.Status }).FirstOrDefaultAsync(token);
            orderState = persistedSetup?.Status;
            output.WriteLine($"iteration={iteration} setup owner={ownerState} rescuer={rescuerState} orderPersisted={persistedSetup is not null} orderState={orderState}");
        }
        catch (Exception ex) when (ex is MongoException or OperationCanceledException or TimeoutException)
        { output.WriteLine($"iteration={iteration} setup readback=unavailable exception={ex.GetType().Name}"); }
        if (setup.Status != OrderStoreStatus.Confirmed)
        {
            output.WriteLine($"setup diagnostic {Topology()}");
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.RootDirectory.FullName == Path.GetPathRoot(AppContext.BaseDirectory)))
                output.WriteLine($"setup diagnostic freeBytes={drive.AvailableFreeSpace}");
            foreach (var failure in indexFailures) RecordException(failure);
        }
        Assert.Equal(OrderStoreStatus.Confirmed, setup.Status);
        if (indexGate)
        {
            Assert.Equal(UserStatus.Active, ownerState);
            Assert.Equal(UserStatus.Active, rescuerState);
            Assert.Equal(OrderStatus.Published, orderState);
            Assert.Empty(indexFailures);
        }
        if (setupOnly)
        {
            output.WriteLine($"iteration={iteration} setup=PASS race=not-started");
            return;
        }
        output.WriteLine($"iteration={iteration} setup=PASS phase=logical");
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = deletion.TryLockAsync(subject, token, async ct =>
        {
            observed.TrySetResult();
            await release.Task.WaitAsync(ct);
        });
        await observed.Task.WaitAsync(token);
        if (!acceptFirst) release.SetResult();
        if (!acceptFirst) Assert.Equal(MongoAccountDeletionStore.Admission.Locked, await attempt);
        OrderStoreStatus accepted;
        try { accepted = (await writer.AdvanceDeliveryAsync(order.Id, rescuer, OrderDeliveryAction.Accept, now, budget)).Status; }
        finally { release.TrySetResult(); }
        Assert.Equal(acceptFirst ? OrderStoreStatus.Confirmed : OrderStoreStatus.Missing, accepted);
        var expected = acceptFirst ? MongoAccountDeletionStore.Admission.ActiveDelivery : MongoAccountDeletionStore.Admission.Locked;
        Assert.Equal(expected, await attempt);
        Assert.Equal(expected, await deletion.TryLockAsync(subject, token));
        Assert.Equal(acceptFirst, await deletion.HasActiveDeliveryAsync(subject, token));
        var persisted = (await writer.FindOwnedAsync(order.Id, owner, budget)).Value!;
        Assert.Equal(acceptFirst ? rescuer : (Guid?)null, persisted.RescuerId);
        if (!acceptFirst) Assert.Null(persisted.Delivery);
        if (!acceptFirst && lockOwner)
        {
            var newOrder = order with { Id = Guid.NewGuid() };
            Assert.NotEqual(OrderStoreStatus.Confirmed, (await writer.InsertAsync(new(newOrder, Guid.NewGuid(), "fixture"), budget)).Status);
            Assert.Equal(OrderStoreStatus.Missing, (await writer.FindOwnedAsync(newOrder.Id, owner, budget)).Status);
        }
        output.WriteLine($"iteration={iteration} logical=PASS accept={accepted} lock={expected}");
        }
    });

    [Fact]
    public Task Both_order_roles_are_checked_across_all_delivery_states() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var store = new MongoAccountDeletionStore(scope.Database, scope.Options);
        var orders = scope.Database.GetCollection<BsonDocument>("orders");
        var owner = Guid.NewGuid();
        var rescuer = Guid.NewGuid();
        var id = new BsonDocument("_id", Uuid(Guid.NewGuid()));
        await orders.InsertOneAsync(new BsonDocument(id) { { "ownerId", Uuid(owner) }, { "rescuerId", Uuid(rescuer) },
            { "status", (int)OrderStatus.Published } }, cancellationToken: token);
        foreach (var state in Enum.GetValues<OrderStatus>())
        {
            await orders.UpdateOneAsync(id, Builders<BsonDocument>.Update.Set("status", (int)state), cancellationToken: token);
            var active = state is OrderStatus.Accepted or OrderStatus.OnTheWay or OrderStatus.Arrived or OrderStatus.AwaitingConfirmation;
            Assert.Equal(active, await store.HasActiveDeliveryAsync(owner, token));
            Assert.Equal(active, await store.HasActiveDeliveryAsync(rescuer, token));
            Assert.False(await store.HasActiveDeliveryAsync(Guid.NewGuid(), token));
        }
    });

    [Fact]
    public Task Private_purge_is_subject_scoped_and_repeatable() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var store = new MongoAccountDeletionStore(scope.Database, scope.Options);
        var subject = Guid.NewGuid();
        var other = Guid.NewGuid();
        var now = DateTime.UtcNow;
        await scope.Users.InsertManyAsync(
            [new UserDocument(subject, "Fixture", $"{subject:N}@example.test", "fixture", UserStatus.Active, now, now),
             new UserDocument(other, "Fixture", $"{other:N}@example.test", "fixture", UserStatus.Active, now, now)],
            cancellationToken: token);
        var relations = new[] { ("userProfiles", "_id"), ("rescuerPaymentDetails", "_id"),
            ("rescuerEligibility", "_id"), ("rescuerEligibilityEvents", "userId") };
        foreach (var (name, field) in relations)
            await scope.Database.GetCollection<BsonDocument>(name).InsertManyAsync(
                [new BsonDocument(field, Uuid(subject)), new BsonDocument(field, Uuid(other))], cancellationToken: token);

        using var session = await scope.Client.StartSessionAsync(cancellationToken: token);
        session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, WriteConcern.WMajority));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PurgePrivateAsync(session, subject, token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PurgePrivateAsync(session, Guid.NewGuid(), token));
        await session.CommitTransactionAsync(token);
        foreach (var (name, field) in relations)
            Assert.Equal(1, await scope.Database.GetCollection<BsonDocument>(name)
                .CountDocumentsAsync(new BsonDocument(field, Uuid(subject)), cancellationToken: token));

        Assert.Equal(MongoAccountDeletionStore.Admission.Locked, await store.TryLockAsync(subject, token));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            session.StartTransaction(new TransactionOptions(ReadConcern.Snapshot, ReadPreference.Primary, WriteConcern.WMajority));
            await store.PurgePrivateAsync(session, subject, token);
            await session.CommitTransactionAsync(token);
        }

        foreach (var (name, field) in relations)
        {
            var rows = await scope.Database.GetCollection<BsonDocument>(name).Find(FilterDefinition<BsonDocument>.Empty).ToListAsync(token);
            Assert.Equal(Uuid(other), Assert.Single(rows)[field]);
        }
        Assert.Equal(DeletionAccountState.Locked, await store.ReadAccountAsync(subject, token));
        Assert.Equal(DeletionAccountState.Active, await store.ReadAccountAsync(other, token));
    });

    private static BsonBinaryData Uuid(Guid id) => new(id, GuidRepresentation.Standard);
}
