using Enver.API.Configuration;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Microsoft.Extensions.Options;

namespace Enver.API.Composition;

internal sealed class RescuerEnrollmentInitializationService(MongoRescuerEligibilityStore store,
    IOptions<MongoDbOptions> mongo) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var budget = new RequestBudget(mongo.Value.OperationTimeoutMilliseconds, cancellationToken);
        // If preparation fails, the enabled host must not start serving with partial state.
        await store.PrepareAsync(budget);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
