using System.Security.Cryptography;
using System.Text;
using Enver.API.Features.Orders.Core;
using Enver.API.Http;

namespace Enver.API.Features.Media;

public interface IOrderMediaReservations
{
    Task<(MediaLookup Status, MediaReservation? Reservation)> FindOwnedAsync(Guid mediaId, Guid owner, RequestBudget budget);
    Task<MediaLookup> CheckActiveOwnerAsync(Guid owner, RequestBudget budget);
    Task<bool> StartCopyAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget);
    Task FinishCopyAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget);
}

public enum MediaLookup { Found, Missing, AccessDenied, Unavailable }
public enum MediaAttachment { Ready, NotFound, NotUsable, Unavailable }
public enum MediaCopyOutcome { Unknown, Completed, Rejected }
public sealed record MediaObject(string ContentType, long Size, string? ETag, string? VersionId, string? Attachment);

public interface IOrderMediaStorage
{
    Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token);
    Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token);
    Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token);
}

public sealed class OrderMediaService(IOrderMediaReservations reservations, IOrderMediaStorage storage, TimeProvider clock)
{
    public Task<MediaAttachment> PrepareAsync(Guid owner, Guid mediaId, Guid createKey, string fingerprint, RequestBudget budget) =>
        PrepareMarkedAsync(owner, mediaId,
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes($"v1:{owner:D}:{createKey:D}:{fingerprint}"))), budget);

    // Only the backend supplies markers; the destination and conditional promotion are shared across purposes.
    internal async Task<MediaAttachment> PrepareMarkedAsync(Guid owner, Guid mediaId, string marker, RequestBudget budget)
    {
        var (status, reservation) = await reservations.FindOwnedAsync(mediaId, owner, budget);
        if (budget.Cause != BudgetCancellationCause.None) return MediaAttachment.Unavailable;
        if (status == MediaLookup.Missing) return MediaAttachment.NotFound;
        if (status != MediaLookup.Found || reservation is null || reservation.OwnerId != owner || reservation.MediaId != mediaId)
            return MediaAttachment.Unavailable;
        var mime = reservation.ContentType;
        var ext = MediaPresignService.Extension(mime);
        if (reservation.Status != MediaStatus.Pending || ext is null ||
            reservation.ObjectKey != StagingKey(owner, mediaId, ext) ||
            reservation.CreatedAt >= reservation.UploadExpiresAt || reservation.CreatedAt > clock.GetUtcNow().UtcDateTime)
            return MediaAttachment.NotUsable;

        var final = FinalKey(mediaId);
        var (finalStatus, existing) = await storage.HeadAsync(final, budget.Token);
        if (budget.Cause != BudgetCancellationCause.None) return MediaAttachment.Unavailable;
        if (finalStatus == MediaLookup.Found)
            return await AccountRejectionAsync() ?? CheckFinal(existing);
        if (finalStatus == MediaLookup.Unavailable) return MediaAttachment.Unavailable;
        if (clock.GetUtcNow().UtcDateTime >= reservation.UploadExpiresAt)
            return finalStatus == MediaLookup.AccessDenied ? MediaAttachment.Unavailable : MediaAttachment.NotUsable;

        // Without ListBucket S3 may hide an absent target as 403. Never infer absence:
        // the conditional copy itself forbids overwrite, and final HEAD is mandatory.
        var (sourceStatus, source) = await storage.HeadAsync(reservation.ObjectKey, budget.Token);
        if (budget.Cause != BudgetCancellationCause.None) return MediaAttachment.Unavailable;
        if (sourceStatus == MediaLookup.Missing) return MediaAttachment.NotUsable;
        if (sourceStatus != MediaLookup.Found || source is null) return MediaAttachment.Unavailable;
        if (!ValidImage(source, mime) || string.IsNullOrWhiteSpace(source.ETag) ||
            clock.GetUtcNow().UtcDateTime >= reservation.UploadExpiresAt) return MediaAttachment.NotUsable;

        if (await AccountRejectionAsync() is { } rejection) return rejection;
        var attempt = Guid.NewGuid();
        var startedAt = clock.GetUtcNow().UtcDateTime;
        if (startedAt >= reservation.UploadExpiresAt) return MediaAttachment.NotUsable;
        if (!await reservations.StartCopyAsync(owner, mediaId, attempt, startedAt, budget))
            return await AccountRejectionAsync() ?? MediaAttachment.Unavailable;
        // The persisted started state must precede dispatch. Cancellation after dispatch is not
        // proof of rejection. A lost ACK also leaves the attempt unresolved across processes.
        var outcome = await storage.CopyIfAbsentAsync(reservation.ObjectKey, final, source, marker, budget.Token);
        if (outcome is MediaCopyOutcome.Completed or MediaCopyOutcome.Rejected)
            await reservations.FinishCopyAsync(owner, mediaId, attempt, outcome, budget);
        var (confirmedStatus, confirmed) = await storage.HeadAsync(final, budget.Token);
        return budget.Cause == BudgetCancellationCause.None && confirmedStatus == MediaLookup.Found
            ? await AccountRejectionAsync() ?? CheckFinal(confirmed) : MediaAttachment.Unavailable;

        async Task<MediaAttachment?> AccountRejectionAsync() => (await reservations.CheckActiveOwnerAsync(owner, budget)) switch
        {
            MediaLookup.Found when budget.Cause == BudgetCancellationCause.None => null,
            MediaLookup.AccessDenied or MediaLookup.Missing => MediaAttachment.NotUsable,
            _ => MediaAttachment.Unavailable
        };

        MediaAttachment CheckFinal(MediaObject? obj) => obj is not null && ValidImage(obj, mime) && obj.Attachment == marker
            ? MediaAttachment.Ready : MediaAttachment.NotUsable;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> SignVisibleAsync(IEnumerable<Order> orders, Guid viewer, RequestBudget budget)
    {
        var ids = orders.Where(o => o.IsVisibleTo(viewer)).Select(o => o.Draft.MediaId).OfType<Guid>().Distinct().ToArray();
        var urls = new Dictionary<Guid, string>();
        if (ids.Length == 0) return urls;
        var signed = await storage.SignReadsAsync(ids.Select(FinalKey).ToArray(), budget.Token);
        budget.ThrowIfCancellationRequested();
        // A missing read signature only omits the optional image, not a confirmed order.
        if (signed is null) return urls;
        foreach (var id in ids)
        {
            if (signed.TryGetValue(FinalKey(id), out var url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps) urls.Add(id, url);
        }
        return urls;
    }

    private static bool ValidImage(MediaObject obj, string mime) => obj.ContentType == mime && obj.Size is >= 1 and <= MediaPresignService.MaxFileBytes;
    internal static string FinalKey(Guid id) => $"orders/{id:D}";
    internal static string StagingKey(Guid owner, Guid id, string extension) => $"staging/orders/{owner:D}/{id:D}.{extension}";
}
