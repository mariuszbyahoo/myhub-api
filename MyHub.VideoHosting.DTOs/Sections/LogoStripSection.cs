using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>A row of partner/client logos — an optional heading + N logos (image URL, optional alt,
    /// optional link). Image URLs are author-supplied (no upload here; that's L4).</summary>
    public class LogoStripSection : Section
    {
        public string? Heading { get; set; }
        public List<LogoItem> Logos { get; set; } = new();
    }

    public class LogoItem
    {
        public string ImageUrl { get; set; } = string.Empty;
        public string? Alt { get; set; }
        public string? Url { get; set; }
    }
}
