using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.Services.ContentModeration;
using Microsoft.AspNetCore.Authentication;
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
    /// Comments on a video. Forward-ported from dev and adapted to sfw-mvp's seams:
    /// access is judged by <see cref="IContentAccessResolver"/> (NOT dev's IVideoAccessControl), and
    /// video existence via <see cref="IFilmsRepository"/>. JWT-bearer authenticated.
    /// Moderation is wired in phase 3 (translate → moderate) before the write.
    /// </summary>
    [ApiController]
    [Route("api/comments")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
    [RequireSpaOrigin]
    public class CommentsController : ControllerBase
    {
        private readonly ICommentService _commentService;
        private readonly IFilmsRepository _filmsRepository;
        private readonly IContentAccessResolver _accessResolver;
        private readonly IContentModerationService _moderationService;
        private readonly ISettingsService _settings;
        private readonly ILogger<CommentsController> _logger;

        public CommentsController(
            ICommentService commentService,
            IFilmsRepository filmsRepository,
            IContentAccessResolver accessResolver,
            IContentModerationService moderationService,
            ISettingsService settings,
            ILogger<CommentsController> logger)
        {
            _commentService = commentService;
            _filmsRepository = filmsRepository;
            _accessResolver = accessResolver;
            _moderationService = moderationService;
            _settings = settings;
            _logger = logger;
        }

        /// <summary>
        /// PUBLIC read — anyone, including anonymous callers, can list a video's comments. There is no
        /// access gate here on purpose: comments are public even on gated videos (posting is not).
        /// The response carries no email and no user id; see <see cref="DTOs.Comments.CommentDto"/>.
        /// </summary>
        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> GetByVideo([FromQuery] Guid videoId, CancellationToken ct)
        {
            if (videoId == Guid.Empty) return BadRequest("videoId is required");

            // [AllowAnonymous] skips the authorization pipeline, and the JwtBearer scheme is NOT the
            // app's DefaultAuthenticateScheme (that's the Identity cookie), so User is not populated
            // from the stac token here. Authenticate explicitly — otherwise a logged-in reader would
            // silently get IsMine=false everywhere and lose their delete buttons. A missing/expired
            // token is not an error on this endpoint: it just means anonymous.
            string? requestingUserId = null;
            var jwt = await HttpContext.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            if (jwt.Succeeded)
                requestingUserId = jwt.Principal?.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();

            var comments = await _commentService.GetByVideoAsync(videoId, requestingUserId, ct);
            return Ok(comments);
        }

        // ── comments on/off switch ────────────────────────────────────────────────────────────────
        // Two halves: a GLOBAL flag in MyHubSettings (jsonb model, no migration) and a PER-VIDEO column.
        // Effective = global AND per-video. The client mirrors this to hide the UI; the server is the
        // authority and enforces it on Add below.

        public class CommentsSettingsResponse
        {
            public bool CommentsEnabled { get; set; }
        }

        public class SetCommentsEnabledRequest
        {
            public bool Enabled { get; set; }
        }

        /// <summary>
        /// PUBLIC read of the GLOBAL comments flag — a bare boolean, deliberately its own endpoint rather
        /// than exposing GET /Settings (which is admin-only and would leak every other setting).
        /// </summary>
        [HttpGet("settings")]
        [AllowAnonymous]
        public IActionResult GetCommentsSettings()
            => Ok(new CommentsSettingsResponse { CommentsEnabled = _settings.Get().CommentsEnabled });

        /// <summary>Admin: flip the GLOBAL comments switch. Reads-modifies-writes the settings model so
        /// unrelated settings are preserved.</summary>
        [HttpPut("settings")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
        public async Task<IActionResult> SetCommentsSettings([FromBody] SetCommentsEnabledRequest body)
        {
            if (body == null) return BadRequest("A body is required");
            var model = _settings.Get();
            model.CommentsEnabled = body.Enabled;
            await _settings.Update(model);
            return Ok(new CommentsSettingsResponse { CommentsEnabled = _settings.Get().CommentsEnabled });
        }

        /// <summary>Admin: flip the PER-VIDEO comments switch.</summary>
        [HttpPut("video/{videoId:guid}/enabled")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
        public async Task<IActionResult> SetVideoCommentsEnabled(Guid videoId, [FromBody] SetCommentsEnabledRequest body)
        {
            if (body == null) return BadRequest("A body is required");
            var ok = await _filmsRepository.SetCommentsEnabled(videoId, body.Enabled);
            if (!ok) return NotFound("Video not found");
            return Ok(new CommentsSettingsResponse { CommentsEnabled = body.Enabled });
        }

        public class AddCommentRequest
        {
            public Guid VideoId { get; set; }
            public string Content { get; set; } = string.Empty;
        }

        [HttpPost]
        public async Task<IActionResult> Add([FromBody] AddCommentRequest request, CancellationToken ct)
        {
            if (request == null || request.VideoId == Guid.Empty || string.IsNullOrWhiteSpace(request.Content))
                return BadRequest("videoId and content are required");

            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var film = await _filmsRepository.GetVideoMetadata(request.VideoId);
            if (film == null) return NotFound("Video not found");

            // Comments switch BEFORE the access gate and before moderation: if commenting is off there is
            // nothing to authorize or moderate. 409 (not 403) on purpose — 403 already means "you may not
            // access this video", and conflating the two would make the client show the wrong message.
            if (!_settings.Get().CommentsEnabled || !film.CommentsEnabled)
                return Conflict(new { error = "Comments are disabled for this video." });

            // THE authoritative access gate: public → anyone; else admin OR subscription window OR
            // per-video/collection entitlement (admin bypass + rules live inside the resolver).
            if (!await _accessResolver.CanAccessVideoAsync(userId, request.VideoId, film.IsPublic, film.IncludedInSubscription, film.FreeForRegistered))
                return Forbid();

            // Moderation BEFORE the write: translate → moderate. Blocks only on disallowed categories or a
            // translation refusal; every OpenAI error (429 included, after bounded retries) fails OPEN.
            // The content body is never logged — only userId + flagged categories / the comment id.
            var moderation = await _moderationService.CheckAsync(request.Content, ct);
            if (!moderation.IsAllowed)
            {
                _logger.LogWarning("[Moderation] userId={UserId} blocked; categories={Categories}",
                    userId, string.Join(",", moderation.FlaggedCategories));
                return UnprocessableEntity(new
                {
                    error = OpenAIModerationService.BuildUserMessage(moderation.FlaggedCategories)
                });
            }

            var created = await _commentService.AddAsync(userId, request.VideoId, request.Content, ct);
            if (moderation.FailedOpen)
            {
                // Published WITHOUT moderation (provider unavailable after retries) — the id lets an admin
                // find and review it later. Never the text.
                _logger.LogWarning("[Moderation] provider unavailable — comment {CommentId} published unmoderated (fail-open)",
                    created.Id);
            }
            return CreatedAtAction(nameof(GetByVideo), new { videoId = request.VideoId }, created);
        }

        // ── reporting + admin moderation queue ────────────────────────────────────────────────────

        public class ReportCommentRequest
        {
            public string? Reason { get; set; }
        }

        private const int MaxReasonLength = 500;

        /// <summary>
        /// Any authenticated user reports a comment. Idempotent per (reporter, comment): reporting twice
        /// returns 200 rather than creating a second row, so the admin queue counts distinct reporters.
        /// </summary>
        [HttpPost("{id:guid}/report")]
        public async Task<IActionResult> Report(Guid id, [FromBody] ReportCommentRequest? body, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var reason = body?.Reason;
            if (!string.IsNullOrWhiteSpace(reason) && reason.Length > MaxReasonLength)
                reason = reason.Substring(0, MaxReasonLength);

            var outcome = await _commentService.ReportAsync(id, userId, reason, ct);
            return outcome switch
            {
                ReportOutcome.Created => StatusCode(201, new { reported = true }),
                ReportOutcome.AlreadyReported => Ok(new { reported = true, alreadyReported = true }),
                ReportOutcome.CommentNotFound => NotFound("Comment not found"),
                _ => StatusCode(500)
            };
        }

        /// <summary>Admin: the moderation queue — comments with at least one open report.</summary>
        [HttpGet("reports")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
        public async Task<IActionResult> GetReports(CancellationToken ct)
            => Ok(await _commentService.GetReportedAsync(ct));

        /// <summary>Admin: dismiss every open report on a comment, leaving the comment in place.</summary>
        [HttpPost("reports/{commentId:guid}/dismiss")]
        [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
        public async Task<IActionResult> DismissReports(Guid commentId, CancellationToken ct)
        {
            var adminId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(adminId)) return Unauthorized();

            var ok = await _commentService.DismissReportsAsync(commentId, adminId, ct);
            if (!ok) return NotFound("No open reports for that comment");
            return NoContent();
        }

        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(userId)) return Unauthorized();

            var isAdmin = User.IsInRole("admin") || User.IsInRole("ADMIN");
            var ok = await _commentService.DeleteAsync(id, userId, isAdmin, ct);
            if (!ok) return Forbid();
            return NoContent();
        }
    }
}
