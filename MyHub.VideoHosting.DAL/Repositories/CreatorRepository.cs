using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DTOs.Films;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.DAL.Repositories
{
    public class CreatorRepository : ICreatorRepository
    {
        private readonly AppDbContext _context;

        public CreatorRepository(AppDbContext context)
        {
            _context = context;
        }

        public async Task<FilmOwnership?> GetFilmOwnershipAsync(Guid videoId)
        {
            var row = await _context.VideosMetadata.AsNoTracking()
                .Where(v => v.Id == videoId)
                .Select(v => new { v.Id, v.OwnerId })
                .FirstOrDefaultAsync();
            return row == null ? null : new FilmOwnership(row.Id, row.OwnerId);
        }

        public async Task<bool> IsOwnerAsync(Guid videoId, string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;
            var lowered = userId.Trim().ToLower();
            return await _context.VideosMetadata.AsNoTracking()
                .AnyAsync(v => v.Id == videoId && v.OwnerId != null && v.OwnerId.ToLower() == lowered);
        }

        public async Task<FilmsPaginatedResultDto> GetOwnedFilmsAsync(string ownerUserId, int pageNumber, int pageSize)
        {
            if (pageNumber < 1) pageNumber = 1;
            if (pageSize < 1) pageSize = 24;
            var lowered = ownerUserId.Trim().ToLower();
            var query = _context.VideosMetadata.AsNoTracking()
                .Where(v => v.OwnerId != null && v.OwnerId.ToLower() == lowered)
                .OrderByDescending(v => v.CreatedOn).ThenBy(v => v.Id);

            var total = await query.CountAsync();
            var page = await query.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToListAsync();
            var tiles = await FilmTileMapper.ToTilesAsync(_context, page, ownerUserId);
            return new FilmsPaginatedResultDto
            {
                Films = tiles,
                CurrentPage = pageNumber,
                TotalPages = (int)Math.Ceiling((double)total / pageSize),
                HasMore = pageNumber * pageSize < total
            };
        }

        public async Task<bool> IsUserInRoleAsync(string? userId, string role)
        {
            if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(role)) return false;
            var loweredUser = userId.Trim().ToLower();
            var normalizedRole = role.Trim().ToUpperInvariant();
            return await _context.UserRoles
                .Join(_context.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => new { ur.UserId, r.NormalizedName })
                .AnyAsync(x => x.UserId.ToLower() == loweredUser && x.NormalizedName == normalizedRole);
        }

        public async Task<string?> ResolveUserIdAsync(string? userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return null;
            var lowered = userId.Trim().ToLower();
            return await _context.Users.AsNoTracking()
                .Where(u => u.Id.ToLower() == lowered)
                .Select(u => u.Id)
                .FirstOrDefaultAsync();
        }
    }
}
