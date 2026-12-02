using System.Text;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    [Fact]
    public async Task Reports_require_normal_bearer_before_body_validation_and_fail_closed()
    {
        // Sin servicios Reports: ninguna solicitud denegada debe activar el controlador.
        using var host = new Harness(services => services.AddControllers().AddApplicationPart(typeof(ReportsController).Assembly));
        var routes = new[] { (HttpMethod.Post, "/api/v1/orders/bad-id/reports"), (HttpMethod.Get, "/api/v1/users/me/reports"),
            (HttpMethod.Get, "/api/v1/reports/bad-id") };
        var valid = host.Issuer.Issue(Guid.NewGuid()).AccessToken!;
        host.Store.Status = TokenRevocationReadStatus.Revoked;
        foreach (var (method, path) in routes)
        foreach (var token in new[] { null, "invalid", valid })
        {
            using var body = method == HttpMethod.Post ? new StringContent(new string('x', 4097), Encoding.UTF8, "text/plain") : null;
            using var response = await host.SendAsync(token, path, method, body);
            await host.AssertProblemAsync(response, 401, token ?? "");
        }

        host.Store.Status = TokenRevocationReadStatus.Unavailable;
        using var unavailable = await host.SendAsync(valid, routes[0].Item2, HttpMethod.Post);
        await host.AssertProblemAsync(unavailable, 503, valid);
        Assert.Equal(0, host.Store.Writes);
        host.AssertPrivate(valid);
    }
}
