using Enver.API.Features.Media;
using Enver.API.Infrastructure.MongoDB;

namespace Enver.API.UnitTests;

public sealed class DevelopmentLegacyMediaCutoverTests
{
    [Theory]
    [InlineData("production", true, "enver-dev-media-926925605666", "926925605666", "us-east-1")]
    [InlineData("development", false, "enver-dev-media-926925605666", "926925605666", "us-east-1")]
    [InlineData("development", true, "other-bucket", "926925605666", "us-east-1")]
    [InlineData("development", true, "enver-dev-media-926925605666", "000000000000", "us-east-1")]
    [InlineData("development", true, "enver-dev-media-926925605666", "926925605666", "us-west-2")]
    public void Rejects_any_scope_other_than_the_approved_development_cutover(string environment, bool approvedDigest,
        string bucket, string account, string region)
    {
        var media = new MediaOptions { BucketName = bucket, ExpectedBucketOwner = account, Region = region };
        Assert.Null(DevelopmentLegacyMediaCutover.TryCreate(environment, approvedDigest
            ? DevelopmentLegacyMediaCutover.ApprovedCutoverDigest : "sha256:unapproved", media));
    }
}
