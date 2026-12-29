using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>
    /// Maps loaded <see cref="VideoMetadata"/> rows to catalog tiles, in the given order. Shared by every
    /// repository that emits <see cref="FilmTileDto"/> (library list, Featured shelf, watchlist, progress) so a tile
    /// carries exactly the same fields on all of them. Issues ONE batched query for the active one-time prices and,
    /// for an authenticated viewer only, ONE batched query for the per-user engagement fields (KAN-164).
    /// </summary>
    internal static class FilmTileMapper
    {
        public static Task<List<FilmTileDto>> ToTilesAsync(AppDbContext context, IReadOnlyList<VideoMetadata> videos,
            string? viewerUserId = null, CancellationToken ct = default) =>
            ToTilesAsync(context, videos,
                v => new FilmTileDto(v.Id, v.Name, v.Description, v.ThumbnailName, v.Length, v.CreatedOn.ToString(), v.BlobUrl),
                viewerUserId, ct);

        /// <summary>
        /// Same mapping, into a tile subtype (e.g. the progress tile): <paramref name="create"/> constructs the
        /// instance; every shared tile field is then set here, so a subtype can never drift from a catalog tile.
        /// </summary>
        public static async Task<List<T>> ToTilesAsync<T>(AppDbContext context, IReadOnlyList<VideoMetadata> videos,
            Func<VideoMetadata, T> create, string? viewerUserId = null, CancellationToken ct = default) where T : FilmTileDto
        {
            if (videos.Count == 0) return new List<T>();

            // The partial unique index guarantees at most one active price per video, so keying by TargetId is safe.
            var ids = videos.Select(v => v.Id).ToList();
            var priceByVideo = (await context.ContentPrices
                .Where(cp => cp.Active && cp.TargetType == ContentTargetType.Video && ids.Contains(cp.TargetId))
                .Select(cp => new { cp.TargetId, cp.UnitAmount, cp.Currency }).ToListAsync(ct))
                .ToDictionary(p => p.TargetId);

            var tiles = videos.Select(v =>
            {
                priceByVideo.TryGetValue(v.Id, out var p);
                var tile = create(v);
                tile.IsPublic = v.IsPublic;
                tile.DurationSeconds = v.DurationSeconds;
                tile.ViewCount = v.ViewCount;
                tile.LikeCount = v.LikeCount;
                tile.IncludedInSubscription = v.IncludedInSubscription;
                tile.FreeForRegistered = v.FreeForRegistered;
                tile.HasOneTimePrice = p != null;
                tile.OneTimePrice = (p != null && p.UnitAmount.HasValue)
                    ? new OneTimePriceInfo { Amount = p.UnitAmount.Value, Currency = p.Currency } : null;
                return tile;
            }).ToList();

            await ViewerEngagement.StampAsync(context, tiles, viewerUserId, ct);
            return tiles;
        }
    }

    /// <summary>
    /// Fills <see cref="IEngagementFields.LikedByMe"/>, <see cref="IEngagementFields.InWatchlist"/> and
    /// <see cref="IEngagementFields.ProgressSeconds"/> for the AUTHENTICATED viewer (KAN-164). One SQL round trip for
    /// the whole batch (three correlated EXISTS / sub-selects over the page's ids, each served by its table's
    /// (UserId, VideoId) primary key) — never one query per tile. Anonymous (null/blank id): no query at all, and
    /// every item keeps false / false / null.
    /// </summary>
    internal static class ViewerEngagement
    {
        public static async Task StampAsync<T>(AppDbContext context, IReadOnlyList<T> items, string? viewerUserId,
            CancellationToken ct = default) where T : IEngagementFields
        {
            if (items.Count == 0 || string.IsNullOrWhiteSpace(viewerUserId)) return;

            // The engagement tables store the user id lower-cased (see VideoLikeRepository / WatchlistRepository).
            var uid = viewerUserId.ToLowerInvariant();
            var ids = items.Select(i => i.Id).Distinct().ToList();

            var byVideo = (await context.VideosMetadata.AsNoTracking()
                .Where(v => ids.Contains(v.Id))
                .Select(v => new
                {
                    v.Id,
                    Liked = context.VideoLikes.Any(l => l.UserId == uid && l.VideoId == v.Id),
                    InWatchlist = context.WatchlistItems.Any(w => w.UserId == uid && w.VideoId == v.Id),
                    Progress = context.WatchProgress
                        .Where(p => p.UserId == uid && p.VideoId == v.Id)
                        .Select(p => (int?)p.PositionSeconds)
                        .FirstOrDefault(),
                })
                .ToListAsync(ct))
                .ToDictionary(r => r.Id);

            foreach (var item in items)
            {
                if (!byVideo.TryGetValue(item.Id, out var r)) continue;
                item.LikedByMe = r.Liked;
                item.InWatchlist = r.InWatchlist;
                item.ProgressSeconds = r.Progress;
            }
        }
    }
}
