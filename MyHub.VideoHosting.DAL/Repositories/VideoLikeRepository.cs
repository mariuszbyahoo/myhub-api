using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    /// <summary>EF persistence for KAN-160 likes. PostgreSQL-specific (ON CONFLICT), like the rest of the DAL.</summary>
    public class VideoLikeRepository : IVideoLikeRepository
    {
        private readonly AppDbContext _context;

        public VideoLikeRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<VideoLikeState?> SetLikeAsync(Guid videoId, string userId, bool like, DateTime nowUtc, CancellationToken ct = default)
        {
            if (nowUtc.Kind != DateTimeKind.Utc)
                throw new ArgumentException("nowUtc must be a UTC DateTime.", nameof(nowUtc));
            var uid = userId.ToLowerInvariant();

            // The context uses EnableRetryOnFailure, so a user-initiated transaction must run inside the
            // execution strategy (the whole unit is retried on a transient failure; it rolled back, so the
            // retry starts from a clean slate).
            var strategy = _context.Database.CreateExecutionStrategy();
            try
            {
                return await strategy.ExecuteAsync(async () =>
                {
                    await using var tx = await _context.Database.BeginTransactionAsync(ct);

                    if (!await _context.VideosMetadata.AnyAsync(v => v.Id == videoId, ct))
                        return null;

                    int changed;
                    if (like)
                    {
                        // Insert-if-absent. A duplicate (including a concurrent duplicate from the same user)
                        // hits the (UserId, VideoId) primary key and inserts nothing => "already liked", 0 rows,
                        // no exception and no count change.
                        changed = await _context.Database.ExecuteSqlInterpolatedAsync(
                            $"""
                            INSERT INTO "VideoLikes" ("UserId", "VideoId", "CreatedAt")
                            VALUES ({uid}, {videoId}, {nowUtc})
                            ON CONFLICT ("UserId", "VideoId") DO NOTHING
                            """, ct);
                    }
                    else
                    {
                        // Delete-if-present. A second unlike deletes nothing => 0 rows, no count change.
                        changed = await _context.VideoLikes
                            .Where(l => l.UserId == uid && l.VideoId == videoId)
                            .ExecuteDeleteAsync(ct);
                    }

                    if (changed > 0)
                    {
                        // Atomic in-database +1/-1 (no read-modify-write), in the same transaction as the row
                        // change, so LikeCount always equals the number of VideoLike rows. Concurrent likes from
                        // different users each add exactly their own +1 (the UPDATE row lock serialises them).
                        var delta = like ? 1 : -1;
                        await _context.VideosMetadata
                            .Where(v => v.Id == videoId)
                            .ExecuteUpdateAsync(s => s.SetProperty(v => v.LikeCount, v => v.LikeCount + delta), ct);
                    }

                    var count = await _context.VideosMetadata
                        .AsNoTracking()
                        .Where(v => v.Id == videoId)
                        .Select(v => v.LikeCount)
                        .SingleAsync(ct);

                    await tx.CommitAsync(ct);
                    return new VideoLikeState(like, count);
                });
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                // The video was deleted between the existence check and the insert: same answer as unknown.
                return null;
            }
        }
    }
}
