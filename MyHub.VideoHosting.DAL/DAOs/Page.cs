using System;
using System.Collections.Generic;
using MyHub.VideoHosting.DTOs.Pages;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// The unit of authoring for the Section Engine: an ordered list of Sections, slug-addressable.
    /// Each instance has N pages, exactly one <see cref="IsHome"/> (enforced by a filtered-unique index).
    ///
    /// Storage = the Page as a single JSONB document (no Section table): <see cref="DraftDoc"/> is the
    /// set being edited, <see cref="PublishedDoc"/> is what the public sees (null = never published).
    /// Both map to jsonb via ONE shared serializer (SectionJson.Options) also used by the renderer, so a
    /// document round-trips identically. Publish (L3) copies Draft → Published atomically + busts the
    /// render cache. L1 only reads PublishedDoc (seeded); the editor + SaveDraft/Publish land in L3.
    /// </summary>
    public class Page
    {
        public Guid Id { get; set; }
        public string Slug { get; set; } = string.Empty;
        public bool IsHome { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? MetaDescription { get; set; }
        public string? OgImageKey { get; set; }
        public List<Section>? DraftDoc { get; set; }
        public List<Section>? PublishedDoc { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? PublishedAt { get; set; }

        // ── Page-types redesign, phase 0 (additive; NOT consumed by rendering yet) ─────────────────────
        /// <summary>How the page is rendered (InAppCsr default vs MarketingSsr). Chosen in the editor.</summary>
        public PageRenderMode RenderMode { get; set; } = PageRenderMode.InAppCsr;
        /// <summary>Opt-in: show this page as an auto-generated left-nav link. Default false keeps
        /// About/showcase/home out of the nav until explicitly enabled.</summary>
        public bool ShowInNav { get; set; }
        /// <summary>Sort order within the left nav (lower first); ties broken by Title.</summary>
        public int NavOrder { get; set; }
        /// <summary>Optional nav grouping / URL segment for in-app pages (null = ungrouped).</summary>
        public string? NavCategory { get; set; }
        /// <summary>A promoted clean marketing path (e.g. "/pricing"); null = the page lives at its default
        /// namespaced URL. Admin-set on ticket fulfilment — read-only in the editor.</summary>
        public string? CleanUrl { get; set; }
        /// <summary>The page's own preset and token overrides (jsonb); null = the instance's theme.</summary>
        public PageTheme? Theme { get; set; }
        public PageLayout Layout { get; set; }
    }
}
