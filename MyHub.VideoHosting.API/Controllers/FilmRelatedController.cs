using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Infrastructure.Storage;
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
    /// KAN-163 related videos ("up next"). GET /Films/{id}/related?take=8 is anonymous with optional auth and returns
    /// the same <c>FilmTileDto</c> as /Blobs/films. Rule v1: same collection first, then the rest of the catalog, each
    /// most viewed first; the video itself and promo-only items are excluded; gated videos stay listed with their
    /// access flags. 404 for an unknown id; 400 for take outside 1–24.
    /// </summary>
    [Route("Films")]
    [ApiController]
    public class FilmRelatedController : ControllerBase
    {
        public const int MinTake = 1;
        public const int MaxTake = 24;
        public const int DefaultTake = 8;

        private readonly IFilmService _films;
        private readonly R2Options _r2;

        public FilmRelatedController(IFilmService films, R2Options r2)
        {
            _films = films;
            _r2 = r2;
        }

        // Same public poster URL the films list uses (media Worker, thumbnails/{id}.jpg); null -> gradient.
        private string? ThumbnailUrl(string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                return null;
            return $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }

        [HttpGet("{id:guid}/related")]
        [AllowAnonymous]
        public async Task<IActionResult> GetRelated(Guid id, [FromQuery] int take = DefaultTake)
        {
            if (take < MinTake || take > MaxTake)
                return BadRequest($"take must be between {MinTake} and {MaxTake}");

            // Authenticate the stac JWT when present only to fill the per-user tile fields (owned, likedByMe,
            // inWatchlist, progressSeconds), the same as the catalog. It never changes which videos are returned.
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var viewer = auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);

            var tiles = await _films.GetRelatedAsync(id, take, viewer);
            if (tiles == null)
                return NotFound();

            foreach (var t in tiles) t.ThumbnailUrl = ThumbnailUrl(t.ThumbnailName);
            // Same rule as the catalog (KAN-164): authenticated -> private, no-store; anonymous stays cacheable.
            PerViewerCaching.Apply(Response, viewer);
            return Ok(tiles);
        }
    }
}
