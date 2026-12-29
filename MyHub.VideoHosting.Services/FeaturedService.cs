using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>Thin orchestration over <see cref="IFeaturedRepository"/> (mirrors FilmService).</summary>
    public class FeaturedService : IFeaturedService
    {
        private readonly IFeaturedRepository _repo;
        private readonly IEntitlementRepository _entitlements;

        public FeaturedService(IFeaturedRepository repo, IEntitlementRepository entitlements)
        {
            _repo = repo;
            _entitlements = entitlements;
        }

        /// <summary>
        /// The shelf renders the SAME FilmTileDto as the library list, so it stamps Owned the same way —
        /// otherwise a video the viewer bought would still show a lock on the Featured row alone.
        /// </summary>
        public async Task<List<FilmTileDto>> GetOrderedAsync(string? viewerUserId = null)
        {
            var tiles = await _repo.GetOrderedAsync(viewerUserId);
            await FilmTileOwnership.StampAsync(tiles, viewerUserId, _entitlements);
            return tiles;
        }
        public Task<List<Guid>> GetOrderedIdsAsync() => _repo.GetOrderedIdsAsync();
        public Task<bool> AddAsync(Guid videoId) => _repo.AddAsync(videoId);
        public Task RemoveAsync(Guid videoId) => _repo.RemoveAsync(videoId);
        public Task SetOrderAsync(IList<Guid> orderedVideoIds) => _repo.SetOrderAsync(orderedVideoIds);
    }
}
