using MyHub.VideoHosting.Contracts.Repositories;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace MyHub.VideoHosting.DAL.Repositories.OAuth
{
    public class AuthorizationCodeRepository : IAuthorizationCodeRepository
    {
        private readonly AppDbContext _ctx;
        private readonly ILogger<AuthorizationCodeRepository> _logger;
        public AuthorizationCodeRepository(AppDbContext ctx, ILogger<AuthorizationCodeRepository> logger)
        {
            _ctx = ctx;
            _logger = logger;
        }
        public async Task ClearExpiredAuthorizationCodes()
        {
            var expiredCodes = _ctx.AuthorizationCodes.Where(ac => ac.Expiration < DateTime.UtcNow).ToList();
            _ctx.AuthorizationCodes.RemoveRange(expiredCodes);
            _ctx.SaveChanges();
        }
        public async Task SaveAuthorizationCode(string client_id, string userId, string redirect_uri, string code_challenge, string code_challenge_method, string authorizationCode)
        {
            var codeEntry = new AuthorizationCode()
            {
                ClientId = client_id,
                UserId = userId,
                Code = authorizationCode,
                RedirectUri = redirect_uri,
                CodeChallenge = WebUtility.UrlDecode(code_challenge),
                CodeChallengeMethod = code_challenge_method,
                Expiration = DateTime.UtcNow.AddMinutes(1)
            };

            _ctx.AuthorizationCodes.Add(codeEntry);
            _ctx.SaveChanges();
        }

        public async Task<MyHubUserDto> GetUserByAuthCodeAsync(string code)
        {
            var codeEntry = await _ctx.AuthorizationCodes.Where(c => c.Code.Equals(code)).FirstOrDefaultAsync();
            if (codeEntry == null)
            {
                return null;
            }
            else
            {
                // ALL of the user's roles, comma-joined — not FirstOrDefault (which returned an ARBITRARY
                // single role, so an admin who also holds nonsubscriber could be issued a non-admin token
                // and 403 on every admin endpoint). IsAdminRole in AuthController splits this and detects
                // admin regardless of ordering/count.
                var roles = string.Join(",", await _ctx.UserRoles
                    .Where(ur => ur.UserId.Equals(codeEntry.UserId))
                    .Join(_ctx.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.NormalizedName)
                    .ToListAsync());
                var u = await _ctx.Users.FirstOrDefaultAsync(x => x.Id.Equals(codeEntry.UserId));
                if (u == null) return null;
                return new MyHubUserDto(Guid.Parse(u.Id), u.NormalizedEmail, roles, u.EmailConfirmed, u.StripeCustomerId, u.SubscriptionStartDateUTC, u.SubscriptionEndDateUTC, u.HangfireJobId);
            }
        }

        public async Task<bool> RedeemAuthorizationCodeAsync(string code)
        {
            // RFC 6749 §4.1.2: a code MUST NOT be used more than once. EF deletes the tracked row with
            // DELETE ... WHERE "Id" = @id and requires exactly one affected row; if a concurrent redemption
            // deleted it first, 0 rows are affected and SaveChanges throws DbUpdateConcurrencyException.
            // Postgres row locking serializes the two DELETEs, so exactly one caller wins.
            var codeEntry = await _ctx.AuthorizationCodes
                .FirstOrDefaultAsync(c => c.Code.Equals(code) && c.Expiration >= DateTime.UtcNow);
            if (codeEntry == null) return false;

            _ctx.AuthorizationCodes.Remove(codeEntry);
            try
            {
                await _ctx.SaveChangesAsync();
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Lost the race: the row is gone, so this context must not retry the delete on a later SaveChanges.
                _ctx.Entry(codeEntry).State = EntityState.Detached;
                return false;
            }
        }

        public async Task DeletePreviousAuthCodesForUser(string userId, string client_id)
        {
            var issuedAuthCodes = await _ctx.AuthorizationCodes
                .Where(c =>
                    c.ClientId.ToLower().Equals(client_id.ToLower()) &&
                    c.UserId.ToLower().Equals(userId.ToLower()))
                .ToArrayAsync();

            _ctx.RemoveRange(issuedAuthCodes);
            _ctx.SaveChanges();
        }
    }
}
