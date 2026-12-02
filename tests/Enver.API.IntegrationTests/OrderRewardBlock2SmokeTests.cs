using System.Reflection;
using System.Text;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Orders.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class OrderRewardBlock2SmokeTests(AuthenticationDependenciesFixture fixture)
{
    private const string Delta = """{"incremento":"10.00"}""";

    [Fact]
    public Task Http_contract_with_real_reward_store() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false);
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope, setup);
        var owner = await OrdersIntegrationTests.SeedAsync(scope, "reward-owner@uttt.edu.mx", setup);
        var other = await OrdersIntegrationTests.SeedAsync(scope, "reward-other@uttt.edu.mx", setup);
        var order = await CreateAsync(scope, owner.Token);
        var path = $"{OrdersIntegrationTests.Root}/{order:D}/increase-reward";
        var key = Guid.NewGuid().ToString("D");

        await Problem(null, path, key, Delta, 401, "authentication_failed");
        await Problem(owner.Token, $"{OrdersIntegrationTests.Root}/bad-id/increase-reward", key, Delta, 400, "validation_failed");
        await Problem(owner.Token, path, null, Delta, 400, "validation_failed");
        await Problem(owner.Token, path, Guid.Empty.ToString("D"), Delta, 400, "validation_failed");
        foreach (var invalid in new[] { "", "{", """{"incremento":"1","ownerId":"foreign"}""", """{"incremento":"1","incremento":"2"}""",
                     """{"incremento":"0"}""", """{"incremento":"-1"}""", """{"incremento":"1.001"}""" })
            await Problem(owner.Token, path, key, invalid, 400, "validation_failed");
        await Problem(owner.Token, path, key, Delta.PadRight(4097), 413, "payload_too_large");
        await Problem(owner.Token, path, key, Delta, 415, "unsupported_media_type", "text/plain");

        await Success(Delta, "Publicado");
        var now = DateTime.UtcNow;
        var disabled = new User(Guid.NewGuid(), "Fixture", "reward-disabled@uttt.edu.mx", "synthetic-not-for-login", UserStatus.Disabled, now, now);
        Assert.Equal(UserInsertStatus.Confirmed, (await scope.Services.GetRequiredService<IUserStore>().InsertAsync(disabled, setup)).Status);
        var disabledToken = scope.Services.GetRequiredService<IAccessTokenIssuer>().Issue(disabled.Id);
        Assert.Equal(AccessTokenIssueStatus.Issued, disabledToken.Status);
        await Problem(disabledToken.AccessToken, path, key, Delta, 403, "forbidden");
        await Problem(other.Token, path, key, """{"incremento":"11"}""", 404, "not_found");
        await Problem(other.Token, $"{OrdersIntegrationTests.Root}/{Guid.NewGuid():D}/increase-reward", key, Delta, 404, "not_found");
        await Success("""{"incremento":"010.0"}""", "Publicado");
        await Problem(owner.Token, path, key, """{"incremento":"11"}""", 409, "idempotency_conflict");
        await Problem(owner.Token, path, Guid.NewGuid().ToString("D"), """{"incremento":"99999.99"}""", 409, "reward_limit_exceeded");

        using var cancelled = await OrdersIntegrationTests.SendAsync(scope, owner.Token, HttpMethod.Post, $"{OrdersIntegrationTests.Root}/{order:D}/cancel");
        using var cancelledJson = await OrdersIntegrationTests.JsonAsync(cancelled, 200);
        await Success(Delta, "Cancelado");
        await Problem(owner.Token, path, Guid.NewGuid().ToString("D"), Delta, 409, "order_state_conflict");

        async Task Problem(string? token, string target, string? requestKey, string body, int status, string code, string media = "application/json")
        {
            using var response = await IncreaseAsync(scope, token, target, requestKey, body, media);
            await scope.AssertProblemAsync(response, status, code);
        }

        async Task Success(string body, string status)
        {
            using var response = await IncreaseAsync(scope, owner.Token, path, key, body);
            using var json = await OrdersIntegrationTests.JsonAsync(response, 200);
            Assert.Null(response.Headers.Location);
            Assert.Equal(order, json.RootElement.GetProperty("id").GetGuid());
            Assert.Equal("40.01", json.RootElement.GetProperty("cost").GetString());
            Assert.Equal(status, json.RootElement.GetProperty("status").GetString());
        }
    });

    [Fact]
    public Task Unknown_commit_without_receipt_reads_once_and_never_writes_again() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        // Sustituir sólo el puerto interno, sin ampliar la API de producción para la fixture.
        var port = typeof(OrderRewardService).Assembly.GetType("Enver.API.Features.Orders.Application.IOrderRewardStore", throwOnError: true)!;
        var proxy = (UncertainRewardStore)DispatchProxy.Create(port, typeof(UncertainRewardStore));
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: services => { services.RemoveAll(port); services.AddSingleton(port, proxy); });
        using var setup = new RequestBudget(15000, default);
        await WarmAsync(scope, setup);
        var owner = await OrdersIntegrationTests.SeedAsync(scope, "reward-unknown@uttt.edu.mx", setup);
        var order = await CreateAsync(scope, owner.Token);
        using var response = await IncreaseAsync(scope, owner.Token, $"{OrdersIntegrationTests.Root}/{order:D}/increase-reward", Guid.NewGuid().ToString("D"), Delta);
        await scope.AssertProblemAsync(response, 503, "temporarily_unavailable");
        Assert.Equal(new[] { "PrepareAsync", "TryIncreaseAsync", "ReadAsync" }, proxy.Calls);
    });

    public class UncertainRewardStore : DispatchProxy
    {
        public List<string> Calls { get; } = [];

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var method = targetMethod!;
            Calls.Add(method.Name);
            if (method.Name == "PrepareAsync") return Task.FromResult(true);
            var status = method.Name switch { "TryIncreaseAsync" => "CommitUnknown", "ReadAsync" => "NoReceipt", _ => throw new NotSupportedException() };
            var resultType = method.ReturnType.GenericTypeArguments[0];
            var constructor = Assert.Single(resultType.GetConstructors());
            var result = constructor.Invoke([Enum.Parse(constructor.GetParameters()[0].ParameterType, status), null, null]);
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(resultType).Invoke(null, [result])!;
        }
    }

    private static async Task WarmAsync(RegistrationTestScope scope, RequestBudget setup)
    {
        var redis = await scope.Services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
        await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
    }

    private static async Task<Guid> CreateAsync(RegistrationTestScope scope, string token)
    {
        using var response = await OrdersIntegrationTests.SendAsync(scope, token, HttpMethod.Post, OrdersIntegrationTests.Root,
            Guid.NewGuid(), OrdersIntegrationTests.Payload);
        using var json = await OrdersIntegrationTests.JsonAsync(response, 201);
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<HttpResponseMessage> IncreaseAsync(RegistrationTestScope scope, string? token, string path, string? key,
        string body, string media = "application/json")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, media) };
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        return await scope.Client.SendAsync(request);
    }
}
