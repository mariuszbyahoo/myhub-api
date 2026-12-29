using System;
using System.Collections.Generic;

namespace MyHub.VideoHosting.DTOs.About
{
    /// <summary>Body of PUT /Films/{id}/promo — mark (true) or unmark (false) a film as an /about promo.</summary>
    public class SetPromoRequest
    {
        public bool IsPromo { get; set; }
    }

    /// <summary>Body of PUT /About/promos/order — the carousel order (must equal the current promo set).</summary>
    public class ReorderPromosRequest
    {
        public List<Guid> OrderedVideoIds { get; set; } = new();
    }

    /// <summary>One entry of GET /About/promos: the player needs the metadata id, a poster, and a signed
    /// playback manifest URL (promo films are publicly playable, so anonymous callers get a token).</summary>
    public class PromoVideoDto
    {
        public Guid MetadataId { get; set; }
        public string? PosterUrl { get; set; }
        public string ManifestUrl { get; set; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; set; }
    }
}
