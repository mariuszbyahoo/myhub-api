using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// Stripe single-merchant mode: the deploy owner's own plain Stripe account. No Connect
    /// (<see cref="RequestOptions.StripeAccount"/> is never set) and NO platform application fee.
    /// The full charge stays with the merchant. ⚠ BILLING-REVIEW.
    /// </summary>
    public class StripeStandalonePaymentProvider : StripePaymentProviderBase
    {
        public StripeStandalonePaymentProvider(
            StripeSecretKeyWrapper secretKeyWrapper,
            StripeWebhookSigningKeyWrapper webhookSigningKeyWrapper,
            ApplicationFeeWrapper applicationFeeWrapper,
            IStripeProductsService stripeProductsService,
            IConfiguration configuration,
            ILogger<StripeStandalonePaymentProvider> logger)
            : base(secretKeyWrapper, webhookSigningKeyWrapper, applicationFeeWrapper, stripeProductsService, configuration, logger)
        {
        }

        public override PaymentMode Mode => PaymentMode.Standalone;

        protected override bool AppliesPlatformFee => false;

        // No Connect account: operate directly on the owner's account (null RequestOptions).
        protected override RequestOptions? BuildRequestOptions() => null;

        protected override RequestOptions? BuildRequestOptionsForEvent(string? eventAccountId) => null;

        protected override bool CanCreateSession() => true;

        // Single-merchant: every event on the owner's own account belongs to this deploy.
        public override bool EventBelongsToThisDeploy(string? eventAccountId) => true;
    }
}
