using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DTOs.Films;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.Services
{
    /// <summary>
    /// Stamps <see cref="FilmTileDto.Owned"/> on a batch of tiles. Shared by every surface that emits
    /// FilmTileDto (the paginated library list and the Featured shelf) so the flag means exactly the same
    /// thing on all of them and is computed exactly once, in one place.
    /// </summary>
    internal static class FilmTileOwnership
    {
        /// <summary>
        /// Resolves ownership for the whole batch in a single repository call (never per-tile) and sets
        /// the flag in place. A null/blank viewer id is the anonymous case: every tile keeps Owned = false
        /// and no query is issued at all.
        /// </summary>
        public static async Task StampAsync(IEnumerable<FilmTileDto>? tiles, string? viewerUserId,
            IEntitlementRepository entitlements)
        {
            if (tiles == null) return;
            var list = tiles as IList<FilmTileDto> ?? tiles.ToList();
            if (list.Count == 0 || string.IsNullOrWhiteSpace(viewerUserId)) return;

            var owned = await entitlements.GetOwnedVideoIds(viewerUserId, list.Select(t => t.Id).ToList());
            if (owned.Count == 0) return;

            foreach (var tile in list) tile.Owned = owned.Contains(tile.Id);
        }
    }
}
