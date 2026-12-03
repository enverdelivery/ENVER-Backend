using Enver.API.Features.Users.Application;
using Enver.API.Features.Users.Core;
using Enver.API.Http;
using Enver.API.Infrastructure.MongoDB;
using Enver.Testing;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Enver.API.IntegrationTests;

[Collection(AuthenticationDependenciesCollection.Name)]
public sealed class MongoUserProfileStoreTests(AuthenticationDependenciesFixture fixture)
{
    [Fact]
    public Task Concurrent_first_profile_writes_preserve_fields_under_one_uuid() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        using var peer = new Mongo026Actor(scope);
        await Mongo026Evidence.WarmAsync(scope.Client);
        await Mongo026Evidence.WarmAsync(peer.Client);
        var store = new MongoUserProfileStore(scope.Database, scope.Options);
        var other = new MongoUserProfileStore(peer.Database, scope.Options);
        var id = await SeedActiveAccountAsync(scope);
        using var budget = new RequestBudget(8000, default);
        Assert.Equal(ProfileStoreStatus.Missing, (await store.ReadAsync(id, budget)).Status);
        using (var collections = await scope.Database.ListCollectionNamesAsync())
            Assert.DoesNotContain(MongoUserProfileStore.CollectionName, await collections.ToListAsync());

        using var a = new RequestBudget(8000, default);
        using var b = new RequestBudget(8000, default);
        var identity = new ProfileChange("Visible", true, "+527731234567");
        var role = new ProfileChange(null, false, null, ActiveRole.Rescatista);
        var writes = await Task.WhenAll(store.UpdateAsync(id, identity, a), other.UpdateAsync(id, role, b));
        Assert.Contains(writes, value => value.Status == ProfileStoreStatus.Confirmed);
        using var check = new RequestBudget(8000, default);
        var observed = await other.ReadAsync(id, check);
        Assert.Equal(ProfileStoreStatus.Confirmed, observed.Status);
        var profile = Assert.IsType<UserProfile>(observed.Profile);
        await ConfirmOrReplayAsync(writes[0].Status, profile.FullName == "Visible" && profile.Phone == "+527731234567", store, identity);
        await ConfirmOrReplayAsync(writes[1].Status, profile.ActiveRole == ActiveRole.Rescatista, other, role);
        Assert.Equal(new UserProfile("Visible", "+527731234567", ActiveRole.Rescatista), (await other.ReadAsync(id, check)).Profile);
        var raw = Assert.Single(await scope.Database.GetCollection<BsonDocument>(MongoUserProfileStore.CollectionName)
            .Find(FilterDefinition<BsonDocument>.Empty).ToListAsync());
        Assert.Equal(BsonBinarySubType.UuidStandard, raw["_id"].AsBsonBinaryData.SubType);
        Assert.Equal(id, raw["_id"].AsBsonBinaryData.ToGuid(GuidRepresentation.Standard));
        Assert.Equal(new[] { "_id", "activeRole", "fullName", "phone" }, raw.Names.Order());

        async Task ConfirmOrReplayAsync(ProfileStoreStatus status, bool persisted, MongoUserProfileStore writer, ProfileChange change)
        {
            if (status == ProfileStoreStatus.Confirmed)
            {
                Assert.True(persisted, "A confirmed patch must survive the concurrent write.");
                return;
            }

            // Contention on the account guard may exhaust the bounded transaction attempts.
            // Retry only a missing, unconfirmed patch once the race has finished.
            Assert.Equal(ProfileStoreStatus.Unavailable, status);
            if (persisted) return;
            using var retry = new RequestBudget(8000, default);
            Assert.Equal(ProfileStoreStatus.Confirmed, (await writer.UpdateAsync(id, change, retry)).Status);
        }
    });

    [Fact]
    public Task Registration_initialization_confirms_matching_phone_without_overwriting_existing_profile() => Mongo024IntegrationScope.SafelyAsync(async () =>
    {
        await using var scope = new Mongo024IntegrationScope(fixture);
        await Mongo026Evidence.WarmAsync(scope.Client);
        var store = new MongoUserProfileStore(scope.Database, scope.Options);
        var id = await SeedActiveAccountAsync(scope);
        const string original = "+525512345678";
        const string changed = "+525500000000";
        using var budget = new RequestBudget(8000, default);
        Assert.True(await store.InitializePhoneAsync(id, original, budget));
        Assert.Equal(new UserProfile(null, original, ActiveRole.Solicitante), (await store.ReadAsync(id, budget)).Profile);
        Assert.True(await store.InitializePhoneAsync(id, original, budget));
        Assert.Equal(ProfileStoreStatus.Confirmed, (await store.UpdateAsync(id, new("Perfil", true, changed, ActiveRole.Rescatista), budget)).Status);
        Assert.False(await store.InitializePhoneAsync(id, original, budget));
        Assert.Equal(new UserProfile("Perfil", changed, ActiveRole.Rescatista), (await store.ReadAsync(id, budget)).Profile);
    });

    private static async Task<Guid> SeedActiveAccountAsync(Mongo024IntegrationScope scope)
    {
        var user = Mongo024IntegrationScope.User();
        await scope.Users.InsertOneAsync(UserDocument.FromUser(user));
        return user.Id;
    }
}
