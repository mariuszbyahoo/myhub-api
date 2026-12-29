using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// A grid of cards that each link to another page, on this site or elsewhere.
    /// Nothing here is purchasable: <see cref="TileItem.PriceLabel"/> is display text only. Links are checked
    /// by <see cref="TileRules"/> when the draft is saved.
    /// </summary>
    public class TilesSection : Section
    {
        public string? Heading { get; set; }
        public List<TileItem> Items { get; set; } = new();
    }

    public class TileItem
    {
        public string Title { get; set; } = string.Empty;

        /// <summary>Free text such as "997 zł". Empty = no price line.</summary>
        public string? PriceLabel { get; set; }

        public string CtaLabel { get; set; } = string.Empty;

        /// <summary>Absolute http(s) URL, opened in a new tab, or a path on this site ("/p/x"), opened in the same one.</summary>
        public string Url { get; set; } = string.Empty;

        /// <summary>Optional picture: an absolute https URL or a path on this site.</summary>
        public string? ImageUrl { get; set; }
    }
}
