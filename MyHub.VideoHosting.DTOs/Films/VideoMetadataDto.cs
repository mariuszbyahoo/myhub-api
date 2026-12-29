using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DTOs.Films
{
    public class VideoMetadataDto : IEngagementFields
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
        /// <summary>Numeric duration in whole seconds (ffprobe'd at transcode). Null when unknown (a legacy
        /// row not yet backfilled). Additive: Length is unchanged for existing clients.</summary>
        public int? DurationSeconds { get; set; }
        /// <inheritdoc />
        public long ViewCount { get; set; }
        /// <inheritdoc />
        public int LikeCount { get; set; }
        /// <inheritdoc />
        public bool LikedByMe { get; set; }
        /// <inheritdoc />
        public bool InWatchlist { get; set; }
        /// <inheritdoc />
        public int? ProgressSeconds { get; set; }
        /// <summary>
        /// Name of the Thumbnail file (including format)
        /// </summary>
        public string ThumbnailName { get; set; }
        /// <summary>Public poster URL ({media}/thumbnails/{id}.jpg); null when no thumbnail exists (client falls back to the gradient).</summary>
        public string? ThumbnailUrl { get; set; }
        /// <summary>
        /// URL of the blob storing the video
        /// </summary>
        public string BlobUrl { get; set; }
        /// <summary>TRUE = public/anonymous-viewable ("Free"). The authoritative public flag.</summary>
        public bool IsPublic { get; set; }
        /// <summary>Whether an active subscription grants access to this gated video (default true). When
        /// false the video is one-time-purchase only and not part of the subscription library.</summary>
        public bool IncludedInSubscription { get; set; } = true;
        /// <summary>Whether any authenticated user may watch this gated video (default false). Ignored when
        /// IsPublic. Mirrored so the client can derive hasAccess — the server still gates playback.</summary>
        public bool FreeForRegistered { get; set; }
        /// <summary>Whether an active one-time ContentPrice exists (existence only).</summary>
        public bool HasOneTimePrice { get; set; }
        /// <summary>The active one-time price (amount+currency), or null — so the editor shows the current price.</summary>
        public OneTimePriceInfo? OneTimePrice { get; set; }
        /// <summary>Authoritative promo flag (AboutPromoVideos membership). A promo film is publicly
        /// playable everywhere, so the client mirrors this instead of recomputing access divergently.</summary>
        public bool IsAboutPromo { get; set; }
        /// <summary>Per-video comments switch (default true). The player reads this together with the
        /// public global flag to decide whether to render the comments section at all; the API is the
        /// authority and rejects a POST when either half is off.</summary>
        public bool CommentsEnabled { get; set; } = true;
        /// <summary>
        /// When this video has been uploaded
        /// </summary>
        public DateTimeOffset CreatedOn { get; set; }
        /// <summary>
        /// Collection this video belongs to (null = default collection). Lets the client offer a
        /// per-collection purchase when the video is part of a purchasable collection.
        /// </summary>
        public Guid? CollectionId { get; set; }
        /// <summary>The processing-job id the video was transcoded under (R2 keys live under
        /// videos/{JobId}/...). Lets DeoVR resolve the HLS master key from the EXPLICIT id via
        /// VideoStorageKeys, not by parsing it out of BlobUrl. Null for legacy rows (backfilled).</summary>
        public Guid? JobId { get; set; }
        /// <summary>VR: stereoscopic 3D flag (null for 2D). Consumed by the DeoVR descriptor; a non-null
        /// value is also the client's signal that a film is VR (route to the DeoVR deeplink).</summary>
        public bool? Is3d { get; set; }
        /// <summary>VR: DeoVR stereo mode ("tb"/"sbs"/"off"), null for 2D.</summary>
        public string? StereoMode { get; set; }
        /// <summary>VR: DeoVR screen type ("sphere"/"dome"/"flat"/"fisheye"/"mkx200"/"rf52"), null for 2D.</summary>
        public string? ScreenType { get; set; }

        public VideoMetadataDto(Guid id, string name, string description, string length, string thumbnailName, string blobUrl, DateTimeOffset createdOn)
        {
            Id = id;
            Name = name;
            Description = description;
            Length = length;
            ThumbnailName = thumbnailName;
            BlobUrl = blobUrl;
            CreatedOn = createdOn;
        }
    }
}
