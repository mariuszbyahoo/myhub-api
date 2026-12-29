namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// An external, self-contained web page shown in a sandboxed iframe (e.g. an interactive demo). The URL
    /// must match one of the configured allowlisted prefixes (<see cref="EmbedRules"/>); the check runs when
    /// the draft is saved, so a published document only ever contains allowlisted URLs.
    /// </summary>
    public class EmbedSection : Section
    {
        public string? Heading { get; set; }

        /// <summary>Absolute https URL of the page to embed.</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>Accessible name of the iframe (required: screen readers announce it).</summary>
        public string Title { get; set; } = string.Empty;

        /// <summary>Frame height in CSS px; clamped to [<see cref="EmbedRules.MinHeight"/>, <see cref="EmbedRules.MaxHeight"/>].</summary>
        public int Height { get; set; } = EmbedRules.DefaultHeight;

        /// <summary>Optional caption under the frame (e.g. a link to the source).</summary>
        public string? Caption { get; set; }
    }
}
