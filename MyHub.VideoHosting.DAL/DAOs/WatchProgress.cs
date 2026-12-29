using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// "This registered user stopped this video at this position" (KAN-162, continue watching). The COMPOSITE
    /// primary key (<see cref="UserId"/>, <see cref="VideoId"/>) is the unique constraint behind the upsert of
    /// PUT /me/progress/{videoId} (INSERT ... ON CONFLICT DO UPDATE, last write wins).
    /// <para>
    /// "Finished" is not stored: a row whose position is at or past 95 % of the video's DurationSeconds is finished
    /// and drops out of the in-progress list, but the row is kept (a later PUT can move it back into progress).
    /// </para>
    /// <para>
    /// Cascade-deleted with the video. Deliberately NO FK to AspNetUsers — the same choice as
    /// <see cref="VideoLike"/> and <see cref="WatchlistItem"/>.
    /// </para>
    /// </summary>
    public class WatchProgress
    {
        /// <summary>ASP.NET Identity user id, stored LOWERCASE (the JWT nameid claim may be upper-cased).</summary>
        public string UserId { get; set; } = string.Empty;

        /// <summary>The <see cref="VideoMetadata"/> id. Cascade-deleted with the video.</summary>
        public Guid VideoId { get; set; }

        /// <summary>Playback position in whole seconds, clamped to [0, DurationSeconds] when the duration is known.</summary>
        public int PositionSeconds { get; set; }

        /// <summary>When the position was last written (UTC). The list is ordered by this, most recent first.</summary>
        public DateTime UpdatedAt { get; set; }
    }
}
