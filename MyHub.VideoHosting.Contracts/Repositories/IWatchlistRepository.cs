using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Repositories
{
    /// <summary>Persistence for the per-user watchlist (KAN-161): one row per (user, video).</summary>
    public interface IWatchlistRepository
    {
        /// <summary>
        /// Idempotent add (insert-if-absent; a duplicate keeps the original AddedAt). Returns FALSE when no such
        /// video exists, TRUE otherwise (whether or not a row was inserted).
        /// </summary>
        /// <param name="userId">The authenticated user id; normalised to lowercase before use.</param>
        Task<bool> AddAsync(Guid videoId, string userId, DateTime nowUtc, CancellationToken ct = default);

        /// <summary>Idempotent remove (delete-if-present). Never fails for an absent item or video.</summary>
        /// <param name="userId">The authenticated user id; normalised to lowercase before use.</param>
        Task RemoveAsync(Guid videoId, string userId, CancellationToken ct = default);

        /// <summary>
        /// One page of <paramref name="userId"/>'s watchlist as catalog tiles, newest-added first. Same shape and
        /// tile fields as <c>GET /Blobs/films</c> (ownership and thumbnail URLs are stamped by the callers above).
        /// </summary>
        /// <param name="pageNumber">1-based page number (already validated by the caller).</param>
        /// <param name="pageSize">Page size (already validated by the caller).</param>
        Task<FilmsPaginatedResultDto> GetPageAsync(string userId, int pageNumber, int pageSize, CancellationToken ct = default);
    }
}
