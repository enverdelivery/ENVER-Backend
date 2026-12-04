using Enver.API.Configuration;
using System.Globalization;
using Enver.API.Features.Media;
using Enver.API.Infrastructure.Aws;
using Enver.API.Infrastructure.MongoDB;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class MediaServiceCollectionExtensions
{
    internal static void AddMedia(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MediaOptions>(options =>
        {
            var section = configuration.GetSection("Media");
            options.MaxReservationsPerWindow = Parse(section[nameof(MediaOptions.MaxReservationsPerWindow)]);
            options.ReservationWindowMinutes = Parse(section[nameof(MediaOptions.ReservationWindowMinutes)]);
            options.BucketName = section[nameof(MediaOptions.BucketName)];
            options.Region = section[nameof(MediaOptions.Region)];
            options.UploadSigningInstanceRole = section[nameof(MediaOptions.UploadSigningInstanceRole)];
            options.ExpectedBucketOwner = section[nameof(MediaOptions.ExpectedBucketOwner)];
        });
        services.AddSingleton(sp => new MongoMediaReservationStore(sp.GetRequiredService<IMongoDatabase>(),
            sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddSingleton<IMediaReservationStore>(sp => sp.GetRequiredService<MongoMediaReservationStore>());
        services.AddSingleton<IOrderMediaReservations>(sp => sp.GetRequiredService<MongoMediaReservationStore>());
        services.AddSingleton<IMediaSigningCredentials, InstanceRoleMediaSigningCredentials>();
        services.AddSingleton<S3OrderMediaStorage>();
        services.AddSingleton<IOrderMediaStorage>(sp => sp.GetRequiredService<S3OrderMediaStorage>());
        services.AddSingleton<IManagedMediaStorage>(sp => sp.GetRequiredService<S3OrderMediaStorage>());
        services.AddSingleton<IAccountMediaVersionCleanup>(sp => sp.GetRequiredService<S3OrderMediaStorage>());
        services.AddSingleton<IAccountMediaVersionAbsence>(sp => sp.GetRequiredService<S3OrderMediaStorage>());
        services.AddSingleton<IManagedMediaWrites>(sp => sp.GetRequiredService<MongoMediaReservationStore>());
        services.AddScoped<ManagedMediaUpload>();
        services.AddScoped<OrderMediaService>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<MediaPresignService>();
    }

    private static int? Parse(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
}
