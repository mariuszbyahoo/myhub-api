using MyHub.VideoHosting.Contracts.Infrastructure.Storage;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class AboutPromoRepository : IAboutPromoRepository
    {
        private readonly AppDbContext _context;

        public AboutPromoRepository(AppDbContext context)
        {
            _context = context;
        }

        public Task<bool> IsPromoAsync(Guid videoId) =>
            _context.AboutPromoVideos.AsNoTracking().AnyAsync(a => a.VideosMetadataId == videoId);

        public async Task<List<PromoVideoInfo>> GetOrderedAsync()
        {
            return await _context.AboutPromoVideos
                .OrderBy(a => a.Position)
                .Select(a => new PromoVideoInfo
                {
                    MetadataId = a.VideoMetadata.Id,
                    ThumbnailName = a.VideoMetadata.ThumbnailName,
                    HlsMasterPlaylistPath = a.VideoMetadata.HlsMasterPlaylistPath,
                    VideoFormat = a.VideoMetadata.VideoFormat,
                    JobId = a.VideoMetadata.JobId,
                })
                .ToListAsync();
        }

        public Task<List<Guid>> GetOrderedIdsAsync() =>
            _context.AboutPromoVideos.OrderBy(a => a.Position).Select(a => a.VideosMetadataId).ToListAsync();

        public async Task<bool> AddAsync(Guid videoId)
        {
            var videoExists = await _context.VideosMetadata.AnyAsync(v => v.Id == videoId);
            if (!videoExists) return false;

            if (await _context.AboutPromoVideos.AnyAsync(a => a.VideosMetadataId == videoId))
                return true; // idempotent

            // Promo and Featured are mutually exclusive: dropping any FeaturedVideos row + inserting the
            // promo row share ONE SaveChanges (one transaction), so a film is never in both, even briefly.
            var featured = await _context.FeaturedVideos.Where(f => f.VideoMetadataId == videoId).ToListAsync();
            if (featured.Count > 0) _context.FeaturedVideos.RemoveRange(featured);

            var nextPosition = await _context.AboutPromoVideos.AnyAsync()
                ? await _context.AboutPromoVideos.MaxAsync(a => a.Position) + 1
                : 0;

            _context.AboutPromoVideos.Add(new AboutPromoVideo
            {
                Id = Guid.NewGuid(),
                VideosMetadataId = videoId,
                Position = nextPosition,
            });
            await _context.SaveChangesAsync();
            return true;
        }

        public async Task RemoveAsync(Guid videoId)
        {
            var row = await _context.AboutPromoVideos.FirstOrDefaultAsync(a => a.VideosMetadataId == videoId);
            if (row == null) return; // idempotent

            _context.AboutPromoVideos.Remove(row);
            // Close the gap: everything after the removed slot shifts down one. One SaveChanges = one
            // transaction, so the delete + renumber commit together (never a gap on a half-applied change).
            var after = await _context.AboutPromoVideos
                .Where(a => a.Position > row.Position)
                .OrderBy(a => a.Position)
                .ToListAsync();
            foreach (var a in after) a.Position -= 1;

            await _context.SaveChangesAsync();
        }

        public async Task SetOrderAsync(IList<Guid> orderedVideoIds)
        {
            var rows = await _context.AboutPromoVideos.ToListAsync();
            var byVideoId = rows.ToDictionary(r => r.VideosMetadataId);
            for (int i = 0; i < orderedVideoIds.Count; i++)
            {
                if (byVideoId.TryGetValue(orderedVideoIds[i], out var row))
                    row.Position = i;
            }
            await _context.SaveChangesAsync();
        }

        public Task<VideoFormat?> GetVideoFormatAsync(Guid videoId) =>
            _context.VideosMetadata.AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => (VideoFormat?)v.VideoFormat)
                .FirstOrDefaultAsync();

        public Task<List<PromoFilmRef>> ListPromoFilmsAsync() =>
            _context.AboutPromoVideos
                .Where(a => a.VideoMetadata.VideoFormat == VideoFormat.TwoD)
                .OrderBy(a => a.Position)
                .Select(a => new PromoFilmRef
                {
                    Id = a.VideoMetadata.Id,
                    Title = a.VideoMetadata.Name,
                    ThumbnailName = a.VideoMetadata.ThumbnailName,
                })
                .ToListAsync();

        public async Task<int> RemoveVrPromosAsync()
        {
            // Ids of promo rows whose film is VR. Reuse RemoveAsync per id so the Position gap is closed
            // the same way a normal unmark does (idempotent; a no-op when there are none).
            var vrPromoIds = await _context.AboutPromoVideos
                .Where(a => _context.VideosMetadata.Any(v => v.Id == a.VideosMetadataId && v.VideoFormat == VideoFormat.VR))
                .Select(a => a.VideosMetadataId)
                .ToListAsync();
            foreach (var id in vrPromoIds) await RemoveAsync(id);
            return vrPromoIds.Count;
        }
    }
}
