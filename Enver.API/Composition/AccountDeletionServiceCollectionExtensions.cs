using Enver.API.Configuration;
using Enver.API.Features.Users.Application;
using Enver.API.Infrastructure.MongoDB;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class AccountDeletionServiceCollectionExtensions
{
    internal static void AddAccountDeletion(this IServiceCollection services)
    {
        services.AddSingleton<IAccountDeletionPreflight>(sp => new MongoAccountDeletionStore(
            sp.GetRequiredService<IMongoDatabase>(), sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddScoped<AccountDeletionService>();
    }
}
