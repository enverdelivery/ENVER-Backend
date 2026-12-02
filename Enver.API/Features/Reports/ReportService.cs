using Enver.API.Features.Media;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.Reports;

public enum ReportOutcome { Ok, Created, Forbidden, NotFound, StateConflict, AlreadyExists, MediaNotUsable, Unavailable }
public sealed record ReportResult(ReportOutcome Outcome, ReportDetail? Detail = null);

public interface IReportEvidence
{
    Task<MediaAttachment> PrepareAsync(Guid orderId, Guid author, ReportInput input, RequestBudget budget);
    Task<(bool Verified, string? Url)> SignAsync(Report report, RequestBudget budget);
}

internal sealed class DisabledReportEvidence : IReportEvidence
{
    public Task<MediaAttachment> PrepareAsync(Guid orderId, Guid author, ReportInput input, RequestBudget budget) =>
        Task.FromResult(MediaAttachment.Unavailable);
    public Task<(bool Verified, string? Url)> SignAsync(Report report, RequestBudget budget) =>
        Task.FromResult<(bool, string?)>((false, null));
}

public sealed class ReportService(OrderService accounts, IOrderStore orders, IReportStore reports,
    IReportEvidence evidence, ReportCursor cursor, TimeProvider clock)
{
    public async Task<ReportResult> CreateAsync(Guid orderId, Guid author, ReportInput input, RequestBudget budget)
    {
        var auth = await CheckAccountAsync(author, budget);
        if (auth != ReportOutcome.Ok) return new(auth);

        var saved = await reports.FindByRelationAsync(orderId, author, budget);
        if (saved.Status is not (ReportStoreStatus.Confirmed or ReportStoreStatus.Missing)) return new(ReportOutcome.Unavailable);
        var (first, _) = await ReadOrderAsync(orderId, author, budget);
        if (first is ReportOutcome.Unavailable or ReportOutcome.NotFound) return new(first);
        if (saved.Status == ReportStoreStatus.Confirmed) return await ReplayAsync(saved, ReportOutcome.Unavailable);
        if (first != ReportOutcome.Ok) return await ReconcileAsync(first);

        if (!await reports.EnsureIndexesAsync(budget)) return new(ReportOutcome.Unavailable);
        if (input.MediaId is not null)
        {
            var media = await evidence.PrepareAsync(orderId, author, input, budget);
            if (media != MediaAttachment.Ready)
                return await ReconcileAsync(media switch
                {
                    MediaAttachment.NotFound => ReportOutcome.NotFound,
                    MediaAttachment.NotUsable => ReportOutcome.MediaNotUsable,
                    _ => ReportOutcome.Unavailable
                });
        }

        var (last, rescuer) = await ReadOrderAsync(orderId, author, budget);
        if (last != ReportOutcome.Ok) return await ReconcileAsync(last);
        budget.ThrowIfCancellationRequested();
        var now = DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds()).UtcDateTime;
        var report = new Report(Guid.NewGuid(), orderId, author, rescuer, input.Category, input.Description, input.MediaId, now);
        return await reports.InsertAsync(report, budget) == ReportStoreStatus.Confirmed
            ? await ProjectAsync(report, ReportOutcome.Created, budget)
            : await ReconcileAsync(ReportOutcome.Unavailable);

        async Task<ReportResult> ReconcileAsync(ReportOutcome ifAbsent)
        {
            if (budget.Cause != BudgetCancellationCause.None) return new(ReportOutcome.Unavailable);
            return await ReplayAsync(await reports.FindByRelationAsync(orderId, author, budget), ifAbsent);
        }

        async Task<ReportResult> ReplayAsync(ReportStoreResult<Report> read, ReportOutcome ifAbsent)
        {
            if (budget.Cause != BudgetCancellationCause.None) return new(ReportOutcome.Unavailable);
            if (read.Status == ReportStoreStatus.Missing) return new(ifAbsent);
            if (read.Status != ReportStoreStatus.Confirmed || read.Value is not { } winner ||
                winner.AuthorId != author || winner.OrderId != orderId) return new(ReportOutcome.Unavailable);
            return winner.Description is not null && winner.Description == input.Description &&
                winner.Category == input.Category && winner.MediaId == input.MediaId
                ? await ProjectAsync(winner, ReportOutcome.Ok, budget)
                : new(ReportOutcome.AlreadyExists);
        }
    }

    public async Task<ReportResult> GetAsync(Guid id, Guid author, RequestBudget budget)
    {
        var auth = await CheckAccountAsync(author, budget);
        if (auth != ReportOutcome.Ok) return new(auth);
        var result = await reports.FindByAuthorAsync(id, author, budget);
        return result switch
        {
            { Status: ReportStoreStatus.Missing } => new(ReportOutcome.NotFound),
            { Status: ReportStoreStatus.Confirmed, Value: { } row } when row.AuthorId == author && row.Id == id
                => await ProjectAsync(row, ReportOutcome.Ok, budget),
            _ => new(ReportOutcome.Unavailable)
        };
    }

    public async Task<(ReportOutcome Outcome, ReportPage? Page)> ListAsync(Guid author, ReportPosition? after, int limit, RequestBudget budget)
    {
        var auth = await CheckAccountAsync(author, budget);
        if (auth != ReportOutcome.Ok) return (auth, null);
        var result = await reports.ListAsync(author, after, limit + 1, budget);
        if (result.Status != ReportStoreStatus.Confirmed || result.Value is not { } rows) return (ReportOutcome.Unavailable, null);
        var items = rows.Take(limit).ToArray();
        var next = rows.Count > limit ? cursor.Encode(author, new(items[^1].CreatedAt, items[^1].Id)) : null;
        return (ReportOutcome.Ok, new(items, next));
    }

    private async Task<ReportOutcome> CheckAccountAsync(Guid author, RequestBudget budget)
    {
        var (status, account) = await accounts.AuthenticateAccountAsync(author, budget);
        return account is not null ? ReportOutcome.Ok : status == OrderOutcome.Forbidden ? ReportOutcome.Forbidden : ReportOutcome.Unavailable;
    }

    private async Task<(ReportOutcome Status, Guid Rescuer)> ReadOrderAsync(Guid id, Guid author, RequestBudget budget)
    {
        var read = await orders.FindOwnedAsync(id, author, budget);
        if (read.Status == OrderStoreStatus.Missing) return (ReportOutcome.NotFound, default);
        if (read.Status != OrderStoreStatus.Confirmed || read.Value is not { } order ||
            order.OwnerId != author || order.Id != id) return (ReportOutcome.Unavailable, default);
        return order.RescuerId is { } rescuer && rescuer != Guid.Empty && rescuer != author &&
            order.Status is OrderStatus.Accepted or OrderStatus.OnTheWay or OrderStatus.Arrived or OrderStatus.AwaitingConfirmation
            ? (ReportOutcome.Ok, rescuer) : (ReportOutcome.StateConflict, default);
    }

    private async Task<ReportResult> ProjectAsync(Report row, ReportOutcome outcome, RequestBudget budget)
    {
        budget.ThrowIfCancellationRequested();
        string? url = null;
        if (row.Description is not null && row.MediaId is not null)
        {
            var signed = await evidence.SignAsync(row, budget);
            if (!signed.Verified) return new(ReportOutcome.Unavailable);
            url = signed.Url;
        }
        budget.ThrowIfCancellationRequested();
        return new(outcome, new(row.Id, row.OrderId, row.Category, row.CreatedAt, row.Description, url));
    }
}
