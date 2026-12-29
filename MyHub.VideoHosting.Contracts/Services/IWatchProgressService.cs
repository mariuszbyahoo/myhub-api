using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>The registered user's watch progress / continue watching (KAN-162). Scoped to the given user only.</summary>
    public interface IWatchProgressService
    {
        /// <summary>Default page size of GET /me/progress (the same default as GET /Blobs/films).</summary>
        public const int DefaultPageSize = 24;

        /// <summary>Largest accepted page size; bigger values are clamped to it.</summary>
        public const int MaxPageSize = 100;

        /// <summary>
        /// Saves the position (upsert, last write wins). Fractions are floored to whole seconds; the result is
        /// clamped to [0, DurationSeconds]. Returns the stored position, or NULL when the video does not exist.
        /// </summary>
        Task<int?> SaveAsync(Guid videoId, string userId, double positionSeconds, CancellationToken ct = default);

        /// <summary>
        /// One page of the user's progress, most recently updated first, with the tiles' <c>owned</c> flag stamped.
        /// <paramref name="inProgressOnly"/> = "continue watching": 5 % &lt; position &lt; 95 % of a known duration.
        /// Paging is normalised like GET /me/watchlist.
        /// </summary>
        Task<ProgressPaginatedResultDto> GetPageAsync(string userId, bool inProgressOnly, int pageNumber, int pageSize,
            CancellationToken ct = default);
    }
}
