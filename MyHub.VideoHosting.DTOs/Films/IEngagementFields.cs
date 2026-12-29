using System;

namespace MyHub.VideoHosting.DTOs.Films
{
    /// <summary>
    /// The engagement fields shared by <see cref="FilmTileDto"/> and <see cref="VideoMetadataDto"/> (KAN-164), so one
    /// mapper fills them identically on every surface. The counts are public; the three per-user fields are only
    /// ever set for the AUTHENTICATED viewer and stay false/null for an anonymous one.
    /// </summary>
    public interface IEngagementFields
    {
        Guid Id { get; }
        /// <summary>Total counted views (denormalised VideoMetadata.ViewCount).</summary>
        long ViewCount { get; set; }
        /// <summary>Number of registered users who like the video (denormalised VideoMetadata.LikeCount).</summary>
        int LikeCount { get; set; }
        /// <summary>TRUE when the authenticated viewer likes the video. Always false for an anonymous viewer.</summary>
        bool LikedByMe { get; set; }
        /// <summary>TRUE when the video is on the authenticated viewer's watchlist. Always false for an anonymous viewer.</summary>
        bool InWatchlist { get; set; }
        /// <summary>The authenticated viewer's saved position in whole seconds, or null when none is saved (always null
        /// for an anonymous viewer).</summary>
        int? ProgressSeconds { get; set; }
    }
}
