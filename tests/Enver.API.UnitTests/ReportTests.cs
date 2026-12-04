using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Enver.API.Features.Media;
using Enver.API.Features.Orders.Application;
using Enver.API.Features.Reports;
using Enver.API.Http;
using Microsoft.AspNetCore.Http;

namespace Enver.API.UnitTests;

public sealed class ReportTests
{
    private const string Category = "Otro motivo";
    private static readonly string Root = Convert.ToBase64String(new byte[32]);

    [Theory]
    [InlineData("Llegó demasiado tarde")]
    [InlineData("Producto incorrecto o en mal estado")]
    [InlineData("Producto incompleto")]
    [InlineData("No recibí mi pedido")]
    [InlineData("Problema o conducta inapropiada")]
    [InlineData("Otro motivo")]
    public async Task Report_parser_accepts_exact_categories_and_normalizes_description(string category)
    {
        var parsed = await ParseAsync(JsonSerializer.Serialize(new { category, description = "  aquí\r\nallá\raquí\n  ", mediaId = (Guid?)null }));
        Assert.Equal(new ReportInput(category, "aquí\nallá\naquí", null), parsed.Input);
    }

    [Theory]
    [InlineData("""{"category":"otro motivo","description":"texto"}""")]
    [InlineData("""{"category":"Otro motivo.","description":"texto"}""")]
    [InlineData("""{"category":"Otro motivo","description":"\ttexto"}""")]
    [InlineData("""{"category":"Otro motivo","description":"\u061ctexto"}""")]
    [InlineData("""{"category":"Otro motivo","description":"texto\u2069"}""")]
    [InlineData("""{"category":"Otro motivo","description":"\uD800"}""")]
    [InlineData("""{"category":"Otro motivo","description":"   "}""")]
    [InlineData("""{"category":"Otro motivo","description":"x","description":"y"}""")]
    [InlineData("""{"category":"Otro motivo","description":"x","authorId":"otro"}""")]
    [InlineData("""{"category":"Otro motivo","description":"x","mediaId":"https://example.invalid"}""")]
    [InlineData("""{"category":"Otro motivo","description":"x","mediaId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"category":"Otro motivo","description":"x",}""")]
    public async Task Report_parser_rejects_invalid_json_or_values(string json)
    {
        Assert.Equal((400, null), await ParseAsync(json));
    }

    [Fact]
    public async Task Report_parser_counts_utf16_and_enforces_wire_limits()
    {
        var boundary = string.Concat(Enumerable.Repeat("📦", 140));
        Assert.NotNull((await ParseAsync(JsonSerializer.Serialize(new { category = Category, description = boundary }))).Input);
        Assert.Equal((400, null), await ParseAsync(JsonSerializer.Serialize(new { category = Category, description = boundary + "a" })));
        Assert.Equal((413, null), await ParseAsync(new string(' ', 4097)));
        Assert.Equal((415, null), await ParseAsync("""{}""", "application/json; charset=utf-16"));
        var http = new DefaultHttpContext();
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream([0xc0, 0x80]);
        Assert.Equal((400, null), await ReportInput.ReadAsync(http.Request, default));
    }

    [Fact]
    public void Report_cursor_rejects_other_subject_order_scope_and_tampering()
    {
        var reports = new ReportCursor(Root);
        var author = Guid.NewGuid();
        var position = new ReportPosition(DateTime.UtcNow, Guid.NewGuid());
        var value = reports.Encode(author, position);
        Assert.True(reports.TryDecode(value, author, out var roundTrip));
        Assert.Equal(position, roundTrip);
        Assert.False(reports.TryDecode(value, Guid.NewGuid(), out _));
        Assert.False(reports.TryDecode((value[0] == 'A' ? "B" : "A") + value[1..], author, out _));
        var orders = new OrderCursor(Root);
        Assert.False(reports.TryDecode(orders.Encode(OrderListing.Mine, author, new(position.CreatedAt, position.Id)), author, out _));
        Assert.False(orders.TryDecode(value, OrderListing.Mine, author, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Report_and_order_use_one_immutable_slot_with_purpose_specific_replays(bool reportWins)
    {
        var author = Guid.NewGuid();
        var fixture = new MediaFixture(author);
        var orders = new OrderMediaService(fixture, fixture, TimeProvider.System);
        var reports = new ReportEvidenceService(orders, fixture, Root);
        using var budget = new RequestBudget(3000, default);
        var input = new ReportInput(Category, "texto privado", fixture.Id);
        var rescuer = Guid.NewGuid();
        fixture.ActiveCounterpart = rescuer;
        var row = new Report(Guid.NewGuid(), Guid.NewGuid(), author, rescuer, input.Category, input.Description, fixture.Id, DateTime.UtcNow);
        var orderKey = Guid.NewGuid();

        Task<MediaAttachment> Order() => orders.PrepareAsync(author, fixture.Id, orderKey, "fingerprint", budget);
        Task<MediaAttachment> Report() => reports.PrepareAsync(row.OrderId, author, input, budget);
        Assert.Equal(MediaAttachment.NotFound, await reports.PrepareAsync(row.OrderId, Guid.NewGuid(), input, budget));
        Assert.Equal(0, fixture.Heads);
        if (reportWins)
        {
            Assert.Equal(MediaAttachment.Ready, await Report());
            Assert.Equal(MediaAttachment.NotUsable, await Order());
            Assert.Equal(MediaAttachment.Ready, await Report());
            Assert.Equal(MediaAttachment.NotUsable, await reports.PrepareAsync(row.OrderId, author, input with { Description = "otro" }, budget));
            Assert.Equal((false, null), await reports.SignAsync(row with { OrderId = Guid.NewGuid() }, budget));
            Assert.Equal(0, fixture.Signs);
            var signature = await reports.SignAsync(row, budget);
            Assert.True(signature.Verified);
            Assert.StartsWith("https://media.invalid/", signature.Url);
            fixture.FailSigning = true;
            Assert.Equal((true, null), await reports.SignAsync(row, budget));
            var signs = fixture.Signs;
            fixture.ActiveCounterpart = null;
            Assert.Equal((false, null), await reports.SignAsync(row, budget));
            Assert.Equal(signs, fixture.Signs);
        }
        else
        {
            Assert.Equal(MediaAttachment.Ready, await Order());
            Assert.Equal(MediaAttachment.NotUsable, await Report());
            Assert.Equal((false, null), await reports.SignAsync(row, budget));
            Assert.Equal(0, fixture.Signs);
            Assert.Equal(MediaAttachment.Ready, await Order());
        }
        Assert.Equal(1, fixture.Copies);
        Assert.Equal(2, fixture.Objects.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Report_promotion_races_other_purposes_or_reports_without_overwrite(bool againstOrder)
    {
        var author = Guid.NewGuid();
        var fixture = new MediaFixture(author);
        var orders = new OrderMediaService(fixture, fixture, TimeProvider.System);
        var reports = new ReportEvidenceService(orders, fixture, Root);
        var rendezvous = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrivals = 0;
        fixture.BeforeCopy = token =>
        {
            if (Interlocked.Increment(ref arrivals) == 2) rendezvous.SetResult();
            return rendezvous.Task.WaitAsync(token);
        };
        using var first = new RequestBudget(3000, default);
        using var second = new RequestBudget(3000, default);
        var input = new ReportInput(Category, "texto privado", fixture.Id);
        var firstOrder = Guid.NewGuid();
        var outcomes = await Task.WhenAll(reports.PrepareAsync(firstOrder, author, input, first),
            againstOrder ? orders.PrepareAsync(author, fixture.Id, Guid.NewGuid(), "fingerprint", second) :
                reports.PrepareAsync(Guid.NewGuid(), author, input, second));
        Assert.Single(outcomes, status => status == MediaAttachment.Ready);
        Assert.Single(outcomes, status => status == MediaAttachment.NotUsable);
        Assert.Equal(1, fixture.Copies);
    }

    private static Task<(int Status, ReportInput? Input)> ParseAsync(string text, string type = "application/json")
    {
        var http = new DefaultHttpContext();
        http.Request.ContentType = type;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return ReportInput.ReadAsync(http.Request, default);
    }

    private sealed class MediaFixture : IOrderMediaReservations, IOrderMediaStorage
    {
        private readonly MediaReservation reservation;
        public readonly ConcurrentDictionary<string, MediaObject> Objects = new();
        public Guid Id => reservation.MediaId;
        public int Heads, Copies, Signs;
        public bool FailSigning;
        public Guid? ActiveCounterpart;
        public Func<CancellationToken, Task>? BeforeCopy;

        public MediaFixture(Guid author)
        {
            var id = Guid.NewGuid();
            var key = $"staging/orders/{author:D}/{id:D}.png";
            var now = DateTime.UtcNow.AddSeconds(-1);
            reservation = new(id, author, key, "image/png", MediaStatus.Pending, now, now.AddMinutes(5));
            Objects[key] = new("image/png", 21, "synthetic-etag", null, null);
        }

        public Task<MediaLookup> CheckActiveOwnerAsync(Guid owner, RequestBudget budget) =>
            Task.FromResult(owner == reservation.OwnerId || owner == ActiveCounterpart ? MediaLookup.Found : MediaLookup.AccessDenied);
        public Task<bool> StartCopyAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget) => Task.FromResult(true);
        public Task FinishCopyAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget) => Task.CompletedTask;

        public Task<(MediaLookup Status, MediaReservation? Reservation)> FindOwnedAsync(Guid mediaId, Guid owner, RequestBudget budget) =>
            Task.FromResult<(MediaLookup, MediaReservation?)>(mediaId == Id && owner == reservation.OwnerId
                ? (MediaLookup.Found, reservation) : (MediaLookup.Missing, null));

        public Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token)
        {
            Heads++;
            return Task.FromResult<(MediaLookup, MediaObject?)>(Objects.TryGetValue(key, out var obj)
                ? (MediaLookup.Found, obj) : (MediaLookup.Missing, null));
        }

        public async Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
        {
            if (BeforeCopy is { } wait) await wait(token);
            if (Objects.GetValueOrDefault(source) != verified || !Objects.TryAdd(target, verified with { Attachment = attachment }))
                return MediaCopyOutcome.Rejected;
            Interlocked.Increment(ref Copies);
            return MediaCopyOutcome.Completed;
        }

        public Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token)
        {
            Signs++;
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(FailSigning ? null : keys.ToDictionary(k => k, k => $"https://media.invalid/{k}"));
        }
    }
}
