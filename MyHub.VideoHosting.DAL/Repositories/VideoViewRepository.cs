using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>EF persistence for KAN-159 view counting. PostgreSQL-specific (advisory lock), like the rest of the DAL.</summary>
    public class VideoViewRepository : IVideoViewRepository
    {
        private readonly AppDbContext _context;

        public VideoViewRepository(AppDbContext context)
        {
            _context = context;
        }

        public Task<VideoViewAccessInfo?> GetAccessInfoAsync(Guid videoId, CancellationToken ct = default) =>
            _context.VideosMetadata
                .AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => new VideoViewAccessInfo(
                    v.IsPublic,
                    v.IncludedInSubscription,
                    v.FreeForRegistered,
                    v.HlsMasterPlaylistPath != null && v.HlsMasterPlaylistPath != ""))
                .FirstOrDefaultAsync(ct);

        public Task<bool> TryRecordViewAsync(Guid videoId, string viewerKey, DateTime nowUtc, TimeSpan dedupWindow, CancellationToken ct = default)
        {
            if (nowUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("nowUtc must be a UTC DateTime.", nameof(nowUtc));

            // The context uses EnableRetryOnFailure, so a user-initiated transaction must run inside the
            // execution strategy (the whole unit is retried on a transient failure).
            var strategy = _context.Database.CreateExecutionStrategy();
            return strategy.ExecuteAsync(async () =>
            {
                await using var tx = await _context.Database.BeginTransactionAsync(ct);

                // Serialise concurrent reports for the SAME (video, viewer): without it two parallel requests would
                // both see "no recent view" and both count. A transaction-scoped advisory lock is released on
                // commit/rollback; different viewers or videos hash to different locks (a rare collision only
                // serialises two unrelated requests, it never merges their dedup).
                var lockKey = $"video-view|{videoId:N}|{viewerKey}";
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);

                var since = nowUtc - dedupWindow;
                var alreadyCounted = await _context.VideoViews
                    .AnyAsync(v => v.VideoId == videoId && v.ViewerKey == viewerKey && v.ViewedAt > since, ct);
                if (alreadyCounted)
                {
                    await tx.CommitAsync(ct);
                    return false;
                }

                var view = new VideoView { VideoId = videoId, ViewerKey = viewerKey, ViewedAt = nowUtc };
                _context.VideoViews.Add(view);
                try
                {
                    await _context.SaveChangesAsync(ct);
                }
                finally
                {
                    // Never leave the row tracked: a retried attempt must not insert it a second time.
                    _context.Entry(view).State = EntityState.Detached;
                }

                // Atomic in-database increment (no read-modify-write of the total).
                await _context.VideosMetadata
                    .Where(v => v.Id == videoId)
                    .ExecuteUpdateAsync(s => s.SetProperty(v => v.ViewCount, v => v.ViewCount + 1), ct);

                await tx.CommitAsync(ct);
                return true;
            });
        }

        public Task<int> PurgeOlderThanAsync(DateTime cutoffUtc, CancellationToken ct = default) =>
            _context.VideoViews.Where(v => v.ViewedAt < cutoffUtc).ExecuteDeleteAsync(ct);
    }
}
