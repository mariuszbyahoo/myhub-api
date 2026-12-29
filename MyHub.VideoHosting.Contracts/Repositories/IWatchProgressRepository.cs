using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Persistence for per-user watch progress (KAN-162): one row per (user, video).</summary>
    public interface IWatchProgressRepository
    {
        /// <summary>
        /// Upsert, last write wins: inserts the row or overwrites its position and UpdatedAt. The position is
        /// clamped to [0, DurationSeconds] when the video has a duration (and to
        /// <see cref="MaxPositionSeconds"/> otherwise). Returns the stored position, or NULL when no such video exists.
        /// </summary>
        /// <param name="userId">The authenticated user id; normalised to lowercase before use.</param>
        /// <param name="positionSeconds">Whole seconds (already floored by the caller); may be out of range.</param>
        Task<int?> UpsertAsync(Guid videoId, string userId, int positionSeconds, DateTime nowUtc, CancellationToken ct = default);

        /// <summary>
        /// One page of <paramref name="userId"/>'s progress rows as progress tiles, most recently updated first.
        /// <paramref name="inProgressOnly"/>: only videos WITH a duration whose position is strictly between 5 % and
        /// 95 % of it. Otherwise every row of the user (finished ones and ones without a duration included).
        /// </summary>
        /// <param name="pageNumber">1-based page number (already validated by the caller).</param>
        /// <param name="pageSize">Page size (already validated by the caller).</param>
        Task<ProgressPaginatedResultDto> GetPageAsync(string userId, bool inProgressOnly, int pageNumber, int pageSize,
            CancellationToken ct = default);

        /// <summary>
        /// Upper bound of a stored position when the video's duration is unknown (one week). Keeps the
        /// percentage arithmetic of the in-progress filter far away from int overflow.
        /// </summary>
        public const int MaxPositionSeconds = 7 * 24 * 3600;
    }
}
