using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.DTOs;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services.Stripe;
using MyHub.VideoHosting.DTOs.Stripe;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Stripe;
using System.Runtime.CompilerServices;

namespace MyHub.VideoHosting.API.Controllers
{
    [Route("[controller]")]
    [ApiController]
    [RequireSpaOrigin]
    public class StripeProductsController : ControllerBase
    {
        private readonly IStripeProductsService _stripeProductsService;
        private readonly ISubscriptionPlanService _subscriptionPlanService;
        private readonly ICheckoutService _checkoutService;
        private readonly IConfiguration _configuration;
        private readonly ILogger<StripeProductsController> _logger;

        public StripeProductsController(IStripeProductsService stripeProductsService, ISubscriptionPlanService subscriptionPlanService, ICheckoutService checkoutService, IConfiguration configuration, ILogger<StripeProductsController> logger)
        {
            _stripeProductsService = stripeProductsService;
            _subscriptionPlanService = subscriptionPlanService;
            _checkoutService = checkoutService;
            _configuration = configuration;
            _logger = logger;
        }

        // D1 (minimal): the product/price endpoints hit Stripe directly (they bypass IPaymentProvider),
        // so under PaymentMode.None (NullPaymentProvider) they must not run. Mirror StripeCheckoutController.
        private ObjectResult? PaymentsDisabled() =>
            _checkoutService.PaymentsEnabled ? null : StatusCode(StatusCodes.Status503ServiceUnavailable, "Payments are not enabled for this deployment");

        #region Products

        [HttpGet("HasAnyProduct")]
        public async Task<ActionResult<bool>> HasAnyProduct()
        {
            return await _subscriptionPlanService.HasAnyProduct();
        }

        [HttpPost("UpsertSubscriptionPlan")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "ADMIN,admin")]
        public async Task<ActionResult<SubscriptionPlanDto>> UpsertSubscriptionPlan([FromBody]StripeProductCreationDto model)
        {
                var disabled = PaymentsDisabled(); if (disabled != null) return disabled;
                if (string.IsNullOrWhiteSpace(model.Name)) return BadRequest("Name cannot be empty string");
                if (string.IsNullOrWhiteSpace(model.Description)) return BadRequest("Description cannot be an empty string");
                var res = await _stripeProductsService.UpsertStripeProduct(model.Name, model.Description);
                return Ok(res);
        }

        [HttpDelete("DeleteSubscriptionPlan")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "ADMIN,admin")]
        public async Task<IActionResult> DeleteSubscriptionPlan(string stripeProductId)
        {
            var disabled = PaymentsDisabled(); if (disabled != null) return disabled;
            await _stripeProductsService.DeleteStripeProduct(stripeProductId);
            await _subscriptionPlanService.DeleteSubscriptionPlan(stripeProductId);
            return NoContent();
        }

        [HttpGet("FetchSubscriptionPlan")]
        public async Task<ActionResult<SubscriptionPlanDto>> GetAllSubscriptionPlan()
        {
            var result = await _subscriptionPlanService.FetchSubscriptionPlan();
            if (result != null)
            {
                // Subscribe dropdown = active RECURRING plans only. One-time content prices ("Kup dostęp")
                // live on the same Stripe product, so without the RecurringInterval filter they'd show up
                // as bogus "subscription" options (the "multiple prices for one subscription" symptom).
                result.Prices = (await _stripeProductsService.GetStripePrices(result.Id))
                    .Where(p => p.IsActive == true && !string.IsNullOrEmpty(p.RecurringInterval)).ToList();
            }
            return Ok(result);
        }

        #endregion

        #region prices

        [HttpPost("CreateStripePrice")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "ADMIN,admin")]
        public async Task<ActionResult<PriceDto>> CreateStripePrice([FromBody] StripePriceCreationDto model)
        {
            var disabled = PaymentsDisabled(); if (disabled != null) return disabled;
            if (string.IsNullOrWhiteSpace(model.StripeProductId)) return BadRequest($"StripeProductId cannot be empty");
            if (model.UnitAmount <= 0) return BadRequest($"Amount has to be greater than 0");
            if (string.IsNullOrWhiteSpace(model.CurrencyCode) || model.CurrencyCode.Length != 3) return BadRequest($"Currency Code has to be three letter long : https://stripe.com/docs/currencies");
            // Sub-minimum amounts are refused on the RAW endpoint too, and before the OneTime branch, so
            // both price shapes are covered: a recurring plan priced under the floor fails at the buyer's
            // first invoice exactly like a one-time price fails at checkout.
            if (StripeMinimumChargePolicy.IsBelowMinimum(model.UnitAmount, model.CurrencyCode))
                return BadRequest(new
                {
                    code = StripeMinimumChargePolicy.BelowMinimumCode,
                    message = StripeMinimumChargePolicy.DescribeMinimum(model.CurrencyCode)
                });
            // ⚠ BILLING-REVIEW: one-time content price is a SEPARATE path from the recurring price.
            if (model.OneTime)
            {
                if (model.TargetId == System.Guid.Empty) return BadRequest("TargetId is required for a one-time content price");
                try
                {
                    var oneTime = await _stripeProductsService.CreateOneTimeContentPrice(model.StripeProductId, model.CurrencyCode, model.UnitAmount, model.TargetType, model.TargetId);
                    return Ok(oneTime);
                }
                catch (System.InvalidOperationException ex) // e.g. an active price already exists for the target
                {
                    return BadRequest(ex.Message);
                }
            }
            var res = await _stripeProductsService.CreateStripePrice(model.StripeProductId, model.CurrencyCode, model.UnitAmount);
            return Ok(res);
        }

        [HttpGet("GetAllPrices")]
        public async Task<ActionResult<IEnumerable<PriceDto>>> GetAll([FromQuery] string productId)
        {
            if (string.IsNullOrWhiteSpace(productId)) return BadRequest("productId is required");
            var res = (await _stripeProductsService.GetStripePrices(productId))
                .Where(p => p.IsActive == true);
            return Ok(res);
        }


        [HttpPut("TogglePriceState")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = "ADMIN,admin")]
        public async Task<ActionResult<PriceDto>> DeactivateStripePrice([FromQuery] string priceId)
        {
            var disabled = PaymentsDisabled(); if (disabled != null) return disabled;
            if (string.IsNullOrWhiteSpace(priceId)) return BadRequest("PriceId cannot be empty");
            var res = await _stripeProductsService.TogglePriceState(priceId);
            return Ok(res);
        }

        #endregion
    }
}
