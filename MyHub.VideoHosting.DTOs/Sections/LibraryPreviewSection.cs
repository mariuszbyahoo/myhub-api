namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>The instance's newest films as a grid of tiles (title, Free or Members), each linking to the library.
    /// No film is stored here: the renderers ask the library, so the section is never out of date.</summary>
    public class LibraryPreviewSection : Section
    {
        public const int MinCount = 3, MaxCount = 9, DefaultCount = 6;

        public string? Heading { get; set; }

        /// <summary>How many films, <see cref="MinCount"/> to <see cref="MaxCount"/>.</summary>
        public int Count { get; set; } = DefaultCount;
    }
}
