using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.DAOs
{
    /// <summary>
    /// DAO for Video metadata
    /// </summary>
    public class VideoMetadata 
    {
        /// <summary>
        /// Unique identifier
        /// </summary>
        public Guid Id { get; set; }
        /// <summary>
        /// Name to display
        /// </summary>
        public string Name { get; set; }
        /// <summary>
        /// Description to display below the film
        /// </summary>
        public string Description { get; set; }
        /// <summary>
        /// Length of a video to display on FilmsList
        /// </summary>
        public string Length { get; set; }
        /// <summary>
        /// Numeric duration in whole seconds, probed by ffprobe during transcode (KAN-157). NULL for rows
        /// transcoded before the column existed until the manual duration backfill runs, or when the probe
        /// returned nothing. Length stays as the admin-typed display string.
        /// </summary>
        public int? DurationSeconds { get; set; }
        /// <summary>
        /// Total counted views (KAN-159), denormalised. Incremented atomically by POST /Films/{id}/view only when
        /// the viewer has no counted view of this video in the last 24 h. Never decremented: purging old
        /// VideoView rows after 30 days keeps this total.
        /// </summary>
        public long ViewCount { get; set; }
        /// <summary>
        /// Number of registered users who like this video (KAN-160), denormalised. Changed only by
        /// PUT/DELETE /Films/{id}/like, by exactly +1/-1 in the same transaction that inserts/deletes the
        /// VideoLike row, so it always equals the number of VideoLike rows for this video.
        /// </summary>
        public int LikeCount { get; set; }
        /// <summary>
        /// Name of the Thumbnail file (including format)
        /// </summary>
        public string ThumbnailName { get; set; }
        /// <summary>
        /// URL of the blob storing the video
        /// </summary>
        public string BlobUrl { get; set; }
        /// <summary>
        /// TRUE = public (anyone, incl. anonymous, can watch — the "Free" tier). The authoritative public
        /// flag. Default FALSE (gated). Only the access service (PUT /Films/{id}/access) may write this.
        /// </summary>
        public bool IsPublic { get; set; }
        /// <summary>
        /// TRUE (default) = an active subscription unlocks this gated video (it's in the subscription
        /// library). FALSE = buy-outright only (not in the subscription). Ignored when IsPublic. Only the
        /// access service may write this. THE access rule lives solely in ContentAccessResolver.
        /// </summary>
        public bool IncludedInSubscription { get; set; } = true;
        /// <summary>
        /// TRUE = any AUTHENTICATED user may watch this gated video, regardless of subscription or
        /// entitlement (the "free for registered users" tier). Anonymous callers are still refused. Default
        /// FALSE, so existing rows are unchanged. Ignored when IsPublic. Only the access service may write
        /// this. THE access rule lives solely in ContentAccessResolver.
        /// </summary>
        public bool FreeForRegistered { get; set; }
        /// <summary>
        /// TRUE (default) = comments are allowed on this video. The PER-VIDEO half of the comments
        /// switch; the other half is the global MyHubSettings.CommentsEnabled. Effective =
        /// global AND this. Enforced server-side on POST /api/comments.
        /// </summary>
        public bool CommentsEnabled { get; set; } = true;
        /// <summary>
        /// When this video has been uploaded
        /// </summary>
        public DateTimeOffset CreatedOn { get; set; }
        /// <summary>
        /// Storage-relative path of the HLS master playlist (e.g. "videos/{id}/master.m3u8").
        /// Null until a 2D transcode completes.
        /// </summary>
        public string? HlsMasterPlaylistPath { get; set; }
        /// <summary>
        /// The processing-job id this video was transcoded under. R2 keys are laid out as
        /// videos/{JobId}/... — DISTINCT from Id (the metadata id). Stored so playback resolves the R2 key
        /// from an EXPLICIT column instead of parsing the job id back out of HlsMasterPlaylistPath. Null for
        /// legacy rows created before the column (the migration backfills it from the path).
        /// </summary>
        public Guid? JobId { get; set; }
        /// <summary>
        /// JSON map of quality label -> HLS variant playlist path, produced by the 2D ladder.
        /// </summary>
        public string? AvailableQualities { get; set; }
        /// <summary>
        /// 2D/VR declaration; determines which storage provider/pipeline served this video.
        /// </summary>
        public VideoFormat VideoFormat { get; set; } = VideoFormat.TwoD;

        // ── VR / DeoVR descriptor fields (persisted from the upload; consumed by DeoVRService). ──
        /// <summary>Whether this is a stereoscopic 3D VR video. NULL for 2D (DeoVR fallback: true).</summary>
        public bool? Is3d { get; set; }
        /// <summary>DeoVR stereo mode: "tb" (top-bottom), "sbs" (side-by-side), "off" (mono). NULL for 2D.</summary>
        public string? StereoMode { get; set; }
        /// <summary>DeoVR screen type: "sphere","dome","flat","fisheye","mkx200","rf52". NULL for 2D.</summary>
        public string? ScreenType { get; set; }
        /// <summary>
        /// ASP.NET Identity user id of the uploader/owner (optional).
        /// </summary>
        public string? OwnerId { get; set; }
        /// <summary>
        /// Collection this video belongs to. NULL = the "default collection", which is NOT a
        /// purchasable unit in the MVP: null-collection videos are unlockable only per-video or via
        /// subscription, and a collection-level entitlement never applies to them.
        /// </summary>
        public Guid? CollectionId { get; set; }
        public Collection? Collection { get; set; }
    }
}
