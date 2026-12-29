using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Contracts.Services.IdP;
using MyHub.VideoHosting.DTOs;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Utils;
using Microsoft.AspNetCore.Mvc;
using Stripe;
using Stripe.Checkout;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    // Authorizes on the VALIDATED JwtBearer(stac) principal (signature/issuer/audience/lifetime checked
    // by the middleware). Previously gated on the Identity cookie while deriving the user from an
    // UNVALIDATED ReadJwtToken(stac) email claim — a forged stac could open a checkout against another
    // user's Stripe customer (IDOR, billing). Also fixes /subscribe 401-while-logged-in: the SPA holds
    // the stac, which this scheme accepts directly (no separate cookie needed).
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class StripeCheckoutController : ControllerBase
    {
        private readonly IConfiguration _configuration;
        private readonly ILogger<StripeProductsController> _logger;
        private readonly ICheckoutService _checkoutService;
        private readonly JwtSecurityTokenHandler _tokenHandler;
        private readonly IMyHubUserManager _userManager;
        private readonly IUsersService _usersService;
        private readonly IAddressService _addressService;

        private readonly IStripeProductsService _stripeProducts;
        private readonly IContentPriceRepository _contentPriceRepo;

        public StripeCheckoutController(IConfiguration configuration, ILogger<StripeProductsController> logger,
            ICheckoutService checkoutService, IMyHubUserManager userManager, IUsersService usersService, IAddressService addressService,
            IStripeProductsService stripeProducts, IContentPriceRepository contentPriceRepo)
        {
            _configuration = configuration;
            _logger = logger;
            _usersService = usersService;
            _checkoutService = checkoutService;
            _userManager = userManager;
            _tokenHandler = new JwtSecurityTokenHandler();
            _addressService = addressService;
            _stripeProducts = stripeProducts;
            _contentPriceRepo = contentPriceRepo;
        }

        [HttpPost("CreateSession")]
        public async Task<IActionResult> CreateCheckoutSession([FromBody] StripeCreateSessionRequestDto dto)
        {
            if (!_checkoutService.PaymentsEnabled)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not enabled for this deployment");
            try
            {
                // Email from the VALIDATED principal (mapped from the stac's email claim), not a parse.
                var email = User.FindFirstValue(ClaimTypes.Email);
                if (!string.IsNullOrWhiteSpace(email))
                {
                    var user = await _userManager.FindByEmailAsync(email);

                    if (user?.StripeCustomerId == null) throw new InvalidDataException($"User with email {user?.UserEmail} has no StripeCustomerID set!");

                    var datesActive = user.SubscriptionStartDateUTC < DateTime.UtcNow && user.SubscriptionEndDateUTC > DateTime.UtcNow;
                    var userHasSubscription = await _checkoutService.HasUserActiveSubscription(user.StripeCustomerId);
                    if (string.IsNullOrWhiteSpace(dto.PriceId)) return BadRequest("PriceId is required");
                    var isUserWithinCoolingOffPeriod = _usersService.HasUserAScheduledSubscription(user.HangfireJobId);
                    _logger.LogInformation($"User: {user.StripeCustomerId} has requested to create a new Checkout session where datesActive: {datesActive}, userHasSubscription: {userHasSubscription}, and isUserWithinCoolingOffPeriod: {isUserWithinCoolingOffPeriod}");

                    // User has an ongoing subscription
                    if (datesActive && userHasSubscription && !isUserWithinCoolingOffPeriod)
                    {
                        return StatusCode(409, "User already has an active subscription");
                    }
                    // User has a subscription scheduled for the future
                    else if (!datesActive && !userHasSubscription && isUserWithinCoolingOffPeriod)
                    {
                        return StatusCode(423, "User has a future scheduled subscription");
                    }
                    // User has no subscription, either ongoing or scheduled
                    else if (!datesActive && !userHasSubscription && !isUserWithinCoolingOffPeriod)
                    {
                        dto.Address.Country = "Polska";
                        var invoiceAddress = new InvoiceAddressDto(dto.Address.Id, dto.Address.FirstName, dto.Address.LastName,
                            dto.Address.Street, dto.Address.HouseNo, dto.Address.AppartmentNo,
                            dto.Address.PostCode, dto.Address.City, dto.Address.Country, user.Id.ToString());
                        var res = await _addressService.UpsertAddress(invoiceAddress);

                        if (res != 1)
                        {
                            return StatusCode(400, $"New address for user: {user.UserEmail} has not been added, result of upsert operation was different than 1");
                        }

                        var sessionUrl = await _checkoutService.CreateNewSession(dto.PriceId, user.StripeCustomerId, dto.HasDeclinedCoolingOffPeriod,
                            UiCultures.Requested(HttpContext));
                        return Ok(new StripeCreateSessionResponseDto(sessionUrl));
                    }
                    // Stripe shows an ACTIVE subscription but our local dates say inactive: a missed or
                    // failed renewal grant (the dahlia period regression left users on -infinity dates).
                    // Self-heal by back-filling from the live subscription instead of the "edge case" 400
                    // that locked the user out — and this makes the system resilient to any future missed
                    // grant webhook.
                    else if (!datesActive && userHasSubscription)
                    {
                        var reconciled = await _checkoutService.ReconcileSubscriptionDatesFromStripe(user.StripeCustomerId);
                        if (reconciled)
                        {
                            _logger.LogWarning($"Reconciled a missing subscription grant for {user.UserEmail} (customer {user.StripeCustomerId}) from live Stripe state during a checkout attempt.");
                            return StatusCode(409, "User already has an active subscription");
                        }
                        return StatusCode(400, $"Stripe reports an active subscription for {user.UserEmail} but the billing period could not be reconciled; please investigate.");
                    }
                    else
                    {
                        return StatusCode(400, "Some edge case occured, please investigate");
                    }
                }
                return BadRequest("Invalid access token used, log in again");
            }
            catch (StripeException ex)
            {
                return StripeError(ex);
            }
            catch (Exception ex)
            {
                return UnexpectedError(ex);
            }
        }

        // ⚠ BILLING-REVIEW: one-time content purchase. Independent of subscription state (lifetime
        // access) — no subscription/cooling-off checks. The completed checkout grants an Entitlement
        // (StripeMessageReceiver), keyed off the ContentPrice mapped to dto.PriceId.
        [HttpPost("CreateContentSession")]
        public async Task<IActionResult> CreateContentCheckoutSession([FromBody] ContentCheckoutRequestDto dto)
        {
            if (!_checkoutService.PaymentsEnabled)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not enabled for this deployment");
            try
            {
                if (dto == null || string.IsNullOrWhiteSpace(dto.PriceId)) return BadRequest("PriceId is required");
                // Email from the VALIDATED principal (mapped from the stac's email claim), not a parse.
                var email = User.FindFirstValue(ClaimTypes.Email);
                if (!string.IsNullOrWhiteSpace(email))
                {
                    var user = await _userManager.FindByEmailAsync(email);

                    if (user?.StripeCustomerId == null) throw new InvalidDataException($"User with email {user?.UserEmail} has no StripeCustomerID set!");

                    // Buy-time reconciliation: a price deactivated in the Stripe panel leaves the local
                    // ContentPrice Active=true — a dead buy button (click, no charge). Verify with Stripe
                    // BEFORE opening checkout; if it's inactive, flip the local flag (so tiles stop
                    // advertising it) and refuse. No generic catch swallows this — GetPriceById throwing a
                    // StripeException is handled by the outer catch and surfaced.
                    var livePrice = await _stripeProducts.GetPriceById(dto.PriceId);
                    if (livePrice == null || livePrice.IsActive != true)
                    {
                        await _contentPriceRepo.DeactivateByStripePriceId(dto.PriceId);
                        _logger.LogWarning("Refused checkout for price {PriceId}: Stripe reports it inactive; local ContentPrice deactivated.", dto.PriceId);
                        return Conflict("This price is no longer available.");
                    }

                    var sessionUrl = await _checkoutService.CreateOneTimeContentCheckout(dto.PriceId, user.StripeCustomerId, dto.WaiverAccepted);
                    return Ok(new StripeCreateSessionResponseDto(sessionUrl));
                }
                return BadRequest("Invalid access token used, log in again");
            }
            catch (StripeException ex)
            {
                return StripeError(ex);
            }
            catch (Exception ex)
            {
                return UnexpectedError(ex);
            }
        }

        [HttpGet("Status")]
        public async Task<ActionResult<bool>> CheckSessionStatus([FromQuery] string sessionId)
        {
            if (!_checkoutService.PaymentsEnabled)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not enabled for this deployment");
            try
            {
                var res = await _checkoutService.IsSessionPaymentPaid(sessionId);
                return Ok(res);
            }
            catch(StripeException ex)
            {
                return StripeError(ex);
            }
            catch(Exception ex)
            {
                return UnexpectedError(ex);
            }
        }

        // KAN-149: the exception (message, Stripe error, stack) goes to the log only. The caller gets a
        // generic message plus the traceId to quote back; status codes are unchanged (400 Stripe, 500 other).
        public const string StripeErrorMessage = "The payment provider could not process the request.";
        public const string UnexpectedErrorMessage = "An unexpected error occurred.";

        private ObjectResult StripeError(StripeException ex)
        {
            var traceId = ExceptionHandlingExtensions.TraceIdFor(HttpContext);
            _logger.LogError(ex, "Stripe error (traceId {TraceId})", traceId);
            return new ObjectResult($"{StripeErrorMessage} Trace id: {traceId}") { StatusCode = StatusCodes.Status400BadRequest };
        }

        private ObjectResult UnexpectedError(Exception ex)
        {
            var traceId = ExceptionHandlingExtensions.TraceIdFor(HttpContext);
            _logger.LogError(ex, "Unexpected error (traceId {TraceId})", traceId);
            return new ObjectResult($"{UnexpectedErrorMessage} Trace id: {traceId}") { StatusCode = StatusCodes.Status500InternalServerError };
        }
    }
}
