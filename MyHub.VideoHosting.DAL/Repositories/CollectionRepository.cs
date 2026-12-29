using MyHub.VideoHosting.Contracts.Enums;
using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs;
using MyHub.VideoHosting.DTOs.Collections;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class CollectionRepository : ICollectionRepository
    {
        private readonly AppDbContext _ctx;

        public CollectionRepository(AppDbContext ctx)
        {
            _ctx = ctx;
        }

        public async Task<CollectionDto> Create(string name, string description)
        {
            var dao = new Collection
            {
                Name = name,
                Description = description ?? string.Empty,
                CreatedAtUtc = DateTime.UtcNow
            };
            _ctx.Collections.Add(dao);
            await _ctx.SaveChangesAsync();
            return new CollectionDto
            {
                Id = dao.Id,
                Name = dao.Name,
                Description = dao.Description,
                CreatedAtUtc = dao.CreatedAtUtc,
                VideoCount = 0,
                HasOneTimePrice = false,
                OneTimePrice = null
            };
        }

        public async Task<IReadOnlyList<CollectionDto>> GetAll()
        {
            var collections = await _ctx.Collections.AsNoTracking()
                .OrderByDescending(c => c.CreatedAtUtc)
                .ToListAsync();
            if (collections.Count == 0) return Array.Empty<CollectionDto>();

            var ids = collections.Select(c => c.Id).ToList();

            // Video counts per collection, one grouped query.
            var counts = (await _ctx.VideosMetadata.AsNoTracking()
                .Where(v => v.CollectionId != null && ids.Contains(v.CollectionId.Value))
                .GroupBy(v => v.CollectionId!.Value)
                .Select(g => new { CollectionId = g.Key, Count = g.Count() })
                .ToListAsync())
                .ToDictionary(x => x.CollectionId, x => x.Count);

            // Active one-time price per collection (≤1 by the partial unique index), one query.
            var priceByCollection = (await _ctx.ContentPrices.AsNoTracking()
                .Where(cp => cp.Active && cp.TargetType == ContentTargetType.Collection && ids.Contains(cp.TargetId))
                .Select(cp => new { cp.TargetId, cp.UnitAmount, cp.Currency })
                .ToListAsync())
                .ToDictionary(p => p.TargetId);

            return collections.Select(c =>
            {
                counts.TryGetValue(c.Id, out var count);
                priceByCollection.TryGetValue(c.Id, out var price);
                return new CollectionDto
                {
                    Id = c.Id,
                    Name = c.Name,
                    Description = c.Description,
                    CreatedAtUtc = c.CreatedAtUtc,
                    VideoCount = count,
                    HasOneTimePrice = price != null,
                    OneTimePrice = (price != null && price.UnitAmount.HasValue)
                        ? new OneTimePriceInfo { Amount = price.UnitAmount.Value, Currency = price.Currency } : null
                };
            }).ToList();
        }

        public async Task<CollectionDetailsDto?> GetById(Guid id)
        {
            var c = await _ctx.Collections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (c == null) return null;

            var videos = await _ctx.VideosMetadata.AsNoTracking()
                .Where(v => v.CollectionId == id)
                .OrderByDescending(v => v.CreatedOn)
                .Select(v => new CollectionVideoDto
                {
                    Id = v.Id,
                    Name = v.Name,
                    ThumbnailName = v.ThumbnailName
                })
                .ToListAsync();

            var price = await _ctx.ContentPrices.AsNoTracking()
                .Where(cp => cp.Active && cp.TargetType == ContentTargetType.Collection && cp.TargetId == id)
                .Select(cp => new { cp.UnitAmount, cp.Currency })
                .FirstOrDefaultAsync();

            return new CollectionDetailsDto
            {
                Id = c.Id,
                Name = c.Name,
                Description = c.Description,
                CreatedAtUtc = c.CreatedAtUtc,
                HasOneTimePrice = price != null,
                OneTimePrice = (price != null && price.UnitAmount.HasValue)
                    ? new OneTimePriceInfo { Amount = price.UnitAmount.Value, Currency = price.Currency } : null,
                Videos = videos
            };
        }

        public async Task<bool> Rename(Guid id, string name, string description)
        {
            var c = await _ctx.Collections.FindAsync(id);
            if (c == null) return false;
            c.Name = name;
            c.Description = description ?? string.Empty;
            await _ctx.SaveChangesAsync();
            return true;
        }

        public async Task<bool> Delete(Guid id)
        {
            var c = await _ctx.Collections.FindAsync(id);
            if (c == null) return false;
            _ctx.Collections.Remove(c);
            await _ctx.SaveChangesAsync();
            return true;
        }

        public async Task<bool> AssignVideo(Guid collectionId, Guid videoId)
        {
            var v = await _ctx.VideosMetadata.FindAsync(videoId);
            if (v == null) return false;
            v.CollectionId = collectionId;
            await _ctx.SaveChangesAsync();
            return true;
        }

        public async Task<bool> UnassignVideo(Guid videoId)
        {
            var v = await _ctx.VideosMetadata.FindAsync(videoId);
            if (v == null) return false;
            v.CollectionId = null;
            await _ctx.SaveChangesAsync();
            return true;
        }

        public async Task<bool> Exists(Guid id)
        {
            return await _ctx.Collections.AsNoTracking().AnyAsync(c => c.Id == id);
        }
    }
}
