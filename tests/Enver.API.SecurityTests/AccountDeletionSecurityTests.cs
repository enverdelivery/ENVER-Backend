using System.Text.Json;
using Enver.API.Controllers;
using Enver.API.Features.Users.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    private const string DeletionRoute = "/api/v1/users/me";

    [Fact]
    public async Task Deletion_lock_denies_all_previously_valid_tokens_but_allows_safe_delete_retry()
    {
        var subject = Guid.NewGuid();
        var accounts = new DeletionProbe(subject);
        using var host = new Harness(s =>
        {
            s.AddControllers().AddApplicationPart(typeof(AccountDeletionController).Assembly);
            s.AddSingleton<TimeProvider, Clock>();
            s.AddSingleton<IAccountDeletionPreflight>(accounts);
            s.AddSingleton(new AccountDeletionService(accounts));
        });
        var tokens = Enumerable.Range(0, 2).Select(_ => host.Issuer.Issue(subject).AccessToken!).ToArray();
        using var before = await host.SendAsync(tokens[0]);
        Assert.Equal(200, (int)before.StatusCode);
        accounts.State = DeletionAccountState.Locked;
        foreach (var token in tokens)
        {
            using var denied = await host.SendAsync(token);
            await host.AssertProblemAsync(denied, 401, token);
            using var retry = await host.SendAsync(token, DeletionRoute, HttpMethod.Delete);
            await host.AssertProblemAsync(retry, 503, token);
        }
        var claims = host.Claims();
        claims["sub"] = subject.ToString("D");
        claims["iat"] = Harness.Epoch - 301;
        claims["exp"] = Harness.Epoch + 599;
        var older = host.Sign(JsonSerializer.Serialize(claims));
        using (var retry = await host.SendAsync(older, DeletionRoute, HttpMethod.Delete))
            await host.AssertProblemAsync(retry, 503, older);
        claims["iat"] = Harness.Epoch - 940;
        claims["exp"] = Harness.Epoch - 40;
        var expired = host.Sign(JsonSerializer.Serialize(claims));
        using (var retry = await host.SendAsync(expired, DeletionRoute, HttpMethod.Delete))
            await host.AssertProblemAsync(retry, 401, expired);
        Assert.Equal(0, accounts.Writes);
    }

    [Fact]
    public async Task Deletion_requires_bearer_before_inspecting_input()
    {
        using var host = new Harness(s => s.AddControllers().AddApplicationPart(typeof(AccountDeletionController).Assembly));
        foreach (var token in new[] { null, "invalid" })
        {
            using var response = await host.SendAsync(token, DeletionRoute, HttpMethod.Delete, new StringContent("unexpected"));
            await host.AssertProblemAsync(response, 401, "unexpected");
        }
    }

    [Fact]
    public async Task Deletion_rejects_body_query_and_stale_login_and_uses_only_the_validated_subject()
    {
        var subject = Guid.NewGuid();
        var other = Guid.NewGuid().ToString("D");
        var store = new DeletionProbe(subject);
        using var host = new Harness(s =>
        {
            s.AddControllers().AddApplicationPart(typeof(AccountDeletionController).Assembly);
            s.AddSingleton<TimeProvider, Clock>();
            s.AddSingleton(new AccountDeletionService(store, store));
        });
        var token = host.Issuer.Issue(subject).AccessToken!;
        using (var body = await host.SendAsync(token, DeletionRoute, HttpMethod.Delete, new StringContent(other)))
            await AssertDeletionValidationAsync(body, other);
        using (var query = await host.SendAsync(token, $"{DeletionRoute}?userId={other}", HttpMethod.Delete))
            await AssertDeletionValidationAsync(query, other);

        var claims = host.Claims();
        claims["iat"] = Harness.Epoch - 301;
        claims["exp"] = Harness.Epoch - 301 + 900;
        using var stale = await host.SendAsync(host.Sign(JsonSerializer.Serialize(claims)), DeletionRoute, HttpMethod.Delete);
        Assert.Equal(403, (int)stale.StatusCode);
        Assert.Contains("reauthentication_required", await stale.Content.ReadAsStringAsync());
        Assert.Equal(0, store.Reads);

        using var success = await host.SendAsync(token, DeletionRoute, HttpMethod.Delete,
            configure: r => r.Headers.Add("X-User-Id", other));
        Assert.Equal(204, (int)success.StatusCode);
        Assert.Empty(await success.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, store.Writes);
    }

    private static async Task AssertDeletionValidationAsync(HttpResponseMessage response, string unexpected)
    {
        Assert.Equal(400, (int)response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(unexpected, body);
        using var problem = JsonDocument.Parse(body);
        Assert.Equal("validation_failed", problem.RootElement.GetProperty("code").GetString());
    }

    private sealed class DeletionProbe(Guid expected) : IAccountDeletionPreflight, ICompleteAccountPurge
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }
        public DeletionAccountState State { get; set; } = DeletionAccountState.Active;

        public Task<DeletionAccountState> ReadAccountAsync(Guid subject, CancellationToken token)
        { Assert.Equal(expected, subject); Reads++; return Task.FromResult(State); }

        public Task<bool> HasActiveDeliveryAsync(Guid subject, CancellationToken token)
        { Assert.Equal(expected, subject); return Task.FromResult(false); }

        public Task<AccountDeletionOutcome> ExecuteAsync(Guid subject, CancellationToken token)
        { Assert.Equal(expected, subject); Writes++; return Task.FromResult(AccountDeletionOutcome.Completed); }
    }
}
