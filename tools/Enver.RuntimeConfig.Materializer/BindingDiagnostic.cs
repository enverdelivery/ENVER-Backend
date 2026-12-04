using System.Text.Json;
using System.Text.Json.Nodes;
using Enver.API.Composition;
using Enver.API.Configuration;
using Enver.API.Infrastructure.Redis;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Enver.RuntimeConfig.Materializer;

internal static class BindingDiagnostic
{
    internal static IConfigurationBuilder Defaults() => new ConfigurationBuilder()
        .AddJsonFile(System.IO.Path.Combine(AppContext.BaseDirectory, "defaults", "appsettings.json"), false, false)
        .AddJsonFile(System.IO.Path.Combine(AppContext.BaseDirectory, "defaults", "appsettings.Development.json"), false, false);

    internal static void InMemory(JsonObject runtime, DeliveryTrace? trace = null)
    {
        trace?.EnterValidation(DeliveryPhase.ConfigParseValidation, ValidationTarget.Memory);
        using var stream = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(runtime));
        using var payload = JsonDocument.Parse(stream);
        stream.Position = 0;
        var config = Defaults().AddJsonStream(stream).Build();
        try { Validate(config, payload.RootElement, trace); }
        finally { (config as IDisposable)?.Dispose(); }
    }

    internal static void FileBinding(string path, ValidationTarget target, DeliveryTrace? trace = null)
    {
        if (target is not (ValidationTarget.TemporaryFile or ValidationTarget.FinalFile)) throw new DeliveryFailure("usage-invalid");
        trace?.EnterValidation(target == ValidationTarget.TemporaryFile
            ? DeliveryPhase.TemporaryConfigParseValidation : DeliveryPhase.FinalConfigParseValidation, target);
        // The candidate is intentionally dot-prefixed. AddJsonFile's default
        // PhysicalFileProvider excludes it even when File.Exists(path) is true.
        // Open exactly this required candidate, then parse/bind in memory. No fallback.
        if (target == ValidationTarget.TemporaryFile)
        {
            using var stream = File.OpenRead(path);
            using var raw = JsonDocument.Parse(stream);
            stream.Position = 0;
            var candidate = Defaults().AddJsonStream(stream).Build();
            try { Validate(candidate, raw.RootElement, trace, target); }
            finally { (candidate as IDisposable)?.Dispose(); }
            return;
        }
        // Keep the required, non-reloading file binding for the final diagnostic.
        using var streamForTypes = File.OpenRead(path);
        using var payload = JsonDocument.Parse(streamForTypes);
        var config = RuntimeConfiguration.AddRequiredFile(Defaults(), path).Build();
        try { Validate(config, payload.RootElement, trace, target); }
        finally { (config as IDisposable)?.Dispose(); }
    }

    internal static void Validate(IConfiguration configuration, JsonElement payload, DeliveryTrace? trace = null,
        ValidationTarget target = ValidationTarget.Memory)
    {
        trace?.EnterValidation(target switch
        {
            ValidationTarget.TemporaryFile => DeliveryPhase.TemporaryConfigBindingValidation,
            ValidationTarget.FinalFile => DeliveryPhase.FinalConfigBindingValidation,
            _ => DeliveryPhase.ConfigBindingValidation
        }, target);
        try
        {
            ValidateRuntimeSections(payload, configuration);
            // Registration only. No WebApplication/Host, StartAsync, hosted service or client resolution.
            var services = new ServiceCollection();
            services.AddSingleton<IHostEnvironment>(new DiagnosticEnvironment());
            services.AddAuthenticationFoundation(configuration, new DiagnosticEnvironment());
            services.AddAuthenticationDependencies(configuration);
            using var provider = services.BuildServiceProvider();
            T Options<T>() where T : class => provider.GetRequiredService<IOptions<T>>().Value;
            var redis = Options<RedisOptions>();
            var mongo = Options<MongoDbOptions>();
            _ = Options<JwtOptions>();
            _ = Options<AuthenticationOptions>();
            var rate = Options<RateLimitingOptions>();
            var authority = Options<AuthenticationSecurityAuthorityOptions>();
            var composition = Options<AuthenticationDependencyOptions>();
            _ = Options<AuthenticationTransportOptions>();
            _ = RedisConnections.CreateConfigurationOptions(redis); // Parse only; never Connect.
            _ = composition.Capture("Development", rate);
            if (redis.NamespacePrefix != "enver:development" || mongo.DatabaseName != "enver_development" ||
                authority.TableName != "enver-dev-authentication-authority" || authority.OperationTimeoutMilliseconds != 2000 ||
                composition.AuthorityRegion != "us-east-1" || composition.QuotaConfigurationVersion != "quota-development-academic-initial-v1" ||
                composition.QuotaIdentityReference != "hmac-development-fecf274e-v1" || composition.QuotaGeneration != RuntimeMapping.Generation ||
                rate.MaxActivePartitions != 5000) throw new DeliveryFailure("contract-invalid");
        }
        catch (Exception error) { throw DeliveryFailure.Wrap(error); }
    }

    private static void ValidateRuntimeSections(JsonElement payload, IConfiguration config)
    {
        // IConfiguration flattens JSON scalar types and merges earlier providers. Check the
        // materialized sections themselves, then ensure the effective binding matches them.
        var media = Section(payload, "Media", "BucketName", "Region", "UploadSigningInstanceRole",
            "MaxReservationsPerWindow", "ReservationWindowMinutes", "ExpectedBucketOwner");
        var owner = media.GetProperty("ExpectedBucketOwner");
        if (owner.ValueKind != JsonValueKind.String || owner.GetString() is not { Length: 12 } digits || !digits.All(char.IsAsciiDigit) ||
            new[] { "BucketName", "Region", "UploadSigningInstanceRole" }.Any(k => media.GetProperty(k).ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(media.GetProperty(k).GetString())) ||
            !Integer(media, "MaxReservationsPerWindow", 1, int.MaxValue) || !Integer(media, "ReservationWindowMinutes", 1, int.MaxValue))
            throw new DeliveryFailure("contract-invalid");

        var enrollment = Section(payload, "RescuerEnrollment", "Enabled", "RulesVersion", "PolicyVersion", "MaxAttempts", "WindowMinutes");
        if (enrollment.GetProperty("Enabled").ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !Version(enrollment.GetProperty("RulesVersion")) || !Version(enrollment.GetProperty("PolicyVersion")) ||
            !Integer(enrollment, "MaxAttempts", 1, int.MaxValue) || !Integer(enrollment, "WindowMinutes", 1, 1440))
            throw new DeliveryFailure("contract-invalid");
        BoundSection(config.GetSection("Media"), media);
        BoundSection(config.GetSection("RescuerEnrollment"), enrollment);
        // Older protected files can still be validated; a missing section cannot enable Create.
        if (payload.TryGetProperty("AiModeration", out _))
        {
            var ai = Section(payload, "AiModeration", "Enabled", "PolicyVersion", "Text", "Image");
            var text = Section(ai, "Text", "Provider", "Region", "GuardrailIdentifier", "GuardrailVersion");
            var image = Section(ai, "Image", "Provider", "Region", "ModelVersion", "MinConfidence");
            var enabled = ai.GetProperty("Enabled");
            var policy = ai.GetProperty("PolicyVersion");
            var section = config.GetSection("AiModeration");
            if (enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || policy.ValueKind != JsonValueKind.String ||
                section["Enabled"] != enabled.ToString() || section["PolicyVersion"] != policy.GetString() ||
                image.GetProperty("MinConfidence").ValueKind != JsonValueKind.Number)
                throw new DeliveryFailure("contract-invalid");
            BoundSection(section.GetSection("Text"), text);
            BoundSection(section.GetSection("Image"), image);
            if (enabled.GetBoolean() && !ModerationServiceCollectionExtensions.ModerationSettings.Read(config, new MediaOptions
                { Region = media.GetProperty("Region").GetString(), BucketName = media.GetProperty("BucketName").GetString() }).Policy.Enabled)
                throw new DeliveryFailure("contract-invalid");
        }
    }

    private static JsonElement Section(JsonElement root, string name, params string[] keys)
    {
        if (!root.TryGetProperty(name, out var section) || section.ValueKind != JsonValueKind.Object ||
            !section.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal)))
            throw new DeliveryFailure("contract-invalid");
        return section;
    }

    private static bool Integer(JsonElement section, string name, int min, int max) =>
        section.GetProperty(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) && n >= min && n <= max;

    private static bool Version(JsonElement value) => value.ValueKind == JsonValueKind.String &&
        RescuerEnrollmentInput.Parse(JsonSerializer.SerializeToElement(new { acceptedRules = true, rulesVersion = value.GetString() })) is not null;

    private static void BoundSection(IConfigurationSection section, JsonElement raw)
    {
        if (section.Value is not null || section.GetChildren().Count() != raw.EnumerateObject().Count() || raw.EnumerateObject().Any(p =>
            section.GetSection(p.Name).GetChildren().Any() || section[p.Name] != p.Value.ToString()))
            throw new DeliveryFailure("contract-invalid");
    }

    private sealed class DiagnosticEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Enver.RuntimeConfig.Materializer";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
