using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Services;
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
    /// KAN-161 watchlist of the CALLER (registered users only; JwtBearer: the stac cookie or a Bearer token).
    /// PUT /me/watchlist/{videoId} and DELETE /me/watchlist/{videoId} are idempotent and answer 204 (PUT: 404 for
    /// an unknown video). GET /me/watchlist?pageNumber&amp;pageSize answers the same FilmsPaginatedResultDto shape
    /// as GET /Blobs/films, newest-added first. Per-user data: never output-cached.
    /// </summary>
    [Route("me/watchlist")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [RequireSpaOrigin]
    public class MeWatchlistController : ControllerBase
    {
        private readonly IWatchlistService _watchlist;
        private readonly R2Options _r2;

        public MeWatchlistController(IWatchlistService watchlist, R2Options r2)
        {
            _watchlist = watchlist;
            _r2 = r2;
        }

        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] int pageNumber = 1, [FromQuery] int pageSize = IWatchlistService.DefaultPageSize,
            CancellationToken ct = default)
        {
            if (CallerId() is not { } userId) return Unauthorized();

            var page = await _watchlist.GetPageAsync(userId, pageNumber, pageSize, ct);
            if (page.Films != null)
                foreach (var f in page.Films) f.ThumbnailUrl = ThumbnailUrl(f.ThumbnailName);
            PerViewerCaching.Apply(Response, userId); // KAN-164: per-user list -> private, no-store
            return Ok(page);
        }

        [HttpPut("{videoId:guid}")]
        public async Task<IActionResult> Add(Guid videoId, CancellationToken ct)
        {
            if (CallerId() is not { } userId) return Unauthorized();
            return await _watchlist.AddAsync(videoId, userId, ct) ? NoContent() : NotFound();
        }

        [HttpDelete("{videoId:guid}")]
        public async Task<IActionResult> Remove(Guid videoId, CancellationToken ct)
        {
            if (CallerId() is not { } userId) return Unauthorized();
            await _watchlist.RemoveAsync(videoId, userId, ct);
            return NoContent();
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
