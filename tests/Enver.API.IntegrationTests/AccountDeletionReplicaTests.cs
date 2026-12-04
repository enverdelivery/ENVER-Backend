using System.Net;
using System.Net.Http.Headers;
using Enver.API.Features.Media;
using Enver.API.Features.Users.Application;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.API.Infrastructure.Redis;
using Enver.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AccountDeletionReplicaTests(AuthenticationDependenciesFixture fixture)
{
    [Fact]
    public Task Confirmed_purge_on_one_host_denies_old_subject_tokens_on_both_hosts() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        const string profile = "/api/v1/users/me";
        var storage = new AccountMediaCleanupIntegrationTests.VersionedStorage();
        await using var scope = await RegistrationTestScope.CreateAsync(fixture, initializeQuota: false, probeRegistrationStore: false,
            configureServices: ConfigureFinalHost);
        using var setup = new RequestBudget(10000, default);
        var peer = scope.AddHost(configureServices: ConfigureFinalHost);
        foreach (var i in new[] { 0, 1 })
        {
            var services = scope.GetHostServices(i);
            var db = services.GetRequiredService<IMongoDatabase>();
            await db.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: setup.Token);
            var redis = await services.GetRequiredService<RedisConnections>().GetMultiplexerAsync(setup.Token);
            await redis.GetDatabase().PingAsync().WaitAsync(setup.Token);
        }
        var subject = await OrdersIntegrationTests.SeedAsync(scope, "deletion-replica@uttt.edu.mx", setup);
        var unrelated = await OrdersIntegrationTests.SeedAsync(scope, "deletion-control@uttt.edu.mx", setup);
        await scope.Database.CreateCollectionAsync(MongoAccountDeletionCoordinator.CollectionName, cancellationToken: setup.Token);

        foreach (var host in new[] { scope.Client, peer })
        {
            using var before = await Send(host, HttpMethod.Get, profile, subject.Token);
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        }

        using var deleted = await Send(scope.Client, HttpMethod.Delete, profile, subject.Token);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty(await deleted.Content.ReadAsByteArrayAsync());
        Assert.False(await scope.Documents.WithReadConcern(ReadConcern.Majority)
            .Find(new BsonDocument("_id", new BsonBinaryData(subject.Id, GuidRepresentation.Standard))).AnyAsync(setup.Token));
        Assert.False(await scope.Database.GetCollection<BsonDocument>(MongoAccountDeletionCoordinator.CollectionName)
            .WithReadConcern(ReadConcern.Majority).Find(FilterDefinition<BsonDocument>.Empty).AnyAsync(setup.Token));

        foreach (var host in new[] { scope.Client, peer })
        {
            using var after = await Send(host, HttpMethod.Get, profile, subject.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
            using var retry = await Send(host, HttpMethod.Delete, profile, subject.Token);
            Assert.Equal(HttpStatusCode.Unauthorized, retry.StatusCode);
            using var control = await Send(host, HttpMethod.Get, profile, unrelated.Token);
            Assert.Equal(HttpStatusCode.OK, control.StatusCode);
        }

        void ConfigureFinalHost(IServiceCollection services)
        {
            // Exercise the final purge and cross-host JWT invalidation, not bridge mode.
            services.RemoveAll<AccountDeletionBridge>();
            services.Replace(ServiceDescriptor.Singleton<IAccountMediaVersionCleanup>(storage));
            services.Replace(ServiceDescriptor.Singleton<IAccountMediaVersionAbsence>(storage));
        }
    });

    private static async Task<HttpResponseMessage> Send(HttpClient host, HttpMethod method, string path, string token)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await host.SendAsync(request);
    }
}
