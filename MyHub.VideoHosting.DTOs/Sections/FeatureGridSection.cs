using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>A grid of feature cards — an optional heading + N items, each an optional icon (emoji or
    /// short text), a title, and a body. An item can also carry a badge, a link (then the whole card is the link) and a
    /// note.</summary>
    public class FeatureGridSection : Section
    {
        public string? Heading { get; set; }
        public List<FeatureItem> Items { get; set; } = new();
    }

    public class FeatureItem
    {
        public string? Icon { get; set; }
        public string Title { get; set; } = string.Empty;
        public string Body { get; set; } = string.Empty;

        /// <summary>A number or one emoji / short symbol (at most <see cref="MaxBadgeLength"/> characters) in a filled circle.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Badge { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public FeatureLink? Link { get; set; }

        /// <summary>A small secondary line in a subtle box under the text. Plain text: no markup, no links.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Note { get; set; }

        public const int MaxBadgeLength = 8;
        public const int MaxNoteLength = 300;
    }

    public class FeatureLink
    {
        public string Url { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }
}
