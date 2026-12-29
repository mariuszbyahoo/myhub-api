using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Contracts.Services
{
    /// <summary>The registered user's watchlist (KAN-161). Every method is scoped to the given user only.</summary>
    public interface IWatchlistService
    {
        /// <summary>Default page size of GET /me/watchlist (the same default as GET /Blobs/films).</summary>
        public const int DefaultPageSize = 24;

        /// <summary>Largest accepted page size; bigger values are clamped to it.</summary>
        public const int MaxPageSize = 100;

        /// <summary>Idempotent add. Returns FALSE when the video does not exist (or is not visible).</summary>
        Task<bool> AddAsync(Guid videoId, string userId, CancellationToken ct = default);

        /// <summary>Idempotent remove.</summary>
        Task RemoveAsync(Guid videoId, string userId, CancellationToken ct = default);

        /// <summary>
        /// One page of the user's watchlist, newest-added first, with the tiles' <c>owned</c> flag stamped for
        /// the user. Out-of-range paging is normalised (pageNumber &lt; 1 -&gt; 1; pageSize &lt; 1 -&gt; default;
        /// pageSize &gt; <see cref="MaxPageSize"/> -&gt; <see cref="MaxPageSize"/>).
        /// </summary>
        Task<FilmsPaginatedResultDto> GetPageAsync(string userId, int pageNumber, int pageSize, CancellationToken ct = default);
    }
}
