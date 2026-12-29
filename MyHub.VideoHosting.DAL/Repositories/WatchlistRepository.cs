using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>EF persistence for the KAN-161 watchlist. PostgreSQL-specific (ON CONFLICT), like the rest of the DAL.</summary>
    public class WatchlistRepository : IWatchlistRepository
    {
        private readonly AppDbContext _context;

        public WatchlistRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<bool> AddAsync(Guid videoId, string userId, DateTime nowUtc, CancellationToken ct = default)
        {
            if (nowUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("nowUtc must be a UTC DateTime.", nameof(nowUtc));
            var uid = userId.ToLowerInvariant();

            if (!await _context.VideosMetadata.AnyAsync(v => v.Id == videoId, ct))
                return false;

            try
            {
                // Insert-if-absent. A duplicate (including a concurrent duplicate from the same user) hits the
                // (UserId, VideoId) primary key and inserts nothing: no exception, the original AddedAt is kept.
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "WatchlistItems" ("UserId", "VideoId", "AddedAt")
                    VALUES ({uid}, {videoId}, {nowUtc})
                    ON CONFLICT ("UserId", "VideoId") DO NOTHING
                    """, ct);
                return true;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                // The video was deleted between the existence check and the insert: same answer as unknown.
                return false;
            }
        }

        public async Task RemoveAsync(Guid videoId, string userId, CancellationToken ct = default)
        {
            var uid = userId.ToLowerInvariant();
            await _context.WatchlistItems
                .Where(w => w.UserId == uid && w.VideoId == videoId)
                .ExecuteDeleteAsync(ct);
        }

        public async Task<FilmsPaginatedResultDto> GetPageAsync(string userId, int pageNumber, int pageSize, CancellationToken ct = default)
        {
            var uid = userId.ToLowerInvariant();

            // Inner join to the video: items of a deleted video are already gone (cascade FK), and the join keeps
            // the list to videos that still exist even mid-delete. Newest-added first; VideoId breaks ties so
            // paging is deterministic.
            var query =
                from w in _context.WatchlistItems.AsNoTracking()
                join v in _context.VideosMetadata.AsNoTracking() on w.VideoId equals v.Id
                where w.UserId == uid
                orderby w.AddedAt descending, w.VideoId
                select v;

            var total = await query.CountAsync(ct);
            var videos = await query.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct);

            return new FilmsPaginatedResultDto
            {
                Films = await FilmTileMapper.ToTilesAsync(_context, videos, uid, ct),
                CurrentPage = pageNumber,
                TotalPages = (int)Math.Ceiling((double)total / pageSize),
                HasMore = (long)pageNumber * pageSize < total,
            };
        }
    }
}
