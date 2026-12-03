using System.Text;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    [Fact]
    public async Task Payment_details_require_normal_bearer_before_parsing_and_fail_closed_on_uncertain_revocation()
    {
        // No payment DI: no authentication denial can activate the payment controller.
        using var host = new Harness(services => services.AddControllers().AddApplicationPart(typeof(RescuerPaymentDetailsController).Assembly));
        const string own = "/api/v1/users/me/rescuer-payment-details";
        var routes = new[] { (HttpMethod.Get, own), (HttpMethod.Put, own), (HttpMethod.Delete, own),
            (HttpMethod.Get, "/api/v1/orders/invalid/rescuer-payment-details") };
        var token = host.Issuer.Issue(Guid.NewGuid()).AccessToken!;
        host.Store.Status = TokenRevocationReadStatus.Revoked;
        foreach (var (method, path) in routes)
        foreach (var presented in new[] { null, "invalid", token })
        {
            using var body = method == HttpMethod.Put ? new StringContent(new string('x', 4097), Encoding.UTF8, "text/plain") : null;
            using var response = await host.SendAsync(presented, path, method, body);
            await host.AssertProblemAsync(response, 401, presented ?? "");
        }
        host.Store.Status = TokenRevocationReadStatus.Unavailable;
        using var unavailable = await host.SendAsync(token, own);
        await host.AssertProblemAsync(unavailable, 503, token);
        Assert.Equal(0, host.Store.Writes);
        host.AssertPrivate(token);
    }
}
