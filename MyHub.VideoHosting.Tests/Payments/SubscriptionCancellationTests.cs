using MyHub.VideoHosting.API.Controllers;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.DTOs.Settings;
using MyHub.VideoHosting.DTOs.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Threading.Tasks;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    /// <summary>
    /// POST /Users/SubscriptionCancellation (KAN-175 Finding 1 / KAN-185). The end-date check was inverted
    /// (End &lt; now), so every ACTIVE subscriber got 402 "already canceled" while Stripe kept billing, and
    /// only an already-expired one could cancel. The cancel result was also ignored, so a failed cancel
    /// answered 200. No test exercised this endpoint before.
    /// </summary>
    // Shares the Stripe SDK statics with the other seam tests (the trialing case runs the real provider).
    [Collection("stripe-sdk-seam")]
    public class SubscriptionCancellationTests
    {
        private const string UserId = "33333333-3333-3333-3333-333333333333";

        private static MyHubUserDto Subscriber(DateTime startUtc, DateTime endUtc) =>
            new(Guid.Parse(UserId), "sub@test.local", "subscriber", true, "cus_1", startUtc, endUtc, null);

        private static UsersController NewController(MyHubUserDto user, ICheckoutService checkout)
        {
            var controller = new UsersController(new StubUsersService(user), checkout, new StubWithdrawal(),
                new StubSettings(), NullLogger<UsersController>.Instance);
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, UserId) }, "test")),
                    TraceIdentifier = "trace-kan-185"
                }
            };
            return controller;
        }

        private static int? StatusOf(IActionResult result) => result switch
        {
            ObjectResult o => o.StatusCode,
            StatusCodeResult s => s.StatusCode,
            _ => null
        };

        [Fact]
        public async Task Active_subscriber_is_cancelled_and_gets_200()
        {
            // KAN-175 Trace A: Start = now-10d, End = now+20d, Stripe has an active subscription.
            var checkout = new FakeCheckout { HasActive = true, CancelResult = true };
            var result = await NewController(Subscriber(DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(20)), checkout)
                .SubscriptionCancellation();

            Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
            Assert.Equal(UserId, checkout.CancelledUserId);
        }

        [Fact]
        public async Task Already_expired_subscriber_gets_402_and_nothing_is_cancelled()
        {
            // KAN-175 Trace B: Start = now-40d, End = now-10d. This is the ONE case the inverted check let through.
            var checkout = new FakeCheckout { HasActive = true, CancelResult = true };
            var result = await NewController(Subscriber(DateTime.UtcNow.AddDays(-40), DateTime.UtcNow.AddDays(-10)), checkout)
                .SubscriptionCancellation();

            Assert.Equal(402, StatusOf(result));
            Assert.Null(checkout.CancelledUserId);
        }

        [Fact]
        public async Task Failed_cancel_at_the_provider_is_a_502_with_a_trace_id_and_no_exception_text()
        {
            var checkout = new FakeCheckout { HasActive = true, CancelResult = false };
            var result = await NewController(Subscriber(DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(20)), checkout)
                .SubscriptionCancellation();

            var obj = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status502BadGateway, obj.StatusCode);
            var body = System.Text.Json.JsonSerializer.Serialize(obj.Value);
            Assert.Contains("trace-kan-185", body);
            Assert.Equal(UserId, checkout.CancelledUserId);
        }

        // ---- test backfill: SubscriptionCancellation edges ----

        [Fact]
        public async Task A_subscription_that_has_not_started_yet_gets_402_and_nothing_is_cancelled()
        {
            var checkout = new FakeCheckout { HasActive = true, CancelResult = true };
            var result = await NewController(Subscriber(DateTime.UtcNow.AddDays(1), DateTime.UtcNow.AddDays(31)), checkout)
                .SubscriptionCancellation();

            Assert.Equal(402, StatusOf(result));
            Assert.Null(checkout.CancelledUserId);
        }

        [Fact]
        public async Task Active_dates_without_a_stripe_subscription_get_402_and_nothing_is_cancelled()
        {
            var checkout = new FakeCheckout { HasActive = false, CancelResult = true };
            var result = await NewController(Subscriber(DateTime.UtcNow.AddDays(-10), DateTime.UtcNow.AddDays(20)), checkout)
                .SubscriptionCancellation();

            Assert.Equal(402, StatusOf(result));
            Assert.Null(checkout.CancelledUserId);
        }

        [Fact]
        public async Task Trialing_cooling_off_subscriber_is_cancelled()
        {
            // A cooling-off buyer's deferred subscription is "trialing" for the whole first (paid) period.
            // Runs the REAL CheckoutService + Stripe provider over the fake Stripe HTTP backend: the list
            // returns only a trialing subscription, which the old Status="active" filter could not see.
            var listCalls = 0;
            using var http = new FakeStripeHttp((method, path, body) =>
            {
                if (path == "/v1/subscriptions" && method == HttpMethod.Get)
                {
                    listCalls++;
                    // 1: HasActiveSubscription, 2: cancel's list, 3: cancel's confirm-empty list.
                    return listCalls <= 2
                        ? (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[{\"id\":\"sub_trial\",\"object\":\"subscription\",\"status\":\"trialing\"}]}")
                        : (HttpStatusCode.OK, "{\"object\":\"list\",\"data\":[]}");
                }
                return (HttpStatusCode.OK, "{\"id\":\"sub_trial\",\"object\":\"subscription\",\"status\":\"canceled\"}");
            });

            var user = Subscriber(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(28));
            var provider = new StripeStandalonePaymentProvider(
                new StripeSecretKeyWrapper(FakeStripeHttp.ApiKey), new StripeWebhookSigningKeyWrapper("whsec_x"),
                new ApplicationFeeWrapper(0m), new NoProducts(),
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ClientUrl"] = "https://spa.test" }).Build(),
                NullLogger<StripeStandalonePaymentProvider>.Instance);
            var checkout = new CheckoutService(provider, new SingleUserRepo(user), NullLogger<CheckoutService>.Instance);

            var result = await NewController(user, checkout).SubscriptionCancellation();

            Assert.Equal(StatusCodes.Status200OK, StatusOf(result));
            Assert.Contains(http.Requests, r => r.Path == "/v1/subscriptions/sub_trial" && r.Method == HttpMethod.Delete);
        }

        // ---- fakes ----

        private sealed class FakeCheckout : ICheckoutService
        {
            public bool HasActive { get; set; }
            public bool CancelResult { get; set; }
            public string? CancelledUserId { get; private set; }

            public bool PaymentsEnabled => true;
            public Task<bool> HasUserActiveSubscription(string customerId) => Task.FromResult(HasActive);
            public Task<bool> CancelSubscription(string userId) { CancelledUserId = userId; return Task.FromResult(CancelResult); }
            public Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId) => throw new NotImplementedException();
            public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null) => throw new NotImplementedException();
            public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false) => throw new NotImplementedException();
            public Task<bool> IsSessionPaymentPaid(string sessionId) => throw new NotImplementedException();
            public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc) => throw new NotImplementedException();
            public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language) => throw new NotImplementedException();
            public Task<bool> RefundCanceledOrder(string userId) => throw new NotImplementedException();
            public Task<bool> RefundPayment(string paymentReference) => throw new NotImplementedException();
        }

        private sealed class StubUsersService : IUsersService
        {
            private readonly MyHubUserDto _user;
            public StubUsersService(MyHubUserDto user) => _user = user;
            public Task<MyHubUserDto> GetUserById(string userId) => Task.FromResult(_user);
            public Task<bool> DeleteBackgroundJobForUser(string userId) => throw new NotImplementedException();
            public Task<bool> ResetSubscriptionDates(string customerId) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public bool HasUserAScheduledSubscription(string hangfireJobId) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<MemoryStream> GenerateExcelFile(IEnumerable<MyHubUserDto> users) => throw new NotImplementedException();
        }

        private sealed class SingleUserRepo : IUsersRepository
        {
            private readonly MyHubUserDto _user;
            public SingleUserRepo(MyHubUserDto user) => _user = user;
            public Task<MyHubUserDto> GetUserById(string userId) => Task.FromResult(_user);
            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => throw new NotImplementedException();
            public Task<IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserAdmin(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }

        private sealed class NoProducts : IStripeProductsService
        {
            public Task<IList<PriceDto>> GetStripePrices(string productId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> UpsertStripeProduct(string productName, string productDescription) => throw new NotImplementedException();
            public Task<PriceDto> TogglePriceState(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> ActivateStripePrice(string priceId) => throw new NotImplementedException();
            public Task<PriceDto> CreateStripePrice(string productId, string currencyCode, int unitAmount) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeContentPrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<PriceDto> CreateOneTimeStripePrice(string productId, string currencyCode, int unitAmount, ContentTargetType targetType, Guid targetId) => throw new NotImplementedException();
            public Task<SubscriptionPlanDto> GetStripeProduct(string productId) => throw new NotImplementedException();
            public Task<PriceDto> GetPriceById(string priceId) => throw new NotImplementedException();
            public Task DeleteStripeProduct(string productId) => throw new NotImplementedException();
        }

        private sealed class StubWithdrawal : IWithdrawalService
        {
            public Task<WithdrawalResult> WithdrawFromPurchase(string userId, Guid entitlementId) => throw new NotImplementedException();
        }

        private sealed class StubSettings : ISettingsService
        {
            public MyHubSettingsModel Get() => new MyHubSettingsModel();
            public Task Update(MyHubSettingsModel model) => throw new NotImplementedException();
        }
    }
}
