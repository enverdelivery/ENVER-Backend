using System.Reflection;
using System.Text;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Orders.Contracts;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;
using Enver.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Enver.API.UnitTests;

public sealed class OrderRewardTests
{
    private static readonly Guid Id = Guid.NewGuid(), Key = Guid.NewGuid(), Owner = Guid.NewGuid();
    private const string Valid = """{"incremento":"10.00"}""";
    private static readonly Type Input = typeof(OrderRewardService).Assembly.GetType("Enver.API.Features.Orders.Contracts.OrderRewardInput", true)!;

    [Theory]
    [InlineData("10")]
    [InlineData("10.0")]
    [InlineData("010.00")]
    public async Task Parser_preserves_UUIDs_and_normalizes_exact_decimal(string delta)
    {
        var result = await Parse(Encoding.UTF8.GetBytes($$"""{"incremento":"{{delta}}"}"""), Id.ToString("D"), [Key.ToString("D")]);
        Assert.Equal(0, result.Status);
        Assert.Equal(Id, Input.GetProperty("OrderId")!.GetValue(result.Value));
        Assert.Equal(Key, Input.GetProperty("Key")!.GetValue(result.Value));
        Assert.Equal(10.00m, Assert.IsType<decimal>(Input.GetProperty("Delta")!.GetValue(result.Value)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("{\"incremento\":null}")]
    [InlineData("{\"incremento\":\"\"}")]
    [InlineData("{\"incremento\":\"0\"}")]
    [InlineData("{\"incremento\":\"-1\"}")]
    [InlineData("{\"incremento\":\"1.001\"}")]
    [InlineData("{\"incremento\":\"1e1\"}")]
    [InlineData("{\"incremento\":\"abc\"}")]
    [InlineData("{\"incremento\":\"١\"}")]
    [InlineData("{\"incremento\":10}")]
    [InlineData("{\"incremento\":\"1\",\"incremento\":\"2\"}")]
    [InlineData("{\"incremento\":\"1\",\"extra\":null}")]
    [InlineData("{\"incremento\":\"79228162514264337593543950335.01\"}")]
    public async Task Parser_rejects_noncanonical_body(string body) =>
        Assert.Equal((400, null), await Parse(Encoding.UTF8.GetBytes(body), Id.ToString("D"), [Key.ToString("D")]));

    [Theory]
    [InlineData("zero-id")]
    [InlineData("compact-id")]
    [InlineData("missing-key")]
    [InlineData("multiple-keys")]
    [InlineData("invalid-key")]
    [InlineData("zero-key")]
    [InlineData("query")]
    [InlineData("invalid-utf8")]
    [InlineData("oversize")]
    [InlineData("exact-size")]
    public async Task Parser_checks_route_headers_encoding_and_stream_size(string scenario)
    {
        var id = scenario switch { "zero-id" => Guid.Empty.ToString("D"), "compact-id" => Id.ToString("N"), _ => Id.ToString("D") };
        string[] keys = scenario switch
        {
            "missing-key" => [], "multiple-keys" => [Key.ToString("D"), Key.ToString("D")],
            "invalid-key" => ["invalid"], "zero-key" => [Guid.Empty.ToString("D")], _ => [Key.ToString("D")]
        };
        var bytes = scenario == "invalid-utf8" ? new byte[] { 0xff } : Encoding.UTF8.GetBytes(
            Valid.PadRight(scenario == "oversize" ? 4097 : scenario == "exact-size" ? 4096 : Valid.Length));
        var (status, input) = await Parse(bytes, id, keys, scenario == "query" ? "?ownerId=other" : "");
        Assert.Equal(scenario switch { "oversize" => 413, "exact-size" => 0, _ => 400 }, status);
        Assert.Equal(status == 0, input is not null);
    }

    [Theory]
    [InlineData("Applied", "", "Applied", 1, 0)]
    [InlineData("wrong-owner", "", "NotFound", 0, 0)]
    [InlineData("missing-order", "", "NotFound", 0, 0)]
    [InlineData("prepare-fails", "", "Unavailable", 0, 0)]
    [InlineData("StateConflict", "", "StateConflict", 1, 0)]
    [InlineData("LimitExceeded", "", "LimitExceeded", 1, 0)]
    [InlineData("Unavailable", "", "Unavailable", 1, 0)]
    [InlineData("ReceiptExists", "", "Replay", 1, 0)]
    [InlineData("different-delta", "", "IdempotencyConflict", 1, 0)]
    [InlineData("CommitUnknown", "ReceiptExists", "Replay", 1, 1)]
    [InlineData("CommitUnknown", "NoReceipt", "Unavailable", 1, 1)]
    [InlineData("CommitUnknown", "Unavailable", "Unavailable", 1, 1)]
    public async Task Service_maps_authority_and_never_retries_uncertain_write(string write, string read, string expected, int writes, int reads)
    {
        var now = DateTime.UtcNow;
        var order = new Order(Id, Owner, null, "Fixture", new(OrderCategory.Food, "Fixture", null, 20m,
            new("Local", null, null, null, null), DeliveryPreference.Now, null), "MXN", OrderStatus.Published, now, now, null);
        var current = order with { Draft = order.Draft with { Amount = 30m }, Status = expected == "Replay" ? OrderStatus.Cancelled : order.Status };
        var orders = (RewardStoreProbe)DispatchProxy.Create(typeof(IOrderStore), typeof(RewardStoreProbe));
        orders.Handle = (method, args) =>
        {
            Assert.Equal("FindOwnedAsync", method.Name);
            Assert.Equal(Id, args[0]); Assert.Equal(Owner, args[1]);
            return Task.FromResult(write == "missing-order" ? new OrderStoreResult<Order>(OrderStoreStatus.Missing) :
                new(OrderStoreStatus.Confirmed, write == "wrong-owner" ? order with { OwnerId = Guid.NewGuid() } : order));
        };
        var rewards = RewardStoreProbe.Create();
        int writeCalls = 0, readCalls = 0;
        rewards.Handle = (method, args) =>
        {
            if (method.Name == "PrepareAsync") return Task.FromResult(write != "prepare-fails");
            Assert.Equal(Id, args[0]); Assert.Equal(Owner, args[1]); Assert.Equal(Key, args[2]);
            if (method.Name == "ReadAsync")
            {
                readCalls++;
                return RewardStoreProbe.Result(method, read, current, 10m);
            }
            Assert.Equal("TryIncreaseAsync", method.Name);
            Assert.Equal(10m, Assert.IsType<decimal>(args[3]));
            writeCalls++;
            return RewardStoreProbe.Result(method, write == "different-delta" ? "ReceiptExists" : write, current, write == "different-delta" ? 11m : 10m);
        };
        var service = Activator.CreateInstance(typeof(OrderRewardService), BindingFlags.Instance | BindingFlags.NonPublic, null,
            [orders, rewards, TimeProvider.System, NullLogger<OrderRewardService>.Instance], null)!;
        var input = (await Parse(Encoding.UTF8.GetBytes(Valid), Id.ToString("D"), [Key.ToString("D")])).Value;
        using var budget = new RequestBudget(3000, default);
        var pending = service.GetType().GetMethod("IncreaseAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(service, [Owner, input, budget])!;
        var result = await RewardStoreProbe.ResultAsync(pending);
        Assert.Equal(expected, result.GetType().GetProperty("Outcome")!.GetValue(result)!.ToString());
        Assert.Equal(writes, writeCalls); Assert.Equal(reads, readCalls);
        var value = result.GetType().GetProperty("Order")!.GetValue(result);
        if (expected is "Applied" or "Replay")
        {
            var contract = Input.Assembly.GetType("Enver.API.Features.Orders.Contracts.OrderRewardContract", true)!;
            var detail = Assert.IsType<OrderDetail>(contract.GetMethod("Success")!.Invoke(null, [value, Owner, null]));
            Assert.Equal(Id, detail.Id); Assert.Equal("30.00", detail.Cost); Assert.NotNull(detail.Location);
        }
        else Assert.Null(value);
    }

    private static async Task<(int Status, object? Value)> Parse(byte[] bytes, string id, string[] keys, string query = "")
    {
        var request = new DefaultHttpContext().Request;
        request.ContentType = "application/json";
        request.QueryString = new QueryString(query);
        request.Headers["Idempotency-Key"] = keys;
        using var stream = new MemoryStream(bytes);
        request.Body = stream;
        var result = await RewardStoreProbe.ResultAsync(Input.GetMethod("ReadAsync")!.Invoke(null, [request, id, CancellationToken.None])!);
        return ((int)result.GetType().GetField("Item1")!.GetValue(result)!, result.GetType().GetField("Item2")!.GetValue(result));
    }
}
