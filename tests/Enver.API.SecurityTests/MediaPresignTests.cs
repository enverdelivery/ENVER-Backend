using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Enver.API.Controllers;
using Enver.API.Features.Authentication.Application.Ports;
using Enver.API.Features.Authentication.Core;
using Enver.API.Features.Media;
using Enver.API.Http;
using Enver.API.Observability;
using Enver.API.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Enver.API.SecurityTests;

public sealed partial class TokenValidationTests
{
    [Fact]
    public void Media_composition_does_not_register_a_direct_write_signer()
    {
        var services = new ServiceCollection();
        Enver.API.Composition.MediaServiceCollectionExtensions.AddMedia(services,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMediaUploadSigner) ||
            descriptor.ImplementationType == typeof(Enver.API.Infrastructure.Aws.S3MediaUploadSigner));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IManagedMediaStorage));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(ManagedMediaUpload));
    }

    [Fact]
    public void Media_event_sink_does_not_render_invalid_trace_or_arbitrary_fields()
    {
        const string safeTrace = "0123456789abcdef0123456789abcdef";
        const string canary = "fixture-unsafe-value-do-not-log";
        const string prefix = "event=media_ingress_challenge route=POST:/api/v1/media/presign status=401 trace_id=";
        // Event ID is part of the sink's internal allowlist contract.
        var eventId = new EventId(7416);
        using var output = new StringWriter();
        using var sink = new SafeConsoleLoggerProvider(output);
        var logger = sink.CreateLogger(typeof(AuthenticationAuthorizationResultHandler).FullName!);
        sink.CreateLogger("DifferentCategory").LogInformation(eventId, "{TraceId}", safeTrace);
        logger.LogInformation(new EventId(7415), "{TraceId}", safeTrace);
        foreach (var invalid in new[] { new string('0', 32), new string('A', 32), canary + "\n", "" })
            logger.LogInformation(eventId, "{TraceId} {UnsafeField}", invalid, canary);
        logger.LogInformation(eventId, "{DifferentField}", safeTrace);
        logger.LogInformation(eventId, "{TraceId} {UnsafeField}", safeTrace, canary);
        var text = output.ToString();
        Assert.Equal(prefix + safeTrace, Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')), line => line.StartsWith(prefix, StringComparison.Ordinal)));
        Assert.False(text.Contains(canary, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Media_ingress_challenge_correlates_the_response_without_logging_request_material()
    {
        const string route = "/api/v1/media/presign";
        const string prefix = "event=media_ingress_challenge route=POST:/api/v1/media/presign status=401 trace_id=";
        const string cookie = "session=fixture-cookie-do-not-log";
        const string rejectedBearer = "fixture-bearer-do-not-log";
        const string file = "fixture-upload-name-do-not-log.jpg";
        const string viewer = "198.51.100.20:49152";
        const string clientTrace = "0123456789abcdef0123456789abcdef";
        var origin = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var user = User.Create("Fixture", "media@uttt.edu.mx", Harness.SensitiveSentinel, DateTime.UtcNow);
        var fixture = new MediaFixture();
        using var logs = new StringWriter();
        using var host = new Harness(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(MediaController).Assembly);
            services.AddSingleton<IUserStore>(new AccountFixture(user));
            services.AddSingleton<IMediaReservationStore>(fixture);
            services.AddSingleton<IMediaUploadSigner>(fixture);
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new MediaOptions
                { MaxReservationsPerWindow = 10, ReservationWindowMinutes = 10 }));
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<MediaPresignService>();
        }, origin, logs);

        using var challenge = await Send();
        await host.AssertProblemAsync(challenge, 401, "");
        var trace = Assert.Single(challenge.Headers.GetValues(RequestContextMiddleware.CorrelationHeader));
        Assert.Matches("^[a-f0-9]{32}$", trace);
        Assert.NotEqual(new string('0', 32), trace);
        Assert.Equal(prefix + trace, Assert.Single(Events()));
        Assert.False(challenge.Headers.Contains("X-Instance-Id"));
        Assert.Null(fixture.Last);
        Assert.Equal(0, fixture.Signs);

        using var otherRoute = await Send(path: "/_jwt", method: HttpMethod.Get);
        await host.AssertProblemAsync(otherRoute, 401, "");
        using var wrongMethod = await Send(method: HttpMethod.Get);
        using var untrusted = await Send(trusted: false);
        await host.AssertProblemAsync(untrusted, 503, "");
        using var supplied = await Send(clientTraceId: clientTrace);
        await host.AssertProblemAsync(supplied, 401, "");
        using var rejected = await Send(token: rejectedBearer);
        await host.AssertProblemAsync(rejected, 401, rejectedBearer);
        Assert.Equal(prefix + trace, Assert.Single(Events()));
        Assert.Null(fixture.Last);
        Assert.Equal(0, fixture.Signs);

        // Reservation no longer invokes the legacy signer.
        var jwt = host.Issuer.Issue(user.Id).AccessToken!;
        using var success = await Send(token: jwt);
        Assert.Equal(201, (int)success.StatusCode);
        Assert.Equal(0, fixture.Signs);
        Assert.NotNull(fixture.Last);
        Assert.Equal(prefix + trace, Assert.Single(Events()));
        var output = logs.ToString();
        foreach (var prohibited in new[] { origin, viewer, cookie, jwt, rejectedBearer, file, clientTrace,
                     "X-Enver-Origin-Verify", "uploadFields", "https://example.invalid", "staging/orders/" })
            Assert.False(output.Contains(prohibited, StringComparison.Ordinal));

        string[] Events() => logs.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r')).Where(line => line.StartsWith("event=media_ingress_challenge", StringComparison.Ordinal)).ToArray();

        Task<HttpResponseMessage> Send(string? token = null, string path = route, HttpMethod? method = null,
            bool trusted = true, string? clientTraceId = null) => host.SendAsync(token, path, method ?? HttpMethod.Post,
            new StringContent("{\"fileName\":\"" + file + "\",\"contentType\":\"image/jpeg\"}", Encoding.UTF8, "application/json"), request =>
            {
                request.Headers.Add("Cookie", cookie);
                if (clientTraceId is not null) request.Headers.Add(RequestContextMiddleware.CorrelationHeader, clientTraceId);
                if (!trusted) return;
                request.Headers.Add("X-Enver-Origin-Verify", origin);
                request.Headers.Add("CloudFront-Forwarded-Proto", "https");
                request.Headers.Add("CloudFront-Viewer-Address", viewer);
            });
    }

    [Fact]
    public async Task Presign_authenticates_validates_and_denies_without_quota_or_signer()
    {
        var user = User.Create("Fixture", "media@uttt.edu.mx", Harness.SensitiveSentinel, DateTime.UtcNow);
        var fake = new MediaFixture();
        var options = new MediaOptions();
        using var host = new Harness(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(MediaController).Assembly);
            services.AddSingleton<IUserStore>(new AccountFixture(user));
            services.AddSingleton<IMediaReservationStore>(fake);
            services.AddSingleton<IMediaUploadSigner>(fake);
            services.AddSingleton(Microsoft.Extensions.Options.Options.Create(options));
            services.AddSingleton(TimeProvider.System);
            services.AddScoped<MediaPresignService>();
        });
        var jwt = host.Issuer.Issue(user.Id).AccessToken!;
        const string jpeg = """{"fileName":"pedido.jpg","contentType":"image/jpeg"}""";
        foreach (var token in new[] { null, "invalid" }) await Problem(401, token, jpeg);
        await Problem(503, jwt, jpeg);
        options.MaxReservationsPerWindow = 10;
        options.ReservationWindowMinutes = 0;
        await Problem(503, jwt, jpeg);
        options.ReservationWindowMinutes = 10;
        await Problem(400, jwt, """{"fileName":"../pedido.jpg","contentType":"image/jpeg"}""");
        await Problem(400, jwt, jpeg.Insert(1, "\"ownerId\":\"other\","));
        await Problem(413, jwt, new string(' ', 4097));
        await Problem(415, jwt, jpeg.Replace("image/jpeg", "image/gif"));
        Assert.Equal(0, fake.Signs);
        using (var anonymousUpload = await host.SendAsync(null, $"/api/v1/media/{Guid.NewGuid():D}/upload", HttpMethod.Put,
            new ByteArrayContent([1])))
            await host.AssertProblemAsync(anonymousUpload, 401, "");
        Guid? previous = null;
        foreach (var (mime, extension) in new[] { ("image/jpeg", "jpg"), ("image/png", "png") })
        {
            using var response = await Send(jwt, jpeg.Replace("image/jpeg", mime));
            Assert.Equal(201, (int)response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var body = json.RootElement;
            var id = body.GetProperty("mediaId").GetGuid();
            Assert.NotEqual(previous, id);
            previous = id;
            Assert.Equal(new[] { "expiresIn", "imageUrl", "mediaId", "uploadMethod", "uploadUrl" },
                body.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal).ToArray());
            Assert.Equal(300, body.GetProperty("expiresIn").GetInt32());
            Assert.Equal(JsonValueKind.Null, body.GetProperty("imageUrl").ValueKind);
            Assert.False(body.TryGetProperty("uploadFields", out _));
            Assert.Equal("PUT", body.GetProperty("uploadMethod").GetString());
            Assert.Equal($"/api/v1/media/{id:D}/upload", body.GetProperty("uploadUrl").GetString());
            Assert.Equal($"staging/orders/{user.Id:D}/{id:D}.{extension}", fake.Last!.ObjectKey);
            Assert.True(fake.Last.Managed);
            Assert.Equal(user.Id, fake.Last!.OwnerId);
            Assert.Equal(MediaStatus.Pending, fake.Last.Status);
        }
        fake.Exceeded = true;
        await Problem(429, jwt, jpeg);
        Assert.Equal(0, fake.Signs);
        fake.Exceeded = false;
        fake.Unavailable = true;
        await Problem(503, jwt, jpeg);
        host.Store.Status = TokenRevocationReadStatus.Revoked;
        await Problem(401, jwt, jpeg);
        Assert.Equal(0, fake.Signs);

        Task<HttpResponseMessage> Send(string? token, string body) => host.SendAsync(token, "/api/v1/media/presign", HttpMethod.Post,
            new StringContent(body, Encoding.UTF8, "application/json"));
        async Task Problem(int status, string? token, string body)
        {
            using var response = await Send(token, body);
            if (status is 401 or 503) { await host.AssertProblemAsync(response, status, token ?? ""); return; }
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(status switch { 400 => "validation_failed", 413 => "payload_too_large", 415 => "unsupported_media_type", _ => "rate_limited" },
                json.RootElement.GetProperty("code").GetString());
        }
    }

    private sealed class MediaFixture : IMediaReservationStore, IMediaUploadSigner
    {
        public MediaReservation? Last { get; private set; }
        public int Signs { get; private set; }
        public bool Exceeded { get; set; }
        public bool Unavailable { get; set; }
        public Task<QuotaOutcome> ChargeAsync(Guid owner, DateTime start, DateTime end, int limit, RequestBudget budget) =>
            Task.FromResult(Exceeded ? QuotaOutcome.Exceeded : QuotaOutcome.Granted);
        public Task<bool> ReserveAsync(MediaReservation reservation, RequestBudget budget)
        { Last = reservation; return Task.FromResult(!Unavailable); }
        public Task<SignedMediaUpload?> SignAsync(MediaReservation reservation, CancellationToken token)
        {
            Signs++;
            Assert.Equal(Last, reservation);
            return Task.FromResult<SignedMediaUpload?>(Unavailable ? null : new("https://example.invalid/", new Dictionary<string, string>
            { ["key"] = reservation.ObjectKey, ["Content-Type"] = reservation.ContentType }));
        }
    }
}
