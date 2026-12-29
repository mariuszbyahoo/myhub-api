using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This registered user saved this video to their watchlist" (KAN-161). The COMPOSITE primary key
    /// (<see cref="UserId"/>, <see cref="VideoId"/>) is the unique constraint that makes
    /// PUT /me/watchlist/{videoId} idempotent at the DB level (INSERT ... ON CONFLICT DO NOTHING).
    /// <para>
    /// Cascade-deleted with the video, so items for deleted videos disappear. Deliberately NO FK to AspNetUsers —
    /// the same choice as <see cref="VideoLike"/> and <see cref="AnnouncementDismissal"/>.
    /// </para>
    /// </summary>
    public class WatchlistItem
    {
        /// <summary>ASP.NET Identity user id, stored LOWERCASE (the JWT nameid claim may be upper-cased).</summary>
        public string UserId { get; set; } = string.Empty;

        /// <summary>The saved <see cref="VideoMetadata"/> id. Cascade-deleted with the video.</summary>
        public Guid VideoId { get; set; }

        /// <summary>When the video was added (UTC). The list is ordered by this, newest first.</summary>
        public DateTime AddedAt { get; set; }
    }
}
