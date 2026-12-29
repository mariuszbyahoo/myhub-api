using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>Social proof — an optional heading + N quotes, each with an author and optional role.</summary>
    public class TestimonialsSection : Section
    {
        public string? Heading { get; set; }
        public List<Testimonial> Items { get; set; } = new();
    }

    public class Testimonial
    {
        public string Quote { get; set; } = string.Empty;
        public string Author { get; set; } = string.Empty;
        public string? Role { get; set; }

        /// <summary>A third line, e.g. "owczarek, 3 lata".</summary>
        public string? Meta { get; set; }
    }
}
