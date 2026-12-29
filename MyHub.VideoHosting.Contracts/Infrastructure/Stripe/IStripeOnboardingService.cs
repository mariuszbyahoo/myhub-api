using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DTOs.Stripe;

namespace MyHub.VideoHosting.Contracts.Infrastructure.Stripe
{
    public interface IStripeOnboardingService
    {
        /// <summary>
        /// Gets an account's status from Stripe API 
        /// </summary>
        /// <param name="idStoredInDatabase">ID of an account to return it's status</param>
        /// <returns>
        /// object with Success = false, Data = Disconnected and a generic ErrorMessage if the Stripe lookup failed
        /// (the Stripe error is logged, never returned),
        /// or object with Success = true and Data = StripeConnectAccountStatus if an account found
        /// </returns>
        public StripeResultDto<StripeConnectAccountStatus> GetAccountStatus(string idStoredInDatabase);

        /// <summary>
        /// Generates an Onboarding link for a new connect account and returns an IStripeResult with IAccountCreationResult
        /// </summary>
        /// <returns>If no exceptions occur = IStripeResult with Success = true, a new account's Id in Data.AccountOnboardingUrl and Success = true
        /// otherwise, returns IStripeResult with Success = false and a generic ErrorMessage (no exception detail). </returns>
        public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink();

        /// <summary>
        /// Generates an Onboarding link for an existing connect account and returns an IStripeResult with an IAccountCreationResult
        /// </summary>
        /// <param name="existingAccountId">An existing connect account's Id</param>
        /// <returns>If no exceptions occur = IStripeResult with Success = true, a new account's Id in Data.AccountOnboardingUrl and Success = true
        /// otherwise, returns IStripeResult with Success = false and a generic ErrorMessage (no exception detail). </returns>
        public StripeResultDto<AccountCreationResultDto> GenerateConnectAccountLink(string existingAccountId);

    }
}
