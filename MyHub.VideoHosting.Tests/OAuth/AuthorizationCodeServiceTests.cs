using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories.OAuth;
using MyHub.VideoHosting.Services.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // AuthorizationCodeService over the REAL AuthorizationCodeRepository + EF InMemory: issuing (with
    // previous-code eviction), user resolution by code (roles comma-joined), unknown-code null, and the
    // expired-code sweep. Exercises both the thin service and the repository in one pass.
    public class AuthorizationCodeServiceTests
    {
        private const string ClientId = "11111111-2222-3333-4444-555555555555";
        private const string RedirectUri = "https://spa.test.local/sign-in-landing";

        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static AuthorizationCodeService NewService(AppDbContext db)
            => new(new AuthorizationCodeRepository(db, NullLogger<AuthorizationCodeRepository>.Instance));

        private static async Task<string> SeedUser(AppDbContext db, params string[] roleNames)
        {
            var userId = Guid.NewGuid().ToString();
            db.Users.Add(new MyHubUser
            {
                Id = userId,
                Email = "user@test.local",
                NormalizedEmail = "USER@TEST.LOCAL",
                UserName = "user@test.local",
                EmailConfirmed = true,
                StripeCustomerId = "cus_x",
                SubscriptionStartDateUTC = DateTime.UtcNow.AddDays(-1),
                SubscriptionEndDateUTC = DateTime.UtcNow.AddDays(29),
            });
            foreach (var rn in roleNames)
            {
                var roleId = Guid.NewGuid().ToString();
                db.Roles.Add(new IdentityRole { Id = roleId, Name = rn, NormalizedName = rn.ToUpperInvariant() });
                db.UserRoles.Add(new IdentityUserRole<string> { UserId = userId, RoleId = roleId });
            }
            await db.SaveChangesAsync();
            return userId;
        }

        [Fact]
        public async Task GenerateAuthorizationCode_persists_a_code_row_for_the_user_and_client()
        {
            var db = NewDb();
            var code = await NewService(db).GenerateAuthorizationCode(ClientId, Guid.NewGuid().ToString(), RedirectUri, "challenge-abc", "S256");

            var rows = await db.AuthorizationCodes.ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal(code, row.Code);
            Assert.Equal(ClientId, row.ClientId);
            Assert.Equal("challenge-abc", row.CodeChallenge); // stored URL-decoded (no-op here)
            Assert.Equal("S256", row.CodeChallengeMethod);
            Assert.True(row.Expiration > DateTime.UtcNow);
        }

        [Fact]
        public async Task GenerateAuthorizationCode_evicts_a_previous_code_for_the_same_user_and_client()
        {
            var db = NewDb();
            var userId = Guid.NewGuid().ToString();
            var svc = NewService(db);

            var first = await svc.GenerateAuthorizationCode(ClientId, userId, RedirectUri, "c1", "S256");
            var second = await svc.GenerateAuthorizationCode(ClientId, userId, RedirectUri, "c2", "S256");

            var rows = await db.AuthorizationCodes.ToListAsync();
            Assert.Single(rows);                        // the first was deleted
            Assert.Equal(second, rows[0].Code);
            Assert.NotEqual(first, second);
        }

        [Fact]
        public async Task GetUserByAuthCode_returns_the_user_with_all_roles_comma_joined()
        {
            var db = NewDb();
            var userId = await SeedUser(db, "admin", "nonsubscriber");
            var code = await NewService(db).GenerateAuthorizationCode(ClientId, userId, RedirectUri, "c", "S256");

            var user = await NewService(db).GetUserByAuthCodeAsync(code);

            Assert.NotNull(user);
            Assert.Equal(Guid.Parse(userId), user!.Id);
            Assert.Equal("USER@TEST.LOCAL", user.UserEmail);
            // Both normalized role names present (order not guaranteed).
            Assert.Contains("ADMIN", user.Role);
            Assert.Contains("NONSUBSCRIBER", user.Role);
        }

        [Fact]
        public async Task GetUserByAuthCode_returns_null_for_an_unknown_code()
        {
            var db = NewDb();
            Assert.Null(await NewService(db).GetUserByAuthCodeAsync("no-such-code"));
        }

        // ---- RedeemAuthorizationCodeAsync (single-use, RFC 6749 §4.1.2) ----------------------------

        [Fact]
        public async Task RedeemAuthorizationCode_consumes_the_code_once()
        {
            var db = NewDb();
            var code = await NewService(db).GenerateAuthorizationCode(ClientId, Guid.NewGuid().ToString(), RedirectUri, "c", "S256");

            Assert.True(await NewService(db).RedeemAuthorizationCodeAsync(code));
            Assert.False(await db.AuthorizationCodes.AnyAsync(c => c.Code == code)); // row deleted
            Assert.False(await NewService(db).RedeemAuthorizationCodeAsync(code));  // replay rejected
        }

        [Fact]
        public async Task RedeemAuthorizationCode_rejects_unknown_and_expired_codes()
        {
            var db = NewDb();
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(), Code = "expired", ClientId = ClientId, UserId = Guid.NewGuid().ToString(),
                RedirectUri = RedirectUri, CodeChallenge = "x", CodeChallengeMethod = "S256",
                Expiration = DateTime.UtcNow.AddMinutes(-5)
            });
            await db.SaveChangesAsync();

            Assert.False(await NewService(db).RedeemAuthorizationCodeAsync("no-such-code"));
            Assert.False(await NewService(db).RedeemAuthorizationCodeAsync("expired"));
        }

        [Fact]
        public async Task RedeemAuthorizationCode_two_contexts_racing_on_one_code_yield_exactly_one_success()
        {
            // Two requests (separate scoped contexts) that both loaded the row before either deleted it:
            // the second DELETE affects 0 rows -> DbUpdateConcurrencyException -> false.
            var dbName = Guid.NewGuid().ToString();
            AppDbContext Ctx() => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
            string code;
            using (var seed = Ctx())
                code = await NewService(seed).GenerateAuthorizationCode(ClientId, Guid.NewGuid().ToString(), RedirectUri, "c", "S256");

            using var a = Ctx();
            using var b = Ctx();
            // Both requests have already validated (and so tracked) the row.
            Assert.NotNull(await a.AuthorizationCodes.FirstOrDefaultAsync(c => c.Code == code));
            Assert.NotNull(await b.AuthorizationCodes.FirstOrDefaultAsync(c => c.Code == code));

            var first = await NewService(a).RedeemAuthorizationCodeAsync(code);
            var second = await NewService(b).RedeemAuthorizationCodeAsync(code);

            Assert.True(first);
            Assert.False(second);
            await b.SaveChangesAsync(); // the loser's context is left clean (no pending delete to retry)
        }

        [Fact]
        public async Task RedeemAuthorizationCode_concurrent_redemptions_yield_exactly_one_success()
        {
            var dbName = Guid.NewGuid().ToString();
            AppDbContext Ctx() => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
            string code;
            using (var seed = Ctx())
                code = await NewService(seed).GenerateAuthorizationCode(ClientId, Guid.NewGuid().ToString(), RedirectUri, "c", "S256");

            var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                using var ctx = Ctx();
                return await NewService(ctx).RedeemAuthorizationCodeAsync(code);
            })));

            Assert.Equal(1, results.Count(r => r));
        }

        [Fact]
        public async Task ClearExpiredAuthorizationCodes_removes_only_expired_rows()
        {
            var db = NewDb();
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(), Code = "expired", ClientId = ClientId, UserId = Guid.NewGuid().ToString(),
                RedirectUri = RedirectUri, CodeChallenge = "x", CodeChallengeMethod = "S256",
                Expiration = DateTime.UtcNow.AddMinutes(-5)
            });
            db.AuthorizationCodes.Add(new AuthorizationCode
            {
                Id = Guid.NewGuid(), Code = "fresh", ClientId = ClientId, UserId = Guid.NewGuid().ToString(),
                RedirectUri = RedirectUri, CodeChallenge = "y", CodeChallengeMethod = "S256",
                Expiration = DateTime.UtcNow.AddMinutes(5)
            });
            await db.SaveChangesAsync();

            await NewService(db).ClearExpiredAuthorizationCodes();

            var remaining = await db.AuthorizationCodes.ToListAsync();
            Assert.Single(remaining);
            Assert.Equal("fresh", remaining[0].Code);
        }
    }
}
