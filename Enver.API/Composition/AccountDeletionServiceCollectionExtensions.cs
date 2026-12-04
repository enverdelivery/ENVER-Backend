using Enver.API.Configuration;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Application;
using Enver.API.Infrastructure.MongoDB;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class AccountDeletionServiceCollectionExtensions
{
    internal static void AddAccountDeletion(this IServiceCollection services)
    {
        // This image is a rollback baseline: no runtime configuration can open DELETE.
        services.AddSingleton(new AccountDeletionBridge());
        services.AddSingleton<IAccountDeletionPreflight>(sp => new MongoAccountDeletionStore(
            sp.GetRequiredService<IMongoDatabase>(), sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddSingleton<ICompleteAccountPurge>(sp => new MongoCompleteAccountPurge(
            sp.GetRequiredService<IMongoDatabase>(), sp.GetRequiredService<IOptions<MongoDbOptions>>().Value,
            sp.GetRequiredService<IAccountMediaVersionCleanup>(), sp.GetRequiredService<IAccountMediaVersionAbsence>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<IAccountDeletionDrain>() ?? CreateApprovedDevCutover(sp)));
        services.AddScoped(sp => new AccountDeletionService(sp.GetRequiredService<IAccountDeletionPreflight>(),
            sp.GetRequiredService<ICompleteAccountPurge>()));
    }

    // This pin identifies the already accepted historical cutover, not the running image.
    // The policy still requires the real host environment and the exact configured DEV bucket.
    private static IAccountDeletionDrain? CreateApprovedDevCutover(IServiceProvider sp) => DevelopmentLegacyMediaCutover.TryCreate(
        sp.GetRequiredService<IHostEnvironment>().EnvironmentName.ToLowerInvariant(), DevelopmentLegacyMediaCutover.ApprovedCutoverDigest,
        sp.GetRequiredService<IOptions<MediaOptions>>().Value);
}
