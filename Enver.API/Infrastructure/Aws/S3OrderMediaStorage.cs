using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Enver.API.Features.Media;
using Microsoft.Extensions.Options;

namespace Enver.API.Infrastructure.Aws;

public sealed class S3OrderMediaStorage(IOptions<MediaOptions> options, IMediaSigningCredentials credentials, TimeProvider clock) : IOrderMediaStorage, IAccountMediaVersionCleanup, IAccountMediaVersionAbsence, IManagedMediaStorage, IManagedUploadEvidence
{
    public const int ReadLifetimeSeconds = 300;
    private const string Marker = "x-amz-meta-enver-attachment";
    private const string AttemptMarker = "x-amz-meta-enver-write-attempt";

    public async Task<MediaCopyOutcome> PutAsync(string key, string mime, Stream content, long length, Guid attempt, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            if (client is null) return MediaCopyOutcome.Rejected;
            var request = new PutObjectRequest
            {
                BucketName = options.Value.BucketName, ExpectedBucketOwner = options.Value.ExpectedBucketOwner,
                Key = key, ContentType = mime, InputStream = content, AutoCloseStream = false, IfNoneMatch = "*"
            };
            request.Headers.ContentLength = length;
            request.Metadata.Add(AttemptMarker, attempt.ToString("D"));
            token.ThrowIfCancellationRequested();
            var response = await client.PutObjectAsync(request, token);
            return response.HttpStatusCode == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(response.ETag)
                ? MediaCopyOutcome.Completed : MediaCopyOutcome.Unknown;
        }
        catch (AmazonS3Exception ex) when ((ex.StatusCode, ex.ErrorCode) is
            (HttpStatusCode.PreconditionFailed, "PreconditionFailed") or (HttpStatusCode.Forbidden, "AccessDenied"))
        { return MediaCopyOutcome.Rejected; }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or OperationCanceledException or TimeoutException or IOException or HttpRequestException)
        { return MediaCopyOutcome.Unknown; }
    }

    async Task<MediaCleanupOutcome> IAccountMediaVersionCleanup.DeleteAndConfirmAbsentAsync(string key, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            return client is null ? MediaCleanupOutcome.NotConfirmable : await DeleteExactAsync(client,
                options.Value.BucketName!, options.Value.ExpectedBucketOwner!, key, token);
        }
        catch (Exception ex) when (ex is AmazonClientException or TimeoutException or OperationCanceledException or IOException or HttpRequestException)
        { return MediaCleanupOutcome.Unavailable; }
    }

    async Task<bool> IAccountMediaVersionAbsence.ConfirmAbsentAsync(string key, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        try
        {
            using var client = await OpenAsync(token);
            return client is not null && await ListExactAsync(client, options.Value.BucketName!,
                options.Value.ExpectedBucketOwner!, key, token) is { Count: 0 };
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or TimeoutException or OperationCanceledException or IOException or HttpRequestException)
        { return false; }
    }

    internal static async Task<MediaCleanupOutcome> DeleteExactAsync(IAmazonS3 client, string bucket, string owner,
        string key, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) return MediaCleanupOutcome.NotConfirmable;
        try
        {
            var versions = await ListExactAsync(client, bucket, owner, key, token);
            if (versions is null) return MediaCleanupOutcome.NotConfirmable;
            foreach (var version in versions)
            {
                token.ThrowIfCancellationRequested();
                // The literal "null" targets the null representation; never omit VersionId,
                // which could create a new delete marker rather than erase a representation.
                var deleted = await client.DeleteObjectAsync(new DeleteObjectRequest
                {
                    BucketName = bucket, ExpectedBucketOwner = owner, Key = key, VersionId = version
                }, token);
                if (deleted.HttpStatusCode != HttpStatusCode.NoContent) return MediaCleanupOutcome.Unavailable;
            }

            var remaining = await ListExactAsync(client, bucket, owner, key, token);
            if (remaining is not { Count: 0 }) return MediaCleanupOutcome.NotConfirmable;
            return versions.Count == 0 ? MediaCleanupOutcome.AlreadyAbsentAndConfirmed : MediaCleanupOutcome.DeletedAndConfirmed;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        { return MediaCleanupOutcome.NotConfirmable; }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or TimeoutException or OperationCanceledException or IOException or HttpRequestException)
        { return MediaCleanupOutcome.Unavailable; }

    }

    async Task<bool> IManagedUploadEvidence.ConfirmCommittedAsync(string exactKey, Guid attempt, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            return client is not null && await ConfirmExactAttemptAsync(client, options.Value.BucketName!,
                options.Value.ExpectedBucketOwner!, exactKey, attempt, token);
        }
        catch (Exception ex) when (ex is AmazonServiceException or AmazonClientException or TimeoutException or OperationCanceledException or IOException or HttpRequestException)
        { return false; }
    }

    internal static async Task<bool> ConfirmExactAttemptAsync(IAmazonS3 client, string bucket, string owner,
        string key, Guid attempt, CancellationToken token)
    {
        var versions = await ListExactAsync(client, bucket, owner, key, token, includeMarkers: false);
        if (versions is null) return false;
        foreach (var version in versions)
        {
            var response = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            { BucketName = bucket, ExpectedBucketOwner = owner, Key = key, VersionId = version }, token);
            if (response.HttpStatusCode == HttpStatusCode.OK && response.Metadata[AttemptMarker] == attempt.ToString("D")) return true;
        }
        return false;
    }

    private static async Task<HashSet<string>?> ListExactAsync(IAmazonS3 client, string bucket, string owner, string key,
        CancellationToken token, bool includeMarkers = true)
    {
            var result = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<(string, string?)>();
            string? keyMarker = null, versionMarker = null;
            do
            {
                token.ThrowIfCancellationRequested();
                var page = await client.ListVersionsAsync(new ListVersionsRequest
                {
                    BucketName = bucket, ExpectedBucketOwner = owner, Prefix = key,
                    KeyMarker = keyMarker, VersionIdMarker = versionMarker
                }, token);
                token.ThrowIfCancellationRequested();
                if (page.HttpStatusCode != HttpStatusCode.OK) return null;
                // The SDK exposes Version and DeleteMarker entries together in Versions.
                foreach (var item in page.Versions ?? [])
                {
                    if (!string.Equals(item.Key, key, StringComparison.Ordinal)) continue;
                    if (string.IsNullOrWhiteSpace(item.VersionId)) return null;
                    if (includeMarkers || item.IsDeleteMarker != true) result.Add(item.VersionId);
                }
                if (page.IsTruncated == false) return result;
                if (page.IsTruncated != true || string.IsNullOrEmpty(page.NextKeyMarker)
                    || (string.Equals(page.NextKeyMarker, key, StringComparison.Ordinal) && string.IsNullOrEmpty(page.NextVersionIdMarker))
                    || !visited.Add((page.NextKeyMarker, page.NextVersionIdMarker))) return null;
                keyMarker = page.NextKeyMarker;
                versionMarker = page.NextVersionIdMarker;
            } while (true);
    }

    public async Task<(MediaLookup Status, MediaObject? Object)> HeadAsync(string key, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            if (client is null) return (MediaLookup.Unavailable, null);
            var response = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = options.Value.BucketName, Key = key, ExpectedBucketOwner = options.Value.ExpectedBucketOwner
            }, token);
            return (MediaLookup.Found, new(response.Headers.ContentType, response.Headers.ContentLength,
                response.ETag, response.VersionId, response.Metadata[Marker]));
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound && e.ErrorCode is (null or "NotFound" or "NoSuchKey"))
        { return (MediaLookup.Missing, null); }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.Forbidden) { return (MediaLookup.AccessDenied, null); }
        catch (Exception) when (!token.IsCancellationRequested) { return (MediaLookup.Unavailable, null); }
    }

    public static CopyObjectRequest BuildCopy(string bucket, string account, string source, string target, MediaObject verified, string attachment)
    {
        var request = new CopyObjectRequest
        {
            SourceBucket = bucket, SourceKey = source, SourceVersionId = verified.VersionId,
            DestinationBucket = bucket, DestinationKey = target, ExpectedBucketOwner = account, ExpectedSourceBucketOwner = account,
            ETagToMatch = verified.ETag, IfNoneMatch = "*", MetadataDirective = S3MetadataDirective.REPLACE,
            TaggingDirective = TaggingDirective.REPLACE
        };
        request.Headers.ContentType = verified.ContentType;
        request.Headers.CacheControl = "private, no-store";
        request.Metadata[Marker] = attachment;
        return request;
    }

    public async Task<MediaCopyOutcome> CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            if (client is null) return MediaCopyOutcome.Rejected;
            token.ThrowIfCancellationRequested();
            var response = await client.CopyObjectAsync(BuildCopy(options.Value.BucketName!, options.Value.ExpectedBucketOwner!, source, target, verified, attachment), token);
            return response.HttpStatusCode == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(response.ETag)
                ? MediaCopyOutcome.Completed : MediaCopyOutcome.Unknown;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed && ex.ErrorCode == "PreconditionFailed")
        { return MediaCopyOutcome.Rejected; }
        // HEAD can reconcile business visibility, not whether this particular write is terminal.
        catch (Exception) when (!token.IsCancellationRequested) { return MediaCopyOutcome.Unknown; }
    }

    public async Task<IReadOnlyDictionary<string, string>?> SignReadsAsync(IReadOnlyList<string> keys, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            if (client is null) return null;
            var expires = clock.GetUtcNow().AddSeconds(ReadLifetimeSeconds).UtcDateTime;
            var urls = new Dictionary<string, string>(keys.Count, StringComparer.Ordinal);
            foreach (var key in keys)
            {
                token.ThrowIfCancellationRequested();
                urls.Add(key, await client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
                {
                    BucketName = options.Value.BucketName, Key = key, Expires = expires, Verb = HttpVerb.GET, Protocol = Protocol.HTTPS
                }).WaitAsync(token));
            }
            return urls;
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    public async Task<string?> SignVersionAsync(Features.ContentModeration.ModerationImage image, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            return client is null ? null : await client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
            {
                BucketName = options.Value.BucketName, Key = image.Key, VersionId = image.VersionId,
                Expires = clock.GetUtcNow().AddSeconds(ReadLifetimeSeconds).UtcDateTime, Verb = HttpVerb.GET, Protocol = Protocol.HTTPS
            }).WaitAsync(token);
        }
        catch (Exception) when (!token.IsCancellationRequested) { return null; }
    }

    private async Task<AmazonS3Client?> OpenAsync(CancellationToken token)
    {
        var config = options.Value;
        if (string.IsNullOrWhiteSpace(config.BucketName) || string.IsNullOrWhiteSpace(config.Region) ||
            config.ExpectedBucketOwner is not { Length: 12 } owner || !owner.All(char.IsAsciiDigit)) return null;
        var session = await credentials.GetAsync(token).WaitAsync(token);
        return session is { UseToken: true } ? new AmazonS3Client(new SessionAWSCredentials(session.AccessKey, session.SecretKey, session.Token),
            new AmazonS3Config { RegionEndpoint = RegionEndpoint.GetBySystemName(config.Region), MaxErrorRetry = 0 }) : null;
    }
}
