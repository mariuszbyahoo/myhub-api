using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// One entry on the editorial "Polecane" (Featured) shelf: a hand-picked video at an admin-chosen
    /// ordinal. Membership = a row exists; order = <see cref="Position"/> (ascending). Separate from
    /// <see cref="VideoMetadata"/> so ordering is first-class and reorders touch only this small table.
    /// The FK cascades on delete, so removing a video removes it from the shelf automatically (no dangling
    /// reference). Featuring is pure metadata — it never affects the access resolver or the media Worker.
    /// </summary>
    public class FeaturedVideo
    {
        public Guid Id { get; set; }
        /// <summary>The featured video (FK -> VideosMetadata, unique: a video appears on the shelf at most once).</summary>
        public Guid VideoMetadataId { get; set; }
        /// <summary>Admin-defined ordinal, ascending. Normalised (gapless) by the full-list reorder.</summary>
        public int Position { get; set; }
        public VideoMetadata VideoMetadata { get; set; }
    }
}
