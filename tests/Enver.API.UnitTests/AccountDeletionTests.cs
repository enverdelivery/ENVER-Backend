using Enver.API.Features.Orders.Core;
using Enver.API.Features.Users.Application;

namespace Enver.API.UnitTests;

public sealed class AccountDeletionTests
{
    [Theory]
    [InlineData(OrderStatus.Published, true, false, false, true)]
    [InlineData(OrderStatus.Published, true, true, false, false)]
    [InlineData(OrderStatus.Published, false, false, false, false)]
    [InlineData(OrderStatus.Published, true, false, true, false)]
    [InlineData(OrderStatus.Completed, true, true, true, false)]
    [InlineData(OrderStatus.Cancelled, true, false, false, false)]
    public void Only_unshared_owned_publications_are_deletable(OrderStatus status, bool owner, bool assigned, bool history, bool expected) =>
        Assert.Equal(expected, AccountDeletionPolicy.MayDeleteOrder(status, owner, assigned, history));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Incomplete_host_has_no_success_even_on_retry(bool active)
    {
        var id = Guid.NewGuid();
        var source = new Preflight(id, active);
        var deletion = new AccountDeletionService(source);
        for (var i = 0; i < 2; i++)
            Assert.Equal(active ? AccountDeletionOutcome.ActiveDelivery : AccountDeletionOutcome.Unavailable,
                await deletion.ExecuteAsync(id, CancellationToken.None));
    }

    private sealed class Preflight(Guid expected, bool active) : IAccountDeletionPreflight
    {
        public Task<DeletionAccountState> ReadAccountAsync(Guid subject, CancellationToken token)
        { Assert.Equal(expected, subject); return Task.FromResult(DeletionAccountState.Active); }

        public Task<bool> HasActiveDeliveryAsync(Guid subject, CancellationToken token)
        { Assert.Equal(expected, subject); return Task.FromResult(active); }
    }
}
