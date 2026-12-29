using System;
using System.Linq;
using System.Threading.Tasks;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using MyHub.VideoHosting.DAL.Repositories.OAuth;
using MyHub.VideoHosting.DTOs.OAuth;
using MyHub.VideoHosting.Services.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MyHub.VideoHosting.Tests.OAuth
{
    // RefreshTokenService over the REAL RefreshTokenRepository + EF InMemory. The security-critical part is
    // ROTATION (KAN-152, RFC 9700 §4.14.2): per-token rotation inside a family; a login starts a new family;
    // replaying a rotated token revokes that family only. Also covers revocation, expiry, and user-by-token
    // resolution.
    public class RefreshTokenServiceTests
    {
        private static AppDbContext NewDb() => new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static RefreshTokenService NewService(AppDbContext db)
            => new(new RefreshTokenRepository(db), new JwtGenerator());

        private static async Task<string> SeedUser(AppDbContext db, string roleName = "subscriber")
        {
            var userId = Guid.NewGuid().ToString();
            db.Users.Add(new MyHubUser
            {
                Id = userId, Email = "rt@test.local", NormalizedEmail = "RT@TEST.LOCAL", UserName = "rt@test.local",
                EmailConfirmed = true, StripeCustomerId = "cus",
                SubscriptionStartDateUTC = DateTime.UtcNow.AddDays(-1), SubscriptionEndDateUTC = DateTime.UtcNow.AddDays(1),
            });
            var roleId = Guid.NewGuid().ToString();
            db.Roles.Add(new IdentityRole { Id = roleId, Name = roleName, NormalizedName = roleName.ToUpperInvariant() });
            db.UserRoles.Add(new IdentityUserRole<string> { UserId = userId, RoleId = roleId });
            await db.SaveChangesAsync();
            return userId;
        }

        [Fact]
        public async Task GetNewRefreshToken_persists_a_token_for_the_user()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();

            var rt = await NewService(db).GetNewRefreshToken(userId);

            var rows = await db.RefreshTokens.ToListAsync();
            var row = Assert.Single(rows);
            Assert.Equal(rt.Token, row.Token);
            Assert.Equal(userId.ToString(), row.UserId);
            Assert.Equal(rt.FamilyId, row.FamilyId);
            Assert.NotEqual(Guid.Empty, row.FamilyId);
            Assert.False(row.IsRevoked);
        }

        // A login starts a NEW family and leaves the user's other sessions (devices) alive.
        [Fact]
        public async Task GetNewRefreshToken_twice_starts_two_independent_families()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);

            var deviceA = await svc.GetNewRefreshToken(userId);
            var deviceB = await svc.GetNewRefreshToken(userId);

            Assert.Equal(2, await db.RefreshTokens.CountAsync());
            Assert.NotEqual(deviceA.FamilyId, deviceB.FamilyId);
            Assert.True(await svc.IsTokenValid(deviceA.Token));
            Assert.True(await svc.IsTokenValid(deviceB.Token));
        }

        [Fact]
        public async Task GetNewRefreshToken_sweeps_only_the_users_expired_rows()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var otherUser = Guid.NewGuid();
            var repo = new RefreshTokenRepository(db);
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), userId, "old-1", DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-1)));
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), userId, "live", DateTime.UtcNow, DateTime.UtcNow.AddHours(8)));
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), otherUser, "other-expired", DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-1)));

            await NewService(db).GetNewRefreshToken(userId);

            var tokens = await db.RefreshTokens.Select(t => t.Token).ToListAsync();
            Assert.DoesNotContain("old-1", tokens);
            Assert.Contains("live", tokens);
            Assert.Contains("other-expired", tokens);
            Assert.Equal(3, tokens.Count);
        }

        [Fact]
        public async Task RotateRefreshToken_revokes_only_the_presented_token_and_issues_a_successor_in_the_same_family()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            var login = await svc.GetNewRefreshToken(userId);

            var result = await svc.RotateRefreshToken(login.Token);

            Assert.Equal(RefreshTokenRotationOutcome.Rotated, result.Outcome);
            var successor = result.Successor!;
            Assert.NotEqual(login.Token, successor.Token);
            Assert.Equal(login.FamilyId, successor.FamilyId);
            Assert.False(await svc.IsTokenValid(login.Token));
            Assert.True(await svc.IsTokenValid(successor.Token));
            var old = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Token == login.Token);
            Assert.True(old.IsRevoked); // kept (revoked) for reuse detection, not deleted
        }

        [Fact]
        public async Task RotateRefreshToken_keeps_the_familys_absolute_expiry_no_sliding()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var repo = new RefreshTokenRepository(db);
            var familyExpiry = DateTime.UtcNow.AddHours(2);
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), userId, "aged", DateTime.UtcNow.AddHours(-6), familyExpiry));
            var svc = NewService(db);

            var first = await svc.RotateRefreshToken("aged");
            var second = await svc.RotateRefreshToken(first.Successor!.Token);

            Assert.Equal(familyExpiry, first.Successor!.ExpirationDate);
            Assert.Equal(familyExpiry, second.Successor!.ExpirationDate);
            Assert.Equal(familyExpiry, (await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Token == second.Successor!.Token)).Expires);
        }

        [Fact]
        public async Task RotateRefreshToken_unknown_missing_or_expired_is_invalid_and_changes_nothing()
        {
            var db = NewDb();
            var repo = new RefreshTokenRepository(db);
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), Guid.NewGuid(), "expired", DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-1)));
            var svc = NewService(db);

            Assert.Equal(RefreshTokenRotationOutcome.Invalid, (await svc.RotateRefreshToken("nope")).Outcome);
            Assert.Equal(RefreshTokenRotationOutcome.Invalid, (await svc.RotateRefreshToken(null)).Outcome);
            Assert.Equal(RefreshTokenRotationOutcome.Invalid, (await svc.RotateRefreshToken("expired")).Outcome);
            var row = Assert.Single(await db.RefreshTokens.AsNoTracking().ToListAsync());
            Assert.False(row.IsRevoked);
        }

        // Acceptance: two devices logged in -> both can refresh independently.
        [Fact]
        public async Task Two_devices_refresh_independently()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            var deviceA = await svc.GetNewRefreshToken(userId);
            var deviceB = await svc.GetNewRefreshToken(userId);

            var a1 = await svc.RotateRefreshToken(deviceA.Token);
            var b1 = await svc.RotateRefreshToken(deviceB.Token);
            var a2 = await svc.RotateRefreshToken(a1.Successor!.Token);
            var b2 = await svc.RotateRefreshToken(b1.Successor!.Token);

            Assert.All(new[] { a1, b1, a2, b2 }, r => Assert.Equal(RefreshTokenRotationOutcome.Rotated, r.Outcome));
            Assert.True(await svc.IsTokenValid(a2.Successor!.Token));
            Assert.True(await svc.IsTokenValid(b2.Successor!.Token));
        }

        // Acceptance: replay of a rotated token -> that family is revoked, the other device's family is unaffected.
        [Fact]
        public async Task Replay_of_a_rotated_token_revokes_its_family_only()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            var deviceA = await svc.GetNewRefreshToken(userId);
            var deviceB = await svc.GetNewRefreshToken(userId);
            var a1 = await svc.RotateRefreshToken(deviceA.Token);

            var replay = await svc.RotateRefreshToken(deviceA.Token);

            Assert.Equal(RefreshTokenRotationOutcome.ReuseDetected, replay.Outcome);
            Assert.Null(replay.Successor);
            Assert.False(await svc.IsTokenValid(a1.Successor!.Token)); // the legitimate successor dies with its family
            Assert.True(await svc.IsTokenValid(deviceB.Token));         // device B untouched
            Assert.Equal(RefreshTokenRotationOutcome.Rotated, (await svc.RotateRefreshToken(deviceB.Token)).Outcome);
            Assert.Equal(RefreshTokenRotationOutcome.ReuseDetected, (await svc.RotateRefreshToken(a1.Successor!.Token)).Outcome);
        }

        // Two concurrent refreshes of one token: the loser hits the IsRevoked concurrency token and saves nothing;
        // the service then treats it as reuse (no grace window - clients single-flight their refresh).
        [Fact]
        public async Task Concurrent_rotation_of_one_token_lets_exactly_one_win()
        {
            var dbName = Guid.NewGuid().ToString();
            AppDbContext Ctx() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
            var userId = Guid.NewGuid();
            var login = await NewService(Ctx()).GetNewRefreshToken(userId);

            // The loser's context read the token (live) before the winner committed.
            var loserDb = Ctx();
            var stale = await loserDb.RefreshTokens.SingleAsync(t => t.Token == login.Token);
            Assert.False(stale.IsRevoked);

            var winner = await NewService(Ctx()).RotateRefreshToken(login.Token);
            Assert.Equal(RefreshTokenRotationOutcome.Rotated, winner.Outcome);

            var successor = new JwtGenerator().GenerateRefreshToken(userId);
            successor.FamilyId = login.FamilyId;
            Assert.False(await new RefreshTokenRepository(loserDb).RotateRefreshToken(stale.Id, successor));

            var rows = await Ctx().RefreshTokens.AsNoTracking().ToListAsync();
            Assert.Equal(2, rows.Count); // login (revoked) + the winner's successor; the loser's was not saved
            Assert.DoesNotContain(rows, r => r.Token == successor.Token);
        }

        [Fact]
        public async Task IsTokenValid_false_for_revoked_and_expired_and_unknown()
        {
            var db = NewDb();
            var repo = new RefreshTokenRepository(db);
            var userId = Guid.NewGuid();
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), userId, "valid", DateTime.UtcNow, DateTime.UtcNow.AddHours(8)));
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), userId, "expired", DateTime.UtcNow.AddHours(-9), DateTime.UtcNow.AddHours(-1)));
            var svc = NewService(db);

            Assert.True(await svc.IsTokenValid("valid"));
            Assert.False(await svc.IsTokenValid("expired"));
            Assert.False(await svc.IsTokenValid("does-not-exist"));
        }

        [Fact]
        public async Task RevokeRefreshTokenFamily_marks_the_token_invalid()
        {
            var db = NewDb();
            var repo = new RefreshTokenRepository(db);
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), Guid.NewGuid(), "revoke-me", DateTime.UtcNow, DateTime.UtcNow.AddHours(8)));
            var svc = NewService(db);

            await svc.RevokeRefreshTokenFamily("revoke-me");

            Assert.False(await svc.IsTokenValid("revoke-me"));
        }

        // Logout revokes the presented token's family; the user's other device keeps its session.
        [Fact]
        public async Task RevokeRefreshTokenFamily_revokes_the_whole_family_and_spares_other_families()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            var deviceA = await svc.GetNewRefreshToken(userId);
            var deviceB = await svc.GetNewRefreshToken(userId);
            var a1 = (await svc.RotateRefreshToken(deviceA.Token)).Successor!;

            await svc.RevokeRefreshTokenFamily(a1.Token);

            Assert.False(await svc.IsTokenValid(a1.Token));
            Assert.True(await svc.IsTokenValid(deviceB.Token));
            await svc.RevokeRefreshTokenFamily("unknown-token"); // no-op, must not throw
        }

        [Fact]
        public async Task GetUserByRefreshToken_returns_the_user_with_roles_or_null()
        {
            var db = NewDb();
            var userId = await SeedUser(db, "subscriber");
            var repo = new RefreshTokenRepository(db);
            await repo.SaveRefreshToken(new RefreshTokenDto(Guid.NewGuid(), Guid.Parse(userId), "tok", DateTime.UtcNow, DateTime.UtcNow.AddHours(8)));
            var svc = NewService(db);

            var user = await svc.GetUserByRefreshToken("tok");
            Assert.NotNull(user);
            Assert.Equal(Guid.Parse(userId), user!.Id);
            Assert.Contains("SUBSCRIBER", user.Role);

            Assert.Null(await svc.GetUserByRefreshToken("nope"));
        }

        [Fact]
        public async Task DeleteIssuedRefreshTokens_clears_the_users_tokens()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            await svc.GetNewRefreshToken(userId);

            await svc.DeleteIssuedRefreshTokens(userId);

            Assert.Empty(await db.RefreshTokens.ToListAsync());
        }

        // DeleteRefreshTokens used to pass DTOs to RemoveRange and threw "entity type not found" for >1 row
        // (former KNOWN_BUG characterization test). With several families per user that is now the normal case.
        [Fact]
        public async Task DeleteIssuedRefreshTokens_removes_every_family_of_the_user_only()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var other = Guid.NewGuid();
            var svc = NewService(db);
            var a = await svc.GetNewRefreshToken(userId);
            await svc.GetNewRefreshToken(userId);
            await svc.RotateRefreshToken(a.Token);
            var keep = await svc.GetNewRefreshToken(other);

            await svc.DeleteIssuedRefreshTokens(userId);

            var row = Assert.Single(await db.RefreshTokens.ToListAsync());
            Assert.Equal(keep.Token, row.Token);
        }

        [Fact]
        public async Task DeleteIssuedRefreshTokens_on_a_user_with_no_tokens_is_a_noop()
        {
            var db = NewDb();
            await NewService(db).DeleteIssuedRefreshTokens(Guid.NewGuid()); // must not throw
            Assert.Empty(await db.RefreshTokens.ToListAsync());
        }

        // KAN-237: a password reset revokes EVERY family of the user (all devices), keeps the rows for reuse
        // detection, and leaves other users alone.
        [Fact]
        public async Task RevokeAllForUser_revokes_every_family_of_the_user_and_spares_other_users()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var other = Guid.NewGuid();
            var svc = NewService(db);
            var deviceA = await svc.GetNewRefreshToken(userId);
            var deviceB = await svc.GetNewRefreshToken(userId);
            var rotated = await svc.RotateRefreshToken(deviceA.Token);
            var keep = await svc.GetNewRefreshToken(other);

            await svc.RevokeAllForUser(userId);

            var mine = await db.RefreshTokens.Where(t => t.UserId == userId.ToString()).ToListAsync();
            Assert.Equal(3, mine.Count);
            Assert.All(mine, t => Assert.True(t.IsRevoked));
            Assert.False(await svc.IsTokenValid(deviceB.Token));
            Assert.False(await svc.IsTokenValid(rotated.Successor!.Token));
            Assert.True(await svc.IsTokenValid(keep.Token));

            // A revoked token presented later is rejected (and treated as reuse).
            Assert.Equal(RefreshTokenRotationOutcome.ReuseDetected, (await svc.RotateRefreshToken(deviceB.Token)).Outcome);
        }

        [Fact]
        public async Task RevokeAllForUser_on_a_user_with_no_tokens_is_a_noop()
        {
            var db = NewDb();
            await NewService(db).RevokeAllForUser(Guid.NewGuid()); // must not throw
            Assert.Empty(await db.RefreshTokens.ToListAsync());
        }

        // KAN-239: a password change keeps the current device's family and revokes every other one of the user.
        [Fact]
        public async Task RevokeOtherFamilies_keeps_the_current_family_and_revokes_the_rest()
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var other = Guid.NewGuid();
            var svc = NewService(db);
            var current = await svc.GetNewRefreshToken(userId);
            var rotated = await svc.RotateRefreshToken(current.Token);
            var deviceB = await svc.GetNewRefreshToken(userId);
            var keep = await svc.GetNewRefreshToken(other);

            await svc.RevokeOtherFamilies(userId, rotated.Successor!.Token);

            Assert.True(await svc.IsTokenValid(rotated.Successor!.Token));
            Assert.False(await svc.IsTokenValid(deviceB.Token));
            Assert.True(await svc.IsTokenValid(keep.Token));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("unknown-token")]
        [InlineData("other-user")]
        public async Task RevokeOtherFamilies_without_a_valid_own_token_revokes_every_family(string? presented)
        {
            var db = NewDb();
            var userId = Guid.NewGuid();
            var svc = NewService(db);
            var a = await svc.GetNewRefreshToken(userId);
            var b = await svc.GetNewRefreshToken(userId);
            var foreign = await svc.GetNewRefreshToken(Guid.NewGuid());

            await svc.RevokeOtherFamilies(userId, presented == "other-user" ? foreign.Token : presented);

            Assert.False(await svc.IsTokenValid(a.Token));
            Assert.False(await svc.IsTokenValid(b.Token));
            Assert.True(await svc.IsTokenValid(foreign.Token));
        }
    }
}
