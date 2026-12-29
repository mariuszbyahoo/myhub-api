using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // Direct controller tests for the Connect onboarding gate. The key behaviour (the D1 fix) is that in
    // any non-Connect mode the onboarding gate reports Connected immediately, so admins are never trapped
    // in a Connect onboarding they can't complete. The Connect-mode branches are covered too.
    public class StripeAccountsControllerTests
    {
        private static StripeAccountsController New(PaymentMode mode, FakeConnect connect, FakeOnboarding onboarding)
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection().Build();
            return new StripeAccountsController(connect, onboarding, NullLogger<StripeAccountsController>.Instance, cfg, new FakeProvider(mode), new FixedLinkTargets());
        }

        [Theory]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.None)]
        public async Task IsSetUp_reports_Connected_immediately_in_non_connect_modes(PaymentMode mode)
        {
            var res = await New(mode, new FakeConnect(), new FakeOnboarding()).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.True(dto.Success);
            Assert.Equal(StripeConnectAccountStatus.Connected, dto.Data);
        }

        [Fact]
        public async Task IsSetUp_connect_with_no_stored_account_reports_missing()
        {
            var res = await New(PaymentMode.Connect, new FakeConnect { AccountId = "" }, new FakeOnboarding()).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.Equal(StripeConnectAccountStatus.Disconnected, dto.Data);
            Assert.Equal("account_missing", dto.ErrorMessage);
        }

        [Fact]
        public async Task IsSetUp_connect_queryable_account_returns_live_status()
        {
            var onboarding = new FakeOnboarding
            {
                Status = new StripeResultDto<StripeConnectAccountStatus>(true, StripeConnectAccountStatus.Connected, string.Empty)
            };
            var res = await New(PaymentMode.Connect, new FakeConnect { AccountId = "acct_1", Queryable = true }, onboarding).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.Equal(StripeConnectAccountStatus.Connected, dto.Data);
            Assert.Equal("acct_1", onboarding.StatusQueriedFor);
        }

        [Fact]
        public async Task IsSetUp_connect_recently_submitted_account_reports_pending_save()
        {
            var res = await New(PaymentMode.Connect, new FakeConnect { AccountId = "acct_1", Queryable = false }, new FakeOnboarding()).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.Equal(StripeConnectAccountStatus.PendingSave, dto.Data);
            Assert.True(dto.Success);
        }

        // ---- test backfill: IsSetUp edges, RefreshOnboarding and CreateOnboardingLink called directly ----

        private static StripeAccountsController WithContext(StripeAccountsController controller)
        {
            controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };
            return controller;
        }

        private static StripeResultDto<AccountCreationResultDto> LinkOk(string url, string account)
            => new(true, new AccountCreationResultDto(url, account), string.Empty);

        [Fact]
        public async Task IsSetUp_connect_with_a_whitespace_stored_id_reports_missing_without_asking_stripe()
        {
            var connect = new FakeConnect { AccountId = "   ", Queryable = true };
            var res = await New(PaymentMode.Connect, connect, new FakeOnboarding()).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.Equal(StripeConnectAccountStatus.Disconnected, dto.Data);
            Assert.Equal(0, connect.Queries);
        }

        [Fact]
        public async Task IsSetUp_connect_passes_a_failed_live_status_through_unchanged()
        {
            var onboarding = new FakeOnboarding
            {
                Status = new StripeResultDto<StripeConnectAccountStatus>(false, StripeConnectAccountStatus.Restricted, "requirements_due")
            };
            var res = await New(PaymentMode.Connect, new FakeConnect { AccountId = "acct_1", Queryable = true }, onboarding).IsStripeAccountSetUp();
            var dto = (StripeResultDto<StripeConnectAccountStatus>)((OkObjectResult)res.Result!).Value!;
            Assert.False(dto.Success);
            Assert.Equal(StripeConnectAccountStatus.Restricted, dto.Data);
            Assert.Equal("requirements_due", dto.ErrorMessage);
        }

        [Fact]
        public void RefreshOnboarding_redirects_to_the_spa_refresh_route()
        {
            var redirect = Assert.IsType<RedirectResult>(New(PaymentMode.Connect, new FakeConnect(), new FakeOnboarding()).RefreshOnboarding());
            Assert.Equal("https://spa.test.local/admin/payments/onboarding-refresh", redirect.Url);
        }

        [Fact]
        public void RefreshOnboarding_is_never_a_permanent_redirect_and_creates_nothing()
        {
            var connect = new FakeConnect();
            var onboarding = new FakeOnboarding();

            var redirect = Assert.IsType<RedirectResult>(New(PaymentMode.Connect, connect, onboarding).RefreshOnboarding());

            Assert.False(redirect.Permanent);
            Assert.Empty(connect.Saved);
            Assert.Equal(0, onboarding.NewAccountLinks);
        }

        [Fact]
        public void RefreshOnboarding_on_a_spa_under_a_path_prefix_keeps_the_prefix()
        {
            var links = new MyHub.VideoHosting.API.Auth.AccountLinkBuilder(
                new MyHub.VideoHosting.API.Auth.AuthOptions { SpaBaseUrl = "https://acme.example.com/app/", SpaLoginPath = "/account/login" });
            var controller = new StripeAccountsController(new FakeConnect(), new FakeOnboarding(), NullLogger<StripeAccountsController>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection().Build(), new FakeProvider(PaymentMode.Connect), links);

            var redirect = Assert.IsType<RedirectResult>(controller.RefreshOnboarding());

            Assert.Equal("https://acme.example.com/app/admin/payments/onboarding-refresh", redirect.Url);
        }

        [Theory]
        [InlineData(PaymentMode.Standalone)]
        [InlineData(PaymentMode.None)]
        public void RefreshOnboarding_redirects_in_every_payment_mode(PaymentMode mode)
            => Assert.IsType<RedirectResult>(New(mode, new FakeConnect(), new FakeOnboarding()).RefreshOnboarding());

        [Fact]
        public async Task CreateOnboardingLink_with_a_successful_result_but_no_url_is_502_and_saves_nothing()
        {
            var connect = new FakeConnect();
            var onboarding = new FakeOnboarding { Link = LinkOk("  ", "acct_new") };

            var result = Assert.IsType<ObjectResult>(await WithContext(New(PaymentMode.Connect, connect, onboarding)).CreateOnboardingLink());

            Assert.Equal(502, result.StatusCode);
            Assert.Equal(StripeAccountsController.StripeIntegrationCode, ((ProblemDetails)result.Value!).Extensions["code"]);
            Assert.Empty(connect.Saved);
        }

        [Fact]
        public async Task CreateOnboardingLink_with_no_result_at_all_is_502()
        {
            var result = Assert.IsType<ObjectResult>(await WithContext(New(PaymentMode.Connect, new FakeConnect(), new FakeOnboarding { Link = null })).CreateOnboardingLink());
            Assert.Equal(502, result.StatusCode);
        }

        [Fact]
        public async Task CreateOnboardingLink_with_a_whitespace_stored_id_creates_a_new_account()
        {
            var connect = new FakeConnect { AccountId = "  " };
            var onboarding = new FakeOnboarding { Link = LinkOk("https://connect.stripe.test/onboard", "acct_new") };

            var ok = Assert.IsType<OkObjectResult>(await WithContext(New(PaymentMode.Connect, connect, onboarding)).CreateOnboardingLink());

            Assert.Equal("https://connect.stripe.test/onboard", ((StripeAccountsController.OnboardingLinkResponse)ok.Value!).Url);
            Assert.Equal(1, onboarding.NewAccountLinks);
            Assert.Null(onboarding.ExistingAccountLinkFor);
            Assert.Equal(new[] { "acct_new" }, connect.Saved);
        }

        // ---- fakes ----

        private sealed class FixedLinkTargets : IStripeOnboardingLinkTargets
        {
            public string RefreshUrl => "https://spa.test.local/admin/payments/onboarding-refresh";
        }

        private sealed class FakeProvider : IPaymentProvider
        {
            public FakeProvider(PaymentMode mode) => Mode = mode;
            public PaymentMode Mode { get; }
            public bool IsEnabled => Mode != PaymentMode.None;
            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> HasActiveSubscriptionAsync(string customerId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => throw new NotImplementedException();
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) => throw new NotImplementedException();
            public Task<bool> RefundLatestPaymentAsync(string customerId) => throw new NotImplementedException();
            public Task<bool> RefundPaymentAsync(string paymentReference) => throw new NotImplementedException();
            public Task<bool> CancelSubscriptionsAsync(string customerId) => throw new NotImplementedException();
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId) => throw new NotImplementedException();
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => throw new NotImplementedException();
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => throw new NotImplementedException();
            public Task<System.Collections.Generic.IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, System.Collections.Generic.IReadOnlyCollection<string> rawTypes, System.Threading.CancellationToken ct = default) => throw new NotImplementedException();
            public bool EventBelongsToThisDeploy(string? eventAccountId) => throw new NotImplementedException();
        }

        private sealed class FakeConnect : IConnectAccountsService
        {
            public string AccountId { get; set; } = "";
            public bool Queryable { get; set; }
            public string GetConnectedAccountId() => AccountId;
            public Task<bool> CanBeQueriedOnStripe(string accountId) { Queries++; return Task.FromResult(Queryable); }
            public readonly System.Collections.Generic.List<string> Saved = new();
            public int Queries;
            public Task EnsureSaved(string accountId) { Saved.Add(accountId); return Task.CompletedTask; }
        }

        private sealed class FakeOnboarding : IStripeOnboardingService
        {
            public StripeResultDto<StripeConnectAccountStatus>? Status;
            public StripeResultDto<AccountCreationResultDto>? Link;
            public string? StatusQueriedFor;

            public StripeResultDto<StripeConnectAccountStatus> GetAccountStatus(string id) { StatusQueriedFor = id; return Status!; }
            public int NewAccountLinks;
            public string? ExistingAccountLinkFor;
            public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink() { NewAccountLinks++; return Link!; }
            public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink(string existingAccountId) { ExistingAccountLinkFor = existingAccountId; return Link!; }
        }
    }
}
