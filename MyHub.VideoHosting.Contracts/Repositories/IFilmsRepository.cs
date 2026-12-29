using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    public interface IFilmsRepository
    {
        Task<VideoMetadataDto> GetVideoMetadata(Guid videoId);
        /// <summary>Same as <see cref="GetVideoMetadata(Guid)"/>, plus the per-user engagement fields (likedByMe,
        /// inWatchlist, progressSeconds) for the AUTHENTICATED <paramref name="viewerUserId"/>. Null = anonymous:
        /// those fields stay false/false/null.</summary>
        Task<VideoMetadataDto> GetVideoMetadata(Guid videoId, string? viewerUserId);
        /// <summary>Paginated film tiles. <paramref name="marketingOnly"/>=false (default) returns the
        /// normal library set (promo/marketing films anti-joined OUT); =true returns ONLY the promo/marketing
        /// films (the same AboutPromoVideos pool the /about carousel + VideoShowcase sections consume). The
        /// marketing set is admin-only — the gate lives at the controller, not here. <paramref name="sort"/> picks
        /// the order (default newest). <paramref name="viewerUserId"/> (null = anonymous) only fills the per-user
        /// tile fields; it never changes WHICH films are returned or their order.</summary>
        Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false,
            CatalogSort sort = CatalogSort.Newest, string? viewerUserId = null);
        /// <summary>KAN-163 related videos for <paramref name="videoId"/>, rule v1: videos in the same collection first,
        /// then every other catalog video; each group ordered most viewed first (tiebreak CreatedOn DESC, Id). Excludes
        /// the video itself and promo-only items (the catalog's own filter). At most <paramref name="take"/> tiles.
        /// Returns <c>null</c> when <paramref name="videoId"/> does not exist. <paramref name="viewerUserId"/>
        /// (null = anonymous) only fills the per-user tile fields; it never changes which videos are returned.</summary>
        Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null);
        Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata);
        Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata);
        /// <summary>Set the access flags (IsPublic, IncludedInSubscription, and FreeForRegistered when
        /// non-null — null leaves it unchanged). Called only by the access service. Returns false if the
        /// video does not exist.</summary>
        Task<bool> SetAccessFlags(Guid videoId, bool isPublic, bool includedInSubscription, bool? freeForRegistered = null);
        /// <summary>Admin: set the per-video comments switch. False when the video does not exist.</summary>
        Task<bool> SetCommentsEnabled(Guid videoId, bool enabled);
        Task DeleteVideoMetadata(Guid id);
    }
}
