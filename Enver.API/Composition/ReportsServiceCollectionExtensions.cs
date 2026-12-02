using Enver.API.Configuration;
using Enver.API.Features.Reports;
using Enver.API.Infrastructure.MongoDB;
using Microsoft.Extensions.Options;
using MongoDB.Driver;

namespace Enver.API.Composition;

internal static class ReportsServiceCollectionExtensions
{
    internal static void AddReports(this IServiceCollection services)
    {
        services.AddSingleton<IReportStore>(sp => new MongoReportStore(sp.GetRequiredService<IMongoDatabase>(),
            sp.GetRequiredService<IOptions<MongoDbOptions>>().Value));
        services.AddSingleton(sp => new ReportCursor(sp.GetRequiredService<IOptions<RateLimitingOptions>>().Value.PseudonymizationKeyBase64));
        // No registrar el adaptador con S3 sin acreditar copia condicional remota.
        services.AddSingleton<IReportEvidence, DisabledReportEvidence>();
        services.AddScoped<ReportService>();
    }
}
