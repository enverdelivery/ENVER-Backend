using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Enver.RuntimeConfig.Materializer;
using Enver.API.Composition;
using Microsoft.Extensions.Configuration;

var count = 0;
void Assert(bool condition, [CallerLineNumber] int line = 0)
{
    if (!condition)
    {
        Console.WriteLine($"FAIL Materializer Program line {line}");
        throw new Exception($"Test assertion failed at Program.cs:{line} (no payload).");
    }
    count++;
}
string[] sections = ["Redis", "MongoDb", "RateLimiting", "AuthenticationSecurityAuthority",
    "AuthenticationComposition", "Media", "RescuerEnrollment", "Jwt", "AiModeration"];
static bool HasSections(JsonObject value, IEnumerable<string> expected) =>
    value.Select(p => p.Key).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal));
const string canary = "LOCAL-CANARY-never-a-secret";
var good = new Dictionary<string, string>
{
    ["redis"] = JsonSerializer.Serialize(new { username = "local-user", password = canary }),
    ["mongodb"] = JsonSerializer.Serialize(new { username = "local-user", password = canary, host = "canary.mongodb.net", database = "enver_development" }),
    ["hmac"] = JsonSerializer.Serialize(new { keyBase64 = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray()) }),
    ["jwt"] = JsonSerializer.Serialize(new { activeKid = "local", keys = new[] { new { kid = "local", keyBase64 = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray()) } } })
};
var runtime = await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(new FakeReader(good), default);
Assert(HasSections(runtime, sections));
Assert(runtime["AiModeration"]?["Enabled"]?.GetValue<bool>() == false);
Assert(runtime["AiModeration"]?["Text"]?["Region"]?.GetValue<string>() == runtime["Media"]?["Region"]?.GetValue<string>());
Assert(runtime["AiModeration"]?["Image"]?["ModelVersion"]?.GetValue<string>() == "7.0");
var moderation = ModerationMaterialization.Parse("fixture-v1", "fixture1", "7", "80.5");
var withModeration = await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(new FakeReader(good), default, moderation: moderation);
Assert(withModeration["AiModeration"]?["Enabled"]?.GetValue<bool>() == true);
Assert(withModeration["AiModeration"]?["Text"]?["GuardrailVersion"]?.GetValue<string>() == "7");
Assert(withModeration["AiModeration"]?["Image"]?["MinConfidence"]?.GetValue<float>() == 80.5f);
Assert(HasSections(withModeration, sections));
Assert(sections.Where(name => name != "AiModeration").All(name => JsonNode.DeepEquals(runtime[name], withModeration[name])));
Assert(runtime["RateLimiting"]!["MaxActivePartitions"]!.GetValue<int>() == 5000);
Assert(runtime["AuthenticationComposition"]!["QuotaGeneration"]!.GetValue<string>() == RuntimeMapping.Generation);
Assert(runtime["Redis"]!["NamespacePrefix"]!.GetValue<string>() == "enver:development");
Assert(runtime["MongoDb"]!["DatabaseName"]!.GetValue<string>() == "enver_development");
Assert(runtime["Jwt"]?["ActiveKid"]?.GetValue<string>() == "local" && runtime["Jwt"]?["Keys"]?.AsArray().Count == 1);
// Fake earlier providers cannot override the final runtime provider (same API extension).
using (var memory = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(runtime)))
{
    using var raw = JsonDocument.Parse(memory);
    memory.Position = 0;
    var config = BindingDiagnostic.Defaults().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Redis:NamespacePrefix"] = "earlier-provider", ["Jwt:ActiveKid"] = "earlier-provider" }).AddJsonStream(memory).Build();
    try { BindingDiagnostic.Validate(config, raw.RootElement); Assert(config["Redis:NamespacePrefix"] == "enver:development"); }
    finally { (config as IDisposable)?.Dispose(); }
}
var secretValues = new[] { canary, JsonNode.Parse(good["hmac"])!["keyBase64"]!.GetValue<string>(), JsonNode.Parse(good["jwt"])!["keys"]![0]!["keyBase64"]!.GetValue<string>() };
async Task MustFail(ISecretReader reader)
{
    try { await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(reader, default); throw new Exception("Expected failure."); }
    catch (DeliveryFailure e) { Assert(secretValues.All(s => !e.ToString().Contains(s, StringComparison.Ordinal))); Assert(e.InnerException is null); }
}
foreach (var key in good.Keys)
{
    var bad = new Dictionary<string, string>(good) { [key] = "{invalid:" + canary };
    await MustFail(new FakeReader(bad));
    bad[key] = JsonSerializer.Serialize(new { unexpected = canary }); await MustFail(new FakeReader(bad));
}
await MustFail(new FakeReader(good, true));
foreach (var jwt in new object[] {
    new { activeKid = "missing", keys = new[] { new { kid = "local", keyBase64 = Convert.ToBase64String(new byte[32]) } } },
    new { activeKid = "local", keys = Array.Empty<object>() },
    new { activeKid = "local", keys = new[] { new { kid = "local", keyBase64 = "invalid-" + canary } } },
    new { activeKid = "local", keys = new[] { new { kid = "local", keyBase64 = JsonNode.Parse(good["hmac"])!["keyBase64"]!.GetValue<string>() } } }
}) await MustFail(new FakeReader(new Dictionary<string, string>(good) { ["jwt"] = JsonSerializer.Serialize(jwt) }));
await MustFail(new FakeReader(new Dictionary<string, string>(good) { ["mongodb"] = JsonSerializer.Serialize(new { username = "u", password = canary, host = "invalid/host", database = "enver_development" }) }));
await MustFail(new FakeReader(new Dictionary<string, string>(good) { ["redis"] = JsonSerializer.Serialize(new { username = "u", password = canary + ",allowAdmin=true" }) }));
using (var fake = new FakeSecretsClient(good))
{
    var mapped = await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(new PinnedSecretReader(fake), default);
    Assert(fake.Calls.SequenceEqual(Pins.All));
    Assert(HasSections(mapped, sections) && JsonNode.DeepEquals(mapped, runtime));
    fake.BadVersion = true;
    await MustFail(new PinnedSecretReader(fake));
    fake.BadVersion = false; fake.Throw = true;
    await MustFail(new PinnedSecretReader(fake));
}
var old = Console.Out;
using var captured = new StringWriter();
Console.SetOut(captured);
try
{
    Assert(await Enver.RuntimeConfig.Materializer.Program.Run(new[] { canary }, new LocalOnlyRuntime(), captured, new()) == 2);
    Assert(await Enver.RuntimeConfig.Materializer.Program.Run(new[] { "--materialize", canary }, new LocalOnlyRuntime(), captured, new()) == 2);
    Assert(await Enver.RuntimeConfig.Materializer.Program.Run(new[] { "--validate-runtime" }, new LocalOnlyRuntime(), captured, new()) != 0);
    Assert(await Enver.RuntimeConfig.Materializer.Program.Run(new[] { "--materialize" }, new LocalOnlyRuntime(), captured, new()) != 0);
}
finally { Console.SetOut(old); }
Assert(secretValues.All(s => !captured.ToString().Contains(s, StringComparison.Ordinal)));
// Only nonsecret pin metadata is permitted in argv; payloads arrive from the pinned reader.
Console.WriteLine($"Runtime contract and pin assertions: {count}/{count} PASS; canary leak checks PASS; AWS/network/API/Redis/Dynamo calls=0.");
Assert(runtime[PaymentKeyMaterialization.Section] is null);
var paymentPin = PaymentKeyMaterialization.Pin(
    "arn:aws:secretsmanager:us-east-1:926925605666:secret:enver/dev/api/payment-details-Aa12Bb",
    Guid.NewGuid().ToString("D"));
var testKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
var withPayment = new Dictionary<string, string>(good) { [paymentPin.Name] =
    JsonSerializer.Serialize(new { Enabled = true, CurrentVersion = 1, Keys = new Dictionary<string, string> { ["1"] = testKey } }) };
using (var paymentClient = new FakeSecretsClient(withPayment, paymentPin))
{
    var mapped = await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(new PinnedSecretReader(paymentClient), default,
        paymentPin: paymentPin, moderation: moderation);
    Assert(paymentClient.Calls.SequenceEqual(Pins.All.Append(paymentPin)));
    Assert(HasSections(mapped, sections.Append(PaymentKeyMaterialization.Section)));
    Assert(mapped[PaymentKeyMaterialization.Section]?["Keys"]?["1"]?.GetValue<string>() == testKey);
    Assert(sections.All(name => JsonNode.DeepEquals(mapped[name], withModeration[name])));
}
foreach (var badPayment in new[] { "{\"Enabled\":false}", "{\"Enabled\":true,\"Enabled\":false}",
    "{\"Enabled\":true,\"CurrentVersion\":2,\"Keys\":{\"1\":\"" + testKey + "\"}}" })
{
    withPayment[paymentPin.Name] = badPayment;
    try
    {
        _ = await Enver.RuntimeConfig.Materializer.Program.MapAndValidate(new FakeReader(withPayment), default, paymentPin: paymentPin);
        throw new Exception("Invalid payment ring accepted.");
    }
    catch (DeliveryFailure e) { Assert(!e.ToString().Contains(testKey, StringComparison.Ordinal) && e.InnerException is null); }
}
Console.WriteLine("Spec 012 payment secret pin, projection, invalid ring and sanitized errors: PASS.");
var oldMedia = JsonNode.Parse("""
    {"BucketName":"enver-dev-media-926925605666","Region":"us-east-1","UploadSigningInstanceRole":"enver-dev-api-runtime",
     "MaxReservationsPerWindow":10,"ReservationWindowMinutes":10}
    """);
var media = runtime["Media"]!.DeepClone().AsObject();
Assert(media["ExpectedBucketOwner"]!.GetValue<string>() == "926925605666");
Assert(media.Remove("ExpectedBucketOwner") && JsonNode.DeepEquals(media, oldMedia));
Assert(JsonNode.DeepEquals(runtime["RescuerEnrollment"], JsonNode.Parse("""
    {"Enabled":false,"RulesVersion":"academic-v1","PolicyVersion":"academic-policy-v1","MaxAttempts":10,"WindowMinutes":10}
    """)));
var enabledRuntime = RuntimeMapping.Map(good, enrollmentEnabled: true);
BindingDiagnostic.InMemory(enabledRuntime);
Assert(enabledRuntime["RescuerEnrollment"]!["Enabled"]!.GetValue<bool>());
enabledRuntime["RescuerEnrollment"]!["Enabled"] = false;
Assert(JsonNode.DeepEquals(enabledRuntime, runtime));
Console.WriteLine("Runtime projection and both 010 variants: 5/5 assertions PASS.");

// The host adds AuthenticationTransport after materialization; model that merge locally,
// without reading the host overlay or exercising any network or origin credential.
foreach (var source in new[] { runtime, withModeration })
{
    var overlaid = source.DeepClone().AsObject();
    overlaid["AuthenticationTransport"] = JsonNode.Parse("""
        {"AllowLocalHttp":false,"DirectConnectionApproved":false,"CloudFront":{"Enabled":true,"OriginSecret":"synthetic-local-overlay-fixture-only"}}
        """);
    BindingDiagnostic.InMemory(overlaid);
    Assert(overlaid["AuthenticationTransport"]?["CloudFront"]?["Enabled"]?.GetValue<bool>() == true);
    Assert(sections.All(name => JsonNode.DeepEquals(overlaid[name], source[name])));
}
Console.WriteLine("PASS CloudFront overlay coexistence (synthetic binding only)");
await ObservabilityTests.Run(good, secretValues, sections);
await ConfigParseRegressionTests.Run(good, secretValues);
await IdentityContractTests.Run();

sealed class LocalOnlyRuntime : IDeliveryRuntime, IRuntimeFileStore
{
    public IRuntimeFileStore Files => this;
    public void Prepare() => throw new UnauthorizedAccessException("LOCAL-CANARY-never-a-secret");
    public IRuntimeFileAttempt CreateTemporary() => throw new InvalidOperationException();
    public Task<ISecretReader> ResolveCredentials(CancellationToken cancellationToken) => throw new InvalidOperationException();
    public void ValidateRuntime(DeliveryTrace trace) => throw new FileNotFoundException("LOCAL-CANARY-never-a-secret");
    public void Dispose() { }
}

sealed class FakeReader(Dictionary<string, string> payloads, bool fail = false) : ISecretReader
{
    public Task<string> Read(SecretPin pin, CancellationToken cancellationToken) => fail
        ? throw new Exception("LOCAL-CANARY-never-a-secret") : Task.FromResult(payloads[pin.Name]);
}
sealed class FakeSecretsClient(Dictionary<string, string> payloads, SecretPin? optional = null) : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
{
    internal readonly List<SecretPin> Calls = [];
    internal bool BadVersion, Throw;
    public override Task<GetSecretValueResponse> GetSecretValueAsync(GetSecretValueRequest request, CancellationToken cancellationToken = default)
    {
        var pin = optional?.Arn == request.SecretId ? optional! : Pins.All.Single(p => p.Arn == request.SecretId);
        if (request.VersionId != pin.Version || request.VersionStage is not null) throw new Exception("Pin test failed.");
        Calls.Add(pin);
        if (Throw) throw new Exception("LOCAL-CANARY-never-a-secret");
        return Task.FromResult(new GetSecretValueResponse { ARN = pin.Arn, VersionId = BadVersion ? "invalid" : pin.Version,
            SecretString = payloads[pin.Name], HttpStatusCode = HttpStatusCode.OK });
    }
}
