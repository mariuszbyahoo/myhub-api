using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Issues HLS playback URLs. The single authoritative resolver decides access: PUBLIC (Free)
    /// content is granted to ANYONE, including anonymous visitors, while gated content needs admin OR
    /// an open subscription OR an entitlement. A token is always minted for a permitted caller (the
    /// media Worker stays tier-agnostic — "valid token or 403"). The concrete URL-protection mechanism
    /// (R2/Worker token vs a future provider) is resolved by video format behind IPlaybackUrlProvider —
    /// this controller never references the Worker.
    /// </summary>
    [ApiController]
    [Route("[controller]")]
    public class PlaybackController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly IPlaybackUrlProviderResolver _resolver;
        private readonly IContentAccessResolver _accessResolver;
        private readonly ILogger<PlaybackController> _logger;

        public PlaybackController(AppDbContext db, IPlaybackUrlProviderResolver resolver, IContentAccessResolver accessResolver, ILogger<PlaybackController> logger)
        {
            _db = db;
            _resolver = resolver;
            _accessResolver = accessResolver;
            _logger = logger;
        }

        [HttpGet("{videoId:guid}")]
        // Anonymous-reachable so PUBLIC videos play without a login. We still authenticate the stac JWT
        // when present (the JwtBearer handler only runs for its own scheme, so authenticate it explicitly
        // rather than relying on [Authorize]); access is then decided PER-REQUEST by the single
        // authoritative resolver (public OR admin OR open subscription OR a per-video/collection
        // entitlement). The admin/tier rules are NOT re-implemented here — they live in the resolver.
        [AllowAnonymous]
        public async Task<IActionResult> GetPlaybackUrl(Guid videoId)
        {
            var meta = await _db.VideosMetadata.AsNoTracking().FirstOrDefaultAsync(v => v.Id == videoId);
            if (meta == null) return NotFound();
            if (string.IsNullOrWhiteSpace(meta.HlsMasterPlaylistPath))
                return NotFound("Video is not available for HLS playback (no completed transcode).");

            // Authenticate the stac JWT if the caller has one; anonymous callers simply get a null id.
            var auth = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            var userId = auth?.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);

            if (!await _accessResolver.CanAccessVideoAsync(userId, videoId, meta.IsPublic, meta.IncludedInSubscription, meta.FreeForRegistered))
            {
                // Distinguish "authenticate (or refresh) and retry" from "you may not have this".
                // The resolver only refuses an UNIDENTIFIED caller for gated content (public/promo always
                // pass), and gated content is always reachable by SOME authenticated tier (admin at least),
                // so for a caller without a valid token authentication is the fix => 401 + WWW-Authenticate
                // (RFC 6750 §3). This must not depend on the stac cookie being present: stac expires
                // together with the JWT, so after one hour the browser no longer sends it (KAN-153).
                // An authenticated-but-unentitled caller => 403 (the SPA shows the subscribe/buy gate).
                if (string.IsNullOrWhiteSpace(userId))
                {
                    Response.Headers.WWWAuthenticate = PresentedBearerCredential()
                        ? "Bearer error=\"invalid_token\""
                        : "Bearer";
                    return Unauthorized();
                }
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            // All content (incl. VR) is served from R2, so issue the URL via the R2/TwoD provider
            // UNIFORMLY rather than resolving by format — no VR playback provider is registered, so
            // Resolve(meta.VideoFormat) would throw for a VR film. The VR HLS ladder lives in the same R2
            // namespace the Worker serves (see DeoVRService).
            var provider = _resolver.Resolve(VideoFormat.TwoD);
            // Resolve the R2 master key from the EXPLICIT job id (videos/{JobId}/master.m3u8), not by
            // trusting the job id embedded in the stored HlsMasterPlaylistPath. See VideoStorageKeys.
            var masterKey = VideoStorageKeys.MasterPlaylistKey(meta.JobId, meta.HlsMasterPlaylistPath);
            var playback = provider.CreatePlaybackUrl(masterKey);
            return Ok(new { url = playback.Url, expiresAt = playback.ExpiresAt });
        }

        // RFC 6750 §3.1: error="invalid_token" only when the request actually carried a credential (a stac
        // cookie or an Authorization: Bearer header) that failed to authenticate; a request with no
        // credential at all gets a bare "Bearer" challenge without an error code.
        private bool PresentedBearerCredential()
        {
            if (Request.Cookies.ContainsKey("stac")) return true;
            var authorization = Request.Headers.Authorization.ToString();
            return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        }
    }
}
