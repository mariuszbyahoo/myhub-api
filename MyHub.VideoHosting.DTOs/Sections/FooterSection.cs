using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>An author-defined footer — N columns of links + an optional copyright line.</summary>
    public class FooterSection : Section
    {
        public List<FooterColumn> Columns { get; set; } = new();
        public string? Copyright { get; set; }
    }

    public class FooterColumn
    {
        public string? Title { get; set; }
        public List<FooterLink> Links { get; set; } = new();
    }

    public class FooterLink
    {
        public string Label { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
    }
}
