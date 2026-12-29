using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>Frequently-asked questions — an optional heading + N question/answer pairs.</summary>
    public class FaqSection : Section
    {
        public string? Heading { get; set; }
        public List<FaqItem> Items { get; set; } = new();
    }

    public class FaqItem
    {
        public string Question { get; set; } = string.Empty;
        public string Answer { get; set; } = string.Empty;
    }
}
