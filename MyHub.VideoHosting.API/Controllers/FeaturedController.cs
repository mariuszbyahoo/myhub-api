using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Utils;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// The editorial "Polecane" (Featured) shelf. Read is PUBLIC (the library home is anonymous); curation
    /// is admin-only. Featuring is pure presentation metadata — it never touches the access resolver or the
    /// media Worker (a featured Premium video is still gated at /Playback exactly as anywhere else).
    /// </summary>
    [Route("Films")]
    [ApiController]
    [RequireSpaOrigin]
    public class FeaturedController : ControllerBase
    {
        private const string AdminRoles = "admin,ADMIN";
        private readonly IFeaturedService _featured;
        private readonly R2Options _r2;

        public FeaturedController(IFeaturedService featured, R2Options r2)
        {
            _featured = featured;
            _r2 = r2;
        }

        // Same public poster URL the films list uses (media Worker, thumbnails/{id}.jpg); null -> gradient.
        private string? ThumbnailUrl(string? thumbnailName)
        {
            if (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                return null;
            return $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";
        }

        // GET /Films/featured — ordered shelf, anonymous-readable, ThumbnailUrl + access flags enriched.
        [HttpGet("featured")]
        [AllowAnonymous]
        public async Task<IActionResult> GetFeatured()
        {
            // Authenticate the stac JWT when present purely to stamp `owned` on the tiles (same as the
            // films listing); anonymous callers get a null id and owned = false. The shelf CONTENT is
            // identical either way.
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var viewer = auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            var tiles = await _featured.GetOrderedAsync(viewer);
            foreach (var t in tiles) t.ThumbnailUrl = ThumbnailUrl(t.ThumbnailName);
            // KAN-164: tiles carry per-user fields for an authenticated viewer -> never shared-cacheable.
            PerViewerCaching.Apply(Response, viewer);
            return Ok(tiles);
        }

        // POST /Films/featured { videoId } — append to the shelf (admin). Idempotent if already featured.
        [HttpPost("featured")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]
        public async Task<IActionResult> AddFeatured([FromBody] FeaturedAddDto body)
        {
            if (body == null || body.VideoId == Guid.Empty) return BadRequest("videoId is required");
            var added = await _featured.AddAsync(body.VideoId);
            if (!added) return NotFound("Video not found");
            return NoContent();
        }

        // DELETE /Films/featured/{videoId} — remove from the shelf (admin). Idempotent.
        [HttpDelete("featured/{videoId:guid}")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]
        public async Task<IActionResult> RemoveFeatured(Guid videoId)
        {
            await _featured.RemoveAsync(videoId);
            return NoContent();
        }

        // PUT /Films/featured/order { orderedVideoIds } — full-list rewrite (admin). Rejects with 400 if the
        // submitted set isn't EXACTLY the current featured set (a video added/removed elsewhere, or a
        // duplicate/omission), so the admin refreshes rather than silently adding or dropping entries.
        [HttpPut("featured/order")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]
        public async Task<IActionResult> ReorderFeatured([FromBody] FeaturedOrderDto body)
        {
            var submitted = body?.OrderedVideoIds;
            if (submitted == null) return BadRequest("orderedVideoIds is required");
            if (submitted.Distinct().Count() != submitted.Count)
                return BadRequest("orderedVideoIds contains duplicates");

            var current = await _featured.GetOrderedIdsAsync();
            if (submitted.Count != current.Count || !submitted.ToHashSet().SetEquals(current))
                return BadRequest("orderedVideoIds must be exactly the current featured set — it was changed " +
                    "elsewhere (a video added, removed, or deleted). Refresh the list and reorder again.");

            await _featured.SetOrderAsync(submitted);
            return NoContent();
        }
    }
}
