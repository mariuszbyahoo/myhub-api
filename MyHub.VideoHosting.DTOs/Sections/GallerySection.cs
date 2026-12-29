using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>An image grid — an optional heading + N images (URL + optional caption). Image URLs are
    /// author-supplied (no upload here; that's L4).</summary>
    public class GallerySection : Section
    {
        public string? Heading { get; set; }
        public List<GalleryImage> Images { get; set; } = new();
    }

    public class GalleryImage
    {
        public string ImageUrl { get; set; } = string.Empty;
        public string? Caption { get; set; }
    }
}
