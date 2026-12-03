using Enver.API.Features.Orders.Contracts;
using Enver.API.Features.Users.Application;
using Enver.API.Features.Users.Validation;
using Enver.API.Http;
using Enver.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Enver.API.Controllers;

[ApiController]
[Authorize(Policy = AuthenticationPolicies.Normal)]
[RescuerPaymentDetailsController.RejectQuery]
public sealed class RescuerPaymentDetailsController(RescuerPaymentDetailsService payments) : ControllerBase
{
    private const string Own = "/api/v1/users/me/rescuer-payment-details";
    private enum Operation { ReadOwn, Replace, Remove, ReadForOrder }

    // Apply the bank endpoint's HTTP contract to every action, after MVC model validation
    // and before dispatch. Rejected input must not read the account, order or bank store.
    [AttributeUsage(AttributeTargets.Class)]
    private sealed class RejectQueryAttribute : ActionFilterAttribute
    {
        public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            if (!context.HttpContext.Request.QueryString.HasValue)
            {
                await next();
                return;
            }

            var controller = (RescuerPaymentDetailsController)context.Controller;
            var status = controller.CheckIdentityAndKeys(out _);
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            context.Result = new EmptyResult();
            await ApiProblemDetails.TryWriteAsync(context.HttpContext, status ?? 400);
        }
    }

    private int? CheckIdentityAndKeys(out Guid subject)
    {
        subject = default;
        if (HttpContext.Features.Get<ValidatedJwtIdentity>() is not { } identity || !OrderInput.TryId(identity.Subject, out subject))
            return 401;
        return payments.Available ? null : 503;
    }

    [HttpGet(Own)]
    public Task GetOwn() => ExecuteAsync(Operation.ReadOwn);

    [HttpPut(Own)]
    public Task PutOwn() => ExecuteAsync(Operation.Replace);

    [HttpDelete(Own)]
    public Task DeleteOwn() => ExecuteAsync(Operation.Remove);

    [HttpGet("/api/v1/orders/{id}/rescuer-payment-details")]
    public Task GetForOrder([FromRoute] string id) => ExecuteAsync(Operation.ReadForOrder, id);

    private async Task ExecuteAsync(Operation operation, string? id = null)
    {
        Response.Headers.CacheControl = "no-store";
        using var budget = new RequestBudget(3000, HttpContext.RequestAborted);
        try
        {
            if (CheckIdentityAndKeys(out var subject) is { } errorStatus)
            { await ApiProblemDetails.TryWriteAsync(HttpContext, errorStatus); return; }

            if (operation != Operation.ReadForOrder)
            {
                var admitted = await payments.AuthorizeOwnAsync(subject, budget);
                if (admitted != PaymentStatus.Confirmed) { await ErrorAsync(admitted); return; }
            }

            if (operation != Operation.Replace && (Request.ContentLength > 0 ||
                await Request.Body.ReadAsync(new byte[1], budget.Token) != 0))
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }

            switch (operation)
            {
                case Operation.ReadOwn:
                    await ReplyAsync(await payments.ReadOwnAsync(subject, budget), budget);
                    break;
                case Operation.Replace:
                    var (error, pair) = await RescuerPaymentDetailsInput.ReadAsync(Request, budget.Token);
                    if (pair is null) await ApiProblemDetails.TryWriteAsync(HttpContext, error);
                    else await ReplyAsync(await payments.PutOwnAsync(subject, pair, budget), budget);
                    break;
                case Operation.Remove:
                    var deleted = await payments.DeleteOwnAsync(subject, budget);
                    budget.ThrowIfCancellationRequested();
                    if (deleted == PaymentStatus.Confirmed) await ApiProblemDetails.TryWriteAsync(HttpContext, 204);
                    else await ErrorAsync(deleted);
                    break;
                case Operation.ReadForOrder:
                    if (!OrderInput.TryId(id, out var order)) await ApiProblemDetails.TryWriteAsync(HttpContext, 400);
                    else await ReplyAsync(await payments.ReadForOrderAsync(subject, order, budget), budget);
                    break;
            }
        }
        catch (OperationCanceledException) when (budget.Cause != BudgetCancellationCause.None)
        {
            if (budget.Cause != BudgetCancellationCause.Client) await ApiProblemDetails.TryWriteAsync(HttpContext, 503);
        }
    }

    private async Task ReplyAsync<T>(PaymentResult<T> result, RequestBudget budget) where T : class
    {
        budget.ThrowIfCancellationRequested();
        if (result.Status == PaymentStatus.Confirmed && result.Value is { } value)
            await Response.WriteAsJsonAsync(value, budget.Token);
        else await ErrorAsync(result.Status);
    }

    private async Task ErrorAsync(PaymentStatus status)
    {
        if (status is not (PaymentStatus.Forbidden or PaymentStatus.Missing))
        { await ApiProblemDetails.TryWriteAsync(HttpContext, 503); return; }
        if (Response.HasStarted || HttpContext.RequestAborted.IsCancellationRequested) return;
        var forbidden = status == PaymentStatus.Forbidden;
        Response.StatusCode = forbidden ? 403 : 404;
        var body = new ProblemDetails
        {
            Type = "about:blank", Title = forbidden ? "Forbidden" : "Not Found", Status = Response.StatusCode,
            Detail = forbidden ? "No se permite acceder a este recurso." : "No se encontró este recurso."
        };
        body.Extensions["code"] = forbidden ? "forbidden" : "not_found";
        body.Extensions["traceId"] = RequestContextMiddleware.GetOrCreateTraceId(HttpContext);
        await Response.WriteAsJsonAsync(body, options: null, contentType: "application/problem+json", cancellationToken: HttpContext.RequestAborted);
    }
}
