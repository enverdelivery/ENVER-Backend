using Enver.API.Configuration;
using Enver.API.Features.Users.Application;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class UsersServiceCollectionExtensions
{
    internal static void AddUsers(this IServiceCollection services, IConfiguration configuration)
    {
        var enrollment = RescuerEnrollmentOptions.Read(configuration);
        services.AddSingleton<IUserProfileStore>(sp => sp.GetRequiredService<MongoUserProfileStore>());
        services.AddScoped<UserProfileService>();
        services.AddPaymentDetails(configuration);
        if (!enrollment.Enabled)
        {
            services.AddSingleton<IRescuerEligibility, DisabledRescuerEligibility>();
            services.AddSingleton<IRescuerEnrollment, DisabledRescuerEnrollment>();
            return;
        }

        services.AddSingleton(enrollment);
        services.AddSingleton(new EnrollmentPolicy(enrollment.RulesVersion!, enrollment.PolicyVersion!));
        services.AddSingleton(sp => new MongoRescuerEligibilityStore(sp.GetRequiredService<IMongoDatabase>(),
            sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddSingleton<IRescuerEnrollmentStore>(sp => sp.GetRequiredService<MongoRescuerEligibilityStore>());
        services.AddSingleton<IRescuerEligibility, MongoRescuerEligibility>();
        services.AddSingleton<IRescuerEnrollmentQuota, RedisRescuerEnrollmentQuota>();
        services.AddScoped<IRescuerEnrollment, RescuerEnrollmentService>();
        services.AddHostedService<RescuerEnrollmentInitializationService>();
    }
}
