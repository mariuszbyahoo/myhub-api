using System.Text.Json.Serialization;
using MyHub.VideoHosting.DTOs.Sections;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>Body of PATCH /admin/pages/{slug}/meta — the page-level SEO/social fields plus the
    /// page-types redesign settings (render mode + nav). CleanUrl is admin-set on ticket fulfilment and
    /// is deliberately NOT editable here.</summary>
    public class UpdatePageMetaRequest
    {
        public string Title { get; set; } = string.Empty;
        public string? MetaDescription { get; set; }
        public string? OgImageKey { get; set; }

        // ── Page-types redesign, phase 0 (stored, not yet consumed by rendering) ───────────────────────
        // Accept BOTH the string enum name ("InAppCsr"/"MarketingSsr") — the form the API emits on the
        // output side — AND the integer the editor sends (AllowIntegerValues defaults true). Scoped to this
        // property: no global JSON change, no effect on any other endpoint's enum shape.
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public PageRenderMode RenderMode { get; set; } = PageRenderMode.InAppCsr;
        public bool ShowInNav { get; set; }
        public int NavOrder { get; set; }
        public string? NavCategory { get; set; }

        /// <summary>Null = the instance's theme. Checked by <see cref="PageTheme.Validate"/>.</summary>
        public PageTheme? Theme { get; set; }
        [JsonConverter(typeof(CamelCaseEnumConverter))]
        public PageLayout Layout { get; set; }
    }
}
