using Enver.API.Features.Media;

namespace Enver.API.UnitTests;

public sealed class AccountMediaCleanupTests
{
    [Theory]
    [InlineData(false, false, 0, false, 3)]
    [InlineData(true, true, 0, false, 2)]
    [InlineData(true, false, 0, true, 0)]
    [InlineData(true, false, 1, true, 1)]
    [InlineData(true, false, 3, false, 3)]
    [InlineData(true, false, 4, false, 4)]
    public async Task Only_unreferenced_and_confirmed_objects_release_metadata(bool drained, bool referenced,
        int storageOutcome, bool removed, int expected)
    {
        var storage = new Storage((MediaCleanupOutcome)storageOutcome);
        var metadataRemoved = false;
        var result = await AccountMediaCleanup.ExecuteAsync(drained, _ => Task.FromResult(referenced),
            _ => Task.FromResult(true), ["key"], storage, _ => Task.FromResult(metadataRemoved = true), default);
        Assert.Equal((MediaCleanupOutcome)expected, result);
        Assert.Equal(removed, metadataRemoved);
        Assert.Equal(drained && !referenced ? 1 : 0, storage.Calls);
    }

    private sealed class Storage(MediaCleanupOutcome status) : IAccountMediaVersionCleanup
    {
        internal int Calls;
        public Task<MediaCleanupOutcome> DeleteAndConfirmAbsentAsync(string key, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(status);
        }
    }
}
