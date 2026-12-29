using System;
using System.Collections.Generic;
using System.Linq;

namespace MyHub.VideoHosting.DTOs.Sections
{
    /// <summary>
    /// Validation for <see cref="TilesSection"/>. Tile links are rendered as an href for every visitor, so only
    /// absolute http(s) URLs and paths on this site enter a document: no javascript:, data: or any other scheme.
    /// </summary>
    public static class TileRules
    {
        public const int MaxTextLength = 200;

        /// <summary>Returns null when every tiles section in <paramref name="sections"/> is valid, else a message.</summary>
        public static string? Validate(IEnumerable<Section> sections)
        {
            var i = 0;
            foreach (var s in sections)
            {
                if (s is TilesSection tiles)
                {
                    for (var t = 0; t < tiles.Items.Count; t++)
                    {
                        var error = ValidateOne(tiles.Items[t]);
                        if (error != null) return $"Section {i} (tiles), tile {t}: {error}";
                    }
                }
                i++;
            }
            return null;
        }

        public static string? ValidateOne(TileItem tile)
        {
            if (string.IsNullOrWhiteSpace(tile.Title)) return "title is required.";
            if (string.IsNullOrWhiteSpace(tile.CtaLabel)) return "ctaLabel is required.";
            if (new[] { tile.Title, tile.CtaLabel, tile.PriceLabel }.Any(x => x?.Length > MaxTextLength))
                return $"texts must be at most {MaxTextLength} characters.";
            if (!LinkRules.IsLink(tile.Url)) return "url " + LinkRules.LinkMessage;
            if (!string.IsNullOrEmpty(tile.ImageUrl) && !LinkRules.IsImage(tile.ImageUrl))
                return "imageUrl " + LinkRules.ImageMessage;
            return null;
        }
    }
}
