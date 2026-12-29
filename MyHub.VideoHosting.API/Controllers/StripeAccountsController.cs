using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Stripe;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    [RequireSpaOrigin]
    public class StripeAccountsController : ControllerBase
    {
        private readonly IConnectAccountsService _connectAccountsSrv;
        private readonly IStripeOnboardingService _stripeService;
        private readonly ILogger<StripeAccountsController> _logger;
        private readonly IConfiguration _configuration;
        private readonly IPaymentProvider _paymentProvider;
        private readonly IStripeOnboardingLinkTargets _linkTargets;

        public StripeAccountsController(
            IConnectAccountsService connectAccountsSrv, IStripeOnboardingService stripeService,
            ILogger<StripeAccountsController> logger, IConfiguration configuration, IPaymentProvider paymentProvider,
            IStripeOnboardingLinkTargets linkTargets)
        {
            _connectAccountsSrv = connectAccountsSrv;
            _stripeService = stripeService;
            _logger = logger;
            _configuration = configuration;
            _paymentProvider = paymentProvider;
            _linkTargets = linkTargets;
        }

        [HttpGet("IsSetUp")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<ActionResult<StripeResultDto<StripeConnectAccountStatus>>> IsStripeAccountSetUp()
        {
            // ⚠ BILLING-REVIEW. The Connect onboarding gate only applies in PaymentMode.Connect (a
            // per-creator connected account is required). In Standalone (the deploy owner's own Stripe
            // account) and None, there is NO Connect account to onboard, so report Connected — otherwise
            // the client (AuthContext) would perpetually redirect every admin to a Connect onboarding
            // they can never complete, locking them out of the whole admin UI (upload, editor, pricing).
            if (_paymentProvider.Mode != PaymentMode.Connect)
                return Ok(new StripeResultDto<StripeConnectAccountStatus>(true, StripeConnectAccountStatus.Connected, string.Empty));

            StripeResultDto<StripeConnectAccountStatus> result = new StripeResultDto<StripeConnectAccountStatus>(true, StripeConnectAccountStatus.Disconnected, "account_missing");
            var idStoredInDatabase = _connectAccountsSrv.GetConnectedAccountId();
            if (!string.IsNullOrWhiteSpace(idStoredInDatabase))
            {
                var olderThanMinute = await _connectAccountsSrv.CanBeQueriedOnStripe(idStoredInDatabase);
                if (olderThanMinute) result = _stripeService.GetAccountStatus(idStoredInDatabase);
                else 
                { 
                    result.Data = StripeConnectAccountStatus.PendingSave;
                    result.Success = true;
                    result.ErrorMessage = "An account has been recently submitted, check at least one minute after creating";
                }
            }
            return Ok(result);
        }

        // Only for links that already point here: sends the browser to the SPA's refresh route, where the admin asks for
        // a new link (POST onboarding-link). Creates nothing, so it needs no sign-in; the SPA route does.
        [HttpGet("OnboardingRefresh")]
        [AllowAnonymous]
        public IActionResult RefreshOnboarding() => Redirect(_linkTargets.RefreshUrl);

        public const string StripeIntegrationCode = "stripe_integration";
        public const string NotApplicableCode = "not_applicable";

        /// <summary>
        /// KAN-227 (RR-API-18): JSON replacement for the StripeOnboarding Razor page's POST "connect" handler.
        /// Returns 200 <c>{ url }</c>; the SPA navigates there itself. Only meaningful in PaymentMode.Connect —
        /// other modes have no Connect account to onboard and get 409 <c>not_applicable</c> (mirrors IsSetUp).
        /// If an account id is already stored, a link for THAT account is returned (resume onboarding) instead
        /// of creating another Stripe account, matching the Razor page's Restricted branch. A Stripe failure
        /// answers 502 ProblemDetails <c>stripe_integration</c> without any Stripe error detail.
        /// </summary>
        [HttpPost("onboarding-link")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "admin,ADMIN")]
        public async Task<IActionResult> CreateOnboardingLink()
        {
            if (_paymentProvider.Mode != PaymentMode.Connect)
                return CodedProblem(StatusCodes.Status409Conflict, NotApplicableCode, "Stripe Connect onboarding is not applicable in this payment mode.");

            var storedAccountId = _connectAccountsSrv.GetConnectedAccountId();
            var linkResult = string.IsNullOrWhiteSpace(storedAccountId)
                ? _stripeService.GenerateConnectAccountLink()
                : _stripeService.GenerateConnectAccountLink(storedAccountId);

            if (linkResult == null || !linkResult.Success || string.IsNullOrWhiteSpace(linkResult.Data?.AccountOnboardingUrl))
            {
                _logger.LogError("Generating a Stripe Connect onboarding link failed: {ErrorMessage}", linkResult?.ErrorMessage);
                return CodedProblem(StatusCodes.Status502BadGateway, StripeIntegrationCode, "Could not generate the Stripe onboarding link.");
            }

            await _connectAccountsSrv.EnsureSaved(linkResult.Data.AccountId);
            return Ok(new OnboardingLinkResponse(linkResult.Data.AccountOnboardingUrl));
        }

        private ObjectResult CodedProblem(int status, string code, string title)
        {
            var problem = new ProblemDetails { Status = status, Title = title };
            problem.Extensions["code"] = code;
            problem.Extensions["traceId"] = Composition.ExceptionHandlingExtensions.TraceIdFor(HttpContext);
            return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
        }

        public sealed record OnboardingLinkResponse(string Url);
    }
}
