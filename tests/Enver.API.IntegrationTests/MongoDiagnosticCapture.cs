using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Configuration;
using MongoDB.Driver.Core.Events;
using MongoDB.Driver.Core.Servers;
using Enver.Testing;

namespace Enver.API.IntegrationTests;

// Local/CI test probe only. Samples are evidence of driver activity, not of test failure.
internal static class MongoDiagnosticCapture
{
    private static readonly string? PathToCapture = Environment.GetEnvironmentVariable("ENVER_TEST_MONGO_DIAGNOSTIC_PATH");
    private static bool Enabled => !string.IsNullOrWhiteSpace(PathToCapture) && Path.IsPathFullyQualified(PathToCapture);
    private static readonly object Gate = new();
    private static readonly ConcurrentDictionary<ClusterId, byte> Clusters = new();
    private static int created, disposed, hostsCreated, hostsDisposed, checkoutStarted, checkoutSucceeded, checkoutFailed, checkoutTimeout, opened, closed, selectionFailed, socketErrors, primary = -1;
    private static int unexpected;
    private static int samplerStarted;
    private static readonly long Started = Stopwatch.GetTimestamp();
    private static AuthenticationDependenciesFixture? fixture;
    private static int records;
    private static long lastBucket = -1;
    private static int categories;

    [ModuleInitializer]
    internal static void Enable()
    {
        if (!Enabled) return;
        AuthenticationDependenciesFixture.MongoDiagnosticReady = ready =>
        {
            Volatile.Write(ref fixture, ready);
            if (Interlocked.Exchange(ref samplerStarted, 1) == 0) _ = Task.Run(SamplePeriodicallyAsync);
        };
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception is MongoException) Record(Classify(e.Exception));
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Record(Category.NONE, final: true);
    }

    internal static async Task UnexpectedAsync(string phase)
    {
        if (!Enabled || Interlocked.Exchange(ref unexpected, 1) != 0) return;
        // Capture the counters before the probe. The server sample is subsequent, not atomic with the failure.
        Record(Category.UNKNOWN, phase: phase);
        await SampleAsync(phase);
    }

    private static async Task SamplePeriodicallyAsync()
    {
        for (var i = 0; i < 70; i++)
        {
            await SampleAsync("SERVER_SAMPLE");
            await Task.Delay(TimeSpan.FromSeconds(30));
        }
    }

    private static async Task SampleAsync(string phase)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var current = Volatile.Read(ref fixture);
            if (current is null) return;
            var text = await current.MongoDiagnosticSnapshotAsync(deadline.Token).WaitAsync(deadline.Token);
            if (text is null || text.Length > 4096) return;
            using var json = JsonDocument.Parse(text);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            long? Number(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt64(out var n) && n >= 0 ? n : null;
            var visible = root.TryGetProperty("primary", out var p) ? p.ValueKind : JsonValueKind.Null;
            Record(phase == "SERVER_SAMPLE" ? Category.NONE : Category.UNKNOWN, phase: phase, server: new ServerSnapshot(
                visible == JsonValueKind.True ? "YES" : visible == JsonValueKind.False ? "NO" : "UNKNOWN",
                Number("healthy"), Number("current"), Number("active"), Number("available"), Number("total")));
        }
        catch (Exception) { /* Missing snapshot is not a test failure; never emit exception contents. */ }
    }

    internal static void Attach(ClusterBuilder builder)
    {
        if (!Enabled) return;
        builder.Subscribe<ClusterDescriptionChangedEvent>(e =>
            Volatile.Write(ref primary, e.NewDescription.Servers.Any(s => s.Type == ServerType.ReplicaSetPrimary) ? 1 : 0));
        builder.Subscribe<ConnectionPoolCheckingOutConnectionEvent>(_ => Interlocked.Increment(ref checkoutStarted));
        builder.Subscribe<ConnectionPoolCheckedOutConnectionEvent>(_ => Interlocked.Increment(ref checkoutSucceeded));
        builder.Subscribe<ClusterSelectingServerFailedEvent>(_ =>
        {
            Interlocked.Increment(ref selectionFailed);
            Record(Category.SERVER_SELECTION);
        });
        builder.Subscribe<ConnectionPoolCheckingOutConnectionFailedEvent>(e =>
        {
            Interlocked.Increment(ref checkoutFailed);
            if (e.Exception is TimeoutException) Interlocked.Increment(ref checkoutTimeout);
            Record(Category.POOL_CHECKOUT);
        });
        builder.Subscribe<ConnectionOpenedEvent>(_ => Interlocked.Increment(ref opened));
        builder.Subscribe<ConnectionClosedEvent>(_ => Interlocked.Increment(ref closed));
        builder.Subscribe<CommandFailedEvent>(e => Record(Classify(e.Failure)));
    }

    internal static void Created(MongoClient client)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref created);
        Clusters.TryAdd(client.Cluster.ClusterId, 0);
    }

    internal static void Disposed() { if (Enabled) Interlocked.Increment(ref disposed); }
    internal static void HostCreated() { if (Enabled) Interlocked.Increment(ref hostsCreated); }
    internal static void HostDisposed() { if (Enabled) Interlocked.Increment(ref hostsDisposed); }

    private enum Category { NONE, SERVER_SELECTION, SOCKET, CONNECTION, POOL_CHECKOUT, OPERATION_TIMEOUT, WRITE_CONCERN, CANCELLATION, PRIMARY_UNAVAILABLE, UNKNOWN }

    private static Category Classify(Exception e) => e switch
    {
        MongoWriteConcernException => Category.WRITE_CONCERN,
        MongoWriteException { WriteConcernError: not null } => Category.WRITE_CONCERN,
        MongoCommandException { Code: 10107 or 13435 or 11602 or 189 } => Category.PRIMARY_UNAVAILABLE,
        MongoCommandException { Code: 50 } => Category.OPERATION_TIMEOUT,
        MongoConnectionException { InnerException: SocketException } or SocketException => Category.SOCKET,
        MongoConnectionException => Category.CONNECTION,
        OperationCanceledException => Category.CANCELLATION,
        _ => Category.UNKNOWN
    };

    private sealed record ServerSnapshot(string PRIMARY_VISIBLE, long? REPLICA_SET_HEALTHY_MEMBERS,
        long? SERVER_CONNECTIONS_CURRENT, long? SERVER_CONNECTIONS_ACTIVE,
        long? SERVER_CONNECTIONS_AVAILABLE, long? SERVER_CONNECTIONS_TOTAL_CREATED);

    private static void Record(Category category, bool final = false, string? phase = null, ServerSnapshot? server = null)
    {
        if (!Enabled) return;
        if (category == Category.SOCKET) Interlocked.Increment(ref socketErrors);
        lock (Gate)
        {
            var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var bucket = utc / 1000;
            if (lastBucket != bucket) { lastBucket = bucket; categories = 0; }
            var bit = 1 << (int)category;
            if (!final && phase is null && (records >= 4096 || (categories & bit) != 0)) return;
            categories |= bit;
            records++;
            try
            {
                File.AppendAllText(PathToCapture!, JsonSerializer.Serialize(new
                {
                    UTC_MS = utc, FINAL = final, ERROR_CATEGORY = category.ToString(),
                    PHASE = phase, ELAPSED_MS = (long)Stopwatch.GetElapsedTime(Started).TotalMilliseconds,
                    SERVER = server,
                    COVERAGE = "Mongo024IntegrationScope and Mongo026Actor for pool and lifetime; process-wide MongoException types",
                    PRIMARY_VISIBLE_LAST_CLUSTER_EVENT = Volatile.Read(ref primary) switch { 1 => "YES", 0 => "NO", _ => "UNKNOWN" },
                    MONGO_CLIENTS_CREATED = Volatile.Read(ref created), MONGO_CLIENTS_DISPOSED = Volatile.Read(ref disposed),
                    DISTINCT_CLUSTER_CONFIGURATIONS = Clusters.Count,
                    TEST_HOSTS_CREATED = Volatile.Read(ref hostsCreated), TEST_HOSTS_DISPOSED = Volatile.Read(ref hostsDisposed),
                    POOL_CHECKOUT_STARTED = Volatile.Read(ref checkoutStarted), POOL_CHECKOUT_FAILED = Volatile.Read(ref checkoutFailed),
                    POOL_CHECKOUT_SUCCEEDED = Volatile.Read(ref checkoutSucceeded), SERVER_SELECTION_FAILED = Volatile.Read(ref selectionFailed),
                    SOCKET_ERROR_OBSERVATIONS = Volatile.Read(ref socketErrors),
                    POOL_CHECKOUT_TIMEOUT = Volatile.Read(ref checkoutTimeout), CONNECTION_OPENED = Volatile.Read(ref opened),
                    CONNECTION_CLOSED = Volatile.Read(ref closed)
                }) + "\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
