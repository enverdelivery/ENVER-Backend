using System.Reflection;
using System.Text;
using System.Text.Json;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    private const string RewardBody = """{"incremento":"10.00"}""";

    [Theory]
    [InlineData("missing", 401)]
    [InlineData("invalid", 401)]
    [InlineData("expired", 401)]
    [InlineData("revoked", 401)]
    [InlineData("unverifiable", 503)]
    public async Task Reward_Bearer_policy_rejects_before_controller(string scenario, int status)
    {
        using var host = new Harness(s => s.AddControllers().AddApplicationPart(typeof(OrderRewardController).Assembly));
        var claims = host.Claims();
        claims["iat"] = Harness.Epoch - 1000;
        claims["exp"] = Harness.Epoch - 100;
        var token = scenario switch
        {
            "missing" => null, "invalid" => "invalid", "expired" => host.Sign(JsonSerializer.Serialize(claims)),
            _ => host.Issuer.Issue(Guid.NewGuid()).AccessToken!
        };
        if (scenario == "revoked") host.Store.Status = TokenRevocationReadStatus.Revoked;
        if (scenario == "unverifiable") host.Store.Status = TokenRevocationReadStatus.Unavailable;
        using var response = await RewardRequest(host, token, RewardPath(Guid.NewGuid()), Guid.NewGuid().ToString("D"));
        await host.AssertProblemAsync(response, status, token ?? "");
        host.AssertPrivate(token ?? "");
        Assert.Equal(0, host.Store.Writes);
    }

    [Fact]
    public async Task Reward_receipt_does_not_bypass_account_or_order_visibility()
    {
        var (order, owner, other, disabled) = RewardAccounts();
        var key = Guid.NewGuid().ToString("D");
        var writes = 0;
        using var host = RewardHost(order, owner, other, disabled, (method, args) => method.Name switch
        {
            "PrepareAsync" => Task.FromResult(true),
            "TryIncreaseAsync" when args[1] is Guid actor && actor == owner.Id => RewardStoreProbe.Result(method,
                ++writes == 1 ? "Applied" : "ReceiptExists", order with { Draft = order.Draft with { Amount = 30m } }, 10m),
            _ => throw new InvalidOperationException("Unexpected reward-store call")
        });
        var token = host.Issuer.Issue(owner.Id).AccessToken!;
        using var success = await RewardRequest(host, token, RewardPath(order.Id), key);
        Assert.Equal(200, (int)success.StatusCode);
        var stranger = host.Issuer.Issue(other.Id).AccessToken!;
        var hidden = await Problem(stranger, order.Id, 404, "not_found");
        var missing = await Problem(stranger, Guid.NewGuid(), 404, "not_found");
        Assert.Equal(missing, hidden);
        await Problem(host.Issuer.Issue(disabled.Id).AccessToken!, order.Id, 403, "forbidden");
        Assert.Equal(1, writes);
        host.AssertPrivate(token);
        host.AssertPrivate(key);

        async Task<string?> Problem(string bearer, Guid id, int status, string code)
        {
            using var result = await RewardRequest(host, bearer, RewardPath(id), key);
            return await AssertRewardProblem(result, status, code, [key, order.Id.ToString("D"), owner.Id.ToString("D"), bearer]);
        }
    }

    [Theory]
    [InlineData("malformed", 400, "validation_failed")]
    [InlineData("duplicate", 400, "validation_failed")]
    [InlineData("unknown", 400, "validation_failed")]
    [InlineData("owner", 400, "validation_failed")]
    [InlineData("user", 400, "validation_failed")]
    [InlineData("type", 400, "validation_failed")]
    [InlineData("oversized", 413, "payload_too_large")]
    [InlineData("uuid", 400, "validation_failed")]
    [InlineData("key", 400, "validation_failed")]
    [InlineData("query", 400, "validation_failed")]
    public async Task Reward_input_rejected_without_echo_or_store_access(string scenario, int status, string code)
    {
        var (order, owner, other, disabled) = RewardAccounts();
        using var host = RewardHost(order, owner, other, disabled, (_, _) => throw new InvalidOperationException("Unexpected reward-store call"));
        var token = host.Issuer.Issue(owner.Id).AccessToken!;
        var key = scenario == "key" ? Harness.SensitiveSentinel : Guid.NewGuid().ToString("D");
        var route = scenario == "uuid" ? "/api/v1/orders/bad-id/increase-reward" : RewardPath(order.Id);
        if (scenario == "query") route += "?ownerId=" + owner.Id.ToString("D");
        var body = scenario switch
        {
            "malformed" => "{", "duplicate" => """{"incremento":"10","incremento":"20"}""",
            "unknown" => """{"incremento":"10","unexpected":"synthetic"}""",
            "owner" => $$"""{"incremento":"10","ownerId":"{{owner.Id:D}}"}""",
            "user" => $$"""{"incremento":"10","userId":"{{owner.Id:D}}"}""",
            "type" => """{"incremento":10}""", "oversized" => "{\"incremento\":\"" + new string('9', 4096) + "\"}", _ => RewardBody
        };
        using var response = await RewardRequest(host, token, route, key, body);
        await AssertRewardProblem(response, status, code, [key, owner.Id.ToString("D"), token]);
        host.AssertPrivate(token);
    }

    private static async Task<string?> AssertRewardProblem(HttpResponseMessage response, int status, string code, string[] privateValues)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        var element = json.RootElement;
        Assert.Equal(code, element.GetProperty("code").GetString());
        Assert.Equal(response.Headers.GetValues("X-Correlation-ID").Single(), element.GetProperty("traceId").GetString());
        Assert.All(element.EnumerateObject(), p => Assert.Contains(p.Name, new[] { "type", "title", "status", "detail", "code", "traceId" }));
        foreach (var value in privateValues.Concat(["mongodb://", "stacktrace", "orderRewardUpdates", Harness.SensitiveSentinel]))
            Assert.DoesNotContain(value, body, StringComparison.OrdinalIgnoreCase);
        return element.GetProperty("detail").GetString();
    }

    private static Harness RewardHost(Order order, User owner, User other, User disabled, Func<MethodInfo, object?[], object> reward)
    {
        var data = new MediaOrderFixture(owner, other, disabled);
        var orders = (RewardStoreProbe)DispatchProxy.Create(typeof(IOrderStore), typeof(RewardStoreProbe));
        orders.Handle = (method, args) => method.Name == "FindOwnedAsync"
            ? Task.FromResult((Guid)args[0]! == order.Id && (Guid)args[1]! == owner.Id
                ? new OrderStoreResult<Order>(OrderStoreStatus.Confirmed, order) : new(OrderStoreStatus.Missing))
            : throw new NotSupportedException();
        var port = RewardStoreProbe.Create(); port.Handle = reward;
        return new Harness(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(OrderRewardController).Assembly);
            services.AddSingleton<IUserStore>(data);
            services.AddSingleton<IUserProfileStore>(new ProfileFixture());
            services.AddSingleton<IOrderStore>((IOrderStore)orders);
            services.AddSingleton<IOrderMediaReservations>(data);
            services.AddSingleton<IOrderMediaStorage>(data);
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<OrderMediaService>();
            services.AddSingleton<Enver.API.Features.ContentModeration.IOrderModerationStore>(data);
            new Enver.Testing.ModerationProviderFake().Register(services, enabled: false);
            services.AddScoped<Enver.API.Features.ContentModeration.OrderModeration>();
            services.AddScoped<OrderService>();
            services.AddScoped(sp => (OrderRewardService)Activator.CreateInstance(typeof(OrderRewardService), BindingFlags.Instance | BindingFlags.NonPublic,
                null, [orders, port, TimeProvider.System, sp.GetRequiredService<ILogger<OrderRewardService>>()], null)!);
        });
    }

    private static (Order, User, User, User) RewardAccounts()
    {
        var now = DateTime.UtcNow;
        var owner = User.Create("Fixture", "owner@uttt.edu.mx", Harness.SensitiveSentinel, now);
        return (new(Guid.NewGuid(), owner.Id, null, "Fixture", new(OrderCategory.Food, "Fixture", null, 20m,
            new("Local", null, null, null, null), DeliveryPreference.Now, null), "MXN", OrderStatus.Published, now, now, null),
            owner, User.Create("Other", "other@uttt.edu.mx", Harness.SensitiveSentinel, now),
            new User(Guid.NewGuid(), "Disabled", "disabled@uttt.edu.mx", Harness.SensitiveSentinel, UserStatus.Disabled, now, now));
    }

    private static string RewardPath(Guid id) => $"/api/v1/orders/{id:D}/increase-reward";
    private static Task<HttpResponseMessage> RewardRequest(Harness host, string? token, string path, string key, string body = RewardBody) =>
        host.SendAsync(token, path, HttpMethod.Post, new StringContent(body, Encoding.UTF8, "application/json"),
            r => r.Headers.TryAddWithoutValidation("Idempotency-Key", key));
}
