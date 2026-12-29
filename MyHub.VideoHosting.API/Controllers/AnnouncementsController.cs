using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Announcements;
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
    /// The READER half of "MyHub news": what the popup polls and what its close button posts.
    ///
    /// <para>
    /// Authenticated only — there is no anonymous announcement surface, and the narrowest audience
    /// (AdminOnly) is the default everywhere, so nothing here is reachable before login.
    /// The audience rule itself lives in <see cref="IAnnouncementService"/>, not in this controller: both
    /// routes below resolve it through the same call, which is what stops "dismiss" from becoming a way to
    /// probe announcements you may not read.
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/announcements")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class AnnouncementsController : ControllerBase
    {
        private readonly IAnnouncementService _announcements;

        public AnnouncementsController(IAnnouncementService announcements)
        {
            _announcements = announcements;
        }

        /// <summary>
        /// GET /api/announcements/active — the announcements this caller should see now, ordered
        /// Severity DESC then PublishFromUtc DESC, minus the ones they have dismissed. An EMPTY ARRAY is
        /// the normal, boring case: most polls on a healthy instance return <c>[]</c>.
        /// </summary>
        /// <param name="lang">
        /// The viewer's language as a lowercase ISO 639-1 code. An EXPLICIT QUERY PARAMETER rather than
        /// Accept-Language negotiation, and the reason is the cache header two lines below: this response
        /// carries <c>private, max-age=60</c>, so a body that varied by a REQUEST HEADER under one URL
        /// would need a matching <c>Vary: Accept-Language</c> or the browser's own HTTP cache would keep
        /// serving the previous language for a minute after the reader switches. A query parameter puts the
        /// language in the cache key by construction, and the SPA already knows which language it is
        /// rendering. Absent or unsupported falls back to the instance's DefaultLanguage — never a 400.
        /// </param>
        [HttpGet("active")]
        public async Task<IActionResult> GetActive([FromQuery] string? lang, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            // PRIVATE, 60 s. The `private` is not decoration: this payload is filtered per caller by
            // audience AND by their own dismissals, so a shared/proxy cache would serve one user's
            // announcements — potentially an AdminOnly one — to the next user through the same hop.
            // 60 s is enough to make the popup's poll cheap while an admin who publishes a notice sees it
            // within a minute.
            Response.Headers.CacheControl = "private, max-age=60";

            return Ok(await _announcements.GetActiveAsync(userId, lang, ct));
        }

        /// <summary>
        /// GET /api/announcements/history — everything ever published to this caller, newest first,
        /// INCLUDING what they have dismissed and what has since expired. The bell reads this; the popup
        /// reads /active. Dismissing hides the popup, and expiry ends the popup, but neither may destroy
        /// access to what the notice said.
        ///
        /// <para>
        /// <c>take</c> defaults to 50 and is CLAMPED at 100. <c>cursor</c> is the opaque value from the
        /// previous page's <c>nextCursor</c>; a malformed one is a 400 rather than a silent rewind to page
        /// one, which to a paging client is indistinguishable from an endless list.
        /// </para>
        /// <para>
        /// AUDIENCE IS EVALUATED AT READ TIME, and that is deliberate, not a bug. Someone promoted to
        /// admin next month will retroactively see AdminOnly history from before the promotion.
        /// Announcements are instance-wide broadcasts, not per-user deliveries; modelling "was this person
        /// eligible when it was published" would need a delivery table per announcement per user, which is
        /// a lot of machinery for a question nobody has asked.
        /// </para>
        /// </summary>
        /// <param name="lang">Same contract as on /active — an explicit code, falling back to the
        /// instance default rather than erroring.</param>
        [HttpGet("history")]
        public async Task<IActionResult> GetHistory(
            [FromQuery] int? take, [FromQuery] string? cursor, [FromQuery] string? lang, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            if (!string.IsNullOrWhiteSpace(cursor) && !AnnouncementHistoryCursor.TryDecode(cursor, out _, out _))
                // A machine-readable code, the same convention as AdminAnnouncementsController.
                return BadRequest(new { code = "invalid-cursor" });

            // NO cache header here, unlike /active's 60 s. DismissedAtUtc flips the moment the user closes
            // a popup, and a cached history would then show them a row they just dismissed as unread —
            // /active can tolerate a minute of staleness precisely because it is only ever additive.
            return Ok(await _announcements.GetHistoryAsync(userId, take, cursor, lang, ct));
        }

        /// <summary>
        /// POST /api/announcements/{id}/dismiss — 204. Idempotent: dismissing twice is still a 204, never
        /// a 409, because a double-fired close button is not an error worth surfacing.
        ///
        /// <para>404 when the announcement does not exist OR is not addressed to this caller's audience.
        /// The two are deliberately indistinguishable, so the route cannot be used to test whether an id
        /// exists.</para>
        /// </summary>
        [HttpPost("{id:guid}/dismiss")]
        public async Task<IActionResult> Dismiss(Guid id, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            if (!await _announcements.DismissAsync(id, userId, ct)) return NotFound();
            return NoContent();
        }
    }
}
