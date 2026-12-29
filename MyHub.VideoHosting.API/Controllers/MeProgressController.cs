using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Composition;
using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// KAN-162 watch progress / continue watching of the CALLER (registered users only; JwtBearer: the stac cookie or
    /// a Bearer token). PUT /me/progress/{videoId} with <c>{ positionSeconds }</c> upserts (last write wins, clamped to
    /// [0, durationSeconds]) and answers 204 (404 for an unknown video; 429 over the per-user limit).
    /// GET /me/progress?inProgress=true&amp;pageNumber&amp;pageSize answers progress tiles, most recently updated first.
    /// Per-user data: never output-cached.
    /// </summary>
    [Route("me/progress")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [RequireSpaOrigin]
    public class MeProgressController : ControllerBase
    {
        private readonly IWatchProgressService _progress;
        private readonly PerUserRateLimiter _limiter;
        private readonly R2Options _r2;

        public MeProgressController(IWatchProgressService progress, PerUserRateLimiter limiter, R2Options r2)
        {
            _progress = progress;
            _limiter = limiter;
            _r2 = r2;
        }

        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] bool inProgress = false, [FromQuery] int pageNumber = 1,
            [FromQuery] int pageSize = IWatchProgressService.DefaultPageSize, CancellationToken ct = default)
        {
            if (CallerId() is not { } userId) return Unauthorized();

            var page = await _progress.GetPageAsync(userId, inProgress, pageNumber, pageSize, ct);
            foreach (var f in page.Films) f.ThumbnailUrl = ThumbnailUrl(f.ThumbnailName);
            PerViewerCaching.Apply(Response, userId); // KAN-164: per-user list -> private, no-store
            return Ok(page);
        }

        [HttpPut("{videoId:guid}")]
        public async Task<IActionResult> Save(Guid videoId, [FromBody] SaveProgressRequestDto body, CancellationToken ct)
        {
            if (CallerId() is not { } userId) return Unauthorized();

            if (!_limiter.TryAcquire(RateLimitingExtensions.WatchProgress, userId, out var retryAfter))
            {
                await RateLimitingExtensions.WriteTooManyRequestsAsync(HttpContext, retryAfter, ct);
                return new EmptyResult();
            }

            var stored = await _progress.SaveAsync(videoId, userId, body.PositionSeconds!.Value, ct);
            return stored.HasValue ? NoContent() : NotFound();
        }

        private string? CallerId()
        {
            var id = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return string.IsNullOrWhiteSpace(id) ? null : id;
        }

        // Same public poster URL as GET /Blobs/films (thumbnails/{name} served ungated by the media Worker).
        private string? ThumbnailUrl(string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                return null;
            return $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }
    }
}
