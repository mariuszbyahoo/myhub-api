using MyHub.VideoHosting.Contracts.Payments;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// Payments-disabled mode (default). No vendor SDK calls, no payment config required — the
    /// deploy boots content-only. Checkout endpoints surface "payments not enabled" via
    /// <see cref="IsEnabled"/>; every operation is a safe no-op. ⚠ BILLING-REVIEW.
    /// </summary>
    public class NullPaymentProvider : IPaymentProvider
    {
        private readonly ILogger<NullPaymentProvider> _logger;

        public NullPaymentProvider(ILogger<NullPaymentProvider> logger)
        {
            _logger = logger;
        }

        public PaymentMode Mode => PaymentMode.None;

        public bool IsEnabled => false;

        public Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null)
        {
            _logger.LogWarning("CreateSubscriptionCheckoutAsync called but payments are not enabled (PaymentMode.None).");
            return Task.FromResult(string.Empty);
        }

        public Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false)
        {
            _logger.LogWarning("CreateOneTimeContentCheckoutAsync called but payments are not enabled (PaymentMode.None).");
            return Task.FromResult(string.Empty);
        }

        public Task<bool> HasActiveSubscriptionAsync(string customerId) => Task.FromResult(false);

        public Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId)
            => Task.FromResult<SubscriptionPeriod?>(null);

        public Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId)
            => Task.FromResult<SubscriptionPeriod?>(null);

        public Task<bool> IsCheckoutPaidAsync(string sessionId) => Task.FromResult(false);

        public string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null)
        {
            _logger.LogWarning("CreateDeferredSubscription called but payments are not enabled (PaymentMode.None).");
            return string.Empty;
        }

        public Task<bool> RefundLatestPaymentAsync(string customerId) => Task.FromResult(false);

        public Task<bool> RefundPaymentAsync(string paymentReference)
        {
            // False, not an exception: the withdraw path treats a refused refund as "keep the
            // entitlement active", which is the right answer on a payments-disabled deploy.
            _logger.LogWarning("RefundPaymentAsync called but payments are not enabled (PaymentMode.None); no refund was issued.");
            return Task.FromResult(false);
        }

        public Task<bool> CancelSubscriptionsAsync(string customerId) => Task.FromResult(false);

        public Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId)
            => Task.FromResult<PaymentSettlement?>(null);

        public PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature)
        {
            _logger.LogWarning("A payment webhook was received but payments are not enabled (PaymentMode.None); ignoring.");
            return new PaymentWebhookEvent { Type = PaymentEventType.Unknown };
        }

        public PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson)
        {
            _logger.LogWarning("A payment webhook was received but payments are not enabled (PaymentMode.None); ignoring.");
            return new PaymentWebhookEvent { Type = PaymentEventType.Unknown };
        }

        public Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<PaymentEventEnvelope>>(Array.Empty<PaymentEventEnvelope>());

        public bool EventBelongsToThisDeploy(string? eventAccountId) => false;
    }
}
