using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // ConnectAccountsService is a thin pass-through over IConnectAccountsRepository. Faking the repo
    // confirms each of the three members delegates and returns the repo's result verbatim.
    public class ConnectAccountsServiceTests
    {
        [Fact]
        public void GetConnectedAccountId_delegates()
        {
            var svc = new ConnectAccountsService(new FakeRepo { AccountId = "acct_123" });
            Assert.Equal("acct_123", svc.GetConnectedAccountId());
        }

        [Fact]
        public async Task CanBeQueriedOnStripe_delegates()
        {
            Assert.True(await new ConnectAccountsService(new FakeRepo { Queryable = true }).CanBeQueriedOnStripe("acct_1"));
            Assert.False(await new ConnectAccountsService(new FakeRepo { Queryable = false }).CanBeQueriedOnStripe("acct_1"));
        }

        [Fact]
        public async Task EnsureSaved_delegates_and_records_the_account()
        {
            var repo = new FakeRepo();
            await new ConnectAccountsService(repo).EnsureSaved("acct_SAVED");
            Assert.Equal("acct_SAVED", repo.LastEnsureSaved);
        }

        private sealed class FakeRepo : IConnectAccountsRepository
        {
            public string AccountId { get; set; } = "";
            public bool Queryable { get; set; }
            public string? LastEnsureSaved;

            public string GetConnectedAccountId() => AccountId;
            public Task<bool> CanBeQueriedOnStripe(string accountId) => Task.FromResult(Queryable);
            public Task EnsureSaved(string accountId) { LastEnsureSaved = accountId; return Task.CompletedTask; }
        }
    }
}
