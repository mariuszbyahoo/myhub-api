using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This registered user likes this video" (KAN-160). The COMPOSITE primary key (<see cref="UserId"/>,
    /// <see cref="VideoId"/>) is the unique constraint that makes PUT /Films/{id}/like idempotent at the DB level:
    /// a second like inserts nothing (INSERT ... ON CONFLICT DO NOTHING), so <see cref="VideoMetadata.LikeCount"/>
    /// is incremented at most once per (user, video). The total is maintained in the same transaction as the
    /// insert/delete of this row.
    /// <para>
    /// Cascades from the video. Deliberately NO FK to AspNetUsers — the same choice as
    /// <see cref="AnnouncementDismissal"/>: it keeps this table off the account-deletion path.
    /// </para>
    /// </summary>
    public class VideoLike
    {
        /// <summary>ASP.NET Identity user id, stored LOWERCASE (the JWT nameid claim may be upper-cased).</summary>
        public string UserId { get; set; } = string.Empty;

        /// <summary>The liked <see cref="VideoMetadata"/> id. Cascade-deleted with the video.</summary>
        public Guid VideoId { get; set; }

        /// <summary>When the like was recorded (UTC).</summary>
        public DateTime CreatedAt { get; set; }
    }
}
