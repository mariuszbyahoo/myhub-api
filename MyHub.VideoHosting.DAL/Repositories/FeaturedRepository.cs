using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class FeaturedRepository : IFeaturedRepository
    {
        private readonly AppDbContext _context;

        public FeaturedRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<List<FilmTileDto>> GetOrderedAsync(string? viewerUserId = null)
        {
            // Join to VideoMetadata in shelf order; map in memory (mirrors GetFilmsPaginatedResult).
            var videos = await _context.FeaturedVideos
                .OrderBy(f => f.Position)
                .Select(f => f.VideoMetadata)
                .ToListAsync();

            return await FilmTileMapper.ToTilesAsync(_context, videos, viewerUserId);
        }

        public async Task<List<Guid>> GetOrderedIdsAsync()
        {
            return await _context.FeaturedVideos
                .OrderBy(f => f.Position)
                .Select(f => f.VideoMetadataId)
                .ToListAsync();
        }

        public async Task<bool> AddAsync(Guid videoId)
        {
            var videoExists = await _context.VideosMetadata.AnyAsync(v => v.Id == videoId);
            if (!videoExists) return false;

            var alreadyFeatured = await _context.FeaturedVideos.AnyAsync(f => f.VideoMetadataId == videoId);
            if (alreadyFeatured) return true; // idempotent

            // Append at the end of the shelf.
            var nextPosition = await _context.FeaturedVideos.AnyAsync()
                ? await _context.FeaturedVideos.MaxAsync(f => f.Position) + 1
                : 0;

            _context.FeaturedVideos.Add(new FeaturedVideo
            {
                Id = Guid.NewGuid(),
                VideoMetadataId = videoId,
                Position = nextPosition
            });
            await _context.SaveChangesAsync();
            return true;
        }

        public async Task RemoveAsync(Guid videoId)
        {
            var row = await _context.FeaturedVideos.FirstOrDefaultAsync(f => f.VideoMetadataId == videoId);
            if (row != null)
            {
                _context.FeaturedVideos.Remove(row);
                await _context.SaveChangesAsync();
            }
        }

        public async Task SetOrderAsync(IList<Guid> orderedVideoIds)
        {
            var rows = await _context.FeaturedVideos.ToListAsync();
            var byVideoId = rows.ToDictionary(r => r.VideoMetadataId);
            // Rewrite Position gaplessly (0..n-1) from the submitted order. The caller has already
            // validated that the submitted set equals the current featured set.
            for (int i = 0; i < orderedVideoIds.Count; i++)
            {
                if (byVideoId.TryGetValue(orderedVideoIds[i], out var row))
                    row.Position = i;
            }
            await _context.SaveChangesAsync();
        }
    }
}
