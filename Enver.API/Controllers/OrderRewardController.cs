using System.Diagnostics;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Contracts;
using Enver.API.Http;
using Enver.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Enver.API.Controllers;

[ApiController]
[Authorize(Policy = AuthenticationPolicies.Normal)]
public sealed class OrderRewardController(OrderService orders, OrderRewardService rewards, OrderMediaService media,
    ILogger<OrderRewardController> logger) : ControllerBase
{
    [HttpPost(OrderRewardContract.Route)]
    public async Task Increase([FromRoute] string id)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "unconfirmed";
        Response.Headers.CacheControl = "no-store";
        using var budget = new RequestBudget(3000, HttpContext.RequestAborted);
        try
        {
            if (HttpContext.Features.Get<ValidatedJwtIdentity>() is not { } identity || !OrderInput.TryId(identity.Subject, out var actor))
            { await StandardError(401); return; }

            var (authorization, account) = await orders.AuthenticateAccountAsync(actor, budget);
            if (account is null)
            {
                if (authorization == OrderOutcome.Forbidden)
                    await ProblemAsync(403, "Forbidden", "forbidden", "No se permite acceder a este recurso.");
                else await StandardError(503);
                return;
            }

            var (error, input) = await OrderRewardInput.ReadAsync(Request, id, budget.Token);
            if (input is null) { await StandardError(error); return; }

            var result = await rewards.IncreaseAsync(account.Id, input, budget);
            if (result.Order is { } order)
            {
                var attachment = (await media.ReadVisibleAsync([order], actor, budget)).GetValueOrDefault(order.Id);
                if (attachment is null) order = order with { Draft = order.Draft with { MediaId = null } };
                budget.ThrowIfCancellationRequested();
                Response.StatusCode = OrderRewardContract.SuccessStatus;
                await Response.WriteAsJsonAsync(OrderRewardContract.Success(order, actor,
                    attachment?.ImageUrl), budget.Token);
                outcome = result.Outcome == OrderRewardOutcome.Replay ? "replay" : "applied";
                return;
            }

            switch (result.Outcome)
            {
                case OrderRewardOutcome.NotFound:
                    await ProblemAsync(404, "Not Found", "not_found", "No se encontró este recurso."); break;
                case OrderRewardOutcome.IdempotencyConflict:
                    await ConflictAsync(OrderRewardConflict.Idempotency, "La clave ya se usó con otros datos."); break;
                case OrderRewardOutcome.StateConflict:
                    await ConflictAsync(OrderRewardConflict.State, "El estado actual no permite aumentar la recompensa."); break;
                case OrderRewardOutcome.LimitExceeded:
                    await ConflictAsync(OrderRewardConflict.Limit, "El aumento excede el límite permitido."); break;
                default: await StandardError(503); break;
            }
        }
        catch (OperationCanceledException) when (budget.Cause != BudgetCancellationCause.None)
        { await StandardError(503); }
        finally
        {
            logger.LogInformation("increase-reward outcome={Outcome} elapsedMs={ElapsedMs}", outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        async Task StandardError(int status)
        {
            outcome = $"http_{status}";
            await ApiProblemDetails.TryWriteAsync(HttpContext, status);
        }

        Task ConflictAsync(OrderRewardConflict conflict, string detail)
        {
            var (status, code) = OrderRewardContract.Conflict(conflict);
            return ProblemAsync(status, "Conflict", code, detail);
        }

        async Task ProblemAsync(int status, string title, string code, string detail)
        {
            outcome = code;
            if (Response.HasStarted || HttpContext.RequestAborted.IsCancellationRequested) return;
            Response.StatusCode = status;
            var problem = new ProblemDetails { Type = "about:blank", Status = status, Title = title, Detail = detail };
            problem.Extensions["code"] = code;
            problem.Extensions["traceId"] = RequestContextMiddleware.GetOrCreateTraceId(HttpContext);
            await Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json", cancellationToken: HttpContext.RequestAborted);
        }
    }
}
