namespace Enver.API.Features.Media;

internal enum MediaCleanupOutcome { DeletedAndConfirmed, AlreadyAbsentAndConfirmed, StillReferenced, Unavailable, NotConfirmable }

// Implementations must confirm absence of both the visible object and every recoverable version.
// A HEAD, a delete marker or an unconfirmed delete is not sufficient.
internal interface IAccountMediaVersionCleanup
{
    Task<MediaCleanupOutcome> DeleteAndConfirmAbsentAsync(string key, CancellationToken token);
}

internal interface IAccountMediaVersionAbsence
{
    Task<bool> ConfirmAbsentAsync(string key, CancellationToken token);
}

internal interface IManagedUploadEvidence
{
    Task<bool> ConfirmCommittedAsync(string exactKey, Guid attempt, CancellationToken token);
}

internal static class AccountMediaCleanup
{
    internal static async Task<MediaCleanupOutcome> ExecuteAsync(bool drainConfirmed,
        Func<CancellationToken, Task<bool>> isStillReferenced, Func<CancellationToken, Task<bool>> targetVerified,
        IReadOnlyList<string> keys, IAccountMediaVersionCleanup storage,
        Func<CancellationToken, Task<bool>> removeReservation, CancellationToken token)
    {
        if (!drainConfirmed) return MediaCleanupOutcome.Unavailable;
        try
        {
            token.ThrowIfCancellationRequested();
            if (await isStillReferenced(token)) return MediaCleanupOutcome.StillReferenced;
            if (keys.Count == 0 || !await targetVerified(token)) return MediaCleanupOutcome.NotConfirmable;

            var deleted = false;
            foreach (var key in keys)
            {
                var outcome = await storage.DeleteAndConfirmAbsentAsync(key, token);
                if (outcome is not (MediaCleanupOutcome.DeletedAndConfirmed or MediaCleanupOutcome.AlreadyAbsentAndConfirmed))
                    return outcome == MediaCleanupOutcome.NotConfirmable ? outcome : MediaCleanupOutcome.Unavailable;
                deleted |= outcome == MediaCleanupOutcome.DeletedAndConfirmed;
            }

            token.ThrowIfCancellationRequested();
            if (!await removeReservation(token)) return MediaCleanupOutcome.Unavailable;
            return deleted ? MediaCleanupOutcome.DeletedAndConfirmed : MediaCleanupOutcome.AlreadyAbsentAndConfirmed;
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or IOException or System.Net.Http.HttpRequestException)
        { return MediaCleanupOutcome.Unavailable; }
    }
}
