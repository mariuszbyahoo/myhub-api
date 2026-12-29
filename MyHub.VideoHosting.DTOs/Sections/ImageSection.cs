namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>One picture with its alt text and an optional caption. <see cref="GallerySection"/> uses the caption as
    /// the alt text and has no single-image form.</summary>
    public class ImageSection : Section
    {
        public string ImageUrl { get; set; } = string.Empty;

        /// <summary>What the picture shows, for screen readers. Required.</summary>
        public string Alt { get; set; } = string.Empty;

        public string? Caption { get; set; }
    }
}
