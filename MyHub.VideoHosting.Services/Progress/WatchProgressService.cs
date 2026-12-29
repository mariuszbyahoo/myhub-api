using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.Contracts.Services;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services.Progress
{
    /// <summary>
    /// KAN-162 watch progress / continue watching. Registered users only (enforced by the endpoint's JwtBearer
    /// requirement). Visibility follows the catalog rule used by likes and the watchlist: every existing video can
    /// be seen, so progress can be saved for any existing video; the tile flags tell the client whether the user
    /// can (still) play it.
    /// </summary>
    public class WatchProgressService : IWatchProgressService
    {
        private readonly IWatchProgressRepository _progress;
        private readonly IEntitlementRepository _entitlements;
        private readonly TimeProvider _clock;

        public WatchProgressService(IWatchProgressRepository progress, IEntitlementRepository entitlements, TimeProvider clock)
        {
            _progress = progress;
            _entitlements = entitlements;
            _clock = clock;
        }

        public Task<int?> SaveAsync(Guid videoId, string userId, double positionSeconds, CancellationToken ct = default)
        {
            Require(userId);
            if (double.IsNaN(positionSeconds))
                throw new ArgumentOutOfRangeException(nameof(positionSeconds), "positionSeconds must be a number.");

            // Floor to whole seconds (resuming never skips ahead); out-of-range values are pre-bounded here so the
            // cast cannot overflow, and the repository clamps to the real [0, DurationSeconds].
            var whole = Math.Floor(Math.Clamp(positionSeconds, 0d, IWatchProgressRepository.MaxPositionSeconds));
            return _progress.UpsertAsync(videoId, userId, (int)whole, _clock.GetUtcNow().UtcDateTime, ct);
        }

        public async Task<ProgressPaginatedResultDto> GetPageAsync(string userId, bool inProgressOnly, int pageNumber, int pageSize,
            CancellationToken ct = default)
        {
            Require(userId);
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = IWatchProgressService.DefaultPageSize;
            if (pageSize > IWatchProgressService.MaxPageSize) pageSize = IWatchProgressService.MaxPageSize;

            var result = await _progress.GetPageAsync(userId, inProgressOnly, pageNumber, pageSize, ct);
            // Same `owned` stamping as the library list, so a progress tile means exactly what a catalog tile means.
            await FilmTileOwnership.StampAsync(result.Films, userId, _entitlements);
            return result;
        }

        private static string Require(string userId) =>
            string.IsNullOrWhiteSpace(userId)
                ? throw new ArgumentException("A registered user id is required for watch progress.", nameof(userId))
                : userId;
    }
}
