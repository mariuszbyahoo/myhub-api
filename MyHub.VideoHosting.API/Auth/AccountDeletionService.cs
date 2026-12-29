using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.Contracts.Services.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Infrastructure.Stripe;
using Hangfire;
using Stripe;

namespace MyHub.VideoHosting.API.Auth
{
    /// <summary>
    /// KAN-239 (RR-API-17): the server side of "delete my account" behind
    /// <c>POST /account/manage/delete</c>.
    /// The caller has already verified the password; signing out and clearing cookies stays with the caller.
    /// </summary>
    public interface IAccountDeletionService
    {
        /// <summary>
        /// Deletes the pending cooling-off Hangfire job, cancels the user's Stripe subscriptions and deletes the Stripe
        /// customer (best effort, logged), refunds a not-yet-started subscription order, deletes every refresh token,
        /// then deletes the user. Throws when the Identity delete fails.
        /// </summary>
        Task DeleteAsync(MyHubUserDto user);
    }

    public sealed class AccountDeletionService : IAccountDeletionService
    {
        private readonly IMyHubUserManager _users;
        private readonly IRefreshTokenService _refreshTokens;
        private readonly IConnectAccountsService _connectAccounts;
        private readonly ICheckoutService _checkout;
        private readonly IBackgroundJobClient _jobs;
        private readonly string _stripeApiSecretKey;
        private readonly ILogger<AccountDeletionService> _logger;

        public AccountDeletionService(
            IMyHubUserManager users,
            IRefreshTokenService refreshTokens,
            IConnectAccountsService connectAccounts,
            ICheckoutService checkout,
            IBackgroundJobClient jobs,
            StripeSecretKeyWrapper stripeSecretKey,
            ILogger<AccountDeletionService> logger)
        {
            _users = users;
            _refreshTokens = refreshTokens;
            _connectAccounts = connectAccounts;
            _checkout = checkout;
            _jobs = jobs;
            _stripeApiSecretKey = stripeSecretKey.Value;
            _logger = logger;
        }

        public async Task DeleteAsync(MyHubUserDto user)
        {
            if (!string.IsNullOrEmpty(user.HangfireJobId))
                _jobs.Delete(user.HangfireJobId);

            DeleteStripeEntities(user.StripeCustomerId);

            var userId = user.Id.ToString();
            if (user.SubscriptionStartDateUTC > DateTime.UtcNow)
            {
                var refunded = await _checkout.RefundCanceledOrder(userId);
                if (refunded)
                    _logger.LogInformation("User {UserId} (subscription start {SubscriptionStart:o}) deleted their account before the subscription started; a refund has been initiated.",
                        userId, user.SubscriptionStartDateUTC);
                else
                    _logger.LogError("User {UserId} (subscription start {SubscriptionStart:o}) deleted their account before the subscription started, but the refund could not be initiated.",
                        userId, user.SubscriptionStartDateUTC);
            }

            await _refreshTokens.DeleteIssuedRefreshTokens(user.Id);

            var result = await _users.DeleteAsync(user);
            if (!result.Succeeded)
                throw new InvalidOperationException("Unexpected error occurred deleting user.");

            _logger.LogInformation("User with ID '{UserId}' deleted themselves.", userId);
        }

        private void DeleteStripeEntities(string? stripeCustomerId)
        {
            // Without a customer id there is nothing of this user's on Stripe. The guard matters: listing subscriptions
            // with no Customer filter returns EVERY subscription of the account, and the loop below would cancel them all.
            if (string.IsNullOrWhiteSpace(stripeCustomerId)) return;

            StripeConfiguration.ApiKey = _stripeApiSecretKey;
            try
            {
                var requestOptions = GetRequestOptions();
                var subscriptionService = new SubscriptionService();
                var subscriptions = subscriptionService.List(new SubscriptionListOptions { Customer = stripeCustomerId }, requestOptions);
                foreach (var subscription in subscriptions)
                    subscriptionService.Cancel(subscription.Id, new SubscriptionCancelOptions(), requestOptions);

                new CustomerService().Delete(stripeCustomerId, requestOptions: requestOptions);
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, "DeleteStripeEntities failed for Stripe customer {StripeCustomerId}: {StripeError}",
                    stripeCustomerId, ex.StripeError?.Error);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "DeleteStripeEntities failed for Stripe customer {StripeCustomerId}.", stripeCustomerId);
            }
        }

        private RequestOptions? GetRequestOptions()
        {
            var accountId = _connectAccounts.GetConnectedAccountId();
            return string.IsNullOrWhiteSpace(accountId) ? null : new RequestOptions { StripeAccount = accountId };
        }
    }
}
