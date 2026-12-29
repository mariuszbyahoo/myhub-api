using System.Collections.Generic;
using System.Text.Json.Serialization;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>
    /// The public, render-ready projection of a Page's PublishedDoc — what IPageService hands to the
    /// SectionRenderer. A DTO (not the EF <c>Page</c> entity) because the layering is DAL → Contracts →
    /// DTOs: IPageService lives in Contracts (mirroring ISettingsService) and Contracts cannot reference
    /// the DAL. Draft state never appears here — only ever the published document.
    /// </summary>
    public class PublishedPage
    {
        public string Slug { get; set; } = string.Empty;
        public bool IsHome { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? MetaDescription { get; set; }
        public string? OgImageKey { get; set; }
        public IReadOnlyList<Section> Sections { get; set; } = new List<Section>();

        // Page-types redesign, phase 0: carried on the admin draft-read so the editor can round-trip these
        // settings (the renderer ignores them). CleanUrl is display-only in the editor (admin-set elsewhere).
        public PageRenderMode RenderMode { get; set; } = PageRenderMode.InAppCsr;
        public bool ShowInNav { get; set; }
        public int NavOrder { get; set; }
        public string? NavCategory { get; set; }
        public string? CleanUrl { get; set; }

        /// <summary>The page's own look. Null = the instance's theme.</summary>
        public PageTheme? Theme { get; set; }
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public PageLayout Layout { get; set; }
    }
}
