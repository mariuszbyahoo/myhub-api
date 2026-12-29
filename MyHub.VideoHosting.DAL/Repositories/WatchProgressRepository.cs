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
    /// <summary>EF persistence for KAN-162 watch progress. PostgreSQL-specific (ON CONFLICT), like the rest of the DAL.</summary>
    public class WatchProgressRepository : IWatchProgressRepository
    {
        private readonly AppDbContext _context;

        public WatchProgressRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<int?> UpsertAsync(Guid videoId, string userId, int positionSeconds, DateTime nowUtc, CancellationToken ct = default)
        {
            if (nowUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("nowUtc must be a UTC DateTime.", nameof(nowUtc));
            var uid = userId.ToLowerInvariant();

            var video = await _context.VideosMetadata.AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => new { v.DurationSeconds })
                .SingleOrDefaultAsync(ct);
            if (video == null) return null;

            var position = Clamp(positionSeconds, video.DurationSeconds);

            try
            {
                // Upsert, last write wins: a concurrent PUT from the same user lands on the (UserId, VideoId) primary
                // key and simply overwrites; whichever statement commits last is the stored position.
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "WatchProgress" ("UserId", "VideoId", "PositionSeconds", "UpdatedAt")
                    VALUES ({uid}, {videoId}, {position}, {nowUtc})
                    ON CONFLICT ("UserId", "VideoId")
                    DO UPDATE SET "PositionSeconds" = EXCLUDED."PositionSeconds", "UpdatedAt" = EXCLUDED."UpdatedAt"
                    """, ct);
                return position;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                // The video was deleted between the lookup and the insert: same answer as unknown.
                return null;
            }
        }

        public async Task<ProgressPaginatedResultDto> GetPageAsync(string userId, bool inProgressOnly, int pageNumber, int pageSize,
            CancellationToken ct = default)
        {
            var uid = userId.ToLowerInvariant();

            // Inner join to the video: rows of a deleted video are already gone (cascade FK), and the join keeps the
            // list to videos that still exist even mid-delete.
            var query =
                from p in _context.WatchProgress.AsNoTracking()
                join v in _context.VideosMetadata.AsNoTracking() on p.VideoId equals v.Id
                where p.UserId == uid
                select new { p, v };

            if (inProgressOnly)
            {
                // 5 % < position < 95 % of a known duration, in integer arithmetic (no rounding at the edges):
                // 20 * position > duration  AND  20 * position < 19 * duration. Videos without a duration are excluded.
                query = query.Where(x => x.v.DurationSeconds != null
                                         && 20 * x.p.PositionSeconds > x.v.DurationSeconds
                                         && 20 * x.p.PositionSeconds < 19 * x.v.DurationSeconds);
            }

            // Most recently updated first; VideoId breaks ties so paging is deterministic.
            var ordered = query.OrderByDescending(x => x.p.UpdatedAt).ThenBy(x => x.p.VideoId);

            var total = await ordered.CountAsync(ct);
            var rows = await ordered.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync(ct);
            var progressByVideo = rows.ToDictionary(r => r.v.Id, r => r.p);

            var tiles = await FilmTileMapper.ToTilesAsync(_context, rows.Select(r => r.v).ToList(), v =>
            {
                var p = progressByVideo[v.Id];
                return new ProgressTileDto(v.Id, v.Name, v.Description, v.ThumbnailName, v.Length, v.CreatedOn.ToString(), v.BlobUrl)
                {
                    PositionSeconds = p.PositionSeconds,
                    Finished = IsFinished(p.PositionSeconds, v.DurationSeconds),
                    UpdatedAt = DateTime.SpecifyKind(p.UpdatedAt, DateTimeKind.Utc),
                };
            }, uid, ct);

            return new ProgressPaginatedResultDto
            {
                Films = tiles,
                CurrentPage = pageNumber,
                TotalPages = (int)Math.Ceiling((double)total / pageSize),
                HasMore = (long)pageNumber * pageSize < total,
            };
        }

        /// <summary>[0, duration] when the duration is known, [0, MaxPositionSeconds] otherwise.</summary>
        internal static int Clamp(int positionSeconds, int? durationSeconds)
        {
            var upper = durationSeconds is { } d && d >= 0 ? d : IWatchProgressRepository.MaxPositionSeconds;
            return Math.Clamp(positionSeconds, 0, upper);
        }

        /// <summary>Position at or past 95 % of a known, positive duration.</summary>
        internal static bool IsFinished(int positionSeconds, int? durationSeconds) =>
            durationSeconds is { } d && d > 0 && 20L * positionSeconds >= 19L * d;
    }
}
