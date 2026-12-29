using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Stripe
{
    public interface ICheckoutService
    {
        /// <summary>Whether the active payment provider is enabled (false in PaymentMode.None).</summary>
        bool PaymentsEnabled { get; }

        Task<bool> HasUserActiveSubscription(string customerId);

        /// <summary>
        /// Self-healing reconciliation: when Stripe shows an active subscription for the customer but
        /// the local subscription dates were never granted (a missed/failed renewal webhook — e.g. the
        /// dahlia period regression), back-fill the local dates from the live subscription's current
        /// period. Returns true if dates were written, false if there was no active subscription/period
        /// to reconcile from. ⚠ BILLING-REVIEW.
        /// </summary>
        Task<bool> ReconcileSubscriptionDatesFromStripe(string customerId);

        /// <param name="language">The buyer's language (ISO 639-1), used for the invoice mails; null = the instance default.</param>
        Task<string> CreateNewSession(string priceId, string stripeCustomerId, bool HasDeclinedCoolingOffPeriod = false, string? language = null);

        /// <summary>One-time content purchase checkout (returns the redirect URL). ⚠ BILLING-REVIEW.
        /// <paramref name="waiverAccepted"/> = the buyer explicitly consented to immediate delivery and
        /// waived their withdrawal right; carried to the webhook as checkout metadata.</summary>
        Task<string> CreateOneTimeContentCheckout(string priceId, string stripeCustomerId, bool waiverAccepted = false);

        Task<bool> IsSessionPaymentPaid(string sessionId);

        /// <summary>
        /// Creates subscription with specified TrialPeriod
        /// </summary>
        /// <param name="customerId"></param>
        /// <param name="priceId"></param>
        /// <param name="TrialPeriod">Trial period after which user will be charged normally</param>
        /// <returns></returns>
        /// <remarks>
        /// LEGACY: kept only so Hangfire jobs scheduled before KAN-185 still resolve their method. New jobs
        /// use <see cref="CreateDeferredSubscriptionUntil"/>. Do not call from new code.
        /// </remarks>
        string CreateDeferredSubscription(string customerId, string priceId, TimeSpan TrialPeriod);

        /// <summary>
        /// Creates the deferred cooling-off subscription with its trial ending at <paramref name="trialEndUtc"/>
        /// — the end of the period the buyer already paid for with the order. Returns the subscription id or empty.
        /// </summary>
        string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc, string? language);

        /// <summary>
        /// LEGACY: kept only so Hangfire jobs scheduled before the language parameter existed still resolve their
        /// method. Do not call from new code.
        /// </summary>
        string CreateDeferredSubscriptionUntil(string customerId, string priceId, DateTime trialEndUtc);

        /// <summary>
        /// Initiates full refund for customer - use in case of cancellation within 14 days cooling off period
        /// </summary>
        /// <param name="userId">UserId of a customer to cancell the order for</param>
        /// <returns>true - operation succeed, otherwise false</returns>
        Task<bool> RefundCanceledOrder(string userId);

        /// <summary>
        /// Full refund of ONE specific payment, identified by the vendor reference recorded on the row
        /// being reversed (Stripe PaymentIntent id). Used by the one-time-purchase withdraw path, which
        /// must never refund "the latest payment" — a buyer with several purchases would get the wrong
        /// one back. Returns true only if the provider accepted the refund. ⚠ BILLING-REVIEW.
        /// </summary>
        /// <param name="paymentReference">Entitlement.PaymentReference of the purchase being withdrawn from.</param>
        Task<bool> RefundPayment(string paymentReference);

        Task<bool> CancelSubscription(string userId);
    }
}
