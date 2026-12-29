using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace MyHub.VideoHosting.Services
{
    /// <summary>
    /// The one owner of marketing-page reads AND writes (mirrors SettingsService). Public reads project
    /// PublishedDoc to a render-ready <see cref="PublishedPage"/> and cache it PROCESS-WIDE (IMemoryCache is
    /// a singleton) keyed by slug (+ a dedicated home key). Admin writes mutate the DRAFT (SaveDraft) or copy
    /// Draft → Published (Publish); Publish/Delete invalidate the cache so a change is live immediately (ad2).
    ///
    /// Only pages that EXIST + are published are cached — a miss is never cached, so a flood of requests for
    /// random unknown slugs can't grow the cache unbounded.
    /// </summary>
    public class PageService : IPageService
    {
        private readonly AppDbContext _db;
        private readonly IMemoryCache _cache;
        public const string CacheKeyPrefix = "page:";
        // A stable, slug-space-safe key for the home page (slugs never contain the double underscore form).
        public const string HomeCacheKey = "page:__home__";

        public PageService(AppDbContext db, IMemoryCache cache)
        {
            _db = db;
            _cache = cache;
        }

        // ── Public reads ─────────────────────────────────────────────────────────────────────────────

        public async Task<PublishedPage?> GetPublishedBySlug(string slug)
        {
            if (string.IsNullOrWhiteSpace(slug)) return null;
            var key = CacheKeyPrefix + slug.ToLowerInvariant();
            if (_cache.TryGetValue(key, out PublishedPage? cached)) return cached;

            var entity = await _db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug);
            var model = MapPublished(entity);
            if (model != null) _cache.Set(key, model); // positive cache only
            return model;
        }

        public async Task<PublishedPage?> GetHome()
        {
            if (_cache.TryGetValue(HomeCacheKey, out PublishedPage? cached)) return cached;

            var entity = await _db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.IsHome);
            var model = MapPublished(entity);
            if (model != null) _cache.Set(HomeCacheKey, model);
            return model;
        }

        public void Invalidate(string slug)
        {
            if (!string.IsNullOrWhiteSpace(slug))
                _cache.Remove(CacheKeyPrefix + slug.ToLowerInvariant());
            _cache.Remove(HomeCacheKey);
        }

        // ── Admin authoring ──────────────────────────────────────────────────────────────────────────

        public async Task<IReadOnlyList<PageNavItem>> GetNav()
        {
            // Only published (PublishedAt != null), in-app (InAppCsr), nav-visible (ShowInNav) pages —
            // marketing pages and home are excluded by shape. Ordered NavOrder then Title.
            return await _db.Pages.AsNoTracking()
                .Where(p => p.RenderMode == PageRenderMode.InAppCsr && p.PublishedAt != null && p.ShowInNav)
                .OrderBy(p => p.NavOrder).ThenBy(p => p.Title)
                .Select(p => new PageNavItem
                {
                    Slug = p.Slug,
                    Title = p.Title,
                    NavCategory = p.NavCategory,
                    NavOrder = p.NavOrder,
                })
                .ToListAsync();
        }

        public async Task<IReadOnlyList<PageSummary>> ListPages()
        {
            return await _db.Pages.AsNoTracking()
                .OrderByDescending(p => p.IsHome).ThenBy(p => p.Slug)
                .Select(p => new PageSummary
                {
                    Slug = p.Slug,
                    Title = p.Title,
                    IsHome = p.IsHome,
                    // PublishedAt is set iff PublishedDoc is (both only in Publish + the seed) — and it's a
                    // scalar column, so this projects cleanly (a jsonb value-converted null-check does not).
                    IsPublished = p.PublishedAt != null,
                    UpdatedAt = p.UpdatedAt,
                    PublishedAt = p.PublishedAt,
                })
                .ToListAsync();
        }

        public async Task<PageMutationOutcome> CreatePage(string slug, string title)
        {
            slug = (slug ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(slug)) return PageMutationOutcome.NotFound; // caller validates shape

            if (await _db.Pages.AnyAsync(p => p.Slug == slug))
                return PageMutationOutcome.SlugConflict;

            _db.Pages.Add(new Page
            {
                Slug = slug,
                Title = title ?? string.Empty,
                IsHome = false,             // new pages are never home (the one home page is seeded)
                DraftDoc = new List<Section>(), // empty, editable draft
                PublishedDoc = null,        // unpublished until the first Publish -> public GET 404s
                UpdatedAt = DateTime.UtcNow,
            });
            await _db.SaveChangesAsync();
            return PageMutationOutcome.Ok;
        }

        public async Task<PublishedPage?> GetDraft(string slug)
        {
            if (string.IsNullOrWhiteSpace(slug)) return null;
            var entity = await _db.Pages.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == slug);
            if (entity == null) return null;
            return new PublishedPage
            {
                Slug = entity.Slug,
                IsHome = entity.IsHome,
                Title = entity.Title,
                MetaDescription = entity.MetaDescription,
                OgImageKey = entity.OgImageKey,
                Sections = entity.DraftDoc ?? new List<Section>(),
                RenderMode = entity.RenderMode,
                ShowInNav = entity.ShowInNav,
                NavOrder = entity.NavOrder,
                NavCategory = entity.NavCategory,
                CleanUrl = entity.CleanUrl,
                Theme = entity.Theme,
                Layout = entity.Layout,
            };
        }

        public async Task<PageMutationOutcome> SaveDraft(string slug, IReadOnlyList<Section> sections)
        {
            var page = await _db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
            if (page == null) return PageMutationOutcome.NotFound;

            // DRAFT ONLY — PublishedDoc is untouched, so the public GET keeps serving the old content.
            page.DraftDoc = (sections ?? new List<Section>()).ToList();
            page.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            return PageMutationOutcome.Ok; // no cache invalidation: the published view didn't change
        }

        public async Task<PageMutationOutcome> Publish(string slug)
        {
            var page = await _db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
            if (page == null) return PageMutationOutcome.NotFound;

            // Atomic whole-page publish: copy Draft -> Published in one SaveChanges. A fresh list so the two
            // documents never alias in the change tracker.
            page.PublishedDoc = page.DraftDoc == null ? new List<Section>() : new List<Section>(page.DraftDoc);
            var now = DateTime.UtcNow;
            page.PublishedAt = now;
            page.UpdatedAt = now;
            await _db.SaveChangesAsync();

            Invalidate(slug); // in-memory; the caller also evicts the OutputCache page:{slug} tag
            return PageMutationOutcome.Ok;
        }

        public async Task<PageMutationOutcome> DeletePage(string slug)
        {
            var page = await _db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
            if (page == null) return PageMutationOutcome.NotFound;

            _db.Pages.Remove(page);
            await _db.SaveChangesAsync();
            Invalidate(slug);
            return PageMutationOutcome.Ok;
        }

        public async Task<PageMutationOutcome> UpdateMeta(string slug, UpdatePageMetaRequest request)
        {
            if (request == null) return PageMutationOutcome.NotFound;
            var page = await _db.Pages.FirstOrDefaultAsync(p => p.Slug == slug);
            if (page == null) return PageMutationOutcome.NotFound;

            // Page-level meta (not in the doc) -> applies to the published head immediately.
            page.Title = request.Title ?? string.Empty;
            page.MetaDescription = string.IsNullOrWhiteSpace(request.MetaDescription) ? null : request.MetaDescription;
            page.OgImageKey = string.IsNullOrWhiteSpace(request.OgImageKey) ? null : request.OgImageKey;
            // Page-types settings (phase 0: stored, not yet consumed by rendering). CleanUrl is NOT set here.
            page.RenderMode = request.RenderMode;
            page.ShowInNav = request.ShowInNav;
            page.NavOrder = request.NavOrder;
            var navCategory = request.NavCategory?.Trim();
            page.NavCategory = string.IsNullOrEmpty(navCategory) ? null : navCategory;
            page.Theme = request.Theme is { IsEmpty: false } ? request.Theme : null;
            page.Layout = request.Layout;
            page.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            Invalidate(slug); // in-memory; the caller also evicts the OutputCache page:{slug} tag
            return PageMutationOutcome.Ok;
        }

        // Unpublished pages (PublishedDoc == null) map to null -> the public route 404s. Draft never leaks.
        private static PublishedPage? MapPublished(Page? e)
        {
            if (e?.PublishedDoc == null) return null;
            return new PublishedPage
            {
                Slug = e.Slug,
                IsHome = e.IsHome,
                Title = e.Title,
                MetaDescription = e.MetaDescription,
                OgImageKey = e.OgImageKey,
                Sections = e.PublishedDoc,
                RenderMode = e.RenderMode,
                ShowInNav = e.ShowInNav,
                NavOrder = e.NavOrder,
                NavCategory = e.NavCategory,
                CleanUrl = e.CleanUrl,
                Theme = e.Theme,
                Layout = e.Layout,
            };
        }
    }
}
