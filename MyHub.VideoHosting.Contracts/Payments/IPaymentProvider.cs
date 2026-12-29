using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Payments
{
    /// <summary>
    /// Vendor-neutral payment operations the app needs. A concrete provider (Stripe Connect,
    /// Stripe Standalone, Null) is selected per-deploy by <see cref="PaymentMode"/> and hides the
    /// payment vendor entirely — no vendor SDK types cross this boundary. Mirrors the storage
    /// provider-per-format pattern (IVideoStorageProvider + resolver).
    /// </summary>
    public interface IPaymentProvider
    {
        PaymentMode Mode { get; }

        /// <summary>False for the None provider (payments disabled); true for real vendors.</summary>
        bool IsEnabled { get; }

        /// <summary>
        /// Create a checkout session for a subscription and return the redirect URL (empty if
        /// unavailable). <paramref name="hasDeclinedCoolingOffPeriod"/> selects the immediate
        /// subscription vs the 14-day cooling-off one-off-payment flow. <paramref name="language"/> (ISO 639-1) is
        /// kept under <see cref="InvoiceLanguage.MetadataKey"/> and comes back with the event that triggers the invoice.
        /// </summary>
        Task<string> CreateSubscriptionCheckoutAsync(string priceId, string customerId, bool hasDeclinedCoolingOffPeriod, string? language = null);

        /// <summary>
        /// Create a ONE-TIME content-purchase checkout (mode=payment) whose single line item is the
        /// given price id, and return the redirect URL (empty if unavailable). Separate from the
        /// cooling-off flow: no SetupFutureUsage, no future subscription — the completed checkout
        /// grants a lifetime Entitlement (see the webhook). ⚠ BILLING-REVIEW.
        /// <paramref name="waiverAccepted"/> records that the buyer consented to immediate delivery and
        /// waived their withdrawal right; it travels to the webhook as session metadata (the consent
        /// evidence written onto the entitlement), so it must NOT be inferred server-side.
        /// </summary>
        Task<string> CreateOneTimeContentCheckoutAsync(string priceId, string customerId, bool waiverAccepted = false);

        Task<bool> HasActiveSubscriptionAsync(string customerId);

        /// <summary>
        /// The current billing period of a specific subscription, or null if it can't be resolved.
        /// Stripe/dahlia reads it from the subscription ITEM (current_period_* moved off the invoice
        /// line and off the Subscription object). Used to write renewal grants from the authoritative
        /// source instead of the fragile invoice payload.
        /// </summary>
        Task<SubscriptionPeriod?> GetSubscriptionCurrentPeriodAsync(string subscriptionId, string? eventAccountId);

        /// <summary>
        /// The current billing period of the customer's active subscription (first active one), or null
        /// if the customer has none. Used by the self-healing reconciliation path when Stripe shows an
        /// active subscription but the local grant was never written.
        /// </summary>
        Task<SubscriptionPeriod?> GetActiveSubscriptionPeriodAsync(string customerId);

        Task<bool> IsCheckoutPaidAsync(string sessionId);

        /// <summary>Create a subscription whose trial ends at <paramref name="trialEndUtc"/> (post cooling-off; run from Hangfire). Returns the subscription id, or empty on failure (including a trial end not in the future).</summary>
        string CreateDeferredSubscription(string customerId, string priceId, DateTime trialEndUtc, string? language = null);

        Task<bool> RefundLatestPaymentAsync(string customerId);

        /// <summary>
        /// Refund ONE specific, known payment in full. <paramref name="paymentReference"/> is the vendor
        /// payment reference stored on the record being reversed (Stripe: the PaymentIntent id on
        /// Entitlement.PaymentReference). ⚠ BILLING-REVIEW — this is the correct primitive for a
        /// withdrawal: <see cref="RefundLatestPaymentAsync"/> refunds whatever the customer paid MOST
        /// RECENTLY, which for a buyer with several purchases is the wrong money.
        /// Returns true only when the provider ACCEPTED the refund; false (never throws) otherwise, so
        /// the caller can leave the entitlement intact.
        /// </summary>
        Task<bool> RefundPaymentAsync(string paymentReference);

        Task<bool> CancelSubscriptionsAsync(string customerId);

        /// <summary>
        /// Set the customer's default payment method from a completed payment (post-checkout) and
        /// return that payment's settled amount/currency (for invoice generation), or null if none.
        /// <paramref name="paymentReference"/> is the vendor payment reference from the checkout
        /// (Stripe: the session's PaymentIntentId). <paramref name="eventAccountId"/> is the connect
        /// account from the triggering event (Connect only).
        /// </summary>
        Task<PaymentSettlement?> SetDefaultPaymentMethodAsync(string customerId, string paymentReference, string? eventAccountId);

        /// <summary>Verify the webhook signature and project the event to a vendor-neutral shape.</summary>
        PaymentWebhookEvent VerifyAndParseWebhook(string rawJson, string signature);

        /// <summary>
        /// Project an event whose authenticity was ALREADY established — signature-verified at the mailbox
        /// edge, or fetched from the vendor API by the reconciliation job — to the vendor-neutral shape. Does
        /// not verify a signature and does not reject an API-version mismatch. Throws on a payload that is
        /// not an event at all; the consumer treats that as non-retryable.
        /// </summary>
        PaymentWebhookEvent ParseVerifiedWebhook(string payloadJson);

        /// <summary>
        /// The vendor's own record of events of the given types created at or after
        /// <paramref name="createdSinceUtc"/>, for this deploy's account (Connect: the connected account).
        /// Used by the reconciliation job to find events whose webhook was acked by the mailbox but never
        /// processed. Empty when payments are disabled.
        /// </summary>
        Task<IReadOnlyList<PaymentEventEnvelope>> ListRecentEventsAsync(DateTime createdSinceUtc, IReadOnlyCollection<string> rawTypes, CancellationToken ct = default);

        /// <summary>Whether an event for the given source account should be handled by this deploy (Connect: match the connected account; Standalone: always).</summary>
        bool EventBelongsToThisDeploy(string? eventAccountId);
    }
}
