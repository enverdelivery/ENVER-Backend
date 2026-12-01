using System.Security.Cryptography;
using System.Text;
using Enver.API.Configuration;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace Enver.API.Infrastructure.Redis;

internal sealed class RedisRescuerEnrollmentQuota : IRescuerEnrollmentQuota, IDisposable
{
    // A fixed window starts at the first attempt. Subsequent SETs preserve the original expiry.
    // Reply: zero admitted, positive remaining milliseconds, or negative invalid state.
    private const string Consume = """
        local value = redis.call('GET', KEYS[1])
        if not value then
            redis.call('SET', KEYS[1], '1', 'PX', ARGV[2])
            return 0
        end
        if #value > 10 or not string.match(value, '^[1-9]%d*$') then return -1 end
        local count = tonumber(value)
        local ttl = redis.call('PTTL', KEYS[1])
        if count > 2147483647 or ttl < 0 or ttl > tonumber(ARGV[2]) then return -1 end
        if count >= tonumber(ARGV[1]) then return math.max(1, ttl) end
        redis.call('SET', KEYS[1], tostring(count + 1), 'KEEPTTL')
        return 0
        """;

    private readonly RedisConnections connections;
    private readonly string prefix;
    private readonly byte[] key;
    private readonly int timeoutMilliseconds;
    private readonly int maxAttempts;
    private readonly long windowMilliseconds;

    public RedisRescuerEnrollmentQuota(RedisConnections connections, IOptions<RedisOptions> redis,
        IOptions<RateLimitingOptions> rateLimiting, RescuerEnrollmentOptions enrollment)
    {
        this.connections = connections;
        var options = redis.Value;
        var environment = options.NamespacePrefix["enver:".Length..];
        prefix = $"enver:{{{environment}:rescuer-enrollment}}:bucket:";
        timeoutMilliseconds = options.OperationTimeoutMilliseconds;
        maxAttempts = enrollment.MaxAttempts!.Value;
        windowMilliseconds = enrollment.WindowMinutes!.Value * 60_000L;
        var root = Convert.FromBase64String(rateLimiting.Value.PseudonymizationKeyBase64);
        try { key = HMACSHA256.HashData(root, Encoding.UTF8.GetBytes($"enver:rescuer-enrollment:quota:v1:{environment}")); }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    public async ValueTask<EnrollmentQuotaResult> ConsumeAsync(Guid id, RequestBudget budget)
    {
        if (id == Guid.Empty) return new(EnrollmentQuotaStatus.Unavailable);
        using var phase = budget.BeginDependency(timeoutMilliseconds);
        try
        {
            phase.ThrowIfCancellationRequested();
            var db = (await connections.GetMultiplexerAsync(phase.Token)).GetDatabase();
            var opaqueId = Convert.ToHexString(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(id.ToString("N"))));
            phase.ThrowIfCancellationRequested();
            phase.MarkDispatched();
            var result = await db.ScriptEvaluateAsync(Consume, [prefix + opaqueId], [maxAttempts, windowMilliseconds],
                CommandFlags.DemandMaster | CommandFlags.NoRedirect).WaitAsync(phase.Token);
            phase.ThrowIfCancellationRequested();
            return (long)result switch
            {
                0 => new(EnrollmentQuotaStatus.Allowed),
                var wait when wait > 0 && wait <= windowMilliseconds => new(EnrollmentQuotaStatus.Limited, TimeSpan.FromMilliseconds(wait)),
                _ => new(EnrollmentQuotaStatus.Unavailable)
            };
        }
        catch (Exception ex) when (ex is RedisException or OperationCanceledException or ObjectDisposedException or InvalidCastException)
        {
            // A lost reply may have consumed quota. Do not retry or admit the request.
            return new(EnrollmentQuotaStatus.Unavailable);
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
