using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs;
using MyHub.VideoHosting.Services;
using Xunit;
using static MyHub.VideoHosting.Tests.IdP.AccountDeletionServiceTests;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Test backfill (batch 3): MerchantService. Neither function has a rejection path of its own (both pass the
    // repository's answer through), so each has edge tests instead of a negative one.
    public class MerchantServiceTests
    {
        private static MerchantDto Merchant(string name = "Creative Cookies") => new(1, name, "PL123", "Ulica", "1", null, "00-001", "Warszawa", "PL", true);

        private static Recorder<IMerchantRepository> Repo(MerchantDto? stored, int added = 1, int updated = 1)
        {
            var repo = Recorder<IMerchantRepository>.Create();
            repo.Returns["GetMerchant"] = Task.FromResult(stored);
            repo.Returns["AddMerchant"] = Task.FromResult(added);
            repo.Returns["UpdateMerchant"] = Task.FromResult(updated);
            return repo;
        }

        private static string[] Writes(Recorder<IMerchantRepository> repo)
            => repo.Calls.Select(c => c.Method.Name).Where(n => n != "GetMerchant").ToArray();

        // ---------------- GetMerchant ----------------

        [Fact]
        public async Task GetMerchant_returns_the_stored_merchant()
        {
            var stored = Merchant();

            Assert.Same(stored, await new MerchantService(Repo(stored).Proxy).GetMerchant());
        }

        [Fact]
        public async Task GetMerchant_without_a_stored_merchant_is_null()
            => Assert.Null(await new MerchantService(Repo(null).Proxy).GetMerchant());

        [Fact]
        public async Task GetMerchant_reads_the_repository_on_every_call()
        {
            var repo = Repo(Merchant());
            var service = new MerchantService(repo.Proxy);

            await service.GetMerchant();
            await service.GetMerchant();

            Assert.Equal(2, repo.Calls.Count);
        }

        [Fact]
        public async Task GetMerchant_writes_nothing()
        {
            var repo = Repo(Merchant());

            await new MerchantService(repo.Proxy).GetMerchant();

            Assert.Empty(Writes(repo));
        }

        // ---------------- UpsertMerchant ----------------

        [Fact]
        public async Task UpsertMerchant_adds_the_first_merchant()
        {
            var repo = Repo(null, added: 1);
            var merchant = Merchant();

            Assert.Equal(1, await new MerchantService(repo.Proxy).UpsertMerchant(merchant));

            Assert.Equal(new[] { "AddMerchant" }, Writes(repo));
            Assert.Same(merchant, repo.Calls.Last().Args[0]);
        }

        [Fact]
        public async Task UpsertMerchant_updates_an_existing_merchant_instead_of_adding_a_second()
        {
            var repo = Repo(Merchant("Old name"), updated: 1);

            Assert.Equal(1, await new MerchantService(repo.Proxy).UpsertMerchant(Merchant("New name")));

            Assert.Equal(new[] { "UpdateMerchant" }, Writes(repo));
        }

        [Fact]
        public async Task UpsertMerchant_passes_zero_rows_changed_through()
            => Assert.Equal(0, await new MerchantService(Repo(Merchant(), updated: 0).Proxy).UpsertMerchant(Merchant()));

        [Fact]
        public async Task UpsertMerchant_with_an_all_blank_merchant_passes_it_to_the_repository_unchanged()
        {
            var repo = Repo(null);
            var empty = new MerchantDto(0, "", "", "", "", null, "", "", "", false);

            await new MerchantService(repo.Proxy).UpsertMerchant(empty);

            Assert.Same(empty, repo.Calls.Last().Args[0]);
        }

        [Fact]
        public async Task UpsertMerchant_reads_the_current_merchant_before_writing()
        {
            var repo = Repo(null);

            await new MerchantService(repo.Proxy).UpsertMerchant(Merchant());

            Assert.Equal(new[] { "GetMerchant", "AddMerchant" }, repo.Calls.Select(c => c.Method.Name));
        }
    }
}
