using Enver.API.Http;

namespace Enver.API.Features.Media;

public interface IManagedMediaWrites
{
    Task<bool> StartUploadAsync(Guid owner, Guid mediaId, Guid attempt, DateTime startedAt, RequestBudget budget);
    Task<bool> FinishUploadAsync(Guid owner, Guid mediaId, Guid attempt, MediaCopyOutcome outcome, RequestBudget budget);
}

public interface IManagedMediaStorage
{
    Task<MediaCopyOutcome> PutAsync(string key, string mime, Stream content, long length, Guid attempt, CancellationToken token);
}

public sealed class ManagedMediaUpload(IOrderMediaReservations reservations, IManagedMediaWrites writes,
    IManagedMediaStorage storage, TimeProvider clock)
{
    public async Task<int> ExecuteAsync(Guid owner, Guid id, string mime, Stream content, long length, RequestBudget budget)
    {
        if (length is < 1 or > MediaPresignService.MaxFileBytes) return length < 1 ? 400 : 413;
        if (MediaPresignService.Extension(mime) is not { } extension) return 415;
        var active = await reservations.CheckActiveOwnerAsync(owner, budget);
        if (active != MediaLookup.Found) return active == MediaLookup.Unavailable ? 503 : 403;
        var (lookup, reservation) = await reservations.FindOwnedAsync(id, owner, budget);
        if (lookup == MediaLookup.Missing) return 404;
        if (lookup != MediaLookup.Found || reservation is null) return 503;
        var now = clock.GetUtcNow().UtcDateTime;
        if (reservation.OwnerId != owner || reservation.MediaId != id || !reservation.Managed || reservation.Status != MediaStatus.Pending ||
            reservation.ObjectKey != OrderMediaService.StagingKey(owner, id, extension) || now >= reservation.UploadExpiresAt)
            return 409;
        if (reservation.ContentType != mime) return 415;
        var attempt = Guid.NewGuid();
        if (!await writes.StartUploadAsync(owner, id, attempt, now, budget)) return 503;
        var result = await storage.PutAsync(reservation.ObjectKey, mime, content, length, attempt, budget.Token);
        if (!await writes.FinishUploadAsync(owner, id, attempt, result, budget) || result != MediaCopyOutcome.Completed)
            return 503;
        return 200;
    }
}
