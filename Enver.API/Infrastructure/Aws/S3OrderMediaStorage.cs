using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Enver.API.Features.Media;
using Microsoft.Extensions.Options;

namespace Enver.API.Infrastructure.Aws;

public sealed class S3OrderMediaStorage(IOptions<MediaOptions> options, IMediaSigningCredentials credentials, TimeProvider clock) : IOrderMediaStorage
{
    public const int ReadLifetimeSeconds = 300;
    private const string Marker = "x-amz-meta-enver-attachment";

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

    public async Task CopyIfAbsentAsync(string source, string target, MediaObject verified, string attachment, CancellationToken token)
    {
        try
        {
            using var client = await OpenAsync(token);
            if (client is not null)
                await client.CopyObjectAsync(BuildCopy(options.Value.BucketName!, options.Value.ExpectedBucketOwner!, source, target, verified, attachment), token);
        }
        // Unknown reply, denied copy, or concurrent winner: caller reconciles via final HEAD only.
        catch (Exception) when (!token.IsCancellationRequested) { }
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
