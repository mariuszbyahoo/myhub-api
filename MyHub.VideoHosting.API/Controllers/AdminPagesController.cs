using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MyHub.VideoHosting.API.Auth.AccountApi;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.API.Marketing;
using MyHub.VideoHosting.Contracts.Authorization;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using MyHub.VideoHosting.Infrastructure.Storage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// The admin authoring surface for the Section Engine (L3a) — the Draft/Publish backend the editor
    /// (L3b) will drive. Admin-gated by the canonical role contract (#2). Everything funnels through
    /// IPageService (the sole owner). Section-bearing payloads use the SHARED SectionJson.Options
    /// (polymorphic, string enums, AllowOutOfOrderMetadataProperties) so a document round-trips through the
    /// admin API exactly as it is stored and rendered.
    ///
    /// Draft never leaks: SaveDraft touches DraftDoc only; the public GET /pages keeps serving PublishedDoc.
    /// Publish copies Draft -> Published, invalidates the in-memory cache (in IPageService) AND evicts the
    /// OutputCache page:{slug} tag here, so a re-GET shows the new content, never a stale cached page.
    /// </summary>
    [Route("admin/pages")]
    [ApiController]
    [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme, Policy = RoleNames.AdminPolicy)]
    [RequireSpaOrigin]
    public class AdminPagesController : ControllerBase
    {
        private readonly IPageService _pages;
        private readonly ISectionRenderer _renderer;
        private readonly IOutputCacheStore _outputCache;
        private readonly IAboutPromoService _promo;
        private readonly R2Options _r2;
        private readonly EmbedOptions _embed;
        private readonly IPageInquiryRepository _inquiries;
        private const int MaxListedInquiries = 200;

        public AdminPagesController(IPageService pages, ISectionRenderer renderer, IOutputCacheStore outputCache,
            IAboutPromoService promo, R2Options r2, EmbedOptions embed, IPageInquiryRepository inquiries)
        {
            _inquiries = inquiries;
            _embed = embed;
            _pages = pages;
            _renderer = renderer;
            _outputCache = outputCache;
            _promo = promo;
            _r2 = r2;
        }

        // GET /admin/pages — all pages (summaries).
        [HttpGet("")]
        public async Task<IActionResult> List() => Ok(await _pages.ListPages());

        // GET /admin/pages/promo-films — the VideoShowcase film picker pool (promo-marked 2D films).
        [HttpGet("promo-films")]
        public async Task<IActionResult> PromoFilms()
        {
            var films = await _promo.ListPromoFilmsAsync();
            var result = films.Select(f => new ShowcaseFilmDto
            {
                Id = f.Id,
                Title = f.Title,
                PosterUrl = ShowcasePoster.Url(_r2.PublicBaseUrl, f.ThumbnailName),
            }).ToList();
            return Ok(result);
        }

        // POST /admin/pages { slug, title } — create a new unpublished page.
        [HttpPost("")]
        public async Task<IActionResult> Create([FromBody] CreatePageRequest body)
        {
            if (body == null || string.IsNullOrWhiteSpace(body.Slug) || string.IsNullOrWhiteSpace(body.Title))
                return BadRequest("slug and title are required.");
            // The slug becomes a URL segment (/p/:slug, /m/:slug) — enforce the URL-safe charset.
            if (!SlugRules.IsValidSlug(body.Slug.Trim()))
                return BadRequest(SlugRules.Message);

            var outcome = await _pages.CreatePage(body.Slug, body.Title);
            return outcome switch
            {
                PageMutationOutcome.Ok => Created($"/admin/pages/{body.Slug.Trim()}", null),
                PageMutationOutcome.SlugConflict => Conflict($"A page with slug '{body.Slug.Trim()}' already exists."),
                _ => BadRequest("slug and title are required."),
            };
        }

        // GET /admin/pages/{slug}/draft — the page's draft as a render model (editor read).
        [HttpGet("{slug}/draft")]
        public async Task<IActionResult> GetDraft(string slug)
        {
            var draft = await _pages.GetDraft(slug);
            if (draft == null) return NotFound();
            // Serialize with the shared options so the polymorphic sections + string enums match storage.
            return Content(JsonSerializer.Serialize(draft, SectionJson.Options), "application/json");
        }

        // PUT /admin/pages/{slug}/draft [Section[]] — replace the draft (DraftDoc only; public GET unchanged).
        [HttpPut("{slug}/draft")]
        public async Task<IActionResult> SaveDraft(string slug)
        {
            string json;
            using (var reader = new StreamReader(Request.Body))
                json = await reader.ReadToEndAsync();

            List<Section>? sections;
            try
            {
                sections = JsonSerializer.Deserialize<List<Section>>(json, SectionJson.Options);
            }
            catch (JsonException e)
            {
                return BadRequest($"Body must be a JSON array of sections (problem at {e.Path ?? "$"}).");
            }

            // Embed sections render an iframe: only allowlisted https URLs may enter a document.
            var embedError = EmbedRules.Validate(SectionTree.Flatten(sections ?? new List<Section>()), _embed.AllowedUrlPrefixes);
            if (embedError != null) return BadRequest(embedError);

            var error = SectionRules.Validate(sections ?? new List<Section>());
            if (error != null) return BadRequest(error);

            var outcome = await _pages.SaveDraft(slug, sections ?? new List<Section>());
            return outcome == PageMutationOutcome.NotFound ? NotFound() : NoContent();
        }

        // PATCH /admin/pages/{slug}/meta — update the page-level SEO/social meta (title, description, OG
        // image URL). Not part of the Draft/Published doc, so it applies to the published head immediately.
        [HttpPatch("{slug}/meta")]
        public async Task<IActionResult> UpdateMeta(string slug, [FromBody] UpdatePageMetaRequest body)
        {
            if (body == null || string.IsNullOrWhiteSpace(body.Title))
                return BadRequest("title is required.");
            // NavCategory becomes a URL segment (/p/:category/:slug) — enforce the URL-safe charset when set.
            if (!SlugRules.IsValidCategoryOrEmpty(body.NavCategory?.Trim()))
                return BadRequest(SlugRules.Message);
            var themeError = PageTheme.Validate(body.Theme);
            if (themeError != null) return BadRequest(themeError);

            var outcome = await _pages.UpdateMeta(slug, body);
            if (outcome == PageMutationOutcome.NotFound) return NotFound();
            await _outputCache.EvictByTagAsync($"page:{slug}", HttpContext.RequestAborted);
            // Nav-affecting fields (publish state, ShowInNav, RenderMode, NavOrder, Title) may have changed,
            // and a delete removes an entry — refresh the auto-nav immediately, not on the TTL.
            await _outputCache.EvictByTagAsync(PagesController.NavCacheTag, HttpContext.RequestAborted);
            return NoContent();
        }

        // POST /admin/pages/{slug}/publish — copy Draft -> Published; bust the render caches.
        [HttpPost("{slug}/publish")]
        public async Task<IActionResult> Publish(string slug)
        {
            var outcome = await _pages.Publish(slug);
            if (outcome == PageMutationOutcome.NotFound) return NotFound();
            await _outputCache.EvictByTagAsync($"page:{slug}", HttpContext.RequestAborted);
            // Nav-affecting fields (publish state, ShowInNav, RenderMode, NavOrder, Title) may have changed,
            // and a delete removes an entry — refresh the auto-nav immediately, not on the TTL.
            await _outputCache.EvictByTagAsync(PagesController.NavCacheTag, HttpContext.RequestAborted);
            return NoContent();
        }

        // DELETE /admin/pages/{slug} — remove the page and bust its caches.
        [HttpDelete("{slug}")]
        public async Task<IActionResult> Delete(string slug)
        {
            var outcome = await _pages.DeletePage(slug);
            if (outcome == PageMutationOutcome.NotFound) return NotFound();
            await _outputCache.EvictByTagAsync($"page:{slug}", HttpContext.RequestAborted);
            // Nav-affecting fields (publish state, ShowInNav, RenderMode, NavOrder, Title) may have changed,
            // and a delete removes an entry — refresh the auto-nav immediately, not on the TTL.
            await _outputCache.EvictByTagAsync(PagesController.NavCacheTag, HttpContext.RequestAborted);
            return NoContent();
        }

        // GET /admin/pages/{slug}/inquiries — the newest inquiries sent through the page's forms.
        [HttpGet("{slug}/inquiries")]
        public async Task<IActionResult> Inquiries(string slug) =>
            await _inquiries.List(slug, MaxListedInquiries, HttpContext.RequestAborted) is { } list ? Ok(list) : NotFound();

        // GET /admin/pages/{slug}/inquiries.csv — all of them.
        [HttpGet("{slug}/inquiries.csv")]
        public async Task<IActionResult> InquiriesCsv(string slug) =>
            await _inquiries.List(slug, null, HttpContext.RequestAborted) is { } list
                ? File(InquiryCsv.Write(list), "text/csv; charset=utf-8", $"{slug}-inquiries.csv")
                : NotFound();

        // GET /admin/pages/{slug}/preview — render the DRAFT through the same SectionRenderer (admin only).
        [HttpGet("{slug}/preview")]
        public async Task<IActionResult> Preview(string slug)
        {
            var draft = await _pages.GetDraft(slug);
            if (draft == null) return NotFound();
            var html = await _renderer.RenderPageAsync(draft);
            return Content(html, "text/html; charset=utf-8");
        }
    }
}
