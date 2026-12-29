using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.Contracts.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// KAN-159 view counting. The player calls POST /Films/{id}/view once it has played at least 10 s of the video.
    /// The answer is 204 whether or not the report counted (duplicate within 24 h, no access, unknown video), so the
    /// endpoint leaks neither dedup state nor access state. Counting rules live in <see cref="IVideoViewService"/>.
    /// </summary>
    [Route("Films")]
    [ApiController]
    public class FilmViewsController : ControllerBase
    {
        private readonly IVideoViewService _views;
        private readonly ILogger<FilmViewsController> _logger;

        public FilmViewsController(IVideoViewService views, ILogger<FilmViewsController> logger)
        {
            _views = views;
            _logger = logger;
        }

        [HttpPost("{id:guid}/view")]
        // Anonymous views on public videos count, so the endpoint is anonymous-reachable. The stac JWT is
        // authenticated explicitly when present (same approach as PlaybackController).
        [AllowAnonymous]
        [EnableRateLimiting(RateLimitingExtensions.FilmView)]
        public async Task<IActionResult> RecordView(Guid id, CancellationToken ct)
        {
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var userId = auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);

            // A stac cookie that failed to authenticate (expired) => 401 so the SPA refreshes and retries, instead of
            // the signed-in viewer being counted a second time under an anonymous key.
            if (string.IsNullOrEmpty(userId) && Request.Cookies.ContainsKey("stac"))
                return Unauthorized();

            var outcome = await _views.RecordViewAsync(
                id, userId, RateLimitingExtensions.ClientIp(HttpContext), Request.Headers.UserAgent.ToString(), ct);
            _logger.LogDebug("View report for video {VideoId}: {Outcome}", id, outcome);

            return NoContent();
        }
    }
}
