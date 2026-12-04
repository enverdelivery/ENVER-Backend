using System.Globalization;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.Controllers;

[ApiController]
[Authorize(Policy = AuthenticationPolicies.Normal)]
[Route("api/v1/users/me")]
public sealed class AccountDeletionController : ControllerBase
{
    [HttpDelete]
    public async Task Delete()
    {
        Response.Headers.CacheControl = "no-store";
        if (HttpContext.Features.Get<ValidatedJwtIdentity>() is not { } identity ||
            !Guid.TryParseExact(identity.Subject, "D", out var subject) || subject == Guid.Empty)
        { await ApiProblemDetails.TryWriteAsync(HttpContext, 401); return; }

        using var budget = new RequestBudget(2000, HttpContext.RequestAborted);
        try
        {
            if (Request.QueryString.HasValue || Request.ContentLength > 0 ||
                await Request.Body.ReadAsync(new byte[1].AsMemory(), budget.Token) != 0)
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 400); return; }

            var services = HttpContext.RequestServices;
            if (services.GetService<AccountDeletionBridge>() is not null)
            { await ApiProblemDetails.TryWriteAsync(HttpContext, 503); return; }

            var clock = services.GetRequiredService<TimeProvider>();
            if (!HttpContext.Items.ContainsKey(RevocationAuthorizationHandler.LockedDeletionRetryKey) &&
                (!long.TryParse(identity.Principal.FindFirst("iat")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var issued) ||
                issued < clock.GetUtcNow().ToUnixTimeSeconds() - 300))
            { await WriteProblemAsync(403, "Forbidden", "reauthentication_required", "Inicia sesión de nuevo."); return; }

            var result = await services.GetRequiredService<AccountDeletionService>().ExecuteAsync(subject, budget.Token);
            budget.ThrowIfCancellationRequested();
            switch (result)
            {
                case AccountDeletionOutcome.Completed: await ApiProblemDetails.TryWriteAsync(HttpContext, 204); break;
                case AccountDeletionOutcome.Missing: await ApiProblemDetails.TryWriteAsync(HttpContext, 401); break;
                case AccountDeletionOutcome.Forbidden:
                    await WriteProblemAsync(403, "Forbidden", "forbidden", "No se permite eliminar la cuenta."); break;
                case AccountDeletionOutcome.ActiveDelivery:
                    await WriteProblemAsync(409, "Conflict", "active_delivery_conflict", "No se permite eliminar la cuenta durante una entrega activa."); break;
                default: await ApiProblemDetails.TryWriteAsync(HttpContext, 503); break;
            }
        }
        catch (OperationCanceledException) when (budget.Cause != BudgetCancellationCause.None)
        { if (!HttpContext.RequestAborted.IsCancellationRequested) await ApiProblemDetails.TryWriteAsync(HttpContext, 503); }
        catch (Exception ex) when (ex is MongoException or TimeoutException or FormatException or BsonSerializationException)
        { await ApiProblemDetails.TryWriteAsync(HttpContext, 503); }
    }

    private Task WriteProblemAsync(int status, string title, string code, string detail)
    {
        Response.StatusCode = status;
        var problem = new ProblemDetails { Type = "about:blank", Status = status, Title = title, Detail = detail };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = RequestContextMiddleware.GetOrCreateTraceId(HttpContext);
        return Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json",
            cancellationToken: HttpContext.RequestAborted);
    }
}
