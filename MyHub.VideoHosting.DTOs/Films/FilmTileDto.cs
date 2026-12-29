using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DTOs.Films
{
    public class FilmTileDto : IEngagementFields
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public string ThumbnailName { get; set; }
        /// <summary>Public poster URL ({media}/thumbnails/{id}.jpg); null when no thumbnail exists (client falls back to the gradient poster).</summary>
        public string? ThumbnailUrl { get; set; }
        /// <summary>TRUE = public/anonymous-viewable ("Free"). Authoritative public flag the client mirrors.</summary>
        public bool IsPublic { get; set; }
        /// <summary>Whether a subscription grants access to this gated video (default true). Mirrors the
        /// server rule so the client can derive hasAccess/canBuy — the server still gates playback.</summary>
        public bool IncludedInSubscription { get; set; } = true;
        /// <summary>Whether any authenticated user may watch this gated video (default false). Mirrors the
        /// server rule for the client's hasAccess — the server still gates playback.</summary>
        public bool FreeForRegistered { get; set; }
        /// <summary>Whether an active one-time ContentPrice exists (existence only). Drives canBuy: no price
        /// => a lock, never a cart.</summary>
        public bool HasOneTimePrice { get; set; }
        /// <summary>The active one-time price (amount+currency) for display, or null. Comes via the films
        /// join so tiles never call /ContentPrices/for.</summary>
        public OneTimePriceInfo? OneTimePrice { get; set; }
        /// <summary>
        /// TRUE when the AUTHENTICATED viewer holds a non-withdrawn entitlement covering this video —
        /// directly, or through a collection they bought that contains it. Server-computed so the client
        /// never has to infer collection ownership from per-video entitlements. Always false for an
        /// anonymous viewer. NOT an access flag: a purchase still inside its cooling-off window is
        /// owned = true while playback is still refused, so this drives the "Purchased" label only.
        /// </summary>
        public bool Owned { get; set; }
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
        public string CreatedOn { get; set; }
        public string BlobUrl { get; set; }

        public FilmTileDto(Guid id, string name, string description, string thumbnailName, string length, string createdOn, string blobUrl)
        {
            Id = id;
            Name = name;
            Description = description;
            ThumbnailName = thumbnailName;
            Length = length;
            CreatedOn = createdOn;
            BlobUrl = blobUrl;
        }
    }
}
