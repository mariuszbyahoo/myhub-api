using System;

namespace MyHub.VideoHosting.DTOs.Pages
{
    /// <summary>A selectable film for the VideoShowcase editor picker (and the shape the SSR island props
    /// use): id, title, and a public poster URL. No playback token / time-limited URL.</summary>
    public class ShowcaseFilmDto
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? PosterUrl { get; set; }
    }
}
