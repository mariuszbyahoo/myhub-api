using System.Net;
using System.Net.Http;
using MyHub.VideoHosting.DAL.Contexts;
using MyHub.VideoHosting.DAL.DAOs.OAuth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MyHub.VideoHosting.IntegrationTests
{
    /// <summary>
    /// POST /auth/logout, the alias of POST /account/logout. KAN-222 (F3) closed an open redirect in the URL it used to
    /// return; KAN-250 removed that URL, so nothing caller-supplied is answered at all. Its CSRF layers are covered by
    /// AccountApiRouteGroupTests, the shared logout service by AccountSignInTests.
    /// </summary>
    [Collection("app")]
    public class AuthLogoutTests
    {
        private readonly AppFixture _app;
        public AuthLogoutTests(AppFixture app) => _app = app;

        [Theory]
        [InlineData("")]
        [InlineData("?returnPath=%2Fplayer%2Fx")]
        [InlineData("?returnPath=https%3A%2F%2Fevil.example")]
        public async Task Logout_revokes_the_session_and_returns_no_redirect_target(string query)
        {
            var ltrt = await SeedRefreshTokenAsync();
            var req = new HttpRequestMessage(HttpMethod.Post, "/auth/logout" + query);
            req.Headers.Add("Cookie", $".AspNetCore.Identity.Application=stale; ltrt={ltrt}");
            var res = await _app.Client.SendAsync(AccountApiCsrf.AddSpaHeaders(req));

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Null(res.Headers.Location);
            Assert.Equal(string.Empty, await res.Content.ReadAsStringAsync());
            var cleared = res.Headers.GetValues("Set-Cookie").ToList();
            Assert.Contains(cleared, c => c.StartsWith("ltrt=;"));
            Assert.Contains(cleared, c => c.StartsWith(".AspNetCore.Identity.Application=;"));

            using var scope = _app.NewScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Token == ltrt);
            Assert.True(row is null || row.IsRevoked);
        }

        private async Task<string> SeedRefreshTokenAsync()
        {
            var email = $"logout-{Guid.NewGuid():N}@test.local";
            var ltrt = "int-auth-logout-" + Guid.NewGuid().ToString("N");
            using var scope = _app.NewScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<MyHubUser>>();
            var user = new MyHubUser { UserName = email, Email = email, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(user, "Logout!Test-2026")).Succeeded);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.RefreshTokens.Add(new RefreshTokenDAO
            {
                Id = Guid.NewGuid(), Token = ltrt, UserId = user.Id, CreatedAt = DateTime.UtcNow,
                Expires = DateTime.UtcNow.AddHours(8), IsRevoked = false, FamilyId = Guid.NewGuid(),
            });
            await db.SaveChangesAsync();
            return ltrt;
        }
    }
}
