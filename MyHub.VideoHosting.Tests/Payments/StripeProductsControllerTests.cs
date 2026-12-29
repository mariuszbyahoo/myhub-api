using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Direct controller tests (fakes, no host/Stripe) — cover the validation, payments-disabled gate and
    // one-time-vs-recurring routing that live in the controller itself. (The [Authorize] attributes are
    // declarative framework gating, not exercised here.)
    public class StripeProductsControllerTests
    {
        private static StripeProductsController New(FakeProducts products, FakePlans plans, bool paymentsEnabled = true)
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection().Build();
            return new StripeProductsController(products, plans, new FakeCheckout(paymentsEnabled), cfg, NullLogger<StripeProductsController>.Instance);
        }

        [Fact]
        public async Task HasAnyProduct_returns_the_plan_service_result()
        {
            var res = await New(new FakeProducts(), new FakePlans { HasProduct = true }).HasAnyProduct();
            Assert.True(res.Value);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_503_when_payments_disabled()
        {
            var res = await New(new FakeProducts(), new FakePlans(), paymentsEnabled: false)
                .UpsertSubscriptionPlan(new StripeProductCreationDto { Name = "n", Description = "d" });
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, ((ObjectResult)res.Result!).StatusCode);
        }

        [Theory]
        [InlineData("", "desc")]
        [InlineData("name", "")]
        public async Task UpsertSubscriptionPlan_400_on_missing_fields(string name, string desc)
        {
            var res = await New(new FakeProducts(), new FakePlans())
                .UpsertSubscriptionPlan(new StripeProductCreationDto { Name = name, Description = desc });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_ok_delegates_to_the_service()
        {
            var products = new FakeProducts { Product = new SubscriptionPlanDto("prod_1", "Plan", "Desc") };
            var res = await New(products, new FakePlans())
                .UpsertSubscriptionPlan(new StripeProductCreationDto { Name = "Plan", Description = "Desc" });
            var ok = Assert.IsType<OkObjectResult>(res.Result);
            Assert.Equal("prod_1", ((SubscriptionPlanDto)ok.Value!).Id);
        }

        [Fact]
        public async Task DeleteSubscriptionPlan_deletes_and_returns_no_content()
        {
            var products = new FakeProducts();
            var plans = new FakePlans();
            var res = await New(products, plans).DeleteSubscriptionPlan("prod_1");
            Assert.IsType<NoContentResult>(res);
            Assert.Equal("prod_1", products.Deleted);
            Assert.Equal("prod_1", plans.Deleted);
        }

        [Fact]
        public async Task FetchSubscriptionPlan_filters_to_active_recurring_prices()
        {
            var plans = new FakePlans { Existing = new SubscriptionPlanDto("prod_1", "Plan", "Desc") };
            var products = new FakeProducts
            {
                Prices = new List<PriceDto>
                {
                    new("p_active_recurring", true, "prod_1", "pln", 2000, "month"),
                    new("p_active_onetime", true, "prod_1", "pln", 5000, ""),      // one-time -> excluded
                    new("p_inactive", false, "prod_1", "pln", 2000, "month"),      // inactive -> excluded
                }
            };
            var res = await New(products, plans).GetAllSubscriptionPlan();
            var dto = (SubscriptionPlanDto)((OkObjectResult)res.Result!).Value!;
            Assert.Single(dto.Prices);
            Assert.Equal("p_active_recurring", dto.Prices[0].Id);
        }

        [Fact]
        public async Task FetchSubscriptionPlan_null_plan_returns_ok_null()
        {
            var res = await New(new FakeProducts(), new FakePlans { Existing = null }).GetAllSubscriptionPlan();
            Assert.Null(((OkObjectResult)res.Result!).Value);
        }

        [Theory]
        [InlineData("", 2000, "pln")]     // empty product
        [InlineData("prod_1", 0, "pln")]  // non-positive amount
        [InlineData("prod_1", 2000, "pl")] // 2-letter currency
        public async Task CreateStripePrice_400_on_invalid_input(string product, int amount, string currency)
        {
            var res = await New(new FakeProducts(), new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = product, UnitAmount = amount, CurrencyCode = currency });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        // KAN-69: the raw endpoint is guarded too, and BEFORE the one-time/recurring split — a recurring
        // plan priced under the floor fails at the buyer's first invoice exactly as a one-time price fails
        // at checkout. Two currencies, so the guard can't be a hardcoded PLN number.
        [Theory]
        [InlineData(150, "pln", true)]   // below 2.00 PLN
        [InlineData(200, "pln", false)]  // at the floor
        [InlineData(29, "gbp", true)]    // below 0.30 GBP
        [InlineData(150, "gbp", false)]  // fine in GBP even though it fails in PLN
        public async Task CreateStripePrice_400s_below_the_stripe_minimum(int amount, string currency, bool refused)
        {
            var products = new FakeProducts
            {
                Price = new PriceDto("price_1", true, "prod_1", currency, amount, "month")
            };
            var res = await New(products, new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = amount, CurrencyCode = currency, OneTime = false });

            if (!refused)
            {
                Assert.IsType<OkObjectResult>(res.Result);
                return;
            }
            var bad = Assert.IsType<BadRequestObjectResult>(res.Result);
            // The machine-readable code, so the panel can map it to field copy.
            Assert.Equal("price-below-stripe-minimum",
                bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value) as string);
        }

        [Fact]
        public async Task CreateStripePrice_one_time_400s_below_the_stripe_minimum()
        {
            var products = new FakeProducts { OneTimePrice = new PriceDto("price_ot", true, "prod_1", "pln", 150, "") };
            var res = await New(products, new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = 150, CurrencyCode = "pln", OneTime = true, TargetType = ContentTargetType.Video, TargetId = Guid.NewGuid() });

            var bad = Assert.IsType<BadRequestObjectResult>(res.Result);
            Assert.Equal("price-below-stripe-minimum",
                bad.Value!.GetType().GetProperty("code")!.GetValue(bad.Value) as string);
        }

        [Fact]
        public async Task CreateStripePrice_recurring_ok()
        {
            var products = new FakeProducts { Price = new PriceDto("price_1", true, "prod_1", "pln", 2000, "month") };
            var res = await New(products, new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = 2000, CurrencyCode = "pln", OneTime = false });
            Assert.Equal("price_1", ((PriceDto)((OkObjectResult)res.Result!).Value!).Id);
        }

        [Fact]
        public async Task CreateStripePrice_one_time_requires_a_target_id()
        {
            var res = await New(new FakeProducts(), new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = 2000, CurrencyCode = "pln", OneTime = true, TargetId = Guid.Empty });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        [Fact]
        public async Task CreateStripePrice_one_time_ok()
        {
            var products = new FakeProducts { OneTimePrice = new PriceDto("price_ot", true, "prod_1", "pln", 5000, "") };
            var res = await New(products, new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = 5000, CurrencyCode = "pln", OneTime = true, TargetType = ContentTargetType.Video, TargetId = Guid.NewGuid() });
            Assert.Equal("price_ot", ((PriceDto)((OkObjectResult)res.Result!).Value!).Id);
        }

        [Fact]
        public async Task CreateStripePrice_one_time_duplicate_is_400()
        {
            var products = new FakeProducts { OneTimeThrows = true };
            var res = await New(products, new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = 5000, CurrencyCode = "pln", OneTime = true, TargetType = ContentTargetType.Video, TargetId = Guid.NewGuid() });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        [Fact]
        public async Task GetAllPrices_requires_product_id_and_filters_active()
        {
            Assert.IsType<BadRequestObjectResult>((await New(new FakeProducts(), new FakePlans()).GetAll("")).Result);

            var products = new FakeProducts
            {
                Prices = new List<PriceDto> { new("a", true, "prod_1", "pln", 1, ""), new("b", false, "prod_1", "pln", 1, "") }
            };
            var res = await New(products, new FakePlans()).GetAll("prod_1");
            var prices = ((IEnumerable<PriceDto>)((OkObjectResult)res.Result!).Value!).ToList();
            Assert.Single(prices);
            Assert.Equal("a", prices[0].Id);
        }

        [Fact]
        public async Task TogglePriceState_gates_and_validates_then_delegates()
        {
            Assert.Equal(503, ((ObjectResult)(await New(new FakeProducts(), new FakePlans(), paymentsEnabled: false).DeactivateStripePrice("p")).Result!).StatusCode);
            Assert.IsType<BadRequestObjectResult>((await New(new FakeProducts(), new FakePlans()).DeactivateStripePrice("")).Result);

            var products = new FakeProducts { Toggled = new PriceDto("price_1", false, "prod_1", "pln", 2000, "month") };
            var ok = await New(products, new FakePlans()).DeactivateStripePrice("price_1");
            Assert.False(((PriceDto)((OkObjectResult)ok.Result!).Value!).IsActive);
        }

        // ---- test backfill ----

        [Fact]
        public async Task HasAnyProduct_is_false_without_a_product()
            => Assert.False((await New(new FakeProducts(), new FakePlans { HasProduct = false }).HasAnyProduct()).Value);

        [Fact]
        public async Task HasAnyProduct_still_answers_when_payments_are_disabled()
            => Assert.True((await New(new FakeProducts(), new FakePlans { HasProduct = true }, paymentsEnabled: false).HasAnyProduct()).Value);

        [Fact]
        public async Task HasAnyProduct_with_payments_disabled_and_no_product_is_false_not_503()
        {
            var res = await New(new FakeProducts(), new FakePlans(), paymentsEnabled: false).HasAnyProduct();
            Assert.Null(res.Result);
            Assert.False(res.Value);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_400_on_a_whitespace_description_and_creates_nothing()
        {
            var products = new FakeProducts();
            var res = await New(products, new FakePlans()).UpsertSubscriptionPlan(new StripeProductCreationDto { Name = "Plan", Description = "   " });
            Assert.IsType<BadRequestObjectResult>(res.Result);
            Assert.Null(products.Upserted);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_400_on_a_null_name()
        {
            var res = await New(new FakeProducts(), new FakePlans()).UpsertSubscriptionPlan(new StripeProductCreationDto { Name = null!, Description = "Desc" });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_400_on_a_whitespace_name()
        {
            var products = new FakeProducts();
            var res = await New(products, new FakePlans()).UpsertSubscriptionPlan(new StripeProductCreationDto { Name = "   ", Description = "Desc" });
            var bad = Assert.IsType<BadRequestObjectResult>(res.Result);
            Assert.Equal("Name cannot be empty string", bad.Value);
            Assert.Null(products.Upserted);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_accepts_a_single_visible_character_name_and_passes_it_unchanged()
        {
            var products = new FakeProducts { Product = new SubscriptionPlanDto("prod_1", " A ", "Desc") };
            var res = await New(products, new FakePlans()).UpsertSubscriptionPlan(new StripeProductCreationDto { Name = " A ", Description = "Desc" });
            Assert.IsType<OkObjectResult>(res.Result);
            Assert.Equal((" A ", "Desc"), products.Upserted);
        }

        [Fact]
        public async Task UpsertSubscriptionPlan_passes_unicode_name_and_description_unchanged()
        {
            var products = new FakeProducts { Product = new SubscriptionPlanDto("prod_1", "Plan", "Desc") };
            await New(products, new FakePlans()).UpsertSubscriptionPlan(new StripeProductCreationDto { Name = "Dostęp miesięczny", Description = "Pełny katalog 🎬" });
            Assert.Equal(("Dostęp miesięczny", "Pełny katalog 🎬"), products.Upserted);
        }

        [Fact]
        public async Task DeleteSubscriptionPlan_503_when_payments_disabled_and_deletes_nothing()
        {
            var products = new FakeProducts();
            var plans = new FakePlans();
            var res = await New(products, plans, paymentsEnabled: false).DeleteSubscriptionPlan("prod_1");
            Assert.Equal(503, ((ObjectResult)res).StatusCode);
            Assert.Null(products.Deleted);
            Assert.Null(plans.Deleted);
        }

        [Fact]
        public async Task DeleteSubscriptionPlan_keeps_the_local_plan_when_stripe_refuses_the_delete()
        {
            var products = new FakeProducts { DeleteThrows = new InvalidOperationException("stripe refused") };
            var plans = new FakePlans();
            await Assert.ThrowsAsync<InvalidOperationException>(() => New(products, plans).DeleteSubscriptionPlan("prod_1"));
            Assert.Null(plans.Deleted);
        }

        [Fact]
        public async Task DeleteSubscriptionPlan_deletes_in_stripe_before_the_local_plan()
        {
            var products = new FakeProducts();
            var plans = new FakePlans { Log = products.Log };
            await New(products, plans).DeleteSubscriptionPlan("prod_1");
            Assert.Equal(new[] { "stripe:prod_1", "local:prod_1" }, products.Log);
        }

        [Fact]
        public async Task FetchSubscriptionPlan_with_only_one_time_or_inactive_prices_offers_none()
        {
            var plans = new FakePlans { Existing = new SubscriptionPlanDto("prod_1", "Plan", "Desc") };
            var products = new FakeProducts
            {
                Prices = new List<PriceDto> { new("p1", true, "prod_1", "pln", 5000, ""), new("p2", false, "prod_1", "pln", 2000, "month") }
            };
            var dto = (SubscriptionPlanDto)((OkObjectResult)(await New(products, plans).GetAllSubscriptionPlan()).Result!).Value!;
            Assert.Empty(dto.Prices);
        }

        [Fact]
        public async Task FetchSubscriptionPlan_treats_a_null_interval_as_one_time()
        {
            var plans = new FakePlans { Existing = new SubscriptionPlanDto("prod_1", "Plan", "Desc") };
            var products = new FakeProducts
            {
                Prices = new List<PriceDto> { new("p_null", true, "prod_1", "pln", 2000, null!), new("p_year", true, "prod_1", "pln", 20000, "year") }
            };
            var dto = (SubscriptionPlanDto)((OkObjectResult)(await New(products, plans).GetAllSubscriptionPlan()).Result!).Value!;
            Assert.Equal(new[] { "p_year" }, dto.Prices.Select(p => p.Id));
        }

        [Theory]
        [InlineData(150, "PLN")]
        [InlineData(150, "Pln")]
        public async Task CreateStripePrice_refuses_a_sub_minimum_amount_whatever_the_currency_case(int amount, string currency)
        {
            var res = await New(new FakeProducts(), new FakePlans())
                .CreateStripePrice(new StripePriceCreationDto { StripeProductId = "prod_1", UnitAmount = amount, CurrencyCode = currency });
            Assert.IsType<BadRequestObjectResult>(res.Result);
        }

        [Fact]
        public async Task GetAllPrices_400_on_a_whitespace_product_id()
            => Assert.IsType<BadRequestObjectResult>((await New(new FakeProducts(), new FakePlans()).GetAll("   ")).Result);

        [Fact]
        public async Task GetAllPrices_with_no_prices_is_ok_and_empty()
        {
            var res = await New(new FakeProducts(), new FakePlans()).GetAll("prod_1");
            Assert.Empty((IEnumerable<PriceDto>)((OkObjectResult)res.Result!).Value!);
        }

        [Fact]
        public async Task GetAllPrices_keeps_active_one_time_prices_unlike_the_plan_dropdown()
        {
            var products = new FakeProducts
            {
                Prices = new List<PriceDto> { new("one_time", true, "prod_1", "pln", 5000, ""), new("monthly", true, "prod_1", "pln", 2000, "month") }
            };
            var res = await New(products, new FakePlans()).GetAll("prod_1");
            Assert.Equal(new[] { "one_time", "monthly" }, ((IEnumerable<PriceDto>)((OkObjectResult)res.Result!).Value!).Select(p => p.Id));
        }

        [Fact]
        public async Task TogglePriceState_400_on_a_whitespace_price_id()
            => Assert.IsType<BadRequestObjectResult>((await New(new FakeProducts(), new FakePlans()).DeactivateStripePrice("  ")).Result);

        [Fact]
        public async Task TogglePriceState_400_on_a_null_price_id()
            => Assert.IsType<BadRequestObjectResult>((await New(new FakeProducts(), new FakePlans()).DeactivateStripePrice(null!)).Result);

        [Fact]
        public async Task TogglePriceState_returns_a_reactivated_price_as_the_service_reports_it()
        {
            var products = new FakeProducts { Toggled = new PriceDto("price_1", true, "prod_1", "pln", 2000, "month") };
            var ok = await New(products, new FakePlans()).DeactivateStripePrice("price_1");
            Assert.True(((PriceDto)((OkObjectResult)ok.Result!).Value!).IsActive);
        }

        // ---- fakes ----

        private sealed class FakeProducts : IStripeProductsService
        {
            public SubscriptionPlanDto? Product; public PriceDto? Price; public PriceDto? OneTimePrice; public PriceDto? Toggled;
            public IList<PriceDto> Prices = new List<PriceDto>();
            public bool OneTimeThrows; public string? Deleted;

            public (string Name, string Description)? Upserted;
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string n, string d) { Upserted = (n, d); return Task.FromResult(Product!); }
            public Exception? DeleteThrows; public List<string> Log = new();
            public Task DeleteStripeProduct(string productId)
            {
                if (DeleteThrows != null) throw DeleteThrows;
                Deleted = productId; Log.Add("stripe:" + productId); return Task.CompletedTask;
            }
            public Task<IList<PriceDto>> GetStripePrices(string productId) => Task.FromResult(Prices);
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => Task.FromResult(Price!);
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId)
                => OneTimeThrows ? throw new InvalidOperationException("An active one-time price already exists") : Task.FromResult(OneTimePrice!);
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => Task.FromResult(Toggled!);
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
        }

        private sealed class FakePlans : ISubscriptionPlanService
        {
            public bool HasProduct; public SubscriptionPlanDto? Existing; public string? Deleted;
            public Task<bool> HasAnyProduct() => Task.FromResult(HasProduct);
            public Task<SubscriptionPlanDto> FetchSubscriptionPlan() => Task.FromResult(Existing!);
            public List<string>? Log;
            public Task<int> DeleteSubscriptionPlan(string id) { Deleted = id; Log?.Add("local:" + id); return Task.FromResult(1); }
            public Task<SubscriptionPlanDto> FetchSubscriptionPlanById(string id) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpdateSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpsertSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> SaveSubscriptionPlan(SubscriptionPlanDto p) => throw new NotImplementedException();
        }

        private sealed class FakeCheckout : MyHub.VideoHosting.Contracts.Infrastructure.Stripe.ICheckoutService
        {
            private readonly bool _enabled;
            public FakeCheckout(bool enabled) => _enabled = enabled;
            public bool PaymentsEnabled => _enabled;
            public Task<bool> HasUserActiveSubscription(string customerId) => throw new NotImplementedException();
            public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => throw new NotImplementedException();
            public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> IsSessionPaymentPaid(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotImplementedException();
            public Task<bool> RefundCanceledOrder(string userId) => throw new NotImplementedException();
            public Task<bool> RefundPayment(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscription(string userId) => throw new NotImplementedException();
        }
    }
}
