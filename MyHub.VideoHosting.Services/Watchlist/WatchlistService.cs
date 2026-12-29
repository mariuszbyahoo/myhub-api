using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Watchlist
{
    /// <summary>
    /// KAN-161 watchlist. Registered users only (enforced by the endpoint's JwtBearer requirement). "Visible" is the
    /// catalog/detail rule also used by likes (KAN-160): every existing video can be seen — the access tier gates
    /// playback, not visibility — so a gated video can be saved and is listed; its tile flags tell the client
    /// whether the user can play it.
    /// </summary>
    public class WatchlistService : IWatchlistService
    {
        private readonly IWatchlistRepository _watchlist;
        private readonly IEntitlementRepository _entitlements;
        private readonly TimeProvider _clock;

        public WatchlistService(IWatchlistRepository watchlist, IEntitlementRepository entitlements, TimeProvider clock)
        {
            _watchlist = watchlist;
            _entitlements = entitlements;
            _clock = clock;
        }

        public Task<bool> AddAsync(Guid videoId, string userId, CancellationToken ct = default) =>
            _watchlist.AddAsync(videoId, Require(userId), _clock.GetUtcNow().UtcDateTime, ct);

        public Task RemoveAsync(Guid videoId, string userId, CancellationToken ct = default) =>
            _watchlist.RemoveAsync(videoId, Require(userId), ct);

        public async Task<FilmsPaginatedResultDto> GetPageAsync(string userId, int pageNumber, int pageSize, CancellationToken ct = default)
        {
            Require(userId);
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = IWatchlistService.DefaultPageSize;
            if (pageSize > IWatchlistService.MaxPageSize) pageSize = IWatchlistService.MaxPageSize;

            var result = await _watchlist.GetPageAsync(userId, pageNumber, pageSize, ct);
            // Same `owned` stamping as the library list, so a watchlist tile means exactly what a catalog tile means.
            await FilmTileOwnership.StampAsync(result.Films, userId, _entitlements);
            return result;
        }

        private static string Require(string userId) =>
            string.IsNullOrWhiteSpace(userId)
                ? throw new ArgumentException("A registered user id is required for the watchlist.", nameof(userId))
                : userId;
    }
}
