using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Security.Claims;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// DeoVR launch handoff (reconciled to R2/Worker/HMAC — no Bunny/adult/trailer).
    ///   GET /api/videos/{id}/deovr-launch      — access decided by the SAME IContentAccessResolver as 2D
    ///                                            (a promo-marked VR film is anonymous-playable); returns
    ///                                            { deovrJsonUrl, deeplinkUrl, expiresAt }.
    ///   GET /api/videos/{id}/deovr-descriptor  — called by the DeoVR app (no cookie); gated by the
    ///                                            short-lived stateless HMAC launch token in the query.
    /// </summary>
    [Route("api/videos")]
    [ApiController]
    public class DeoVRController : ControllerBase
    {
        private readonly IDeoVRService _deoVR;
        private readonly IContentAccessResolver _access;
        private readonly IFilmsRepository _films;
        private readonly string _publicApiBaseUrl;
        private readonly ILogger<DeoVRController> _logger;

        public DeoVRController(
            IDeoVRService deoVR,
            IContentAccessResolver access,
            IFilmsRepository films,
            IConfiguration configuration,
            ILogger<DeoVRController> logger)
        {
            _deoVR = deoVR;
            _access = access;
            _films = films;
            // Explicit override if set, else the API's own public base (ApiUrl — the JWT issuer, set in
            // every environment) so the descriptor URL is correct without a new production config key.
            _publicApiBaseUrl = (configuration.GetValue<string>("DeoVR:PublicApiBaseUrl")
                ?? configuration.GetValue<string>("ApiUrl"))?.TrimEnd('/')
                ?? throw new InvalidOperationException("DeoVR:PublicApiBaseUrl or ApiUrl configuration is required");
            _logger = logger;
        }

        [HttpGet("{filmId:guid}/deovr-launch")]
        [AllowAnonymous]
        public async Task<IActionResult> GetDeoVRLaunch(Guid filmId)
        {
            var meta = await _films.GetVideoMetadata(filmId);
            if (meta == null) return NotFound();

            // Authenticate the stac JWT if present (anonymous callers get a null id), exactly as
            // PlaybackController does — access is then decided by the single authoritative resolver, so a
            // promo VR film plays for anyone and a gated one requires admin/subscription/entitlement.
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var userId = auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);

            if (!await _access.CanAccessVideoAsync(userId, filmId, meta.IsPublic, meta.IncludedInSubscription, meta.FreeForRegistered))
            {
                if (string.IsNullOrEmpty(userId) && Request.Cookies.ContainsKey("stac"))
                    return Unauthorized(); // lapsed session -> SPA refreshes and retries
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            var descriptor = await _deoVR.BuildDescriptorAsync(filmId);
            if (descriptor == null)
            {
                _logger.LogWarning("DeoVR launch: film {FilmId} has no playable HLS master", filmId);
                return NotFound("DeoVR playback not available for this film.");
            }

            var (token, expiresAt) = _deoVR.GenerateLaunchToken(filmId);
            var expiresUnix = expiresAt.ToUnixTimeSeconds();
            var deovrJsonUrl = $"{_publicApiBaseUrl}/api/videos/{filmId}/deovr-descriptor?token={token}&expires={expiresUnix}";
            var deeplinkUrl = $"deovr://{deovrJsonUrl}";

            return Ok(new MyHub.VideoHosting.DTOs.DeoVR.DeoVRLaunchDto(deovrJsonUrl, deeplinkUrl, expiresAt));
        }

        [HttpGet("{filmId:guid}/deovr-descriptor")]
        [AllowAnonymous]
        public async Task<IActionResult> GetDeoVRDescriptor(Guid filmId, [FromQuery] string token, [FromQuery] long expires)
        {
            if (string.IsNullOrEmpty(token))
                return BadRequest("token query parameter is required");

            if (!_deoVR.ValidateLaunchToken(filmId, token, expires))
            {
                _logger.LogWarning("DeoVR descriptor: invalid or expired launch token for film {FilmId}", filmId);
                return Unauthorized();
            }

            var descriptor = await _deoVR.BuildDescriptorAsync(filmId);
            if (descriptor == null)
                return NotFound($"DeoVR descriptor not available for film {filmId}.");

            return Ok(descriptor);
        }
    }
}
