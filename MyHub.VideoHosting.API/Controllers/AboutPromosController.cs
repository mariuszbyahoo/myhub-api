using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.About;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>The /about promo carousel. GET is PUBLIC (the sales page is anonymous) — promo films are
    /// publicly playable via the access resolver, so anonymous callers get a signed manifest URL. Reorder
    /// is admin-only and goes through AboutPromoService (the single mutation point).</summary>
    [Route("About")]
    [ApiController]
    [RequireSpaOrigin]
    public class AboutPromosController : ControllerBase
    {
        private const string AdminRoles = "admin,ADMIN";
        private readonly IAboutPromoService _promo;
        private readonly IPlaybackUrlProviderResolver _playback;
        private readonly R2Options _r2;

        public AboutPromosController(IAboutPromoService promo, IPlaybackUrlProviderResolver playback, R2Options r2)
        {
            _promo = promo;
            _playback = playback;
            _r2 = r2;
        }

        // Same public poster URL the library uses (media Worker, thumbnails/{name}); null -> gradient.
        private string? PosterUrl(string? thumbnailName) =>
            (string.IsNullOrWhiteSpace(thumbnailName) || string.IsNullOrWhiteSpace(_r2.PublicBaseUrl))
                ? null
                : $"{_r2.PublicBaseUrl.TrimEnd('/')}/thumbnails/{thumbnailName}";

        // GET /About/promos — carousel order, anonymous-readable, each with a poster + signed manifest URL.
        // Zero promo rows => empty list => /about renders text-only.
        [HttpGet("promos")]
        [AllowAnonymous]
        public async Task<IActionResult> GetPromos()
        {
            var promos = await _promo.GetOrderedAsync();
            var result = new List<PromoVideoDto>();
            foreach (var p in promos)
            {
                // All content (2D and VR) is served from R2, so issue the URL via the R2/TwoD provider
                // UNIFORMLY — never resolve by format (no VR playback provider is registered; a VR promo would
                // 500 the whole endpoint). Resolve the master key from the EXPLICIT job id
                // (videos/{JobId}/master.m3u8) — the same canonical mapping /Playback and DeoVR use — with
                // the stored HLS path as the legacy fallback. Empty key => transcode not complete => skip.
                var masterKey = VideoStorageKeys.MasterPlaylistKey(p.JobId, p.HlsMasterPlaylistPath);
                if (string.IsNullOrEmpty(masterKey)) continue;
                var playback = _playback.Resolve(VideoFormat.TwoD).CreatePlaybackUrl(masterKey);
                result.Add(new PromoVideoDto
                {
                    MetadataId = p.MetadataId,
                    PosterUrl = PosterUrl(p.ThumbnailName),
                    ManifestUrl = playback.Url,
                    ExpiresAt = playback.ExpiresAt,
                });
            }
            return Ok(result);
        }

        // PUT /About/promos/order { orderedVideoIds } — rewrite carousel positions (admin). 400 if the set
        // isn't exactly the current promo set.
        [HttpPut("promos/order")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Roles = AdminRoles)]
        public async Task<IActionResult> Reorder([FromBody] ReorderPromosRequest body)
        {
            if (body == null) return BadRequest("Request body is required");
            var ok = await _promo.ReorderAsync(body.OrderedVideoIds);
            return ok ? NoContent() : BadRequest("orderedVideoIds must be exactly the current promo set.");
        }
    }
}
