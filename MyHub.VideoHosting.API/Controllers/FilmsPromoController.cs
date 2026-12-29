using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.About;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>Admin: mark/unmark a film as an /about promo video. The mutation is funnelled through
    /// AboutPromoService (the single mutation point for AboutPromoVideos).</summary>
    [Route("Films")]
    [ApiController]
    [RequireSpaOrigin]
    public class FilmsPromoController : ControllerBase
    {
        private const string AdminRoles = "admin,ADMIN";
        private readonly IAboutPromoService _promo;

        public FilmsPromoController(IAboutPromoService promo) => _promo = promo;

        [HttpPut("{id:guid}/promo")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]
        public async Task<IActionResult> SetPromo(Guid id, [FromBody] SetPromoRequest body)
        {
            if (body == null) return BadRequest("Request body is required");
            var outcome = await _promo.SetPromoAsync(id, body.IsPromo);
            return outcome switch
            {
                PromoSetOutcome.Ok => NoContent(),
                PromoSetOutcome.NotFound => NotFound("Video not found"),
                PromoSetOutcome.PriceConflict => Conflict("This film has an active one-time price, so it cannot be an /about promo. Remove the price first."),
                PromoSetOutcome.FormatNotEligible => Conflict("This is a VR film, which can't play inline in the /about carousel, so it can't be an /about promo."),
                _ => StatusCode(500),
            };
        }
    }
}
