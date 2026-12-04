using System.Security.Cryptography;
using System.Text.Json;
using Enver.API.Features.Reports;
using Enver.API.Http;

namespace Enver.API.Features.Media;

// Only composed in controlled local tests until the remote copy contract is qualified.
public sealed class ReportEvidenceService : IReportEvidence
{
    private readonly OrderMediaService promotion;
    private readonly IOrderMediaStorage storage;
    private readonly byte[] key;

    public ReportEvidenceService(OrderMediaService promotion, IOrderMediaStorage storage, string rootKeyBase64)
    {
        this.promotion = promotion;
        this.storage = storage;
        var root = Convert.FromBase64String(rootKeyBase64);
        try { key = HMACSHA256.HashData(root, "enver:reports:evidence:v1"u8); }
        finally { CryptographicOperations.ZeroMemory(root); }
    }

    public Task<MediaAttachment> PrepareAsync(Guid orderId, Guid author, ReportInput input, RequestBudget budget) =>
        input.MediaId is { } id
            ? promotion.PrepareMarkedAsync(author, id, Marker(orderId, author, input.Category, input.Description, id), budget)
            : Task.FromResult(MediaAttachment.NotUsable);

    public async Task<(bool Verified, string? Url)> SignAsync(Report report, RequestBudget budget)
    {
        if (report.MediaId is not { } id || report.Description is not { } description) return (false, null);
        if (!await promotion.HasReadReservationAsync(report.AuthorId, id, budget) || !await ParticipantsMayReadAsync())
            return (false, null);
        var path = OrderMediaService.FinalKey(id);
        var (status, obj) = await storage.HeadAsync(path, budget.Token);
        budget.ThrowIfCancellationRequested();
        if (status != MediaLookup.Found || obj is null || MediaPresignService.Extension(obj.ContentType) is null ||
            obj.Size is < 1 or > MediaPresignService.MaxFileBytes ||
            obj.Attachment != Marker(report.OrderId, report.AuthorId, report.Category, description, id))
            return (false, null);

        var urls = await storage.SignReadsAsync([path], budget.Token);
        budget.ThrowIfCancellationRequested();
        if (!await ParticipantsMayReadAsync()) return (false, null);
        return (true, urls is not null && urls.TryGetValue(path, out var url) &&
            Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme == Uri.UriSchemeHttps ? url : null);

        async Task<bool> ParticipantsMayReadAsync() => await promotion.MayReadParticipantAsync(report.AuthorId, budget) &&
            await promotion.MayReadParticipantAsync(report.RescuerId, budget);
    }

    private string Marker(Guid order, Guid author, string category, string description, Guid media)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { order, author, category, description, media });
        try { return "report:v1:" + Convert.ToHexString(HMACSHA256.HashData(key, payload)); }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }
}
