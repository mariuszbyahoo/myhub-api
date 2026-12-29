using System.Diagnostics;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Stripe;

namespace MyHub.VideoHosting.Infrastructure.Stripe
{
    public class StripeOnboardingService : IStripeOnboardingService
    {
        // KAN-149: the ErrorMessage of a failed link generation reaches the caller (StripeAccountsController,
        // the onboarding page), so it carries no exception detail — the catch logs the exception instead.
        public const string OnboardingLinkErrorMessage = "Could not generate the Stripe onboarding link.";

        // KAN-209: same rule for a failed account lookup — the DTO reaches /StripeAccounts/IsSetUp and the
        // StripeOnboarding page, so it carries this fixed text; the Stripe error is logged by its ids only.
        public const string AccountStatusErrorMessage = "Could not read the Stripe account status.";

        private readonly IConfiguration _configuration;
        private readonly ILogger<StripeOnboardingService> _logger;
        private readonly string _stripeSecretAPIKey;
        private readonly string _clientUrl;
        private readonly IStripeOnboardingLinkTargets? _linkTargets;

        /// <param name="linkTargets">RR-API-20: the API registers its account link builder here, so refresh_url is the
        /// SPA's onboarding-refresh route. When absent, refresh_url keeps the KAN-225 target (first ClientUrl origin + /stripeOnboardingReturn).</param>
        public StripeOnboardingService(IConfiguration configuration, ILogger<StripeOnboardingService> logger, StripeSecretKeyWrapper wrapper,
            IStripeOnboardingLinkTargets? linkTargets = null)
        {
            _linkTargets = linkTargets;
            _configuration = configuration;
            _logger = logger;
            var _wrapper = wrapper;
            _stripeSecretAPIKey = _wrapper.Value;
            _clientUrl = _configuration.GetValue<string>("ClientUrl");
        }

        public StripeResultDto<StripeConnectAccountStatus> GetAccountStatus(string idStoredInDatabase)
        {
            StripeConfiguration.ApiKey = _stripeSecretAPIKey;
            var status = StripeConnectAccountStatus.Disconnected;
            var stripeAccountResponse = GetStripeAccount(idStoredInDatabase);
            if (!stripeAccountResponse.Success)
            {
                // KAN-209: a failed lookup is a failure (Success = false), status stays Disconnected and the
                // message is generic — GetStripeAccount already logged the Stripe error ids.
                return new StripeResultDto<StripeConnectAccountStatus>(false, status, AccountStatusErrorMessage);
            }

            var stripeAccount = stripeAccountResponse.Data;

            if (stripeAccount != null)
            {
                if (stripeAccount.Capabilities != null &&
                   stripeAccount.Capabilities.CardPayments != null && stripeAccount.Capabilities.CardPayments.Equals("active") &&
                   stripeAccount.Capabilities.Transfers != null && stripeAccount.Capabilities.Transfers.Equals("active"))
                {
                    if (stripeAccount.Requirements != null &&
                       (stripeAccount.Requirements.PastDue == null || !stripeAccount.Requirements.PastDue.Any()))
                    {
                        status = StripeConnectAccountStatus.Connected;
                    }
                    else
                    {
                        status = StripeConnectAccountStatus.Restricted;
                    }
                }
                else if (stripeAccount.Capabilities != null && !stripeAccount.DetailsSubmitted)
                {
                    status = StripeConnectAccountStatus.Restricted;
                }
            }
            var result = new StripeResultDto<StripeConnectAccountStatus>(true, status, string.Empty);
            _logger.LogInformation($"IStripeService.GetAccountStatus(string idStoredInDatabase) called, returned: {JsonConvert.SerializeObject(result)}");
            return result;
        }

        public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink()
        {
            try
            {
                StripeConfiguration.ApiKey = _stripeSecretAPIKey;

                // Prefill all of the legal info here:
                var accountOptions = new AccountCreateOptions { Type = "standard" };
                var accountSrv = new AccountService();
                var accountResponse = CreateStripeAccount(accountOptions);
                if (!accountResponse.Success)
                {
                    // KAN-209: CreateStripeAccount already logged the Stripe error ids; the caller gets the
                    // same fixed message as a failed link generation.
                    return new StripeResultDto<AccountCreationResultDto>(false, null, OnboardingLinkErrorMessage);
                }

                var account = accountResponse.Data;

                var link = GenerateLink(account.Id);
                var result = new StripeResultDto<AccountCreationResultDto>(true, new AccountCreationResultDto(link.Url, accountResponse.Data.Id), string.Empty);
                _logger.LogInformation($"IStripeService.GenerateConnectAccountLink() called, returned: {JsonConvert.SerializeObject(result)}");
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in GenerateConnectAccountLink()");
                return new StripeResultDto<AccountCreationResultDto>(false, null, OnboardingLinkErrorMessage);
            };
        }

        public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink(string existingAccountId)
        {
            try
            {
                StripeConfiguration.ApiKey = _stripeSecretAPIKey;

                var link = GenerateLink(existingAccountId);
                var result = new StripeResultDto<AccountCreationResultDto>(true, new AccountCreationResultDto(link.Url, existingAccountId), string.Empty);
                _logger.LogInformation($"IStripeService.GenerateConnectAccountLink(string existingAccountId) called, returned: {JsonConvert.SerializeObject(result)}");
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error occurred in GenerateConnectAccountLink(existingAccountId)");
                return new StripeResultDto<AccountCreationResultDto>(false, null, OnboardingLinkErrorMessage);
            }
        }

        #region private methods

        /// <summary>
        /// First origin of a comma/semicolon-separated origin list (the ClientUrl CORS list), without a trailing
        /// slash — the same rule SectionRenderer / EntryNoticeRenderer / CtaLinkResolver apply.
        /// </summary>
        private static string FirstOrigin(string? origins)
            => ((origins ?? string.Empty)
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault() ?? string.Empty)
                .TrimEnd('/');

        /// <summary>
        /// Generates a connect account's onboarding link for an account
        /// </summary>
        /// <param name="accountId">accountId</param>
        /// <returns>Object from Stripe SDK</returns>
        private AccountLink GenerateLink(string accountId)
        {
            // Stripe opens refresh_url with a plain GET, so it must be an SPA page and never an endpoint that creates
            // a link: the page asks for one with a CSRF-protected POST. Without registered targets it is the
            // onboarding-return page (KAN-225), where the SPA re-checks the account status.
            // ReturnUrl uses the first origin of ClientUrl, which may be a comma/semicolon CORS origin list.
            var onboardingReturnUrl = $"{FirstOrigin(_clientUrl)}/stripeOnboardingReturn";
            var linkOptions = new AccountLinkCreateOptions
            {
                Account = accountId,
                RefreshUrl = _linkTargets?.RefreshUrl ?? onboardingReturnUrl,
                ReturnUrl = onboardingReturnUrl,
                Type = "account_onboarding",
            };
            var accountLinkSrv = new AccountLinkService();
            return accountLinkSrv.Create(linkOptions);
        }

        /// <summary>
        /// Gets a Stripe account, or an object with null as Data if none found in Stripe's API
        /// </summary>
        /// <param name="accountId">Id of an account you're looking for</param>
        /// <returns>
        /// IStripeResult with an account as data and Success = true if everything was ok or,
        /// IStripeResult with Success = false and a generic ErrorMessage if the lookup failed (KAN-209: the
        /// Stripe error is logged by type/code/request id, never copied into the result)
        /// </returns>
        private StripeResultDto<Account> GetStripeAccount(string accountId)
        {
            try
            {
                var service = new AccountService();
                var account = service.Get(accountId);
                return new StripeResultDto<Account>(true, account, string.Empty);
            }
            catch (StripeException ex)
            {
                LogStripeError(ex, "Stripe account lookup failed", accountId);
                return new StripeResultDto<Account>(false, null, AccountStatusErrorMessage);
            }
        }

        /// <summary>
        /// Creates an account using Stripe API and then returns it within a StripeResult.
        /// If StripeException occurs, then returns a StripeResult with Success = false and
        /// a generic ErrorMessage (KAN-209: the Stripe error is logged by its ids only)
        /// </summary>
        /// <param name="options"></param>
        /// <returns></returns>
        private StripeResultDto<Account> CreateStripeAccount(AccountCreateOptions options)
        {
            try
            {
                var service = new AccountService();
                var account = service.Create(options);
                return new StripeResultDto<Account>(true, account, string.Empty);
            }
            catch (StripeException ex)
            {
                LogStripeError(ex, "Stripe account creation failed", accountId: null);
                return new StripeResultDto<Account>(false, null, OnboardingLinkErrorMessage);
            }
        }

        /// <summary>
        /// KAN-209: logs a Stripe failure by identifiers only — error type/code, HTTP status, Stripe request id,
        /// the account id and the trace id — never Stripe's free-text message, which can echo request data.
        /// </summary>
        private void LogStripeError(StripeException ex, string operation, string? accountId)
        {
            _logger.LogError(
                "{Operation}: account {AccountId}, Stripe error type {StripeErrorType}, code {StripeErrorCode}, " +
                "HTTP {HttpStatusCode}, Stripe request id {StripeRequestId}, traceId {TraceId}",
                operation, accountId, ex.StripeError?.Type, ex.StripeError?.Code, (int)ex.HttpStatusCode,
                ex.StripeResponse?.RequestId, Activity.Current?.Id);
        }
        #endregion
    }
}
