using Enver.API.Configuration;
using Enver.API.Features.Reports;
using Enver.API.Http;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Infrastructure.MongoDB;

public sealed class MongoReportStore(IMongoDatabase database, MongoDbOptions options) : IReportStore
{
    public const string CollectionName = "reports";
    private readonly IMongoCollection<ReportDocument> collection = database.GetCollection<ReportDocument>(CollectionName)
        .WithWriteConcern(new WriteConcern("majority", wTimeout: TimeSpan.FromMilliseconds(options.OperationTimeoutMilliseconds), journal: true))
        .WithReadConcern(ReadConcern.Majority).WithReadPreference(ReadPreference.Primary);
    private static readonly FilterDefinitionBuilder<ReportDocument> Filter = Builders<ReportDocument>.Filter;
    private static readonly SortDefinition<ReportDocument> Recent = Builders<ReportDocument>.Sort.Descending(x => x.CreatedAt).Descending(x => x.Id);
    private readonly SemaphoreSlim indexGate = new(1);
    private volatile bool indexesReady;
    private readonly MongoAccountWriteBoundary boundary = new(database, options);

    public async Task<bool> EnsureIndexesAsync(RequestBudget budget) => (await RunAsync<object>(async token =>
    {
        if (indexesReady) return this;
        await indexGate.WaitAsync(token);
        try
        {
            if (indexesReady) return this;
            var k = Builders<ReportDocument>.IndexKeys;
            await collection.Indexes.CreateManyAsync([
                new(k.Ascending(x => x.OrderId).Ascending(x => x.AuthorId), new() { Name = "report_relation", Unique = true }),
                new(k.Ascending(x => x.AuthorId).Descending(x => x.CreatedAt).Descending(x => x.Id), new() { Name = "report_history" }),
                new(k.Ascending(x => x.MediaId), new CreateIndexOptions<ReportDocument>
                    { Name = "report_media", Unique = true, PartialFilterExpression = Filter.Type(x => x.MediaId, BsonType.Binary) })
            ], cancellationToken: token);
            indexesReady = true;
            return this;
        }
        finally { indexGate.Release(); }
    }, budget)).Status == ReportStoreStatus.Confirmed;

    public async Task<ReportStoreStatus> InsertAsync(Report report, RequestBudget budget)
    {
        if (!indexesReady) return ReportStoreStatus.Unavailable;
        return (await RunAsync<Report>(token => boundary.RunAsync<Report?>(async (session, ct) =>
        {
            if (!await boundary.TouchAsync(session, [report.AuthorId, report.RescuerId], ct)) return null;
            await collection.InsertOneAsync(session, ReportDocument.From(report), cancellationToken: ct);
            return report;
        }, token), budget)).Status;
    }

    public Task<ReportStoreResult<Report>> FindByRelationAsync(Guid orderId, Guid authorId, RequestBudget budget) =>
        FindAsync(Filter.Eq(x => x.OrderId, orderId) & Filter.Eq(x => x.AuthorId, authorId), budget);

    public Task<ReportStoreResult<Report>> FindByAuthorAsync(Guid id, Guid authorId, RequestBudget budget) =>
        FindAsync(Filter.Eq(x => x.Id, id) & Filter.Eq(x => x.AuthorId, authorId), budget);

    private Task<ReportStoreResult<Report>> FindAsync(FilterDefinition<ReportDocument> filter, RequestBudget budget) =>
        RunAsync<Report>(async token => (await collection.Find(filter).FirstOrDefaultAsync(token))?.ToReport(), budget);

    public Task<ReportStoreResult<IReadOnlyList<ReportSummary>>> ListAsync(Guid authorId, ReportPosition? after, int take, RequestBudget budget) =>
        RunAsync<IReadOnlyList<ReportSummary>>(async token =>
        {
            var filter = Filter.Eq(x => x.AuthorId, authorId);
            if (after is { } position)
                filter &= Filter.Lt(x => x.CreatedAt, position.CreatedAt) |
                    (Filter.Eq(x => x.CreatedAt, position.CreatedAt) & Filter.Lt(x => x.Id, position.Id));
            return await collection.Find(filter).Sort(Recent).Limit(take)
                .Project(x => new ReportSummary(x.Id, x.OrderId, x.Category, x.CreatedAt)).ToListAsync(token);
        }, budget);

    private async Task<ReportStoreResult<T>> RunAsync<T>(Func<CancellationToken, Task<T?>> action, RequestBudget budget) where T : class
    {
        using var operation = budget.BeginDependency(options.OperationTimeoutMilliseconds);
        try
        {
            operation.ThrowIfCancellationRequested();
            var result = await action(operation.Token).WaitAsync(operation.Token);
            operation.ThrowIfCancellationRequested();
            return result is null ? new(ReportStoreStatus.Missing) : new(ReportStoreStatus.Confirmed, result);
        }
        catch (MongoWriteException ex) when (ex.WriteConcernError is null && ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        { return new(ReportStoreStatus.Duplicate); }
        catch (Exception ex) when (ex is MongoException or TimeoutException or OperationCanceledException or FormatException or BsonSerializationException)
        { return new(ReportStoreStatus.Unavailable); }
    }
}
