using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // The Connect vs Standalone providers differ ONLY in the policy hooks (Mode, platform fee, the
    // RequestOptions they build, whether a session can be created, event ownership). Those hooks are
    // network-free; test subclasses expose the protected ones so every branch is asserted directly.
    public class PaymentProviderPolicyTests
    {
        private static IConfiguration Config() => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = "https://spa.test" }).Build();

        // ---- Standalone ----

        private sealed class TestableStandalone : StripeStandalonePaymentProvider
        {
            public TestableStandalone() : base(
                new StripeSecretKeyWrapper("sk_test_x"), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(0.1m), new FakeProducts(), Config(),
                NullLogger<StripeStandalonePaymentProvider>.Instance) { }
            public bool FeeApplies => AppliesPlatformFee;
            public RequestOptions? Opts() => BuildRequestOptions();
            public RequestOptions? EventOpts(string? acc) => BuildRequestOptionsForEvent(acc);
            public bool CanCreate() => CanCreateSession();
        }

        [Fact]
        public void Standalone_policy_hooks()
        {
            var p = new TestableStandalone();
            Assert.Equal(PaymentMode.Standalone, p.Mode);
            Assert.True(p.IsEnabled);
            Assert.False(p.FeeApplies);
            Assert.Null(p.Opts());                       // no Connect account -> owner's own account
            Assert.Null(p.EventOpts("acct_anything"));
            Assert.True(p.CanCreate());
            Assert.True(p.EventBelongsToThisDeploy(null));       // single-merchant owns every event
            Assert.True(p.EventBelongsToThisDeploy("acct_z"));
        }

        // ---- Connect ----

        private sealed class TestableConnect : StripeConnectPaymentProvider
        {
            public TestableConnect(string connectedId) : base(
                new StripeSecretKeyWrapper("sk_test_x"), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(0.1m), new FakeProducts(), new FakeConnectRepo(connectedId), Config(),
                NullLogger<StripeConnectPaymentProvider>.Instance) { }
            public bool FeeApplies => AppliesPlatformFee;
            public RequestOptions? Opts() => BuildRequestOptions();
            public RequestOptions? EventOpts(string? acc) => BuildRequestOptionsForEvent(acc);
            public bool CanCreate() => CanCreateSession();
        }

        [Fact]
        public void Connect_policy_hooks_with_a_configured_account()
        {
            var p = new TestableConnect("acct_CONNECTED");
            Assert.Equal(PaymentMode.Connect, p.Mode);
            Assert.True(p.IsEnabled);
            Assert.True(p.FeeApplies);
            Assert.Equal("acct_CONNECTED", p.Opts()!.StripeAccount);            // every call carries the connected account
            Assert.Equal("acct_EVENT", p.EventOpts("acct_EVENT")!.StripeAccount);
            Assert.True(p.CanCreate());
        }

        [Fact]
        public void Connect_cannot_create_a_session_without_a_connected_account()
        {
            Assert.False(new TestableConnect("").CanCreate());
        }

        [Fact]
        public void Connect_scopes_events_to_its_connected_account()
        {
            var p = new TestableConnect("acct_CONNECTED");
            Assert.True(p.EventBelongsToThisDeploy("acct_CONNECTED"));
            Assert.False(p.EventBelongsToThisDeploy("acct_OTHER"));
            Assert.False(p.EventBelongsToThisDeploy(null));      // account-less event never belongs (was a NRE)
            Assert.False(p.EventBelongsToThisDeploy(""));
        }

        // ---- minimal fakes ----

        private sealed class FakeConnectRepo : IConnectAccountsRepository
        {
            private readonly string _id;
            public FakeConnectRepo(string id) => _id = id;
            public string GetConnectedAccountId() => _id;
            public Task<bool> CanBeQueriedOnStripe(string accountId) => throw new NotImplementedException();
            public Task EnsureSaved(string accountId) => throw new NotImplementedException();
        }

        private sealed class FakeProducts : IStripeProductsService
        {
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, MyHub.VideoHosting.Contracts.Enums.ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
        }
    }
}
