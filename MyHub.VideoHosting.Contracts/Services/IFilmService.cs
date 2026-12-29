using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    public interface IFilmService
    {
        /// <summary>
        /// The paginated tile list. <paramref name="viewerUserId"/> is the AUTHENTICATED caller's id (null
        /// for an anonymous request) and is used only to stamp <c>FilmTileDto.Owned</c> — it never changes
        /// WHICH films are returned, so the listing stays identical for every viewer.
        /// </summary>
        /// <remarks>KAN-164: <paramref name="viewerUserId"/> also fills likedByMe / inWatchlist / progressSeconds
        /// (one batched query per page). <paramref name="sort"/> picks the order; default newest.</remarks>
        public Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false, string? viewerUserId = null,
            CatalogSort sort = CatalogSort.Newest);
        /// <summary>KAN-163 related videos (see <see cref="Repositories.IFilmsRepository.GetRelatedAsync"/>), with
        /// <c>Owned</c> stamped for the viewer like the catalog. <c>null</c> = unknown <paramref name="videoId"/>.</summary>
        public Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null);
        public Task<DTOs.Films.VideoMetadataDto> GetVideoMetadata(Guid Id);
        /// <summary>The detail plus the per-user engagement fields for the AUTHENTICATED viewer (null = anonymous).</summary>
        public Task<DTOs.Films.VideoMetadataDto> GetVideoMetadata(Guid Id, string? viewerUserId);
        public Task<DTOs.Films.VideoMetadataDto> SaveVideoMetadata(DTOs.Films.VideoMetadataDto metadata);
        public Task<DTOs.Films.VideoMetadataDto> EditVideoMetadata(DTOs.Films.VideoMetadataDto metadata);
        public Task DeleteVideoBlobWithMetadata(Guid Id);
    }
}
