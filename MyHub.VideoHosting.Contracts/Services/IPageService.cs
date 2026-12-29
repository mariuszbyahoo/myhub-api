using System.Collections.Generic;
using System.Threading.Tasks;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>Outcome of a page mutation. <c>SlugConflict</c> = a page with that slug already exists
    /// (Create); <c>NotFound</c> = no page at that slug (Save/Publish/Delete). Never a silent no-op.</summary>
    public enum PageMutationOutcome { Ok, NotFound, SlugConflict }

    /// <summary>
    /// The SOLE reader AND writer of marketing pages — read + cache + invalidate, mirroring
    /// ISettingsService. Everything else asks it; nothing binds the Page storage directly. Returns the
    /// render-ready <see cref="PublishedPage"/> DTO (not the DAL entity) because the layering is
    /// DAL → Contracts → DTOs.
    ///
    /// Draft/Published split (L3a): the editor mutates the DRAFT via <see cref="SaveDraft"/>; the public
    /// GET keeps serving PublishedDoc, so a draft never leaks. <see cref="Publish"/> copies Draft → Published
    /// atomically and invalidates the in-memory cache (the caller also evicts the OutputCache tag). Fully
    /// RUNTIME — no restart to change a page (ad2).
    /// </summary>
    public interface IPageService
    {
        // ── Public reads (L1) ────────────────────────────────────────────────────────────────────────
        /// <summary>The published page at <paramref name="slug"/>, or null if it does not exist or was never published.</summary>
        Task<PublishedPage?> GetPublishedBySlug(string slug);

        /// <summary>The published home page (the single IsHome page), or null if none is published.</summary>
        Task<PublishedPage?> GetHome();

        /// <summary>Drop the cached render of <paramref name="slug"/> (and the home entry). Publish/Delete call this.</summary>
        void Invalidate(string slug);

        /// <summary>The auto-generated left-nav entries — published, InAppCsr, ShowInNav pages ordered by
        /// NavOrder then Title. Anonymous read (drives the SPA's data-driven left nav).</summary>
        Task<IReadOnlyList<PageNavItem>> GetNav();

        // ── Admin authoring (L3a) ────────────────────────────────────────────────────────────────────
        /// <summary>All pages (summaries), for the admin list.</summary>
        Task<IReadOnlyList<PageSummary>> ListPages();

        /// <summary>Create a new, UNPUBLISHED page (empty draft, no published doc). SlugConflict if it exists.</summary>
        Task<PageMutationOutcome> CreatePage(string slug, string title);

        /// <summary>The page's DRAFT as a render model (for the editor and the admin preview), or null if the
        /// page does not exist. Draft only — never the published doc.</summary>
        Task<PublishedPage?> GetDraft(string slug);

        /// <summary>Replace the page's DraftDoc ONLY (the public GET keeps serving PublishedDoc). NotFound if
        /// the page does not exist.</summary>
        Task<PageMutationOutcome> SaveDraft(string slug, IReadOnlyList<Section> sections);

        /// <summary>Copy DraftDoc → PublishedDoc atomically, set PublishedAt, and invalidate the in-memory
        /// cache. NotFound if the page does not exist. (The caller evicts the OutputCache page:{slug} tag.)</summary>
        Task<PageMutationOutcome> Publish(string slug);

        /// <summary>Delete the page and invalidate its cache. NotFound if it does not exist.</summary>
        Task<PageMutationOutcome> DeletePage(string slug);

        /// <summary>Update the page-level meta — SEO/social (Title, MetaDescription, OgImageKey) plus the
        /// page-types settings (RenderMode, ShowInNav, NavOrder, NavCategory). NOT part of the Draft/Published
        /// doc, so it applies immediately; invalidates the cache. CleanUrl is admin-set elsewhere, never here.
        /// NotFound if the page does not exist.</summary>
        Task<PageMutationOutcome> UpdateMeta(string slug, UpdatePageMetaRequest request);
    }
}
