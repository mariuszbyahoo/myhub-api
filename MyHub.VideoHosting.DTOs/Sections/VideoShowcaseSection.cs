using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// A curated video showcase rendered as an inline hls.js CLIENT ISLAND inside the SSR page. Authoring
    /// is an optional heading + an ORDERED list of film ids (chosen in the editor from promo-marked 2D
    /// films). The Razor partial resolves each id to { id, title, posterUrl } (promo-marked 2D only; VR /
    /// non-eligible ids are skipped) and emits a mount div whose data-props carry ONLY long-lived,
    /// non-secret data — NO HMAC playback token, NO time-limited URL (the /showcase HTML is OutputCached +
    /// CF-edge-cached). The island fetches the playback descriptor client-side at play time.
    /// </summary>
    public class VideoShowcaseSection : Section
    {
        public string? Heading { get; set; }
        public List<Guid> FilmIds { get; set; } = new();
    }
}
