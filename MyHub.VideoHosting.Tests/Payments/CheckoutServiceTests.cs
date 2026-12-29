using System;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.Payments
{
    // CheckoutService is a vendor-neutral facade over IPaymentProvider (+ userId->StripeCustomerId
    // resolution). Faking the provider + users repo covers the delegation surface AND the real logic:
    // the reconciliation date math (access end = start of the day AFTER the live period end) and the
    // null-user guards on refund/cancel.
    public class CheckoutServiceTests
    {
        private static MyHubUserDto User(string id, string customerId) =>
            new(Guid.Parse(id), "u@test.local", "subscriber", true, customerId, DateTime.UtcNow, DateTime.UtcNow.AddDays(30), null);

        private static CheckoutService NewSvc(FakeProvider p, FakeUsersRepo u) =>
            new(p, u, NullLogger<CheckoutService>.Instance);

        [Fact]
        public void PaymentsEnabled_reflects_the_provider()
        {
            Assert.True(NewSvc(new FakeProvider { Enabled = true }, new FakeUsersRepo()).PaymentsEnabled);
            Assert.False(NewSvc(new FakeProvider { Enabled = false }, new FakeUsersRepo()).PaymentsEnabled);
        }

        [Fact]
        public async Task Delegating_members_pass_through_to_the_provider()
        {
            var p = new FakeProvider
            {
                HasActiveSub = true, SessionUrl = "https://checkout/x", ContentUrl = "https://checkout/c",
                Paid = true, DeferredId = "sub_deferred",
            };
            var svc = NewSvc(p, new FakeUsersRepo());

            Assert.True(await svc.HasUserActiveSubscription("cus_1"));
            Assert.Equal("https://checkout/x", await svc.CreateNewSession("price_1", "cus_1", true, "pl"));
            Assert.Equal("pl", p.LastLanguage);
            Assert.Equal("https://checkout/c", await svc.CreateOneTimeContentCheckout("price_1", "cus_1"));
            Assert.True(await svc.IsSessionPaymentPaid("cs_1"));
            Assert.Equal("sub_deferred", svc.CreateDeferredSubscription("cus_1", "price_1", TimeSpan.FromDays(14)));

            Assert.Equal("cus_1", p.LastHasActiveArg);
            Assert.Equal(("price_1", "cus_1", true), p.LastSubscriptionCheckout);
        }

        [Fact]
        public async Task Reconcile_returns_false_for_blank_customer_without_calling_the_provider()
        {
            var p = new FakeProvider();
            var svc = NewSvc(p, new FakeUsersRepo());

            Assert.False(await svc.ReconcileSubscriptionDatesFromStripe(""));
            Assert.False(p.GetActivePeriodCalled);
        }

        [Fact]
        public async Task Reconcile_returns_false_when_no_active_period_found()
        {
            var p = new FakeProvider { ActivePeriod = null };
            Assert.False(await NewSvc(p, new FakeUsersRepo()).ReconcileSubscriptionDatesFromStripe("cus_1"));
        }

        [Fact]
        public async Task Reconcile_writes_access_end_as_start_of_the_day_after_the_period_end()
        {
            var start = new DateTime(2026, 3, 10, 8, 30, 0, DateTimeKind.Utc);
            var end = new DateTime(2026, 4, 9, 8, 30, 0, DateTimeKind.Utc);
            var p = new FakeProvider
            {
                ActivePeriod = new SubscriptionPeriod { SubscriptionId = "sub_1", CurrentPeriodStart = start, CurrentPeriodEnd = end },
            };
            var users = new FakeUsersRepo { ChangeDatesResult = true };

            var ok = await NewSvc(p, users).ReconcileSubscriptionDatesFromStripe("cus_1");

            Assert.True(ok);
            Assert.Equal("cus_1", users.LastChange.customerId);
            Assert.Equal(start, users.LastChange.start);
            // access end = 2026-04-10 00:00:00 UTC (the start of the day AFTER the period end)
            Assert.Equal(new DateTime(2026, 4, 10, 0, 0, 0, DateTimeKind.Utc), users.LastChange.end);
            Assert.False(users.LastChange.addDelay);
        }

        [Fact]
        public async Task Reconcile_returns_false_when_the_repo_writes_no_rows()
        {
            var p = new FakeProvider
            {
                ActivePeriod = new SubscriptionPeriod { CurrentPeriodStart = DateTime.UtcNow, CurrentPeriodEnd = DateTime.UtcNow.AddDays(30) },
            };
            Assert.False(await NewSvc(p, new FakeUsersRepo { ChangeDatesResult = false }).ReconcileSubscriptionDatesFromStripe("cus_1"));
        }

        [Fact]
        public async Task RefundCanceledOrder_refunds_the_resolved_customer()
        {
            var p = new FakeProvider { RefundResult = true };
            var users = new FakeUsersRepo { UserById = User("11111111-1111-1111-1111-111111111111", "cus_REFUND") };

            Assert.True(await NewSvc(p, users).RefundCanceledOrder("11111111-1111-1111-1111-111111111111"));
            Assert.Equal("cus_REFUND", p.LastRefundArg);
        }

        [Fact]
        public async Task CancelSubscription_returns_false_when_user_missing()
        {
            var p = new FakeProvider { CancelResult = true };
            Assert.False(await NewSvc(p, new FakeUsersRepo { UserById = null }).CancelSubscription("nope"));
            Assert.Null(p.LastCancelArg); // provider never called
        }

        [Fact]
        public async Task CancelSubscription_cancels_the_resolved_customer()
        {
            var p = new FakeProvider { CancelResult = true };
            var users = new FakeUsersRepo { UserById = User("22222222-2222-2222-2222-222222222222", "cus_CANCEL") };

            Assert.True(await NewSvc(p, users).CancelSubscription("22222222-2222-2222-2222-222222222222"));
            Assert.Equal("cus_CANCEL", p.LastCancelArg);
        }

        // ---- deferred cooling-off subscription (KAN-185) ----

        [Fact]
        public void CreateDeferredSubscriptionUntil_passes_the_trial_end_through_unchanged()
        {
            // The job must not re-derive "beginning of tomorrow" when it runs: the trial end is the
            // locally granted end date, fixed when the order was processed.
            var p = new FakeProvider { DeferredId = "sub_deferred" };
            var trialEnd = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc);

            Assert.Equal("sub_deferred", NewSvc(p, new FakeUsersRepo()).CreateDeferredSubscriptionUntil("cus_1", "price_1", trialEnd, "pl"));
            Assert.Equal(trialEnd, p.LastTrialEnd);
            Assert.Equal("pl", p.LastLanguage);
        }

        [Fact]
        public void Legacy_CreateDeferredSubscriptionUntil_still_resolves_for_queued_jobs()
        {
            // Hangfire finds a queued job's method by its parameter types.
            Assert.NotNull(typeof(ICheckoutService).GetMethod(nameof(ICheckoutService.CreateDeferredSubscriptionUntil),
                new[] { typeof(string), typeof(string), typeof(DateTime) }));
            var p = new FakeProvider { DeferredId = "sub_deferred" };

            Assert.Equal("sub_deferred", NewSvc(p, new FakeUsersRepo()).CreateDeferredSubscriptionUntil("cus_1", "price_1", DateTime.UtcNow.AddDays(30)));
            Assert.Null(p.LastLanguage);
        }

        [Fact]
        public void Legacy_CreateDeferredSubscription_keeps_its_beginning_of_tomorrow_meaning()
        {
            // Hangfire jobs queued before KAN-185 still call the TimeSpan overload.
            var p = new FakeProvider { DeferredId = "sub_deferred" };
            var before = DateTime.UtcNow;
            NewSvc(p, new FakeUsersRepo()).CreateDeferredSubscription("cus_1", "price_1", TimeSpan.FromDays(7));

            var tomorrow = before.Date.AddDays(1);
            Assert.True(p.LastTrialEnd == tomorrow.AddDays(7) || p.LastTrialEnd == tomorrow.AddDays(8)); // tolerate midnight rollover
        }

        // ---- fakes ----

        private sealed class FakeProvider : IPaymentProvider
        {
            public bool Enabled { get; set; } = true;
            public bool HasActiveSub { get; set; }
            public string SessionUrl { get; set; } = "";
            public string ContentUrl { get; set; } = "";
            public bool Paid { get; set; }
            public string DeferredId { get; set; } = "";
            public SubscriptionPeriod? ActivePeriod { get; set; }
            public bool RefundResult { get; set; }
            public bool CancelResult { get; set; }

            public string? LastHasActiveArg; public (string, string, bool) LastSubscriptionCheckout;
            public bool GetActivePeriodCalled; public string? LastRefundArg; public string? LastCancelArg;

            public PaymentMode Mode => PaymentMode.Standalone;
            public bool IsEnabled => Enabled;
            public Task<bool> HasActiveSubscriptionAsync(string customerId) { LastHasActiveArg = customerId; return Task.FromResult(HasActiveSub); }
            public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null)
            { LastLanguage = language; LastSubscriptionCheckout = (priceId, customerId, hasDeclinedCoolingOffPeriod); return Task.FromResult(SessionUrl); }
            public (string PriceId, string CustomerId, bool WaiverAccepted)? LastContentCheckout;
            public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false)
            { LastContentCheckout = (priceId, customerId, waiverAccepted); return Task.FromResult(ContentUrl); }
            public Task<bool> IsCheckoutPaidAsync(string sessionId) => Task.FromResult(Paid);
            public DateTime? LastTrialEnd;
            public string? LastLanguage;
            public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null) { LastLanguage = language; LastTrialEnd = trialEndUtc; return DeferredId; }
            public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId) { GetActivePeriodCalled = true; return Task.FromResult(ActivePeriod); }
            public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId) => Task.FromResult(ActivePeriod);
            public Task<bool> RefundLatestPaymentAsync(string customerId) { LastRefundArg = customerId; return Task.FromResult(RefundResult); }
            public string? LastRefundPaymentArg;
            public Task<bool> RefundPaymentAsync(string paymentReference) { LastRefundPaymentArg = paymentReference; return Task.FromResult(RefundResult); }
            public Task<bool> CancelSubscriptionsAsync(string customerId) { LastCancelArg = customerId; return Task.FromResult(CancelResult); }
            public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId) => throw new NotImplementedException();
            public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature) => throw new NotImplementedException();
            public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson) => throw new NotImplementedException();
            public Task<System.Collections.Generic.IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, System.Collections.Generic.IReadOnlyCollection<string> rawTypes, System.Threading.CancellationToken ct = default) => throw new NotImplementedException();
            public bool EventBelongsToThisDeploy(string? eventAccountId) => true;
        }

        private sealed class FakeUsersRepo : IUsersRepository
        {
            public MyHubUserDto? UserById { get; set; }
            public bool ChangeDatesResult { get; set; }
            public (string customerId, DateTime start, DateTime end, bool addDelay) LastChange;

            public Task<MyHubUserDto> GetUserById(string userId) => Task.FromResult(UserById!);
            public bool ChangeSubscriptionDatesUTC(string customerId, DateTime startDateUtc, DateTime endDateUtc, bool addDelayForSubscriptions = true)
            { LastChange = (customerId, startDateUtc, endDateUtc, addDelayForSubscriptions); return ChangeDatesResult; }

            public Task<MyHubUserDto> GetUserByStripeCustomerId(string stripeCustomerId) => throw new NotImplementedException();
            public Task<System.Collections.Generic.IList<MyHubUserDto>> GetAllUsers() => throw new NotImplementedException();
            public MyHubUserDto? AssignHangfireJobIdToUser(string stripeCustomerId, string jobId) => throw new NotImplementedException();
            public bool ChangeSubscriptionEndDateUTC(string customerId, DateTime endDateUtc) => throw new NotImplementedException();
            public Task<UsersPaginatedResultDto> GetUsersPaginatedResult(string search, int pageNumber, int pageSize, string role, UsersSort sort) => throw new NotImplementedException();
            public bool AssignStripeCustomerId(string userId, string stripeCustomerId) => throw new NotImplementedException();
            public Task<bool> IsUserSubscriber(string userId) => throw new NotImplementedException();
            public Task<bool> IsUserAdmin(string userId) => throw new NotImplementedException();
            public Task<SubscriptionDateRange> GetSubscriptionDates(string userId) => throw new NotImplementedException();
        }
    }
}
