using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Verifies the Phase A payment-provider abstraction: resolver routing by PaymentMode, the
    /// None (Null) provider's payments-disabled no-ops, and the Connect vs Standalone event-scoping
    /// policy. These are network-free (no Stripe calls), so they exercise the abstraction seam
    /// itself. Live Connect/Standalone Stripe behaviour is verified separately in test mode.
    /// </summary>
    public class PaymentProviderTests
    {
        private const string ConnectAccountId = "acct_CONNECTED";

        private static IConfiguration Config() =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = "https://localhost" })
                .Build();

        private static StripeConnectPaymentProvider Connect() => new StripeConnectPaymentProvider(
            new StripeSecretKeyWrapper("sk_test_x"),
            new StripeWebhookSigningKeyWrapper("whsec_x"),
            new ApplicationFeeWrapper(0.1m),
            new FakeStripeProductsService(),
            new FakeConnectAccountsRepository(ConnectAccountId),
            Config(),
            NullLogger<StripeConnectPaymentProvider>.Instance);

        private static StripeStandalonePaymentProvider Standalone() => new StripeStandalonePaymentProvider(
            new StripeSecretKeyWrapper("sk_test_x"),
            new StripeWebhookSigningKeyWrapper("whsec_x"),
            new ApplicationFeeWrapper(0.1m),
            new FakeStripeProductsService(),
            Config(),
            NullLogger<StripeStandalonePaymentProvider>.Instance);

        private static NullPaymentProvider Null() => new NullPaymentProvider(NullLogger<NullPaymentProvider>.Instance);

        [Fact]
        public void Resolver_routes_each_mode_to_its_provider()
        {
            var resolver = new PaymentProviderResolver(new IPaymentProvider[] { Connect(), Standalone(), Null() });

            Assert.IsType<StripeConnectPaymentProvider>(resolver.Resolve(PaymentMode.Connect));
            Assert.IsType<StripeStandalonePaymentProvider>(resolver.Resolve(PaymentMode.Standalone));
            Assert.IsType<NullPaymentProvider>(resolver.Resolve(PaymentMode.None));
        }

        [Fact]
        public void Resolver_throws_for_unregistered_mode()
        {
            var resolver = new PaymentProviderResolver(new IPaymentProvider[] { Null() });
            Assert.Throws<NotSupportedException>(() => resolver.Resolve(PaymentMode.Connect));
        }

        [Fact]
        public async Task Null_provider_disables_payments_and_noops()
        {
            var p = Null();

            Assert.Equal(PaymentMode.None, p.Mode);
            Assert.False(p.IsEnabled);
            Assert.Equal(string.Empty, await p.CreateSubscriptionCheckoutAsync("price", "cus", false));
            Assert.Equal(string.Empty, p.CreateDeferredSubscription("cus", "price", DateTime.UtcNow.AddDays(1)));
            Assert.False(await p.HasActiveSubscriptionAsync("cus"));
            Assert.False(await p.IsCheckoutPaidAsync("sess"));
            Assert.False(await p.RefundLatestPaymentAsync("cus"));
            Assert.False(await p.CancelSubscriptionsAsync("cus"));
            Assert.Null(await p.SetDefaultPaymentMethodAsync("cus", "pi", null));
            Assert.False(p.EventBelongsToThisDeploy("acct_anything"));
            Assert.Equal(PaymentEventType.Unknown, p.VerifyAndParseWebhook("{}", "sig").Type);
        }

        [Fact]
        public void Standalone_is_enabled_and_owns_all_its_events()
        {
            var p = Standalone();

            Assert.Equal(PaymentMode.Standalone, p.Mode);
            Assert.True(p.IsEnabled);
            // Single-merchant: no Connect filtering — every event on the owner's account is handled.
            Assert.True(p.EventBelongsToThisDeploy("acct_whatever"));
            Assert.True(p.EventBelongsToThisDeploy(null));
        }

        [Fact]
        public void Connect_is_enabled_and_scopes_events_to_its_connected_account()
        {
            var p = Connect();

            Assert.Equal(PaymentMode.Connect, p.Mode);
            Assert.True(p.IsEnabled);
            Assert.True(p.EventBelongsToThisDeploy(ConnectAccountId));
            Assert.False(p.EventBelongsToThisDeploy("acct_someone_else"));
            // Phase B: an account-less event never belongs to a Connect deploy (no NRE).
            Assert.False(p.EventBelongsToThisDeploy(null));
            Assert.False(p.EventBelongsToThisDeploy(string.Empty));
        }

        // ---- minimal fakes (no Stripe calls are exercised by these tests) ----

        private class FakeConnectAccountsRepository : IConnectAccountsRepository
        {
            private readonly string _id;
            public FakeConnectAccountsRepository(string id) => _id = id;
            public string GetConnectedAccountId() => _id;
            public Task<bool> CanBeQueriedOnStripe(string accountId) => throw new NotImplementedException();
            public Task EnsureSaved(string accountId) => throw new NotImplementedException();
        }

        private class FakeStripeProductsService : IStripeProductsService
        {
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, System.Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, System.Guid targetId) => throw new NotImplementedException();
        }
    }
}
