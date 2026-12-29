using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // StripeProductsService + StripeCustomerService `new` the SDK service objects directly (no injectable
    // Stripe seam), so they are covered through the same global FakeStripeHttp backend. Asserts the product/
    // price/customer REQUEST SHAPES and the DTO mapping of the canned responses. Shares the
    // "stripe-sdk-seam" collection with the provider tests so the StripeConfiguration statics stay serial.
    [Collection("stripe-sdk-seam")]
    public class StripeServicesHttpTests
    {
        // ---------- StripeProductsService ----------

        private static StripeProductsService Products(ISubscriptionPlanService plans, IContentPriceRepository prices) =>
            new(new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new FakeConnect(), plans, prices);

        [Fact]
        public async Task UpsertProduct_creates_when_none_exists()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"prod_new\",\"object\":\"product\",\"name\":\"Plan\",\"description\":\"Desc\"}"));
            var plans = new FakePlans { HasProduct = false };

            var dto = await Products(plans, new FakePrices()).UpsertStripeProduct("Plan", "Desc");

            Assert.Equal("prod_new", dto.Id);
            Assert.Equal("/v1/products", http.Last.Path);
            Assert.Equal(HttpMethod.Post, http.Last.Method);
            Assert.Contains("name=Plan", Uri.UnescapeDataString(http.Last.Body));
            Assert.True(plans.Upserted);
        }

        [Fact]
        public async Task UpsertProduct_updates_when_one_exists()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"prod_existing\",\"object\":\"product\",\"name\":\"Renamed\",\"description\":\"D2\"}"));
            var plans = new FakePlans { HasProduct = true, Existing = new SubscriptionPlanDto("prod_existing", "Old", "Old") };

            var dto = await Products(plans, new FakePrices()).UpsertStripeProduct("Renamed", "D2");

            Assert.Equal("prod_existing", dto.Id);
            Assert.Equal("/v1/products/prod_existing", http.Last.Path); // update targets the existing id
            Assert.Contains("name=Renamed", Uri.UnescapeDataString(http.Last.Body));
        }

        [Fact]
        public async Task CreateStripePrice_sends_a_recurring_monthly_price()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, PriceJson(recurring: true)));

            var dto = await Products(new FakePlans(), new FakePrices()).CreateStripePrice("prod_1", "pln", 2000);

            Assert.Equal("price_1", dto.Id);
            Assert.Equal("/v1/prices", http.Last.Path);
            var body = Uri.UnescapeDataString(http.Last.Body);
            Assert.Contains("unit_amount=2000", body);
            Assert.Contains("currency=pln", body);
            Assert.Contains("product=prod_1", body);
            Assert.Contains("recurring[interval]=month", body);
        }

        [Fact]
        public async Task CreateOneTimeContentPrice_sends_a_non_recurring_price_and_persists_the_mapping()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, PriceJson(recurring: false)));
            var prices = new FakePrices { ActiveForTarget = null };
            var targetId = Guid.NewGuid();

            var dto = await Products(new FakePlans(), prices).CreateOneTimeContentPrice("prod_1", "pln", 2000, ContentTargetType.Video, targetId);

            Assert.Equal("price_1", dto.Id);
            Assert.DoesNotContain("recurring", http.Last.Body);
            Assert.True(prices.Added);                 // price->content mapping persisted
        }

        [Fact]
        public async Task CreateOneTimeContentPrice_blocks_a_second_active_price_for_the_same_target()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, PriceJson(recurring: false)));
            var prices = new FakePrices { ActiveForTarget = new ContentPriceInfo() };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Products(new FakePlans(), prices).CreateOneTimeContentPrice("prod_1", "pln", 2000, ContentTargetType.Video, Guid.NewGuid()));
            Assert.Empty(http.Requests); // blocked BEFORE any Stripe call (no orphan price)
        }

        [Fact]
        public async Task TogglePriceState_flips_active_off_when_currently_on()
        {
            var getCount = 0;
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (method == HttpMethod.Get) { getCount++; return (HttpStatusCode.OK, PriceJson(recurring: true, active: true)); }
                return (HttpStatusCode.OK, PriceJson(recurring: true, active: false)); // POST update
            });

            var dto = await Products(new FakePlans(), new FakePrices()).TogglePriceState("price_1");

            Assert.False(dto.IsActive);
            Assert.Equal(1, getCount);
            Assert.Contains("active=false", Uri.UnescapeDataString(http.Last.Body)); // update sent active=false
        }

        [Fact]
        public async Task ActivateStripePrice_sends_active_true()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, PriceJson(recurring: true, active: true)));
            var dto = await Products(new FakePlans(), new FakePrices()).ActivateStripePrice("price_1");
            Assert.True(dto.IsActive);
            Assert.Contains("active=true", Uri.UnescapeDataString(http.Last.Body));
        }

        [Fact]
        public async Task GetPriceById_maps_the_price()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, PriceJson(recurring: true)));
            var dto = await Products(new FakePlans(), new FakePrices()).GetPriceById("price_1");
            Assert.Equal("price_1", dto.Id);
            Assert.Equal("month", dto.RecurringInterval);
            Assert.Equal(HttpMethod.Get, http.Last.Method);
        }

        [Fact]
        public async Task GetStripePrices_lists_the_products_prices()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"object\":\"list\",\"data\":[" + PriceJson(recurring: true) + "]}"));
            var list = await Products(new FakePlans(), new FakePrices()).GetStripePrices("prod_1");
            Assert.Single(list);
            Assert.Equal("price_1", list[0].Id);
        }

        [Fact]
        public async Task GetStripeProduct_reads_the_product_and_its_prices()
        {
            using var http = new FakeStripeHttp((method, path, body) =>
                path.StartsWith("/v1/products/")
                    ? (HttpStatusCode.OK, "{\"id\":\"prod_1\",\"object\":\"product\",\"name\":\"Plan\",\"description\":\"Desc\"}")
                    : (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[" + PriceJson(recurring: true) + "]}"));

            var dto = await Products(new FakePlans(), new FakePrices()).GetStripeProduct("prod_1");

            Assert.Equal("prod_1", dto.Id);
            Assert.Single(dto.Prices);
        }

        [Fact]
        public async Task DeleteStripeProduct_sends_a_delete()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"prod_1\",\"object\":\"product\",\"deleted\":true}"));
            await Products(new FakePlans(), new FakePrices()).DeleteStripeProduct("prod_1");
            Assert.Equal(HttpMethod.Delete, http.Last.Method);
            Assert.Equal("/v1/products/prod_1", http.Last.Path);
        }

        // ---------- StripeCustomerService ----------

        [Fact]
        public void CreateStripeCustomer_creates_and_assigns_the_id()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cus_new\",\"object\":\"customer\"}"));
            var users = new FakeUsers { AssignResult = true };
            var svc = new StripeCustomerService(users, NullLogger<StripeCustomerService>.Instance, new FakeConnect(), new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey));

            Assert.True(svc.CreateStripeCustomer("user-1", "user@test.local"));
            Assert.Equal("/v1/customers", http.Last.Path);
            Assert.Contains("email=user%40test.local", http.Last.Body);
            Assert.Equal(("user-1", "cus_new"), users.Assigned);
        }

        [Fact]
        public void CreateStripeCustomer_returns_false_when_id_assignment_fails()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cus_new\",\"object\":\"customer\"}"));
            var svc = new StripeCustomerService(new FakeUsers { AssignResult = false }, NullLogger<StripeCustomerService>.Instance, new FakeConnect(), new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey));
            Assert.False(svc.CreateStripeCustomer("user-1", "user@test.local"));
        }

        [Fact]
        public void CreateStripeCustomer_returns_false_on_a_stripe_error()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.BadRequest,
                "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"bad\"}}"));
            var svc = new StripeCustomerService(new FakeUsers { AssignResult = true }, NullLogger<StripeCustomerService>.Instance, new FakeConnect(), new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey));
            Assert.False(svc.CreateStripeCustomer("user-1", "user@test.local"));
        }

        // ---------- canned JSON + fakes ----------

        private static string PriceJson(bool recurring, bool active = true) =>
            "{\"id\":\"price_1\",\"object\":\"price\",\"active\":" + (active ? "true" : "false") +
            ",\"product\":\"prod_1\",\"currency\":\"pln\",\"unit_amount\":2000" +
            (recurring ? ",\"recurring\":{\"interval\":\"month\"}" : "") + "}";

        private sealed class FakeConnect : IConnectAccountsService
        {
            public string GetConnectedAccountId() => "acct_conn";
            public Task<bool> CanBeQueriedOnStripe(string accountId) => throw new NotImplementedException();
            public Task EnsureSaved(string accountId) => throw new NotImplementedException();
        }

        private sealed class FakePlans : ISubscriptionPlanService
        {
            public bool HasProduct { get; set; }
            public SubscriptionPlanDto? Existing { get; set; }
            public bool Upserted { get; private set; }

            public Task<bool> HasAnyProduct() => Task.FromResult(HasProduct);
            public Task<SubscriptionPlanDto> FetchSubscriptionPlan() => Task.FromResult(Existing!);
            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto p) { Upserted = true; return Task.FromResult(p); }
            public Task<SubscriptionPlanDto> FetchSubscriptionPlanById(string id) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpdateSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
            public Task<int> DeleteSubscriptionPlan(string id) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> SaveSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
        }

        private sealed class FakePrices : IContentPriceRepository
        {
            public ContentPriceInfo? ActiveForTarget { get; set; }
            public bool Added { get; private set; }

            public Task<ContentPriceInfo?> GetActiveForTarget(ContentTargetType t, Guid id) => Task.FromResult(ActiveForTarget);
            public Task<Guid> AddContentPrice(string stripePriceId, ContentTargetType t, Guid id, long? amount, string currency) { Added = true; return Task.FromResult(Guid.NewGuid()); }
            public Task<List<string>> DeactivateForTarget(ContentTargetType t, Guid id) => throw new NotImplementedException();
            public Task<System.Collections.Generic.List<string>> ReplaceActiveForTarget(ContentTargetType t, Guid id, string stripePriceId, long? amount, string currency) => throw new NotImplementedException();
            public Task<ContentPriceInfo?> GetActiveByStripePriceId(string stripePriceId) => throw new NotImplementedException();
            public Task<bool> DeactivateByStripePriceId(string stripePriceId) => throw new NotImplementedException();
        }

        private sealed class FakeUsers : IUsersService
        {
            public bool AssignResult { get; set; }
            public (string, string)? Assigned { get; private set; }

            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) { Assigned = (userId, stripeCustomerId); return AssignResult; }
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public bool HasUserAScheduledSubscription(string hangfireJobId) => throw new NotImplementedException();
            public Task<MyHubUserDto> GetUserById(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
            public Task<bool> DeleteBackgroundJobForUser(string userId) => throw new NotImplementedException();
            public Task<bool> ResetSubscriptionDates(string customerId) => throw new NotImplementedException();
            public Task<MemoryStream> GenerateExcelFile(IEnumerable<MyHubUserDto> users) => throw new NotImplementedException();
        }
    }
}
