using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Stripe;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>Exposes the active one-time price that unlocks a video/collection, so the buy-button
    /// knows what to purchase. A price is PUBLIC information (anonymous visitors browsing the library
    /// need it to decide whether to register/buy), so this is anonymous and returns 200 with the price,
    /// or 200 with null when the target isn't individually purchasable ("no price" is a normal state,
    /// not an error — the client reads the body, not the status code).</summary>
    [Route("[controller]")]
    [ApiController]
    public class ContentPricesController : ControllerBase
    {
        private readonly IContentPriceRepository _contentPriceRepo;
        private readonly IStripeProductsService _stripeProductsService;

        public ContentPricesController(IContentPriceRepository contentPriceRepo, IStripeProductsService stripeProductsService)
        {
            _contentPriceRepo = contentPriceRepo;
            _stripeProductsService = stripeProductsService;
        }

        [HttpGet("for")]
        [AllowAnonymous]
        public async Task<ActionResult<ContentPriceInfo>> GetForTarget([FromQuery] ContentTargetType targetType, [FromQuery] Guid targetId)
        {
            if (targetId == Guid.Empty) return BadRequest("targetId is required");
            var res = await _contentPriceRepo.GetActiveForTarget(targetType, targetId);
            // no one-time price -> 200 with literal `null` body (normal state). NOTE: Ok(null) would hit
            // ASP.NET's HttpNoContentOutputFormatter and return 204, which makes the SPA's res.json() throw;
            // Content("null", ...) forces a real 200 the client can JSON-parse to null.
            if (res == null) return Content("null", "application/json");
            // Enrich with the Stripe price amount so the client can render the price (e.g. zł on the tile).
            try
            {
                var price = await _stripeProductsService.GetPriceById(res.StripePriceId);
                res.UnitAmount = price?.UnitAmount;
                res.Currency = price?.Currency;
            }
            catch { /* price lookup is best-effort; the mapping itself is still returned */ }
            return Ok(res);
        }
    }
}
