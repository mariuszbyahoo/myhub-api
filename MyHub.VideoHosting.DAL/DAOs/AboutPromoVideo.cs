using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// Membership in this table is the SOLE source of truth for "is this film an /about promo video".
    /// It is NEVER mirrored as a boolean on <see cref="VideoMetadata"/>: a marked film is derived by
    /// EXISTS/JOIN against this table (playable everywhere, hidden from the library). Ordering lives here
    /// too (Position), so a reorder touches only this small table and a deleted film falls off via FK
    /// cascade. Mirrors <see cref="FeaturedVideo"/>.
    /// </summary>
    public class AboutPromoVideo
    {
        public Guid Id { get; set; }
        /// <summary>FK to the promoted film. UNIQUE — a film is a promo at most once.</summary>
        public Guid VideosMetadataId { get; set; }
        /// <summary>Contiguous carousel order (0..n-1).</summary>
        public int Position { get; set; }
        public VideoMetadata VideoMetadata { get; set; }
    }
}
