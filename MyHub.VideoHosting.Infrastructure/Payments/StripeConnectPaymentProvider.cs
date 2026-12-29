using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Infrastructure.Stripe;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;
using System;

namespace MyHub.VideoHosting.Infrastructure.Payments
{
    /// <summary>
    /// Stripe Connect marketplace mode (the EXISTING behaviour): all API calls carry the
    /// per-creator connected account via <see cref="RequestOptions.StripeAccount"/>, and the
    /// platform application fee (Nett×1.23 VAT) is applied. ⚠ BILLING-REVIEW.
    /// </summary>
    public class StripeConnectPaymentProvider : StripePaymentProviderBase
    {
        private readonly string _connectAccountId;

        public StripeConnectPaymentProvider(
            StripeSecretKeyWrapper secretKeyWrapper,
            StripeWebhookSigningKeyWrapper webhookSigningKeyWrapper,
            ApplicationFeeWrapper applicationFeeWrapper,
            IStripeProductsService stripeProductsService,
            IConnectAccountsRepository connectAccountsRepo,
            IConfiguration configuration,
            ILogger<StripeConnectPaymentProvider> logger)
            : base(secretKeyWrapper, webhookSigningKeyWrapper, applicationFeeWrapper, stripeProductsService, configuration, logger)
        {
            _connectAccountId = connectAccountsRepo.GetConnectedAccountId();
        }

        public override PaymentMode Mode => PaymentMode.Connect;

        protected override bool AppliesPlatformFee => true;

        protected override RequestOptions? BuildRequestOptions() => new RequestOptions { StripeAccount = _connectAccountId };

        protected override RequestOptions? BuildRequestOptionsForEvent(string? eventAccountId) => new RequestOptions { StripeAccount = eventAccountId };

        protected override string? ReconciliationAccountId => string.IsNullOrWhiteSpace(_connectAccountId) ? null : _connectAccountId;

        protected override bool CanCreateSession()
        {
            if (string.IsNullOrWhiteSpace(_connectAccountId))
            {
                _logger.LogError("No connect account found in database, aborting creation of new session");
                return false;
            }
            return true;
        }

        // The original StripeMessageReceiver did `stripeEvent.Account.Equals(_connectAccountId)`,
        // which threw a NullReferenceException for events with no source account (e.g. some
        // platform-level triggered events). Defensively: an account-less event never belongs to a
        // Connect deploy, and we only match a configured (non-empty) connected account.
        public override bool EventBelongsToThisDeploy(string? eventAccountId) =>
            !string.IsNullOrEmpty(eventAccountId) && eventAccountId.Equals(_connectAccountId, StringComparison.Ordinal);
    }
}
