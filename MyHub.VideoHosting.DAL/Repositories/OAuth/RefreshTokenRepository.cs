using MyHub.VideoHosting.Contracts.Repositories.OAuth;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.EntityFrameworkCore;

namespace MyHub.VideoHosting.DAL.Repositories.OAuth
{
    public class RefreshTokenRepository : IRefreshTokenRepository
    {
        private const int FamilyRevokeAttempts = 3;
        private readonly AppDbContext _context;

        public RefreshTokenRepository(AppDbContext context)
        {
            _context = context;
        }

        private static RefreshTokenDto ToDto(RefreshTokenDAO t)
            => new(t.Id, Guid.Parse(t.UserId), t.Token, t.CreatedAt, t.Expires, t.FamilyId, t.IsRevoked);

        public async Task<RefreshTokenDto[]> GetRefreshTokens(Guid userId)
        {
            var issuedTokens = await _context.RefreshTokens
                .AsNoTracking()
                .Where(t => t.UserId.Equals(userId.ToString()))
                .ToArrayAsync();
            return issuedTokens.Select(ToDto).ToArray();
        }

        public async Task<RefreshTokenDto?> GetRefreshToken(string? token)
        {
            if (string.IsNullOrEmpty(token)) return null;
            var row = await _context.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Token == token);
            return row == null ? null : ToDto(row);
        }

        public async Task DeleteRefreshToken(RefreshTokenDto refreshToken)
        {
            var dao = await _context.RefreshTokens.FirstOrDefaultAsync(t => t.Id.Equals(refreshToken.Id));

            if (dao != null)
            {
                _context.RefreshTokens.Remove(dao);

                await _context.SaveChangesAsync();
            }
        }

        public async Task DeleteRefreshTokens(params RefreshTokenDto[] refreshTokens)
        {
            // Remove the tracked entities, not the DTOs (RemoveRange on DTOs threw "entity type not found").
            var ids = refreshTokens.Select(t => t.Id).ToList();
            var daos = await _context.RefreshTokens.Where(t => ids.Contains(t.Id)).ToListAsync();
            if (daos.Count == 0) return;

            _context.RefreshTokens.RemoveRange(daos);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteExpiredRefreshTokens(Guid userId)
        {
            var now = DateTime.UtcNow;
            var expired = await _context.RefreshTokens
                .Where(t => t.UserId.Equals(userId.ToString()) && t.Expires <= now)
                .ToListAsync();
            if (expired.Count == 0) return;

            _context.RefreshTokens.RemoveRange(expired);
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // A concurrent login of the same user swept (some of) them first - housekeeping only.
                foreach (var e in expired) _context.Entry(e).State = EntityState.Detached;
            }
        }

        public async Task<RefreshTokenDto> SaveRefreshToken(RefreshTokenDto refreshTokenDto)
        {
            var refreshTokenDao = NewDao(refreshTokenDto);

            _context.RefreshTokens.Add(refreshTokenDao);
            await _context.SaveChangesAsync();

            return ToDto(refreshTokenDao);
        }

        public async Task<bool> RotateRefreshToken(Guid presentedTokenId, RefreshTokenDto successor)
        {
            var presented = await _context.RefreshTokens.FirstOrDefaultAsync(t => t.Id == presentedTokenId);
            if (presented == null || presented.IsRevoked) return false;

            // IsRevoked is a concurrency token: the UPDATE carries WHERE "IsRevoked" = false, so of two concurrent
            // rotations of one token exactly one affects the row. The successor is saved only after the revoke
            // won. Fails closed: if the insert then fails, the session simply ends (no live predecessor remains).
            presented.IsRevoked = true;
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Lost the race: forget the change so a later SaveChanges on this context does not retry it.
                _context.Entry(presented).State = EntityState.Detached;
                return false;
            }

            var successorDao = NewDao(successor);
            _context.RefreshTokens.Add(successorDao);
            await _context.SaveChangesAsync();
            successor.Id = successorDao.Id;
            return true;
        }

        public async Task RevokeRefreshTokenFamily(Guid familyId)
        {
            for (var attempt = 0; attempt < FamilyRevokeAttempts; attempt++)
            {
                var live = await _context.RefreshTokens
                    .Where(t => t.FamilyId == familyId && !t.IsRevoked)
                    .ToListAsync();
                if (live.Count == 0) return;

                foreach (var t in live) t.IsRevoked = true;
                try
                {
                    await _context.SaveChangesAsync();
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    // A concurrent rotation/revocation touched one of the rows; reload and revoke what is left.
                    foreach (var t in live) _context.Entry(t).State = EntityState.Detached;
                }
            }
        }

        public async Task RevokeRefreshTokenFamily(string token)
        {
            var row = await GetRefreshToken(token);
            if (row == null) return;
            await RevokeRefreshTokenFamily(row.FamilyId);
        }

        public async Task RevokeAllForUser(Guid userId, Guid? exceptFamilyId = null)
        {
            var id = userId.ToString();
            for (var attempt = 0; attempt < FamilyRevokeAttempts; attempt++)
            {
                var live = await _context.RefreshTokens
                    .Where(t => t.UserId == id && !t.IsRevoked && (exceptFamilyId == null || t.FamilyId != exceptFamilyId))
                    .ToListAsync();
                if (live.Count == 0) return;

                foreach (var t in live) t.IsRevoked = true;
                try
                {
                    await _context.SaveChangesAsync();
                    return;
                }
                catch (DbUpdateConcurrencyException)
                {
                    // A concurrent rotation/revocation touched one of the rows; reload and revoke what is left
                    // (a successor saved by a racing rotation is picked up by the next pass).
                    foreach (var t in live) _context.Entry(t).State = EntityState.Detached;
                }
            }
        }

        public async Task<bool> IsTokenValid(string refresh_token)
        {
            var tokenEntry = await _context.RefreshTokens.Where(t => t.Token.Equals(refresh_token)).FirstOrDefaultAsync();
            if (tokenEntry != null && !tokenEntry.IsRevoked && tokenEntry.Expires > DateTime.UtcNow) return true;
            else return false;
        }

        public async Task<MyHubUserDto> GetUserByRefreshToken(string? refresh_token)
        {
            var tokenEntry = await _context.RefreshTokens.Where(t => t.Token.Equals(refresh_token)).FirstOrDefaultAsync();
            if (tokenEntry == null) return null;
            else
            {
                var user = await _context.Users.Where(u => u.Id.Equals(tokenEntry.UserId)).FirstOrDefaultAsync();
                if (user == null) return null;
                // ALL roles, comma-joined (see AuthorizationCodeRepository) — FirstOrDefault picked an
                // arbitrary single role, which could drop "admin" for a multi-role admin on refresh.
                var roles = string.Join(",", await _context.UserRoles
                    .Where(ur => ur.UserId.Equals(tokenEntry.UserId))
                    .Join(_context.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.NormalizedName)
                    .ToListAsync());

                return new MyHubUserDto(Guid.Parse(tokenEntry.UserId), user.NormalizedEmail, roles, user.EmailConfirmed, user.StripeCustomerId, user.SubscriptionStartDateUTC, user.SubscriptionEndDateUTC, user.HangfireJobId);
            }
        }

        private static RefreshTokenDAO NewDao(RefreshTokenDto dto) => new()
        {
            UserId = dto.UserId.ToString(),
            Token = dto.Token,
            CreatedAt = dto.CreationDate,
            Expires = dto.ExpirationDate,
            FamilyId = dto.FamilyId,
            IsRevoked = false
        };
    }
}
