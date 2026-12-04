using Enver.API.Configuration;
using Enver.API.Features.Users.Application;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Security;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class PaymentDetailsServiceCollectionExtensions
{
    internal static void AddPaymentDetails(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IPaymentDetailsKeys>(_ =>
            new RuntimePaymentDetailsKeys(RuntimeConfiguration.GetPaymentKeys(configuration)));
        services.AddSingleton<IPaymentDetailsProtector, PaymentDetailsProtector>();
        services.AddSingleton<IRescuerPaymentDetailsStore>(sp => new MongoRescuerPaymentDetailsStore(
            sp.GetRequiredService<IMongoDatabase>(), sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddScoped<RescuerPaymentDetailsService>();
    }
}
