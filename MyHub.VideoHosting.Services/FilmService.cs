using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    public class FilmService : IFilmService
    {
        private readonly IFilmsRepository _repo;
        private readonly IVideoStorageProviderResolver _storage;
        private readonly IEntitlementRepository _entitlements;
        public FilmService(IFilmsRepository repo, IVideoStorageProviderResolver storage, IEntitlementRepository entitlements)
        {
            _repo = repo;
            _storage = storage;
            _entitlements = entitlements;
        }

        /// <summary>
        /// Deletes the video's R2 storage AND its metadata. The HLS tree is keyed by the transcode
        /// jobId (embedded in the master path, "videos/{jobId}/master.m3u8"); the poster by the
        /// metadata id ("thumbnails/{metadataId}.jpg"). R2 is cleared FIRST and fails loud — if the
        /// delete errors the row is left intact rather than silently orphaning objects forever (the
        /// same orphan class as the failed-transcode sources). Missing objects are not an error.
        /// </summary>
        public async Task DeleteVideoBlobWithMetadata(Guid Id)
        {
            var meta = await _repo.GetVideoMetadata(Id);
            if (meta == null) return;

            // 2D is the only real path (VR is a stub with no objects); R2 serves 2D.
            var provider = _storage.Resolve(VideoFormat.TwoD);

            // Delete the whole HLS tree under videos/{jobId}/. BlobUrl holds the master path.
            var master = meta.BlobUrl;
            if (!string.IsNullOrWhiteSpace(master) && master.StartsWith("videos/") && master.Contains('/'))
            {
                var prefix = master.Substring(0, master.LastIndexOf('/') + 1); // "videos/{jobId}/"
                await provider.DeletePrefixAsync(prefix);
            }
            // Delete the public poster (keyed by the metadata id).
            await provider.DeleteAsync($"thumbnails/{Id}.jpg");

            await _repo.DeleteVideoMetadata(Id);
        }

        public async Task<VideoMetadataDto> EditVideoMetadata(VideoMetadataDto metadata)
        {
            var result = await _repo.EditVideoMetadata(metadata);
            return result;
        }

        public async Task<FilmsPaginatedResultDto> GetFilmsPaginatedResult(string search, int pageNumber, int pageSize, bool marketingOnly = false, string? viewerUserId = null,
            CatalogSort sort = CatalogSort.Newest)
        {
            // The repository fills likedByMe / inWatchlist / progressSeconds for the viewer in one batched query.
            var result = await _repo.GetFilmsPaginatedResult(search, pageNumber, pageSize, marketingOnly, sort, viewerUserId);
            // Ownership is stamped HERE rather than inside the films repository so the entitlement rules
            // (including collection -> member-video resolution) stay in the entitlement repository alone.
            // One batched call for the whole page.
            await FilmTileOwnership.StampAsync(result?.Films, viewerUserId, _entitlements);
            return result;
        }

        public async Task<List<FilmTileDto>?> GetRelatedAsync(Guid videoId, int take, string? viewerUserId = null)
        {
            var tiles = await _repo.GetRelatedAsync(videoId, take, viewerUserId);
            // Same tile semantics as the catalog: Owned is stamped here, in one batched call (see GetFilmsPaginatedResult).
            if (tiles != null)
                await FilmTileOwnership.StampAsync(tiles, viewerUserId, _entitlements);
            return tiles;
        }

        public async Task<VideoMetadataDto> GetVideoMetadata(Guid Id)
        {
            var metadata = await _repo.GetVideoMetadata(Id);
            return metadata;
        }

        public Task<VideoMetadataDto> GetVideoMetadata(Guid Id, string? viewerUserId) =>
            _repo.GetVideoMetadata(Id, viewerUserId);

        public async Task<VideoMetadataDto> SaveVideoMetadata(VideoMetadataDto metadata)
        {
            var result = await _repo.SaveVideoMetadata(metadata);
            return result;
        }
    }
}
