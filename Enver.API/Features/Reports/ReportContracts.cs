namespace Enver.API.Features.Reports;

public sealed record Report(Guid Id, Guid OrderId, Guid AuthorId, Guid RescuerId, string Category,
    string? Description, Guid? MediaId, DateTime CreatedAt);

public sealed record ReportSummary(Guid Id, Guid OrderId, string Category, DateTime CreatedAt);
public sealed record ReportDetail(Guid Id, Guid OrderId, string Category, DateTime CreatedAt, string? Description, string? ImageUrl);
public sealed record ReportPage(IReadOnlyList<ReportSummary> Items, string? NextCursor);
public sealed record ReportPosition(DateTime CreatedAt, Guid Id);
