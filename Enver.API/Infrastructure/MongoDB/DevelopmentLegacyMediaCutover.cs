using Enver.API.Features.Media;

namespace Enver.API.Infrastructure.MongoDB;

// The composition binds the administratively accepted DEV/académico exception to the
// host environment, actual Media options and historical cutover digest. No legacy writer rollback.
internal sealed class DevelopmentLegacyMediaCutover : IAccountDeletionDrain
{
    internal const string ApprovedCutoverDigest = "sha256:779b5c3f3025732c9e88e1f6180197027b6e9141fef94959e02deefa8a1e20af";

    private DevelopmentLegacyMediaCutover() { }

    internal static DevelopmentLegacyMediaCutover? TryCreate(string releaseEnvironment, string cutoverDigest, MediaOptions media) =>
        releaseEnvironment == "development" && cutoverDigest == ApprovedCutoverDigest &&
        media is { BucketName: "enver-dev-media-926925605666", ExpectedBucketOwner: "926925605666", Region: "us-east-1" }
            ? new() : null;

    public Task<AccountDeletionDrainDecision> EvaluateAsync(Guid subject, IReadOnlyList<AccountDeletionDrainTarget> targets,
        CancellationToken token) => Task.FromResult(!token.IsCancellationRequested && subject != Guid.Empty && targets.Count > 0 &&
        targets.All(target => target.IsOwnedLegacyReservation) ? AccountDeletionDrainDecision.AcceptedLegacyMigrationRisk :
        AccountDeletionDrainDecision.Unavailable);
}
