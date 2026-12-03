using Enver.Testing;
using Xunit.Abstractions;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class AuthenticationDependenciesTests(AuthenticationDependenciesFixture dependencies, ITestOutputHelper output)
{
    [Fact]
    public async Task Mongo_health_completes_ten_round_trips_in_one_fixture()
    {
        for (var iteration = 1; iteration <= 10; iteration++)
        {
            output.WriteLine($"Mongo health {iteration}/10: START");
            await dependencies.VerifyMongoHealthIterationAsync();
            output.WriteLine($"Mongo health {iteration}/10: PASS");
        }
    }

    [Fact]
    public async Task Mongo_and_Redis_dependencies_are_real_isolated_and_cleaned_without_global_deletion()
    {
        await dependencies.VerifyMongoAsync();
        await dependencies.VerifyRedisAsync();

        Assert.Equal("rs0", AuthenticationDependenciesFixture.ReplicaSetName);
        Assert.StartsWith("enver_t015_", dependencies.MongoDatabase, StringComparison.Ordinal);
        Assert.StartsWith("enver:t015_", dependencies.RedisNamespace, StringComparison.Ordinal);
        Assert.Equal(64L * 1024 * 1024, AuthenticationDependenciesFixture.RedisMaxMemoryBytes);

        await dependencies.CleanupOwnDataAsync();
        await dependencies.AssertOwnDataRemovedAsync();
    }
}
