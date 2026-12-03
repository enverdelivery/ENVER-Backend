using System.Net;
using Amazon;
using Amazon.S3;
using Amazon.S3.Model;
using Enver.API.Features.Media;
using Enver.API.Infrastructure.Aws;

namespace Enver.API.UnitTests;

public sealed class S3AccountMediaCleanupTests
{
    private const string Key = "orders/00000000-0000-0000-0000-000000000001";
    private const string Bucket = "synthetic-media";
    private const string Owner = "123456789012";

    [Theory]
    [InlineData("absent", nameof(MediaCleanupOutcome.AlreadyAbsentAndConfirmed))]
    [InlineData("single", nameof(MediaCleanupOutcome.DeletedAndConfirmed))]
    [InlineData("null", nameof(MediaCleanupOutcome.DeletedAndConfirmed))]
    [InlineData("multiple", nameof(MediaCleanupOutcome.DeletedAndConfirmed))]
    [InlineData("markers", nameof(MediaCleanupOutcome.DeletedAndConfirmed))]
    [InlineData("pages", nameof(MediaCleanupOutcome.DeletedAndConfirmed))]
    [InlineData("denied-list", nameof(MediaCleanupOutcome.NotConfirmable))]
    [InlineData("denied-delete", nameof(MediaCleanupOutcome.NotConfirmable))]
    [InlineData("broken-pagination", nameof(MediaCleanupOutcome.NotConfirmable))]
    [InlineData("no-version-marker", nameof(MediaCleanupOutcome.NotConfirmable))]
    [InlineData("second-page-fails", nameof(MediaCleanupOutcome.Unavailable))]
    [InlineData("unknown-version", nameof(MediaCleanupOutcome.NotConfirmable))]
    [InlineData("still-present", nameof(MediaCleanupOutcome.NotConfirmable))]
    public async Task Exact_key_and_complete_enumerations_are_required(string scenario, string expectedName)
    {
        using var s3 = new FakeS3 { Scenario = scenario };
        var expected = Enum.Parse<MediaCleanupOutcome>(expectedName);
        Assert.Equal(expected, await Run(s3));
        if (scenario is "broken-pagination" or "no-version-marker" or "second-page-fails" or "denied-list" or "unknown-version" or "absent") Assert.Empty(s3.Deletes);
        if (scenario == "null") Assert.Equal(new[] { "null" }, s3.Deletes);
        if (scenario is "markers" or "pages") Assert.Contains("marker", s3.Deletes);
        if (scenario == "pages") Assert.Contains((Key, "v1"), s3.Cursors);
        if (expected is MediaCleanupOutcome.DeletedAndConfirmed or MediaCleanupOutcome.AlreadyAbsentAndConfirmed)
            Assert.Equal(2, s3.Cursors.Count(x => x == (null, null)));
    }

    [Fact]
    public async Task Partial_delete_is_not_success_and_retry_relists_current_state()
    {
        using var s3 = new FakeS3 { Scenario = "partial" };
        Assert.Equal(MediaCleanupOutcome.Unavailable, await Run(s3));
        Assert.Single(s3.Rows);
        Assert.Equal(3, s3.Deletes.Count);
        s3.Scenario = "retry";
        Assert.Equal(MediaCleanupOutcome.DeletedAndConfirmed, await Run(s3));
        Assert.Empty(s3.Rows);
        Assert.Equal(4, s3.Deletes.Count);
        Assert.Equal(s3.Deletes[2], s3.Deletes[3]);
        Assert.Equal(3, s3.Cursors.Count(x => x == (null, null)));
    }

    private static Task<MediaCleanupOutcome> Run(FakeS3 s3) => S3OrderMediaStorage.DeleteExactAsync(s3, Bucket, Owner, Key, default);

    [Fact]
    public async Task Lost_put_ack_requires_metadata_for_the_exact_listed_version_and_attempt()
    {
        var attempt = Guid.NewGuid();
        using var s3 = new FakeS3 { Scenario = "pages", CommittedAttempt = attempt };
        Assert.False(await S3OrderMediaStorage.ConfirmExactAttemptAsync(s3, Bucket, Owner, Key, Guid.NewGuid(), default));
        Assert.True(await S3OrderMediaStorage.ConfirmExactAttemptAsync(s3, Bucket, Owner, Key, attempt, default));
        Assert.Equal(new[] { "v1", "v1" }, s3.MetadataVersions);
        Assert.Empty(s3.Deletes);
    }

    private sealed class FakeS3() : AmazonS3Client("synthetic", "synthetic", RegionEndpoint.USEast1)
    {
        public string Scenario { get; set; } = "";
        public List<string> Deletes { get; } = [];
        public Guid CommittedAttempt { get; init; }
        public List<string> MetadataVersions { get; } = [];
        public List<(string?, string?)> Cursors { get; } = [];
        private List<string>? rows;
        public List<string> Rows => rows ??= Scenario switch
        {
            "absent" => [], "null" => ["null"], "multiple" or "partial" => ["v1", "v2", "v3"],
            "markers" or "pages" => ["v1", "marker"], _ => ["v1"]
        };

        public override Task<ListVersionsResponse> ListVersionsAsync(ListVersionsRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Key, request.Prefix);
            Assert.Equal(Bucket, request.BucketName);
            Assert.Equal(Owner, request.ExpectedBucketOwner);
            Cursors.Add((request.KeyMarker, request.VersionIdMarker));
            if (Scenario == "denied-list") throw S3(HttpStatusCode.Forbidden);
            var data = Rows.AsEnumerable();
            var truncated = false;
            if (Scenario is "pages" or "broken-pagination" or "no-version-marker" or "second-page-fails" && Rows.Count != 0)
            {
                if (request.KeyMarker is null) { truncated = true; data = data.Take(1); }
                else
                {
                    Assert.Equal(Key, request.KeyMarker);
                    Assert.Equal("v1", request.VersionIdMarker);
                    if (Scenario == "second-page-fails") throw S3(HttpStatusCode.ServiceUnavailable);
                    data = data.Skip(1);
                }
            }
            var versions = data.Select(v => new S3ObjectVersion { Key = Key, VersionId = Scenario == "unknown-version" ? null : v,
                IsDeleteMarker = v == "marker" }).ToList();
            versions.Add(new() { Key = Key + "-other", VersionId = "untouchable" });
            return Task.FromResult(new ListVersionsResponse { HttpStatusCode = HttpStatusCode.OK, IsTruncated = truncated,
                NextKeyMarker = truncated && Scenario != "broken-pagination" ? Key : null,
                NextVersionIdMarker = truncated && Scenario != "no-version-marker" ? "v1" : null,
                Versions = versions });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Key, request.Key);
            Assert.Equal(Bucket, request.BucketName);
            Assert.Equal(Owner, request.ExpectedBucketOwner);
            Deletes.Add(request.VersionId);
            if (Scenario == "denied-delete") throw S3(HttpStatusCode.Forbidden);
            if (Scenario == "partial" && Deletes.Count == 3) throw S3(HttpStatusCode.ServiceUnavailable);
            if (Scenario != "still-present") Assert.True(Rows.Remove(request.VersionId));
            return Task.FromResult(new DeleteObjectResponse { HttpStatusCode = HttpStatusCode.NoContent });
        }

        public override Task<GetObjectMetadataResponse> GetObjectMetadataAsync(GetObjectMetadataRequest request, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Key, request.Key);
            Assert.Equal(Bucket, request.BucketName);
            Assert.Equal(Owner, request.ExpectedBucketOwner);
            MetadataVersions.Add(request.VersionId);
            var response = new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK };
            response.Metadata.Add("x-amz-meta-enver-write-attempt", CommittedAttempt.ToString("D"));
            return Task.FromResult(response);
        }

        private static AmazonS3Exception S3(HttpStatusCode code) => new("synthetic") { StatusCode = code };
    }
}
