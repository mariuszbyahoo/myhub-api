using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.API.Auth;
using MyHub.VideoHosting.Contracts.Payments;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>Admin: set a video's access state. The ONLY endpoint that changes IsPublic /
    /// IncludedInSubscription / FreeForRegistered / price activation. The body carries one of four valid states (the invalid
    /// state has no representation), so the invariant can't be violated by request.</summary>
    [Route("Films")]
    [ApiController]
    [RequireSpaOrigin]
    public class FilmsAccessController : ControllerBase
    {
        private readonly IAccessService _access;
        private readonly ILogger<FilmsAccessController> _logger;
        private readonly ICreatorRepository _creators;
        private readonly IAuthorizationService _authorization;
        private readonly IFilmsRepository _films;

        /// <summary>Machine-readable code for a creator asking for a priced state (or touching a priced film).</summary>
        public const string CreatorPriceForbiddenCode = "creator_price_forbidden";

        public FilmsAccessController(IAccessService access, ILogger<FilmsAccessController> logger,
            ICreatorRepository creators, IAuthorizationService authorization, IFilmsRepository films)
        {
            _access = access;
            _logger = logger;
            _creators = creators;
            _authorization = authorization;
            _films = films;
        }

        [HttpPut("{id:guid}/access")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = RoleNames.FilmManagers)]
        public async Task<IActionResult> SetAccess(Guid id, [FromBody] SetAccessRequest body)
        {
            if (body == null) return BadRequest("Request body is required");
            var denied = await this.GuardFilmManagementAsync(id, _creators, _authorization);
            if (denied != null) return denied;
            // A creator publishes (Free / Subscribe / free-for-registered) but never touches payments: the priced
            // states create a Stripe price, and leaving a priced state deactivates one — both are Stripe writes.
            if (!RoleClaims.IsAdmin(User))
            {
                var priced = body.State is AccessState.Vod or AccessState.SubscribeOrVod;
                var current = await _films.GetVideoMetadata(id);
                if (priced || body.OneTimePrice != null || current?.HasOneTimePrice == true)
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        code = CreatorPriceForbiddenCode,
                        message = "One-time prices are managed by an administrator."
                    });
            }
            try
            {
                var outcome = await _access.SetAccessAsync(id, body.State, body.OneTimePrice, body.FreeForRegistered);
                return outcome switch
                {
                    AccessSetOutcome.Ok => NoContent(),
                    AccessSetOutcome.NotFound => NotFound("Video not found"),
                    AccessSetOutcome.PriceRequired => BadRequest("This state requires a one-time price (amount + currency), and payments must be configured."),
                    AccessSetOutcome.PromoConflict => Conflict("This film is an /about promo, so it cannot be given a one-time price. Unmark it as promo first."),
                    // Machine-readable code (the panel switches on body.code) plus the applicable floor, so
                    // the admin is told what to type instead of meeting a raw Stripe string as the buyer.
                    AccessSetOutcome.PriceBelowStripeMinimum => BadRequest(new
                    {
                        code = StripeMinimumChargePolicy.BelowMinimumCode,
                        message = StripeMinimumChargePolicy.DescribeMinimum(body.OneTimePrice?.Currency)
                    }),
                    _ => StatusCode(500),
                };
            }
            catch (Exception ex)
            {
                // Price creation/deactivation can hit Stripe (e.g. payments disabled). Fail as a clean 400.
                _logger.LogError(ex, "SetAccess failed for video {VideoId} -> {State}", id, body.State);
                return BadRequest($"Could not apply the access change: {ex.Message}");
            }
        }
    }
}
