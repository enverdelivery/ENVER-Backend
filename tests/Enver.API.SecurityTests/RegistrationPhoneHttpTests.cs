using System.Text;
using System.Text.Json;
using Enver.API.Configuration;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Application.Quotas;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Authentication.Validation;
using Enver.API.Features.Users.Application;
using Enver.API.Features.Users.Core;
using Enver.API.Http;
using Enver.API.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    private const string RegisterPath = "/api/v1/auth/register";
    private const string LoginPath = "/api/v1/auth/login";
    private const string ProfilePath = "/api/v1/users/me";
    private const string ExamplePhone = "+525512345678";
    private const string Credentials = "\"email\":\"synthetic@uttt.edu.mx\",\"password\":\"Synthetic123!\"";
    private const string Registration = "{\"fullName\":\"Synthetic\"," + Credentials;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Register_phone_is_optional_and_a_saved_phone_allows_enrollment_without_patch(bool withPhone)
    {
        var data = new RegistrationPhoneFixture();
        using var host = PhoneHost(data);
        using var registered = await PhoneRequest(host, RegisterPath, Registration + (withPhone ? $",\"phone\":\"{ExamplePhone}\"}}" : "}"));
        using var registration = await ReadPhoneResponse(registered, 201);
        var id = registration.RootElement.GetProperty("id").GetGuid();
        Assert.Equal(4, id.Version);
        Assert.Equal(new[] { "email", "fullName", "id" }, registration.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.NotEqual("Synthetic123!", data.Account!.PasswordHash);
        Assert.Equal(withPhone ? 1 : 0, data.Profiles.Count);

        var token = await LoginForPhone(host);
        using (var response = await host.SendAsync(token, ProfilePath))
        using (var profile = await ReadPhoneResponse(response, 200))
        {
            Assert.Equal(id, profile.RootElement.GetProperty("id").GetGuid());
            Assert.Equal(withPhone ? ExamplePhone : null, profile.RootElement.GetProperty("phone").GetString());
            Assert.Equal("Solicitante", profile.RootElement.GetProperty("activeRole").GetString());
            Assert.False(profile.RootElement.GetProperty("rescuerEnabled").GetBoolean());
            Assert.Equal(JsonValueKind.Null, profile.RootElement.GetProperty("rescuerLevel").ValueKind);
        }

        using (var mode = await PhoneRequest(host, ProfilePath + "/active-role", """{"activeRole":"Rescatista"}""", token, HttpMethod.Put))
        using (var profile = await ReadPhoneResponse(mode, 200)) Assert.False(profile.RootElement.GetProperty("rescuerEnabled").GetBoolean());
        using var enrollment = await PhoneRequest(host, ProfilePath + "/rescuer-enrollment", """{"acceptedRules":true,"rulesVersion":"academic-v1"}""", token);
        using var result = await ReadPhoneResponse(enrollment, withPhone ? 200 : 409);
        if (!withPhone)
        {
            Assert.Equal("rescuer_phone_required", result.RootElement.GetProperty("code").GetString());
            return;
        }
        Assert.True(result.RootElement.GetProperty("rescuerEnabled").GetBoolean());
        Assert.Equal(id, data.Grant!.Id);
        const string corrected = "+525500000000";
        using (var patch = await PhoneRequest(host, ProfilePath, $"{{\"phone\":\"{corrected}\"}}", token, HttpMethod.Patch))
        using (var updated = await ReadPhoneResponse(patch, 200)) Assert.Equal(corrected, updated.RootElement.GetProperty("phone").GetString());
        using var final = await host.SendAsync(token, ProfilePath);
        using var saved = await ReadPhoneResponse(final, 200);
        Assert.Equal(corrected, saved.RootElement.GetProperty("phone").GetString());
    }

    [Theory]
    [InlineData("\"phone\":\"5512345678\"", "phone")]
    [InlineData("\"phone\":\"+52 5512345678\"", "phone")]
    [InlineData("\"phone\":\"+52-5512345678\"", "phone")]
    [InlineData("\"phone\":\"+\"", "phone")]
    [InlineData("\"phone\":\"+012345\"", "phone")]
    [InlineData("\"phone\":null", "phone")]
    [InlineData("\"phone\":525512345678", "phone")]
    [InlineData("\"phone\":\"+123\",\"phone\":\"+456\"", "body")]
    [InlineData("\"userId\":\"client\"", "body")]
    [InlineData("\"activeRole\":\"Rescatista\"", "body")]
    [InlineData("\"rescuerEnabled\":true", "body")]
    [InlineData("\"rescuerLevel\":\"client\"", "body")]
    [InlineData("\"Phone\":\"+123\"", "body")]
    [InlineData("\"unknown\":true", "body")]
    public async Task Register_rejects_bad_phone_and_fields_outside_allowlist(string field, string error)
    {
        var data = new RegistrationPhoneFixture();
        using var host = PhoneHost(data);
        using var response = await PhoneRequest(host, RegisterPath, Registration + "," + field + "}");
        using var body = await ReadPhoneResponse(response, 400);
        Assert.Equal("validation_failed", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(error, Assert.Single(body.RootElement.GetProperty("errors").EnumerateObject()).Name);
        Assert.Equal(error == "phone" ? 1 : 0, data.QuotaCalls);
        Assert.Null(data.Account);
        Assert.Empty(data.Profiles);
    }

    [Fact]
    public async Task Unconfirmed_phone_returns_503_and_only_authenticated_patch_repairs_account()
    {
        var data = new RegistrationPhoneFixture { FailInitialization = true };
        using var host = PhoneHost(data);
        var payload = Registration + $",\"phone\":\"{ExamplePhone}\"}}";
        using (var response = await PhoneRequest(host, RegisterPath, payload))
        using (var body = await ReadPhoneResponse(response, 503))
        {
            Assert.Equal("temporarily_unavailable", body.RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain(ExamplePhone, body.RootElement.GetRawText());
            Assert.False(body.RootElement.TryGetProperty("id", out _));
        }
        Assert.Empty(data.Profiles);
        var id = data.Account!.Id;
        using (var replay = await PhoneRequest(host, RegisterPath, payload))
        using (var body = await ReadPhoneResponse(replay, 409)) Assert.Equal("registration_conflict", body.RootElement.GetProperty("code").GetString());
        Assert.Equal(id, data.Account.Id);
        Assert.Equal(1, data.InitializationCalls);
        using var patch = await PhoneRequest(host, ProfilePath, $"{{\"phone\":\"{ExamplePhone}\"}}", await LoginForPhone(host), HttpMethod.Patch);
        using var saved = await ReadPhoneResponse(patch, 200);
        Assert.Equal(ExamplePhone, saved.RootElement.GetProperty("phone").GetString());
    }

    private static Harness PhoneHost(RegistrationPhoneFixture data) => new(services =>
    {
        services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        services.Configure<AuthenticationOptions>(o =>
        {
            o.InstitutionalDomain = "uttt.edu.mx"; o.FullNameMaxUnicodeScalars = 120;
            o.EmailMaxAsciiBytes = 254; o.EmailLocalPartMaxAsciiBytes = 64;
            o.PasswordCreationMinUnicodeScalars = 12; o.PasswordMaxUnicodeScalars = 128; o.PasswordMaxUtf8Bytes = 512;
            o.MaxRequestBodyBytes = 16384; o.MaxJsonDepth = 4; o.MaxJwtBytes = 4096; o.RegisterBudgetMilliseconds = 5000;
            o.LoginBudgetMilliseconds = 5000; o.HashingConcurrencyLimit = 2;
        });
        services.AddSingleton<IAuthenticationBoundaryContinuation, RegisterBoundaryContinuation>();
        services.AddSingleton<IAuthenticationOriginProvider, AuthenticationOriginProvider>();
        services.AddSingleton<IRegisterAdmission>(data);
        services.AddSingleton<IRegisterQuota>(data);
        services.AddSingleton<ILoginControls>(data);
        services.AddSingleton<IAuthenticationEvents>(data);
        services.AddSingleton<IUserStore>(data);
        services.AddSingleton<IUserProfileStore>(data);
        services.AddSingleton<IRegistrationPhoneStore>(data);
        services.AddSingleton<IRescuerEligibility>(data);
        services.AddSingleton<IRescuerEnrollmentStore>(data);
        services.AddSingleton<IRescuerEnrollmentQuota>(data);
        services.AddSingleton<ILoginTokenIssuer, PhoneTokenIssuer>();
        services.AddSingleton<InstitutionalEmailNormalizer>();
        services.AddSingleton<PasswordPolicy>();
        services.AddSingleton<AuthenticationInputValidator>();
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddSingleton<DummyPasswordHash>();
        services.AddSingleton<HashingConcurrencyGate>();
        services.AddSingleton<IPasswordService, PasswordService>();
        services.AddScoped(p => new AuthenticationService(data, data, p.GetRequiredService<InstitutionalEmailNormalizer>(),
            p.GetRequiredService<AuthenticationInputValidator>(), p.GetRequiredService<IPasswordService>(), data, data,
            null!, p.GetRequiredService<ITokenRevocationStore>(), data, p.GetRequiredService<ILoginTokenIssuer>(), data));
        services.AddSingleton(new EnrollmentPolicy("academic-v1", "academic-policy-v1"));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<UserProfileService>();
        services.AddScoped<IRescuerEnrollment, RescuerEnrollmentService>();
    }, authRoutes: true);

    private static Task<HttpResponseMessage> PhoneRequest(Harness host, string path, string json, string? token = null, HttpMethod? method = null) =>
        host.SendAsync(token, path, method ?? HttpMethod.Post, new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<JsonDocument> ReadPhoneResponse(HttpResponseMessage response, int status)
    {
        Assert.Equal(status, (int)response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> LoginForPhone(Harness host)
    {
        using var login = await PhoneRequest(host, LoginPath, "{" + Credentials + "}");
        using var authenticated = await ReadPhoneResponse(login, 200);
        return authenticated.RootElement.GetProperty("accessToken").GetString()!;
    }

    private sealed class PhoneTokenIssuer(JwtTokenIssuer issuer) : ILoginTokenIssuer
    {
        public ValueTask<AccessTokenIssueResult?> IssueAsync(Guid subject, RequestBudget budget) => ValueTask.FromResult<AccessTokenIssueResult?>(issuer.Issue(subject));
    }

    private sealed class RegistrationPhoneFixture : IRegisterAdmission, IRegisterQuota, ILoginControls, IAuthenticationEvents,
        IUserStore, IUserProfileStore, IRegistrationPhoneStore, IRescuerEnrollmentStore, IRescuerEnrollmentQuota, IRescuerEligibility
    {
        public User? Account { get; private set; }
        public Dictionary<Guid, UserProfile> Profiles { get; } = [];
        public RescuerGrant? Grant { get; private set; }
        public bool FailInitialization { get; init; }
        public int InitializationCalls { get; private set; }
        public int QuotaCalls { get; private set; }

        public ValueTask<AuthenticationSecurityDecision> CheckAsync(RequestBudget budget) => new(new AuthenticationSecurityDecision(AuthenticationSecurityAdmission.Verifiable));
        public ValueTask<AuthenticationQuotaConsumeResult> ConsumeAsync(string email, AuthenticationCanonicalOrigin origin, RequestBudget budget)
        {
            QuotaCalls++;
            return new(new AuthenticationQuotaConsumeResult(AuthenticationQuotaStoreStatus.Admitted));
        }
        public void Record(AuthenticationEventKind kind, AuthenticationEventOutcome outcome) { }
        public ValueTask<UserInsertResult> InsertAsync(User user, RequestBudget budget)
        {
            if (Account is not null) return new(new UserInsertResult(UserInsertStatus.Conflict));
            Account = user;
            return new(new UserInsertResult(UserInsertStatus.Confirmed));
        }
        public ValueTask<UserReadResult> FindByIdAsync(Guid id, RequestBudget budget) => new(Account?.Id == id
            ? new UserReadResult(UserReadStatus.Found, Account) : new(UserReadStatus.NotFound));
        public ValueTask<UserReadResult> FindByNormalizedEmailAsync(string email, RequestBudget budget) => new(Account?.NormalizedEmail == email
            ? new UserReadResult(UserReadStatus.Found, Account) : new(UserReadStatus.NotFound));
        public ValueTask<UserCredentialUpdateResult> CompareExchangePasswordHashAsync(Guid id, string expectedPasswordHash,
            UserStatus expectedStatus, string newPasswordHash, DateTime updatedAtUtc, RequestBudget budget) => throw new NotSupportedException();
        public Task<bool> InitializePhoneAsync(Guid id, string phone, RequestBudget budget)
        {
            InitializationCalls++;
            Assert.Equal(Account?.Id, id);
            return Task.FromResult(!FailInitialization && Profiles.TryAdd(id, new(null, phone, ActiveRole.Solicitante)));
        }
        public Task<ProfileStoreResult> ReadAsync(Guid id, RequestBudget budget) => Task.FromResult(Profiles.TryGetValue(id, out var p)
            ? new ProfileStoreResult(ProfileStoreStatus.Confirmed, p) : new(ProfileStoreStatus.Missing));
        public Task<ProfileStoreResult> UpdateAsync(Guid id, ProfileChange change, RequestBudget budget)
        {
            var current = Profiles.GetValueOrDefault(id);
            Profiles[id] = new(change.FullName ?? current?.FullName, change.HasPhone ? change.Phone : current?.Phone,
                change.ActiveRole ?? current?.ActiveRole ?? ActiveRole.Solicitante);
            return ReadAsync(id, budget);
        }
        Task<GrantRead> IRescuerEnrollmentStore.ReadAsync(Guid id, RequestBudget budget) => Task.FromResult(Grant?.Id == id
            ? new GrantRead(GrantReadStatus.Confirmed, Grant) : new(GrantReadStatus.Missing));
        public Task<GrantWriteStatus> InsertAsync(EnrollmentDecision decision, RequestBudget budget)
        {
            Grant = new(decision.UserId, GrantStatus.Enabled, 1, decision.Now, decision.RulesVersion, decision.Now);
            return Task.FromResult(GrantWriteStatus.Confirmed);
        }
        ValueTask<RescuerEligibility?> IRescuerEligibility.ReadAsync(Guid id, RequestBudget budget) => new(new RescuerEligibility(Grant?.Id == id, null));
        public ValueTask<EnrollmentQuotaResult> ConsumeAsync(Guid id, RequestBudget budget) => new(new EnrollmentQuotaResult(EnrollmentQuotaStatus.Allowed));
    }
}
