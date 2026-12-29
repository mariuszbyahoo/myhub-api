using System;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// One counted view of a video by one viewer (KAN-159). Used only to de-duplicate (one view per viewer per
    /// video per 24 h); the running total lives in <see cref="VideoMetadata.ViewCount"/>, which is incremented in
    /// the same transaction as the insert. Rows are purged after 30 days by the retention worker; the total is kept.
    /// <para>
    /// PRIVACY: <see cref="ViewerKey"/> is <c>user:{userId}</c> for a signed-in viewer, otherwise
    /// <c>anon:{SHA-256(dailySalt + IP + User-Agent)}</c>. The daily salt is derived from a config secret and the
    /// UTC date and is never stored, so neither the IP nor an unsalted hash of it is ever persisted.
    /// </para>
    /// </summary>
    public class VideoView
    {
        public Guid Id { get; set; }

        /// <summary>The viewed <see cref="VideoMetadata"/> id. Cascade-deleted with the video.</summary>
        public Guid VideoId { get; set; }

        /// <summary><c>user:{userId}</c> or <c>anon:{64 hex chars}</c>. See the class remarks.</summary>
        public string ViewerKey { get; set; } = string.Empty;

        /// <summary>When the view was counted (UTC).</summary>
        public DateTime ViewedAt { get; set; }
    }
}
