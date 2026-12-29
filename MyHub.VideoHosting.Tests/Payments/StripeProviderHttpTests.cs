using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Exercises the StripePaymentProviderBase HTTP methods (via the Connect + Standalone subclasses)
    // through the FakeStripeHttp seam: asserts the REQUEST SHAPES the SDK sends (checkout mode, the
    // platform application-fee math applied only in Connect, the connected-account header) and that the
    // canned Stripe responses map back correctly. Single class => StripeConfiguration statics stay serial.
    [Collection("stripe-sdk-seam")]
    public class StripeProviderHttpTests
    {
        private const decimal NettFee = 0.1m;                 // gross = 0.1 * 1.23 = 0.123
        private const string ConnectId = "acct_CONNECTED";

        private static IConfiguration Config() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = "https://spa.test" }).Build();

        private static StripeConnectPaymentProvider Connect(IStripeProductsService products) => new(
            new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
            new ApplicationFeeWrapper(NettFee), products, new FakeConnectRepo(ConnectId), Config(),
            NullLogger<StripeConnectPaymentProvider>.Instance);

        private static StripeStandalonePaymentProvider Standalone(IStripeProductsService products) => new(
            new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
            new ApplicationFeeWrapper(NettFee), products, Config(),
            NullLogger<StripeStandalonePaymentProvider>.Instance);

        // ---- checkout: subscription (cooling-off declined => mode=subscription) ----

        [Fact]
        public async Task Connect_subscription_checkout_applies_the_platform_fee_percent()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"url\":\"https://checkout/x\"}"));

            var url = await Connect(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: true);

            Assert.Equal("https://checkout/x", url);
            Assert.Equal("/v1/checkout/sessions", http.Last.Path);
            Assert.Contains("mode=subscription", http.Last.Body);
            // gross fee = 0.1 * 1.23 = 0.123 => Floor(0.123*100) = 12
            Assert.Contains("subscription_data[application_fee_percent]=12", Uri.UnescapeDataString(http.Last.Body));
            Assert.Equal(ConnectId, http.Last.StripeAccount);
        }

        [Fact]
        public async Task Standalone_subscription_checkout_has_no_platform_fee_and_no_account_header()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"url\":\"https://checkout/x\"}"));

            var url = await Standalone(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: true);

            Assert.Equal("https://checkout/x", url);
            Assert.Contains("mode=subscription", http.Last.Body);
            Assert.DoesNotContain("application_fee", http.Last.Body);
            Assert.Null(http.Last.StripeAccount);
        }

        // ---- checkout: cooling-off order (declined=false => mode=payment, inline price_data) ----

        [Fact]
        public async Task Connect_coolingoff_order_uses_payment_mode_and_a_fixed_fee_amount()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_2\",\"object\":\"checkout.session\",\"url\":\"https://checkout/y\"}"));

            var url = await Connect(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: false);

            Assert.Equal("https://checkout/y", url);
            Assert.Contains("mode=payment", http.Last.Body);
            var body = Uri.UnescapeDataString(http.Last.Body);
            Assert.Contains("line_items[0][price_data][unit_amount]=2000", body);
            // fee amount = round(2000 * 0.123) = 246
            Assert.Contains("payment_intent_data[application_fee_amount]=246", body);
        }

        [Fact]
        public async Task Standalone_coolingoff_order_has_no_platform_fee()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_2\",\"object\":\"checkout.session\",\"url\":\"https://checkout/y\"}"));

            var url = await Standalone(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: false);

            Assert.Equal("https://checkout/y", url);
            Assert.Contains("mode=payment", http.Last.Body);
            Assert.DoesNotContain("application_fee", http.Last.Body);
            Assert.Null(http.Last.StripeAccount);
        }

        // ---- the buyer's language, for the invoice mails ----

        private static FakeStripeHttp SessionHttp() => new((m, p, b) => (HttpStatusCode.OK,
            "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"url\":\"https://checkout/x\"}"));

        [Fact]
        public async Task Subscription_checkout_puts_the_language_on_the_subscription_next_to_the_fee()
        {
            using var http = SessionHttp();

            await Connect(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: true, "pl");

            var body = Uri.UnescapeDataString(http.Last.Body);
            Assert.Contains("subscription_data[metadata][myhub_language]=pl", body);
            Assert.Contains("subscription_data[application_fee_percent]=12", body);
        }

        [Fact]
        public async Task Coolingoff_order_puts_the_language_on_the_session()
        {
            using var http = SessionHttp();

            await Standalone(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: false, "pl");

            Assert.Contains("&metadata[myhub_language]=pl", "&" + Uri.UnescapeDataString(http.Last.Body));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_checkout_without_a_language_sends_no_metadata(bool hasDeclinedCoolingOffPeriod)
        {
            using var http = SessionHttp();

            await Standalone(new FakeProducts()).CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod);

            Assert.DoesNotContain("metadata", http.Last.Body);
        }

        [Fact]
        public void The_deferred_subscription_carries_the_language()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, "{\"id\":\"sub_new\",\"object\":\"subscription\"}"));

            Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_1", DateTime.UtcNow.AddDays(14), "pl");

            Assert.Contains("metadata[myhub_language]=pl", Uri.UnescapeDataString(http.Last.Body));
        }

        // ---- the fee log line: only where a fee is taken ----

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Standalone_subscription_checkout_logs_no_application_fee(bool hasDeclinedCoolingOffPeriod)
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"url\":\"https://checkout/x\"}"));
            var logger = new ListLogger<StripeStandalonePaymentProvider>();
            var provider = new StripeStandalonePaymentProvider(
                new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(NettFee), new FakeProducts(), Config(), logger);

            await provider.CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod);

            Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("application fee", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task Connect_subscription_checkout_still_logs_the_gross_fee()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"url\":\"https://checkout/x\"}"));
            var logger = new ListLogger<StripeConnectPaymentProvider>();
            var provider = new StripeConnectPaymentProvider(
                new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(NettFee), new FakeProducts(), new FakeConnectRepo(ConnectId), Config(), logger);

            await provider.CreateSubscriptionCheckoutAsync("price_1", "cus_1", hasDeclinedCoolingOffPeriod: true);

            Assert.Contains(logger.Entries, e => e.Message.StartsWith("Gross application fee set to "));
        }

        // ---- one-time content checkout ----

        [Fact]
        public async Task Connect_one_time_content_checkout_uses_the_price_as_line_item_and_applies_fee()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_3\",\"object\":\"checkout.session\",\"url\":\"https://checkout/z\"}"));

            var url = await Connect(new FakeProducts()).CreateOneTimeContentCheckoutAsync("price_content", "cus_1");

            Assert.Equal("https://checkout/z", url);
            var body = Uri.UnescapeDataString(http.Last.Body);
            Assert.Contains("mode=payment", body);
            Assert.Contains("line_items[0][price]=price_content", body);
            Assert.Contains("payment_intent_data[application_fee_amount]=246", body);
        }

        [Fact]
        public async Task Standalone_one_time_content_checkout_has_no_fee()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"cs_3\",\"object\":\"checkout.session\",\"url\":\"https://checkout/z\"}"));

            await Standalone(new FakeProducts()).CreateOneTimeContentCheckoutAsync("price_content", "cus_1");
            Assert.DoesNotContain("application_fee", http.Last.Body);
        }

        // ---- IsCheckoutPaidAsync ----

        [Theory]
        [InlineData("paid", true)]
        [InlineData("unpaid", false)]
        public async Task IsCheckoutPaid_reads_the_session_payment_status(string status, bool expected)
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                $"{{\"id\":\"cs_1\",\"object\":\"checkout.session\",\"payment_status\":\"{status}\"}}"));

            Assert.Equal(expected, await Standalone(new FakeProducts()).IsCheckoutPaidAsync("cs_1"));
        }

        // ---- HasActiveSubscriptionAsync ----

        [Theory]
        [InlineData("active", true)]
        // KAN-185: the deferred cooling-off subscription is "trialing" for its whole first (paid) period.
        [InlineData("trialing", true)]
        [InlineData("incomplete_expired", false)]
        [InlineData("unpaid", false)]
        [InlineData("canceled", false)]
        public async Task HasActiveSubscription_counts_active_and_trialing_only(string status, bool expected)
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                $"{{\"object\":\"list\",\"url\":\"/v1/subscriptions\",\"has_more\":false,\"data\":[{{\"id\":\"sub_1\",\"object\":\"subscription\",\"status\":\"{status}\"}}]}}"));
            Assert.Equal(expected, await Standalone(new FakeProducts()).HasActiveSubscriptionAsync("cus_1"));
            // No single-status filter any more: it hid trialing subscriptions.
            Assert.DoesNotContain("status=active", Uri.UnescapeDataString(http.Last.Query));
        }

        [Fact]
        public async Task HasActiveSubscription_false_when_none()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"object\":\"list\",\"url\":\"/v1/subscriptions\",\"has_more\":false,\"data\":[]}"));
            Assert.False(await Standalone(new FakeProducts()).HasActiveSubscriptionAsync("cus_1"));
        }

        // ---- period resolution (dahlia: period lives on the subscription ITEM) ----

        [Fact]
        public async Task GetActiveSubscriptionPeriod_reads_the_item_period()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, SubscriptionListWithItemPeriod()));
            var period = await Standalone(new FakeProducts()).GetActiveSubscriptionPeriodAsync("cus_1");

            Assert.NotNull(period);
            Assert.Equal("sub_1", period!.SubscriptionId);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1710000000).UtcDateTime, period.CurrentPeriodStart);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1712592000).UtcDateTime, period.CurrentPeriodEnd);
        }

        [Fact]
        public async Task GetSubscriptionCurrentPeriod_reads_the_item_period()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, SubscriptionWithItemPeriod()));
            var period = await Standalone(new FakeProducts()).GetSubscriptionCurrentPeriodAsync("sub_1", null);
            Assert.NotNull(period);
            Assert.Equal("sub_1", period!.SubscriptionId);
        }

        [Fact]
        public async Task GetActiveSubscriptionPeriod_null_for_blank_customer()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK, "{}"));
            Assert.Null(await Standalone(new FakeProducts()).GetActiveSubscriptionPeriodAsync(""));
            Assert.Empty(http.Requests); // guarded before any call
        }

        // ---- CreateDeferredSubscription ----

        [Fact]
        public async Task CreateDeferredSubscription_returns_the_new_subscription_id()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"sub_new\",\"object\":\"subscription\"}"));

            var id = Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_1", DateTime.UtcNow.AddDays(14));

            Assert.Equal("sub_new", id);
            Assert.Equal("/v1/subscriptions", http.Last.Path);
            Assert.Contains("trial_end", Uri.UnescapeDataString(http.Last.Body));
        }

        [Fact]
        public async Task CreateDeferredSubscription_returns_empty_when_price_is_archived()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.BadRequest,
                "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"You cannot use the price specified is inactive\"}}"));

            Assert.Equal(string.Empty, Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_dead", DateTime.UtcNow.AddDays(14)));
        }

        [Fact]
        public async Task CreateDeferredSubscription_sends_the_given_trial_end_exactly()
        {
            // KAN-185: TrialEnd is the locally granted end date, not the job's "beginning of tomorrow" + period.
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"sub_new\",\"object\":\"subscription\"}"));
            var trialEnd = new DateTime(DateTime.UtcNow.Year + 1, 1, 15, 0, 0, 0, DateTimeKind.Utc);

            Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_1", trialEnd);

            Assert.Contains($"trial_end={new DateTimeOffset(trialEnd).ToUnixTimeSeconds()}", Uri.UnescapeDataString(http.Last.Body));
        }

        [Fact]
        public async Task CreateDeferredSubscription_refuses_a_trial_end_in_the_past_without_calling_stripe()
        {
            // KAN-175 Finding 2: a month/year price produced a trial end ~1 period in the PAST, which Stripe
            // rejects, and the failure was swallowed. Now refused up front.
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"sub_new\",\"object\":\"subscription\"}"));

            Assert.Equal(string.Empty, Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_1", DateTime.UtcNow.AddDays(-31)));
            Assert.Empty(http.Requests);
        }

        [Fact]
        public async Task CreateDeferredSubscription_returns_empty_on_any_stripe_error()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.BadRequest,
                "{\"error\":{\"type\":\"invalid_request_error\",\"code\":\"parameter_invalid_integer\",\"message\":\"Invalid timestamp: must be an integer Unix timestamp in the future.\"}}"));

            Assert.Equal(string.Empty, Standalone(new FakeProducts()).CreateDeferredSubscription("cus_1", "price_1", DateTime.UtcNow.AddDays(14)));
        }

        // ---- RefundLatestPaymentAsync ----

        [Fact]
        public async Task RefundLatestPayment_refunds_the_latest_intent()
        {
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (path == "/v1/payment_intents")
                    return (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"pi_1\",\"object\":\"payment_intent\"}]}");
                // POST /v1/refunds
                return (HttpStatusCode.OK, "{\"id\":\"re_1\",\"object\":\"refund\",\"status\":\"succeeded\"}");
            });

            Assert.True(await Standalone(new FakeProducts()).RefundLatestPaymentAsync("cus_1"));
            Assert.Contains(http.Requests, r => r.Path == "/v1/refunds");
        }

        [Fact]
        public async Task RefundLatestPayment_false_when_no_intent()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"object\":\"list\",\"data\":[]}"));
            Assert.False(await Standalone(new FakeProducts()).RefundLatestPaymentAsync("cus_1"));
        }

        // ---- RefundPaymentAsync (withdraw path: refund ONE known payment, no list call) ----

        [Fact]
        public async Task RefundPayment_refunds_the_given_intent_without_listing_the_customers_payments()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"re_1\",\"object\":\"refund\",\"status\":\"succeeded\"}"));

            Assert.True(await Standalone(new FakeProducts()).RefundPaymentAsync("pi_specific"));

            var refund = Assert.Single(http.Requests, r => r.Path == "/v1/refunds");
            Assert.Contains("payment_intent=pi_specific", Uri.UnescapeDataString(refund.Body));
            // No /v1/payment_intents list: picking "the latest" is exactly the bug this replaces.
            Assert.DoesNotContain(http.Requests, r => r.Path == "/v1/payment_intents");
        }

        [Fact]
        public async Task RefundPayment_treats_a_PENDING_refund_as_accepted()
        {
            // The refund is already irreversible on our side; reporting it as failed would leave the
            // buyer refunded AND still entitled, and invite a retry into a double refund.
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"re_1\",\"object\":\"refund\",\"status\":\"pending\"}"));

            Assert.True(await Standalone(new FakeProducts()).RefundPaymentAsync("pi_specific"));
        }

        [Fact]
        public async Task RefundPayment_is_false_when_the_provider_rejects_it()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.BadRequest,
                "{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Charge has already been refunded.\"}}"));

            // False, not a throw: the caller must be able to leave the entitlement active.
            Assert.False(await Standalone(new FakeProducts()).RefundPaymentAsync("pi_specific"));
        }

        [Fact]
        public async Task RefundPayment_refuses_an_empty_reference_instead_of_falling_back_to_the_latest_payment()
        {
            using var http = new FakeStripeHttp((m, p, b) => (HttpStatusCode.OK,
                "{\"id\":\"re_1\",\"object\":\"refund\",\"status\":\"succeeded\"}"));

            Assert.False(await Standalone(new FakeProducts()).RefundPaymentAsync("  "));
            Assert.Empty(http.Requests);   // nothing was sent to the provider at all
        }

        // ---- CancelSubscriptionsAsync (list -> cancel each -> list-empty => true) ----

        [Fact]
        public async Task CancelSubscriptions_cancels_then_confirms_empty()
        {
            var listCalls = 0;
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (path == "/v1/subscriptions" && method == HttpMethod.Get)
                {
                    listCalls++;
                    return listCalls == 1
                        ? (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"sub_1\",\"object\":\"subscription\"}]}")
                        : (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[]}");
                }
                // DELETE /v1/subscriptions/sub_1
                return (HttpStatusCode.OK, "{\"id\":\"sub_1\",\"object\":\"subscription\",\"status\":\"canceled\"}");
            });

            Assert.True(await Standalone(new FakeProducts()).CancelSubscriptionsAsync("cus_1"));
            Assert.Contains(http.Requests, r => r.Path == "/v1/subscriptions/sub_1");
        }

        [Fact]
        public async Task CancelSubscriptions_logs_a_successful_cancel_as_information_not_as_a_failure()
        {
            // KAN-175: the "!= null" branch ran exactly on success and logged ERROR "... failed" every time.
            var listCalls = 0;
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (path == "/v1/subscriptions" && method == HttpMethod.Get)
                {
                    listCalls++;
                    return listCalls == 1
                        ? (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"sub_1\",\"object\":\"subscription\"}]}")
                        : (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[]}");
                }
                return (HttpStatusCode.OK, "{\"id\":\"sub_1\",\"object\":\"subscription\",\"status\":\"canceled\"}");
            });
            var logger = new ListLogger<StripeStandalonePaymentProvider>();
            var provider = new StripeStandalonePaymentProvider(
                new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(NettFee), new FakeProducts(), Config(), logger);

            Assert.True(await provider.CancelSubscriptionsAsync("cus_1"));

            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message == "Subscription sub_1 cancelled");
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Error);
        }

        private sealed class ListLogger<T> : ILogger<T>
        {
            public List<(LogLevel Level, string Message)> Entries { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Entries.Add((logLevel, formatter(state, exception)));
        }

        // ---- SetDefaultPaymentMethodAsync ----

        [Fact]
        public async Task SetDefaultPaymentMethod_updates_the_customer_and_returns_settlement()
        {
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (path.StartsWith("/v1/payment_intents/"))
                    return (HttpStatusCode.OK, "{\"id\":\"pi_1\",\"object\":\"payment_intent\",\"payment_method\":\"pm_1\",\"amount_received\":2460,\"currency\":\"pln\"}");
                // POST /v1/customers/cus_1
                return (HttpStatusCode.OK, "{\"id\":\"cus_1\",\"object\":\"customer\"}");
            });

            var settlement = await Standalone(new FakeProducts()).SetDefaultPaymentMethodAsync("cus_1", "pi_1", null);

            Assert.NotNull(settlement);
            Assert.Equal(2460, settlement!.AmountReceived);
            Assert.Equal("pln", settlement.Currency);
            Assert.Contains(http.Requests, r => r.Path == "/v1/customers/cus_1" && r.Body.Contains("default_payment_method"));
        }

        // ---- canned JSON helpers ----

        private static string SubscriptionWithItemPeriod() =>
            "{\"id\":\"sub_1\",\"object\":\"subscription\",\"items\":{\"object\":\"list\",\"data\":[" +
            "{\"id\":\"si_1\",\"object\":\"subscription_item\",\"current_period_start\":1710000000,\"current_period_end\":1712592000}]}}";

        private static string SubscriptionListWithItemPeriod() =>
            "{\"object\":\"list\",\"data\":[" + SubscriptionWithItemPeriod() + "]}";

        // ---- fakes ----

        private sealed class FakeConnectRepo : IConnectAccountsRepository
        {
            private readonly string _id;
            public FakeConnectRepo(string id) => _id = id;
            public string GetConnectedAccountId() => _id;
            public Task<bool> CanBeQueriedOnStripe(string accountId) => throw new NotImplementedException();
            public Task EnsureSaved(string accountId) => throw new NotImplementedException();
        }

        // Only GetPriceById is consumed by the base (for the cooling-off order + one-time fee math).
        private sealed class FakeProducts : IStripeProductsService
        {
            public Task<PriceDto> GetPriceById(string priceId) => Task.FromResult(new PriceDto(priceId, true, "prod_1", "pln", 2000, string.Empty));
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
        }
    }
}
