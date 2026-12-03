using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    private const string PaymentOwn = "/api/v1/users/me/rescuer-payment-details";

    [Fact]
    public async Task Payment_details_require_normal_bearer_before_parsing_and_fail_closed_on_uncertain_revocation()
    {
        // No payment DI: no authentication denial can activate the payment controller.
        using var host = new Harness(services => services.AddControllers().AddApplicationPart(typeof(RescuerPaymentDetailsController).Assembly));
        var routes = new[] { (HttpMethod.Get, PaymentOwn), (HttpMethod.Put, PaymentOwn), (HttpMethod.Delete, PaymentOwn),
            (HttpMethod.Get, "/api/v1/orders/invalid/rescuer-payment-details") };
        var token = host.Issuer.Issue(Guid.NewGuid()).AccessToken!;
        host.Store.Status = TokenRevocationReadStatus.Revoked;
        foreach (var (method, path) in routes)
        foreach (var query in new[] { "", "?unexpected=1" })
        foreach (var presented in new[] { null, "invalid", token })
        {
            using var body = method == HttpMethod.Put ? new StringContent(new string('x', 4097), Encoding.UTF8, "text/plain") : null;
            using var response = await host.SendAsync(presented, path + query, method, body);
            await host.AssertProblemAsync(response, 401, presented ?? "");
        }
        host.Store.Status = TokenRevocationReadStatus.Unavailable;
        using var unavailable = await host.SendAsync(token, PaymentOwn + "?unexpected=1");
        await host.AssertProblemAsync(unavailable, 503, token);
        Assert.Equal(0, host.Store.Writes);
        host.AssertPrivate(token);
    }

    [Fact]
    public async Task Payment_query_rejection_preserves_precedence_and_never_calls_account_or_bank_storage()
    {
        const string holder = "Titular Sintetico";
        const string syntheticClabe = "000000000000012344";
        const string query = "?unexpected=synthetic-query";
        var dependencies = new PaymentDependencies();
        using var host = new Harness(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(RescuerPaymentDetailsController).Assembly);
            services.AddSingleton<IUserStore>(dependencies);
            services.AddSingleton<IRescuerPaymentDetailsStore>(dependencies);
            services.AddSingleton<IPaymentDetailsProtector>(new PaymentDetailsProtector(dependencies));
            services.AddScoped<RescuerPaymentDetailsService>();
        });
        var token = host.Issuer.Issue(dependencies.Owner).AccessToken!;
        var ownedRoutes = new[] { HttpMethod.Get, HttpMethod.Put, HttpMethod.Delete };
        var orderPath = $"/api/v1/orders/{Guid.NewGuid():D}/rescuer-payment-details";
        var routes = ownedRoutes.Select(method => (method, path: PaymentOwn)).Append((HttpMethod.Get, orderPath));

        foreach (var (method, path) in routes)
        foreach (var suffix in new[] { "", query })
        {
            using var response = await host.SendAsync(token, path + suffix, method);
            await host.AssertProblemAsync(response, 503, token);
        }
        Assert.Empty(dependencies.Calls);

        dependencies.HasKey = true;
        foreach (var (method, path) in routes)
        {
            using var response = await host.SendAsync(token, path + query, method);
            await AssertError(response, 400, "validation_failed");
        }
        Assert.Empty(dependencies.Calls);

        foreach (var method in ownedRoutes)
        {
            using var response = await host.SendAsync(token, PaymentOwn, method);
            await AssertError(response, 403, "forbidden");
        }
        Assert.Equal(new[] { "account", "account", "account" }, dependencies.Calls);
        dependencies.Calls.Clear();
        dependencies.AccountUnavailable = true;
        using (var response = await host.SendAsync(token, PaymentOwn))
            await host.AssertProblemAsync(response, 503, token);
        Assert.Equal("account", Assert.Single(dependencies.Calls));
        dependencies.Calls.Clear();
        dependencies.AccountUnavailable = false;
        dependencies.Active = true;

        using (var response = await host.SendAsync(token, PaymentOwn))
            await AssertError(response, 404, "not_found");
        using (var body = new StringContent(JsonSerializer.Serialize(new { titular = holder, clabe = syntheticClabe }),
            Encoding.UTF8, "application/json"))
        using (var response = await host.SendAsync(token, PaymentOwn, HttpMethod.Put, body))
            await AssertMasked(response);
        using (var response = await host.SendAsync(token, PaymentOwn))
            await AssertMasked(response);
        using (var response = await host.SendAsync(token, orderPath))
            await AssertError(response, 404, "not_found");
        using (var response = await host.SendAsync(token, PaymentOwn, HttpMethod.Delete))
        {
            Assert.Equal(204, (int)response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal(new[] { "account", "read", "account", "replace", "account", "read", "order", "account", "delete" },
            dependencies.Calls);
        host.AssertPrivate(token);

        static async Task AssertError(HttpResponseMessage response, int status, string code)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var payload = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(payload);
            Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain("synthetic-query", payload);
            Assert.DoesNotContain(syntheticClabe, payload);
        }

        static async Task AssertMasked(HttpResponseMessage response)
        {
            Assert.Equal(200, (int)response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(new[] { "clabeLast4", "titular" }, json.RootElement.EnumerateObject().Select(p => p.Name).Order().ToArray());
            Assert.Equal(holder, json.RootElement.GetProperty("titular").GetString());
            Assert.Equal(syntheticClabe[^4..], json.RootElement.GetProperty("clabeLast4").GetString());
        }
    }

    private sealed class PaymentDependencies : IUserStore, IRescuerPaymentDetailsStore, IPaymentDetailsKeys
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        private EncryptedPaymentDetails? row;
        public Guid Owner { get; } = Guid.NewGuid();
        public bool Active { get; set; }
        public bool HasKey { get; set; }
        public bool AccountUnavailable { get; set; }
        public List<string> Calls { get; } = [];
        public int? CurrentVersion => HasKey ? 1 : null;

        public bool TryGetKey(int version, out ReadOnlyMemory<byte> value)
        { value = HasKey && version == 1 ? key : default; return !value.IsEmpty; }

        public ValueTask<UserReadResult> FindByIdAsync(Guid id, RequestBudget budget)
        {
            Record("account", id);
            return ValueTask.FromResult(AccountUnavailable ? new UserReadResult(UserReadStatus.Unavailable) :
                new(UserReadStatus.Found, new User(id, "Cuenta de prueba", "fixture@example.test", Harness.SensitiveSentinel,
                    Active ? UserStatus.Active : UserStatus.Disabled, DateTime.UnixEpoch, DateTime.UnixEpoch)));
        }
        public Task<PaymentResult<EncryptedPaymentDetails>> ReadOwnAsync(Guid owner, RequestBudget budget)
        {
            Record("read", owner);
            return Task.FromResult(row is null ? new PaymentResult<EncryptedPaymentDetails>(PaymentStatus.Missing) :
                new(PaymentStatus.Confirmed, row));
        }
        public Task<PaymentResult<EncryptedPaymentDetails>> ReadForOrderAsync(Guid owner, Guid orderId, RequestBudget budget)
        {
            Record("order", owner);
            return Task.FromResult(new PaymentResult<EncryptedPaymentDetails>(PaymentStatus.Missing));
        }
        public Task<PaymentStatus> ReplaceAsync(EncryptedPaymentDetails value, RequestBudget budget)
        { Record("replace", value.Owner); row = value; return Task.FromResult(PaymentStatus.Confirmed); }
        public Task<PaymentStatus> DeleteAsync(Guid owner, RequestBudget budget)
        { Record("delete", owner); row = null; return Task.FromResult(PaymentStatus.Confirmed); }
        private void Record(string call, Guid id)
        { Assert.Equal(Owner, id); Calls.Add(call); }

        public ValueTask<UserReadResult> FindByNormalizedEmailAsync(string email, RequestBudget budget) => throw new NotSupportedException();
        public ValueTask<UserInsertResult> InsertAsync(User user, RequestBudget budget) => throw new NotSupportedException();
        public ValueTask<UserCredentialUpdateResult> CompareExchangePasswordHashAsync(Guid id, string expectedPasswordHash,
            UserStatus expectedStatus, string newPasswordHash, DateTime updatedAtUtc, RequestBudget budget) => throw new NotSupportedException();
    }
}
