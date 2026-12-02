using Enver.API.Http;

namespace Enver.API.Features.Reports;

public enum ReportStoreStatus { Confirmed, Missing, Duplicate, Unavailable }
public sealed record ReportStoreResult<T>(ReportStoreStatus Status, T? Value = null) where T : class;

public interface IReportStore
{
    Task<bool> EnsureIndexesAsync(RequestBudget budget);
    Task<ReportStoreStatus> InsertAsync(Report report, RequestBudget budget);
    Task<ReportStoreResult<Report>> FindByRelationAsync(Guid orderId, Guid authorId, RequestBudget budget);
    Task<ReportStoreResult<Report>> FindByAuthorAsync(Guid id, Guid authorId, RequestBudget budget);
    Task<ReportStoreResult<IReadOnlyList<ReportSummary>>> ListAsync(Guid authorId, ReportPosition? after, int take, RequestBudget budget);
}
