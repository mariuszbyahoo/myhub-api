using System;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>A promo-marked 2D film reduced to what a VideoShowcase needs: id, title, and the thumbnail
    /// name (the poster URL is built from the R2 public base by the caller). No playback token / URL.</summary>
    public class PromoFilmRef
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? ThumbnailName { get; set; }
    }
}
