using System.Diagnostics;
using Enver.API.Features.Orders.Contracts;
using Enver.API.Features.Reports;
using Enver.API.Http;
using Enver.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Enver.API.Controllers;

[ApiController]
[Authorize(Policy = AuthenticationPolicies.Normal)]
public sealed class ReportsController(ReportService reports, ReportCursor cursor, ILogger<ReportsController> logger) : ControllerBase
{
    private enum Operation { Create, History, Detail }

    [HttpPost("/api/v1/orders/{id}/reports")]
    public Task Create([FromRoute] string id) => ExecuteAsync(Operation.Create, id);

    [HttpGet("/api/v1/users/me/reports")]
    public Task History() => ExecuteAsync(Operation.History);

    [HttpGet("/api/v1/reports/{id}")]
    public Task Detail([FromRoute] string id) => ExecuteAsync(Operation.Detail, id);

    private async Task ExecuteAsync(Operation operation, string? id = null)
    {
        Response.Headers.CacheControl = "no-store";
        var start = Stopwatch.GetTimestamp();
        using var budget = new RequestBudget(3000, HttpContext.RequestAborted);
        try
        {
            if (HttpContext.Features.Get<ValidatedJwtIdentity>() is not { } identity || !OrderInput.TryId(identity.Subject, out var author))
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 401); return; }
            if (operation != Operation.History && Request.Query.Count != 0)
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }

            if (operation != Operation.Create &&
                (Request.ContentLength > 0 || await Request.Body.ReadAsync(new byte[1], budget.Token) != 0))
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }

            if (operation == Operation.History)
            {
                if (!ReportInput.TryPage(Request.Query, cursor, author, out var limit, out var after))
                { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }
                var (outcome, page) = await reports.ListAsync(author, after, limit, budget);
                if (page is null) await WriteErrorAsync(outcome);
                else
                {
                    budget.ThrowIfCancellationRequested();
                    await Response.WriteAsJsonAsync(page, budget.Token);
                }
                return;
            }

            if (!OrderInput.TryId(id, out var resource))
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }
            ReportResult result;
            if (operation == Operation.Create)
            {
                var (status, input) = await ReportInput.ReadAsync(Request, budget.Token);
                if (input is null) { await ApiProblemDetails.TryWriteAsync(HttpContext, status); return; }
                result = await reports.CreateAsync(resource, author, input, budget);
            }
            else result = await reports.GetAsync(resource, author, budget);

            if (result.Detail is not { } detail) { await WriteErrorAsync(result.Outcome); return; }
            budget.ThrowIfCancellationRequested();
            if (result.Outcome == ReportOutcome.Created)
            {
                Response.StatusCode = 201;
                Response.Headers.Location = $"/api/v1/reports/{detail.Id:D}";
            }
            await Response.WriteAsJsonAsync(detail, budget.Token);
        }
        catch (OperationCanceledException) when (budget.Cause != BudgetCancellationCause.None)
        {
            if (!Response.HasStarted) Response.Headers.Remove("Location");
            if (budget.Cause != BudgetCancellationCause.Client) await ApiProblemDetails.TryWriteAsync(HttpContext, 503);
        }
        finally
        {
            logger.LogInformation("Reports {Action} {Status} {ElapsedMs} ms {TraceId}",
                operation, Response.StatusCode, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                RequestContextMiddleware.GetOrCreateTraceId(HttpContext));
        }
    }

    private async Task WriteErrorAsync(ReportOutcome outcome)
    {
        if (outcome == ReportOutcome.Unavailable) { await ApiProblemDetails.TryWriteAsync(HttpContext, 503); return; }
        if (Response.HasStarted || HttpContext.RequestAborted.IsCancellationRequested) return;
        var (status, title, code) = outcome switch
        {
            ReportOutcome.Forbidden => (403, "Forbidden", "forbidden"),
            ReportOutcome.NotFound => (404, "Not Found", "not_found"),
            ReportOutcome.StateConflict => (409, "Conflict", "order_state_conflict"),
            ReportOutcome.AlreadyExists => (409, "Conflict", "report_already_exists"),
            ReportOutcome.MediaNotUsable => (409, "Conflict", "media_not_usable"),
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        Response.StatusCode = status;
        var problem = new ProblemDetails { Type = "about:blank", Title = title, Status = status,
            Detail = status == 404 ? "No se encontró este recurso." : "No fue posible completar la operación." };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = RequestContextMiddleware.GetOrCreateTraceId(HttpContext);
        await Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: HttpContext.RequestAborted);
    }
}
