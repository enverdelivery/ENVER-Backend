using Enver.API.Composition;
using Enver.API.Controllers;
using Enver.API.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Enver.API.Security;

public sealed class AuthenticationAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    internal const int MediaIngressChallengeEvent = 7416;
    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult result)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (result.Succeeded) { await next(context); return; }
        if (context.Items.ContainsKey(RevocationAuthorizationHandler.OperationalFailureKey))
        { await ApiProblemDetails.TryWriteAsync(context, 503); return; }
        if (result.Challenged || result.AuthorizationFailure?.FailedRequirements.OfType<RevocationRequirement>().Any() == true
            || result.AuthorizationFailure?.FailCalled == true)
        {
            if (await ApiProblemDetails.TryWriteAsync(context, 401) && result.Challenged
                && context.Response.StatusCode == StatusCodes.Status401Unauthorized
                && HttpMethods.IsPost(context.Request.Method)
                && !context.Request.Headers.ContainsKey("Authorization")
                && !context.Request.Headers.ContainsKey(RequestContextMiddleware.CorrelationHeader)
                && context.RequestServices.GetService<IOptions<AuthenticationTransportOptions>>()?.Value.CloudFront.Enabled == true
                && context.Features.Get<AuthenticationOriginTrustContext>()?.VerifiedForwardedOrigin is not null
                && context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is { } action
                && action.ControllerTypeInfo.AsType() == typeof(MediaController)
                && action.MethodInfo.Name == nameof(MediaController.Presign)
                && RequestContextMiddleware.IsAllowedTraceId(context.TraceIdentifier))
            {
                context.RequestServices.GetRequiredService<ILogger<AuthenticationAuthorizationResultHandler>>()
                    .LogInformation(new EventId(MediaIngressChallengeEvent), "Media ingress challenge {TraceId}", context.TraceIdentifier);
            }
            return;
        }
        // Otros requisitos del recurso nunca se conceden por tener un JWT válido.
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
    }
}
