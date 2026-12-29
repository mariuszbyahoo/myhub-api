using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    /// <summary>
    /// Vendor-neutral facade over the active <see cref="IPaymentProvider"/> (resolved per-deploy
    /// by <see cref="PaymentMode"/>). Keeps the existing ICheckoutService surface (so controllers,
    /// Hangfire jobs and the webhook consumer are unaffected) while all payment behaviour now lives
    /// behind the provider abstraction. userId→StripeCustomerId resolution stays here. ⚠ BILLING-REVIEW.
    /// </summary>
    public class CheckoutService : ICheckoutService
    {
        private readonly IPaymentProvider _provider;
        private readonly IUsersRepository _usersRepo;
        private readonly ILogger<CheckoutService> _logger;

        public CheckoutService(IPaymentProvider provider, IUsersRepository usersRepo, ILogger<CheckoutService> logger)
        {
            _provider = provider;
            _usersRepo = usersRepo;
            _logger = logger;
        }

        public bool PaymentsEnabled => _provider.IsEnabled;

        public Task<bool> HasUserActiveSubscription(string customerId)
            => _provider.HasActiveSubscriptionAsync(customerId);

        // ⚠ BILLING-REVIEW: self-heal a customer whose Stripe subscription is active but whose local
        // dates were never granted (missed/failed renewal webhook). Reads the authoritative current
        // period from the live subscription ITEM and writes it, mirroring the renewal grant convention
        // (access end = start of the day AFTER the period end; addDelayForSubscriptions=false).
        public async Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId)
        {
            if (string.IsNullOrWhiteSpace(customerId)) return false;
            var period = await _provider.GetActiveSubscriptionPeriodAsync(customerId);
            if (period == null)
            {
                _logger.LogWarning($"Reconciliation requested for customer {customerId} but no active subscription/period was found in Stripe.");
                return false;
            }

            var periodEnd = period.CurrentPeriodEnd;
            var accessPeriodEnd = new DateTime(periodEnd.Year, periodEnd.Month, periodEnd.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
            var res = _usersRepo.ChangeSubscriptionDatesUTC(customerId, period.CurrentPeriodStart, accessPeriodEnd, false);
            if (res)
                _logger.LogInformation($"Reconciled subscription dates for customer {customerId} (subscription {period.SubscriptionId}) to {period.CurrentPeriodStart} - {accessPeriodEnd} from live Stripe state.");
            else
                _logger.LogWarning($"Reconciliation for customer {customerId} wrote 0 rows (no matching user, or dates already current).");
            return res;
        }

        public Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null)
            => _provider.CreateSubscriptionCheckoutAsync(priceId, stripeCustomerId, HasDeclinedCoolingOffPeriod, language);

        public Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false)
            => _provider.CreateOneTimeContentCheckoutAsync(priceId, stripeCustomerId, waiverAccepted);

        public Task<bool> IsSessionPaymentPaid(string sessionId)
            => _provider.IsCheckoutPaidAsync(sessionId);

        // LEGACY Hangfire entry point (jobs scheduled before KAN-185 serialized this signature). Keeps the
        // old "beginning of tomorrow + trial" meaning so a still-queued week/day job behaves as before. A
        // queued month/year job carries a NEGATIVE trial; the provider now refuses that trial end and logs
        // it with the ids instead of sending Stripe a past trial_end.
        public string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod)
        {
            var nowUtc = DateTime.UtcNow;
            var beginningOfTomorrow = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
            if (TrialPeriod <= TimeSpan.Zero)
                _logger.LogError($"Legacy deferred-subscription job for customer {customerId}, price {priceId} carries a non-positive trial period ({TrialPeriod}) from before KAN-185; the subscription will not be created and needs manual follow-up.");
            return _provider.CreateDeferredSubscription(customerId, priceId, beginningOfTomorrow.Add(TrialPeriod));
        }

        public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language)
            => _provider.CreateDeferredSubscription(customerId, priceId, trialEndUtc, language);

        // LEGACY Hangfire entry point: jobs queued before the language parameter serialized this signature.
        public string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc)
            => CreateDeferredSubscriptionUntil(customerId, priceId, trialEndUtc, language: null);

        public async Task<bool> RefundCanceledOrder(string userId)
        {
            var user = await _usersRepo.GetUserById(userId);
            // Guarded: an unknown userId used to NRE here and surface as a 500 from
            // POST /Users/OrderCancellation. A missing user simply means there is nothing to refund.
            if (user == null || string.IsNullOrWhiteSpace(user.StripeCustomerId))
            {
                _logger.LogError($"RefundCanceledOrder: no user / no Stripe customer id for user {userId}; nothing to refund.");
                return false;
            }
            return await _provider.RefundLatestPaymentAsync(user.StripeCustomerId);
        }

        public Task<bool> RefundPayment(string paymentReference)
            => _provider.RefundPaymentAsync(paymentReference);

        public async Task<bool> CancelSubscription(string userId)
        {
            var user = await _usersRepo.GetUserById(userId);
            if (user == null)
            {
                _logger.LogError($"User with ID {userId} not found.");
                return false;
            }
            return await _provider.CancelSubscriptionsAsync(user.StripeCustomerId);
        }
    }
}
