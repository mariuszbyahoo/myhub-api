using System.Text.Json;
using MyHub.VideoHosting.API.Helpers;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OutputCaching;

namespace MyHub.VideoHosting.API.Controllers
{
    /// <summary>
    /// The PUBLIC, server-rendered marketing route for the Section Engine — anonymous, full HTML.
    /// Deliberately mounted under the distinct "/pages" prefix on the EXISTING API host (NOT root, NOT a
    /// Traefik host-split): it cannot collide with the JSON controllers (/Films, /blobs, /Settings,
    /// /About, …) or the SPA. Serving this at myhub.com.pl/{slug} with edge-cache is a separate,
    /// reviewed routing step (see the deferred Traefik note in the L1 report).
    ///
    /// Responses are output-cached and tagged "page:{slug}" so L3 Publish can evict a single page's
    /// cache instantly (IOutputCacheStore.EvictByTagAsync) — the eviction seam is wired now.
    /// </summary>
    [ApiController]
    [Route("pages")]
    public class PagesController : ControllerBase
    {
        // OutputCache tag for the nav response. Publish/meta-edit/delete evict this so the auto-nav updates
        // on any nav-affecting mutation (not on the 5-min safety-net TTL). A dedicated tag — not page:{slug}
        // — because a newly-published nav page isn't in the currently-cached nav entry's per-slug tags.
        public const string NavCacheTag = "pages:nav";

        private readonly IPageService _pages;
        private readonly ISectionRenderer _renderer;
        private readonly IEntryNoticeRenderer _entryNotice;

        public PagesController(IPageService pages, ISectionRenderer renderer, IEntryNoticeRenderer entryNotice)
        {
            _pages = pages;
            _renderer = renderer;
            _entryNotice = entryNotice;
        }

        // GET /pages  (and /pages/) -> the home page.
        [HttpGet("")]
        [OutputCache(PolicyName = "MarketingPage")]
        public async Task<IActionResult> Home()
        {
            var page = await _pages.GetHome();
            return await RenderOrNotFound(page, page?.Slug ?? "__home__");
        }

        // GET /pages/{slug} -> the published page at that slug.
        [HttpGet("{slug}")]
        [OutputCache(PolicyName = "MarketingPage")]
        public async Task<IActionResult> BySlug(string slug)
        {
            var page = await _pages.GetPublishedBySlug(slug);
            return await RenderOrNotFound(page, slug);
        }

        // GET /pages/nav -> the auto-generated left-nav entries (published + InAppCsr + ShowInNav),
        // ordered by NavOrder then Title. Anonymous — drives the SPA's data-driven left nav for all
        // visitors. OutputCached under NavCacheTag so Publish/meta-edit/delete evict it (updates on
        // publish, not on the 5-min TTL). Declared BEFORE {slug}/... so the literal wins routing anyway.
        [HttpGet("nav")]
        [OutputCache(PolicyName = "MarketingPage")]
        public async Task<IActionResult> Nav()
        {
            HttpContext.Features.Get<IOutputCacheFeature>()?.Context.Tags.Add(NavCacheTag);
            Response.Headers["Cache-Control"] = "public, max-age=300, s-maxage=300";
            var items = await _pages.GetNav();
            return Ok(items);
        }

        // GET /pages/{slug}/doc -> the published page as JSON, for the IN-APP CSR renderer (React
        // <SectionRenderer> at /p/{slug}). Anonymous; 404 when the slug is unknown or never published
        // (PublishedDoc == null). Serialized with the SHARED SectionJson.Options so the wire shape matches
        // storage exactly: camelCase, the polymorphic "type" discriminator as a STRING, and enums
        // (RenderMode, section CtaMode) as STRING names. The marketing HTML endpoints above are untouched.
        [HttpGet("{slug}/doc")]
        [OutputCache(PolicyName = "MarketingPage")]
        public async Task<IActionResult> Doc(string slug)
        {
            var page = await _pages.GetPublishedBySlug(slug);
            if (page == null) return NotFound();

            // Same per-page cache tag as the HTML endpoints, so L3 Publish evicts this too.
            HttpContext.Features.Get<IOutputCacheFeature>()?.Context.Tags.Add($"page:{slug}");
            Response.Headers["Cache-Control"] = "public, max-age=300, s-maxage=300";

            return Content(JsonSerializer.Serialize(page, SectionJson.Options), "application/json");
        }

        private async Task<IActionResult> RenderOrNotFound(PublishedPage? page, string tagKey)
        {
            if (page == null) return NotFound(); // unknown slug OR PublishedDoc == null

            // Per-page cache tag so L3 Publish evicts exactly this page (the attribute's static Tags
            // can't vary per request — this is the dynamic-tag API).
            HttpContext.Features.Get<IOutputCacheFeature>()?.Context.Tags.Add($"page:{tagKey}");

            // Public marketing content -> a cacheable Cache-Control so a Cloudflare edge Cache Rule (a
            // separate dashboard step) can cache it at the edge, and browsers cache briefly. Independent
            // of the server-side OutputCache above (that's evicted on Publish; this is the downstream TTL).
            Response.Headers["Cache-Control"] = "public, max-age=300, s-maxage=300";

            // KAN-136: with the entry notice ON, the HTML depends on the visitor's acknowledgement cookie (an
            // acknowledged visitor gets no overlay), so it must never be shared- or browser-cached — the
            // same headers as GET /entry-notice/fragment. The server OutputCache varies on the same inputs
            // (EntryNoticeRenderer.CacheVaryKey, wired on the MarketingPage policy). With the notice OFF the
            // response is exactly what it was before.
            string? entryNotice = null;
            if (_entryNotice.IsEnabled())
            {
                Response.Headers["Cache-Control"] = "private, no-store";
                Response.Headers.Vary = "Cookie";
                entryNotice = _entryNotice.Render(Request);
            }

            var html = await _renderer.RenderPageAsync(page, entryNotice);
            return Content(html, "text/html; charset=utf-8");
        }
    }
}
