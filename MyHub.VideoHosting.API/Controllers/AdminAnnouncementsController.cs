using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Announcements;
using MyHub.VideoHosting.DTOs.Localization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// Admin CRUD over announcements — the instance owner writing their own notices, and editing or
    /// deleting the ones that arrived from <c>.changes</c>.
    ///
    /// <para>
    /// Gated by the one canonical Admin policy (RoleNames.AdminPolicy), like every other admin surface.
    /// Returns the FULL <see cref="AnnouncementDto"/> including Source and CreatedByUserId — safe here
    /// precisely because this controller is admin-only; the reader-facing route projects a narrower shape.
    /// </para>
    /// <para>
    /// Refusals are machine-readable <c>{ code: "..." }</c> bodies rather than ProblemDetails pages, the
    /// same convention as AdminModerationController, so the admin panel can switch on them. The one
    /// refusal that carries more than a code is
    /// <c>announcement-translation-incomplete</c>, which also names the empty (field, language) pairs —
    /// see <see cref="IncompleteTranslationError"/>.
    /// </para>
    /// <para>
    /// Title and BodyMarkdown are per-language maps here, and the GET routes return them WHOLE: this is
    /// the editor's surface and the editor has to show every language at once. The reader-facing routes
    /// resolve one language instead.
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/admin/announcements")]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class AdminAnnouncementsController : ControllerBase
    {
        private const int MaxTitleLength = 200;

        private readonly IAnnouncementService _announcements;
        private readonly ISettingsService _settings;

        public AdminAnnouncementsController(IAnnouncementService announcements, ISettingsService settings)
        {
            _announcements = announcements;
            _settings = settings;
        }

        /// <summary>GET — every announcement, newest publish date first (expired ones included: this is
        /// the management list, not the reader's feed).</summary>
        [HttpGet]
        public async Task<IActionResult> GetAll(CancellationToken ct)
            => Ok(await _announcements.GetAllAsync(ct));

        /// <summary>GET /{id} — one announcement, or 404.</summary>
        [HttpGet("{id:guid}")]
        public async Task<IActionResult> GetById(Guid id, CancellationToken ct)
        {
            var announcement = await _announcements.GetByIdAsync(id, ct);
            if (announcement == null) return NotFound();
            return Ok(announcement);
        }

        /// <summary>
        /// POST — create an announcement. Source is forced to Admin and CreatedByUserId to the calling
        /// admin; neither is read from the body.
        /// </summary>
        [HttpPost]
        public async Task<IActionResult> Create([FromBody] UpsertAnnouncementRequest request, CancellationToken ct)
        {
            var validation = Validate(request);
            if (validation != null) return validation;

            var result = await _announcements.CreateAsync(request, CallerId(), ct);
            return result.Outcome switch
            {
                AnnouncementWriteOutcome.Ok =>
                    CreatedAtAction(nameof(GetById), new { id = result.Announcement!.Id }, result.Announcement),
                AnnouncementWriteOutcome.SlugTaken => Conflict(new { code = "slug-taken" }),
                _ => StatusCode(500)
            };
        }

        /// <summary>
        /// PUT /{id} — replace an announcement's editable fields.
        ///
        /// <para>
        /// A SEEDED row is fully editable, with one exception: its Slug is frozen (409
        /// <c>{ code: "slug-immutable" }</c>), because that slug is what AnnouncementSeedLog recorded and
        /// renaming it would make the next restart insert the announcement all over again. Source is
        /// PRESERVED across an edit rather than flipped to Admin — otherwise the first edit would erase the
        /// only thing the immutability rule keys on. CreatedByUserId is stamped with the editing admin
        /// (there is no separate UpdatedBy column, and "who last wrote this" is the more useful fact).
        /// </para>
        /// </summary>
        [HttpPut("{id:guid}")]
        public async Task<IActionResult> Update(Guid id, [FromBody] UpsertAnnouncementRequest request, CancellationToken ct)
        {
            var validation = Validate(request);
            if (validation != null) return validation;

            var result = await _announcements.UpdateAsync(id, request, CallerId(), ct);
            return result.Outcome switch
            {
                AnnouncementWriteOutcome.Ok => Ok(result.Announcement),
                AnnouncementWriteOutcome.NotFound => NotFound(),
                AnnouncementWriteOutcome.SlugImmutable => Conflict(new { code = "slug-immutable" }),
                AnnouncementWriteOutcome.SlugTaken => Conflict(new { code = "slug-taken" }),
                _ => StatusCode(500)
            };
        }

        /// <summary>
        /// DELETE /{id} — 204, seeded rows included. The AnnouncementSeedLog row is deliberately LEFT
        /// BEHIND, which is what makes the deletion stick across a container restart.
        /// </summary>
        [HttpDelete("{id:guid}")]
        public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
        {
            if (!await _announcements.DeleteAsync(id, ct)) return NotFound();
            return NoContent();
        }

        /// <summary>
        /// Presence/shape checks the service does not need a DB round trip for. Hand-rolled rather than
        /// [Required] attributes so the panel gets the same <c>{ code }</c> vocabulary as every other
        /// refusal on this controller instead of a ProblemDetails page.
        /// </summary>
        private IActionResult? Validate(UpsertAnnouncementRequest? request)
        {
            if (request == null) return BadRequest(new { code = "body-required" });
            // "Nothing was authored in this field at all" keeps its ORIGINAL code, unchanged by the move to
            // LocalizedText: the panel already renders title-required next to the title box, and
            // "everything is missing" is a less useful message than "you left this blank". The
            // partly-translated case — the one this ticket introduces — is a different refusal, below.
            if (request.Title == null || request.Title.IsEmpty) return BadRequest(new { code = "title-required" });
            // The cap is PER LANGUAGE. A Polish headline is routinely longer than its English source, and a
            // combined budget would make one translation shorten another.
            if (request.Title.Values.Any(t => t != null && t.Trim().Length > MaxTitleLength))
                return BadRequest(new { code = "title-too-long" });
            if (request.BodyMarkdown == null || request.BodyMarkdown.IsEmpty)
                return BadRequest(new { code = "body-markdown-required" });

            // EVERY configured language is required — design-bilingual-pages §8.1. The payload NAMES the
            // empty (field, language) pairs rather than only saying "incomplete", so the panel can put an
            // error next to the specific box instead of one generic message above a four-box form.
            var missing = AnnouncementTranslationPolicy.FindMissing(
                request, LanguagePolicy.SupportedLanguages(_settings.Get()));
            if (missing.Count > 0)
                return BadRequest(new IncompleteTranslationError { Missing = missing });
            // A window that ends before it starts, or an expiry before publication, is almost always a
            // timezone slip in the panel rather than an intent. Caught here because the reader-facing
            // predicate would simply render it as "never visible" with no explanation.
            if (request.ExpiresUtc.HasValue && request.PublishFromUtc.HasValue
                && request.ExpiresUtc <= request.PublishFromUtc)
                return BadRequest(new { code = "expires-before-publish" });
            if (request.WindowStartUtc.HasValue && request.WindowEndUtc.HasValue
                && request.WindowEndUtc < request.WindowStartUtc)
                return BadRequest(new { code = "window-ends-before-it-starts" });
            return null;
        }

        private string? CallerId() => User.FindFirstValue(ClaimTypes.NameIdentifier);
    }
}
